using System;
using System.Net;
using MCPForUnity.Editor.Helpers;
using System.Net.Sockets;
using NUnit.Framework;
using MCPForUnity.Editor.Services;
using UnityEngine;

namespace MCPForUnityTests.Editor.Services
{
    [TestFixture]
    public class McpEditorShutdownCleanupTests
    {
        [Test]
        public void ShouldRunCleanup_InteractiveEditor_RunsCleanup()
        {
            Assert.IsTrue(McpEditorShutdownCleanup.ShouldRunCleanup(isBatchMode: false, allowBatchEnv: null));
        }

        [Test]
        public void ShouldRunCleanup_BatchWithoutOverride_IsNoOp()
        {
            // Regression for #1196/#1010: a -batchmode/CI instance must not stop the
            // interactive editor's server resolved via the global pidfile+port handshake.
            Assert.IsFalse(McpEditorShutdownCleanup.ShouldRunCleanup(isBatchMode: true, allowBatchEnv: null));
        }

        [Test]
        public void ShouldRunCleanup_BatchWithBlankOverride_IsNoOp()
        {
            // Whitespace is treated as unset, mirroring string.IsNullOrWhiteSpace in the sibling guards.
            Assert.IsFalse(McpEditorShutdownCleanup.ShouldRunCleanup(isBatchMode: true, allowBatchEnv: ""));
            Assert.IsFalse(McpEditorShutdownCleanup.ShouldRunCleanup(isBatchMode: true, allowBatchEnv: "   "));
        }

        [Test]
        public void ShouldRunCleanup_BatchWithOverride_RunsCleanup()
        {
            Assert.IsTrue(McpEditorShutdownCleanup.ShouldRunCleanup(isBatchMode: true, allowBatchEnv: "1"));
        }

        [Test]
        public void ShouldRunCleanup_Parameterless_MatchesEnvironment()
        {
            // Proves the wiring to Application.isBatchMode / UNITY_MCP_ALLOW_BATCH is correct
            // without assuming how this test run was launched (GUI Test Runner vs -batchmode CI).
            bool expected = !Application.isBatchMode
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH"));
            Assert.AreEqual(expected, McpEditorShutdownCleanup.ShouldRunCleanup());
        }

        [TestCase("http://0.0.0.0:8080", "http://127.0.0.1:8080/")]
        [TestCase("http://[::]:8080", "http://[::1]:8080/")]
        [TestCase("http://localhost:8080/mcp?q=foo#bar", "http://localhost:8080/")]
        [TestCase("https://127.0.0.1:8080", "https://127.0.0.1:8080/")]
        [TestCase("ftp://127.0.0.1:8080", null)]
        [TestCase("https://example.org:8080", null)]
        [TestCase("http://192.0.2.1:8080", null)]
        [TestCase("http://user@localhost:8080", null)]
        [TestCase("not a url", null)]
        [TestCase(null, null)]
        public void LifecycleRequestsOnlyUseLocalOrigins(string url, string expected)
        {
            Assert.AreEqual(expected, HttpEndpointUtility.GetLocalOrigin(url)?.AbsoluteUri);
        }

        [Test]
        public void UnresponsiveServerCannotBlockEditorQuit()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                Assert.IsFalse(ServerManagementService.NotifyQuit(
                    new Uri($"http://127.0.0.1:{port}"), "token", "aaaa", "s1"));
                Assert.Less(elapsed.ElapsedMilliseconds, 3000);
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
