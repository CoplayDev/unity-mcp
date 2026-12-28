using System;
using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Clients.Configurators
{
    /// <summary>
    /// Configurator for OpenCode (opencode.ai) - a Go-based terminal AI coding assistant.
    /// OpenCode uses ~/.config/opencode/opencode.json with a custom "mcp" format.
    /// </summary>
    public class OpenCodeConfigurator : McpClientConfiguratorBase
    {
        private const string ServerName = "unityMCP";
        private const string SchemaUrl = "https://opencode.ai/config.json";
        private const string RemoteType = "remote";
        private const string LocalType = "local";

        public OpenCodeConfigurator() : base(new McpClient
        {
            name = "OpenCode",
            windowsConfigPath = BuildConfigPath(),
            macConfigPath = BuildConfigPath(),
            linuxConfigPath = BuildConfigPath()
        })
        { }

        private static string BuildConfigPath()
        {
            string xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            string configBase = !string.IsNullOrEmpty(xdgConfigHome)
                ? xdgConfigHome
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(configBase, "opencode", "opencode.json");
        }

        public override string GetConfigPath() => CurrentOsPath();

        public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
        {
            try
            {
                string path = GetConfigPath();
                if (!File.Exists(path))
                {
                    client.SetStatus(McpStatus.NotConfigured);
                    return client.status;
                }

                string original = File.ReadAllText(path);
                var config = McpConfigurationHelper.ParseJsonConfig(original);
                var unityMcp = config["mcp"]?[ServerName] as JObject;

                if (unityMcp == null || (bool?)unityMcp["enabled"] == false)
                {
                    client.SetStatus(McpStatus.NotConfigured);
                    return client.status;
                }

                bool matches = EntryMatchesCurrentTransport(unityMcp)
                    || (attemptAutoRewrite && (string)unityMcp["type"] == RemoteType
                        && TryRefreshLocalHttpPort(unityMcp, original));
                client.SetStatus(matches ? McpStatus.Configured : McpStatus.IncorrectPath);
            }
            catch (Exception ex)
            {
                client.SetStatus(McpStatus.Error, ex.Message);
            }

            return client.status;
        }

        public override void Configure()
        {
            if (EditorPrefs.GetBool(EditorPrefKeys.LockCursorConfig, false))
                throw new InvalidOperationException("Client configuration is locked.");

            string path = GetConfigPath();
            McpConfigurationHelper.EnsureConfigDirectoryExists(path);
            string original = File.Exists(path) ? File.ReadAllText(path) : null;
            var config = McpConfigurationHelper.ParseJsonConfig(original);
            if (original == null) config["$schema"] = SchemaUrl;
            var servers = ConfigJsonBuilder.EnsureObject(config, "mcp");
            var entry = servers[ServerName] as JObject;
            ValidateEndpointChange(entry);
            var desired = BuildServerEntry();
            if (entry?["url"] != null
                && (string)desired["type"] == RemoteType)
            {
                entry["url"] = desired["url"];
                entry["type"] = RemoteType;
                entry["enabled"] = true;
            }
            else
            {
                servers[ServerName] = desired;
            }

            if (!McpConfigurationHelper.TryWriteJsonConfig(path, original, config))
                throw new IOException("OpenCode configuration changed. Check the latest settings and try again.");
            client.SetStatus(McpStatus.Configured);
        }

        public override string GetManualSnippet()
        {
            var snippet = new JObject
            {
                ["mcp"] = new JObject { [ServerName] = BuildServerEntry() }
            };
            return JsonConvert.SerializeObject(snippet, Formatting.Indented);
        }

        public override IList<string> GetInstallationSteps() => new List<string>
        {
            "Install OpenCode (https://opencode.ai)",
            "Click Configure to add Unity MCP to ~/.config/opencode/opencode.json",
            "Restart OpenCode",
            "The Unity MCP server should be detected automatically"
        };

        private static JObject BuildServerEntry()
        {
            if (HttpEndpointUtility.GetCurrentServerTransport() == ConfiguredTransport.Stdio)
            {
                var (uvxPath, _, packageName) = AssetPathUtility.GetUvxCommandParts();
                if (string.IsNullOrWhiteSpace(uvxPath))
                {
                    throw new InvalidOperationException("uvx not found. Install uv/uvx or set the override in Advanced Settings.");
                }

                var command = new JArray { uvxPath };
                foreach (string value in AssetPathUtility.GetUvxDevFlagsList())
                {
                    command.Add(value);
                }
                foreach (string value in AssetPathUtility.GetBetaServerFromArgsList())
                {
                    command.Add(value);
                }
                command.Add(packageName);
                command.Add("--transport");
                command.Add("stdio");

                return new JObject
                {
                    ["type"] = LocalType,
                    ["command"] = command,
                    ["enabled"] = true
                };
            }

            return new JObject
            {
                ["type"] = RemoteType,
                ["url"] = HttpEndpointUtility.GetMcpRpcUrl(),
                ["enabled"] = true
            };
        }

        private bool EntryMatchesCurrentTransport(JObject entry)
        {
            string entryType = entry["type"]?.ToString();
            ConfiguredTransport expected = HttpEndpointUtility.GetCurrentServerTransport();

            if (expected == ConfiguredTransport.Stdio)
            {
                return string.Equals(entryType, LocalType, StringComparison.OrdinalIgnoreCase)
                    && entry["command"] is JArray;
            }

            return string.Equals(entryType, RemoteType, StringComparison.OrdinalIgnoreCase)
                && UrlsEqual(entry["url"]?.ToString(), HttpEndpointUtility.GetMcpRpcUrl());
        }
    }
}
