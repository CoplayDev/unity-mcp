using System.IO;
using MCPForUnity.Editor.Clients;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Constants;
using EditorConfigCache = MCPForUnity.Editor.Services.EditorConfigurationCache;

namespace MCPForUnityTests.Editor.Helpers
{
    // Per-client MCP config-format coverage.
    //
    // Issue #1120: Kilo Code v7.0.33+ moved its MCP config from the VS Code extension's
    // globalStorage/mcp_settings.json (mcpServers / type:"http" or "streamableHttp" / disabled)
    // to a CLI-style kilo.jsonc under ~/.config/kilo whose schema (https://app.kilo.ai/config.json)
    // uses an "mcp" container, type:"remote" for HTTP servers, and an "enabled" flag. Writing the
    // old format left the server showing as "stdio" + disabled. These tests pin the new Kilo format
    // while guarding that Cline keeps "streamableHttp" and generic clients keep plain "http".
    public class ClientConfigFormatTests : TransportPreferenceTestBase
    {
        private const string UseHttpTransportPrefKey = EditorPrefKeys.UseHttpTransport;

        private bool _hadHttpTransport;
        private bool _originalHttpTransport;

        [SetUp]
        public void SetUp()
        {
            _hadHttpTransport = EditorPrefs.HasKey(UseHttpTransportPrefKey);
            _originalHttpTransport = EditorPrefs.GetBool(UseHttpTransportPrefKey, true);

            // Force HTTP transport so the remote/streamableHttp branch is exercised.
            EditorPrefs.SetBool(UseHttpTransportPrefKey, true);
            EditorConfigCache.Instance.Refresh();
        }

        [TearDown]
        public void TearDown()
        {
            if (_hadHttpTransport)
                EditorPrefs.SetBool(UseHttpTransportPrefKey, _originalHttpTransport);
            else
                EditorPrefs.DeleteKey(UseHttpTransportPrefKey);
            EditorConfigCache.Instance.Refresh();
        }

        [TestCase("mcp")]
        [TestCase("plugins.entries.openclaw-mcp-bridge.config.servers")]
        public void OnlyExplicitConfigure_UpdatesTheExistingEndpoint(string container)
        {
            WithExistingHttpEntry(container, (client, entry, path) =>
            {
                string expected = (string)entry["url"];
                entry["url"] = "http://127.0.0.1:8822/mcp";
                entry[container == "mcp" ? "timeout" : "requestTimeoutMs"] = 45678;
                var servers = (JObject)entry.Root.SelectToken(container);
                servers["other"] = new JObject { ["enabled"] = false };
                var root = entry.Root;
                string original = root.ToString();
                File.WriteAllText(path, original);

                Assert.AreEqual(McpStatus.IncorrectPath, client.CheckStatus());
                Assert.AreEqual(original, File.ReadAllText(path));
                Assert.AreEqual("Configure", client.GetConfigureActionLabel());

                client.Configure();
                entry["url"] = expected;
                Assert.IsTrue(JToken.DeepEquals(root, JObject.Parse(File.ReadAllText(path))));
                Assert.AreEqual(McpStatus.Configured, client.CheckStatus(false));
            });
        }

        [TestCase("mcp")]
        [TestCase("plugins.entries.openclaw-mcp-bridge.config.servers")]
        public void AutomaticRefresh_PreservesProtectedEntries(string container)
        {
            WithExistingHttpEntry(container, (client, entry, path) =>
            {
                entry["url"] = "http://127.0.0.1:8822/mcp";
                void CheckUnchanged()
                {
                    string original = entry.Root.ToString(Newtonsoft.Json.Formatting.None);
                    File.WriteAllText(path, original);
                    Assert.AreNotEqual(McpStatus.Configured, client.CheckStatus());
                    Assert.AreEqual(original, File.ReadAllText(path));
                }

                entry["enabled"] = false;
                CheckUnchanged();
                entry["enabled"] = true;
                entry["headers"] = new JObject { ["Authorization"] = "fixture" };
                CheckUnchanged();
                Assert.Throws<System.InvalidOperationException>(client.Configure);
                Assert.AreEqual(entry.Root.ToString(Newtonsoft.Json.Formatting.None), File.ReadAllText(path));
                entry.Remove("headers");
                entry["url"] = "http://fixture@127.0.0.1:8822/mcp";
                CheckUnchanged();
                Assert.Throws<System.InvalidOperationException>(client.Configure);
                Assert.AreEqual(entry.Root.ToString(Newtonsoft.Json.Formatting.None), File.ReadAllText(path));
                entry["url"] = "https://custom.invalid/mcp";
                CheckUnchanged();
                entry["url"] = "http://127.0.0.1:8822/mcp";
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://fixture@127.0.0.1:8080");
                CheckUnchanged();
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8080");
                EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, true);
                CheckUnchanged();
                Assert.Throws<System.InvalidOperationException>(client.Configure);
                Assert.AreEqual(entry.Root.ToString(Newtonsoft.Json.Formatting.None), File.ReadAllText(path));
            });
        }

