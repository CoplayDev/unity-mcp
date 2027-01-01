using System;
using System.Threading.Tasks;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Services.Server;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows.Components.Connection
{
    /// <summary>
    /// Controller for the Connection section of the MCP for Unity editor window.
    /// Handles transport protocol, HTTP/stdio configuration, connection status, and health checks.
    /// </summary>
    public class McpConnectionSection
    {
        // Transport protocol enum
        private enum TransportProtocol
        {
            HTTPLocal,
            HTTPRemote,
            Stdio
        }

        // UI Elements
        private EnumField transportDropdown;
        private VisualElement transportMismatchWarning;
        private Label transportMismatchText;
        private VisualElement versionMismatchWarning;
        private Label versionMismatchText;
        private VisualElement httpUrlRow;
        private VisualElement httpServerControlRow;
        private Foldout manualCommandFoldout;
        private VisualElement httpServerCommandSection;
        private TextField httpServerCommandField;
        private Button copyHttpServerCommandButton;
        private Label httpServerCommandHint;
        private TextField httpUrlField;
        private Button startHttpServerButton;
        private VisualElement serverIndicator;
        private Label serverStatus;
        private VisualElement unitySocketPortRow;
        private TextField unityPortField;
        private VisualElement statusIndicator;
        private Label connectionStatusLabel;
        private Button connectionToggleButton;

        // API Key UI Elements (for remote-hosted mode)
        private VisualElement apiKeyRow;
        private TextField apiKeyField;
        private Button getApiKeyButton;
        private Button clearApiKeyButton;
        private string cachedLoginUrl;

        private bool connectionToggleInProgress;
        private bool httpServerToggleInProgress;
        private bool stoppingHttpServer;
        private Task verificationTask;
        private string lastHealthStatus;
        private int consecutiveVerifyFailures;
        private EditorAsyncRefresh<bool> localServerRefresh;
        private EditorAsyncRefresh<Tuple<string, string>> commandRefresh;
        internal Func<string, bool> LocalServerProbe = ServerManagementService.IsLocalHttpServerReachable;
        private string localProbeKey, shownCommandKey;
        private bool hasLocalProbeResult;
        private int connectionEpoch;
        private bool lastLocalServerRunning;
        private int consecutiveServerDownPolls;
        private bool sessionWasRunning;

        // Reference to Advanced section for health status updates
        private Action<bool, string> onHealthStatusUpdate;

        // Events
        public event Action OnManualConfigUpdateRequested;
        public event Action OnTransportChanged;

        public VisualElement Root { get; private set; }

        public void SetHealthStatusUpdateCallback(Action<bool, string> callback)
        {
            onHealthStatusUpdate = callback;
        }

        public McpConnectionSection(VisualElement root)
        {
            Root = root;
            Root.RegisterCallback<DetachFromPanelEvent>(_ => connectionEpoch++);
            CacheUIElements();
            InitializeUI();
            RegisterCallbacks();
        }

        private void CacheUIElements()
        {
            transportDropdown = Root.Q<EnumField>("transport-dropdown");
            transportMismatchWarning = Root.Q<VisualElement>("transport-mismatch-warning");
            transportMismatchText = Root.Q<Label>("transport-mismatch-text");
            versionMismatchWarning = Root.Q<VisualElement>("version-mismatch-warning");
            versionMismatchText = Root.Q<Label>("version-mismatch-text");
            httpUrlRow = Root.Q<VisualElement>("http-url-row");
            httpServerControlRow = Root.Q<VisualElement>("http-server-control-row");
            manualCommandFoldout = Root.Q<Foldout>("manual-command-foldout");
            httpServerCommandSection = Root.Q<VisualElement>("http-server-command-section");
            httpServerCommandField = Root.Q<TextField>("http-server-command");
            copyHttpServerCommandButton = Root.Q<Button>("copy-http-server-command-button");
            httpServerCommandHint = Root.Q<Label>("http-server-command-hint");
            httpUrlField = Root.Q<TextField>("http-url");
            startHttpServerButton = Root.Q<Button>("start-http-server-button");
            serverIndicator = Root.Q("server-indicator");
            serverStatus = Root.Q<Label>("server-status");
            unitySocketPortRow = Root.Q<VisualElement>("unity-socket-port-row");
            unityPortField = Root.Q<TextField>("unity-port");
            statusIndicator = Root.Q<VisualElement>("status-indicator");
            connectionStatusLabel = Root.Q<Label>("connection-status");
            connectionToggleButton = Root.Q<Button>("connection-toggle");

            // API Key UI Elements
            apiKeyRow = Root.Q<VisualElement>("api-key-row");
            apiKeyField = Root.Q<TextField>("api-key-field");
            getApiKeyButton = Root.Q<Button>("get-api-key-button");
            clearApiKeyButton = Root.Q<Button>("clear-api-key-button");
        }

        private void InitializeUI()
        {
            // Ensure manual command foldout starts collapsed
            if (manualCommandFoldout != null)
            {
                manualCommandFoldout.value = false;
            }

            transportDropdown.Init(TransportProtocol.HTTPLocal);
            bool useHttpTransport = EditorConfigurationCache.Instance.UseHttpTransport;
            if (!useHttpTransport)
            {
                transportDropdown.value = TransportProtocol.Stdio;
            }
            else
            {
                // Back-compat: if scope pref isn't set yet, infer from current URL.
                string scope = EditorConfigurationCache.Instance.HttpTransportScope;
                if (string.IsNullOrEmpty(scope))
                {
                    scope = MCPServiceLocator.Server.IsLocalUrl() ? "local" : "remote";
                    try
                    {
                        EditorConfigurationCache.Instance.SetHttpTransportScope(scope);
                    }
                    catch
                    {
                        McpLog.Debug("Failed to set HttpTransportScope pref.");
                    }
                }

                transportDropdown.value = scope == "remote" ? TransportProtocol.HTTPRemote : TransportProtocol.HTTPLocal;
            }

            // Set tooltips
            if (httpUrlField != null)
                httpUrlField.tooltip = "HTTP endpoint URL for the MCP server. Use localhost for local servers.";
            if (unityPortField != null)
                unityPortField.tooltip = "Port for Unity's internal MCP bridge socket. Used for stdio transport.";
            if (connectionToggleButton != null)
                connectionToggleButton.tooltip = "Start or end the MCP session between Unity and the server.";

            httpUrlField.value = HttpEndpointUtility.GetBaseUrl();

            // Initialize API key field
            if (apiKeyField != null)
            {
                apiKeyField.value = HttpEndpointUtility.GetRemoteApiKey();
                apiKeyField.tooltip = "API key for remote-hosted MCP server authentication";
                apiKeyField.isPasswordField = true;
                apiKeyField.maskChar = '*';
            }

            int unityPort = EditorPrefs.GetInt(EditorPrefKeys.UnitySocketPort, 0);
            if (unityPort == 0)
            {
                unityPort = MCPServiceLocator.Bridge.CurrentPort;
            }
            unityPortField.value = unityPort.ToString();

            UpdateHttpFieldVisibility();
            RefreshHttpUi();
            UpdateConnectionStatus();
        }

        private void RegisterCallbacks()
        {
            transportDropdown.RegisterValueChangedCallback(evt =>
            {
                InvalidateConnectionRefresh();
                var previous = (TransportProtocol)evt.previousValue;
                var selected = (TransportProtocol)evt.newValue;
                bool useHttp = selected != TransportProtocol.Stdio;
                EditorConfigurationCache.Instance.SetUseHttpTransport(useHttp);

                // Clear any stale resume flags when user manually changes transport
                try { EditorPrefs.DeleteKey(EditorPrefKeys.ResumeStdioAfterReload); } catch { }
                HttpBridgeReloadHandler.CancelPendingResume();
                HttpAutoStartHandler.CancelPendingReconnect();

                if (useHttp)
                {
                    string scope = selected == TransportProtocol.HTTPRemote ? "remote" : "local";
                    EditorConfigurationCache.Instance.SetHttpTransportScope(scope);
                }

                // Swap the displayed URL to match the newly selected scope
                SyncUrlFieldToScope();
                UpdateHttpFieldVisibility();
                RefreshHttpUi();
                UpdateConnectionStatus();
                OnManualConfigUpdateRequested?.Invoke();
                OnTransportChanged?.Invoke();
                McpLog.Info($"Transport changed to: {evt.newValue}");

                // Best-effort: stop the deselected transport to avoid leaving duplicated sessions running.
                // (Switching between HttpLocal/HttpRemote does not require stopping.)
                bool prevWasHttp = previous != TransportProtocol.Stdio;
                bool nextIsHttp = selected != TransportProtocol.Stdio;
                if (prevWasHttp != nextIsHttp)
                {
                    var stopMode = nextIsHttp ? TransportMode.Stdio : TransportMode.Http;
                    try
                    {
                        var stopTask = MCPServiceLocator.TransportManager.StopAsync(stopMode);
                        stopTask.ContinueWith(t =>
                        {
                            try
                            {
                                if (t.IsFaulted)
                                {
                                    var msg = t.Exception?.GetBaseException()?.Message ?? "Unknown error";
                                    McpLog.Warn($"Async stop of {stopMode} transport failed: {msg}");
                                }
                            }
                            catch { }
                        }, TaskScheduler.Default);
                    }
                    catch (Exception ex)
                    {
                        McpLog.Warn($"Failed to stop previous transport ({stopMode}) after selection change: {ex.Message}");
                    }
                }
            });

            // Don't normalize/overwrite the URL on every keystroke (it fights the user and can duplicate schemes).
            // Instead, persist + normalize on focus-out / Enter, then update UI once.
            httpUrlField.RegisterCallback<FocusOutEvent>(_ => PersistHttpUrlFromField());
            httpUrlField.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                {
                    PersistHttpUrlFromField();
                    evt.StopPropagation();
                }
            });

            if (startHttpServerButton != null)
            {
                startHttpServerButton.clicked += () =>
                {
                    if (!lastLocalServerRunning || EditorUtility.DisplayDialog("Stop Local Server",
                        "Other projects may also use this server. To disconnect only this project, use Disconnect.",
                        "Stop Server", "Cancel"))
                        OnHttpServerToggleClicked();
                };
            }

            if (copyHttpServerCommandButton != null)
            {
                copyHttpServerCommandButton.clicked += () =>
                {
                    if (!string.IsNullOrEmpty(httpServerCommandField?.value) && copyHttpServerCommandButton.enabledSelf)
                    {
                        EditorGUIUtility.systemCopyBuffer = httpServerCommandField.value;
                        McpLog.Info("HTTP server command copied to clipboard.");
                    }
                };
            }

            unityPortField.RegisterCallback<FocusOutEvent>(_ => PersistUnityPortFromField());
            unityPortField.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                {
                    PersistUnityPortFromField();
                    evt.StopPropagation();
                }
            });

            connectionToggleButton.clicked += OnConnectionToggleClicked;

            // API Key field callbacks
            if (apiKeyField != null)
            {
                apiKeyField.RegisterCallback<FocusOutEvent>(_ => PersistApiKeyFromField());
                apiKeyField.RegisterCallback<KeyDownEvent>(evt =>
                {
                    if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                    {
                        PersistApiKeyFromField();
                        evt.StopPropagation();
                    }
                });
            }

            if (getApiKeyButton != null)
            {
                getApiKeyButton.clicked += OnGetApiKeyClicked;
            }

            if (clearApiKeyButton != null)
            {
                clearApiKeyButton.clicked += OnClearApiKeyClicked;
            }
        }

        private void PersistHttpUrlFromField()
        {
            if (httpUrlField == null)
            {
                return;
            }

            HttpEndpointUtility.SaveBaseUrl(httpUrlField.text);
            if (HttpEndpointUtility.IsRemoteScope())
            {
                apiKeyField?.SetValueWithoutNotify(HttpEndpointUtility.GetRemoteApiKey());
                UpdateConnectionStatus();
            }
            // Update displayed value to normalized form without re-triggering callbacks/caret jumps.
            httpUrlField.SetValueWithoutNotify(HttpEndpointUtility.GetBaseUrl());
            // Invalidate cached login URL so it is re-fetched for the new base URL.
            cachedLoginUrl = null;
            OnManualConfigUpdateRequested?.Invoke();
            RefreshHttpUi();
        }

        // Consecutive failed reachability polls (0.75s cadence) required before an active
        // session is declared orphaned. A single stale reading used to be enough, and one
        // missed probe on a machine busy with test runs or reloads tore down healthy
        // sessions into reconnect churn (#1207).
        internal const int OrphanedSessionDownPollThreshold = 3;

        internal static bool ShouldEndOrphanedSession(
            bool httpLocalSelected,
            bool sessionRunning,
            bool toggleInProgress,
            bool editorBusy,
            int consecutiveDownPolls)
        {
            return httpLocalSelected
                && sessionRunning
                && !toggleInProgress
                && !editorBusy
                && consecutiveDownPolls >= OrphanedSessionDownPollThreshold;
        }

        // Consecutive failed bridge verifications required before the health indicator is
        // shown as Unhealthy ("broken"). A stdio domain reload briefly rebinds the listener
        // — the port can even hop (e.g. 6402 -> 6403) — during which a single VerifyAsync()
        // ping transiently fails with "Bridge not running" even though the bridge recovers on
        // its own. Flashing broken on that lone miss is misleading, so debounce: require
        // repeated failures before surfacing it.
        internal const int UnhealthyVerificationThreshold = 2;

        internal static bool ShouldReportUnhealthy(int consecutiveVerifyFailures)
            => consecutiveVerifyFailures >= UnhealthyVerificationThreshold;

        public void UpdateConnectionStatus()
        {
            var bridgeService = MCPServiceLocator.Bridge;
            bool isRunning = bridgeService.IsRunning;
            bool showLocalServerControls = IsHttpLocalSelected();
            bool debugMode = EditorPrefs.GetBool(EditorPrefKeys.DebugLogs, false);
            // EditorConfigurationCache is the source of truth for transport selection after domain reload
            // (EditorPrefs is still used for debugMode and other UI-only state)
            bool stdioSelected = !EditorConfigurationCache.Instance.UseHttpTransport;

            // Keep the Start/Stop Server button label in sync even when the session is not running
            // (e.g., orphaned server after a domain reload).
            // NOTE: This also updates lastLocalServerRunning which is used below for session toggle visibility.
            UpdateStartHttpButtonState();

            // A down-poll streak accumulated before/while no session was running must not
            // carry into a freshly started session — it would satisfy orphan detection
            // before the first post-start probe refreshes (the poll cadence is 0.75s).
            if (isRunning && !sessionWasRunning)
            {
                consecutiveServerDownPolls = 0;
            }
            sessionWasRunning = isRunning;

            // Detect orphaned session: if HTTP Local session thinks it's running but the server is gone,
            // automatically end the session to keep UI in sync with reality.
            bool editorBusy = EditorApplication.isCompiling || EditorApplication.isUpdating;
            if (ShouldEndOrphanedSession(showLocalServerControls, isRunning, connectionToggleInProgress,
                    editorBusy, consecutiveServerDownPolls))
            {
                _ = EndOrphanedSessionAsync();
                return; // Cleanup updates the UI after confirming the session state.
            }

            // For HTTP Local: show session toggle button only when server is running (so user can manually start/end session).
            // For Stdio/HTTP Remote: always show the session toggle button.
            // This separates server lifecycle from session lifecycle for multi-instance scenarios.
            // We use lastLocalServerRunning which was just refreshed by UpdateStartHttpButtonState() above.
            if (connectionToggleButton != null)
            {
                bool showSessionToggle = !showLocalServerControls || lastLocalServerRunning;
                connectionToggleButton.style.display = showSessionToggle ? DisplayStyle.Flex : DisplayStyle.None;
            }

            if (isRunning)
            {
                connectionStatusLabel.text = stdioSelected ? "Active" : "Connected";
                statusIndicator.RemoveFromClassList("disconnected");
                statusIndicator.AddToClassList("connected");
                connectionToggleButton.text = stdioSelected ? "End Session" : "Disconnect";
                connectionToggleButton.SetEnabled(true); // Re-enable in case it was disabled during resumption

                // Force the UI to reflect the actual port being used
                unityPortField.value = bridgeService.CurrentPort.ToString();
                unityPortField.SetEnabled(false);
            }
            else
            {
                // Check if we're resuming the stdio bridge after a domain reload.
                // During this brief window, show "Resuming..." instead of "No Session" to avoid UI flicker.
                bool isStdioResuming = stdioSelected
                    && EditorPrefs.GetBool(EditorPrefKeys.ResumeStdioAfterReload, false);

                if (isStdioResuming)
                {
                    connectionStatusLabel.text = "Resuming...";
                    // Keep the indicator in a neutral/transitional state
                    statusIndicator.RemoveFromClassList("connected");
                    statusIndicator.RemoveFromClassList("disconnected");
                    connectionToggleButton.text = stdioSelected ? "Start Session" : "Connect";
                    connectionToggleButton.SetEnabled(false);
                }
                else
                {
                    connectionStatusLabel.text = "No Session";
                    statusIndicator.RemoveFromClassList("connected");
                    statusIndicator.AddToClassList("disconnected");
                    connectionToggleButton.text = stdioSelected ? "Start Session" : "Connect";

                    bool httpRemoteSelected = transportDropdown != null
                        && (TransportProtocol)transportDropdown.value == TransportProtocol.HTTPRemote;
                    bool httpRemoteNeedsKey = httpRemoteSelected
                        && string.IsNullOrEmpty(HttpEndpointUtility.GetRemoteApiKey());
                    string remoteUrlError = null;
                    bool remoteUrlAllowed = !httpRemoteSelected
                        || HttpEndpointUtility.IsCurrentRemoteUrlAllowed(out remoteUrlError);

                    bool httpLocalSelected = IsHttpLocalSelected();
                    string localUrlError = null;
                    bool localUrlAllowed = !httpLocalSelected
                        || TryGetLocalHttpLaunchPolicy(out _, out localUrlError);

                    bool blockedByRemoteUrlPolicy = httpRemoteSelected && !remoteUrlAllowed;
                    bool blockedByLocalUrlPolicy = httpLocalSelected && !localUrlAllowed;
                    bool canStartSession = !httpRemoteNeedsKey && !blockedByRemoteUrlPolicy && !blockedByLocalUrlPolicy;
                    connectionToggleButton.SetEnabled(canStartSession);

                    if (httpRemoteNeedsKey)
                    {
                        connectionToggleButton.tooltip = "An API key is required for HTTP Remote. Enter one above.";
                    }
                    else if (blockedByRemoteUrlPolicy)
                    {
                        connectionToggleButton.tooltip = remoteUrlError ?? "HTTP Remote URL is blocked by current security settings.";
                    }
                    else if (blockedByLocalUrlPolicy)
                    {
                        connectionToggleButton.tooltip = localUrlError ?? "HTTP Local URL is blocked by current security settings.";
                    }
                    else
                    {
                        connectionToggleButton.tooltip = string.Empty;
                    }
                }

                unityPortField.SetEnabled(!isStdioResuming);

                int savedPort = EditorPrefs.GetInt(EditorPrefKeys.UnitySocketPort, 0);
                unityPortField.value = (savedPort == 0
                    ? bridgeService.CurrentPort
                    : savedPort).ToString();
            }

            connectionToggleButton?.EnableInClassList("server-running", isRunning);
        }

        public void UpdateHttpServerCommandDisplay()
        {
            if (httpServerCommandSection == null || httpServerCommandField == null)
            {
                return;
            }

            bool useHttp = transportDropdown != null && (TransportProtocol)transportDropdown.value != TransportProtocol.Stdio;
            bool httpLocalSelected = IsHttpLocalSelected();
            bool isLocalHttpUrlAllowed = TryGetLocalHttpLaunchPolicy(out _, out string localUrlError);

            // Only show the local-server helper UI when HTTP Local is selected.
            if (!useHttp || !httpLocalSelected)
            {
                commandRefresh?.Invalidate();
                shownCommandKey = null;
                httpServerCommandSection.style.display = DisplayStyle.None;
                httpServerCommandField.value = string.Empty;
                httpServerCommandField.tooltip = string.Empty;
                httpServerCommandField.SetEnabled(false);
                if (httpServerCommandHint != null)
                {
                    httpServerCommandHint.text = string.Empty;
                }
                if (copyHttpServerCommandButton != null)
                {
                    copyHttpServerCommandButton.SetEnabled(false);
                }
                return;
            }

            httpServerCommandSection.style.display = DisplayStyle.Flex;

            if (!isLocalHttpUrlAllowed)
            {
                commandRefresh?.Invalidate();
                shownCommandKey = null;
                httpServerCommandField.value = string.Empty;
                httpServerCommandField.tooltip = string.Empty;
                httpServerCommandField.SetEnabled(false);
                httpServerCommandSection.EnableInClassList("http-local-invalid-url", true);
                if (httpServerCommandHint != null)
                {
                    string requirements = HttpEndpointUtility.GetHttpLocalHostRequirementText();
                    httpServerCommandHint.text = $"⚠ {localUrlError ?? $"HTTP Local requires a loopback URL ({requirements})."}";
                    httpServerCommandHint.AddToClassList("http-local-url-error");
                }
                copyHttpServerCommandButton?.SetEnabled(false);
                return;
            }

            httpServerCommandSection.EnableInClassList("http-local-invalid-url", false);
            httpServerCommandField.SetEnabled(true);
            if (httpServerCommandHint != null)
            {
                httpServerCommandHint.RemoveFromClassList("http-local-url-error");
            }

            var server = MCPServiceLocator.Server;
            if (server is not ServerManagementService { UsesDefaultCommand: true })
            {
                // A replaced service builds its own command.
                commandRefresh?.Invalidate(retryIfOutdated: false);
                shownCommandKey = null;
                bool available = server.TryGetLocalHttpServerCommand(out string replacedCommand, out string replacedError);
                ApplyHttpServerCommand(available ? replacedCommand : null, replacedError);
                return;
            }

            var context = WindowRefreshContext.Capture();
            // The command on screen belongs to earlier settings. Do not offer it for copying.
            if (shownCommandKey != context.Key) ApplyHttpServerCommand(null, "Checking...");
            commandRefresh ??= new EditorAsyncRefresh<Tuple<string, string>>(Root, 30);
            commandRefresh.Request(context.Key, () =>
            {
                context.Resolve();
                new ServerCommandBuilder().TryBuildCommand(context, out _, out _, out string command, out string error);
                return Tuple.Create(command, error);
            }, (result, _) =>
            {
                ApplyHttpServerCommand(result.Item1, result.Item2);
                shownCommandKey = context.Key;
            }, () => IsHttpLocalSelected() && TryGetLocalHttpLaunchPolicy(out _, out _) && context.IsCurrent,
                onFailure: _ =>
                {
                    ApplyHttpServerCommand(null, null);
                    shownCommandKey = null;
                }, onOutdated: UpdateHttpServerCommandDisplay);
        }

        private void ApplyHttpServerCommand(string command, string error)
        {
            if (!string.IsNullOrEmpty(command))
            {
                httpServerCommandField.value = command;
                httpServerCommandField.tooltip = command;
                if (httpServerCommandHint != null)
                {
                    httpServerCommandHint.text = "Run this command in your shell if you prefer to start the server manually.";
                }
                if (copyHttpServerCommandButton != null)
                {
                    copyHttpServerCommandButton.SetEnabled(true);
                }
            }
            else
            {
                httpServerCommandField.value = string.Empty;
                httpServerCommandField.tooltip = string.Empty;
                if (httpServerCommandHint != null)
                {
                    httpServerCommandHint.text = error ?? "The command is not available with the current configuration.";
                }
                if (copyHttpServerCommandButton != null)
                {
                    copyHttpServerCommandButton.SetEnabled(false);
                }
            }
        }

        private void UpdateHttpFieldVisibility()
        {
            bool useHttp = (TransportProtocol)transportDropdown.value != TransportProtocol.Stdio;
            bool httpLocalSelected = IsHttpLocalSelected();
            bool httpRemoteSelected = transportDropdown != null && (TransportProtocol)transportDropdown.value == TransportProtocol.HTTPRemote;

            httpUrlRow.style.display = useHttp ? DisplayStyle.Flex : DisplayStyle.None;
            httpServerControlRow.style.display = useHttp && httpLocalSelected ? DisplayStyle.Flex : DisplayStyle.None;
            unitySocketPortRow.style.display = useHttp ? DisplayStyle.None : DisplayStyle.Flex;

            // Manual Server Launch foldout only relevant for HTTP Local
            if (manualCommandFoldout != null)
                manualCommandFoldout.style.display = httpLocalSelected ? DisplayStyle.Flex : DisplayStyle.None;

            // API key fields only visible in HTTP Remote mode
            if (apiKeyRow != null)
                apiKeyRow.style.display = httpRemoteSelected ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private bool IsHttpLocalSelected()
        {
            return transportDropdown != null && (TransportProtocol)transportDropdown.value == TransportProtocol.HTTPLocal;
        }

        private bool TryGetLocalHttpLaunchPolicy(out string localBaseUrl, out string localUrlError)
        {
            localBaseUrl = HttpEndpointUtility.GetLocalBaseUrl();
            return HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(localBaseUrl, out localUrlError);
        }

        private void SyncUrlFieldToScope()
        {
            if (httpUrlField == null) return;
            httpUrlField.SetValueWithoutNotify(HttpEndpointUtility.GetBaseUrl());
            cachedLoginUrl = null;
        }

        private void UpdateStartHttpButtonState()
        {
            if (startHttpServerButton == null)
                return;

            bool useHttp = transportDropdown != null && (TransportProtocol)transportDropdown.value != TransportProtocol.Stdio;
            if (!useHttp)
            {
                startHttpServerButton.SetEnabled(false);
                startHttpServerButton.tooltip = string.Empty;
                return;
            }

            bool httpLocalSelected = IsHttpLocalSelected();
            bool localUrlAllowedForLaunch = TryGetLocalHttpLaunchPolicy(out _, out string localUrlError);
            bool canStartLocalServer = httpLocalSelected && localUrlAllowedForLaunch;
            bool localServerRunning = false;

            if (httpLocalSelected)
            {
                string key = GetConnectionRefreshKey();
                if (key != localProbeKey)
                {
                    localProbeKey = key;
                    consecutiveServerDownPolls = 0;
                    hasLocalProbeResult = false;
                    lastLocalServerRunning = false;
                }
                string url = HttpEndpointUtility.GetLocalBaseUrl();
                var probe = LocalServerProbe;
                var server = MCPServiceLocator.Server;
                localServerRefresh ??= new EditorAsyncRefresh<bool>(Root, 0.75);
                if (server.GetType() != typeof(ServerManagementService))
                {
                    // Only the built-in probe is known to be safe on a worker. Ask a replaced service on this
                    // thread, at the same interval.
                    bool reachable = localServerRefresh.Covers(key) ? lastLocalServerRunning : server.IsLocalHttpServerReachable();
                    probe = _ => reachable;
                }
                localServerRefresh.Request(key, () => probe(url), (running, fresh) =>
                {
                    lastLocalServerRunning = running;
                    hasLocalProbeResult = true;
                    if (!fresh) return;
                    // Only a newly completed probe counts, never cached false on focus.
                    consecutiveServerDownPolls = EditorApplication.isCompiling || EditorApplication.isUpdating
                        || httpServerToggleInProgress || connectionToggleInProgress ? 0
                        : running ? 0 : consecutiveServerDownPolls + 1;
                    UpdateConnectionStatus();
                }, () => IsHttpLocalSelected() && GetConnectionRefreshKey() == key);
                localServerRunning = lastLocalServerRunning;
            }

            // Server button only controls server lifecycle (Start/Stop Server).
            // Session lifecycle is handled by the separate connectionToggleButton.
            bool shouldShowStop = localServerRunning;
            // While we are launching+connecting and the server isn't up yet, show a transient "Starting…" label.
            if (stoppingHttpServer)
            {
                startHttpServerButton.text = "Stopping…";
            }
            else if (httpServerToggleInProgress && !localServerRunning)
            {
                startHttpServerButton.text = "Starting…";
            }
            else
            {
                startHttpServerButton.text = httpLocalSelected && !hasLocalProbeResult ? "Checking..."
                    : shouldShowStop ? "Stop Server" : "Start Server";
            }
            // Note: Server logs may contain transient HTTP 400s on /mcp during startup probing and
            // CancelledError stack traces on shutdown when streaming requests are cancelled; this is expected.
            bool settled = hasLocalProbeResult && !httpServerToggleInProgress;
            serverStatus.text = !settled ? string.Empty : localServerRunning ? "Reachable" : "No response";
            serverIndicator.style.display = settled ? DisplayStyle.Flex : DisplayStyle.None;
            serverIndicator.EnableInClassList("connected", localServerRunning);
            startHttpServerButton.EnableInClassList("server-running", localServerRunning);
            startHttpServerButton.SetEnabled(
                !httpServerToggleInProgress && hasLocalProbeResult && (shouldShowStop || canStartLocalServer));
            startHttpServerButton.tooltip = httpLocalSelected
                ? (canStartLocalServer
                    ? string.Empty
                    : localUrlError ?? $"HTTP Local requires a loopback URL ({HttpEndpointUtility.GetHttpLocalHostRequirementText()}).")
                : string.Empty;
        }

        private void RefreshHttpUi()
        {
            UpdateStartHttpButtonState();
            UpdateHttpServerCommandDisplay();
        }

        internal static async Task<bool> StopHttpServerAsync(IServerManagementService server, IBridgeControlService bridgeService)
        {
            // A refused stop must not disconnect a healthy bridge. The user can also
            // switch transports or start another session while the original PID exits.
            var session = MCPServiceLocator.TransportManager.GetState(TransportMode.Http);
            // Derived services can reimplement the synchronous interface method.
            bool stopped = server.GetType() == typeof(ServerManagementService)
                ? await ((ServerManagementService)server).StopLocalHttpServerAsync()
                : server.StopLocalHttpServer();
            if (stopped && bridgeService.ActiveMode == TransportMode.Http && bridgeService.IsRunning
                && ReferenceEquals(session, MCPServiceLocator.TransportManager.GetState(TransportMode.Http)))
                await bridgeService.StopAsync();
            return stopped;
        }

        private async void OnHttpServerToggleClicked()
        {
            if (httpServerToggleInProgress)
            {
                return;
            }

            InvalidateConnectionRefresh();
            var bridgeService = MCPServiceLocator.Bridge;
            httpServerToggleInProgress = true;
            startHttpServerButton?.SetEnabled(false);

            try
            {
                // Check if a local server is running.
                bool serverRunning = IsHttpLocalSelected() && MCPServiceLocator.Server.IsLocalHttpServerReachable();

                // A stale Start button must not stop a server that just came online.
                if (serverRunning != lastLocalServerRunning)
                    return;

                if (serverRunning)
                {
                    stoppingHttpServer = true;
                    UpdateStartHttpButtonState();
                    HttpAutoStartHandler.CancelPendingReconnect();
                    bool stopped = await StopHttpServerAsync(MCPServiceLocator.Server, bridgeService);
                    if (stopped)
                    {
                        McpLog.Info("Server stopped");
                    }
                    else
                    {
                        McpLog.Warn("Could not confirm HTTP server shutdown. If you started it manually, stop it in its terminal.");
                    }
                }
                else
                {
                    // Start Server: launch the local HTTP server.
                    // When WE start the server, auto-start our session (we clearly want to use it).
                    // This differs from detecting an already-running server, where we require manual session start.
                    if (!TryGetLocalHttpLaunchPolicy(out _, out string localPolicyError))
                    {
                        string errorMsg = localPolicyError ?? "HTTP Local URL is blocked by current security settings.";
                        EditorUtility.DisplayDialog("Cannot Start HTTP Server", errorMsg, "OK");
                        McpLog.Warn($"Start server blocked by local URL security policy: {errorMsg}");
                        return;
                    }

                    // Reflect the transient "Starting…" state on the button before the (possibly long) launch.
                    UpdateStartHttpButtonState();

                    bool serverStarted = MCPServiceLocator.Server.StartLocalHttpServer();
                    if (serverStarted)
                    {
                        await TryAutoStartSessionAsync();
                    }
                    else
                    {
                        McpLog.Warn("Failed to start local HTTP server");
                    }
                }
            }
            catch (Exception ex)
            {
                McpLog.Error($"HTTP server toggle failed: {ex.Message}");
                EditorUtility.DisplayDialog("Error", $"Failed to toggle local HTTP server:\n\n{ex.Message}", "OK");
            }
            finally
            {
                stoppingHttpServer = false;
                httpServerToggleInProgress = false;
                // A probe from before the server started or stopped would show the wrong action.
                InvalidateConnectionRefresh();
                RefreshHttpUi();
                UpdateConnectionStatus();
            }
        }

        private async Task TryAutoStartSessionAsync()
        {
            // Wait for the HTTP server to become ready, then start the session.
            // This is called when THIS instance starts the server (not when detecting an external server).
            // Patience: keep polling reachability while the launched process is alive; declare failure only
            // when the process exits without the port coming up, or a generous hard cap is reached.
            var server = MCPServiceLocator.Server;
            var bridgeService = MCPServiceLocator.Bridge;
            string url = HttpEndpointUtility.GetLocalBaseUrl();

            var pollDelay = TimeSpan.FromMilliseconds(500);
            var hardCap = TimeSpan.FromMinutes(5);
            double startTime = EditorApplication.timeSinceStartup;

            while (true)
            {
                if (server.IsLocalHttpServerReachable())
                {
                    McpLog.Info($"Server ready on {url}");
                    bool started = await bridgeService.StartAsync();
                    if (started)
                    {
                        McpLog.Info("Session connected");
                        await VerifyBridgeConnectionAsync();
                        UpdateConnectionStatus();
                        return;
                    }
                }

                bool processAlive = server.IsManagedServerLaunchProcessAlive();
                double elapsed = EditorApplication.timeSinceStartup - startTime;

                if ((!processAlive && elapsed > 1.0) || elapsed > hardCap.TotalSeconds)
                {
                    // Last-resort connect attempt in case reachability detection missed a live server.
                    if (await bridgeService.StartAsync())
                    {
                        McpLog.Info("Session connected");
                        await VerifyBridgeConnectionAsync();
                        UpdateConnectionStatus();
                        return;
                    }

                    server.LogLocalHttpServerLaunchFailure();
                    return;
                }

                await Task.Delay(pollDelay);
            }
        }

        private void PersistUnityPortFromField()
        {
            if (unityPortField == null)
            {
                return;
            }

            string input = unityPortField.text?.Trim();
            if (!int.TryParse(input, out int requestedPort) || requestedPort <= 0)
            {
                unityPortField.value = MCPServiceLocator.Bridge.CurrentPort.ToString();
                return;
            }

            try
            {
                int storedPort = PortManager.SetPreferredPort(requestedPort);
                EditorPrefs.SetInt(EditorPrefKeys.UnitySocketPort, storedPort);
                unityPortField.value = storedPort.ToString();
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to persist Unity socket port: {ex.Message}");
                EditorUtility.DisplayDialog(
                    "Port Unavailable",
                    $"The requested port could not be used:\n\n{ex.Message}\n\nReverting to the active Unity port.",
                    "OK");
                unityPortField.value = MCPServiceLocator.Bridge.CurrentPort.ToString();
            }
        }

        private async void OnConnectionToggleClicked()
        {
            if (connectionToggleInProgress)
            {
                return;
            }

            InvalidateConnectionRefresh();
            var bridgeService = MCPServiceLocator.Bridge;
            connectionToggleInProgress = true;
            connectionToggleButton?.SetEnabled(false);

            try
            {
                bool httpRemoteForLog = transportDropdown != null
                    && (TransportProtocol)transportDropdown.value == TransportProtocol.HTTPRemote;

                if (bridgeService.IsRunning)
                {
                    // Clear any resume flags when user manually ends the session to prevent
                    // getting stuck in "Resuming..." state (the flag may have been set by a
                    // domain reload that started just before the user clicked End Session)
                    try { EditorPrefs.DeleteKey(EditorPrefKeys.ResumeStdioAfterReload); } catch { }
                    HttpBridgeReloadHandler.CancelPendingResume();
                    HttpAutoStartHandler.CancelPendingReconnect();

                    await bridgeService.StopAsync();
                    if (httpRemoteForLog)
                    {
                        McpLog.Info("Disconnected");
                    }
                }
                else
                {
                    bool httpRemoteSelected = httpRemoteForLog;
                    if (httpRemoteSelected
                        && !HttpEndpointUtility.IsCurrentRemoteUrlAllowed(out string remotePolicyError))
                    {
                        string errorMsg = remotePolicyError ?? "HTTP Remote URL is blocked by current security settings.";
                        EditorUtility.DisplayDialog("Connection Blocked", errorMsg, "OK");
                        McpLog.Warn($"Connection blocked by remote URL security policy: {errorMsg}");
                        return;
                    }

                    bool httpLocalSelected = IsHttpLocalSelected();
                    if (httpLocalSelected
                        && !TryGetLocalHttpLaunchPolicy(out _, out string localPolicyError))
                    {
                        string errorMsg = localPolicyError ?? "HTTP Local URL is blocked by current security settings.";
                        EditorUtility.DisplayDialog("Connection Blocked", errorMsg, "OK");
                        McpLog.Warn($"Connection blocked by local URL security policy: {errorMsg}");
                        return;
                    }

                    if (httpRemoteSelected)
                    {
                        McpLog.Info($"Connecting to {HttpEndpointUtility.GetRemoteBaseUrl()}…");
                    }

                    // The user is taking over bridge lifecycle: drop any pending reload-resume
                    // or interrupted auto-start reconnect so neither can bounce the session
                    // we are about to establish.
                    HttpBridgeReloadHandler.CancelPendingResume();
                    HttpAutoStartHandler.CancelPendingReconnect();

                    bool started = await bridgeService.StartAsync();
                    if (started)
                    {
                        if (httpRemoteSelected)
                        {
                            McpLog.Info("Connected");
                        }
                        await VerifyBridgeConnectionAsync();
                    }
                    else
                    {
                        var mode = EditorConfigurationCache.Instance.UseHttpTransport
                            ? TransportMode.Http : TransportMode.Stdio;
                        var state = MCPServiceLocator.TransportManager.GetState(mode);
                        string errorMsg = state?.Error
                            ?? "Failed to start the MCP session. Check the server URL and that the server is running.";
                        EditorUtility.DisplayDialog("Connection Failed", errorMsg, "OK");
                        if (httpRemoteSelected)
                        {
                            McpLog.Error($"Connection failed: {errorMsg}");
                        }
                        else
                        {
                            McpLog.Warn($"Failed to start MCP bridge: {errorMsg}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                McpLog.Error($"Connection toggle failed: {ex.Message}");
                EditorUtility.DisplayDialog("Connection Error",
                    $"Failed to toggle the MCP connection:\n\n{ex.Message}",
                    "OK");
            }
            finally
            {
                connectionToggleInProgress = false;
                connectionToggleButton?.SetEnabled(true);
                UpdateConnectionStatus();
            }
        }

        private async Task EndOrphanedSessionAsync()
        {
            // Fire-and-forget cleanup of orphaned session when server is no longer running.
            // This prevents the UI from showing "Session Active" when the underlying server is gone.
            try
            {
                connectionToggleInProgress = true;
                connectionToggleButton?.SetEnabled(false);

                // The listener may have recovered while the last negative result waited for an editor tick.
                consecutiveServerDownPolls = 0;
                var server = MCPServiceLocator.Server;
                string key = GetConnectionRefreshKey();
                string url = HttpEndpointUtility.GetLocalBaseUrl();
                var probe = LocalServerProbe;
                bool reachable = server.GetType() == typeof(ServerManagementService)
                    ? await Task.Run(() => probe(url))
                    : server.IsLocalHttpServerReachable();
                if (key != GetConnectionRefreshKey() || !ReferenceEquals(server, MCPServiceLocator.Server)
                    || EditorApplication.isCompiling || EditorApplication.isUpdating || reachable)
                    return;

                McpLog.Info("Server no longer running; ending orphaned session.");
                // Clear resume flags to prevent getting stuck in "Resuming..." state
                try { EditorPrefs.DeleteKey(EditorPrefKeys.ResumeStdioAfterReload); } catch { }
                HttpBridgeReloadHandler.CancelPendingResume();
                HttpAutoStartHandler.CancelPendingReconnect();

                await MCPServiceLocator.Bridge.StopAsync();
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to end orphaned session: {ex.Message}");
            }
            finally
            {
                connectionToggleInProgress = false;
                connectionToggleButton?.SetEnabled(true);
                UpdateConnectionStatus();
            }
        }

        private void PersistApiKeyFromField()
        {
            if (apiKeyField == null)
            {
                return;
            }

            string apiKey = apiKeyField.text?.Trim() ?? string.Empty;
            string existingKey = HttpEndpointUtility.GetRemoteApiKey();

            if (apiKey != existingKey)
            {
                // Pin an inherited URL before saving a project credential.
                HttpEndpointUtility.SaveRemoteBaseUrl(HttpEndpointUtility.GetRemoteBaseUrl());
                EditorPrefs.SetString(EditorPrefKeys.ApiKey, apiKey);
                OnManualConfigUpdateRequested?.Invoke();
                UpdateConnectionStatus();
                McpLog.Info(string.IsNullOrEmpty(apiKey) ? "API key cleared" : "API key updated");
            }
        }

        private async void OnGetApiKeyClicked()
        {
            if (getApiKeyButton != null)
            {
                getApiKeyButton.SetEnabled(false);
            }

            try
            {
                string loginUrl = await GetLoginUrlAsync();
                if (string.IsNullOrEmpty(loginUrl))
                {
                    EditorUtility.DisplayDialog("API Key",
                        "API key management is not available for this server. Contact your server administrator.",
                        "OK");
                    return;
                }
                Application.OpenURL(loginUrl);
            }
            catch (Exception ex)
            {
                McpLog.Error($"Failed to get login URL: {ex.Message}");
                EditorUtility.DisplayDialog("Error",
                    $"Failed to get API key login URL:\n\n{ex.Message}",
                    "OK");
            }
            finally
            {
                if (getApiKeyButton != null)
                {
                    getApiKeyButton.SetEnabled(true);
                }
            }
        }

        private async Task<string> GetLoginUrlAsync()
        {
            if (!string.IsNullOrEmpty(cachedLoginUrl))
            {
                return cachedLoginUrl;
            }

            string baseUrl = HttpEndpointUtility.GetBaseUrl();
            string loginUrlEndpoint = $"{baseUrl.TrimEnd('/')}/api/auth/login-url";

            try
            {
                using (var client = new System.Net.Http.HttpClient())
                {
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var response = await client.GetAsync(loginUrlEndpoint);

                    if (response.IsSuccessStatusCode)
                    {
                        string json = await response.Content.ReadAsStringAsync();
                        var result = Newtonsoft.Json.Linq.JObject.Parse(json);

                        if (result.Value<bool>("success"))
                        {
                            cachedLoginUrl = result.Value<string>("login_url");
                            return cachedLoginUrl;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                McpLog.Debug($"Failed to fetch login URL from {loginUrlEndpoint}: {ex.Message}");
            }

            return null;
        }

        private void OnClearApiKeyClicked()
        {
            EditorPrefs.SetString(EditorPrefKeys.ApiKey, string.Empty);
            if (apiKeyField != null)
            {
                apiKeyField.SetValueWithoutNotify(string.Empty);
            }
            OnManualConfigUpdateRequested?.Invoke();
            UpdateConnectionStatus();
            McpLog.Info("API key cleared");
        }

        private string GetConnectionRefreshKey()
        {
            var bridge = MCPServiceLocator.Bridge;
            var mode = bridge.ActiveMode;
            // A WebSocket can reconnect without changing its session ID.
            var client = mode.HasValue ? MCPServiceLocator.TransportManager.GetClient(mode.Value) : null;
            return string.Join("\n", HttpEndpointUtility.GetCurrentServerTransport(),
                HttpEndpointUtility.GetLocalBaseUrl(), HttpEndpointUtility.GetRemoteBaseUrl(),
                bridge.IsRunning, bridge.CurrentPort, mode, client?.State?.SessionId, client?.IsConnected, connectionEpoch);
        }

        private void InvalidateConnectionRefresh()
        {
            connectionEpoch++;
            consecutiveServerDownPolls = 0;
            consecutiveVerifyFailures = 0;
            localServerRefresh?.Invalidate();
            commandRefresh?.Invalidate();
        }

        public async Task VerifyBridgeConnectionAsync()
        {
            // Prevent concurrent verification calls
            if (verificationTask != null && !verificationTask.IsCompleted)
            {
                return;
            }

            verificationTask = VerifyBridgeConnectionInternalAsync();
            await verificationTask;
        }

        private async Task VerifyBridgeConnectionInternalAsync()
        {
            var bridgeService = MCPServiceLocator.Bridge;
            if (!bridgeService.IsRunning)
            {
                onHealthStatusUpdate?.Invoke(false, HealthStatus.Unknown);

                // Only log if state changed
                if (lastHealthStatus != HealthStatus.Unknown)
                {
                    McpLog.Warn("Cannot verify connection: Bridge is not running");
                    lastHealthStatus = HealthStatus.Unknown;
                }
                return;
            }

            string key = GetConnectionRefreshKey();
            var panel = Root.panel;
            var result = await bridgeService.VerifyAsync();
            if (!ReferenceEquals(Root.panel, panel) || key != GetConnectionRefreshKey()) return;

            string newStatus;
            bool isHealthy;
            if (result.Success && result.PingSucceeded)
            {
                newStatus = HealthStatus.Healthy;
                isHealthy = true;
                consecutiveVerifyFailures = 0;

                // Only log if state changed
                if (lastHealthStatus != newStatus)
                {
                    McpLog.Debug($"Connection verification successful: {result.Message}");
                    lastHealthStatus = newStatus;
                }
            }
            else if (result.HandshakeValid)
            {
                // Handshake succeeded, so the socket is reachable — not the transient
                // rebind case. Ping failing is a genuine warning; reset the miss counter.
                newStatus = HealthStatus.PingFailed;
                isHealthy = false;
                consecutiveVerifyFailures = 0;

                // Log once per distinct warning state
                if (lastHealthStatus != newStatus)
                {
                    McpLog.Warn($"Connection verification warning: {result.Message}");
                    lastHealthStatus = newStatus;
                }
            }
            else
            {
                // Could not reach the bridge at all. A stdio reload rebinds the listener
                // (the port can hop), so one miss does not mean it is down. Debounce: only
                // surface "broken" after repeated failures (mirrors #1207). Until then leave
                // the indicator in its current state; the next verification resolves it.
                consecutiveVerifyFailures++;
                if (!ShouldReportUnhealthy(consecutiveVerifyFailures))
                {
                    McpLog.Debug(
                        $"Connection verification miss {consecutiveVerifyFailures}/{UnhealthyVerificationThreshold} " +
                        $"(transient, not surfacing): {result.Message}");
                    return;
                }

                newStatus = HealthStatus.Unhealthy;
                isHealthy = false;

                // Log once per distinct error state
                if (lastHealthStatus != newStatus)
                {
                    McpLog.Error($"Connection verification failed: {result.Message}");
                    lastHealthStatus = newStatus;
                }
            }

            onHealthStatusUpdate?.Invoke(isHealthy, newStatus);
        }

        /// <summary>
        /// Updates the transport mismatch warning banner based on the client's configured transport.
        /// Shows a warning if the client's transport doesn't match the server's current transport setting.
        /// </summary>
        /// <param name="clientName">The display name of the client being checked.</param>
        /// <param name="clientTransport">The transport the client is configured to use.</param>
        public void UpdateTransportMismatchWarning(string clientName, ConfiguredTransport clientTransport, bool hasProjectDirOverride = false)
        {
            if (transportMismatchWarning == null || transportMismatchText == null)
                return;

            // If client transport is unknown, hide the warning (we can't determine mismatch)
            if (clientTransport == ConfiguredTransport.Unknown)
            {
                transportMismatchWarning.RemoveFromClassList("visible");
                return;
            }

            // When a project dir override is active the registered transport belongs
            // to a different project and may legitimately differ from the local server
            // transport, so skip the mismatch check.
            if (hasProjectDirOverride)
            {
                transportMismatchWarning.RemoveFromClassList("visible");
                return;
            }

            // Determine the server's current transport setting (3-way: Stdio, Http, HttpRemote)
            ConfiguredTransport serverTransport = HttpEndpointUtility.GetCurrentServerTransport();

            // Check for mismatch
            bool hasMismatch = clientTransport != serverTransport;

            if (hasMismatch)
            {
                string clientTransportName = TransportDisplayName(clientTransport);
                string serverTransportName = TransportDisplayName(serverTransport);

                transportMismatchText.text = $"⚠ {clientName} is configured for \"{clientTransportName}\" but server is set to \"{serverTransportName}\". " +
                    "Click \"Configure\" in Client Configuration to update.";
                transportMismatchWarning.AddToClassList("visible");
            }
            else
            {
                transportMismatchWarning.RemoveFromClassList("visible");
            }
        }

        /// <summary>
        /// Clears the transport mismatch warning banner.
        /// </summary>
        public void ClearTransportMismatchWarning()
        {
            transportMismatchWarning?.RemoveFromClassList("visible");
        }

        /// <summary>
        /// Updates the version mismatch warning banner based on the client's configuration status.
        /// Shows a warning if the client is registered with a different package version than expected.
        /// </summary>
        /// <param name="clientName">The display name of the client being checked.</param>
        /// <param name="mismatchMessage">The mismatch message, or null if no mismatch.</param>
        public void UpdateVersionMismatchWarning(string clientName, string mismatchMessage)
        {
            if (versionMismatchWarning == null || versionMismatchText == null)
                return;

            if (string.IsNullOrEmpty(mismatchMessage))
            {
                versionMismatchWarning.RemoveFromClassList("visible");
                return;
            }

            versionMismatchText.text = $"⚠ {clientName}: {mismatchMessage}";
            versionMismatchWarning.AddToClassList("visible");
        }

        /// <summary>
        /// Clears the version mismatch warning banner.
        /// </summary>
        public void ClearVersionMismatchWarning()
        {
            versionMismatchWarning?.RemoveFromClassList("visible");
        }

        private static string TransportDisplayName(ConfiguredTransport transport)
        {
            return transport switch
            {
                ConfiguredTransport.Stdio => "stdio",
                ConfiguredTransport.Http => "HTTP Local",
                ConfiguredTransport.HttpRemote => "HTTP Remote",
                _ => "unknown"
            };
        }
    }
}
