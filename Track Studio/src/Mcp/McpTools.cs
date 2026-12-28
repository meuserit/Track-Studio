using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using GLFrameworkEngine;
using MapStudio.UI;
using Newtonsoft.Json.Linq;
using Toolbox.Core;
using Toolbox.Core.ViewModels;

namespace TrackStudio.Mcp
{
    public class McpTool
    {
        public string Name;
        public string Description;
        public JObject Schema;
        public Func<JObject, object> Handler;
        /// <summary>Runs off the UI thread: the tool does not touch the editor, and may wait for the network.</summary>
        public bool Background;
    }

    /// <summary>
    /// The tools of the MCP server. Every handler runs on the UI thread.
    /// </summary>
    public static partial class McpTools
    {
        public const string Instructions =
            "Track Studio is an editor for Mario Kart 8 (Wii U) and Mario Kart 8 Deluxe tracks: the course byaml (objects, paths, areas, cameras), " +
            "the course model (bfres), collision (kcl), lighting and the minimap. This server works inside the running editor, on what its window shows.\n" +
            "Start with get_status. Open a course with open_file (its course_muunt.byaml; the model and collision next to it load with it) or make one with new_file.\n" +
            "Everything in the editor is a node of the outliner: list_nodes shows the tree, get_node the properties, transform and context menu of one node, " +
            "set_node changes them. A node is named by its id (node_123, valid while the editor runs) or by its path of headers (course_muunt.byaml/Objects/Map Objects/Coin[2]).\n" +
            "Actions of the editor are menu items: list_menus and invoke_menu reach the context menu of a node, the edit and view menus, the editor modes and the add menu. " +
            "A menu item that opens a file dialog or a message box takes the answers in 'dialogs', in the order the dialogs open: a path for a file or folder dialog, yes or no for a question. " +
            "Unanswered file dialogs are cancelled and unanswered questions are answered with no; the result lists every dialog under native_dialogs. " +
            "If a result has open_dialog, a dialog of the editor itself waits: close it with dialog_respond.\n" +
            "Real roads come in with gis_import (OpenStreetMap by place name, or GIS files), gis_export_model and gis_add_route_paths.\n" +
            "For the course there are add_map_object, add_path, add_area, search_map_objects and get_course_data. Positions are in game units, rotations in degrees. " +
            "Look at the result with screenshot and set_camera. Nothing is written to disk before save or save_project.";

        static List<McpTool> Tools;

        public static McpTool Find(string name)
        {
            Init();
            return Tools.FirstOrDefault(x => x.Name == name);
        }

        public static JArray List()
        {
            Init();
            var list = new JArray();
            foreach (var tool in Tools)
            {
                list.Add(new JObject()
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["inputSchema"] = tool.Schema,
                });
            }
            return list;
        }

        static void Add(string name, string description, JObject schema, Func<JObject, object> handler)
        {
            Tools.Add(new McpTool() { Name = name, Description = description, Schema = schema, Handler = handler });
        }

        //A schema from "name:type:description" entries. A name that ends with ! is required.
        //Types: string, integer, number, boolean, object, any, vec3, strings, array.
        static JObject Schema(params string[] properties)
        {
            var props = new JObject();
            var required = new JArray();
            foreach (string property in properties)
            {
                string[] parts = property.Split(new[] { ':' }, 3);
                string name = parts[0];
                if (name.EndsWith("!"))
                {
                    name = name.TrimEnd('!');
                    required.Add(name);
                }

                var prop = new JObject();
                switch (parts[1])
                {
                    case "vec3":
                        prop["type"] = "array";
                        prop["items"] = new JObject() { ["type"] = "number" };
                        prop["minItems"] = 3;
                        prop["maxItems"] = 3;
                        break;
                    case "strings":
                        prop["type"] = "array";
                        prop["items"] = new JObject() { ["type"] = "string" };
                        break;
                    case "any":
                        break;
                    default:
                        prop["type"] = parts[1];
                        break;
                }
                prop["description"] = parts[2];
                props[name] = prop;
            }

            var schema = new JObject() { ["type"] = "object", ["properties"] = props };
            if (required.Count > 0)
                schema["required"] = required;
            return schema;
        }

        const string DIALOGS = "dialogs:strings:Answers to the native dialogs this call opens, in order: a path for a file or folder dialog, yes or no for a question.";

