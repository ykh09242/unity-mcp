using System;
using System.Threading.Tasks;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Services.Transport.Transports;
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
            Stdio,
        }

        // UI Elements
        private Button diagnosticsButton;
        private EnumField transportDropdown;
        private VisualElement transportMismatchWarning;
        private Label transportMismatchText;
        private Button switchStdioBridgeButton;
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
        private TransportProtocol displayedHttpUrlProtocol;
        private string displayedHttpUrl;
        private bool changingTransport;
        private Button startHttpServerButton;
        private Label localServerState;
        private VisualElement localServerIndicator;
        private Label localServerStatus;
        private Button showLaunchLog;
        private Action<string> showLaunchLogDialog = text => EditorUtility.DisplayDialog("Local HTTP Server Launch Log", text, "OK");
        private Action<string> revealLaunchLog = EditorUtility.RevealInFinder;
        private Toggle keepLocalServerAliveToggle;
        private VisualElement unitySocketPortRow;
        private TextField unityPortField;
        private VisualElement statusIndicator;
        private Label connectionStatusLabel;
        private Button connectionToggleButton;
        private Label connectionBlocker;
        private Button connectionFixButton;
        private VisualElement blockedField;

        // API Key UI Elements (for remote-hosted mode)
        private VisualElement apiKeyRow;
        private TextField apiKeyField;
        private Button getApiKeyButton;
        private Button clearApiKeyButton;
        private Button bindLegacyApiKeyButton;
        private string displayedApiKeyOrigin;
        private RemoteApiKeyStorage displayedStore;
        private int displayedKeyRevision;
        private bool hasRemoteKey;
        private bool hasLegacyKey;
        private bool keyReadFailed;
        private string checkedRemoteOrigin;
        private bool checkedRemoteAllowed;
        private bool remoteKeyStorageErrorShown;
        private string cachedLoginUrl;
        private string cachedLoginBaseUrl;
        private Func<string, Task<string>> loginUrlFetcher = FetchLoginUrlAsync;
        private Action<string> loginUrlOpener = Application.OpenURL;
        private Action<string, string, string> loginDialog = (title, message, button) => EditorUtility.DisplayDialog(title, message, button);

        private bool connectionToggleInProgress;
        private bool unityPortDirty;

        // Explicit actions in a recreated window also supersede detached launch continuations.
        private static int autoStartGeneration;
        private bool httpServerToggleInProgress;
        private Task verificationTask;
        private HealthSession verificationSession;
        private HealthSession checkedSession;
        private double checkedAt;
        private string checkedStatus;
        private string lastHealthStatus;
        private int consecutiveVerifyFailures;
        private double lastLocalServerRunningPollTime;
        private string localProbeUrl;
        private Task<LocalHttpServerState> localProbe;
        private Task<OtherLocalLaunch> otherLaunchProbe;
        private OtherLocalLaunch otherLaunch;
        private LocalHttpServerState lastLocalServerState;
        private PendingLaunchState pendingLaunch;
        private bool localProbeHasResult;
        private int consecutiveServerDownPolls;
        private Func<bool> editorBusyOverride = null;
        private bool EditorBusy => editorBusyOverride?.Invoke() ?? (EditorApplication.isCompiling || EditorApplication.isUpdating);
        private (IBridgeControlService bridge, TransportManager manager, TransportState state, IServerManagementService server, bool running) probeOwner;
        private bool awaitingFreshProbe;

        private static (IBridgeControlService, TransportManager, TransportState, IServerManagementService, bool) CurrentProbeOwner()
        {
            var manager = MCPServiceLocator.TransportManager;
            var bridge = MCPServiceLocator.Bridge;
            return (bridge, manager, manager.GetState(TransportMode.Http), MCPServiceLocator.Server, bridge.IsRunning);
        }

        private bool ProbeOwnerCurrent() =>
            probeOwner.Equals(CurrentProbeOwner()) && string.Equals(localProbeUrl, HttpEndpointUtility.GetLocalBaseUrl(), StringComparison.Ordinal);

        // Reference to Advanced section for health status updates
        private Action<bool, string> onHealthStatusUpdate;

        // Events
        public event Action OnManualConfigUpdateRequested;
        public event Action OnTransportChanged;
        public event Action OnDiagnosticsRequested;
        public event Action<string, bool> OnSessionStatusChanged;

        public VisualElement Root { get; private set; }
        public string SessionStatus { get; private set; }
        public bool SessionActive { get; private set; }

        public void SetHealthStatusUpdateCallback(Action<bool, string> callback)
        {
            onHealthStatusUpdate = callback;
        }

        public McpConnectionSection(VisualElement root)
        {
            Root = root;
            CacheUIElements();
            InitializeUI();
            RegisterCallbacks();
        }

        private void CacheUIElements()
        {
            diagnosticsButton = Root.Q<Button>("connection-diagnostics");
            connectionBlocker = Root.Q<Label>("connection-blocker");
            connectionFixButton = Root.Q<Button>("connection-fix");
            if (connectionFixButton != null)
                connectionFixButton.clicked += FocusConnectionBlocker;
            transportDropdown = Root.Q<EnumField>("transport-dropdown");
            transportMismatchWarning = Root.Q<VisualElement>("transport-mismatch-warning");
            transportMismatchText = Root.Q<Label>("transport-mismatch-text");
            switchStdioBridgeButton = Root.Q<Button>("switch-stdio-bridge");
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
            localServerState = Root.Q<Label>("local-server-state");
            localServerIndicator = Root.Q("local-server-indicator");
            localServerStatus = Root.Q<Label>("local-server-status");
            showLaunchLog = Root.Q<Button>("show-launch-log");
            if (showLaunchLog != null)
                showLaunchLog.clicked += OnShowLaunchLogClicked;
            keepLocalServerAliveToggle = Root.Q<Toggle>("keep-local-server-alive");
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
            if (apiKeyRow != null)
            {
                bindLegacyApiKeyButton = new Button(BindLegacyApiKey) { name = "bind-legacy-api-key-button" };
                apiKeyRow.Add(bindLegacyApiKeyButton);
            }
        }

        private void InitializeUI()
        {
            if (keepLocalServerAliveToggle != null)
            {
                keepLocalServerAliveToggle.SetValueWithoutNotify(McpEditorShutdownCleanup.KeepLocalServerAlive);
                keepLocalServerAliveToggle.RegisterValueChangedCallback(evt => McpEditorShutdownCleanup.KeepLocalServerAlive = evt.newValue);
            }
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
                string scope = EditorPrefs.GetString(EditorPrefKeys.HttpTransportScope, string.Empty);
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

                transportDropdown.value = GetConfiguredProtocol();
            }

            // Set tooltips
            if (httpUrlField != null)
                httpUrlField.tooltip = "HTTP endpoint URL for the MCP server. Use localhost for local servers.";
            if (unityPortField != null)
                unityPortField.tooltip = "Port for Unity's internal MCP bridge socket. Used for stdio transport.";
            if (connectionToggleButton != null)
                connectionToggleButton.tooltip = "Start or end the MCP session between Unity and the server.";

            SyncUrlFieldToScope();

            // Initialize API key field
            if (apiKeyField != null)
            {
                apiKeyField.tooltip = "API key saved only for this server's scheme, host and port";
                apiKeyField.isPasswordField = true;
                apiKeyField.maskChar = '*';
            }

            int unityPort = EditorPrefs.GetInt(EditorPrefKeys.UnitySocketPort, 0);
            if (unityPort == 0)
            {
                unityPort = MCPServiceLocator.Bridge.CurrentPort;
            }
            unityPortField.SetValueWithoutNotify(unityPort.ToString());

            UpdateHttpFieldVisibility();
            RefreshHttpUi();
            UpdateConnectionStatus();
        }

        private void RegisterCallbacks()
        {
            if (switchStdioBridgeButton != null)
                switchStdioBridgeButton.clicked += SwitchToStdioAndConnect;
            if (diagnosticsButton != null)
                diagnosticsButton.clicked += () => OnDiagnosticsRequested?.Invoke();

            transportDropdown.RegisterValueChangedCallback(evt =>
            {
                var selected = (TransportProtocol)evt.newValue;
                bool useHttp = selected != TransportProtocol.Stdio;
                changingTransport = true;
                try
                {
                    EditorConfigurationCache.Instance.SetUseHttpTransport(useHttp);
                    if (useHttp)
                        EditorConfigurationCache.Instance.SetHttpTransportScope(selected == TransportProtocol.HTTPRemote ? "remote" : "local");
                }
                finally
                {
                    changingTransport = false;
                }

                // Clear any stale resume flags when user manually changes transport
                try
                {
                    StdioBridgeReloadHandler.CancelPendingResume();
                }
                catch { }
                HttpBridgeReloadHandler.CancelPendingResume();
                HttpAutoStartHandler.CancelPendingReconnect();

                SynchronizeConnectionSettings();
                McpLog.Info($"Transport changed to: {evt.newValue}");

                // Shared configuration notifications retire the previous connection,
                // including Local/Remote scope changes and callers outside this window.
            });

            Root?.RegisterCallback<AttachToPanelEvent>(evt =>
            {
                if (evt.target != Root)
                    return;
                EditorConfigurationCache.Instance.OnConfigurationChanged += OnConnectionPreferenceChanged;
                SynchronizeConnectionSettings();
            });
            Root?.RegisterCallback<DetachFromPanelEvent>(evt =>
            {
                if (evt.target == Root)
                    EditorConfigurationCache.Instance.OnConfigurationChanged -= OnConnectionPreferenceChanged;
            });
            if (Root?.panel != null)
                EditorConfigurationCache.Instance.OnConfigurationChanged += OnConnectionPreferenceChanged;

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
                startHttpServerButton.clicked += OnHttpServerToggleClicked;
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

            unityPortField.RegisterValueChangedCallback(_ => unityPortDirty = true);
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
            if (httpUrlField == null || SynchronizeConnectionSettings() || displayedHttpUrlProtocol == TransportProtocol.Stdio)
                return;

            string draft = httpUrlField.value;
            if (string.Equals(draft, displayedHttpUrl, StringComparison.Ordinal))
                return;

            if (displayedHttpUrlProtocol == TransportProtocol.HTTPRemote)
                HttpEndpointUtility.SaveRemoteBaseUrl(draft);
            else
                HttpEndpointUtility.SaveLocalBaseUrl(draft);
            SynchronizeConnectionSettings();
            httpUrlField.SetValueWithoutNotify(displayedHttpUrl);
        }

        private static TransportProtocol GetConfiguredProtocol() =>
            !EditorConfigurationCache.Instance.UseHttpTransport ? TransportProtocol.Stdio
            : HttpEndpointUtility.IsRemoteScope() ? TransportProtocol.HTTPRemote
            : TransportProtocol.HTTPLocal;

        private void OnConnectionPreferenceChanged(string key)
        {
            if (
                !changingTransport
                && (
                    key == nameof(EditorConfigurationCache.UseHttpTransport)
                    || key == nameof(EditorConfigurationCache.HttpTransportScope)
                    || key == nameof(EditorConfigurationCache.HttpBaseUrl)
                    || key == nameof(EditorConfigurationCache.HttpRemoteBaseUrl)
                )
            )
                SynchronizeConnectionSettings();
        }

        private bool SynchronizeConnectionSettings()
        {
            var protocol = GetConfiguredProtocol();
            bool transportChanged = displayedHttpUrlProtocol != protocol;
            if (!transportChanged && string.Equals(displayedHttpUrl, HttpEndpointUtility.GetBaseUrl(), StringComparison.Ordinal))
            {
                transportDropdown.SetValueWithoutNotify(protocol);
                return false;
            }

            autoStartGeneration++;
            ResetLocalProbe();
            transportDropdown.SetValueWithoutNotify(protocol);
            SyncUrlFieldToScope();
            UpdateHttpFieldVisibility();
            RefreshHttpUi();
            UpdateConnectionStatus();
            OnManualConfigUpdateRequested?.Invoke();
            if (transportChanged)
                OnTransportChanged?.Invoke();
            return true;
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
            int consecutiveDownPolls
        )
        {
            return httpLocalSelected && sessionRunning && !toggleInProgress && !editorBusy && consecutiveDownPolls >= OrphanedSessionDownPollThreshold;
        }

        // Consecutive failed bridge verifications required before the health indicator is
        // shown as Unhealthy ("broken"). A stdio domain reload briefly rebinds the listener
        // — the port can even hop (e.g. 6402 -> 6403) — during which a single VerifyAsync()
        // ping transiently fails with "Bridge not running" even though the bridge recovers on
        // its own. Flashing broken on that lone miss is misleading, so debounce: require
        // repeated failures before surfacing it.
        internal const int UnhealthyVerificationThreshold = 2;

        internal static bool ShouldReportUnhealthy(int consecutiveVerifyFailures) => consecutiveVerifyFailures >= UnhealthyVerificationThreshold;

        public void UpdateConnectionStatus()
        {
            var bridgeService = MCPServiceLocator.Bridge;
            bool isRunning = bridgeService.IsRunning;
            bool showLocalServerControls = IsHttpLocalSelected();
            bool debugMode = EditorPrefs.GetBool(EditorPrefKeys.DebugLogs, false);
            // EditorConfigurationCache is the source of truth for transport selection after domain reload
            // (EditorPrefs is still used for debugMode and other UI-only state)
            bool stdioSelected = !EditorConfigurationCache.Instance.UseHttpTransport;
            bool httpConnectionIntent = !stdioSelected && MCPServiceLocator.TransportManager.HasConnectionIntent(TransportMode.Http);
            bool httpRemoteSelected = transportDropdown != null && (TransportProtocol)transportDropdown.value == TransportProtocol.HTTPRemote;
            if (httpRemoteSelected)
            {
                string baseUrl = HttpEndpointUtility.GetRemoteBaseUrl();
                if (
                    displayedStore != HttpEndpointUtility.RemoteKeys
                    || displayedKeyRevision != HttpEndpointUtility.RemoteKeys.Revision
                    || checkedRemoteOrigin != HttpEndpointUtility.GetRemoteOrigin(baseUrl)
                    || checkedRemoteAllowed != (HttpEndpointUtility.IsRemoteScope() && HttpEndpointUtility.IsRemoteUrlAllowed(baseUrl, out _))
                )
                    RefreshApiKeyUi();
            }

            UpdateStartHttpButtonState();

            // Detect orphaned session: if HTTP Local session thinks it's running but the server is gone,
            // automatically end the session to keep UI in sync with reality.
            bool editorBusy = EditorBusy;
            if (
                ShouldEndOrphanedSession(showLocalServerControls, isRunning, connectionToggleInProgress, editorBusy, consecutiveServerDownPolls)
                && ProbeOwnerCurrent()
            )
            {
                McpLog.Info("Server no longer running; ending orphaned session.");
                _ = EndOrphanedSessionAsync();
                isRunning = false; // Update local state for the rest of this method
            }

            // A local outage must leave the active session or its reconnect worker cancellable.
            bool showSessionToggle = !showLocalServerControls || lastLocalServerState.IsCompatible() || isRunning || httpConnectionIntent;
            connectionToggleButton.style.display = showSessionToggle ? DisplayStyle.Flex : DisplayStyle.None;

            string sessionStatus;
            bool canConnect = false;
            string blocker = null;
            VisualElement recoveryTarget = null;
            switchStdioBridgeButton?.SetEnabled(!connectionToggleInProgress);
            if (isRunning)
            {
                sessionStatus = "Session active";
                connectionStatusLabel.tooltip = string.Empty;
                // Show instance name (project folder name) for better identification in multi-instance scenarios.
                // Defensive: handle edge cases where path parsing might return null/empty.
                string projectDir = System.IO.Path.GetDirectoryName(Application.dataPath);
                string instanceName = !string.IsNullOrEmpty(projectDir) ? System.IO.Path.GetFileName(projectDir) : "Unity";
                if (string.IsNullOrEmpty(instanceName))
                    instanceName = "Unity";
                connectionStatusLabel.text = $"Session Active ({instanceName})";
                statusIndicator.RemoveFromClassList("disconnected");
                statusIndicator.AddToClassList("connected");
                connectionToggleButton.text = stdioSelected ? "End Session" : "Disconnect";
                connectionToggleButton.tooltip = "End the current session.";
                connectionToggleButton.SetEnabled(!connectionToggleInProgress);

                // Force the UI to reflect the actual port being used
                unityPortField.SetValueWithoutNotify(bridgeService.CurrentPort.ToString());
                unityPortDirty = false;
                unityPortField.SetEnabled(false);
            }
            else
            {
                // Check if we're resuming the stdio bridge after a domain reload.
                // During this brief window, show "Resuming..." instead of "No Session" to avoid UI flicker.
                bool isStdioResuming = stdioSelected && StdioBridgeReloadHandler.IsResumePending;
                bool isHttpResuming = !stdioSelected && HttpBridgeReloadHandler.IsResumePending;
                string resumeStatus = !stdioSelected ? HttpBridgeReloadHandler.ResumeStatus : string.Empty;
                connectionStatusLabel.tooltip = resumeStatus;

                if (httpConnectionIntent)
                {
                    sessionStatus = "Reconnecting…";
                    connectionStatusLabel.text = "Reconnecting…";
                    connectionStatusLabel.tooltip = string.Empty;
                    statusIndicator.RemoveFromClassList("connected");
                    statusIndicator.RemoveFromClassList("disconnected");
                    connectionToggleButton.text = "Stop Reconnecting";
                    connectionToggleButton.tooltip = "Stop retrying this HTTP connection.";
                    connectionToggleButton.SetEnabled(!connectionToggleInProgress);
                }
                else if (isStdioResuming || isHttpResuming)
                {
                    sessionStatus = "Resuming…";
                    connectionStatusLabel.text = isHttpResuming && !string.IsNullOrEmpty(resumeStatus) ? resumeStatus : "Resuming...";
                    // Keep the indicator in a neutral/transitional state
                    statusIndicator.RemoveFromClassList("connected");
                    statusIndicator.RemoveFromClassList("disconnected");
                    connectionToggleButton.text = isStdioResuming ? "Stop Reconnecting" : "Connect";
                    connectionToggleButton.tooltip = isStdioResuming ? "Stop resuming this session." : "Connect this Editor to the server.";
                    connectionToggleButton.SetEnabled(!connectionToggleInProgress);
                }
                else
                {
                    bool resumeFailed = resumeStatus.StartsWith("Resume failed", StringComparison.Ordinal);
                    sessionStatus = resumeFailed ? "Resume failed" : "No Session";
                    connectionStatusLabel.text = resumeFailed ? "Resume failed — reconnect" : sessionStatus;
                    statusIndicator.RemoveFromClassList("connected");
                    statusIndicator.AddToClassList("disconnected");
                    connectionToggleButton.text = stdioSelected ? "Start Session" : "Connect";

                    bool httpRemoteNeedsKey = httpRemoteSelected && !hasRemoteKey;
                    string remoteUrlError = null;
                    bool remoteUrlAllowed = !httpRemoteSelected || HttpEndpointUtility.IsCurrentRemoteUrlAllowed(out remoteUrlError);

                    bool httpLocalSelected = IsHttpLocalSelected();
                    string localUrlError = null;
                    bool localUrlAllowed = !httpLocalSelected || TryGetLocalHttpLaunchPolicy(out _, out localUrlError);

                    bool blockedByRemoteUrlPolicy = httpRemoteSelected && !remoteUrlAllowed;
                    bool blockedByLocalUrlPolicy = httpLocalSelected && !localUrlAllowed;
                    canConnect = !httpRemoteNeedsKey && !blockedByRemoteUrlPolicy && !blockedByLocalUrlPolicy;
                    connectionToggleButton.SetEnabled(canConnect && !connectionToggleInProgress);

                    // A blocked URL disables the credential field. Resolve that first.
                    if (blockedByRemoteUrlPolicy || blockedByLocalUrlPolicy)
                    {
                        blocker = blockedByRemoteUrlPolicy
                            ? remoteUrlError ?? "HTTP Remote URL is blocked by current security settings."
                            : localUrlError ?? "HTTP Local URL is blocked by current security settings.";
                        recoveryTarget = httpUrlField;
                    }
                    else if (httpRemoteNeedsKey)
                    {
                        blocker =
                            keyReadFailed ? "API key storage unavailable. Check the secure store and reopen connection settings to retry."
                            : hasLegacyKey ? "The saved legacy API key has no approved server. Bind it to the displayed server, or enter a new key."
                            : "An API key is required for this HTTP Remote server. Enter a key in the connection settings.";
                        recoveryTarget = keyReadFailed ? null : apiKeyField;
                    }
                    connectionToggleButton.tooltip = blocker ?? string.Empty;
                }

                unityPortField.SetEnabled(!isStdioResuming);

                if (!unityPortDirty)
                {
                    int savedPort = EditorPrefs.GetInt(EditorPrefKeys.UnitySocketPort, 0);
                    unityPortField.SetValueWithoutNotify((savedPort == 0 ? bridgeService.CurrentPort : savedPort).ToString());
                }
            }

            SetConnectionBlocker(blocker, recoveryTarget);
            connectionToggleButton.EnableInClassList("primary-button", showSessionToggle && canConnect && !connectionToggleInProgress);
            connectionToggleButton.EnableInClassList("server-running", isRunning && stdioSelected);
            if (SessionStatus != sessionStatus || SessionActive != isRunning)
            {
                SessionStatus = sessionStatus;
                SessionActive = isRunning;
                OnSessionStatusChanged?.Invoke(sessionStatus, isRunning);
            }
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

            if (MCPServiceLocator.Server.TryGetLocalHttpServerCommand(out var command, out var error))
            {
                httpServerCommandField.value = command;
                httpServerCommandField.tooltip = command;
                if (httpServerCommandHint != null)
                {
                    httpServerCommandHint.text = "Run in a terminal, then connect this Editor.";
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
            if (keepLocalServerAliveToggle != null)
                keepLocalServerAliveToggle.style.display = httpLocalSelected ? DisplayStyle.Flex : DisplayStyle.None;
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
            if (httpUrlField == null)
                return;
            displayedHttpUrlProtocol = GetConfiguredProtocol();
            displayedHttpUrl = HttpEndpointUtility.GetBaseUrl();
            httpUrlField.SetValueWithoutNotify(displayedHttpUrl);
            cachedLoginUrl = null;
            cachedLoginBaseUrl = null;
        }

        private void UpdateStartHttpButtonState()
        {
            if (startHttpServerButton == null)
                return;
            showLaunchLog?.AddToClassList("hidden");

            bool useHttp = transportDropdown != null && (TransportProtocol)transportDropdown.value != TransportProtocol.Stdio;
            if (!useHttp)
            {
                ResetLocalProbe();
                startHttpServerButton.SetEnabled(false);
                startHttpServerButton.tooltip = string.Empty;
                return;
            }

            bool httpLocalSelected = IsHttpLocalSelected();
            bool localUrlAllowedForLaunch = TryGetLocalHttpLaunchPolicy(out var localUrl, out string localUrlError);
            bool canStartLocalServer = httpLocalSelected && localUrlAllowedForLaunch;
            if (httpLocalSelected)
                PollLocalServer();
            else
                ResetLocalProbe();

            if (otherLaunch.Endpoint != null)
            {
                bool cancellable = otherLaunch.Pending is PendingLaunchState.Cancellable or PendingLaunchState.Cancelling;
                startHttpServerButton.style.display = DisplayStyle.Flex;
                startHttpServerButton.text =
                    otherLaunch.Ready ? "Stop Server"
                    : otherLaunch.Pending == PendingLaunchState.Cancelling ? "Retry Cancellation"
                    : cancellable ? "Cancel Launch"
                    : "Starting…";
                startHttpServerButton.SetEnabled(!httpServerToggleInProgress && (otherLaunch.Ready || cancellable));
                startHttpServerButton.EnableInClassList("server-running", otherLaunch.Ready);
                startHttpServerButton.tooltip = otherLaunch.Endpoint;
                SetLocalServerSummary(
                    "Other endpoint",
                    "Managed launch: " + otherLaunch.Endpoint + ". Retire this launch before starting another.",
                    warning: true
                );
                UpdateLaunchLogButton(GetCurrentLaunchLogPath(otherLaunch.Endpoint), false);
                return;
            }
            bool owned = lastLocalServerState == LocalHttpServerState.OwnedServer;
            bool free = lastLocalServerState == LocalHttpServerState.Unavailable;
            var failure = free && httpLocalSelected && localProbeHasResult ? GetLocalLaunchFailure(localUrl) : default;
            if (!owned && pendingLaunch != PendingLaunchState.None && (free || pendingLaunch != PendingLaunchState.Waiting))
            {
                bool cancellable = pendingLaunch == PendingLaunchState.Cancellable || pendingLaunch == PendingLaunchState.Cancelling;
                string log = free ? GetCurrentLaunchLogPath(localUrl) : null;
                UpdateLaunchLogButton(log, !string.IsNullOrEmpty(failure.Log));
                startHttpServerButton.style.display = DisplayStyle.Flex;
                startHttpServerButton.text = cancellable
                    ? (pendingLaunch == PendingLaunchState.Cancelling ? "Retry Cancellation" : "Cancel Launch")
                    : "Starting…";
                startHttpServerButton.SetEnabled(cancellable && !httpServerToggleInProgress);
                startHttpServerButton.EnableInClassList("server-running", false);
                startHttpServerButton.tooltip = string.Empty;
                bool cancelling = pendingLaunch == PendingLaunchState.Cancelling;
                string message =
                    cancelling ? "Cancellation requested. Waiting for launcher exit."
                    : cancellable ? "Launcher is running. Waiting for the server to become ready."
                    : "Waiting for the launch to finish. Check the launcher and its permissions if it stalls.";
                SetLocalServerSummary(cancelling ? "Cancelling…" : "Launching…", string.IsNullOrEmpty(log) ? message : message + "\nLaunch log: " + log);
                return;
            }
            UpdateLaunchLogButton(failure.Reason == null ? null : GetCurrentLaunchLogPath(localUrl), !string.IsNullOrEmpty(failure.Log));
            ShowLocalServerAvailability(canStartLocalServer, localUrlError, failure.Reason);
        }

        private void ShowLocalServerAvailability(bool canStartLocalServer, string localUrlError, string failureReason)
        {
            bool owned = lastLocalServerState == LocalHttpServerState.OwnedServer;
            bool free = lastLocalServerState == LocalHttpServerState.Unavailable;
            startHttpServerButton.style.display = owned || free ? DisplayStyle.Flex : DisplayStyle.None;
            startHttpServerButton.text =
                owned ? "Stop Server"
                : httpServerToggleInProgress ? "Starting…"
                : "Start Server";
            startHttpServerButton.EnableInClassList("server-running", owned);
            startHttpServerButton.SetEnabled(
                !httpServerToggleInProgress && localProbeHasResult && (owned || (free && canStartLocalServer && otherLaunchProbe == null))
            );
            startHttpServerButton.tooltip = canStartLocalServer ? string.Empty : localUrlError;
            if (owned)
                SetLocalServerSummary("Running", ready: true);
            else if (lastLocalServerState == LocalHttpServerState.ExternalServer)
                SetLocalServerSummary("Running", "MCP server managed elsewhere.", ready: true);
            else if (lastLocalServerState == LocalHttpServerState.PortOccupied)
                SetLocalServerSummary("Unavailable", "Port in use. Choose another HTTP URL or stop the application using this port.", warning: true);
            else if (!canStartLocalServer)
                SetLocalServerSummary("URL blocked", warning: true);
            else if (!localProbeHasResult || otherLaunchProbe != null)
                SetLocalServerSummary("Checking…", failureReason);
            else
                SetLocalServerSummary(failureReason == null ? "Not running" : "Launch failed", failureReason, warning: failureReason != null, canStart: true);
        }

        private void SetLocalServerSummary(string state, string details = null, bool ready = false, bool warning = false, bool canStart = false)
        {
            startHttpServerButton.EnableInClassList("primary-button", canStart && startHttpServerButton.enabledSelf);
            localServerIndicator?.EnableInClassList("connected", ready);
            localServerIndicator?.EnableInClassList("warning", warning);
            if (localServerState != null)
                localServerState.text = state;
            if (localServerStatus != null)
            {
                localServerStatus.text = details ?? string.Empty;
                localServerStatus.EnableInClassList("hidden", string.IsNullOrEmpty(details));
            }
        }

        private static (string Reason, string Log) GetLocalLaunchFailure(string url) =>
            (MCPServiceLocator.Server as ILocalHttpLaunchDiagnostics)?.GetLastLaunchFailure(url) ?? default;

        private static string GetCurrentLaunchLogPath(string url) => (MCPServiceLocator.Server as ILocalHttpLaunchDiagnostics)?.GetCurrentLaunchLogPath(url);

        private void UpdateLaunchLogButton(string path, bool hasSnapshot)
        {
            if (showLaunchLog == null)
                return;
            bool hasFile = System.IO.File.Exists(path);
            showLaunchLog.EnableInClassList("hidden", !hasFile && !hasSnapshot);
            showLaunchLog.tooltip = hasFile ? "Show the full launch log in its folder." : "Read the saved launch log excerpt with credentials redacted.";
        }

        private void OnShowLaunchLogClicked()
        {
            if (!IsHttpLocalSelected() || !EditorConfigurationCache.Instance.UseHttpTransport || HttpEndpointUtility.IsRemoteScope())
                return;
            if (otherLaunch.Endpoint != null)
            {
                string otherPath = GetCurrentLaunchLogPath(otherLaunch.Endpoint);
                if (System.IO.File.Exists(otherPath))
                    revealLaunchLog(otherPath);
                return;
            }
            string url = HttpEndpointUtility.GetLocalBaseUrl();
            if (
                !localProbeHasResult
                || lastLocalServerState != LocalHttpServerState.Unavailable
                || !string.Equals(url, localProbeUrl, StringComparison.Ordinal)
            )
                return;

            var failure = GetLocalLaunchFailure(url);
            if (pendingLaunch == PendingLaunchState.None && failure.Reason == null)
                return;

            string path = GetCurrentLaunchLogPath(url);
            if (System.IO.File.Exists(path))
                revealLaunchLog(path);
            else if (!string.IsNullOrEmpty(failure.Log))
                showLaunchLogDialog(failure.Log);
        }

        private void ResetLocalProbe()
        {
            otherLaunchProbe = null;
            otherLaunch = default;
            probeOwner = default;
            localProbeUrl = null;
            localProbe = null;
            lastLocalServerState = LocalHttpServerState.Unavailable;
            pendingLaunch = PendingLaunchState.None;
            localProbeHasResult = false;
            consecutiveServerDownPolls = 0;
            lastLocalServerRunningPollTime = double.NegativeInfinity;
        }

        private void PollLocalServer()
        {
            string url = HttpEndpointUtility.GetLocalBaseUrl();
            var owner = CurrentProbeOwner();
            if (!string.Equals(url, localProbeUrl, StringComparison.Ordinal) || !probeOwner.Equals(owner))
            {
                ResetLocalProbe();
                localProbeUrl = url;
                probeOwner = owner;
                awaitingFreshProbe = true;
            }
            // The server coalesces pending work by URL. Drain an older generation's
            // observation before starting the first counted sample for this session.
            if (awaitingFreshProbe && probeOwner.server is ServerManagementService shared && shared.HasPendingProbe(url))
                return;
            awaitingFreshProbe = false;

            double now = EditorApplication.timeSinceStartup;
            if (localProbe == null && now - lastLocalServerRunningPollTime >= 0.75)
            {
                lastLocalServerRunningPollTime = now;
                localProbe = MCPServiceLocator.Server.InspectLocalHttpServerAsync(url);
                if (otherLaunchProbe == null && MCPServiceLocator.Server is IOtherLocalHttpLaunch tracked)
                    otherLaunchProbe = tracked.InspectOtherLaunchAsync(url);
            }
            if (otherLaunchProbe?.IsCompleted == true)
            {
                otherLaunch = otherLaunchProbe.Status == TaskStatus.RanToCompletion ? otherLaunchProbe.Result : default;
                otherLaunchProbe = null;
            }
            if (localProbe == null || !localProbe.IsCompleted)
                return;

            if (!ProbeOwnerCurrent())
            {
                ResetLocalProbe();
                return;
            }
            bool sampled = localProbe.Status == TaskStatus.RanToCompletion;
            if (sampled)
            {
                var server = MCPServiceLocator.Server;
                var previousPending = pendingLaunch;
                lastLocalServerState = localProbe.Result;
                pendingLaunch =
                    lastLocalServerState == LocalHttpServerState.OwnedServer
                        ? PendingLaunchState.None
                        : (server as IPendingLocalHttpLaunch)?.GetPendingLaunchState(url) ?? PendingLaunchState.None;
                if (
                    previousPending is PendingLaunchState.Waiting or PendingLaunchState.Cancellable
                    && pendingLaunch == PendingLaunchState.None
                    && lastLocalServerState == LocalHttpServerState.Unavailable
                    && server is ILocalHttpLaunchDiagnostics
                    && server.HasManagedServerLaunchHandle
                    && !server.IsManagedServerLaunchProcessAlive()
                )
                    server.LogLocalHttpServerLaunchFailure();
                localProbeHasResult = true;
            }
            else if (localProbe.IsFaulted)
                McpLog.Debug($"Local HTTP probe failed: {HttpEndpointUtility.RedactUrls(localProbe.Exception.GetBaseException().Message)}");
            localProbe = null;
            consecutiveServerDownPolls =
                sampled && lastLocalServerState == LocalHttpServerState.Unavailable && !EditorBusy ? consecutiveServerDownPolls + 1 : 0;
        }

        private void SetConnectionBlocker(string reason, VisualElement target)
        {
            blockedField = string.IsNullOrEmpty(reason) ? null : target;
            if (connectionBlocker != null)
            {
                connectionBlocker.text = reason ?? "";
                connectionBlocker.EnableInClassList("hidden", string.IsNullOrEmpty(reason));
            }
            if (connectionFixButton != null)
            {
                connectionFixButton.text = target == apiKeyField ? "Enter API key" : "Review URL";
                connectionFixButton.EnableInClassList("hidden", blockedField == null);
                connectionFixButton.EnableInClassList("primary-button", blockedField != null);
            }
        }

        private void FocusConnectionBlocker()
        {
            if (blockedField == null)
                return;
            for (var parent = blockedField.parent; parent != null; parent = parent.parent)
                if (parent is Foldout foldout)
                    foldout.value = true;
            blockedField.Focus();
            for (var parent = blockedField.parent; parent != null; parent = parent.parent)
                if (parent is ScrollView scroll)
                {
                    scroll.ScrollTo(blockedField);
                    break;
                }
        }

        private void RefreshHttpUi()
        {
            RefreshApiKeyUi();
            UpdateStartHttpButtonState();
            UpdateHttpServerCommandDisplay();
        }

        private async void OnHttpServerToggleClicked()
        {
            if (httpServerToggleInProgress)
            {
                return;
            }

            var bridgeService = MCPServiceLocator.Bridge;
            var server = MCPServiceLocator.Server;
            LocalHttpServerState intended = lastLocalServerState;
            bool cancelLaunch = pendingLaunch == PendingLaunchState.Cancellable || pendingLaunch == PendingLaunchState.Cancelling;
            int generation = ++autoStartGeneration;
            string url = HttpEndpointUtility.GetLocalBaseUrl();
            httpServerToggleInProgress = true;
            startHttpServerButton?.SetEnabled(false);

            try
            {
                if (otherLaunch.Endpoint != null && server is IOtherLocalHttpLaunch tracked)
                {
                    if (!IsAutoStartContextCurrent(generation, url))
                        return;
                    if (!await tracked.RetireOtherLaunchAsync(otherLaunch))
                        McpLog.Warn(
                            (server as ServerManagementService)?.LastStopFailure ?? "Managed launch retirement was not confirmed. Refresh its status and retry."
                        );
                    return;
                }
                // Check if a local server is running.
                if (!IsAutoStartContextCurrent(generation, url))
                    return;
                var state = await server.InspectLocalHttpServerAsync(url);
                if (!IsAutoStartContextCurrent(generation, url) || state != intended)
                    return;

                if (cancelLaunch && server is IPendingLocalHttpLaunch launch)
                {
                    HttpAutoStartHandler.CancelPendingReconnect();
                    if (!await launch.CancelPendingLaunchAsync(url))
                        McpLog.Warn("Launcher cancellation was not confirmed. Check the current launch status and log before retrying.");
                    return;
                }

                if (state == LocalHttpServerState.OwnedServer)
                {
                    if (!(server is ILocalHttpServerStatus status) || !status.VerifyListenerOwnership(url))
                        return;
                    // Stop also owns pending reconnect/reload work, even when there is
                    // no active session at this instant.
                    HttpBridgeReloadHandler.CancelPendingResume();
                    HttpAutoStartHandler.CancelPendingReconnect();
                    await bridgeService.StopAsync();
                    if (!IsAutoStartContextCurrent(generation, url))
                        return;
                    bool stopped = MCPServiceLocator.Server.StopLocalHttpServer();
                    if (stopped)
                    {
                        McpLog.Info("Server shutdown requested; the HTTP runner may take a moment to exit");
                    }
                    else
                    {
                        string reason = (MCPServiceLocator.Server as ServerManagementService)?.LastStopFailure
                            ?? "Check the Unity Console for the stop failure reason.";
                        EditorUtility.DisplayDialog("HTTP Server Shutdown Not Confirmed", reason, "OK");
                    }
                }
                else if (state == LocalHttpServerState.Unavailable)
                {
                    if (server is IPendingLocalHttpLaunch current && current.GetPendingLaunchState(url) != PendingLaunchState.None)
                        return;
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
                        _ = MonitorLaunchedServerAsync();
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
                httpServerToggleInProgress = false;
                ResetLocalProbe();
                RefreshHttpUi();
                UpdateConnectionStatus();
            }
        }

        private async Task MonitorLaunchedServerAsync()
        {
            try
            {
                await TryAutoStartSessionAsync();
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Local server launch monitoring stopped ({ex.GetType().Name}). Check the launch log.");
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
            int generation = autoStartGeneration;

            var pollDelay = TimeSpan.FromMilliseconds(500);
            var hardCap = TimeSpan.FromMinutes(5);
            double startTime = EditorApplication.timeSinceStartup;

            while (true)
            {
                if (!IsAutoStartContextCurrent(generation, url))
                    return;
                var state = await server.InspectLocalHttpServerAsync(url);
                if (!IsAutoStartContextCurrent(generation, url))
                    return;
                if (state == LocalHttpServerState.PortOccupied)
                    return;
                if (state.IsCompatible())
                {
                    McpLog.Info($"Server ready on {HttpEndpointUtility.GetDisplayUrl(url)}");
                    bool started = await bridgeService.StartAsync();
                    if (!IsAutoStartContextCurrent(generation, url))
                        return;
                    if (started)
                    {
                        McpLog.Info("Session connected");
                        await VerifyBridgeConnectionAsync();
                        if (!IsAutoStartContextCurrent(generation, url))
                            return;
                        UpdateConnectionStatus();
                        return;
                    }
                }

                bool processAlive = server.IsManagedServerLaunchProcessAlive();
                double elapsed = EditorApplication.timeSinceStartup - startTime;

                if ((!processAlive && elapsed > 1.0) || elapsed > hardCap.TotalSeconds)
                {
                    if (!IsAutoStartContextCurrent(generation, url))
                        return;
                    if (server is IPendingLocalHttpLaunch pending && pending.GetPendingLaunchState(url) != PendingLaunchState.None)
                    {
                        server.LogLocalHttpServerLaunchFailure();
                        return;
                    }
                    // Last-resort connect attempt in case reachability detection missed a live server.
                    bool started = await bridgeService.StartAsync();
                    if (!IsAutoStartContextCurrent(generation, url))
                        return;
                    if (started)
                    {
                        McpLog.Info("Session connected");
                        await VerifyBridgeConnectionAsync();
                        if (!IsAutoStartContextCurrent(generation, url))
                            return;
                        UpdateConnectionStatus();
                        return;
                    }

                    server.LogLocalHttpServerLaunchFailure();
                    return;
                }

                await Task.Delay(pollDelay);
            }
        }

        private bool IsAutoStartContextCurrent(int generation, string localBaseUrl)
        {
            return generation == autoStartGeneration
                && EditorConfigurationCache.Instance.UseHttpTransport
                && !HttpEndpointUtility.IsRemoteScope()
                && string.Equals(localBaseUrl, HttpEndpointUtility.GetLocalBaseUrl(), StringComparison.Ordinal);
        }

        private void PersistUnityPortFromField()
        {
            if (unityPortField == null)
            {
                return;
            }

            string input = unityPortField.text?.Trim();
            unityPortDirty = false;
            if (!int.TryParse(input, out int requestedPort) || requestedPort <= 0)
            {
                unityPortField.SetValueWithoutNotify(MCPServiceLocator.Bridge.CurrentPort.ToString());
                return;
            }

            try
            {
                int storedPort = PortManager.SetPreferredPort(requestedPort);
                EditorPrefs.SetInt(EditorPrefKeys.UnitySocketPort, storedPort);
                unityPortField.SetValueWithoutNotify(storedPort.ToString());
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to persist Unity socket port: {ex.Message}");
                EditorUtility.DisplayDialog(
                    "Port Unavailable",
                    $"The requested port could not be used:\n\n{ex.Message}\n\nReverting to the active Unity port.",
                    "OK"
                );
                unityPortField.SetValueWithoutNotify(MCPServiceLocator.Bridge.CurrentPort.ToString());
            }
        }

        private async void OnConnectionToggleClicked()
        {
            if (connectionToggleInProgress)
            {
                return;
            }

            var bridgeService = MCPServiceLocator.Bridge;
            connectionToggleInProgress = true;
            autoStartGeneration++;
            connectionToggleButton?.SetEnabled(false);

            try
            {
                bool httpRemoteForLog = transportDropdown != null && (TransportProtocol)transportDropdown.value == TransportProtocol.HTTPRemote;

                if (
                    bridgeService.IsRunning
                    || (!EditorConfigurationCache.Instance.UseHttpTransport && StdioBridgeReloadHandler.IsResumePending)
                    || (EditorConfigurationCache.Instance.UseHttpTransport && MCPServiceLocator.TransportManager.HasConnectionIntent(TransportMode.Http))
                )
                {
                    // Clear any resume flags when user manually ends the session to prevent
                    // getting stuck in "Resuming..." state (the flag may have been set by a
                    // domain reload that started just before the user clicked End Session)
                    try
                    {
                        StdioBridgeReloadHandler.CancelPendingResume();
                    }
                    catch { }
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
                    if (httpRemoteSelected && !HttpEndpointUtility.IsCurrentRemoteUrlAllowed(out string remotePolicyError))
                    {
                        string errorMsg = remotePolicyError ?? "HTTP Remote URL is blocked by current security settings.";
                        EditorUtility.DisplayDialog("Connection Blocked", errorMsg, "OK");
                        McpLog.Warn($"Connection blocked by remote URL security policy: {errorMsg}");
                        return;
                    }

                    bool httpLocalSelected = IsHttpLocalSelected();
                    if (httpLocalSelected && !TryGetLocalHttpLaunchPolicy(out _, out string localPolicyError))
                    {
                        string errorMsg = localPolicyError ?? "HTTP Local URL is blocked by current security settings.";
                        EditorUtility.DisplayDialog("Connection Blocked", errorMsg, "OK");
                        McpLog.Warn($"Connection blocked by local URL security policy: {errorMsg}");
                        return;
                    }

                    if (httpRemoteSelected)
                    {
                        McpLog.Info($"Connecting to {HttpEndpointUtility.GetDisplayUrl(HttpEndpointUtility.GetRemoteBaseUrl())}…");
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
                        var mode = EditorConfigurationCache.Instance.UseHttpTransport ? TransportMode.Http : TransportMode.Stdio;
                        var state = MCPServiceLocator.TransportManager.GetState(mode);
                        string errorMsg = state?.Error ?? "Failed to start the MCP session. Check the server URL and that the server is running.";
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
                McpLog.Error($"Connection toggle failed: {HttpEndpointUtility.RedactUrls(ex.Message)}");
                EditorUtility.DisplayDialog("Connection Error", $"Failed to toggle the MCP connection:\n\n{ex.Message}", "OK");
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

                if (!ProbeOwnerCurrent())
                    return;
                var bridge = probeOwner.bridge;
                // Clear resume flags to prevent getting stuck in "Resuming..." state
                try
                {
                    StdioBridgeReloadHandler.CancelPendingResume();
                }
                catch { }
                HttpBridgeReloadHandler.CancelPendingResume();
                HttpAutoStartHandler.CancelPendingReconnect();

                if (ProbeOwnerCurrent())
                    await bridge.StopAsync();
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

            string baseUrl = HttpEndpointUtility.GetRemoteBaseUrl();
            if (
                !HttpEndpointUtility.IsRemoteScope()
                || displayedApiKeyOrigin == null
                || displayedApiKeyOrigin != HttpEndpointUtility.GetRemoteOrigin(baseUrl)
                || !HttpEndpointUtility.IsRemoteUrlAllowed(baseUrl, out _)
            )
            {
                RefreshApiKeyUi();
                return;
            }
            string apiKey = apiKeyField.text?.Trim() ?? string.Empty;
            try
            {
                string existingKey = HttpEndpointUtility.GetRemoteApiKey(baseUrl);
                if (apiKey != existingKey)
                {
                    HttpEndpointUtility.SaveRemoteApiKey(baseUrl, apiKey);
                    RefreshApiKeyUi();
                    OnManualConfigUpdateRequested?.Invoke();
                    UpdateConnectionStatus();
                    McpLog.Info(string.IsNullOrEmpty(apiKey) ? "API key cleared" : "API key updated");
                }
            }
            catch (RemoteApiKeyStorageException error)
            {
                ShowRemoteKeyStorageError(error);
            }
        }

        private void ShowRemoteKeyStorageError(RemoteApiKeyStorageException error)
        {
            if (!remoteKeyStorageErrorShown)
                loginDialog?.Invoke("API key storage unavailable", error.Message, "OK");
            remoteKeyStorageErrorShown = true;
        }

        private void RefreshApiKeyUi()
        {
            string baseUrl = HttpEndpointUtility.GetRemoteBaseUrl();
            bool allowed = HttpEndpointUtility.IsRemoteScope() && HttpEndpointUtility.IsRemoteUrlAllowed(baseUrl, out _);
            string origin = allowed ? HttpEndpointUtility.GetRemoteOrigin(baseUrl) : null;
            checkedRemoteAllowed = allowed;
            checkedRemoteOrigin = HttpEndpointUtility.GetRemoteOrigin(baseUrl);
            string key;
            bool hasLegacy;
            try
            {
                key = allowed ? HttpEndpointUtility.GetRemoteApiKey(baseUrl) : string.Empty;
                hasLegacy = bindLegacyApiKeyButton != null && HttpEndpointUtility.HasLegacyApiKey;
                hasRemoteKey = !string.IsNullOrEmpty(key);
                hasLegacyKey = hasLegacy;
                keyReadFailed = false;
                remoteKeyStorageErrorShown = false;
            }
            catch (RemoteApiKeyStorageException)
            {
                hasRemoteKey = hasLegacyKey = false;
                keyReadFailed = true;
                displayedApiKeyOrigin = null;
                apiKeyField?.SetValueWithoutNotify(string.Empty);
                apiKeyField?.SetEnabled(false);
                bindLegacyApiKeyButton?.SetEnabled(false);
                if (apiKeyField != null)
                    apiKeyField.tooltip = "API key storage unavailable. Check the secure store and reopen connection settings to retry.";
                displayedStore = HttpEndpointUtility.RemoteKeys;
                displayedKeyRevision = displayedStore.Revision;
                return;
            }
            if (apiKeyField != null)
                apiKeyField.tooltip = "API key saved only for this server's scheme, host and port";
            if (
                displayedApiKeyOrigin != origin
                || displayedStore != HttpEndpointUtility.RemoteKeys
                || displayedKeyRevision != HttpEndpointUtility.RemoteKeys.Revision
            )
            {
                displayedApiKeyOrigin = origin;
                apiKeyField?.SetValueWithoutNotify(key);
            }
            apiKeyField?.SetEnabled(allowed);
            displayedStore = HttpEndpointUtility.RemoteKeys;
            displayedKeyRevision = displayedStore.Revision;
            if (bindLegacyApiKeyButton != null)
            {
                bool show = hasLegacy && string.IsNullOrEmpty(key);
                bindLegacyApiKeyButton.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
                bindLegacyApiKeyButton.SetEnabled(allowed);
                bindLegacyApiKeyButton.text = allowed ? $"Use saved legacy key for {origin}" : "Set a valid remote URL to bind the saved legacy key";
                bindLegacyApiKeyButton.tooltip = "Only click if this is the server that issued your saved key. The key will be sent only to this origin.";
            }
        }

        private void BindLegacyApiKey()
        {
            try
            {
                if (!HttpEndpointUtility.BindLegacyApiKey(displayedApiKeyOrigin))
                {
                    RefreshApiKeyUi();
                    return;
                }
                RefreshApiKeyUi();
                OnManualConfigUpdateRequested?.Invoke();
                UpdateConnectionStatus();
            }
            catch (RemoteApiKeyStorageException error)
            {
                ShowRemoteKeyStorageError(error);
            }
        }

        private async void OnGetApiKeyClicked()
        {
            string baseUrl = HttpEndpointUtility.GetBaseUrl();
            if (!IsLoginContextCurrent(baseUrl))
                return;
            if (getApiKeyButton != null)
            {
                getApiKeyButton.SetEnabled(false);
            }

            try
            {
                string loginUrl = await GetLoginUrlAsync();
                if (!IsLoginContextCurrent(baseUrl))
                    return;
                if (string.IsNullOrEmpty(loginUrl))
                {
                    loginDialog("API Key", "API key management is not available for this server. Contact your server administrator.", "OK");
                    return;
                }
                loginUrlOpener(loginUrl);
            }
            catch (Exception ex)
            {
                if (!IsLoginContextCurrent(baseUrl))
                    return;
                McpLog.Error($"Failed to get login URL: {HttpEndpointUtility.RedactUrls(ex.Message)}");
                EditorUtility.DisplayDialog("Error", $"Failed to get API key login URL:\n\n{HttpEndpointUtility.RedactUrls(ex.Message)}", "OK");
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
            string baseUrl = HttpEndpointUtility.GetBaseUrl();
            if (!IsLoginContextCurrent(baseUrl))
                return null;
            if (!string.IsNullOrEmpty(cachedLoginUrl) && string.Equals(cachedLoginBaseUrl, baseUrl, StringComparison.Ordinal))
            {
                return cachedLoginUrl;
            }

            try
            {
                string loginUrl = await loginUrlFetcher(baseUrl);
                if (!IsLoginContextCurrent(baseUrl) || !IsSafeLoginUrl(loginUrl))
                    return null;
                cachedLoginUrl = loginUrl;
                cachedLoginBaseUrl = baseUrl;
                return loginUrl;
            }
            catch (Exception ex)
            {
                if (IsLoginContextCurrent(baseUrl))
                    McpLog.Debug($"Failed to fetch login URL from {HttpEndpointUtility.GetDisplayUrl(baseUrl)}: {HttpEndpointUtility.RedactUrls(ex.Message)}");
                return null;
            }
        }

        private static bool IsSafeLoginUrl(string value)
        {
            if (string.IsNullOrEmpty(value) || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return false;
            foreach (char character in value)
                if (char.IsWhiteSpace(character) || char.IsControl(character) || character == '\\')
                    return false;
            return Uri.TryCreate(value, UriKind.Absolute, out Uri uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && !string.IsNullOrEmpty(uri.Host)
                && string.IsNullOrEmpty(uri.UserInfo);
        }

        private bool IsLoginContextCurrent(string baseUrl)
        {
            return EditorConfigurationCache.Instance.UseHttpTransport
                && HttpEndpointUtility.IsRemoteScope()
                && string.Equals(baseUrl, HttpEndpointUtility.GetBaseUrl(), StringComparison.Ordinal);
        }

        private static async Task<string> FetchLoginUrlAsync(string baseUrl)
        {
            string loginUrlEndpoint = $"{baseUrl.TrimEnd('/')}/api/auth/login-url";

            using (var client = new System.Net.Http.HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                using (var response = await client.GetAsync(loginUrlEndpoint))
                {
                    if (response.IsSuccessStatusCode)
                    {
                        string json = await response.Content.ReadAsStringAsync();
                        var result = Newtonsoft.Json.Linq.JObject.Parse(json);

                        if (result.Value<bool>("success"))
                        {
                            return result.Value<string>("login_url");
                        }
                    }
                }
            }

            return null;
        }

        private void OnClearApiKeyClicked()
        {
            string baseUrl = HttpEndpointUtility.GetRemoteBaseUrl();
            try
            {
                HttpEndpointUtility.ClearRemoteApiKey(baseUrl);
                remoteKeyStorageErrorShown = false;
            }
            catch (RemoteApiKeyStorageException error)
            {
                ShowRemoteKeyStorageError(error);
                return;
            }
            if (apiKeyField != null)
            {
                apiKeyField.SetValueWithoutNotify(string.Empty);
            }
            RefreshApiKeyUi();
            OnManualConfigUpdateRequested?.Invoke();
            UpdateConnectionStatus();
            McpLog.Info("API key cleared");
        }

        // A WebSocket can reconnect without changing manager intent. Conversely, stdio
        // recreates TransportState on every verification, even for the same listener.
        private sealed class HealthSession
        {
            private readonly int generation = autoStartGeneration;
            private readonly IBridgeControlService bridge = MCPServiceLocator.ExistingBridge;
            private readonly TransportManager manager = MCPServiceLocator.ExistingTransportManager;
            private readonly TransportMode mode = EditorConfigurationCache.Instance.UseHttpTransport ? TransportMode.Http : TransportMode.Stdio;
            private readonly long? intent;
            private readonly string destination;
            private readonly TransportState httpState;
            private readonly int? port;

            internal HealthSession()
            {
                intent = manager?.GetConnectionGeneration(mode);
                var state = manager?.GetClient(mode)?.State;
                if (mode == TransportMode.Http)
                {
                    destination = HttpEndpointUtility.ConnectionIdentity();
                    httpState = state;
                }
                else
                {
                    destination = StdioBridgeHost.ListenerGeneration;
                    port = state?.Port;
                }
            }

            internal bool Matches(TransportState state) =>
                generation == autoStartGeneration
                && ReferenceEquals(bridge, MCPServiceLocator.ExistingBridge)
                && ReferenceEquals(manager, MCPServiceLocator.ExistingTransportManager)
                && manager?.IsDisposed != true
                && intent == manager?.GetConnectionGeneration(mode)
                && (mode == TransportMode.Http) == EditorConfigurationCache.Instance.UseHttpTransport
                && (
                    mode == TransportMode.Http
                        ? ReferenceEquals(httpState, state) && destination == HttpEndpointUtility.ConnectionIdentity()
                        : port == state?.Port && destination == StdioBridgeHost.ListenerGeneration
                );

            internal bool MatchesCurrent() => Matches(MCPServiceLocator.ExistingTransportManager?.GetClient(mode)?.State);
        }

        internal (string status, long ageSeconds, bool current)? LastCheck(TransportState state)
        {
            if (checkedStatus == null)
                return null;
            bool current = state?.IsConnected == true && checkedSession?.Matches(state) == true;
            return (checkedStatus, Math.Max(0L, (long)(EditorApplication.timeSinceStartup - checkedAt)), current);
        }

        internal (string status, long ageSeconds, bool current)? LastCheck()
        {
            var mode = EditorConfigurationCache.Instance.UseHttpTransport ? TransportMode.Http : TransportMode.Stdio;
            return LastCheck(MCPServiceLocator.ExistingTransportManager?.GetClient(mode)?.State);
        }

        public async Task VerifyBridgeConnectionAsync()
        {
            var bridgeService = MCPServiceLocator.Bridge;
            if (!bridgeService.IsRunning)
            {
                verificationSession = null;
                consecutiveVerifyFailures = 0;
                onHealthStatusUpdate?.Invoke(false, HealthStatus.Unknown);
                if (lastHealthStatus != HealthStatus.Unknown)
                {
                    McpLog.Warn("Cannot verify connection: Bridge is not running");
                    lastHealthStatus = HealthStatus.Unknown;
                }
                return;
            }

            if (verificationSession?.MatchesCurrent() == true)
            {
                if (verificationTask != null && !verificationTask.IsCompleted)
                    return;
            }
            else
            {
                consecutiveVerifyFailures = 0;
                lastHealthStatus = null;
            }

            verificationSession = new HealthSession();
            verificationTask = VerifyBridgeConnectionInternalAsync(bridgeService, verificationSession);
            await verificationTask;
        }

        private async Task VerifyBridgeConnectionInternalAsync(IBridgeControlService bridgeService, HealthSession session)
        {
            var result = await bridgeService.VerifyAsync();
            if (verificationSession != session || !session.MatchesCurrent() || !bridgeService.IsRunning)
                return;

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
                        $"Connection verification miss {consecutiveVerifyFailures}/{UnhealthyVerificationThreshold} "
                            + $"(transient, not surfacing): {result.Message}"
                    );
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

            checkedSession = session;
            checkedAt = EditorApplication.timeSinceStartup;
            checkedStatus = newStatus;
            onHealthStatusUpdate?.Invoke(isHealthy, newStatus);
        }

        /// <summary>
        /// Updates the transport mismatch warning banner based on the client's configured transport.
        /// Shows a warning if the client's transport doesn't match the server's current transport setting.
        /// </summary>
        /// <param name="clientName">The display name of the client being checked.</param>
        /// <param name="clientTransport">The transport the client is configured to use.</param>
        public void UpdateTransportMismatchWarning(string clientName, ConfiguredTransport clientTransport)
        {
            ShowTransportMismatch(clientName, clientTransport, false, ClaudeCliMcpConfigurator.HasClientProjectDirOverride);
        }

        internal void UpdateSelectedClientTransportWarning(IMcpClientConfigurator client, ConfiguredTransport clientTransport)
        {
            ShowTransportMismatch(
                client.DisplayName,
                clientTransport,
                ClientConfigurationService.RequiresStdioBridge(client.SupportedTransports),
                client is ClaudeCliMcpConfigurator && ClaudeCliMcpConfigurator.HasClientProjectDirOverride
            );
        }

        private void ShowTransportMismatch(string clientName, ConfiguredTransport clientTransport, bool stdioOnly, bool usesOtherProject)
        {
            if (transportMismatchWarning == null || transportMismatchText == null)
                return;

            ClearTransportMismatchWarning();
            if (clientTransport == ConfiguredTransport.Unknown || usesOtherProject)
            {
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

                bool switchToStdio = stdioOnly && clientTransport == ConfiguredTransport.Stdio;
                switchStdioBridgeButton?.EnableInClassList("hidden", !switchToStdio);
                transportMismatchText.text = switchToStdio
                    ? $"{clientName} requires the stdio bridge. Switching ends the current {serverTransportName} session."
                    : $"{clientName} uses {clientTransportName}. This Editor uses {serverTransportName}. "
                        + "Match the transport here or update the client under AI client setup.";
                transportMismatchWarning.AddToClassList("visible");
            }
        }

        private void SwitchToStdioAndConnect()
        {
            if (connectionToggleInProgress || !EditorConfigurationCache.Instance.UseHttpTransport || switchStdioBridgeButton.ClassListContains("hidden"))
                return;
            transportDropdown.value = TransportProtocol.Stdio;
            if (!EditorConfigurationCache.Instance.UseHttpTransport && !MCPServiceLocator.Bridge.IsRunning)
                OnConnectionToggleClicked();
        }

        /// <summary>
        /// Clears the transport mismatch warning banner.
        /// </summary>
        public void ClearTransportMismatchWarning()
        {
            transportMismatchWarning?.RemoveFromClassList("visible");
            switchStdioBridgeButton?.AddToClassList("hidden");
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
                _ => "unknown",
            };
        }
    }
}
