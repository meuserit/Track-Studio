using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace TrackStudio.Mcp.Gis
{
    /// <summary>
    /// One service of a region, as in GeoSources.json.
    /// </summary>
    public class GeoService
    {
        public string Region, Name, Attribution;
        public JObject Data;

        public string Type => (string)Data["type"];
        public string Url => (string)Data["url"];
        public string Layer => (string)Data["layer"];
        public int Epsg => (int?)Data["crs"] ?? 3857;
    }

    /// <summary>
    /// Fetches aerial images, terrain and buildings from the geodata services of the states and countries.
    /// </summary>
    public static class GeoServices
    {
        const int PARALLEL = 4;

        #region Regions

        public static List<JObject> Regions()
        {
            var list = new List<JObject>();
            string own = Path.Combine(AppContext.BaseDirectory, "Lib", "GeoSources.json");
            if (File.Exists(own))
                list.AddRange(((JArray)JObject.Parse(File.ReadAllText(own))["regions"]).Cast<JObject>());
            using (var stream = typeof(GeoServices).Assembly.GetManifestResourceStream("GeoSources.json"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                list.AddRange(((JArray)JObject.Parse(reader.ReadToEnd())["regions"]).Cast<JObject>());
            return list;
        }

        /// <summary>
        /// The region of a place as codes, the state before the country: DE-NW, DE.
        /// </summary>
        public static List<string> Locate(double lat, double lon)
        {
            string body = GisSources.Get($"https://nominatim.openstreetmap.org/reverse?format=jsonv2&zoom=8&lat={GisSources.Number(Math.Round(lat, 3))}&lon={GisSources.Number(Math.Round(lon, 3))}");
            var codes = new List<string>();
            if (JObject.Parse(body)["address"] is JObject address)
            {
                codes.AddRange(address.Properties().Where(x => x.Name.StartsWith("ISO3166-2")).OrderByDescending(x => x.Name).Select(x => (string)x.Value));
                if (address["country_code"] != null)
                    codes.Add(((string)address["country_code"]).ToUpperInvariant());
            }
            return codes;
        }

        /// <summary>
        /// The services of a kind for a place, the best first.
        /// </summary>
        public static List<GeoService> Find(string kind, List<string> codes)
        {
            var regions = Regions();
            var found = new List<GeoService>();
            foreach (string code in codes.Concat(new[] { "*" }))
                foreach (var region in regions.Where(x => ((string)x["id"]).Equals(code, StringComparison.OrdinalIgnoreCase)))
                    if (region[kind] is JObject service)
                        found.Add(new GeoService() { Region = (string)region["id"], Name = (string)region["name"], Attribution = (string)service["attribution"] ?? (string)region["attribution"], Data = service });
            return found;
        }

        #endregion

        #region Download

        const int KEEP_DAYS = 30;

        //The folder of earlier downloads. What is too old goes when it is first used.
        static readonly Lazy<string> Store = new Lazy<string>(() =>
        {
            string folder = Path.Combine(Path.GetTempPath(), "TrackStudio-gis");
            foreach (var file in Directory.CreateDirectory(folder).GetFiles())
            {
                try
                {
                    if (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-KEEP_DAYS))
                        file.Delete();
                }
                catch (IOException) { } //Read by another editor.
            }
            return folder;
        });

        /// <summary>
        /// Downloads an address, or takes it from the folder of earlier downloads. Null if the service has no such file.
        /// </summary>
        public static byte[] Fetch(string url, bool missingIsNull = false, Func<byte[], bool> valid = null, bool large = false)
        {
            string folder = Store.Value;
            string path;
            using (var hash = SHA256.Create())
                path = Path.Combine(folder, BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(url))).Replace("-", "").Substring(0, 40));
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-KEEP_DAYS))
                return File.ReadAllBytes(path);

            string host = new Uri(url).Host;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using (var response = (large ? GisSources.HttpFiles : GisSources.Http).GetAsync(url).GetAwaiter().GetResult())
                    {
                        byte[] body = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                        int status = (int)response.StatusCode;
                        if (missingIsNull && status == 404)
                            return null;
                        if (!response.IsSuccessStatusCode)
                        {
                            if ((status == 429 || status >= 500) && attempt < 2)
                            {
                                System.Threading.Thread.Sleep(1500 * (attempt + 1));
                                continue;
                            }
                            throw new McpException($"{host} answered {status} {response.ReasonPhrase}.");
                        }
                        if (valid != null && !valid(body))
                            throw new McpException($"{host} answered with something else than asked for: {GisSources.Short(Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 400)))}");

                        //Under another name first, so a broken download is never taken for a file.
                        string part = path + "." + Guid.NewGuid().ToString("N");
                        File.WriteAllBytes(part, body);
                        File.Move(part, path, true);
                        return body;
                    }
                }
                catch (Exception ex) when (!(ex is McpException))
                {
                    if (attempt >= 2)
                        throw new McpException($"{host} cannot be reached: {(ex.InnerException ?? ex).Message}");
                    System.Threading.Thread.Sleep(1000 * (attempt + 1));
                }
            }
        }

        static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        static string With(string url, string query) => url + (url.Contains("?") ? (url.EndsWith("?") || url.EndsWith("&") ? "" : "&") : "?") + query;

        #endregion

        #region Images

        static bool IsImage(byte[] body) => body.Length > 4 && (body[0] == 0xFF && body[1] == 0xD8 || body[0] == 0x89 && body[1] == 'P');

        /// <summary>
        /// An aerial image of a box in the coordinates of the service.
        /// </summary>
        public static Image<Rgba32> FetchImage(GeoService service, double west, double south, double east, double north, int width, int height)
        {
            string box = $"{N(west)},{N(south)},{N(east)},{N(north)}";
            string url;
            switch (service.Type)
            {
                case "wms":
                    string version = (string)service.Data["version"] ?? "1.1.1";
                    url = With(service.Url, $"SERVICE=WMS&VERSION={version}&REQUEST=GetMap&LAYERS={service.Layer}&STYLES=&{(version == "1.3.0" ? "CRS" : "SRS")}=EPSG:{service.Epsg}" +
                        $"&BBOX={box}&WIDTH={width}&HEIGHT={height}&FORMAT=image/jpeg");
                    break;
                case "arcgis-image":
                    url = $"{service.Url}/exportImage?bbox={box}&bboxSR={service.Epsg}&imageSR={service.Epsg}&size={width},{height}&format=jpg&f=image";
                    break;
                case "arcgis-map":
                    url = $"{service.Url}/export?bbox={box}&bboxSR={service.Epsg}&imageSR={service.Epsg}&size={width},{height}&format=jpg&f=image";
                    break;
                case "xyz":
                    return FromTiles(service, west, south, east, north, width, height);
                default:
                    throw new McpException($"Images of the type '{service.Type}' are not known.");
            }
            return Image.Load<Rgba32>(Fetch(url, false, IsImage));
        }

        const double WORLD = 20037508.342789244;

        //The square map tiles that cover a box.
        static void TileRange(GeoService service, double west, double south, double east, double north, double unitsPerPixel, out int zoom, out double size, out int x0, out int y0, out int x1, out int y1)
        {
            zoom = (int)Math.Ceiling(Math.Log(2 * WORLD / 256 / unitsPerPixel, 2) - 0.2);
            zoom = Math.Max(1, Math.Min((int?)service.Data["max_zoom"] ?? 18, zoom));
            size = 2 * WORLD / (1 << zoom);
            x0 = (int)Math.Floor((west + WORLD) / size);
            x1 = (int)Math.Floor((east + WORLD) / size);
            y0 = (int)Math.Floor((WORLD - north) / size);
            y1 = (int)Math.Floor((WORLD - south) / size);
        }

        static string TileUrl(GeoService service, int zoom, int x, int y) => service.Url.Replace("{z}", zoom.ToString()).Replace("{x}", x.ToString()).Replace("{y}", y.ToString());

        static Image<Rgba32> FromTiles(GeoService service, double west, double south, double east, double north, int width, int height)
        {
            TileRange(service, west, south, east, north, (east - west) / width, out int zoom, out double size, out int x0, out int y0, out int x1, out int y1);
            var tiles = Tiles(service, zoom, x0, y0, x1, y1);
            var image = new Image<Rgba32>(width, height);
            for (int py = 0; py < height; py++)
            {
                double y = north - (py + 0.5) * (north - south) / height;
                for (int px = 0; px < width; px++)
                {
                    double x = west + (px + 0.5) * (east - west) / width;
                    double tx = (x + WORLD) / size, ty = (WORLD - y) / size;
                    if (tiles.TryGetValue(((int)tx, (int)ty), out var tile) && tile != null)
                        image[px, py] = tile[Math.Min(tile.Width - 1, (int)((tx - (int)tx) * tile.Width)), Math.Min(tile.Height - 1, (int)((ty - (int)ty) * tile.Height))];
                }
            }
            foreach (var tile in tiles.Values)
                tile?.Dispose();
            return image;
        }

        static Dictionary<(int, int), Image<Rgba32>> Tiles(GeoService service, int zoom, int x0, int y0, int x1, int y1)
        {
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > 400)
                throw new McpException("The area needs too many map tiles. Take a smaller area or a coarser image.");
            var places = new List<(int, int)>();
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    places.Add((x, y));
            var tiles = new Dictionary<(int, int), Image<Rgba32>>();
            Each(places, place =>
            {
                byte[] body = Fetch(TileUrl(service, zoom, place.Item1, place.Item2), true, IsImage);
                var tile = body == null ? null : Image.Load<Rgba32>(body);
                lock (tiles)
                    tiles[place] = tile;
            });
            return tiles;
        }

        /// <summary>Runs downloads side by side, few enough not to burden a service. The first error is thrown as it is.</summary>
        public static void Each<T>(IEnumerable<T> items, Action<T> action)
        {
            try
            {
                Parallel.ForEach(items, new ParallelOptions() { MaxDegreeOfParallelism = PARALLEL }, action);
            }
            catch (AggregateException ex)
            {
                throw ex.Flatten().InnerExceptions[0];
            }
        }

        #endregion

        #region Terrain

        /// <summary>
        /// The heights of a box given in degrees.
        /// </summary>
        public static List<GeoRaster> FetchTerrain(GeoService service, double south, double west, double north, double east)
        {
            Box(service.Epsg, south, west, north, east, out double x0, out double y0, out double x1, out double y1);
            x0 -= 40; y0 -= 40; x1 += 40; y1 += 40;
            var rasters = new List<GeoRaster>();
            double extent = Math.Max(x1 - x0, y1 - y0);

            switch (service.Type)
            {
                case "wcs":
                    var axes = (JArray)service.Data["axes"];
                    x0 = Math.Floor(x0); y0 = Math.Floor(y0); x1 = Math.Ceiling(x1); y1 = Math.Ceiling(y1);
                    string factor = extent > 1500 ? "&SCALEFACTOR=" + N(1500 / extent) : "";
                    rasters.Add(GeoRaster.FromTiff(Fetch(With(service.Url, $"SERVICE=WCS&VERSION=2.0.1&REQUEST=GetCoverage&COVERAGEID={service.Layer}&FORMAT=image/tiff" +
                        $"&SUBSET={axes[0]}({N(x0)},{N(x1)})&SUBSET={axes[1]}({N(y0)},{N(y1)}){factor}"), false, IsTiff), service.Epsg));
                    break;

                case "arcgis-image":
                {
                    int w = Pixels(x1 - x0, extent), h = Pixels(y1 - y0, extent);
                    rasters.Add(GeoRaster.FromTiff(Fetch($"{service.Url}/exportImage?bbox={N(x0)},{N(y0)},{N(x1)},{N(y1)}&bboxSR={service.Epsg}&imageSR={service.Epsg}" +
                        $"&size={w},{h}&format=tiff&pixelType=F32&interpolation=RSP_BilinearInterpolation&f=image", false, IsTiff), service.Epsg));
                    break;
                }

                case "wms-bil":
                {
                    int w = Pixels(x1 - x0, extent), h = Pixels(y1 - y0, extent);
                    byte[] body = Fetch(With(service.Url, $"SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={service.Layer}&STYLES=&CRS=EPSG:{service.Epsg}" +
                        $"&BBOX={N(x0)},{N(y0)},{N(x1)},{N(y1)}&WIDTH={w}&HEIGHT={h}&FORMAT=image/x-bil;bits=32"), false, x => x.Length == w * h * 4);
                    var raster = new GeoRaster() { Epsg = service.Epsg, Width = w, Height = h, West = x0, North = y1, StepX = (x1 - x0) / w, StepY = (y1 - y0) / h, Values = new float[w * h] };
                    Buffer.BlockCopy(body, 0, raster.Values, 0, body.Length);
                    rasters.Add(raster);
                    break;
                }

                case "terrarium":
                {
                    TileRange(service, x0, y0, x1, y1, Math.Max(3, extent / 1500), out int zoom, out double size, out int tx0, out int ty0, out int tx1, out int ty1);
                    foreach (var tile in Tiles(service, zoom, tx0, ty0, tx1, ty1))
                    {
                        if (tile.Value == null)
                            continue;
                        var raster = new GeoRaster()
                        {
                            Epsg = service.Epsg, Width = tile.Value.Width, Height = tile.Value.Height,
                            West = tile.Key.Item1 * size - WORLD, North = WORLD - tile.Key.Item2 * size,
                            StepX = size / tile.Value.Width, StepY = size / tile.Value.Height, Values = new float[tile.Value.Width * tile.Value.Height],
                        };
                        for (int y = 0; y < raster.Height; y++)
                            for (int x = 0; x < raster.Width; x++)
                            {
                                var c = tile.Value[x, y];
                                raster.Values[y * raster.Width + x] = c.R * 256f + c.G + c.B / 256f - 32768;
                            }
                        tile.Value.Dispose();
                        rasters.Add(raster);
                    }
                    break;
                }

                case "tiles":
                case "stac":
                    Each(TileFiles(service, south, west, north, east, x0, y0, x1, y1), url =>
                    {
                        byte[] body = Fetch(url, true, null, true);
                        if (body == null)
                            return;
                        foreach (var raster in ReadHeights(body, service.Epsg))
                            lock (rasters)
                                rasters.Add(raster);
                    });
                    break;

                default:
                    throw new McpException($"Terrain of the type '{service.Type}' is not known.");
            }
            if (rasters.Count == 0)
                throw new McpException($"{new Uri(service.Url).Host} has no heights for this area.");
            return rasters;
        }

        static int Pixels(double length, double extent) => Math.Max(2, (int)Math.Round(length / Math.Max(1, extent / 1500)));

        static bool IsTiff(byte[] body) => body.Length > 100 && (body[0] == 'I' && body[1] == 'I' || body[0] == 'M' && body[1] == 'M');

        /// <summary>Heights from a file: GeoTIFF, lines of x y z, or a ZIP of these.</summary>
        public static List<GeoRaster> ReadHeights(byte[] body, int epsg)
        {
            if (IsTiff(body))
                return new List<GeoRaster>() { GeoRaster.FromTiff(body, epsg) };
            if (!IsZip(body))
                return new List<GeoRaster>() { GeoRaster.FromXyz(new MemoryStream(body), epsg) };
            var list = new List<GeoRaster>();
            foreach (var (name, data) in Unzip(body, ".tif", ".tiff", ".xyz", ".asc", ".txt"))
                if (!name.EndsWith(".txt") || list.Count == 0)
                    list.Add(IsTiff(data) ? GeoRaster.FromTiff(data, epsg) : GeoRaster.FromXyz(new MemoryStream(data), epsg));
            return list;
        }

        /// <summary>The height at a place in degrees, from the first raster that has one.</summary>
        public static double? HeightAt(List<GeoRaster> rasters, double lat, double lon)
        {
            int epsg = 0;
            double x = 0, y = 0;
            foreach (var raster in rasters)
            {
                if (raster.Epsg != epsg)
                    GeoProjection.Forward(epsg = raster.Epsg, lat, lon, out x, out y);
                var height = raster.Sample(x, y);
                if (height.HasValue)
                    return height;
            }
            return null;
        }

        #endregion

        #region Files of a service

        public static void Box(int epsg, double south, double west, double north, double east, out double x0, out double y0, out double x1, out double y1)
        {
            x0 = y0 = double.MaxValue;
            x1 = y1 = double.MinValue;
            foreach (var (lat, lon) in new[] { (south, west), (south, east), (north, west), (north, east), ((south + north) / 2, west), ((south + north) / 2, east), (south, (west + east) / 2), (north, (west + east) / 2) })
            {
                GeoProjection.Forward(epsg, lat, lon, out double x, out double y);
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
        }

        /// <summary>
        /// The addresses of the files that cover a box: tiles named after their south west corner in kilometres, or what a STAC catalogue lists.
        /// </summary>
        public static List<string> TileFiles(GeoService service, double south, double west, double north, double east, double x0, double y0, double x1, double y1)
        {
            var urls = new List<string>();
            if (service.Type == "stac")
            {
                string box = string.Join(",", new[] { west, south, east, north }.Select(GisSources.Number));
                var items = (JArray)JObject.Parse(GisSources.Get($"{service.Url}?collections={service.Layer}&bbox={box}&limit=100"))["features"];
                //Of the same tile there can be several years: the last one.
                foreach (var tile in items.GroupBy(x => string.Join(",", ((JArray)x["bbox"]).Select(v => Math.Round((double)v, 3)))))
                {
                    var asset = tile.OrderByDescending(x => (string)x["id"], StringComparer.Ordinal).First()["assets"]?[(string)service.Data["asset"]];
                    if (asset != null)
                        urls.Add((string)asset["href"]);
                }
            }
            else
            {
                int size = (int?)service.Data["tile"] ?? 1;
                int offsetE = (int?)service.Data["offset"]?[0] ?? 0, offsetN = (int?)service.Data["offset"]?[1] ?? 0;
                int Floor(double value, int offset) => (int)Math.Floor((value / 1000 - offset) / size) * size + offset;
                for (int e = Floor(x0, offsetE); e <= x1 / 1000; e += size)
                    for (int n = Floor(y0, offsetN); n <= y1 / 1000; n += size)
                        urls.Add(service.Url.Replace("{E}", e.ToString()).Replace("{N}", n.ToString()));
            }
            if (urls.Count > 40)
                throw new McpException($"The area needs {urls.Count} files of {new Uri(service.Url).Host}. Take a smaller area.");
            return urls;
        }

        public static bool IsZip(byte[] body) => body.Length > 4 && body[0] == 'P' && body[1] == 'K';

        public static List<(string, byte[])> Unzip(byte[] body, params string[] extensions)
        {
            const long LIMIT = 1500000000;
            var files = new List<(string, byte[])>();
            using (var zip = new ZipArchive(new MemoryStream(body), ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    if (!extensions.Any(x => entry.Name.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (entry.Length > LIMIT)
                        throw new McpException($"{entry.Name} in the download is too large.");
                    using (var stream = entry.Open())
                    using (var memory = new MemoryStream())
                    {
                        stream.CopyTo(memory);
                        files.Add((entry.Name.ToLowerInvariant(), memory.ToArray()));
                    }
                }
            }
            return files;
        }

        #endregion
    }
}
