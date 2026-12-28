using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using TrackStudio.Mcp.Gis;

namespace TrackStudio.Mcp
{
    /// <summary>
    /// Tools that bring real roads into a course: from OpenStreetMap, or from GIS files and web addresses.
    /// </summary>
    public static partial class McpTools
    {
        //The roads of the last import. The tools that only read or fetch run off the UI thread, hence the lock.
        static GisDataset Gis;
        static readonly object GisLock = new object();

        const string ROUTE_ROAD = "road:string:The route is this road from end to end, or once around if it is a ring: its name (all ways of that name), or the id of one way.";
        const string ROUTE_WAYPOINTS = "waypoints:array:The route is the shortest way along the imported roads through these places, in order: [[lat, lon], ...]. In place of road.";
        const string ROUTE_CLOSED = "closed:boolean:With waypoints: lead the route back to the first waypoint, for a circuit. Default false.";

        static void InitGisTools()
        {
            AddBackground("gis_import", "Imports real roads as the source for a course. Sources: OpenStreetMap by place name, by centre and radius or by bounding box; " +
                "a file or web address in OpenStreetMap XML (.osm), Overpass JSON, GeoJSON, GPX or KML; or an Overpass query of your own. " +
                "The roads are kept in the editor until the next import. Then: gis_list_roads, gis_route, gis_export_model, gis_add_route_paths. " +
                "OpenStreetMap data is under the ODbL licence: a course made from it must credit OpenStreetMap contributors.",
                Schema("place:string:A place to look up in OpenStreetMap: a town, a street with town, a race track (Hockenheimring). With radius_m the roads around its centre, else those in its bounds.",
                       "center:array:[lat, lon] of the middle of the area. Needs radius_m.",
                       "radius_m:number:The radius around the centre or the place, in metres.",
                       "bbox:array:The area as [south, west, north, east] in degrees.",
                       "kinds:strings:The kinds of road to import, as OpenStreetMap highway values (residential, primary, raceway, footway ...), or [\"all\"]. " +
                           "Default: every kind a car drives on, without foot and cycle ways.",
                       "file:string:The full path of a GIS file.",
                       "url:string:A web address that returns a GIS file, such as a GeoJSON download or a WFS request with outputFormat=application/json.",
                       "overpass_query:string:An Overpass QL query to run as it is. It must return ways with 'out geom;' and JSON output.",
                       "append:boolean:Add to the roads already imported, in place of replacing them. Default false.",
                       "elevation:string:Heights of the roads. none (default): a flat course. source: the heights in the file (GPX, GeoJSON, KML). service: ask an elevation service for every point.",
                       "elevation_url:string:The elevation service, speaking the protocol of Open-Elevation or Open Topo Data. Default: Open-Elevation, and Open Topo Data (SRTM 30 m) if that fails.",
                       "max_elevation_points:integer:The most points to ask the elevation service for. Default 5000.",
                       "overpass_url:string:The Overpass server. Default: " + GisSources.OVERPASS), GisImport);

            AddBackground("gis_list_roads", "The imported roads by name: kind, number of ways, length, width, whether they form a ring, and ids. Longest first.",
                Schema("search:string:Only roads whose name contains this text.",
                       "kind:string:Only roads of this kind.",
                       "limit:integer:The most roads to list. Default 50."), GisListRoads);

            AddBackground("gis_route", "Finds a route along the imported roads and reports its length, without changing anything. The same route arguments are taken by gis_export_model and gis_add_route_paths.",
                Schema(ROUTE_ROAD, ROUTE_WAYPOINTS, ROUTE_CLOSED), GisRouteInfo);

            AddBackground("gis_export_model", "Makes the model of the imported roads: a band along each road as wide as the road, on flat ground or following the heights. " +
                "Writes <name>.dae and a small texture per material. The .dae serves as the course model and as the source of the collision. Then: new_file with model_path set to the .dae, " +
                "import_textures with the texture files, import_collision with the .dae, and gis_add_route_paths. " +
                "The scale is an estimate to adjust: by default 20 game units per metre, and roads 2.5 times as wide as in reality, as karts need room.",
                Schema("out_dir!:string:The folder to write the files to.",
                       "name:string:The name of the files. Default gis_course.",
                       "units_per_meter:number:Game units per metre. Default 20.",
                       "width_scale:number:How much wider than in reality the roads are made. Default 2.5.",
                       "elevation_scale:number:Exaggerates (above 1) or flattens (below 1) the heights. Default 1.",
                       "ground:boolean:Flat ground below the roads, as a second material. Only for a flat course. Default true.",
                       "ground_margin_m:number:How far the ground reaches beyond the roads, in metres. Default 50.",
                       "kinds:strings:Only roads of these kinds. Default: all imported.",
                       ROUTE_ROAD, ROUTE_WAYPOINTS, ROUTE_CLOSED,
                       "corridor_m:number:With a route: only the roads within this distance of it, in metres. 0 for the route alone. Default: all roads.",
                       "origin:string:What lies at the origin of the course: center (of the imported area) or route_start. Default: route_start with a route, else center."), GisExportModel);

            Add("gis_add_route_paths", "Lays the paths of the open course along a route of the imported roads, on the model made by gis_export_model: lap path (checkpoints across the road), " +
                "enemy path (where computer drivers go) and item path, and moves the start to the beginning of the route. Call it after the model is loaded.",
                Schema(ROUTE_ROAD, ROUTE_WAYPOINTS, ROUTE_CLOSED,
                       "tools:strings:The path tools to fill, as in list_map_tools. Default: Lap Paths, Enemy Paths, Item Paths.",
                       "spacing_m:number:The distance between the points of the paths, in metres. Default 40.",
                       "reverse:boolean:Drive the route the other way round. Default false.",
                       "place_start:boolean:Move the start object to the first point, facing along the route. Default true."), GisAddRoutePaths);
        }

