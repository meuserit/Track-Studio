using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace TrackStudio.Mcp.Gis
{
    public enum GeoSurfaceKind { Ground, Wall, Roof }

    /// <summary>A flat face of a building: its outline, then its holes, as x, y and height in the coordinates of the source.</summary>
    public class GeoSurface
    {
        public string Id;
        public GeoSurfaceKind Kind;
        public List<List<double[]>> Rings = new List<List<double[]>>();
    }

    public class GeoBuilding
    {
        public string Id;
        public int Epsg;
        public List<GeoSurface> Surfaces = new List<GeoSurface>();
        /// <summary>False for buildings of OpenStreetMap, which are drawn from height 0 and have to be put on the ground.</summary>
        public bool HasGroundHeight = true;

        public double Lowest => Surfaces.SelectMany(x => x.Rings).SelectMany(x => x).Min(p => p[2]);

        /// <summary>The outline on the ground, or what comes closest to it.</summary>
        public List<double[]> Footprint()
        {
            var ground = Surfaces.Where(x => x.Kind == GeoSurfaceKind.Ground).ToList();
            if (ground.Count == 0)
                ground = Surfaces.Where(x => x.Kind == GeoSurfaceKind.Roof).ToList();
            return (ground.Count > 0 ? ground : Surfaces).SelectMany(x => x.Rings[0]).ToList();
        }
    }

    /// <summary>
    /// Reads buildings from CityGML (LoD1, LoD2) and from OpenStreetMap, and cuts their faces into triangles.
    /// </summary>
    public static class GeoBuildings
    {
        /// <summary>
        /// The buildings of a CityGML file, or of a ZIP of these.
        /// </summary>
        public static List<GeoBuilding> ReadCityGml(byte[] body, int epsg)
        {
            var buildings = new List<GeoBuilding>();
            if (GeoServices.IsZip(body))
            {
                foreach (var (_, data) in GeoServices.Unzip(body, ".gml", ".xml", ".citygml"))
                    buildings.AddRange(ReadCityGml(data, epsg));
                return buildings;
            }

            var settings = new XmlReaderSettings() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using (var reader = XmlReader.Create(new MemoryStream(body), settings))
            {
                reader.MoveToContent();
                while (!reader.EOF)
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Building")
                    {
                        var building = Parse((XElement)XNode.ReadFrom(reader), epsg);
                        if (building.Surfaces.Count > 0)
                            buildings.Add(building);
                    }
                    else
                        reader.Read();
                }
            }
            return buildings;
        }

        static string IdOf(XElement element) => element.Attributes().FirstOrDefault(x => x.Name.LocalName == "id")?.Value ?? "";

        static GeoBuilding Parse(XElement element, int epsg)
        {
            var building = new GeoBuilding() { Id = IdOf(element), Epsg = epsg };
            foreach (var face in element.Descendants())
            {
                GeoSurfaceKind kind;
                switch (face.Name.LocalName)
                {
                    case "GroundSurface": kind = GeoSurfaceKind.Ground; break;
                    case "WallSurface": kind = GeoSurfaceKind.Wall; break;
                    case "RoofSurface": kind = GeoSurfaceKind.Roof; break;
                    default: continue;
                }
                foreach (var polygon in face.Descendants().Where(x => x.Name.LocalName == "Polygon"))
                    Add(building, polygon, kind);
            }

            //A block without named faces (LoD1): what a face is shows in how it lies.
            if (building.Surfaces.Count == 0)
            {
                foreach (var polygon in element.Descendants().Where(x => x.Name.LocalName == "Polygon"))
                    Add(building, polygon, null);
            }
            return building;
        }

        static void Add(GeoBuilding building, XElement polygon, GeoSurfaceKind? kind)
        {
            var surface = new GeoSurface() { Id = IdOf(polygon) };
            foreach (var ring in polygon.Descendants().Where(x => x.Name.LocalName == "LinearRing"))
            {
                var numbers = new List<double>();
                foreach (var list in ring.Descendants().Where(x => x.Name.LocalName == "posList" || x.Name.LocalName == "pos"))
                    foreach (string part in list.Value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries))
                        numbers.Add(double.Parse(part, NumberStyles.Float, CultureInfo.InvariantCulture));
                var points = new List<double[]>();
                for (int i = 0; i + 2 < numbers.Count; i += 3)
                {
                    var point = new[] { numbers[i], numbers[i + 1], numbers[i + 2] };
                    if (points.Count == 0 || !Same(points[points.Count - 1], point))
                        points.Add(point);
                }
                if (points.Count > 1 && Same(points[0], points[points.Count - 1]))
                    points.RemoveAt(points.Count - 1);
                if (points.Count >= 3)
                    surface.Rings.Add(points);
                else if (surface.Rings.Count == 0)
                    return;
            }
            if (surface.Rings.Count == 0)
                return;
            if (kind == null)
            {
                var n = Normal(surface.Rings[0]);
                kind = Math.Abs(n[2]) < 0.3 ? GeoSurfaceKind.Wall : n[2] > 0 ? GeoSurfaceKind.Roof : GeoSurfaceKind.Ground;
            }
            surface.Kind = kind.Value;
            building.Surfaces.Add(surface);
        }

        static bool Same(double[] a, double[] b) => Math.Abs(a[0] - b[0]) < 1e-3 && Math.Abs(a[1] - b[1]) < 1e-3 && Math.Abs(a[2] - b[2]) < 1e-3;

        #region OpenStreetMap

        /// <summary>
        /// The buildings of OpenStreetMap in a box: their outlines, as high as their tags say, with flat roofs. In UTM.
        /// </summary>
        public static List<GeoBuilding> FromOpenStreetMap(double south, double west, double north, double east)
        {
            string box = $"({GisSources.Number(south)},{GisSources.Number(west)},{GisSources.Number(north)},{GisSources.Number(east)})";
            string query = $"[out:json][timeout:90];(way[building]{box};relation[building]{box};);out geom;";
            int zone = (int)Math.Floor((west + 180) / 6) + 1;
            int epsg = (south < 0 ? 32700 : 32600) + zone;

            var buildings = new List<GeoBuilding>();
            foreach (var element in (JArray)GisSources.AskOverpass(query, null)["elements"])
            {
                var tags = element["tags"] as JObject;
                double height = Metres((string)tags?["height"]) ?? (Metres((string)tags?["building:levels"]) * 3.2 + 1.5) ?? Usual((string)tags?["building"]);
                double from = Metres((string)tags?["min_height"]) ?? 0;
                if (height <= from + 0.5 || height > 900)
                    continue;

                var lines = element["geometry"] is JArray own ? new List<JArray>() { own }
                    : (element["members"] as JArray)?.Where(x => (string)x["role"] == "outer" && x["geometry"] is JArray).Select(x => (JArray)x["geometry"]).ToList() ?? new List<JArray>();
                foreach (var line in lines)
                {
                    var ring = new List<double[]>();
                    foreach (var point in line)
                    {
                        if (point.Type != JTokenType.Object)
                            continue;
                        GeoProjection.Forward(epsg, (double)point["lat"], (double)point["lon"], out double x, out double y);
                        ring.Add(new[] { x, y, 0.0 });
                    }
                    if (ring.Count < 4 || !Same(ring[0], ring[ring.Count - 1]))
                        continue; //An outline in pieces.
                    ring.RemoveAt(ring.Count - 1);
                    if (Normal(ring)[2] < 0)
                        ring.Reverse();

                    var building = new GeoBuilding() { Id = "osm" + element["id"], Epsg = epsg, HasGroundHeight = false };
                    building.Surfaces.Add(new GeoSurface() { Kind = GeoSurfaceKind.Ground, Rings = { Enumerable.Reverse(ring).Select(p => new[] { p[0], p[1], from }).ToList() } });
                    building.Surfaces.Add(new GeoSurface() { Kind = GeoSurfaceKind.Roof, Rings = { ring.Select(p => new[] { p[0], p[1], height }).ToList() } });
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var a = ring[i];
                        var b = ring[(i + 1) % ring.Count];
                        building.Surfaces.Add(new GeoSurface()
                        {
                            Kind = GeoSurfaceKind.Wall,
                            Rings = { new List<double[]>() { new[] { a[0], a[1], from }, new[] { b[0], b[1], from }, new[] { b[0], b[1], height }, new[] { a[0], a[1], height } } },
                        });
                    }
                    buildings.Add(building);
                }
            }
            return buildings;
        }

        static double? Metres(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            string number = new string(text.Trim().TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
            return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : (double?)null;
        }

        static double Usual(string kind)
        {
            switch (kind)
            {
                case "garage": case "garages": case "shed": case "hut": case "carport": case "roof": case "kiosk": return 3;
                case "church": case "cathedral": return 18;
                case "apartments": case "office": case "hotel": return 14;
                case "industrial": case "warehouse": case "retail": case "commercial": case "grandstand": return 9;
                default: return 7;
            }
        }

        #endregion

        #region Triangles

        public static double[] Normal(List<double[]> ring)
        {
            double x = 0, y = 0, z = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                var a = ring[i];
                var b = ring[(i + 1) % ring.Count];
                x += (a[1] - b[1]) * (a[2] + b[2]);
                y += (a[2] - b[2]) * (a[0] + b[0]);
                z += (a[0] - b[0]) * (a[1] + b[1]);
            }
            double length = Math.Sqrt(x * x + y * y + z * z);
            return length < 1e-12 ? new double[3] : new[] { x / length, y / length, z / length };
        }

        /// <summary>
        /// Cuts a face into triangles, by cutting off ears. The indices count through all rings; the triangles turn as the outline does.
        /// </summary>
        public static List<int> Triangulate(List<List<double[]>> rings)
        {
            var result = new List<int>();
            var origin = rings[0][0];
            //Near the origin: with coordinates in the millions the normal would drown in rounding.
            var local = rings.Select(r => r.Select(p => new[] { p[0] - origin[0], p[1] - origin[1], p[2] - origin[2] }).ToList()).ToList();
            var n = Normal(local[0]);
            if (n[0] == 0 && n[1] == 0 && n[2] == 0)
                return result;

            //Two directions in the face, so that the outline turns left.
            var u = Math.Abs(n[2]) < 0.9 ? Unit(-n[1], n[0], 0) : Unit(n[2], 0, -n[0]);
            var v = new[] { n[1] * u[2] - n[2] * u[1], n[2] * u[0] - n[0] * u[2], n[0] * u[1] - n[1] * u[0] };
            var flat = local.SelectMany(r => r).Select(p => new[] { p[0] * u[0] + p[1] * u[1] + p[2] * u[2], p[0] * v[0] + p[1] * v[1] + p[2] * v[2] }).ToList();

            var loop = Enumerable.Range(0, rings[0].Count).ToList();
            int start = loop.Count;
            var holes = new List<List<int>>();
            foreach (var hole in rings.Skip(1))
            {
                var indices = Enumerable.Range(start, hole.Count).ToList();
                start += hole.Count;
                if (Area(indices.Select(i => flat[i]).ToList()) > 0)
                    indices.Reverse();
                holes.Add(indices);
            }

            //Join each hole to the outline with a cut that crosses nothing.
            foreach (var hole in holes.OrderByDescending(h => h.Max(i => flat[i][0])))
            {
                int bestLoop = -1, bestHole = -1;
                double best = double.MaxValue;
                for (int i = 0; i < loop.Count; i++)
                    for (int j = 0; j < hole.Count; j++)
                    {
                        double d = Sq(flat[loop[i]][0] - flat[hole[j]][0]) + Sq(flat[loop[i]][1] - flat[hole[j]][1]);
                        if (d < best && Clear(flat, flat[loop[i]], flat[hole[j]], loop) && Clear(flat, flat[loop[i]], flat[hole[j]], hole))
                        {
                            best = d; bestLoop = i; bestHole = j;
                        }
                    }
                if (bestLoop < 0)
                    continue;
                var way = hole.Skip(bestHole).Concat(hole.Take(bestHole + 1)).ToList();
                way.Add(loop[bestLoop]);
                loop.InsertRange(bestLoop + 1, way);
            }

            int guard = 0;
            for (int i = 0; loop.Count > 3 && guard <= loop.Count;)
            {
                int a = loop[(i + loop.Count - 1) % loop.Count], b = loop[i % loop.Count], c = loop[(i + 1) % loop.Count];
                double turn = Cross(flat[a], flat[b], flat[c]);
                bool ear = turn > 1e-9;
                for (int k = 0; ear && k < loop.Count; k++)
                {
                    var p = flat[loop[k]];
                    if (Near(p, flat[a]) || Near(p, flat[b]) || Near(p, flat[c]))
                        continue;
                    ear = !(Cross(flat[a], flat[b], p) >= -1e-9 && Cross(flat[b], flat[c], p) >= -1e-9 && Cross(flat[c], flat[a], p) >= -1e-9);
                }
                if (ear || Math.Abs(turn) <= 1e-9)
                {
                    if (ear) { result.Add(a); result.Add(b); result.Add(c); }
                    loop.RemoveAt(i % loop.Count);
                    guard = 0;
                    i = loop.Count == 0 ? 0 : i % loop.Count;
                }
                else
                {
                    i = (i + 1) % loop.Count;
                    guard++;
                }
            }
            if (loop.Count == 3 && Cross(flat[loop[0]], flat[loop[1]], flat[loop[2]]) > 1e-9)
                result.AddRange(loop);
            return result;
        }

        static double[] Unit(double x, double y, double z)
        {
            double length = Math.Sqrt(x * x + y * y + z * z);
            return new[] { x / length, y / length, z / length };
        }

        static double Sq(double value) => value * value;
        static bool Near(double[] a, double[] b) => Math.Abs(a[0] - b[0]) < 1e-6 && Math.Abs(a[1] - b[1]) < 1e-6;
        static double Cross(double[] a, double[] b, double[] c) => (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]);

        static double Area(List<double[]> ring)
        {
            double area = 0;
            for (int i = 0; i < ring.Count; i++)
                area += ring[i][0] * ring[(i + 1) % ring.Count][1] - ring[(i + 1) % ring.Count][0] * ring[i][1];
            return area / 2;
        }

        static bool Clear(List<double[]> flat, double[] a, double[] b, List<int> loop)
        {
            for (int i = 0; i < loop.Count; i++)
            {
                var c = flat[loop[i]];
                var d = flat[loop[(i + 1) % loop.Count]];
                if (Cross(a, b, c) * Cross(a, b, d) < -1e-12 && Cross(c, d, a) * Cross(c, d, b) < -1e-12)
                    return false;
            }
            return true;
        }

        #endregion
    }
}
