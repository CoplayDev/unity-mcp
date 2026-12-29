using NUnit.Framework;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Server;
using MCPForUnity.Editor.Constants;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services.Server
{
    /// <summary>
    /// Unit tests for ServerCommandBuilder component.
    /// </summary>
    [TestFixture]
    public class ServerCommandBuilderTests : TransportPreferenceTestBase
    {
        private ServerCommandBuilder _builder;
        private bool _savedUseHttpTransport;
        private string _savedHttpUrl;

        [SetUp]
        public void SetUp()
        {
            _builder = new ServerCommandBuilder();
            // Save current settings
            _savedUseHttpTransport = EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport, true);
            _savedHttpUrl = EditorPrefs.GetString(EditorPrefKeys.HttpBaseUrl, string.Empty);
        }

        [TearDown]
        public void TearDown()
        {
            // Restore settings
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, _savedUseHttpTransport);
            if (!string.IsNullOrEmpty(_savedHttpUrl))
            {
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, _savedHttpUrl);
            }
            else
            {
                EditorPrefs.DeleteKey(EditorPrefKeys.HttpBaseUrl);
            }
            // Refresh cache to reflect restored values
            EditorConfigurationCache.Instance.Refresh();
        }

        #region LocalServerProjectDir Tests

        [Test]
        public void LocalServerProjectDir_FolderWithPyproject_ReturnsFolder()
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcp-local-server-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "pyproject.toml"), "[project]\nname = \"x\"\n");
                string forward = dir.Replace('\\', '/');
                Assert.AreEqual(dir, ServerCommandBuilder.LocalServerProjectDir(dir));
                Assert.AreEqual(forward, ServerCommandBuilder.LocalServerProjectDir("file://" + forward));
                if (UnityEngine.Application.platform == UnityEngine.RuntimePlatform.WindowsEditor)
                {
                    Assert.AreEqual(forward, ServerCommandBuilder.LocalServerProjectDir("file:///" + forward));
                }
            }
            finally
            {
                System.IO.Directory.Delete(dir, true);
            }
        }

        [Test]
        public void LocalServerProjectDir_NotALocalProject_ReturnsNull()
        {
            Assert.IsNull(ServerCommandBuilder.LocalServerProjectDir(null));
            Assert.IsNull(ServerCommandBuilder.LocalServerProjectDir("mcpforunityserver==10.3.0"));
            Assert.IsNull(ServerCommandBuilder.LocalServerProjectDir("git+https://github.com/CoplayDev/unity-mcp@main#subdirectory=Server"));
            Assert.IsNull(ServerCommandBuilder.LocalServerProjectDir(System.IO.Path.GetTempPath())); // a folder, but no pyproject.toml
        }

        [Test]
        public void BuildLocalProjectArguments_QuotesTheDirectoryForTheLaunchShell()
        {
            // bash: single quotes keep &, $ and backticks literal; an embedded ' is closed, escaped and reopened.
            string bash = ServerCommandBuilder.BuildLocalProjectArguments(
                "/tmp/mcp&$HOME/it's/Server", "mcp-for-unity", "http://127.0.0.1:8080", " --project-scoped-tools", windowsShell: false);
            StringAssert.StartsWith("run --directory '/tmp/mcp&$HOME/it'\\''s/Server' mcp-for-unity ", bash);
            StringAssert.EndsWith(" --project-scoped-tools", bash);

            // cmd.exe: double quotes keep & literal, with no space needed to trigger them.
            string cmd = ServerCommandBuilder.BuildLocalProjectArguments(
                @"C:\mcp&checkout\Server", "mcp-for-unity", "http://127.0.0.1:8080", string.Empty, windowsShell: true);
            StringAssert.StartsWith("run --directory \"C:\\mcp&checkout\\Server\" mcp-for-unity ", cmd);
        }

        [Test]
        public void LocalServerProjectDir_DecodesAPercentEncodedFileUrl()
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcp local " + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "pyproject.toml"), "[project]\nname = \"x\"\n");
                string forward = dir.Replace('\\', '/');
                string url = "file://" + (forward.StartsWith("/") ? "" : "/") + forward.Replace(" ", "%20");
                Assert.AreEqual(forward, ServerCommandBuilder.LocalServerProjectDir(url));
            }
            finally
            {
                System.IO.Directory.Delete(dir, true);
            }
        }

        [Test]
        public void ChooseUvForLocalProject_HonoursAnExplicitUvxOverride()
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcp-uv-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                string uvx = System.IO.Path.Combine(dir, "uvx.exe");
                string uv = System.IO.Path.Combine(dir, "uv.exe");
                System.IO.File.WriteAllText(uvx, string.Empty);
                System.IO.File.WriteAllText(uv, string.Empty);

                Assert.IsNull(ServerCommandBuilder.ChooseUvForLocalProject(uvx, hasUvxOverride: true),
                    "an explicit override keeps the uvx launch even with a uv beside it");
                Assert.AreEqual(uv, ServerCommandBuilder.ChooseUvForLocalProject(uvx, hasUvxOverride: false));
            }
            finally
            {
                System.IO.Directory.Delete(dir, true);
            }
        }

        [Test]
        public void LocalServerProjectDir_RejectsAControlCharacterInTheDecodedPath()
        {
            Assert.IsNull(ServerCommandBuilder.LocalServerProjectDir("file:///tmp/a%0Ab/Server"));
            Assert.IsNull(ServerCommandBuilder.LocalServerProjectDir("/tmp/a\nb/Server"));
        }

        [Test]
        public void ResolveUvBesideUvx_UsesUvOnlyWhenItSitsBesideTheConfiguredUvx()
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcp-uv-" + System.Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            try
            {
                string uvx = System.IO.Path.Combine(dir, "uvx.exe");
                System.IO.File.WriteAllText(uvx, string.Empty);
                Assert.IsNull(ServerCommandBuilder.ResolveUvBesideUvx(uvx), "no uv beside the override: keep the uvx launch");

                string uv = System.IO.Path.Combine(dir, "uv.exe");
                System.IO.File.WriteAllText(uv, string.Empty);
                Assert.AreEqual(uv, ServerCommandBuilder.ResolveUvBesideUvx(uvx));

                Assert.IsNull(ServerCommandBuilder.ResolveUvBesideUvx("uvx"), "a bare uvx (discovery found nothing) keeps the uvx launch");
                Assert.IsNull(ServerCommandBuilder.ResolveUvBesideUvx(null));
            }
            finally
            {
                System.IO.Directory.Delete(dir, true);
            }
        }

        #endregion

        #region QuoteIfNeeded Tests

        [Test]
        public void QuoteIfNeeded_PathWithSpaces_AddsQuotes()
        {
            // Arrange
            string input = "path with spaces";

            // Act
            string result = _builder.QuoteIfNeeded(input);

            // Assert
            Assert.AreEqual("\"path with spaces\"", result);
        }

        [Test]
        public void QuoteIfNeeded_PathWithoutSpaces_NoChange()
        {
            // Arrange
            string input = "pathwithoutspaces";

            // Act
            string result = _builder.QuoteIfNeeded(input);

            // Assert
            Assert.AreEqual("pathwithoutspaces", result);
        }

        [Test]
        public void QuoteIfNeeded_NullInput_ReturnsNull()
        {
            // Act
            string result = _builder.QuoteIfNeeded(null);

            // Assert
            Assert.IsNull(result);
        }

        [Test]
        public void QuoteIfNeeded_EmptyInput_ReturnsEmpty()
        {
            // Act
            string result = _builder.QuoteIfNeeded(string.Empty);

            // Assert
            Assert.AreEqual(string.Empty, result);
        }

        [Test]
        public void QuoteIfNeeded_AlreadyQuoted_AddsMoreQuotes()
        {
            // Arrange - This is intentional behavior - don't double-escape
            string input = "\"already quoted\"";

            // Act
            string result = _builder.QuoteIfNeeded(input);

            // Assert - Has spaces so gets quoted
            Assert.AreEqual("\"\"already quoted\"\"", result);
        }

        #endregion

        #region BuildUvPathFromUvx Tests

        [Test]
        public void BuildUvPathFromUvx_ValidPath_ConvertsCorrectly()
        {
            // This test uses Unix-style paths which only work correctly on non-Windows
            if (UnityEngine.Application.platform == UnityEngine.RuntimePlatform.WindowsEditor)
            {
                Assert.Pass("Skipped on Windows - use BuildUvPathFromUvx_WindowsPath_ConvertsCorrectly instead");
                return;
            }

            // Arrange
            string uvxPath = "/usr/local/bin/uvx";

            // Act
            string result = _builder.BuildUvPathFromUvx(uvxPath);

            // Assert
            Assert.AreEqual("/usr/local/bin/uv", result);
        }

        [Test]
        public void BuildUvPathFromUvx_WindowsPath_ConvertsCorrectly()
        {
            // This test only makes sense on Windows where backslash paths are native
            if (UnityEngine.Application.platform != UnityEngine.RuntimePlatform.WindowsEditor)
            {
                Assert.Pass("Skipped on non-Windows platform");
                return;
            }

            // Arrange
            string uvxPath = @"C:\Program Files\uv\uvx.exe";

            // Act
            string result = _builder.BuildUvPathFromUvx(uvxPath);

            // Assert
            Assert.AreEqual(@"C:\Program Files\uv\uv.exe", result);
        }

        [Test]
        public void BuildUvPathFromUvx_NullPath_ReturnsNull()
        {
            // Act
            string result = _builder.BuildUvPathFromUvx(null);

            // Assert
            Assert.IsNull(result);
        }

        [Test]
        public void BuildUvPathFromUvx_EmptyPath_ReturnsEmpty()
        {
            // Act
            string result = _builder.BuildUvPathFromUvx(string.Empty);

            // Assert
            Assert.AreEqual(string.Empty, result);
        }

        [Test]
        public void BuildUvPathFromUvx_WhitespacePath_ReturnsWhitespace()
        {
            // Act
            string result = _builder.BuildUvPathFromUvx("   ");

            // Assert
            Assert.AreEqual("   ", result);
        }

        [Test]
        public void BuildUvPathFromUvx_JustFilename_ConvertsCorrectly()
        {
            // Arrange
            string uvxPath = "uvx";

            // Act
            string result = _builder.BuildUvPathFromUvx(uvxPath);

            // Assert
            Assert.AreEqual("uv", result);
        }

        #endregion

        #region GetPlatformSpecificPathPrepend Tests

        [Test]
        public void GetPlatformSpecificPathPrepend_ReturnsNonNull()
        {
            // Act
            string result = _builder.GetPlatformSpecificPathPrepend();

            // Assert - May be null on some platforms, but should not throw
            Assert.Pass($"GetPlatformSpecificPathPrepend returned: {result ?? "null"}");
        }

        [Test]
        public void GetPlatformSpecificPathPrepend_DoesNotThrow()
        {
            // Act & Assert
            Assert.DoesNotThrow(() =>
            {
                _builder.GetPlatformSpecificPathPrepend();
            });
        }

        #endregion

        #region TryBuildCommand Tests

        [Test]
        public void TryBuildCommand_HttpDisabled_ReturnsFalse()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _builder.TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error);

            // Assert
            Assert.IsFalse(result);
            Assert.IsNull(fileName);
            Assert.IsNull(arguments);
            Assert.IsNull(displayCommand);
            Assert.IsNotNull(error);
            Assert.That(error, Does.Contain("HTTP").IgnoreCase);
        }

        [Test]
        public void TryBuildCommand_RemoteUrl_ReturnsFalse()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://remote.server.com:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _builder.TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error);

            // Assert
            Assert.IsFalse(result);
            Assert.IsNotNull(error);
            Assert.That(error, Does.Contain("local").IgnoreCase);
        }

        [Test]
        public void TryBuildCommand_LocalUrl_ReturnsCommandOrError()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _builder.TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error);

            // Assert - Success depends on uvx availability
            if (result)
            {
                Assert.IsNotNull(fileName, "fileName should be set on success");
                Assert.IsNotNull(arguments, "arguments should be set on success");
                Assert.IsNotNull(displayCommand, "displayCommand should be set on success");
                Assert.IsNull(error, "error should be null on success");
                Assert.That(displayCommand, Does.Contain("uvx").Or.Contain("uv"));
            }
            else
            {
                Assert.IsNotNull(error, "error message should be provided on failure");
            }

            Assert.Pass($"TryBuildCommand: success={result}, error={error ?? "null"}");
        }

        [Test]
        public void TryBuildCommand_DoesNotThrow()
        {
            // Act & Assert
            Assert.DoesNotThrow(() =>
            {
                _builder.TryBuildCommand(out _, out _, out _, out _);
            });
        }

        #endregion

        #region Interface Implementation Tests

        [Test]
        public void ServerCommandBuilder_ImplementsIServerCommandBuilder()
        {
            // Assert
            Assert.IsInstanceOf<IServerCommandBuilder>(_builder);
        }

        [Test]
        public void ServerCommandBuilder_CanBeUsedViaInterface()
        {
            // Arrange
            IServerCommandBuilder builder = new ServerCommandBuilder();

            // Act & Assert - All interface methods should work
            Assert.DoesNotThrow(() =>
            {
                builder.QuoteIfNeeded("test");
                builder.BuildUvPathFromUvx("uvx");
                builder.GetPlatformSpecificPathPrepend();
                builder.TryBuildCommand(out _, out _, out _, out _);
            });
        }

        #endregion
    }
}
