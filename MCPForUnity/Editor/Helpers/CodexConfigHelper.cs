using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using MCPForUnity.External.Tommy;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Codex CLI specific configuration helpers. Handles TOML snippet
    /// generation and lightweight parsing so Codex can join the auto-setup
    /// flow alongside JSON-based clients.
    /// </summary>
    public static class CodexConfigHelper
    {
        private static void AddUvxModeFlags(TomlArray args)
        {
            if (args == null) return;
            foreach (var flag in AssetPathUtility.GetUvxDevFlagsList())
                args.Add(new TomlString { Value = flag });
        }

        public static string BuildCodexServerBlock(string uvPath)
        {
            var table = new TomlTable();
            var mcpServers = new TomlTable();
            var unityMCP = new TomlTable();

            // Check transport preference
            bool useHttpTransport = EditorPrefs.GetBool(MCPForUnity.Editor.Constants.EditorPrefKeys.UseHttpTransport, true);

            if (useHttpTransport)
            {
                // HTTP mode: Use url field
                string httpUrl = HttpEndpointUtility.GetMcpRpcUrl();
                unityMCP["url"] = new TomlString { Value = httpUrl };

                // Enable Codex's Rust MCP client for HTTP/SSE transport
                EnsureRmcpClientFeature(table);
            }
            else
            {
                // Stdio mode: Use command and args
                var (uvxPath, _, packageName) = AssetPathUtility.GetUvxCommandParts();

                unityMCP["command"] = uvxPath;

                var args = new TomlArray();
                AddUvxModeFlags(args);
                // Use centralized helper for beta server / prerelease args
                foreach (var arg in AssetPathUtility.GetBetaServerFromArgsList())
                {
                    args.Add(new TomlString { Value = arg });
                }
                args.Add(new TomlString { Value = packageName });
                args.Add(new TomlString { Value = "--transport" });
                args.Add(new TomlString { Value = "stdio" });

                unityMCP["args"] = args;

                // Add Windows-specific environment configuration for stdio mode
                var platformService = MCPServiceLocator.Platform;
                if (platformService.IsWindows())
                {
                    var envTable = new TomlTable { IsInline = true };
                    envTable["SystemRoot"] = new TomlString { Value = platformService.GetSystemRoot() };
                    unityMCP["env"] = envTable;
                }

                // Allow extra time for uvx to download packages on first run
                unityMCP["startup_timeout_sec"] = new TomlInteger { Value = 60 };
            }

            mcpServers["unityMCP"] = unityMCP;
            table["mcp_servers"] = mcpServers;

            using var writer = new StringWriter();
            table.WriteTo(writer);
            return writer.ToString();
        }

        public static string UpsertCodexServerBlock(string existingToml, string uvPath)
        {
            // Parse existing TOML or create new root table
            var root = string.IsNullOrWhiteSpace(existingToml) ? new TomlTable()
                : TryParseToml(existingToml) ?? throw new InvalidDataException("Cannot safely update invalid Codex TOML.");

            bool useHttpTransport = EditorPrefs.GetBool(MCPForUnity.Editor.Constants.EditorPrefKeys.UseHttpTransport, true);

            // Ensure mcp_servers table exists
            if (!root.TryGetNode("mcp_servers", out var mcpServersNode) || !(mcpServersNode is TomlTable))
            {
                root["mcp_servers"] = new TomlTable();
            }
            var mcpServers = root["mcp_servers"] as TomlTable;

            // Create or update unityMCP table
            mcpServers["unityMCP"] = CreateUnityMcpTable(uvPath);

            if (useHttpTransport)
            {
                EnsureRmcpClientFeature(root);
            }

            // Serialize back to TOML
            using var writer = new StringWriter();
            root.WriteTo(writer);
            return writer.ToString();
        }

        public static bool TryParseCodexServer(string toml, out string command, out string[] args)
        {
            return TryParseCodexServer(toml, out command, out args, out _);
        }

        public static bool TryParseCodexServer(string toml, out string command, out string[] args, out string url)
        {
            command = null;
            args = null;
            url = null;

            var root = TryParseToml(toml);
            return root != null && TryGetRegistration(root, out var unity)
                && ReadTransport(unity, out command, out args, out url);
        }

        // Missing registrations allow fallback to another scope. Invalid ones must
        // stop configuration, otherwise Codex can merge a URL with a stdio command.
        internal static (string[] Args, string Url, TomlTable Server)? ReadRegistration(string path)
        {
            if (!File.Exists(path)) return null;
            string toml = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(toml)) return null;
            var root = TryParseToml(toml) ?? throw new InvalidDataException($"Invalid Codex TOML in {path}.");
            if (!root.TryGetNode("mcp_servers", out var servers) && !root.TryGetNode("mcpServers", out servers))
                return null;
            if (servers is not TomlTable table)
                throw new InvalidDataException($"Invalid mcp_servers table in {path}.");
            if (!table.TryGetNode("unityMCP", out var registration)) return null;
            if (registration is not TomlTable unity)
                throw new InvalidDataException($"Invalid unityMCP table in {path}.");
            if (!ReadTransport(unity, out _, out var args, out var url))
                throw new InvalidDataException($"Check the unityMCP transport in {path} before configuring Codex.");
            return (args, url, unity);
        }

        internal static bool IsGeneratedStdio(TomlTable unity, string[] args, string source)
        {
            // Only refresh the form we generate. Replacing a custom block can lose
            // environment variables, launch flags or user-specified timeouts.
            string command = GetTomlString(unity, "command");
            string file = Path.GetFileName(command);
            if ((file != "uvx" && file != "uvx.exe") ||
                (command != file && command != MCPServiceLocator.Paths.GetUvxPath()))
                return false;
            if (!unity.TryGetNode("startup_timeout_sec", out var timeout) || timeout is not TomlInteger seconds || seconds.Value != 60
                || unity.Keys.Any(key => key != "command" && key != "args" && key != "startup_timeout_sec" && key != "env"))
                return false;
            if (unity.TryGetNode("env", out var env) &&
                (env is not TomlTable vars || !vars.Keys.SequenceEqual(new[] { "SystemRoot" })
                 || !MCPServiceLocator.Platform.IsWindows()
                 || GetTomlString(vars, "SystemRoot") != MCPServiceLocator.Platform.GetSystemRoot()))
                return false;

            if (source == null || !(source.StartsWith("mcpforunityserver==", StringComparison.Ordinal)
                || source == "mcpforunityserver>=0.0.0a0" || source == "mcpforunityserver"))
                return false;
            var expected = AssetPathUtility.GetBetaServerFromArgsList(null, source)
                .Concat(new[] { "mcp-for-unity", "--transport", "stdio" });
            return args.SequenceEqual(expected) || args.SequenceEqual(new[] { "--offline" }.Concat(expected))
                || args.SequenceEqual(new[] { "--no-cache", "--refresh" }.Concat(expected));
        }

        private static bool TryGetRegistration(TomlTable root, out TomlTable unity)
        {
            unity = null;
            return (TryGetTable(root, "mcp_servers", out var servers) || TryGetTable(root, "mcpServers", out servers))
                && TryGetTable(servers, "unityMCP", out unity);
        }

        private static bool ReadTransport(TomlTable unity, out string command, out string[] args, out string url)
        {
            url = GetTomlString(unity, "url");
            command = GetTomlString(unity, "command");
            args = GetTomlStringArray(unity, "args");
            if (!string.IsNullOrWhiteSpace(url))
                return !unity.TryGetNode("command", out _) && !unity.TryGetNode("args", out _);
            return !unity.TryGetNode("url", out _) && !string.IsNullOrWhiteSpace(command)
                && (!unity.TryGetNode("args", out var node) || node is TomlArray);
        }

        /// <summary>
        /// Safely parses TOML string, returning null on failure
        /// </summary>
        private static TomlTable TryParseToml(string toml)
        {
            if (string.IsNullOrWhiteSpace(toml)) return null;

            try
            {
                using var reader = new StringReader(toml);
                return TOML.Parse(reader);
            }
            catch (TomlParseException)
            {
                return null;
            }
            catch (TomlSyntaxException)
            {
                return null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// Creates a TomlTable for the unityMCP server configuration
        /// </summary>
        /// <param name="uvPath">Path to uv executable (used as fallback if uvx is not available)</param>
        private static TomlTable CreateUnityMcpTable(string uvPath)
        {
            var unityMCP = new TomlTable();

            // Check transport preference
            bool useHttpTransport = EditorPrefs.GetBool(MCPForUnity.Editor.Constants.EditorPrefKeys.UseHttpTransport, true);

            if (useHttpTransport)
            {
                // HTTP mode: Use url field
                string httpUrl = HttpEndpointUtility.GetMcpRpcUrl();
                unityMCP["url"] = new TomlString { Value = httpUrl };
            }
            else
            {
                // Stdio mode: Use command and args
                var (uvxPath, _, packageName) = AssetPathUtility.GetUvxCommandParts();

                unityMCP["command"] = new TomlString { Value = uvxPath };

                var argsArray = new TomlArray();
                AddUvxModeFlags(argsArray);
                // Use centralized helper for beta server / prerelease args
                foreach (var arg in AssetPathUtility.GetBetaServerFromArgsList())
                {
                    argsArray.Add(new TomlString { Value = arg });
                }
                argsArray.Add(new TomlString { Value = packageName });
                argsArray.Add(new TomlString { Value = "--transport" });
                argsArray.Add(new TomlString { Value = "stdio" });
                unityMCP["args"] = argsArray;

                // Add Windows-specific environment configuration for stdio mode
                var platformService = MCPServiceLocator.Platform;
                if (platformService.IsWindows())
                {
                    var envTable = new TomlTable { IsInline = true };
                    envTable["SystemRoot"] = new TomlString { Value = platformService.GetSystemRoot() };
                    unityMCP["env"] = envTable;
                }

                // Allow extra time for uvx to download packages on first run
                unityMCP["startup_timeout_sec"] = new TomlInteger { Value = 60 };
            }

            return unityMCP;
        }

        /// <summary>
        /// Ensures the features table contains the rmcp_client flag for HTTP/SSE transport.
        /// </summary>
        private static void EnsureRmcpClientFeature(TomlTable root)
        {
            if (root == null) return;

            if (!root.TryGetNode("features", out var featuresNode) || featuresNode is not TomlTable features)
            {
                features = new TomlTable();
                root["features"] = features;
            }

            features["rmcp_client"] = new TomlBoolean { Value = true };
        }

        private static bool TryGetTable(TomlTable parent, string key, out TomlTable table)
        {
            table = null;
            if (parent == null) return false;

            if (parent.TryGetNode(key, out var node))
            {
                if (node is TomlTable tbl)
                {
                    table = tbl;
                    return true;
                }

                if (node is TomlArray array)
                {
                    var firstTable = array.Children.OfType<TomlTable>().FirstOrDefault();
                    if (firstTable != null)
                    {
                        table = firstTable;
                        return true;
                    }
                }
            }

            return false;
        }

        private static string GetTomlString(TomlTable table, string key)
        {
            if (table != null && table.TryGetNode(key, out var node))
            {
                if (node is TomlString str) return str.Value;
                if (node.HasValue) return node.ToString();
            }
            return null;
        }

        private static string[] GetTomlStringArray(TomlTable table, string key)
        {
            if (table == null) return null;
            if (!table.TryGetNode(key, out var node)) return null;

            if (node is TomlArray array)
            {
                List<string> values = new List<string>();
                foreach (TomlNode element in array.Children)
                {
                    if (element is TomlString str)
                    {
                        values.Add(str.Value);
                    }
                    else if (element.HasValue)
                    {
                        values.Add(element.ToString());
                    }
                }

                return values.Count > 0 ? values.ToArray() : Array.Empty<string>();
            }

            if (node is TomlString single)
            {
                return new[] { single.Value };
            }

            return null;
        }
    }
}
