using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace TrackStudio.Mcp.Gis
{
    /// <summary>
    /// Reads roads from OpenStreetMap (Overpass), from files and from web addresses.
    /// </summary>
    public static partial class GisSources
    {
        public const string OVERPASS = "https://overpass-api.de/api/interpreter";
        //Asked if the first cannot be reached or is too busy.
        public const string OVERPASS_2 = "https://overpass.private.coffee/api/interpreter";
        public const string NOMINATIM = "https://nominatim.openstreetmap.org/search";
        public const string ELEVATION = "https://api.open-elevation.com/api/v1/lookup";
        public const string ELEVATION_2 = "https://api.opentopodata.org/v1/srtm30m";

        /// <summary>The kinds of road a kart could drive on.</summary>
        public static readonly string[] Drivable =
        {
            "motorway", "trunk", "primary", "secondary", "tertiary", "unclassified", "residential", "living_street", "service", "road", "raceway",
            "motorway_link", "trunk_link", "primary_link", "secondary_link", "tertiary_link",
        };

        internal static readonly HttpClient Http = MakeClient(180);
        //For the files of the surveying offices: those of a city can have more than 100 MB.
        internal static readonly HttpClient HttpFiles = MakeClient(1800);

        static HttpClient MakeClient(int seconds)
        {
            var client = new HttpClient() { Timeout = TimeSpan.FromSeconds(seconds) };
            //The services ask for a name of the program. Nothing about the user is sent.
            client.DefaultRequestHeaders.UserAgent.ParseAdd("TrackStudio-MCP/1.0");
            return client;
        }

        internal static string Number(double value) => value.ToString("0.#######", CultureInfo.InvariantCulture);

        internal static string Get(string url)
        {
            using (var response = Http.GetAsync(url).GetAwaiter().GetResult())
            {
                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                    throw new McpException($"{new Uri(url).Host} answered {(int)response.StatusCode} {response.ReasonPhrase}: {Short(body)}");
                return body;
            }
        }

        internal static string Post(string url, HttpContent content)
        {
            byte[] sent = content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            for (int attempt = 0; ; attempt++)
            {
                var again = new ByteArrayContent(sent);
                again.Headers.ContentType = content.Headers.ContentType;
                HttpResponseMessage answer;
                try
                {
                    answer = Http.PostAsync(url, again).GetAwaiter().GetResult();
                }
                catch (HttpRequestException ex)
                {
                    if (attempt >= 1)
                        throw new McpException($"{new Uri(url).Host} cannot be reached: {(ex.InnerException ?? ex).Message}");
                    Thread.Sleep(2000);
                    continue;
                }
                using (var response = answer)
                {
                    string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (response.IsSuccessStatusCode)
                        return body;
                    //The free servers are busy at times: wait as they ask, longer each time.
                    int status = (int)response.StatusCode;
                    if ((status == 429 || status == 504) && attempt < 3)
                    {
                        Thread.Sleep(4000 << attempt);
                        continue;
                    }
                    throw new McpException($"{new Uri(url).Host} answered {status} {response.ReasonPhrase}: {Short(body)}");
                }
            }
        }

        internal static string Short(string text)
        {
            text = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length > 300 ? text.Substring(0, 300) + "..." : text;
        }

        #region OpenStreetMap

        /// <summary>
        /// Looks up a place by name. Returns its centre and its bounding box (south, west, north, east).
        /// </summary>
        public static void FindPlace(string place, string url, out double lat, out double lon, out double[] box, out string name)
        {
            string body = Get($"{url ?? NOMINATIM}?format=jsonv2&limit=1&q={Uri.EscapeDataString(place)}");
            var results = JArray.Parse(body);
            if (results.Count == 0)
                throw new McpException($"OpenStreetMap knows no place '{place}'.");

            var first = (JObject)results[0];
            lat = double.Parse((string)first["lat"], CultureInfo.InvariantCulture);
            lon = double.Parse((string)first["lon"], CultureInfo.InvariantCulture);
            name = (string)first["display_name"];
            var bounds = ((JArray)first["boundingbox"]).Select(x => double.Parse((string)x, CultureInfo.InvariantCulture)).ToArray();
            box = new[] { bounds[0], bounds[2], bounds[1], bounds[3] };
        }

        /// <summary>
        /// The Overpass query for the roads in a box (south, west, north, east) or in a circle.
        /// </summary>
        public static string RoadQuery(double[] box, double? lat, double? lon, double radius, IEnumerable<string> kinds)
        {
            string area = box != null
                ? $"({Number(box[0])},{Number(box[1])},{Number(box[2])},{Number(box[3])})"
                : $"(around:{Number(radius)},{Number(lat.Value)},{Number(lon.Value)})";
            string filter = kinds == null ? "[highway]" : $"[highway~\"^({string.Join("|", kinds)})$\"]";
            return $"[out:json][timeout:120];way{filter}{area};out geom;";
        }

        public static List<GisRoad> Overpass(string query, string url)
        {
            return ParseOverpass(AskOverpass(query, url));
        }

        /// <summary>
        /// The answer of an Overpass server: of the one given, else of the public ones.
        /// </summary>
        internal static JObject AskOverpass(string query, string url)
        {
            HttpContent Content() => new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("data", query) });
            string body;
            try
            {
                body = Post(url ?? OVERPASS, Content());
            }
            catch (McpException) when (url == null)
            {
                body = Post(OVERPASS_2, Content());
            }
            if (!body.TrimStart().StartsWith("{"))
                throw new McpException("Overpass did not answer with JSON: " + Short(body));
            return JObject.Parse(body);
        }

        static GisRoad RoadOf(long id, Dictionary<string, string> tags, string fallbackKind)
        {
            var road = new GisRoad() { Id = id, Tags = tags };
            if (tags.TryGetValue("name", out string name))
                road.Name = name;
            else if (tags.TryGetValue("ref", out string reference))
                road.Name = reference;
            road.Kind = tags.TryGetValue("highway", out string kind) ? kind : fallbackKind;
            return road;
        }

        static List<GisRoad> ParseOverpass(JObject json)
        {
            var elements = json["elements"] as JArray ?? new JArray();
            var nodes = new Dictionary<long, GisPoint>();
            foreach (var element in elements.Where(x => (string)x["type"] == "node"))
                nodes[(long)element["id"]] = new GisPoint() { Lat = (double)element["lat"], Lon = (double)element["lon"] };

            var roads = new List<GisRoad>();
            foreach (var element in elements.Where(x => (string)x["type"] == "way"))
            {
                var tags = (element["tags"] as JObject)?.Properties().ToDictionary(x => x.Name, x => (string)x.Value) ?? new Dictionary<string, string>();
                var road = RoadOf((long)element["id"], tags, "line");

                if (element["geometry"] is JArray geometry)
                    road.Points.AddRange(geometry.Where(x => x.Type == JTokenType.Object).Select(x => new GisPoint() { Lat = (double)x["lat"], Lon = (double)x["lon"] }));
                else if (element["nodes"] is JArray refs)
                    road.Points.AddRange(refs.Select(x => (long)x).Where(nodes.ContainsKey).Select(x => nodes[x]));

                if (road.Points.Count > 1)
                    roads.Add(road);
            }
            return roads;
        }

        #endregion

        #region Files

        /// <summary>
        /// Reads a file or a web address. The format follows from the content: OpenStreetMap XML, Overpass JSON, GeoJSON, GPX or KML.
        /// </summary>
        public static List<GisRoad> Load(string pathOrUrl)
        {
            string text;
            if (pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                text = Get(pathOrUrl);
            else
            {
                if (!File.Exists(pathOrUrl))
                    throw new McpException($"The file {pathOrUrl} does not exist.");
                text = File.ReadAllText(pathOrUrl);
            }
            return Parse(text);
        }

        public static List<GisRoad> Parse(string text)
        {
            string start = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (start.StartsWith("{") || start.StartsWith("["))
            {
                var json = JToken.Parse(start);
                if (json is JObject obj && obj["elements"] != null)
                    return ParseOverpass(obj);
                return ParseGeoJson(json);
            }
            if (start.StartsWith("<"))
            {
                var root = XDocument.Parse(start).Root;
                switch (root.Name.LocalName.ToLowerInvariant())
                {
                    case "osm": return ParseOsmXml(root);
                    case "gpx": return ParseGpx(root);
                    case "kml": return ParseKml(root);
                }
                throw new McpException($"Unknown XML format <{root.Name.LocalName}>. Known: osm, gpx, kml.");
            }
            throw new McpException("Unknown format. Known: OpenStreetMap XML (.osm), Overpass JSON, GeoJSON, GPX, KML.");
        }

        static double D(string value) => double.Parse(value.Trim(), CultureInfo.InvariantCulture);

        static List<GisRoad> ParseOsmXml(XElement root)
        {
            var nodes = new Dictionary<long, GisPoint>();
            foreach (var node in root.Elements("node"))
                nodes[long.Parse((string)node.Attribute("id"))] = new GisPoint() { Lat = D((string)node.Attribute("lat")), Lon = D((string)node.Attribute("lon")) };

            var roads = new List<GisRoad>();
            foreach (var way in root.Elements("way"))
            {
                var tags = new Dictionary<string, string>();
                foreach (var tag in way.Elements("tag"))
                    tags[(string)tag.Attribute("k")] = (string)tag.Attribute("v");

                var road = RoadOf(long.Parse((string)way.Attribute("id")), tags, "line");
                road.Points.AddRange(way.Elements("nd").Select(x => long.Parse((string)x.Attribute("ref"))).Where(nodes.ContainsKey).Select(x => nodes[x]));
                if (road.Points.Count > 1)
                    roads.Add(road);
            }
            return roads;
        }

        static List<GisRoad> ParseGeoJson(JToken json)
        {
            var roads = new List<GisRoad>();
            long id = 1;

            void AddLine(JToken coordinates, Dictionary<string, string> tags)
            {
                var road = RoadOf(id++, tags, "line");
                foreach (var c in coordinates.OfType<JArray>().Where(x => x.Count >= 2))
                {
                    var point = new GisPoint() { Lon = (double)c[0], Lat = (double)c[1] };
                    if (c.Count > 2 && c[2].Type != JTokenType.Null)
                        point.Ele = (double)c[2];
                    road.Points.Add(point);
                }
                if (road.Points.Count > 1)
                    roads.Add(road);
            }

            void AddGeometry(JToken geometry, Dictionary<string, string> tags)
            {
                if (geometry == null || geometry.Type != JTokenType.Object)
                    return;
                switch ((string)geometry["type"])
                {
                    case "LineString": AddLine(geometry["coordinates"], tags); break;
                    case "MultiLineString":
                    case "Polygon":
                        foreach (var line in geometry["coordinates"]) AddLine(line, tags);
                        break;
                    case "MultiPolygon":
                        foreach (var polygon in geometry["coordinates"])
                            foreach (var line in polygon) AddLine(line, tags);
                        break;
                    case "GeometryCollection":
                        foreach (var part in geometry["geometries"]) AddGeometry(part, tags);
                        break;
                }
            }

            void AddFeature(JToken feature)
            {
                var tags = new Dictionary<string, string>();
                if (feature["properties"] is JObject properties)
                {
                    foreach (var property in properties.Properties().Where(x => x.Value is JValue && x.Value.Type != JTokenType.Null))
                        tags[property.Name] = property.Value.ToString();
                    //Exports of OpenStreetMap data keep the tags one level down.
                    if (properties["tags"] is JObject nested)
                        foreach (var property in nested.Properties().Where(x => x.Value is JValue))
                            tags[property.Name] = property.Value.ToString();
                }
                AddGeometry(feature["geometry"], tags);
            }

            if (json is JArray array)
                foreach (var feature in array) AddFeature(feature);
            else if ((string)json["type"] == "FeatureCollection")
                foreach (var feature in json["features"] ?? new JArray()) AddFeature(feature);
            else if ((string)json["type"] == "Feature")
                AddFeature(json);
            else
                AddGeometry(json, new Dictionary<string, string>());

            return roads;
        }

        static List<GisRoad> ParseGpx(XElement root)
        {
            var roads = new List<GisRoad>();
            long id = 1;

            GisPoint Point(XElement element)
            {
                var point = new GisPoint() { Lat = D((string)element.Attribute("lat")), Lon = D((string)element.Attribute("lon")) };
                var ele = element.Elements().FirstOrDefault(x => x.Name.LocalName == "ele");
                if (ele != null && double.TryParse(ele.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double height))
                    point.Ele = height;
                return point;
            }

            string NameOf(XElement element) => element.Elements().FirstOrDefault(x => x.Name.LocalName == "name")?.Value ?? "";

            foreach (var track in root.Elements().Where(x => x.Name.LocalName == "trk"))
            {
                foreach (var segment in track.Elements().Where(x => x.Name.LocalName == "trkseg"))
                {
                    var road = new GisRoad() { Id = id++, Name = NameOf(track), Kind = "gpx" };
                    road.Points.AddRange(segment.Elements().Where(x => x.Name.LocalName == "trkpt").Select(Point));
                    if (road.Points.Count > 1)
                        roads.Add(road);
                }
            }
            foreach (var route in root.Elements().Where(x => x.Name.LocalName == "rte"))
            {
                var road = new GisRoad() { Id = id++, Name = NameOf(route), Kind = "gpx" };
                road.Points.AddRange(route.Elements().Where(x => x.Name.LocalName == "rtept").Select(Point));
                if (road.Points.Count > 1)
                    roads.Add(road);
            }
            return roads;
        }

        static List<GisRoad> ParseKml(XElement root)
        {
            var roads = new List<GisRoad>();
            long id = 1;
            foreach (var placemark in root.Descendants().Where(x => x.Name.LocalName == "Placemark"))
            {
                string name = placemark.Elements().FirstOrDefault(x => x.Name.LocalName == "name")?.Value ?? "";
                foreach (var line in placemark.Descendants().Where(x => x.Name.LocalName == "LineString" || x.Name.LocalName == "LinearRing"))
                {
                    string coordinates = line.Elements().FirstOrDefault(x => x.Name.LocalName == "coordinates")?.Value ?? "";
                    var road = new GisRoad() { Id = id++, Name = name.Trim(), Kind = "line" };
                    foreach (string tuple in coordinates.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] parts = tuple.Split(',');
                        if (parts.Length < 2)
                            continue;
                        var point = new GisPoint() { Lon = D(parts[0]), Lat = D(parts[1]) };
                        if (parts.Length > 2 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double height) && height != 0)
                            point.Ele = height;
                        road.Points.Add(point);
                    }
                    if (road.Points.Count > 1)
                        roads.Add(road);
                }
            }
            return roads;
        }

        #endregion

        #region Elevation

        /// <summary>
        /// Asks an elevation service for the height of every point. Returns how many places were looked up.
        /// The service must speak the protocol of Open-Elevation (POST of locations) or of Open Topo Data (GET with locations).
        /// </summary>
        public static int FetchElevation(GisDataset data, string url, int maxPlaces, out string service)
        {
            if (url == null)
            {
                //The public services are not always up: try the second if the first fails.
                try
                {
                    service = ELEVATION;
                    return FetchElevation(data, ELEVATION, maxPlaces, out _);
                }
                catch (Exception first) when (!(first is McpException limit && limit.Message.StartsWith("The data has")))
                {
                    try
                    {
                        service = ELEVATION_2;
                        return FetchElevation(data, ELEVATION_2, maxPlaces, out _);
                    }
                    catch (Exception second)
                    {
                        throw new McpException($"No elevation service answered. {first.Message} / {second.Message} The roads are imported without heights; give elevation_url, or go on with a flat course.");
                    }
                }
            }
            service = url;
            var places = new Dictionary<long, GisPoint>();
            foreach (var point in data.Roads.SelectMany(x => x.Points))
                if (!places.ContainsKey(point.Key))
                    places[point.Key] = point;

            if (places.Count > maxPlaces)
                throw new McpException($"The data has {places.Count} points, more than the {maxPlaces} an elevation service should be asked for. Import a smaller area or fewer kinds of road, or raise max_elevation_points.");

            bool topo = url.IndexOf("opentopodata", StringComparison.OrdinalIgnoreCase) >= 0;
            int batch = topo ? 100 : 400;
            var heights = new Dictionary<long, double>();
            var list = places.ToList();

            for (int i = 0; i < list.Count; i += batch)
            {
                var part = list.Skip(i).Take(batch).ToList();
                JArray results;
                if (topo)
                {
                    if (i > 0)
                        Thread.Sleep(1100); //The public service allows one call per second.
                    string locations = string.Join("|", part.Select(x => Number(x.Value.Lat) + "," + Number(x.Value.Lon)));
                    results = (JArray)JObject.Parse(Get(url + (url.Contains("?") ? "&" : "?") + "locations=" + locations))["results"];
                }
                else
                {
                    var body = new JObject()
                    {
                        ["locations"] = new JArray(part.Select(x => new JObject() { ["latitude"] = x.Value.Lat, ["longitude"] = x.Value.Lon })),
                    };
                    results = (JArray)JObject.Parse(Post(url, new StringContent(body.ToString(Newtonsoft.Json.Formatting.None), Encoding.UTF8, "application/json")))["results"];
                }

                if (results == null || results.Count != part.Count)
                    throw new McpException($"The elevation service {new Uri(url).Host} answered {results?.Count ?? 0} heights for {part.Count} places.");
                for (int j = 0; j < part.Count; j++)
                {
                    var height = results[j]["elevation"];
                    if (height != null && height.Type != JTokenType.Null)
                        heights[part[j].Key] = (double)height;
                }
            }

            foreach (var point in data.Roads.SelectMany(x => x.Points))
                if (heights.TryGetValue(point.Key, out double height))
                    point.Ele = height;
            return heights.Count;
        }

        #endregion
    }
}
