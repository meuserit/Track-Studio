using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace TrackStudio.Mcp.Gis
{
    /// <summary>
    /// Triangles of one material.
    /// </summary>
    public class GisMeshPart
    {
        public string Material;
        public float[] Color;
        /// <summary>The name of the texture. Parts of several materials can share one. Without a name it is made from the colour.</summary>
        public string Texture;
        /// <summary>The picture of the texture, else one of the colour is made.</summary>
        public SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32> Image;
        public List<double[]> Positions = new List<double[]>();
        public List<double[]> TexCoords = new List<double[]>();
        public List<int> Indices = new List<int>();

        public int Add(double x, double y, double z, double u, double v)
        {
            Positions.Add(new[] { x, y, z });
            TexCoords.Add(new[] { u, v });
            return Positions.Count - 1;
        }

        /// <summary>
        /// Adds a triangle that faces where its corners turn left.
        /// </summary>
        public void Face(int a, int b, int c)
        {
            Indices.Add(a);
            Indices.Add(b);
            Indices.Add(c);
        }

        /// <summary>
        /// Adds a triangle that faces up, whatever the order of its corners.
        /// </summary>
        public void Triangle(int a, int b, int c)
        {
            var p = Positions[a];
            var q = Positions[b];
            var r = Positions[c];
            double ny = (q[2] - p[2]) * (r[0] - p[0]) - (q[0] - p[0]) * (r[2] - p[2]);
            if (Math.Abs(ny) < 1e-9)
                return;
            if (ny < 0)
            {
                int t = b;
                b = c;
                c = t;
            }
            Indices.Add(a);
            Indices.Add(b);
            Indices.Add(c);
        }
    }

    /// <summary>
    /// Makes the model of the roads: a band along each road, as wide as the road.
    /// </summary>
    public static class GisMesh
    {
        /// <summary>
        /// Evens out the heights along the roads. Heights from satellite data jump from point to point, which roads do not.
        /// </summary>
        public static void SmoothElevation(GisDataset data, int passes)
        {
            var neighbours = new Dictionary<long, HashSet<long>>();
            var height = new Dictionary<long, double>();
            foreach (var road in data.Roads)
            {
                for (int i = 0; i < road.Points.Count; i++)
                {
                    var point = road.Points[i];
                    if (!point.Ele.HasValue)
                        continue;
                    height[point.Key] = point.Ele.Value;
                    if (!neighbours.ContainsKey(point.Key))
                        neighbours[point.Key] = new HashSet<long>();
                    if (i > 0 && road.Points[i - 1].Ele.HasValue)
                    {
                        neighbours[point.Key].Add(road.Points[i - 1].Key);
                        neighbours[road.Points[i - 1].Key].Add(point.Key);
                    }
                }
            }

            for (int pass = 0; pass < passes; pass++)
            {
                var next = new Dictionary<long, double>();
                foreach (var entry in height)
                {
                    var around = neighbours[entry.Key];
                    next[entry.Key] = around.Count == 0 ? entry.Value : (entry.Value + around.Sum(x => height[x])) / (around.Count + 1);
                }
                height = next;
            }

            foreach (var point in data.Roads.SelectMany(x => x.Points))
                if (point.Ele.HasValue)
                    point.Ele = height[point.Key];
        }

        /// <summary>
        /// The model of the roads given, in game units. Sets the scale and the height base of the data set.
        /// </summary>
        public static List<GisMeshPart> Build(GisDataset data, List<GisRoad> roads, bool ground, double groundMarginMeters)
        {
            var points = roads.SelectMany(x => x.Points).ToList();
            bool heights = points.Count > 0 && points.All(x => x.Ele.HasValue);
            data.ElevationBase = heights ? points.Min(x => x.Ele.Value) : 0;

            var major = new GisMeshPart() { Material = "Road", Color = new[] { 0.23f, 0.23f, 0.25f } };
            var minor = new GisMeshPart() { Material = "Path", Color = new[] { 0.55f, 0.47f, 0.36f } };
            var grass = new GisMeshPart() { Material = "Ground", Color = new[] { 0.30f, 0.50f, 0.22f } };

            double scale = data.UnitsPerMeter;
            double minX = double.MaxValue, maxX = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue;

            foreach (var road in roads)
            {
                bool isPath = road.Kind == "footway" || road.Kind == "path" || road.Kind == "cycleway" || road.Kind == "bridleway"
                    || road.Kind == "steps" || road.Kind == "track";
                var part = isPath ? minor : major;
                double half = road.WidthMeters * data.WidthScale * scale / 2;

                //The line of the road in game units, without points that repeat.
                var line = new List<double[]>();
                foreach (var point in road.Points)
                {
                    var p = data.ToCourse(point);
                    if (!heights)
                        p[1] = 0;
                    if (line.Count > 0 && Math.Abs(line[line.Count - 1][0] - p[0]) < 1e-3 && Math.Abs(line[line.Count - 1][2] - p[2]) < 1e-3)
                        continue;
                    line.Add(p);
                }
                bool closed = road.Closed && line.Count > 3;
                if (closed)
                    line.RemoveAt(line.Count - 1);
                if (line.Count < 2)
                    continue;

                foreach (var p in line)
                {
                    minX = Math.Min(minX, p[0] - half);
                    maxX = Math.Max(maxX, p[0] + half);
                    minZ = Math.Min(minZ, p[2] - half);
                    maxZ = Math.Max(maxZ, p[2] + half);
                }

                int count = line.Count;
                var left = new int[count];
                var right = new int[count];
                double along = 0;

                for (int i = 0; i < count; i++)
                {
                    var here = line[i];
                    double[] before = i > 0 ? line[i - 1] : (closed ? line[count - 1] : null);
                    double[] after = i < count - 1 ? line[i + 1] : (closed ? line[0] : null);

                    //The direction into and out of this point, and across the road between the two.
                    double inX = 0, inZ = 0, outX = 0, outZ = 0;
                    if (before != null) Normalize(here[0] - before[0], here[2] - before[2], out inX, out inZ);
                    if (after != null) Normalize(after[0] - here[0], after[2] - here[2], out outX, out outZ);
                    if (before == null) { inX = outX; inZ = outZ; }
                    if (after == null) { outX = inX; outZ = inZ; }

                    Normalize(inX + outX, inZ + outZ, out double dirX, out double dirZ);
                    if (dirX == 0 && dirZ == 0) { dirX = outX; dirZ = outZ; } //A turn back on itself.
                    double acrossX = -dirZ, acrossZ = dirX;

                    //Wider in a bend, so the band keeps its width; not beyond reason in a sharp one.
                    double cos = Math.Max(0.4, inX * dirX + inZ * dirZ);
                    double reach = half / cos;

                    if (i > 0)
                        along += Math.Sqrt(Sq(here[0] - line[i - 1][0]) + Sq(here[2] - line[i - 1][2]));
                    double v = along / (half * 2);

                    left[i] = part.Add(here[0] - acrossX * reach, here[1], here[2] - acrossZ * reach, 0, v);
                    right[i] = part.Add(here[0] + acrossX * reach, here[1], here[2] + acrossZ * reach, 1, v);

                    //A round patch closes the gap on the outside of a sharp bend and the end of a road, where others join.
                    bool sharp = before != null && after != null && inX * outX + inZ * outZ < 0.8;
                    if (sharp || before == null || after == null)
                        Disc(part, here, half);
                }

                int segments = closed ? count : count - 1;
                for (int i = 0; i < segments; i++)
                {
                    int j = (i + 1) % count;
                    part.Triangle(left[i], right[i], right[j]);
                    part.Triangle(left[i], right[j], left[j]);
                }
            }

            var parts = new List<GisMeshPart>();
            if (major.Indices.Count > 0) parts.Add(major);
            if (minor.Indices.Count > 0) parts.Add(minor);

            //Flat land below the roads. With heights there is none: it would cut through the hills.
            if (ground && !heights && parts.Count > 0)
            {
                double margin = groundMarginMeters * scale;
                double y = -0.3 * scale; //Clear of the roads, or the two flicker from afar.
                double tile = 20 * scale;
                int a = grass.Add(minX - margin, y, minZ - margin, (minX - margin) / tile, (minZ - margin) / tile);
                int b = grass.Add(maxX + margin, y, minZ - margin, (maxX + margin) / tile, (minZ - margin) / tile);
                int c = grass.Add(maxX + margin, y, maxZ + margin, (maxX + margin) / tile, (maxZ + margin) / tile);
                int d = grass.Add(minX - margin, y, maxZ + margin, (minX - margin) / tile, (maxZ + margin) / tile);
                grass.Triangle(a, b, c);
                grass.Triangle(a, c, d);
                parts.Add(grass);
            }
            return parts;
        }

        static double Sq(double value) => value * value;

        static void Normalize(double x, double z, out double nx, out double nz)
        {
            double length = Math.Sqrt(x * x + z * z);
            if (length < 1e-9)
            {
                nx = nz = 0;
                return;
            }
            nx = x / length;
            nz = z / length;
        }

        static void Disc(GisMeshPart part, double[] centre, double radius)
        {
            const int SIDES = 12;
            int middle = part.Add(centre[0], centre[1], centre[2], 0.5, 0.5);
            int first = -1, previous = -1;
            for (int i = 0; i < SIDES; i++)
            {
                double angle = i * 2 * Math.PI / SIDES;
                int rim = part.Add(centre[0] + Math.Cos(angle) * radius, centre[1], centre[2] + Math.Sin(angle) * radius,
                    0.5 + Math.Cos(angle) / 2, 0.5 + Math.Sin(angle) / 2);
                if (i == 0)
                    first = rim;
                else
                    part.Triangle(middle, previous, rim);
                previous = rim;
            }
            part.Triangle(middle, previous, first);
        }

        public static string TextureName(GisMeshPart part) => part.Texture ?? "gis_" + part.Material.ToLowerInvariant();

        //A small texture of one colour with a little grain, so the surface does not look like plastic.
        static void WriteTexture(string path, float[] color)
        {
            const int SIZE = 64;
            var random = new Random(7);
            using (var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(SIZE, SIZE))
            {
                for (int y = 0; y < SIZE; y++)
                {
                    for (int px = 0; px < SIZE; px++)
                    {
                        double grain = 0.92 + random.NextDouble() * 0.16;
                        image[px, y] = new SixLabors.ImageSharp.PixelFormats.Rgba32(
                            (byte)Math.Min(255, color[0] * grain * 255), (byte)Math.Min(255, color[1] * grain * 255), (byte)Math.Min(255, color[2] * grain * 255), 255);
                    }
                }
                using (var stream = File.Create(path))
                    SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, stream);
            }
        }

        //The direction each point faces: that of the triangles around it, large ones counting more.
        static double[][] Normals(GisMeshPart part)
        {
            var normals = new double[part.Positions.Count][];
            for (int i = 0; i < normals.Length; i++)
                normals[i] = new double[3];
            for (int i = 0; i < part.Indices.Count; i += 3)
            {
                double[] a = part.Positions[part.Indices[i]], b = part.Positions[part.Indices[i + 1]], c = part.Positions[part.Indices[i + 2]];
                double ux = b[0] - a[0], uy = b[1] - a[1], uz = b[2] - a[2], vx = c[0] - a[0], vy = c[1] - a[1], vz = c[2] - a[2];
                double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
                for (int k = 0; k < 3; k++)
                {
                    var normal = normals[part.Indices[i + k]];
                    normal[0] += nx; normal[1] += ny; normal[2] += nz;
                }
            }
            foreach (var normal in normals)
            {
                double length = Math.Sqrt(Sq(normal[0]) + Sq(normal[1]) + Sq(normal[2]));
                if (length < 1e-12) { normal[1] = 1; continue; }
                normal[0] /= length; normal[1] /= length; normal[2] /= length;
            }
            return normals;
        }

        static string N(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

        /// <summary>
        /// Writes the model as a COLLADA file, which the model importer reads. Large parts are split, as a mesh of the game holds 65535 points at most.
        /// </summary>
        public static void WriteDae(string path, List<GisMeshPart> parts)
        {
            const int MAX_POINTS = 60000;

            //Split into meshes that are small enough.
            var meshes = new List<GisMeshPart>();
            foreach (var part in parts)
            {
                if (part.Positions.Count <= MAX_POINTS)
                {
                    meshes.Add(part);
                    continue;
                }

                GisMeshPart piece = null;
                Dictionary<int, int> map = null;
                for (int i = 0; i < part.Indices.Count; i += 3)
                {
                    if (piece == null || piece.Positions.Count > MAX_POINTS - 3)
                    {
                        piece = new GisMeshPart() { Material = part.Material, Color = part.Color, Texture = part.Texture, Image = part.Image };
                        map = new Dictionary<int, int>();
                        meshes.Add(piece);
                    }
                    for (int k = 0; k < 3; k++)
                    {
                        int index = part.Indices[i + k];
                        if (!map.TryGetValue(index, out int mapped))
                        {
                            var p = part.Positions[index];
                            var t = part.TexCoords[index];
                            mapped = piece.Add(p[0], p[1], p[2], t[0], t[1]);
                            map[index] = mapped;
                        }
                        piece.Indices.Add(mapped);
                    }
                }
            }

            var x = new StringBuilder();
            x.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            x.AppendLine("<COLLADA xmlns=\"http://www.collada.org/2005/11/COLLADASchema\" version=\"1.4.1\">");
            x.AppendLine(" <asset><contributor><authoring_tool>Track Studio GIS import</authoring_tool></contributor>");
            x.AppendLine($"  <created>{DateTime.UtcNow:s}Z</created><modified>{DateTime.UtcNow:s}Z</modified>");
            x.AppendLine("  <unit name=\"meter\" meter=\"1\"/><up_axis>Y_UP</up_axis></asset>");

            var materials = meshes.GroupBy(m => m.Material).Select(g => g.First()).ToList();
            //Each material has a texture of its colour next to the model: the editor shows a material without texture in white.
            var written = new HashSet<string>();
            x.AppendLine(" <library_images>");
            foreach (var m in materials)
            {
                x.AppendLine($"  <image id=\"{m.Material}-img\" name=\"{TextureName(m)}\"><init_from>{TextureName(m)}.png</init_from></image>");
                if (!written.Add(TextureName(m)))
                    continue;
                string file = Path.Combine(Path.GetDirectoryName(path), TextureName(m) + ".png");
                if (m.Image == null)
                    WriteTexture(file, m.Color);
                else
                    using (var stream = File.Create(file))
                        SixLabors.ImageSharp.ImageExtensions.SaveAsPng(m.Image, stream);
            }
            x.AppendLine(" </library_images>");

            x.AppendLine(" <library_effects>");
            foreach (var m in materials)
                x.AppendLine($"  <effect id=\"{m.Material}-fx\"><profile_COMMON>" +
                    $"<newparam sid=\"{m.Material}-surface\"><surface type=\"2D\"><init_from>{m.Material}-img</init_from></surface></newparam>" +
                    $"<newparam sid=\"{m.Material}-sampler\"><sampler2D><source>{m.Material}-surface</source></sampler2D></newparam>" +
                    $"<technique sid=\"common\"><lambert><diffuse><texture texture=\"{m.Material}-sampler\" texcoord=\"UVMap\"/></diffuse></lambert></technique></profile_COMMON></effect>");
            x.AppendLine(" </library_effects>");

            x.AppendLine(" <library_materials>");
            foreach (var m in materials)
                x.AppendLine($"  <material id=\"{m.Material}\" name=\"{m.Material}\"><instance_effect url=\"#{m.Material}-fx\"/></material>");
            x.AppendLine(" </library_materials>");

            x.AppendLine(" <library_geometries>");
            for (int i = 0; i < meshes.Count; i++)
            {
                var m = meshes[i];
                string id = $"{m.Material}_{i}";
                int n = m.Positions.Count;
                x.AppendLine($"  <geometry id=\"{id}\" name=\"{id}\"><mesh>");

                x.Append($"   <source id=\"{id}-pos\"><float_array id=\"{id}-pos-array\" count=\"{n * 3}\">");
                foreach (var p in m.Positions) x.Append(N(p[0])).Append(' ').Append(N(p[1])).Append(' ').Append(N(p[2])).Append(' ');
                x.AppendLine($"</float_array><technique_common><accessor source=\"#{id}-pos-array\" count=\"{n}\" stride=\"3\">" +
                    "<param name=\"X\" type=\"float\"/><param name=\"Y\" type=\"float\"/><param name=\"Z\" type=\"float\"/></accessor></technique_common></source>");

                x.Append($"   <source id=\"{id}-nrm\"><float_array id=\"{id}-nrm-array\" count=\"{n * 3}\">");
                foreach (var normal in Normals(m)) x.Append(N(normal[0])).Append(' ').Append(N(normal[1])).Append(' ').Append(N(normal[2])).Append(' ');
                x.AppendLine($"</float_array><technique_common><accessor source=\"#{id}-nrm-array\" count=\"{n}\" stride=\"3\">" +
                    "<param name=\"X\" type=\"float\"/><param name=\"Y\" type=\"float\"/><param name=\"Z\" type=\"float\"/></accessor></technique_common></source>");

                x.Append($"   <source id=\"{id}-uv\"><float_array id=\"{id}-uv-array\" count=\"{n * 2}\">");
                foreach (var t in m.TexCoords) x.Append(N(t[0])).Append(' ').Append(N(t[1])).Append(' ');
                x.AppendLine($"</float_array><technique_common><accessor source=\"#{id}-uv-array\" count=\"{n}\" stride=\"2\">" +
                    "<param name=\"S\" type=\"float\"/><param name=\"T\" type=\"float\"/></accessor></technique_common></source>");

                x.AppendLine($"   <vertices id=\"{id}-vtx\"><input semantic=\"POSITION\" source=\"#{id}-pos\"/></vertices>");
                x.AppendLine($"   <triangles material=\"{m.Material}\" count=\"{m.Indices.Count / 3}\">");
                x.AppendLine($"    <input semantic=\"VERTEX\" source=\"#{id}-vtx\" offset=\"0\"/>");
                x.AppendLine($"    <input semantic=\"NORMAL\" source=\"#{id}-nrm\" offset=\"1\"/>");
                x.AppendLine($"    <input semantic=\"TEXCOORD\" source=\"#{id}-uv\" offset=\"2\" set=\"0\"/>");
                x.Append("    <p>");
                foreach (int index in m.Indices) x.Append(index).Append(' ').Append(index).Append(' ').Append(index).Append(' ');
                x.AppendLine("</p>");
                x.AppendLine("   </triangles>");
                x.AppendLine("  </mesh></geometry>");
            }
            x.AppendLine(" </library_geometries>");

            x.AppendLine(" <library_visual_scenes><visual_scene id=\"Scene\" name=\"Scene\">");
            for (int i = 0; i < meshes.Count; i++)
            {
                var m = meshes[i];
                string id = $"{m.Material}_{i}";
                x.AppendLine($"  <node id=\"{id}-node\" name=\"{id}\" type=\"NODE\"><matrix sid=\"transform\">1 0 0 0 0 1 0 0 0 0 1 0 0 0 0 1</matrix>" +
                    $"<instance_geometry url=\"#{id}\"><bind_material><technique_common><instance_material symbol=\"{m.Material}\" target=\"#{m.Material}\">" +
                    "<bind_vertex_input semantic=\"UVMap\" input_semantic=\"TEXCOORD\" input_set=\"0\"/></instance_material>" +
                    "</technique_common></bind_material></instance_geometry></node>");
            }
            x.AppendLine(" </visual_scene></library_visual_scenes>");
            x.AppendLine(" <scene><instance_visual_scene url=\"#Scene\"/></scene>");
            x.AppendLine("</COLLADA>");

            File.WriteAllText(path, x.ToString(), new UTF8Encoding(false));
        }
    }
}
