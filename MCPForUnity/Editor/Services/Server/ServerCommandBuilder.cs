using System;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services.Server
{
    /// <summary>
    /// Builds uvx/server command strings for starting the MCP HTTP server.
    /// Handles platform-specific command construction.
    /// </summary>
    public class ServerCommandBuilder : IServerCommandBuilder
    {
        /// <inheritdoc/>
        public bool TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error)
        {
            fileName = null;
            arguments = null;
            displayCommand = null;
            error = null;

            bool useHttpTransport = EditorConfigurationCache.Instance.UseHttpTransport;
            if (!useHttpTransport)
            {
                error = $"HTTP transport is disabled. Enable it in the {ProductInfo.ProductName} window first.";
                return false;
            }

            string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
            if (!HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(httpUrl, out string localUrlError))
            {
                error = string.IsNullOrEmpty(localUrlError)
                    ? $"The configured URL ({httpUrl}) is not allowed for HTTP Local launch."
                    : $"{localUrlError} (configured URL: {httpUrl})";
                return false;
            }

            var (uvxPath, fromUrl, packageName) = AssetPathUtility.GetUvxCommandParts();
            if (string.IsNullOrEmpty(uvxPath))
            {
                error = "uv is not installed or found in PATH. Install it or set an override in Advanced Settings.";
                return false;
            }

            bool projectScopedTools = EditorPrefs.GetBool(
                EditorPrefKeys.ProjectScopedToolsLocalHttp,
                true
            );
            string scopedFlag = projectScopedTools ? " --project-scoped-tools" : string.Empty;

            // A local server checkout runs from its own project environment (`uv run`): the
            // project is installed editable in its .venv, so code edits apply on the next start
            // and dependencies come from the lock file, with nothing downloaded or rebuilt.
            // `uvx --no-cache --refresh --from <dir>` reinstalled every dependency into a
            // throwaway cache on each start (about 7 s instead of 1.3 s, online only, and a
            // fresh set of launcher exes for antivirus to trip over).
            string localProject = LocalServerProjectDir(fromUrl);
            string uvPath = localProject != null
                ? ChooseUvForLocalProject(uvxPath, MCPServiceLocator.Paths.HasUvxPathOverride)
                : null;
            if (uvPath != null)
            {
                fileName = uvPath;
                arguments = BuildLocalProjectArguments(localProject, packageName, httpUrl, scopedFlag,
                    Application.platform == RuntimePlatform.WindowsEditor);
                displayCommand = $"{QuoteIfNeeded(fileName)} {arguments}";
                return true;
            }

            string devFlags = AssetPathUtility.GetUvxDevFlags();

            // Use centralized helper for beta server / prerelease args
            string fromArgs = AssetPathUtility.GetBetaServerFromArgs(quoteFromPath: true);

            string args = string.IsNullOrEmpty(fromArgs)
                ? $"{devFlags}{packageName} --transport http --http-url {httpUrl}{scopedFlag}"
                : $"{devFlags}{fromArgs} {packageName} --transport http --http-url {httpUrl}{scopedFlag}";

            fileName = uvxPath;
            arguments = args;
            displayCommand = $"{QuoteIfNeeded(uvxPath)} {args}";
            return true;
        }

        /// <summary>
        /// Arguments for running a local server project with uv. The launcher hands the command to
        /// a shell (cmd.exe on Windows, bash elsewhere), so the directory is quoted for that shell:
        /// a path holding &amp; or $ reaches uv as one literal argument.
        /// </summary>
        public static string BuildLocalProjectArguments(string projectDir, string packageName, string httpUrl, string scopedFlag, bool windowsShell)
        {
            return $"run --directory {QuoteForShell(projectDir, windowsShell)} {packageName} --transport http --http-url {httpUrl}{scopedFlag}";
        }

        /// <summary>
        /// One literal argument for the launch shell. bash: single quotes, where nothing expands
        /// ($, backticks, &amp;), with an embedded ' written as '\''. cmd.exe: double quotes, which
        /// keep &amp;, | and spaces literal (a Windows path can't hold a double quote).
        /// </summary>
        public static string QuoteForShell(string value, bool windowsShell)
        {
            return windowsShell
                ? "\"" + value + "\""
                : "'" + value.Replace("'", "'\\''") + "'";
        }

        /// <summary>
        /// The uv to run a local project with, or null to keep the uvx launch. An explicit uvx
        /// override in Advanced Settings is the operator's choice of launcher, so it is honoured
        /// as is rather than swapped for a uv next to it; an auto-discovered uvx uses the uv that
        /// ships beside it. The caller passes the live override state (EditorPrefs, as the path
        /// resolver reads it), not a cached copy an override set since could be missing from.
        /// </summary>
        public static string ChooseUvForLocalProject(string uvxPath, bool hasUvxOverride)
        {
            return hasUvxOverride ? null : ResolveUvBesideUvx(uvxPath);
        }

        /// <summary>
        /// The uv that ships beside the resolved uvx, or null when there isn't one: then the launch
        /// keeps the uvx rather than running a program nobody selected. A bare uvx is the path
        /// resolver's last resort, returned when discovery found neither uvx nor uv on disk, so it
        /// stays on the uvx launch too instead of betting that the shell finds a uv.
        /// </summary>
        public static string ResolveUvBesideUvx(string uvxPath)
        {
            if (string.IsNullOrWhiteSpace(uvxPath) || !Path.IsPathRooted(uvxPath))
                return null;

            string uvPath = Path.Combine(Path.GetDirectoryName(uvxPath) ?? string.Empty, "uv" + Path.GetExtension(uvxPath));
            return File.Exists(uvPath) ? uvPath : null;
        }

        /// <summary>
        /// The folder of a local server source that is a Python project (has a pyproject.toml),
        /// or null for anything else (a package name, a git URL, a folder that isn't a project).
        /// Accepts a plain path or a file:// URL, including file:///C:/... on Windows.
        /// </summary>
        public static string LocalServerProjectDir(string source)
        {
            if (string.IsNullOrEmpty(source))
                return null;

            string path = source;
            if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                path = Uri.UnescapeDataString(path.Substring(7)); // file:///tmp/my%20checkout -> /tmp/my checkout
            if (path.Length >= 3 && path[0] == '/' && char.IsLetter(path[1]) && path[2] == ':')
                path = path.Substring(1);

            // A control character (a decoded %0A, say) can't survive the launch: the launcher strips
            // line breaks from the command, so uv would get a different folder than the one checked.
            if (path.Any(char.IsControl))
                return null;

            try
            {
                if (!Path.IsPathRooted(path))
                    return null;
                return File.Exists(Path.Combine(path, "pyproject.toml")) ? path : null;
            }
            catch (ArgumentException)
            {
                return null; // characters a path can't hold, e.g. a URL
            }
        }

        /// <inheritdoc/>
        public string BuildUvPathFromUvx(string uvxPath)
        {
            if (string.IsNullOrWhiteSpace(uvxPath))
            {
                return uvxPath;
            }

            string directory = Path.GetDirectoryName(uvxPath);
            string extension = Path.GetExtension(uvxPath);
            string uvFileName = "uv" + extension;

            return string.IsNullOrEmpty(directory)
                ? uvFileName
                : Path.Combine(directory, uvFileName);
        }

        /// <inheritdoc/>
        public string GetPlatformSpecificPathPrepend()
        {
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                return string.Join(Path.PathSeparator.ToString(), new[]
                {
                    "/opt/homebrew/bin",
                    "/usr/local/bin",
                    "/usr/bin",
                    "/bin"
                });
            }

            if (Application.platform == RuntimePlatform.LinuxEditor)
            {
                return string.Join(Path.PathSeparator.ToString(), new[]
                {
                    "/usr/local/bin",
                    "/usr/bin",
                    "/bin"
                });
            }

            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

                return string.Join(Path.PathSeparator.ToString(), new[]
                {
                    !string.IsNullOrEmpty(localAppData) ? Path.Combine(localAppData, "Programs", "uv") : null,
                    !string.IsNullOrEmpty(programFiles) ? Path.Combine(programFiles, "uv") : null
                }.Where(p => !string.IsNullOrEmpty(p)).ToArray());
            }

            return null;
        }

        /// <inheritdoc/>
        public string QuoteIfNeeded(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            return input.IndexOf(' ') >= 0 ? $"\"{input}\"" : input;
        }

    }
}
