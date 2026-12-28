using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using CafeLibrary;
using CafeLibrary.Rendering;
using MapStudio.UI;
using Toolbox.Core;
using TrackStudio.Mcp.Gis;

namespace TrackStudio.Mcp
{
    /// <summary>
    /// Tools that bring the land around the roads into a course, from the geodata services of states and countries.
    /// </summary>
    public static partial class McpTools
    {
        static void InitGeoTools()
        {
            AddBackground("geo_sources", "Lists the official geodata services gis_export_scene knows: aerial images, terrain, buildings and 3D meshes of the German states and of other countries, with their licences. " +
                "With a place or centre: what would be used there. What a region lacks comes from worldwide data. More services can be added in the file Lib/GeoSources.json next to the program.",
                Schema("place:string:A place to look up.",
                       "center:array:[lat, lon] of a place.",
                       "region:string:Only this region, as an ISO 3166 code: DE-NW, FR."), GeoSourcesList);

            AddBackground("gis_export_scene", "Makes the model of the imported roads with the real land around them: terrain, aerial images as its textures, and buildings, from official geodata " +
                "(in Germany the surveying offices of the states), else from worldwide data and OpenStreetMap. Takes the place of gis_export_model. The roads get the heights of the terrain. " +
                "Writes <name>.dae and its textures. The result names the sources, which a course made from them must credit. Then: new_file with model_path, import_textures, import_collision, gis_add_route_paths. " +
                "Downloads are kept for 30 days. They can take minutes: the building files of Bavaria and Rhineland-Palatinate have up to 160 MB each; buildings osm is quick everywhere. " +
                "If the client gives up waiting, the call goes on and a second call finds its downloads. Give a route with corridor_m to keep the area small.",
                Schema("out_dir!:string:The folder to write the files to.",
                       "name:string:The name of the files. Default gis_course.",
                       ROUTE_ROAD, ROUTE_WAYPOINTS, ROUTE_CLOSED,
                       "corridor_m:number:With a route: only the roads within this distance of it, in metres, cut off there. 0 for the route alone. Default: all roads.",
                       "margin_m:number:How far the land reaches beyond the roads, in metres. Default 100.",
                       "terrain:string:auto (default): official terrain, else worldwide. world: worldwide terrain only. none: a flat course.",
                       "imagery:string:auto (default) or none.",
                       "buildings:string:auto (default): official models with roof shapes (LoD2) where there are any, else outlines of OpenStreetMap. osm: always OpenStreetMap. none.",
                       "facades:string:drawn (default): walls with drawn windows. mesh: photos of the walls from the official 3D mesh, where the region has one (North Rhine-Westphalia, Digitaler Zwilling). Downloads about 1 MB per 50 m square.",
                       "max_mesh_tiles:integer:With facades mesh: the most tiles of the mesh to download, those nearest to the route first. Default 300.",
                       "region:string:The region to take the services of, as an ISO 3166 code (DE-NW, FR). Default: where the roads are.",
                       "terrain_files:strings:Terrain from files in place of a service: GeoTIFF, lines of x y z, or a ZIP of these.",
                       "building_files:strings:Buildings from CityGML files, or ZIPs of these, in place of a service.",
                       "files_epsg:integer:The coordinate system of the files. Default 25832 (UTM 32).",
                       "grid_m:number:The size of the squares of the land, in metres. Default 10.",
                       "resolution_m:number:Metres per pixel of the aerial images. Default 0.4. Coarser if max_textures would not do.",
                       "texture_size:integer:The size of each aerial image in pixels: 512, 1024 or 2048. Default 1024.",
                       "max_textures:integer:The most aerial images. Default 16.",
                       "max_buildings:integer:The most buildings, those nearest to the route first. Default 2000.",
                       "units_per_meter:number:Game units per metre. Default 20.",
                       "width_scale:number:How much wider than in reality the roads are made. Default 2.5. In towns take less (1.25 with units_per_meter 40), or the houses at the road are in the way.",
                       "elevation_scale:number:Exaggerates (above 1) or flattens (below 1) the heights. Default 1.",
                       "kinds:strings:Only roads of these kinds. Default: all imported.",
                       "origin:string:What lies at the origin of the course: center (of the imported area) or route_start. Default: route_start with a route, else center."), GisExportScene);

            Add("import_textures", "Imports image files as textures into a model that is open, without a dialog. A texture of the same name is replaced.",
                Schema("files!:strings:The full paths of the images (.png, .jpg, .tga, .dds ...). The file name becomes the name of the texture.",
                       "node:string:The Textures folder to import to, by id or path. Default: that of the course model.",
                       "format:string:The format to encode to. Default BC1_SRGB. With transparency: BC3_SRGB."), ImportTextureFiles);
        }

