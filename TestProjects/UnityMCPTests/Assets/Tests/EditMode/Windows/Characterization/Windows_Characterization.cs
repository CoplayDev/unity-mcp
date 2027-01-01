using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using MCPForUnity.Editor.Windows;
using MCPForUnity.Editor.Windows.Components.Connection;
using MCPForUnity.Editor.Constants;
using UnityEngine.UIElements;

namespace MCPForUnityTests.Editor.Windows.Characterization
{
    [TestFixture]
    public class WindowsCharacterizationTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

        [Test]
        public void EditorPrefsWindow_HasScrollableItemsAndSupportsAllPreferenceTypes()
        {
            var type = typeof(EditorPrefsWindow);
            Assert.AreEqual(typeof(ScrollView), type.GetField("scrollView", PrivateInstance)?.FieldType);
            Assert.AreEqual(typeof(VisualElement), type.GetField("prefsContainer", PrivateInstance)?.FieldType);
            Assert.IsNotNull(type.GetMethod("CreateItemUI", PrivateInstance));
            CollectionAssert.IsSubsetOf(new[] { "String", "Int", "Float", "Bool" }, Enum.GetNames(typeof(EditorPrefType)));
        }

        [Test]
        public void SetupWindow_ExposesCreateGUIAndViewFields()
        {
            var type = typeof(MCPSetupWindow);
            Assert.IsNotNull(type.GetMethod("CreateGUI", BindingFlags.Public | BindingFlags.Instance));
            var fields = type.GetFields(PrivateInstance);
            Assert.GreaterOrEqual(fields.Count(f => f.FieldType == typeof(VisualElement)
                || f.FieldType == typeof(Label) || f.FieldType == typeof(Button)), 10);
        }

        [Test]
        public void ConnectionSection_HasViewBindingsAndTransportEvents()
        {
            var type = typeof(McpConnectionSection);
            Assert.GreaterOrEqual(type.GetFields(PrivateInstance)
                .Count(f => typeof(VisualElement).IsAssignableFrom(f.FieldType)), 10);
            foreach (string method in new[] { "CacheUIElements", "RegisterCallbacks", "PersistHttpUrlFromField" })
                Assert.IsNotNull(type.GetMethod(method, PrivateInstance), method);
            Assert.IsNotNull(type.GetEvent("OnManualConfigUpdateRequested"));
            Assert.IsNotNull(type.GetEvent("OnTransportChanged"));
        }

        [Test]
        public void WindowPreferenceKeys_AreNotEmpty()
        {
            var keys = new[]
            {
                EditorPrefKeys.UseHttpTransport, EditorPrefKeys.HttpTransportScope, EditorPrefKeys.UnitySocketPort,
                EditorPrefKeys.GitUrlOverride, EditorPrefKeys.DebugLogs, EditorPrefKeys.DevModeForceServerRefresh,
                EditorPrefKeys.PackageDeploySourcePath, EditorPrefKeys.ClaudeCliPathOverride, EditorPrefKeys.UvxPathOverride,
                EditorPrefKeys.EditorWindowActivePanel
            };
            foreach (string key in keys)
                Assert.IsNotEmpty(key);
        }

        [Test]
        public void McpAssetGenSection_HasModelDropdownAndSharedFalRowBuilders()
        {
            var type = typeof(MCPForUnity.Editor.Windows.Components.AssetGen.McpAssetGenSection);

            Assert.IsNotNull(type.GetMethod("AddModelDropdown", PrivateInstance),
                "expected a per-provider model dropdown builder");
            Assert.IsNotNull(type.GetMethod("AddSharedFalRow", PrivateInstance),
                "expected a shared-key fal row builder for audio and 3D");

            // AddProviderRow takes (parent, id, displayName, kind) so each row knows its catalog kind.
            var addRow = type.GetMethod("AddProviderRow", PrivateInstance);
            Assert.IsNotNull(addRow);
            Assert.AreEqual(4, addRow.GetParameters().Length, "AddProviderRow should take (parent, id, displayName, kind)");

            foreach (string phase in new[] { "CacheUIElements", "InitializeUI", "RegisterCallbacks" })
                Assert.IsNotNull(type.GetMethod(phase, PrivateInstance),
                    $"three-phase lifecycle method {phase} should remain");
        }

        [Test]
        public void McpAssetGenSection_HasRefreshHandler_AndCachedRefreshElements()
        {
            var type = typeof(MCPForUnity.Editor.Windows.Components.AssetGen.McpAssetGenSection);

            Assert.IsNotNull(type.GetMethod("OnRefreshClicked", PrivateInstance),
                "expected a Refresh click handler");
            Assert.IsNotNull(type.GetField("refreshButton", PrivateInstance),
                "expected the Refresh button to be cached (three-phase CacheUIElements)");
            Assert.IsNotNull(type.GetField("refreshStatusLabel", PrivateInstance),
                "expected the Refresh status label to be cached");
        }
    }
}
