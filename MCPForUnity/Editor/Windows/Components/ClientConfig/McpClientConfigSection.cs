using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Setup;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows.Components.ClientConfig
{
    /// <summary>
    /// Controller for the Client Configuration section of the MCP for Unity editor window.
    /// Handles client selection, configuration, status display, and manual configuration details.
    /// </summary>
    public class McpClientConfigSection
    {
        // UI Elements
        private DropdownField clientDropdown;
        private Button configureAllButton;
        private VisualElement clientStatusIndicator;
        private Label clientStatusLabel;
        private Button configureButton;
        private Button unregisterClaudeButton;
        private Button installSkillsButton;
        private VisualElement claudeCliPathRow;
        private TextField claudeCliPath;
        private Button browseClaudeButton;
        private VisualElement clientProjectDirRow;
        private TextField clientProjectDirField;
        private Button browseProjectDirButton;
        private Button clearProjectDirButton;
        private Foldout clientDetailsFoldout;
        private Foldout manualConfigFoldout;
        private TextField configPathField;
        private Button copyPathButton;
        private Button openFileButton;
        private TextField configJsonField;
        private Button copyJsonButton;
        private Label installationStepsLabel;

        // Data
        private readonly List<IMcpClientConfigurator> configurators;
        private readonly HashSet<IMcpClientConfigurator> statusRefreshInFlight = new();
        private EditorAsyncRefresh<McpClientConfiguratorBase.ClientRefreshResult> clientRefresh;
        private WindowRefreshContext displayedContext;
        private IMcpClientConfigurator displayedClient;
        private int selectedClientIndex = 0;
        private bool isSkillSyncInProgress;

        // Events
        /// <summary>
        /// Fired when the selected client's configured transport is detected/updated.
        /// The parameter contains the client name and its configured transport.
        /// </summary>
        public event Action<string, ConfiguredTransport> OnClientTransportDetected;

        /// <summary>
        /// Fired when a config mismatch is detected (e.g., version mismatch).
        /// The parameter contains the client name and the mismatch message (null if no mismatch).
        /// </summary>
        public event Action<string, string> OnClientConfigMismatch;

        public VisualElement Root { get; private set; }
        public bool HasClientProjectDirOverride { get; private set; }

        public McpClientConfigSection(VisualElement root) : this(root, MCPServiceLocator.Client.GetAllClients()) { }

        internal McpClientConfigSection(VisualElement root, IEnumerable<IMcpClientConfigurator> clients)
        {
            Root = root;
            configurators = clients.ToList();
            CacheUIElements();
            InitializeUI();
            RegisterCallbacks();
        }

        private void CacheUIElements()
        {
            clientDropdown = Root.Q<DropdownField>("client-dropdown");
            configureAllButton = Root.Q<Button>("configure-all-button");
            clientStatusIndicator = Root.Q<VisualElement>("client-status-indicator");
            clientStatusLabel = Root.Q<Label>("client-status");
            configureButton = Root.Q<Button>("configure-button");
            unregisterClaudeButton = Root.Q<Button>("unregister-claude-button");
            installSkillsButton = Root.Q<Button>("install-skills-button");
            claudeCliPathRow = Root.Q<VisualElement>("claude-cli-path-row");
            claudeCliPath = Root.Q<TextField>("claude-cli-path");
            browseClaudeButton = Root.Q<Button>("browse-claude-button");
            clientProjectDirRow = Root.Q<VisualElement>("client-project-dir-row");
            clientProjectDirField = Root.Q<TextField>("client-project-dir");
            browseProjectDirButton = Root.Q<Button>("browse-project-dir-button");
            clearProjectDirButton = Root.Q<Button>("clear-project-dir-button");
            clientDetailsFoldout = Root.Q<Foldout>("client-details-foldout");
            manualConfigFoldout = Root.Q<Foldout>("manual-config-foldout");
            configPathField = Root.Q<TextField>("config-path");
            copyPathButton = Root.Q<Button>("copy-path-button");
            openFileButton = Root.Q<Button>("open-file-button");
            configJsonField = Root.Q<TextField>("config-json");
            copyJsonButton = Root.Q<Button>("copy-json-button");
            installationStepsLabel = Root.Q<Label>("installation-steps");
        }

        private void InitializeUI()
        {
            // Ensure manual config foldout starts collapsed
            if (manualConfigFoldout != null)
            {
                manualConfigFoldout.value = false;
            }

            // Default the per-client setup foldout to expanded. The Configure / Unregister
            // button for the currently-selected client lives inside it, and the 9.7.0
            // default-collapsed behavior made users believe the Unregister action had been
            // removed (community report: "the Unregister button was removed in 9.7.0,
            // something is stuck on stdio and I can't switch to local"). The state still
            // persists per-user, so anyone who explicitly collapses it keeps that preference.
            if (clientDetailsFoldout != null)
            {
                clientDetailsFoldout.value = EditorPrefs.GetBool(EditorPrefKeys.ClientDetailsFoldoutOpen, true);
                clientDetailsFoldout.RegisterValueChangedCallback(evt =>
                {
                    EditorPrefs.SetBool(EditorPrefKeys.ClientDetailsFoldoutOpen, evt.newValue);
                });
            }

            var clientNames = configurators.Select(c => c.DisplayName).ToList();
            clientDropdown.choices = clientNames;
            if (clientNames.Count > 0)
            {
                // Restore last selected client from EditorPrefs
                string lastClientId = EditorPrefs.GetString(EditorPrefKeys.LastSelectedClientId, string.Empty);
                int restoredIndex = FindConfiguratorIndex(lastClientId);
                if (restoredIndex < 0)
                    restoredIndex = 0;

                clientDropdown.index = restoredIndex;
                selectedClientIndex = restoredIndex;
            }

            claudeCliPathRow.style.display = DisplayStyle.None;
            clientProjectDirRow.style.display = DisplayStyle.None;

            // Initialize the configuration display for the first selected client
            UpdateClientStatus();
            UpdateClaudeCliPathVisibility();
            UpdateClientProjectDirVisibility();
            UpdateInstallSkillsVisibility();
        }

        private void RegisterCallbacks()
        {
            clientDropdown.RegisterValueChangedCallback(evt =>
            {
                int selectedIndex = GetIndexForDropdownValue(evt.newValue);
                if (selectedIndex < 0)
                {
                    selectedIndex = clientDropdown.index;
                }
                if (selectedIndex < 0 || selectedIndex >= configurators.Count)
                {
                    return;
                }

                selectedClientIndex = selectedIndex;
                // Persist the selected client so it's restored on next window open
                if (selectedClientIndex >= 0 && selectedClientIndex < configurators.Count)
                {
                    EditorPrefs.SetString(EditorPrefKeys.LastSelectedClientId, configurators[selectedClientIndex].Id);
                }
                UpdateClientStatus();
                UpdateClaudeCliPathVisibility();
                UpdateClientProjectDirVisibility();
                UpdateInstallSkillsVisibility();
            });

            configureAllButton.clicked += OnConfigureAllClientsClicked;
            configureButton.clicked += OnConfigureClicked;
            unregisterClaudeButton.clicked += () =>
            {
                if (selectedClientIndex >= 0 && selectedClientIndex < configurators.Count
                    && configurators[selectedClientIndex] is ClaudeCliMcpConfigurator { HasHttpRegistration: true } claude)
                    ConfigureClaudeCliAsync(claude, unregister: true);
            };
            installSkillsButton.clicked += OnInstallSkillsClicked;
            browseClaudeButton.clicked += OnBrowseClaudeClicked;
            browseProjectDirButton.clicked += OnBrowseProjectDirClicked;
            clearProjectDirButton.clicked += OnClearProjectDirClicked;
            copyPathButton.clicked += OnCopyPathClicked;
            openFileButton.clicked += OnOpenFileClicked;
            copyJsonButton.clicked += OnCopyJsonClicked;
        }

        public void UpdateClientStatus() => UpdateSelectedClient(attemptAutoRewrite: true);

        public void UpdateManualConfiguration() => UpdateSelectedClient(attemptAutoRewrite: false);

        private void UpdateSelectedClient(bool attemptAutoRewrite)
        {
            if (selectedClientIndex < 0 || selectedClientIndex >= configurators.Count)
                return;

            RefreshClientStatus(configurators[selectedClientIndex], attemptAutoRewrite: attemptAutoRewrite);
        }

        private string GetStatusDisplayString(McpStatus status)
        {
            return status switch
            {
                McpStatus.NotConfigured => "Not Configured",
                McpStatus.Configured => "Configured",
                McpStatus.Running => "Running",
                McpStatus.Connected => "Connected",
                McpStatus.IncorrectPath => "Incorrect Path",
                McpStatus.CommunicationError => "Communication Error",
                McpStatus.NoResponse => "No Response",
                McpStatus.UnsupportedOS => "Unsupported OS",
                McpStatus.MissingConfig => "Missing MCPForUnity Config",
                McpStatus.Error => "Error",
                McpStatus.VersionMismatch => "Version Mismatch",
                _ => "Unknown",
            };
        }

        private void UpdateClaudeCliPathVisibility()
        {
            bool isClaude = selectedClientIndex >= 0 && selectedClientIndex < configurators.Count
                && configurators[selectedClientIndex] is ClaudeCliMcpConfigurator;
            claudeCliPathRow.style.display = isClaude ? DisplayStyle.Flex : DisplayStyle.None;
            if (isClaude)
                claudeCliPath.SetValueWithoutNotify(displayedContext == null ? "Checking..."
                    : displayedContext.Paths.ClaudePath ?? "Not found - click Browse to select");
        }

        private void UpdateClientProjectDirVisibility()
        {
            bool isClaude = selectedClientIndex >= 0 && selectedClientIndex < configurators.Count
                && configurators[selectedClientIndex] is ClaudeCliMcpConfigurator;
            clientProjectDirRow.style.display = isClaude ? DisplayStyle.Flex : DisplayStyle.None;
            if (isClaude)
                clientProjectDirField.SetValueWithoutNotify(displayedContext == null ? "Checking..."
                    : displayedContext.ProjectDir + (displayedContext.HasProjectDirOverride ? "  (override)" : ""));
        }

        internal ClientConfigurationSummary ConfigureConfirmedClients(Func<string, bool> confirm)
        {
            var service = MCPServiceLocator.Client;
            var detected = configurators.Where(client => client.IsInstalled).ToList();
            if (detected.Count == 0)
            {
                EditorUtility.DisplayDialog("Configure Clients", "No installed clients detected.", "OK");
                return null;
            }

            if (!confirm(string.Join(", ", detected.Select(client => client.DisplayName))))
                return null;

            clientRefresh?.Invalidate();
            // Keep the built-in operation scoped to the list the user confirmed.
            return service.GetType() == typeof(ClientConfigurationService)
                ? ClientConfigurationService.ConfigureDetectedClients(detected, legacyMigration: false)
                : service.ConfigureAllDetectedClients();
        }

        private void OnConfigureAllClientsClicked()
        {
            try
            {
                var summary = ConfigureConfirmedClients(names => EditorUtility.DisplayDialog(
                    "Configure Detected Clients",
                    $"Update MCP settings for these clients?\n\n{names}\n\nThis can replace custom launch commands.",
                    "Configure All", "Cancel"));
                if (summary == null) return;

                string message = summary.GetSummaryMessage() + "\n\n";
                foreach (var msg in summary.Messages)
                {
                    message += msg + "\n";
                }

                EditorUtility.DisplayDialog("Configure Detected Clients", message, "OK");

                // Pending display results were invalidated before bulk configuration.
                // Recheck the selected client's files using the new configuration.

                UpdateClientStatus();
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog("Configuration Failed", ex.Message, "OK");
            }
        }

        private void OnConfigureClicked()
        {
            clientRefresh?.Invalidate();
            if (selectedClientIndex < 0 || selectedClientIndex >= configurators.Count)
                return;

            var client = configurators[selectedClientIndex];

            // Handle CLI configurators asynchronously
            if (client is ClaudeCliMcpConfigurator)
            {
                ConfigureClaudeCliAsync(client, unregister: client.Status == McpStatus.Configured);
                return;
            }

            try
            {
                ApplyManualConfiguration(client);
                RefreshClientStatus(client, forceImmediate: true);
            }
            catch (Exception ex)
            {
                clientStatusLabel.text = "Error";
                clientStatusLabel.style.color = Color.red;
                McpLog.Error($"Configuration failed: {ex.Message}");
                EditorUtility.DisplayDialog("Configuration Failed", ex.Message, "OK");
            }
        }

        internal static void ApplyManualConfiguration(IMcpClientConfigurator client)
        {
            // Codex has a Configure button but no Unregister action. Keep a custom
            // launch intact unless the user explicitly switches transports.
            if (client.Status == McpStatus.Configured && client is not CodexMcpConfigurator)
                client.Unregister();
            else if (client.Status != McpStatus.Configured ||
                     client.ConfiguredTransport != HttpEndpointUtility.GetCurrentServerTransport())
                MCPServiceLocator.Client.ConfigureClient(client);
        }

        private void ConfigureClaudeCliAsync(IMcpClientConfigurator client, bool unregister)
        {
            if (statusRefreshInFlight.Contains(client))
                return;

            clientRefresh?.Invalidate();
            statusRefreshInFlight.Add(client);
            ApplyStatusToUi(client, showChecking: true, customMessage: unregister ? "Unregistering..." : "Configuring...");

            // Capture ALL main-thread-only values before async task
            string projectDir = ClaudeCliMcpConfigurator.GetClientProjectDir();
            bool useHttpTransport = EditorConfigurationCache.Instance.UseHttpTransport;
            string claudePath = MCPServiceLocator.Paths.GetClaudeCliPath();
            string httpUrl = HttpEndpointUtility.GetMcpRpcUrl();
            var (uvxPath, _, packageName) = AssetPathUtility.GetUvxCommandParts();
            string fromArgs = AssetPathUtility.GetBetaServerFromArgs(quoteFromPath: true);
            string uvxDevFlags = AssetPathUtility.GetUvxDevFlags();
            var serverTransport = HttpEndpointUtility.GetCurrentServerTransport();
            bool allowInsecureRemoteHttp = HttpEndpointUtility.AllowInsecureRemoteHttp();
            string apiKey = EditorPrefs.GetString(EditorPrefKeys.ApiKey, string.Empty);

            // Compute pathPrepend on main thread
            string pathPrepend = null;
            if (Application.platform == RuntimePlatform.OSXEditor)
                pathPrepend = "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin";
            else if (Application.platform == RuntimePlatform.LinuxEditor)
                pathPrepend = "/usr/local/bin:/usr/bin:/bin";
            try
            {
                string claudeDir = Path.GetDirectoryName(claudePath);
                if (!string.IsNullOrEmpty(claudeDir))
                    pathPrepend = string.IsNullOrEmpty(pathPrepend) ? claudeDir : $"{claudeDir}:{pathPrepend}";
            }
            catch { }

            // Do not let Configure All race a queued write with different settings.
            configureAllButton.SetEnabled(false);
            Task.Run(() =>
            {
                try
                {
                    if (client is ClaudeCliMcpConfigurator cliConfigurator)
                    {
                        cliConfigurator.ConfigureWithCapturedValues(
                            projectDir, claudePath, pathPrepend,
                            useHttpTransport, httpUrl,
                            uvxPath, fromArgs, packageName, uvxDevFlags,
                            apiKey, serverTransport, allowInsecureRemoteHttp, unregister);
                    }
                    return (success: true, error: (string)null);
                }
                catch (Exception ex)
                {
                    return (success: false, error: ex.Message);
                }
            }).ContinueWith(t =>
            {
                string errorMessage = null;
                if (t.IsFaulted && t.Exception != null)
                {
                    errorMessage = t.Exception.GetBaseException()?.Message ?? "Configuration failed";
                }
                else if (!t.Result.success)
                {
                    errorMessage = t.Result.error;
                }

                EditorApplication.delayCall += () =>
                {
                    configureAllButton.SetEnabled(true);
                    statusRefreshInFlight.Remove(client);

                    if (errorMessage != null)
                    {
                        if (client is McpClientConfiguratorBase baseConfigurator)
                        {
                            baseConfigurator.Client.SetStatus(McpStatus.Error, errorMessage);
                        }
                        McpLog.Error($"Configuration failed: {errorMessage}");
                        RefreshClientStatus(client, forceImmediate: true);
                    }
                    else
                    {
                        // Show the explicit operation's result before the read-only file refresh.
                        ApplyStatusToUi(client);
                    }
                    UpdateManualConfiguration();
                };
            });
        }

        private void UpdateInstallSkillsVisibility()
        {
            if (installSkillsButton == null)
                return;

            bool visible = selectedClientIndex >= 0
                           && selectedClientIndex < configurators.Count
                           && configurators[selectedClientIndex].SupportsSkills;

            installSkillsButton.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void OnInstallSkillsClicked()
        {
            if (isSkillSyncInProgress)
                return;

            if (selectedClientIndex < 0 || selectedClientIndex >= configurators.Count)
                return;

            var client = configurators[selectedClientIndex];
            if (!client.SupportsSkills)
                return;

            string installPath = client.GetSkillInstallPath();
            if (string.IsNullOrEmpty(installPath))
                return;

            string branch = AssetPathUtility.IsPreReleaseVersion() ? "beta" : "main";

            isSkillSyncInProgress = true;
            installSkillsButton.SetEnabled(false);
            installSkillsButton.text = "Syncing...";

            SkillSyncService.SyncAsync(installPath, branch, null, result =>
                {
                    isSkillSyncInProgress = false;
                    installSkillsButton.SetEnabled(true);
                    installSkillsButton.text = "Install Skills";

                    if (result.Success)
                    {
                        bool noChanges = result.Added == 0 && result.Updated == 0 && result.Deleted == 0;
                        string summary = noChanges
                            ? "Skills are already up to date."
                            : $"Added: {result.Added}, Updated: {result.Updated}, Deleted: {result.Deleted}";
                        McpLog.Info($"SkillSync complete: {summary} ({installPath})");
                        EditorUtility.DisplayDialog("Install Skills",
                            $"{summary}\n\nInstalled at: {installPath}", "OK");
                    }
                    else
                    {
                        McpLog.Error($"SkillSync failed: {result.Error}");
                        EditorUtility.DisplayDialog("Install Skills Failed", result.Error, "OK");
                    }
                });
        }

        private void OnBrowseClaudeClicked()
        {
            string suggested = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? "/opt/homebrew/bin"
                : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string picked = EditorUtility.OpenFilePanel("Select Claude CLI", suggested, "");
            if (!string.IsNullOrEmpty(picked))
            {
                try
                {
                    MCPServiceLocator.Paths.SetClaudeCliPathOverride(picked);
                    UpdateClaudeCliPathVisibility();
                    UpdateClientStatus();
                    McpLog.Info($"Claude CLI path override set to: {picked}");
                }
                catch (Exception ex)
                {
                    EditorUtility.DisplayDialog("Invalid Path", ex.Message, "OK");
                }
            }
        }

        private void OnBrowseProjectDirClicked()
        {
            string currentDir = ClaudeCliMcpConfigurator.GetClientProjectDir();
            string picked = EditorUtility.OpenFolderPanel("Select Client Project Directory", currentDir, "");
            if (!string.IsNullOrEmpty(picked))
            {
                if (!Directory.Exists(picked))
                {
                    EditorUtility.DisplayDialog("Invalid Path", "The selected directory does not exist.", "OK");
                    return;
                }
                EditorPrefs.SetString(EditorPrefKeys.ClientProjectDirOverride, picked);
                UpdateClientProjectDirVisibility();
                UpdateClientStatus();
                McpLog.Info($"Client project directory override set to: {picked}");
            }
        }

        private void OnClearProjectDirClicked()
        {
            EditorPrefs.DeleteKey(EditorPrefKeys.ClientProjectDirOverride);
            UpdateClientProjectDirVisibility();
            UpdateClientStatus();
            McpLog.Info("Client project directory override cleared, using Unity project directory.");
        }

        private void OnCopyPathClicked()
        {
            EditorGUIUtility.systemCopyBuffer = configPathField.value;
            McpLog.Info("Config path copied to clipboard");
        }

        private void OnOpenFileClicked()
        {
            string path = configPathField.value;
            try
            {
                if (!File.Exists(path))
                {
                    EditorUtility.DisplayDialog("Open File", "The configuration file path does not exist.", "OK");
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                McpLog.Error($"Failed to open file: {ex.Message}");
            }
        }

        private void OnCopyJsonClicked()
        {
            EditorGUIUtility.systemCopyBuffer = configJsonField.value;
            McpLog.Info("Configuration copied to clipboard");
        }

        public void RefreshSelectedClient(bool forceImmediate = false)
        {
            if (selectedClientIndex < 0 || selectedClientIndex >= configurators.Count)
                return;

            // A check started before focus returned may have read a registration that was replaced externally.
            var client = configurators[selectedClientIndex];
            RefreshClientStatus(client, forceImmediate || client is not ClaudeCliMcpConfigurator);
        }

        private void RefreshClientStatus(IMcpClientConfigurator client, bool forceImmediate = false,
            bool attemptAutoRewrite = true)
        {
            // An explicitly requested configuration operation owns the client until it completes.
            if (statusRefreshInFlight.Contains(client))
            {
                if (ReferenceEquals(displayedClient, client) && displayedContext?.IsCurrent == true) return;
                ClearClientDetails(string.Empty);
                ApplyStatusToUi(client, showChecking: true);
                return;
            }
            // A replacement service owns file checks. Claude CLI has always used its own read-only worker.
            var service = MCPServiceLocator.Client;
            if (client is not McpClientConfiguratorBase { RefreshesOnWorker: true } baseClient ||
                (client is not ClaudeCliMcpConfigurator && service.GetType() != typeof(ClientConfigurationService)))
            {
                // A previous worker no longer owns the display or permission to retry a repair.
                clientRefresh?.Invalidate(retryIfOutdated: false);
                service.CheckClientStatus(client, attemptAutoRewrite);
                HasClientProjectDirOverride = ClaudeCliMcpConfigurator.HasClientProjectDirOverride;
                ShowClientDetails(client, client.GetConfigPath(), client.GetManualSnippet(), client.GetInstallationSteps());
                ApplyStatusToUi(client);
                return;
            }

            var context = WindowRefreshContext.Capture();
            var work = baseClient.CaptureRefresh(context);
            string key = context.Key + "\n" + client.Id;
            clientRefresh ??= new EditorAsyncRefresh<McpClientConfiguratorBase.ClientRefreshResult>(Root, 45);
            // Ordinary UI updates can share an in-flight read, but should not reuse a cached file.
            if (client is not ClaudeCliMcpConfigurator && clientRefresh.HasResult(key))
                clientRefresh.Invalidate();
            // The path and text on screen may belong to another client or to earlier settings.
            if (!ReferenceEquals(displayedClient, client) || displayedContext?.Key != context.Key)
                ClearClientDetails(string.Empty);
            ApplyStatusToUi(client, showChecking: true);
            copyJsonButton?.SetEnabled(false);
            clientRefresh.Request(key, work, (result, fresh) =>
            {
                baseClient.ApplyRefresh(result, fresh, attemptAutoRewrite);
                displayedContext = result.Context;
                HasClientProjectDirOverride = result.Context.HasProjectDirOverride;
                ShowClientDetails(client, result.ConfigPath, result.Snippet, result.Steps);
                UpdateClaudeCliPathVisibility();
                UpdateClientProjectDirVisibility();
                ApplyStatusToUi(client);
            }, () => selectedClientIndex >= 0 && selectedClientIndex < configurators.Count
                && ReferenceEquals(configurators[selectedClientIndex], client)
                && ReferenceEquals(service, MCPServiceLocator.Client)
                && !statusRefreshInFlight.Contains(client) && context.IsCurrent,
                forceImmediate, onFailure: ex =>
                {
                    baseClient.Client.SetStatus(McpStatus.Error, $"Status check failed: {ex.Message}");
                    baseClient.Client.configuredTransport = ConfiguredTransport.Unknown;
                    ClearClientDetails("Configuration details are unavailable because the status check failed.");
                    HasClientProjectDirOverride = false;
                    claudeCliPath.SetValueWithoutNotify("Unavailable");
                    clientProjectDirField.SetValueWithoutNotify("Unavailable");
                    ApplyStatusToUi(client);
                }, onOutdated: () => UpdateSelectedClient(attemptAutoRewrite));
        }

        private void ShowClientDetails(IMcpClientConfigurator client, string configPath, string snippet, IList<string> steps)
        {
            displayedClient = client;
            configPathField.SetValueWithoutNotify(configPath);
            configJsonField.SetValueWithoutNotify(snippet);
            installationStepsLabel.text = steps != null && steps.Count > 0
                ? string.Join("\n", steps.Select((step, i) => $"{i + 1}. {step}"))
                : "Configuration steps not available for this client.";
            SetDetailButtonsEnabled(true);
        }

        private void ClearClientDetails(string message)
        {
            displayedClient = null;
            displayedContext = null;
            OnClientTransportDetected?.Invoke(string.Empty, ConfiguredTransport.Unknown);
            OnClientConfigMismatch?.Invoke(string.Empty, null);
            configPathField.SetValueWithoutNotify(string.Empty);
            configJsonField.SetValueWithoutNotify(string.Empty);
            installationStepsLabel.text = message;
            SetDetailButtonsEnabled(false);
            UpdateClaudeCliPathVisibility();
            UpdateClientProjectDirVisibility();
        }

        private void SetDetailButtonsEnabled(bool enabled)
        {
            copyPathButton?.SetEnabled(enabled);
            openFileButton?.SetEnabled(enabled);
            copyJsonButton?.SetEnabled(enabled);
        }

        private void ApplyStatusToUi(IMcpClientConfigurator client, bool showChecking = false, string customMessage = null)
        {
            if (selectedClientIndex < 0 || selectedClientIndex >= configurators.Count)
                return;

            if (!ReferenceEquals(configurators[selectedClientIndex], client))
                return;

            clientStatusIndicator.RemoveFromClassList("configured");
            clientStatusIndicator.RemoveFromClassList("not-configured");
            clientStatusIndicator.RemoveFromClassList("warning");

            // A stale or blocked HTTP entry can still be removed without writing a new endpoint.
            unregisterClaudeButton.style.display = !showChecking
                && client is ClaudeCliMcpConfigurator { HasHttpRegistration: true }
                && client.Status is McpStatus.IncorrectPath or McpStatus.Error
                ? DisplayStyle.Flex : DisplayStyle.None;

            if (showChecking)
            {
                clientStatusLabel.text = customMessage ?? "Checking...";
                clientStatusLabel.style.color = StyleKeyword.Null;
                clientStatusIndicator.AddToClassList("warning");
                configureButton.text = client.GetConfigureActionLabel();
                configureButton.tooltip = string.Empty;
                // The previous action may target a different project or transport.
                configureButton.SetEnabled(false);
                return;
            }

            // Check for transport mismatch (3-way: Stdio, Http, HttpRemote).
            // Skip when a project dir override is active — the registered transport
            // in the overridden project may legitimately differ from the local server.
            bool hasTransportMismatch = false;
            if (client.ConfiguredTransport != ConfiguredTransport.Unknown
                && !HasClientProjectDirOverride)
            {
                ConfiguredTransport serverTransport = HttpEndpointUtility.GetCurrentServerTransport();
                hasTransportMismatch = client.ConfiguredTransport != serverTransport;
            }

            // If configured but with transport mismatch, show warning state
            if (hasTransportMismatch && (client.Status == McpStatus.Configured || client.Status == McpStatus.Running || client.Status == McpStatus.Connected))
            {
                clientStatusLabel.text = "Transport Mismatch";
                clientStatusIndicator.AddToClassList("warning");
            }
            else
            {
                clientStatusLabel.text = GetStatusDisplayString(client.Status);

                switch (client.Status)
                {
                    case McpStatus.Configured:
                    case McpStatus.Running:
                    case McpStatus.Connected:
                        clientStatusIndicator.AddToClassList("configured");
                        break;
                    case McpStatus.IncorrectPath:
                    case McpStatus.CommunicationError:
                    case McpStatus.NoResponse:
                    case McpStatus.Error:
                    case McpStatus.VersionMismatch:
                        clientStatusIndicator.AddToClassList("warning");
                        break;
                    default:
                        clientStatusIndicator.AddToClassList("not-configured");
                        break;
                }
            }

            clientStatusLabel.style.color = StyleKeyword.Null;
            configureButton.text = client.GetConfigureActionLabel();
            configureButton.tooltip = $"{configureButton.text} {client.DisplayName}";
            // A failed lookup clears the details. A reported mismatch still permits repair.
            configureButton.SetEnabled(ReferenceEquals(displayedClient, client));

            // Notify listeners about the client's configured transport
            OnClientTransportDetected?.Invoke(client.DisplayName, client.ConfiguredTransport);

            // Show actionable transport conflicts without automatically replacing the entry.
            if ((client.Status == McpStatus.VersionMismatch
                || (client is CodexMcpConfigurator or JsonFileMcpConfigurator or ClaudeCliMcpConfigurator && client.Status == McpStatus.Error))
                && client is McpClientConfiguratorBase baseConfigurator)
            {
                string mismatchReason = baseConfigurator.Client.configStatus;
                OnClientConfigMismatch?.Invoke(client.DisplayName, mismatchReason);
            }
            else
            {
                // Clear any previous mismatch warning
                OnClientConfigMismatch?.Invoke(client.DisplayName, null);
            }
        }

        private int FindConfiguratorIndex(string persistedClientValue)
        {
            if (string.IsNullOrWhiteSpace(persistedClientValue))
                return -1;

            // Primary match: stored stable ID.
            for (int i = 0; i < configurators.Count; i++)
            {
                if (string.Equals(configurators[i].Id, persistedClientValue, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            // Compatibility match for older persisted values (e.g., display names with spaces).
            string normalized = NormalizeClientToken(persistedClientValue);
            if (string.IsNullOrEmpty(normalized))
                return -1;

            for (int i = 0; i < configurators.Count; i++)
            {
                if (NormalizeClientToken(configurators[i].Id) == normalized ||
                    NormalizeClientToken(configurators[i].DisplayName) == normalized)
                {
                    return i;
                }
            }

            return -1;
        }

        private int GetIndexForDropdownValue(string dropdownValue)
        {
            if (string.IsNullOrWhiteSpace(dropdownValue))
                return -1;

            int directIndex = clientDropdown.choices?.IndexOf(dropdownValue) ?? -1;
            if (directIndex >= 0 && directIndex < configurators.Count)
                return directIndex;

            string normalized = NormalizeClientToken(dropdownValue);
            if (string.IsNullOrEmpty(normalized))
                return -1;

            for (int i = 0; i < configurators.Count; i++)
            {
                if (NormalizeClientToken(configurators[i].DisplayName) == normalized)
                    return i;
            }

            return -1;
        }

        private static string NormalizeClientToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            return new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }
    }
}
