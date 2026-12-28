using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using GLFrameworkEngine;
using MapStudio.UI;
using Newtonsoft.Json.Linq;
using Toolbox.Core.ViewModels;
using TurboLibrary;
using TurboLibrary.CollisionEditor;
using TurboLibrary.MuuntEditor;
using GlobalSettings = TurboLibrary.GlobalSettings;

namespace TrackStudio.Mcp
{
    /// <summary>
    /// The tools for the course itself: its objects, paths and areas.
    /// </summary>
    public static partial class McpTools
    {
        static void InitMapTools()
        {
            Add("set_editor_mode", "Switches the workspace of a course between its editors: map (objects, paths, areas), model (the course bfres: models, materials, textures, animations), collision, minimap, and the UI editor window. " +
                "The outliner shows the nodes of the mode that is active.",
                Schema("mode!:string:map, model, collision, minimap or ui."), SetEditorMode);

            Add("list_map_tools", "The tools of the map editor, one per kind of thing in the course (map objects, sound objects, areas, clip areas, effect areas, intro and replay cameras, " +
                "enemy, item, glider, pull, lap, gravity, gravity camera, steer assist, rail, object and lakitu paths), each with its folder node and count.",
                Schema(), ListMapTools);

            Add("set_map_tool", "Makes one tool of the map editor the active one. Its things are shown and can be selected; those of the other tools are hidden.",
                Schema("tool!:string:The tool, by name as in list_map_tools."), SetMapTool);

            Add("search_map_objects", "Searches the objects a course can hold (the object database of the game, or the built-in list without a game path): id, name, model, parameters.",
                Schema("query:string:Text in the name, the resource names or the id. Default: all.",
                       "limit:integer:The most objects to list. Default 40."), SearchMapObjects);

            Add("add_map_object", "Places an object in the course (an item box, coin, start position, enemy, scenery, skybox). Can be undone.",
                Schema("object_id!:integer:The id of the object, from search_map_objects.",
                       "position:vec3:Where to place it, in game units. Default: in front of the camera.",
                       "rotation:vec3:The rotation in degrees.",
                       "scale:vec3:The scale.",
                       "params:array:The parameters of the object (up to 8 numbers), from the first on.",
                       "properties:object:Other properties to write, as in set_node."), AddMapObject);

            Add("add_area", "Places an area in the course: a camera, sound, ceiling, current or prison area, or a clip or effect area. Can be undone.",
                Schema("tool:string:The area tool, as in list_map_tools. Default: the tool of the plain areas.",
                       "type:string:For plain areas: Camera, Audio, Ceiling_DeluxeOnly, Current_DeluxeOnly, Prison_DeluxeOnly or another AreaType.",
                       "position:vec3:The centre, in game units. Default: in front of the camera.",
                       "rotation:vec3:The rotation in degrees.",
                       "scale:vec3:The size.",
                       "properties:object:Other properties to write, as in set_node."), AddArea);

            Add("add_path", "Adds points to a path tool of the course. For the grouped paths (enemy, item, glider, pull, lap, gravity, gravity camera, steer assist) the points are connected in order " +
                "and the editor groups them; for rail, object and lakitu paths a new path with these points is made.",
                Schema("tool!:string:The path tool, by name as in list_map_tools.",
                       "points!:array:The points in order. Each is [x, y, z] or {\"position\": [x, y, z], \"scale\": [x, y, z], \"rotation\": [x, y, z], \"properties\": {}}.",
                       "connect_to:string:A point of the same tool, by id or path, the first new point is connected from. Grouped paths only.",
                       "closed:boolean:Connect the last point back to the first. Default false.",
                       "bezier:boolean:Rail paths only: a bezier curve in place of straight lines. Default false."), AddPath);

            Add("import_collision", "Makes the collision of the course from a model file (.obj, .dae, .fbx), in place of the collision there is. " +
                "Each material of the model gets a collision attribute: what the surface is to a kart (0 road, 2 bumpy road, 4 slippery, 6 sand offroad, 8 offroad, 10 booster, 17 invisible wall, 56 not solid, 60 water).",
                Schema("path!:string:The full path of the model file.",
                       "attributes:object:The attribute of each material, by material name: {\"Road\": 0, \"Ground\": 8}. Default: by the name of the material: 8 (offroad) for Ground, 19 (wall) for Wall, else 0 (road).",
                       "by_meshes:boolean:Give the attributes by mesh name in place of material name. Default false."), ImportCollision);

            Add("get_course_data", "The data of the course as it would be saved to the byaml: the course settings and every list (Objs, Areas, EnemyPaths, LapPaths, IntroCameras ...). " +
                "Without a section: the settings and the size of each list.",
                Schema("section:string:A list or value of the course, such as Objs or LapPaths[0].Points.",
                       "offset:integer:The first item of a list to read. Default 0.",
                       "limit:integer:The most items of a list to read. Default 50.",
                       "depth:integer:Levels of nested objects to read. Default 3."), GetCourseData);
        }