        static void Init()
        {
            if (Tools != null)
                return;
            Tools = new List<McpTool>();

            McpJson.ResolveNodeTag = (spec) => FindNode(spec).Tag;

            Add("get_status", "The state of the editor: open workspaces, the active editor and its mode, the loaded files, the selection, the game paths and an open dialog.",
                Schema(), GetStatus);

            Add("open_file", "Opens a file in the editor: a course (course_muunt.byaml), a model (.bfres, .szs), a collision (.kcl), a lighting file (.bgenv) or a project (Project.json).",
                Schema("path!:string:The full path of the file.", DIALOGS), OpenFile);

            Add("new_file", "Makes a new file in a new workspace, by default a new course. Without a model the course starts empty.",
                Schema("editor:string:The kind of file, one of new_file_editors in get_status. Default: a course (Custom Track).",
                       "deluxe:boolean:True for Mario Kart 8 Deluxe (Switch), false for Mario Kart 8 (Wii U). Default false.",
                       "model_path:string:A .dae or .fbx file to import as the course model.",
                       "options:object:Other fields of the new editor to set before it is made, by name.", DIALOGS), NewFile);

            Add("save", "Saves a loaded file to disk. Without 'file' the file of the active editor is saved (in the map editor the course byaml, in the model editor the model, in the collision editor the collision). " +
                "Without 'path' it goes to the path it was loaded from.",
                Schema("file:string:The name of a loaded file, as in files of get_status.",
                       "path:string:The full path to save to.", DIALOGS), Save);

            Add("save_project", "Saves the active workspace as a project folder (Project.json, the files and a thumbnail).",
                Schema("name:string:The name of the project in the project directory of the editor. Default: the name of the workspace.",
                       "folder:string:The full path of the project folder, in place of name."), SaveProject);

            Add("close_workspaces", "Closes workspaces without saving them.",
                Schema("discard_changes!:boolean:Must be true: unsaved changes are lost.",
                       "workspace:string:The id of one workspace, as in get_status. Default: all."), CloseWorkspaces);

            Add("list_nodes", "The outliner tree: every file, folder, object, path, point, model, material and texture of the active workspace, with id, header and type.",
                Schema("node:string:The node to start at, by id or path. Default: the roots.",
                       "depth:integer:Levels of children to list. Default 2.",
                       "search:string:Only nodes whose header or alias contains this text, at any depth.",
                       "limit:integer:The most nodes to list. Default 300."), ListNodes);

            Add("get_node", "One node of the outliner: its properties (the object behind it), its transform, its context menu and its children.",
                Schema("node!:string:The node, by id (node_123) or path.",
                       "path:string:Only this part of the properties, such as Params or Path.Points[0].",
                       "depth:integer:Levels of nested objects to read. Default 2.",
                       "max_items:integer:The most items of a list to read. Default 100."), GetNode);

            Add("set_node", "Changes a node: properties of the object behind it, its position, rotation and scale, its header, visibility and selection. " +
                "The position of a map object, path point or area is its transform, not a property.",
                Schema("node!:string:The node, by id or path.",
                       "properties:object:Properties to write, as path and value: {\"Speed\": 2, \"Params[0]\": 1, \"ModeInclusion.Multi2P\": false}. A vector is an array, an enum its name, a link to another object {\"node\": \"node_123\"} or null.",
                       "ui_properties:object:The same for the second object of the node, shown as ui_properties by get_node (the course settings on the root of a course).",
                       "position:vec3:The position in game units.",
                       "rotation:vec3:The rotation in degrees.",
                       "scale:vec3:The scale.",
                       "header:string:The name shown in the outliner.",
                       "checked:boolean:The checkbox of the node, which shows or hides what it stands for.",
                       "expanded:boolean:Expands or collapses the node. Expanding can load its children."), SetNode);

            Add("select_nodes", "Selects nodes in the outliner and the viewport. The selection is what delete, copy, the property window and many menu items act on.",
                Schema("nodes!:strings:The nodes, by id or path. Empty clears the selection.",
                       "add:boolean:Keep the current selection. Default false."), SelectNodes);

            Add("delete_nodes", "Deletes objects, areas, paths and path points of the course, or other nodes that have a delete or remove item in their context menu. Can be undone.",
                Schema("nodes!:strings:The nodes, by id or path.", DIALOGS), DeleteNodes);

            Add("list_menus", "The menu items of a scope or of a node. Scopes: edit and view (of the active editor), modes (map, model, collision and minimap editor, UI editor), " +
                "add (things to add to the scene), viewport, filter (outliner), tool (the active map tool) and main (the main menu bar; its items filled at run time are not listed).",
                Schema("scope:string:The scope. Default: all scopes.",
                       "node:string:A node, by id or path, for its context menu."), ListMenus);

            Add("invoke_menu", "Runs a menu item, as a click on it would.",
                Schema("path!:string:The item, by name or label, with its parents: Export, or Add/Sound Area.",
                       "scope:string:The scope of the item, as in list_menus.",
                       "node:string:A node, by id or path, for an item of its context menu. The node is selected first.", DIALOGS), InvokeMenu);

            Add("dialog_respond", "Closes the dialog of the editor that is open (open_dialog in a result), with ok or cancel.",
                Schema("ok!:boolean:True confirms the dialog with its current values, false cancels it.", DIALOGS), DialogRespond);

            Add("screenshot", "A picture of the editor as it is on screen now: the 3D viewport, or the whole window with its panels.",
                Schema("target:string:viewport (default) or window.",
                       "max_width:integer:Scales the picture down to this width. Default 1280.",
                       "save_path:string:Also save the picture to this .png file."), Screenshot);

            Add("get_camera", "The camera of the viewport.", Schema(), (args) => CameraInfo());

            Add("set_camera", "Moves the camera of the viewport.",
                Schema("eye:vec3:Where the camera is. Needs target.",
                       "target:vec3:The point the camera looks at.",
                       "focus_node:string:A node to bring into view, by id or path.",
                       "rotation:vec3:The rotation in degrees (x is pitch, y is yaw).",
                       "distance:number:The distance to the target, in inspect mode.",
                       "fov:number:The field of view in degrees.",
                       "mode:string:Inspect (turns around the target) or FlyAround.",
                       "orthographic:boolean:Orthographic in place of perspective."), SetCamera);

            Add("get_log", "The console of the editor: messages, warnings and errors. With check, the active file is checked first, as on save.",
                Schema("check:boolean:Check the active file for errors first. Default false.",
                       "max_chars:integer:The most characters of the log, from its end. Default 6000."), GetLog);

            Add("undo", "Undoes the last changes of the scene.", Schema("steps:integer:How many. Default 1."), (args) => UndoRedo(args, true));
            Add("redo", "Redoes undone changes of the scene.", Schema("steps:integer:How many. Default 1."), (args) => UndoRedo(args, false));

            Add("inspect", "Reads any object of the editor by reflection, for what the other tools do not show. Roots: workspace, editor (the active one), files, scene, context, camera, " +
                "settings (the editor), course (the map editor), course_definition (the byaml data), map_loader (model, collision, lighting, minimap), turbo_settings and game_paths.",
                Schema("root!:string:The root.",
                       "path:string:The value below the root, such as Editors[0].Renderers or BfresEditor.ModelFolder.",
                       "depth:integer:Levels of nested objects to read. Default 1.",
                       "max_items:integer:The most items of a list to read. Default 50."), Inspect);

            Add("set_value", "Writes a value of any object of the editor by reflection. Roots as in inspect.",
                Schema("root!:string:The root.",
                       "path!:string:The value below the root.",
                       "value!:any:The new value. A vector is an array, an enum its name."), SetValue);

            Add("get_settings", "The game paths and the settings of the editor.", Schema(), GetSettings);

            Add("set_game_paths", "Sets the folders of the game files, which the editor loads objects, their models and material presets from. Saved in the configuration of the editor.",
                Schema("game_path:string:The content folder of Mario Kart 8 (the one with data/objflow.byaml).",
                       "update_path:string:The content folder of the update.",
                       "aoc_path:string:The content folder of the DLC.",
                       "mod_path:string:The folder mods are written to."), SetGamePaths);

            InitMapTools();
            InitGisTools();
            InitGeoTools();
        }

        #region Basics

        static Workspace Active()
        {
            var workspace = Workspace.ActiveWorkspace;
            if (workspace == null)
                throw new McpException("No file is open. Use open_file or new_file first.");
            return workspace;
        }

        static GLContext Context()
        {
            var context = GLContext.ActiveContext;
            if (context == null)
                throw new McpException("The viewport is not ready yet.");
            return context;
        }

        static void UpdateViewport()
        {
            if (GLContext.ActiveContext != null)
                GLContext.ActiveContext.UpdateViewport = true;
        }

        //Text without the icon glyphs (private use characters of the icon font) the editor puts into headers.
        internal static string Clean(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";

            var sb = new StringBuilder();
            bool space = false;
            foreach (char c in text)
            {
                if (c >= '\uE000' && c <= '\uF8FF')
                    continue;
                if (char.IsWhiteSpace(c))
                {
                    space = sb.Length > 0;
                    continue;
                }
                if (space)
                    sb.Append(' ');
                space = false;
                sb.Append(c);
            }
            return sb.ToString();
        }

        static string Label(string header)
        {
            if (!string.IsNullOrEmpty(header) && TranslationSource.HasKey(header))
                header = TranslationSource.GetText(header);
            return Clean(header);
        }

        static JArray Vec(OpenTK.Vector3 v) => new JArray(v.X, v.Y, v.Z);

        static OpenTK.Vector3 ToVec(JToken token, string name)
        {
            if (!(token is JArray array) || array.Count != 3)
                throw new McpException($"{name} must be an array of three numbers.");
            return new OpenTK.Vector3((float)array[0], (float)array[1], (float)array[2]);
        }

        static object GetMember(object target, string name)
        {
            return McpJson.Resolve(target, name);
        }

        //Calls a method by name, private ones included.
        static object Call(object target, string method, params object[] args)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                foreach (var info in type.GetMethods(flags | BindingFlags.DeclaredOnly))
                {
                    if (info.Name != method || info.IsGenericMethodDefinition)
                        continue;

                    var parameters = info.GetParameters();
                    if (parameters.Length < args.Length)
                        continue;
                    if (parameters.Skip(args.Length).Any(x => !x.HasDefaultValue))
                        continue;
                    bool match = true;
                    for (int i = 0; i < args.Length && match; i++)
                        match = args[i] == null ? !parameters[i].ParameterType.IsValueType : parameters[i].ParameterType.IsInstanceOfType(args[i]);
                    if (!match)
                        continue;

