using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Server;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows;
using MCPForUnity.Editor.Windows.Components.Advanced;
using MCPForUnity.Editor.Windows.Components.ClientConfig;
using MCPForUnity.Editor.Windows.Components.Connection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace MCPForUnityTests.Editor.Windows
{
    public class FocusRefreshTestWindow : EditorWindow
    {
        internal void ShowForPanelTest()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("This test requires a live Editor panel.");
            Show();
        }

        internal void DisposeWindow()
        {
            if (rootVisualElement.panel == null) DestroyImmediate(this);
            else Close();
        }
    }

    public class WindowFocusRefreshTests : TransportPreferenceTestBase
    {
        private object[] originalServices;
        private FocusRefreshTestWindow window;
        private string fixtureDir;
        private readonly Dictionary<string, string> savedStrings = new();
        private readonly HashSet<string> existingPrefs = new();
        private bool savedAllowLan, hadAllowLan, savedLock, hadLock;

        [SetUp]
        public void Setup()
        {
            originalServices = new object[]
            {
                MCPServiceLocator.Bridge, MCPServiceLocator.Client, MCPServiceLocator.Paths, MCPServiceLocator.Platform,
                MCPServiceLocator.Server, MCPServiceLocator.TransportManager, MCPServiceLocator.Deployment
            };
            hadAllowLan = EditorPrefs.HasKey(EditorPrefKeys.AllowLanHttpBind);
            savedAllowLan = EditorPrefs.GetBool(EditorPrefKeys.AllowLanHttpBind, false);
            hadLock = EditorPrefs.HasKey(EditorPrefKeys.LockCursorConfig);
            savedLock = EditorPrefs.GetBool(EditorPrefKeys.LockCursorConfig, false);
            EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, false);
            string[] keys = { EditorPrefKeys.GitUrlOverride, EditorPrefKeys.UvxPathOverride,
                EditorPrefKeys.ClaudeCliPathOverride, EditorPrefKeys.HttpBaseUrl, EditorPrefKeys.HttpTransportScope,
                EditorPrefKeys.HttpRemoteBaseUrl, EditorPrefKeys.ApiKey,
                EditorPrefKeys.ClientProjectDirOverride, EditorPrefKeys.LastSelectedClientId };
            foreach (string key in keys)
            {
                if (EditorPrefs.HasKey(key)) existingPrefs.Add(key);
                savedStrings[key] = EditorPrefs.GetString(key, string.Empty);
            }
            fixtureDir = Path.Combine(Path.GetTempPath(), "mcp-window-refresh-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(fixtureDir, "Server"));
            File.WriteAllText(Path.Combine(fixtureDir, "Server", "pyproject.toml"), "[project]\nname = 'refresh-fixture'\n");
            EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, fixtureDir);
            EditorPrefs.SetString(EditorPrefKeys.UvxPathOverride, "fixture-uvx");
            EditorPrefs.SetString(EditorPrefKeys.ClaudeCliPathOverride, Path.Combine(fixtureDir, "missing-claude"));
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8080");
            EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "local");
            EditorPrefs.SetString(EditorPrefKeys.ClientProjectDirOverride, string.Empty);
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
        }

        [TearDown]
        public void Cleanup()
        {
            // A global reset would dispose the test runner that is executing this suite over MCP.
            foreach (var service in originalServices) MCPServiceLocator.Register(service);
            foreach (var pair in savedStrings)
            {
                if (existingPrefs.Contains(pair.Key)) EditorPrefs.SetString(pair.Key, pair.Value);
                else EditorPrefs.DeleteKey(pair.Key);
            }
            savedStrings.Clear();
            existingPrefs.Clear();
            if (hadAllowLan) EditorPrefs.SetBool(EditorPrefKeys.AllowLanHttpBind, savedAllowLan);
            else EditorPrefs.DeleteKey(EditorPrefKeys.AllowLanHttpBind);
            if (hadLock) EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, savedLock);
            else EditorPrefs.DeleteKey(EditorPrefKeys.LockCursorConfig);
            if (window != null) window.DisposeWindow();
            if (Directory.Exists(fixtureDir)) Directory.Delete(fixtureDir, true);
        }

        [UnityTest]
        public IEnumerator AdvancedRefresh_ReturnsBeforeSlowValidation_AndUpdatesFieldsSilently()
        {
            bool hasGraphics = SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null;
            if (hasGraphics) TestWindow.Show();
            var paths = new SlowPathResolver();
            MCPServiceLocator.Register<IPathResolverService>(paths);
            var root = CreateRoot("Advanced", "McpAdvancedSection");
            var section = UninitializedSection<McpAdvancedSection>(root);
            int callbacks = 0;
            var gitUrl = root.Q<TextField>("git-url-override");
            gitUrl.RegisterValueChangedCallback(_ => callbacks++);
            root.Q<Toggle>("debug-logs-toggle").RegisterValueChangedCallback(_ => callbacks++);
            root.Q<TextField>("deploy-source-path").RegisterValueChangedCallback(_ => callbacks++);
            int mainThread = Thread.CurrentThread.ManagedThreadId;
            var watch = Stopwatch.StartNew();
            section.UpdatePathOverrides();
            watch.Stop();
            Assert.Less(watch.ElapsedMilliseconds, 200, "Focus refresh waited for an executable probe on the UI thread.");
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (!paths.validationCompleted && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.IsTrue(paths.validationCompleted, "Asynchronous validation did not finish.");
            Assert.AreNotEqual(mainThread, paths.validationThreadId, "Executable validation ran on the UI thread.");
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<TextField>("uv-path-override").value == "fixture-uvx");
            Assert.AreEqual(0, callbacks);
            Assert.AreEqual(fixtureDir, EditorPrefs.GetString(EditorPrefKeys.GitUrlOverride), "Read-only refresh normalized a preference.");
            if (hasGraphics)
            {
                gitUrl.value = "callback-probe";
                Assert.AreEqual(1, callbacks, "A normal field edit must reach the registered callback.");
            }
        }

        [UnityTest]
        public IEnumerator ClientRefresh_LeavesCustomEntryAlone_AndLiveModelChangesOnlyAfterWorkerCompletes()
        {
            var paths = new SlowPathResolver();
            MCPServiceLocator.Register<IPathResolverService>(paths);
            // Automatic updates skip entries with custom headers.
            const string original = "{\"mcpServers\":{\"unityMCP\":{\"url\":\"http://127.0.0.1:1/mcp\",\"headers\":{\"X-Fixture\":\"keep\"}}}}";
            var client = WithConfig(new FixtureJsonClient(), original);
            var section = ShowClient(client, out var root);
            // Focus refresh reuses the window. Opening it and cloning UXML are setup costs.
            var watch = Stopwatch.StartNew();
            section.RefreshSelectedClient();
            watch.Stop();
            Assert.Less(watch.ElapsedMilliseconds, 200);
            Assert.AreEqual(McpStatus.NotConfigured, client.Status);
            Assert.AreEqual(ConfiguredTransport.Unknown, client.ConfiguredTransport);
            Assert.IsFalse(root.Q<Button>("configure-button").enabledSelf, "Configure could replace an entry that was not read yet.");
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Label>("client-status").text != "Checking...");
            Assert.IsTrue(paths.validationCompleted);
            Assert.AreNotEqual(Thread.CurrentThread.ManagedThreadId, paths.validationThreadId);
            Assert.AreEqual(McpStatus.IncorrectPath, client.Status);
            Assert.AreEqual(ConfiguredTransport.Http, client.ConfiguredTransport);
            Assert.IsTrue(root.Q<Button>("configure-button").enabledSelf);
            Assert.AreEqual(original, File.ReadAllText(client.GetConfigPath()), "Window refresh rewrote a custom client entry.");
            Assert.AreEqual(fixtureDir, EditorPrefs.GetString(EditorPrefKeys.GitUrlOverride));
        }

        [UnityTest]
        public IEnumerator FocusAfterExternalEdit_DiscardsTheInFlightRegistration()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            using var release = new ManualResetEventSlim(false);
            int reads = 0;
            var client = new FixtureJsonClient();
            client.AfterWorkerRead = () => { Interlocked.Increment(ref reads); release.Wait(5000); };
            WithConfig(client, "{'mcpServers':{'unityMCP':{'url':'http://127.0.0.1:8080/mcp'}}}");
            var section = ShowClient(client, out var root);
            var action = root.Q<Button>("configure-button");
            const string replacement = "{'mcpServers':{'unityMCP':{'url':'http://127.0.0.1:2/mcp','headers':{'X-Fixture':'keep'}}}}";
            try
            {
                yield return EditorAsyncRefreshTests.WaitFor(() => Volatile.Read(ref reads) == 1);
                File.WriteAllText(client.GetConfigPath(), replacement);
                section.RefreshSelectedClient();
                Assert.IsFalse(action.enabledSelf);
            }
            finally { release.Set(); }

            yield return EditorAsyncRefreshTests.WaitFor(() => action.enabledSelf);
            Assert.AreEqual("Configure", action.text, "The previous registration still offered Unregister.");
            Assert.AreEqual(McpStatus.IncorrectPath, client.Status);
            Assert.AreEqual(replacement, File.ReadAllText(client.GetConfigPath()));
        }

        [UnityTest]
        public IEnumerator ManualPreview_ShowsNewEndpointWithoutRewritingTheClient()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            EditorConfigurationCache.Instance.SetHttpTransportScope("remote");
            HttpEndpointUtility.SaveBaseUrl("https://original.invalid");
            EditorPrefs.SetString(EditorPrefKeys.ApiKey, "fixture-preview-key");
            const string original = "{'mcpServers':{'unityMCP':{'url':'https://original.invalid/mcp'}}}";
            var client = WithConfig(new FixtureJsonClient(), original);
            var section = ShowClient(client, out var root);
            var copy = root.Q<Button>("copy-json-button");
            yield return EditorAsyncRefreshTests.WaitFor(() => copy.enabledSelf);

            Assert.AreEqual("fixture-preview-key", HttpEndpointUtility.GetRemoteApiKey());
            HttpEndpointUtility.SaveBaseUrl("https://preview.invalid");
            section.UpdateManualConfiguration();

            yield return EditorAsyncRefreshTests.WaitFor(() => copy.enabledSelf);
            StringAssert.Contains("preview.invalid", root.Q<TextField>("config-json").value);
            StringAssert.DoesNotContain("fixture-preview-key", root.Q<TextField>("config-json").value);
            string saved = File.ReadAllText(client.GetConfigPath());
            StringAssert.DoesNotContain("fixture-preview-key", saved);
            Assert.AreEqual(original, saved);
        }

        [UnityTest]
        public IEnumerator SwitchingToMainThreadPreview_DoesNotRetryThePreviousClientsRepair()
        {
            TestWindow.ShowForPanelTest();
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            using var release = new ManualResetEventSlim(false);
            int finished = 0;
            var first = new FixtureJsonClient("First");
            first.AfterWorkerRead = () => { release.Wait(5000); Interlocked.Increment(ref finished); };
            WithConfig(first, "{}");
            const string original = "{'mcpServers':{'unityMCP':{'url':'http://127.0.0.1:8080/mcp'}}}";
            var second = WithConfig(new FixtureJsonClient("Second") { UseWorker = false }, original);
            var root = CreateRoot("ClientConfig", "McpClientConfigSection");
            var section = new McpClientConfigSection(root, new[] { first, second });
            try
            {
                root.Q<DropdownField>("client-dropdown").value = "Second";
                Assert.AreEqual(McpStatus.Configured, second.Status);
                HttpEndpointUtility.SaveBaseUrl("http://127.0.0.1:8099");
                section.UpdateManualConfiguration();
            }
            finally { release.Set(); }

            yield return EditorAsyncRefreshTests.WaitFor(() => Volatile.Read(ref finished) == 1);
            for (int i = 0; i < 3; i++) yield return null;
            Assert.AreEqual(original, File.ReadAllText(second.GetConfigPath()));
            Assert.AreEqual("Configure", root.Q<Button>("configure-button").text);
        }

        [TestCase("local", "https://other.invalid/mcp", true)]
        [TestCase("remote", "http://127.0.0.1:8080/mcp", false)]
        [TestCase("remote", "https://shared.invalid/mcp", true)]
        public void AutomaticRefreshPreservesAnotherProjectsRegistration(string scope, string url, bool withKey)
        {
            EditorConfigurationCache.Instance.SetHttpTransportScope(scope);
            HttpEndpointUtility.SaveRemoteBaseUrl("https://shared.invalid");
            EditorPrefs.SetString(EditorPrefKeys.ApiKey, "this-project");
            var entry = new JObject { ["url"] = url };
            if (withKey) entry["headers"] = new JObject { [AuthConstants.ApiKeyHeader] = "other-project" };
            string original = new JObject { ["mcpServers"] = new JObject { ["unityMCP"] = entry } }.ToString();
            var client = WithConfig(new FixtureJsonClient(), original);

            var status = client.CheckStatus(attemptAutoRewrite: true);
            Assert.AreEqual(original, File.ReadAllText(client.GetConfigPath()));
            Assert.AreEqual(McpStatus.IncorrectPath, status);
            if (url == HttpEndpointUtility.GetMcpRpcUrl())
            {
                EditorPrefs.SetString(EditorPrefKeys.ApiKey, "other-project");
                Assert.AreEqual(McpStatus.Configured, client.CheckStatus(attemptAutoRewrite: true));
            }
        }

        [UnityTest]
        public IEnumerator ClientRefresh_UpdatesStaleHttpEndpoint()
            => AssertStaleEntryIsUpdated(new FixtureJsonClient(),
                "{\"mcpServers\":{\"unityMCP\":{\"url\":\"http://127.0.0.1:1/mcp\"}}}",
                "http://127.0.0.1:1/", HttpEndpointUtility.GetMcpRpcUrl());

        [UnityTest]
        public IEnumerator ClientRefresh_UpdatesStaleStdioLaunch()
        {
            UseStdio();
            return AssertStaleEntryIsUpdated(new FixtureJsonClient(), StdioJson("uvx"), "==0.0.1", "fixture-uvx");
        }

        [UnityTest]
        public IEnumerator ClientRefresh_UpdatesStaleCodexLaunch()
        {
            UseStdio();
            return AssertStaleEntryIsUpdated(new FixtureCodexClient(Path.Combine(fixtureDir, "project.toml")),
                StdioToml, "==0.0.1", "fixture-uvx");
        }

        private IEnumerator AssertStaleEntryIsUpdated(McpClientConfiguratorBase client, string stale, string removed, string added)
        {
            // Without a source override the launch flags depend on a cache check, which starts uvx.
            EditorPrefs.DeleteKey(EditorPrefKeys.GitUrlOverride);
            var paths = new SlowPathResolver(delay: 0);
            MCPServiceLocator.Register<IPathResolverService>(paths);
            var section = ShowClient(WithConfig(client, stale), out var root);
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Label>("client-status").text == "Configured");
            string updated = File.ReadAllText(client.GetConfigPath());
            StringAssert.DoesNotContain(removed, updated);
            StringAssert.Contains(added, updated);
            // Files can be changed by the client between consecutive focus events.
            File.Delete(client.GetConfigPath());
            section.RefreshSelectedClient();
            Assert.IsFalse(root.Q<Button>("configure-button").enabledSelf);
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Button>("configure-button").enabledSelf);
            Assert.AreEqual(McpStatus.NotConfigured, client.Status);
            Assert.IsFalse(File.Exists(client.GetConfigPath()));
            Assert.AreEqual(0, paths.synchronousPathCalls, "The update resolved executables on the UI thread.");
        }

        [UnityTest]
        public IEnumerator CodexRefresh_UpdatesTheLiveProjectPath()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            string project = Path.Combine(fixtureDir, ".codex", "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(project));
            File.WriteAllText(project, "[mcp_servers.unityMCP]\nurl = \"http://127.0.0.1:8080/mcp\"\n");
            var client = WithConfig(new CodexConfigurator(), "");
            var context = WindowRefreshContext.Capture();
            context.UnityProjectDir = fixtureDir;
            var work = Task.Run(client.CaptureRefresh(context));
            yield return EditorAsyncRefreshTests.WaitFor(() => work.IsCompleted);
            Assert.AreEqual(McpStatus.Configured, work.Result.Status);
            client.ApplyRefresh(work.Result, fresh: true);
            Assert.AreEqual(project, client.GetConfigPath());
        }

        [UnityTest]
        public IEnumerator CodexRecheck_UsesThePathOfTheRemainingRegistration()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            string project = Path.Combine(fixtureDir, "project.toml");
            File.WriteAllText(project, "[mcp_servers.unityMCP]\nurl = \"http://127.0.0.1:1/mcp\"\n");
            var client = WithConfig(new FixtureCodexClient(project),
                "[mcp_servers.unityMCP]\nurl = \"http://127.0.0.1:8080/mcp\"\n");
            Assert.AreEqual(McpStatus.IncorrectPath, client.CheckStatus(false));
            Assert.AreEqual(project, client.GetConfigPath());
            var work = Task.Run(client.CaptureRefresh(WindowRefreshContext.Capture()));
            yield return EditorAsyncRefreshTests.WaitFor(() => work.IsCompleted);
            Assert.AreEqual(McpStatus.IncorrectPath, work.Result.Status);
            File.Delete(project);

            client.ApplyRefresh(work.Result, fresh: true);
            Assert.AreEqual(McpStatus.Configured, work.Result.Status);
            Assert.AreNotEqual(project, client.GetConfigPath());
            Assert.AreEqual(client.GetConfigPath(), work.Result.ConfigPath);
        }

        [UnityTest]
        public IEnumerator ReplacementClientService_CanDeclineAutomaticRepair()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            const string stale = "{\"mcpServers\":{\"unityMCP\":{\"url\":\"http://127.0.0.1:1/mcp\"}}}";
            var client = WithConfig(new FixtureJsonClient(), stale);
            var service = new ReadOnlyClientService(client);
            MCPServiceLocator.Register<IClientConfigurationService>(service);
            var root = CreateRoot("ClientConfig", "McpClientConfigSection");
            var section = new McpClientConfigSection(root);
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Label>("client-status").text != "Checking...");
            Assert.AreEqual(stale, File.ReadAllText(client.GetConfigPath()));
            Assert.AreEqual(McpStatus.IncorrectPath, client.Status);

            HttpEndpointUtility.SaveBaseUrl("http://127.0.0.1:1");
            section.UpdateManualConfiguration();
            Assert.AreEqual(McpStatus.Configured, client.Status);
            Assert.AreEqual("Unregister", root.Q<Button>("configure-button").text);
        }

        [UnityTest]
        public IEnumerator RemovedUvxOverride_DoesNotReplaceGeneratedLaunch()
        {
            if (Application.platform == RuntimePlatform.WindowsEditor) Assert.Ignore("Unix executable fixture.");
            UseStdio();
            var paths = new PathResolverService();
            MCPServiceLocator.Register<IPathResolverService>(paths);
            string uvx = WriteScript("uvx", "printf 'uvx 0.8.0\\n'\n");
            EditorPrefs.SetString(EditorPrefKeys.UvxPathOverride, uvx);
            var first = Task.Run(paths.CaptureWindowResolution());
            yield return EditorAsyncRefreshTests.WaitFor(() => first.IsCompleted);
            Assert.AreEqual(uvx, first.Result.UvxPath);
            File.Delete(uvx);

            var stale = StdioJson("uvx");
            var client = WithConfig(new FixtureJsonClient(), stale);
            ShowClient(client, out var root);
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Label>("client-status").text != "Checking...");
            Assert.AreEqual(stale, File.ReadAllText(client.GetConfigPath()));
        }

        [UnityTest]
        public IEnumerator RemovedSystemUvx_DoesNotReplaceGeneratedLaunch()
        {
            UseStdio();
            string uvx = Path.Combine(fixtureDir, "uvx");
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0) { Uvx = uvx, HasOverride = false });
            string stale = StdioJson("uvx");
            const string http = "{\"mcpServers\":{\"unityMCP\":{\"url\":\"http://127.0.0.1:1/mcp\"}}}";
            foreach (string original in new[] { stale, http })
            {
                File.WriteAllText(uvx, string.Empty);
                var client = WithConfig(new FixtureJsonClient(), original);
                var work = Task.Run(client.CaptureRefresh(WindowRefreshContext.Capture()));
                yield return EditorAsyncRefreshTests.WaitFor(() => work.IsCompleted);
                File.Delete(uvx);
                File.WriteAllText(client.GetConfigPath(), stale);
                client.ApplyRefresh(work.Result, fresh: true);
                Assert.AreEqual(stale, File.ReadAllText(client.GetConfigPath()), original);
            }
        }

        [Test]
        public void RepeatedSetup_AcceptsTheSelectedRenamedUvx()
        {
            UseStdio();
            MCPServiceLocator.Register<IPathResolverService>(new MainThreadPathResolver());
            foreach (var client in new McpClientConfiguratorBase[] { new OpenCodeConfigurator(), new OpenClawConfigurator() })
            {
                WithConfig(client, "{}");
                client.Configure();
                string original = File.ReadAllText(client.GetConfigPath());
                StringAssert.Contains("fixture-uvx", original);
                client.Configure();
                Assert.AreEqual(original, File.ReadAllText(client.GetConfigPath()), client.Id);

                EditorPrefs.DeleteKey(EditorPrefKeys.UvxPathOverride);
                Assert.Throws<InvalidOperationException>(client.Configure);
                EditorPrefs.SetString(EditorPrefKeys.UvxPathOverride, "fixture-uvx");
                Assert.AreEqual(original, File.ReadAllText(client.GetConfigPath()), client.Id);
            }
        }

        [UnityTest]
        public IEnumerator RemovedUvx_DoesNotReplaceOpenCodeOrOpenClawHttpEntries()
        {
            string uvx = Path.Combine(fixtureDir, "uvx");
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0) { Uvx = uvx });
            var clients = new McpClientConfiguratorBase[] { new OpenCodeConfigurator(), new OpenClawConfigurator() };
            foreach (var client in clients)
                WithConfig(client, JObject.Parse(client.GetManualSnippet()).ToString(Newtonsoft.Json.Formatting.None));
            UseStdio();
            foreach (var client in clients)
            {
                string original = File.ReadAllText(client.GetConfigPath());
                File.WriteAllText(uvx, string.Empty);
                var work = Task.Run(client.CaptureRefresh(WindowRefreshContext.Capture()));
                yield return EditorAsyncRefreshTests.WaitFor(() => work.IsCompleted);
                Assert.AreEqual(McpStatus.IncorrectPath, work.Result.Status, client.Id);
                File.Delete(uvx);
                client.ApplyRefresh(work.Result, fresh: true);
                Assert.AreEqual(original, File.ReadAllText(client.GetConfigPath()), client.Id);
                Assert.AreEqual(McpStatus.IncorrectPath, client.Status, client.Id);
            }
        }

        [UnityTest]
        public IEnumerator BareUvx_UpdatesThePackageWithoutChangingTheLauncher()
        {
            UseStdio();
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0) { Uvx = "uvx", HasOverride = false, Valid = false });
            var client = WithConfig(new FixtureJsonClient(), StdioJson("uvx"));
            var work = Task.Run(client.CaptureRefresh(WindowRefreshContext.Capture()));
            yield return EditorAsyncRefreshTests.WaitFor(() => work.IsCompleted);
            client.ApplyRefresh(work.Result, fresh: true);
            Assert.AreEqual(McpStatus.Configured, client.Status);
            var entry = JObject.Parse(File.ReadAllText(client.GetConfigPath()))["mcpServers"]["unityMCP"];
            Assert.AreEqual("uvx", (string)entry["command"]);
            StringAssert.DoesNotContain("==0.0.1", entry["args"].ToString());
        }

        [UnityTest]
        public IEnumerator ExistingEntries_AreReadOnAWorker_WithoutUnityApis()
        {
            UseStdio();
            // An absolute launcher path reaches the comparison with the configured uvx.
            string uvx = Path.Combine(fixtureDir, "uvx");
            File.WriteAllText(uvx, string.Empty);
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0) { Uvx = uvx });
            var clients = new[]
            {
                WithConfig(new FixtureJsonClient(), StdioJson(uvx)),
                WithConfig(new FixtureCodexClient(Path.Combine(fixtureDir, "project.toml")), StdioToml),
                WithConfig(new FixtureJsonClient(), "{\"mcpServers\":{\"unityMCP\":{\"url\":\"http://127.0.0.1:1/mcp\"}}}"),
                WithConfig(new FixtureCodexClient(Path.Combine(fixtureDir, "project.toml")),
                    "[mcp_servers.unityMCP]\nurl = \"http://127.0.0.1:1/mcp\"\n")
            };
            var before = clients.Select(client => File.ReadAllText(client.GetConfigPath())).ToArray();
            var all = Task.WhenAll(clients.Select(client => Task.Run(client.CaptureRefresh(WindowRefreshContext.Capture()))));
            yield return EditorAsyncRefreshTests.WaitFor(() => all.IsCompleted);
            CollectionAssert.AreEqual(new[] { McpStatus.VersionMismatch, McpStatus.VersionMismatch, McpStatus.IncorrectPath, McpStatus.IncorrectPath },
                all.Result.Select(result => result.Status), string.Join("\n", all.Result.Select(result => result.Message)));
            CollectionAssert.AreEqual(before, clients.Select(client => File.ReadAllText(client.GetConfigPath())), "A worker wrote a client configuration.");
        }

        [Test]
        public void ClientOutsideTheSharedBase_IsCheckedOnTheMainThread()
            => AssertCheckedOnTheMainThread(new StandaloneClient(), "standalone.json");

        [Test]
        public void ClientFromAnotherPackage_IsCheckedOnTheMainThread()
            => AssertCheckedOnTheMainThread(new PackageClient(), "package.json");

        [UnityTest]
        public IEnumerator CliClientFromAnotherPackage_DescribesItselfOnTheMainThread_WithoutALookupThere()
        {
            UseStdio();
            var paths = new SlowPathResolver(delay: 0);
            MCPServiceLocator.Register<IPathResolverService>(paths);
            MCPServiceLocator.Register<IClientConfigurationService>(new ReadOnlyClientService(new PackageCliClient()));
            var root = CreateRoot("ClientConfig", "McpClientConfigSection");
            new McpClientConfigSection(root);
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Button>("copy-json-button").enabledSelf);
            Assert.AreEqual("Not Configured", root.Q<Label>("client-status").text);
            Assert.AreEqual("package-cli.json", root.Q<TextField>("config-path").value);
            StringAssert.Contains("\"fixture-uvx\"", root.Q<TextField>("config-json").value);
            StringAssert.Contains("Use the package CLI.", root.Q<Label>("installation-steps").text);
            Assert.AreEqual(0, paths.synchronousPathCalls);
        }

        private void AssertCheckedOnTheMainThread(IMcpClientConfigurator client, string path)
        {
            ShowClient(client, out var root);
            Assert.AreEqual("Configured", root.Q<Label>("client-status").text);
            Assert.AreEqual(path, root.Q<TextField>("config-path").value);
            Assert.AreEqual(path + " snippet", root.Q<TextField>("config-json").value);
            Assert.IsTrue(root.Q<Button>("configure-button").enabledSelf);
        }

        [UnityTest]
        public IEnumerator PathServiceWithoutWorkerSupport_IsAskedOnlyOnTheMainThread()
        {
            var paths = new MainThreadPathResolver();
            MCPServiceLocator.Register<IPathResolverService>(paths);
            var context = WindowRefreshContext.Capture();
            int calls = paths.synchronousPathCalls;
            Assert.IsTrue(context.IsCurrent);
            var task = Task.Run(context.Resolve);
            yield return EditorAsyncRefreshTests.WaitFor(() => task.IsCompleted);
            Assert.AreEqual("fixture-uvx", task.Result.Paths.UvxPath);
            Assert.IsTrue(task.Result.Paths.UvxValid);
            Assert.AreEqual(calls, paths.synchronousPathCalls);

            MCPServiceLocator.Register<IPathResolverService>(new PackagePathResolver());
            Assert.IsFalse(context.IsCurrent, "A replacement resolver must invalidate cached paths.");
        }

        [UnityTest]
        public IEnumerator PathResolverSubclass_KeepsItsLauncherSelection()
        {
            MCPServiceLocator.Register<IPathResolverService>(new PackagePathResolver());
            var task = Task.Run(WindowRefreshContext.Capture().Resolve);
            yield return EditorAsyncRefreshTests.WaitFor(() => task.IsCompleted);
            Assert.AreEqual("package-uvx", task.Result.Paths.UvxPath);
        }

        [TestCase("local", true)]
        [TestCase("remote", false)]
        public void RemoteHttpOrFailedOverride_DoesNotStartTheLocalPackage(string scope, bool fallback)
        {
            if (Application.platform == RuntimePlatform.WindowsEditor) Assert.Ignore("Unix fixture; Windows uses the same condition.");
            EditorPrefs.DeleteKey(EditorPrefKeys.GitUrlOverride);
            EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, scope);
            EditorConfigurationCache.Instance.Refresh();
            string marker = Path.Combine(fixtureDir, "started");
            string script = WriteScript("uvx-fallback", $"touch \"{marker}\"\n");
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0) { Uvx = script, Fallback = fallback });
            var context = WindowRefreshContext.Capture().Resolve();
            Assert.IsEmpty(context.DevFlags);
            Assert.IsFalse(File.Exists(marker), "The cache check started an executable the user did not select.");
        }

        [Test]
        public void SourceThatIsNotAPath_AndUnreadablePackageFile_DoNotStopTheRefresh()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            File.WriteAllText(Path.Combine(fixtureDir, "package.json"), "{ \"version\": ");
            var context = WindowRefreshContext.Capture();
            // Windows rejects ">" in the prerelease source when it is checked as a path. Every platform rejects "\0".
            context.SourceOverride = "mcpforunityserver>=0.0.0a0\0";
            context.PackageVersion = null;
            context.PackageRoot = fixtureDir;
            context.Resolve();
            Assert.AreEqual("unknown", context.PackageVersion);
            Assert.AreEqual(context.SourceOverride, context.PackageSource);
        }

        [UnityTest]
        public IEnumerator ReplacedPlatformService_IsAskedOnlyOnTheMainThread()
        {
            UseStdio();
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            MCPServiceLocator.Register<IPlatformService>(new WindowsPlatform());
            ShowClient(WithConfig(new FixtureCodexClient(Path.Combine(fixtureDir, "none.toml")), ""), out var root);
            var snippet = root.Q<TextField>("config-json");
            yield return EditorAsyncRefreshTests.WaitFor(() => snippet.value.Length > 0);
            StringAssert.Contains("Fixture Windows", snippet.value);
        }

        [UnityTest]
        public IEnumerator ReplacedDeploymentService_SuppliesTheDeployRows()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            MCPServiceLocator.Register<IPackageDeploymentService>(new ReplacedDeployment());
            var root = CreateRoot("Advanced", "McpAdvancedSection");
            UninitializedSection<McpAdvancedSection>(root).UpdatePathOverrides();
            var target = root.Q<Label>("deploy-target-label");
            yield return EditorAsyncRefreshTests.WaitFor(() => target.text == "Target: package target");
            Assert.AreEqual("package source", root.Q<TextField>("deploy-source-path").value);
            Assert.AreEqual("Last backup: package/backup", root.Q<Label>("deploy-backup-label").text);
            Assert.IsTrue(root.Q<Button>("deploy-restore-button").enabledSelf);
        }

        [UnityTest]
        public IEnumerator FailedPathCheck_IsShownInTheUvxRow()
        {
            MCPServiceLocator.Register<IPathResolverService>(
                new SlowPathResolver(delay: 0) { Failure = new InvalidOperationException("Path lookup failed.") });
            var root = CreateRoot("Advanced", "McpAdvancedSection");
            LogAssert.Expect(LogType.Warning, new Regex("Window refresh failed"));
            UninitializedSection<McpAdvancedSection>(root).UpdatePathOverrides();
            yield return EditorAsyncRefreshTests.WaitFor(
                () => root.Q<VisualElement>("uv-path-status").ClassListContains("invalid"));
            Assert.AreEqual("The uvx path could not be checked", root.Q<TextField>("uv-path-override").value);
        }

        [UnityTest]
        public IEnumerator SwitchingClients_HidesTheEarlierPathUntilTheNewOneIsKnown()
        {
            TestWindow.ShowForPanelTest();
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, true);
            var first = WithConfig(new FixtureJsonClient("First"), StdioJson("uvx"));
            var second = WithConfig(new FixtureJsonClient("Second"), "{}");
            var root = CreateRoot("ClientConfig", "McpClientConfigSection");
            var section = new McpClientConfigSection(root, new[] { first, second });
            var transport = ConfiguredTransport.Unknown;
            string mismatch = null;
            section.OnClientTransportDetected += (_, value) => transport = value;
            section.OnClientConfigMismatch += (_, value) => mismatch = value;
            var path = root.Q<TextField>("config-path");
            Button open = root.Q<Button>("open-file-button"), copy = root.Q<Button>("copy-path-button");
            yield return EditorAsyncRefreshTests.WaitFor(() => path.value == first.GetConfigPath());
            Assert.IsTrue(open.enabledSelf && copy.enabledSelf);
            Assert.AreEqual(ConfiguredTransport.Stdio, transport);
            Assert.IsNotEmpty(mismatch);
            root.Q<DropdownField>("client-dropdown").value = "Second";
            Assert.AreEqual(ConfiguredTransport.Unknown, transport);
            Assert.IsNull(mismatch);
            Assert.IsEmpty(path.value, "Open would have used the previous client's file.");
            Assert.IsFalse(open.enabledSelf || copy.enabledSelf);
            yield return EditorAsyncRefreshTests.WaitFor(() => path.value == second.GetConfigPath());
            Assert.IsTrue(open.enabledSelf && copy.enabledSelf);
            MarkConfiguring(section, first);
            root.Q<DropdownField>("client-dropdown").value = "First";
            Assert.IsEmpty(path.value, "The other client's file was shown while this one is being configured.");
            Assert.IsFalse(open.enabledSelf || copy.enabledSelf);
            Assert.AreEqual("Checking...", root.Q<Label>("client-status").text);
        }

        [UnityTest]
        public IEnumerator AddressChangedWhileConfiguring_ClearsTheEarlierText()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            var client = WithConfig(new FixtureJsonClient("First"), "{}");
            var section = ShowClient(client, out var root);
            var text = root.Q<TextField>("config-json");
            var copy = root.Q<Button>("copy-json-button");
            yield return EditorAsyncRefreshTests.WaitFor(() => copy.enabledSelf);
            MarkConfiguring(section, client);
            section.UpdateManualConfiguration();
            Assert.IsNotEmpty(text.value);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8099");
            section.UpdateManualConfiguration();
            Assert.IsEmpty(text.value, "The text for the earlier address could still be copied.");
            Assert.IsFalse(copy.enabledSelf);
        }

        [UnityTest]
        public IEnumerator SettingChangedDuringACheck_IsCheckedAgainWithoutAnotherFocus()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            ShowClient(WithConfig(new FixtureJsonClient(), "{}"), out var root);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8099");
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<TextField>("config-json").value.Contains("8099"));
            Assert.IsTrue(root.Q<Button>("configure-button").enabledSelf);
        }

        [UnityTest]
        public IEnumerator ChangingClaudeProject_DisablesThePreviousActionUntilRechecked()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            var section = ShowClient(new PackageCliClient(), out var root);
            var action = root.Q<Button>("configure-button");
            yield return EditorAsyncRefreshTests.WaitFor(() => action.enabledSelf);
            section.RefreshSelectedClient();
            Assert.IsTrue(action.enabledSelf, "A current cached result is immediately usable.");

            EditorPrefs.SetString(EditorPrefKeys.ClientProjectDirOverride, fixtureDir);
            section.RefreshSelectedClient();
            Assert.IsFalse(action.enabledSelf, "The previous project's action was still available.");
            yield return EditorAsyncRefreshTests.WaitFor(() => action.enabledSelf);
            StringAssert.Contains(fixtureDir, root.Q<TextField>("client-project-dir").value);
        }

        [UnityTest]
        public IEnumerator FailedClientCheck_DisablesConfigureUntilRetrySucceeds()
        {
            var paths = new SlowPathResolver(delay: 0) { Failure = new InvalidOperationException("Path lookup failed.") };
            MCPServiceLocator.Register<IPathResolverService>(paths);
            LogAssert.Expect(LogType.Warning, new Regex("Window refresh failed"));
            var section = ShowClient(new PackageCliClient(), out var root);
            var action = root.Q<Button>("configure-button");
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Label>("client-status").text == "Error");
            Assert.IsFalse(action.enabledSelf, "The client could not be read.");

            paths.Failure = null;
            section.RefreshSelectedClient();
            yield return EditorAsyncRefreshTests.WaitFor(() => action.enabledSelf);
        }

        [UnityTest]
        public IEnumerator CommandForEarlierSettings_IsNotOfferedDuringOrAfterAFailedCheck()
        {
            var paths = new SlowPathResolver(delay: 0);
            MCPServiceLocator.Register<IPathResolverService>(paths);
            var section = CreateLocalConnection(out var root);
            var command = root.Q<TextField>("http-server-command");
            var copy = root.Q<Button>("copy-http-server-command-button");
            section.UpdateHttpServerCommandDisplay();
            yield return EditorAsyncRefreshTests.WaitFor(() => command.value.Contains("8080"));
            Assert.IsTrue(copy.enabledSelf);
            paths.Failure = new InvalidOperationException("Path lookup failed.");
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8099");
            LogAssert.Expect(LogType.Warning, new Regex("Window refresh failed"));
            section.UpdateHttpServerCommandDisplay();
            Assert.IsEmpty(command.value);
            Assert.IsFalse(copy.enabledSelf);
            var hint = root.Q<Label>("http-server-command-hint");
            yield return EditorAsyncRefreshTests.WaitFor(() => hint.text.Contains("not available"));
            Assert.IsFalse(copy.enabledSelf);
        }

        [UnityTest]
        public IEnumerator EndingTheSessionDuringACommandCheck_StillShowsTheCommand()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            MCPServiceLocator.Register<IBridgeControlService>(new FixtureBridge { Running = true });
            var section = CreateLocalConnection(out var root);
            section.LocalServerProbe = _ => false;
            section.UpdateHttpServerCommandDisplay();
            typeof(McpConnectionSection).GetMethod("OnConnectionToggleClicked", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(section, null);
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<TextField>("http-server-command").value.Contains("8080"));
        }

        [Test]
        public void PackageOperation_RejectsOverlapAndAllowsRetryAfterFailure()
        {
            var operation = OptionalPackageOperation.instance;
            if (operation.IsBusy) Assert.Ignore("The editor is already changing packages.");
            int starts = 0;
            LogAssert.Expect(LogType.Error, "[MCP] Package install failed: Roslyn failed\nUPM failed");
            operation.Run(true, () =>
            {
                operation.Run(false, () => { starts++; return null; });
                operation.RecordFailure("Roslyn failed");
                throw new InvalidOperationException("UPM failed");
            });
            Assert.AreEqual(0, starts);
            Assert.IsFalse(operation.IsBusy);
            StringAssert.Contains("Roslyn failed\nUPM failed", operation.Status);

            operation.Run(true, () => { operation.RecordFailure("Roslyn failed"); return null; });
            StringAssert.Contains("Roslyn failed", operation.Status);

            operation.Run(true, () => { starts++; return null; });
            Assert.AreEqual(1, starts);
            Assert.IsFalse(operation.IsBusy);
            Assert.IsNull(operation.Status);
        }

        [Test]
        public void ConfigureAll_OnlyWritesToConfirmedClients()
        {
            var listed = new StandaloneClient();
            var late = new StandaloneClient { IsInstalled = false };
            var root = CreateRoot("ClientConfig", "McpClientConfigSection");
            var section = new McpClientConfigSection(root, new[] { listed, late });

            Assert.IsNull(section.ConfigureConfirmedClients(_ => false));
            Assert.AreEqual(0, listed.ConfigureCalls);

            section.ConfigureConfirmedClients(names =>
            {
                Assert.AreEqual(listed.DisplayName, names);
                late.IsInstalled = true;
                return true;
            });
            Assert.AreEqual(1, listed.ConfigureCalls);
            Assert.AreEqual(0, late.ConfigureCalls);
        }

        [UnityTest]
        public IEnumerator StoppingTheServer_DiscardsTheEarlierProbe()
        {
            var server = new ReplacedServer();
            MCPServiceLocator.Register<IServerManagementService>(server);
            MCPServiceLocator.Register<IBridgeControlService>(new FixtureBridge());
            var section = CreateLocalConnection(out var root);
            section.UpdateConnectionStatus();
            var button = root.Q<Button>("start-http-server-button");
            yield return EditorAsyncRefreshTests.WaitFor(() => button.text == "Stop Server");
            Assert.AreEqual("Reachable", root.Q<Label>("server-status").text);
            var toggle = typeof(McpConnectionSection).GetMethod("OnHttpServerToggleClicked", BindingFlags.Instance | BindingFlags.NonPublic);
            toggle.Invoke(section, null);
            Assert.IsFalse(server.Running);
            yield return EditorAsyncRefreshTests.WaitFor(() => button.text == "Start Server");
            Assert.AreEqual("No response", root.Q<Label>("server-status").text);

            // Another project starts the server before our Start button refreshes.
            server.Running = true;
            toggle.Invoke(section, null);
            Assert.IsTrue(server.Running);
            yield return EditorAsyncRefreshTests.WaitFor(() => button.text == "Stop Server");
        }

        [UnityTest]
        public IEnumerator ReplacedServerService_IsProbedOnTheMainThread()
        {
            var server = new ReplacedServer();
            MCPServiceLocator.Register<IServerManagementService>(server);
            MCPServiceLocator.Register<IBridgeControlService>(new FixtureBridge());
            var section = CreateLocalConnection(out var root);
            section.LocalServerProbe = _ => false;
            for (int i = 0; i < 5; i++) section.UpdateConnectionStatus();
            Assert.AreEqual(1, server.Probes, "The replaced service was asked again before its first answer was shown.");
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Button>("start-http-server-button").text == "Stop Server");
            Assert.AreEqual(Thread.CurrentThread.ManagedThreadId, server.ProbeThread);
            Assert.AreEqual(1, server.Probes, "Applying the result should reuse the cached probe.");
            // The 750 ms cache may have expired while waiting for the next editor frame.
            section.UpdateConnectionStatus();
            int probes = server.Probes;
            for (int i = 0; i < 30; i++) section.UpdateConnectionStatus();
            Assert.AreEqual(probes, server.Probes, "Every redraw asked the replaced service again.");
            section.UpdateHttpServerCommandDisplay();
            Assert.AreEqual("package server command", root.Q<TextField>("http-server-command").value);
        }

        [UnityTest]
        public IEnumerator ReplacedServerService_IsAskedOnceAfterTheAddressChanges()
        {
            var server = new ReplacedServer();
            MCPServiceLocator.Register<IServerManagementService>(server);
            MCPServiceLocator.Register<IBridgeControlService>(new FixtureBridge());
            var section = CreateLocalConnection(out var root);
            section.UpdateConnectionStatus();
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8099");
            for (int i = 0; i < 5; i++) section.UpdateConnectionStatus();
            Assert.AreEqual(2, server.Probes, "The queued check asked the replaced service again.");
            yield return EditorAsyncRefreshTests.WaitFor(() => root.Q<Button>("start-http-server-button").text == "Stop Server");
        }

        [UnityTest]
        public IEnumerator InjectedCommandBuilder_ReplacesAPendingDefaultCommand()
        {
            MCPServiceLocator.Register<IPathResolverService>(new SlowPathResolver(delay: 0));
            var section = CreateLocalConnection(out var root);
            var command = root.Q<TextField>("http-server-command");
            section.UpdateHttpServerCommandDisplay();
            MCPServiceLocator.Register<IServerManagementService>(
                new ServerManagementService(null, commandBuilder: new ReplacedCommandBuilder()));
            yield return EditorAsyncRefreshTests.WaitFor(() => !string.IsNullOrEmpty(command.value));
            Assert.AreEqual("package builder command", command.value);
        }

        [UnityTest]
        public IEnumerator ConnectionRefresh_ReturnsBeforeSlowProbe_AndCachedFailuresDoNotAccumulate()
        {
            var bridge = new FixtureBridge { Running = true };
            MCPServiceLocator.Register<IBridgeControlService>(bridge);
            var section = CreateLocalConnection(out _);
            int mainThread = Thread.CurrentThread.ManagedThreadId, probeThread = 0;
            section.LocalServerProbe = _ => { probeThread = Thread.CurrentThread.ManagedThreadId; Thread.Sleep(500); return false; };
            var watch = Stopwatch.StartNew();
            section.UpdateConnectionStatus();
            watch.Stop();
            Assert.Less(watch.ElapsedMilliseconds, 200);
            yield return EditorAsyncRefreshTests.WaitFor(() => GetDownPolls(section) == 1);
            for (int i = 0; i < 30; i++) section.UpdateConnectionStatus();
            Assert.AreEqual(1, GetDownPolls(section));
            Assert.AreNotEqual(mainThread, probeThread);
            Assert.AreEqual(0, bridge.Stops);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8081");
            section.UpdateConnectionStatus();
            Assert.AreEqual(0, GetDownPolls(section), "Endpoint change retained a failure streak.");
            yield return EditorAsyncRefreshTests.WaitFor(() => GetDownPolls(section) == 1);
        }

        [UnityTest]
        public IEnumerator OrphanCleanup_RechecksTheListenerBeforeStopping()
        {
            var bridge = new FixtureBridge { Running = true };
            MCPServiceLocator.Register<IBridgeControlService>(bridge);
            var section = CreateLocalConnection(out _);
            int probes = 0;
            int confirm = McpConnectionSection.OrphanedSessionDownPollThreshold + 1;
            // Recover on the first confirmation, then stay offline for the next streak.
            section.LocalServerProbe = _ => Interlocked.Increment(ref probes) == confirm;
            double deadline = EditorApplication.timeSinceStartup + 10;
            while (bridge.Stops == 0 && EditorApplication.timeSinceStartup < deadline)
            {
                section.UpdateConnectionStatus();
                yield return null;
            }
            Assert.AreEqual(1, bridge.Stops);
            Assert.GreaterOrEqual(Volatile.Read(ref probes), 2 * confirm,
                "The bridge stopped despite a successful confirmation.");
        }

        [UnityTest]
        public IEnumerator OrphanCleanup_KeepsAReconnectedSessionWithTheSameId()
        {
            var bridge = new FixtureBridge { Running = true };
            MCPServiceLocator.Register<IBridgeControlService>(bridge);
            var transport = new FixtureTransport { SessionId = "same", Connected = false };
            var manager = new TransportManager();
            manager.Configure(() => transport, () => transport);
            MCPServiceLocator.Register(manager);
            yield return EditorAsyncRefreshTests.WaitFor(() => manager.StartAsync(TransportMode.Http).IsCompleted);
            var section = CreateLocalConnection(out _);
            section.LocalServerProbe = _ => { transport.Connected = true; return false; };
            var cleanup = (Task)typeof(McpConnectionSection)
                .GetMethod("EndOrphanedSessionAsync", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(section, null);
            yield return EditorAsyncRefreshTests.WaitFor(() => cleanup.IsCompleted);
            Assert.IsTrue(transport.Connected);
            Assert.AreEqual(0, bridge.Stops);
        }

        [UnityTest]
        public IEnumerator ProductionPathResolution_CapturesOnMain_AndRunsSlowExecutableOnWorker()
        {
            if (Application.platform == RuntimePlatform.WindowsEditor) Assert.Ignore("Unix fixture; Windows uses the same captured worker API.");
            string script = WriteScript("uvx-slow", "sleep 1\nprintf 'uvx 0.8.0\\n'\n");
            EditorPrefs.SetString(EditorPrefKeys.UvxPathOverride, script);
            var watch = Stopwatch.StartNew();
            var operation = new PathResolverService().CaptureWindowResolution();
            var task = Task.Run(operation);
            watch.Stop();
            Assert.Less(watch.ElapsedMilliseconds, 200);
            int frames = 0;
            double deadline = EditorApplication.timeSinceStartup + 10;
            while (!task.IsCompleted && EditorApplication.timeSinceStartup < deadline) { frames++; yield return null; }
            Assert.IsTrue(task.IsCompleted);
            Assert.GreaterOrEqual(frames, 3, "Editor updates stopped while the executable ran.");
            Assert.IsTrue(task.Result.UvxValid);
            Assert.AreEqual(script, task.Result.UvxPath);
        }

        [UnityTest]
        public IEnumerator WorkerTcpProbe_DetectsListeningLoopbackServer()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var task = Task.Run(() => ServerManagementService.IsLocalHttpServerReachable($"http://127.0.0.1:{port}"));
                yield return EditorAsyncRefreshTests.WaitFor(() => task.IsCompleted);
                Assert.IsTrue(task.Result);
            }
            finally { listener.Stop(); }
        }

        [UnityTest]
        public IEnumerator CommandRefresh_DoesNotRestoreCommandAfterLanPolicyWasDisabled()
        {
            var paths = new SlowPathResolver(delay: 0);
            MCPServiceLocator.Register<IPathResolverService>(paths);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://0.0.0.0:8080");
            EditorPrefs.SetBool(EditorPrefKeys.AllowLanHttpBind, true);
            var section = CreateLocalConnection(out var root);
            section.UpdateHttpServerCommandDisplay();
            EditorPrefs.SetBool(EditorPrefKeys.AllowLanHttpBind, false);
            section.UpdateHttpServerCommandDisplay();
            yield return EditorAsyncRefreshTests.WaitFor(() => paths.validationCompleted);
            for (int i = 0; i < 5; i++) yield return null;
            Assert.IsEmpty(root.Q<TextField>("http-server-command").value);
            Assert.IsFalse(root.Q<Button>("copy-http-server-command-button").enabledSelf);
        }

        [UnityTest]
        public IEnumerator BridgeVerification_DiscardsResultAfterAutomaticSessionReplacement()
        {
            var verification = new TaskCompletionSource<BridgeVerificationResult>();
            var bridge = new FixtureBridge { Running = true, Verification = verification.Task };
            MCPServiceLocator.Register<IBridgeControlService>(bridge);
            var transport = new FixtureTransport { SessionId = "fixture-session-before" };
            var manager = new TransportManager();
            manager.Configure(() => transport, () => transport);
            MCPServiceLocator.Register<TransportManager>(manager);
            var started = manager.StartAsync(TransportMode.Http);
            yield return EditorAsyncRefreshTests.WaitFor(() => started.IsCompleted);
            Assert.IsTrue(started.Result);
            var root = CreateRoot("Connection", "McpConnectionSection");
            var section = UninitializedSection<McpConnectionSection>(root);
            string reportedHealth = null;
            section.SetHealthStatusUpdateCallback((_, status) => reportedHealth = status);
            var pending = section.VerifyBridgeConnectionAsync();
            Assert.IsFalse(pending.IsCompleted);
            transport.SessionId = "fixture-session-after";
            verification.SetResult(new BridgeVerificationResult { HandshakeValid = true, PingSucceeded = false });
            yield return EditorAsyncRefreshTests.WaitFor(() => pending.IsCompleted);
            Assert.IsNull(reportedHealth, "The old session's failed verification changed the new session's health.");
        }

        [Test]
        public void TransportWarning_UsesResolvedProjectOverrideFlag()
        {
            var root = CreateRoot("Connection", "McpConnectionSection");
            var section = UninitializedSection<McpConnectionSection>(root);
            section.UpdateTransportMismatchWarning("Fixture", ConfiguredTransport.Stdio, hasProjectDirOverride: true);
            Assert.IsFalse(root.Q<VisualElement>("transport-mismatch-warning").ClassListContains("visible"));
            section.UpdateTransportMismatchWarning("Fixture", ConfiguredTransport.Stdio, hasProjectDirOverride: false);
            Assert.IsTrue(root.Q<VisualElement>("transport-mismatch-warning").ClassListContains("visible"));
        }

        [UnityTest]
        public IEnumerator AllBuiltInClientDisplays_RunFromCapturedInputs_WithoutChangingLiveModels()
        {
            var paths = new SlowPathResolver(delay: 0);
            MCPServiceLocator.Register<IPathResolverService>(paths);
            // New instances, so the registered clients keep their own paths and state.
            var clients = McpClientRegistry.All.OfType<McpClientConfiguratorBase>().Where(client => client.RefreshesOnWorker)
                .Select(client => (McpClientConfiguratorBase)Activator.CreateInstance(client.GetType())).ToArray();
            Assert.Greater(clients.Length, 10);
            var tasks = new List<Task<McpClientConfiguratorBase.ClientRefreshResult>>();
            foreach (var client in clients)
            {
                string path = Path.Combine(fixtureDir, client.Id + ".json");
                client.Client.windowsConfigPath = client.Client.macConfigPath = client.Client.linuxConfigPath = path;
                tasks.Add(Task.Run(client.CaptureRefresh(WindowRefreshContext.Capture())));
            }
            var all = Task.WhenAll(tasks);
            yield return EditorAsyncRefreshTests.WaitFor(() => all.IsCompleted);
            Assert.IsFalse(all.IsFaulted, "A built-in display read a Unity API on its worker.");
            for (int i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                Assert.AreEqual(McpStatus.NotConfigured, client.Status, client.Id);
                Assert.AreEqual(ConfiguredTransport.Unknown, client.ConfiguredTransport, client.Id);
                Assert.IsFalse(File.Exists(client.Client.macConfigPath), "Refresh created a client configuration.");
                string snippet = all.Result[i].Snippet;
                Assert.IsNotEmpty(snippet, client.Id);
                StringAssert.DoesNotContain("Configuration not available", snippet, client.Id);
            }
            Assert.AreEqual(0, paths.synchronousPathCalls);
        }

        private string WriteScript(string name, string body)
        {
            string script = Path.Combine(fixtureDir, name);
            File.WriteAllText(script, "#!/bin/sh\n" + body);
            using (var chmod = Process.Start(new ProcessStartInfo("/bin/chmod", $"700 \"{script}\"") { UseShellExecute = false }))
                Assert.IsTrue(chmod.WaitForExit(1000));
            return script;
        }

        private const string StdioToml = "[mcp_servers.unityMCP]\ncommand = \"uvx\"\n"
            + "args = [\"--from\", \"mcpforunityserver==0.0.1\", \"mcp-for-unity\", \"--transport\", \"stdio\"]\nstartup_timeout_sec = 60\n";

        private static string StdioJson(string command) => new JObject
        {
            ["mcpServers"] = new JObject
            {
                ["unityMCP"] = new JObject
                {
                    ["command"] = command,
                    ["args"] = new JArray("--from", "mcpforunityserver==0.0.1", "mcp-for-unity", "--transport", "stdio")
                }
            }
        }.ToString();

        private static void UseStdio()
        {
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorConfigurationCache.Instance.Refresh();
        }

        private McpClientConfiguratorBase WithConfig(McpClientConfiguratorBase client, string text)
        {
            string path = Path.Combine(fixtureDir, Guid.NewGuid().ToString("N") + ".config");
            File.WriteAllText(path, text);
            client.Client.windowsConfigPath = client.Client.macConfigPath = client.Client.linuxConfigPath = path;
            return client;
        }

        private McpClientConfigSection ShowClient(IMcpClientConfigurator client, out VisualElement root)
        {
            root = CreateRoot("ClientConfig", "McpClientConfigSection");
            return new McpClientConfigSection(root, new[] { client });
        }

        private McpConnectionSection CreateLocalConnection(out VisualElement root)
        {
            root = CreateRoot("Connection", "McpConnectionSection");
            var section = UninitializedSection<McpConnectionSection>(root);
            var type = typeof(McpConnectionSection).GetNestedType("TransportProtocol", BindingFlags.NonPublic);
            root.Q<EnumField>("transport-dropdown").Init((Enum)Enum.Parse(type, "HTTPLocal"));
            return section;
        }

        private FocusRefreshTestWindow TestWindow =>
            window != null ? window : window = ScriptableObject.CreateInstance<FocusRefreshTestWindow>();

        private VisualElement CreateRoot(string directory, string name)
        {
            var asset = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                $"Packages/com.coplaydev.unity-mcp/Editor/Windows/Components/{directory}/{name}.uxml");
            Assert.IsNotNull(asset);
            var root = asset.CloneTree();
            TestWindow.rootVisualElement.Add(root);
            return root;
        }

        private static void MarkConfiguring(McpClientConfigSection section, IMcpClientConfigurator client) =>
            ((HashSet<IMcpClientConfigurator>)typeof(McpClientConfigSection)
                .GetField("statusRefreshInFlight", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(section)).Add(client);

        private static T UninitializedSection<T>(VisualElement root)
        {
            var type = typeof(T);
            var section = (T)FormatterServices.GetUninitializedObject(type);
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
            type.GetField("<Root>k__BackingField", Flags).SetValue(section, root);
            type.GetMethod("CacheUIElements", Flags).Invoke(section, null);
            return section;
        }

        private static int GetDownPolls(McpConnectionSection section) => (int)typeof(McpConnectionSection)
            .GetField("consecutiveServerDownPolls", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(section);

        private sealed class FixtureJsonClient : JsonFileMcpConfigurator
        {
            public FixtureJsonClient(string name = "Refresh Fixture") : base(new McpClient { name = name }) { }
            internal bool UseWorker = true;
            internal override bool RefreshesOnWorker => UseWorker;
            internal Action AfterWorkerRead;
            internal override void CheckStatusForWindow()
            {
                base.CheckStatusForWindow();
                AfterWorkerRead?.Invoke();
            }
            public override IList<string> GetInstallationSteps() => new[] { "Use the fixture config." };
        }

        private sealed class FixtureCodexClient : CodexConfigurator
        {
            internal override bool RefreshesOnWorker => true;
            protected override string ProjectPath { get; }
            public FixtureCodexClient(string projectPath) => ProjectPath = projectPath;
        }

        // Another package can derive from the shared base class and still use main-thread APIs.
        private sealed class PackageClient : JsonFileMcpConfigurator
        {
            public PackageClient() : base(new McpClient { name = "Package" }) { }
            public override string GetConfigPath() => "package.json";
            public override McpStatus CheckStatus(bool attemptAutoRewrite = true)
            {
                Assert.IsTrue(attemptAutoRewrite);
                Assert.IsNotNull(Application.dataPath);
                client.configuredTransport = HttpEndpointUtility.GetCurrentServerTransport();
                client.SetStatus(McpStatus.Configured);
                return client.status;
            }
            public override string GetManualSnippet() => "package.json snippet";
            public override IList<string> GetInstallationSteps() => new[] { "Use the package config." };
        }

        private sealed class PackageCliClient : ClaudeCliMcpConfigurator
        {
            private readonly int mainThread = Thread.CurrentThread.ManagedThreadId;
            private T OnMainThread<T>(T value)
            {
                Assert.AreEqual(mainThread, Thread.CurrentThread.ManagedThreadId);
                return value;
            }
            public PackageCliClient() : base(new McpClient { name = "Package CLI" }) { }
            public override string GetConfigPath() => OnMainThread("package-cli.json");
            public override McpStatus CheckStatus(bool attemptAutoRewrite = true) =>
                throw new InvalidOperationException("The window reads the registration itself.");
            public override string GetManualSnippet() => OnMainThread(base.GetManualSnippet());
            public override IList<string> GetInstallationSteps() => OnMainThread(new[] { "Use the package CLI." });
        }

        // Another package can also register a client without the shared base class.
        private sealed class StandaloneClient : IMcpClientConfigurator
        {
            public string Id => "standalone";
            public string DisplayName => "Standalone";
            public McpStatus Status { get; private set; } = McpStatus.NotConfigured;
            public ConfiguredTransport ConfiguredTransport => HttpEndpointUtility.GetCurrentServerTransport();
            public bool SupportsAutoConfigure => true;
            public bool IsInstalled { get; set; } = true;
            public IReadOnlyList<ConfiguredTransport> SupportedTransports => new[] { ConfiguredTransport.Http };
            public bool SupportsSkills => false;
            public string GetConfigureActionLabel() => "Configure";
            public string GetConfigPath() => "standalone.json";
            public McpStatus CheckStatus(bool attemptAutoRewrite = true) => Status = McpStatus.Configured;
            internal int ConfigureCalls;
            public void Configure() => ConfigureCalls++;
            public void Unregister() { }
            public string GetManualSnippet() => "standalone.json snippet";
            public IList<string> GetInstallationSteps() => new[] { "Use the standalone config." };
            public string GetSkillInstallPath() => null;
        }

        private sealed class ReplacedServer : ServerManagementService, IServerManagementService
        {
            internal int ProbeThread, Probes;
            internal bool Running = true;
            bool IServerManagementService.IsLocalHttpServerReachable()
            {
                Probes++;
                ProbeThread = Thread.CurrentThread.ManagedThreadId;
                return Running;
            }
            bool IServerManagementService.StopLocalHttpServer() => !(Running = false);
            bool IServerManagementService.TryGetLocalHttpServerCommand(out string command, out string error)
            {
                command = "package server command";
                error = null;
                return true;
            }
        }

        private sealed class ReplacedCommandBuilder : ServerCommandBuilder, IServerCommandBuilder
        {
            bool IServerCommandBuilder.TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error)
            {
                fileName = "package";
                arguments = error = null;
                displayCommand = "package builder command";
                return true;
            }
        }

        private sealed class ReplacedDeployment : PackageDeploymentService, IPackageDeploymentService
        {
            string IPackageDeploymentService.GetStoredSourcePath() => "package source";
            string IPackageDeploymentService.GetTargetDisplayPath() => "package target";
            string IPackageDeploymentService.GetLastBackupPath() => "package\\backup";
            bool IPackageDeploymentService.HasBackup() => true;
        }

        private sealed class WindowsPlatform : IPlatformService
        {
            private readonly int mainThread = Thread.CurrentThread.ManagedThreadId;
            private T OnMainThread<T>(T value)
            {
                Assert.AreEqual(mainThread, Thread.CurrentThread.ManagedThreadId);
                return value;
            }
            public bool IsWindows() => OnMainThread(true);
            public string GetSystemRoot() => OnMainThread("Fixture Windows");
        }

        private sealed class ReadOnlyClientService : IClientConfigurationService
        {
            private readonly IMcpClientConfigurator[] clients;
            public ReadOnlyClientService(params IMcpClientConfigurator[] clients) { this.clients = clients; }
            public IReadOnlyList<IMcpClientConfigurator> GetAllClients() => clients;
            public void ConfigureClient(IMcpClientConfigurator _) => Assert.Fail("Refresh attempted configuration.");
            public ClientConfigurationSummary ConfigureAllDetectedClients() => throw new InvalidOperationException();
            public bool CheckClientStatus(IMcpClientConfigurator checkedClient, bool attemptAutoRewrite = true)
            {
                checkedClient.CheckStatus(attemptAutoRewrite: false);
                return true;
            }
        }

        private sealed class FixtureBridge : IBridgeControlService
        {
            internal bool Running;
            internal int Stops;
            internal Task<BridgeVerificationResult> Verification;
            public bool IsRunning => Running;
            public int CurrentPort => 6400;
            public bool IsAutoConnectMode => false;
            public TransportMode? ActiveMode => TransportMode.Http;
            public Task<bool> StartAsync() { Running = true; return Task.FromResult(true); }
            public Task StopAsync() { Stops++; Running = false; return Task.CompletedTask; }
            public BridgeVerificationResult Verify(int port) => new BridgeVerificationResult();
            public Task<BridgeVerificationResult> VerifyAsync() => Verification ?? Task.FromResult(new BridgeVerificationResult());
        }

        private sealed class FixtureTransport : IMcpTransportClient
        {
            internal string SessionId;
            public volatile bool Connected = true;
            public bool IsConnected => Connected;
            public string TransportName => "fixture-http";
            public TransportState State => TransportState.Connected(TransportName, sessionId: SessionId);
            public Task<bool> StartAsync() => Task.FromResult(true);
            public Task StopAsync() => Task.CompletedTask;
            public Task<bool> VerifyAsync() => Task.FromResult(true);
            public Task ReregisterToolsAsync() => Task.CompletedTask;
        }

        private sealed class PackagePathResolver : PathResolverService, IPathResolverService
        {
            string IPathResolverService.GetUvxPath() => "package-uvx";
        }

        private sealed class SlowPathResolver : MainThreadPathResolver, IWindowPathResolver
        {
            private readonly int delay;
            public SlowPathResolver(int delay = 500) { this.delay = delay; }
            internal string Uvx = "fixture-uvx";
            internal bool HasOverride = true, Valid = true;
            internal bool Fallback;
            internal Exception Failure;
            internal volatile bool validationCompleted;
            internal int validationThreadId;
            public Func<WindowPathResolution> CaptureWindowResolution() => () =>
            {
                validationThreadId = Thread.CurrentThread.ManagedThreadId;
                Thread.Sleep(delay);
                validationCompleted = true;
                if (Failure != null) throw Failure;
                return new WindowPathResolution { HasOverride = HasOverride, HasFallback = Fallback, UvxPath = Uvx, UvxValid = Valid };
            };
        }

        private class MainThreadPathResolver : IPathResolverService
        {
            internal int synchronousPathCalls;
            public bool HasUvxPathOverride => true;
            public bool HasClaudeCliPathOverride => false;
            public bool HasUvxPathFallback => false;
            public string GetUvxPath() { synchronousPathCalls++; return "fixture-uvx"; }
            public string GetClaudeCliPath() { synchronousPathCalls++; return null; }
            public bool IsPythonDetected() => false;
            public bool IsClaudeCliDetected() => false;
            public void SetUvxPathOverride(string path) { }
            public void SetClaudeCliPathOverride(string path) { }
            public void ClearUvxPathOverride() { }
            public void ClearClaudeCliPathOverride() { }
            public bool TryValidateUvxExecutable(string path, out string version)
            {
                synchronousPathCalls++;
                version = "0.8.0";
                return true;
            }
        }
    }
}
