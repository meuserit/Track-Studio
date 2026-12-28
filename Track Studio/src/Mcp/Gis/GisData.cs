using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TrackStudio.Mcp.Gis
{
    /// <summary>
    /// A point of a road, in geographic coordinates.
    /// </summary>
    public class GisPoint
    {
        public double Lat;
        public double Lon;
        /// <summary>Height above sea level in metres, if the source or an elevation service gave one.</summary>
        public double? Ele;

        /// <summary>
        /// Points at the same place share this key, which is how roads connect.
        /// </summary>
        public long Key => ((long)Math.Round((Lat + 90) * 1e7) << 32) | (long)Math.Round((Lon + 180) * 1e7);
    }

    /// <summary>
    /// One line of the data: a way of OpenStreetMap, a line of a GeoJSON or KML file, a track of a GPX file.
    /// </summary>
    public class GisRoad
    {
        public long Id;
        public string Name = "";
        /// <summary>The highway value of OpenStreetMap (residential, primary, raceway ...), or the kind of the file (gpx, line).</summary>
        public string Kind = "";
        public Dictionary<string, string> Tags = new Dictionary<string, string>();
        public List<GisPoint> Points = new List<GisPoint>();

        public bool Closed => Points.Count > 2 && Points[0].Key == Points[Points.Count - 1].Key;

        public double LengthMeters
        {
            get
            {
                double length = 0;
                for (int i = 1; i < Points.Count; i++)
                    length += GisDataset.Distance(Points[i - 1], Points[i]);
                return length;
            }
        }

        /// <summary>
        /// The width of the road in metres: its width tag, else its lanes, else what is usual for its kind.
        /// </summary>
        public double WidthMeters
        {
            get
            {
                if (Tags.TryGetValue("width", out string width))
                {
                    string number = new string(width.Trim().TakeWhile(c => char.IsDigit(c) || c == '.' || c == ',').ToArray()).Replace(',', '.');
                    if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double metres) && metres > 0.5 && metres < 100)
                        return metres;
                }
                if (Tags.TryGetValue("lanes", out string lanes) && int.TryParse(lanes.Trim(), out int count) && count > 0 && count < 20)
                    return count * 3.5;

                string kind = Kind.EndsWith("_link") ? Kind.Substring(0, Kind.Length - 5) : Kind;
                double usual;
                switch (kind)
                {
                    case "motorway": usual = 11; break;
                    case "trunk": usual = 10; break;
                    case "raceway": usual = 12; break;
                    case "primary": usual = 9; break;
                    case "secondary": usual = 8; break;
                    case "tertiary": usual = 7; break;
                    case "unclassified":
                    case "residential":
                    case "road": usual = 6; break;
                    case "living_street":
                    case "pedestrian": usual = 5; break;
                    case "service": usual = 4; break;
                    case "track": usual = 3; break;
                    case "footway":
                    case "path":
                    case "cycleway":
                    case "bridleway":
                    case "steps": usual = 2.5; break;
                    default: usual = 6; break;
                }
                return Kind.EndsWith("_link") ? usual * 0.7 : usual;
            }
        }
    }

    /// <summary>
    /// The roads that were imported, and how they map to the course.
    /// </summary>
    public class GisDataset
    {
        public List<GisRoad> Roads = new List<GisRoad>();
        public List<string> Sources = new List<string>();

        //The place that becomes the origin of the course.
        public double OriginLat;
        public double OriginLon;
        //Set by the model export, so that paths made later lie on the model.
        public double UnitsPerMeter = 20;
        public double WidthScale = 2.5;
        public double ElevationScale = 1;
        public double ElevationBase;

        public bool HasElevation => Roads.Any(x => x.Points.Any(p => p.Ele.HasValue));

        public void Bounds(out double south, out double west, out double north, out double east)
        {
            south = west = double.MaxValue;
            north = east = double.MinValue;
            foreach (var point in Roads.SelectMany(x => x.Points))
            {
                south = Math.Min(south, point.Lat);
                north = Math.Max(north, point.Lat);
                west = Math.Min(west, point.Lon);
                east = Math.Max(east, point.Lon);
            }
        }

        public void CenterOrigin()
        {
            if (Roads.Count == 0)
                return;
            Bounds(out double south, out double west, out double north, out double east);
            OriginLat = (south + north) / 2;
            OriginLon = (west + east) / 2;
        }

        /// <summary>
        /// Metres east (x) and south (z) of the origin. North is -z, so the map is not mirrored seen from above.
        /// </summary>
        public void Project(GisPoint point, out double x, out double z)
        {
            const double EARTH = 6378137.0;
            double lat0 = OriginLat * Math.PI / 180;
            x = (point.Lon - OriginLon) * Math.PI / 180 * EARTH * Math.Cos(lat0);
            z = -(point.Lat - OriginLat) * Math.PI / 180 * EARTH;
        }

        /// <summary>
        /// The place of a point in the course, in game units.
        /// </summary>
        public double[] ToCourse(GisPoint point)
        {
            Project(point, out double x, out double z);
            double y = point.Ele.HasValue ? (point.Ele.Value - ElevationBase) * ElevationScale : 0;
            return new[] { x * UnitsPerMeter, y * UnitsPerMeter, z * UnitsPerMeter };
        }

        /// <summary>
        /// The place that lies so many metres east (x) and south (z) of the origin.
        /// </summary>
        public GisPoint Unproject(double x, double z)
        {
            const double EARTH = 6378137.0;
            return new GisPoint()
            {
                Lat = OriginLat - z / EARTH * 180 / Math.PI,
                Lon = OriginLon + x / (EARTH * Math.Cos(OriginLat * Math.PI / 180)) * 180 / Math.PI,
            };
        }

        /// <summary>
        /// Adds points to the roads until none are further apart than this, so the roads can follow the land.
        /// </summary>
        public void Densify(double metres)
        {
            foreach (var road in Roads)
            {
                var points = new List<GisPoint>();
                for (int i = 0; i < road.Points.Count; i++)
                {
                    if (i > 0)
                    {
                        var a = road.Points[i - 1];
                        var b = road.Points[i];
                        int parts = (int)Math.Ceiling(Distance(a, b) / metres - 0.01);
                        for (int k = 1; k < parts; k++)
                            points.Add(new GisPoint() { Lat = a.Lat + (b.Lat - a.Lat) * k / parts, Lon = a.Lon + (b.Lon - a.Lon) * k / parts });
                    }
                    points.Add(road.Points[i]);
                }
                road.Points = points;
            }
        }

        public static double Distance(GisPoint a, GisPoint b)
        {
            const double EARTH = 6371008.8;
            double lat1 = a.Lat * Math.PI / 180, lat2 = b.Lat * Math.PI / 180;
            double dLat = lat2 - lat1, dLon = (b.Lon - a.Lon) * Math.PI / 180;
            double h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(lat1) * Math.Cos(lat2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            return 2 * EARTH * Math.Asin(Math.Min(1, Math.Sqrt(h)));
        }
    }

    /// <summary>
    /// A way along the roads.
    /// </summary>
    public class GisRoute
    {
        public List<GisPoint> Points = new List<GisPoint>();
        /// <summary>The width of the road at each point, in metres.</summary>
        public List<double> Widths = new List<double>();
        public bool Closed;

        public double LengthMeters
        {
            get
            {
                double length = 0;
                for (int i = 1; i < Points.Count; i++)
                    length += GisDataset.Distance(Points[i - 1], Points[i]);
                if (Closed && Points.Count > 1)
                    length += GisDataset.Distance(Points[Points.Count - 1], Points[0]);
                return length;
            }
        }
    }

    /// <summary>
    /// Finds ways along the roads: the roads are a graph, joined where they share a point.
    /// </summary>
    public static class GisRouter
    {
        class Edge
        {
            public long To;
            public double Length;
            public GisRoad Road;
        }

        static Dictionary<long, List<Edge>> Graph(IEnumerable<GisRoad> roads, Dictionary<long, GisPoint> points)
        {
            var graph = new Dictionary<long, List<Edge>>();
            foreach (var road in roads)
            {
                for (int i = 0; i < road.Points.Count; i++)
                {
                    long key = road.Points[i].Key;
                    points[key] = road.Points[i];
                    if (!graph.ContainsKey(key))
                        graph[key] = new List<Edge>();
                    if (i == 0)
                        continue;

                    long previous = road.Points[i - 1].Key;
                    if (previous == key)
                        continue;
                    double length = GisDataset.Distance(road.Points[i - 1], road.Points[i]);
                    graph[previous].Add(new Edge() { To = key, Length = length, Road = road });
                    graph[key].Add(new Edge() { To = previous, Length = length, Road = road });
                }
            }
            return graph;
        }

        //Shortest ways from one point to all others.
        static void Dijkstra(Dictionary<long, List<Edge>> graph, long start, out Dictionary<long, double> distance, out Dictionary<long, long> from)
        {
            distance = new Dictionary<long, double>() { [start] = 0 };
            from = new Dictionary<long, long>();
            var queue = new PriorityQueue<long, double>();
            queue.Enqueue(start, 0);
            var done = new HashSet<long>();

            while (queue.TryDequeue(out long node, out double length))
            {
                if (!done.Add(node))
                    continue;
                foreach (var edge in graph[node])
                {
                    double next = length + edge.Length;
                    if (!distance.TryGetValue(edge.To, out double known) || next < known)
                    {
                        distance[edge.To] = next;
                        from[edge.To] = node;
                        queue.Enqueue(edge.To, next);
                    }
                }
            }
        }

        static List<long> PathTo(Dictionary<long, long> from, long start, long end)
        {
            var path = new List<long>() { end };
            while (path[path.Count - 1] != start)
                path.Add(from[path[path.Count - 1]]);
            path.Reverse();
            return path;
        }

        static GisRoute ToRoute(List<long> keys, Dictionary<long, List<Edge>> graph, Dictionary<long, GisPoint> points)
        {
            var route = new GisRoute();
            for (int i = 0; i < keys.Count; i++)
            {
                route.Points.Add(points[keys[i]]);

                //The width of the road that leads on from here, or that led here at the end.
                long other = i + 1 < keys.Count ? keys[i + 1] : (i > 0 ? keys[i - 1] : keys[i]);
                var edge = graph[keys[i]].FirstOrDefault(x => x.To == other);
                route.Widths.Add(edge?.Road.WidthMeters ?? 6);
            }

            if (route.Points.Count > 2 && keys[0] == keys[keys.Count - 1])
            {
                route.Closed = true;
                route.Points.RemoveAt(route.Points.Count - 1);
                route.Widths.RemoveAt(route.Widths.Count - 1);
            }
            return route;
        }

        /// <summary>
        /// The whole of the roads given, from one end to the other, or once around if they form a ring.
        /// </summary>
        public static GisRoute Along(List<GisRoad> roads)
        {
            var points = new Dictionary<long, GisPoint>();
            var graph = Graph(roads, points);
            if (graph.Count < 2)
                throw new McpException("The road has less than two points.");

            //Work on the largest connected part.
            long seed = graph.Keys.First();
            Dijkstra(graph, seed, out var reach, out _);
            if (reach.Count < graph.Count)
            {
                var parts = new List<Dictionary<long, double>>() { reach };
                var seen = new HashSet<long>(reach.Keys);
                foreach (long key in graph.Keys)
                {
                    if (seen.Contains(key))
                        continue;
                    Dijkstra(graph, key, out var part, out _);
                    parts.Add(part);
                    foreach (long k in part.Keys)
                        seen.Add(k);
                }
                var largest = parts.OrderByDescending(x => x.Count).First();
                seed = largest.Keys.First();
            }

            Dijkstra(graph, seed, out var fromSeed, out _);
            var ends = fromSeed.Keys.Where(x => graph[x].Select(e => e.To).Distinct().Count() == 1).ToList();

            if (ends.Count == 0)
            {
                //A ring: once around, by leaving out one edge and closing the way over it.
                var first = graph[seed][0];
                var cut = graph.ToDictionary(x => x.Key, x => x.Value.ToList());
                cut[seed].RemoveAll(x => x.To == first.To);
                cut[first.To].RemoveAll(x => x.To == seed);
                Dijkstra(cut, first.To, out var around, out var back);
                if (!around.ContainsKey(seed))
                    throw new McpException("The road does not form a single ring. Give waypoints instead.");
                var ring = PathTo(back, first.To, seed);
                ring.Insert(0, seed);
                return ToRoute(ring, graph, points);
            }

            //Between the two ends that are farthest apart along the road.
            long a = ends.OrderByDescending(x => fromSeed[x]).First();
            Dijkstra(graph, a, out var fromA, out var prev);
            long b = ends.Where(x => fromA.ContainsKey(x)).OrderByDescending(x => fromA[x]).First();
            return ToRoute(PathTo(prev, a, b), graph, points);
        }

        /// <summary>
        /// The shortest way along the roads through the waypoints, in order.
        /// </summary>
        public static GisRoute Through(GisDataset data, List<GisPoint> waypoints, bool closed)
        {
            var points = new Dictionary<long, GisPoint>();
            var graph = Graph(data.Roads, points);
            if (graph.Count == 0)
                throw new McpException("No roads are imported.");

            //Each waypoint counts as the point of a road that is nearest to it.
            var stops = new List<long>();
            foreach (var waypoint in waypoints)
            {
                long nearest = 0;
                double best = double.MaxValue;
                foreach (var point in points)
                {
                    double d = GisDataset.Distance(waypoint, point.Value);
                    if (d < best)
                    {
                        best = d;
                        nearest = point.Key;
                    }
                }
                if (best > 500)
                    throw new McpException($"The waypoint {waypoint.Lat.ToString(CultureInfo.InvariantCulture)}, {waypoint.Lon.ToString(CultureInfo.InvariantCulture)} is {best:0} m from the nearest imported road.");
                if (stops.Count == 0 || stops[stops.Count - 1] != nearest)
                    stops.Add(nearest);
            }
            if (closed && stops.Count > 1 && stops[0] != stops[stops.Count - 1])
                stops.Add(stops[0]);
            if (stops.Count < 2)
                throw new McpException("A route needs two waypoints at least that lie on different points of the roads.");

            var keys = new List<long>() { stops[0] };
            for (int i = 1; i < stops.Count; i++)
            {
                Dijkstra(graph, stops[i - 1], out var distance, out var from);
                if (!distance.ContainsKey(stops[i]))
                    throw new McpException($"No way along the imported roads from waypoint {i} to waypoint {i + 1}. The roads between them may not be imported.");
                keys.AddRange(PathTo(from, stops[i - 1], stops[i]).Skip(1));
            }
            return ToRoute(keys, graph, points);
        }

        /// <summary>
        /// The route with points at even distances, which paths of the course need.
        /// </summary>
        public static GisRoute Resample(GisRoute route, double spacingMeters)
        {
            var source = route.Points.ToList();
            var widths = route.Widths.ToList();
            if (route.Closed)
            {
                source.Add(source[0]);
                widths.Add(widths[0]);
            }

            var result = new GisRoute() { Closed = route.Closed };
            double total = 0;
            for (int i = 1; i < source.Count; i++)
                total += GisDataset.Distance(source[i - 1], source[i]);
            int count = Math.Max(2, (int)Math.Round(total / spacingMeters));
            double step = total / count;

            double walked = 0, next = 0;
            int steps = route.Closed ? count : count + 1;
            for (int i = 1; i < source.Count && result.Points.Count < steps; i++)
            {
                double length = GisDataset.Distance(source[i - 1], source[i]);
                while (result.Points.Count < steps && next <= walked + length + 1e-6)
                {
                    double t = length < 1e-9 ? 0 : Math.Max(0, Math.Min(1, (next - walked) / length));
                    var a = source[i - 1];
                    var b = source[i];
                    var point = new GisPoint() { Lat = a.Lat + (b.Lat - a.Lat) * t, Lon = a.Lon + (b.Lon - a.Lon) * t };
                    if (a.Ele.HasValue && b.Ele.HasValue)
                        point.Ele = a.Ele + (b.Ele - a.Ele) * t;
                    result.Points.Add(point);
                    result.Widths.Add(widths[i - 1] + (widths[i] - widths[i - 1]) * t);
                    next += step;
                }
                walked += length;
            }
            return result;
        }
    }
}
