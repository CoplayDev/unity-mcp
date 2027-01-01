using System.Collections.Generic;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Helpers
{
    public class HttpEndpointProjectScopeTests
    {
        private readonly Dictionary<string, string> _saved = new();

        [SetUp]
        public void SetUp()
        {
            foreach (string key in new[] {
                EditorPrefKeys.LegacyHttpBaseUrl, EditorPrefKeys.LegacyHttpRemoteBaseUrl,
                EditorPrefKeys.LegacyHttpTransportScope, EditorPrefKeys.LegacyApiKey,
                EditorPrefKeys.HttpBaseUrl, EditorPrefKeys.HttpRemoteBaseUrl,
                EditorPrefKeys.HttpTransportScope, EditorPrefKeys.ApiKey })
            {
                _saved[key] = EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key) : null;
                EditorPrefs.DeleteKey(key);
            }
            EditorConfigurationCache.Instance.Refresh();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var pair in _saved)
            {
                if (pair.Value == null) EditorPrefs.DeleteKey(pair.Key);
                else EditorPrefs.SetString(pair.Key, pair.Value);
            }
            EditorConfigurationCache.Instance.Refresh();
        }

        [Test]
        public void LocalUrlUsesTheProjectKeyAndUpdatesTheCacheImmediately()
        {
            Assert.AreEqual("http://127.0.0.1:8080", HttpEndpointUtility.GetLocalBaseUrl());
            EditorPrefs.SetString(EditorPrefKeys.LegacyHttpBaseUrl, "http://127.0.0.1:9001");
            HttpEndpointUtility.SaveLocalBaseUrl("localhost:9002/mcp");
            string key = $"MCPForUnity.HttpUrl_{ProjectIdentityUtility.GetProjectHash()}";
            Assert.AreEqual("http://127.0.0.1:9002", EditorPrefs.GetString(key));
            Assert.AreEqual("http://127.0.0.1:9001", EditorPrefs.GetString(EditorPrefKeys.LegacyHttpBaseUrl));
            Assert.AreEqual(HttpEndpointUtility.GetLocalBaseUrl(), EditorConfigurationCache.Instance.HttpBaseUrl);
        }

        [Test]
        public void SavingInheritedSettingsPinsThemEvenWhenTheCacheIsUnchanged()
        {
            const string url = "http://127.0.0.1:9001";
            var cache = EditorConfigurationCache.Instance;
            EditorPrefs.SetString(EditorPrefKeys.LegacyHttpBaseUrl, url);
            EditorPrefs.SetString(EditorPrefKeys.LegacyHttpTransportScope, "local");
            cache.Refresh();
            Assert.AreEqual(url, cache.HttpBaseUrl);
            cache.SetHttpBaseUrl(url);
            cache.SetHttpTransportScope("local");
            EditorPrefs.SetString(EditorPrefKeys.LegacyHttpBaseUrl, "http://localhost:9010");
            EditorPrefs.SetString(EditorPrefKeys.LegacyHttpTransportScope, "remote");
            cache.InvalidateKey(nameof(cache.HttpBaseUrl));
            cache.InvalidateKey(nameof(cache.HttpTransportScope));
            Assert.AreEqual(url, cache.HttpBaseUrl);
            Assert.AreEqual("local", cache.HttpTransportScope);
        }

        [Test]
        public void RemoteCredentialDoesNotFollowAChangedOrClearedEndpoint()
        {
            const string legacy = "https://a.invalid";
            EditorPrefs.SetString(EditorPrefKeys.LegacyHttpRemoteBaseUrl, legacy);
            EditorPrefs.SetString(EditorPrefKeys.LegacyApiKey, "legacy");
            HttpEndpointUtility.SaveRemoteBaseUrl("a.invalid/mcp");
            Assert.AreEqual("legacy", HttpEndpointUtility.GetRemoteApiKey());
            HttpEndpointUtility.SaveRemoteBaseUrl("b.invalid");
            Assert.AreEqual("https://b.invalid", EditorConfigurationCache.Instance.HttpRemoteBaseUrl);
            Assert.IsEmpty(HttpEndpointUtility.GetRemoteApiKey());
            EditorPrefs.SetString(EditorPrefKeys.ApiKey, "project");
            Assert.AreEqual("project", HttpEndpointUtility.GetRemoteApiKey());
            HttpEndpointUtility.SaveRemoteBaseUrl("");
            EditorConfigurationCache.Instance.Refresh();
            Assert.IsEmpty(HttpEndpointUtility.GetRemoteBaseUrl());
            Assert.IsEmpty(EditorConfigurationCache.Instance.HttpRemoteBaseUrl);
            Assert.IsEmpty(HttpEndpointUtility.GetRemoteApiKey());
            Assert.AreEqual(legacy, EditorPrefs.GetString(EditorPrefKeys.LegacyHttpRemoteBaseUrl));
            Assert.AreEqual("legacy", EditorPrefs.GetString(EditorPrefKeys.LegacyApiKey));
        }
    }
}
