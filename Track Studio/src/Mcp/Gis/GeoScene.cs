using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace TrackStudio.Mcp.Gis
{
    public class GeoSceneOptions
    {
        /// <summary>auto, world or none.</summary>
        public string Terrain = "auto";
        /// <summary>auto or none.</summary>
        public string Imagery = "auto";
        /// <summary>auto, osm or none.</summary>
        public string Buildings = "auto";
        /// <summary>drawn or mesh.</summary>
        public string Facades = "drawn";
        /// <summary>The region codes, the best first, in place of a look up by place.</summary>
        public List<string> Region;
        public List<string> TerrainFiles = new List<string>(), BuildingFiles = new List<string>();
        public int FilesEpsg = 25832;
        public double Margin = 100, Grid = 10, Resolution = 0.4;
        public int TextureSize = 1024, MaxTextures = 16, MaxBuildings = 2000, MaxMeshTiles = 300;
    }

    /// <summary>
    /// Makes the land around the roads: terrain that carries the aerial image, and buildings.
    /// </summary>
    public class GeoScene
    {
        const int MAX_CELLS = 60000;
        //How far the land lies below the roads, in metres. Closer the two flicker from afar.
        const double CLEARANCE = 0.3;

        readonly GisDataset data;
        readonly List<GisRoad> roads;
        readonly GisRoute route;
        readonly GeoSceneOptions options;
        readonly List<string> codes;

        public readonly List<GisMeshPart> Parts = new List<GisMeshPart>();
        public readonly JObject Report = new JObject();
        readonly JArray used = new JArray(), warnings = new JArray();

        List<GeoRaster> rasters = new List<GeoRaster>();
        string terrainRegion;

        //A piece of road, in metres from the origin; heights in metres above the base of the course.
        class Segment
        {
            public double Ax, Az, Ay, Bx, Bz, By, Half;
            public bool OnRoute, Bridge;
        }
        List<Segment> segments;

        //The grid of the land.
        double step, minX, minZ;
        int columns, rows;
        bool[] cells;       //Which squares are made.
        double[] land;      //The height of each corner in metres above the base.

        //The aerial images.
        class Tile
        {
            public GisMeshPart Part;
            public double West, South, Size;
        }
        Dictionary<(int, int), Tile> tiles;
        double tileSize, tileWest, tileSouth;
        int tileEpsg;

        public GeoScene(GisDataset data, List<GisRoad> roads, GisRoute route, GeoSceneOptions options)
        {
            this.data = data;
            this.roads = roads;
            this.route = route;
            this.options = options;
            var middle = Middle();
            codes = options.Region ?? GeoServices.Locate(middle.Lat, middle.Lon);
            Report["region"] = new JArray(codes);
            Report["sources"] = used;
            Report["warnings"] = warnings;
        }

        GisPoint Middle()
        {
            Box(0, out double south, out double west, out double north, out double east);
            return new GisPoint() { Lat = (south + north) / 2, Lon = (west + east) / 2 };
        }

        void Box(double marginMeters, out double south, out double west, out double north, out double east)
        {
            var points = roads.SelectMany(x => x.Points).ToList();
            south = points.Min(x => x.Lat);
            north = points.Max(x => x.Lat);
            west = points.Min(x => x.Lon);
            east = points.Max(x => x.Lon);
            double dLat = marginMeters / 111000, dLon = dLat / Math.Cos((south + north) / 2 * Math.PI / 180);
            south -= dLat; north += dLat; west -= dLon; east += dLon;
        }

        void Use(string kind, GeoService service)
        {
            used.Add(new JObject() { ["kind"] = kind, ["region"] = service.Region, ["name"] = service.Name, ["host"] = new Uri(service.Url ?? GisSources.OVERPASS).Host, ["attribution"] = service.Attribution });
        }

        void Warn(FormattableString text) => warnings.Add(FormattableString.Invariant(text));

        double Reach => options.Margin + roads.Max(x => x.WidthMeters) * data.WidthScale / 2 + options.Grid * 3;

        #region Heights

        /// <summary>
        /// Fetches the terrain and gives the roads its heights. Comes before the model of the roads is made.
        /// </summary>
        public void FetchHeights()
        {
            Box(Reach, out double south, out double west, out double north, out double east);
            if (options.TerrainFiles.Count > 0)
            {
                foreach (string file in options.TerrainFiles)
                    rasters.AddRange(GeoServices.ReadHeights(File.ReadAllBytes(file), options.FilesEpsg));
                used.Add(new JObject() { ["kind"] = "terrain", ["files"] = new JArray(options.TerrainFiles.Select(Path.GetFileName)) });
            }
            else if (options.Terrain != "none")
            {
                foreach (var service in GeoServices.Find("terrain", options.Terrain == "world" ? new List<string>() : codes))
                {
                    try
                    {
                        rasters.AddRange(GeoServices.FetchTerrain(service, south, west, north, east));
                        terrainRegion = terrainRegion ?? service.Region;
                        Use("terrain", service);
                    }
                    catch (Exception ex)
                    {
                        Warn($"Terrain of {service.Name}: {ex.Message}");
                        continue;
                    }
                    //At a border the next service fills in what this one does not have.
                    if (Missing(south, west, north, east) < 0.01)
                        break;
                }
            }

            if (rasters.Count == 0)
            {
                if (options.Terrain != "none")
                    Warn($"No terrain could be fetched: the course is flat.");
                foreach (var point in data.Roads.SelectMany(x => x.Points))
                    point.Ele = null;
                return;
            }

            foreach (var point in data.Roads.SelectMany(x => x.Points))
                point.Ele = GeoServices.HeightAt(rasters, point.Lat, point.Lon);

            //A place without height takes that of its neighbour on the road.
            var known = roads.SelectMany(x => x.Points).Where(x => x.Ele.HasValue).Select(x => x.Ele.Value).ToList();
            if (known.Count == 0)
                throw new McpException("The terrain does not cover the roads. With files, check files_epsg.");
            int filled = 0;
            foreach (var road in roads)
            {
                double last = road.Points.FirstOrDefault(x => x.Ele.HasValue)?.Ele ?? known.Average();
                foreach (var point in road.Points)
                {
                    if (!point.Ele.HasValue)
                    {
                        point.Ele = last;
                        filled++;
                    }
                    last = point.Ele.Value;
                }
            }
            if (filled > 0)
                Warn($"{filled} points of the roads lie outside of the terrain; their height is that of the next point.");
            foreach (var road in roads.Where(IsBridge))
                SpanBridge(road);
            GisMesh.SmoothElevation(data, 3);
        }

        static bool IsBridge(GisRoad road) => road.Tags.TryGetValue("bridge", out string bridge) && bridge.Length > 0 && bridge != "no";

        //The terrain models leave bridges out: they run straight from one end to the other.
        static void SpanBridge(GisRoad road)
        {
            double length = road.LengthMeters, along = 0;
            if (road.Closed || length < 0.1)
                return;
            double from = road.Points[0].Ele.Value, to = road.Points[road.Points.Count - 1].Ele.Value;
            for (int i = 1; i < road.Points.Count - 1; i++)
            {
                along += GisDataset.Distance(road.Points[i - 1], road.Points[i]);
                road.Points[i].Ele = from + (to - from) * along / length;
            }
        }

        double Missing(double south, double west, double north, double east)
        {
            const int N = 24;
            int missing = 0;
            for (int i = 0; i <= N; i++)
                for (int k = 0; k <= N; k++)
                    if (!GeoServices.HeightAt(rasters, south + (north - south) * i / N, west + (east - west) * k / N).HasValue)
                        missing++;
            return missing / (double)((N + 1) * (N + 1));
        }

        //The height of the land above the base of the course in metres, without the cuts for the roads.
        double? Natural(GisPoint place)
        {
            if (rasters.Count == 0)
                return 0;
            var height = GeoServices.HeightAt(rasters, place.Lat, place.Lon);
            return height.HasValue ? (height.Value - data.ElevationBase) * data.ElevationScale : (double?)null;
        }

        #endregion

        /// <summary>
        /// Makes the land and the buildings. Comes after the model of the roads, which sets the height base.
        /// </summary>
        public void Build()
        {
            MakeSegments();
            MakeLand();
            MakeGround();
            if (options.Buildings != "none" || options.BuildingFiles.Count > 0)
                MakeBuildings();
        }

        void MakeSegments()
        {
            var onRoute = new HashSet<(long, long)>();
            if (route != null)
                for (int i = 0; i < route.Points.Count; i++)
                {
                    long a = route.Points[i].Key, b = route.Points[(i + 1) % route.Points.Count].Key;
                    onRoute.Add((a, b));
                    onRoute.Add((b, a));
                }
            bool heights = rasters.Count > 0;
            segments = new List<Segment>();
            foreach (var road in roads)
                for (int i = 1; i < road.Points.Count; i++)
                {
                    var a = road.Points[i - 1];
                    var b = road.Points[i];
                    var s = new Segment() { Bridge = IsBridge(road), Half = road.WidthMeters * data.WidthScale / 2, OnRoute = route == null || onRoute.Contains((a.Key, b.Key)) };
                    data.Project(a, out s.Ax, out s.Az);
                    data.Project(b, out s.Bx, out s.Bz);
                    s.Ay = heights ? (a.Ele.Value - data.ElevationBase) * data.ElevationScale : 0;
                    s.By = heights ? (b.Ele.Value - data.ElevationBase) * data.ElevationScale : 0;
                    segments.Add(s);
                }
        }

        static double DistanceTo(Segment s, double x, double z, out double t)
        {
            double dx = s.Bx - s.Ax, dz = s.Bz - s.Az, length = dx * dx + dz * dz;
            t = length < 1e-9 ? 0 : Math.Max(0, Math.Min(1, ((x - s.Ax) * dx + (z - s.Az) * dz) / length));
            double ex = s.Ax + dx * t - x, ez = s.Az + dz * t - z;
            return Math.Sqrt(ex * ex + ez * ez);
        }

        #region Land

        void MakeLand()
        {
            double margin = options.Margin;
            step = options.Grid;
            for (int attempt = 0; ; attempt++)
            {
                double pad = margin + segments.Max(x => x.Half) + step;
                minX = segments.Min(s => Math.Min(s.Ax, s.Bx)) - pad;
                minZ = segments.Min(s => Math.Min(s.Az, s.Bz)) - pad;
                double sizeX = segments.Max(s => Math.Max(s.Ax, s.Bx)) + pad - minX, sizeZ = segments.Max(s => Math.Max(s.Az, s.Bz)) + pad - minZ;
                //Large areas with few roads: the grid itself must stay in bounds, too.
                step = Math.Max(step, Math.Sqrt(sizeX * sizeZ / 4e6));
                columns = (int)Math.Ceiling(sizeX / step);
                rows = (int)Math.Ceiling(sizeZ / step);

                //The squares near a road.
                cells = new bool[columns * rows];
                foreach (var s in segments)
                {
                    double reach = margin + s.Half;
                    Range(s, reach, 0.5, columns, rows, out int c0, out int c1, out int r0, out int r1);
                    for (int r = r0; r <= r1; r++)
                        for (int c = c0; c <= c1; c++)
                            if (!cells[r * columns + c] && DistanceTo(s, minX + (c + 0.5) * step, minZ + (r + 0.5) * step, out _) <= reach)
                                cells[r * columns + c] = true;
                }
                int count = cells.Count(x => x);
                if (count <= MAX_CELLS || attempt > 5)
                    break;
                step *= Math.Sqrt(count / (double)MAX_CELLS) * 1.02;
            }
            if (step > options.Grid * 1.01)
                Warn($"The grid of the land is {step:0.#} m in place of {options.Grid:0.#} m, to keep the model small enough.");

            //The natural heights of the corners.
            int across = columns + 1;
            land = new double[across * (rows + 1)];
            double before = 0;
            for (int r = 0; r <= rows; r++)
                for (int c = 0; c <= columns; c++)
                    if (Corner(c, r))
                        land[r * across + c] = before = Natural(data.Unproject(minX + c * step, minZ + r * step)) ?? before;

            //Below the roads the land goes down, and comes back to its height beside them.
            var nearest = new double[land.Length];
            var beside = new double[land.Length];
            var under = new double[land.Length];
            Array.Fill(nearest, double.MaxValue);
            Array.Fill(under, double.MaxValue);
            double blend = Math.Max(12, step * 2), edge = step * 1.45;
            foreach (var s in segments)
            {
                double reach = s.Half + edge + blend;
                Range(s, reach, 0, across, rows + 1, out int c0, out int c1, out int r0, out int r1);
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                    {
                        double d = DistanceTo(s, minX + c * step, minZ + r * step, out double t) - s.Half - edge;
                        int i = r * across + c;
                        double y = s.Ay + (s.By - s.Ay) * t - CLEARANCE;
                        if (s.Bridge)
                            y = Math.Min(y, land[i]); //The land below a bridge stays down.
                        if (d <= 0)
                            under[i] = Math.Min(under[i], y);
                        if (d < nearest[i])
                        {
                            nearest[i] = d;
                            beside[i] = y;
                        }
                    }
            }
            for (int i = 0; i < land.Length; i++)
            {
                if (under[i] < double.MaxValue)
                    land[i] = under[i];
                else if (nearest[i] < blend)
                {
                    double t = nearest[i] / blend;
                    t = t * t * (3 - 2 * t);
                    land[i] = beside[i] + (land[i] - beside[i]) * t;
                }
            }
        }

        void Range(Segment s, double reach, double shift, int width, int height, out int c0, out int c1, out int r0, out int r1)
        {
            c0 = Math.Max(0, (int)Math.Floor((Math.Min(s.Ax, s.Bx) - reach - minX) / step - shift));
            c1 = Math.Min(width - 1, (int)Math.Ceiling((Math.Max(s.Ax, s.Bx) + reach - minX) / step - shift));
            r0 = Math.Max(0, (int)Math.Floor((Math.Min(s.Az, s.Bz) - reach - minZ) / step - shift));
            r1 = Math.Min(height - 1, (int)Math.Ceiling((Math.Max(s.Az, s.Bz) + reach - minZ) / step - shift));
        }

        bool Cell(int c, int r) => c >= 0 && r >= 0 && c < columns && r < rows && cells[r * columns + c];
        bool Corner(int c, int r) => Cell(c, r) || Cell(c - 1, r) || Cell(c, r - 1) || Cell(c - 1, r - 1);

        //The height of the land as it is made. Null beside it.
        double? LandAt(double x, double z)
        {
            double px = (x - minX) / step, pz = (z - minZ) / step;
            int c = (int)Math.Floor(px), r = (int)Math.Floor(pz);
            if (!Cell(c, r))
                return null;
            double fx = px - c, fz = pz - r;
            int i = r * (columns + 1) + c, below = i + columns + 1;
            //On the two triangles of the square.
            return fx + fz <= 1
                ? land[i] + (land[i + 1] - land[i]) * fx + (land[below] - land[i]) * fz
                : land[below + 1] + (land[below] - land[below + 1]) * (1 - fx) + (land[i + 1] - land[below + 1]) * (1 - fz);
        }

        void MakeGround()
        {
            if (options.Imagery != "none")
            {
                foreach (var service in GeoServices.Find("imagery", codes))
                {
                    try
                    {
                        FetchTiles(service);
                        Use("imagery", service);
                        if (service.Region == "*")
                            Warn($"There is no aerial image service for this region in the list: the satellite image has 10 m per pixel and is coarse.");
                        break;
                    }
                    catch (Exception ex)
                    {
                        tiles = null;
                        Warn($"Images of {service.Name}: {ex.Message}");
                    }
                }
            }

            var plain = tiles == null ? new GisMeshPart() { Material = "Ground", Color = new[] { 0.30f, 0.50f, 0.22f } } : null;
            if (plain != null)
                Parts.Add(plain);
            var corners = new Dictionary<(GisMeshPart, int), int>();
            double scale = data.UnitsPerMeter;
            int made = 0;
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < columns; c++)
                {
                    if (!cells[r * columns + c])
                        continue;
                    var tile = tiles == null ? null : TileAt(minX + (c + 0.5) * step, minZ + (r + 0.5) * step);
                    var part = tile?.Part ?? plain;
                    int Point(int cc, int rr)
                    {
                        var key = (part, rr * (columns + 1) + cc);
                        if (!corners.TryGetValue(key, out int index))
                        {
                            double x = minX + cc * step, z = minZ + rr * step, u = x / 20, v = -z / 20;
                            if (tile != null)
                                TexCoord(tile, x, z, out u, out v);
                            corners[key] = index = part.Add(x * scale, land[key.Item2] * scale, z * scale, u, v);
                        }
                        return index;
                    }
                    int a = Point(c, r), b = Point(c + 1, r), d = Point(c, r + 1), e = Point(c + 1, r + 1);
                    part.Triangle(a, b, d);
                    part.Triangle(b, e, d);
                    made++;
                }
            Report["land"] = new JObject()
            {
                ["squares"] = made, ["grid_m"] = Math.Round(step, 1),
                ["height_range_m"] = new JArray(Math.Round(Parts.Min(x => x.Positions.Min(p => p[1])) / scale, 1), Math.Round(Parts.Max(x => x.Positions.Max(p => p[1])) / scale, 1)),
            };
        }

        #endregion

        #region Images

        void Place(double x, double z, out double east, out double north)
        {
            var place = data.Unproject(x, z);
            GeoProjection.Forward(tileEpsg, place.Lat, place.Lon, out east, out north);
        }

        Tile TileAt(double x, double z)
        {
            Place(x, z, out double e, out double n);
            return tiles.TryGetValue(((int)Math.Floor((e - tileWest) / tileSize), (int)Math.Floor((n - tileSouth) / tileSize)), out var tile) ? tile : null;
        }

        static double Clamp(double value) => Math.Max(0, Math.Min(1, value));

        void TexCoord(Tile tile, double x, double z, out double u, out double v)
        {
            Place(x, z, out double e, out double n);
            u = Clamp((e - tile.West) / tile.Size);
            v = Clamp((n - tile.South) / tile.Size);
        }

        void FetchTiles(GeoService service)
        {
            tileEpsg = service.Epsg;
            var places = new List<(double, double)>();
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < columns; c++)
                    if (cells[r * columns + c])
                    {
                        Place(minX + (c + 0.5) * step, minZ + (r + 0.5) * step, out double e, out double n);
                        places.Add((e, n));
                    }
            tileWest = places.Min(x => x.Item1);
            tileSouth = places.Min(x => x.Item2);

            //Web Mercator stretches the land away from the equator.
            double stretch = tileEpsg == 3857 ? 1 / Math.Cos(data.OriginLat * Math.PI / 180) : 1;
            //Each image reaches a square beyond its tile, as squares do not end where tiles do.
            double pad = step * 1.5 * stretch;
            tileSize = options.TextureSize * options.Resolution * stretch - 2 * pad;
            if (tileSize < pad * 2)
                throw new McpException("The images are too small for the grid. Raise texture_size or lower grid_m.");
            HashSet<(int, int)> needed;
            while (true)
            {
                needed = new HashSet<(int, int)>(places.Select(x => ((int)Math.Floor((x.Item1 - tileWest) / tileSize), (int)Math.Floor((x.Item2 - tileSouth) / tileSize))));
                if (needed.Count <= options.MaxTextures)
                    break;
                tileSize *= 1.08;
            }
            double size = tileSize + 2 * pad;
            double resolution = size / stretch / options.TextureSize;

            tiles = new Dictionary<(int, int), Tile>();
            int number = 0;
            foreach (var key in needed.OrderByDescending(x => x.Item2).ThenBy(x => x.Item1))
            {
                string name = $"Ground_{++number:00}";
                tiles[key] = new Tile()
                {
                    West = tileWest + key.Item1 * tileSize - pad, South = tileSouth + key.Item2 * tileSize - pad, Size = size,
                    Part = new GisMeshPart() { Material = name, Color = new[] { 0.3f, 0.5f, 0.22f } },
                };
            }
            GeoServices.Each(tiles.Values, tile => tile.Part.Image = GeoServices.FetchImage(service, tile.West, tile.South, tile.West + size, tile.South + size, options.TextureSize, options.TextureSize));
            Parts.AddRange(tiles.Values.Select(x => x.Part));
            Report["images"] = new JObject() { ["count"] = tiles.Count, ["size_px"] = options.TextureSize, ["m_per_px"] = Math.Round(resolution, 2) };
            if (resolution > options.Resolution * 1.05)
                Warn($"The images have {resolution:0.##} m per pixel in place of {options.Resolution:0.##}, as there may be {options.MaxTextures} at most (max_textures).");
        }

        #endregion

        #region Buildings

        List<GeoBuilding> FetchBuildings(out string region)
        {
            region = null;
            Box(Reach, out double south, out double west, out double north, out double east);
            var buildings = new List<GeoBuilding>();
            if (options.BuildingFiles.Count > 0)
            {
                foreach (string file in options.BuildingFiles)
                    buildings.AddRange(GeoBuildings.ReadCityGml(File.ReadAllBytes(file), options.FilesEpsg));
                used.Add(new JObject() { ["kind"] = "buildings", ["files"] = new JArray(options.BuildingFiles.Select(Path.GetFileName)) });
                return buildings;
            }
            foreach (var service in GeoServices.Find("buildings", options.Buildings == "osm" ? new List<string>() : codes))
            {
                try
                {
                    if (service.Type == "osm")
                        buildings = GeoBuildings.FromOpenStreetMap(south, west, north, east);
                    else
                    {
                        GeoServices.Box(service.Epsg, south, west, north, east, out double x0, out double y0, out double x1, out double y1);
                        var found = buildings;
                        GeoServices.Each(GeoServices.TileFiles(service, south, west, north, east, x0, y0, x1, y1), url =>
                        {
                            byte[] body = GeoServices.Fetch(url, true, null, true);
                            if (body == null)
                                return;
                            var read = GeoBuildings.ReadCityGml(body, service.Epsg);
                            lock (found)
                                found.AddRange(read);
                        });
                    }
                }
                catch (Exception ex)
                {
                    buildings = new List<GeoBuilding>();
                    Warn($"Buildings of {service.Name}: {ex.Message}");
                    continue;
                }
                if (buildings.Count > 0)
                {
                    Use("buildings", service);
                    region = service.Region;
                    return buildings;
                }
            }
            return buildings;
        }

        void MakeBuildings()
        {
            var buildings = FetchBuildings(out string region);
            //In a flat course, and where heights come from another source than the land, a building is put on the ground.
            bool settle = rasters.Count == 0 || region != terrainRegion;

            var seen = new HashSet<string>();
            var inside = new List<(GeoBuilding, List<double[]>, double)>();
            int onRoad = 0;
            foreach (var building in buildings)
            {
                if (building.Id.Length > 0 && building.HasGroundHeight && !seen.Add(building.Id))
                    continue; //Listed in two tiles.
                var outline = building.Footprint().Select(p => Local(building.Epsg, p[0], p[1])).ToList();
                double cx = outline.Average(p => p[0]), cz = outline.Average(p => p[1]);
                if (!LandAt(cx, cz).HasValue || outline.Any(p => !LandAt(p[0], p[1]).HasValue))
                    continue;
                inside.Add((building, outline, segments.Where(x => x.OnRoute).Min(s => DistanceTo(s, cx, cz, out _))));
            }

            var walls = new[]
            {
                new GisMeshPart() { Material = "Wall_1", Image = Facade(new Rgba32(226, 214, 190)) },
                new GisMeshPart() { Material = "Wall_2", Image = Facade(new Rgba32(172, 104, 82)) },
                new GisMeshPart() { Material = "Wall_3", Image = Facade(new Rgba32(205, 207, 208)) },
                new GisMeshPart() { Material = "Wall_4", Color = new[] { 0.72f, 0.70f, 0.66f } },
            };
            var roof = new GisMeshPart() { Material = "Roof", Color = new[] { 0.50f, 0.27f, 0.22f } };

            var chosen = new List<(GeoBuilding, List<double[]>)>();
            int left = 0;
            foreach (var (building, outline, _) in inside.OrderBy(x => x.Item3))
            {
                if (OnRoad(building))
                {
                    onRoad++;
                    continue;
                }
                if (chosen.Count >= options.MaxBuildings)
                    left++;
                else
                    chosen.Add((building, outline));
            }

            if (options.Facades == "mesh")
                facades = MakeFacades(chosen.Select(x => x.Item1).ToList());
            foreach (var (building, outline) in chosen)
                AddBuilding(building, outline, settle || !building.HasGroundHeight, walls, roof);
            int made = chosen.Count;
            if (facades != null)
                Parts.AddRange(facades.Parts);
            Parts.AddRange(walls.Where(x => x.Indices.Count > 0));
            if (roof.Indices.Count > 0)
                Parts.Add(roof);

            Report["buildings"] = new JObject() { ["made"] = made, ["left_out_on_road"] = onRoad, ["left_out_over_limit"] = left };
            if (onRoad > 0 && onRoad > made / 10)
                Warn($"{onRoad} buildings stand where the widened road runs and are left out. A smaller width_scale with more units_per_meter (such as 1.25 and 40) keeps more of them.");
        }

        GeoFacades facades;

        GeoFacades MakeFacades(List<GeoBuilding> buildings)
        {
            var service = GeoServices.Find("mesh", codes).FirstOrDefault();
            if (service == null)
            {
                Warn($"There is no photographed 3D mesh for this region in the list: the facades are drawn.");
                return null;
            }
            try
            {
                var result = new GeoFacades(service, buildings, options.MaxMeshTiles, 4);
                Use("facades", service);
                Report["facades"] = new JObject()
                {
                    ["buildings_with_photos"] = result.Pictured, ["mesh_tiles"] = result.Tiles, ["textures"] = result.Parts.Count, ["px_per_m"] = Math.Round(result.PixelsPerMetre, 1),
                };
                if (result.TilesLeft > 0)
                    Warn($"{result.TilesLeft} tiles of the 3D mesh are left out, those furthest from the route (max_mesh_tiles). The facades there are drawn.");
                return result;
            }
            catch (Exception ex)
            {
                Warn($"3D mesh of {service.Name}: {ex.Message}");
                return null;
            }
        }

        double[] Local(int epsg, double e, double n)
        {
            GeoProjection.Inverse(epsg, e, n, out double lat, out double lon);
            data.Project(new GisPoint() { Lat = lat, Lon = lon }, out double x, out double z);
            return new[] { x, z };
        }

        //Whether a building reaches into the road the race runs on.
        bool OnRoad(GeoBuilding building)
        {
            //By the outline on the ground: eaves reach over the road in old towns.
            bool grounded = building.Surfaces.Any(x => x.Kind == GeoSurfaceKind.Ground);
            foreach (var surface in building.Surfaces.Where(x => x.Kind == (grounded ? GeoSurfaceKind.Ground : GeoSurfaceKind.Roof)))
            {
                var ring = surface.Rings[0].Select(p => Local(building.Epsg, p[0], p[1])).ToList();
                double x0 = ring.Min(p => p[0]), x1 = ring.Max(p => p[0]), z0 = ring.Min(p => p[1]), z1 = ring.Max(p => p[1]);
                foreach (var s in segments)
                {
                    if (!s.OnRoute || Math.Max(s.Ax, s.Bx) + s.Half < x0 || Math.Min(s.Ax, s.Bx) - s.Half > x1 || Math.Max(s.Az, s.Bz) + s.Half < z0 || Math.Min(s.Az, s.Bz) - s.Half > z1)
                        continue;
                    //A corner may stand a little way into the edge of the road.
                    double half = s.Half - Math.Min(1, s.Half * 0.25);
                    if (Inside(ring, s.Ax, s.Az))
                        return true;
                    for (int i = 0; i < ring.Count; i++)
                    {
                        var a = ring[i];
                        var b = ring[(i + 1) % ring.Count];
                        int parts = Math.Max(1, (int)(Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1])) / 2));
                        for (int k = 0; k < parts; k++)
                            if (DistanceTo(s, a[0] + (b[0] - a[0]) * k / parts, a[1] + (b[1] - a[1]) * k / parts, out _) < half)
                                return true;
                    }
                }
            }
            return false;
        }

        static bool Inside(List<double[]> ring, double x, double z)
        {
            bool inside = false;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
                if (ring[i][1] > z != ring[j][1] > z && x < (ring[j][0] - ring[i][0]) * (z - ring[i][1]) / (ring[j][1] - ring[i][1]) + ring[i][0])
                    inside = !inside;
            return inside;
        }

        void AddBuilding(GeoBuilding building, List<double[]> outline, bool settle, GisMeshPart[] walls, GisMeshPart roof)
        {
            double lowest = building.HasGroundHeight ? building.Lowest : 0;
            double tall = building.Surfaces.SelectMany(x => x.Rings).SelectMany(x => x).Max(p => p[2]) - lowest;
            double ground = settle
                ? outline.Min(p => Natural(data.Unproject(p[0], p[1])) ?? LandAt(p[0], p[1]).Value)
                : (lowest - data.ElevationBase) * data.ElevationScale;
            //The land may have been cut for a road: the walls reach down to it.
            double foot = Math.Min(ground, outline.Min(p => LandAt(p[0], p[1]).Value)) - 0.5;

            uint hash = 17;
            foreach (char c in building.Id)
                hash = hash * 31 + c;
            var wall = tall < 3.6 ? walls[3] : walls[hash / 7 % 3];
            double scale = data.UnitsPerMeter;

            foreach (var surface in building.Surfaces)
            {
                if (surface.Kind == GeoSurfaceKind.Ground)
                    continue;
                var triangles = GeoBuildings.Triangulate(surface.Rings);
                var flat = surface.Rings.SelectMany(x => x).ToList();
                var points = flat.Select(p =>
                {
                    var xz = Local(building.Epsg, p[0], p[1]);
                    double above = p[2] - lowest;
                    return new[] { xz[0], surface.Kind == GeoSurfaceKind.Wall && above < 0.3 ? foot : ground + above, xz[1] };
                }).ToList();

                if (facades != null && facades.Places.TryGetValue(surface, out var photo))
                {
                    var index = points.Select((p, i) =>
                    {
                        photo.TexCoord(flat[i], out double u, out double v);
                        return photo.Part.Add(p[0] * scale, p[1] * scale, p[2] * scale, u, v);
                    }).ToList();
                    for (int i = 0; i < triangles.Count; i += 3)
                        photo.Part.Face(index[triangles[i]], index[triangles[i + 1]], index[triangles[i + 2]]);
                    continue;
                }

                if (surface.Kind == GeoSurfaceKind.Wall)
                {
                    //Along the wall for the windows, a whole number of them from end to end.
                    var n = GeoBuildings.Normal(surface.Rings[0]);
                    double length = Math.Sqrt(n[0] * n[0] + n[1] * n[1]);
                    if (length < 1e-6)
                        continue;
                    double dx = -n[1] / length, dy = n[0] / length;
                    var along = flat.Select(p => (p[0] - flat[0][0]) * dx + (p[1] - flat[0][1]) * dy).ToList();
                    double start = along.Min(), width = along.Max() - start;
                    double windows = Math.Max(1, Math.Round(width / 3));
                    var index = points.Select((p, i) => wall.Add(p[0] * scale, p[1] * scale, p[2] * scale, width < 0.01 ? 0 : (along[i] - start) / width * windows, (p[1] - ground) / 3)).ToList();
                    for (int i = 0; i < triangles.Count; i += 3)
                        wall.Face(index[triangles[i]], index[triangles[i + 1]], index[triangles[i + 2]]);
                    continue;
                }

                //A roof wears the aerial image it lies in.
                double mx = points.Average(p => p[0]), mz = points.Average(p => p[2]);
                var tile = tiles == null ? null : TileAt(mx, mz);
                var part = tile?.Part ?? roof;
                var corners = points.Select(p =>
                {
                    double u = p[0] / 3, v = -p[2] / 3;
                    if (tile != null)
                        TexCoord(tile, p[0], p[2], out u, out v);
                    return part.Add(p[0] * scale, p[1] * scale, p[2] * scale, u, v);
                }).ToList();
                for (int i = 0; i < triangles.Count; i += 3)
                    part.Triangle(corners[triangles[i]], corners[triangles[i + 1]], corners[triangles[i + 2]]);
            }
        }

        //A piece of facade with one window, that repeats along and up the wall.
        static Image<Rgba32> Facade(Rgba32 plaster)
        {
            const int SIZE = 128;
            var random = new Random(11);
            var image = new Image<Rgba32>(SIZE, SIZE);
            for (int y = 0; y < SIZE; y++)
                for (int x = 0; x < SIZE; x++)
                {
                    Rgba32 color = plaster;
                    if (x >= 36 && x < 92 && y >= 28 && y < 92)
                    {
                        bool frame = x < 41 || x >= 87 || y < 33 || y >= 87 || x >= 62 && x < 66;
                        color = frame ? new Rgba32(238, 238, 234) : new Rgba32((byte)(52 + y / 3), (byte)(66 + y / 3), (byte)(80 + y / 3));
                    }
                    else if (x >= 32 && x < 96 && y >= 92 && y < 97)
                        color = new Rgba32(150, 148, 144);
                    double grain = 0.95 + random.NextDouble() * 0.1;
                    image[x, y] = new Rgba32((byte)Math.Min(255, color.R * grain), (byte)Math.Min(255, color.G * grain), (byte)Math.Min(255, color.B * grain), 255);
                }
            return image;
        }

        #endregion
    }
}
