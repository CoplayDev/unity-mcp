using System;
using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Models;

namespace MCPForUnity.Editor.Clients.Configurators
{
    /// <summary>
    /// MiniMax Code (mcode) CLI MCP client configurator.
    /// MiniMax Code uses a JSON-based configuration file with mcpServers section.
    /// Config path: $MINIMAX_DATA_DIR/mcp.json when set, otherwise ~/.minimax/mcp.json
    ///
    /// MiniMax Code supports both stdio (uvx) and HTTP transport modes.
    /// Default: stdio mode (works without Unity Editor for basic operations)
    /// HTTP mode: requires Unity Editor running with MCP HTTP server started
    /// </summary>
    public class MiniMaxCodeConfigurator : JsonFileMcpConfigurator
    {
        public MiniMaxCodeConfigurator() : base(new McpClient
        {
            name = "MiniMax Code",
            windowsConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minimax", "mcp.json"),
            macConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minimax", "mcp.json"),
            linuxConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minimax", "mcp.json"),
            SupportsHttpTransport = true,
        })
        { }

        public override string GetConfigPath()
        {
            string dataDir = Environment.GetEnvironmentVariable("MINIMAX_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                return Path.Combine(dataDir.Trim(), "mcp.json");
            }

            return base.GetConfigPath();
        }

        public override IList<string> GetInstallationSteps() => new List<string>
        {
            "Ensure MiniMax Code CLI is installed (npm install -g @minimax-ai/code or see https://github.com/MiniMax-AI/minimax-code)",
            "Click 'Auto Configure' to automatically add UnityMCP to ~/.minimax/mcp.json (or $MINIMAX_DATA_DIR/mcp.json)",
            "OR click 'Manual Setup' to copy the configuration JSON",
            "Open the mcp.json path above and paste the configuration",
            "Save and restart MiniMax Code CLI",
            "Use /mcp in the MiniMax Code TUI (or `mcode mcp`) to verify Unity MCP is connected",
            "Note: For full functionality, open Unity Editor and start HTTP server"
        };
    }
}
