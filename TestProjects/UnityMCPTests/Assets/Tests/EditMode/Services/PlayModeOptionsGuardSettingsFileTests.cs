using System.IO;
using MCPForUnity.Editor.Services;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
    [TestFixture]
    public class PlayModeOptionsGuardSettingsFileTests
    {
        private const string SettingsPath = "ProjectSettings/EditorSettings.asset";
        private const string GuardPrefix = "MCPForUnity.PlayModeOptions.";
        private const string MarkerPath = "Library/MCPPlayModeOptionsBackup.txt";

        private bool _originalEnabled;
        private EnterPlayModeOptions _originalOptions;
        private byte[] _settingsFile;
        private bool _guardPending;
        private bool _guardEnabled;
        private int _guardOptions;
        private byte[] _marker;

        private static string Settings(int enabled, int options, string newline = "\n") =>
            "%YAML 1.1" + newline +
            "--- !u!159 &1" + newline +
            "EditorSettings:" + newline +
            "  m_EnterPlayModeOptionsEnabled: " + enabled + newline +
            "  m_EnterPlayModeOptions: " + options + newline +
            "  m_GameObjectNamingDigits: 1" + newline;

        [SetUp]
        public void SetUp()
        {
            _originalEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _originalOptions = EditorSettings.enterPlayModeOptions;
            _settingsFile = File.Exists(SettingsPath) ? File.ReadAllBytes(SettingsPath) : null;
            _guardPending = SessionState.GetBool(GuardPrefix + "PendingRestore", false);
            _guardEnabled = SessionState.GetBool(GuardPrefix + "OriginalEnabled", false);
            _guardOptions = SessionState.GetInt(GuardPrefix + "OriginalOptions", 0);
            _marker = File.Exists(MarkerPath) ? File.ReadAllBytes(MarkerPath) : null;
        }

        [TearDown]
        public void TearDown()
        {
            EditorSettings.enterPlayModeOptions = _originalOptions;
            EditorSettings.enterPlayModeOptionsEnabled = _originalEnabled;
            if (_settingsFile != null) File.WriteAllBytes(SettingsPath, _settingsFile);
            SessionState.SetBool(GuardPrefix + "PendingRestore", _guardPending);
            SessionState.SetBool(GuardPrefix + "OriginalEnabled", _guardEnabled);
            SessionState.SetInt(GuardPrefix + "OriginalOptions", _guardOptions);
            if (_marker == null)
            {
                if (File.Exists(MarkerPath)) File.Delete(MarkerPath);
            }
            else File.WriteAllBytes(MarkerPath, _marker);
        }

        [TestCase(0)]
        [TestCase(1)]
        public void RevertTemporaryValues_RemovesTemporaryOptionsEvenWhenDisabled(int enabled)
        {
            string reverted = PlayModeOptionsGuard.RevertTemporaryValues(Settings(enabled, 1), false, EnterPlayModeOptions.None);

            Assert.AreEqual(Settings(0, 0), reverted);
        }

        [TestCase(0)]
        [TestCase(1)]
        public void RevertTemporaryValues_WhenOnlyDomainReloadWasAdded_RestoresOptionsOnly(int serializedEnabled)
        {
            string reverted = PlayModeOptionsGuard.RevertTemporaryValues(
                Settings(serializedEnabled, 3), true, EnterPlayModeOptions.DisableSceneReload);

            Assert.AreEqual(Settings(serializedEnabled, 2), reverted);
        }

        [TestCase(0)]
        [TestCase(1)]
        public void RevertTemporaryValues_LeavesUserOptionsAlone(int enabled)
        {
            string settings = Settings(enabled, 2);

            Assert.AreEqual(settings, PlayModeOptionsGuard.RevertTemporaryValues(settings, false, EnterPlayModeOptions.None));
        }

        [Test]
        public void RevertTemporaryValues_KeepsLineEndings()
        {
            string reverted = PlayModeOptionsGuard.RevertTemporaryValues(Settings(1, 1, "\r\n"), false, EnterPlayModeOptions.None);

            Assert.AreEqual(Settings(0, 0, "\r\n"), reverted);
        }

        private static string SaveTemporaryOptions()
        {
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None;
            EditorSettings.enterPlayModeOptionsEnabled = false;
            AssetDatabase.SaveAssets();
            string original = File.ReadAllText(SettingsPath);

            Assert.IsTrue(TestRunnerService.EnsurePlayModeRunsWithoutDomainReload());
            AssetDatabase.SaveAssets();
            StringAssert.Contains("m_EnterPlayModeOptions: 1", File.ReadAllText(SettingsPath));
            return original;
        }

        [Test]
        public void Restore_WhenSettingsAreLocked_DoesNotUndoALaterUserChoice()
        {
            SaveTemporaryOptions();
            using (File.Open(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
                PlayModeOptionsGuard.Restore();

            Assert.IsFalse(EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(EnterPlayModeOptions.None, EditorSettings.enterPlayModeOptions);
            Assert.IsFalse(PlayModeOptionsGuard.IsPending);

            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            if (!EditorSettings.enterPlayModeOptionsEnabled)
                EditorSettings.enterPlayModeOptionsEnabled = true;
            AssetDatabase.SaveAssets();
            string userSettings = File.ReadAllText(SettingsPath);
            PlayModeOptionsGuard.RestoreIfIdle();

            Assert.IsTrue(EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(EnterPlayModeOptions.DisableDomainReload, EditorSettings.enterPlayModeOptions);
            Assert.AreEqual(userSettings, File.ReadAllText(SettingsPath));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Restore_AfterAssetsWereSavedWithTemporaryValues_WritesOriginalsToDisk(bool disableDuringRun)
        {
            string original = SaveTemporaryOptions();
            if (disableDuringRun)
                EditorSettings.enterPlayModeOptionsEnabled = false;

            PlayModeOptionsGuard.Restore();

            Assert.IsFalse(PlayModeOptionsGuard.IsPending);
            Assert.AreEqual(original, File.ReadAllText(SettingsPath));
            Assert.IsFalse(EditorSettings.enterPlayModeOptionsEnabled);
            Assert.AreEqual(EnterPlayModeOptions.None, EditorSettings.enterPlayModeOptions);
        }
    }
}
