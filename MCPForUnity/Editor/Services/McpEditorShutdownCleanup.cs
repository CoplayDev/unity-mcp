using System;
using System.Net.Http;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Best-effort cleanup when the Unity Editor is quitting.
    /// - Stops active transports so clients don't see a "hung" session longer than necessary.
    /// - Stops the local HTTP server this Unity instance launched (handshake/pidfile-based), so a
    ///   headless server doesn't become an invisible orphan. This runs on quit only, never on domain reload.
    ///   The server is left running while editors of other projects are still connected to it.
    /// </summary>
    [InitializeOnLoad]
    internal static class McpEditorShutdownCleanup
    {
        // Bounded so quitting never waits long on an unresponsive server.
        private const int ConnectedInstancesTimeoutMs = 500;

        static McpEditorShutdownCleanup()
        {
            // Guard against duplicate subscriptions across domain reloads.
            try { EditorApplication.quitting -= OnEditorQuitting; } catch { }
            EditorApplication.quitting += OnEditorQuitting;
        }

        // A -batchmode/CI instance resolves the interactive editor's server via the global
        // pidfile+port handshake, so cleanup there would stop another user's server. Mirror the
        // sibling guards (HttpAutoStartHandler, StdioBridgeHost): skip in batch unless opted in.
        internal static bool ShouldRunCleanup() =>
            ShouldRunCleanup(Application.isBatchMode, Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH"));

        internal static bool ShouldRunCleanup(bool isBatchMode, string allowBatchEnv) =>
            !isBatchMode || !string.IsNullOrWhiteSpace(allowBatchEnv);

        private static void OnEditorQuitting()
        {
            if (!ShouldRunCleanup()) return;

            // 1) Stop transports (best-effort, bounded wait).
            try
            {
                var transport = MCPServiceLocator.TransportManager;

                Task stopHttp = transport.StopAsync(TransportMode.Http);
                Task stopStdio = transport.StopAsync(TransportMode.Stdio);

                try { Task.WaitAll(new[] { stopHttp, stopStdio }, 750); } catch { }
            }
            catch (Exception ex)
            {
                // Avoid hard failures on quit.
                McpLog.Warn($"Shutdown cleanup: failed to stop transports: {ex.Message}");
            }

            // 2) Stop the local HTTP server this Unity instance launched (best-effort).
            // Headless servers have no terminal window, so an unstopped one is an invisible orphan.
            // StopManagedLocalHttpServer stops the server matching the pidfile+instance-token handshake.
            // That handshake lives in EditorPrefs, which every editor of this user shares, so when several
            // editors share one local server each of them matches it (#1299). Leave the server running
            // while editors of other projects are still connected; the last one to quit stops it.
            // This runs on quit only;
            // domain reloads must NOT stop the server (and don't — this handler is gated on EditorApplication.quitting).
            if (OtherEditorsStillConnected())
            {
                McpLog.Info("Shutdown cleanup: other Unity editors are still connected to the local HTTP server; leaving it running.");
                return;
            }

            try
            {
                MCPServiceLocator.Server.StopManagedLocalHttpServer();
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Shutdown cleanup: failed to stop local HTTP server: {ex.Message}");
            }
        }

        // Asks the local server which editors are connected. Any failure (no server, older server
        // without /api/instances, timeout) counts as "none", so the server is stopped as before.
        private static bool OtherEditorsStillConnected()
        {
            try
            {
                string url = HttpEndpointUtility.GetLocalBaseUrl().TrimEnd('/') + "/api/instances";
                using var client = new HttpClient { Timeout = TimeSpan.FromMilliseconds(ConnectedInstancesTimeoutMs) };
                using var response = client.GetAsync(url).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                {
                    return false;
                }

                string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return HasOtherConnectedInstance(body, ProjectIdentityUtility.GetProjectHash());
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True if the server's <c>/api/instances</c> response lists an editor whose project hash differs
        /// from <paramref name="ownProjectHash"/>. Unreadable or unsuccessful responses return false.
        /// </summary>
        internal static bool HasOtherConnectedInstance(string instancesJson, string ownProjectHash)
        {
            if (string.IsNullOrWhiteSpace(instancesJson))
            {
                return false;
            }

            try
            {
                var root = JObject.Parse(instancesJson);
                if (root.Value<bool?>("success") != true || !(root["instances"] is JArray instances))
                {
                    return false;
                }

                foreach (var instance in instances)
                {
                    string hash = (instance as JObject)?.Value<string>("hash");
                    if (!string.IsNullOrEmpty(hash) && !string.Equals(hash, ownProjectHash, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Malformed JSON: treat as no other editors.
            }

            return false;
        }
    }
}

