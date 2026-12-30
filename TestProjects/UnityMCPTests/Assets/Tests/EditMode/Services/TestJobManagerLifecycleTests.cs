using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.TestTools;
using RunState = UnityEditor.TestTools.TestRunner.Api.RunState;
using TestMode = UnityEditor.TestTools.TestRunner.Api.TestMode;
using TestStatus = UnityEditor.TestTools.TestRunner.Api.TestStatus;

namespace MCPForUnityTests.Editor.Services
{
    /// <summary>
    /// Exercises reload recovery without starting a nested Unity test run. The synthetic
    /// callbacks have the same result tree contract as TestRunnerApi.RunFinished.
    /// </summary>
    public class TestJobManagerLifecycleTests
    {
        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private const string JobsKey = "MCPForUnity.TestJobsV1";
        private const string CurrentKey = "MCPForUnity.CurrentTestJobIdV1";
        private const string GuardPrefix = "MCPForUnity.PlayModeOptions.";
        private const string MarkerPath = "Library/MCPPlayModeOptionsBackup.txt";
        private Dictionary<string, TestJob> _jobs;
        private Dictionary<string, TestJob> _originalJobs;
        private string _originalCurrent;
        private string _originalSessionJobs;
        private string _originalSessionCurrent;
        private object _originalService;
        private object _originalLastPersist;
        private Dictionary<FieldInfo, object> _originalStatus;
        private bool _originalOptionsEnabled;
        private EnterPlayModeOptions _originalOptions;
        private bool _guardPending;
        private bool _guardEnabled;
        private int _guardOptions;
        private byte[] _marker;
        private Dictionary<string, (bool Exists, int Value)> _interactionPreferences;
        private bool _throttleActive;
        private bool _throttleCaptured;
        private int _throttlePreviousIdle;
        private int _throttlePreviousMode;

        private static FieldInfo ManagerField(string name) => typeof(TestJobManager).GetField(name, PrivateStatic);
        private static FieldInfo ServiceField => typeof(MCPServiceLocator).GetField("_testRunnerService", PrivateStatic);
        private static void InvokeManager(string name, params object[] args) =>
            typeof(TestJobManager).GetMethod(name, PrivateStatic).Invoke(null, args);

        [SetUp]
        public void SetUp()
        {
            _jobs = (Dictionary<string, TestJob>)ManagerField("Jobs").GetValue(null);
            _originalJobs = new Dictionary<string, TestJob>(_jobs);
            _originalCurrent = TestJobManager.CurrentJobId;
            _originalSessionJobs = SessionState.GetString(JobsKey, string.Empty);
            _originalSessionCurrent = SessionState.GetString(CurrentKey, string.Empty);
            _originalLastPersist = ManagerField("_lastPersistUnixMs").GetValue(null);
            _originalService = ServiceField.GetValue(null);
            _originalStatus = typeof(TestRunStatus).GetFields(PrivateStatic)
                .Where(f => !f.IsInitOnly).ToDictionary(f => f, f => f.GetValue(null));
            _originalOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _originalOptions = EditorSettings.enterPlayModeOptions;
            _guardPending = SessionState.GetBool(GuardPrefix + "PendingRestore", false);
            _guardEnabled = SessionState.GetBool(GuardPrefix + "OriginalEnabled", false);
            _guardOptions = SessionState.GetInt(GuardPrefix + "OriginalOptions", 0);
            _marker = File.Exists(MarkerPath) ? File.ReadAllBytes(MarkerPath) : null;
            _interactionPreferences = new[] { "ApplicationIdleTime", "InteractionMode" }
                .ToDictionary(key => key, key => (EditorPrefs.HasKey(key), EditorPrefs.GetInt(key)));
            _throttleActive = SessionState.GetBool("TestRunnerNoThrottle_TestRunActive", false);
            _throttleCaptured = SessionState.GetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            _throttlePreviousIdle = SessionState.GetInt("TestRunnerNoThrottle_PrevIdleTime", 4);
            _throttlePreviousMode = SessionState.GetInt("TestRunnerNoThrottle_PrevInteractionMode", 0);
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            ServiceField.SetValue(null, null);
            TestRunStatus.MarkFinished();
            PlayModeOptionsGuard.Clear();
        }

        [TearDown]
        public void TearDown()
        {
            // Do not reset the whole service locator: the outer Editor test run may own it.
            (ServiceField.GetValue(null) as IDisposable)?.Dispose();
            ServiceField.SetValue(null, _originalService);
            _jobs.Clear();
            foreach (var entry in _originalJobs) _jobs.Add(entry.Key, entry.Value);
            ManagerField("_currentJobId").SetValue(null, _originalCurrent);
            ManagerField("_lastPersistUnixMs").SetValue(null, _originalLastPersist);
            SessionState.SetString(JobsKey, _originalSessionJobs);
            SessionState.SetString(CurrentKey, _originalSessionCurrent);
            foreach (var entry in _originalStatus) entry.Key.SetValue(null, entry.Value);
            EditorSettings.enterPlayModeOptions = _originalOptions;
            EditorSettings.enterPlayModeOptionsEnabled = _originalOptionsEnabled;
            SessionState.SetBool(GuardPrefix + "PendingRestore", _guardPending);
            SessionState.SetBool(GuardPrefix + "OriginalEnabled", _guardEnabled);
            SessionState.SetInt(GuardPrefix + "OriginalOptions", _guardOptions);
            if (_marker == null)
            {
                if (File.Exists(MarkerPath)) File.Delete(MarkerPath);
            }
            else File.WriteAllBytes(MarkerPath, _marker);
            foreach (var preference in _interactionPreferences)
            {
                if (preference.Value.Exists) EditorPrefs.SetInt(preference.Key, preference.Value.Value);
                else EditorPrefs.DeleteKey(preference.Key);
            }
            SessionState.SetBool("TestRunnerNoThrottle_TestRunActive", _throttleActive);
            SessionState.SetBool("TestRunnerNoThrottle_SettingsCaptured", _throttleCaptured);
            SessionState.SetInt("TestRunnerNoThrottle_PrevIdleTime", _throttlePreviousIdle);
            SessionState.SetInt("TestRunnerNoThrottle_PrevInteractionMode", _throttlePreviousMode);
            typeof(TestRunnerNoThrottle).GetMethod("ForceEditorToApplyInteractionPrefs", PrivateStatic).Invoke(null, null);
        }