        static void AddBackground(string name, string description, JObject schema, Func<JObject, object> handler)
        {
            Tools.Add(new McpTool() { Name = name, Description = description, Schema = schema, Handler = handler, Background = true });
        }

        static GisDataset GisData()
        {
            if (Gis == null || Gis.Roads.Count == 0)
                throw new McpException("No roads are imported. Call gis_import first.");
            return Gis;
        }

        static double Round(double value, int digits = 1) => Math.Round(value, digits);

        static double[] Numbers(JToken token, int count, string name)
        {
            if (!(token is JArray array) || array.Count != count)
                throw new McpException($"{name} must be an array of {count} numbers.");
            return array.Select(x => (double)x).ToArray();
        }

        static JObject GisSummary(GisDataset data)
        {
            data.Bounds(out double south, out double west, out double north, out double east);
            var corner = new GisPoint() { Lat = south, Lon = west };
            double width = GisDataset.Distance(corner, new GisPoint() { Lat = south, Lon = east });
            double height = GisDataset.Distance(corner, new GisPoint() { Lat = north, Lon = west });

            var kinds = new JObject();
            foreach (var group in data.Roads.GroupBy(x => x.Kind).OrderByDescending(x => x.Sum(r => r.LengthMeters)))
                kinds[string.IsNullOrEmpty(group.Key) ? "(none)" : group.Key] = new JObject() { ["ways"] = group.Count(), ["length_m"] = Round(group.Sum(x => x.LengthMeters), 0) };

            return new JObject()
            {
                ["sources"] = new JArray(data.Sources),
                ["ways"] = data.Roads.Count,
                ["points"] = data.Roads.Sum(x => x.Points.Count),
                ["length_m"] = Round(data.Roads.Sum(x => x.LengthMeters), 0),
                ["bbox"] = new JArray(south, west, north, east),
                ["size_m"] = new JArray(Round(width, 0), Round(height, 0)),
                ["has_elevation"] = data.HasElevation,
                ["kinds"] = kinds,
                ["longest_roads"] = RoadList(data.Roads, 12),
                ["attribution"] = data.Sources.Any(x => x.StartsWith("OpenStreetMap")) ? "© OpenStreetMap contributors, ODbL" : null,
            };
        }

        static JArray RoadList(IEnumerable<GisRoad> roads, int limit)
        {
            var list = new JArray();
            var groups = roads.GroupBy(x => string.IsNullOrEmpty(x.Name) ? "\u0001" + x.Kind : x.Name + "\u0001" + x.Kind)
                .OrderByDescending(x => x.Sum(r => r.LengthMeters));
            foreach (var group in groups.Take(limit))
            {
                var first = group.First();
                var item = new JObject()
                {
                    ["name"] = string.IsNullOrEmpty(first.Name) ? null : first.Name,
                    ["kind"] = first.Kind,
                    ["ways"] = group.Count(),
                    ["length_m"] = Round(group.Sum(x => x.LengthMeters), 0),
                    ["width_m"] = Round(group.Average(x => x.WidthMeters)),
                    ["ids"] = new JArray(group.OrderByDescending(x => x.LengthMeters).Take(5).Select(x => x.Id)),
                };
                if (group.Any(x => x.Closed))
                    item["ring"] = true;
                list.Add(item);
            }
            return list;
        }