        [TestCase("mcp", true)]
        [TestCase("mcp", false)]
        [TestCase("plugins.entries.openclaw-mcp-bridge.config.servers", true)]
        [TestCase("plugins.entries.openclaw-mcp-bridge.config.servers", false)]
        public void Configure_PreservesExistingEntryWhenSwitchIsUnsafe(string container, bool toStdio)
        {
            WithExistingHttpEntry(container, (client, entry, path) =>
            {
                if (toStdio)
                {
                    entry["headers"] = new JObject { ["Authorization"] = "fixture" };
                    EditorPrefs.SetBool(UseHttpTransportPrefKey, false);
                }
                else
                {
                    EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "remote");
                    EditorPrefs.SetString(EditorPrefKeys.HttpRemoteBaseUrl, "");
                }
                EditorConfigCache.Instance.Refresh();
                string original = entry.Root.ToString();
                File.WriteAllText(path, original);
                var error = Assert.Throws<System.InvalidOperationException>(client.Configure);
                StringAssert.Contains(toStdio ? "authentication" : "URL", error.Message);
                Assert.AreEqual(original, File.ReadAllText(path));
            });
        }

        [TestCase("mcp")]
        [TestCase("plugins.entries.openclaw-mcp-bridge.config.servers")]
        public void Configure_PreservesCustomStdioLaunchers(string container)
        {
            WithExistingHttpEntry(container, (client, entry, path) =>
            {
                var root = entry.Root;
                entry.Replace(container == "mcp"
                    ? JObject.Parse(@"{'type':'local','command':['custom-wrapper','--project'],'environment':{'PROJECT':'example'}}")
                    : JObject.Parse(@"{'transport':'stdio','url':'stdio://local','command':'custom-wrapper','env':{'PROJECT':'example'}}"));
                string original = root.ToString();
                File.WriteAllText(path, original);
                foreach (bool useHttp in new[] { true, false })
                {
                    EditorConfigCache.Instance.SetUseHttpTransport(useHttp);
                    var error = Assert.Throws<System.InvalidOperationException>(client.Configure);
                    StringAssert.Contains("custom stdio", error.Message);
                    Assert.AreEqual(original, File.ReadAllText(path));
                }
            });
        }

        [TestCase("mcp", "timeout")]
        [TestCase("plugins.entries.openclaw-mcp-bridge.config.servers", "requestTimeoutMs")]
        public void RepeatedSetup_PreservesStdioSettingsForTheSelectedSource(string container, string timeout)
        {
            WithExistingHttpEntry(container, (client, _, path) =>
            {
                const string key = EditorPrefKeys.GitUrlOverride;
                string previous = EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key) : null;
                try
                {
                    EditorPrefs.SetString(key, Path.GetDirectoryName(path));
                    EditorConfigCache.Instance.SetUseHttpTransport(false);
                    client.Configure();
                    var root = JObject.Parse(File.ReadAllText(path));
                    var entry = (JObject)root.SelectToken(container + ".unityMCP");
                    entry[timeout] = 45678;
                    File.WriteAllText(path, root.ToString());

                    client.Configure();
                    Assert.IsTrue(JToken.DeepEquals(root, JObject.Parse(File.ReadAllText(path))));
                    EditorPrefs.SetString(key, path + ".other");
                    Assert.Throws<System.InvalidOperationException>(client.Configure);
                    Assert.IsTrue(JToken.DeepEquals(root, JObject.Parse(File.ReadAllText(path))));
                }
                finally
                {
                    if (previous == null) EditorPrefs.DeleteKey(key);
                    else EditorPrefs.SetString(key, previous);
                }
            });
        }

        [Test]
        public void OpenClaw_SharedHttpUrlUsesTheSelectedScope()
        {
            WithExistingHttpEntry("plugins.entries.openclaw-mcp-bridge.config.servers", (client, entry, path) =>
            {
                EditorPrefs.SetString(EditorPrefKeys.HttpRemoteBaseUrl, HttpEndpointUtility.GetLocalBaseUrl());
                EditorConfigCache.Instance.Refresh();
                File.WriteAllText(path, entry.Root.ToString());
                Assert.AreEqual(McpStatus.Configured, client.CheckStatus(false));
                Assert.AreEqual(ConfiguredTransport.Http, client.ConfiguredTransport);

                EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "remote");
                EditorConfigCache.Instance.Refresh();
                Assert.AreEqual(McpStatus.Configured, client.CheckStatus(false));
                Assert.AreEqual(ConfiguredTransport.HttpRemote, client.ConfiguredTransport);
            });
        }

        [TestCase(null)]
        [TestCase("UnityMCP")]
        public void OpenClaw_ConfigurePreservesAnAcceptedPrefix(string prefix)
        {
            const string container = "plugins.entries.openclaw-mcp-bridge.config.servers";
            WithExistingHttpEntry(container, (client, entry, path) =>
            {
                if (prefix == null) entry.Remove("toolPrefix");
                else entry["toolPrefix"] = prefix;
                string expected = (string)entry["url"];
                entry["url"] = "http://127.0.0.1:8822/mcp";
                File.WriteAllText(path, entry.Root.ToString());
                client.Configure();
                Assert.AreEqual(McpStatus.Configured, client.CheckStatus(false));
                entry["url"] = expected;
                Assert.IsTrue(JToken.DeepEquals(entry.Root, JObject.Parse(File.ReadAllText(path))));
            });
        }

        [Test]
        public void OpenClaw_OnlyExplicitSetupRepairsMismatchedPrefix()
        {
            WithExistingHttpEntry("plugins.entries.openclaw-mcp-bridge.config.servers", (client, entry, path) =>
            {
                entry["toolPrefix"] = "other";
                string original = entry.Root.ToString();
                File.WriteAllText(path, original);
                Assert.AreEqual(McpStatus.IncorrectPath, client.CheckStatus());
                Assert.AreEqual(original, File.ReadAllText(path));

                client.Configure();
                Assert.AreEqual(McpStatus.Configured, client.CheckStatus(false));
            });
        }

        [Test]
        public void OpenClaw_SwitchesMixedCaseLegacyServerWithoutDuplicatingIt()
        {
            const string container = "plugins.entries.openclaw-mcp-bridge.config.servers";
            WithExistingHttpEntry(container, (client, entry, path) =>
            {
                var root = entry.Root;
                var legacy = new JObject
                {
                    ["name"] = "UnityMCP", ["transport"] = "stdio", ["command"] = "uvx",
                    ["args"] = new JArray("--from", "mcpforunityserver", "mcp-for-unity", "--transport", "stdio")
                };
                root.SelectToken(container).Replace(new JArray(legacy));
                File.WriteAllText(path, root.ToString());
                client.Configure();
                var servers = (JObject)JObject.Parse(File.ReadAllText(path)).SelectToken(container);
                Assert.AreEqual(1, servers.Count);
                Assert.AreEqual("http", (string)servers["unityMCP"]["transport"]);
            });
        }

        [Test]
        public void OpenClaw_RejectsAmbiguousLegacyServersBeforeNormalization()
        {
            const string container = "plugins.entries.openclaw-mcp-bridge.config.servers";
            WithExistingHttpEntry(container, (client, entry, path) =>
            {
                var root = entry.Root;
                entry["name"] = "unityMCP";
                entry["url"] = "https://other.invalid/mcp";
                entry["headers"] = new JObject { ["Authorization"] = "fixture" };
                var first = new JObject { ["name"] = "UnityMCP", ["transport"] = "stdio" };
                root.SelectToken(container).Replace(new JArray(first, entry));
                string original = root.ToString();
                File.WriteAllText(path, original);
                Assert.Throws<System.InvalidOperationException>(client.Configure);
                Assert.AreEqual(original, File.ReadAllText(path));
            });
        }

        [Test]
        public void AuthenticatedSetup_AllowsSchemeCasingButNotPathChanges()
        {
            WithExistingHttpEntry("mcp", (client, entry, path) =>
            {
                entry["headers"] = new JObject { ["Authorization"] = "fixture" };
                string url = (string)entry["url"];
                entry["url"] = url.Replace("http:", "HTTP:");
                File.WriteAllText(path, entry.Root.ToString());
                client.Configure();
                Assert.AreEqual("fixture", (string)JObject.Parse(File.ReadAllText(path)).SelectToken("mcp.unityMCP.headers.Authorization"));

                entry["url"] = url.Replace("/mcp", "/MCP");
                File.WriteAllText(path, entry.Root.ToString());
                Assert.Throws<System.InvalidOperationException>(client.Configure);
            });
        }

        private static void WithExistingHttpEntry(string container,
            System.Action<McpClientConfiguratorBase, JObject, string> check)
        {
            McpClientConfiguratorBase client = container == "mcp"
                ? new OpenCodeConfigurator() : new OpenClawConfigurator();
            string path = Path.GetTempFileName();
            string scope = EditorPrefs.HasKey(EditorPrefKeys.HttpTransportScope) ? EditorPrefs.GetString(EditorPrefKeys.HttpTransportScope) : null;
            string url = EditorPrefs.HasKey(EditorPrefKeys.HttpBaseUrl) ? EditorPrefs.GetString(EditorPrefKeys.HttpBaseUrl) : null;
            string remote = EditorPrefs.HasKey(EditorPrefKeys.HttpRemoteBaseUrl) ? EditorPrefs.GetString(EditorPrefKeys.HttpRemoteBaseUrl) : null;
            bool hadLock = EditorPrefs.HasKey(EditorPrefKeys.LockCursorConfig);
            bool locked = EditorPrefs.GetBool(EditorPrefKeys.LockCursorConfig, false);
            try
            {
                EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "local");
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8080");
                EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, false);
                EditorConfigCache.Instance.Refresh();
                client.Client.windowsConfigPath = client.Client.macConfigPath = client.Client.linuxConfigPath = path;
                Assert.AreEqual(path, client.GetConfigPath());
                var config = JObject.Parse(client.GetManualSnippet());
                check(client, (JObject)config.SelectToken(container + ".unityMCP"), path);
            }
            finally
            {
                if (scope == null) EditorPrefs.DeleteKey(EditorPrefKeys.HttpTransportScope);
                else EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, scope);
                if (url == null) EditorPrefs.DeleteKey(EditorPrefKeys.HttpBaseUrl);
                else EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, url);
                if (remote == null) EditorPrefs.DeleteKey(EditorPrefKeys.HttpRemoteBaseUrl);
                else EditorPrefs.SetString(EditorPrefKeys.HttpRemoteBaseUrl, remote);
                if (hadLock) EditorPrefs.SetBool(EditorPrefKeys.LockCursorConfig, locked);
                else EditorPrefs.DeleteKey(EditorPrefKeys.LockCursorConfig);
                File.Delete(path);
            }
        }

        [Test]
        public void KiloCodeConfigurator_DeclaresNewKiloFormat()
        {
            var client = new KiloCodeConfigurator().Client;

            Assert.AreEqual("mcp", client.ServerContainerKey,
                "Kilo Code's new schema nests servers under an \"mcp\" container, not \"mcpServers\"");
            Assert.AreEqual("remote", client.HttpTypeValue,
                "Kilo Code's new schema uses type:\"remote\" for HTTP servers");
            Assert.AreEqual("local", client.StdioTypeValue,
                "Kilo Code's new schema uses type:\"local\" for stdio servers");
            Assert.AreEqual("https://app.kilo.ai/config.json", client.SchemaUrl,
                "Kilo Code config should declare the kilo.jsonc $schema");
            Assert.IsTrue(client.DefaultUnityFields.ContainsKey("enabled"),
                "Kilo Code uses an \"enabled\" flag instead of \"disabled\"");
            Assert.AreEqual(true, client.DefaultUnityFields["enabled"],
                "Kilo Code must default enabled:true so the server is active");
            Assert.IsFalse(client.DefaultUnityFields.ContainsKey("disabled"),
                "Kilo Code's new schema must not write the legacy \"disabled\" field");

            foreach (var path in new[] { client.windowsConfigPath, client.macConfigPath, client.linuxConfigPath })
            {
                Assert.AreEqual("kilo.jsonc", System.IO.Path.GetFileName(path),
                    "Kilo Code config must target kilo.jsonc, not mcp_settings.json");
            }
        }

        [Test]
        public void BuildManualConfigJson_ForKiloCode_UsesMcpContainerRemoteTypeAndEnabled()
        {
            var client = new KiloCodeConfigurator().Client;

            var root = JObject.Parse(ConfigJsonBuilder.BuildManualConfigJson(uvPath: null, client));

            Assert.AreEqual("https://app.kilo.ai/config.json", (string)root["$schema"],
                "Kilo Code config should include the kilo.jsonc $schema at the root");
            Assert.IsNull(root["mcpServers"], "Kilo Code must not use the legacy \"mcpServers\" container");

            var unity = (JObject)root.SelectToken("mcp.unityMCP");
            Assert.NotNull(unity, "Expected mcp.unityMCP node");
            Assert.AreEqual("remote", (string)unity["type"],
                "Kilo Code HTTP config must use type:remote, not type:http/streamableHttp");
            Assert.AreEqual(true, (bool)unity["enabled"],
                "Kilo Code config must set enabled:true");
            Assert.IsNull(unity["disabled"], "Kilo Code must not write the legacy disabled field");
            Assert.IsNotNull(unity["url"], "HTTP transport should set a url");
            Assert.IsNull(unity["command"], "HTTP transport should not include a command");
        }

        [Test]
        public void ApplyUnityServerToExistingConfig_ForKiloCode_RewritesStaleStdioToRemote()
        {
            var client = new KiloCodeConfigurator().Client;

            // Simulate a stale local (stdio) entry that Kilo would have shown as the wrong transport.
            var root = new JObject
            {
                ["mcp"] = new JObject
                {
                    ["unityMCP"] = new JObject
                    {
                        ["command"] = "uvx",
                        ["args"] = new JArray("unity-mcp-server"),
                        ["type"] = "local"
                    }
                }
            };

            var result = ConfigJsonBuilder.ApplyUnityServerToExistingConfig(root, uvPath: null, client);

            Assert.AreEqual("https://app.kilo.ai/config.json", (string)result["$schema"],
                "Rewrite should add the kilo.jsonc $schema when missing");
            var unity = (JObject)result.SelectToken("mcp.unityMCP");
            Assert.NotNull(unity, "Expected mcp.unityMCP node");
            Assert.AreEqual("remote", (string)unity["type"],
                "Existing config should be rewritten to type:remote for Kilo Code");
            Assert.AreEqual(true, (bool)unity["enabled"], "Existing config should gain enabled:true");
            Assert.IsNull(unity["command"], "HTTP transport should remove the stale stdio command");
        }

        [Test]
        public void BuildManualConfigJson_ForCline_StillUsesStreamableHttpInMcpServers()
        {
            var client = new ClineConfigurator().Client;

            var root = JObject.Parse(ConfigJsonBuilder.BuildManualConfigJson(uvPath: null, client));

            Assert.IsNull(root["$schema"], "Cline must not write a $schema");
            var unity = (JObject)root.SelectToken("mcpServers.unityMCP");
            Assert.NotNull(unity, "Expected mcpServers.unityMCP node");
            Assert.AreEqual("streamableHttp", (string)unity["type"],
                "Cline must keep type:streamableHttp after the name-check was replaced with a flag");
        }

        [Test]
        public void BuildManualConfigJson_ForGenericHttpClient_UsesPlainHttpType()
        {
            // A client without a type override must continue to receive the generic type:http.
            var client = new McpClient { name = "Cursor" };

            var root = JObject.Parse(ConfigJsonBuilder.BuildManualConfigJson(uvPath: null, client));
            var unity = (JObject)root.SelectToken("mcpServers.unityMCP");

            Assert.NotNull(unity, "Expected mcpServers.unityMCP node");
            Assert.AreEqual("http", (string)unity["type"],
                "Clients without HttpTypeValue should keep the generic type:http");
        }
    }
}
