using System;
using System.IO;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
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
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorConfigurationCache.Instance.Refresh();
        }

        [TearDown]
        public void TearDown()
        {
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
        }

        [Test]
        public void LegacyMigration_SkipsCustomLauncher_ButExplicitConfigureAllCanReplaceIt()
        {
            var config = DesktopWith("wrapper");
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

        [Test]
        public void Gemini_SwitchingToStdioClearsHttpUrl()
        {
            var config = WithConfig(new GeminiCliConfigurator(),
                "{'mcpServers':{'unityMCP':{'httpUrl':'http://localhost:8080/mcp'}}}");
            config.Configure();
            var root = JObject.Parse(File.ReadAllText(config.GetConfigPath()));
            Assert.IsNull(root.SelectToken("mcpServers.unityMCP.httpUrl"));
            Assert.AreEqual(McpStatus.Configured, config.CheckStatus(false));
            Assert.AreEqual(ConfiguredTransport.Stdio, config.ConfiguredTransport);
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
