using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Setup;
using MCPForUnity.Editor.Windows.Components.Activity;
using MCPForUnity.Editor.Windows.Components.Advanced;
using MCPForUnity.Editor.Windows.Components.AssetGen;
using MCPForUnity.Editor.Windows.Components.Branding;
using MCPForUnity.Editor.Windows.Components.ClientConfig;
using MCPForUnity.Editor.Windows.Components.Connection;
using MCPForUnity.Editor.Windows.Components.ReferenceGraph;
using MCPForUnity.Editor.Windows.Components.Resources;
using MCPForUnity.Editor.Windows.Components.Tools;
using MCPForUnity.Editor.Windows.Components.Validation;
using Newtonsoft.Json.Linq;
using Unity.EditorCoroutines.Editor;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public partial class MCPForUnityEditorWindow : EditorWindow
    {
        // Section controllers
        private McpConnectionSection connectionSection;
        private McpClientConfigSection clientConfigSection;
        private McpAdvancedSection advancedSection;
        private McpToolsSection toolsSection;
        private McpResourcesSection resourcesSection;
        private McpAssetGenSection assetGenSection;
        private McpActivitySection activitySection;
        private McpReferenceGraphSection graphSection;
        private McpWindowNavigation navigation;
        private ToolbarToggle graphTabToggle;
        private VisualElement graphPanel;
        private ToolbarToggle activityTabToggle;
        private VisualElement activityPanel;

        // UI Elements
        private Label versionLabel;
        private Button sessionOverview;
        private VisualElement updateNotification;
        private Label updateNotificationText;

        private ToolbarToggle clientsTabToggle;
        private ToolbarToggle depsTabToggle;
        private ToolbarToggle advancedTabToggle;
        private ToolbarToggle toolsTabToggle;
        private ToolbarToggle resourcesTabToggle;
        private ToolbarToggle assetGenTabToggle;
        private VisualElement clientsPanel;
        private VisualElement depsPanel;
        private VisualElement advancedPanel;
        private VisualElement toolsPanel;
        private VisualElement resourcesPanel;
        private VisualElement assetGenPanel;

        private static readonly HashSet<MCPForUnityEditorWindow> OpenWindows = new();
        private static string dependencyProgress;
        private VisualElement dependencySection;
        private readonly Dictionary<string, string> dependencySelections = new();
        private readonly Dictionary<string, string> dependencySelectionBaselines = new();
        private Func<Dictionary<string, string>> readDependencyRegistered = GetRegisteredUpmVersions;
        private Func<Dictionary<string, string>> readDependencyDeclared = GetDeclaredUpmVersions;
        private Action<string, Action<string[], string>> searchDependencyVersions = SearchCompatibleVersions;
        private Action refreshDependencyBulkState = null;
        private static string dependencyOperationStatus = string.Empty;
        private string expectedServerSource;
        private bool guiCreated = false;
        private bool toolsLoaded = false;
        private bool resourcesLoaded = false;
        private double lastRefreshTime = 0;
        private const double RefreshDebounceSeconds = 0.5;

        // The callbacks and Task belong to this domain, including during hot reload.
        [NonSerialized]
        private bool updateCheckQueued = false;

        [NonSerialized]
        private bool updateCheckInFlight = false;

        [NonSerialized]
        private bool updateCheckPending = false;
        private ActivePanel activePanel;

        private enum ActivePanel
        {
            Clients,
            Deps,
            Advanced,
            Tools,
            Resources,
            AssetGen,
            Activity,
            ReferenceGraph,
        }

        internal static void CloseAllWindows()
        {
            var windows = OpenWindows.Where(window => window != null).ToArray();
            foreach (var window in windows)
            {
                window.Close();
            }
        }

        public static void ShowWindow()
        {
            var existingWindows = UnityEngine.Resources.FindObjectsOfTypeAll<MCPForUnityEditorWindow>();
            MCPForUnityEditorWindow window = null;

            if (existingWindows.Length > 0)
            {
                window = existingWindows[0];

                // If multiple instances exist, keep one and close the extras to avoid stale hidden tabs.
                for (int i = 1; i < existingWindows.Length; i++)
                {
                    try
                    {
                        existingWindows[i].Close();
                    }
                    catch (Exception ex)
                    {
                        McpLog.Warn($"Error closing duplicate MCP window: {ex.Message}");
                    }
                }
            }
            else
            {
                window = GetWindow<MCPForUnityEditorWindow>(ProductInfo.ProductName);
            }

            window.titleContent = new GUIContent(ProductInfo.ProductName);
            window.minSize = new Vector2(380, 340);

            if (window.position.width < 100 || window.position.height < 100)
            {
                window.position = new Rect(120, 120, 900, 700);
            }

            window.Show();
            window.ShowTab();
            window.Focus();
        }

        internal static void ShowConnectionControls()
        {
            ShowWindow();
            var window = GetWindow<MCPForUnityEditorWindow>();
            window.CreateGUI();
            window.navigation?.OpenSetting("transport-dropdown");
        }

        // Helper to check and manage open windows from other classes
        public static bool HasAnyOpenWindow()
        {
            return OpenWindows.Count > 0;
        }

        public static void CloseAllOpenWindows()
        {
            if (OpenWindows.Count == 0)
                return;

            // Copy to array to avoid modifying the collection while iterating
            var arr = new MCPForUnityEditorWindow[OpenWindows.Count];
            OpenWindows.CopyTo(arr);
            foreach (var window in arr)
            {
                try
                {
                    if (window != null)
                        window.Close();
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"Error closing MCP window: {ex.Message}");
                }
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Correctness",
            "UNT0021",
            Justification = "External editor extensions can call this public UI rebuild entry point."
        )]
        public void CreateGUI()
        {
            // Guard against repeated CreateGUI calls (e.g., domain reloads)
            if (guiCreated)
                return;

            string basePath = AssetPathUtility.GetMcpPackageRootPath();

            // Load main window UXML
            var visualTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{basePath}/Editor/Windows/MCPForUnityEditorWindow.uxml");

            if (visualTree == null)
            {
                McpLog.Error($"Failed to load UXML at: {basePath}/Editor/Windows/MCPForUnityEditorWindow.uxml");
                return;
            }

            rootVisualElement.Clear();
            rootVisualElement.AddToClassList("mcp-editor");
            rootVisualElement.EnableInClassList("unity-theme-light", !EditorGUIUtility.isProSkin);
            rootVisualElement.EnableInClassList("unity-theme-dark", EditorGUIUtility.isProSkin);
            visualTree.CloneTree(rootVisualElement);

            // Embed the Ocean brand mark at the left of the header bar
            var headerLeft = rootVisualElement.Q<VisualElement>("header-left");
            if (headerLeft != null && headerLeft.Q<OceanMark>() == null)
            {
                var logo = new OceanMark { name = "header-logo" };
                logo.AddToClassList("header-logo");
                headerLeft.Insert(0, logo);
            }

            // Cache UI elements
            versionLabel = rootVisualElement.Q<Label>("version-label");
            sessionOverview = rootVisualElement.Q<Button>("session-overview");
            sessionOverview.clicked += () => navigation?.OpenSetting("transport-dropdown");
            updateNotification = rootVisualElement.Q<VisualElement>("update-notification");
            updateNotificationText = rootVisualElement.Q<Label>("update-notification-text");

            clientsPanel = rootVisualElement.Q<VisualElement>("clients-panel");
            depsPanel = rootVisualElement.Q<VisualElement>("deps-panel");
            advancedPanel = rootVisualElement.Q<VisualElement>("advanced-panel");
            toolsPanel = rootVisualElement.Q<VisualElement>("tools-panel");
            resourcesPanel = rootVisualElement.Q<VisualElement>("resources-panel");
            assetGenPanel = rootVisualElement.Q<VisualElement>("assetgen-panel");
            var clientsContainer = rootVisualElement.Q<VisualElement>("clients-container");
            var depsContainer = rootVisualElement.Q<VisualElement>("deps-container");
            var advancedContainer = rootVisualElement.Q<VisualElement>("advanced-container");
            var toolsContainer = rootVisualElement.Q<VisualElement>("tools-container");
            var resourcesContainer = rootVisualElement.Q<VisualElement>("resources-container");
            var assetGenContainer = rootVisualElement.Q<VisualElement>("assetgen-container");

            if (clientsPanel == null || depsPanel == null || advancedPanel == null || toolsPanel == null || resourcesPanel == null || assetGenPanel == null)
            {
                McpLog.Error("Failed to find tab panels in UXML");
                return;
            }

            if (clientsContainer == null)
            {
                McpLog.Error("Failed to find clients-container in UXML");
                return;
            }

            if (depsContainer == null)
            {
                McpLog.Error("Failed to find deps-container in UXML");
                return;
            }

            if (advancedContainer == null)
            {
                McpLog.Error("Failed to find advanced-container in UXML");
                return;
            }

            if (toolsContainer == null)
            {
                McpLog.Error("Failed to find tools-container in UXML");
                return;
            }

            if (resourcesContainer == null)
            {
                McpLog.Error("Failed to find resources-container in UXML");
                return;
            }

            if (assetGenContainer == null)
            {
                McpLog.Error("Failed to find assetgen-container in UXML");
                return;
            }

            activityPanel = rootVisualElement.Q<VisualElement>("activity-panel");
            graphPanel = rootVisualElement.Q<VisualElement>("graph-panel");

            // Initialize version label
            UpdateVersionLabel();

            SetupTabs();

            // Load and initialize Connection section
            var connectionTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{basePath}/Editor/Windows/Components/Connection/McpConnectionSection.uxml");
            if (connectionTree != null)
            {
                var connectionRoot = connectionTree.Instantiate();
                clientsContainer.Add(connectionRoot);
                connectionSection = new McpConnectionSection(connectionRoot);
                connectionSection.OnSessionStatusChanged += UpdateSessionOverview;
                UpdateSessionOverview(connectionSection.SessionStatus, connectionSection.SessionActive);
                connectionSection.OnDiagnosticsRequested += ShowDiagnostics;
                connectionSection.OnManualConfigUpdateRequested += () => clientConfigSection?.UpdateManualConfiguration();
                connectionSection.OnTransportChanged += () => clientConfigSection?.RefreshSelectedClient(forceImmediate: true);
            }

            // Load and initialize Client Configuration section
            var clientConfigTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                $"{basePath}/Editor/Windows/Components/ClientConfig/McpClientConfigSection.uxml"
            );
            if (clientConfigTree != null)
            {
                var clientConfigRoot = clientConfigTree.Instantiate();
                clientsContainer.Add(clientConfigRoot);
                clientConfigSection = new McpClientConfigSection(clientConfigRoot);

                // Wire up transport mismatch detection: when client status is checked,
                // update the connection section's warning banner if there's a mismatch
                clientConfigSection.OnSelectedClientTransportDetected += (client, transport) =>
                    connectionSection?.UpdateSelectedClientTransportWarning(client, transport);

                // Wire up version mismatch detection: when client status is checked,
                // update the connection section's warning banner if there's a version mismatch
                clientConfigSection.OnClientConfigMismatch += (clientName, mismatchMessage) =>
                    connectionSection?.UpdateVersionMismatchWarning(clientName, mismatchMessage);
                clientConfigSection.RefreshSelectedClient();
            }

            // Build Dependencies section (replaces old Roslyn + Validation in Deps tab)
            BuildDependenciesSection(depsContainer);

            // Load and initialize Advanced section
            var advancedTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{basePath}/Editor/Windows/Components/Advanced/McpAdvancedSection.uxml");
            if (advancedTree != null)
            {
                var advancedRoot = advancedTree.Instantiate();
                advancedContainer.Add(advancedRoot);
                advancedSection = new McpAdvancedSection(advancedRoot);
                advancedSection.OnDiagnosticsRequested += ShowDiagnostics;

                // Wire up events from Advanced section
                advancedSection.OnGitUrlChanged += () => clientConfigSection?.UpdateManualConfiguration();
                advancedSection.OnHttpServerCommandUpdateRequested += () =>
                {
                    connectionSection?.UpdateHttpServerCommandDisplay();
                    connectionSection?.UpdateConnectionStatus();
                };
                advancedSection.OnTestConnectionRequested += async () =>
                {
                    if (connectionSection != null)
                        await connectionSection.VerifyBridgeConnectionAsync();
                };
                advancedSection.OnPackageDeployed += () =>
                {
                    UpdateVersionLabel();
                    QueueUpdateCheck();
                };
                // Wire up health status updates from Connection to Advanced
                connectionSection?.SetHealthStatusUpdateCallback((_, _) => RefreshLastCheck());
            }

            // Load Validation section into Advanced tab
            var validationTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{basePath}/Editor/Windows/Components/Validation/McpValidationSection.uxml");
            if (validationTree != null)
            {
                var validationRoot = validationTree.Instantiate();
                advancedContainer.Add(validationRoot);
                new McpValidationSection(validationRoot);
            }

            // Load and initialize Tools section
            var toolsTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{basePath}/Editor/Windows/Components/Tools/McpToolsSection.uxml");
            if (toolsTree != null)
            {
                var toolsRoot = toolsTree.Instantiate();
                toolsContainer.Add(toolsRoot);
                toolsSection = new McpToolsSection(toolsRoot);

                if (toolsTabToggle != null && toolsTabToggle.value)
                {
                    EnsureToolsLoaded();
                }
            }
            else
            {
                McpLog.Warn("Failed to load tools section UXML. Tool configuration will be unavailable.");
            }

            // Load and initialize Resources section
            var resourcesTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{basePath}/Editor/Windows/Components/Resources/McpResourcesSection.uxml");
            if (resourcesTree != null)
            {
                var resourcesRoot = resourcesTree.Instantiate();
                resourcesContainer.Add(resourcesRoot);
                resourcesSection = new McpResourcesSection(resourcesRoot);
                resourcesSection.OnConnectionRequested += () => SwitchPanel(ActivePanel.Clients);

                if (resourcesTabToggle != null && resourcesTabToggle.value)
                {
                    EnsureResourcesLoaded();
                }
            }
            else
            {
                McpLog.Warn("Failed to load resources section UXML. Resource configuration will be unavailable.");
            }

            // Load and initialize Asset Generation section
            var assetGenTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{basePath}/Editor/Windows/Components/AssetGen/McpAssetGenSection.uxml");
            if (assetGenTree != null)
            {
                var assetGenRoot = assetGenTree.Instantiate();
                assetGenContainer.Add(assetGenRoot);
                assetGenSection = new McpAssetGenSection(assetGenRoot);
                assetGenSection.OnDependenciesRequested += () => navigation?.OpenSetting("com.unity.cloud.gltfast-version");
                assetGenSection.OnConsentSettingsRequested += () =>
                {
                    SwitchPanel(ActivePanel.Tools);
                    toolsSection?.RevealToolConsent("blender_bridge");
                };
            }
            else
            {
                McpLog.Warn("Failed to load asset generation section UXML. Asset generation configuration will be unavailable.");
            }

            guiCreated = true;

            // Initial updates
            RefreshAllData();
            QueueUpdateCheck();
        }

        private void UpdateVersionLabel()
        {
            if (versionLabel == null)
            {
                return;
            }

            string version = AssetPathUtility.GetPackageVersion();
            versionLabel.text = $"v{version}";
            try
            {
                expectedServerSource = AssetPathUtility.GetMcpServerPackageSource();
                versionLabel.tooltip = $"{ProductInfo.ProductName} v{version}\nServer source: {expectedServerSource}";
            }
            catch (InvalidOperationException ex)
            {
                expectedServerSource = null;
                versionLabel.tooltip = $"{ProductInfo.ProductName} v{version}\n{ex.Message}";
            }
        }

        private void QueueUpdateCheck()
        {
            if (updateCheckInFlight)
            {
                updateCheckPending = true;
                return;
            }
            if (updateCheckQueued)
            {
                return;
            }

            updateCheckQueued = true;
            EditorApplication.delayCall += CheckForPackageUpdates;
        }

        // Accessed on the Editor thread. A replacement window can join the
        // same lookup while an old window is waiting on the network.
        private static readonly Dictionary<(IPackageUpdateService service, string version, bool git, string branch), Task<UpdateCheckResult>> UpdateChecks =
            new();

        private static async Task<UpdateCheckResult> FetchUpdateAsync(IPackageUpdateService service, string version, bool git, string branch)
        {
            var key = (service, version, git, branch);
            if (UpdateChecks.TryGetValue(key, out var running))
                return await running;

            var pending = Task.Run(() => service.FetchAndCompare(version, git, branch));
            UpdateChecks.Add(key, pending);
            try
            {
                var result = await pending;
                if (
                    result != null
                    && result.CheckSucceeded
                    && !string.IsNullOrEmpty(result.LatestVersion)
                    && IsUpdateCheckCurrent(service, version, git, branch)
                )
                    service.CacheFetchResult(version, result.LatestVersion);
                return result;
            }
            finally
            {
                UpdateChecks.Remove(key);
            }
        }

        private async void CheckForPackageUpdates()
        {
            updateCheckQueued = false;

            if (updateNotification == null || updateNotificationText == null)
            {
                return;
            }

            string currentVersion = AssetPathUtility.GetPackageVersion();
            if (string.IsNullOrEmpty(currentVersion) || currentVersion == "unknown")
            {
                updateNotification.RemoveFromClassList("visible");
                return;
            }

            // Main thread: resolve service + read EditorPrefs cache (both require main thread)
            var updateService = MCPServiceLocator.Updates;
            var cachedResult = updateService.TryGetCachedResult(currentVersion);
            if (cachedResult != null)
            {
                ApplyUpdateCheckResult(cachedResult, currentVersion);
                return;
            }

            // Main thread: pre-compute installation info (uses main-thread-only Unity APIs)
            bool isGitInstallation = updateService.IsGitInstallation();
            string gitBranch = isGitInstallation ? updateService.GetGitUpdateBranch(currentVersion) : "main";

            // Background thread: network I/O only (no EditorPrefs or Unity API access)
            updateCheckInFlight = true;
            try
            {
                var result = await FetchUpdateAsync(updateService, currentVersion, isGitInstallation, gitBranch);
                bool current = IsUpdateCheckCurrent(updateService, currentVersion, isGitInstallation, gitBranch);
                if (this == null || !guiCreated || updateNotification == null || updateNotificationText == null)
                    return;

                if (current)
                    ApplyUpdateCheckResult(result, currentVersion);
                else
                    updateCheckPending = true;
            }
            catch (Exception ex)
            {
                McpLog.Info($"Package update check skipped: {ex.Message}");
                if (this != null && guiCreated && updateNotification != null && updateNotificationText != null)
                    ApplyUpdateCheckResult(null, currentVersion);
            }
            finally
            {
                updateCheckInFlight = false;
                if (updateCheckPending)
                {
                    updateCheckPending = false;
                    if (this != null && guiCreated)
                        QueueUpdateCheck();
                }
            }
        }

        private static bool IsUpdateCheckCurrent(IPackageUpdateService service, string version, bool isGitInstallation, string branch)
        {
            if (
                !ReferenceEquals(service, MCPServiceLocator.Updates)
                || !string.Equals(version, AssetPathUtility.GetPackageVersion(), StringComparison.Ordinal)
                || isGitInstallation != service.IsGitInstallation()
            )
                return false;

            return !isGitInstallation || string.Equals(branch, service.GetGitUpdateBranch(version), StringComparison.OrdinalIgnoreCase);
        }

        private void ApplyUpdateCheckResult(UpdateCheckResult result, string currentVersion)
        {
            if (result != null && result.CheckSucceeded && result.UpdateAvailable && !string.IsNullOrEmpty(result.LatestVersion))
            {
                updateNotificationText.text = $"Update available: v{result.LatestVersion}  (current: v{currentVersion})";
                updateNotificationText.tooltip = $"Latest version: v{result.LatestVersion}\nCurrent version: v{currentVersion}";
                updateNotification.AddToClassList("visible");
            }
            else
            {
                updateNotification.RemoveFromClassList("visible");
            }
        }

        private void EnsureToolsLoaded()
        {
            if (toolsLoaded)
            {
                return;
            }

            if (toolsSection == null)
            {
                return;
            }

            toolsLoaded = true;
            toolsSection.Refresh();
        }

        private void EnsureResourcesLoaded()
        {
            if (resourcesLoaded)
            {
                return;
            }

            if (resourcesSection == null)
            {
                return;
            }

            resourcesLoaded = true;
            resourcesSection.Refresh();
        }

        private void UpdateSessionOverview(string status, bool active)
        {
            sessionOverview.text = status;
            sessionOverview.EnableInClassList("session-active", active);
            sessionOverview.EnableInClassList("hidden", activePanel == ActivePanel.Clients || string.IsNullOrEmpty(status));
        }

        // Throttle OnEditorUpdate to avoid per-frame overhead (GitHub issue #577).
        // Connection status polling every frame caused expensive network checks 60+ times/sec.
        private double _lastEditorUpdateTime;
        private const double EditorUpdateIntervalSeconds = 2.0;

        protected void OnEnable()
        {
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
            OpenWindows.Add(this);
        }

        protected void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.delayCall -= CheckForPackageUpdates;
            updateCheckQueued = false;
            updateCheckPending = false;
            OpenWindows.Remove(this);
            if (connectionSection != null)
            {
                connectionSection.OnSessionStatusChanged -= UpdateSessionOverview;
                connectionSection.SetHealthStatusUpdateCallback(null);
            }
            navigation?.Dispose();
            navigation = null;
            graphSection?.Dispose();
            graphSection = null;
            activitySection?.Dispose();
            activitySection = null;
            guiCreated = false;
            toolsLoaded = false;
            resourcesLoaded = false;
        }

        protected void OnFocus()
        {
            // Only refresh data if UI is built
            if (rootVisualElement == null || rootVisualElement.childCount == 0)
                return;

            RefreshAllData();
        }

        private void OnEditorUpdate()
        {
            // Throttle to 2-second intervals instead of every frame.
            // This prevents the expensive IsLocalHttpServerReachable() socket checks from running
            // 60+ times per second, which caused main thread blocking and GC pressure.
            double now = EditorApplication.timeSinceStartup;
            if (now - _lastEditorUpdateTime < EditorUpdateIntervalSeconds)
            {
                return;
            }
            _lastEditorUpdateTime = now;

            if (rootVisualElement == null || rootVisualElement.childCount == 0)
                return;

            connectionSection?.UpdateConnectionStatus();
            RefreshLastCheck();
        }

        private void RefreshLastCheck() => advancedSection?.DisplayLastCheck(connectionSection?.LastCheck());

        private void RefreshAllData()
        {
            // Debounce rapid successive calls (e.g., from OnFocus being called multiple times)
            double currentTime = EditorApplication.timeSinceStartup;
            if (currentTime - lastRefreshTime < RefreshDebounceSeconds)
            {
                return;
            }
            lastRefreshTime = currentTime;

            connectionSection?.UpdateConnectionStatus();

            if (MCPServiceLocator.Bridge.IsRunning)
            {
                _ = connectionSection?.VerifyBridgeConnectionAsync();
            }

            if (activePanel == ActivePanel.Advanced)
                advancedSection?.UpdatePathOverrides();
            if (activePanel == ActivePanel.Clients)
                clientConfigSection?.RefreshSelectedClient();
        }

        private void SetupTabs()
        {
            clientsTabToggle = rootVisualElement.Q<ToolbarToggle>("clients-tab");
            depsTabToggle = rootVisualElement.Q<ToolbarToggle>("deps-tab");
            advancedTabToggle = rootVisualElement.Q<ToolbarToggle>("advanced-tab");
            toolsTabToggle = rootVisualElement.Q<ToolbarToggle>("tools-tab");
            resourcesTabToggle = rootVisualElement.Q<ToolbarToggle>("resources-tab");
            assetGenTabToggle = rootVisualElement.Q<ToolbarToggle>("assetgen-tab");

            activityTabToggle = rootVisualElement.Q<ToolbarToggle>("activity-tab");
            RegisterTab(activityTabToggle, ActivePanel.Activity);
            graphTabToggle = rootVisualElement.Q<ToolbarToggle>("graph-tab");
            RegisterTab(graphTabToggle, ActivePanel.ReferenceGraph);
            RegisterTab(clientsTabToggle, ActivePanel.Clients);
            RegisterTab(depsTabToggle, ActivePanel.Deps);
            RegisterTab(advancedTabToggle, ActivePanel.Advanced);
            RegisterTab(toolsTabToggle, ActivePanel.Tools);
            RegisterTab(resourcesTabToggle, ActivePanel.Resources);
            RegisterTab(assetGenTabToggle, ActivePanel.AssetGen);

            navigation?.Dispose();
            navigation = new McpWindowNavigation(rootVisualElement, id => rootVisualElement.Q<ToolbarToggle>(id + "-tab").value = true);

            var savedPanel = EditorPrefs.GetString(EditorPrefKeys.EditorWindowActivePanel, ActivePanel.Clients.ToString());
            // Migrate old "Validation" saved value to "Deps"
            if (savedPanel == "Validation")
                savedPanel = "Deps";
            if (!Enum.TryParse(savedPanel, out ActivePanel initialPanel) || !Enum.IsDefined(typeof(ActivePanel), initialPanel))
            {
                initialPanel = ActivePanel.Clients;
            }

            SwitchPanel(initialPanel);
        }

        private void RegisterTab(ToolbarToggle toggle, ActivePanel panel)
        {
            toggle?.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue)
                    SwitchPanel(panel);
                else if (activePanel == panel)
                    toggle.SetValueWithoutNotify(true);
            });
        }

        private void SwitchPanel(ActivePanel panel)
        {
            activePanel = panel;
            activityPanel?.EnableInClassList("hidden", panel != ActivePanel.Activity);
            if (panel == ActivePanel.Activity && activitySection == null)
            {
                activitySection = new McpActivitySection(rootVisualElement.Q<VisualElement>("activity-container"));
                activitySection.DiagnosticsRequested += ShowDiagnostics;
            }
            activitySection?.SetVisible(panel == ActivePanel.Activity);
            graphPanel?.EnableInClassList("hidden", panel != ActivePanel.ReferenceGraph);
            if (panel == ActivePanel.ReferenceGraph && graphSection == null)
            {
                graphSection = new McpReferenceGraphSection(rootVisualElement.Q<VisualElement>("graph-container"), diagnosticGraph: diagnosticGraph);
                graphSection.DiagnosticsRequested += ShowDiagnostics;
            }
            graphSection?.SetVisible(panel == ActivePanel.ReferenceGraph);
            clientsPanel?.EnableInClassList("hidden", panel != ActivePanel.Clients);
            depsPanel?.EnableInClassList("hidden", panel != ActivePanel.Deps);
            advancedPanel?.EnableInClassList("hidden", panel != ActivePanel.Advanced);
            toolsPanel?.EnableInClassList("hidden", panel != ActivePanel.Tools);
            resourcesPanel?.EnableInClassList("hidden", panel != ActivePanel.Resources);
            assetGenPanel?.EnableInClassList("hidden", panel != ActivePanel.AssetGen);

            // Show selected panel
            switch (panel)
            {
                case ActivePanel.Clients:
                    clientConfigSection?.RefreshSelectedClient();
                    break;
                case ActivePanel.Deps:
                    break;
                case ActivePanel.Advanced:
                    advancedSection?.UpdatePathOverrides();
                    break;
                case ActivePanel.Tools:
                    EnsureToolsLoaded();
                    break;
                case ActivePanel.Resources:
                    EnsureResourcesLoaded();
                    break;
                case ActivePanel.AssetGen:
                    assetGenSection?.Refresh();
                    break;
            }

            sessionOverview?.EnableInClassList("hidden", panel == ActivePanel.Clients || string.IsNullOrEmpty(sessionOverview.text));
            if (dependencyProgress != null)
                UpdateDependencyProgress();
            string pageId = panel == ActivePanel.ReferenceGraph ? "graph" : panel.ToString().ToLowerInvariant();
            navigation?.Select(pageId);
            EditorPrefs.SetString(EditorPrefKeys.EditorWindowActivePanel, panel.ToString());
        }

        internal static void RequestHealthVerification()
        {
            foreach (var window in OpenWindows)
            {
                if (window != null)
                    window.ScheduleHealthCheck();
            }
        }

        private void ScheduleHealthCheck()
        {
            EditorApplication.delayCall += async () =>
            {
                // Ensure window and components are still valid before execution
                if (this == null || connectionSection == null)
                {
                    return;
                }

                try
                {
                    await connectionSection.VerifyBridgeConnectionAsync();
                }
                catch (Exception ex)
                {
                    // Log but don't crash if verification fails during cleanup
                    McpLog.Warn($"Health check verification failed: {ex.Message}");
                }
            };
        }

        private void BuildDependenciesSection(VisualElement container)
        {
            var registeredPackages = readDependencyRegistered();
            var declaredPackages = readDependencyDeclared();
            var installedPackages = MergeDependencyVersions(registeredPackages, declaredPackages);
            var section = new VisualElement();
            dependencySection = section;
            section.AddToClassList("section");

            var heading = new VisualElement();
            heading.AddToClassList("setting-row");
            var title = new Label("Optional packages");
            title.AddToClassList("section-title");
            heading.Add(title);
            section.Add(heading);

            var content = new VisualElement();
            content.AddToClassList("section-content");

            var diagnostics = new Foldout
            {
                text = "Server source and version details",
                value = false,
                name = "dependencies-diagnostics",
            };
            diagnostics.AddToClassList("settings-group");
            var serverVersions = new Label { name = "stdio-server-versions", enableRichText = false };
            serverVersions.AddToClassList("help-text");
            diagnostics.Add(serverVersions);
            var refresh = new Button(RefreshDependencies)
            {
                text = "Refresh",
                name = "dependencies-refresh",
                tooltip = "Reload this project's package state after Package Manager changes. Edited version choices are kept.",
            };
            refresh.AddToClassList("tool-action-button");
            heading.Add(refresh);
            var operationStatus = new Label(dependencyOperationStatus) { name = "dependencies-operation-status" };
            operationStatus.AddToClassList("help-text");
            operationStatus.style.display = string.IsNullOrWhiteSpace(dependencyOperationStatus) ? DisplayStyle.None : DisplayStyle.Flex;
            content.Add(operationStatus);
            var diagnosticsRefresh = serverVersions
                .schedule.Execute(() => serverVersions.text = ServerVersionDiagnostics.Describe(expectedServerSource, DateTime.UtcNow))
                .Every(1000);
            diagnosticsRefresh.Pause();
            diagnostics.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue)
                {
                    serverVersions.text = ServerVersionDiagnostics.Describe(expectedServerSource, DateTime.UtcNow);
                    diagnosticsRefresh.Resume();
                }
                else
                    diagnosticsRefresh.Pause();
            });

            // Install All / Uninstall All buttons
            var bulkRow = new VisualElement();
            bulkRow.AddToClassList("tool-actions");

            var upmPackages = new[] { "com.unity.probuilder", "com.unity.cinemachine", "com.unity.visualeffectgraph", "com.unity.cloud.gltfast" };
            var selectedPackages = dependencySelections;
            foreach (string id in upmPackages)
                if (!selectedPackages.ContainsKey(id))
                    selectedPackages[id] = string.Empty;
            var bulkValidation = new Label { name = "dependencies-bulk-validation" };
            bulkValidation.AddToClassList("help-text");

            Button installAllButton = null;
            installAllButton = new Button(() =>
            {
                var installed = GetInstalledUpmVersions();
                var missing = upmPackages.Where(id => !installed.ContainsKey(id)).ToArray();
                if (missing.Any(id => !TryGetExactPackageSelection(id, selectedPackages[id], out _)))
                {
                    bulkValidation.text = "Choose an exact version for each missing package. Existing declarations and installed packages are preserved.";
                    return;
                }
                if (
                    !EditorUtility.DisplayDialog(
                        "Install All Dependencies",
                        "Install missing dependencies at the selected exact versions? Existing package versions will be preserved.",
                        "Install All",
                        "Cancel"
                    )
                )
                    return;
                RunDependencyAction(installAllButton, "Installing...", "Install All", async done =>
                {
                    try
                    {
                        if (!RoslynInstaller.IsInstalled())
                            await RoslynInstaller.InstallAsync(interactive: false);
                        BatchUpmAdd(SelectMissingPackages(selectedPackages, GetInstalledUpmVersions()), done);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[MCP] Install failed: {ex.Message}");
                        done();
                    }
                });
            });
            installAllButton.text = "Install All";
            installAllButton.AddToClassList("action-button");
            bulkRow.Add(installAllButton);

            Button uninstallAllButton = null;
            uninstallAllButton = new Button(() =>
            {
                if (!CanRemoveRoslyn())
                    return;
                if (
                    !EditorUtility.DisplayDialog(
                        "Uninstall All Dependencies",
                        "This will remove Roslyn DLLs, ProBuilder, Cinemachine, VFX Graph, and glTFast. Continue?",
                        "Uninstall All",
                        "Cancel"
                    )
                )
                    return;
                RunDependencyAction(uninstallAllButton, "Removing...", "Uninstall All", done =>
                {
                    BatchUpmRemove(upmPackages, done, UninstallRoslyn);
                });
            });
            uninstallAllButton.text = "Uninstall All";
            uninstallAllButton.AddToClassList("action-button");
            uninstallAllButton.AddToClassList("destructive-action");
            bulkRow.Add(uninstallAllButton);

            var bulk = new Foldout
            {
                text = "Manage all optional packages",
                value = false,
                name = "dependency-bulk-actions",
            };
            bulk.AddToClassList("settings-group");
            var bulkHelp = new Label(
                "Install missing packages at the versions chosen above, or remove direct dependencies and locally installed Roslyn files."
            );
            bulkHelp.AddToClassList("help-text");
            bulk.Add(bulkHelp);
            bulk.Add(bulkRow);
            bulk.Add(bulkValidation);

            // A loaded compiler type alone cannot establish that its dependencies are available.
            bool roslynInstalled = RoslynInstaller.IsInstalled();
            bool roslynOwned = RoslynInstaller.HasLocalInstallation;
            var roslynRow = AddDependencyRow(
                content,
                "Roslyn (C# 12+ Compiler)",
                "Use modern C# syntax with execute_code. For script validation, also enable USE_ROSLYN in Player Settings.",
                roslynInstalled,
                roslynOwned ? "Compatible dependencies available, including MCP-managed files." : "Compatible dependencies available from the project.",
                "Missing or incompatible dependencies. Install to check for conflicts and add missing files.",
                async done =>
                {
                    try
                    {
                        await RoslynInstaller.InstallAsync(interactive: true);
                    }
                    catch (Exception)
                    {
                        // InstallAsync already reports the failure; keep the async UI boundary handled.
                    }
                    finally
                    {
                        done();
                    }
                },
                roslynOwned
                    ? (Action<Action>)(
                        done =>
                        {
                            if (CanRemoveRoslyn())
                                UninstallRoslyn();
                            done?.Invoke();
                        }
                    )
                    : null
            );
            roslynRow.name = "dependency-roslyn";

            refreshDependencyBulkState = () =>
            {
                var missing = upmPackages.Where(id => !installedPackages.ContainsKey(id)).ToArray();
                bool valid = missing.All(id => TryGetExactPackageSelection(id, selectedPackages[id], out _));
                bool needed = missing.Length > 0 || !roslynInstalled;
                installAllButton.SetEnabled(valid && needed);
                bulkValidation.text =
                    !needed ? "All optional dependencies are already present."
                    : valid ? "Only missing packages will be installed at your selected exact versions."
                    : "Choose an exact version for each missing package above before installing all.";
            };
            AddUpmDependencyRow(
                content,
                "com.unity.probuilder",
                selectedPackages,
                installedPackages,
                registeredPackages,
                declaredPackages,
                "ProBuilder",
                "Create and edit meshes with manage_probuilder."
            );

            // Cinemachine
            AddUpmDependencyRow(
                content,
                "com.unity.cinemachine",
                selectedPackages,
                installedPackages,
                registeredPackages,
                declaredPackages,
                "Cinemachine",
                "Control virtual cameras with manage_camera."
            );

            // VFX Graph — uses preprocessor symbol, so check via UPM package list
            AddUpmDependencyRow(
                content,
                "com.unity.visualeffectgraph",
                selectedPackages,
                installedPackages,
                registeredPackages,
                declaredPackages,
                "VFX Graph",
                "Edit VisualEffect components with manage_vfx."
            );

            // glTFast — uses an assembly type, but also check via UPM package list
            AddUpmDependencyRow(
                content,
                "com.unity.cloud.gltfast",
                selectedPackages,
                installedPackages,
                registeredPackages,
                declaredPackages,
                "glTFast (glTF/GLB import)",
                "Import .glb and .gltf models from asset generation tools."
            );

            refreshDependencyBulkState();
            content.Add(bulk);
            content.Add(diagnostics);
            section.Add(content);
            container.Add(section);
            UpdateDependencyProgress();
        }

        private void RefreshDependencies()
        {
            var parent = dependencySection?.parent;
            if (parent == null || dependencyProgress != null)
                return;
            var previous = dependencySection;
            try
            {
                BuildDependenciesSection(parent);
                previous.RemoveFromHierarchy();
            }
            catch (Exception)
            {
                SetDependencyOperationStatus("Could not read package state. Check Package Manager and refresh; edited choices are retained.");
            }
        }

        private void AddUpmDependencyRow(
            VisualElement parent,
            string packageId,
            IDictionary<string, string> selectedPackages,
            IReadOnlyDictionary<string, string> installedPackages,
            IReadOnlyDictionary<string, string> registeredPackages,
            IReadOnlyDictionary<string, string> declaredPackages,
            string name,
            string description
        )
        {
            bool present = installedPackages.ContainsKey(packageId);
            registeredPackages.TryGetValue(packageId, out string registeredVersion);
            declaredPackages.TryGetValue(packageId, out string declaredSource);
            string baselineSource = declaredSource ?? registeredVersion;
            string baseline = TryGetExactPackageSelection(packageId, packageId + "@" + baselineSource, out var exactBaseline) ? exactBaseline : packageId + "@";
            if (
                !selectedPackages.TryGetValue(packageId, out var draft)
                || string.IsNullOrEmpty(draft)
                || dependencySelectionBaselines.TryGetValue(packageId, out var previousBaseline) && draft == previousBaseline
            )
                selectedPackages[packageId] = baseline;
            dependencySelectionBaselines[packageId] = baseline;
            var selection = new TextField("Exact package@version")
            {
                name = packageId + "-version",
                value = selectedPackages[packageId],
                tooltip =
                    "Choose an exact registry version compatible with this project. Existing Git/local declarations are preserved until an explicit change.",
            };
            var message = new Label { name = packageId + "-message", enableRichText = false };
            message.AddToClassList("help-text");
            var row = AddDependencyRow(
                parent,
                name,
                description,
                present,
                string.Empty,
                "Not installed",
                null,
                present ? done => RemoveUpmPackage(packageId, done) : null
            );
            row.name = "dependency-" + packageId;
            var status = row.Q<Label>("dependency-status");
            status.name = packageId + "-status";
            string declaredDisplay = TryGetExactPackageSelection(packageId, packageId + "@" + declaredSource, out _)
                ? declaredSource
                : "Git/local or non-exact source (preserved)";
            status.text =
                registeredVersion != null
                    ? "Installed (registered): "
                        + registeredVersion
                        + (
                            declaredSource != null && declaredSource != registeredVersion
                                ? ". Declared: " + declaredDisplay + "; resolution may be pending."
                                : string.Empty
                        )
                : declaredSource != null
                    ? "Declared: " + declaredDisplay + "; not registered. UPM may be resolving or have failed; inspect Package Manager and refresh."
                : "Not installed";
            status.EnableInClassList("status-success", registeredVersion != null);
            status.EnableInClassList("status-warning", registeredVersion == null && declaredSource != null);

            var choices = new DropdownField("Compatible versions") { name = packageId + "-versions" };
            choices.choices = new List<string> { "Choose a version" };
            choices.SetValueWithoutNotify("Choose a version");
            choices.SetEnabled(false);
            choices.AddToClassList("hidden");
            choices.AddToClassList("package-version-field");
            var lookupStatus = new Label { name = packageId + "-lookup-status" };
            lookupStatus.AddToClassList("help-text");
            lookupStatus.AddToClassList("hidden");
            Button find = null;
            find = new Button(() => RunDependencyAction(find, "Finding versions...", "Find compatible versions", done =>
                {
                    choices.AddToClassList("hidden");
                    lookupStatus.RemoveFromClassList("hidden");
                    lookupStatus.text = "Checking the package registry…";
                    try
                    {
                        searchDependencyVersions(packageId, (versions, error) =>
                        {
                            try
                            {
                                var valid = (versions ?? Array.Empty<string>())
                                    .Where(version => TryGetExactPackageSelection(packageId, packageId + "@" + version, out _))
                                    .Distinct()
                                    .ToList();
                                choices.choices = new List<string> { "Choose a version" };
                                if (error == null)
                                    choices.choices.AddRange(valid);
                                choices.SetValueWithoutNotify("Choose a version");
                                choices.SetEnabled(error == null && valid.Count > 0);
                                choices.EnableInClassList("hidden", !choices.enabledSelf);
                                lookupStatus.text =
                                    error != null ? "Version lookup failed. Check registry access and retry, or enter an exact version manually."
                                    : valid.Count == 0 ? "No compatible versions were reported. Check Package Manager or enter an exact version manually."
                                    : "Choose a version to review before installing.";
                            }
                            finally
                            {
                                done();
                            }
                        });
                    }
                    catch (Exception)
                    {
                        lookupStatus.text = "Version lookup failed. Check registry access and retry, or enter an exact version manually.";
                        done();
                    }
                })) { text = "Find compatible versions", name = packageId + "-find-versions" };
            find.AddToClassList("tool-action-button");
            choices.RegisterValueChangedCallback(evt =>
            {
                if (TryGetExactPackageSelection(packageId, packageId + "@" + evt.newValue, out var exact))
                {
                    selection.value = exact;
                    lookupStatus.AddToClassList("hidden");
                    message.RemoveFromClassList("hidden");
                }
            });
            var manual = new Foldout { text = "Enter an exact version manually", value = selectedPackages[packageId] != baseline };
            manual.AddToClassList("package-manual");
            selection.AddToClassList("package-version-field");
            manual.Add(selection);
            var actions = row.Q(className: "package-actions");
            row.Insert(row.IndexOf(actions), choices);
            row.Insert(row.IndexOf(actions), lookupStatus);
            row.Insert(row.IndexOf(actions), manual);
            row.Insert(row.IndexOf(actions), message);

            Button apply = null;
            apply = new Button(() =>
            {
                if (!TryGetExactPackageSelection(packageId, selection.value, out string exact) || exact == packageId + "@" + baselineSource)
                    return;
                Dictionary<string, string> currentRegistered;
                Dictionary<string, string> currentDeclared;
                try
                {
                    currentRegistered = readDependencyRegistered();
                    currentDeclared = readDependencyDeclared();
                }
                catch (Exception)
                {
                    message.text = "Could not read current package state. Check Package Manager and refresh before applying.";
                    apply.SetEnabled(false);
                    return;
                }
                currentRegistered.TryGetValue(packageId, out var currentVersion);
                currentDeclared.TryGetValue(packageId, out var currentSource);
                if (currentVersion != registeredVersion || currentSource != declaredSource)
                {
                    message.text = "Package state changed outside this view. Refresh before applying; your version choice is retained.";
                    apply.SetEnabled(false);
                    return;
                }
                if (
                    present
                    && !EditorUtility.DisplayDialog(
                        "Change Dependency Version",
                        "Install " + exact + "? This explicitly replaces the current package declaration or source.",
                        "Change Version",
                        "Cancel"
                    )
                )
                    return;
                RunDependencyAction(apply, "Installing...", present ? "Change version" : "Install", done => InstallUpmPackage(exact, done));
            })
            {
                text = present ? "Change version" : "Install",
                name = packageId + "-apply",
            };
            apply.AddToClassList("action-button");
            actions.Insert(0, apply);
            actions.Insert(0, find);
            void ValidateSelection()
            {
                bool valid = TryGetExactPackageSelection(packageId, selection.value, out var exact);
                bool unchanged = valid && exact == packageId + "@" + baselineSource;
                apply.SetEnabled(valid && !unchanged);
                apply.EnableInClassList("primary-button", apply.enabledSelf);
                if (choices.value != "Choose a version" && packageId + "@" + choices.value != exact)
                    choices.SetValueWithoutNotify("Choose a version");
                message.text =
                    !valid ? "Choose a compatible version or enter an exact package@version."
                    : unchanged ? "This exact version is already declared or installed."
                    : present ? $"Replace the current declaration with {exact}."
                    : $"Ready to install {exact}.";
                message.EnableInClassList("hidden", selection.value == baseline);
                message.EnableInClassList("status-warning", !valid || present && !unchanged);
            }
            selection.RegisterValueChangedCallback(evt =>
            {
                selectedPackages[packageId] = evt.newValue;
                ValidateSelection();
                refreshDependencyBulkState?.Invoke();
            });
            ValidateSelection();
        }

        private static void SearchCompatibleVersions(string packageId, Action<string[], string> complete)
        {
            var request = UnityEditor.PackageManager.Client.Search(packageId, offlineMode: false);
            EditorCoroutineUtility.StartCoroutineOwnerless(PollCompatibleVersions(request, packageId, complete));
        }

        private static IEnumerator PollCompatibleVersions(
            UnityEditor.PackageManager.Requests.SearchRequest request,
            string packageId,
            Action<string[], string> complete
        )
        {
            string[] versions = null;
            string error = null;
            while (true)
            {
                bool completed = false;
                try
                {
                    completed = request.IsCompleted;
                }
                catch (Exception)
                {
                    error = "lookup_failed";
                }
                if (error != null || completed)
                    break;
                yield return null;
            }
            try
            {
                if (error == null && request.Status == UnityEditor.PackageManager.StatusCode.Success)
                    versions = request.Result.FirstOrDefault(package => package.name == packageId)?.versions.compatible ?? Array.Empty<string>();
                else
                    error = "lookup_failed";
            }
            catch (Exception)
            {
                error = "lookup_failed";
            }
            complete(versions, error);
        }

        private static void SetDependencyOperationStatus(string message)
        {
            dependencyOperationStatus = message;
            foreach (var window in OpenWindows)
            {
                var label = window != null ? window.dependencySection?.Q<Label>("dependencies-operation-status") : null;
                if (label != null)
                {
                    label.text = message;
                    label.style.display = string.IsNullOrWhiteSpace(message) ? DisplayStyle.None : DisplayStyle.Flex;
                }
            }
        }

        internal static bool TryGetExactPackageSelection(string packageId, string selection, out string exact)
        {
            exact = null;
            string prefix = packageId + "@";
            if (string.IsNullOrWhiteSpace(selection))
                return false;
            selection = selection.Trim();
            if (!selection.StartsWith(prefix, StringComparison.Ordinal))
                return false;
            string version = selection.Substring(prefix.Length);
            if (
                !Regex.IsMatch(
                    version,
                    @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$"
                )
            )
                return false;
            exact = selection;
            return true;
        }

        internal static string[] SelectMissingPackages(IDictionary<string, string> selections, IDictionary<string, string> installed)
        {
            return selections
                .Where(pair => !installed.ContainsKey(pair.Key))
                .Select(pair =>
                {
                    if (!TryGetExactPackageSelection(pair.Key, pair.Value, out string exact))
                        throw new ArgumentException("Choose an exact version for " + pair.Key);
                    return exact;
                })
                .ToArray();
        }

        private static VisualElement AddDependencyRow(
            VisualElement parent,
            string name,
            string description,
            bool isInstalled,
            string installedText,
            string missingText,
            Action<Action> installAction,
            Action<Action> uninstallAction
        )
        {
            var row = new VisualElement();
            row.AddToClassList("package-row");

            var header = new VisualElement();
            header.AddToClassList("setting-row");

            var nameLabel = new Label(name);
            nameLabel.AddToClassList("package-name");
            nameLabel.tooltip = description;
            header.Add(nameLabel);

            row.Add(header);
            var purpose = new Label(description) { enableRichText = false };
            purpose.AddToClassList("help-text");
            row.Add(purpose);

            var statusText = new Label(isInstalled ? installedText : missingText) { name = "dependency-status" };
            statusText.AddToClassList("help-text");
            statusText.EnableInClassList("status-success", isInstalled);
            row.Add(statusText);

            var buttonRow = new VisualElement();
            buttonRow.AddToClassList("tool-actions");
            buttonRow.AddToClassList("package-actions");

            if (!isInstalled && installAction != null)
            {
                Button btn = null;
                btn = new Button(() =>
                {
                    RunDependencyAction(btn, "Installing...", "Install", installAction);
                });
                btn.text = "Install";
                btn.AddToClassList("action-button");
                buttonRow.Add(btn);
            }

            if (uninstallAction != null)
            {
                Button btn = null;
                btn = new Button(() =>
                {
                    if (!EditorUtility.DisplayDialog("Remove " + name, $"Are you sure you want to remove {name}?", "Remove", "Cancel"))
                        return;
                    RunDependencyAction(btn, "Removing...", "Uninstall", uninstallAction);
                });
                btn.text = "Uninstall";
                btn.AddToClassList("action-button");
                btn.AddToClassList("destructive-action");
                buttonRow.Add(btn);
            }

            row.Add(buttonRow);

            parent.Add(row);
            return row;
        }

        private void UpdateDependencyProgress()
        {
            dependencySection?.SetEnabled(dependencyProgress == null);
            var progress = rootVisualElement.Q<Label>("dependencies-progress");
            if (progress != null)
            {
                progress.text = dependencyProgress;
                progress.EnableInClassList("hidden", dependencyProgress == null || activePanel != ActivePanel.Deps);
            }
        }

        private static void RunDependencyAction(Button button, string busyText, string idleText, Action<Action> action)
        {
            if (dependencyProgress != null)
                return;
            var row = button.parent;
            while (row != null && !row.ClassListContains("package-row"))
                row = row.parent;
            var packageName = row?.Q<Label>(className: "package-name")?.text ?? "Optional packages";
            dependencyProgress = $"{packageName} · {busyText}";
            button.SetEnabled(false);
            button.text = busyText;
            foreach (var window in OpenWindows)
                window.UpdateDependencyProgress();

            bool completed = false;
            Action restore = () =>
            {
                if (completed)
                    return;
                completed = true;
                dependencyProgress = null;
                button.SetEnabled(true);
                button.text = idleText;
                foreach (var window in OpenWindows)
                    window.UpdateDependencyProgress();
            };
            try
            {
                action(restore);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[MCP] Dependency action failed: {ex.Message}");
                restore();
            }
        }

        private static void InstallUpmPackage(string packageId, Action onComplete = null)
        {
            BatchUpmAdd(new[] { packageId }, onComplete);
        }

        private static void RemoveUpmPackage(string packageId, Action onComplete = null)
        {
            BatchUpmRemove(new[] { packageId }, onComplete);
        }

        private static void BatchUpmAdd(string[] packageIds, Action onComplete = null)
        {
            if (packageIds.Length == 0)
            {
                onComplete?.Invoke();
                return;
            }
            var request = UnityEditor.PackageManager.Client.AddAndRemove(packageIds, null);
            EditorUtility.DisplayProgressBar("Installing Packages", $"Installing {packageIds.Length} package(s)...", 0.5f);
            EditorCoroutineUtility.StartCoroutineOwnerless(PollUpmRequest(request, "install", onComplete));
        }

        internal static string[] DirectRemovals(IEnumerable<string> packages, IDictionary<string, string> declared) =>
            packages.Where(declared.ContainsKey).Distinct().ToArray();

        private static void BatchUpmRemove(string[] packageIds, Action onComplete = null, Action onSuccess = null)
        {
            packageIds = DirectRemovals(packageIds, GetDeclaredUpmVersions());
            if (packageIds.Length == 0)
            {
                if (onSuccess != null)
                    onSuccess();
                else
                    SetDependencyOperationStatus("This package is not a direct dependency. Check the manifest for its owner.");
                onComplete?.Invoke();
                return;
            }
            var request = UnityEditor.PackageManager.Client.AddAndRemove(null, packageIds);
            EditorUtility.DisplayProgressBar("Removing Packages", $"Removing {packageIds.Length} package(s)...", 0.5f);
            EditorCoroutineUtility.StartCoroutineOwnerless(PollUpmRequest(request, "remove", onComplete, onSuccess));
        }

        private static IEnumerator PollUpmRequest(
            UnityEditor.PackageManager.Requests.AddAndRemoveRequest request,
            string verb,
            Action onComplete,
            Action onSuccess = null
        )
        {
            try
            {
                while (true)
                {
                    bool completed = false;
                    bool failed = false;
                    try
                    {
                        completed = request.IsCompleted;
                    }
                    catch (Exception ex)
                    {
                        SetDependencyOperationStatus("The last package operation failed. Inspect Package Manager and refresh; version choices are retained.");
                        Debug.LogError($"[MCP] Package {verb} failed: {ex.Message}");
                        failed = true;
                    }
                    if (failed)
                        yield break;
                    if (completed)
                        break;
                    yield return null;
                }

                try
                {
                    if (request.Status == UnityEditor.PackageManager.StatusCode.Success)
                    {
                        Debug.Log($"[MCP] Package {verb} succeeded.");
                        SetDependencyOperationStatus(string.Empty);
                        try
                        {
                            onSuccess?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            SetDependencyOperationStatus("Packages were removed. Roslyn cleanup failed. Retry Roslyn removal separately.");
                            Debug.LogError($"[MCP] Roslyn cleanup failed: {ex.Message}");
                        }
                        foreach (var window in OpenWindows.Where(window => window != null).ToArray())
                        {
                            var parent = window.dependencySection?.parent;
                            if (parent == null)
                                continue;
                            var previous = window.dependencySection;
                            window.BuildDependenciesSection(parent);
                            previous.RemoveFromHierarchy();
                        }
                    }
                    else
                    {
                        SetDependencyOperationStatus("The last package operation failed. Inspect Package Manager and refresh; version choices are retained.");
                        Debug.LogError($"[MCP] Package {verb} failed: {request.Error?.message}");
                    }
                }
                catch (Exception ex)
                {
                    SetDependencyOperationStatus("The last package operation failed. Inspect Package Manager and refresh; version choices are retained.");
                    Debug.LogError($"[MCP] Package {verb} failed: {ex.Message}");
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                onComplete?.Invoke();
            }
        }

        private static bool CanRemoveRoslyn()
        {
#if USE_ROSLYN
            if (RoslynInstaller.HasLocalInstallation)
            {
                EditorUtility.DisplayDialog(
                    "Roslyn validation enabled",
                    "Remove USE_ROSLYN from Scripting Define Symbols and wait for recompilation before removing the Roslyn DLLs.",
                    "OK"
                );
                return false;
            }
#endif
            return true;
        }

        private static void UninstallRoslyn()
        {
            string folder = System.IO.Path.Combine(Application.dataPath, "Plugins/Roslyn");
            int removed = RoslynInstaller.UninstallOwned(folder);
            if (removed > 0)
                AssetDatabase.Refresh();
            Debug.Log($"[MCP] Removed {removed} owned Roslyn DLLs; unowned or modified files were preserved.");
        }

        private static Dictionary<string, string> GetRegisteredUpmVersions()
        {
            var versions = new Dictionary<string, string>();
            foreach (var package in UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages())
                versions[package.name] = package.version;
            return versions;
        }

        private static Dictionary<string, string> GetDeclaredUpmVersions()
        {
            string path = System.IO.Path.Combine(Application.dataPath, "../Packages/manifest.json");
            return System.IO.File.Exists(path) ? ParseDeclaredUpmVersions(System.IO.File.ReadAllText(path)) : new Dictionary<string, string>();
        }

        private static Dictionary<string, string> MergeDependencyVersions(IDictionary<string, string> registered, IDictionary<string, string> declared)
        {
            var versions = new Dictionary<string, string>(registered);
            foreach (var pair in declared)
                if (!versions.ContainsKey(pair.Key))
                    versions[pair.Key] = pair.Value;
            return versions;
        }

        private static Dictionary<string, string> GetInstalledUpmVersions() => MergeDependencyVersions(GetRegisteredUpmVersions(), GetDeclaredUpmVersions());

        internal static Dictionary<string, string> ParseDeclaredUpmVersions(string manifest)
        {
            var versions = new Dictionary<string, string>();
            if (!(JObject.Parse(manifest)["dependencies"] is JObject dependencies))
                return versions;
            foreach (var property in dependencies.Properties())
                if (property.Value.Type == JTokenType.String)
                    versions[property.Name] = (string)property.Value;
            return versions;
        }
    }
}