        private TestJob AddJob(string id = "lifecycle-job")
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var job = new TestJob
            {
                JobId = id, Mode = "EditMode", Status = TestJobStatus.Running,
                StartedUnixMs = now, LastUpdateUnixMs = now,
                FailuresSoFar = new List<TestJobFailure>()
            };
            _jobs[id] = job;
            ManagerField("_currentJobId").SetValue(null, id);
            return job;
        }

        private TestRunnerService RestoreCallbacks()
        {
            InvokeManager("RestoreRunningJobCallbacks");
            return ServiceField.GetValue(null) as TestRunnerService;
        }

        [Test]
        public void RestoreRunningJob_RecreatesLazyServiceOnce_WithoutRestartingRun()
        {
            var job = AddJob();
            job.CompletedTests = 3;
            job.TotalTests = 8;
            InvokeManager("PersistToSessionState", true);
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            InvokeManager("TryRestoreFromSessionState");

            var service = RestoreCallbacks();
            Assert.NotNull(service);
            Assert.AreSame(service, RestoreCallbacks(), "Repeated recovery must not register a second service.");
            Assert.IsTrue(TestRunStatus.IsRunning);
            Assert.AreEqual(TestMode.EditMode, TestRunStatus.Mode);
            Assert.AreEqual(3, _jobs[job.JobId].CompletedTests, "Recovery must not reset progress or execute tests again.");
            Assert.AreEqual(8, _jobs[job.JobId].TotalTests);
        }

        [Test]
        public void RestoreCallbacks_WithoutRunningJob_DoesNotCreateService()
        {
            Assert.IsNull(RestoreCallbacks());
            Assert.IsFalse(TestRunStatus.IsRunning);
        }

        [Test]
        public void BeforeReload_FlushesProgressDespitePersistenceThrottle()
        {
            var job = AddJob();
            InvokeManager("PersistToSessionState", true);
            ManagerField("_lastPersistUnixMs").SetValue(null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000);
            TestJobManager.OnLeafTestFinished("Fixture.LastTest", true, "assertion failed");
            Assert.AreEqual(0, (int)JObject.Parse(SessionState.GetString(JobsKey, ""))["jobs"][0]["completed_tests"]);

            InvokeManager("BeforeAssemblyReload");
            _jobs.Clear();
            InvokeManager("TryRestoreFromSessionState");

            Assert.AreEqual(1, _jobs[job.JobId].CompletedTests);
            Assert.AreEqual("Fixture.LastTest", _jobs[job.JobId].LastFinishedTestFullName);
            Assert.AreEqual("assertion failed", _jobs[job.JobId].FailuresSoFar.Single().Message);
        }