        static CourseMuuntPlugin FindCourse(Workspace workspace)
        {
            if (workspace == null)
                return null;
            return workspace.Resources.Files.OfType<CourseMuuntPlugin>().FirstOrDefault(x => x.MapLoader != null)
                ?? workspace.ActiveEditor as CourseMuuntPlugin;
        }

        static CourseMuuntPlugin Course()
        {
            var course = FindCourse(Active());
            if (course == null || course.MapLoader == null)
                throw new McpException("No course is open in the active workspace. Open a course_muunt.byaml or make a new course.");
            return course;
        }

        //The course with the map editor in front, which adding and selecting its things needs.
        static CourseMuuntPlugin CourseInMapMode()
        {
            var workspace = Active();
            var course = Course();
            if (workspace.ActiveEditor != course)
            {
                var mode = FindMode(workspace, "map");
                mode.Command?.Execute(mode);
                workspace.ActiveWorkspaceTool = mode;
            }
            return course;
        }

        static MenuItemModel FindMode(Workspace workspace, string mode)
        {
            string wanted = (mode ?? "").Trim().ToLowerInvariant();
            var item = workspace.WorkspaceTools.FirstOrDefault(x => Label(x.Header).ToLowerInvariant().StartsWith(wanted))
                ?? workspace.WorkspaceTools.FirstOrDefault(x => Label(x.Header).ToLowerInvariant().Contains(wanted));
            if (item == null)
                throw new McpException($"No editor mode '{mode}'. Modes: {string.Join(", ", workspace.WorkspaceTools.Select(x => Label(x.Header)))}");
            return item;
        }

        static object SetEditorMode(JObject args)
        {
            var workspace = Active();
            var item = FindMode(workspace, (string)args["mode"]);

            item.Command?.Execute(item);
            //The UI editor is a window, not a mode of the workspace.
            if (!Label(item.Header).ToLowerInvariant().StartsWith("ui"))
                workspace.ActiveWorkspaceTool = item;

            UpdateViewport();
            return new JObject()
            {
                ["mode"] = Label(item.Header),
                ["active_editor"] = workspace.ActiveEditor?.GetType().Name,
            };
        }

