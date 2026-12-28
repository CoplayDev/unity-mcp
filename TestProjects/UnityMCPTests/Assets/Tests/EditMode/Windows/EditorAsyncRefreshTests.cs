using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using MCPForUnity.Editor.Helpers;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace MCPForUnityTests.Editor.Windows
{
    public class EditorAsyncRefreshTests
    {
        private FocusRefreshTestWindow window;
        private ManualResetEventSlim release;

        [SetUp]
        public void Setup()
        {
            window = FocusRefreshTestWindow.Open();
            release = new ManualResetEventSlim(false);
        }

        [TearDown]
        public void Cleanup()
        {
            release.Set();
            window.DisposeWindow();
        }

        [UnityTest]
        public IEnumerator FocusRequests_JoinOneWorker_KeepEditorUpdating_AndUseCache()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            int started = 0, applied = 0, applyThread = 0;
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            Func<int> work = () => { Interlocked.Increment(ref started); release.Wait(5000); return 7; };
            Action<int, bool> apply = (value, fresh) => { applied = value; applyThread = Thread.CurrentThread.ManagedThreadId; };
            for (int i = 0; i < 20; i++) refresh.Request("same", work, apply, () => true);
            yield return WaitFor(() => Volatile.Read(ref started) == 1);
            int updates = 0;
            for (int i = 0; i < 5; i++) { yield return null; updates++; }
            Assert.AreEqual(5, updates);
            Assert.AreEqual(0, applied, "A result was applied before work finished.");
            Assert.AreEqual(1, started);
            release.Set();
            yield return WaitFor(() => applied == 7);
            Assert.AreEqual(mainThread, applyThread);
            for (int i = 0; i < 20; i++) refresh.Request("same", work, apply, () => true);
            Assert.AreEqual(1, started, "Focus bypassed the successful-result TTL.");
        }

        [UnityTest]
        public IEnumerator InputChanges_DiscardOldResult_AndRunOnlyLatestQueuedRequest()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            var applied = new List<int>();
            int started = 0;
            refresh.Request("old", () => { Interlocked.Increment(ref started); release.Wait(5000); return 1; },
                (value, _) => applied.Add(value), () => true);
            yield return WaitFor(() => Volatile.Read(ref started) == 1);
            refresh.Request("middle", () => { Interlocked.Increment(ref started); return 2; },
                (value, _) => applied.Add(value), () => true);
            refresh.Request("latest", () => { Interlocked.Increment(ref started); return 3; },
                (value, _) => applied.Add(value), () => true,
                onOutdated: () => Assert.Fail("The queued request already asks again."));
            release.Set();
            yield return WaitFor(() => applied.Count > 0);
            CollectionAssert.AreEqual(new[] { 3 }, applied);
            Assert.AreEqual(2, started, "Superseded requests were not coalesced.");
        }

        [UnityTest]
        public IEnumerator Detach_DiscardsCompletion_AndReattachCanRefresh()
        {
            if (window.rootVisualElement.panel == null)
                Assert.Ignore("Attach and detach events require a live Editor panel.");
            var root = new VisualElement();
            window.rootVisualElement.Add(root);
            var refresh = new EditorAsyncRefresh<int>(root, 30);
            int started = 0, completed = 0, applied = 0;
            refresh.Request("old", () =>
            {
                Interlocked.Increment(ref started);
                release.Wait(5000);
                Interlocked.Increment(ref completed);
                return 1;
            }, (value, _) => applied = value, () => true);
            yield return WaitFor(() => Volatile.Read(ref started) == 1);
            root.RemoveFromHierarchy();
            release.Set();
            yield return WaitFor(() => Volatile.Read(ref completed) == 1);
            for (int i = 0; i < 3; i++) yield return null;
            Assert.AreEqual(0, applied);
            window.rootVisualElement.Add(root);
            refresh.Request("new", () => 2, (value, _) => applied = value, () => true);
            yield return WaitFor(() => applied == 2);
        }

        [UnityTest]
        public IEnumerator ExpiredCache_Refreshes_AndMarksOnlyNewCompletionsFresh()
        {
            var refresh = new EditorAsyncRefresh<bool>(window.rootVisualElement, 0.05);
            int runs = 0, failures = 0, cached = 0;
            Func<bool> work = () => { Interlocked.Increment(ref runs); return false; };
            Action<bool, bool> apply = (value, fresh) =>
            {
                if (fresh && !value) failures++;
                if (!fresh && !value) cached++;
            };
            refresh.Request("endpoint", work, (value, fresh) =>
            {
                apply(value, fresh);
                // Read the cache in the completion callback. The next editor frame may outlast the TTL.
                refresh.Request("endpoint", work, apply, () => true);
            }, () => true);
            yield return WaitFor(() => failures == 1);
            Assert.AreEqual(1, cached);
            yield return WaitFor(() => !refresh.HasResult("endpoint"));
            refresh.Request("endpoint", work, apply, () => true);
            yield return WaitFor(() => failures == 2);
            Assert.AreEqual(2, runs);
        }

        [UnityTest]
        public IEnumerator SettingsChangedWithoutAnotherRequest_DoNotApplyStaleResult()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            int started = 0, applied = 0, outdated = 0;
            bool sameSettings = true;
            Action ask = null;
            ask = () => refresh.Request(sameSettings ? "old" : "new", () =>
            {
                release.Wait(5000);
                return Interlocked.Increment(ref started);
            }, (value, _) => applied = value, () => sameSettings || outdated == 1,
                onOutdated: () => { outdated++; ask(); });
            ask();
            sameSettings = false;
            release.Set();
            yield return WaitFor(() => applied != 0);
            Assert.AreEqual(2, applied, "The result for the earlier settings was applied.");
            Assert.AreEqual(1, outdated, "The display must ask again exactly once.");
        }

        [UnityTest]
        public IEnumerator Invalidate_DropsTheQueuedCheck_AndTheDisplayAsksAgain()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            int started = 0, queued = 0, applied = 0;
            Action<int, bool> apply = (value, _) => applied = value;
            refresh.Request("first", () => { Interlocked.Increment(ref started); release.Wait(5000); return 1; }, apply, () => true);
            yield return WaitFor(() => Volatile.Read(ref started) == 1);
            refresh.Request("second", () => { Interlocked.Increment(ref queued); return 2; }, apply, () => true,
                onOutdated: () => refresh.Request("second", () => 3, apply, () => true));
            refresh.Invalidate();
            release.Set();
            yield return WaitFor(() => applied != 0);
            Assert.AreEqual(3, applied, "A check that was queued before the change was applied.");
            Assert.AreEqual(0, queued);
        }

        [UnityTest]
        public IEnumerator FaultedWork_ReportsOriginalExceptionExactlyOnce()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            var expected = new InvalidOperationException("Status check failed.");
            Exception reported = null;
            int failures = 0, applied = 0, failureThread = 0;
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            refresh.Request("fault", () => { throw expected; }, (value, _) => applied++, () => true,
                onFailure: ex => { reported = ex; failures++; failureThread = Thread.CurrentThread.ManagedThreadId; });
            yield return WaitFor(() => failures == 1);
            for (int i = 0; i < 3; i++) yield return null;
            Assert.AreSame(expected, reported);
            Assert.AreEqual(1, failures);
            Assert.AreEqual(0, applied);
            Assert.AreEqual(mainThread, failureThread);
        }

        [UnityTest]
        public IEnumerator ResultThatCannotBeShown_IsReported_AndCheckedAgain()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            var expected = new InvalidOperationException("The result could not be shown.");
            Exception reported = null;
            int applied = 0;
            refresh.Request("same", () => 1, (value, _) => throw expected, () => true, onFailure: ex => reported = ex);
            yield return WaitFor(() => reported != null);
            Assert.AreSame(expected, reported);
            refresh.Request("same", () => 2, (value, _) => applied = value, () => true);
            yield return WaitFor(() => applied == 2);
        }

        [UnityTest]
        public IEnumerator SupersededFault_DoesNotNotifyEitherFailureHandler()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            int started = 0, failures = 0, applied = 0;
            refresh.Request("old", () =>
            {
                Interlocked.Increment(ref started);
                release.Wait(5000);
                throw new InvalidOperationException("Superseded status check.");
            }, (value, _) => applied = value, () => true, onFailure: _ => failures++);
            yield return WaitFor(() => Volatile.Read(ref started) == 1);
            refresh.Request("new", () => 2, (value, _) => applied = value, () => true,
                onFailure: _ => failures++);
            release.Set();
            yield return WaitFor(() => applied == 2);
            Assert.AreEqual(0, failures);
        }

        [UnityTest]
        public IEnumerator SettingsChangedWithoutAnotherRequest_DoNotReportStaleFault()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            int started = 0, failures = 0, currentChecks = 0;
            bool sameSettings = true;
            refresh.Request("old", () =>
            {
                Interlocked.Increment(ref started);
                release.Wait(5000);
                throw new InvalidOperationException("Stale status check.");
            }, (value, _) => Assert.Fail("A fault must not apply a result."),
                () => { currentChecks++; return sameSettings; }, onFailure: _ => failures++);
            yield return WaitFor(() => Volatile.Read(ref started) == 1);
            sameSettings = false;
            release.Set();
            yield return WaitFor(() => currentChecks == 1);
            Assert.AreEqual(0, failures);
        }

        [UnityTest]
        public IEnumerator InvalidatedFault_DoesNotNotifyFailureHandler()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            int started = 0, failures = 0, applied = 0;
            refresh.Request("same", () =>
            {
                Interlocked.Increment(ref started);
                release.Wait(5000);
                throw new InvalidOperationException("Invalidated status check.");
            }, (value, _) => applied = value, () => true, onFailure: _ => failures++);
            yield return WaitFor(() => Volatile.Read(ref started) == 1);
            refresh.Invalidate();
            refresh.Request("same", () => 2, (value, _) => applied = value, () => true,
                onFailure: _ => failures++);
            release.Set();
            yield return WaitFor(() => applied == 2);
            Assert.AreEqual(0, failures);
        }

        [UnityTest]
        public IEnumerator SuccessfulWorkAndCache_DoNotNotifyFailureHandler()
        {
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            int failures = 0, applied = 0;
            refresh.Request("success", () => 7, (value, _) => applied = value, () => true,
                onFailure: _ => failures++);
            yield return WaitFor(() => applied == 7);
            refresh.Request("success", () => 8, (value, _) => applied = value, () => true,
                onFailure: _ => failures++);
            Assert.AreEqual(7, applied);
            Assert.AreEqual(0, failures);
        }

        [UnityTest]
        public IEnumerator ThrowingFailureHandler_DoesNotPreventNextRequestCompleting()
        {
            // The guard must swallow the handler's exception and log this warning, not let it escape the poll loop.
            LogAssert.Expect(LogType.Warning, new Regex("Window refresh failure handler failed"));
            var refresh = new EditorAsyncRefresh<int>(window.rootVisualElement, 30);
            int failures = 0, applied = 0;
            refresh.Request("fault", () => { throw new InvalidOperationException("Status check failed."); },
                (value, _) => applied = value, () => true, onFailure: _ =>
                {
                    failures++;
                    refresh.Request("next", () => 7, (value, fresh) => applied = value, () => true);
                    throw new InvalidOperationException("Failure handler failed.");
                });
            yield return WaitFor(() => applied == 7);
            Assert.AreEqual(1, failures);
        }

        internal static IEnumerator WaitFor(Func<bool> condition)
        {
            double deadline = EditorApplication.timeSinceStartup + 10;
            while (!condition() && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsTrue(condition(), "Asynchronous refresh did not reach the expected state.");
        }
    }
}
