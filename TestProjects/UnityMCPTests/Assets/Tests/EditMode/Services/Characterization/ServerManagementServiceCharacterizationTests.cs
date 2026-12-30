using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Server;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Services.Characterization
{
    /// <summary>
    /// Characterization tests for ServerManagementService public interface.
    /// These tests lock down current behavior BEFORE refactoring to ensure
    /// no regressions during the decomposition into focused components.
    /// </summary>
    [TestFixture]
    public class ServerManagementServiceCharacterizationTests : TransportPreferenceTestBase
    {
        private ServerManagementService _service;
        private bool _savedUseHttpTransport;
        private string _savedHttpUrl;
        private string _savedHttpRemoteUrl;
        private string _savedHttpTransportScope;
        private bool _savedAllowLanHttpBind;
        private bool _savedAllowInsecureRemoteHttp;
        private bool _savedLaunchConfirmed;

        [SetUp]
        public void SetUp()
        {
            _service = new ServerManagementService();
            // Save current settings
            _savedLaunchConfirmed = EditorPrefs.GetBool(EditorPrefKeys.HttpServerLaunchConfirmed, false);
            _savedUseHttpTransport = EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport, true);
            _savedHttpUrl = EditorPrefs.GetString(EditorPrefKeys.HttpBaseUrl, string.Empty);
            _savedHttpRemoteUrl = EditorPrefs.GetString(EditorPrefKeys.HttpRemoteBaseUrl, string.Empty);
            _savedHttpTransportScope = EditorPrefs.GetString(EditorPrefKeys.HttpTransportScope, string.Empty);
            _savedAllowLanHttpBind = EditorPrefs.GetBool(EditorPrefKeys.AllowLanHttpBind, false);
            _savedAllowInsecureRemoteHttp = EditorPrefs.GetBool(EditorPrefKeys.AllowInsecureRemoteHttp, false);
        }

        [TearDown]
        public void TearDown()
        {
            // Restore settings
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, _savedUseHttpTransport);
            if (!string.IsNullOrEmpty(_savedHttpUrl))
            {
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, _savedHttpUrl);
            }
            else
            {
                EditorPrefs.DeleteKey(EditorPrefKeys.HttpBaseUrl);
            }
            if (!string.IsNullOrEmpty(_savedHttpRemoteUrl))
            {
                EditorPrefs.SetString(EditorPrefKeys.HttpRemoteBaseUrl, _savedHttpRemoteUrl);
            }
            else
            {
                EditorPrefs.DeleteKey(EditorPrefKeys.HttpRemoteBaseUrl);
            }
            if (!string.IsNullOrEmpty(_savedHttpTransportScope))
            {
                EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, _savedHttpTransportScope);
            }
            else
            {
                EditorPrefs.DeleteKey(EditorPrefKeys.HttpTransportScope);
            }
            EditorPrefs.SetBool(EditorPrefKeys.AllowLanHttpBind, _savedAllowLanHttpBind);
            EditorPrefs.SetBool(EditorPrefKeys.AllowInsecureRemoteHttp, _savedAllowInsecureRemoteHttp);
            EditorPrefs.SetBool(EditorPrefKeys.HttpServerLaunchConfirmed, _savedLaunchConfirmed);
            // Refresh cache to reflect restored values
            EditorConfigurationCache.Instance.Refresh();
        }

        #region StartLocalHttpServer First-Time-Confirm Gating

        // A fake launcher that records the headless launch request, then returns a harmless
        // no-op process (true / cmd exit) so Process.Start SUCCEEDS and exits immediately — no real
        // server starts, and (unlike a non-existent path) no exception + error dialog that would
        // block an interactive test run (Test Runner window / MCP bridge); -batchmode suppresses
        // dialogs, but interactive runs do not.
        private sealed class RecordingTerminalLauncher : ITerminalLauncher
        {
            public bool HeadlessCalled;
            public string LastCommand;
            public string LastLogPath;

            public System.Diagnostics.ProcessStartInfo CreateTerminalProcessStartInfo(string command)
            {
                return HarmlessNoOpStartInfo();
            }

            public System.Diagnostics.ProcessStartInfo CreateHeadlessProcessStartInfo(string command, string logFilePath)
            {
                HeadlessCalled = true;
                LastCommand = command;
                LastLogPath = logFilePath;
                return HarmlessNoOpStartInfo();
            }

            public string GetProjectRootPath()
            {
                return System.IO.Path.GetTempPath();
            }

            // A binary that always launches and exits 0 immediately, so Process.Start does not throw.
            private static System.Diagnostics.ProcessStartInfo HarmlessNoOpStartInfo()
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                if (Application.platform == RuntimePlatform.WindowsEditor)
                {
                    psi.FileName = "cmd.exe";
                    psi.Arguments = "/c exit";
                }
                else
                {
                    psi.FileName = System.IO.File.Exists("/usr/bin/true") ? "/usr/bin/true" : "/bin/true";
                }
                return psi;
            }
        }

        // A fake command builder that always yields a benign, valid command so StartLocalHttpServer
        // does not bail out before reaching the confirmation gate.
        private sealed class FakeCommandBuilder : IServerCommandBuilder
        {
            public bool TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error)
            {
                fileName = "uvx";
                arguments = "run mcp-for-unity";
                displayCommand = "uvx run mcp-for-unity";
                error = null;
                return true;
            }

            public string BuildUvPathFromUvx(string uvxPath) => uvxPath;
            public string GetPlatformSpecificPathPrepend() => string.Empty;
            public string QuoteIfNeeded(string input) =>
                (!string.IsNullOrEmpty(input) && input.Contains(" ")) ? "\"" + input + "\"" : input;
        }

        // A fake process detector that reports no listeners (so the "port in use" branch is skipped).
        private sealed class NoListenersProcessDetector : IProcessDetector
        {
            public bool LooksLikeMcpServerProcess(int pid) => false;
            public bool TryGetProcessCommandLine(int pid, out string argsLower) { argsLower = string.Empty; return false; }
            public System.Collections.Generic.List<int> GetListeningProcessIdsForPort(int port) => new System.Collections.Generic.List<int>();
            public int GetCurrentProcessId() => -1;
            public bool ProcessExists(int pid) => false;
            public string NormalizeForMatch(string input) => (input ?? string.Empty).Replace(" ", string.Empty).ToLowerInvariant();
        }

        private ServerManagementService BuildServiceWithFakeLauncher(RecordingTerminalLauncher launcher)
        {
            return new ServerManagementService(
                new NoListenersProcessDetector(),
                null,
                null,
                new FakeCommandBuilder(),
                launcher);
        }

        [Test]
        public void StartLocalHttpServer_AlreadyConfirmed_SkipsDialogAndLaunchesHeadless()
        {
            // Arrange - local URL + HTTP enabled + confirmation already given.
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:59998");
            EditorPrefs.SetBool(EditorPrefKeys.HttpServerLaunchConfirmed, true);
            EditorConfigurationCache.Instance.Refresh();

            var launcher = new RecordingTerminalLauncher();
            var service = BuildServiceWithFakeLauncher(launcher);

            // Act - non-quiet, but confirmed: must NOT show a dialog and must launch headless.
            // (The fake launcher aborts the real spawn, so the return value may be false; we assert on the launch attempt.)
            LogAssert.ignoreFailingMessages = true;
            try
            {
                service.StartLocalHttpServer(quiet: false);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            // Assert - the headless launch path was taken (gate passed without a dialog).
            Assert.IsTrue(launcher.HeadlessCalled, "Confirmed launch should reach the headless launcher without a dialog");
            StringAssert.Contains("uvx run mcp-for-unity", launcher.LastCommand,
                "The headless command should be the built server command");
        }

        [Test]
        public void StartLocalHttpServer_Quiet_BypassesDialogAndDoesNotSetConfirmedFlag()
        {
            // Arrange - local URL + HTTP enabled + NOT yet confirmed.
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:59997");
            EditorPrefs.SetBool(EditorPrefKeys.HttpServerLaunchConfirmed, false);
            EditorConfigurationCache.Instance.Refresh();

            var launcher = new RecordingTerminalLauncher();
            var service = BuildServiceWithFakeLauncher(launcher);

            // Act - quiet (auto-start) path must never show a dialog and must launch headless.
            LogAssert.ignoreFailingMessages = true;
            try
            {
                service.StartLocalHttpServer(quiet: true);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            // Assert
            Assert.IsTrue(launcher.HeadlessCalled, "Quiet launch should reach the headless launcher without a dialog");
            Assert.IsFalse(EditorPrefs.GetBool(EditorPrefKeys.HttpServerLaunchConfirmed, false),
                "Quiet auto-start must NOT set the first-time-confirm flag");
        }

        [Test]
        public void StartLocalHttpServer_LaunchesIntoPerPortLaunchLog()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:59996");
            EditorPrefs.SetBool(EditorPrefKeys.HttpServerLaunchConfirmed, true);
            EditorConfigurationCache.Instance.Refresh();

            var launcher = new RecordingTerminalLauncher();
            var service = BuildServiceWithFakeLauncher(launcher);

            // Act
            LogAssert.ignoreFailingMessages = true;
            try
            {
                service.StartLocalHttpServer(quiet: false);
            }
            finally
            {
                LogAssert.ignoreFailingMessages = false;
            }

            // Assert - the launch log path is the per-port server-launch log.
            Assert.IsTrue(launcher.HeadlessCalled, "Launch should reach the headless launcher");
            StringAssert.Contains("server-launch-59996.log", launcher.LastLogPath,
                "Headless launch should redirect output to the per-port launch log");
        }

        #endregion

        [TestCase("http://localhost:8080", true)]
        [TestCase("http://127.0.0.1:8080", true)]
        [TestCase("http://127.0.0.2:8080", true)]
        [TestCase("http://0.0.0.0:8080", true)]
        [TestCase("http://[::1]:8080", true)]
        [TestCase("http://[0:0:0:0:0:0:0:1]:8080", true)]
        [TestCase("http://example.com:8080", false)]
        [TestCase("", true)] // An empty preference falls back to the default loopback URL.
        public void IsLocalUrl_UsesConfiguredHost(string url, bool expected)
        {
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, url);
            Assert.AreEqual(expected, _service.IsLocalUrl());
        }

        [TestCase("http://localhost:8080", false, false, false)]
        [TestCase("http://localhost:8080", true, false, true)]
        [TestCase("http://remote.server.com:8080", true, false, false)]
        [TestCase("http://0.0.0.0:8080", true, false, false)]
        [TestCase("http://0.0.0.0:8080", true, true, true)]
        public void CanStartLocalServer_RespectsTransportAndBindPolicy(
            string url, bool useHttp, bool allowLan, bool expected)
        {
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, useHttp);
            EditorPrefs.SetBool(EditorPrefKeys.AllowLanHttpBind, allowLan);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, url);
            EditorConfigurationCache.Instance.Refresh();

            Assert.AreEqual(expected, _service.CanStartLocalServer());
        }

        #region HttpEndpointUtility Security Policy Tests

        [Test]
        public void SaveRemoteBaseUrl_WithoutScheme_DefaultsToHttps()
        {
            // Arrange
            EditorConfigurationCache.Instance.SetHttpTransportScope("remote");

            // Act
            HttpEndpointUtility.SaveRemoteBaseUrl("example.com:9000");
            string normalized = HttpEndpointUtility.GetRemoteBaseUrl();

            // Assert
            Assert.AreEqual("https://example.com:9000", normalized);
        }

        [Test]
        public void IsRemoteUrlAllowed_Http_DisallowedByDefault()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.AllowInsecureRemoteHttp, false);

            // Act
            bool allowed = HttpEndpointUtility.IsRemoteUrlAllowed("http://example.com:8080", out string error);

            // Assert
            Assert.IsFalse(allowed);
            Assert.IsNotNull(error);
            Assert.That(error, Does.Contain("HTTPS").IgnoreCase);
        }

        [Test]
        public void IsRemoteUrlAllowed_Http_AllowedWithOptIn()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.AllowInsecureRemoteHttp, true);

            // Act
            bool allowed = HttpEndpointUtility.IsRemoteUrlAllowed("http://example.com:8080", out string error);

            // Assert
            Assert.IsTrue(allowed);
            Assert.IsNull(error);
        }

        [Test]
        public void IsHttpLocalUrlAllowedForLaunch_ZeroBind_DisallowedByDefault()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.AllowLanHttpBind, false);

            // Act
            bool allowed = HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch("http://0.0.0.0:8080", out string error);

            // Assert
            Assert.IsFalse(allowed);
            Assert.IsNotNull(error);
            Assert.That(error, Does.Contain("disabled by default").IgnoreCase);
        }

        [Test]
        public void IsHttpLocalUrlAllowedForLaunch_ZeroBind_AllowedWithOptIn()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.AllowLanHttpBind, true);

            // Act
            bool allowed = HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch("http://0.0.0.0:8080", out string error);

            // Assert
            Assert.IsTrue(allowed);
            Assert.IsNull(error);
        }

        #endregion

        #region TryGetLocalHttpServerCommand Tests

        [Test]
        public void TryGetLocalHttpServerCommand_HttpDisabled_ReturnsFalseWithError()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _service.TryGetLocalHttpServerCommand(out string command, out string error);

            // Assert
            Assert.IsFalse(result, "Should return false when HTTP transport is disabled");
            Assert.IsNull(command, "Command should be null when failing");
            Assert.IsNotNull(error, "Error message should be provided");
            Assert.That(error, Does.Contain("HTTP").IgnoreCase, "Error should mention HTTP transport");
        }

        [Test]
        public void TryGetLocalHttpServerCommand_RemoteUrl_ReturnsFalseWithError()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://remote.server.com:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _service.TryGetLocalHttpServerCommand(out string command, out string error);

            // Assert
            Assert.IsFalse(result, "Should return false for remote URL");
            Assert.IsNull(command, "Command should be null when failing");
            Assert.IsNotNull(error, "Error message should be provided");
            Assert.That(error, Does.Contain("local").IgnoreCase, "Error should mention local address requirement");
        }

        [Test]
        public void TryGetLocalHttpServerCommand_LocalUrl_ReturnsCommandOrError()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _service.TryGetLocalHttpServerCommand(out string command, out string error);

            // Assert - Success depends on uvx availability
            if (result)
            {
                Assert.IsNotNull(command, "Command should be set on success");
                Assert.IsNull(error, "Error should be null on success");
                Assert.That(command, Does.Contain("uvx").Or.Contain("uv"), "Command should reference uvx/uv");
            }
            else
            {
                Assert.IsNotNull(error, "Error message should be provided on failure");
            }
        }

        #endregion

        #region IsLocalHttpServerReachable Tests

        [Test]
        public void IsLocalHttpServerReachable_NoServer_ReturnsFalse()
        {
            // Arrange - Use a port that's unlikely to have a server running
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:59999");

            // Act
            bool result = _service.IsLocalHttpServerReachable();

            // Assert
            Assert.IsFalse(result, "Should return false when no server is listening");
        }

        [Test]
        public void IsLocalHttpServerReachable_RemoteUrl_ReturnsFalse()
        {
            // Arrange
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://remote.server.com:8080");

            // Act
            bool result = _service.IsLocalHttpServerReachable();

            // Assert
            Assert.IsFalse(result, "Should return false for non-local URL without attempting connection");
        }

        [Test]
        public void IsLocalHttpServerReachable_DoesNotThrow()
        {
            Assert.DoesNotThrow(() =>
            {
                _service.IsLocalHttpServerReachable();
            }, "IsLocalHttpServerReachable should handle all error cases gracefully");
        }

        #endregion

        #region IsLocalHttpServerRunning Tests

        [Test]
        public void IsLocalHttpServerRunning_RemoteUrl_ReturnsFalse()
        {
            // Arrange
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://remote.server.com:8080");

            // Act
            bool result = _service.IsLocalHttpServerRunning();

            // Assert
            Assert.IsFalse(result, "Should return false for non-local URL");
        }

        [Test]
        public void IsLocalHttpServerRunning_DoesNotThrow()
        {
            Assert.DoesNotThrow(() =>
            {
                _service.IsLocalHttpServerRunning();
            }, "IsLocalHttpServerRunning should handle all detection strategies gracefully");
        }

        #endregion

        #region ClearUvxCache Tests

        [Test]
        public void ClearUvxCache_DoesNotThrow()
        {
            string lastLog = null;
            Application.LogCallback handler = (condition, stackTrace, type) =>
            {
                if (condition != null && condition.Contains("uv cache"))
                {
                    lastLog = condition;
                }
            };

            // Act & Assert - Should not throw even if uvx is not installed
            Assert.DoesNotThrow(() =>
            {
                LogAssert.ignoreFailingMessages = true;
                Application.logMessageReceived += handler;
                try
                {
                    _service.ClearUvxCache();
                }
                finally
                {
                    Application.logMessageReceived -= handler;
                    LogAssert.ignoreFailingMessages = false;
                }
            }, "ClearUvxCache should handle missing uvx gracefully");

            Assert.IsNotNull(lastLog, "Expected a uv cache log message.");
            StringAssert.Contains("uv cache", lastLog);
        }

        #endregion

        [Test]
        public void IsLocalUrl_HandlesRawInputsBeforePreferenceNormalization()
        {
            var method = typeof(ServerManagementService).GetMethod("IsLocalUrl",
                BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(string) }, null);
            Assert.IsNotNull(method);
            Assert.IsTrue((bool)method.Invoke(null, new object[] { "http://localhost:8080" }));
            Assert.IsFalse((bool)method.Invoke(null, new object[] { null }));
            Assert.IsFalse((bool)method.Invoke(null, new object[] { "" }));
        }

        [Test]
        public void BuildLocalProbeHosts_PreservesLoopbackFallbacks()
        {
            var method = typeof(ServerManagementService).GetMethod("BuildLocalProbeHosts",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method);
            var localhost = (IEnumerable<string>)method.Invoke(null, new object[] { "localhost" });
            CollectionAssert.IsSubsetOf(new[] { "localhost", "127.0.0.1", "::1" }, localhost);
            var empty = (IEnumerable<string>)method.Invoke(null, new object[] { "" });
            CollectionAssert.AreEqual(new[] { "127.0.0.1" }, empty);
        }
    }
}
