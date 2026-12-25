using System;
using System.Net;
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

        [Test]
        public void BuildInstancesUrl_UsesManagedServerPort()
        {
            // The probe must hit the server StopManagedLocalHttpServer stops (pidfile port), even if the
            // local URL preference has since been changed to another port.
            Assert.AreEqual("http://127.0.0.1:8080/api/instances",
                ServerManagementService.BuildInstancesUrl("http://127.0.0.1:8081", 8080));
            Assert.AreEqual("http://localhost:8080/api/instances",
                ServerManagementService.BuildInstancesUrl("http://localhost:8080/", 8080));
        }

        [Test]
        public void BuildInstancesUrl_BindOnlyHost_UsesLoopback()
        {
            // With LAN bind the local URL can be 0.0.0.0 / ::, which are not valid connect targets.
            Assert.AreEqual("http://127.0.0.1:8080/api/instances",
                ServerManagementService.BuildInstancesUrl("http://0.0.0.0:8080", 8080));
            Assert.AreEqual("http://[::1]:8080/api/instances",
                ServerManagementService.BuildInstancesUrl("http://[::]:8080", 8080));
        }

        [Test]
        public void BuildInstancesUrl_Unusable_ReturnsNull()
        {
            Assert.IsNull(ServerManagementService.BuildInstancesUrl("http://127.0.0.1:8080", 0));
            Assert.IsNull(ServerManagementService.BuildInstancesUrl(null, 8080));
            Assert.IsNull(ServerManagementService.BuildInstancesUrl("not a url", 8080));
        }

        [TestCase("ftp://127.0.0.1:8080")]
        [TestCase("https://example.org:8080")]
        [TestCase("http://192.0.2.1:8080")]
        public void BuildInstancesUrl_RejectsNonLocalOrNonHttpEndpoints(string url)
        {
            Assert.IsNull(ServerManagementService.BuildInstancesUrl(url, 8080));
        }

        [TestCase("[]", true)]
        [TestCase("[{'hash':'AAAA'}]", true)]
        [TestCase("[{'hash':'bbbb'}]", false)]
        [TestCase("[{'hash':'aaaa'},{'hash':'bbbb'}]", false)]
        [TestCase("[{'hash':'aaaa'},{'hash':'aaaa'}]", false)]
        [TestCase("[{'project':'unknown'}]", false)]
        [TestCase("[null]", false)]
        public void OnlyEmptyOrSoleQuittingProjectAllowsShutdown(string instances, bool allowed)
        {
            Assert.AreEqual(allowed, ServerManagementService.IsLastEditor(
                "{'success':true,'instances':" + instances + "}", "aaaa"));
        }

        [Test]
        public void PlaceholderProjectHashCannotIdentifyTheQuittingEditor()
        {
            Assert.IsFalse(ServerManagementService.IsLastEditor(
                "{'success':true,'instances':[{'hash':'default'}]}", "default"));
        }

        [Test]
        public void UnresponsiveServerDoesNotAuthorizeShutdown()
        {
            // Accept the TCP handshake but never send an HTTP response.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                Assert.IsFalse(ServerManagementService.CanStopOnQuit("http://127.0.0.1", port));
                Assert.Less(elapsed.ElapsedMilliseconds, 3000, "Quit must not wait for the OS TCP timeout.");
            }
            finally
            {
                listener.Stop();
            }
        }

        [TestCase(null)]
        [TestCase("not json")]
        [TestCase("{'success':false,'instances':[]}")]
        [TestCase("{'success':'true','instances':[]}")]
        [TestCase("{'success':true}")]
        [TestCase("{'instances':[]}")]
        public void UnconfirmedServerStateNeverAllowsShutdown(string json)
        {
            Assert.IsFalse(ServerManagementService.IsLastEditor(json, "aaaa"));
        }
    }
}
