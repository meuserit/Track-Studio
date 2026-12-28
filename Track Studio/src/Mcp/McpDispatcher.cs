using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using MapStudio.UI;
using Newtonsoft.Json.Linq;

namespace TrackStudio.Mcp
{
    /// <summary>
    /// One tool call, run on the UI thread.
    /// </summary>
    public class McpJob
    {
        public Func<object> Work;
        /// <summary>Answers to the native dialogs the call opens, in order.</summary>
        public Queue<string> Answers = new Queue<string>();
        /// <summary>The native dialogs the call opened, and how each was answered.</summary>
        public JArray Dialogs = new JArray();

        public object Result;
        public Exception Error;

        internal bool Started;
        internal int Frames;
        internal readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
    }

    /// <summary>
    /// Runs tool calls of the MCP server on the UI thread, one at a time, between two frames.
    /// The editor state and the OpenGL context belong to that thread.
    /// </summary>
    public static class McpDispatcher
    {
        //Frames a call may wait for the actions it deferred (UIManager.ActionExecBeforeUIDraw) and for loading to end.
        const int MAX_SETTLE_FRAMES = 1800;

        static readonly ConcurrentQueue<McpJob> Queue = new ConcurrentQueue<McpJob>();
        static McpJob Current;
        static int UIThreadId = -1;

        /// <summary>
        /// The call that is running now. Only set on the UI thread.
        /// </summary>
        public static McpJob ActiveJob => Current;

        public static void Init()
        {
            UIThreadId = Thread.CurrentThread.ManagedThreadId;
            TinyFileDialog.Interceptor = OnNativeDialog;
        }

        /// <summary>
        /// Runs the work on the UI thread and waits for it, and for what it deferred, to finish.
        /// </summary>
        public static McpJob Run(Func<object> work, IEnumerable<string> answers, int timeoutMs)
        {
            var job = new McpJob() { Work = work };
            if (answers != null)
            {
                foreach (var answer in answers)
                    job.Answers.Enqueue(answer);
            }
            Queue.Enqueue(job);

            if (!job.Done.Wait(timeoutMs))
            {
                job.Error = new TimeoutException(
                    "Track Studio did not answer in time. Its window may be blocked by a dialog that was opened by hand, or still be loading.");
            }
            return job;
        }

        /// <summary>
        /// Called by the window once per frame, before the frame is drawn.
        /// </summary>
        public static void Pump()
        {
            if (Current == null && !Queue.TryDequeue(out Current))
                return;

            //Draw frames also while the window has no focus, so deferred actions and dialogs move on.
            UIFramework.MainWindow.ForceFocus = true;

            var job = Current;
            if (!job.Started)
            {
                job.Started = true;
                try
                {
                    job.Result = job.Work();
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    job.Error = ex.InnerException;
                }
                catch (Exception ex)
                {
                    job.Error = ex;
                }
                //A call that failed while loading must not leave the editor waiting for it.
                if (job.Error != null && ProcessLoading.Instance != null)
                    ProcessLoading.Instance.IsLoading = false;
                return;
            }

            job.Frames++;

            bool busy = UIManager.ActionExecBeforeUIDraw != null
                || (ProcessLoading.Instance != null && ProcessLoading.Instance.IsLoading);

            //A failed call has nothing to wait for. Otherwise let two frames pass at least, so the result is on screen.
            if (job.Error == null && (job.Frames < 2 || (busy && job.Frames < MAX_SETTLE_FRAMES)))
                return;

            Current = null;
            job.Done.Set();
        }

        /// <summary>
        /// Answers a native dialog (file, folder, message box) while a tool call runs, so the UI thread never blocks on one.
        /// </summary>
        static NativeDialogResult OnNativeDialog(NativeDialogRequest request)
        {
            var job = Current;
            if (job == null || Thread.CurrentThread.ManagedThreadId != UIThreadId)
                return null; //Opened by hand. Show it as usual.

            var result = new NativeDialogResult();
            var entry = new JObject() { ["kind"] = request.Kind, ["message"] = request.Message };

            switch (request.Kind)
            {
                case "info":
                case "error":
                    result.Button = 1;
                    entry["answer"] = "ok";
                    break;
                case "yesno":
                    bool yes = false;
                    if (job.Answers.Count > 0)
                    {
                        string answer = job.Answers.Dequeue().Trim().ToLowerInvariant();
                        yes = answer == "yes" || answer == "true" || answer == "1" || answer == "ok" || answer == "y";
                    }
                    else
                        entry["unanswered"] = true;
                    result.Button = yes ? 1 : 0;
                    entry["answer"] = yes ? "yes" : "no";
                    break;
                default: //open, save, folder
                    if (!string.IsNullOrEmpty(request.FileName))
                        entry["file_name"] = request.FileName;
                    if (request.Filters.Count > 0)
                        entry["filters"] = new JArray(request.Filters);
                    if (job.Answers.Count > 0)
                    {
                        result.Path = job.Answers.Dequeue();
                        entry["answer"] = result.Path;
                    }
                    else
                    {
                        result.Path = null;
                        entry["answer"] = null;
                        entry["unanswered"] = true;
                    }
                    break;
            }
            job.Dialogs.Add(entry);
            return result;
        }
    }
}
