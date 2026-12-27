using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Setup;
using MCPForUnity.Editor.Localization;
using MCPForUnity.Editor.Windows;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.MenuItems
{
    public static class MCPForUnityMenu
    {
        [MenuItem(ProductInfo.MenuRoot + "/Toggle MCP Window %#m", priority = 1)]
        public static void ToggleMCPWindow()
        {
            MCPForUnityEditorWindow.ShowWindow();
        }

        [MenuItem(ProductInfo.MenuRoot + "/Local Setup Window", priority = 2)]
        public static void ShowSetupWindow()
        {
            SetupWindowService.ShowSetupWindow();
        }


        [MenuItem(ProductInfo.MenuRoot + "/Edit EditorPrefs", priority = 3)]
        public static void ShowEditorPrefsWindow()
        {
            EditorPrefsWindow.ShowWindow();
        }

        [MenuItem(ProductInfo.MenuRoot + "/Language/English", priority = 50)]
        private static void SetEnglish() => SetLanguage(McpLocalization.English);

        [MenuItem(ProductInfo.MenuRoot + "/Language/简体中文", priority = 51)]
        private static void SetSimplifiedChinese() => SetLanguage(McpLocalization.SimplifiedChinese);

        [MenuItem(ProductInfo.MenuRoot + "/Language/日本語", priority = 52)]
        private static void SetJapanese() => SetLanguage(McpLocalization.Japanese);

        [MenuItem(ProductInfo.MenuRoot + "/Language/한국어", priority = 53)]
        private static void SetKorean() => SetLanguage(McpLocalization.Korean);

        [MenuItem(ProductInfo.MenuRoot + "/Language/Español", priority = 54)]
        private static void SetSpanish() => SetLanguage(McpLocalization.Spanish);

        [MenuItem(ProductInfo.MenuRoot + "/Language/Français", priority = 55)]
        private static void SetFrench() => SetLanguage(McpLocalization.French);

        private static void SetLanguage(string language)
        {
            McpLocalization.SetLanguage(language);
            MCPForUnityEditorWindow.RefreshLocalization();
            MCPForUnityEditorWindow.ShowWindow();
        }
    }
}