        static IMunntEditor FindMapTool(CourseMuuntPlugin course, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new McpException("No map tool was given.");
            name = name.Trim();

            var tool = course.Editors.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? course.Editors.FirstOrDefault(x => HeaderOf(x.Root).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (tool != null)
                return tool;

            var matches = course.Editors.Where(x => x.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (matches.Count == 1)
                return matches[0];

            throw new McpException($"No map tool '{name}'. Tools: {string.Join(", ", course.Editors.Select(x => x.Name))}");
        }

        static void Activate(CourseMuuntPlugin course, IMunntEditor tool)
        {
            if (course.ActiveEditor != tool)
                course.SubEditor = tool.Name;
            if (!tool.Root.IsChecked)
                tool.Root.IsChecked = true;
        }

        static string ToolKind(IMunntEditor tool)
        {
            Type type = tool.GetType();
            string name = type.Name;
            int tick = name.IndexOf('`');
            if (tick >= 0)
                name = name.Substring(0, tick) + "<" + string.Join(", ", type.GetGenericArguments().Select(x => x.Name)) + ">";
            return name;
        }

        static object ListMapTools(JObject args)
        {
            var course = Course();
            var tools = new JArray();
            foreach (var tool in course.Editors)
            {
                tools.Add(new JObject()
                {
                    ["name"] = tool.Name,
                    ["kind"] = ToolKind(tool),
                    ["active"] = tool == course.ActiveEditor,
                    ["node"] = NodeId(tool.Root),
                    ["count"] = tool.Root.Children.Count,
                });
            }
            return new JObject() { ["tools"] = tools };
        }

        static object SetMapTool(JObject args)
        {
            var course = CourseInMapMode();
            var tool = FindMapTool(course, (string)args["tool"]);
            Activate(course, tool);
            UpdateViewport();
            return new JObject() { ["tool"] = tool.Name, ["node"] = NodeId(tool.Root), ["count"] = tool.Root.Children.Count };
        }

        static object SearchMapObjects(JObject args)
        {
            string query = ((string)args["query"] ?? "").Trim();
            int limit = (int?)args["limit"] ?? 40;

            GlobalSettings.LoadDataBase();

            var found = new JArray();
            int total = 0;

            if (GlobalSettings.ObjDatabase.Count > 0)
            {
                foreach (var definition in GlobalSettings.ObjDatabase.Values.OrderBy(x => x.ObjId))
                {
                    var names = new List<string>() { definition.ObjId.ToString(), definition.Label ?? "" };
                    if (definition.ResNames != null)
                        names.AddRange(definition.ResNames);
                    if (definition.Meta != null)
                    {
                        names.Add(definition.Meta.Name ?? "");
                        names.AddRange(definition.Meta.Aliases);
                    }
                    if (query.Length > 0 && !names.Any(x => x.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                        continue;
                    if (total++ >= limit)
                        continue;

                    var entry = new JObject() { ["id"] = definition.ObjId, ["label"] = definition.Label };
                    if (definition.ResNames != null && definition.ResNames.Count > 0)
                        entry["resources"] = new JArray(definition.ResNames);
                    if (!string.IsNullOrEmpty(definition.ModelName))
                        entry["model"] = definition.ModelName;
                    if (definition.VR)
                        entry["skybox"] = true;
                    entry["path_type"] = definition.PathType.ToString();
                    AddMeta(entry, definition.Meta);
                    found.Add(entry);
                }
                return new JObject() { ["source"] = "object database of the game", ["total"] = total, ["objects"] = found };
            }

            foreach (var pair in GlobalSettings.ObjectList.OrderBy(x => x.Key))
            {
                if (query.Length > 0 && pair.Value.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 && pair.Key.ToString() != query)
                    continue;
                if (total++ >= limit)
                    continue;
                found.Add(new JObject() { ["id"] = pair.Key, ["label"] = pair.Value });
            }
            return new JObject()
            {
                ["source"] = "built-in list. Set the game path (set_game_paths) for the object database of the game, with models and parameters.",
                ["total"] = total,
                ["objects"] = found,
            };
        }

        static void AddMeta(JObject entry, MapObjMeta meta)
        {
            if (meta == null)
                return;
            if (!string.IsNullOrEmpty(meta.Description))
                entry["description"] = meta.Description;

            var parameters = new JArray();
            foreach (var param in meta.Params)
            {
                if (param == null || !param.IsUsed)
                    continue;
                parameters.Add(McpJson.Serialize(param, 1));
            }
            if (parameters.Count > 0)
                entry["params"] = parameters;
        }

        static object AddMapObject(JObject args)
        {
            var course = CourseInMapMode();
            var tool = course.Editors.OfType<ObjectEditor>().First();
            Activate(course, tool);

            int id = (int)args["object_id"];
            var render = (EditableObject)Call(tool, "AddObject", id, false);
            var obj = (Obj)render.UINode.Tag;

            ApplyTransform(render.Transform, args);

            if (args["params"] is JArray parameters)
            {
                for (int i = 0; i < parameters.Count && i < obj.Params.Count; i++)
                    obj.Params[i] = (float)parameters[i];
            }
            if (args["properties"] is JObject properties)
            {
                foreach (var property in properties)
                    McpJson.Assign(obj, property.Key, property.Value);
            }

            UpdateViewport();

            var result = NodeBrief(render.UINode, PathOf(render.UINode));
            result["transform"] = TransformInfo(render.Transform);
            result["params"] = new JArray(obj.Params);
            return result;
        }

        static object AddArea(JObject args)
        {
            var course = CourseInMapMode();

            string toolName = (string)args["tool"];
            AreaEditor tool;
            if (string.IsNullOrEmpty(toolName))
                tool = course.Editors.OfType<AreaEditor>().First(x => x.GetType() == typeof(AreaEditor));
            else
            {
                tool = FindMapTool(course, toolName) as AreaEditor;
                if (tool == null)
                    throw new McpException($"'{toolName}' is not an area tool. Area tools: {string.Join(", ", course.Editors.OfType<AreaEditor>().Select(x => x.Name))}");
            }
            Activate(course, tool);

            //The data of the new area: of the given type for the plain areas, else what the tool makes.
            PrmObject area;
            if (tool.GetType() == typeof(AreaEditor))
            {
                var type = AreaType.Camera;
                if (args["type"] != null)
                    type = (AreaType)McpJson.Convert(args["type"], typeof(AreaType));
                area = new Area(type);
            }
            else
                area = tool.Create();

            var context = Context();
            context.Scene.DeselectAll(context);

            //Make the area, add it to the scene and place it in front of the camera, as drawing a box does.
            var render = tool.Create(area);
            tool.Add(render, true);
            EditorUtility.SetObjectPlacementPosition(render.Transform);
            ApplyTransform(render.Transform, args);
            render.UINode.IsSelected = true;

            if (args["properties"] is JObject properties)
            {
                foreach (var property in properties)
                    McpJson.Assign(render.UINode.Tag, property.Key, property.Value);
            }

            UpdateViewport();

            var result = NodeBrief(render.UINode, PathOf(render.UINode));
            result["transform"] = TransformInfo(render.Transform);
            return result;
        }

        class NewPoint
        {
            public OpenTK.Vector3 Position;
            public JObject Options;
        }

        static List<NewPoint> ReadPoints(JToken token)
        {
            if (!(token is JArray array) || array.Count == 0)
                throw new McpException("points must be an array with at least one point.");

            var points = new List<NewPoint>();
            foreach (var item in array)
            {
                if (item is JArray)
                    points.Add(new NewPoint() { Position = ToVec(item, "A point") });
                else if (item is JObject obj && obj["position"] != null)
                    points.Add(new NewPoint() { Position = ToVec(obj["position"], "position"), Options = obj });
                else
                    throw new McpException("A point is [x, y, z] or an object with position.");
            }
            return points;
        }

        static object AddPath(JObject args)
        {
            var course = CourseInMapMode();
            var tool = FindMapTool(course, (string)args["tool"]);
            var points = ReadPoints(args["points"]);
            bool closed = (bool?)args["closed"] == true;

            Type type = tool.GetType();
            string kind = type.IsGenericType ? type.GetGenericTypeDefinition().Name : type.Name;
            bool isRail = kind.StartsWith("RailPathEditor");
            if (!isRail && !kind.StartsWith("PathEditor") && !kind.StartsWith("CubePathEditor"))
                throw new McpException($"'{tool.Name}' is not a path tool.");

            Activate(course, tool);

            var context = Context();
            context.Scene.DeselectAll(context);

            RenderablePath path;
            RenderablePathPoint previous = null;

            if (isRail)
            {
                //A path of its own, as the add menu of the tool makes.
                path = new RenderablePath();
                Call(tool, "Add", path, true);
                path.InterpolationMode = (bool?)args["bezier"] == true ? RenderablePath.Interpolation.Bezier : RenderablePath.Interpolation.Linear;
                path.Loop = closed;

                if (path.UINode.Tag != null)
                {
                    McpJson.Assign(path.UINode.Tag, "IsClosed", closed);
                    McpJson.Assign(path.UINode.Tag, "RailType", (bool?)args["bezier"] == true ? "Bezier" : "Linear");
                }
            }
            else
            {
                //One renderer holds every point of the tool. The groups follow from how the points connect.
                path = (RenderablePath)GetMember(tool, "Renderer");

                string connect = (string)args["connect_to"];
                if (!string.IsNullOrEmpty(connect))
                {
                    previous = FindRender(FindNode(connect)) as RenderablePathPoint;
                    if (previous == null || previous.ParentPath != path)
                        throw new McpException($"connect_to must be a point of {tool.Name}.");
                }
            }

            var added = new List<RenderablePathPoint>();
            foreach (var point in points)
            {
                var created = path.CreatePoint(point.Position);
                path.AddPoint(created);

                if (point.Options != null)
                {
                    if (point.Options["scale"] != null)
                        created.Transform.Scale = ToVec(point.Options["scale"], "scale");
                    if (point.Options["rotation"] != null)
                        created.Transform.RotationEulerDegrees = ToVec(point.Options["rotation"], "rotation");
                }
                created.Transform.UpdateMatrix(true);

                if (previous != null)
                    previous.AddChild(created);
                previous = created;
                added.Add(created);
            }

            if (closed && !isRail && added.Count > 1)
            {
                //Group the points while they are a chain. In a ring no point is first, and each would get a group of its own.
                Call(path, "FillTree");
                added[added.Count - 1].AddChild(added[0]);
            }

            //Bring the groups and the tree of the tool up to date.
            if (!isRail)
            {
                Call(path, "FillTree");
                tool.ReloadEditor();
            }

            //Last, as the points of the grouped paths get their data with the tree.
            for (int i = 0; i < added.Count; i++)
            {
                if (points[i].Options?["properties"] is JObject properties && properties.Count > 0)
                {
                    var target = added[i].UINode.Tag ?? throw new McpException($"The points of {tool.Name} have no properties.");
                    foreach (var property in properties)
                        McpJson.Assign(target, property.Key, property.Value);
                }

                //Where a kart is put back to the road: it looks along the checkpoint, not always to the south.
                if (points[i].Options?["rotation"] != null && kind.StartsWith("CubePathEditor") && GetMember(added[i], "ReturnPoint") is ITransformableObject back)
                {
                    back.Transform.Rotation = added[i].Transform.Rotation;
                    back.Transform.UpdateMatrix(true);
                }
            }

            UpdateViewport();

            return new JObject()
            {
                ["tool"] = tool.Name,
                ["path"] = isRail ? NodeBrief(path.UINode, PathOf(path.UINode)) : NodeBrief(tool.Root, PathOf(tool.Root)),
                ["points"] = new JArray(added.Select(x => NodeId(x.UINode))),
            };
        }

        //The materials of the models made from GIS data: Ground, Ground_01, Wall_1 and so on.
        static int DefaultAttribute(string material)
        {
            string kind = material.Split('_')[0].ToLowerInvariant();
            return kind == "ground" ? 8 : kind == "wall" || kind == "roof" ? 19 : 0;
        }

        static object ImportCollision(JObject args)
        {
            var course = Course();
            var collision = course.MapLoader.CollisionFile;
            string path = System.IO.Path.GetFullPath((string)args["path"]);
            if (!System.IO.File.Exists(path))
                throw new McpException($"The file {path} does not exist.");

            //The importer of the editor, without its dialog.
            //Made by reflection: its types of the collision library are not referenced by this project.
            bool bigEndian = GetMember(collision, "KclFile") == null || collision.IsBigEndian;
            var constructor = typeof(CollisionImporter).GetConstructors().First();
            var defaults = constructor.GetParameters().Select(x => x.DefaultValue).ToArray();
            defaults[0] = bigEndian;
            object importer = constructor.Invoke(defaults);
            if ((bool?)args["by_meshes"] == true)
                McpJson.Assign(importer, "FilterByMeshes", true);
            Call(importer, "OpenObjectFile", path);

            var entries = (IDictionary)GetMember(importer, "Results");
            if (entries.Count == 0)
                throw new McpException("The model has no materials to give collision attributes to.");

            var given = args["attributes"] as JObject ?? new JObject();
            foreach (var property in given.Properties())
                if (!entries.Contains(property.Name))
                    throw new McpException($"The model has no material '{property.Name}'. It has: {string.Join(", ", entries.Keys.Cast<string>())}");

            var used = new JObject();
            foreach (string name in entries.Keys.Cast<string>().ToList())
            {
                int attribute = given[name] != null ? (int)given[name] : DefaultAttribute(name);
                McpJson.Assign(entries[name], "TypeID", attribute);
                used[name] = attribute;
            }

            var task = (System.Threading.Tasks.Task)Call(importer, "ApplyDialog");
            task.Wait();
            object file = task.GetType().GetProperty("Result").GetValue(task);
            if (file == null)
            {
                var log = (GetMember(importer, "logger") as IEnumerable)?.Cast<Tuple<int, string>>().Select(x => x.Item2) ?? new string[0];
                throw new McpException("The collision could not be made: " + string.Join(" ", log));
            }

            //Not added to the files of the workspace: the course saves its collision itself, and as a file of its own
            //it would open a second time with the project and cover the model.
            Call(collision, "UpdateCollisionFile", file);
            collision.CanSave = true;
            UpdateViewport();

            return new JObject()
            {
                ["imported"] = path,
                ["attributes"] = used,
                ["hint"] = "Show it with invoke_menu scope view, path Show Collision.",
            };
        }

        static object GetCourseData(JObject args)
        {
            var course = Course();
            var definition = course.MapLoader.CourseDefinition;

            //Bring the data up to date with the editors, as a save does.
            foreach (var tool in course.Editors)
                tool.OnSave(definition);

            string section = (string)args["section"];
            int offset = Math.Max(0, (int?)args["offset"] ?? 0);
            int limit = (int?)args["limit"] ?? 50;
            int depth = (int?)args["depth"] ?? 3;

            if (string.IsNullOrWhiteSpace(section))
            {
                var settings = new JObject();
                var lists = new JObject();
                foreach (var property in definition.GetType().GetProperties())
                {
                    if (!property.CanRead || property.GetIndexParameters().Length > 0)
                        continue;

                    object value;
                    try { value = property.GetValue(definition); } catch { continue; }

                    if (value is ICollection collection && !(value is string))
                        lists[property.Name] = collection.Count;
                    else if (value == null || value is string || value.GetType().IsPrimitive || value.GetType().IsEnum)
                        settings[property.Name] = McpJson.Serialize(value, 0);
                    else
                        settings[property.Name] = McpJson.Serialize(value, 1);
                }
                return new JObject() { ["deluxe"] = definition.IsSwitch, ["settings"] = settings, ["lists"] = lists };
            }

            object data = McpJson.Resolve(definition, section);
            var result = new JObject() { ["section"] = section };

            if (data is IList list)
            {
                result["count"] = list.Count;
                result["offset"] = offset;
                var items = new JArray();
                for (int i = offset; i < list.Count && i < offset + limit; i++)
                    items.Add(McpJson.Serialize(list[i], depth - 1));
                result["items"] = items;
            }
            else
                result["value"] = McpJson.Serialize(data, depth);
            return result;
        }
    }
}
