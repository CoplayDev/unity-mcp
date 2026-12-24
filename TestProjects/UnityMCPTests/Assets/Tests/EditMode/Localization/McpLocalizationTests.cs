using MCPForUnity.Editor.Localization;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.EditMode.Localization
{
    public class McpLocalizationTests
    {
        private const string LanguageKey = "MCPForUnity.Language";

        [SetUp] public void SetUp() { EditorPrefs.DeleteKey(LanguageKey); }
        [TearDown] public void TearDown() { EditorPrefs.DeleteKey(LanguageKey); }

        [Test] public void EnglishFallsBackToSource()
        {
            McpLocalization.SetLanguage(McpLocalization.English);
            Assert.That(McpLocalization.T("Connect"), Is.EqualTo("Connect"));
        }

        [Test] public void SimplifiedChineseTranslatesCommonLabels()
        {
            McpLocalization.SetLanguage(McpLocalization.SimplifiedChinese);
            Assert.That(McpLocalization.T("Connect"), Is.EqualTo("连接"));
            Assert.That(McpLocalization.T("Advanced Settings"), Is.EqualTo("高级设置"));
        }

        [Test] public void UnknownSourceFallsBackToSourceText()
        {
            McpLocalization.SetLanguage(McpLocalization.SimplifiedChinese);
            Assert.That(McpLocalization.T("An untranslated label"), Is.EqualTo("An untranslated label"));
        }
    }
}
