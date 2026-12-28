using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TrackStudio.Mcp
{
    /// <summary>
    /// A Model Context Protocol server inside Track Studio (Streamable HTTP, JSON answers).
    /// It listens on this computer only and runs every tool call on the UI thread.
    /// </summary>
    public class McpServer
    {
        public const int DEFAULT_PORT = 8765;
        public const string ENDPOINT = "/mcp";

        static readonly string[] ProtocolVersions = { "2025-06-18", "2025-03-26", "2024-11-05" };

        //Time a tool call may take, loading and saving large files included.
        const int CALL_TIMEOUT_MS = 10 * 60 * 1000;

        public static McpServer Instance { get; private set; }

        public int Port { get; private set; }
        public string Url => $"http://127.0.0.1:{Port}{ENDPOINT}";

        HttpListener Listener;
        Thread ListenThread;

        /// <summary>
        /// Starts the server. Returns null, with the reason logged, if the port cannot be opened.
        /// </summary>
        public static McpServer Start(int port)
        {
            var server = new McpServer() { Port = port };
            try
            {
                server.Listener = new HttpListener();
                server.Listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                server.Listener.Prefixes.Add($"http://localhost:{port}/");
                server.Listener.Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"MCP server not started on port {port}: {ex.Message}");
                return null;
            }

            server.ListenThread = new Thread(server.Listen) { IsBackground = true, Name = "McpServer" };
            server.ListenThread.Start();

            Instance = server;
            Console.WriteLine($"MCP server listening on {server.Url}");
            return server;
        }

        void Listen()
        {
            while (Listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = Listener.GetContext();
                }
                catch
                {
                    break;
                }
                ThreadPool.QueueUserWorkItem(_ => Handle(context));
            }
        }

        void Handle(HttpListenerContext context)
        {
            try
            {
                var request = context.Request;

                //Only this computer: a web page in a browser must not reach the editor.
                if (!IsLocalHost(request.Url.Host) || !IsAllowedOrigin(request.Headers["Origin"]))
                {
                    Respond(context, 403, "Forbidden");
                    return;
                }
                if (request.Url.AbsolutePath.TrimEnd('/') != ENDPOINT)
                {
                    Respond(context, 404, "Not found. The MCP endpoint is " + ENDPOINT);
                    return;
                }
                if (request.HttpMethod != "POST")
                {
                    context.Response.Headers["Allow"] = "POST";
                    Respond(context, 405, "Method not allowed");
                    return;
                }

                string body;
                using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                    body = reader.ReadToEnd();

                JToken message;
                try
                {
                    message = JToken.Parse(body);
                }
                catch (Exception ex)
                {
                    RespondJson(context, Error(null, -32700, "Parse error: " + ex.Message));
                    return;
                }

                if (message is JArray batch)
                {
                    var answers = new JArray();
                    foreach (var item in batch.OfType<JObject>())
                    {
                        var answer = Process(item);
                        if (answer != null)
                            answers.Add(answer);
                    }
                    if (answers.Count == 0)
                        Respond(context, 202, "");
                    else
                        RespondJson(context, answers);
                    return;
                }

                var response = message is JObject obj ? Process(obj) : Error(null, -32600, "Invalid request");
                if (response == null)
                    Respond(context, 202, ""); //A notification or a response has no answer.
                else
                    RespondJson(context, response);
            }
            catch (Exception ex)
            {
                try { Respond(context, 500, ex.Message); } catch { }
            }
        }

        static bool IsLocalHost(string host)
        {
            return host == "127.0.0.1" || host == "localhost" || host == "[::1]" || host == "::1";
        }

        static bool IsAllowedOrigin(string origin)
        {
            if (string.IsNullOrEmpty(origin))
                return true; //Not a browser.
            return Uri.TryCreate(origin, UriKind.Absolute, out Uri uri) && IsLocalHost(uri.Host);
        }

        JObject Process(JObject message)
        {
            var id = message["id"];
            string method = (string)message["method"];

            //Responses and notifications of the client need no answer.
            if (method == null || id == null)
                return null;

            try
            {
                var args = message["params"] as JObject ?? new JObject();
                switch (method)
                {
                    case "initialize": return Result(id, Initialize(args));
                    case "ping": return Result(id, new JObject());
                    case "tools/list": return Result(id, new JObject() { ["tools"] = McpTools.List() });
                    case "tools/call": return Result(id, CallTool(args));
                    case "resources/list": return Result(id, new JObject() { ["resources"] = new JArray() });
                    case "resources/templates/list": return Result(id, new JObject() { ["resourceTemplates"] = new JArray() });
                    case "prompts/list": return Result(id, new JObject() { ["prompts"] = new JArray() });
                    default: return Error(id, -32601, "Method not found: " + method);
                }
            }
            catch (Exception ex)
            {
                return Error(id, -32603, ex.Message);
            }
        }

        JObject Initialize(JObject args)
        {
            string requested = (string)args["protocolVersion"];
            string version = ProtocolVersions.Contains(requested) ? requested : ProtocolVersions[0];

            return new JObject()
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JObject() { ["tools"] = new JObject() { ["listChanged"] = false } },
                ["serverInfo"] = new JObject()
                {
                    ["name"] = "track-studio",
                    ["title"] = "Track Studio",
                    ["version"] = Assembly.GetExecutingAssembly().GetName().Version.ToString(),
                },
                ["instructions"] = McpTools.Instructions,
            };
        }

        JObject CallTool(JObject args)
        {
            string name = (string)args["name"];
            var arguments = args["arguments"] as JObject ?? new JObject();

            var tool = McpTools.Find(name);
            if (tool == null)
                throw new Exception("Unknown tool: " + name);

            //Name what is missing or misspelled, in place of a fault deep in the tool.
            var known = (tool.Schema["properties"] as JObject)?.Properties().Select(x => x.Name).ToList() ?? new List<string>();
            var missing = (tool.Schema["required"] as JArray)?.Select(x => (string)x)
                .Where(x => arguments[x] == null || arguments[x].Type == JTokenType.Null).ToList() ?? new List<string>();
            var unknown = arguments.Properties().Select(x => x.Name).Where(x => !known.Contains(x)).ToList();
            if (missing.Count > 0 || unknown.Count > 0)
            {
                string problem = "";
                if (missing.Count > 0) problem += $"Missing: {string.Join(", ", missing)}. ";
                if (unknown.Count > 0) problem += $"Unknown: {string.Join(", ", unknown)}. ";
                return new JObject()
                {
                    ["content"] = new JArray(Text(new JObject() { ["error"] = $"{problem}The arguments of {name}: {string.Join(", ", known)}." })),
                    ["isError"] = true,
                };
            }

            var answers = (arguments["dialogs"] as JArray)?.Select(x => x.Type == JTokenType.Null ? null : x.ToString());
            McpJob job;
            if (tool.Background)
            {
                //Nothing of the editor is touched: no need to hold up its window.
                job = new McpJob();
                try { job.Result = tool.Handler(arguments); }
                catch (Exception ex) { job.Error = ex; }
            }
            else
                job = McpDispatcher.Run(() => tool.Handler(arguments), answers, CALL_TIMEOUT_MS);

            var content = new JArray();
            bool isError = job.Error != null;

            if (isError)
            {
                var error = new JObject() { ["error"] = job.Error.Message };
                if (!(job.Error is McpException) && !(job.Error is TimeoutException))
                {
                    error["type"] = job.Error.GetType().Name;
                    //Where it failed, to tell a fault of the editor from one of the call.
                    var frames = (job.Error.StackTrace ?? "").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).Take(4);
                    error["at"] = new JArray(frames);
                }
                AddState(error, job);
                content.Add(Text(error));
            }
            else if (job.Result is McpImage image)
            {
                content.Add(new JObject() { ["type"] = "image", ["data"] = Convert.ToBase64String(image.Png), ["mimeType"] = "image/png" });
                var info = image.Info ?? new JObject();
                AddState(info, job);
                content.Add(Text(info));
            }
            else
            {
                var result = job.Result as JObject ?? new JObject() { ["result"] = job.Result as JToken ?? JValue.CreateNull() };
                AddState(result, job);
                content.Add(Text(result));
            }

            return new JObject() { ["content"] = content, ["isError"] = isError };
        }

        //What the call left behind: native dialogs it answered and a dialog of the editor that is still open.
        static void AddState(JObject result, McpJob job)
        {
            if (job.Dialogs.Count > 0)
                result["native_dialogs"] = job.Dialogs;

            string dialog = McpTools.GetOpenDialogName();
            if (dialog != null)
                result["open_dialog"] = new JObject()
                {
                    ["name"] = dialog,
                    ["hint"] = "A dialog of the editor is open and waits. Close it with dialog_respond (ok true or false).",
                };
        }

        static JObject Text(JToken value)
        {
            string text = value.ToString(Formatting.None);
            if (text.Length > McpJson.MAX_RESULT_CHARS)
            {
                text = new JObject()
                {
                    ["error"] = $"The result is too large ({text.Length} characters). Ask for less: a deeper path, a smaller depth, offset and limit.",
                }.ToString(Formatting.None);
            }
            return new JObject() { ["type"] = "text", ["text"] = text };
        }

        static JObject Result(JToken id, JToken result)
        {
            return new JObject() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }

        static JObject Error(JToken id, int code, string message)
        {
            return new JObject()
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id ?? JValue.CreateNull(),
                ["error"] = new JObject() { ["code"] = code, ["message"] = message },
            };
        }

        static void RespondJson(HttpListenerContext context, JToken json)
        {
            byte[] data = Encoding.UTF8.GetBytes(json.ToString(Formatting.None));
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = data.Length;
            context.Response.OutputStream.Write(data, 0, data.Length);
            context.Response.Close();
        }

        static void Respond(HttpListenerContext context, int status, string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            context.Response.StatusCode = status;
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength64 = data.Length;
            if (data.Length > 0)
                context.Response.OutputStream.Write(data, 0, data.Length);
            context.Response.Close();
        }
    }

    /// <summary>
    /// An error of a tool call that is told to the client as it is.
    /// </summary>
    public class McpException : Exception
    {
        public McpException(string message) : base(message) { }
    }

    /// <summary>
    /// A picture as the result of a tool call.
    /// </summary>
    public class McpImage
    {
        public byte[] Png;
        public JObject Info;
    }
}