        [Test]
        public void RecoveredRunFinished_FinalizesWithoutOriginalTask_AndRetainsEarlierResults()
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            var passedBeforeReload = new ResultStub("Fixture.BeforeReload", "Passed");
            var failedAfterReload = new ResultStub("Fixture.AfterReload", "Failed", "assertion failed");
            service.TestFinished(failedAfterReload);
            service.RunFinished(ResultStub.Suite(passedBeforeReload, failedAfterReload));

            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.AreEqual(2, job.CompletedTests);
            Assert.AreEqual(2, job.Result.Results.Count);
            var payload = JObject.FromObject(TestJobManager.ToSerializable(job, false, true));
            Assert.AreEqual(1, (int)payload["result"]["summary"]["failed"]);
            Assert.AreEqual("assertion failed", (string)payload["result"]["results"][0]["message"]);
        }

        [Test]
        public void LateCallbacksFromRecoveredJob_DoNotMutateNewJobOrItsSettings()
        {
            AddJob("old-job");
            var service = RestoreCallbacks();
            var newer = AddJob("new-job");
            newer.CompletedTests = 7;
            newer.TotalTests = 9;
            PlayModeOptionsGuard.Save(false, EnterPlayModeOptions.None);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;

            service.RunStarted(null);
            service.TestFinished(new ResultStub("Old.Finished", "Failed"));
            service.RunFinished(ResultStub.Suite(new ResultStub("Old.Finished", "Failed")));

            Assert.AreEqual("new-job", TestJobManager.CurrentJobId);
            Assert.AreEqual(TestJobStatus.Running, newer.Status);
            Assert.AreEqual(7, newer.CompletedTests);
            Assert.AreEqual(9, newer.TotalTests);
            Assert.IsTrue(TestRunStatus.IsRunning);
            Assert.IsTrue(PlayModeOptionsGuard.IsPending);
            Assert.IsTrue(EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(EnterPlayModeOptions.DisableDomainReload, EditorSettings.enterPlayModeOptions);
        }

        [Test]
        public void RecoveredRun_CannotStartOverlappingRunAfterJobIsCleared()
        {
            AddJob();
            var service = RestoreCallbacks();
            TestJobManager.ClearStuckJob();
            Assert.Throws<InvalidOperationException>(() => service.RunTestsAsync(TestMode.EditMode).GetAwaiter().GetResult());
        }

        [Test]
        public void RecoveredInitializationError_FailsJobAndRestoresSettings()
        {
            var job = AddJob();
            var service = RestoreCallbacks();
            PlayModeOptionsGuard.Save(false, EnterPlayModeOptions.None);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;

            ((IErrorCallbacks)service).OnError("Prebuild setup failed");

            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual("Prebuild setup failed", job.Error);
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.IsFalse(PlayModeOptionsGuard.IsPending);
            Assert.IsFalse(EditorSettings.enterPlayModeOptionsEnabled);
        }

        private static void StubScheduler(TestRunnerService service, Action<ExecutionSettings> schedule)
        {
            // Replace only this API instance's scheduler so this does not execute a nested
            // test run. The project pins Test Framework 1.1.33, which exposes this test seam.
            var api = typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);
            var scheduler = typeof(TestRunnerApi).GetField("ScheduleJob", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(scheduler);
            scheduler.SetValue(api, new Func<ExecutionSettings, string>(settings =>
            {
                schedule(settings);
                return "synthetic-run";
            }));
        }

        [UnityTest]
        public IEnumerator ClearedQueuedJob_CannotRunAsItsReplacement()
        {
            var service = (TestRunnerService)MCPServiceLocator.Tests;
            var scheduled = new List<string>();
            StubScheduler(service, settings => scheduled.Add(settings.filters[0].testNames[0]));

            Task<TestRunResult> Queue(string id)
            {
                AddJob(id);
                return service.RunTestsAsync(TestMode.EditMode, new TestFilterOptions { TestNames = new[] { id } });
            }

            // A holds the runner lock until its native callback, even after clear_stuck.
            _ = Queue("A");
            TestJobManager.ClearStuckJob();
            var stale = Queue("B");
            TestJobManager.ClearStuckJob();
            var current = Queue("C");
            service.RunFinished(ResultStub.Suite(new ResultStub("A", "Passed")));

            double deadline = EditorApplication.timeSinceStartup + 5;
            while (scheduled.Count < 2 && EditorApplication.timeSinceStartup < deadline) yield return null;
            CollectionAssert.AreEqual(new[] { "A", "C" }, scheduled);
            Assert.IsTrue(stale.IsCanceled);
            service.RunFinished(ResultStub.Suite(new ResultStub("C", "Failed")));
            while (!current.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.AreEqual(TaskStatus.RanToCompletion, current.Status);
            Assert.AreEqual(TestJobStatus.Failed, _jobs["C"].Status);
            Assert.AreEqual("C", _jobs["C"].Result.Results.Single().FullName);
        }

        [UnityTest]
        public IEnumerator LastQueuedJobClearedAfterCallback_LeavesRunnerIdle()
        {
            var service = (TestRunnerService)MCPServiceLocator.Tests;
            StubScheduler(service, _ => { });
            SessionState.SetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            EditorPrefs.SetInt("ApplicationIdleTime", 9);
            EditorPrefs.SetInt("InteractionMode", 0);
            AddJob("A");
            _ = service.RunTestsAsync(TestMode.EditMode);
            TestJobManager.ClearStuckJob();
            AddJob("B");
            var queued = service.RunTestsAsync(TestMode.EditMode);

            // A's callback defers cleanup to B, but B is cleared before it can take the lock.
            service.RunFinished(ResultStub.Suite(new ResultStub("A", "Passed")));
            TestJobManager.ClearStuckJob();
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (!queued.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsTrue(queued.IsCanceled);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.AreEqual(9, EditorPrefs.GetInt("ApplicationIdleTime"), "The settings from before A must be back.");
            Assert.AreEqual(0, EditorPrefs.GetInt("InteractionMode"));
        }

        [UnityTest]
        public IEnumerator QueuedJobTimeout_ResetsTheStatusOnlyIfNoClearedRunIsActive()
        {
            var service = (TestRunnerService)MCPServiceLocator.Tests;
            StubScheduler(service, _ => { });
            AddJob("A");
            _ = service.RunTestsAsync(TestMode.EditMode);
            TestJobManager.ClearStuckJob();
            AddJob("B").StartedUnixMs -= 20_000;
            var queued = service.RunTestsAsync(TestMode.EditMode);

            Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob("B").Status);
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.IsTrue(TestRunStatus.IsRunning, "Unity still runs A.");

            service.RunFinished(ResultStub.Suite(new ResultStub("A", "Passed")));
            Assert.IsFalse(TestRunStatus.IsRunning);
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (!queued.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsTrue(queued.IsCanceled);

            // Nothing else runs now, so a timeout resets the status.
            TestRunStatus.MarkStarted(TestMode.EditMode);
            AddJob("C").StartedUnixMs -= 20_000;
            Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob("C").Status);
            Assert.IsFalse(TestRunStatus.IsRunning);
        }

        [UnityTest]
        public IEnumerator ClearedRecoveredRun_AfterRunFinished_CanStartNextRun() => CheckRecoveredRunRestart(false);

        [UnityTest]
        public IEnumerator ClearedRecoveredRun_AfterError_CanStartNextRun() => CheckRecoveredRunRestart(true);

        private IEnumerator CheckRecoveredRunRestart(bool error)
        {
            AddJob("old-job");
            var service = RestoreCallbacks();
            TestJobManager.ClearStuckJob();
            if (error) service.OnError("Old initialization failed");
            else service.RunFinished(ResultStub.Suite(new ResultStub("Old.Pass", "Passed")));

            bool scheduled = false;
            StubScheduler(service, _ => scheduled = true);
            var nextJob = AddJob("next-job");
            var pending = service.RunTestsAsync(TestMode.EditMode);
            Assert.IsTrue(scheduled, "Terminal callbacks must release recovered ownership.");
            service.RunFinished(ResultStub.Suite(new ResultStub("Next.Pass", "Passed")));
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (!pending.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsTrue(pending.IsCompleted, "Completion must release the original async waiter.");
            var result = pending.GetAwaiter().GetResult();
            Assert.AreEqual(1, result.Passed);
            Assert.AreEqual(TestJobStatus.Succeeded, nextJob.Status);
        }

        [UnityTest]
        public IEnumerator EditMode_ExecuteDisablesThrottlingBeforeRunStarted()
        {
            AddJob();
            var service = MCPServiceLocator.Tests as TestRunnerService;
            var api = typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);
            var scheduler = typeof(TestRunnerApi).GetField("ScheduleJob", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(scheduler);
            int idleAtExecute = -1;
            int modeAtExecute = -1;
            scheduler.SetValue(api, new Func<ExecutionSettings, string>(_ =>
            {
                idleAtExecute = EditorPrefs.GetInt("ApplicationIdleTime", 4);
                modeAtExecute = EditorPrefs.GetInt("InteractionMode", 0);
                return "synthetic-background-run";
            }));
            SessionState.SetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            EditorPrefs.SetInt("ApplicationIdleTime", 9);
            EditorPrefs.SetInt("InteractionMode", 0);

            var pending = service.RunTestsAsync(TestMode.EditMode);
            service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Pass", "Passed")));
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (!pending.IsCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsTrue(pending.IsCompleted);
            pending.GetAwaiter().GetResult();
            Assert.AreEqual(0, idleAtExecute, "Setup must advance without background throttling before RunStarted.");
            Assert.AreEqual(1, modeAtExecute);
            Assert.AreEqual(9, EditorPrefs.GetInt("ApplicationIdleTime"));
            Assert.AreEqual(0, EditorPrefs.GetInt("InteractionMode"));
        }

        [Test]
        public void ExecuteFailure_RestoresPreemptiveThrottlingSettings()
        {
            AddJob();
            var service = MCPServiceLocator.Tests as TestRunnerService;
            var api = typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);
            var scheduler = typeof(TestRunnerApi).GetField("ScheduleJob", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(scheduler);
            scheduler.SetValue(api, new Func<ExecutionSettings, string>(_ => throw new InvalidOperationException("Setup failed before scheduling")));
            SessionState.SetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            EditorPrefs.SetInt("ApplicationIdleTime", 9);
            EditorPrefs.SetInt("InteractionMode", 0);

            Assert.Throws<InvalidOperationException>(() => service.RunTestsAsync(TestMode.EditMode).GetAwaiter().GetResult());

            Assert.AreEqual(9, EditorPrefs.GetInt("ApplicationIdleTime"));
            Assert.AreEqual(0, EditorPrefs.GetInt("InteractionMode"));
            Assert.IsFalse(SessionState.GetBool("TestRunnerNoThrottle_SettingsCaptured", true));
            Assert.IsFalse(TestRunStatus.IsRunning);
        }

        /// <summary>
        /// Test Framework 1.1, which this project pins for Unity 2021.3 and 2022.3, can neither
        /// query nor cancel a run by its GUID. Stand in for that API only where it is missing.
        /// </summary>
        private static void EnsureNativeRunApi(TestRunnerService service, string activeRunId = null)
        {
            service.QueryNativeRun ??= runId => runId == activeRunId;
            service.CancelNativeRun ??= _ => { };
        }

        [Test]
        public void NativeRunApi_IsOnlyMissingInTestFramework11()
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(TestRunnerApi).Assembly);
            var service = (TestRunnerService)MCPServiceLocator.Tests;
            bool expected = !package.version.StartsWith("1.1.", StringComparison.Ordinal);
            Assert.AreEqual(expected, service.QueryNativeRun != null, $"Activity query in Test Framework {package.version}");
            Assert.AreEqual(expected, service.CancelNativeRun != null, $"Cancellation in Test Framework {package.version}");
            if (expected) Assert.IsFalse(service.QueryNativeRun("synthetic-finished-run"), "A run that Unity no longer knows is over.");
        }

        [UnityTest]
        public IEnumerator InitializationTimeout_CleansUpNativeRunBeforeStartingNextJob()
        {
            var service = MCPServiceLocator.Tests as TestRunnerService;
            EnsureNativeRunApi(service);
            var api = typeof(TestRunnerService).GetField("_testRunnerApi", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(service);
            var scheduler = typeof(TestRunnerApi).GetField("ScheduleJob", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(scheduler);
            int scheduled = 0;
            scheduler.SetValue(api, new Func<ExecutionSettings, string>(_ => "synthetic-timeout-run-" + ++scheduled));
            SessionState.SetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            EditorPrefs.SetInt("ApplicationIdleTime", 9);
            EditorPrefs.SetInt("InteractionMode", 0);
            var jobId = TestJobManager.StartJob(TestMode.EditMode);
            var job = TestJobManager.GetJob(jobId);
            Assert.AreEqual("synthetic-timeout-run-1", job.UnityRunId);
            job.StartedUnixMs -= 20_000;

            Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob(jobId).Status);
            Assert.IsTrue(TestJobManager.HasRunningJob, "The timed-out run still owns its native cleanup.");
            Assert.IsTrue(TestRunStatus.IsRunning);
            Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(TestMode.EditMode));
            service.RunStarted(null);
            Assert.AreEqual(TestJobStatus.Failed, job.Status, "Late startup cannot undo the timeout.");

            // The synthetic GUID is not active in Unity. Polling must release ownership
            // even when cancellation before RunStarted produces no terminal callback.
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (TestJobManager.HasRunningJob && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.AreEqual(9, EditorPrefs.GetInt("ApplicationIdleTime"));
            Assert.AreEqual(0, EditorPrefs.GetInt("InteractionMode"));
            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual(TestJobManager.InitializationTimeoutError, job.Error);

            var nextId = TestJobManager.StartJob(TestMode.EditMode);
            deadline = EditorApplication.timeSinceStartup + 5;
            while (scheduled < 2 && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.AreEqual(2, scheduled, "Cleanup must release the operation lock for the next run.");
            service.RunFinished(ResultStub.Suite(new ResultStub("Next.Pass", "Passed")));
            Assert.AreEqual(TestJobStatus.Succeeded, TestJobManager.GetJob(nextId).Status);
            yield return null;
        }

        [UnityTest]
        public IEnumerator InitializationTimeout_PendingCancellationSurvivesReload()
        {
            var job = AddJob();
            job.StartedUnixMs -= 20_000;
            TestJobManager.OnRunScheduled(job.JobId, "synthetic-recovered-timeout-run");
            var service = RestoreCallbacks();
            Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob(job.JobId).Status);
            InvokeManager("BeforeAssemblyReload");
            service.Dispose();
            ServiceField.SetValue(null, null);
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            InvokeManager("TryRestoreFromSessionState");

            var recovered = _jobs[job.JobId];
            Assert.AreEqual("synthetic-recovered-timeout-run", recovered.UnityRunId);
            Assert.IsTrue(recovered.InitializationTimedOut);
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId);
            service = RestoreCallbacks();
            Assert.NotNull(service, "A failed job must retain callbacks while cancellation is pending.");
            // Without the native API, only the run's own callback can end the wait.
            if (service.CancelNativeRun == null) service.RunFinished(ResultStub.Suite(new ResultStub("Late.Pass", "Passed")));
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (TestJobManager.HasRunningJob && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.AreEqual(TestJobStatus.Failed, recovered.Status);
            Assert.AreEqual(TestJobManager.InitializationTimeoutError, recovered.Error);
        }

        [Test]
        public void InitializationTimeout_LateRunFinishedPreservesFailure()
        {
            var job = AddJob();
            job.Status = TestJobStatus.Failed;
            job.Error = TestJobManager.InitializationTimeoutError;
            job.InitializationTimedOut = true;
            job.UnityRunId = "synthetic-late-timeout-run";
            var service = RestoreCallbacks();

            service.RunFinished(ResultStub.Suite(new ResultStub("Late.Pass", "Passed")));

            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual(TestJobManager.InitializationTimeoutError, job.Error);
            Assert.AreEqual(1, job.Result.Passed, "The job keeps the result beside the failure.");
            Assert.IsNull(TestJobManager.CurrentJobId);
            Assert.IsFalse(job.InitializationTimedOut);
        }

        /// <summary>A run that timed out before RunStarted, with a native API that the test controls.</summary>
        private TestRunnerService TimedOutRun(TestJob job, Func<string, bool> query, Action<string> cancel)
        {
            job.StartedUnixMs -= 20_000;
            TestJobManager.OnRunScheduled(job.JobId, "synthetic-timeout-run");
            var service = RestoreCallbacks();
            service.QueryNativeRun = query;
            service.CancelNativeRun = cancel;
            Assert.AreEqual(TestJobStatus.Failed, TestJobManager.GetJob(job.JobId).Status);
            return service;
        }

        private static void MonitorOnce(TestRunnerService service) => InvokeService(service, "CompleteRunWhenIdle");

        private static void InvokeService(TestRunnerService service, string name) =>
            typeof(TestRunnerService).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(service, null);

        [Test]
        public void InitializationTimeout_CancellationIsRetriedAfterAFailedActivityQuery()
        {
            bool? active = null;
            var cancelled = new List<string>();
            var job = AddJob();
            var service = TimedOutRun(job, _ => active ?? throw new InvalidOperationException("Unity is reloading."), cancelled.Add);

            service.RunStarted(null);
            CollectionAssert.IsEmpty(cancelled, "The state is unknown.");
            active = true;
            MonitorOnce(service);
            MonitorOnce(service);
            CollectionAssert.AreEqual(new[] { "synthetic-timeout-run" }, cancelled, "It is cancelled once.");

            active = false;
            MonitorOnce(service);
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.AreEqual(TestJobManager.InitializationTimeoutError, job.Error);
        }

        [Test]
        public void InitializationTimeout_FailedCancellationIsRetriedUntilItSucceeds()
        {
            int attempts = 0;
            var service = TimedOutRun(AddJob(), _ => true, _ =>
            {
                if (++attempts < 3) throw new InvalidOperationException("Unity is busy.");
            });

            service.RunStarted(null);
            Assert.AreEqual(1, attempts);
            for (int i = 0; i < 4; i++) MonitorOnce(service);
            Assert.AreEqual(3, attempts, "The third attempt succeeded.");
        }

        [TestCase(false, false, 1)]
        [TestCase(true, false, 1)]
        [TestCase(false, true, 0)]
        public void InitializationTimeout_OnlyAnUnsentCancellationIsSentAfterReload(bool sentBefore, bool finishedBefore, int expected)
        {
            bool? active = null;
            Func<string, bool> query = _ => active ?? throw new InvalidOperationException("Unity is reloading.");
            var cancelled = new List<string>();
            var job = AddJob();
            var service = TimedOutRun(job, query, cancelled.Add);
            if (sentBefore) active = true;
            service.RunStarted(null);
            active = null;
            if (finishedBefore) service.OnError("Unity test run failed.");
            // End the recovery window directly instead of waiting for it.
            InvokeService(service, "StopMonitoringUnconfirmedRun");
            StringAssert.Contains(TestRunnerService.NativeStateUnconfirmedError, job.Error);

            // Reload scripts: the jobs come back from SessionState, for a new service.
            InvokeManager("BeforeAssemblyReload");
            service.Dispose();
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            InvokeManager("TryRestoreFromSessionState");
            ServiceField.SetValue(null, new TestRunnerService { QueryNativeRun = query, CancelNativeRun = cancelled.Add });
            service = RestoreCallbacks();
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId, "The run may still be active.");
            active = true;
            MonitorOnce(service);
            Assert.AreEqual(expected, cancelled.Count);

            active = false;
            MonitorOnce(service);
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.AreEqual(TestJobManager.InitializationTimeoutError, _jobs[job.JobId].Error);
        }

        [Test]
        public void InitializationTimeout_IsNotCancelledBeforeRunStarted()
        {
            var cancelled = new List<string>();
            var service = TimedOutRun(AddJob(), _ => true, cancelled.Add);

            MonitorOnce(service);
            CollectionAssert.IsEmpty(cancelled, "Unity has not captured the open scenes yet.");
            service.RunStarted(null);
            CollectionAssert.AreEqual(new[] { "synthetic-timeout-run" }, cancelled);
        }

        [Test]
        public void InitializationTimeout_FinishedRunKeepsItsResultAndCleansUpUndisturbed()
        {
            bool? active = null;
            var cancelled = new List<string>();
            var job = AddJob();
            var service = TimedOutRun(job, _ => active ?? throw new InvalidOperationException("Unity is reloading."), cancelled.Add);
            service.RunStarted(null);

            service.RunFinished(ResultStub.Suite(new ResultStub("Late.Pass", "Passed")));
            Assert.IsTrue(job.NativeCleanupPending);
            Assert.AreEqual(1, job.Result.Passed);
            active = true;
            MonitorOnce(service);
            CollectionAssert.IsEmpty(cancelled, "Only Unity's cleanup is left.");

            active = false;
            MonitorOnce(service);
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual(TestJobManager.InitializationTimeoutError, job.Error);
            Assert.AreEqual(1, job.Result.Passed);
        }

        [Test]
        public void InitializationTimeout_WithoutNativeRunApi_WaitsForTheRunToFinish()
        {
            var job = AddJob();
            var service = TimedOutRun(job, null, null);

            service.RunStarted(null);
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId, "Unity still runs the tests.");
            Assert.Throws<InvalidOperationException>(() => TestJobManager.StartJob(TestMode.EditMode));

            service.RunFinished(ResultStub.Suite(new ResultStub("Late.Pass", "Passed")));
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual(TestJobManager.InitializationTimeoutError, job.Error);
            Assert.AreEqual(1, job.Result.Passed);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ClearStuckJob_ReportsAJobThatOnlyHeldTheRunner(bool finished)
        {
            var job = AddJob();
            var service = finished ? RestoreCallbacks() : TimedOutRun(job, _ => true, _ => { });
            if (finished)
            {
                TestJobManager.OnRunScheduled(job.JobId, "synthetic-finished-run");
                typeof(TestRunnerService).GetField("_unityRunId", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, "synthetic-finished-run");
                service.QueryNativeRun = _ => true;
                service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Pass", "Passed")));
            }
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId);

            Assert.IsTrue(TestJobManager.ClearStuckJob());
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.AreEqual(finished ? TestJobStatus.Succeeded : TestJobStatus.Failed, job.Status);
            Assert.AreEqual(finished ? null : TestJobManager.InitializationTimeoutError, job.Error, "Its own outcome stands.");
            Assert.IsFalse(TestJobManager.ClearStuckJob(), "Nothing is left to clear.");
        }

        /// <summary>The GUID of the run that these tests are part of, or null in Test Framework 1.1.</summary>
        private static string OuterRunId()
        {
            var holder = typeof(TestRunnerApi).GetProperty("m_testJobDataHolder", PrivateStatic)?.GetValue(null);
            if (holder == null) return null;
            var runners = (IEnumerable)holder.GetType().GetMethod("GetAllRunners").Invoke(holder, null);
            var runner = runners.Cast<object>().First(r => (bool)r.GetType().GetMethod("IsRunningJob").Invoke(r, null));
            var data = runner.GetType().GetMethod("GetData").Invoke(runner, null);
            return (string)data.GetType().GetField("guid").GetValue(data);
        }

        [Test]
        public void NativeCleanup_PreservesResultAndPreferencesAcrossReload()
        {
            // Use the outer test run's GUID only for a read-only activity query. Never
            // cancel it or schedule a nested run. Its native teardown is still pending.
            string nativeId = OuterRunId() ?? "synthetic-active-run";
            var job = AddJob();
            TestJobManager.OnRunScheduled(job.JobId, nativeId);
            var service = RestoreCallbacks();
            EnsureNativeRunApi(service, nativeId);
            SessionState.SetBool("TestRunnerNoThrottle_SettingsCaptured", false);
            EditorPrefs.SetInt("ApplicationIdleTime", 9);
            EditorPrefs.SetInt("InteractionMode", 0);
            TestRunnerNoThrottle.ApplyNoThrottlingPreemptive();

            service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Pass", "Passed")));
            Assert.AreEqual(TestJobStatus.Succeeded, job.Status);
            Assert.IsTrue(job.NativeCleanupPending);
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId);
            Assert.IsTrue(TestRunStatus.IsRunning);
            var callbackType = typeof(TestRunnerNoThrottle).GetNestedType("TestCallbacks", BindingFlags.NonPublic);
            var callback = (IErrorCallbacks)Activator.CreateInstance(callbackType, true);
            callback.RunFinished(null);
            Assert.IsTrue(SessionState.GetBool("TestRunnerNoThrottle_SettingsCaptured", false), "Native cleanup must retain the original preference backup.");
            InvokeManager("BeforeAssemblyReload");
            service.Dispose();
            ServiceField.SetValue(null, null);
            _jobs.Clear();
            ManagerField("_currentJobId").SetValue(null, null);
            InvokeManager("TryRestoreFromSessionState");
            var recovered = _jobs[job.JobId];
            Assert.AreEqual(1, recovered.Result.Passed);
            Assert.AreEqual("Fixture.Pass", recovered.Result.Results.Single().FullName);
            service = RestoreCallbacks();
            Assert.NotNull(service);
            EnsureNativeRunApi(service, nativeId);

            // Emulate native teardown becoming idle after resetting its saved 0/1 values.
            EditorPrefs.SetInt("ApplicationIdleTime", 0);
            EditorPrefs.SetInt("InteractionMode", 1);
            typeof(TestRunnerService).GetField("_unityRunId", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(service, "synthetic-finished-cleanup");
            MonitorOnce(service);

            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.IsFalse(recovered.NativeCleanupPending);
            Assert.AreEqual(1, recovered.Result.Passed);
            Assert.AreEqual(9, EditorPrefs.GetInt("ApplicationIdleTime"));
            Assert.AreEqual(0, EditorPrefs.GetInt("InteractionMode"));
            Assert.IsFalse(SessionState.GetBool("TestRunnerNoThrottle_SettingsCaptured", true));
        }

        [Test]
        public void UnconfirmedNativeCleanup_FailsJobButKeepsOwnershipUntilStateIsKnown()
        {
            var job = AddJob();
            TestJobManager.OnRunScheduled(job.JobId, "synthetic-unconfirmed-run");
            var service = RestoreCallbacks();
            // End the recovery window directly instead of waiting for it.
            InvokeService(service, "StopMonitoringUnconfirmedRun");

            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            StringAssert.Contains("run_tests(clear_stuck=true)", job.Error);
            Assert.IsTrue(job.NativeCleanupPending, "A domain reload must resume the cleanup check.");
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId, "An unconfirmed run must keep ownership.");
            Assert.IsTrue(TestRunStatus.IsRunning);

            // A later callback whose activity query works (the synthetic GUID is idle) releases ownership.
            service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Pass", "Passed")));
            Assert.IsFalse(TestJobManager.HasRunningJob);
            Assert.IsFalse(TestRunStatus.IsRunning);
            Assert.AreEqual(TestJobStatus.Succeeded, job.Status);
            Assert.IsFalse(job.NativeCleanupPending);
        }

        [Test]
        public void InitializationTimeout_UnconfirmedCleanupKeepsItsMessage()
        {
            var job = AddJob();
            job.InitializationTimedOut = true;
            string message = TestRunnerService.NativeStateUnconfirmedError + TestRunnerService.RunErrorMarker + TestJobManager.InitializationTimeoutError;

            TestJobManager.FinalizeCurrentJobFromRunError(message, keepOwnership: true);

            Assert.AreEqual(TestJobStatus.Failed, job.Status);
            Assert.AreEqual(message, job.Error);
            Assert.IsTrue(job.InitializationTimedOut, "A domain reload must still resume the timeout cleanup.");
            Assert.IsTrue(job.NativeCleanupPending);
            Assert.AreEqual(job.JobId, TestJobManager.CurrentJobId);
        }

        [Test]
        public void InitializationTimeout_OtherRunErrorsAreStillReportedAsTheTimeout()
        {
            var job = AddJob();
            job.InitializationTimedOut = true;

            TestJobManager.FinalizeCurrentJobFromRunError("Unity test run failed.", keepOwnership: true);

            Assert.AreEqual(TestJobManager.InitializationTimeoutError, job.Error);
        }

        [Test]
        public void ResultTree_ExcludesEmptySuitesFromIndividualResults()
        {
            var emptySuite = new ResultStub("Fixture.EmptySuite", "Failed") { IsSuite = true };
            var leaf = new ResultStub("Fixture.Test", "Passed");
            var result = TestRunResult.Create(ResultStub.Suite(emptySuite, leaf), new ITestResultAdaptor[] { emptySuite });
            Assert.AreEqual(1, result.Results.Count);
            Assert.AreEqual("Fixture.Test", result.Results[0].FullName);
        }

        [Test]
        public void PlayModeGuard_KeepsOriginalSettingsBackupUntilRecoveredRunFinishes()
        {
            AddJob();
            PlayModeOptionsGuard.Save(false, EnterPlayModeOptions.None);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            // TestRunStatus is transient and initially false after a reload.
            PlayModeOptionsGuard.RestoreIfIdle();
            Assert.IsTrue(PlayModeOptionsGuard.IsPending);
            Assert.IsTrue(EditorSettings.enterPlayModeOptionsEnabled);
            var service = RestoreCallbacks();
            service.RunFinished(ResultStub.Suite(new ResultStub("Fixture.Pass", "Passed")));
            Assert.IsFalse(PlayModeOptionsGuard.IsPending);
            Assert.IsFalse(EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(EnterPlayModeOptions.None, EditorSettings.enterPlayModeOptions);
        }

        [Test]
        public void FailedRun_ReturnsSummaryWithoutDetailsUnlessRequested()
        {
            var job = AddJob();
            job.Status = TestJobStatus.Failed;
            job.Result = TestRunResult.Create(ResultStub.Suite(new ResultStub("Fixture.Fail", "Failed")), Array.Empty<ITestResultAdaptor>());
            var payload = JObject.FromObject(TestJobManager.ToSerializable(job, false, false));
            Assert.AreEqual("failed", (string)payload["status"]);
            Assert.AreEqual(1, (int)payload["result"]["summary"]["failed"]);
            Assert.AreEqual(JTokenType.Null, payload["result"]["results"].Type);
        }

        [Test]
        public void Snapshot_ReportsActualRunInBackgroundSetting()
        {
            var payload = JObject.FromObject(TestJobManager.ToSerializable(AddJob(), false, false));
            Assert.AreEqual(Application.runInBackground, (bool)payload["progress"]["run_in_background"]);
        }

        [Test]
        public void NoThrottle_ErrorBeforeRunStarted_RestoresCapturedPreferences()
        {
            const string activeKey = "TestRunnerNoThrottle_TestRunActive";
            const string capturedKey = "TestRunnerNoThrottle_SettingsCaptured";
            const string idleKey = "TestRunnerNoThrottle_PrevIdleTime";
            const string modeKey = "TestRunnerNoThrottle_PrevInteractionMode";
            bool active = SessionState.GetBool(activeKey, false);
            bool captured = SessionState.GetBool(capturedKey, false);
            int previousIdle = SessionState.GetInt(idleKey, 4);
            int previousMode = SessionState.GetInt(modeKey, 0);
            bool hadIdle = EditorPrefs.HasKey("ApplicationIdleTime");
            bool hadMode = EditorPrefs.HasKey("InteractionMode");
            int idle = EditorPrefs.GetInt("ApplicationIdleTime", 4);
            int mode = EditorPrefs.GetInt("InteractionMode", 0);
            try
            {
                SessionState.SetBool(capturedKey, false);
                EditorPrefs.SetInt("ApplicationIdleTime", 7);
                EditorPrefs.SetInt("InteractionMode", 0);
                TestRunnerNoThrottle.ApplyNoThrottlingPreemptive();
                Assert.AreEqual(0, EditorPrefs.GetInt("ApplicationIdleTime"));
                Assert.AreEqual(1, EditorPrefs.GetInt("InteractionMode"));

                var callbackType = typeof(TestRunnerNoThrottle).GetNestedType("TestCallbacks", BindingFlags.NonPublic);
                var callback = Activator.CreateInstance(callbackType, true) as IErrorCallbacks;
                Assert.NotNull(callback, "Initialization errors must be observed even before RunStarted.");
                callback.OnError("Prebuild setup failed");

                Assert.AreEqual(7, EditorPrefs.GetInt("ApplicationIdleTime"));
                Assert.AreEqual(0, EditorPrefs.GetInt("InteractionMode"));
                Assert.IsFalse(SessionState.GetBool(activeKey, true));
                Assert.IsFalse(SessionState.GetBool(capturedKey, true));
            }
            finally
            {
                SessionState.SetBool(activeKey, active);
                SessionState.SetBool(capturedKey, captured);
                SessionState.SetInt(idleKey, previousIdle);
                SessionState.SetInt(modeKey, previousMode);
                if (hadIdle) EditorPrefs.SetInt("ApplicationIdleTime", idle);
                else EditorPrefs.DeleteKey("ApplicationIdleTime");
                if (hadMode) EditorPrefs.SetInt("InteractionMode", mode);
                else EditorPrefs.DeleteKey("InteractionMode");
                typeof(TestRunnerNoThrottle).GetMethod("ForceEditorToApplyInteractionPrefs", PrivateStatic).Invoke(null, null);
            }
        }

        private sealed class ResultStub : ITestResultAdaptor
        {
            private readonly ITestResultAdaptor[] _children;
            public ResultStub(string name, string state, string message = null, params ITestResultAdaptor[] children)
            {
                Name = FullName = name;
                ResultState = state;
                Message = message;
                _children = children;
            }
            public static ResultStub Suite(params ITestResultAdaptor[] children) => new ResultStub("Suite", "Failed", null, children);
            public bool IsSuite { get; set; }
            public ITestAdaptor Test => new TestStub(FullName, IsSuite || HasChildren);
            public string Name { get; }
            public string FullName { get; }
            public string ResultState { get; }
            public TestStatus TestStatus => ResultState == "Passed" ? TestStatus.Passed : TestStatus.Failed;
            public double Duration => 0.1;
            public DateTime StartTime => DateTime.UtcNow;
            public DateTime EndTime => DateTime.UtcNow;
            public string Message { get; }
            public string StackTrace => "Fixture.cs:12";
            public int AssertCount => 1;
            public int FailCount => HasChildren ? _children.Sum(c => c.FailCount) : ResultState == "Failed" ? 1 : 0;
            public int PassCount => HasChildren ? _children.Sum(c => c.PassCount) : ResultState == "Passed" ? 1 : 0;
            public int SkipCount => 0;
            public int InconclusiveCount => 0;
            public bool HasChildren => _children.Length > 0;
            public IEnumerable<ITestResultAdaptor> Children => _children;
            public string Output => "test output";
            public TNode ToXml() => new TNode("test-case");
        }

        private sealed class TestStub : ITestAdaptor
        {
            public TestStub(string name, bool isSuite) { Name = name; IsSuite = isSuite; }
            public string Id => Name;
            public string Name { get; }
            public string FullName => Name;
            public int TestCaseCount => IsSuite ? 0 : 1;
            public bool HasChildren => false;
            public bool IsSuite { get; }
            public IEnumerable<ITestAdaptor> Children => Array.Empty<ITestAdaptor>();
            public ITestAdaptor Parent => null;
            public int TestCaseTimeout => 0;
            public ITypeInfo TypeInfo => null;
            public IMethodInfo Method => null;
            public object[] Arguments => Array.Empty<object>();
            public string[] Categories => Array.Empty<string>();
            public bool IsTestAssembly => false;
            public RunState RunState => RunState.Runnable;
            public string Description => null;
            public string SkipReason => null;
            public string ParentId => null;
            public string ParentFullName => null;
            public string UniqueName => Name;
            public string ParentUniqueName => null;
            public int ChildIndex => 0;
            public TestMode TestMode => TestMode.EditMode;
        }
    }
}