                    var values = args.Concat(parameters.Skip(args.Length).Select(x => x.DefaultValue)).ToArray();
                    return info.Invoke(target, values);
                }
            }
            throw new McpException($"{target.GetType().Name} has no method {method} for these arguments.");
        }

        /// <summary>
        /// The name of the dialog of the editor that is open, or null.
        /// </summary>
        public static string GetOpenDialogName()
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
            var render = typeof(DialogHandler).GetField("DialogRender", flags)?.GetValue(null);
            if (render == null)
                return null;
            string name = typeof(DialogHandler).GetField("Name", flags)?.GetValue(null) as string;
            return string.IsNullOrEmpty(name) ? "Dialog" : Label(name);
        }

        #endregion

        #region Status and files

        static IEnumerable<IFileFormat> Files(Workspace workspace)
        {
            var files = new List<IFileFormat>();
            void add(IFileFormat file)
            {
                if (file != null && !files.Contains(file))
                    files.Add(file);
            }

            foreach (var file in workspace.Resources.Files)
                add(file);
            add(workspace.ActiveEditor as IFileFormat);

            var course = FindCourse(workspace);
            if (course?.MapLoader != null)
            {
                add(course.MapLoader.BfresEditor);
                add(course.MapLoader.CollisionFile);
                add(course.MapLoader.BgenvFile);
            }
            return files;
        }

        static string FileName(IFileFormat file)
        {
            string name = file.FileInfo?.FileName;
            if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(file.FileInfo?.FilePath))
                name = Path.GetFileName(file.FileInfo.FilePath);
            return name ?? "";
        }

        static JObject WorkspaceInfo(Workspace workspace)
        {
            var info = new JObject()
            {
                ["id"] = workspace.ID,
                ["name"] = workspace.Name,
                ["active"] = workspace == Workspace.ActiveWorkspace,
            };
            if (!string.IsNullOrEmpty(workspace.Resources.ProjectFolder))
                info["project_folder"] = workspace.Resources.ProjectFolder;

            var editor = workspace.ActiveEditor;
            if (editor != null)
            {
                info["active_editor"] = editor.GetType().Name;
                var mode = workspace.ActiveWorkspaceTool;
                if (mode != null)
                    info["editor_mode"] = Label(mode.Header);
                if (workspace.WorkspaceTools.Count > 0)
                    info["editor_modes"] = new JArray(workspace.WorkspaceTools.Select(x => Label(x.Header)));
            }

            var files = new JArray();
            foreach (var file in Files(workspace))
            {
                var entry = new JObject() { ["name"] = FileName(file), ["type"] = file.GetType().Name };
                if (!string.IsNullOrEmpty(file.FileInfo?.FilePath))
                    entry["path"] = file.FileInfo.FilePath;
                if (file == editor)
                    entry["active"] = true;
                files.Add(entry);
            }
            info["files"] = files;

            var course = FindCourse(workspace);
            if (course != null)
            {
                info["course"] = new JObject()
                {
                    ["deluxe"] = course.MapLoader.CourseDefinition.IsSwitch,
                    ["map_tool"] = course.ActiveEditor?.Name,
                    ["map_tools"] = new JArray(course.Editors.Select(x => x.Name)),
                };
            }

            var selected = workspace.GetSelected();
            if (selected.Count > 0)
                info["selection"] = new JArray(selected.Take(50).Select(x => NodeBrief(x)));
            return info;
        }

        static object GetStatus(JObject args)
        {
            var window = MainWindow.Instance;
            var status = new JObject()
            {
                ["version"] = Assembly.GetExecutingAssembly().GetName().Version.ToString(),
                ["workspaces"] = new JArray(window.McpWorkspaces.Select(x => WorkspaceInfo(x))),
                ["new_file_editors"] = new JArray(UIManager.CreateNewEditors.Keys),
                ["game_paths"] = GamePaths(),
            };
            if (window.McpWorkspaces.Count == 0)
                status["hint"] = "Nothing is open. Use open_file with a course_muunt.byaml, or new_file.";
            if (ProcessLoading.Instance != null && ProcessLoading.Instance.IsLoading)
                status["loading"] = ProcessLoading.Instance.ProcessName;
            return status;
        }

        static object OpenFile(JObject args)
        {
            string path = (string)args["path"];
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                throw new McpException($"The file {path} does not exist.");

            int count = MainWindow.Instance.McpWorkspaces.Count;
            var previous = Workspace.ActiveWorkspace?.ActiveEditor;

            var before = Workspace.ActiveWorkspace;
            try
            {
                MainWindow.Instance.McpLoadFile(Path.GetFullPath(path));
            }
            catch (Exception ex)
            {
                //Leave the editor as it was: not loading, and on a workspace that is open.
                ProcessLoading.Instance.IsLoading = false;
                var open = MainWindow.Instance.McpWorkspaces;
                Workspace.ActiveWorkspace = open.Contains(before) ? before : open.LastOrDefault();
                throw new McpException($"The editor failed to open {path}: {ex.GetType().Name}: {ex.Message}");
            }

            bool opened = MainWindow.Instance.McpWorkspaces.Count > count || Workspace.ActiveWorkspace?.ActiveEditor != previous;
            if (!opened || Workspace.ActiveWorkspace == null)
                throw new McpException($"The editor could not open {path}. The format may not be supported; see get_log.");

            return new JObject() { ["opened"] = path, ["workspace"] = WorkspaceInfo(Workspace.ActiveWorkspace) };
        }

        static object NewFile(JObject args)
        {
            var editors = UIManager.CreateNewEditors;
            if (editors.Count == 0)
                throw new McpException("No editor can make a new file.");

            string name = (string)args["editor"];
            //A new course, if the editor is not named.
            var entry = editors.FirstOrDefault(x => x.Value == typeof(TurboLibrary.CourseMuuntPlugin));
            if (entry.Value == null)
                entry = editors.First();
            if (!string.IsNullOrEmpty(name))
            {
                var matches = editors.Where(x => x.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 0)
                    matches = editors.Where(x => x.Key.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (matches.Count == 0)
                    throw new McpException($"No editor '{name}'. Editors: {string.Join(", ", editors.Keys)}");
                entry = matches[0];
            }

            string modelPath = (string)args["model_path"];
            if (!string.IsNullOrEmpty(modelPath) && !File.Exists(modelPath))
                throw new McpException($"The model {modelPath} does not exist.");

            MainWindow.Instance.McpCreateNew(entry.Key, entry.Value);

            var editor = Workspace.ActiveWorkspace?.ActiveEditor;
            if (editor == null)
                throw new McpException("The editor did not make the file.");

            //The values the dialog of the new file would ask for.
            if (args["deluxe"] != null)
                McpJson.Assign(editor, "IsNewSwitch", args["deluxe"]);
            if (!string.IsNullOrEmpty(modelPath))
                McpJson.Assign(editor, "model_path", Path.GetFullPath(modelPath));
            if (args["options"] is JObject options)
            {
                foreach (var option in options)
                    McpJson.Assign(editor, option.Key, option.Value);
            }

            //Confirm that dialog. The file is made before the next frame.
            if (GetOpenDialogName() != null)
                DialogHandler.ClosePopup(true);

            return new JObject() { ["created"] = entry.Key, ["hint"] = "See get_status and list_nodes for the new file." };
        }

        static IFileFormat FindFile(Workspace workspace, string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                var active = workspace.ActiveEditor as IFileFormat;
                if (active == null)
                    throw new McpException("The active editor has no file to save. Name one with 'file'.");
                return active;
            }

            var files = Files(workspace).ToList();
            var file = files.FirstOrDefault(x => FileName(x).Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? files.FirstOrDefault(x => x.FileInfo?.FilePath != null && x.FileInfo.FilePath.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? files.FirstOrDefault(x => x.GetType().Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (file == null)
                throw new McpException($"No loaded file '{name}'. Files: {string.Join(", ", files.Select(x => FileName(x)))}");
            return file;
        }

        static object Save(JObject args)
        {
            var workspace = Active();
            var file = FindFile(workspace, (string)args["file"]);
            if (file.FileInfo?.ParentArchive is IFileFormat archive)
                file = archive;

            string path = (string)args["path"];
            if (string.IsNullOrEmpty(path))
            {
                path = file.FileInfo?.FilePath;
                if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) || !Directory.Exists(Path.GetDirectoryName(path)))
                    throw new McpException($"{FileName(file)} has no path yet. Give the full path to save to.");
            }
            else
            {
                path = Path.GetFullPath(path);
                string folder = Path.GetDirectoryName(path);
                if (!Directory.Exists(folder))
                    Directory.CreateDirectory(folder);
            }

            if (!file.CanSave)
                throw new McpException($"{FileName(file)} cannot be saved by the editor.");

            DateTime before = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

            //The save of the editor itself: applies the editors, checks for errors, compresses and writes.
            Call(workspace, "SaveFileData", file, path);

            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) == before)
                throw new McpException($"The editor did not write {path}. See native_dialogs and get_log.");

            var result = new JObject() { ["saved"] = path, ["bytes"] = new FileInfo(path).Length };
            string errors = StudioLogger.GetErrorLog();
            if (!string.IsNullOrWhiteSpace(errors))
                result["errors"] = errors;
            return result;
        }

        static object SaveProject(JObject args)
        {
            var workspace = Active();
            string folder = (string)args["folder"];
            if (string.IsNullOrEmpty(folder))
            {
                string name = (string)args["name"] ?? workspace.Name;
                foreach (char c in Path.GetInvalidFileNameChars())
                    name = name.Replace(c, '_');
                folder = Path.Combine(MainWindow.Instance.McpGlobalSettings.Program.ProjectDirectory, name);
            }
            folder = Path.GetFullPath(folder);

            workspace.SaveProject(folder);
            MainWindow.Instance.McpAddRecentProject(folder);

            return new JObject() { ["project"] = Path.Combine(folder, "Project.json") };
        }

        static object CloseWorkspaces(JObject args)
        {
            if ((bool?)args["discard_changes"] != true)
                throw new McpException("discard_changes must be true: closing loses unsaved changes.");

            var workspaces = MainWindow.Instance.McpWorkspaces.ToList();
            string id = (string)args["workspace"];
            if (!string.IsNullOrEmpty(id))
            {
                workspaces = workspaces.Where(x => x.ID == id || x.Name == id).ToList();
                if (workspaces.Count == 0)
                    throw new McpException($"No workspace '{id}'.");
            }

            MainWindow.Instance.McpRemoveWorkspaces(workspaces);
            if (Workspace.ActiveWorkspace == null || workspaces.Contains(Workspace.ActiveWorkspace))
                Workspace.ActiveWorkspace = MainWindow.Instance.McpWorkspaces.LastOrDefault();

            return new JObject() { ["closed"] = workspaces.Count, ["open"] = MainWindow.Instance.McpWorkspaces.Count };
        }

        #endregion

        #region Nodes

        internal static string NodeId(NodeBase node) => node.ID.TrimStart('#');

        internal static string HeaderOf(NodeBase node)
        {
            try
            {
                return Clean(node.Header);
            }
            catch
            {
                return ""; //A node without a header.
            }
        }

        static IEnumerable<KeyValuePair<NodeBase, string>> Walk(IEnumerable<NodeBase> nodes, string parentPath)
        {
            //The same header twice under one parent gets an index: Coin, Coin[1], Coin[2].
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in nodes.ToList())
            {
                string header = HeaderOf(node);
                counts.TryGetValue(header, out int count);
                counts[header] = count + 1;

                string segment = count == 0 ? header : $"{header}[{count}]";
                string path = parentPath == null ? segment : parentPath + "/" + segment;
                yield return new KeyValuePair<NodeBase, string>(node, path);

                foreach (var child in Walk(node.Children, path))
                    yield return child;
            }
        }

        static IEnumerable<KeyValuePair<NodeBase, string>> AllNodes()
        {
            return Walk(Active().Outliner.Nodes, null);
        }

        static string PathOf(NodeBase node)
        {
            foreach (var entry in AllNodes())
            {
                if (entry.Key == node)
                    return entry.Value;
            }
            return null;
        }

        /// <summary>
        /// Finds a node by its id (node_123) or its path of headers.
        /// </summary>
        internal static NodeBase FindNode(string spec)
        {
            if (string.IsNullOrWhiteSpace(spec))
                throw new McpException("No node was given.");
            spec = spec.Trim();

            if (spec.StartsWith("node_") || spec.StartsWith("##node_"))
            {
                string id = "##" + spec.TrimStart('#');
                foreach (var entry in AllNodes())
                {
                    if (entry.Key.ID == id)
                        return entry.Key;
                }
                throw new McpException($"No node with the id {spec}. Ids change when a file is loaded again; see list_nodes.");
            }

            string wanted = spec.Trim('/');
            NodeBase caseMatch = null;
            foreach (var entry in AllNodes())
            {
                if (entry.Value == wanted)
                    return entry.Key;
                if (caseMatch == null && entry.Value.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    caseMatch = entry.Key;
            }
            if (caseMatch != null)
                return caseMatch;

            //A path that leaves out the parents, if only one node has it.
            var tails = AllNodes().Where(x => x.Value.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (tails.Count == 1)
                return tails[0].Key;
            if (tails.Count > 1)
                throw new McpException($"More than one node ends with '{spec}'. Give the full path or the id.");

            throw new McpException($"No node '{spec}'. See list_nodes.");
        }

        static JObject NodeBrief(NodeBase node, string path = null)
        {
            var info = new JObject() { ["id"] = NodeId(node), ["header"] = HeaderOf(node) };
            if (path != null)
                info["path"] = path;
            if (node.Tag != null)
                info["type"] = node.Tag.GetType().Name;
            if (node.Children.Count > 0)
                info["child_count"] = node.Children.Count;
            if (node.IsSelected)
                info["selected"] = true;
            if (node.HasCheckBox)
                info["checked"] = node.IsChecked;
            return info;
        }

        static object ListNodes(JObject args)
        {
            var workspace = Active();
            int depth = (int?)args["depth"] ?? 2;
            int limit = (int?)args["limit"] ?? 300;
            string search = (string)args["search"];

            IEnumerable<NodeBase> roots = workspace.Outliner.Nodes;
            string rootPath = null;
            if (!string.IsNullOrEmpty((string)args["node"]))
            {
                var start = FindNode((string)args["node"]);
                roots = start.Children;
                rootPath = PathOf(start);
            }

            var result = new JObject();
            int count = 0;

            if (!string.IsNullOrEmpty(search))
            {
                var found = new JArray();
                foreach (var entry in Walk(roots, rootPath))
                {
                    if (!entry.Key.IsNameMatch(search) && HeaderOf(entry.Key).IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    if (count++ >= limit)
                    {
                        result["truncated"] = true;
                        break;
                    }
                    found.Add(NodeBrief(entry.Key, entry.Value));
                }
                result["nodes"] = found;
                return result;
            }

            bool truncated = false;
            result["nodes"] = Tree(roots, rootPath, depth, limit, ref count, ref truncated);
            if (truncated)
                result["truncated"] = $"Only {limit} nodes are listed. Start at a node, lower the depth or raise the limit.";
            return result;
        }

        static JArray Tree(IEnumerable<NodeBase> nodes, string parentPath, int depth, int limit, ref int count, ref bool truncated)
        {
            var list = new JArray();
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in nodes.ToList())
            {
                if (count >= limit)
                {
                    truncated = true;
                    break;
                }
                count++;

                string header = HeaderOf(node);
                counts.TryGetValue(header, out int index);
                counts[header] = index + 1;
                string segment = index == 0 ? header : $"{header}[{index}]";
                string path = parentPath == null ? segment : parentPath + "/" + segment;

                //The path only at the top level; below it follows from the headers.
                var info = NodeBrief(node, parentPath == null ? path : null);
                if (depth > 1 && node.Children.Count > 0)
                    info["children"] = Tree(node.Children, path, depth - 1, limit, ref count, ref truncated);
                list.Add(info);
            }
            return list;
        }

        //The rendered thing a node stands for: a map object, an area, a path or a point of a path.
        static object FindRender(NodeBase node)
        {
            if (node is EditableObjectNode editable && editable.Object != null)
                return editable.Object;

            var context = GLContext.ActiveContext;
            if (context?.Scene == null)
                return null;

            foreach (var drawable in context.Scene.Objects)
            {
                if (drawable is RenderablePath path)
                {
                    if (path.UINode == node)
                        return path;
                    foreach (var point in path.PathPoints)
                    {
                        if (point.UINode == node)
                            return point;
                    }
                }
                else if (drawable is EditableObject obj && obj.UINode == node)
                    return obj;
            }
            return null;
        }

        static GLTransform TransformOf(object render)
        {
            if (render is RenderablePath)
                return null; //A path is moved by its points.
            return render?.GetType().GetProperty("Transform")?.GetValue(render) as GLTransform;
        }

        static JObject TransformInfo(GLTransform transform)
        {
            return new JObject()
            {
                ["position"] = Vec(transform.Position),
                ["rotation"] = Vec(transform.RotationEulerDegrees),
                ["scale"] = Vec(transform.Scale),
            };
        }

        static object GetNode(JObject args)
        {
            var node = FindNode((string)args["node"]);
            int depth = (int?)args["depth"] ?? 2;
            int maxItems = (int?)args["max_items"] ?? 100;
            string path = (string)args["path"];

            var info = NodeBrief(node, PathOf(node));

            if (!string.IsNullOrEmpty(path))
            {
                info["path_value"] = McpJson.Serialize(McpJson.Resolve(node.Tag, path), depth, maxItems);
                return info;
            }

            var render = FindRender(node);
            var transform = TransformOf(render);
            if (transform != null)
                info["transform"] = TransformInfo(transform);
            if (render is RenderablePathPoint point)
                info["connected_to"] = new JArray(point.Children.Select(x => NodeId(x.UINode)));

            if (node.Tag != null)
                info["properties"] = McpJson.Serialize(node.Tag, depth, maxItems);
            if (node.TagUI?.Tag != null && node.TagUI.Tag != node.Tag)
                info["ui_properties"] = McpJson.Serialize(node.TagUI.Tag, depth, maxItems);

            if (node.ContextMenus != null && node.ContextMenus.Count > 0)
                info["menu"] = MenuTree(node.ContextMenus);

            if (node.Children.Count > 0)
            {
                int count = 0;
                bool truncated = false;
                info["children"] = Tree(node.Children, "", 1, 100, ref count, ref truncated);
            }
            return info;
        }

        static object SetNode(JObject args)
        {
            var node = FindNode((string)args["node"]);
            var changed = new JArray();

            if (args["properties"] is JObject properties)
            {
                if (node.Tag == null)
                    throw new McpException("The node has no properties.");
                foreach (var property in properties)
                {
                    McpJson.Assign(node.Tag, property.Key, property.Value);
                    changed.Add(property.Key);
                }
                node.OnPropertyTagChanged?.Invoke(node, EventArgs.Empty);
            }
            if (args["ui_properties"] is JObject uiProperties)
            {
                if (node.TagUI?.Tag == null)
                    throw new McpException("The node has no ui_properties.");
                foreach (var property in uiProperties)
                {
                    McpJson.Assign(node.TagUI.Tag, property.Key, property.Value);
                    changed.Add(property.Key);
                }
            }

            if (args["position"] != null || args["rotation"] != null || args["scale"] != null)
            {
                var transform = TransformOf(FindRender(node));
                if (transform == null)
                    throw new McpException("The node has no transform. Only objects, areas and path points can be moved.");
                ApplyTransform(transform, args);
                changed.Add("transform");
            }

            if (args["header"] != null)
            {
                string header = (string)args["header"];
                if (node.Tag is IRenamableNode renamable)
                    renamable.Renamed(header);
                node.Header = header;
                node.OnHeaderRenamed?.Invoke(node, EventArgs.Empty);
                changed.Add("header");
            }
            if (args["checked"] != null)
            {
                node.IsChecked = (bool)args["checked"];
                changed.Add("checked");
            }
            if (args["expanded"] != null)
            {
                node.IsExpanded = (bool)args["expanded"];
                changed.Add("expanded");
            }

            UpdateViewport();

            var result = NodeBrief(node, PathOf(node));
            result["changed"] = changed;
            var current = TransformOf(FindRender(node));
            if (current != null)
                result["transform"] = TransformInfo(current);
            return result;
        }

        static void ApplyTransform(GLTransform transform, JObject args)
        {
            if (args["position"] != null)
                transform.Position = ToVec(args["position"], "position");
            if (args["rotation"] != null)
                transform.RotationEulerDegrees = ToVec(args["rotation"], "rotation");
            if (args["scale"] != null)
                transform.Scale = ToVec(args["scale"], "scale");
            transform.UpdateMatrix(true);
        }

        static void DeselectAll(Workspace workspace)
        {
            workspace.Outliner.DeselectAll();
            var context = GLContext.ActiveContext;
            context?.Scene?.DeselectAll(context);
        }

        static void Select(Workspace workspace, NodeBase node)
        {
            node.ExpandParent();
            node.IsSelected = true;
            if (!workspace.Outliner.SelectedNodes.Contains(node))
                workspace.Outliner.AddSelection(node);
        }

        static List<NodeBase> NodeList(JObject args)
        {
            if (!(args["nodes"] is JArray array))
                throw new McpException("nodes must be an array of node ids or paths.");
            return array.Select(x => FindNode((string)x)).ToList();
        }

        static object SelectNodes(JObject args)
        {
            var workspace = Active();
            var nodes = NodeList(args);

            if ((bool?)args["add"] != true)
                DeselectAll(workspace);
            foreach (var node in nodes)
                Select(workspace, node);

            UpdateViewport();
            return new JObject() { ["selection"] = new JArray(workspace.GetSelected().Take(100).Select(x => NodeBrief(x))) };
        }

        static object DeleteNodes(JObject args)
        {
            var workspace = Active();
            var nodes = NodeList(args);
            if (nodes.Count == 0)
                return new JObject() { ["deleted"] = 0 };

            int before = AllNodes().Count();
            var course = FindCourse(workspace);

            //Things of the course are deleted through their editor, as the delete key does.
            var courseNodes = nodes.Where(x => FindRender(x) != null).ToList();
            if (course != null && courseNodes.Count > 0)
            {
                DeselectAll(workspace);
                foreach (var node in courseNodes)
                    Select(workspace, node);

                //No undo collection around this: the path tools open their own, which would drop what was collected so far.
                foreach (var editor in course.Editors)
                    editor.RemoveSelected();
            }

            //Other nodes through the delete or remove item of their context menu.
            foreach (var node in nodes.Except(courseNodes))
            {
                var item = node.ContextMenus?.FirstOrDefault(x => IsDeleteItem(x));
                if (item == null)
                    throw new McpException($"'{HeaderOf(node)}' has no delete item in its context menu. See get_node for what it offers.");

                DeselectAll(workspace);
                Select(workspace, node);
                item.Command?.Execute(item);
            }

            UpdateViewport();
            return new JObject() { ["deleted"] = before - AllNodes().Count() };
        }

        static bool IsDeleteItem(MenuItemModel item)
        {
            string name = Clean(item.Header).ToLowerInvariant();
            string label = Label(item.Header).ToLowerInvariant();
            return name == "delete" || name == "remove" || label == "delete" || label == "remove";
        }

        #endregion

        #region Menus

        static JArray MenuTree(IEnumerable<MenuItemModel> items)
        {
            var list = new JArray();
            foreach (var item in items)
            {
                string label = Label(item.Header);
                if (string.IsNullOrEmpty(label))
                {
                    //An icon button: its tool tip names it.
                    label = Label(item.ToolTip);
                    if (string.IsNullOrEmpty(label))
                        continue;
                }

                var entry = new JObject() { ["label"] = label };
                string name = Clean(item.Header);
                if (!string.IsNullOrEmpty(name) && name != label)
                    entry["name"] = name;
                if (item.IsChecked)
                    entry["checked"] = true;
                if (!item.IsEnabled)
                    entry["enabled"] = false;
                if (item.MenuItems != null && item.MenuItems.Count > 0)
                    entry["items"] = MenuTree(item.MenuItems);
                list.Add(entry);
            }
            return list;
        }

        static bool MenuMatches(MenuItemModel item, string text)
        {
            return Label(item.Header).Equals(text, StringComparison.OrdinalIgnoreCase)
                || Clean(item.Header).Equals(text, StringComparison.OrdinalIgnoreCase)
                || (string.IsNullOrEmpty(Clean(item.Header)) && Label(item.ToolTip).Equals(text, StringComparison.OrdinalIgnoreCase))
                || (item.Header ?? "").Equals(text, StringComparison.OrdinalIgnoreCase);
        }

        static MenuItemModel FindMenu(IEnumerable<MenuItemModel> items, string path)
        {
            //The whole path as one name first, as a label can hold a slash.
            var whole = items.FirstOrDefault(x => MenuMatches(x, path.Trim()));
            if (whole != null)
                return whole;

            int split = path.IndexOf('/');
            if (split < 0)
                return null;

            string head = path.Substring(0, split).Trim();
            string tail = path.Substring(split + 1);
            foreach (var item in items.Where(x => MenuMatches(x, head)))
            {
                if (item.MenuItems == null)
                    continue;
                var found = FindMenu(item.MenuItems, tail);
                if (found != null)
                    return found;
            }
            return null;
        }

        static readonly string[] MenuScopes = { "edit", "view", "modes", "add", "viewport", "filter", "tool" };

        static List<MenuItemModel> MenuScope(Workspace workspace, string scope)
        {
            var items = new List<MenuItemModel>();
            switch (scope)
            {
                case "edit":
                    if (workspace.ActiveEditor != null)
                        items.AddRange(workspace.GetEditMenuItems());
                    break;
                case "view":
                    items.AddRange(workspace.ViewportWindow.GetViewMenuItems());
                    if (workspace.ActiveEditor != null)
                        items.AddRange(workspace.GetViewMenuItems());
                    break;
                case "modes":
                    items.AddRange(workspace.WorkspaceTools);
                    break;
                case "add":
                    if (GLContext.ActiveContext?.Scene != null)
                        items.AddRange(GLContext.ActiveContext.Scene.MenuItemsAdd);
                    break;
                case "viewport":
                    if (workspace.ActiveEditor != null)
                        items.AddRange(workspace.GetViewportMenuIcons());
                    break;
                case "filter":
                    if (workspace.Outliner.FilterMenuItems != null)
                        items.AddRange(workspace.Outliner.FilterMenuItems);
                    break;
                case "tool":
                    var tool = FindCourse(workspace)?.ActiveEditor;
                    if (tool?.MenuItems != null)
                        items.AddRange(tool.MenuItems);
                    break;
                default:
                    throw new McpException($"No menu scope '{scope}'. Scopes: {string.Join(", ", MenuScopes)}, main.");
            }
            return items;
        }

        static JArray MainMenuTree(IEnumerable<UIFramework.MenuItem> items)
        {
            var list = new JArray();
            foreach (var item in items)
            {
                string label = Clean(item.Header);
                if (string.IsNullOrEmpty(label))
                    continue;

                var entry = new JObject() { ["label"] = label };
                if (!item.Enabled)
                    entry["enabled"] = false;
                if (item.MenuItems.Count > 0)
                    entry["items"] = MainMenuTree(item.MenuItems);
                else if (item.RenderItems != null)
                    entry["filled_at_run_time"] = true;
                list.Add(entry);
            }
            return list;
        }

        static UIFramework.MenuItem FindMainMenu(IEnumerable<UIFramework.MenuItem> items, string path)
        {
            var whole = items.FirstOrDefault(x => Clean(x.Header).Equals(path.Trim(), StringComparison.OrdinalIgnoreCase));
            if (whole != null)
                return whole;

            int split = path.IndexOf('/');
            if (split < 0)
                return null;

            string head = path.Substring(0, split).Trim();
            foreach (var item in items.Where(x => Clean(x.Header).Equals(head, StringComparison.OrdinalIgnoreCase)))
            {
                var found = FindMainMenu(item.MenuItems, path.Substring(split + 1));
                if (found != null)
                    return found;
            }
            return null;
        }

        static object ListMenus(JObject args)
        {
            string scope = (string)args["scope"];
            string nodeSpec = (string)args["node"];
            var result = new JObject();

            if (!string.IsNullOrEmpty(nodeSpec))
            {
                var node = FindNode(nodeSpec);
                result["node"] = NodeBrief(node);
                result["menu"] = MenuTree(node.ContextMenus ?? new List<MenuItemModel>());
                return result;
            }

            if (scope == "main" || string.IsNullOrEmpty(scope))
                result["main"] = MainMenuTree(MainWindow.Instance.McpMenuItems);
            if (scope == "main")
                return result;

            var workspace = Workspace.ActiveWorkspace;
            if (workspace == null)
            {
                if (!string.IsNullOrEmpty(scope))
                    Active();
                return result;
            }

            foreach (string name in string.IsNullOrEmpty(scope) ? MenuScopes : new[] { scope })
                result[name] = MenuTree(MenuScope(workspace, name));
            return result;
        }

        static object InvokeMenu(JObject args)
        {
            string path = (string)args["path"];
            string scope = (string)args["scope"];
            string nodeSpec = (string)args["node"];
            if (string.IsNullOrWhiteSpace(path))
                throw new McpException("No menu item was given.");

            if (scope == "main")
            {
                var main = FindMainMenu(MainWindow.Instance.McpMenuItems, path);
                if (main == null)
                    throw new McpException($"No item '{path}' in the main menu. See list_menus.");
                if (!main.Enabled)
                    throw new McpException($"'{path}' is disabled now.");
                main.Execute();
                return new JObject() { ["invoked"] = Clean(main.Header) };
            }

            var workspace = Active();
            MenuItemModel item = null;

            if (!string.IsNullOrEmpty(nodeSpec))
            {
                var node = FindNode(nodeSpec);
                item = FindMenu(node.ContextMenus ?? new List<MenuItemModel>(), path);
                if (item == null)
                    throw new McpException($"'{HeaderOf(node)}' has no menu item '{path}'. See get_node.");

                //Items act on the selection, as after a right click on the node.
                if (!node.IsSelected || workspace.GetSelected().Count != 1)
                {
                    DeselectAll(workspace);
                    Select(workspace, node);
                }
            }
            else
            {
                foreach (string name in string.IsNullOrEmpty(scope) ? MenuScopes : new[] { scope })
                {
                    item = FindMenu(MenuScope(workspace, name), path);
                    if (item != null)
                    {
                        scope = name;
                        break;
                    }
                }
                if (item == null)
                    throw new McpException($"No menu item '{path}'. See list_menus.");
            }

            if (!item.IsEnabled)
                throw new McpException($"'{path}' is disabled now.");
            if (item.MenuItems != null && item.MenuItems.Count > 0)
                throw new McpException($"'{path}' is a menu. Its items: {string.Join(", ", item.MenuItems.Select(x => Label(x.Header)))}");

            if (item.CanCheck)
                item.IsChecked = !item.IsChecked;
            item.Command?.Execute(item);

            if (scope == "modes")
                workspace.ActiveWorkspaceTool = item;

            UpdateViewport();
            return new JObject() { ["invoked"] = Label(item.Header) };
        }

        static object DialogRespond(JObject args)
        {
            string name = GetOpenDialogName();
            if (name == null)
                throw new McpException("No dialog of the editor is open.");

            DialogHandler.ClosePopup((bool?)args["ok"] == true);
            return new JObject() { ["closed"] = name, ["ok"] = (bool?)args["ok"] == true };
        }

        #endregion

        #region Viewport

        static object Screenshot(JObject args)
        {
            string target = ((string)args["target"] ?? "viewport").Trim().ToLowerInvariant();
            int maxWidth = Math.Max(16, Math.Min(8192, (int?)args["max_width"] ?? 1280));

            int framebuffer, width, height;
            var buffer = OpenTK.Graphics.OpenGL.ReadBufferMode.ColorAttachment0;
            if (target == "window")
            {
                //The frame on screen.
                var size = McpFramework.Instance.ClientSize;
                framebuffer = 0;
                width = size.Width;
                height = size.Height;
                buffer = OpenTK.Graphics.OpenGL.ReadBufferMode.Front;
            }
            else if (target == "viewport")
            {
                //The picture the viewport window shows.
                var screen = Active().ViewportWindow.Viewports.FirstOrDefault();
                var final = screen?.GetType().GetField("FinalBuffer", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(screen) as Framebuffer;
                if (final == null)
                    throw new McpException("The viewport has no picture yet.");
                framebuffer = final.ID;
                width = final.Width;
                height = final.Height;
            }
            else
                throw new McpException("target is viewport or window.");

            if (width < 2 || height < 2)
                throw new McpException($"The {target} is not drawn yet. Is the window minimized?");

            byte[] pixels = new byte[width * height * 4];
            OpenTK.Graphics.OpenGL.GL.BindFramebuffer(OpenTK.Graphics.OpenGL.FramebufferTarget.Framebuffer, framebuffer);
            OpenTK.Graphics.OpenGL.GL.ReadBuffer(buffer);
            OpenTK.Graphics.OpenGL.GL.PixelStore(OpenTK.Graphics.OpenGL.PixelStoreParameter.PackAlignment, 1);
            OpenTK.Graphics.OpenGL.GL.ReadPixels(0, 0, width, height,
                OpenTK.Graphics.OpenGL.PixelFormat.Rgba, OpenTK.Graphics.OpenGL.PixelType.UnsignedByte, pixels);
            OpenTK.Graphics.OpenGL.GL.BindFramebuffer(OpenTK.Graphics.OpenGL.FramebufferTarget.Framebuffer, 0);
            if (framebuffer == 0)
                OpenTK.Graphics.OpenGL.GL.ReadBuffer(OpenTK.Graphics.OpenGL.ReadBufferMode.Back);

            //Opaque, and the first row at the top.
            int stride = width * 4;
            byte[] flipped = new byte[pixels.Length];
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(pixels, (height - 1 - y) * stride, flipped, y * stride, stride);
            for (int i = 3; i < flipped.Length; i += 4)
                flipped[i] = 255;

            byte[] png;
            using (var image = SixLabors.ImageSharp.Image.LoadPixelData<SixLabors.ImageSharp.PixelFormats.Rgba32>(flipped, width, height))
            using (var stream = new MemoryStream())
            {
                if (width > maxWidth)
                {
                    int newHeight = Math.Max(1, height * maxWidth / width);
                    SixLabors.ImageSharp.Processing.ProcessingExtensions.Mutate(image,
                        x => SixLabors.ImageSharp.Processing.ResizeExtensions.Resize(x, maxWidth, newHeight));
                    width = maxWidth;
                    height = newHeight;
                }
                SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, stream);
                png = stream.ToArray();
            }

            var info = new JObject() { ["target"] = target, ["width"] = width, ["height"] = height };
            string path = (string)args["save_path"];
            if (!string.IsNullOrEmpty(path))
            {
                path = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, png);
                info["saved"] = path;
            }
            return new McpImage() { Png = png, Info = info };
        }

        static JObject CameraInfo()
        {
            var camera = Context().Camera;
            return new JObject()
            {
                ["mode"] = camera.Mode.ToString(),
                ["eye"] = Vec(camera.GetViewPostion()),
                ["target"] = Vec(camera.TargetPosition),
                ["distance"] = camera.TargetDistance,
                ["rotation"] = new JArray(camera.RotationDegreesX, camera.RotationDegreesY, camera.RotationDegreesZ),
                ["fov"] = camera.FovDegrees,
                ["near"] = camera.ZNear,
                ["far"] = camera.ZFar,
                ["orthographic"] = camera.IsOrthographic,
            };
        }

        static object SetCamera(JObject args)
        {
            var camera = Context().Camera;

            if (args["mode"] != null)
                camera.Mode = (Camera.CameraMode)McpJson.Convert(args["mode"], typeof(Camera.CameraMode));
            if (args["orthographic"] != null)
                camera.IsOrthographic = (bool)args["orthographic"];
            if (args["fov"] != null)
                camera.FovDegrees = (float)args["fov"];

            if (args["eye"] != null)
            {
                if (args["target"] == null)
                    throw new McpException("eye needs target, the point to look at.");
                camera.SetLookAt(ToVec(args["eye"], "eye"), ToVec(args["target"], "target"));
            }
            else if (args["target"] != null)
                camera.TargetPosition = ToVec(args["target"], "target");

            if (!string.IsNullOrEmpty((string)args["focus_node"]))
            {
                var node = FindNode((string)args["focus_node"]);
                var render = FindRender(node);
                var transform = TransformOf(render);
                if (transform == null && render is RenderablePath path && path.PathPoints.Count > 0)
                    transform = path.PathPoints[0].Transform;
                if (transform == null)
                    throw new McpException($"'{HeaderOf(node)}' has no place in the scene to look at.");
                camera.FocusOnObject(transform);
            }

            if (args["rotation"] != null)
            {
                var rotation = ToVec(args["rotation"], "rotation");
                camera.RotationDegreesX = rotation.X;
                camera.RotationDegreesY = rotation.Y;
                camera.RotationDegreesZ = rotation.Z;
            }
            if (args["distance"] != null)
                camera.TargetDistance = (float)args["distance"];

            camera.UpdateMatrices();
            UpdateViewport();
            return CameraInfo();
        }

        static object UndoRedo(JObject args, bool undo)
        {
            var scene = Context().Scene;
            int steps = Math.Max(1, (int?)args["steps"] ?? 1);
            for (int i = 0; i < steps; i++)
            {
                if (undo)
                    scene.Undo();
                else
                    scene.Redo();
            }
            UpdateViewport();
            return new JObject() { [undo ? "undone" : "redone"] = steps };
        }

        #endregion

        #region Log, reflection and settings

        static string Tail(string text, int max)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            return text.Length <= max ? text : "..." + text.Substring(text.Length - max);
        }

        static object GetLog(JObject args)
        {
            int max = (int?)args["max_chars"] ?? 6000;

            if ((bool?)args["check"] == true)
                Active().PrintErrors();

            return new JObject()
            {
                ["errors"] = Tail(StudioLogger.GetErrorLog(), max),
                ["warnings"] = Tail(StudioLogger.GetWarningLog(), max),
                ["log"] = Tail(StudioLogger.GetLog(), max),
            };
        }

        static object Root(string name)
        {
            switch ((name ?? "").ToLowerInvariant())
            {
                case "workspace": return Active();
                case "editor": return Active().ActiveEditor;
                case "files": return Files(Active()).ToList();
                case "context": return Context();
                case "scene": return Context().Scene;
                case "camera": return Context().Camera;
                case "settings": return MainWindow.Instance.McpGlobalSettings;
                case "course": return Course();
                case "course_definition": return Course().MapLoader.CourseDefinition;
                case "map_loader": return Course().MapLoader;
                case "turbo_settings": return new StaticMembers(typeof(TurboLibrary.GlobalSettings));
                case "game_paths": return new StaticMembers(typeof(TurboLibrary.PluginConfig));
                default:
                    throw new McpException($"No root '{name}'. Roots: workspace, editor, files, scene, context, camera, settings, course, course_definition, map_loader, turbo_settings, game_paths.");
            }
        }

        //The static fields and properties of a type, read and written like those of an object.
        class StaticMembers
        {
            public Type Type;
            public StaticMembers(Type type) { Type = type; }

            const BindingFlags Flags = BindingFlags.Public | BindingFlags.Static;

            public object Get(string name)
            {
                var property = Type.GetProperty(name, Flags);
                if (property != null)
                    return property.GetValue(null);
                var field = Type.GetField(name, Flags);
                if (field != null)
                    return field.GetValue(null);
                throw new McpException($"{Type.Name} has no static member '{name}'. Members: {string.Join(", ", Names())}");
            }

            public void Set(string name, JToken value)
            {
                var property = Type.GetProperty(name, Flags);
                if (property != null)
                {
                    property.SetValue(null, McpJson.Convert(value, property.PropertyType));
                    return;
                }
                var field = Type.GetField(name, Flags);
                if (field == null)
                    throw new McpException($"{Type.Name} has no static member '{name}'.");
                field.SetValue(null, McpJson.Convert(value, field.FieldType));
            }

            public IEnumerable<string> Names()
            {
                return Type.GetProperties(Flags).Where(x => x.GetIndexParameters().Length == 0).Select(x => x.Name)
                    .Concat(Type.GetFields(Flags).Select(x => x.Name));
            }

            public JObject ToJson(int depth, int maxItems)
            {
                var result = new JObject() { ["$type"] = Type.Name };
                foreach (string name in Names())
                {
                    try { result[name] = McpJson.Serialize(Get(name), depth - 1, maxItems); } catch { }
                }
                return result;
            }
        }

        //Splits "Name.Rest[0]" into its first member and the rest.
        static void SplitPath(string path, out string first, out string rest)
        {
            path = (path ?? "").Trim().TrimStart('.');
            int end = path.IndexOfAny(new[] { '.', '[' });
            first = end < 0 ? path : path.Substring(0, end);
            rest = end < 0 ? "" : path.Substring(end);
        }

        static object Inspect(JObject args)
        {
            object root = Root((string)args["root"]);
            string path = (string)args["path"];
            int depth = (int?)args["depth"] ?? 1;
            int maxItems = (int?)args["max_items"] ?? 50;

            if (root is StaticMembers statics)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return new JObject() { ["value"] = statics.ToJson(Math.Max(depth, 1), maxItems) };
                SplitPath(path, out string first, out string rest);
                return new JObject() { ["value"] = McpJson.Serialize(McpJson.Resolve(statics.Get(first), rest), depth, maxItems) };
            }

            object value = McpJson.Resolve(root, path);
            var result = new JObject() { ["value"] = McpJson.Serialize(value, Math.Max(depth, string.IsNullOrWhiteSpace(path) ? 1 : 0), maxItems) };
            if (value != null)
                result["type"] = value.GetType().Name;
            return result;
        }

        static object SetValue(JObject args)
        {
            object root = Root((string)args["root"]);
            string path = (string)args["path"];
            var value = args["value"];

            if (root is StaticMembers statics)
            {
                SplitPath(path, out string first, out string rest);
                if (string.IsNullOrEmpty(rest))
                    statics.Set(first, value);
                else
                    McpJson.Assign(statics.Get(first), rest, value);
            }
            else
                McpJson.Assign(root, path, value);

            UpdateViewport();
            return new JObject() { ["set"] = path };
        }

        static JObject GamePaths()
        {
            return new JObject()
            {
                ["game_path"] = TurboLibrary.PluginConfig.MK8DGamePath,
                ["update_path"] = TurboLibrary.PluginConfig.MK8DUpdatePath,
                ["aoc_path"] = TurboLibrary.PluginConfig.MK8AOCPath,
                ["mod_path"] = TurboLibrary.PluginConfig.MK8ModPath,
                ["game_path_valid"] = !string.IsNullOrEmpty(TurboLibrary.PluginConfig.MK8DGamePath)
                    && TurboLibrary.PluginConfig.IsValidGamePath(TurboLibrary.PluginConfig.MK8DGamePath),
            };
        }

        static object GetSettings(JObject args)
        {
            return new JObject()
            {
                ["game_paths"] = GamePaths(),
                ["editor"] = McpJson.Serialize(MainWindow.Instance.McpGlobalSettings, 3, 50),
            };
        }

        static object SetGamePaths(JObject args)
        {
            void check(string key, string label)
            {
                string value = (string)args[key];
                if (!string.IsNullOrEmpty(value) && !Directory.Exists(value))
                    throw new McpException($"The {label} {value} does not exist.");
            }
            check("game_path", "game folder");
            check("update_path", "update folder");
            check("aoc_path", "DLC folder");

            if (args["game_path"] != null) TurboLibrary.PluginConfig.MK8DGamePath = (string)args["game_path"] ?? "";
            if (args["update_path"] != null) TurboLibrary.PluginConfig.MK8DUpdatePath = (string)args["update_path"] ?? "";
            if (args["aoc_path"] != null) TurboLibrary.PluginConfig.MK8AOCPath = (string)args["aoc_path"] ?? "";
            if (args["mod_path"] != null) TurboLibrary.PluginConfig.MK8ModPath = (string)args["mod_path"] ?? "";

            //Write the configuration and load what depends on it again.
            var instance = typeof(TurboLibrary.PluginConfig)
                .GetField("Instance", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as TurboLibrary.PluginConfig;
            (instance ?? new TurboLibrary.PluginConfig()).Save();

            TurboLibrary.GlobalSettings.ObjDatabase.Clear();
            TurboLibrary.GlobalSettings.LoadDataBase();

            var result = GamePaths();
            result["objects_in_database"] = TurboLibrary.GlobalSettings.ObjDatabase.Count;
            return result;
        }

        #endregion
    }
}
