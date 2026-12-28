using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;

namespace TrackStudio.Mcp.Gis
{
    /// <summary>
    /// A grid of heights in the coordinates of a service. Row 0 is the northern edge.
    /// </summary>
    public class GeoRaster
    {
        public int Epsg;
        public int Width, Height;
        /// <summary>The western and northern edge, and the size of a pixel.</summary>
        public double West, North, StepX, StepY;
        public float[] Values;

        /// <summary>The height at a place, between the middles of the pixels around it. Null outside or without data.</summary>
        public double? Sample(double x, double y)
        {
            double px = (x - West) / StepX, py = (North - y) / StepY;
            if (px < 0 || py < 0 || px > Width || py > Height)
                return null;
            px = Math.Max(0, Math.Min(Width - 1, px - 0.5));
            py = Math.Max(0, Math.Min(Height - 1, py - 0.5));
            int c = Math.Min(Width - 1, (int)px), r = Math.Min(Height - 1, (int)py);
            int c1 = Math.Min(Width - 1, c + 1), r1 = Math.Min(Height - 1, r + 1);
            double fx = px - c, fy = py - r, sum = 0, weight = 0;
            Add(r, c, (1 - fx) * (1 - fy));
            Add(r, c1, fx * (1 - fy));
            Add(r1, c, (1 - fx) * fy);
            Add(r1, c1, fx * fy);
            return weight > 0.01 ? sum / weight : (double?)null;

            void Add(int row, int column, double w)
            {
                float v = Values[row * Width + column];
                if (float.IsNaN(v) || v < -1000 || v > 9000)
                    return;
                sum += v * w;
                weight += w;
            }
        }