        static object GisImport(JObject args)
        {
            lock (GisLock)
            {
                string place = (string)args["place"], file = (string)args["file"], url = (string)args["url"], query = (string)args["overpass_query"];
                bool hasArea = args["bbox"] != null || args["center"] != null || !string.IsNullOrEmpty(place);
                int given = new[] { hasArea, !string.IsNullOrEmpty(file), !string.IsNullOrEmpty(url), !string.IsNullOrEmpty(query) }.Count(x => x);
                if (given != 1)
                    throw new McpException("Give one source: place, center with radius_m, bbox, file, url or overpass_query.");

                //The kinds of road. Files are taken whole unless kinds are named, as their lines often carry no kind.
                List<string> kinds = (args["kinds"] as JArray)?.Select(x => ((string)x).Trim().ToLowerInvariant()).Where(x => x.Length > 0).ToList();
                bool all = kinds != null && kinds.Contains("all");
                if (kinds != null && kinds.Any(x => x != "all" && !x.All(c => char.IsLetterOrDigit(c) || c == '_')))
                    throw new McpException("kinds are highway values of OpenStreetMap, such as residential or raceway.");

                List<GisRoad> roads;
                string source;

                if (!string.IsNullOrEmpty(file))
                {
                    roads = GisSources.Load(Path.GetFullPath(file));
                    source = "file " + Path.GetFileName(file);
                    if (kinds != null && !all)
                        roads = roads.Where(x => kinds.Contains(x.Kind)).ToList();
                }
                else if (!string.IsNullOrEmpty(url))
                {
                    if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        throw new McpException("url must start with http:// or https://.");
                    roads = GisSources.Load(url);
                    source = "url " + new Uri(url).Host;
                    if (kinds != null && !all)
                        roads = roads.Where(x => kinds.Contains(x.Kind)).ToList();
                }
                else if (!string.IsNullOrEmpty(query))
                {
                    roads = GisSources.Overpass(query, (string)args["overpass_url"]);
                    source = "OpenStreetMap (Overpass query)";
                }
                else
                {
                    double[] box = args["bbox"] != null ? Numbers(args["bbox"], 4, "bbox") : null;
                    double? lat = null, lon = null;
                    double radius = (double?)args["radius_m"] ?? 0;
                    source = "OpenStreetMap";

                    if (args["center"] != null)
                    {
                        var center = Numbers(args["center"], 2, "center");
                        lat = center[0];
                        lon = center[1];
                        if (radius <= 0)
                            throw new McpException("center needs radius_m.");
                    }
                    else if (!string.IsNullOrEmpty(place))
                    {
                        GisSources.FindPlace(place, null, out double placeLat, out double placeLon, out double[] placeBox, out string found);
                        source = "OpenStreetMap: " + found;
                        if (radius > 0)
                        {
                            lat = placeLat;
                            lon = placeLon;
                        }
                        else
                            box = placeBox;
                    }

                    if (box != null)
                    {
                        if (box[0] >= box[2] || box[1] >= box[3])
                            throw new McpException("bbox is [south, west, north, east], with south below north and west below east.");
                        double diagonal = GisDataset.Distance(new GisPoint() { Lat = box[0], Lon = box[1] }, new GisPoint() { Lat = box[2], Lon = box[3] });
                        if (diagonal > 30000)
                            throw new McpException($"The area is {diagonal / 1000:0} km across, too large for one course. Give radius_m, a smaller bbox, or fewer kinds of road.");
                    }
                    else if (radius > 15000)
                        throw new McpException("radius_m is 15000 at most.");

                    roads = GisSources.Overpass(GisSources.RoadQuery(box, lat, lon, radius, all ? null : (IEnumerable<string>)kinds ?? GisSources.Drivable), (string)args["overpass_url"]);
                }

                if (roads.Count == 0)
                    throw new McpException("The source has no roads (lines) of the kinds asked for.");

                bool append = (bool?)args["append"] == true && Gis != null && Gis.Roads.Count > 0;
                var data = append ? Gis : new GisDataset();
                if (append)
                {
                    //Without the ways that are there already.
                    var known = new HashSet<string>(data.Roads.Select(x => x.Points.Count + ":" + x.Points[0].Key + ":" + x.Points[x.Points.Count - 1].Key));
                    roads = roads.Where(x => !known.Contains(x.Points.Count + ":" + x.Points[0].Key + ":" + x.Points[x.Points.Count - 1].Key)).ToList();
                }
                data.Roads.AddRange(roads);
                data.Sources.Add(source);
                if (!append)
                    data.CenterOrigin();

                //Heights.
                string elevation = ((string)args["elevation"] ?? "none").Trim().ToLowerInvariant();
                JObject result;
                int looked = 0;
                string service = null;
                if (elevation == "none")
                {
                    foreach (var point in roads.SelectMany(x => x.Points))
                        point.Ele = null;
                }
                else if (elevation == "service")
                {
                    Gis = data; //Keep the roads even if the service fails.
                    looked = GisSources.FetchElevation(data, (string)args["elevation_url"], (int?)args["max_elevation_points"] ?? 5000, out service);
                    GisMesh.SmoothElevation(data, 3);
                }
                else if (elevation == "source")
                {
                    if (!roads.SelectMany(x => x.Points).All(x => x.Ele.HasValue))
                        throw new McpException("Not every point of the source has a height. Use elevation service or none.");
                }
                else
                    throw new McpException("elevation is none, source or service.");

                Gis = data;
                result = GisSummary(data);
                result["added_ways"] = roads.Count;
                if (looked > 0)
                {
                    result["heights_looked_up"] = looked;
                    result["elevation_service"] = new Uri(service).Host;
                }
                return result;
            }
        }

