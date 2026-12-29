using System.IO;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Windows;
using MCPForUnity.Editor.Windows.Components.Tools;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
    [TestFixture]
    public class ConfigureDetectedClientsTests : TransportPreferenceTestBase
    {
        private sealed class TestClaude : ClaudeCodeConfigurator
        {
            public bool Installed = true;
            public McpStatus ReportedStatus;
            public int RegisterCalls;
            public bool Unregistered;
            public bool PublishConfiguredAfterCheck;
            public override bool IsInstalled => Installed;

            public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
            {
                Assert.IsFalse(attemptAutoRewrite);
                Client.SetStatus(ReportedStatus);
                // Simulate an older window check publishing its result before the write.
                if (PublishConfiguredAfterCheck) Client.SetStatus(McpStatus.Configured);
                return ReportedStatus;
            }

            internal override void Register() => RegisterCalls++;

            public override void Unregister() => Unregistered = true;
        }

        private string _previousSource;

        [SetUp]
        public void SetUp()
        {
            // Prevent build cleanup in a developer's local server checkout.
            var key = EditorPrefKeys.GitUrlOverride;
            _previousSource = EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key) : null;
            EditorPrefs.DeleteKey(key);
        }

        [TearDown]
        public void TearDown()
        {
            if (_previousSource != null) EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, _previousSource);
        }

        [Test]
        public void LegacyMigration_LeavesCustomOpenCodeAndOpenClawEntriesAlone()
        {
            string path = Path.GetTempFileName();
            try
            {
                foreach (var client in new MCPForUnity.Editor.Clients.McpClientConfiguratorBase[]
                         { new OpenCodeConfigurator(), new OpenClawConfigurator() })
                {
                    client.Client.windowsConfigPath = client.Client.macConfigPath = client.Client.linuxConfigPath = path;
                    Assert.AreEqual(path, client.GetConfigPath());
                    File.WriteAllText(path, "{}");
                    var summary = ClientConfigurationService.ConfigureDetectedClients(new[] { client }, legacyMigration: true);
                    Assert.AreEqual(1, summary.SkippedCount);
                    Assert.AreEqual("{}", File.ReadAllText(path));
                }
            }
            finally { File.Delete(path); }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BatchConfiguration_PreservesConfiguredClaudeAndRepairsMismatches(bool legacyMigration)
        {
            var configured = new TestClaude { ReportedStatus = McpStatus.Configured };
            var mismatch = new TestClaude { ReportedStatus = McpStatus.VersionMismatch };
            var missing = new TestClaude { Installed = false };

            var summary = ClientConfigurationService.ConfigureDetectedClients(
                new[] { configured, mismatch, missing }, legacyMigration);

            Assert.IsFalse(configured.Unregistered);
            Assert.AreEqual(0, configured.RegisterCalls);
            Assert.AreEqual(1, mismatch.RegisterCalls);
            Assert.AreEqual(0, missing.RegisterCalls);
            Assert.AreEqual(1, summary.SuccessCount);
            Assert.AreEqual(2, summary.SkippedCount);
            Assert.AreEqual(0, summary.FailureCount);
        }

        [TestCase(true, McpStatus.Error, 0)]
        [TestCase(false, McpStatus.Error, 1)]
        [TestCase(true, McpStatus.NotConfigured, 0)]
        [TestCase(false, McpStatus.NotConfigured, 1)]
        [TestCase(true, McpStatus.IncorrectPath, 0)]
        [TestCase(false, McpStatus.IncorrectPath, 1)]
        public void OnlyExplicitSetupReplacesMissingOrStaleClaudeHttpEntries(
            bool legacyMigration, McpStatus status, int expectedCalls)
        {
            var claude = new TestClaude { ReportedStatus = status };

            var summary = ClientConfigurationService.ConfigureDetectedClients(new[] { claude }, legacyMigration);

            Assert.AreEqual(expectedCalls, claude.RegisterCalls);
            Assert.AreEqual(expectedCalls, summary.SuccessCount);
            Assert.AreEqual(1 - expectedCalls, summary.SkippedCount);
        }

        [TestCase(8080, false, "ignored", false, McpStatus.Configured)]
        [TestCase(8081, false, "", false, McpStatus.IncorrectPath)]
        [TestCase(8081, false, "", true, McpStatus.Configured)]
        [TestCase(8080, true, "current", false, McpStatus.Configured)]
        [TestCase(8080, true, "current", false, McpStatus.Error, "mcp", false)]
        [TestCase(8080, true, "previous", false, McpStatus.IncorrectPath)]
        [TestCase(8080, true, "current", false, McpStatus.IncorrectPath, "MCP")]
        public void ClaudeHttpStatus_ChecksOnlyTheCurrentWorkspaceAndScope(
            int port, bool remote, string header, bool projectOverride, McpStatus expected, string path = "mcp", bool allowHttp = true)
        {
            string project = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                string dir = Directory.CreateDirectory(Path.Combine(project, ".claude")).FullName;
                File.WriteAllText(Path.Combine(dir, "mcp.json"),
                    "{'mcpServers':{'UnityMCP':{'type':'http','url':'http://127.0.0.1:" + port +
                    "/" + path + "','headers':{'x-api-key':'" + header + "'}}}}");

                var claude = new ClaudeCodeConfigurator();
                var status = claude.CheckStatusWithProjectDir(project, true, "fixture-claude",
                    UnityEngine.Application.platform, remote, "mcpforunityserver",
                    "http://127.0.0.1:8080/mcp", "current", allowHttp, false, projectOverride);
                Assert.AreEqual(expected, status);
            }
            finally
            {
                if (Directory.Exists(project)) Directory.Delete(project, true);
            }
        }

        [TestCase("/mcp")]
        [TestCase("file:///mcp")]
        [TestCase("")]
        public void ClaudeRegistration_RejectsInvalidHttpEndpointsBeforeCleanup(string url)
        {
            Assert.Throws<System.InvalidOperationException>(() =>
                ClaudeCodeConfigurator.BuildHttpRegistrationArgs(url, null, true, false, "claude"));
        }

        [TestCase("http://127.0.0.1:8080/mcp", null, "")]
        [TestCase("https://example.org/mcp", "current", " --header \"X-API-Key: current\"")]
        public void ClaudeRegistration_PreservesHttpCommandAndOptionalHeader(string url, string key, string header)
        {
            Assert.AreEqual($"mcp add --scope local --transport http UnityMCP \"{url}\"{header}",
                ClaudeCodeConfigurator.BuildHttpRegistrationArgs(url, key, key != null, false, "claude"));
        }

        [Test]
        public void ClaudeRegistration_EncodesSpacesAndQuotesAsOneEndpoint()
        {
            var args = ClaudeCodeConfigurator.BuildHttpRegistrationArgs(
                "https://example.org/my path/a\"b/mcp", null, true, false, "claude");
            Assert.AreEqual("mcp add --scope local --transport http UnityMCP \"https://example.org/my%20path/a%22b/mcp\"", args);
        }

        [Test]
        public void ClaudeRegistration_RemoteHttpRequiresExplicitOptIn()
        {
            const string url = "http://example.org/mcp";
            Assert.Throws<System.InvalidOperationException>(() =>
                ClaudeCodeConfigurator.BuildHttpRegistrationArgs(url, null, true, false, "claude"));
            Assert.DoesNotThrow(() =>
                ClaudeCodeConfigurator.BuildHttpRegistrationArgs(url, null, true, true, "claude"));
        }

        [Test]
        public void ClaudeRegistration_PreservesLiteralCharactersOnlyForRemoteHeaders()
        {
            const string url = "https://example.org/mcp";
            const string sample = "synthetic-$`!";
            string remote = ClaudeCodeConfigurator.BuildHttpRegistrationArgs(url, sample, true, false, "claude");
            string local = ClaudeCodeConfigurator.BuildHttpRegistrationArgs(url, sample, false, false, "claude");
            Assert.IsTrue(remote.EndsWith($" --header \"X-API-Key: {sample}\"", System.StringComparison.Ordinal));
            Assert.IsFalse(local.Contains("--header"));
        }

        [TestCase(McpStatus.Configured, 0)]
        [TestCase(McpStatus.Error, 1)]
        [TestCase(McpStatus.IncorrectPath, 1)]
        public void SetupWizard_RechecksCachedClaudeBeforeConfiguring(McpStatus current, int expectedCalls)
        {
            var claude = new TestClaude { ReportedStatus = current };
            claude.Client.SetStatus(McpStatus.Configured);

            MCPSetupWindow.ConfigureSelectedClient(claude);

            Assert.IsFalse(claude.Unregistered);
            Assert.AreEqual(expectedCalls, claude.RegisterCalls);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SetupNeverTogglesOffARegistrationAfterAConcurrentStatusUpdate(bool wizard)
        {
            var claude = new TestClaude { ReportedStatus = McpStatus.IncorrectPath, PublishConfiguredAfterCheck = true };
            if (wizard) MCPSetupWindow.ConfigureSelectedClient(claude);
            else ClientConfigurationService.ConfigureDetectedClients(new[] { claude }, legacyMigration: false);

            Assert.IsFalse(claude.Unregistered);
            Assert.AreEqual(1, claude.RegisterCalls);
        }

        [TestCase(McpStatus.IncorrectPath, ConfiguredTransport.HttpRemote, true)]
        [TestCase(McpStatus.IncorrectPath, ConfiguredTransport.Http, true)]
        [TestCase(McpStatus.IncorrectPath, ConfiguredTransport.Stdio, false)]
        [TestCase(McpStatus.NotConfigured, ConfiguredTransport.Unknown, false)]
        [TestCase(McpStatus.Error, ConfiguredTransport.HttpRemote, false)]
        public void Reconfigure_RepairsOnlyExistingStaleClaudeHttpEntries(
            McpStatus status, ConfiguredTransport transport, bool expected)
        {
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
            var claude = new TestClaude { ReportedStatus = status };
            claude.Client.configuredTransport = transport;
            Assert.AreEqual(expected, McpToolsSection.TryReconfigureClient(claude));
            Assert.AreEqual(expected ? 1 : 0, claude.RegisterCalls);
            Assert.IsFalse(claude.Unregistered);
        }

        [Test]
        public void Reconfigure_RegistersOnceWithoutTogglingOffFirst()
        {
            var claude = new TestClaude { ReportedStatus = McpStatus.Configured };
            Assert.IsTrue(McpToolsSection.TryReconfigureClient(claude));
            Assert.IsFalse(claude.Unregistered);
            Assert.AreEqual(1, claude.RegisterCalls);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LocalStdioSetup_CleansStaleBuildBeforeRegistering(bool wizard)
        {
            string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var stale = Directory.CreateDirectory(Path.Combine(root, "build")).FullName;
            try
            {
                EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, root);
                EditorConfigurationCache.Instance.SetUseHttpTransport(false);
                var claude = new TestClaude { ReportedStatus = wizard ? McpStatus.NotConfigured : McpStatus.Configured };
                if (wizard) MCPSetupWindow.ConfigureSelectedClient(claude);
                else McpToolsSection.TryReconfigureClient(claude);
                Assert.IsFalse(Directory.Exists(stale));
                Assert.AreEqual(1, claude.RegisterCalls);
            }
            finally
            {
                EditorPrefs.DeleteKey(EditorPrefKeys.GitUrlOverride);
                Directory.Delete(root, true);
            }
        }

        [Test]
        public void ManualConfigure_StillUnregistersConfiguredClaude()
        {
            var configured = new TestClaude { ReportedStatus = McpStatus.Configured };
            configured.CheckStatus(false);
            configured.Configure();
            Assert.IsTrue(configured.Unregistered);
        }
    }
}