        /// <summary>
        /// Heights as lines of x, y and z, on a regular grid. The coordinates are those of the middles of the pixels, or of their corners.
        /// </summary>
        public static GeoRaster FromXyz(Stream stream, int epsg)
        {
            var xs = new List<double>();
            var ys = new List<double>();
            var zs = new List<float>();
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            using (var reader = new StreamReader(stream))
            {
                string line;
                var separators = new[] { ' ', '\t', ';', ',' };
                while ((line = reader.ReadLine()) != null)
                {
                    var parts = line.Split(separators, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 3 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                        || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                        || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                        continue;
                    xs.Add(x); ys.Add(y); zs.Add(z);
                    minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                }
            }
            if (xs.Count < 4)
                throw new McpException("The height file has no lines of x, y and z.");

            double step = double.MaxValue;
            for (int i = 1; i < Math.Min(xs.Count, 5000); i++)
            {
                double d = Math.Max(Math.Abs(xs[i] - xs[i - 1]), 0);
                if (d > 1e-6) step = Math.Min(step, d);
            }
            if (step == double.MaxValue)
                step = Math.Abs(ys[1] - ys[0]);
            int width = (int)Math.Round((maxX - minX) / step) + 1, height = (int)Math.Round((maxY - minY) / step) + 1;
            if ((long)width * height > 60000000)
                throw new McpException("The height file is not a regular grid, or too large.");

            var raster = new GeoRaster() { Epsg = epsg, Width = width, Height = height, StepX = step, StepY = step, West = minX - step / 2, North = maxY + step / 2, Values = new float[width * height] };
            Array.Fill(raster.Values, float.NaN);
            for (int i = 0; i < xs.Count; i++)
                raster.Values[(int)Math.Round((maxY - ys[i]) / step) * width + (int)Math.Round((xs[i] - minX) / step)] = zs[i];
            return raster;
        }

        #region GeoTIFF

        /// <summary>
        /// Reads a GeoTIFF of one band: strips or tiles, without compression, LZW or deflate, with or without predictor. Of an overview pyramid the full image is read.
        /// </summary>
        public static GeoRaster FromTiff(byte[] data, int epsg)
        {
            if (data.Length < 8 || !(data[0] == 'I' && data[1] == 'I' && data[2] == 42 || data[0] == 'M' && data[1] == 'M' && data[3] == 42))
                throw new McpException("The answer is not a TIFF: " + GisSources.Short(System.Text.Encoding.UTF8.GetString(data, 0, Math.Min(300, data.Length))));
            bool big = data[0] == 'M';

            ulong U(long at, int size)
            {
                ulong value = 0;
                for (int i = 0; i < size; i++)
                    value |= (ulong)data[at + (big ? size - 1 - i : i)] << (8 * i);
                return value;
            }

            var tags = new Dictionary<int, double[]>();
            long ifd = (long)U(4, 4);
            int count = (int)U(ifd, 2);
            for (int i = 0; i < count; i++)
            {
                long entry = ifd + 2 + i * 12;
                int tag = (int)U(entry, 2), type = (int)U(entry + 2, 2);
                int n = (int)U(entry + 4, 4);
                int size = type == 3 ? 2 : type == 4 || type == 9 || type == 11 ? 4 : type == 12 ? 8 : type == 5 ? 8 : 1;
                long at = (long)n * size <= 4 ? entry + 8 : (long)U(entry + 8, 4);
                if (type == 5 || n > 10000000)
                    continue;
                var values = new double[n];
                for (int k = 0; k < n; k++)
                {
                    ulong raw = U(at + (long)k * size, size);
                    values[k] = type == 12 ? BitConverter.Int64BitsToDouble((long)raw) : type == 11 ? BitConverter.Int32BitsToSingle((int)raw) : raw;
                }
                tags[tag] = values;
            }

            double One(int tag, double fallback) => tags.TryGetValue(tag, out var v) && v.Length > 0 ? v[0] : fallback;

            int width = (int)One(256, 0), height = (int)One(257, 0), bits = (int)One(258, 1), compression = (int)One(259, 1);
            int samples = (int)One(277, 1), predictor = (int)One(317, 1), format = (int)One(339, 1);
            if (samples != 1 || !(format == 3 && (bits == 32 || bits == 64) || format != 3 && (bits == 16 || bits == 32)))
                throw new McpException($"The TIFF has {samples} bands of {bits} bits; one band of heights is needed.");
            if (compression != 1 && compression != 5 && compression != 8 && compression != 32946)
                throw new McpException($"The TIFF is packed in a way that is not read here (compression {compression}).");

            bool tiled = tags.ContainsKey(324);
            int blockWidth = tiled ? (int)One(322, width) : width;
            int blockHeight = tiled ? (int)One(323, height) : (int)Math.Min(height, One(278, height));
            var offsets = tags[tiled ? 324 : 273];
            var sizes = tags[tiled ? 325 : 279];
            int bytes = bits / 8, across = (width + blockWidth - 1) / blockWidth;

            var raster = new GeoRaster() { Epsg = epsg, Width = width, Height = height, Values = new float[width * height] };
            for (int block = 0; block < offsets.Length; block++)
            {
                int row0 = block / across * blockHeight, column0 = block % across * blockWidth;
                int rows = tiled ? blockHeight : Math.Min(blockHeight, height - row0);
                if (row0 >= height)
                    break;
                int stride = blockWidth * bytes;
                byte[] raw = new byte[stride * rows];
                int start = (int)offsets[block], length = (int)sizes[block];
                if (length == 0)
                {
                    for (int r = 0; r < rows && row0 + r < height; r++)
                        for (int c = 0; c < blockWidth && column0 + c < width; c++)
                            raster.Values[(row0 + r) * width + column0 + c] = float.NaN;
                    continue;
                }
                if (compression == 1)
                    Array.Copy(data, start, raw, 0, Math.Min(length, raw.Length));
                else if (compression == 5)
                    Lzw(data, start, length, raw);
                else
                {
                    using (var zip = new ZLibStream(new MemoryStream(data, start, length), CompressionMode.Decompress))
                    {
                        int done = 0, got;
                        while (done < raw.Length && (got = zip.Read(raw, done, raw.Length - done)) > 0)
                            done += got;
                    }
                }

                var line = new byte[stride];
                for (int r = 0; r < rows && row0 + r < height; r++)
                {
                    int at = r * stride;
                    bool bigLine = big;
                    if (predictor == 3)
                    {
                        //Bytes of the same rank lie together, highest first, each as the difference to the one before.
                        for (int k = 1; k < stride; k++)
                            raw[at + k] += raw[at + k - 1];
                        for (int c = 0; c < blockWidth; c++)
                            for (int k = 0; k < bytes; k++)
                                line[c * bytes + k] = raw[at + k * blockWidth + c];
                        bigLine = true;
                    }
                    else
                        Array.Copy(raw, at, line, 0, stride);

                    ulong before = 0;
                    for (int c = 0; c < blockWidth; c++)
                    {
                        ulong value = 0;
                        for (int k = 0; k < bytes; k++)
                            value |= (ulong)line[c * bytes + (bigLine ? bytes - 1 - k : k)] << (8 * k);
                        if (predictor == 2)
                        {
                            value += before;
                            if (bytes < 8) value &= (1UL << (8 * bytes)) - 1;
                            before = value;
                        }
                        if (column0 + c >= width)
                            continue;
                        double number = format == 3
                            ? (bits == 32 ? BitConverter.Int32BitsToSingle((int)(uint)value) : BitConverter.Int64BitsToDouble((long)value))
                            : format == 2 ? (bits == 16 ? (short)value : (int)(uint)value) : value;
                        raster.Values[(row0 + r) * width + column0 + c] = (float)number;
                    }
                }
            }

            if (tags.TryGetValue(33550, out var scale) && tags.TryGetValue(33922, out var tie) && scale.Length >= 2 && tie.Length >= 6)
            {
                raster.StepX = scale[0];
                raster.StepY = scale[1];
                raster.West = tie[3] - tie[0] * scale[0];
                raster.North = tie[4] + tie[1] * scale[1];
            }
            else if (tags.TryGetValue(34264, out var matrix) && matrix.Length >= 8)
            {
                raster.StepX = matrix[0];
                raster.StepY = -matrix[5];
                raster.West = matrix[3];
                raster.North = matrix[7];
            }
            else
                throw new McpException("The TIFF does not say where it lies.");
            return raster;
        }

        static void Lzw(byte[] data, int start, int length, byte[] output)
        {
            var prefix = new int[4097];
            var suffix = new byte[4097];
            var lengths = new int[4097];
            for (int i = 0; i < 256; i++) { suffix[i] = (byte)i; lengths[i] = 1; }
            int next = 258, size = 9, old = -1, done = 0, held = 0;
            long buffer = 0;
            int at = start, end = start + length;

            while (done < output.Length)
            {
                while (held < size && at < end) { buffer = (buffer << 8) | data[at++]; held += 8; }
                if (held < size)
                    return;
                int code = (int)((buffer >> (held - size)) & ((1 << size) - 1));
                held -= size;
                buffer &= (1L << held) - 1;
                if (code == 257)
                    return;
                if (code == 256) { next = 258; size = 9; old = -1; continue; }

                int source = code;
                bool repeat = old >= 0 && code >= next;
                if (repeat) source = old;
                int n = lengths[source];
                int write = done + n - 1, walk = source;
                byte first = 0;
                for (int i = 0; i < n; i++, write--)
                {
                    first = suffix[walk];
                    if (write < output.Length) output[write] = first;
                    walk = prefix[walk];
                }
                done += n;
                if (repeat && done < output.Length) output[done++] = first;

                if (old >= 0 && next < 4096)
                {
                    prefix[next] = old;
                    suffix[next] = first;
                    lengths[next] = lengths[old] + 1;
                    next++;
                }
                old = code;
                if (next >= 4095) size = 12;
                else if (next >= 2047) size = 12;
                else if (next >= 1023) size = 11;
                else if (next >= 511) size = 10;
            }
        }

        #endregion
    }
}