        static JObject ServiceInfo(GeoService service) => new JObject()
        {
            ["region"] = service.Region, ["name"] = service.Name, ["type"] = service.Type, ["host"] = service.Url == null ? "OpenStreetMap" : new Uri(service.Url).Host, ["attribution"] = service.Attribution,
        };

        static readonly string[] GeoKinds = { "imagery", "terrain", "buildings", "mesh" };

        static object GeoSourcesList(JObject args)
        {
            string place = (string)args["place"], region = (string)args["region"];
            if (!string.IsNullOrEmpty(place) || args["center"] != null)
            {
                double lat, lon;
                string found = null;
                if (args["center"] != null)
                {
                    var center = Numbers(args["center"], 2, "center");
                    lat = center[0];
                    lon = center[1];
                }
                else
                    GisSources.FindPlace(place, null, out lat, out lon, out _, out found);
                var codes = GeoServices.Locate(lat, lon);
                var result = new JObject() { ["place"] = found, ["region"] = new JArray(codes) };
                foreach (string kind in GeoKinds)
                    result[kind] = new JArray(GeoServices.Find(kind, codes).Select(ServiceInfo));
                return result;
            }

            var regions = GeoServices.Regions().Where(x => string.IsNullOrEmpty(region) || ((string)x["id"]).Equals(region.Trim(), StringComparison.OrdinalIgnoreCase));
            return new JObject()
            {
                ["regions"] = new JArray(regions.Select(x => new JObject()
                {
                    ["id"] = x["id"], ["name"] = x["name"], ["has"] = new JArray(GeoKinds.Where(k => x[k] != null)), ["attribution"] = x["attribution"],
                })),
                ["hint"] = "What a region lacks comes from the region *: worldwide terrain and satellite images, and buildings of OpenStreetMap.",
            };
        }

        static string Choice(JObject args, string name, params string[] choices)
        {
            string value = ((string)args[name] ?? choices[0]).Trim().ToLowerInvariant();
            return choices.Contains(value) ? value : throw new McpException($"{name} is {string.Join(", ", choices)}.");
        }

        static double Within(JObject args, string name, double fallback, double min, double max)
        {
            double value = (double?)args[name] ?? fallback;
            return value >= min && value <= max ? value : throw new McpException($"{name} is from {min} to {max}.");
        }

        static List<string> ExistingFiles(JObject args, string name)
        {
            var files = (args[name] as JArray)?.Select(x => Path.GetFullPath((string)x)).ToList() ?? new List<string>();
            string missing = files.FirstOrDefault(x => !File.Exists(x));
            return missing == null ? files : throw new McpException($"The file {missing} does not exist.");
        }

        //The parts of the roads that lie near the route.
        static List<GisRoad> CutToCorridor(GisDataset data, List<GisRoad> roads, GisRoute route, double corridor)
        {
            var onRoute = new HashSet<long>(route.Points.Select(x => x.Key));
            var near = GisRouter.Resample(route, 10).Points.Select(x => { data.Project(x, out double x0, out double z0); return (x0, z0); }).ToList();
            bool Keep(GisPoint point)
            {
                if (onRoute.Contains(point.Key))
                    return true;
                if (corridor <= 0)
                    return false;
                data.Project(point, out double x, out double z);
                return near.Any(p => (p.x0 - x) * (p.x0 - x) + (p.z0 - z) * (p.z0 - z) <= corridor * corridor);
            }

            var result = new List<GisRoad>();
            foreach (var road in roads)
            {
                var piece = new List<GisPoint>();
                foreach (var point in road.Points.Append(null))
                {
                    if (point != null && Keep(point))
                    {
                        piece.Add(point);
                        continue;
                    }
                    if (piece.Count > 1)
                        result.Add(new GisRoad() { Id = road.Id, Name = road.Name, Kind = road.Kind, Tags = road.Tags, Points = piece });
                    piece = new List<GisPoint>();
                }
            }
            return result;
        }

        static object GisExportScene(JObject args)
        {
            var options = new GeoSceneOptions()
            {
                Terrain = Choice(args, "terrain", "auto", "world", "none"),
                Imagery = Choice(args, "imagery", "auto", "none"),
                Buildings = Choice(args, "buildings", "auto", "osm", "none"),
                Facades = Choice(args, "facades", "drawn", "mesh"),
                MaxMeshTiles = (int)Within(args, "max_mesh_tiles", 300, 1, 3000),
                TerrainFiles = ExistingFiles(args, "terrain_files"),
                BuildingFiles = ExistingFiles(args, "building_files"),
                FilesEpsg = (int?)args["files_epsg"] ?? 25832,
                Margin = Within(args, "margin_m", 100, 10, 2000),
                Grid = Within(args, "grid_m", 10, 2, 100),
                Resolution = Within(args, "resolution_m", 0.4, 0.05, 20),
                TextureSize = (int)Within(args, "texture_size", 1024, 256, 2048),
                MaxTextures = (int)Within(args, "max_textures", 16, 1, 64),
                MaxBuildings = (int)Within(args, "max_buildings", 2000, 0, 20000),
            };
            if ((options.TextureSize & (options.TextureSize - 1)) != 0)
                throw new McpException("texture_size is 256, 512, 1024 or 2048.");
            string region = ((string)args["region"])?.Trim();
            if (!string.IsNullOrEmpty(region))
            {
                options.Region = new List<string>() { region };
                if (region.Contains("-"))
                    options.Region.Add(region.Split('-')[0]);
                if (!GeoServices.Regions().Any(x => options.Region.Contains((string)x["id"], StringComparer.OrdinalIgnoreCase)))
                    throw new McpException($"No services are listed for the region '{region}'. See geo_sources.");
            }

