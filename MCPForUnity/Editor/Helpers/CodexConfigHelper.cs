using System;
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
        private static void AddUvxModeFlags(TomlArray args, WindowRefreshContext context = null)
        {
            if (args == null) return;
            foreach (var flag in context?.DevFlagList ?? AssetPathUtility.GetUvxDevFlagsList())
                args.Add(new TomlString { Value = flag });
        }

        public static string BuildCodexServerBlock(string uvPath)
            => UpsertCodexServerBlock(null, uvPath);

        internal static string BuildCodexServerBlock(string uvPath, WindowRefreshContext context)
            => UpsertCodexServerBlock(null, uvPath, context);

        public static string UpsertCodexServerBlock(string existingToml, string uvPath)
            => UpsertCodexServerBlock(existingToml, uvPath, null);

        internal static string UpsertCodexServerBlock(string existingToml, string uvPath, WindowRefreshContext context)
        {
            // Parse existing TOML or create new root table
            var root = string.IsNullOrWhiteSpace(existingToml) ? new TomlTable()
                : TryParseToml(existingToml) ?? throw new InvalidDataException("Cannot safely update invalid Codex TOML.");

            bool useHttpTransport = context?.UseHttp ?? EditorPrefs.GetBool(MCPForUnity.Editor.Constants.EditorPrefKeys.UseHttpTransport, true);

            // Ensure mcp_servers table exists
            if (!root.TryGetNode("mcp_servers", out var mcpServersNode) || !(mcpServersNode is TomlTable))
            {
                root["mcp_servers"] = new TomlTable();
            }
            var mcpServers = root["mcp_servers"] as TomlTable;

            // Create or update unityMCP table
            mcpServers["unityMCP"] = CreateUnityMcpTable(uvPath, context, useHttpTransport);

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
            return TryGetTable(root, "mcp_servers", out var servers) && TryGetTable(servers, "unityMCP", out var unity)
                && TryReadTransport(unity, null, out command, out args, out url);
        }

        // A partial table can inherit its transport from the other scope.
        internal static TomlTable ReadRegistration(string path)
        {
            if (!File.Exists(path)) return null;
            string toml = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(toml)) return null;
            var root = TryParseToml(toml) ?? throw new InvalidDataException($"Invalid Codex TOML in {path}.");
            if (!root.TryGetNode("mcp_servers", out var servers))
                return null;
            if (servers is not TomlTable table)
                throw new InvalidDataException($"Invalid mcp_servers table in {path}.");
            if (!table.TryGetNode("unityMCP", out var registration)) return null;
            if (registration is not TomlTable unity)
                throw new InvalidDataException($"Invalid unityMCP table in {path}.");
            return unity;
        }

        internal static bool IsGeneratedStdio(TomlTable unity, string[] args, string source, WindowRefreshContext context = null)
        {
            // Only refresh the form we generate. Replacing a custom block can lose
            // environment variables, launch flags or user-specified timeouts.
            string command = GetTomlString(unity, "command");
            string file = Path.GetFileName(command);
            if ((file != "uvx" && file != "uvx.exe") ||
                (command != file && command != (context == null ? MCPServiceLocator.Paths.GetUvxPath() : context.Paths.UvxPath)))
                return false;
            if (!unity.TryGetNode("startup_timeout_sec", out var timeout) || timeout is not TomlInteger seconds || seconds.Value != 60
                || unity.Keys.Any(key => key != "command" && key != "args" && key != "startup_timeout_sec" && key != "env"))
                return false;
            if (unity.TryGetNode("env", out var env) &&
                (env is not TomlTable vars || !vars.Keys.SequenceEqual(new[] { "SystemRoot" })
                 || !MCPServiceLocator.Platform.IsWindows()
                 || GetTomlString(vars, "SystemRoot") != MCPServiceLocator.Platform.GetSystemRoot()))
                return false;

            return McpConfigurationHelper.IsGeneratedStdioArgs(args, source);
        }

        internal static bool TryReadTransport(TomlTable project, TomlTable user,
            out string command, out string[] args, out string url)
        {
            // Codex resolves individual fields, with project values taking precedence.
            TomlNode Field(string key)
            {
                if (project != null && project.TryGetNode(key, out var node)) return node;
                return user != null && user.TryGetNode(key, out node) ? node : null;
            }

            var urlNode = Field("url");
            var commandNode = Field("command");
            var argsNode = Field("args");
            url = urlNode?.AsString?.Value;
            command = commandNode?.AsString?.Value;
            args = null;
            if (urlNode != null)
                return !string.IsNullOrWhiteSpace(url) && commandNode == null && argsNode == null &&
                    Field("env") == null && Field("env_vars") == null && Field("cwd") == null;
            if (string.IsNullOrWhiteSpace(command) || Field("http_headers") != null ||
                Field("env_http_headers") != null || Field("bearer_token_env_var") != null)
                return false;
            if (argsNode == null) return true;
            if (argsNode is not TomlArray array || array.Children.Any(arg => arg is not TomlString))
                return false;
            args = array.Children.Select(arg => arg.AsString.Value).ToArray();
            return true;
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

        internal static void ValidateHttpUrl(string httpUrl, WindowRefreshContext context)
        {
            if (!Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrEmpty(uri.Host))
                throw new InvalidOperationException("Set a valid HTTP or HTTPS server URL before configuring Codex.");

            if ((context?.Remote ?? HttpEndpointUtility.IsRemoteScope()) &&
                !HttpEndpointUtility.IsRemoteUrlAllowed(uri,
                    context?.AllowInsecureRemoteHttp ?? HttpEndpointUtility.AllowInsecureRemoteHttp(), out var error))
                throw new InvalidOperationException(error);
        }

        /// <summary>
        /// Creates a TomlTable for the unityMCP server configuration
        /// </summary>
        /// <param name="uvPath">Path to uv executable (used as fallback if uvx is not available)</param>
        private static TomlTable CreateUnityMcpTable(string uvPath, WindowRefreshContext context, bool useHttpTransport)
        {
            var unityMCP = new TomlTable();

            if (useHttpTransport)
            {
                // Validate before serializing either a manual snippet or a replacement registration.
                string httpUrl = context == null ? HttpEndpointUtility.GetMcpRpcUrl() : context.RpcUrl;
                ValidateHttpUrl(httpUrl, context);
                unityMCP["url"] = new TomlString { Value = httpUrl };
            }
            else
            {
                // Stdio mode: Use command and args
                var (uvxPath, _, packageName) = context == null ? AssetPathUtility.GetUvxCommandParts()
                    : (uvPath, context.PackageSource, "mcp-for-unity");

                unityMCP["command"] = new TomlString { Value = uvxPath };

                var argsArray = new TomlArray();
                AddUvxModeFlags(argsArray, context);
                // Use centralized helper for beta server / prerelease args
                foreach (var arg in context?.FromArgs ?? AssetPathUtility.GetBetaServerFromArgsList())
                {
                    argsArray.Add(new TomlString { Value = arg });
                }
                argsArray.Add(new TomlString { Value = packageName });
                argsArray.Add(new TomlString { Value = "--transport" });
                argsArray.Add(new TomlString { Value = "stdio" });
                unityMCP["args"] = argsArray;

                // Add Windows-specific environment configuration for stdio mode
                if (context?.IsWindows ?? MCPServiceLocator.Platform.IsWindows())
                {
                    var envTable = new TomlTable { IsInline = true };
                    envTable["SystemRoot"] = new TomlString { Value = context != null ? context.SystemRoot : MCPServiceLocator.Platform.GetSystemRoot() };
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

        private static string GetTomlString(TomlTable table, string key) =>
            table.TryGetNode(key, out var node) ? node.AsString?.Value : null;
    }
}