        static object GisListRoads(JObject args)
        {
            lock (GisLock)
            {
                var data = GisData();
                IEnumerable<GisRoad> roads = data.Roads;
                string search = (string)args["search"], kind = (string)args["kind"];
                if (!string.IsNullOrEmpty(search))
                    roads = roads.Where(x => x.Name.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);
                if (!string.IsNullOrEmpty(kind))
                    roads = roads.Where(x => x.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase));

                var list = roads.ToList();
                return new JObject() { ["ways"] = list.Count, ["roads"] = RoadList(list, (int?)args["limit"] ?? 50) };
            }
        }

        //The route the arguments describe, or null if they describe none.
        static GisRoute ReadRoute(GisDataset data, JObject args)
        {
            string road = args["road"]?.ToString();
            if (!string.IsNullOrWhiteSpace(road))
            {
                List<GisRoad> roads = null;
                if (long.TryParse(road.Trim(), out long id))
                    roads = data.Roads.Where(x => x.Id == id).ToList();
                if (roads == null || roads.Count == 0)
                    roads = data.Roads.Where(x => x.Name.Equals(road.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (roads.Count == 0)
                    roads = data.Roads.Where(x => x.Name.IndexOf(road.Trim(), StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (roads.Count == 0)
                    throw new McpException($"No imported road '{road}'. See gis_list_roads.");
                return GisRouter.Along(roads);
            }

            if (args["waypoints"] is JArray waypoints)
            {
                var points = waypoints.Select((x, i) =>
                {
                    var pair = Numbers(x, 2, $"waypoints[{i}]");
                    return new GisPoint() { Lat = pair[0], Lon = pair[1] };
                }).ToList();
                return GisRouter.Through(data, points, (bool?)args["closed"] == true);
            }
            return null;
        }

        static JObject RouteInfo(GisDataset data, GisRoute route)
        {
            var first = route.Points[0];
            var last = route.Points[route.Points.Count - 1];
            return new JObject()
            {
                ["length_m"] = Round(route.LengthMeters, 0),
                ["points"] = route.Points.Count,
                ["closed"] = route.Closed,
                ["start"] = new JArray(first.Lat, first.Lon),
                ["end"] = new JArray(last.Lat, last.Lon),
                ["width_m"] = Round(route.Widths.Average()),
            };
        }

        static object GisRouteInfo(JObject args)
        {
            lock (GisLock)
            {
                var data = GisData();
                var route = ReadRoute(data, args) ?? throw new McpException("Give road or waypoints.");
                var info = RouteInfo(data, route);
                if (!route.Closed)
                    info["hint"] = "The route is not a circuit: its end is not its start. A race then needs a course with sections in place of laps, or waypoints with closed true.";
                return info;
            }
        }

        /// <summary>
        /// What the tools that make a model have in common: the roads to make, the route, where to write, and the scale and origin of the course.
        /// </summary>
        static List<GisRoad> ReadExport(GisDataset data, JObject args, out GisRoute route, out string folder, out string name)
        {
            double units = (double?)args["units_per_meter"] ?? 20;
            double widthScale = (double?)args["width_scale"] ?? 2.5;
            double elevationScale = (double?)args["elevation_scale"] ?? 1;
            if (units <= 0 || units > 1000 || widthScale <= 0 || widthScale > 50)
                throw new McpException("units_per_meter and width_scale must be above 0.");

            name = (string)args["name"] ?? "gis_course";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Length == 0)
                throw new McpException("name is not a file name.");
            folder = Path.GetFullPath((string)args["out_dir"]);

            route = ReadRoute(data, args);
            IEnumerable<GisRoad> roads = data.Roads;
            if (args["kinds"] is JArray kinds)
            {
                var wanted = kinds.Select(x => ((string)x).ToLowerInvariant()).ToList();
                roads = roads.Where(x => wanted.Contains(x.Kind));
            }

            //The origin, before anything is measured in the course.
            string origin = ((string)args["origin"] ?? (route != null ? "route_start" : "center")).Trim().ToLowerInvariant();
            if (origin == "route_start")
            {
                if (route == null)
                    throw new McpException("origin route_start needs a route.");
                data.OriginLat = route.Points[0].Lat;
                data.OriginLon = route.Points[0].Lon;
            }
            else if (origin == "center")
                data.CenterOrigin();
            else
                throw new McpException("origin is center or route_start.");

            if (args["corridor_m"] != null)
            {
                if (route == null)
                    throw new McpException("corridor_m needs a route.");
                var way = route; //A lambda cannot take an out parameter.
                double corridor = Math.Max(0, (double)args["corridor_m"]);

                //The route itself, and the roads near it.
                var onRoute = new HashSet<long>(way.Points.Select(x => x.Key));
                var dense = GisRouter.Resample(way, 15).Points.Select(x => { data.Project(x, out double px, out double pz); return new[] { px, pz }; }).ToList();
                roads = roads.Where(road =>
                {
                    int shared = road.Points.Count(p => onRoute.Contains(p.Key));
                    if (shared >= 2)
                        return true;
                    if (corridor <= 0)
                        return false;
                    return road.Points.Any(p =>
                    {
                        data.Project(p, out double px, out double pz);
                        return dense.Any(d => (d[0] - px) * (d[0] - px) + (d[1] - pz) * (d[1] - pz) <= corridor * corridor);
                    });
                });
            }

            var selected = roads.ToList();
            if (selected.Count == 0)
                throw new McpException("No roads are left to make a model of.");

            data.UnitsPerMeter = units;
            data.WidthScale = widthScale;
            data.ElevationScale = elevationScale;
            return selected;
        }

        static object GisExportModel(JObject args)
        {
            lock (GisLock)
            {
                var data = GisData();
                var selected = ReadExport(data, args, out var route, out string folder, out string name);
                var parts = GisMesh.Build(data, selected, (bool?)args["ground"] != false, (double?)args["ground_margin_m"] ?? 50);
                if (parts.Count == 0)
                    throw new McpException("The roads gave no triangles.");

                Directory.CreateDirectory(folder);
                string dae = Path.Combine(folder, name + ".dae");
                GisMesh.WriteDae(dae, parts);

                var all = parts.SelectMany(x => x.Positions).ToList();
                var result = new JObject()
                {
                    ["model"] = dae,
                    ["ways"] = selected.Count,
                    ["points"] = all.Count,
                    ["triangles"] = parts.Sum(x => x.Indices.Count / 3),
                    ["materials"] = new JArray(parts.Select(x => x.Material)),
                    ["textures"] = new JArray(parts.Select(x => x.Material).Distinct().Select(x => Path.Combine(folder, "gis_" + x.ToLowerInvariant() + ".png"))),
                    ["bounds_min"] = new JArray(Round(all.Min(p => p[0])), Round(all.Min(p => p[1])), Round(all.Min(p => p[2]))),
                    ["bounds_max"] = new JArray(Round(all.Max(p => p[0])), Round(all.Max(p => p[1])), Round(all.Max(p => p[2]))),
                    ["units_per_meter"] = data.UnitsPerMeter,
                    ["width_scale"] = data.WidthScale,
                    ["origin"] = new JArray(data.OriginLat, data.OriginLon),
                    ["flat"] = !selected.SelectMany(x => x.Points).All(x => x.Ele.HasValue),
                    ["next"] = "new_file with model_path = model; import_textures with files = textures; import_collision with path = model; gis_add_route_paths.",
                };
                if (route != null)
                    result["route"] = RouteInfo(data, route);
                return result;
            }
        }

        static object GisAddRoutePaths(JObject args)
        {
            //This runs on the UI thread: an import that downloads must not freeze the editor.
            if (!System.Threading.Monitor.TryEnter(GisLock, 1000))
                throw new McpException("An import or export of GIS data is still running. Try again when it is done.");
            try
            {
                var data = GisData();
                var route = ReadRoute(data, args) ?? throw new McpException("Give road or waypoints.");
                CourseInMapMode();

                double spacing = (double?)args["spacing_m"] ?? 40;
                if (spacing < 2)
                    throw new McpException("spacing_m is 2 at least.");

                var even = GisRouter.Resample(route, spacing);
                if ((bool?)args["reverse"] == true)
                {
                    even.Points.Reverse();
                    even.Widths.Reverse();
                }

                //Without the heights of the model the paths stay on the ground.
                var places = even.Points.Select(x => data.ToCourse(x)).ToList();
                int count = places.Count;

                //The direction of travel at each point, as a turn around the vertical axis.
                var headings = new double[count];
                for (int i = 0; i < count; i++)
                {
                    var a = places[even.Closed ? (i + count - 1) % count : Math.Max(0, i - 1)];
                    var b = places[even.Closed ? (i + 1) % count : Math.Min(count - 1, i + 1)];
                    headings[i] = Math.Atan2(b[0] - a[0], b[2] - a[2]) * 180 / Math.PI;
                }

                var tools = (args["tools"] as JArray)?.Select(x => (string)x).ToList() ?? new List<string>() { "Lap Paths", "Enemy Paths", "Item Paths" };
                var made = new JObject();
                int every = Math.Max(2, count / 12);
                foreach (string tool in tools)
                {
                    bool lap = tool.IndexOf("lap", StringComparison.OrdinalIgnoreCase) >= 0;
                    var points = new JArray();
                    for (int i = 0; i < count; i++)
                    {
                        var position = new JArray(Round(places[i][0], 2), Round(places[i][1], 2), Round(places[i][2], 2));
                        if (!lap)
                        {
                            points.Add(position);
                            continue;
                        }

                        //A checkpoint reaches across the road and some way beyond its edges.
                        double width = Math.Max(even.Widths[i] * data.WidthScale * data.UnitsPerMeter * 2, 400);
                        points.Add(new JObject()
                        {
                            ["position"] = position,
                            ["scale"] = new JArray(Round(width), 600, 25),
                            ["rotation"] = new JArray(0, Round(headings[i], 2), 0),
                            //The first point counts the laps. Numbered ones after it, from 1, must be passed for a lap to count.
                            ["properties"] = i == 0 ? new JObject() { ["LapCheck"] = 0 }
                                : i % every == 0 && i + every / 2 < count ? new JObject() { ["CheckPoint"] = i / every } : new JObject(),
                        });
                    }

                    var added = (JObject)AddPath(new JObject() { ["tool"] = tool, ["points"] = points, ["closed"] = even.Closed });
                    made[(string)added["tool"]] = (added["points"] as JArray)?.Count ?? 0;
                }

                var result = RouteInfo(data, route);
                result["paths"] = made;
                result["point_spacing_m"] = Round(route.LengthMeters / Math.Max(1, count - (even.Closed ? 0 : 1)));

                if ((bool?)args["place_start"] != false)
                {
                    //The start object of the course: the grid the karts line up on.
                    var start = AllNodes().Select(x => x.Key).FirstOrDefault(x => HeaderOf(x) == "Start" && FindRender(x) != null);
                    var transform = start == null ? null : TransformOf(FindRender(start));
                    if (transform != null)
                    {
                        transform.Position = new OpenTK.Vector3((float)places[0][0], (float)places[0][1], (float)places[0][2]);
                        transform.RotationEulerDegrees = new OpenTK.Vector3(0, (float)headings[0], 0);
                        transform.UpdateMatrix(true);
                        result["start_placed"] = new JArray(Round(places[0][0]), Round(places[0][1]), Round(places[0][2]));
                    }
                    else
                        result["start_placed"] = false;
                }

                UpdateViewport();
                return result;
            }
            finally
            {
                System.Threading.Monitor.Exit(GisLock);
            }
        }
    }
}
