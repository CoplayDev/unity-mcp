using System;
using System.IO;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Windows.Components.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Clients
{
    /// <summary>
    /// Covers the regression where JsonFileMcpConfigurator.CheckStatus only recognized
    /// the "url" property and missed "serverUrl" (Antigravity/Windsurf) and "httpUrl"
    /// (Gemini CLI), so clients configured via HTTP looked unconfigured and got rewritten
    /// every startup by the auto-rewrite path.
    /// </summary>
    [TestFixture]
    public class CheckStatusUrlPropertyTests : TransportPreferenceTestBase
    {
        private string _tempDir;
        private bool? _previousLock;
        private string _previousSource;
        private string _previousScope;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "UnityMCPTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _previousLock = EditorPrefs.HasKey(EditorPrefKeys.LockCursorConfig)
                ? EditorPrefs.GetBool(EditorPrefKeys.LockCursorConfig) : (bool?)null;
            EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, false);
            _previousSource = EditorPrefs.HasKey(EditorPrefKeys.GitUrlOverride)
                ? EditorPrefs.GetString(EditorPrefKeys.GitUrlOverride) : null;
            EditorPrefs.DeleteKey(EditorPrefKeys.GitUrlOverride);
            _previousScope = EditorPrefs.HasKey(EditorPrefKeys.HttpTransportScope) ? EditorPrefs.GetString(EditorPrefKeys.HttpTransportScope) : null;
            EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "local");
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorConfigurationCache.Instance.Refresh();
        }

        [TearDown]
        public void TearDown()
        {
            if (_previousScope == null) EditorPrefs.DeleteKey(EditorPrefKeys.HttpTransportScope);
            else EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, _previousScope);
            if (_previousLock.HasValue) EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, _previousLock.Value);
            else EditorPrefs.DeleteKey(EditorPrefKeys.LockCursorConfig);
            if (_previousSource == null) EditorPrefs.DeleteKey(EditorPrefKeys.GitUrlOverride);
            else EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, _previousSource);
            try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
        }

        [Test]
        public void CheckStatus_DetectsHttp_WhenUrlProperty()
            => AssertHttpDetected("url");

        [Test]
        public void CheckStatus_DetectsHttp_WhenServerUrlProperty()
            => AssertHttpDetected("serverUrl");

        [Test]
        public void CheckStatus_DetectsHttp_WhenHttpUrlProperty()
            => AssertHttpDetected("httpUrl");

        [Test]
        public void HttpRefreshPreservesTheWholeConfig()
        {
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            var config = WithConfig(new GeminiCliConfigurator(),
                "{'theme':'dark','mcpServers':{'other':{'command':'keep'},'unityMCP':{'httpUrl':'http://old.invalid/mcp'}}}");

            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));

            var root = JObject.Parse(File.ReadAllText(config.GetConfigPath()));
            Assert.AreEqual("dark", (string)root["theme"]);
            Assert.AreEqual("keep", (string)root.SelectToken("mcpServers.other.command"));
            Assert.AreEqual(HttpEndpointUtility.GetMcpRpcUrl(), (string)root.SelectToken("mcpServers.unityMCP.httpUrl"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HttpRefreshDoesNotReplaceUserHeaders(bool current)
        {
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            var url = current ? HttpEndpointUtility.GetMcpRpcUrl() : "http://old.invalid/mcp";
            var json = "{'mcpServers':{'unityMCP':{'url':'" + url + "','headers':{'X-Tenant':'keep'}}}}";
            var config = WithConfig(new CursorConfigurator(), json);
            Assert.AreEqual(current ? McpStatus.Configured : McpStatus.IncorrectPath, config.CheckStatus(true));
            Assert.IsFalse(McpToolsSection.TryReconfigureClient(config));
            Assert.AreEqual(json, File.ReadAllText(config.GetConfigPath()));
        }

        [Test]
        public void ToolsRechecksTheHttpEntryAfterStatusChanges()
        {
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            var config = WithConfig(new EditingCursorConfigurator(),
                "{'mcpServers':{'unityMCP':{'url':'" + HttpEndpointUtility.GetMcpRpcUrl() + "'}}}");
            Assert.IsFalse(McpToolsSection.TryReconfigureClient(config));
            Assert.AreEqual(EditingCursorConfigurator.Edit, File.ReadAllText(config.GetConfigPath()));
        }

        private sealed class EditingCursorConfigurator : CursorConfigurator
        {
            internal const string Edit = "{'mcpServers':{'unityMCP':{'command':'wrapper'}}}";

            public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
            {
                var status = base.CheckStatus(attemptAutoRewrite);
                File.WriteAllText(GetConfigPath(), Edit);
                return status;
            }
        }

        // Prerelease packages expect "mcpforunityserver>=0.0.0a0". On Windows, Mono's
        // Path.GetFullPath throws on '>', so a correct stdio config read as VersionMismatch
        // and the auto-rewrite path rewrote it every startup.
        [Test]
        public void CheckStatus_Configured_WhenStdioUsesPrereleasePackageRange()
        {
            const string source = "mcpforunityserver>=0.0.0a0";
            EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, source);
            var config = DesktopWith("uvx",
                new JArray("--prerelease", "explicit", "--from", source, "mcp-for-unity", "--transport", "stdio"));
            Assert.IsTrue(config.HasManagedStdio());
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(attemptAutoRewrite: false));
        }

        private JsonFileMcpConfigurator WithConfig(JsonFileMcpConfigurator config, string json)
        {
            string path = Path.Combine(_tempDir, "client.json");
            config.Client.windowsConfigPath = config.Client.macConfigPath = config.Client.linuxConfigPath = path;
            File.WriteAllText(path, json);
            return config;
        }

        private JsonFileMcpConfigurator DesktopWith(string command, JArray args = null, bool customEnv = false)
        {
            var entry = new JObject { ["type"] = "stdio", ["command"] = command };
            if (args != null) entry["args"] = args;
            if (customEnv) entry["env"] = new JObject { ["CUSTOM"] = "keep" };
            var servers = new JObject { ["unityMCP"] = entry, ["other"] = new JObject { ["command"] = "keep" } };
            return WithConfig(new ClaudeDesktopConfigurator(), new JObject { ["mcpServers"] = servers }.ToString());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CheckStatus_PreservesManualStdioLauncher(bool rewrite)
        {
            var config = DesktopWith(@"C:\Users\Tester\.local\bin\mcp-for-unity.exe", new JArray("--transport", "stdio"));
            byte[] before = File.ReadAllBytes(config.GetConfigPath());

            var status = config.CheckStatus(attemptAutoRewrite: rewrite);

            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
            Assert.AreEqual(McpStatus.Configured, status);
            Assert.AreEqual(ConfiguredTransport.Stdio, config.ConfiguredTransport);
            Assert.IsFalse(config.HasManagedStdio());
            Assert.IsFalse(McpToolsSection.TryReconfigureClient(config));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
        }

        [Test]
        public void LegacyMigration_SkipsCustomLauncher_ButExplicitConfigureAllCanReplaceIt()
        {
            var config = DesktopWith("wrapper", customEnv: true);
            Assert.IsFalse(McpToolsSection.TryReconfigureClient(config));
            var before = File.ReadAllBytes(config.GetConfigPath());
            var result = ClientConfigurationService.ConfigureDetectedClients(new[] { config }, legacyMigration: true);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
            Assert.AreEqual(1, result.SkippedCount);

            var explicitResult = ClientConfigurationService.ConfigureDetectedClients(new[] { config }, legacyMigration: false);
            Assert.AreEqual(1, explicitResult.SuccessCount);
            var servers = JObject.Parse(File.ReadAllText(config.GetConfigPath()))["mcpServers"];
            Assert.AreNotEqual("wrapper", (string)servers["unityMCP"]["command"]);
            Assert.AreEqual("keep", (string)servers["other"]["command"]);
        }

        private const string OldGit = "git+https://github.com/CoplayDev/unity-mcp@v8.4.0#subdirectory=Server";
        private const string OldPin = "mcpforunityserver==0.0.1";

        [TestCase("uvx", "mcpforunityserver==", false)]
        [TestCase("uvx", "mcpforunityserver==9.*", false)]
        [TestCase("uvx", OldPin, true)]
        [TestCase("wrapper", OldPin, false)]
        [TestCase("uvx", "git+https://example.org/fork#subdirectory=Server", false)]
        public void CustomLaunchesArePreservedEvenWithPackageFlags(string command, string source, bool customEnv)
        {
            var config = DesktopWith(command, new JArray("--from", source, "mcp-for-unity", "--transport", "stdio"), customEnv);
            var before = File.ReadAllBytes(config.GetConfigPath());
            Assert.IsFalse(config.HasManagedStdio());
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
        }

        [TestCase(true, McpStatus.Configured)]
        [TestCase(false, McpStatus.Error)]
        public void AlternateUvxPathIsNeverRewritten(bool exists, McpStatus expected)
        {
            string path = Path.Combine(_tempDir, "uvx");
            if (exists) File.WriteAllText(path, "wrapper");
            var config = DesktopWith(path, new JArray("--from", OldPin, "mcp-for-unity", "--transport", "stdio"));
            var before = File.ReadAllBytes(config.GetConfigPath());
            Assert.IsFalse(config.HasManagedStdio());
            Assert.AreEqual(expected, config.CheckStatus(true));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
        }

        [TestCase(OldPin)]
        [TestCase("mcpforunityserver==9.4.0b20250203")]
        [TestCase(OldGit)]
        public void GeneratedStdio_UpdatesOnlyWhenRequested(string source)
        {
            var config = DesktopWith("uvx", new JArray("--from", source, "mcp-for-unity", "--transport", "stdio"));
            var before = File.ReadAllBytes(config.GetConfigPath());
            Assert.IsTrue(config.HasManagedStdio());
            Assert.AreEqual(McpStatus.VersionMismatch, config.CheckStatus(false));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));

            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));
            var args = JObject.Parse(File.ReadAllText(config.GetConfigPath())).SelectToken("mcpServers.unityMCP.args");
            Assert.AreEqual(AssetPathUtility.GetMcpServerPackageSource(), McpConfigurationHelper.ExtractUvxUrl(args.ToObject<string[]>()));
            Assert.IsTrue(McpToolsSection.TryReconfigureClient(config));
        }

        [Test]
        public void LegacyLaunchersAreStillRecognized()
        {
            Assert.IsTrue(DesktopWith("uv", new JArray("run", "--directory", "/old/UnityMCP/UnityMcpServer/src", "server.py")).HasManagedStdio());
            var shim = new JArray("/c", "uvx.exe", "--from", OldGit, "mcp-for-unity", "--transport", "stdio");
            Assert.IsTrue(DesktopWith("cmd.exe", shim).HasManagedStdio());
        }

        [Test]
        public void CustomServerPyIsNotAnEmbeddedLauncher()
        {
            var config = DesktopWith("uv", new JArray("run", "--directory", "/my/app", "server.py"));
            var before = File.ReadAllBytes(config.GetConfigPath());
            Assert.IsFalse(config.HasManagedStdio());
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
        }

        [TestCase(@"C:\tools\wrapper\cmd.exe", "['/c','uvx.exe','--from','mcpforunityserver==1.0.0','mcp-for-unity','--transport','stdio']")]
        [TestCase("/opt/wrappers/uv", "['run','--directory','/checkout/UnityMCP/UnityMcpServer/src','server.py']")]
        [TestCase("uv", "['run','--directory','/checkout/UnityMcpServer/src','server.py']")]
        [TestCase("wrapper", "['2026-01-01T00:00:00Z']")]
        public void CustomLegacyCommandsAndDateArgumentsArePreserved(string command, string args)
        {
            string json = "{'mcpServers':{'unityMCP':{'command':" + Newtonsoft.Json.JsonConvert.ToString(command)
                + ",'args':" + args + "}}}";
            var config = WithConfig(new ClaudeDesktopConfigurator(), json);
            Assert.IsFalse(config.HasManagedStdio());
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));
            Assert.AreEqual(json, File.ReadAllText(config.GetConfigPath()));
        }

        [TestCase("{}")]
        [TestCase("{'command':'uvx','url':null,'serverUrl':'http://localhost:8080/mcp'}")]
        [TestCase("{'command':'uvx','url':'','httpUrl':'http://localhost:8080/mcp'}")]
        [TestCase("{'args':['serve']}")]
        [TestCase("{'command':'wrapper','args':[123]}")]
        [TestCase("{'command':'wrapper','args':'serve'}")]
        [TestCase("{'command':'wrapper','type':'http'}")]
        [TestCase("{'command':'wrapper','url':'http://localhost:8080/mcp'}")]
        public void InvalidLaunchIsNotRewritten(string entry)
        {
            var before = "{'mcpServers':{'unityMCP':" + entry + "}}";
            var config = WithConfig(new ClaudeDesktopConfigurator(), before);
            Assert.AreEqual(McpStatus.Error, config.CheckStatus(true));
            Assert.IsFalse(config.HasManagedStdio());
            Assert.AreEqual(before, File.ReadAllText(config.GetConfigPath()));
        }

        [TestCase(true, "{'servers':{'unityMCP':{'command':'wrapper'}}}")]
        [TestCase(true, "{'mcp':{'servers':{'unityMCP':{'command':'wrapper'}}}}")]
        [TestCase(false, "{'mcp':{'unityMCP':{'command':'wrapper','type':'local'}}}")]
        public void CheckStatus_PreservesManualCommandInAlternateLayouts(bool vsCode, string json)
        {
            var config = WithConfig(vsCode ? new VSCodeConfigurator() : new KiloCodeConfigurator(), json);
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));
            Assert.AreEqual(ConfiguredTransport.Stdio, config.ConfiguredTransport);
            Assert.AreEqual(json, File.ReadAllText(config.GetConfigPath()));
        }

        [Test]
        public void CopilotCli_AcceptsLocalStdio()
        {
            const string json = "{'mcpServers':{'unityMCP':{'type':'local','command':'mcp-for-unity'}}}";
            var config = WithConfig(new CopilotCliConfigurator(), json);
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));
            Assert.AreEqual(ConfiguredTransport.Stdio, config.ConfiguredTransport);
            Assert.AreEqual(json, File.ReadAllText(config.GetConfigPath()));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Gemini_SwitchingToStdioClearsHttpUrl(bool mixed)
        {
            var prefix = mixed ? "'command':'uvx','type':'stdio'," : "";
            var json = "{'mcpServers':{'unityMCP':{" + prefix + "'httpUrl':'http://localhost:8080/mcp'}}}";
            var config = WithConfig(new GeminiCliConfigurator(), json);
            if (mixed)
            {
                Assert.AreEqual(McpStatus.Error, config.CheckStatus(true));
                StringAssert.Contains("Configure", config.Client.configStatus);
                Assert.AreEqual(json, File.ReadAllText(config.GetConfigPath()));
            }
            config.Configure();
            var root = JObject.Parse(File.ReadAllText(config.GetConfigPath()));
            Assert.IsNull(root.SelectToken("mcpServers.unityMCP.httpUrl"));
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(false));
            Assert.AreEqual(ConfiguredTransport.Stdio, config.ConfiguredTransport);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void StdioRefreshKeepsTransportAndExistingContainer(bool legacyMigration)
        {
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            var config = WithConfig(new VSCodeConfigurator(),
                "{'mcp':{'servers':{'unityMCP':{'command':'uvx','args':['--from','" + OldPin
                + "','mcp-for-unity','--transport','stdio'],'enabled':false}}}}");
            if (legacyMigration)
                ClientConfigurationService.ConfigureDetectedClients(new[] { config }, true);
            else
                config.CheckStatus(true);

            var root = JObject.Parse(File.ReadAllText(config.GetConfigPath()));
            Assert.IsNull(root["servers"], "Do not create a second VS Code registration.");
            var entry = root.SelectToken("mcp.servers.unityMCP");
            Assert.IsFalse((bool)entry["enabled"]);
            Assert.IsNull(entry["url"]);
            Assert.AreEqual(AssetPathUtility.GetMcpServerPackageSource(),
                McpConfigurationHelper.ExtractUvxUrl(entry["args"].ToObject<string[]>()));
            Assert.IsTrue(EditorConfigurationCache.Instance.UseHttpTransport);
            Assert.IsFalse(McpToolsSection.TryReconfigureClient(config));

            config.Configure();
            root = JObject.Parse(File.ReadAllText(config.GetConfigPath()));
            Assert.IsNull(root["servers"]);
            Assert.IsNotNull(root.SelectToken("mcp.servers.unityMCP.url"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LocalSourceChangeWarnsWithoutTakingOwnership(bool removeSource)
        {
            var source = Path.Combine(_tempDir, "Server");
            Directory.CreateDirectory(source);
            var config = DesktopWith("uvx", new JArray("--no-cache", "--refresh", "--from", source,
                "mcp-for-unity", "--transport", "stdio"));
            EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, source);
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));
            EditorPrefs.DeleteKey(EditorPrefKeys.GitUrlOverride);
            if (removeSource) Directory.Delete(source);
            var before = File.ReadAllBytes(config.GetConfigPath());
            Assert.AreEqual(McpStatus.VersionMismatch, config.CheckStatus(true));
            Assert.AreEqual("Configure", config.GetConfigureActionLabel());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
            config.Configure();
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(false));
        }

        [Test]
        public void CommentedKiloRegistrationIsNotReserializedOnUpdate()
        {
            string json = "// retain this comment\n{'mcp':{'unityMCP':{'type':'local','command':'uvx','args':"
                + "['--from','" + OldPin + "','mcp-for-unity','--transport','stdio']}}}";
            var config = WithConfig(new KiloCodeConfigurator(), json);
            Assert.AreEqual(McpStatus.VersionMismatch, config.CheckStatus(true));
            ClientConfigurationService.ConfigureDetectedClients(new[] { config }, true);
            Assert.AreEqual(json, File.ReadAllText(config.GetConfigPath()));
        }

        [Test]
        public void CurrentCommentedKiloConfigSurvivesBothMigrationsAndTools()
        {
            var config = WithConfig(new KiloCodeConfigurator(), "{}");
            config.Configure();
            string path = config.GetConfigPath();
            string json = "// my config\n" + File.ReadAllText(path);
            File.WriteAllText(path, json);
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            Assert.IsFalse(config.RefreshStdioIfNeeded());
            Assert.AreEqual(1, ClientConfigurationService.ConfigureDetectedClients(new[] { config }, true).SkippedCount);
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(true));
            Assert.IsFalse(McpToolsSection.TryReconfigureClient(config));
            Assert.AreEqual(json, File.ReadAllText(path));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BlockedToolsRefreshKeepsCurrentStatus(bool locked)
        {
            var config = DesktopWith("uvx");
            config.Configure();
            if (locked) EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, true);
            else File.AppendAllText(config.GetConfigPath(), "\n// Keep this comment");
            var before = File.ReadAllBytes(config.GetConfigPath());
            Assert.IsFalse(McpToolsSection.TryReconfigureClient(config));
            Assert.AreEqual(McpStatus.Configured, config.Status);
            Assert.AreEqual("Unregister", config.GetConfigureActionLabel());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
        }

        [Test]
        public void LockedStdioIsNotMigrated()
        {
            var config = DesktopWith("uvx", new JArray("--from", OldPin, "mcp-for-unity", "--transport", "stdio"));
            EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, true);
            var before = File.ReadAllBytes(config.GetConfigPath());
            Assert.IsFalse(config.RefreshStdioIfNeeded());
            Assert.AreEqual(McpStatus.VersionMismatch, config.CheckStatus(true));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
        }

        [Test]
        public void LegacyMigrationReportsBlockedEmbeddedLaunch()
        {
            var config = DesktopWith("uv", new JArray("run", "--directory", "/old/UnityMCP/UnityMcpServer/src", "server.py"));
            EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, true);
            var before = File.ReadAllBytes(config.GetConfigPath());
            var result = ClientConfigurationService.ConfigureDetectedClients(new[] { config }, legacyMigration: true);
            Assert.AreEqual(1, result.FailureCount);
            StringAssert.Contains(config.DisplayName, result.Messages[0]);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
        }

        [Test]
        public void InvalidOverrideIsNotReplacedWithSystemUvx()
        {
            const string key = EditorPrefKeys.UvxPathOverride;
            string previous = EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key) : null;
            try
            {
                string wrapper = Path.Combine(_tempDir, "uvx");
                File.WriteAllText(wrapper, "not an executable");
                EditorPrefs.SetString(key, wrapper);
                var config = DesktopWith(wrapper, new JArray("--from", OldPin, "mcp-for-unity", "--transport", "stdio"));
                var before = File.ReadAllBytes(config.GetConfigPath());
                Assert.AreEqual(McpStatus.Error, config.CheckStatus(true));
                Assert.Throws<InvalidDataException>(() => config.RefreshStdioIfNeeded());
                EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, OldPin);
                Assert.Throws<InvalidDataException>(() => McpToolsSection.TryReconfigureClient(config));
                CollectionAssert.AreEqual(before, File.ReadAllBytes(config.GetConfigPath()));
            }
            finally
            {
                if (previous == null) EditorPrefs.DeleteKey(key);
                else EditorPrefs.SetString(key, previous);
            }
        }

        [Test]
        public void UpgradeCanDropOfflineWhenTheSourceHasNotChanged()
        {
            const string key = EditorPrefKeys.DevModeForceServerRefresh;
            bool? previous = EditorPrefs.HasKey(key) ? EditorPrefs.GetBool(key) : (bool?)null;
            try
            {
                EditorPrefs.SetBool(key, true);
                EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, OldPin);
                var config = DesktopWith("uvx", new JArray("--offline", "--from", OldPin, "mcp-for-unity", "--transport", "stdio"));
                Assert.AreEqual(McpStatus.Configured, config.CheckStatus(false));
                Assert.IsTrue(config.RefreshStdioIfNeeded());
                StringAssert.DoesNotContain("--offline", File.ReadAllText(config.GetConfigPath()));
                Assert.AreEqual(ConfiguredTransport.Stdio, config.ConfiguredTransport);
            }
            finally
            {
                if (previous.HasValue) EditorPrefs.SetBool(key, previous.Value);
                else EditorPrefs.DeleteKey(key);
            }
        }

        [Test]
        public void RefreshDoesNotOverwriteAnInterveningEdit()
        {
            string path = Path.Combine(_tempDir, "client.json");
            const string edit = "{'mcpServers':{'other':{'command':'keep'}}}";
            File.WriteAllText(path, edit);
            Assert.IsFalse(McpConfigurationHelper.TryWriteJsonConfig(path, "{}", new JObject()));
            Assert.AreEqual(edit, File.ReadAllText(path));
        }

        [Test]
        public void ConfigureDoesNotDiscardAnUnfinishedFile()
        {
            const string json = "{'mcpServers':{'other':{'command':'keep'},";
            var config = WithConfig(new ClaudeDesktopConfigurator(), json);
            Assert.AreEqual(McpStatus.Error, config.CheckStatus(true));
            Assert.Throws<InvalidOperationException>(() => config.Configure());
            Assert.AreEqual(json, File.ReadAllText(config.GetConfigPath()));
        }

        [Test]
        public void MissingEmbeddedPackageCacheServerOffersManualRepair()
        {
            string src = Path.Combine(_tempDir, "Library/PackageCache/com.coplaydev.unity-mcp@abc123/UnityMcpServer~/src");
            var config = DesktopWith("uv", new JArray("run", "--directory", src, "server.py"));
            string before = File.ReadAllText(config.GetConfigPath());
            Assert.AreEqual(McpStatus.VersionMismatch, config.CheckStatus(true));
            Assert.AreEqual("Configure", config.GetConfigureActionLabel());
            Assert.AreEqual(before, File.ReadAllText(config.GetConfigPath()));
        }

        private void AssertHttpDetected(string urlProperty)
        {
            string configPath = Path.Combine(_tempDir, $"{urlProperty}.json");
            File.WriteAllText(configPath,
                "{\"mcpServers\":{\"unityMCP\":{\"" + urlProperty + "\":\"http://localhost:65535/mcp\"}}}");

            var client = new McpClient
            {
                name = "Fake",
                windowsConfigPath = configPath,
                macConfigPath = configPath,
                linuxConfigPath = configPath,
                HttpUrlProperty = urlProperty,
            };
            var configurator = new FakeJsonConfigurator(client);

            configurator.CheckStatus(attemptAutoRewrite: false);

            Assert.AreNotEqual(ConfiguredTransport.Unknown, client.configuredTransport,
                $"CheckStatus must recognize the '{urlProperty}' property as an HTTP URL");
            Assert.That(
                client.configuredTransport == ConfiguredTransport.Http
                    || client.configuredTransport == ConfiguredTransport.HttpRemote,
                $"Expected HTTP/HttpRemote transport for '{urlProperty}', got {client.configuredTransport}");
        }

        private sealed class FakeJsonConfigurator : JsonFileMcpConfigurator
        {
            public FakeJsonConfigurator(McpClient client) : base(client) { }
        }
    }
}
