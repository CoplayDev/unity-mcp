using System;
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
                McpEditorShutdownCleanup.BuildInstancesUrl("http://127.0.0.1:8081", 8080));
            Assert.AreEqual("http://localhost:8080/api/instances",
                McpEditorShutdownCleanup.BuildInstancesUrl("http://localhost:8080/", 8080));
        }

        [Test]
        public void BuildInstancesUrl_BindOnlyHost_UsesLoopback()
        {
            // With LAN bind the local URL can be 0.0.0.0 / ::, which are not valid connect targets.
            Assert.AreEqual("http://127.0.0.1:8080/api/instances",
                McpEditorShutdownCleanup.BuildInstancesUrl("http://0.0.0.0:8080", 8080));
            Assert.AreEqual("http://[::1]:8080/api/instances",
                McpEditorShutdownCleanup.BuildInstancesUrl("http://[::]:8080", 8080));
        }

        [Test]
        public void BuildInstancesUrl_Unusable_ReturnsNull()
        {
            Assert.IsNull(McpEditorShutdownCleanup.BuildInstancesUrl("http://127.0.0.1:8080", 0));
            Assert.IsNull(McpEditorShutdownCleanup.BuildInstancesUrl(null, 8080));
            Assert.IsNull(McpEditorShutdownCleanup.BuildInstancesUrl("not a url", 8080));
        }

        [Test]
        public void IsSameHandshake_Unchanged_AllowsStop()
        {
            Assert.IsTrue(McpEditorShutdownCleanup.IsSameHandshake("a/mcp_http_8080.pid|token1", "a/mcp_http_8080.pid|token1"));
        }

        [Test]
        public void IsSameHandshake_ReplacedOrMissing_SkipsStop()
        {
            // Another editor launched a server while the probe ran: the stop would hit a server that was not checked.
            Assert.IsFalse(McpEditorShutdownCleanup.IsSameHandshake("a/mcp_http_8080.pid|token1", "b/mcp_http_8080.pid|token2"));
            Assert.IsFalse(McpEditorShutdownCleanup.IsSameHandshake("a/mcp_http_8080.pid|token1", null));
            Assert.IsFalse(McpEditorShutdownCleanup.IsSameHandshake(null, null));
        }

        [Test]
        public void HasOtherConnectedInstance_OtherProjectConnected_ReturnsTrue()
        {
            // Regression for #1299: another editor still uses the shared server, so quitting must not stop it.
            const string json = "{\"success\": true, \"instances\": ["
                + "{\"session_id\": \"a\", \"project\": \"Mine\", \"hash\": \"aaaa\"},"
                + "{\"session_id\": \"b\", \"project\": \"Other\", \"hash\": \"bbbb\"}]}";
            Assert.IsTrue(McpEditorShutdownCleanup.HasOtherConnectedInstance(json, "aaaa"));
        }

        [Test]
        public void HasOtherConnectedInstance_OnlyOwnProject_ReturnsFalse()
        {
            // The quitting editor may still be listed if its session has not closed yet; hash compare is case-insensitive.
            const string json = "{\"success\": true, \"instances\": [{\"session_id\": \"a\", \"project\": \"Mine\", \"hash\": \"AAAA\"}]}";
            Assert.IsFalse(McpEditorShutdownCleanup.HasOtherConnectedInstance(json, "aaaa"));
        }

        [Test]
        public void HasOtherConnectedInstance_NoInstances_ReturnsFalse()
        {
            Assert.IsFalse(McpEditorShutdownCleanup.HasOtherConnectedInstance("{\"success\": true, \"instances\": []}", "aaaa"));
        }

        [Test]
        public void HasOtherConnectedInstance_UnusableResponse_ReturnsFalse()
        {
            // Anything unreadable keeps the original behavior (stop the server).
            Assert.IsFalse(McpEditorShutdownCleanup.HasOtherConnectedInstance(null, "aaaa"));
            Assert.IsFalse(McpEditorShutdownCleanup.HasOtherConnectedInstance("", "aaaa"));
            Assert.IsFalse(McpEditorShutdownCleanup.HasOtherConnectedInstance("not json", "aaaa"));
            Assert.IsFalse(McpEditorShutdownCleanup.HasOtherConnectedInstance("[]", "aaaa"));
            Assert.IsFalse(McpEditorShutdownCleanup.HasOtherConnectedInstance(
                "{\"success\": false, \"error\": \"boom\", \"instances\": [{\"hash\": \"bbbb\"}]}", "aaaa"));
            Assert.IsFalse(McpEditorShutdownCleanup.HasOtherConnectedInstance(
                "{\"success\": true, \"instances\": [{\"project\": \"NoHash\"}]}", "aaaa"));
        }
    }
}
