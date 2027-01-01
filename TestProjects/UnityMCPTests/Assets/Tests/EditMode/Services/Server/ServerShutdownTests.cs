using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Server;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows.Components.Connection;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services.Server
{
    public class ServerShutdownTests
    {
        private const string Url = "http://127.0.0.1:59997";
        private string savedUrl, savedOrigin;
        private Fixture fixture;
        private Service service;

        [SetUp]
        public void SetUp()
        {
            savedUrl = EditorPrefs.HasKey(EditorPrefKeys.HttpBaseUrl) ? EditorPrefs.GetString(EditorPrefKeys.HttpBaseUrl) : null;
            savedOrigin = EditorPrefs.HasKey(EditorPrefKeys.LastLocalHttpServerOrigin) ? EditorPrefs.GetString(EditorPrefKeys.LastLocalHttpServerOrigin) : null;
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, Url);
            EditorPrefs.SetString(EditorPrefKeys.LastLocalHttpServerOrigin, Url);
            fixture = new Fixture();
            service = new Service(fixture);
        }

        [TearDown]
        public void TearDown()
        {
            Restore(EditorPrefKeys.HttpBaseUrl, savedUrl);
            Restore(EditorPrefKeys.LastLocalHttpServerOrigin, savedOrigin);
        }

        static void Restore(string key, string value)
        {
            if (value == null) EditorPrefs.DeleteKey(key);
            else EditorPrefs.SetString(key, value);
        }

        [Test]
        public void StoppingOnePortPreservesTheOtherPortsLaunch()
        {
            int port = 54101;
            while (new PidFileManager(port).HasLaunchRecord || new PidFileManager(port + 1).HasLaunchRecord)
            {
                port += 2;
                Assert.Less(port, 65535, "No unused pair of test ports");
            }
            var first = new PidFileManager(port);
            var second = new PidFileManager(port + 1);
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;
            string path = Path.Combine(dir, $"mcp_http_{port}.pid");
            string url = $"http://127.0.0.1:{port}";
            try
            {
                File.WriteAllText(path, fixture.Pid.ToString());
                first.StoreHandshake(path, fixture.Token);
                EditorPrefs.SetString(first.OriginKey, url);
                second.StoreHandshake(Path.Combine(dir, $"mcp_http_{port + 1}.pid"), "second");
                EditorPrefs.SetString(second.OriginKey, $"http://127.0.0.1:{port + 1}");
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, url);

                var otherEditor = new ServerManagementService(fixture, processTerminator: fixture);
                Assert.IsTrue(otherEditor.StopLocalHttpServer());
                Assert.AreEqual(1, fixture.Terminations);
                Assert.IsFalse(first.HasLaunchRecord);
                Assert.IsFalse(File.Exists(path));
                Assert.IsTrue(new PidFileManager(port + 1).TryGetHandshake(out _, out var token));
                Assert.AreEqual("second", token);
            }
            finally
            {
                first.ClearTracking();
                second.ClearTracking();
                Directory.Delete(dir, true);
            }
        }

        [TestCase(false, TransportMode.Http, false)]
        [TestCase(true, TransportMode.Http, true)]
        [TestCase(true, TransportMode.Stdio, false)]
        public void StopButtonOnlyDisconnectsHttpAfterConfirmedExit(bool verified, TransportMode mode, bool disconnect)
        {
            var bridge = new Bridge { Mode = mode };
            bool called = false;
            var custom = new ButtonServer(fixture) { Stop = () => { called = true; return verified; } };
            Assert.AreEqual(verified, McpConnectionSection.StopHttpServerAsync(custom, bridge).GetAwaiter().GetResult());
            Assert.IsTrue(called, "The derived server's interface implementation must handle Stop");
            Assert.AreEqual(disconnect, bridge.Stopped);
        }

        [Test]
        public void StopButtonLeavesAReplacementHttpSessionConnected()
        {
            var original = MCPServiceLocator.TransportManager;
            var manager = new TransportManager();
            var client = new FakeTransportClient();
            manager.Configure(() => client, () => client);
            var bridge = new Bridge { Mode = TransportMode.Http };
            try
            {
                MCPServiceLocator.Register(manager);
                manager.StartAsync(TransportMode.Http).GetAwaiter().GetResult();
                var custom = new ButtonServer(fixture) { Stop = () => manager.StartAsync(TransportMode.Http).GetAwaiter().GetResult() };
                Assert.IsTrue(McpConnectionSection.StopHttpServerAsync(custom, bridge).GetAwaiter().GetResult());
                Assert.IsFalse(bridge.Stopped);
            }
            finally { MCPServiceLocator.Register(original); }
        }

        [Test]
        public void StopButtonKeepsBridgeWhenLaunchCannotBeVerified()
        {
            var bridge = new Bridge { Mode = TransportMode.Http };
            var server = new ServerManagementService(fixture, fixture, fixture);
            fixture.CanVerify = false;
            Assert.IsFalse(McpConnectionSection.StopHttpServerAsync(server, bridge).GetAwaiter().GetResult());
            Assert.IsFalse(bridge.Stopped);
            Assert.Zero(fixture.Terminations);
        }

        private sealed class ButtonServer : ServerManagementService, IServerManagementService
        {
            internal ButtonServer(Fixture f) : base(f, f, f) { }
            internal Func<bool> Stop;
            bool IServerManagementService.StopLocalHttpServer() => Stop();
        }

        private sealed class Bridge : BridgeControlService, IBridgeControlService
        {
            internal TransportMode Mode;
            internal bool Stopped;
            bool IBridgeControlService.IsRunning => true;
            TransportMode? IBridgeControlService.ActiveMode => Mode;
            Task IBridgeControlService.StopAsync() { Stopped = true; return Task.CompletedTask; }
        }

        [Test]
        public void CooperativeExitDoesNotKillOrClearAReplacement()
        {
            service.OnRequest = () => { fixture.Alive = false; fixture.Pid++; };
            Assert.IsTrue(service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            Assert.Zero(fixture.Terminations);
            Assert.IsFalse(fixture.Cleared || fixture.Deleted);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ManualStopIgnoresADeadLaunchWithoutClearingTracking(bool synchronous)
        {
            fixture.RecordedPid = 23456;
            fixture.Args = "mcp-for-unity--transporthttp";
            Assert.IsTrue(synchronous ? service.StopLocalHttpServer()
                : service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            Assert.IsFalse(service.Requested);
            Assert.AreEqual(1, fixture.Terminations);
            Assert.IsFalse(fixture.Deleted || fixture.Cleared);
        }

        [TestCase("token")]
        [TestCase("pid")]
        [TestCase("listener")]
        [TestCase("removed")]
        [TestCase("created")]
        public void ManualStopRechecksTheSameLaunchRecordAndListener(string change)
        {
            fixture.HasHandshake = change != "created";
            fixture.RecordedPid = 23456;
            fixture.Args = "mcp-for-unity--transporthttp";
            service.OnHealth = () =>
            {
                if (change == "token") fixture.Token = "new-launch";
                if (change == "pid") fixture.RecordedPid++;
                if (change == "listener") fixture.Pid++;
                if (change == "removed") fixture.HasHandshake = false;
                if (change == "created") fixture.HasHandshake = true;
            };
            Assert.IsFalse(service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            Assert.Zero(fixture.Terminations);
            Assert.IsFalse(fixture.Deleted || fixture.Cleared);
        }

        [TestCase("pid")]
        [TestCase("token")]
        [TestCase("url")]
        [TestCase("listeners")]
        [TestCase("identity")]
        [TestCase("command")]
        public void LegacyFallbackCannotRetargetAfterAwait(string change)
        {
            service.Result = ServerManagementService.ShutdownResult.Legacy;
            service.OnRequest = () =>
            {
                if (change == "pid") fixture.Pid++;
                if (change == "token") fixture.Token = "replacement";
                if (change == "url") EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:59998");
                if (change == "listeners") fixture.Multiple = true;
                if (change == "identity") fixture.CanVerify = false;
                if (change == "command") fixture.Args += "other";
            };
            Assert.IsFalse(service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            Assert.IsTrue(service.Requested);
            Assert.Zero(fixture.Terminations);
            Assert.IsFalse(fixture.Cleared || fixture.Deleted);
        }

        [Test]
        public void RefusalNeverFallsBackToKillingAProcess()
        {
            service.Result = ServerManagementService.ShutdownResult.Refused;
            Assert.IsFalse(service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            Assert.Zero(fixture.Terminations);
            Assert.IsFalse(fixture.Cleared || fixture.Deleted);
        }

        [Test]
        public void ConfirmedLegacyServerCanStillBeStoppedManually()
        {
            service.Result = ServerManagementService.ShutdownResult.Legacy;
            Assert.IsTrue(service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            Assert.AreEqual(1, fixture.Terminations);
            Assert.IsTrue(fixture.Cleared && fixture.Deleted);
        }

        [Test]
        public void MismatchedListenerOrLaunchOriginCannotReceiveToken()
        {
            fixture.Multiple = true;
            Assert.IsFalse(service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            fixture.Multiple = false;
            EditorPrefs.SetString(EditorPrefKeys.LastLocalHttpServerOrigin, "http://127.0.0.2:59997");
            Assert.IsFalse(service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            Assert.IsFalse(service.Requested);
            Assert.Zero(fixture.Terminations);
        }

        [Test]
        public void QuittingWithoutALocalRegistrationDoesNotStopTheServer()
        {
            Assert.IsFalse(service.StopManagedLocalHttpServer());
            Assert.Zero(fixture.Terminations);
            Assert.IsFalse(fixture.Cleared || fixture.Deleted);
        }

        [Test]
        public void RepositoryDirectoryNameDoesNotIdentifyAnUntrackedServer()
        {
            fixture.HasHandshake = false;
            fixture.Args = "python-mhttp.server59997--directory/repos/mcp-for-unity/docs";
            Assert.IsFalse(service.StopLocalHttpServerAsync().GetAwaiter().GetResult());
            Assert.Zero(fixture.Terminations);
        }

        private class Service : ServerManagementService
        {
            internal Action OnRequest, OnHealth;
            internal override Task<bool> IsUnityServerAsync(System.Net.Http.HttpClient client, Uri origin)
            {
                OnHealth?.Invoke();
                return Task.FromResult(true);
            }
            internal bool Requested;
            internal ShutdownResult Result = ShutdownResult.Accepted;

            internal Service(Fixture f) : base(f, f, f) { }

            internal override Task<ShutdownResult> RequestShutdownAsync(Uri origin, int pid, string token)
            {
                Requested = true;
                Assert.AreEqual(new Uri(Url), origin);
                Assert.AreEqual(12345, pid);
                Assert.AreEqual("launch-token", token);
                OnRequest?.Invoke();
                return Task.FromResult(Result);
            }
        }

        private class Fixture : IProcessDetector, IPidFileManager, IProcessTerminator
        {
            internal bool Alive = true, CanVerify = true, HasHandshake = true;
            internal bool Multiple, Deleted, Cleared;
            internal int Terminations, Pid = 12345;
            internal int? RecordedPid;
            internal string Token = "launch-token", Args = "--unity-instance-tokenlaunch-token";
            public bool Terminate(int pid) { Terminations++; Alive = false; return true; }
            public bool ProcessExists(int pid) => pid == Pid && Alive;
            public int GetCurrentProcessId() => 42;
            public bool LooksLikeMcpServerProcess(int pid) => true;
            public List<int> GetListeningProcessIdsForPort(int port) => Multiple
                ? new List<int> { Pid, 67890 } : new List<int> { Pid };
            public string NormalizeForMatch(string value) => value;
            public bool TryGetProcessCommandLine(int pid, out string args)
            { args = Args; return CanVerify; }
            public string GetPidFilePath(int port) => "fixture.pid";
            public string GetPidDirectory() => "fixture";
            public bool TryReadPid(string file, out int pid) { pid = RecordedPid ?? Pid; return true; }
            public bool TryGetPortFromPidFilePath(string file, out int port) { port = 59997; return true; }
            public void DeletePidFile(string file) { Deleted = true; }
            public void StoreHandshake(string file, string token) { }
            public bool TryGetHandshake(out string file, out string token)
            { file = "fixture.pid"; token = Token; return HasHandshake; }
            public void StoreTracking(int pid, int port, string hash = null) { }
            public bool TryGetStoredPid(int port, out int pid) { pid = 0; return false; }
            public string GetStoredArgsHash() => "";
            public void ClearTracking() { Cleared = true; }
            public string ComputeShortHash(string value) => value;
        }
    }
}
