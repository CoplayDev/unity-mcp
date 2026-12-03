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
