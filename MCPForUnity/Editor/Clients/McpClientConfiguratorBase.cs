using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Clients
{
    /// <summary>Shared base class for MCP configurators.</summary>
    public abstract class McpClientConfiguratorBase : IMcpClientConfigurator
    {
        protected McpClient client;
        internal WindowRefreshContext RefreshContext { get; private set; }

        /// <summary>
        /// False for another package's configurator. The methods it overrides may use main-thread APIs, so the
        /// window calls them on the main thread.
        /// </summary>
        private bool IsBuiltIn => GetType().Assembly == typeof(McpClientConfiguratorBase).Assembly;
        internal virtual bool RefreshesOnWorker => IsBuiltIn;
        internal virtual void CheckStatusForWindow() => CheckStatus(attemptAutoRewrite: false);

        internal Func<ClientRefreshResult> CaptureRefresh(WindowRefreshContext context)
        {
            // CheckStatus implementations use their own model. No background result can
            // modify the live client before the section checks its request generation.
            var copy = (McpClientConfiguratorBase)MemberwiseClone();
            copy.client = client.CopyForStatusRefresh();
            copy.RefreshContext = context;
            return () =>
            {
                context.Resolve();
                copy.CheckStatusForWindow();
                var result = new ClientRefreshResult
                {
                    Status = copy.client.status, Message = copy.client.configStatus,
                    Transport = copy.client.configuredTransport, Context = context
                };
                if (IsBuiltIn) copy.DescribeTo(result);
                return result;
            };
        }

        private void DescribeTo(ClientRefreshResult result)
        {
            try { result.Snippet = GetManualSnippet(); }
            catch { result.Snippet = "# Configuration not available - check paths in Advanced Settings"; }
            result.ConfigPath = GetConfigPath();
            result.Steps = GetInstallationSteps();
        }

        /// <summary>
        /// Main thread only. The worker never writes, so a stale entry it found is refreshed here. The worker's
        /// paths and flags are reused because resolving them again would start uvx on this thread.
        /// </summary>
        internal void ApplyRefresh(ClientRefreshResult result, bool fresh, bool attemptAutoRewrite = true)
        {
            client.status = result.Status;
            client.configStatus = result.Message;
            client.configuredTransport = result.Transport;
            if (this is CodexMcpConfigurator codex && result.ConfigPath != null)
                codex.ApplyWindowPath(result.ConfigPath);
            if (!fresh) return;

            RefreshContext = result.Context;
            try
            {
                if (!IsBuiltIn) DescribeTo(result);
                // Claude Code is re-registered through its CLI, which only an explicit action may start.
                if (!attemptAutoRewrite || this is ClaudeCliMcpConfigurator
                    || result.Status is not (McpStatus.VersionMismatch or McpStatus.IncorrectPath))
                    return;
                CheckStatus(attemptAutoRewrite: true);
                result.ConfigPath = GetConfigPath();
            }
            finally { RefreshContext = null; }
            // The section caches this result, so it must describe the file as it is now.
            result.Status = client.status;
            result.Message = client.configStatus;
            result.Transport = client.configuredTransport;
        }

        internal sealed class ClientRefreshResult
        {
            internal McpStatus Status;
            internal string Message, ConfigPath, Snippet;
            internal ConfiguredTransport Transport;
            internal IList<string> Steps;
            internal WindowRefreshContext Context;
        }

        protected bool UseHttpTransport => RefreshContext?.UseHttp ?? EditorConfigurationCache.Instance.UseHttpTransport;
        protected bool RemoteScope => RefreshContext?.Remote ?? HttpEndpointUtility.IsRemoteScope();
        protected string RpcUrl => RefreshContext?.RpcUrl ?? HttpEndpointUtility.GetMcpRpcUrl();
        protected string LocalRpcUrl => RefreshContext?.LocalRpcUrl ?? HttpEndpointUtility.GetLocalMcpRpcUrl();
        protected string RemoteRpcUrl => RefreshContext?.RemoteRpcUrl ?? HttpEndpointUtility.GetRemoteMcpRpcUrl();
        protected ConfiguredTransport CurrentTransport => RefreshContext?.Transport ?? HttpEndpointUtility.GetCurrentServerTransport();
        protected string ApiKey => RefreshContext?.ApiKey ?? HttpEndpointUtility.GetRemoteApiKey();
        protected string UvxDevFlags => RefreshContext?.DevFlags ?? AssetPathUtility.GetUvxDevFlags();
        protected IReadOnlyList<string> UvxDevFlagList => RefreshContext?.DevFlagList ?? AssetPathUtility.GetUvxDevFlagsList();
        protected IList<string> UvxFromArgs => RefreshContext?.FromArgs ?? AssetPathUtility.GetBetaServerFromArgsList();
        protected string QuotedUvxFromArgs => RefreshContext?.QuotedFromArgs ?? AssetPathUtility.GetBetaServerFromArgs(true);
        protected (string uvxPath, string fromUrl, string packageName) UvxCommandParts => RefreshContext == null
            ? AssetPathUtility.GetUvxCommandParts() : (RefreshContext.Paths.UvxPath, RefreshContext.PackageSource, "mcp-for-unity");

        protected McpClientConfiguratorBase(McpClient client)
        {
            this.client = client;
        }

        internal McpClient Client => client;

        public string Id => client.name.Replace(" ", "").ToLowerInvariant();
        public virtual string DisplayName => client.name;
        public McpStatus Status => client.status;
        public ConfiguredTransport ConfiguredTransport => client.configuredTransport;
        public virtual bool SupportsAutoConfigure => true;
        // Default to a filesystem check on the configured path. Concrete configurators
        // whose presence isn't path-based (CLI binaries, etc.) override this. This makes
        // any future configurator that forgets to override fail-closed rather than be
        // treated as "detected" by ConfigureAllDetectedClients.
        public virtual bool IsInstalled => ParentDirectoryExists(GetConfigPath());
        private static readonly ConfiguredTransport[] DefaultTransports =
            { ConfiguredTransport.Stdio, ConfiguredTransport.Http };
        public virtual IReadOnlyList<ConfiguredTransport> SupportedTransports => DefaultTransports;
        public virtual bool SupportsSkills => false;
        public virtual string GetConfigureActionLabel() => "Configure";
        public virtual string GetSkillInstallPath() => null;

        public abstract string GetConfigPath();
        public abstract McpStatus CheckStatus(bool attemptAutoRewrite = true);
        public abstract void Configure();

        /// <summary>Default Unregister is a no-op. Override in JsonFileMcpConfigurator /
        /// ClaudeCliMcpConfigurator etc. where removal has a concrete implementation.</summary>
        public virtual void Unregister() { }

        public abstract string GetManualSnippet();
        public abstract IList<string> GetInstallationSteps();

        // Check the entry being written: it may have changed transport since the worker read it.
        internal bool CanRepairStdio(string command)
        {
            var paths = RefreshContext?.Paths;
            if (paths == null) return true;
            if (paths.HasFallback) return false;
            // A client can resolve its existing bare command even when Unity cannot.
            if (!paths.HasOverride && command == "uvx" && paths.UvxPath == command) return true;
            return paths.UvxValid && (!Path.IsPathRooted(paths.UvxPath) || File.Exists(paths.UvxPath));
        }

        protected string GetUvxPathOrError()
        {
            string uvx = RefreshContext == null ? MCPServiceLocator.Paths.GetUvxPath() : RefreshContext.Paths.UvxPath;
            if (string.IsNullOrEmpty(uvx))
            {
                throw new InvalidOperationException("uvx not found. Install uv/uvx or set the override in Advanced Settings.");
            }
            return uvx;
        }

        protected string CurrentOsPath()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return client.windowsConfigPath;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return client.macConfigPath;
            return client.linuxConfigPath;
        }

        protected static bool ParentDirectoryExists(string configPath)
        {
            try
            {
                if (string.IsNullOrEmpty(configPath)) return false;
                string parent = Path.GetDirectoryName(configPath);
                return !string.IsNullOrEmpty(parent) && Directory.Exists(parent);
            }
            catch { return false; }
        }

        internal static bool HasHttpCredentials(JObject entry, Uri url) =>
            !string.IsNullOrEmpty(url?.UserInfo) || entry["headers"] != null || entry["oauth"] != null || entry["auth"] != null;

        protected void ValidateEndpointChange(JObject entry)
        {
            var transport = CurrentTransport;
            if (transport == ConfiguredTransport.HttpRemote && !HttpEndpointUtility.IsCurrentRemoteUrlAllowed(out var error))
                throw new InvalidOperationException(error);

            // Switching to stdio must not discard credentials or carry them to a later HTTP endpoint.
            if (entry == null) return;
            // Both batch setup and individual Configure can replace an existing launcher.
            if (entry["command"] is JToken command)
            {
                var argv = command as JArray;
                string executable = (string)(argv == null ? command : argv.First);
                string[] args = argv != null ? argv.Skip(1).Values<string>().ToArray() : entry["args"]?.ToObject<string[]>();
                string source = McpConfigurationHelper.ExtractUvxUrl(args);
                bool selectedOverride = !string.IsNullOrEmpty(source)
                    && source == EditorPrefs.GetString(EditorPrefKeys.GitUrlOverride, "")
                    && McpConfigurationHelper.MatchesStdioArgs(args, source, isOverride: true);
                bool knownLauncher = Path.GetFileName(executable?.Replace('\\', '/')) is "uvx" or "uvx.exe" or "uv" or "uv.exe"
                    || (!string.IsNullOrEmpty(executable) && executable == EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, ""));
                if (!knownLauncher
                    || entry["env"] != null || entry["environment"] != null || entry["cwd"] != null
                    || (!selectedOverride && !McpConfigurationHelper.IsGeneratedStdioArgs(args, source, allowLegacyGit: true)))
                    throw new InvalidOperationException("Update the custom stdio launcher in the client configuration file.");
            }

            Uri.TryCreate((string)entry["url"], UriKind.Absolute, out var previous);
            if (!HasHttpCredentials(entry, previous)) return;
            if (transport == ConfiguredTransport.Stdio || previous == null
                || !Uri.TryCreate(RpcUrl, UriKind.Absolute, out var current)
                || previous.AbsoluteUri != current.AbsoluteUri)
                throw new InvalidOperationException("Update the client URL and authentication together in its configuration file.");
        }

        protected bool UrlsEqual(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            {
                return false;
            }

            if (Uri.TryCreate(a.Trim(), UriKind.Absolute, out var uriA) &&
                Uri.TryCreate(b.Trim(), UriKind.Absolute, out var uriB))
            {
                return Uri.Compare(
                           uriA,
                           uriB,
                           UriComponents.HttpRequestUrl,
                           UriFormat.SafeUnescaped,
                           StringComparison.OrdinalIgnoreCase) == 0;
            }

            string Normalize(string value) => value.Trim().TrimEnd('/');
            return string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Gets the expected package source for validation based on the installed package version.
        /// This should match what Configure() would actually use for the --from argument.
        /// MUST be called from the main thread due to EditorPrefs access.
        /// </summary>
        protected static string GetExpectedPackageSourceForValidation() => AssetPathUtility.GetMcpServerPackageSource();

        internal string ExpectedPackageSource => RefreshContext?.PackageSource ?? GetExpectedPackageSourceForValidation();

        /// <summary>
        /// Checks if a package source string represents a beta/prerelease version.
        /// Beta versions include:
        /// - PyPI beta: "mcpforunityserver==9.4.0b20250203..." (contains 'b' before timestamp)
        /// - PyPI prerelease range: "mcpforunityserver>=0.0.0a0" (used for prerelease package builds)
        /// - Git beta branch: contains "@beta" or "-beta"
        /// </summary>
        protected static bool IsBetaPackageSource(string packageSource)
        {
            if (string.IsNullOrEmpty(packageSource))
                return false;

            // PyPI beta format: mcpforunityserver==X.Y.Zb<timestamp>
            // The 'b' suffix before numbers indicates a PEP 440 beta version
            if (System.Text.RegularExpressions.Regex.IsMatch(packageSource, @"==\d+\.\d+\.\d+b\d+"))
                return true;

            // PyPI prerelease range: >=0.0.0a0 (used for prerelease package builds)
            if (packageSource.Contains(">=0.0.0a0", StringComparison.OrdinalIgnoreCase))
                return true;

            // Git-based beta references
            if (packageSource.Contains("@beta", StringComparison.OrdinalIgnoreCase))
                return true;

            if (packageSource.Contains("-beta", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }
    }

    /// <summary>JSON-file based configurator (Cursor, Windsurf, VS Code, etc.).</summary>
    public abstract class JsonFileMcpConfigurator : McpClientConfiguratorBase
    {
        public JsonFileMcpConfigurator(McpClient client) : base(client) { }

        public override string GetConfigPath() => CurrentOsPath();

        public override bool IsInstalled => ParentDirectoryExists(GetConfigPath());

        private (JObject Entry, string[] Args, string Url) ReadRegistration(string json)
        {
            var root = McpConfigurationHelper.ParseJsonConfig(json);
            string container = string.IsNullOrEmpty(client.ServerContainerKey) ? "mcpServers" : client.ServerContainerKey;
            var entry = (client.IsVsCodeLayout
                ? root["servers"]?["unityMCP"] ?? root["mcp"]?["servers"]?["unityMCP"]
                : root[container]?["unityMCP"]) as JObject;
            if (entry == null) return default;

            // Don't coerce malformed arguments into strings or repair a partially edited launch.
            var values = entry["args"] as JArray;
            if (entry["args"] != null && (values == null || values.Any(v => v.Type != JTokenType.String)))
                throw new InvalidDataException("unityMCP args must be an array of strings.");

            string url = null;
            foreach (var value in new[] { entry["url"], entry["serverUrl"], entry["httpUrl"] })
            {
                if (value == null || value.Type == JTokenType.Null) continue;
                if (url != null || value.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)value))
                    throw new InvalidDataException("Invalid or conflicting unityMCP endpoints.");
                url = (string)value;
            }
            var command = entry["command"];
            string type = (string)entry["type"];
            bool isStdio = type == "stdio" || (type != null && type == client.StdioTypeValue)
                || (type == "local" && this is CopilotCliConfigurator);
            if (command == null && (url == null || values?.Count > 0 || isStdio))
                throw new InvalidDataException("Missing unityMCP command or endpoint.");
            if (command != null && url != null)
                throw new InvalidDataException("Both a command and an HTTP endpoint are present. Check the selected transport and click Configure to replace this entry.");
            if (command != null && (command.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)command)
                || (type != null && !isStdio)))
                throw new InvalidDataException("Invalid unityMCP command or conflicting transports.");
            return (entry, values?.ToObject<string[]>(), url);
        }

        internal bool HasManagedStdio() => ReadManagedStdio().Entry != null;

        internal bool RefreshStdioIfNeeded(bool forceRefresh = false)
        {
            var (entry, args, original) = ReadManagedStdio();
            if (entry == null) return false;
            // A beta upgrade can keep the same package range after uv's cache was cleared.
            if (!forceRefresh && args.Contains("--offline") && CanRefresh(original))
                forceRefresh = !AssetPathUtility.ShouldUseUvxOffline();
            return CheckManagedStdio(entry, args, original, attemptAutoRewrite: true, forceRefresh: forceRefresh);
        }

        private (JObject Entry, string[] Args, string Original) ReadManagedStdio()
        {
            string path = GetConfigPath();
            if (!File.Exists(path)) return default;
            try
            {
                string original = File.ReadAllText(path);
                var (entry, args, _) = ReadRegistration(original);
                return IsManagedStdio(entry, args, out _) ? (entry, args, original) : default;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // A partially edited registration is not a migration candidate.
                return default;
            }
        }

        private static bool IsWindowsCommandProcessor(string command)
        {
            if (command.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)) return true;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
            return command.Equals(Environment.GetEnvironmentVariable("ComSpec"), StringComparison.OrdinalIgnoreCase)
                || command.Equals(Path.Combine(Environment.SystemDirectory, "cmd.exe"), StringComparison.OrdinalIgnoreCase);
        }

        private bool IsManagedStdio(JObject entry, string[] args, out string warning)
        {
            warning = null;
            if (entry?["command"] == null || args == null || entry["cwd"] != null
                || (entry["env"] != null && entry["env"] is not JObject { Count: 0 }))
                return false;

            string command = (string)entry["command"];
            // Older Windows Claude Desktop configurations used cmd.exe /c uvx.
            if (this is ClaudeDesktopConfigurator && args.Length > 2 && args[0] == "/c"
                && IsWindowsCommandProcessor(command))
            {
                command = args[1];
                args = args.Skip(2).ToArray();
            }

            string file = Path.GetFileName(command.Replace('\\', '/'));
            if (file is not ("uvx" or "uvx.exe" or "uv" or "uv.exe")) return false;

            // v7 installed the embedded server under the user's UnityMCP data directory.
            bool embedded = (file is "uv" or "uv.exe") && args.Length == 4 && args[0] == "run"
                && args[1] == "--directory" && args[3] == "server.py";
            if (embedded)
            {
                string directory = args[2].Replace('\\', '/');
                if (!directory.EndsWith("/UnityMCP/UnityMcpServer/src", StringComparison.OrdinalIgnoreCase))
                {
                    if (directory.Contains("/PackageCache/com.coplaydev.unity-mcp@")
                        && directory.EndsWith("/UnityMcpServer~/src") && !File.Exists(Path.Combine(directory, "server.py")))
                        warning = "The embedded server is missing. Click Configure to use the installed package.";
                    return false;
                }
            }
            else
            {
                string source = McpConfigurationHelper.ExtractUvxUrl(args);
                if (!McpConfigurationHelper.IsGeneratedStdioArgs(args, source, allowLegacyGit: true))
                {
                    // A local source may be a deliberate pin. Offer a switch without taking ownership.
                    if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.IsFile
                        && McpConfigurationHelper.MatchesStdioArgs(args, source)
                        && !McpConfigurationHelper.PathsEqual(source, ExpectedPackageSource))
                        warning = "This client uses a different local server source. Click Configure to switch to the current source.";
                    return false;
                }
            }

            if (command == file) return true;
            // Validating an override executes it. Status checks only need the configured path.
            string uvx = RefreshContext == null
                ? EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, "") : RefreshContext.Paths.OverridePath;
            if (string.IsNullOrEmpty(uvx))
                uvx = RefreshContext == null ? MCPServiceLocator.Paths.GetUvxPath() : RefreshContext.Paths.UvxPath;
            string expected = embedded && !string.IsNullOrEmpty(Path.GetDirectoryName(uvx))
                ? Path.Combine(Path.GetDirectoryName(uvx), file) : uvx;
            if (command == expected) return true;
            if (embedded) return false;

            // Preserve alternate launchers, but flag an obsolete absolute path for manual repair.
            if (Path.IsPathRooted(command) && !File.Exists(command))
                throw new InvalidDataException("The configured uv/uvx executable is missing. Check its path or reconfigure this client.");
            return false;
        }

        private static bool CanRefresh(string json)
        {
            if (EditorPrefs.GetBool(EditorPrefKeys.LockCursorConfig, false)) return false;

            // A JObject round-trip discards JSONC comments, including comments outside our entry.
            using var stream = new StringReader(json);
            using var reader = new JsonTextReader(stream);
            while (reader.Read())
                if (reader.TokenType == JsonToken.Comment) return false;
            return true;
        }

        private void SaveIfUnchanged(JObject root, string original)
        {
            // Report a failed write to migration callers just like an I/O error.
            if (!McpConfigurationHelper.TryWriteJsonConfig(GetConfigPath(), original, root))
                throw new InvalidDataException("The configuration changed during refresh. Check the latest settings and try again.");
            client.SetStatus(McpStatus.Configured);
        }

        internal bool RefreshHttpIfCurrent()
        {
            // The status shown in Tools may predate an edit. Recheck the snapshot we will save.
            string original = File.ReadAllText(GetConfigPath());
            var (entry, _, url) = ReadRegistration(original);
            return UrlsEqual(url, HttpEndpointUtility.GetMcpRpcUrl()) && TryRefreshHttp(entry, original);
        }

        private bool TryRefreshHttp(JObject entry, string original)
        {
            if (!client.SupportsHttpTransport || !EditorConfigurationCache.Instance.UseHttpTransport
                || !CanRefresh(original))
                return false;

            // Never discard custom headers or forward them to a different endpoint.
            if (entry["headers"] != null && (entry["headers"] is not JObject headers
                || headers.Properties().Any(p => p.Name != AuthConstants.ApiKeyHeader)))
                return false;

            var root = ConfigJsonBuilder.ApplyUnityServerToExistingConfig((JObject)entry.Root, null, client);
            SaveIfUnchanged(root, original);
            client.configuredTransport = HttpEndpointUtility.GetCurrentServerTransport();
            return true;
        }

        // Only replace the launch in its original container. An upgrade must not change transport.
        private bool CheckManagedStdio(JObject entry, string[] args, string original, bool attemptAutoRewrite, bool forceRefresh = false)
        {
            client.configuredTransport = ConfiguredTransport.Stdio;
            string current = McpConfigurationHelper.ExtractUvxUrl(args);
            string expected = ExpectedPackageSource;
            bool matches = McpConfigurationHelper.PathsEqual(current, expected);
            if (attemptAutoRewrite && (forceRefresh || !matches) && CanRefresh(original)
                && CanRepairStdio((string)entry["command"]))
            {
                string uvx = RefreshContext == null ? MCPServiceLocator.Paths.GetUvxPath() : RefreshContext.Paths.UvxPath;
                if (string.IsNullOrEmpty(uvx) || (RefreshContext?.Paths.HasFallback ?? MCPServiceLocator.Paths.HasUvxPathFallback))
                    throw new InvalidDataException("Cannot verify the selected uvx. Check its path before updating this client.");
                ConfigJsonBuilder.SetStdioLaunch(entry, uvx, RefreshContext);
                SaveIfUnchanged((JObject)entry.Root, original);
                return true;
            }

            if (matches)
            {
                client.SetStatus(McpStatus.Configured);
                return false;
            }

            string reason = "Server version doesn't match the plugin. Re-configure to update.";
            if (IsBetaPackageSource(current) != IsBetaPackageSource(expected))
                reason = IsBetaPackageSource(current)
                    ? "Configured for prerelease server, but this package is stable. Re-configure to switch to stable."
                    : "Configured for stable server, but this package is prerelease. Re-configure to switch to prerelease.";
            client.SetStatus(McpStatus.VersionMismatch, reason);
            return false;
        }

        public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
        {
            client.configuredTransport = ConfiguredTransport.Unknown;
            try
            {
                string path = GetConfigPath();
                if (!File.Exists(path))
                {
                    client.SetStatus(McpStatus.NotConfigured);
                    return client.status;
                }

                string original = File.ReadAllText(path);
                var (entry, args, url) = ReadRegistration(original);
                if (entry == null)
                {
                    client.SetStatus(McpStatus.MissingConfig);
                    return client.status;
                }

                if (entry["command"] != null)
                {
                    if (IsManagedStdio(entry, args, out var warning))
                        CheckManagedStdio(entry, args, original, attemptAutoRewrite);
                    else
                    {
                        client.configuredTransport = ConfiguredTransport.Stdio;
                        client.SetStatus(warning == null ? McpStatus.Configured : McpStatus.VersionMismatch, warning);
                    }
                    return client.status;
                }

                client.configuredTransport = UrlsEqual(url, RemoteRpcUrl)
                    ? ConfiguredTransport.HttpRemote : ConfiguredTransport.Http;
                // A user-level client file may belong to another Unity project.
                if (UrlsEqual(url, RpcUrl))
                {
                    var headers = entry["headers"] as JObject;
                    string key = (string)headers?.GetValue(AuthConstants.ApiKeyHeader, StringComparison.OrdinalIgnoreCase);
                    client.SetStatus(RemoteScope && (key ?? "") != ApiKey
                        ? McpStatus.IncorrectPath : McpStatus.Configured);
                }
                else if (!attemptAutoRewrite || RemoteScope || !Uri.TryCreate(url, UriKind.Absolute, out var previous)
                    || HasHttpCredentials(entry, previous) || !TryRefreshHttp(entry, original))
                    client.SetStatus(McpStatus.IncorrectPath);
            }
            catch (Exception ex)
            {
                client.SetStatus(McpStatus.Error, ex is InvalidDataException ? ex.Message
                    : "Cannot read or update this configuration. Check the JSON and file permissions.");
                client.configuredTransport = ConfiguredTransport.Unknown;
            }
            return client.status;
        }

        public override void Configure()
        {
            // Always idempotent-write. The per-client UI button routes through Unregister
            // when the user clicks while the client is already Configured; the bulk
            // "Configure All" path calls this directly and expects an unconditional write.
            string path = GetConfigPath();
            McpConfigurationHelper.EnsureConfigDirectoryExists(path);
            string result = McpConfigurationHelper.WriteMcpConfiguration(path, client);
            if (result == "Configured successfully")
            {
                client.SetStatus(McpStatus.Configured);
                client.configuredTransport = CurrentTransport;
            }
            else
            {
                throw new InvalidOperationException(result);
            }
        }

        public override string GetConfigureActionLabel()
            => client.status == McpStatus.Configured ? "Unregister" : "Configure";

        /// <summary>
        /// Removes the unityMCP entry from the client's JSON config (VS Code-style
        /// `servers` / `mcp.servers` layouts, the standard `mcpServers` layout, or a
        /// client-specific container such as Kilo's `mcp`). Leaves the file in place so we
        /// don't clobber other servers the user has configured.
        /// </summary>
        public override void Unregister()
        {
            string path = GetConfigPath();
            try
            {
                if (!File.Exists(path))
                {
                    client.SetStatus(McpStatus.NotConfigured);
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return;
                }

                var root = JsonConvert.DeserializeObject<JToken>(File.ReadAllText(path)) as JObject;
                if (root == null)
                {
                    client.SetStatus(McpStatus.NotConfigured);
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return;
                }

                bool removed = false;
                if (client.IsVsCodeLayout)
                {
                    if ((root["servers"] as JObject)?.Remove("unityMCP") == true) removed = true;
                    if ((root["mcp"]?["servers"] as JObject)?.Remove("unityMCP") == true) removed = true;
                }
                else
                {
                    string containerKey = string.IsNullOrEmpty(client.ServerContainerKey)
                        ? "mcpServers" : client.ServerContainerKey;
                    if ((root[containerKey] as JObject)?.Remove("unityMCP") == true) removed = true;
                }

                if (removed)
                {
                    File.WriteAllText(path, root.ToString(Formatting.Indented));
                }

                client.SetStatus(McpStatus.NotConfigured);
                client.configuredTransport = Models.ConfiguredTransport.Unknown;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to unregister: {ex.Message}", ex);
            }
        }

        public override string GetManualSnippet()
        {
            try
            {
                string uvx = GetUvxPathOrError();
                return ConfigJsonBuilder.BuildManualConfigJson(uvx, client, RefreshContext);
            }
            catch (Exception ex)
            {
                var errorObj = new { error = ex.Message };
                return JsonConvert.SerializeObject(errorObj);
            }
        }

        public override IList<string> GetInstallationSteps() => new List<string> { "Configuration steps not available for this client." };
    }

    /// <summary>Codex (TOML) configurator.</summary>
    public abstract class CodexMcpConfigurator : McpClientConfiguratorBase
    {
        public CodexMcpConfigurator(McpClient client) : base(client) { }

        protected virtual string ProjectPath =>
            Path.Combine(RefreshContext?.UnityProjectDir ?? Path.GetDirectoryName(Application.dataPath), ".codex", "config.toml");

        private string _projectRegistrationPath;
        internal void ApplyWindowPath(string path) => _projectRegistrationPath = path == CurrentOsPath() ? null : path;
        public override string GetConfigPath() => _projectRegistrationPath ?? CurrentOsPath();

        public override bool IsInstalled => ParentDirectoryExists(CurrentOsPath()) || File.Exists(ProjectPath);

        public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
        {
            _projectRegistrationPath = null;
            client.configuredTransport = ConfiguredTransport.Unknown;
            try
            {
                string projectPath = ProjectPath;
                string userPath = CurrentOsPath();
                _projectRegistrationPath = projectPath;
                var project = CodexConfigHelper.ReadRegistration(projectPath);
                // These project overrides work with either transport. Other keys
                // (including cwd or HTTP headers) may restrict a user-level switch.
                if (project == null || project.Keys.All(key =>
                        key is "startup_timeout_sec" or "tool_timeout_sec" or "enabled"))
                    _projectRegistrationPath = null;

                var user = CodexConfigHelper.ReadRegistration(userPath);

                if (_projectRegistrationPath == null && user == null)
                {
                    client.SetStatus(File.Exists(projectPath) || File.Exists(userPath)
                        ? McpStatus.MissingConfig : McpStatus.NotConfigured);
                    return client.status;
                }

                if (!CodexConfigHelper.TryReadTransport(project, user, out var command, out var args, out var url))
                {
                    client.SetStatus(McpStatus.Error, project != null && user != null && url != null && command != null
                        ? "Conflicting unityMCP transports. Back up both .codex/config.toml files, " +
                          "keep one unityMCP entry in the project or user file, and restart Codex."
                        : $"Check the unityMCP transport in {GetConfigPath()} before configuring Codex.");
                    return client.status;
                }

                if (!string.IsNullOrEmpty(url))
                {
                    bool matchesRemote = UrlsEqual(url, RemoteRpcUrl);
                    bool matches = RemoteScope ? matchesRemote : UrlsEqual(url, RpcUrl);
                    // Configure returns early for a matching registration. Apply the same policy as a new write.
                    if (matches && UseHttpTransport)
                        CodexConfigHelper.ValidateHttpUrl(url, RefreshContext);

                    client.configuredTransport = matchesRemote ? ConfiguredTransport.HttpRemote : ConfiguredTransport.Http;
                    client.SetStatus(matches ? McpStatus.Configured : McpStatus.IncorrectPath);
                    return client.status;
                }

                client.configuredTransport = ConfiguredTransport.Stdio;
                string configured = McpConfigurationHelper.ExtractUvxUrl(args);
                string expected = ExpectedPackageSource;
                // A custom stdio command may have no args or package pin.
                if (string.IsNullOrEmpty(configured) || McpConfigurationHelper.PathsEqual(configured, expected))
                {
                    client.SetStatus(McpStatus.Configured);
                    return client.status;
                }

                // Only refresh a generated, user-scoped stdio launch. Project files
                // may be checked into version control and belong to the project.
                if (attemptAutoRewrite && user != null && _projectRegistrationPath == null &&
                    CurrentTransport == ConfiguredTransport.Stdio && CanRepairStdio(command) &&
                    CodexConfigHelper.IsGeneratedStdio(user, args, configured, RefreshContext) &&
                    McpConfigurationHelper.ConfigureCodexClient(userPath, client, RefreshContext) == "Configured successfully")
                {
                    client.SetStatus(McpStatus.Configured);
                    return client.status;
                }
                client.SetStatus(McpStatus.VersionMismatch, _projectRegistrationPath != null
                    ? $"Update the project-owned unityMCP version in {projectPath}."
                    : "Server version doesn't match the plugin. Re-configure to update.");
            }
            catch (Exception ex)
            {
                client.SetStatus(McpStatus.Error, ex.Message);
                client.configuredTransport = ConfiguredTransport.Unknown;
            }

            return client.status;
        }

        public override void Configure()
        {
            // Configure All invokes this unconditionally, even for configured clients.
            var status = CheckStatus(attemptAutoRewrite: false);
            if (status == McpStatus.Error)
                throw new InvalidOperationException(client.configStatus);
            var requested = HttpEndpointUtility.GetCurrentServerTransport();
            if (status == McpStatus.Configured && client.configuredTransport == requested) return;
            if (_projectRegistrationPath != null)
                throw new InvalidOperationException($"Update the project-owned unityMCP entry in {_projectRegistrationPath}.");

            string result = McpConfigurationHelper.ConfigureCodexClient(CurrentOsPath(), client);
            if (result != "Configured successfully")
                throw new InvalidOperationException(result);
            client.SetStatus(McpStatus.Configured);
            client.configuredTransport = requested;
        }

        public override string GetManualSnippet()
        {
            try
            {
                string uvx = GetUvxPathOrError();
                return CodexConfigHelper.BuildCodexServerBlock(uvx, RefreshContext);
            }
            catch (Exception ex)
            {
                return $"# error: {ex.Message}";
            }
        }

        public override IList<string> GetInstallationSteps() => new List<string>
        {
            "Run 'codex config edit' or open the config path",
            "Paste the TOML",
            "Save and restart Codex"
        };
    }

    /// <summary>CLI-based configurator (Claude Code).</summary>
    public abstract class ClaudeCliMcpConfigurator : McpClientConfiguratorBase
    {
        public ClaudeCliMcpConfigurator(McpClient client) : base(client) { }

        // This check calls nothing that a subclass can override, so it runs on a worker for every subclass.
        internal override bool RefreshesOnWorker => true;
        internal override void CheckStatusForWindow() => CheckStatusWithProjectDir(RefreshContext.ProjectDir,
            RefreshContext.UseHttp, RefreshContext.Paths.ClaudePath, RefreshContext.Platform, RefreshContext.Remote,
            RefreshContext.PackageSource, RefreshContext.RpcUrl, RefreshContext.ApiKey,
            RefreshContext.AllowInsecureRemoteHttp, false, RefreshContext.HasProjectDirOverride);

        public override bool SupportsAutoConfigure => true;
        public override string GetConfigureActionLabel() => client.status == McpStatus.Configured ? "Unregister" : "Configure";

        internal bool HasHttpRegistration => ConfiguredTransport is Models.ConfiguredTransport.Http or Models.ConfiguredTransport.HttpRemote;

        public override string GetConfigPath() => "Managed via Claude CLI";

        public override bool IsInstalled => MCPServiceLocator.Paths.IsClaudeCliDetected();

        /// <summary>
        /// Returns the project directory that CLI-based configurators will use as the working directory
        /// for `claude mcp add/remove --scope local`. Checks for an explicit override in EditorPrefs
        /// first, then falls back to the current Unity project directory.
        /// The override is useful when the Claude Code workspace is at a different path than the Unity project
        /// (e.g., plugin developers running CC from the repo root while Unity is open with a test project).
        /// MUST be called from the main Unity thread (accesses Application.dataPath and EditorPrefs).
        /// </summary>
        internal static string GetClientProjectDir()
        {
            string overrideDir = EditorPrefs.GetString(EditorPrefKeys.ClientProjectDirOverride, string.Empty);
            if (!string.IsNullOrEmpty(overrideDir) && Directory.Exists(overrideDir))
                return overrideDir;
            return Path.GetDirectoryName(Application.dataPath);
        }

        /// <summary>
        /// Returns true if a valid client project directory override is set.
        /// </summary>
        internal static bool HasClientProjectDirOverride
        {
            get
            {
                string overrideDir = EditorPrefs.GetString(EditorPrefKeys.ClientProjectDirOverride, string.Empty);
                return !string.IsNullOrEmpty(overrideDir) && Directory.Exists(overrideDir);
            }
        }
        /// Checks the Claude CLI registration status.
        /// MUST be called from the main Unity thread due to EditorPrefs and Application.dataPath access.
        /// </summary>
        public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
        {
            // Capture main-thread-only values before delegating to worker-safe method
            string projectDir = GetClientProjectDir();
            bool useHttpTransport = UseHttpTransport;
            // Resolve claudePath on the main thread (EditorPrefs access)
            string claudePath = MCPServiceLocator.Paths.GetClaudeCliPath();
            RuntimePlatform platform = Application.platform;
            bool isRemoteScope = RemoteScope;
            // Get expected package source for the installed package version (matches what Register() would use)
            return CheckStatusWithProjectDir(projectDir, useHttpTransport, claudePath, platform, isRemoteScope,
                ExpectedPackageSource, RpcUrl, isRemoteScope ? ApiKey : null,
                HttpEndpointUtility.AllowInsecureRemoteHttp(), attemptAutoRewrite, HasClientProjectDirOverride);
        }

        /// <summary>
        /// Internal thread-safe version of CheckStatus.
        /// Can be called from background threads because all main-thread-only values are passed as parameters.
        /// The expected connection settings and project context are required
        /// (non-nullable where applicable) to enforce thread safety at compile time.
        /// NOTE: attemptAutoRewrite is NOT fully thread-safe because Register() requires the main thread.
        /// When called from a background thread, pass attemptAutoRewrite=false and handle re-registration
        /// on the main thread based on the returned status.
        /// </summary>
        internal McpStatus CheckStatusWithProjectDir(
            string projectDir, bool useHttpTransport, string claudePath, RuntimePlatform platform,
            bool isRemoteScope, string expectedPackageSource, string expectedUrl, string expectedApiKey,
            bool allowInsecureRemoteHttp, bool attemptAutoRewrite = false, bool hasProjectDirOverride = false)
        {
            // The UI can refresh the shared client concurrently. Return this check's own decision.
            McpStatus Report(McpStatus status, string message = null)
            {
                client.SetStatus(status, message);
                return status;
            }

            try
            {
                if (string.IsNullOrEmpty(claudePath))
                {
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return Report(McpStatus.NotConfigured, "Claude CLI not found");
                }

                // projectDir is required - no fallback to Application.dataPath
                if (string.IsNullOrEmpty(projectDir))
                {
                    throw new ArgumentNullException(nameof(projectDir), "Project directory must be provided for thread-safe execution");
                }

                // Read Claude Code config directly from ~/.claude.json instead of using slow CLI
                // This is instant vs 15+ seconds for `claude mcp list` which does health checks
                var configResult = ReadClaudeCodeConfig(projectDir);
                if (configResult.error != null)
                {
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return Report(McpStatus.NotConfigured, configResult.error);
                }

                if (configResult.serverConfig == null)
                {
                    // UnityMCP not found in config
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                    return Report(McpStatus.NotConfigured);
                }

                // UnityMCP is registered - check transport and version
                bool currentUseHttp = useHttpTransport;
                var serverConfig = configResult.serverConfig;

                // Determine registered transport type
                string registeredType = serverConfig["type"]?.ToString()?.ToLowerInvariant() ?? "";
                bool registeredWithHttp = registeredType == "http";
                bool registeredWithStdio = registeredType == "stdio";

                // Set the configured transport based on what we detected
                if (registeredWithHttp)
                {
                    client.configuredTransport = isRemoteScope
                        ? Models.ConfiguredTransport.HttpRemote
                        : Models.ConfiguredTransport.Http;
                }
                else if (registeredWithStdio)
                {
                    client.configuredTransport = Models.ConfiguredTransport.Stdio;
                }
                else
                {
                    client.configuredTransport = Models.ConfiguredTransport.Unknown;
                }

                // Check for transport mismatch.
                // When a project dir override is active, the local UseHttpTransport
                // GUI setting may legitimately differ from the registered transport
                // in the overridden project, so skip this check.
                bool hasTransportMismatch = !hasProjectDirOverride
                    && ((currentUseHttp && registeredWithStdio) || (!currentUseHttp && registeredWithHttp));

                // A different workspace can intentionally use a different endpoint.
                // Report stale HTTP details without running the CLI from a status check.
                if (currentUseHttp && registeredWithHttp && !hasProjectDirOverride)
                {
                    if (!Uri.TryCreate(expectedUrl, UriKind.Absolute, out var expected))
                        return Report(McpStatus.IncorrectPath);
                    if (isRemoteScope && !HttpEndpointUtility.IsRemoteUrlAllowed(expected, allowInsecureRemoteHttp, out var error))
                        return Report(McpStatus.Error, error);

                    var headers = serverConfig["headers"] as JObject;
                    string key = headers?.GetValue(AuthConstants.ApiKeyHeader, StringComparison.OrdinalIgnoreCase)?.ToString();
                    // Uri normalizes the host and scheme but preserves case-sensitive paths and queries.
                    if (!Uri.TryCreate(serverConfig["url"]?.ToString(), UriKind.Absolute, out var registered) ||
                        !registered.Equals(expected) ||
                        (isRemoteScope && (key ?? string.Empty) != (expectedApiKey ?? string.Empty)))
                    {
                        return Report(McpStatus.IncorrectPath);
                    }
                }

                // For stdio transport, also check package version
                bool hasVersionMismatch = false;
                string configuredPackageSource = null;
                string mismatchReason = null;
                if (registeredWithStdio)
                {
                    configuredPackageSource = ExtractPackageSourceFromConfig(serverConfig);
                    if (!string.IsNullOrEmpty(configuredPackageSource) && !string.IsNullOrEmpty(expectedPackageSource))
                    {
                        // Check for exact match first
                        if (!string.Equals(configuredPackageSource, expectedPackageSource, StringComparison.OrdinalIgnoreCase))
                        {
                            hasVersionMismatch = true;

                            // Provide more specific mismatch reason for beta/stable differences
                            bool configuredIsBeta = IsBetaPackageSource(configuredPackageSource);
                            bool expectedIsBeta = IsBetaPackageSource(expectedPackageSource);

                            if (configuredIsBeta && !expectedIsBeta)
                            {
                                mismatchReason = "Configured for prerelease server, but this package is stable. Re-configure to switch to stable.";
                            }
                            else if (!configuredIsBeta && expectedIsBeta)
                            {
                                mismatchReason = "Configured for stable server, but this package is prerelease. Re-configure to switch to prerelease.";
                            }
                            else
                            {
                                mismatchReason = "Server version doesn't match the plugin. Re-configure to update.";
                            }
                        }
                    }
                }

                // If there's any mismatch and auto-rewrite is enabled, re-register
                if (hasTransportMismatch || hasVersionMismatch)
                {
                    // Register() requires main thread (accesses EditorPrefs, Application.dataPath)
                    // Only attempt auto-rewrite if we're on the main thread
                    bool isMainThread = System.Threading.Thread.CurrentThread.ManagedThreadId == 1;
                    if (attemptAutoRewrite && isMainThread)
                    {
                        string reason = hasTransportMismatch
                            ? $"Transport mismatch (registered: {(registeredWithHttp ? "HTTP" : "stdio")}, expected: {(currentUseHttp ? "HTTP" : "stdio")})"
                            : mismatchReason ?? $"Package version mismatch";
                        McpLog.Info($"{reason}. Re-registering...");
                        try
                        {
                            Register();
                            return McpStatus.Configured;
                        }
                        catch (Exception ex)
                        {
                            McpLog.Warn($"Auto-reregister failed: {ex.Message}");
                            return Report(McpStatus.IncorrectPath, "Configuration mismatch. Click Configure to re-register.");
                        }
                    }
                    else
                    {
                        if (hasTransportMismatch)
                        {
                            string errorMsg = $"Transport mismatch: Claude Code is registered with {(registeredWithHttp ? "HTTP" : "stdio")} but current setting is {(currentUseHttp ? "HTTP" : "stdio")}. Click Configure to re-register.";
                            McpLog.Warn(errorMsg);
                            return Report(McpStatus.Error, errorMsg);
                        }
                        return Report(McpStatus.VersionMismatch, mismatchReason);
                    }
                }

                return Report(McpStatus.Configured);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[Claude Code] CheckStatus exception: {ex.GetType().Name}: {ex.Message}");
                client.configuredTransport = Models.ConfiguredTransport.Unknown;
                return Report(McpStatus.Error, ex.Message);
            }
        }

        public override void Configure()
        {
            if (client.status == McpStatus.Configured)
            {
                Unregister();
            }
            else
            {
                Register();
            }
        }

        /// <summary>
        /// Thread-safe version of Configure that uses pre-captured main-thread values.
        /// All parameters must be captured on the main thread before calling this method.
        /// </summary>
        public void ConfigureWithCapturedValues(
            string projectDir, string claudePath, string pathPrepend,
            bool useHttpTransport, string httpUrl,
            string uvxPath, string fromArgs, string packageName, string uvxDevFlags,
            string apiKey,
            Models.ConfiguredTransport serverTransport)
            => ConfigureWithCapturedValues(projectDir, claudePath, pathPrepend, useHttpTransport, httpUrl,
                uvxPath, fromArgs, packageName, uvxDevFlags, apiKey, serverTransport, allowInsecureRemoteHttp: false,
                unregister: client.status == McpStatus.Configured);

        internal void ConfigureWithCapturedValues(
            string projectDir, string claudePath, string pathPrepend, bool useHttpTransport, string httpUrl,
            string uvxPath, string fromArgs, string packageName, string uvxDevFlags,
            string apiKey, Models.ConfiguredTransport serverTransport, bool allowInsecureRemoteHttp, bool unregister)
        {
            if (unregister)
            {
                UnregisterWithCapturedValues(projectDir, claudePath, pathPrepend);
            }
            else
            {
                RegisterWithCapturedValues(projectDir, claudePath, pathPrepend,
                    useHttpTransport, httpUrl, uvxPath, fromArgs, packageName, uvxDevFlags,
                    apiKey, serverTransport, allowInsecureRemoteHttp);
            }
        }

        internal static string BuildHttpRegistrationArgs(string httpUrl, string apiKey,
            bool remote, bool allowInsecureRemoteHttp, string claudePath)
        {
            // An empty remote base URL produces "/mcp". Reject it before removing any registrations.
            if (!Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrEmpty(uri.Host))
                throw new InvalidOperationException("Set a valid HTTP or HTTPS server URL before configuring Claude Code.");

            if (remote && !HttpEndpointUtility.IsRemoteUrlAllowed(uri, allowInsecureRemoteHttp, out string error))
                throw new InvalidOperationException(error);

            string args = $"mcp add --scope local --transport http UnityMCP \"{uri.AbsoluteUri}\"";
            if (!remote || string.IsNullOrEmpty(apiKey)) return args;

            bool windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            // cmd.exe can expand variables or end the quoted argument inside a batch shim.
            if (apiKey.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0 ||
                (windows && Path.GetExtension(claudePath)?.ToLowerInvariant() is ".cmd" or ".bat" &&
                 apiKey.IndexOfAny(new[] { '"', '%', '!' }) >= 0))
                throw new InvalidOperationException("Cannot pass this API key safely. Check the key or use the native Claude executable.");

            // ProcessStartInfo.Arguments: Mono on Unix consumes doubled backslashes.
            // Windows only requires doubling before an embedded quote or the closing quote.
            string value = windows
                ? System.Text.RegularExpressions.Regex.Replace(apiKey, @"\\+(?=""|$)", "$&$&")
                : apiKey.Replace("\\", "\\\\");
            value = value.Replace("\"", "\\\"");
            return $"{args} --header \"{AuthConstants.ApiKeyHeader}: {value}\"";
        }

        /// <summary>
        /// Thread-safe registration using pre-captured values.
        /// </summary>
        private void RegisterWithCapturedValues(
            string projectDir, string claudePath, string pathPrepend,
            bool useHttpTransport, string httpUrl,
            string uvxPath, string fromArgs, string packageName, string uvxDevFlags,
            string apiKey,
            Models.ConfiguredTransport serverTransport, bool allowInsecureRemoteHttp)
        {
            if (string.IsNullOrEmpty(claudePath))
            {
                throw new InvalidOperationException("Claude CLI not found. Please install Claude Code first.");
            }

            string args;
            if (useHttpTransport)
            {
                args = BuildHttpRegistrationArgs(httpUrl, apiKey,
                    serverTransport == Models.ConfiguredTransport.HttpRemote, allowInsecureRemoteHttp, claudePath);
            }
            else
            {
                // Use --scope local to register in the project-local config, avoiding conflicts with user-level config (#664)
                args = $"mcp add --scope local --transport stdio UnityMCP -- \"{uvxPath}\" {uvxDevFlags}{fromArgs} {packageName}";
            }

            // Remove any existing registrations from ALL scopes to prevent stale config conflicts (#664)
            McpLog.Info("Removing any existing UnityMCP registrations from all scopes before adding...");
            RemoveFromAllScopes(claudePath, projectDir, pathPrepend);

            // Now add the registration
            if (!ExecPath.TryRun(claudePath, args, projectDir, out var stdout, out var stderr, 15000, pathPrepend))
            {
                if (useHttpTransport && args.Contains(" --header "))
                    throw new InvalidOperationException("Claude Code registration failed. CLI output omitted to protect the API key.");
                throw new InvalidOperationException($"Failed to register with Claude Code:\n{stderr}\n{stdout}");
            }

            McpLog.Info($"Successfully registered with Claude Code using {(useHttpTransport ? "HTTP" : "stdio")} transport.");
            client.SetStatus(McpStatus.Configured);
            client.configuredTransport = serverTransport;
        }

        /// <summary>
        /// Thread-safe unregistration using pre-captured values.
        /// </summary>
        private void UnregisterWithCapturedValues(string projectDir, string claudePath, string pathPrepend)
        {
            if (string.IsNullOrEmpty(claudePath))
            {
                throw new InvalidOperationException("Claude CLI not found. Please install Claude Code first.");
            }

            // Remove from ALL scopes to ensure complete cleanup (#664)
            McpLog.Info("Removing all UnityMCP registrations from all scopes...");
            RemoveFromAllScopes(claudePath, projectDir, pathPrepend);

            McpLog.Info("MCP server successfully unregistered from Claude Code.");
            client.SetStatus(McpStatus.NotConfigured);
            client.configuredTransport = Models.ConfiguredTransport.Unknown;
        }

        internal bool RegisterIfNeeded(bool legacyMigration = false)
        {
            var status = CheckStatus(attemptAutoRewrite: false);
            // Migration may update a known outdated package, never switch transports or replace unreadable entries.
            if (status == McpStatus.Configured || (legacyMigration && status != McpStatus.VersionMismatch))
                return false;

            // Setup must never toggle registration based on a later window status update.
            RegisterForSetup();
            return true;
        }

        internal void RegisterForSetup()
        {
            // These actions bypass ConfigureClient's local build cleanup.
            if (!EditorConfigurationCache.Instance.UseHttpTransport)
                AssetPathUtility.CleanLocalServerBuildArtifacts();
            Register();
        }

        internal virtual void Register()
        {
            var pathService = MCPServiceLocator.Paths;
            string claudePath = pathService.GetClaudeCliPath();
            if (string.IsNullOrEmpty(claudePath))
            {
                throw new InvalidOperationException("Claude CLI not found. Please install Claude Code first.");
            }

            bool useHttpTransport = UseHttpTransport;

            string args;
            if (useHttpTransport)
            {
                bool remote = RemoteScope;
                args = BuildHttpRegistrationArgs(RpcUrl, remote ? ApiKey : null,
                    remote, HttpEndpointUtility.AllowInsecureRemoteHttp(), claudePath);
            }
            else
            {
                var (uvxPath, _, packageName) = UvxCommandParts;
                string devFlags = UvxDevFlags;
                string fromArgs = QuotedUvxFromArgs;
                // Use --scope local to register in the project-local config, avoiding conflicts with user-level config (#664)
                args = $"mcp add --scope local --transport stdio UnityMCP -- \"{uvxPath}\" {devFlags}{fromArgs} {packageName}";
            }

            string projectDir = GetClientProjectDir();

            string pathPrepend = null;
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                pathPrepend = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin";
            }
            else if (Application.platform == RuntimePlatform.LinuxEditor)
            {
                pathPrepend = "/usr/local/bin:/usr/bin:/bin";
            }

            try
            {
                string claudeDir = Path.GetDirectoryName(claudePath);
                if (!string.IsNullOrEmpty(claudeDir))
                {
                    pathPrepend = string.IsNullOrEmpty(pathPrepend)
                        ? claudeDir
                        : $"{claudeDir}:{pathPrepend}";
                }
            }
            catch { }

            // Remove any existing registrations from ALL scopes to prevent stale config conflicts (#664)
            McpLog.Info("Removing any existing UnityMCP registrations from all scopes before adding...");
            RemoveFromAllScopes(claudePath, projectDir, pathPrepend);

            // Now add the registration with the current transport mode
            if (!ExecPath.TryRun(claudePath, args, projectDir, out var stdout, out var stderr, 15000, pathPrepend))
            {
                if (useHttpTransport && args.Contains(" --header "))
                    throw new InvalidOperationException("Claude Code registration failed. CLI output omitted to protect the API key.");
                throw new InvalidOperationException($"Failed to register with Claude Code:\n{stderr}\n{stdout}");
            }

            McpLog.Info($"Successfully registered with Claude Code using {(useHttpTransport ? "HTTP" : "stdio")} transport.");

            // Set status to Configured immediately after successful registration
            // The UI will trigger an async verification check separately to avoid blocking
            client.SetStatus(McpStatus.Configured);
            client.configuredTransport = CurrentTransport;
        }

        public override void Unregister()
        {
            var pathService = MCPServiceLocator.Paths;
            string claudePath = pathService.GetClaudeCliPath();

            if (string.IsNullOrEmpty(claudePath))
            {
                throw new InvalidOperationException("Claude CLI not found. Please install Claude Code first.");
            }

            string projectDir = GetClientProjectDir();
            string pathPrepend = null;
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                pathPrepend = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin";
            }
            else if (Application.platform == RuntimePlatform.LinuxEditor)
            {
                pathPrepend = "/usr/local/bin:/usr/bin:/bin";
            }

            // Remove from ALL scopes to ensure complete cleanup (#664)
            McpLog.Info("Removing all UnityMCP registrations from all scopes...");
            RemoveFromAllScopes(claudePath, projectDir, pathPrepend);

            McpLog.Info("MCP server successfully unregistered from Claude Code.");
            client.SetStatus(McpStatus.NotConfigured);
            client.configuredTransport = Models.ConfiguredTransport.Unknown;
        }

        public override string GetManualSnippet()
        {
            bool useHttpTransport = UseHttpTransport;

            if (useHttpTransport)
            {
                string httpUrl = RpcUrl;
                // Only include API key header for remote-hosted mode
                string headerArg = "";
                if (RemoteScope)
                {
                    string apiKey = ApiKey;
                    headerArg = !string.IsNullOrEmpty(apiKey) ? $" --header \"{AuthConstants.ApiKeyHeader}: {SanitizeShellHeaderValue(apiKey)}\"" : "";
                }
                return "# Register the MCP server with Claude Code:\n" +
                       $"claude mcp add --scope local --transport http UnityMCP {httpUrl}{headerArg}\n\n" +
                       "# Unregister the MCP server (from all scopes to clean up any stale configs):\n" +
                       "claude mcp remove --scope local UnityMCP\n" +
                       "claude mcp remove --scope user UnityMCP\n" +
                       "claude mcp remove --scope project UnityMCP\n\n" +
                       "# List registered servers:\n" +
                       "claude mcp list";
            }

            string uvxPath = RefreshContext == null ? MCPServiceLocator.Paths.GetUvxPath() : RefreshContext.Paths.UvxPath;
            if (string.IsNullOrEmpty(uvxPath))
            {
                return "# Error: Configuration not available - check paths in Advanced Settings";
            }

            string devFlags = UvxDevFlags;
            string fromArgs = QuotedUvxFromArgs;

            return "# Register the MCP server with Claude Code:\n" +
                   $"claude mcp add --scope local --transport stdio UnityMCP -- \"{uvxPath}\" {devFlags}{fromArgs} mcp-for-unity\n\n" +
                   "# Unregister the MCP server (from all scopes to clean up any stale configs):\n" +
                   "claude mcp remove --scope local UnityMCP\n" +
                   "claude mcp remove --scope user UnityMCP\n" +
                   "claude mcp remove --scope project UnityMCP\n\n" +
                   "# List registered servers:\n" +
                   "claude mcp list";
        }

        public override IList<string> GetInstallationSteps() => new List<string>
        {
            "Ensure Claude CLI is installed",
            "Use Configure to add UnityMCP (or run claude mcp add UnityMCP)",
            "Restart Claude Code"
        };

        /// <summary>
        /// Removes UnityMCP registration from all Claude Code configuration scopes (local, user, project).
        /// Also removes legacy entries from ~/.claude.json that the CLI scoped removal can't touch.
        /// This ensures no stale or conflicting configurations remain across different scopes.
        /// Also handles legacy "unityMCP" naming convention.
        /// </summary>
        private static void RemoveFromAllScopes(string claudePath, string projectDir, string pathPrepend)
        {
            // Remove from all three scopes to prevent stale configs causing connection issues.
            // See GitHub issue #664 - conflicting configs at different scopes can cause
            // Claude Code to connect with outdated/incorrect configuration.
            string[] scopes = { "local", "user", "project" };
            string[] names = { "UnityMCP", "unityMCP" }; // Include legacy naming

            foreach (var scope in scopes)
            {
                foreach (var name in names)
                {
                    ExecPath.TryRun(claudePath, $"mcp remove --scope {scope} {name}", projectDir, out _, out _, 5000, pathPrepend);
                }
            }

            // Also remove legacy entries directly from ~/.claude.json.
            // Older versions and manual CLI commands without --scope wrote mcpServers entries
            // into the projects section of ~/.claude.json. The scoped `claude mcp remove` commands
            // above won't touch these, leaving stale/conflicting configs behind.
            RemoveLegacyUserConfigEntries(projectDir);
        }

        /// <summary>
        /// Removes UnityMCP entries from the projects section of ~/.claude.json.
        /// These are legacy entries that were created by older versions or manual commands
        /// that didn't use --scope. The scoped `claude mcp remove` commands don't clean these up.
        /// </summary>
        private static void RemoveLegacyUserConfigEntries(string projectDir)
        {
            try
            {
                string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string configPath = Path.Combine(homeDir, ".claude.json");
                if (!File.Exists(configPath))
                    return;

                string json = File.ReadAllText(configPath);
                var config = JObject.Parse(json);
                var projects = config["projects"] as JObject;
                if (projects == null)
                    return;

                string normalizedProjectDir = NormalizePath(projectDir);
                bool modified = false;

                // Walk all project entries looking for ones that match our project path
                foreach (var project in projects.Properties())
                {
                    string normalizedKey = NormalizePath(project.Name);

                    // Match exact path or parent paths (same logic as ReadUserScopeConfig)
                    if (!string.Equals(normalizedKey, normalizedProjectDir, StringComparison.OrdinalIgnoreCase))
                    {
                        // Also check if projectDir is a child of this config entry
                        if (!normalizedProjectDir.StartsWith(normalizedKey + "/", StringComparison.OrdinalIgnoreCase))
                            continue;
                    }

                    var mcpServers = project.Value?["mcpServers"] as JObject;
                    if (mcpServers == null)
                        continue;

                    // Remove UnityMCP/unityMCP entries (case-insensitive)
                    var toRemove = new List<string>();
                    foreach (var server in mcpServers.Properties())
                    {
                        if (string.Equals(server.Name, "UnityMCP", StringComparison.OrdinalIgnoreCase))
                        {
                            toRemove.Add(server.Name);
                        }
                    }

                    foreach (var name in toRemove)
                    {
                        mcpServers.Remove(name);
                        modified = true;
                        McpLog.Info($"Removed legacy '{name}' entry from ~/.claude.json for project '{project.Name}'");
                    }
                }

                if (modified)
                {
                    File.WriteAllText(configPath, config.ToString(Formatting.Indented));
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to clean up legacy ~/.claude.json entries: {ex.Message}");
            }
        }

        /// <summary>
        /// Sanitizes a value for safe inclusion inside a double-quoted shell argument.
        /// Escapes characters that are special within double quotes (", \, `, $, !)
        /// to prevent shell injection or argument splitting.
        /// </summary>
        private static string SanitizeShellHeaderValue(string value)
        {
            if (string.IsNullOrEmpty(value))
                return value;

            var sb = new System.Text.StringBuilder(value.Length);
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"':
                    case '\\':
                    case '`':
                    case '$':
                    case '!':
                        sb.Append('\\');
                        sb.Append(c);
                        break;
                    default:
                        sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Extracts the package source (--from argument value) from claude mcp get output.
        /// The output format includes args like: --from "mcpforunityserver==9.0.1"
        /// </summary>
        private static string ExtractPackageSourceFromCliOutput(string cliOutput)
        {
            if (string.IsNullOrEmpty(cliOutput))
                return null;

            // Look for --from followed by the package source
            // The CLI output may have it quoted or unquoted
            int fromIndex = cliOutput.IndexOf("--from", StringComparison.OrdinalIgnoreCase);
            if (fromIndex < 0)
                return null;

            // Move past "--from" and any whitespace
            int startIndex = fromIndex + 6;
            while (startIndex < cliOutput.Length && char.IsWhiteSpace(cliOutput[startIndex]))
                startIndex++;

            if (startIndex >= cliOutput.Length)
                return null;

            // Check if value is quoted
            char quoteChar = cliOutput[startIndex];
            if (quoteChar == '"' || quoteChar == '\'')
            {
                startIndex++;
                int endIndex = cliOutput.IndexOf(quoteChar, startIndex);
                if (endIndex > startIndex)
                    return cliOutput.Substring(startIndex, endIndex - startIndex);
            }
            else
            {
                // Unquoted - read until whitespace or end of line
                int endIndex = startIndex;
                while (endIndex < cliOutput.Length && !char.IsWhiteSpace(cliOutput[endIndex]))
                    endIndex++;

                if (endIndex > startIndex)
                    return cliOutput.Substring(startIndex, endIndex - startIndex);
            }

            return null;
        }

        /// <summary>
        /// Reads Claude Code configuration from both local-scope (.claude/mcp.json in the project)
        /// and user-scope (~/.claude.json). Local scope takes precedence, matching Claude Code's
        /// own config resolution order.
        /// This is much faster than running `claude mcp list` which does health checks on all servers.
        /// </summary>
        private static (JObject serverConfig, string error) ReadClaudeCodeConfig(string projectDir)
        {
            try
            {
                // 1. Check local-scope config first: {projectDir}/.claude/mcp.json
                //    This is where `claude mcp add --scope local` writes.
                var localResult = ReadLocalScopeConfig(projectDir);
                if (localResult.serverConfig != null)
                    return localResult;
                if (localResult.error != null)
                    return localResult;

                // 2. Fall back to user-scope config: ~/.claude.json
                return ReadUserScopeConfig(projectDir);
            }
            catch (Exception ex)
            {
                return (null, $"Error reading Claude config: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads UnityMCP config from the local-scope file: {projectDir}/.claude/mcp.json.
        /// This is where `claude mcp add --scope local` stores registrations.
        /// </summary>
        private static (JObject serverConfig, string error) ReadLocalScopeConfig(string projectDir)
        {
            try
            {
                if (string.IsNullOrEmpty(projectDir))
                    return (null, null);

                string localConfigPath = Path.Combine(projectDir, ".claude", "mcp.json");
                if (!File.Exists(localConfigPath))
                    return (null, null);

                string json = File.ReadAllText(localConfigPath);
                var config = JObject.Parse(json);
                var mcpServers = config["mcpServers"] as JObject;
                if (mcpServers == null)
                    return (null, null);

                foreach (var server in mcpServers.Properties())
                {
                    if (string.Equals(server.Name, "UnityMCP", StringComparison.OrdinalIgnoreCase))
                    {
                        return (server.Value as JObject, null);
                    }
                }

                return (null, null);
            }
            catch (Exception ex)
            {
                return (null, $"Error reading local Claude config: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads UnityMCP config from the user-scope file: ~/.claude.json (projects section).
        /// This handles legacy configurations and direct user-level entries.
        /// </summary>
        private static (JObject serverConfig, string error) ReadUserScopeConfig(string projectDir)
        {
            try
            {
                string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string configPath = Path.Combine(homeDir, ".claude.json");

                if (!File.Exists(configPath))
                    return (null, null);

                string configJson = File.ReadAllText(configPath);
                var config = JObject.Parse(configJson);

                var projects = config["projects"] as JObject;
                if (projects == null)
                    return (null, null);

                // Build a dictionary of normalized paths for quick lookup.
                // Duplicate keys (forward/backslash variants of the same path)
                // are merged by preferring the entry that actually carries a
                // UnityMCP registration: JSON property order is not correlated
                // with recency across variants, so blind last-entry-wins lets a
                // stale variant without mcpServers shadow a real registration
                // and CheckStatus reports NotConfigured despite a working
                // `claude mcp add --scope local` setup.
                var normalizedProjects = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
                foreach (var project in projects.Properties())
                {
                    string normalizedPath = NormalizePath(project.Name);
                    var value = project.Value as JObject;
                    if (!normalizedProjects.TryGetValue(normalizedPath, out var existing)
                        || RegistrationRank(value) >= RegistrationRank(existing))
                    {
                        normalizedProjects[normalizedPath] = value;
                    }
                }

                // Walk up the directory tree to find a matching project config
                // Claude Code may be configured at a parent directory (e.g., repo root)
                // while Unity project is in a subdirectory (e.g., TestProjects/UnityMCPTests)
                var fromProjectDir = FindUnityServerFromWalk(normalizedProjects, NormalizePath(projectDir));
                if (fromProjectDir != null)
                    return (fromProjectDir, null);

                // `claude mcp add --scope local` keys the registration by the
                // git MAIN repo root. When the Unity project lives in a linked
                // worktree, that root is a sibling path the ancestor walk above
                // can never reach — retry from the parsed main root.
                string mainRoot = GetGitMainRepoRoot(projectDir);
                if (!string.IsNullOrEmpty(mainRoot)
                    && !string.Equals(mainRoot, NormalizePath(projectDir), StringComparison.OrdinalIgnoreCase))
                {
                    var fromMainRoot = FindUnityServerFromWalk(normalizedProjects, mainRoot);
                    if (fromMainRoot != null)
                        return (fromMainRoot, null);
                }

                return (null, null);
            }
            catch (Exception ex)
            {
                return (null, $"Error reading user Claude config: {ex.Message}");
            }
        }

        /// <summary>
        /// Walks up from startDir (normalized) looking for a project entry with
        /// a UnityMCP registration. Stops at the first project entry found even
        /// if it lacks UnityMCP (a configured project boundary).
        /// </summary>
        private static JObject FindUnityServerFromWalk(Dictionary<string, JObject> normalizedProjects, string startDir)
        {
            string currentDir = startDir;
            while (!string.IsNullOrEmpty(currentDir))
            {
                if (normalizedProjects.TryGetValue(currentDir, out var projectConfig))
                {
                    var mcpServers = projectConfig?["mcpServers"] as JObject;
                    if (mcpServers != null)
                    {
                        foreach (var server in mcpServers.Properties())
                        {
                            if (string.Equals(server.Name, "UnityMCP", StringComparison.OrdinalIgnoreCase))
                            {
                                return server.Value as JObject;
                            }
                        }
                    }
                    // Found the project but no UnityMCP - don't continue walking up
                    return null;
                }

                // Move up one directory
                int lastSlash = currentDir.LastIndexOf('/');
                if (lastSlash <= 0)
                    break;
                currentDir = currentDir.Substring(0, lastSlash);
            }
            return null;
        }

        /// <summary>
        /// For a linked git worktree, the main repo root parsed from the .git
        /// pointer file ("gitdir: &lt;root&gt;/.git/worktrees/&lt;name&gt;"),
        /// normalized. Null for a regular checkout (.git directory) or
        /// anything unparseable.
        /// </summary>
        private static string GetGitMainRepoRoot(string dir)
        {
            try
            {
                string gitPath = Path.Combine(dir, ".git");
                if (!File.Exists(gitPath)) return null;
                string line = File.ReadAllText(gitPath).Trim();
                if (!line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase)) return null;
                string gitDir = line.Substring("gitdir:".Length).Trim();
                if (!Path.IsPathRooted(gitDir)) gitDir = Path.Combine(dir, gitDir);
                gitDir = NormalizePath(Path.GetFullPath(gitDir));
                int i = gitDir.LastIndexOf("/.git/", StringComparison.OrdinalIgnoreCase);
                return i > 0 ? gitDir.Substring(0, i) : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Ranks a ~/.claude.json project entry for duplicate-key merging:
        /// 2 = has a UnityMCP registration, 1 = has other mcpServers, 0 = none.
        /// </summary>
        private static int RegistrationRank(JObject projectConfig)
        {
            if (!(projectConfig?["mcpServers"] is JObject servers)) return 0;
            foreach (var server in servers.Properties())
            {
                if (string.Equals(server.Name, "UnityMCP", StringComparison.OrdinalIgnoreCase))
                    return 2;
            }
            return servers.HasValues ? 1 : 0;
        }

        /// <summary>
        /// Normalizes a file path for comparison (handles forward/back slashes, trailing slashes).
        /// </summary>
        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            // Replace backslashes with forward slashes and remove trailing slashes
            return path.Replace('\\', '/').TrimEnd('/');
        }

        /// <summary>
        /// Extracts the package source from Claude Code JSON config.
        /// For stdio servers, this is in the args array after "--from".
        /// </summary>
        private static string ExtractPackageSourceFromConfig(JObject serverConfig)
        {
            if (serverConfig == null)
                return null;

            var args = serverConfig["args"] as JArray;
            if (args == null)
                return null;

            // Look for --from argument (either "--from VALUE" or "--from=VALUE" format)
            bool foundFrom = false;
            foreach (var arg in args)
            {
                string argStr = arg?.ToString();
                if (argStr == null)
                    continue;

                if (foundFrom)
                {
                    // This is the package source following --from
                    return argStr;
                }

                if (argStr == "--from")
                {
                    foundFrom = true;
                }
                else if (argStr.StartsWith("--from=", StringComparison.OrdinalIgnoreCase))
                {
                    // Handle --from=VALUE format
                    return argStr.Substring(7).Trim('"', '\'');
                }
            }

            return null;
        }
    }
}
