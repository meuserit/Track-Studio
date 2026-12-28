using OpenTK;
using OpenTK.Graphics;

namespace TrackStudio.Mcp
{
    /// <summary>
    /// The application window, with the tool calls of the MCP server run at the start of each frame.
    /// </summary>
    public class McpFramework : UIFramework.Framework
    {
        public McpFramework(UIFramework.MainWindow window, GraphicsMode mode, string assemblyVersion)
            : base(window, mode, assemblyVersion)
        {
            Instance = this;
        }

        public static McpFramework Instance { get; private set; }

        protected override void OnRenderFrame(FrameEventArgs e)
        {
            McpDispatcher.Pump();
            base.OnRenderFrame(e);
        }
    }
}
