using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Windows;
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
            public int ConfigureCalls;
            public bool Unregistered;
            public override bool IsInstalled => Installed;

            public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
            {
                Assert.IsFalse(attemptAutoRewrite);
                Client.SetStatus(ReportedStatus);
                return Status;
            }

            public override void Configure()
            {
                ConfigureCalls++;
                if (Status == McpStatus.Configured)
                    base.Configure();
            }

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
            Assert.AreEqual(0, configured.ConfigureCalls);
            Assert.AreEqual(1, mismatch.ConfigureCalls);
            Assert.AreEqual(0, missing.ConfigureCalls);
            Assert.AreEqual(1, summary.SuccessCount);
            Assert.AreEqual(2, summary.SkippedCount);
            Assert.AreEqual(0, summary.FailureCount);
        }

        [TestCase(true, 0)]
        [TestCase(false, 1)]
        public void OnlyExplicitSetupRegistersAnUndetectedClaudeEntry(bool legacyMigration, int expectedCalls)
        {
            var claude = new TestClaude { ReportedStatus = McpStatus.NotConfigured };

            var summary = ClientConfigurationService.ConfigureDetectedClients(new[] { claude }, legacyMigration);

            Assert.AreEqual(expectedCalls, claude.ConfigureCalls);
            Assert.AreEqual(expectedCalls, summary.SuccessCount);
            Assert.AreEqual(1 - expectedCalls, summary.SkippedCount);
        }

        [TestCase(McpStatus.Configured, 0)]
        [TestCase(McpStatus.Error, 1)]
        public void SetupWizard_RechecksCachedClaudeBeforeConfiguring(McpStatus current, int expectedCalls)
        {
            var claude = new TestClaude { ReportedStatus = current };
            claude.Client.SetStatus(McpStatus.Configured);

            MCPSetupWindow.ConfigureSelectedClient(claude);

            Assert.IsFalse(claude.Unregistered);
            Assert.AreEqual(expectedCalls, claude.ConfigureCalls);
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
