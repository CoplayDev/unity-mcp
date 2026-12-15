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
            // Another editor can replace the shared handshake while the server is probed, so the stop only
            // goes ahead if the handshake is still the one whose server was probed.
            // This runs on quit only;
            // domain reloads must NOT stop the server (and don't — this handler is gated on EditorApplication.quitting).
            try
            {
                var server = MCPServiceLocator.Server;
                if (!server.TryGetManagedLocalHttpServerPort(out int port, out string probedHandshake))
                {
                    return; // No handshake: nothing for StopManagedLocalHttpServer to stop.
                }

                if (OtherEditorsStillConnected(port))
                {
                    McpLog.Info("Shutdown cleanup: other Unity editors are still connected to the local HTTP server; leaving it running.");
                    return;
                }

                server.TryGetManagedLocalHttpServerPort(out _, out string currentHandshake);
                if (!IsSameHandshake(probedHandshake, currentHandshake))
                {
                    McpLog.Info("Shutdown cleanup: another editor replaced the local HTTP server handshake during the check; leaving the server running.");
                    return;
                }

                server.StopManagedLocalHttpServer();
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Shutdown cleanup: failed to stop local HTTP server: {ex.Message}");
            }
        }

        internal static bool IsSameHandshake(string probedHandshake, string currentHandshake) =>
            !string.IsNullOrEmpty(probedHandshake) && string.Equals(probedHandshake, currentHandshake, StringComparison.Ordinal);

        // Asks the server on the managed port which editors are connected. Any failure (no server, older
        // server without /api/instances, timeout) counts as "none", so the server is stopped as before.
        private static bool OtherEditorsStillConnected(int port)
        {
            try
            {
                string url = BuildInstancesUrl(HttpEndpointUtility.GetLocalBaseUrl(), port);
                if (url == null)
                {
                    return false;
                }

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
        /// Builds the <c>/api/instances</c> URL from the local base URL with <paramref name="port"/> (the managed
        /// server's port). Bind-only hosts are mapped to loopback, as the WebSocket client does. Null if unusable.
        /// </summary>
        internal static string BuildInstancesUrl(string localBaseUrl, int port)
        {
            if (port <= 0 || !Uri.TryCreate(localBaseUrl, UriKind.Absolute, out var baseUri))
            {
                return null;
            }

            string host = baseUri.Host;
            if (host == "0.0.0.0")
            {
                host = "127.0.0.1";
            }
            else if (host == "[::]" || host == "::")
            {
                host = "[::1]";
            }

            var builder = new UriBuilder(baseUri)
            {
                Host = host,
                Port = port,
                Path = baseUri.AbsolutePath.TrimEnd('/') + "/api/instances",
                Query = string.Empty,
                Fragment = string.Empty
            };
            return builder.Uri.AbsoluteUri;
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

