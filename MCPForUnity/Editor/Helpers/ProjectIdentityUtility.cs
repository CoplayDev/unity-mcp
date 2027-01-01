using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Editor.Constants;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Provides shared utilities for deriving deterministic project identity information
    /// used by transport clients (hash, name, persistent session id).
    /// </summary>
    [InitializeOnLoad]
    internal static class ProjectIdentityUtility
    {
        private const string SessionPrefKey = EditorPrefKeys.SessionId;
        internal const string LocalPortsKey = SessionPrefKey + ".LocalPorts";
        private static bool _legacyKeyCleared;
        private static string _cachedProjectName = "Unknown";
        private static string _cachedProjectHash = "default";
        private static string _fallbackSessionId;
        private static readonly Dictionary<string, string> PendingLocalSessions = new();
        private static readonly HashSet<int> PendingLocalPorts = new();
        private static string _pendingSessionId;
        private static bool _cacheScheduled;

        static ProjectIdentityUtility()
        {
            ScheduleCacheRefresh();
            EditorApplication.projectChanged += ScheduleCacheRefresh;
            AssemblyReloadEvents.beforeAssemblyReload += PersistSessionIds;
        }

        private static void ScheduleCacheRefresh()
        {
            if (_cacheScheduled)
            {
                return;
            }

            _cacheScheduled = true;
            EditorApplication.delayCall += CacheIdentityOnMainThread;
        }

        private static void CacheIdentityOnMainThread()
        {
            EditorApplication.delayCall -= CacheIdentityOnMainThread;
            _cacheScheduled = false;
            UpdateIdentityCache();
        }

        private static void UpdateIdentityCache()
        {
            try
            {
                string dataPath = Application.dataPath;
                if (string.IsNullOrEmpty(dataPath))
                {
                    return;
                }

                _cachedProjectHash = ComputeProjectHash(dataPath);
                _cachedProjectName = ComputeProjectName(dataPath);
            }
            catch
            {
                // Ignore and keep defaults
            }
        }

        /// <summary>
        /// Returns the SHA1 hash of the current project path (truncated to 16 characters).
        /// Matches the legacy hash used by the stdio bridge and server registry.
        /// </summary>
        public static string GetProjectHash()
        {
            EnsureIdentityCache();
            return _cachedProjectHash;
        }

        public static string GetProjectScopedKey(string key) => $"{key}_{GetProjectHash()}";

        /// <summary>
        /// Returns a human friendly project name derived from the Assets directory path,
        /// or "Unknown" if the name cannot be determined.
        /// </summary>
        public static string GetProjectName()
        {
            EnsureIdentityCache();
            return _cachedProjectName;
        }

        private static string ComputeProjectHash(string dataPath)
        {
            try
            {
                using SHA1 sha1 = SHA1.Create();
                byte[] bytes = Encoding.UTF8.GetBytes(dataPath);
                byte[] hashBytes = sha1.ComputeHash(bytes);
                var sb = new StringBuilder();
                foreach (byte b in hashBytes)
                {
                    sb.Append(b.ToString("x2"));
                }
                return sb.ToString(0, Math.Min(16, sb.Length)).ToLowerInvariant();
            }
            catch
            {
                return "default";
            }
        }

        private static string ComputeProjectName(string dataPath)
        {
            try
            {
                string projectPath = dataPath;
                projectPath = projectPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (projectPath.EndsWith("Assets", StringComparison.OrdinalIgnoreCase))
                {
                    projectPath = projectPath[..^6].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }

                string name = Path.GetFileName(projectPath);
                return string.IsNullOrEmpty(name) ? "Unknown" : name;
            }
            catch
            {
                return "Unknown";
            }
        }

        // A wildcard listener can be reached through different loopback aliases.
        // Only local endpoints share this lookup. The launch and session are verified separately.
        private static string LocalSessionKey(Uri origin)
        {
            var local = HttpEndpointUtility.GetLocalOrigin(origin?.OriginalString);
            return local == null ? null : $"{SessionPrefKey}.{local.Scheme}.{local.Port}";
        }

        // The socket thread can receive an ACK just before quit, with no editor tick left.
        public static void SetSessionId(string sessionId, Uri localOrigin = null)
        {
            if (string.IsNullOrEmpty(sessionId)) return;

            string key = LocalSessionKey(localOrigin);
            lock (PendingLocalSessions)
            {
                if (key != null)
                {
                    PendingLocalSessions[key] = sessionId;
                    PendingLocalPorts.Add(localOrigin.Port);
                }
                _pendingSessionId = sessionId;
            }

            EditorApplication.delayCall += PersistSessionIds;
        }

        internal static void PersistSessionIds()
        {
            try
            {
                string latest;
                lock (PendingLocalSessions)
                {
                    latest = _pendingSessionId;
                    if (latest == null) return;
                    foreach (var session in PendingLocalSessions)
                        SessionState.SetString(session.Key, session.Value);
                    if (PendingLocalPorts.Count > 0)
                    {
                        SessionState.SetIntArray(LocalPortsKey, GetLocalSessionPorts());
                        PendingLocalPorts.Clear();
                    }
                    PendingLocalSessions.Clear();
                    _pendingSessionId = null;
                }
                EditorPrefs.SetString(GetProjectScopedKey(SessionPrefKey), latest);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to persist session ID: {ex.Message}");
            }
        }

        // Switching endpoints disconnects the socket but does not release its registration.
        internal static int[] GetLocalSessionPorts()
        {
            lock (PendingLocalSessions)
                return PendingLocalPorts.Union(SessionState.GetIntArray(LocalPortsKey, Array.Empty<int>())).ToArray();
        }

        internal static string GetLocalSessionId(Uri origin)
        {
            string key = LocalSessionKey(origin);
            if (key == null) return "";
            lock (PendingLocalSessions)
                return PendingLocalSessions.TryGetValue(key, out string id) ? id : SessionState.GetString(key, "");
        }

        /// <summary>
        /// Retrieves a persistent session id for the plugin, creating one if absent.
        /// The session id is unique per project (scoped by project hash).
        /// </summary>
        public static string GetOrCreateSessionId()
        {
            try
            {
                // Make the session ID project-specific by including the project hash in the key
                string projectSpecificKey = GetProjectScopedKey(SessionPrefKey);

                string sessionId = EditorPrefs.GetString(projectSpecificKey, string.Empty);
                if (string.IsNullOrEmpty(sessionId))
                {
                    sessionId = Guid.NewGuid().ToString();
                    EditorPrefs.SetString(projectSpecificKey, sessionId);
                }
                return sessionId;
            }
            catch
            {
                // If prefs are unavailable (e.g. during batch tests) fall back to runtime guid.
                if (string.IsNullOrEmpty(_fallbackSessionId))
                {
                    _fallbackSessionId = Guid.NewGuid().ToString();
                }

                return _fallbackSessionId;
            }
        }

        /// <summary>
        /// Clears the persisted session id (mainly for tests).
        /// </summary>
        public static void ResetSessionId()
        {
            try
            {
                // Clear the project-specific session ID
                string projectSpecificKey = GetProjectScopedKey(SessionPrefKey);

                if (EditorPrefs.HasKey(projectSpecificKey))
                {
                    EditorPrefs.DeleteKey(projectSpecificKey);
                }

                if (!_legacyKeyCleared && EditorPrefs.HasKey(SessionPrefKey))
                {
                    EditorPrefs.DeleteKey(SessionPrefKey);
                    _legacyKeyCleared = true;
                }

                _fallbackSessionId = null;
            }
            catch
            {
                // Ignore
            }
        }

        private static void EnsureIdentityCache()
        {
            // When Application.dataPath is unavailable (e.g., batch mode) we fall back to
            // hashing the current working directory/Assets path so each project still
            // derives a deterministic, per-project session id rather than sharing "default".
            if (!string.IsNullOrEmpty(_cachedProjectHash) && _cachedProjectHash != "default")
            {
                return;
            }

            UpdateIdentityCache();

            if (!string.IsNullOrEmpty(_cachedProjectHash) && _cachedProjectHash != "default")
            {
                return;
            }

            string fallback = TryComputeFallbackProjectHash();
            if (!string.IsNullOrEmpty(fallback))
            {
                _cachedProjectHash = fallback;
            }
        }

        private static string TryComputeFallbackProjectHash()
        {
            try
            {
                string workingDirectory = Directory.GetCurrentDirectory();
                if (string.IsNullOrEmpty(workingDirectory))
                {
                    return "default";
                }

                // Normalise trailing separators so hashes remain stable
                workingDirectory = workingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return ComputeProjectHash(Path.Combine(workingDirectory, "Assets"));
            }
            catch
            {
                return "default";
            }
        }
    }
}
