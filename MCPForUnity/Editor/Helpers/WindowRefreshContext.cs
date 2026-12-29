using System;
using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>Editor-owned inputs captured before filesystem and executable discovery.</summary>
    internal sealed class WindowRefreshContext
    {
        internal bool UseHttp, Remote, AllowInsecureRemoteHttp, ForceRefresh, ProjectScopedTools, LocalLaunchAllowed;
        internal string LocalUrl, LocalRpcUrl, RemoteRpcUrl, RpcUrl, ApiKey, SystemRoot;
        internal string SourceOverride, PackageSource, PackageRoot, PackageVersion;
        // ProjectDir follows the Claude workspace override. UnityProjectDir never does.
        internal string UnityProjectDir, ProjectDirOverride, ProjectDir;
        internal string DeploySource, BackupPath, DeployTarget, LocalLaunchError;
        internal RuntimePlatform Platform;
        internal WindowPathResolution Paths;
        internal string DevFlags;
        internal IReadOnlyList<string> DevFlagList;
        internal bool HasProjectDirOverride, HasBackup, IsWindows;
        private Func<WindowPathResolution> resolvePaths;
        internal string Key { get; private set; }
        /// <summary>Main thread only. False once a captured setting has changed.</summary>
        internal bool IsCurrent => CaptureSettings().Key == Key;
        internal ConfiguredTransport Transport => !UseHttp ? ConfiguredTransport.Stdio :
            Remote ? ConfiguredTransport.HttpRemote : ConfiguredTransport.Http;
        internal IList<string> FromArgs => AssetPathUtility.GetBetaServerFromArgsList(
            string.IsNullOrEmpty(SourceOverride) ? string.Empty : PackageSource, PackageSource);
        internal string QuotedFromArgs => AssetPathUtility.GetBetaServerFromArgs(
            string.IsNullOrEmpty(SourceOverride) ? string.Empty : PackageSource, PackageSource, true);

        internal static WindowRefreshContext Capture()
        {
            var context = CaptureSettings();
            context.resolvePaths = CapturePaths();
            return context;
        }

        private static Func<WindowPathResolution> CapturePaths()
        {
            var paths = MCPServiceLocator.Paths;
            // Subclasses can reimplement IPathResolverService, so only the built-in service opts in implicitly.
            if (paths.GetType() == typeof(PathResolverService))
                return ((PathResolverService)paths).CaptureWindowResolution();
            if (paths is IWindowPathResolver windowPaths) return windowPaths.CaptureWindowResolution();

            // A replaced service makes no promise about threads. Ask it here, as the window did before.
            string uvx = paths.GetUvxPath();
            var resolution = new WindowPathResolution
            {
                HasOverride = paths.HasUvxPathOverride, HasFallback = paths.HasUvxPathFallback,
                OverridePath = EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, string.Empty),
                UvxPath = uvx, UvxValid = !string.IsNullOrEmpty(uvx) && paths.TryValidateUvxExecutable(uvx, out _),
                ClaudePath = paths.GetClaudeCliPath()
            };
            return () => resolution;
        }

        private static WindowRefreshContext CaptureSettings()
        {
            var package = PackageInfo.FindForAssembly(typeof(WindowRefreshContext).Assembly);
            string projectDir = Path.GetDirectoryName(Application.dataPath);
            var context = new WindowRefreshContext
            {
                UseHttp = EditorConfigurationCache.Instance.UseHttpTransport,
                Remote = HttpEndpointUtility.IsRemoteScope(),
                LocalUrl = HttpEndpointUtility.GetLocalBaseUrl(),
                LocalRpcUrl = HttpEndpointUtility.GetLocalMcpRpcUrl(),
                RemoteRpcUrl = HttpEndpointUtility.GetRemoteMcpRpcUrl(),
                RpcUrl = HttpEndpointUtility.GetMcpRpcUrl(),
                AllowInsecureRemoteHttp = HttpEndpointUtility.AllowInsecureRemoteHttp(),
                ApiKey = EditorPrefs.GetString(EditorPrefKeys.ApiKey, string.Empty),
                SourceOverride = EditorPrefs.GetString(EditorPrefKeys.GitUrlOverride, string.Empty),
                ProjectDirOverride = EditorPrefs.GetString(EditorPrefKeys.ClientProjectDirOverride, string.Empty),
                UnityProjectDir = projectDir,
                ProjectDir = projectDir,
                Platform = Application.platform,
                IsWindows = MCPServiceLocator.Platform.IsWindows(),
                SystemRoot = MCPServiceLocator.Platform.GetSystemRoot(),
                ForceRefresh = EditorPrefs.GetBool(EditorPrefKeys.DevModeForceServerRefresh, false),
                ProjectScopedTools = EditorPrefs.GetBool(EditorPrefKeys.ProjectScopedToolsLocalHttp, true),
                DeploySource = EditorPrefs.GetString(EditorPrefKeys.PackageDeploySourcePath, string.Empty),
                BackupPath = EditorPrefs.GetString(EditorPrefKeys.PackageDeployLastBackupPath, string.Empty),
                PackageVersion = package?.version,
                PackageRoot = package?.resolvedPath
            };
            if (string.IsNullOrEmpty(context.PackageRoot))
            {
                string assetPath = AssetPathUtility.GetMcpPackageRootPath();
                context.PackageRoot = string.IsNullOrEmpty(assetPath) ? null :
                    Path.GetFullPath(Path.Combine(context.ProjectDir, assetPath));
            }
            context.LocalLaunchAllowed = HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(
                context.LocalUrl, out context.LocalLaunchError);
            // Keys stay in memory. They can contain credentials and must never be logged.
            context.Key = string.Join("\n", MCPServiceLocator.RegistrationVersion,
                context.UseHttp, context.Remote, context.LocalUrl,
                context.RemoteRpcUrl, context.ApiKey, context.SourceOverride, context.ProjectDirOverride,
                context.ProjectDir, context.PackageVersion, context.PackageRoot, context.ForceRefresh,
                context.ProjectScopedTools, context.DeploySource, context.BackupPath, context.LocalLaunchAllowed,
                EditorPrefs.GetBool(EditorPrefKeys.AllowLanHttpBind, false),
                context.AllowInsecureRemoteHttp,
                EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, string.Empty),
                EditorPrefs.GetString(EditorPrefKeys.ClaudeCliPathOverride, string.Empty),
                Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("CLAUDE_CLI"));
            return context;
        }

        /// <summary>Worker-only: never reads EditorPrefs, Unity objects or package APIs.</summary>
        internal WindowRefreshContext Resolve()
        {
            Paths = resolvePaths();
            if (string.IsNullOrEmpty(PackageVersion)) PackageVersion = ReadPackageVersion(PackageRoot);
            PackageSource = AssetPathUtility.ResolveMcpServerPackageSource(SourceOverride, PackageVersion);
            HasProjectDirOverride = !string.IsNullOrEmpty(ProjectDirOverride) && Directory.Exists(ProjectDirOverride);
            if (HasProjectDirOverride) ProjectDir = ProjectDirOverride;
            HasBackup = !string.IsNullOrEmpty(BackupPath) && Directory.Exists(BackupPath);
            DeployTarget = !string.IsNullOrEmpty(PackageRoot) && Directory.Exists(PackageRoot)
                ? PackageRoot.Replace('\\', '/') : "Not found (check Packages/manifest.json)";
            bool force = ForceRefresh || AssetPathUtility.IsLocalServerPath(PackageSource);
            // Even an offline probe executes the local server package. Remote HTTP does not need it.
            bool offline = Transport != ConfiguredTransport.HttpRemote && !force && Paths.UvxValid
                && !Paths.HasFallback && ProbeOfflineCache(Paths.UvxPath, QuotedFromArgs);
            DevFlags = AssetPathUtility.GetUvxDevFlags(force, offline);
            DevFlagList = DevFlags.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return this;
        }

        private static string ReadPackageVersion(string packageRoot)
        {
            if (string.IsNullOrEmpty(packageRoot)) return "unknown";
            try { return JObject.Parse(File.ReadAllText(Path.Combine(packageRoot, "package.json")))["version"]?.ToString() ?? "unknown"; }
            catch (Exception) { return "unknown"; }
        }

        private static readonly object OfflineLock = new object();
        private static string offlineKey;
        private static DateTime offlineChecked;
        private static bool offlineResult;
        private static bool ProbeOfflineCache(string uvx, string fromArgs)
        {
            if (string.IsNullOrEmpty(uvx)) return false;
            // Shared by the three sections; the lock is only acquired on workers.
            lock (OfflineLock)
            {
                string key = uvx + "\n" + fromArgs;
                if (key == offlineKey && DateTime.UtcNow - offlineChecked < TimeSpan.FromSeconds(30)) return offlineResult;
                offlineResult = ExecPath.TryRun(uvx, $"--offline {fromArgs} mcp-for-unity --help", null,
                    out _, out _, 3000);
                offlineKey = key;
                offlineChecked = DateTime.UtcNow;
                return offlineResult;
            }
        }
    }
}
