using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace TrackStudio.Mcp.Gis
{
    /// <summary>
    /// Takes the pictures of house walls from a photographed 3D mesh, such as that of North Rhine-Westphalia:
    /// the mesh itself is far too heavy for a course, but what it shows at each wall fits the simple building models.
    /// </summary>
    public class GeoFacades
    {
        const int ATLAS = 2048, PAD = 2;
        //How far the mesh may be from the wall of the model, in metres.
        const double NEAR = 1.5;
        const double CELL = 8;

        class Wall
        {
            public GeoSurface Surface;
            public GeoBuilding Building;
            //The wall as a picture: from Start along (Dx, Dy), and down from High.
            public double Px, Py, Nx, Ny, Dx, Dy, Start, Length, Low, High;
            public int Width, Height;
            public Rgba32[] Pixels;
            public float[] Depth;
            public double Covered;
        }

        /// <summary>Where the picture of a wall lies in the shared textures.</summary>
        public class Placement
        {
            public GisMeshPart Part;
            internal double X, Y, Scale, Px, Py, Dx, Dy, Start, Length, High, Low;

            public void TexCoord(double[] point, out double u, out double v)
            {
                double along = Math.Max(0, Math.Min(Length, (point[0] - Px) * Dx + (point[1] - Py) * Dy - Start));
                double down = High - Math.Max(Low, Math.Min(High, point[2]));
                u = (X + along * Scale) / ATLAS;
                v = 1 - (Y + down * Scale) / ATLAS;
            }
        }

        class Node
        {
            public int Resource;
            public double[] Centre;
            public int Rank;
        }

        public readonly Dictionary<GeoSurface, Placement> Places = new Dictionary<GeoSurface, Placement>();
        public readonly List<GisMeshPart> Parts = new List<GisMeshPart>();
        public int Tiles, TilesLeft, Pictured;
        public double PixelsPerMetre;

        readonly GeoService service;
        readonly List<Wall> walls = new List<Wall>();
        readonly Dictionary<(int, int), List<Wall>> cells = new Dictionary<(int, int), List<Wall>>();

        /// <param name="buildings">The buildings, the most important first.</param>
        public GeoFacades(GeoService service, List<GeoBuilding> buildings, int maxTiles, int maxAtlases)
        {
            this.service = service;
            MakeWalls(buildings, maxAtlases);
            if (walls.Count == 0)
                return;
            var nodes = FindNodes(buildings).OrderBy(x => x.Rank).ToList();
            Tiles = Math.Min(maxTiles, nodes.Count);
            TilesLeft = nodes.Count - Tiles;
            GeoServices.Each(nodes.Take(maxTiles), Paint);
            Pack();
        }

        void MakeWalls(List<GeoBuilding> buildings, int maxAtlases)
        {
            foreach (var building in buildings.Where(x => x.Epsg == service.Epsg))
                foreach (var surface in building.Surfaces.Where(x => x.Kind == GeoSurfaceKind.Wall))
                {
                    var n = GeoBuildings.Normal(surface.Rings[0].Select(p => new[] { p[0] - surface.Rings[0][0][0], p[1] - surface.Rings[0][0][1], p[2] }).ToList());
                    double flat = Math.Sqrt(n[0] * n[0] + n[1] * n[1]);
                    if (flat < 0.9)
                        continue;
                    var first = surface.Rings[0][0];
                    var wall = new Wall() { Surface = surface, Building = building, Px = first[0], Py = first[1], Nx = n[0] / flat, Ny = n[1] / flat };
                    wall.Dx = -wall.Ny;
                    wall.Dy = wall.Nx;
                    var along = surface.Rings[0].Select(p => (p[0] - wall.Px) * wall.Dx + (p[1] - wall.Py) * wall.Dy).ToList();
                    wall.Start = along.Min();
                    wall.Length = along.Max() - wall.Start;
                    wall.Low = surface.Rings[0].Min(p => p[2]);
                    wall.High = surface.Rings[0].Max(p => p[2]);
                    if (wall.Length > 0.02 && wall.High - wall.Low > 0.1)
                        walls.Add(wall);
                }

            //As sharp as the space in the textures allows.
            double area = walls.Sum(x => x.Length * (x.High - x.Low));
            PixelsPerMetre = Math.Min(12, Math.Sqrt(maxAtlases * (double)ATLAS * ATLAS * 0.7 / Math.Max(1, area)));
            foreach (var wall in walls)
            {
                wall.Width = Math.Max(2, Math.Min(ATLAS - 2 * PAD, (int)Math.Ceiling(wall.Length * PixelsPerMetre)));
                wall.Height = Math.Max(2, Math.Min(ATLAS - 2 * PAD, (int)Math.Ceiling((wall.High - wall.Low) * PixelsPerMetre)));
                wall.Pixels = new Rgba32[wall.Width * wall.Height];
                wall.Depth = new float[wall.Pixels.Length];
                Array.Fill(wall.Depth, float.MaxValue);

                var touched = new HashSet<(int, int)>();
                for (double a = 0; a <= wall.Length + 2; a += 2)
                    for (int side = -1; side <= 1; side++)
                    {
                        double t = wall.Start + Math.Min(a, wall.Length), x = wall.Px + wall.Dx * t + wall.Nx * NEAR * side, y = wall.Py + wall.Dy * t + wall.Ny * NEAR * side;
                        touched.Add(((int)Math.Floor(x / CELL), (int)Math.Floor(y / CELL)));
                    }
                foreach (var key in touched)
                {
                    if (!cells.TryGetValue(key, out var list))
                        cells[key] = list = new List<Wall>();
                    list.Add(wall);
                }
            }
        }

        #region The mesh (I3S)

        static byte[] Unpack(byte[] body)
        {
            if (body == null || body.Length < 2 || body[0] != 0x1F || body[1] != 0x8B)
                return body;
            using (var zip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress))
            using (var memory = new MemoryStream())
            {
                zip.CopyTo(memory);
                return memory.ToArray();
            }
        }

        //The finest pieces of the mesh at the buildings, found by going down the tree from the whole country.
        List<Node> FindNodes(List<GeoBuilding> buildings)
        {
            var boxes = walls.GroupBy(x => x.Building).Select(g => new
            {
                Rank = buildings.IndexOf(g.Key),
                West = g.Min(w => w.Surface.Rings[0].Min(p => p[0])), East = g.Max(w => w.Surface.Rings[0].Max(p => p[0])),
                South = g.Min(w => w.Surface.Rings[0].Min(p => p[1])), North = g.Max(w => w.Surface.Rings[0].Max(p => p[1])),
            }).ToList();

            var pages = new Dictionary<int, JArray>();
            var found = new List<Node>();
            var todo = new List<int>() { 0 };
            while (todo.Count > 0)
            {
                GeoServices.Each(todo.Select(x => x / 64).Distinct().Where(x => !pages.ContainsKey(x)).ToList(), number =>
                {
                    var page = (JArray)JObject.Parse(Encoding.UTF8.GetString(Unpack(GeoServices.Fetch($"{service.Url}/nodepages/{number}"))))["nodes"];
                    lock (pages)
                        pages[number] = page;
                });

                var next = new List<int>();
                foreach (int index in todo)
                {
                    var node = pages[index / 64][index % 64];
                    var centre = node["obb"]["center"].Select(x => (double)x).ToArray();
                    var half = node["obb"]["halfSize"].Select(x => (double)x).ToArray();
                    var q = node["obb"]["quaternion"].Select(x => (double)x).ToArray();
                    double x = q[0], y = q[1], z = q[2], w = q[3];
                    double reachX = Math.Abs(1 - 2 * (y * y + z * z)) * half[0] + Math.Abs(2 * (x * y - z * w)) * half[1] + Math.Abs(2 * (x * z + y * w)) * half[2];
                    double reachY = Math.Abs(2 * (x * y + z * w)) * half[0] + Math.Abs(1 - 2 * (x * x + z * z)) * half[1] + Math.Abs(2 * (y * z - x * w)) * half[2];
                    var near = boxes.Where(b => b.East + NEAR > centre[0] - reachX && b.West - NEAR < centre[0] + reachX && b.North + NEAR > centre[1] - reachY && b.South - NEAR < centre[1] + reachY).ToList();
                    if (near.Count == 0)
                        continue;
                    if (node["children"] is JArray children && children.Count > 0)
                        next.AddRange(children.Select(c => (int)c));
                    else if (node["mesh"] != null)
                        found.Add(new Node() { Resource = (int)node["mesh"]["geometry"]["resource"], Centre = centre, Rank = near.Min(b => b.Rank) });
                }
                todo = next;
            }
            return found;
        }

        //Draws a piece of the mesh onto the walls it belongs to.
        void Paint(Node node)
        {
            byte[] raw = Unpack(GeoServices.Fetch($"{service.Url}/nodes/{node.Resource}/geometries/0"));
            int count = BitConverter.ToInt32(raw, 0);
            if (count < 3 || raw.Length < 8 + (long)count * 20)
                return;
            float F(int index) => BitConverter.ToSingle(raw, 8 + index * 4);

            using (var image = Image.Load<Rgba32>(Unpack(GeoServices.Fetch($"{service.Url}/nodes/{node.Resource}/textures/0"))))
            {
                var texture = new Rgba32[image.Width * image.Height];
                image.CopyPixelDataTo(texture);
                int textureWidth = image.Width, textureHeight = image.Height;
                var p = new double[3, 3];
                var t = new double[3, 2];
                for (int i = 0; i + 2 < count; i += 3)
                {
                    for (int k = 0; k < 3; k++)
                    {
                        for (int d = 0; d < 3; d++)
                            p[k, d] = F((i + k) * 3 + d) + node.Centre[d];
                        for (int d = 0; d < 2; d++)
                            t[k, d] = F(count * 3 + (i + k) * 2 + d);
                    }
                    double cx = (p[0, 0] + p[1, 0] + p[2, 0]) / 3, cy = (p[0, 1] + p[1, 1] + p[2, 1]) / 3;
                    if (!cells.TryGetValue(((int)Math.Floor(cx / CELL), (int)Math.Floor(cy / CELL)), out var candidates))
                        continue;
                    double ux = p[1, 0] - p[0, 0], uy = p[1, 1] - p[0, 1], uz = p[1, 2] - p[0, 2], vx = p[2, 0] - p[0, 0], vy = p[2, 1] - p[0, 1], vz = p[2, 2] - p[0, 2];
                    double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx, length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (length < 1e-9)
                        continue;
                    foreach (var wall in candidates)
                    {
                        //Outer sides only, so a wall does not get what the neighbour behind it shows.
                        if ((nx * wall.Nx + ny * wall.Ny) / length < 0.5)
                            continue;
                        double off = (cx - wall.Px) * wall.Nx + (cy - wall.Py) * wall.Ny;
                        if (Math.Abs(off) <= NEAR)
                            Draw(wall, p, t, (float)Math.Abs(off), texture, textureWidth, textureHeight);
                    }
                }
            }
        }

        void Draw(Wall wall, double[,] p, double[,] t, float depth, Rgba32[] texture, int textureWidth, int textureHeight)
        {
            double scaleX = wall.Width / wall.Length, scaleY = wall.Height / (wall.High - wall.Low);
            double X(int k) => ((p[k, 0] - wall.Px) * wall.Dx + (p[k, 1] - wall.Py) * wall.Dy - wall.Start) * scaleX;
            double Y(int k) => (wall.High - p[k, 2]) * scaleY;
            double x0 = X(0), y0 = Y(0), x1 = X(1), y1 = Y(1), x2 = X(2), y2 = Y(2);
            double area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (Math.Abs(area) < 1e-9)
                return;
            int left = Math.Max(0, (int)Math.Floor(Math.Min(x0, Math.Min(x1, x2)))), right = Math.Min(wall.Width - 1, (int)Math.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
            int top = Math.Max(0, (int)Math.Floor(Math.Min(y0, Math.Min(y1, y2)))), bottom = Math.Min(wall.Height - 1, (int)Math.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
            if (left > right || top > bottom)
                return;
            lock (wall)
            {
                for (int y = top; y <= bottom; y++)
                    for (int x = left; x <= right; x++)
                    {
                        double fx = x + 0.5 - x0, fy = y + 0.5 - y0;
                        double b = (fx * (y2 - y0) - (x2 - x0) * fy) / area, c = ((x1 - x0) * fy - fx * (y1 - y0)) / area, a = 1 - b - c;
                        int i = y * wall.Width + x;
                        if (a < -1e-6 || b < -1e-6 || c < -1e-6 || wall.Depth[i] <= depth)
                            continue;
                        int tx = Math.Max(0, Math.Min(textureWidth - 1, (int)((t[0, 0] * a + t[1, 0] * b + t[2, 0] * c) * textureWidth)));
                        int ty = Math.Max(0, Math.Min(textureHeight - 1, (int)((t[0, 1] * a + t[1, 1] * b + t[2, 1] * c) * textureHeight)));
                        wall.Depth[i] = depth;
                        wall.Pixels[i] = texture[ty * textureWidth + tx];
                    }
            }
        }

        #endregion

        #region The pictures

        void Pack()
        {
            foreach (var wall in walls)
                wall.Covered = wall.Depth.Count(x => x < float.MaxValue) / (double)wall.Depth.Length;

            foreach (var group in walls.GroupBy(x => x.Building))
            {
                var seen = group.Where(x => x.Covered >= 0.3).ToList();
                if (seen.Count == 0)
                {
                    foreach (var wall in group)
                        wall.Pixels = null; //Stays with a drawn facade.
                    continue;
                }
                Pictured++;
                var mean = Mean(seen);
                foreach (var wall in group)
                {
                    if (wall.Covered >= 0.3)
                        Spread(wall);
                    else
                    {
                        //A wall the mesh does not show has the colour of the others.
                        wall.Width = wall.Height = 4;
                        wall.Pixels = Enumerable.Repeat(mean, 16).ToArray();
                    }
                }
            }

            //Row by row, the tall ones first.
            GisMeshPart part = null;
            int x = 0, y = 0, row = 0;
            foreach (var wall in walls.Where(w => w.Pixels != null).OrderByDescending(w => w.Height).ThenByDescending(w => w.Width))
            {
                int width = wall.Width + 2 * PAD, height = wall.Height + 2 * PAD;
                if (part != null && x + width > ATLAS)
                {
                    x = 0;
                    y += row;
                    row = 0;
                }
                if (part == null || y + height > ATLAS)
                {
                    part = new GisMeshPart() { Material = $"Wall_Photo_{Parts.Count + 1}", Image = new Image<Rgba32>(ATLAS, ATLAS, new Rgba32(128, 128, 128, 255)) };
                    Parts.Add(part);
                    x = y = row = 0;
                }
                for (int py = 0; py < height; py++)
                    for (int px = 0; px < width; px++)
                        part.Image[x + px, y + py] = wall.Pixels[Math.Max(0, Math.Min(wall.Height - 1, py - PAD)) * wall.Width + Math.Max(0, Math.Min(wall.Width - 1, px - PAD))];

                bool plain = wall.Covered < 0.3;
                Places[wall.Surface] = new Placement()
                {
                    Part = part, X = x + PAD + (plain ? 2 : 0), Y = y + PAD + (plain ? 2 : 0), Scale = plain ? 0 : Math.Min(wall.Width / wall.Length, wall.Height / (wall.High - wall.Low)),
                    Px = wall.Px, Py = wall.Py, Dx = wall.Dx, Dy = wall.Dy, Start = wall.Start, Length = wall.Length, High = wall.High, Low = wall.Low,
                };
                x += width;
                row = Math.Max(row, height);
            }
        }

        static Rgba32 Mean(List<Wall> walls)
        {
            double r = 0, g = 0, b = 0, n = 0;
            foreach (var wall in walls)
                for (int i = 0; i < wall.Pixels.Length; i++)
                    if (wall.Depth[i] < float.MaxValue)
                    {
                        r += wall.Pixels[i].R; g += wall.Pixels[i].G; b += wall.Pixels[i].B; n++;
                    }
            return new Rgba32((byte)(r / n), (byte)(g / n), (byte)(b / n), 255);
        }

        //Fills the gaps from the pixels around them.
        static void Spread(Wall wall)
        {
            var queue = new Queue<int>();
            var known = new bool[wall.Pixels.Length];
            for (int i = 0; i < known.Length; i++)
                if (known[i] = wall.Depth[i] < float.MaxValue)
                    queue.Enqueue(i);
            while (queue.Count > 0)
            {
                int i = queue.Dequeue(), x = i % wall.Width, y = i / wall.Width;
                Fill(x - 1, y); Fill(x + 1, y); Fill(x, y - 1); Fill(x, y + 1);

                void Fill(int px, int py)
                {
                    int k = py * wall.Width + px;
                    if (px < 0 || py < 0 || px >= wall.Width || py >= wall.Height || known[k])
                        return;
                    known[k] = true;
                    wall.Pixels[k] = wall.Pixels[i];
                    queue.Enqueue(k);
                }
            }
        }

        #endregion
    }
}
