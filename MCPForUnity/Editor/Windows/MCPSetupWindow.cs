using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Dependencies;
using MCPForUnity.Editor.Dependencies.Models;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Windows.Components.Branding;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows
{
    /// <summary>
    /// Setup window for checking and guiding dependency installation
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class MCPSetupWindow : EditorWindow
    {
        // UI Elements
        private VisualElement pythonIndicator;
        private Label pythonVersion;
        private Label pythonDetails;
        private VisualElement uvIndicator;
        private Label uvVersion;
        private Label uvDetails;
        private VisualElement gitIndicator;
        private Label gitVersion;
        private Label gitDetails;
        private Label statusMessage;
        private Label dependencyCheckError;
        private VisualElement installationSection;
        private Label installationInstructions;
        private Button openPythonLinkButton;
        private Button openUvLinkButton;
        private Button installUvButton;
        private Button refreshButton;
        private Button doneButton;

        // Step 2 (Configure Clients) UI elements
        private VisualElement stepDeps;
        private VisualElement stepClients;
        private Label requirementsProgress;
        private Label clientsProgress;
        private VisualElement clientsList;
        private Button backButton;
        private Button skipClientsButton;
        private Button configureSelectedButton;
        private Button openConnectionControlsButton;
        private readonly List<(IMcpClientConfigurator client, Toggle toggle)> clientToggles = new();

        private readonly struct ConfigurationContext
        {
            internal readonly ConfiguredTransport Transport;
            private readonly (string endpoint, string destination, string project, string cli) target;
            private readonly (string profile, string executable, string source, bool forceRefresh) launch;
            private readonly JObject proxy;

            internal ConfigurationContext(ConfiguredTransport transport, string endpoint, string destination, bool claude, JObject proxy)
            {
                Transport = transport;
                this.proxy = proxy;
                target = (
                    endpoint,
                    destination,
                    claude ? ClaudeCliMcpConfigurator.GetClientProjectDir() : null,
                    claude ? MCPServiceLocator.Paths.GetClaudeCliPath() : null
                );
                // Do not run the optional offline probe or persist preference corrections
                // when comparing a queued destination or a previously successful write.
                launch =
                    transport == ConfiguredTransport.Stdio
                        ? (
                            StartupToolProfile.Selection,
                            MCPServiceLocator.Paths.GetUvxPath(),
                            AssetPathUtility.ResolveMcpServerPackageSource(persistCorrection: false),
                            AssetPathUtility.ShouldForceUvxRefresh()
                        )
                        : default;
            }

            internal string Destination => target.destination;

            internal bool Matches(ConfigurationContext other) =>
                Transport == other.Transport && target == other.target && launch == other.launch && JToken.DeepEquals(proxy, other.proxy);
        }

        private Label clientsResult;
        private readonly Dictionary<string, ConfigurationContext> configuredClients = new();
        private readonly Dictionary<string, (string path, string fingerprint)> savedEntries = new();
        private readonly HashSet<string> changedConfigurations = new();
        private readonly HashSet<string> localServerRequiredClients = new();
        private bool stdioBridgeSwitchPending;
        private Func<Task<bool>> checkCodexSupport = () => CodexHttpAuth.RequiresProbe ? CodexHttpAuth.EnsureCapabilityAsync() : null;
        private Task<bool> codexSupport;
        private bool finishAfterSupportCheck;
        private const string CheckingCodex = "Checking Codex HTTP support...";
        private readonly Dictionary<string, bool> clientSelections = new();
        private readonly Dictionary<string, string> clientResults = new();
        private readonly Dictionary<string, Label> clientResultLabels = new();
        private Func<IReadOnlyList<IMcpClientConfigurator>> getClients = () => McpClientRegistry.All;
        private Action<IMcpClientConfigurator> configureClient = client => MCPServiceLocator.Client.ConfigureClient(client);
        private Func<IMcpClientConfigurator, CancellationToken, Task<IMcpClientConfigurator>> configureClientAsync = null;
        private CancellationTokenSource configurationLifetime = new();
        private readonly HashSet<string> inspectionRequiredClients = new();
        private readonly Queue<(IMcpClientConfigurator client, ConfigurationContext context)> configurationQueue = new();
        private Task<IMcpClientConfigurator> configurationTask;
        private IMcpClientConfigurator configuringClient;
        private ConfigurationContext? configuringContext;
        private Func<bool> configurationContextIsCurrent;
        private bool configurationInProgress;
        private bool retrySelectedClients;
        private int configurationSuccess,
            configurationFailure;
        private Action finishSetup = null;
        private Action openConnectionControls = MCPForUnityEditorWindow.ShowConnectionControls;
        private Func<bool> useHttpTransport = () => EditorConfigurationCache.Instance.UseHttpTransport;

        private DependencyCheckResult _dependencyResult;
        private string _dependencyCheckError;
        private Task<DependencyCheckResult> _dependencyTask;
        private bool _postInstallCheckPending;
        private static Func<bool, Task<DependencyCheckResult>> dependencyCheck = DependencyManager.CheckAllDependenciesAsync;

        public static void ShowWindow(DependencyCheckResult dependencyResult = null)
        {
            var window = GetWindow<MCPSetupWindow>("MCP Setup");
            window.minSize = new Vector2(400, 320);
            if (dependencyResult != null)
                window.SetDependencyResult(dependencyResult);
            else
                window.BeginDependencyCheck(false);
            window.Show();
        }

        private void SetDependencyResult(DependencyCheckResult dependencyResult)
        {
            if (_postInstallCheckPending || _dependencyTask != null)
                return;
            _dependencyTask = null;
            EditorApplication.update -= PollDependencies;
            _dependencyCheckError = DependencyFailure(dependencyResult);
            _dependencyResult = _dependencyCheckError == null ? dependencyResult : null;
            var uv = _dependencyResult?.Dependencies.Find(d => d?.Name == "uv Package Manager");
            if (uv?.IsAvailable == true && !string.IsNullOrEmpty(uv.Path) && !ExecutableStillCurrent(uv))
            {
                BeginDependencyCheck(true);
                return;
            }
            if (statusMessage != null && installationSection != null && doneButton != null)
                UpdateUI();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Correctness",
            "UNT0021",
            Justification = "External editor extensions can call this public UI rebuild entry point."
        )]
        public void CreateGUI()
        {
            string basePath = AssetPathUtility.GetMcpPackageRootPath();

            // Load UXML
            var visualTree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"{basePath}/Editor/Windows/MCPSetupWindow.uxml");

            if (visualTree == null)
            {
                McpLog.Error($"Failed to load UXML at: {basePath}/Editor/Windows/MCPSetupWindow.uxml");
                return;
            }

            bool showingClients = stepClients != null && !stepClients.ClassListContains("hidden");
            string previousClientResult = clientsResult?.text;
            rootVisualElement.Clear();
            rootVisualElement.AddToClassList("mcp-editor");
            rootVisualElement.EnableInClassList("unity-theme-light", !EditorGUIUtility.isProSkin);
            rootVisualElement.EnableInClassList("unity-theme-dark", EditorGUIUtility.isProSkin);
            visualTree.CloneTree(rootVisualElement);

            // Embed the Ocean brand mark beside the title
            var setupHeader = rootVisualElement.Q<VisualElement>("setup-header");
            if (setupHeader != null && setupHeader.Q<OceanMark>() == null)
            {
                var logo = new OceanMark { name = "setup-logo" };
                logo.AddToClassList("setup-logo");
                setupHeader.Insert(0, logo);
            }

            // Cache UI elements
            pythonIndicator = rootVisualElement.Q<VisualElement>("python-indicator");
            pythonVersion = rootVisualElement.Q<Label>("python-version");
            pythonDetails = rootVisualElement.Q<Label>("python-details");
            uvIndicator = rootVisualElement.Q<VisualElement>("uv-indicator");
            uvVersion = rootVisualElement.Q<Label>("uv-version");
            uvDetails = rootVisualElement.Q<Label>("uv-details");
            gitIndicator = rootVisualElement.Q<VisualElement>("git-indicator");
            gitVersion = rootVisualElement.Q<Label>("git-version");
            gitDetails = rootVisualElement.Q<Label>("git-details");
            statusMessage = rootVisualElement.Q<Label>("status-message");
            dependencyCheckError = rootVisualElement.Q<Label>("dependency-check-error");
            dependencyCheckError.enableRichText = false;
            installationSection = rootVisualElement.Q<VisualElement>("installation-section");
            installationInstructions = rootVisualElement.Q<Label>("installation-instructions");
            openPythonLinkButton = rootVisualElement.Q<Button>("open-python-link-button");
            openUvLinkButton = rootVisualElement.Q<Button>("open-uv-link-button");
            installUvButton = rootVisualElement.Q<Button>("install-uv-button");
            refreshButton = rootVisualElement.Q<Button>("refresh-button");
            doneButton = rootVisualElement.Q<Button>("done-button");
            stepDeps = rootVisualElement.Q<VisualElement>("step-deps");
            stepClients = rootVisualElement.Q<VisualElement>("step-clients");
            requirementsProgress = rootVisualElement.Q<Label>("setup-progress-deps");
            clientsProgress = rootVisualElement.Q<Label>("setup-progress-clients");
            clientsList = rootVisualElement.Q<VisualElement>("clients-list");
            clientsResult = rootVisualElement.Q<Label>("clients-result");
            clientsResult.text = previousClientResult ?? string.Empty;
            backButton = rootVisualElement.Q<Button>("back-button");
            skipClientsButton = rootVisualElement.Q<Button>("skip-clients-button");
            configureSelectedButton = rootVisualElement.Q<Button>("configure-selected-button");
            openConnectionControlsButton = rootVisualElement.Q<Button>("open-connection-controls-button");

            // Register callbacks
            refreshButton.clicked += OnRefreshClicked;
            doneButton.clicked += OnDoneClicked;
            openPythonLinkButton.clicked += OnOpenPythonInstallClicked;
            openUvLinkButton.clicked += OnOpenUvInstallClicked;
            if (installUvButton != null)
                installUvButton.clicked += OnInstallUvClicked;
            skipClientsButton.clicked += OnSkipClientsClicked;
            configureSelectedButton.clicked += OnConfigureSelectedClicked;
            openConnectionControlsButton.clicked += OnOpenConnectionControlsClicked;
            backButton.clicked += () => ShowSetupStep(false);

            UpdateUI();
            if (showingClients)
                ShowClientsStep();
        }

        protected void OnEnable()
        {
            if (configurationLifetime.IsCancellationRequested)
                configurationLifetime = new CancellationTokenSource();
            // Delay initial capture so ShowWindow can provide an existing result first.
            EditorApplication.delayCall += BeginInitialDependencyCheck;
            // Resume polling if a uv install was still in flight when the window was last disabled,
            // so its completion is still processed (button reset, dependencies re-checked).
            if (UvInstaller.Pending != null)
                WatchUvInstall();
            if (_dependencyTask != null)
            {
                EditorApplication.update -= PollDependencies;
                EditorApplication.update += PollDependencies;
            }
        }

        private void BeginInitialDependencyCheck()
        {
            if (this != null && _dependencyResult == null && _dependencyTask == null && _dependencyCheckError == null)
                BeginDependencyCheck(false);
        }

        private void OnRefreshClicked() => BeginDependencyCheck(true);

        private void BeginDependencyCheck(bool force)
        {
            if (_dependencyTask != null)
                return;
            _dependencyResult = null;
            _dependencyCheckError = null;
            EditorApplication.update -= PollDependencies;
            try
            {
                _dependencyTask = dependencyCheck(force) ?? throw new InvalidOperationException("The dependency probe did not start.");
                EditorApplication.update += PollDependencies;
            }
            catch (Exception ex)
            {
                _dependencyCheckError = SecretRedactor.Scrub(ex.GetBaseException().Message);
            }
            UpdateUI();
        }

        private void PollDependencies()
        {
            if (_dependencyTask == null || !_dependencyTask.IsCompleted)
                return;
            var task = _dependencyTask;
            _dependencyTask = null;
            EditorApplication.update -= PollDependencies;
            if (_postInstallCheckPending)
            {
                _postInstallCheckPending = false;
                if (task.IsFaulted)
                    _ = task.Exception;
                BeginDependencyCheck(true);
                return;
            }
            if (task.Status == TaskStatus.RanToCompletion)
            {
                var result = task.Result;
                var uv = result?.Dependencies?.Find(d => d?.Name == "uv Package Manager");
                if (result?.IsSystemReady == true && !string.IsNullOrEmpty(uv?.Path) && uv.CheckedExecutableIdentity == null)
                {
                    _dependencyCheckError = "The dependency check did not confirm the selected executable identity.";
                    UpdateUI();
                    return;
                }
                SetDependencyResult(result);
                return;
            }
            else if (task.IsFaulted)
                _dependencyCheckError = SecretRedactor.Scrub(task.Exception.GetBaseException().Message);
            else
                _dependencyCheckError = "The dependency check was cancelled.";
            UpdateUI();
        }

        private static string DependencyFailure(DependencyCheckResult result)
        {
            const string failurePrefix = "Dependency check failed:";
            if (result?.Summary?.StartsWith(failurePrefix, StringComparison.OrdinalIgnoreCase) == true)
            {
                string cause = result.Summary.Substring(failurePrefix.Length).Trim();
                return string.IsNullOrEmpty(cause) ? "The dependency probe did not complete." : SecretRedactor.Scrub(cause);
            }
            if (
                result?.Dependencies == null
                || !result.Dependencies.Exists(d => d?.Name == "Python")
                || !result.Dependencies.Exists(d => d?.Name == "uv Package Manager")
            )
                return "The check returned incomplete dependency results.";
            if (!result.IsSystemReady && !result.Dependencies.Exists(d => d != null && d.IsRequired && !d.IsAvailable))
                return "The check did not confirm system readiness.";
            return null;
        }

        private static bool ExecutableStillCurrent(DependencyStatus uv) =>
            uv.CheckedExecutableIdentity != null
            && uv.CheckedExecutableIdentity == PathResolverService.ExecutableIdentity(uv.Path)
            && (uv.UvxSearchKey == null || (MCPServiceLocator.Paths is PathResolverService paths && uv.UvxSearchKey == paths.UvxSearchKey));

        private bool RefreshChangedExecutable()
        {
            if (_dependencyResult?.IsSystemReady != true)
                return false;
            var uv = _dependencyResult.Dependencies.Find(d => d?.Name == "uv Package Manager");
            if (string.IsNullOrEmpty(uv?.Path))
                return false;
            if (ExecutableStillCurrent(uv))
                return false;
            BeginDependencyCheck(true);
            return true;
        }

        private void OnDoneClicked()
        {
            if (_dependencyTask != null || RefreshChangedExecutable())
                return;
            if (_dependencyResult != null && _dependencyResult.IsSystemReady)
            {
                ShowClientsStep();
            }
            else
            {
                Setup.SetupWindowService.MarkSetupDismissed();
                Close();
            }
        }

        private void ShowClientsStep()
        {
            PopulateClientsList();
            ShowSetupStep(true);
        }

        private void ShowSetupStep(bool showClients)
        {
            stepDeps.EnableInClassList("hidden", showClients);
            stepClients.EnableInClassList("hidden", !showClients);
            requirementsProgress.EnableInClassList("setup-stage-active", !showClients);
            requirementsProgress.EnableInClassList("setup-stage-complete", showClients);
            clientsProgress.EnableInClassList("setup-stage-active", showClients);
            rootVisualElement.Q<ScrollView>("root-container").scrollOffset = Vector2.zero;
        }

        protected void OnFocus()
        {
            if (!configurationInProgress && stepClients != null && !stepClients.ClassListContains("hidden"))
                PopulateClientsList();
            else if (stepDeps != null && !stepDeps.ClassListContains("hidden"))
                RefreshChangedExecutable();
        }

        private void PopulateClientsList()
        {
            stdioBridgeSwitchPending = false;
            clientsList.Clear();
            clientToggles.Clear();
            clientResultLabels.Clear();
            var installed = getClients().Where(c => c.IsInstalled).ToList();
            foreach (string id in configuredClients.Keys.Union(savedEntries.Keys).Except(installed.Select(c => c.Id)).ToList())
                RequireConfigurationReview(id);
            foreach (var c in installed)
            {
                string registrationRoot = null,
                    registrationError = null;
                bool unavailable =
                    c is ClaudeCliMcpConfigurator
                    && !ClaudeCliMcpConfigurator.TryLocalRegistrationRoot(
                        ClaudeCliMcpConfigurator.GetClientProjectDir(),
                        out registrationRoot,
                        out registrationError
                    );
                if (unavailable && configuredClients.ContainsKey(c.Id))
                    RequireConfigurationReview(c.Id);
                bool configured = !unavailable && IsConfiguredForCurrentTarget(c);
                bool needsStdioSwitch = configured && useHttpTransport() && ClientConfigurationService.RequiresStdioBridge(c.SupportedTransports);
                stdioBridgeSwitchPending |= needsStdioSwitch;
                bool blocked = unavailable || inspectionRequiredClients.Contains(c.Id);
                var row = new VisualElement();
                row.AddToClassList("setup-client-row");
                var toggle = new Toggle(c.DisplayName)
                {
                    value = c.SupportsAutoConfigure && !configured && !blocked && (!clientSelections.TryGetValue(c.Id, out bool selected) || selected),
                    tooltip = c.GetConfigPath(),
                };
                toggle.SetEnabled(c.SupportsAutoConfigure && !configured && !blocked && !configurationInProgress);
                toggle.RegisterValueChangedCallback(evt =>
                {
                    clientSelections[c.Id] = evt.newValue;
                    UpdateClientActions();
                });
                clientToggles.Add((c, toggle));
                row.Add(toggle);
                if (c is Clients.Configurators.CodexConfigurator || c is ClaudeCliMcpConfigurator)
                {
                    bool claude = c is ClaudeCliMcpConfigurator;
                    string description = claude
                        ? registrationError ?? ("Local registration directory (shared by projects in this repository): " + registrationRoot)
                        : "Configuration destination: " + c.GetConfigPath();
                    if (claude && ClaudeCliMcpConfigurator.HasUnscopedDirectoryPreference)
                        description += "\nTo use a previous global directory, select it for this project in Client Configuration.";
                    var destination = new Label(description)
                    {
                        name = claude ? "claude-registration-directory" : "codex-config-destination",
                        enableRichText = false,
                    };
                    destination.AddToClassList("help-text");
                    row.Add(destination);
                }
                string instructions =
                    configured && c is CodexMcpConfigurator && codexSupport != null ? CheckingCodex
                    : configured ? "Configured for the current settings."
                    : c.SupportsAutoConfigure
                        ? clientResults.TryGetValue(c.Id, out string message) ? message
                            : ""
                    : "Manual setup required.\n" + string.Join("\n", c.GetInstallationSteps() ?? Array.Empty<string>());
                if (needsStdioSwitch)
                    instructions += " Switch to stdio and connect using connection controls when ready.";
                var result = new Label(instructions) { name = "client-configuration-result", enableRichText = false };
                result.AddToClassList("help-text");
                result.EnableInClassList("hidden", string.IsNullOrEmpty(instructions));
                row.Add(result);
                clientResultLabels[c.Id] = result;
                clientsList.Add(row);
            }
            openConnectionControlsButton.EnableInClassList("hidden", localServerRequiredClients.Count == 0 && !stdioBridgeSwitchPending);
            if (clientToggles.Count == 0)
            {
                var empty = new Label("No supported MCP clients detected.");
                empty.AddToClassList("help-text");
                clientsList.Add(empty);
            }
            UpdateClientActions();
        }

        private bool IsSelectedClient(IMcpClientConfigurator client, Toggle toggle) =>
            client.SupportsAutoConfigure
            && toggle.enabledSelf
            && toggle.value
            && !configuredClients.ContainsKey(client.Id)
            && !inspectionRequiredClients.Contains(client.Id);

        private void UpdateClientActions()
        {
            int selected = clientToggles.Count(item => IsSelectedClient(item.client, item.toggle));
            configureSelectedButton.text = configurationInProgress
                ? "Configuring..."
                : $"{(retrySelectedClients ? "Retry selected" : "Configure selected")} ({selected})";
            bool canConfigure = !configurationInProgress && selected > 0;
            configureSelectedButton.SetEnabled(canConfigure);
            configureSelectedButton.EnableInClassList("primary-button", canConfigure);
            backButton.SetEnabled(!configurationInProgress);
            openConnectionControlsButton.SetEnabled(!configurationInProgress);
            skipClientsButton.SetEnabled(!configurationInProgress);
        }

        private static ConfigurationContext CaptureConfigurationContext(IMcpClientConfigurator client)
        {
            var transport = HttpEndpointUtility.GetCurrentServerTransport();
            var claude = client is ClaudeCliMcpConfigurator;
            if (!claude)
                transport = ClientConfigurationService.ResolveConfigurationTransport(client.SupportedTransports, transport);
            if (transport is ConfiguredTransport.Http or ConfiguredTransport.HttpRemote)
                transport = HttpEndpointUtility.IsRemoteScope() ? ConfiguredTransport.HttpRemote : ConfiguredTransport.Http;
            // Comparing a saved destination is a passive read. The actual writer validates the
            // endpoint and owns any policy rejection, including a blank or disallowed remote URL.
            return new ConfigurationContext(
                transport,
                transport switch
                {
                    ConfiguredTransport.Http => HttpEndpointUtility.GetLocalBaseUrl(),
                    ConfiguredTransport.HttpRemote => HttpEndpointUtility.GetRemoteBaseUrl(),
                    _ => null,
                },
                claude ? ClaudeCliMcpConfigurator.GetUserConfigPath() : client.GetConfigPath(),
                claude,
                StdioHttpProxy.Capture(client.DisplayName)
            );
        }

        private static bool ConfigurationContextMatches(IMcpClientConfigurator client, ConfigurationContext captured)
        {
            try
            {
                return captured.Matches(CaptureConfigurationContext(client));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void RequireConfigurationReview(string id)
        {
            configuredClients.Remove(id);
            savedEntries.Remove(id);
            changedConfigurations.Add(id);
            clientSelections[id] = false;
            clientResults[id] = "The saved configuration changed or could not be verified. Review it and select this client again before overwriting.";
        }

        // Keep the previous file witness across automatic endpoint, launch and
        // token renewals. Recheck even when another client held up the queue.
        private bool SavedEntryIsCurrent(IMcpClientConfigurator client)
        {
            if (!savedEntries.TryGetValue(client.Id, out var saved))
                return true;
            try
            {
                if (
                    client.IsInstalled
                    && (client.GetConfigPath() != saved.path || ClientConfigurationChangeService.SetupEntryFingerprint(client) == saved.fingerprint)
                )
                    return true;
            }
            catch (Exception) { /* Require inspection of an unreadable entry. */ }
            RequireConfigurationReview(client.Id);
            return false;
        }

        private bool IsConfiguredForCurrentTarget(IMcpClientConfigurator client)
        {
            if (!SavedEntryIsCurrent(client) || !configuredClients.TryGetValue(client.Id, out var completed))
                return false;
            if (ConfigurationContextMatches(client, completed))
            {
                try
                {
                    if (client is CodexMcpConfigurator && completed.Transport == ConfiguredTransport.Http)
                    {
                        codexSupport ??= checkCodexSupport();
                        if (codexSupport != null)
                        {
                            EditorApplication.update -= PollCodexSupport;
                            EditorApplication.update += PollCodexSupport;
                            return true;
                        }
                    }
                    if (client is ClaudeCliMcpConfigurator cli && StdioHttpProxy.Enabled(StdioHttpProxy.Code))
                    {
                        // The CLI file is shared with other projects. Verify the selected local
                        // entry again without fingerprinting the entire configuration.
                        if (cli.CheckStatus(attemptAutoRewrite: false) == McpStatus.Configured && cli.ShouldUnregister)
                            return true;
                        RequireConfigurationReview(client.Id);
                        return false;
                    }
                    if (client is ClaudeCliMcpConfigurator || ClientConfigurationService.IsConfigurationComplete(client.CheckStatus(attemptAutoRewrite: false)))
                        return true;
                    // A local static token can rotate without changing the entry on disk.
                    if (completed.Transport != ConfiguredTransport.Http || !savedEntries.ContainsKey(client.Id))
                    {
                        RequireConfigurationReview(client.Id);
                        return false;
                    }
                }
                catch (Exception)
                {
                    RequireConfigurationReview(client.Id);
                    return false;
                }
            }

            configuredClients.Remove(client.Id);
            changedConfigurations.Add(client.Id);
            clientSelections[client.Id] = true;
            clientResults[client.Id] = "Configuration settings changed. Configure this client again for the current settings.";
            return false;
        }

        private void PollCodexSupport()
        {
            if (codexSupport == null || !codexSupport.IsCompleted || configurationInProgress)
                return;
            EditorApplication.update -= PollCodexSupport;
            var completed = codexSupport;
            codexSupport = null;
            bool finish = finishAfterSupportCheck;
            finishAfterSupportCheck = false;
            if (configurationLifetime.IsCancellationRequested)
                return;
            if (completed.IsFaulted || completed.IsCanceled)
            {
                _ = completed.Exception;
                foreach (var client in clientToggles.Where(item => item.client is CodexMcpConfigurator))
                    RequireConfigurationReview(client.client.Id);
            }
            // This reads the saved entry and destination again after the asynchronous probe.
            PopulateClientsList();
            if (finish && codexSupport != null)
                finishAfterSupportCheck = true;
            else if (finish && changedConfigurations.Count == 0 && inspectionRequiredClients.Count == 0 && !stdioBridgeSwitchPending)
                CompleteSetup();
            else if (finish)
                clientsResult.text = "Review client settings before finishing setup.";
        }

        private void OnSkipClientsClicked() => CompleteSetup();

        private void OnOpenConnectionControlsClicked()
        {
            if (!configurationInProgress && (localServerRequiredClients.Count > 0 || stdioBridgeSwitchPending))
                openConnectionControls();
        }

        private void CompleteSetup()
        {
            if (finishSetup != null)
                finishSetup();
            else
            {
                Setup.SetupWindowService.MarkSetupCompleted();
                Close();
            }
        }

        private void RejectQueuedConfiguration(IMcpClientConfigurator client)
        {
            configurationFailure++;
            clientSelections[client.Id] = true;
            clientResults[client.Id] = "Configuration settings changed or could not be verified. Review the selected destination and submit again.";
        }

        private void OnConfigureSelectedClicked()
        {
            if (configurationInProgress || configurationLifetime.IsCancellationRequested)
                return;
            finishAfterSupportCheck = false;
            PopulateClientsList();
            configurationSuccess = configurationFailure = 0;
            configurationQueue.Clear();
            foreach (var (client, toggle) in clientToggles)
            {
                if (IsSelectedClient(client, toggle))
                {
                    try
                    {
                        configurationQueue.Enqueue((client, CaptureConfigurationContext(client)));
                    }
                    catch (Exception)
                    {
                        RejectQueuedConfiguration(client);
                    }
                }
            }
            configurationInProgress = true;
            foreach (var (_, toggle) in clientToggles)
                toggle.SetEnabled(false);
            UpdateClientActions();
            EditorApplication.update -= PollClientConfiguration;
            EditorApplication.update += PollClientConfiguration;
            PollClientConfiguration();
        }

        // Polling owns all UI changes on the Editor thread. Background work owns only
        // a captured operation client, never the registry's shared mutable client.
        private void PollClientConfiguration()
        {
            if (!configurationInProgress || configurationLifetime.IsCancellationRequested)
                return;
            while (true)
            {
                if (configurationTask != null)
                {
                    if (!configurationTask.IsCompleted)
                        return;
                    string result;
                    localServerRequiredClients.Remove(configuringClient.Id);
                    bool retry = true;
                    bool contextCurrent =
                        !configuringContext.HasValue
                        || ((configurationContextIsCurrent?.Invoke() ?? true) && ConfigurationContextMatches(configuringClient, configuringContext.Value));
                    if (
                        contextCurrent
                        && configurationTask.Status == TaskStatus.RanToCompletion
                        && configurationTask.Result is ClaudeCliMcpConfigurator operation
                    )
                    {
                        try
                        {
                            if (!operation.TryCompleteConfigurationOwnership())
                                throw new InvalidOperationException();
                        }
                        catch (Exception)
                        {
                            configurationTask = Task.FromException<IMcpClientConfigurator>(
                                new ClaudeCliMcpConfigurator.ConfigurationFailureException(
                                    "Configuration was written but its final state could not be verified. Inspect the selected local registration before retrying.",
                                    false
                                )
                            );
                        }
                    }
                    if (
                        contextCurrent
                        && configurationTask.Status == TaskStatus.RanToCompletion
                        && ClientConfigurationService.IsConfigurationComplete(configurationTask.Result.Status)
                    )
                    {
                        retry = false;
                        try
                        {
                            var fingerprint = ClientConfigurationChangeService.SetupEntryFingerprint(configuringClient);
                            if (fingerprint != null)
                                savedEntries[configuringClient.Id] = (configuringContext.Value.Destination, fingerprint);
                            configuredClients[configuringClient.Id] = configuringContext.Value;
                            configurationSuccess++;
                            changedConfigurations.Remove(configuringClient.Id);
                            result = string.Empty;
                        }
                        catch (Exception)
                        {
                            configurationFailure++;
                            RequireConfigurationReview(configuringClient.Id);
                            result = clientResults[configuringClient.Id];
                        }
                    }
                    else
                    {
                        configurationFailure++;
                        var error = configurationTask.Exception?.GetBaseException();
                        if (error is SavedEntryChangedException)
                        {
                            retry = false;
                            result = clientResults[configuringClient.Id];
                        }
                        else if (!contextCurrent)
                        {
                            retry = false;
                            result =
                                "Configuration settings changed while the operation was running. Wait for any CLI process to stop, then inspect the captured project's local registration before retrying.";
                        }
                        else if (McpConfigurationHelper.FindRecovery(configurationTask.Exception) is { } retained)
                        {
                            retry = false;
                            result = retained.Message;
                        }
                        else if (error is ClaudeCliMcpConfigurator.ConfigurationFailureException recovery)
                        {
                            retry = recovery.CanRetry;
                            result = recovery.Message;
                        }
                        else if (error is TimeoutException || configurationTask.IsCanceled)
                        {
                            retry = false;
                            result =
                                "Configuration outcome is uncertain. Wait for any CLI process to stop, then inspect the selected local registration before retrying.";
                        }
                        else if (
                            error is McpConfigurationHelper.ConfigurationAuthenticationUnavailableException
                            || configurationTask.Status == TaskStatus.RanToCompletion
                                && configurationTask.Result is JsonFileMcpConfigurator json
                                && json.RequiresLocalServer
                        )
                        {
                            // Only this recognized diagnosis is safe to display. File, process,
                            // endpoint and arbitrary exception details stay out of Setup.
                            localServerRequiredClients.Add(configuringClient.Id);
                            result =
                                JsonFileMcpConfigurator.LocalServerRequiredReason + " Open connection controls, click Start Server, then retry this client.";
                        }
                        else if (error is AssetPathUtility.UvxUnavailableException)
                            result = error.Message;
                        else
                            result = "Configuration failed or validation is incomplete. Check client instructions, installation and permissions, then retry.";
                        if (!retry && error is not SavedEntryChangedException)
                        {
                            inspectionRequiredClients.Add(configuringClient.Id);
                            result += " After inspection, reopen Setup to start a new attempt.";
                        }
                    }
                    clientSelections[configuringClient.Id] = retry;
                    clientResults[configuringClient.Id] = result;
                    configurationTask = null;
                    configuringClient = null;
                    configurationContextIsCurrent = null;
                }
                if (configurationQueue.Count == 0)
                    break;
                var queued = configurationQueue.Dequeue();
                if (!SavedEntryIsCurrent(queued.client))
                {
                    configurationFailure++;
                    continue;
                }
                if (!ConfigurationContextMatches(queued.client, queued.context))
                {
                    RejectQueuedConfiguration(queued.client);
                    continue;
                }
                configuringClient = queued.client;
                configuringContext = queued.context;
                clientsResult.text = "Configuring " + configuringClient.DisplayName + "...";
                try
                {
                    configurationTask =
                        configureClientAsync != null
                            ? configureClientAsync(configuringClient, configurationLifetime.Token)
                            : BeginClientConfiguration(configuringClient, configurationLifetime.Token);
                    if (configurationTask == null)
                        throw new InvalidOperationException();
                }
                catch (Exception error)
                {
                    configurationTask = Task.FromException<IMcpClientConfigurator>(error);
                }
            }
            configurationInProgress = false;
            retrySelectedClients = false;
            EditorApplication.update -= PollClientConfiguration;
            int completedBeforeRefresh = configuredClients.Count;
            PopulateClientsList();
            skipClientsButton.SetEnabled(true);
            clientsResult.text = configurationSuccess + " configured, " + configurationFailure + " failed in this attempt. ";
            if (configuredClients.Count < completedBeforeRefresh || changedConfigurations.Count > 0)
            {
                clientsResult.text += "Settings changed. Review and configure the selected clients again.";
                return;
            }
            if (configurationFailure > 0)
            {
                clientsResult.text +=
                    inspectionRequiredClients.Count > 0
                        ? "Some outcomes require inspection before another attempt. Review each result; choose Skip to finish without them."
                        : "Failed selections are kept. Retry them or choose Skip to finish without them.";
                retrySelectedClients = true;
                UpdateClientActions();
                return;
            }
            if (configurationSuccess == 0)
            {
                clientsResult.text = "Select a client to configure, or choose Skip to finish.";
                return;
            }
            if (stdioBridgeSwitchPending && useHttpTransport())
            {
                clientsResult.text += "Open connection controls to switch to stdio and connect, or choose Skip to finish later.";
                return;
            }
            if (codexSupport != null)
            {
                finishAfterSupportCheck = true;
                clientsResult.text = CheckingCodex;
                return;
            }
            CompleteSetup();
        }

        private sealed class SavedEntryChangedException : InvalidOperationException { }

        private async Task<IMcpClientConfigurator> BeginClientConfiguration(IMcpClientConfigurator client, CancellationToken token)
        {
            if (client is ClaudeCliMcpConfigurator claude)
                return await ConfigureCapturedClaudeAsync(claude, token);
            if (client is CodexMcpConfigurator && CodexHttpAuth.RequiresProbe && useHttpTransport() && !HttpEndpointUtility.IsRemoteScope())
            {
                var context = CaptureConfigurationContext(client);
                await CodexHttpAuth.EnsureCapabilityAsync();
                token.ThrowIfCancellationRequested();
                if (!ConfigurationContextMatches(client, context))
                    throw new InvalidOperationException("The destination changed while checking Codex support.");
                if (!SavedEntryIsCurrent(client))
                    throw new SavedEntryChangedException();
            }
            configureClient(client);
            return client;
        }

        private async Task<IMcpClientConfigurator> ConfigureCapturedClaudeAsync(ClaudeCliMcpConfigurator client, CancellationToken token)
        {
            // Capture Editor APIs and preferences before yielding, following the main
            // client section's operation-local/captured-values configuration pattern.
            string project = ClaudeCliMcpConfigurator.GetClientProjectDir();
            string executable = MCPServiceLocator.Paths.GetClaudeCliPath();
            string userConfig = ClaudeCliMcpConfigurator.GetUserConfigPath();
            var proxy = StdioHttpProxy.Capture(StdioHttpProxy.Code);
            var operation = client.CreateOperationClient(userConfig, proxy);
            bool http = EditorConfigurationCache.Instance.UseHttpTransport;
            var connection = http ? HttpEndpointUtility.CaptureConnectionSettings() : null;
            var transport = HttpEndpointUtility.GetCurrentServerTransport();
            string profile = http ? null : StartupToolProfile.Selection;
            bool refresh = !http && AssetPathUtility.ShouldForceUvxRefresh();
            string uvx = null,
                source = null,
                package = null,
                flags = null;
            configurationContextIsCurrent = () =>
            {
                try
                {
                    var currentConnection = http ? HttpEndpointUtility.CaptureConnectionSettings() : null;
                    if (!http)
                    {
                        var (currentUvx, currentSource, currentPackage) = AssetPathUtility.GetUvxCommandParts();
                        if (uvx != currentUvx || source != currentSource || package != currentPackage)
                            return false;
                    }
                    return project == ClaudeCliMcpConfigurator.GetClientProjectDir()
                        && executable == MCPServiceLocator.Paths.GetClaudeCliPath()
                        && userConfig == ClaudeCliMcpConfigurator.GetUserConfigPath()
                        && JToken.DeepEquals(proxy, StdioHttpProxy.Capture(StdioHttpProxy.Code))
                        && http == EditorConfigurationCache.Instance.UseHttpTransport
                        && transport == HttpEndpointUtility.GetCurrentServerTransport()
                        && (
                            http
                                ? connection.McpRpcUrl == currentConnection.McpRpcUrl && connection.ApiKey == currentConnection.ApiKey
                                : profile == StartupToolProfile.Selection && refresh == AssetPathUtility.ShouldForceUvxRefresh()
                        );
                }
                catch
                {
                    return false;
                }
            };
            string prepend =
                Application.platform == RuntimePlatform.OSXEditor ? "/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin"
                : Application.platform == RuntimePlatform.LinuxEditor ? "/usr/local/bin:/usr/bin:/bin"
                : null;
            string executableDirectory = string.IsNullOrEmpty(executable) ? null : Path.GetDirectoryName(executable);
            if (!string.IsNullOrEmpty(executableDirectory))
                prepend = string.IsNullOrEmpty(prepend) ? executableDirectory : executableDirectory + ":" + prepend;
            IList<string> fromArguments = null;
            if (!http)
            {
                (uvx, source, package) = AssetPathUtility.GetUvxCommandParts();
                fromArguments = AssetPathUtility.GetBetaServerFromArgsList();
                flags = await AssetPathUtility.GetUvxDevFlagsAsync(uvx, source, refresh, token);
            }
            token.ThrowIfCancellationRequested();
            if (!configurationContextIsCurrent())
                throw new OperationCanceledException();
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                operation.ConfigureWithCapturedValues(
                    project,
                    executable,
                    prepend,
                    http,
                    connection?.McpRpcUrl,
                    uvx,
                    null,
                    package,
                    flags,
                    connection?.Remote == true ? connection.ApiKey : null,
                    transport,
                    false,
                    profile,
                    fromArguments
                );
            });
            return operation;
        }

        private void OnOpenPythonInstallClicked()
        {
            var (pythonUrl, _) = DependencyManager.GetInstallationUrls();
            Application.OpenURL(pythonUrl);
        }

        private void OnOpenUvInstallClicked()
        {
            var (_, uvUrl) = DependencyManager.GetInstallationUrls();
            Application.OpenURL(uvUrl);
        }

        private void OnInstallUvClicked()
        {
            if (UvInstaller.Pending != null)
            {
                WatchUvInstall();
                return;
            }

            bool proceed = EditorUtility.DisplayDialog(
                "Install UV",
                "This will download and run the official uv installer:\n\n" + UvInstaller.DescribeCommand() + "\n\nContinue?",
                "Install",
                "Cancel"
            );
            if (!proceed)
                return;

            UvInstaller.TryStart(() => Task.Run(() => UvInstaller.Run()));
            WatchUvInstall();
        }

        private void WatchUvInstall()
        {
            EditorApplication.update -= PollUvInstall;
            EditorApplication.update += PollUvInstall;
            UpdateUI();
        }

        private void PollUvInstall()
        {
            // OnEnable can run before CreateGUI. OnDisable always removes this callback.
            if (installUvButton == null || installUvButton.panel == null)
                return;
            if (UvInstaller.Pending == null)
            {
                EditorApplication.update -= PollUvInstall;
                UpdateUI();
                return;
            }
            if (!UvInstaller.TryTakeResult(out var result))
                return;

            EditorApplication.update -= PollUvInstall;
            UpdateUI();

            if (result.Success)
            {
                QueuePostInstallCheck();
            }
            else
            {
                EditorUtility.DisplayDialog(
                    "Install UV Failed",
                    "The installer did not complete successfully. You can install uv manually via \"uv Downloads\".\n\n" + result.Output,
                    "OK"
                );
            }
        }

        private void QueuePostInstallCheck()
        {
            if (_dependencyTask != null)
                _postInstallCheckPending = true;
            else
                BeginDependencyCheck(true);
        }

        protected void OnDisable()
        {
            EditorApplication.update -= PollCodexSupport;
            codexSupport = null;
            finishAfterSupportCheck = false;
            configurationLifetime.Cancel();
            if (configuringClient != null)
            {
                inspectionRequiredClients.Add(configuringClient.Id);
                clientSelections[configuringClient.Id] = false;
                clientResults[configuringClient.Id] =
                    "Configuration was interrupted. Wait for any CLI process to stop, then inspect the selected local registration. After inspection, reopen Setup to start a new attempt.";
            }
            configurationQueue.Clear();
            configurationInProgress = false;
            EditorApplication.update -= PollClientConfiguration;
            // Observe faults without accessing a disposed window or publishing late UI state.
            if (configurationTask != null)
                _ = configurationTask.ContinueWith(
                    task =>
                    {
                        _ = task.Exception;
                    },
                    TaskContinuationOptions.OnlyOnFaulted
                );
            configurationTask = null;
            configuringClient = null;
            configurationContextIsCurrent = null;
            EditorApplication.update -= PollUvInstall;
            EditorApplication.update -= PollDependencies;
            EditorApplication.delayCall -= BeginInitialDependencyCheck;
        }

        private void UpdateUI()
        {
            if (statusMessage == null || installationSection == null || doneButton == null)
                return;
            bool checking = _dependencyTask != null;
            refreshButton?.SetEnabled(!checking);
            doneButton.SetEnabled(!checking);
            statusMessage.RemoveFromClassList("status-success");
            statusMessage.RemoveFromClassList("status-warning");
            statusMessage.RemoveFromClassList("status-error");
            installationSection.RemoveFromClassList("visible");
            if (installationInstructions != null)
                installationInstructions.text = "";
            openPythonLinkButton?.AddToClassList("hidden");
            openUvLinkButton?.AddToClassList("hidden");
            installUvButton?.AddToClassList("hidden");
            dependencyCheckError?.AddToClassList("hidden");
            if (dependencyCheckError != null)
                dependencyCheckError.text = "";
            ResetDependencyStatus(pythonIndicator, pythonVersion, pythonDetails);
            ResetDependencyStatus(uvIndicator, uvVersion, uvDetails);
            ResetDependencyStatus(gitIndicator, gitVersion, gitDetails);
            if (refreshButton != null)
                refreshButton.text = "Refresh";
            doneButton.text = "Close";
            doneButton.RemoveFromClassList("primary-button");
            bool installingUv = UvInstaller.Pending != null;
            if (installUvButton != null)
            {
                installUvButton.SetEnabled(!installingUv);
                installUvButton.EnableInClassList("primary-button", !installingUv);
                installUvButton.text = installingUv ? "Installing UV…" : "Install uv";
            }
            if (installingUv)
            {
                statusMessage.text = "Installing uv… this can take a moment.";
                statusMessage.AddToClassList("status-warning");
                installationSection.AddToClassList("visible");
                installUvButton?.RemoveFromClassList("hidden");
                return;
            }
            if (checking)
            {
                statusMessage.text = "Checking dependencies...";
                return;
            }
            if (_dependencyCheckError != null)
            {
                statusMessage.text = "Dependency check failed";
                statusMessage.AddToClassList("status-error");
                if (dependencyCheckError != null)
                {
                    dependencyCheckError.text = _dependencyCheckError + " Retry to check requirements again.";
                    dependencyCheckError.RemoveFromClassList("hidden");
                }
                if (refreshButton != null)
                    refreshButton.text = "Retry";
                return;
            }
            if (_dependencyResult == null)
            {
                statusMessage.text = "Requirements have not been checked. Refresh to check them.";
                return;
            }

            // Update Python status
            var pythonDep = _dependencyResult.Dependencies.Find(d => d?.Name == "Python");
            if (pythonDep != null)
            {
                UpdateDependencyStatus(pythonIndicator, pythonVersion, pythonDetails, pythonDep);
            }

            // Update uv status
            var uvDep = _dependencyResult.Dependencies.Find(d => d?.Name == "uv Package Manager");
            if (uvDep != null)
            {
                UpdateDependencyStatus(uvIndicator, uvVersion, uvDetails, uvDep);
            }

            // Update git status (optional dependency: never blocks readiness)
            var gitDep = _dependencyResult.Dependencies.Find(d => d?.Name == "Git");
            if (gitDep != null)
            {
                UpdateDependencyStatus(gitIndicator, gitVersion, gitDetails, gitDep);
            }

            // Update overall status
            bool requiredMissing = _dependencyResult.Dependencies.Exists(d => d != null && d.IsRequired && !d.IsAvailable);
            if (_dependencyResult.IsSystemReady && !requiredMissing)
            {
                statusMessage.text = "System requirements met";
                statusMessage.RemoveFromClassList("status-warning");
                statusMessage.AddToClassList("status-success");
                installationSection.RemoveFromClassList("visible");
                doneButton.text = "Next";
                doneButton.AddToClassList("primary-button");
            }
            else
            {
                statusMessage.text = "Required dependencies missing";
                statusMessage.RemoveFromClassList("status-success");
                statusMessage.AddToClassList("status-warning");
                installationSection.AddToClassList("visible");
                doneButton.text = "Close";
                bool pythonMissing = pythonDep != null && !pythonDep.IsAvailable;
                bool uvMissing = uvDep != null && !uvDep.IsAvailable;
                openPythonLinkButton?.EnableInClassList("hidden", !pythonMissing);
                openUvLinkButton?.EnableInClassList("hidden", !uvMissing);
                installUvButton?.EnableInClassList("hidden", !uvMissing || !UvInstaller.IsSupported);
                var instructions = new List<string>();
                if (pythonMissing)
                    instructions.Add("Install Python 3.11+ using Python Downloads.");
                if (uvMissing)
                    instructions.Add(UvInstaller.IsSupported ? "Install uv using Install uv or uv Downloads." : "Install uv using uv Downloads.");
                instructions.Add("Refresh after installation to check requirements again.");
                if (installationInstructions != null)
                    installationInstructions.text = string.Join("\n", instructions);
            }
        }

        private static void ResetDependencyStatus(VisualElement indicator, Label versionLabel, Label detailsLabel)
        {
            indicator?.RemoveFromClassList("valid");
            indicator?.RemoveFromClassList("invalid");
            if (versionLabel != null)
                versionLabel.text = "Not checked";
            if (detailsLabel != null)
            {
                detailsLabel.text = "";
                detailsLabel.RemoveFromClassList("status-error");
            }
        }

        internal static void UpdateDependencyStatus(VisualElement indicator, Label versionLabel, Label detailsLabel, DependencyStatus dep)
        {
            if (indicator == null || versionLabel == null || detailsLabel == null)
                return;
            if (dep.IsAvailable)
            {
                indicator.RemoveFromClassList("invalid");
                indicator.AddToClassList("valid");
                versionLabel.text = $"v{dep.Version}";
                detailsLabel.text = dep.Details ?? "Available";
                detailsLabel.RemoveFromClassList("status-error");
            }
            else if (dep.IsRequired)
            {
                indicator.RemoveFromClassList("valid");
                indicator.AddToClassList("invalid");
                versionLabel.text = "Not Found";
                detailsLabel.text = dep.ErrorMessage ?? "Not available";
                detailsLabel.AddToClassList("status-error");
            }
            else
            {
                // A missing optional dependency is information, not a blocker. Drop both state
                // classes so the dot keeps the neutral grey of .status-indicator-small instead of
                // the red .invalid reserved for required ones, and say what it is for.
                indicator.RemoveFromClassList("valid");
                indicator.RemoveFromClassList("invalid");
                versionLabel.text = "Not Found";
                detailsLabel.text = dep.Details ?? dep.ErrorMessage ?? "Not available";
                detailsLabel.RemoveFromClassList("status-error");
            }
        }
    }
}