            lock (GisLock)
            {
                var data = GisData();
                //Before the route is read, so that it has the same points as the roads.
                data.Densify(Math.Max(8, options.Grid));
                var selected = ReadExport(data, args, out var route, out string folder, out string name);
                if (args["corridor_m"] != null)
                    selected = CutToCorridor(data, selected, route, Math.Max(0, (double)args["corridor_m"]));

                var scene = new GeoScene(data, selected, route, options);
                scene.FetchHeights();
                var parts = GisMesh.Build(data, selected, false, 0);
                if (parts.Count == 0)
                    throw new McpException("The roads gave no triangles.");
                scene.Build();
                parts.AddRange(scene.Parts.Where(x => x.Indices.Count > 0));

                Directory.CreateDirectory(folder);
                string dae = Path.Combine(folder, name + ".dae");
                GisMesh.WriteDae(dae, parts);

                var result = new JObject()
                {
                    ["model"] = dae,
                    ["ways"] = selected.Count,
                    ["points"] = parts.Sum(x => x.Positions.Count),
                    ["triangles"] = parts.Sum(x => x.Indices.Count / 3),
                    ["materials"] = new JArray(parts.Select(x => x.Material)),
                    ["textures"] = new JArray(parts.Select(x => Path.Combine(folder, GisMesh.TextureName(x) + ".png"))),
                    ["units_per_meter"] = data.UnitsPerMeter,
                    ["width_scale"] = data.WidthScale,
                    ["origin"] = new JArray(data.OriginLat, data.OriginLon),
                };
                result.Merge(scene.Report);
                if (route != null)
                    result["route"] = RouteInfo(data, route);
                result["next"] = "new_file with model_path = model; import_textures with files = textures; import_collision with path = model; gis_add_route_paths with the same route.";

                foreach (var part in parts)
                    part.Image?.Dispose();
                return result;
            }
        }

        static object ImportTextureFiles(JObject args)
        {
            var files = ExistingFiles(args, "files");
            if (files.Count == 0)
                throw new McpException("files names no image.");
            string format = (string)args["format"] ?? "BC1_SRGB";
            if (!Enum.TryParse(format, true, out TexFormat encoding))
                throw new McpException($"The format '{format}' is not known.");

            string spec = (string)args["node"];
            var node = spec != null ? FindNode(spec) : AllNodes().Select(x => x.Key).OfType<TextureFolder>().FirstOrDefault();
            if (!(node is TextureFolder folder))
                throw new McpException(spec != null ? $"The node '{spec}' is no Textures folder." : "No model with a Textures folder is open.");

            //By reflection: the type of the model file is not referenced by this project.
            bool isSwitch = (bool)GetMember(GetMember(folder, "ResFile"), "IsPlatformSwitch");
            //As the editor does it, without its dialog.
            var dialog = new TextureDialog(isSwitch ? typeof(BntxTexture) : typeof(FtexTexture), encoding);
            var imported = new JArray();
            foreach (string file in files)
            {
                string extension = Path.GetExtension(file).ToLowerInvariant();
                if (extension == ".dds" || extension == ".bftex")
                {
                    Call(folder, "AddTexture", file);
                    imported.Add(Path.GetFileNameWithoutExtension(file));
                    continue;
                }
                var texture = dialog.AddTexture(file) ?? throw new McpException($"{Path.GetFileName(file)} is no image the editor reads.");
                texture.Format = encoding;
            }
            dialog.Apply();
            foreach (var texture in dialog.Textures)
            {
                if (!texture.Encoded)
                    throw new McpException($"{texture.Name} could not be encoded as {encoding}.");
                Call(folder, "AddTexture", texture.FilePath, texture);
                imported.Add(new JObject() { ["name"] = texture.Name, ["size"] = new JArray(texture.Width, texture.Height), ["format"] = texture.Format.ToString() });
            }
            UpdateViewport();
            return new JObject() { ["node"] = PathOf(folder), ["textures"] = imported };
        }
    }
}
