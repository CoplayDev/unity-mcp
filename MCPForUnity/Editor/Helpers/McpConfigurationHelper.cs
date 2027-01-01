using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Dependencies;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Shared helper for MCP client configuration management with sophisticated
    /// logic for preserving existing configs and handling different client types
    /// </summary>
    public static class McpConfigurationHelper
    {
        private const string LOCK_CONFIG_KEY = EditorPrefKeys.LockCursorConfig;

        /// <summary>
        /// Writes MCP configuration to the specified path using sophisticated logic
        /// that preserves existing configuration and only writes when necessary
        /// </summary>
        public static string WriteMcpConfiguration(string configPath, McpClient mcpClient = null)
        {
            // 0) Respect explicit lock (hidden pref or UI toggle)
            try
            {
                if (EditorPrefs.GetBool(LOCK_CONFIG_KEY, false))
                    return "Skipped (locked)";
            }
            catch { }

            string original = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
            JObject root;
            try
            {
                root = ParseJsonConfig(original);
            }
            catch (JsonException)
            {
                // The client may be in the middle of saving other servers.
                return "Cannot parse the client configuration. Check the JSON and try again.";
            }

            string uvxPath = MCPServiceLocator.Paths.GetUvxPath();
            if (uvxPath == null) return "uv package manager not found. Please install uv first.";

            ConfigJsonBuilder.ApplyUnityServerToExistingConfig(root, uvxPath, mcpClient);
            EnsureConfigDirectoryExists(configPath);
            return TryWriteJsonConfig(configPath, original, root)
                ? "Configured successfully" : "The configuration changed. Check the latest settings and try again.";
        }

        internal static JObject ParseJsonConfig(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new JObject();
            return JsonConvert.DeserializeObject<JObject>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })
                ?? throw new JsonException("Expected a JSON object.");
        }

        internal static bool TryWriteJsonConfig(string path, string original, JObject root)
        {
            // Resolving uvx and probing its cache can take seconds. Keep intervening user edits.
            string updated = root.ToString(Formatting.Indented);
            if ((File.Exists(path) ? File.ReadAllText(path) : null) != original) return false;
            WriteAtomicFile(path, updated);
            return true;
        }

        /// <summary>
        /// Configures a Codex client with sophisticated TOML handling
        /// </summary>
        public static string ConfigureCodexClient(string configPath, McpClient mcpClient)
            => ConfigureCodexClient(configPath, mcpClient, null);

        internal static string ConfigureCodexClient(string configPath, McpClient mcpClient, WindowRefreshContext context)
        {
            try
            {
                if (EditorPrefs.GetBool(LOCK_CONFIG_KEY, false))
                    return "Skipped (locked)";
            }
            catch { }

            // The TOML writer reads the saved preference. A CI session can force
            // stdio without changing that preference, so do not write in that case.
            if (EditorConfigurationCache.Instance.UseHttpTransport != EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport, true))
                return "The session transport differs from the saved Unity transport preference.";

            string existingToml = string.Empty;
            if (File.Exists(configPath))
            {
                try
                {
                    existingToml = File.ReadAllText(configPath);
                }
                catch (Exception e)
                {
                    return $"Failed to read Codex config '{configPath}': {e.Message}";
                }
            }

            string uvxPath = context == null ? MCPServiceLocator.Paths.GetUvxPath() : context.Paths.UvxPath;
            if (uvxPath == null)
            {
                return "uv package manager not found. Please install uv first.";
            }

            string updatedToml = CodexConfigHelper.UpsertCodexServerBlock(existingToml, uvxPath, context);

            EnsureConfigDirectoryExists(configPath);
            WriteAtomicFile(configPath, updatedToml);

            return "Configured successfully";
        }

        /// <summary>
        /// Gets the appropriate config file path for the given MCP client based on OS
        /// </summary>
        public static string GetClientConfigPath(McpClient mcpClient)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return mcpClient.windowsConfigPath;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return string.IsNullOrEmpty(mcpClient.macConfigPath)
                    ? mcpClient.linuxConfigPath
                    : mcpClient.macConfigPath;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return mcpClient.linuxConfigPath;
            }
            else
            {
                return mcpClient.linuxConfigPath; // fallback
            }
        }

        /// <summary>
        /// Creates the directory for the config file if it doesn't exist
        /// </summary>
        public static void EnsureConfigDirectoryExists(string configPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath));
        }

        // Match the full launch arguments, not just --from, which wrappers may also use.
        internal static bool IsGeneratedStdioArgs(string[] args, string source, bool allowLegacyGit = false)
        {
            if (string.IsNullOrEmpty(source)) return false;
            bool fromPyPi = source == "mcpforunityserver>=0.0.0a0" || source == "mcpforunityserver"
                || System.Text.RegularExpressions.Regex.IsMatch(source, @"\Amcpforunityserver==[0-9]+\.[0-9]+\.[0-9]+(?:b[0-9]+)?\z");
            // The JSON writer used the official repo before switching to PyPI.
            const string legacyGit = @"^git\+https://github\.com/CoplayDev/unity-mcp(@v\d+\.\d+\.\d+(-[\w.-]+)?)?#subdirectory=Server$";
            if (!fromPyPi && !(allowLegacyGit && System.Text.RegularExpressions.Regex.IsMatch(source, legacyGit)))
                return false;

            return MatchesStdioArgs(args, source);
        }

        internal static bool MatchesStdioArgs(string[] args, string source, bool isOverride = false)
        {
            var expected = AssetPathUtility.GetBetaServerFromArgsList(isOverride ? source : null, source)
                .Concat(new[] { "mcp-for-unity", "--transport", "stdio" });
            return args.SequenceEqual(expected) || args.SequenceEqual(new[] { "--offline" }.Concat(expected))
                || args.SequenceEqual(new[] { "--no-cache", "--refresh" }.Concat(expected));
        }

        public static string ExtractUvxUrl(string[] args)
        {
            if (args == null) return null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--from", StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }
            return null;
        }

        public static bool PathsEqual(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            // Callers also pass package specs such as "mcpforunityserver>=0.0.0a0". On Windows,
            // Mono's Path.GetFullPath throws on '>', so identical text has to match first.
            if (string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal)) return true;
            try
            {
                string na = Path.GetFullPath(a.Trim());
                string nb = Path.GetFullPath(b.Trim());
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
                }
                return string.Equals(na, nb, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Creates an empty file that only its owner can open. File.Copy sets the permissions of a new file after
        /// writing the content, so other accounts could read the copy until then.
        /// </summary>
        private static void CreatePrivateFile(string path)
        {
            if (Application.platform == RuntimePlatform.WindowsEditor) return;
            int descriptor = Creat(path, Convert.ToUInt32("600", 8));
            if (descriptor < 0) throw new IOException("Cannot create a private temporary file next to it.");
            Close(descriptor);
        }

        [DllImport("libc", EntryPoint = "creat")]
        private static extern int Creat(string path, uint mode);

        [DllImport("libc", EntryPoint = "close")]
        private static extern int Close(int descriptor);

        public static void WriteAtomicFile(string path, string contents)
        {
            string operationId = Guid.NewGuid().ToString("N");
            string tmp = path + "." + operationId + ".tmp";
            string backup = path + "." + operationId + ".backup";
            bool writeDone = false;
            try
            {
                // A config file can contain an API key, so a new one is for its owner only.
                CreatePrivateFile(tmp);
                if (File.Exists(path))
                {
                    // Fail here if the file is read-only or locked. A copy of a locked file could not be deleted.
                    using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
                    // This file takes the place of the original, so start from a copy that has its permissions.
                    File.Copy(path, tmp, true);
                    // On Windows, a hidden copy could not be overwritten.
                    File.SetAttributes(tmp, FileAttributes.Normal);
                }
                File.WriteAllText(tmp, contents, new UTF8Encoding(false));
                try
                {
                    File.Replace(tmp, path, backup);
                    writeDone = true;
                }
                catch (FileNotFoundException)
                {
                    File.Move(tmp, path);
                    writeDone = true;
                }
                catch (PlatformNotSupportedException)
                {
                    if (File.Exists(path))
                    {
                        try
                        {
                            if (File.Exists(backup)) File.Delete(backup);
                        }
                        catch { }
                        File.Move(path, backup);
                    }
                    File.Move(tmp, path);
                    writeDone = true;
                }
            }
            catch (Exception ex)
            {
                try
                {
                    if (!writeDone && File.Exists(backup))
                    {
                        try { File.Copy(backup, path, true); } catch { }
                    }
                }
                catch { }
                throw new Exception($"Failed to write config file '{path}': {ex.Message}", ex);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                try { if (writeDone && File.Exists(backup)) File.Delete(backup); } catch { }
            }
        }
    }
}
