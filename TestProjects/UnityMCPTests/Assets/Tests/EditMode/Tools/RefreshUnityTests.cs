using System;
using System.Collections;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.TestTools;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using static MCPForUnityTests.Editor.TestUtilities;

namespace MCPForUnityTests.Editor.Tools
{
    public class RefreshUnityTests
    {
        [Test]
        public void HandleCommand_CompileNone_NoWait_CompletesSynchronously()
        {
            // scope=scripts skips AssetDatabase.Refresh, compile=none skips the
            // request, wait_for_ready=false skips both waits: nothing on this path
            // yields, so the task must already be complete when it is handed back.
            var task = RefreshUnity.HandleCommand(new JObject
            {
                ["mode"] = "if_dirty",
                ["scope"] = "scripts",
                ["compile"] = "none",
                ["wait_for_ready"] = false,
            });

            Assert.IsTrue(task.IsCompleted, "compile=none with wait_for_ready=false must not defer");

            var result = ToJObject(task.Result);
            if (TestRunStatus.IsRunning)
            {
                // Under the bridge's run_tests the handler short-circuits before the
                // refresh logic; that exit is synchronous too, and is all we can check.
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual("tests_running", result["data"]?["reason"]?.ToString(), result.ToString());
                return;
            }

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var data = result["data"];
            Assert.IsFalse(data.Value<bool>("refresh_triggered"), result.ToString());
            Assert.IsFalse(data.Value<bool>("compile_requested"), result.ToString());
            Assert.AreEqual(JTokenType.Null, data["compile_started"].Type,
                "compile_started must be null when no compile was waited for");
        }

        // isPlaying, isPlayingOrWillChangePlaymode: edit mode, play mode, entering, exiting.
        [TestCase(false, false, true, TestName = "IsReadyForTools_EditMode_Ready")]
        [TestCase(true, true, true, TestName = "IsReadyForTools_PlayMode_Ready")]
        [TestCase(false, true, false, TestName = "IsReadyForTools_EnteringPlayMode_NotReady")]
        [TestCase(true, false, false, TestName = "IsReadyForTools_ExitingPlayMode_NotReady")]
        public void IsReadyForTools_PlayModeState(bool isPlaying, bool isPlayingOrWillChangePlaymode, bool expected)
        {
            Assert.AreEqual(expected, RefreshUnity.IsReadyForTools(false, false, false, isPlaying, isPlayingOrWillChangePlaymode));
        }

        [TestCase(true, false, false, TestName = "IsReadyForTools_Compiling_NotReady")]
        [TestCase(false, true, false, TestName = "IsReadyForTools_AssetImport_NotReady")]
        [TestCase(false, false, true, TestName = "IsReadyForTools_TestsRunning_NotReady")]
        public void IsReadyForTools_BusyInPlayMode_NotReady(bool isCompiling, bool isUpdating, bool testsRunning)
        {
            Assert.IsFalse(RefreshUnity.IsReadyForTools(isCompiling, isUpdating, testsRunning, true, true));
        }

        [Test]
        public void WaitForCompilationToStart_CounterAlreadyMoved_CompletesSynchronouslyTrue()
        {
            // A compile that began and ended inside AssetDatabase.Refresh leaves only
            // the counter behind. Presenting a stale "before" value reproduces that
            // state without triggering a compile.
            var task = RefreshUnity.WaitForCompilationToStartAsync(
                EditorStateCache.CompileCount - 1,
                TimeSpan.FromSeconds(10));

            Assert.IsTrue(task.IsCompleted, "counter already moved must resolve without a tick");
            Assert.IsTrue(task.Result, "a moved counter is a start, not a grace expiry");
        }

        [UnityTest]
        public IEnumerator WaitForCompilationToStart_GraceElapsed_ResolvesFalse()
        {
            // No compile is requested here, so with the counter current the only way
            // out is the grace. A zero grace expires on the first update tick.
            var task = RefreshUnity.WaitForCompilationToStartAsync(
                EditorStateCache.CompileCount,
                TimeSpan.Zero);

            Assert.IsFalse(task.IsCompleted, "nothing has started, so the wait must actually wait");

            double deadline = EditorApplication.timeSinceStartup + 5.0;
            while (!task.IsCompleted)
            {
                if (EditorApplication.timeSinceStartup > deadline)
                {
                    Assert.Fail("grace expiry never resolved the wait");
                }
                yield return null;
            }

            Assert.IsFalse(task.Result, "grace expiry must report that no compile started");
        }
    }
}
