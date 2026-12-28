using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace TrackStudio.Mcp
{
    /// <summary>
    /// "TrackStudio --mcp-stdio": passes MCP messages between the standard input and output and the
    /// server inside the running editor, for clients that only start a command. Starts the editor if it does not run.
    /// </summary>
    public static class McpStdioBridge
    {
        //Time the editor gets to start and open its port.
        const int START_TIMEOUT_MS = 90 * 1000;

        /// <summary>
        /// The port from "--mcp-port=N", else from the environment variable TRACKSTUDIO_MCP_PORT, else the default.
        /// </summary>
        public static int GetPort(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string value = null;
                if (args[i].StartsWith("--mcp-port="))
                    value = args[i].Substring("--mcp-port=".Length);
                else if (args[i] == "--mcp-port" && i + 1 < args.Length)
                    value = args[i + 1];

                if (value != null && int.TryParse(value, out int port) && port > 0 && port < 65536)
                    return port;
            }

            string env = Environment.GetEnvironmentVariable("TRACKSTUDIO_MCP_PORT");
            if (int.TryParse(env, out int envPort) && envPort > 0 && envPort < 65536)
                return envPort;

            return McpServer.DEFAULT_PORT;
        }

        public static void Run(string[] args)
        {
            int port = GetPort(args);
            string url = $"http://127.0.0.1:{port}{McpServer.ENDPOINT}";

            var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            using (var client = new HttpClient() { Timeout = Timeout.InfiniteTimeSpan })
            {
                string line;
                while ((line = input.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    string answer;
                    try
                    {
                        answer = Send(client, url, line, port);
                    }
                    catch (Exception ex)
                    {
                        answer = ErrorFor(line, "Track Studio cannot be reached: " + ex.Message);
                    }

                    if (!string.IsNullOrEmpty(answer))
                        output.WriteLine(answer);
                }
            }
        }

        static string Send(HttpClient client, string url, string message, int port)
        {
            try
            {
                return Post(client, url, message);
            }
            catch (HttpRequestException)
            {
                //The editor does not run. Start it and wait for its server.
                StartEditor(port);

                var watch = Stopwatch.StartNew();
                while (true)
                {
                    Thread.Sleep(500);
                    try
                    {
                        return Post(client, url, message);
                    }
                    catch (HttpRequestException) when (watch.ElapsedMilliseconds < START_TIMEOUT_MS)
                    {
                    }
                }
            }
        }

        static string Post(HttpClient client, string url, string message)
        {
            using (var content = new StringContent(message, Encoding.UTF8, "application/json"))
            using (var response = client.PostAsync(url, content).GetAwaiter().GetResult())
            {
                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if ((int)response.StatusCode == 202)
                    return null;
                if (!response.IsSuccessStatusCode)
                    return ErrorFor(message, $"Track Studio answered {(int)response.StatusCode}: {body}");
                return body.Replace("\r", "").Replace("\n", "");
            }
        }

        static void StartEditor(int port)
        {
            string exe = Environment.ProcessPath;
            Process.Start(new ProcessStartInfo(exe, $"--mcp-port={port}")
            {
                UseShellExecute = true, //Its own window, apart from the pipes of this process.
                WorkingDirectory = Path.GetDirectoryName(exe),
            });
        }

        //A JSON-RPC error for a request. A notification gets no answer.
        static string ErrorFor(string message, string text)
        {
            try
            {
                var id = JObject.Parse(message)["id"];
                if (id == null)
                    return null;
                return new JObject()
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["error"] = new JObject() { ["code"] = -32000, ["message"] = text },
                }.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch
            {
                return null;
            }
        }
    }
}
