using System;
using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Windows.Components.ClientConfig;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Clients
{
    public class CodexConfigScopeTests : TransportPreferenceTestBase
    {
        private sealed class TestCodex : CodexConfigurator
        {
            protected override string ProjectPath { get; }
            public string DefaultProjectPath => base.ProjectPath;
            public TestCodex(string projectPath) => ProjectPath = projectPath;
        }

        private const string Unrelated = "# Keep this comment\nmodel = \"test\"\n";
        private const string Stdio = "[mcp_servers.unityMCP]\ncommand = \"custom\"\nargs = [\"serve\"]\n";
        private string _root, _user, _project;
        private readonly Dictionary<string, string> _previousSettings = new();
        private TestCodex _client;
        private bool? _previousLock;
        private string Http => $"[mcp_servers.unityMCP]\nurl = \"{HttpEndpointUtility.GetMcpRpcUrl()}\"\n";

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            _project = Path.Combine(_root, "project", ".codex", "config.toml");
            _user = Path.Combine(_root, "user", ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(_project));
            Directory.CreateDirectory(Path.GetDirectoryName(_user));
            foreach (string key in new[] { EditorPrefKeys.GitUrlOverride, EditorPrefKeys.HttpTransportScope,
                         EditorPrefKeys.HttpBaseUrl, EditorPrefKeys.HttpRemoteBaseUrl })
            {
                _previousSettings[key] = EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key) : null;
                EditorPrefs.DeleteKey(key);
            }
            // Missing project keys inherit the user's legacy settings.
            EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "local");
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8080");
            EditorPrefs.SetString(EditorPrefKeys.HttpRemoteBaseUrl, "");
            _previousLock = EditorPrefs.HasKey(EditorPrefKeys.LockCursorConfig)
                ? EditorPrefs.GetBool(EditorPrefKeys.LockCursorConfig) : (bool?)null;
            EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, false);
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorConfigurationCache.Instance.Refresh();
            _client = new TestCodex(_project);
            _client.Client.macConfigPath = _client.Client.windowsConfigPath = _client.Client.linuxConfigPath = _user;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var setting in _previousSettings)
            {
                if (setting.Value == null) EditorPrefs.DeleteKey(setting.Key);
                else EditorPrefs.SetString(setting.Key, setting.Value);
            }
            if (_previousLock.HasValue)
                EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, _previousLock.Value);
            else
                EditorPrefs.DeleteKey(EditorPrefKeys.LockCursorConfig);
            Directory.Delete(_root, true);
        }

        [Test]
        public void ClaudeWorkspaceOverrideDoesNotRedirectCodex()
        {
            const string key = EditorPrefKeys.ClientProjectDirOverride;
            string previous = EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key) : null;
            try
            {
                EditorPrefs.SetString(key, _root);
                var unityRoot = Path.GetDirectoryName(UnityEngine.Application.dataPath);
                Assert.AreEqual(Path.Combine(unityRoot, ".codex", "config.toml"), _client.DefaultProjectPath);
            }
            finally
            {
                if (previous == null) EditorPrefs.DeleteKey(key);
                else EditorPrefs.SetString(key, previous);
            }
        }

        [TestCase(null)]
        [TestCase(Stdio)]
        [TestCase("[mcp_servers.unityMCP]\nurl = \"/mcp\"\n")]
        public void MissingRemoteUrlCannotCreateOrReplaceUserRegistration(string existing)
        {
            EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "remote");
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            if (existing != null) File.WriteAllText(_user, existing);

            Assert.IsEmpty(HttpEndpointUtility.GetRemoteMcpRpcUrl());
            if (existing != Stdio) Assert.AreNotEqual(McpStatus.Configured, _client.CheckStatus(false));
            StringAssert.StartsWith("# error:", _client.GetManualSnippet());
            var error = Assert.Throws<InvalidOperationException>(() => _client.Configure());
            StringAssert.Contains("server URL", error.Message);
            if (existing == null) Assert.IsFalse(File.Exists(_user));
            else Assert.AreEqual(existing, File.ReadAllText(_user));
            Assert.IsFalse(File.Exists(_project));
        }

        [Test]
        public void ConfiguredRemoteUrlIsNormalizedOnceAndRecognized()
        {
            EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "remote");
            EditorPrefs.SetString(EditorPrefKeys.HttpRemoteBaseUrl, "https://example.org/unity/mcp/");
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();

            _client.Configure();

            Assert.IsTrue(CodexConfigHelper.TryParseCodexServer(File.ReadAllText(_user), out _, out _, out var url));
            Assert.AreEqual("https://example.org/unity/mcp", url);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus(false));
            Assert.AreEqual(ConfiguredTransport.HttpRemote, _client.ConfiguredTransport);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExistingRemoteHttpRegistrationRequiresExplicitOptIn(bool projectOwned)
        {
            const string key = EditorPrefKeys.AllowInsecureRemoteHttp;
            bool? previous = EditorPrefs.HasKey(key) ? EditorPrefs.GetBool(key) : (bool?)null;
            try
            {
                EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "remote");
                EditorPrefs.SetString(EditorPrefKeys.HttpRemoteBaseUrl, "http://example.org");
                EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
                EditorPrefs.SetBool(key, false);
                EditorConfigurationCache.Instance.Refresh();
                string project = projectOwned ? Http : Unrelated;
                string user = projectOwned ? Unrelated : Http;
                File.WriteAllText(_project, project);
                File.WriteAllText(_user, user);

                Assert.AreEqual(McpStatus.Error, _client.CheckStatus(false));
                Assert.AreEqual(ConfiguredTransport.Unknown, _client.ConfiguredTransport);
                StringAssert.Contains("HTTPS", _client.Client.configStatus);
                Assert.Throws<InvalidOperationException>(() => _client.Configure());
                Assert.AreEqual(project, File.ReadAllText(_project));
                Assert.AreEqual(user, File.ReadAllText(_user));

                EditorPrefs.SetBool(key, true);
                Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
                Assert.AreEqual(ConfiguredTransport.HttpRemote, _client.ConfiguredTransport);
                _client.Configure();
                Assert.AreEqual(project, File.ReadAllText(_project));
                Assert.AreEqual(user, File.ReadAllText(_user));
            }
            finally
            {
                if (previous.HasValue) EditorPrefs.SetBool(key, previous.Value);
                else EditorPrefs.DeleteKey(key);
            }
        }

        [Test]
        public void ExistingLocalHttpRegistrationNeedsNoRemoteOptIn()
        {
            EditorConfigurationCache.Instance.SetUseHttpTransport(true);
            string user = Http;
            File.WriteAllText(_user, user);

            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus(false));
            Assert.AreEqual(ConfiguredTransport.Http, _client.ConfiguredTransport);
            _client.Configure();
            Assert.AreEqual(user, File.ReadAllText(_user));
            Assert.IsFalse(File.Exists(_project));
        }

        [Test]
        public void ProjectHttpWinsWithoutAddingUserStdio()
        {
            File.WriteAllText(_project, Http);
            File.WriteAllText(_user, Unrelated);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            Assert.AreEqual(_project, _client.GetConfigPath());
            Assert.AreEqual(ConfiguredTransport.Http, _client.ConfiguredTransport);
            var summary = ClientConfigurationService.ConfigureDetectedClients(new[] { _client }, legacyMigration: false);
            Assert.AreEqual(0, summary.SuccessCount);
            Assert.AreEqual(1, summary.FailureCount);
            StringAssert.Contains(_project, summary.Messages[0]);
            Assert.AreEqual(Unrelated, File.ReadAllText(_user));
            Assert.AreEqual(Http, File.ReadAllText(_project));
        }

        [Test]
        public void UserRegistrationIsUsedWhenProjectHasOnlyUnrelatedSettings()
        {
            File.WriteAllText(_project, Unrelated);
            File.WriteAllText(_user, Http);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            Assert.AreEqual(_user, _client.GetConfigPath());
            Assert.AreEqual(Unrelated, File.ReadAllText(_project));
            Assert.AreEqual(Http, File.ReadAllText(_user));
        }

        [Test]
        public void ProjectTimeoutInheritsUserUrlWithoutRewritingEitherFile()
        {
            EditorConfigurationCache.Instance.SetUseHttpTransport(true);
            const string project = "[mcp_servers.unityMCP]\nstartup_timeout_sec = 120\n";
            File.WriteAllText(_project, project);
            File.WriteAllText(_user, Http);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            Assert.AreEqual(ConfiguredTransport.Http, _client.ConfiguredTransport);
            Assert.AreEqual(_user, _client.GetConfigPath());
            _client.Configure();
            Assert.AreEqual(project, File.ReadAllText(_project));
            Assert.AreEqual(Http, File.ReadAllText(_user));
        }

        [Test]
        public void ProjectTimeoutAllowsAnExplicitUserTransportChange()
        {
            const string project = "[mcp_servers.unityMCP]\nstartup_timeout_sec = 120\nenabled = false\n";
            File.WriteAllText(_project, project);
            File.WriteAllText(_user, Stdio);
            EditorConfigurationCache.Instance.SetUseHttpTransport(true);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            Assert.AreEqual(Stdio, File.ReadAllText(_user));

            McpClientConfigSection.ApplyManualConfiguration(_client);
            Assert.IsTrue(CodexConfigHelper.TryParseCodexServer(File.ReadAllText(_user), out _, out _, out var url));
            Assert.AreEqual(HttpEndpointUtility.GetMcpRpcUrl(), url);
            Assert.AreEqual(project, File.ReadAllText(_project));
        }

        [TestCase("command = \"custom\"", true)]
        [TestCase("cwd = \"/project\"", true)]
        [TestCase("http_headers = { X = \"value\" }", false)]
        public void ProjectTransportSettingsBlockIncompatibleWrites(string setting, bool switchToHttp)
        {
            string project = "[mcp_servers.unityMCP]\n" + setting + "\n";
            string user = switchToHttp ? Stdio : Http;
            File.WriteAllText(_project, project);
            File.WriteAllText(_user, user);
            EditorConfigurationCache.Instance.SetUseHttpTransport(switchToHttp);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            var error = Assert.Throws<InvalidOperationException>(() => _client.Configure());
            StringAssert.Contains(_project, error.Message);
            Assert.AreEqual(user, File.ReadAllText(_user));
            Assert.AreEqual(project, File.ReadAllText(_project));
        }

        [Test]
        public void ProjectArgsOverrideUserArgsAndInheritCommand()
        {
            const string project = "[mcp_servers.unityMCP]\nargs = [\"serve\"]\n";
            File.WriteAllText(_project, project);
            File.WriteAllText(_user, Generated);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            Assert.AreEqual(ConfiguredTransport.Stdio, _client.ConfiguredTransport);
            Assert.AreEqual(Generated, File.ReadAllText(_user));
            Assert.AreEqual(project, File.ReadAllText(_project));
        }

        [TestCase("env = { DEBUG = \"1\" }", true)]
        [TestCase("http_headers = { X = \"value\" }", false)]
        public void IncompatibleInheritedSettingsLeaveBothFilesUntouched(string setting, bool userHttp)
        {
            string project = "[mcp_servers.unityMCP]\n" + setting + "\n";
            string user = userHttp ? Http : Stdio;
            File.WriteAllText(_project, project);
            File.WriteAllText(_user, user);
            Assert.AreEqual(McpStatus.Error, _client.CheckStatus());
            Assert.Throws<InvalidOperationException>(() => _client.Configure());
            Assert.AreEqual(project, File.ReadAllText(_project));
            Assert.AreEqual(user, File.ReadAllText(_user));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MixedTransportsRequireManualResolution(bool projectHttp)
        {
            string project = projectHttp ? Http : Stdio;
            string user = projectHttp ? Stdio : Http;
            File.WriteAllText(_project, project);
            File.WriteAllText(_user, user);
            Assert.AreEqual(McpStatus.Error, _client.CheckStatus());
            Assert.AreEqual(ConfiguredTransport.Unknown, _client.ConfiguredTransport);
            StringAssert.Contains("unityMCP", _client.Client.configStatus);
            Assert.Throws<InvalidOperationException>(() => _client.Configure());
            Assert.AreEqual(user, File.ReadAllText(_user));
            Assert.AreEqual(project, File.ReadAllText(_project));
        }

        [Test]
        public void MissingRegistrationIsNeverCreatedByStatusChecks()
        {
            File.WriteAllText(_user, Unrelated);
            Assert.AreEqual(McpStatus.MissingConfig, _client.CheckStatus());
            Assert.AreEqual(Unrelated, File.ReadAllText(_user));
            Assert.IsFalse(File.Exists(_project));
            File.Delete(_user);
            Assert.AreEqual(McpStatus.NotConfigured, _client.CheckStatus());
            Assert.IsFalse(File.Exists(_user));
        }

        [Test]
        public void ProjectOnlyIsDetectedEvenWithoutUserDirectory()
        {
            Directory.Delete(Path.GetDirectoryName(_user));
            File.WriteAllText(_project, Http);
            Assert.IsTrue(_client.IsInstalled);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus(false));
            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(_user)));
        }

        [Test]
        public void LegacyMigrationSkipsCodexEvenWhenTheClientIsInstalled()
        {
            File.WriteAllText(_user, Unrelated);
            var summary = ClientConfigurationService.ConfigureDetectedClients(new[] { _client }, legacyMigration: true);
            Assert.AreEqual(1, summary.SkippedCount);
            Assert.AreEqual(Unrelated, File.ReadAllText(_user));
            Assert.IsFalse(File.Exists(_project));
        }

        [Test]
        public void LegacyEmbeddedLaunchRequiresManualMigration()
        {
            const string legacy = "[mcp_servers.unityMCP]\ncommand = \"uv\"\n" +
                "args = [\"run\", \"--directory\", \"/old/Server/src\", \"server.py\"]\n";
            File.WriteAllText(_user, legacy);
            var summary = ClientConfigurationService.ConfigureDetectedClients(new[] { _client }, legacyMigration: true);
            Assert.AreEqual(1, summary.FailureCount);
            Assert.AreEqual(0, summary.SuccessCount);
            StringAssert.Contains("Codex", summary.Messages[0]);
            StringAssert.Contains(_user, summary.Messages[0]);
            Assert.AreEqual(legacy, File.ReadAllText(_user));
            Assert.IsFalse(File.Exists(_project));
        }

        [TestCase(Unrelated)]
        [TestCase("[mcp_servers.unityMCP]\nstartup_timeout_sec = 120\n")]
        public void OnlyExplicitSetupCreatesAUserEntryWhenNoTransportExists(string project)
        {
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            File.WriteAllText(_project, project);
            File.WriteAllText(_user, Unrelated);
            Assert.AreEqual(McpStatus.MissingConfig, _client.CheckStatus());
            Assert.AreEqual(Unrelated, File.ReadAllText(_user));

            _client.Configure();
            string result = File.ReadAllText(_user);
            StringAssert.Contains("model = \"test\"", result);
            Assert.IsTrue(CodexConfigHelper.TryParseCodexServer(result, out _, out _, out var url));
            Assert.AreEqual(HttpEndpointUtility.GetMcpRpcUrl(), url);
            Assert.AreEqual(project, File.ReadAllText(_project));
        }

        private const string Generated = "[mcp_servers.unityMCP]\ncommand = \"uvx\"\nstartup_timeout_sec = 60\n" +
            "args = [\"--from\", \"mcpforunityserver==1.2.3\", \"mcp-for-unity\", \"--transport\", \"stdio\"]\n";

        [Test]
        public void SessionStdioOverrideDoesNotRewriteAUserLaunchAsHttp()
        {
            File.WriteAllText(_user, Generated);
            EditorConfigurationCache.Instance.SetUseHttpTransport(true);
            EditorConfigurationCache.Instance.PinStdioForSession();
            Assert.AreEqual(McpStatus.VersionMismatch, _client.CheckStatus());
            Assert.Throws<InvalidOperationException>(() => MCPServiceLocator.Client.ConfigureClient(_client));
            Assert.IsTrue(EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport));
            Assert.AreEqual(Generated, File.ReadAllText(_user));
        }

        [Test]
        public void StatusDoesNotActivateAnUnrecognizedCodexTable()
        {
            string ignored = Generated.Replace("mcp_servers", "mcpServers");
            File.WriteAllText(_user, ignored);
            Assert.AreEqual(McpStatus.MissingConfig, _client.CheckStatus());
            Assert.AreEqual(ignored, File.ReadAllText(_user));
        }

        [TestCase(null)]
        [TestCase("[mcp_servers.unityMCP]\nstartup_timeout_sec = 120\n")]
        public void GeneratedUserStdioCanRefreshOnlyWhenRequested(string project)
        {
            if (project != null) File.WriteAllText(_project, project);
            File.WriteAllText(_user, Generated);
            Assert.AreEqual(McpStatus.VersionMismatch, _client.CheckStatus(false));
            Assert.AreEqual(Generated, File.ReadAllText(_user));
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            Assert.IsTrue(CodexConfigHelper.TryParseCodexServer(File.ReadAllText(_user), out _, out var args));
            Assert.AreEqual(AssetPathUtility.GetMcpServerPackageSource(), McpConfigurationHelper.ExtractUvxUrl(args));
            if (project != null) Assert.AreEqual(project, File.ReadAllText(_project));
        }

        [Test]
        public void CustomLaunchSettingsAndProjectPinsArePreserved()
        {
            foreach (var contents in new[] {
                Stdio, Generated.Replace("uvx", "/company/uvx.sh"), Generated.Replace("uvx", "/company/uvx"),
                Generated.Replace("uvx", "my-runner"), Generated.Replace("stdio\"", "stdio\", \"--verbose\""),
                Generated + "env = { TOKEN = \"keep\" }\n", Generated + "enabled = false\n" })
            {
                File.WriteAllText(_user, contents);
                _client.CheckStatus();
                Assert.AreEqual(contents, File.ReadAllText(_user));
            }
            File.WriteAllText(_project, Generated);
            File.WriteAllText(_user, Unrelated);
            Assert.AreEqual(McpStatus.VersionMismatch, _client.CheckStatus());
            Assert.Throws<InvalidOperationException>(() => _client.Configure());
            Assert.AreEqual(Generated, File.ReadAllText(_project));
            Assert.AreEqual(Unrelated, File.ReadAllText(_user));
        }

        [Test]
        public void ConfigureButtonSwitchesUserTransportOnlyOnExplicitRequest()
        {
            File.WriteAllText(_user, Stdio);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            McpClientConfigSection.ApplyManualConfiguration(_client);
            Assert.AreEqual(Stdio, File.ReadAllText(_user));

            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            Assert.AreEqual(Stdio, File.ReadAllText(_user));

            McpClientConfigSection.ApplyManualConfiguration(_client);
            Assert.IsTrue(CodexConfigHelper.TryParseCodexServer(File.ReadAllText(_user), out _, out _, out var url));
            Assert.AreEqual(HttpEndpointUtility.GetMcpRpcUrl(), url);
            Assert.IsFalse(File.Exists(_project));
        }

        [Test]
        public void ACustomStdioCommandNeedsNoArguments()
        {
            string cmd = "[mcp_servers.unityMCP]\ncommand = \"custom\"\n";
            File.WriteAllText(_user, cmd);
            Assert.AreEqual(McpStatus.Configured, _client.CheckStatus());
            Assert.AreEqual(ConfiguredTransport.Stdio, _client.ConfiguredTransport);
            Assert.AreEqual(cmd, File.ReadAllText(_user));
        }

        [TestCase("[mcp_servers.unityMCP]\ncommand = 42\n")]
        [TestCase("[mcp_servers.unityMCP]\ncommand = true\n")]
        [TestCase("[mcp_servers.unityMCP]\nurl = 42\n")]
        [TestCase("[mcp_servers.unityMCP]\ncommand = \"custom\"\nargs = [\"serve\", 42]\n")]
        [TestCase("mcp_servers = 5\n")]
        [TestCase("[mcp_servers]\nunityMCP = false\n")]
        [TestCase("bad = [")]
        [TestCase("bad = { key = 1")]
        [TestCase("[mcp_servers.unityMCP]\ncommand = \"custom\"\nurl = \"http://localhost\"\n")]
        public void InvalidUserConfigIsNeverOverwritten(string contents)
        {
            File.WriteAllText(_user, contents);
            Assert.AreEqual(McpStatus.Error, _client.CheckStatus());
            Assert.Throws<InvalidOperationException>(() => _client.Configure());
            Assert.AreEqual(contents, File.ReadAllText(_user));
        }

        [TestCase("[mcp_servers.unityMCP\nbad")]
        [TestCase("[mcp_servers.unityMCP]\nargs = []\n")]
        public void UnreadableOrPartialProjectRegistrationCannotCauseUserWrite(string contents)
        {
            File.WriteAllText(_project, contents);
            File.WriteAllText(_user, Unrelated);
            Assert.AreEqual(McpStatus.Error, _client.CheckStatus());
            Assert.Throws<InvalidOperationException>(() => _client.Configure());
            Assert.AreEqual(Unrelated, File.ReadAllText(_user));
            Assert.AreEqual(contents, File.ReadAllText(_project));
        }
    }
}
