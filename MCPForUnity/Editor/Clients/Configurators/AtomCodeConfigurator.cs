using System;
using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Models;

namespace MCPForUnity.Editor.Clients.Configurators
{
    /// <summary>
    /// AtomCode CLI MCP client configurator.
    /// AtomCode uses a JSON-based configuration file with mcpServers section.
    /// Config path: $ATOMCODE_HOME/mcp.json when set, otherwise ~/.atomcode/mcp.json
    ///
    /// AtomCode supports both stdio (uvx) and HTTP transport modes.
    /// </summary>
    public class AtomCodeConfigurator : JsonFileMcpConfigurator
    {
        public AtomCodeConfigurator() : base(new McpClient
        {
            name = "AtomCode",
            windowsConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".atomcode", "mcp.json"),
            macConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".atomcode", "mcp.json"),
            linuxConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".atomcode", "mcp.json"),
            SupportsHttpTransport = true,
        })
        { }

        public override string GetConfigPath()
        {
            string home = Environment.GetEnvironmentVariable("ATOMCODE_HOME");
            return string.IsNullOrEmpty(home) ? base.GetConfigPath() : Path.Combine(home, "mcp.json");
        }

        public override IList<string> GetInstallationSteps() => new List<string>
        {
            "Ensure AtomCode is installed (see https://github.com/atomgit-atomcode/atomcode)",
            "Click 'Auto Configure' to automatically add UnityMCP to ~/.atomcode/mcp.json (or $ATOMCODE_HOME/mcp.json)",
            "OR click 'Manual Setup' to copy the configuration JSON (use this if your mcp.json has // comments: Auto Configure removes them)",
            "Open the mcp.json path above and paste the configuration",
            "Save and restart AtomCode, or run /mcp reload in an open session",
            "Use /mcp in AtomCode to verify Unity MCP is connected",
            "Note: For full functionality, open Unity Editor and start HTTP server"
        };
    }
}
