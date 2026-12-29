using System;
using System.IO;
using System.Runtime.InteropServices;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows.Components.Advanced
{
    /// <summary>
    /// Controller for the Advanced Settings section.
    /// Handles path overrides, server source configuration, dev mode, and package deployment.
    /// </summary>
    public class McpAdvancedSection
    {
        // UI Elements
        private Button diagnosticsButton;
        private TextField uvxPathOverride;
        private Button browseUvxButton;
        private Button clearUvxButton;
        private VisualElement uvxPathStatus;
        private TextField gitUrlOverride;
        private bool serverSourceDraftDirty;
        private Func<string> readServerSource = () => EditorPrefs.GetString(EditorPrefKeys.GitUrlOverride, "");
        private Action<string> writeServerSource = value =>
        {
            if (string.IsNullOrEmpty(value))
                EditorPrefs.DeleteKey(EditorPrefKeys.GitUrlOverride);
            else
                EditorPrefs.SetString(EditorPrefKeys.GitUrlOverride, value);
        };
        private Button browseGitUrlButton;
        private Button clearGitUrlButton;
        private Toggle autoStartOnLoadToggle;
        private Toggle projectReconnectToggle;
        private Toggle debugLogsToggle;
        private Toggle logRecordToggle;
        private Toggle devModeForceRefreshToggle;
        private Toggle allowLanHttpBindToggle;
        private Toggle allowInsecureRemoteHttpToggle;
        private TextField screenshotsFolderOverride;
        private Button browseScreenshotsFolderButton;
        private Button clearScreenshotsFolderButton;
        private TextField deploySourcePath;
        private bool deploymentDraftDirty;
        private Button browseDeploySourceButton;
        private Button clearDeploySourceButton;
        private Button deployButton;
        private Button deployRestoreButton;
        private Label deployTargetLabel;
        private Label deployBackupLabel;
        private Label deployStatusLabel;
        private VisualElement healthIndicator;
        private Label healthStatus;
        private Label healthContext;
        private Button testConnectionButton;
        private int uvxValidationGeneration;
        private string uvxValidationIdentity;
        private IPathResolverService uvxValidationService;
        private DateTime uvxValidationStarted;
        private bool uvxValidationSucceeded;
        private IVisualElementScheduledItem uvxValidationPoll;

        // Events
        public event Action OnGitUrlChanged;
        public event Action OnHttpServerCommandUpdateRequested;
        public event Action OnTestConnectionRequested;
        public event Action OnDiagnosticsRequested;
        public event Action OnPackageDeployed;

        public VisualElement Root { get; private set; }

        public McpAdvancedSection(VisualElement root)
        {
            Root = root;
            CacheUIElements();
            InitializeUI();
            RegisterCallbacks();
        }

        private void CacheUIElements()
        {
            diagnosticsButton = Root.Q<Button>("diagnostics-open");
            uvxPathOverride = Root.Q<TextField>("uv-path-override");
            browseUvxButton = Root.Q<Button>("browse-uv-button");
            clearUvxButton = Root.Q<Button>("clear-uv-button");
            uvxPathStatus = Root.Q<VisualElement>("uv-path-status");
            gitUrlOverride = Root.Q<TextField>("git-url-override");
            browseGitUrlButton = Root.Q<Button>("browse-git-url-button");
            clearGitUrlButton = Root.Q<Button>("clear-git-url-button");
            autoStartOnLoadToggle = Root.Q<Toggle>("auto-start-on-load-toggle");
            projectReconnectToggle = Root.Q<Toggle>("project-reconnect-toggle");
            debugLogsToggle = Root.Q<Toggle>("debug-logs-toggle");
            logRecordToggle = Root.Q<Toggle>("log-record-toggle");
            devModeForceRefreshToggle = Root.Q<Toggle>("dev-mode-force-refresh-toggle");
            allowLanHttpBindToggle = Root.Q<Toggle>("allow-lan-http-bind-toggle");
            allowInsecureRemoteHttpToggle = Root.Q<Toggle>("allow-insecure-remote-http-toggle");
            screenshotsFolderOverride = Root.Q<TextField>("screenshots-folder-override");
            browseScreenshotsFolderButton = Root.Q<Button>("browse-screenshots-folder-button");
            clearScreenshotsFolderButton = Root.Q<Button>("clear-screenshots-folder-button");
            deploySourcePath = Root.Q<TextField>("deploy-source-path");
            browseDeploySourceButton = Root.Q<Button>("browse-deploy-source-button");
            clearDeploySourceButton = Root.Q<Button>("clear-deploy-source-button");
            deployButton = Root.Q<Button>("deploy-button");
            deployRestoreButton = Root.Q<Button>("deploy-restore-button");
            deployTargetLabel = Root.Q<Label>("deploy-target-label");
            deployBackupLabel = Root.Q<Label>("deploy-backup-label");
            deployStatusLabel = Root.Q<Label>("deploy-status-label");
            healthIndicator = Root.Q<VisualElement>("health-indicator");
            healthStatus = Root.Q<Label>("health-status");
            healthContext = Root.Q<Label>("health-context");
            testConnectionButton = Root.Q<Button>("test-connection-button");
        }

        private void RefreshLogRecordTooltip()
        {
            string tooltip =
                "Log execution metadata (tool, status, duration) to Library/MCPForUnity/Logs/mcp.log. "
                + "Parameters and error text are excluded. A full 1024-entry queue drops new records. "
                + McpLogRecord.BufferStatus;
            logRecordToggle.tooltip = tooltip;
            if (logRecordToggle.Q<Label>() is Label label)
                label.tooltip = tooltip;
        }

        private void InitializeUI()
        {
            // Set tooltips for fields
            if (uvxPathOverride != null)
                uvxPathOverride.tooltip = "Override path to uvx executable. Leave empty for auto-detection.";
            if (gitUrlOverride != null)
                gitUrlOverride.tooltip =
                    "Override server source for uvx --from. Leave empty to use the pinned Git source in package.json. Example local dev: /path/to/unity-mcp/Server";
            if (debugLogsToggle != null)
            {
                debugLogsToggle.tooltip = "Enable verbose debug logging to the Unity Console.";
                var debugLabel = debugLogsToggle?.parent?.Q<Label>();
                if (debugLabel != null)
                    debugLabel.tooltip = debugLogsToggle.tooltip;
            }
            if (logRecordToggle != null)
            {
                RefreshLogRecordTooltip();
            }
            if (devModeForceRefreshToggle != null)
            {
                devModeForceRefreshToggle.tooltip =
                    "When enabled, generated uvx commands add '--no-cache --refresh' before launching (slower startup, but avoids stale cached builds while iterating on the Server).";
                var forceRefreshLabel = devModeForceRefreshToggle?.parent?.Q<Label>();
                if (forceRefreshLabel != null)
                    forceRefreshLabel.tooltip = devModeForceRefreshToggle.tooltip;
            }
            if (allowLanHttpBindToggle != null)
            {
                allowLanHttpBindToggle.tooltip =
                    "Allow HTTP Local to bind on all interfaces (0.0.0.0 / ::). Disabled by default because devices on your LAN may reach MCP tools.";
                var lanBindLabel = allowLanHttpBindToggle?.parent?.Q<Label>();
                if (lanBindLabel != null)
                    lanBindLabel.tooltip = allowLanHttpBindToggle.tooltip;
            }
            if (allowInsecureRemoteHttpToggle != null)
            {
                allowInsecureRemoteHttpToggle.tooltip = "Allow HTTP Remote over plaintext http/ws. Disabled by default to require HTTPS/WSS.";
                var insecureRemoteLabel = allowInsecureRemoteHttpToggle?.parent?.Q<Label>();
                if (insecureRemoteLabel != null)
                    insecureRemoteLabel.tooltip = allowInsecureRemoteHttpToggle.tooltip;
            }
            if (testConnectionButton != null)
                testConnectionButton.tooltip = "Test the connection between Unity and the MCP server.";
            if (screenshotsFolderOverride != null)
            {
                screenshotsFolderOverride.tooltip =
                    "Default folder for screenshots from manage_camera / manage_ui. "
                    + "Project-relative (e.g. 'Assets/Screenshots' or 'Captures'). Empty = built-in default (Assets/Screenshots). "
                    + "Per-call 'output_folder' parameters always override this.";
                screenshotsFolderOverride.SetValueWithoutNotify(ScreenshotPreferences.DefaultFolder);
            }
            if (browseScreenshotsFolderButton != null)
                browseScreenshotsFolderButton.tooltip = "Pick a folder inside the project; the path is stored project-relative.";
            if (clearScreenshotsFolderButton != null)
                clearScreenshotsFolderButton.tooltip = "Clear override and use the built-in default (Assets/Screenshots).";
            if (deploySourcePath != null)
                deploySourcePath.tooltip = "Copy a MCPForUnity folder into this project's package location.";

            // Set tooltips for buttons
            if (browseUvxButton != null)
                browseUvxButton.tooltip = "Browse for uvx executable";
            if (clearUvxButton != null)
                clearUvxButton.tooltip = "Clear override and use auto-detection";
            if (browseGitUrlButton != null)
                browseGitUrlButton.tooltip = "Select local server source folder";
            if (clearGitUrlButton != null)
                clearGitUrlButton.tooltip = "Clear override and use the pinned Git source";
            if (browseDeploySourceButton != null)
                browseDeploySourceButton.tooltip = "Select MCPForUnity source folder";
            if (clearDeploySourceButton != null)
                clearDeploySourceButton.tooltip = "Clear deployment source path";
            if (deployButton != null)
                deployButton.tooltip = "Copy MCPForUnity to this project's package location";
            if (deployRestoreButton != null)
                deployRestoreButton.tooltip = "Restore the last backup before deployment";

            if (autoStartOnLoadToggle != null)
            {
                autoStartOnLoadToggle.tooltip =
                    "All projects. May launch a local server or connect to the selected remote server. Overrides project reconnect.";
                var autoStartLabel = autoStartOnLoadToggle.parent?.Q<Label>();
                if (autoStartLabel != null)
                    autoStartLabel.tooltip = autoStartOnLoadToggle.tooltip;
                autoStartOnLoadToggle.SetValueWithoutNotify(EditorPrefs.GetBool(EditorPrefKeys.AutoStartOnLoad, false));
            }

            RefreshProjectReconnect();
            RefreshServerSource();

            bool debugEnabled = EditorPrefs.GetBool(EditorPrefKeys.DebugLogs, false);
            debugLogsToggle.value = debugEnabled;
            McpLog.SetDebugLoggingEnabled(debugEnabled);

            if (logRecordToggle != null)
            {
                logRecordToggle.value = McpLogRecord.IsEnabled;
                RefreshLogRecordTooltip();
            }

            devModeForceRefreshToggle.value = EditorPrefs.GetBool(EditorPrefKeys.DevModeForceServerRefresh, false);
            if (allowLanHttpBindToggle != null)
            {
                allowLanHttpBindToggle.SetValueWithoutNotify(EditorPrefs.GetBool(EditorPrefKeys.AllowLanHttpBind, false));
            }
            if (allowInsecureRemoteHttpToggle != null)
            {
                allowInsecureRemoteHttpToggle.SetValueWithoutNotify(EditorPrefs.GetBool(EditorPrefKeys.AllowInsecureRemoteHttp, false));
            }
            UpdateDeploymentSection();
        }

        private void RefreshProjectReconnect()
        {
            if (projectReconnectToggle == null)
                return;

            bool saved = HttpAutoStartHandler.HasProjectReconnect;
            bool active = HttpAutoStartHandler.ProjectReconnectEnabled;
            projectReconnectToggle.SetValueWithoutNotify(saved);
            projectReconnectToggle.SetEnabled(saved || HttpAutoStartHandler.CanReconnectLocally);
            projectReconnectToggle.text = saved && !active ? "Reconnect to saved server (inactive)" : "Reconnect this project on startup";
            projectReconnectToggle.tooltip =
                saved && !active
                    ? "The transport or local endpoint changed. Clear this setting to forget the previous server."
                    : "Wait for this loopback HTTP server without launching it. Applies only to this project. Global HTTP startup takes precedence.";
        }

        private void RegisterCallbacks()
        {
            browseUvxButton.clicked += OnBrowseUvxClicked;
            clearUvxButton.clicked += OnClearUvxClicked;
            browseGitUrlButton.clicked += OnBrowseGitUrlClicked;

            RegisterServerSourceCallbacks();

            debugLogsToggle.RegisterValueChangedCallback(evt =>
            {
                McpLog.SetDebugLoggingEnabled(evt.newValue);
            });

            if (logRecordToggle != null)
            {
                logRecordToggle.RegisterValueChangedCallback(evt =>
                {
                    McpLogRecord.IsEnabled = evt.newValue;
                });
            }

            if (autoStartOnLoadToggle != null)
            {
                autoStartOnLoadToggle.RegisterValueChangedCallback(evt =>
                {
                    EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, evt.newValue);
                });
            }

            projectReconnectToggle?.RegisterValueChangedCallback(evt =>
            {
                HttpAutoStartHandler.ProjectReconnectEnabled = evt.newValue;
                RefreshProjectReconnect();
            });

            devModeForceRefreshToggle.RegisterValueChangedCallback(evt =>
            {
                EditorPrefs.SetBool(EditorPrefKeys.DevModeForceServerRefresh, evt.newValue);
                OnHttpServerCommandUpdateRequested?.Invoke();
            });

            if (allowLanHttpBindToggle != null)
            {
                allowLanHttpBindToggle.RegisterValueChangedCallback(evt =>
                {
                    EditorPrefs.SetBool(EditorPrefKeys.AllowLanHttpBind, evt.newValue);
                    OnHttpServerCommandUpdateRequested?.Invoke();
                });
            }

            if (allowInsecureRemoteHttpToggle != null)
            {
                allowInsecureRemoteHttpToggle.RegisterValueChangedCallback(evt =>
                {
                    EditorPrefs.SetBool(EditorPrefKeys.AllowInsecureRemoteHttp, evt.newValue);
                    OnHttpServerCommandUpdateRequested?.Invoke();
                });
            }

            deploySourcePath.RegisterValueChangedCallback(_ =>
            {
                deploymentDraftDirty = true;
                SetDeployStatus("Unsaved package source. Apply saves the path; Deploy checks the full package tree.");
            });
            Root.Q<Button>("apply-deploy-source-button").clicked += () => ApplyDeploymentSource();

            if (screenshotsFolderOverride != null)
            {
                screenshotsFolderOverride.RegisterValueChangedCallback(evt =>
                {
                    ScreenshotPreferences.DefaultFolder = evt.newValue;
                });
            }
            if (browseScreenshotsFolderButton != null)
            {
                browseScreenshotsFolderButton.clicked += OnBrowseScreenshotsFolderClicked;
            }
            if (clearScreenshotsFolderButton != null)
            {
                clearScreenshotsFolderButton.clicked += () =>
                {
                    ScreenshotPreferences.DefaultFolder = string.Empty;
                    screenshotsFolderOverride?.SetValueWithoutNotify(string.Empty);
                };
            }

            browseDeploySourceButton.clicked += OnBrowseDeploySourceClicked;
            clearDeploySourceButton.clicked += OnClearDeploySourceClicked;
            deployButton.clicked += OnDeployClicked;
            deployRestoreButton.clicked += OnRestoreBackupClicked;
            testConnectionButton.clicked += () => OnTestConnectionRequested?.Invoke();
            if (diagnosticsButton != null)
                diagnosticsButton.clicked += () => OnDiagnosticsRequested?.Invoke();
        }

        private void RegisterServerSourceCallbacks()
        {
            gitUrlOverride.RegisterValueChangedCallback(_ =>
            {
                serverSourceDraftDirty = true;
                SetServerSourceStatus("Unsaved source. Apply, press Enter or leave the field to save.");
            });
            gitUrlOverride.RegisterCallback<FocusOutEvent>(evt =>
            {
                if (!(evt.relatedTarget is VisualElement next) || !gitUrlOverride.Contains(next))
                    CommitServerSource();
            });
            gitUrlOverride.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                {
                    CommitServerSource();
                    evt.StopPropagation();
                }
            });
            Root.Q<Button>("apply-server-source-button").clicked += () => CommitServerSource();
            clearGitUrlButton.clicked += () =>
            {
                gitUrlOverride.value = "";
                serverSourceDraftDirty = true;
                CommitServerSource();
            };
        }

        private void RefreshServerSource()
        {
            if (!serverSourceDraftDirty)
                gitUrlOverride.SetValueWithoutNotify(readServerSource());
        }

        private bool CommitServerSource()
        {
            if (!serverSourceDraftDirty)
                return true;
            try
            {
                string source = ResolveServerPath(gitUrlOverride.value?.Trim() ?? "");
                writeServerSource(source);
                serverSourceDraftDirty = false;
                gitUrlOverride.SetValueWithoutNotify(source);
                SetServerSourceStatus("");
                OnGitUrlChanged?.Invoke();
                OnHttpServerCommandUpdateRequested?.Invoke();
                return true;
            }
            catch (ArgumentException)
            {
                SetServerSourceStatus("Choose a server folder containing pyproject.toml, its parent folder, or a package source URL.", true);
            }
            catch (Exception)
            {
                SetServerSourceStatus("Could not save the source. Check folder access and try again.", true);
            }
            return false;
        }

        private void SetServerSourceStatus(string message, bool error = false)
        {
            var status = Root.Q<Label>("server-source-status");
            if (status == null)
                return;
            status.text = message;
            status.EnableInClassList("hidden", string.IsNullOrEmpty(message));
            status.EnableInClassList("status-error", error);
            if (error)
            {
                var group = Root.Q<Foldout>("settings-paths");
                if (group != null)
                    group.value = true;
            }
        }

        public void UpdatePathOverrides()
        {
            var pathService = MCPServiceLocator.Paths;

            bool hasOverride = pathService.HasUvxPathOverride;
            string uvxPath = pathService.GetUvxPath();
            bool hasFallback = pathService.HasUvxPathFallback;

            // Determine display text based on override and fallback status
            if (hasOverride)
            {
                if (hasFallback)
                {
                    // Override path invalid, using system fallback
                    string overridePath = EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, string.Empty);
                    uvxPathOverride.SetValueWithoutNotify($"Invalid override path: {overridePath} (fallback to uvx path) {uvxPath}");
                }
                else if (!string.IsNullOrEmpty(uvxPath))
                {
                    // Override path valid
                    uvxPathOverride.SetValueWithoutNotify(uvxPath);
                }
                else
                {
                    // Override set but invalid, no fallback available
                    string overridePath = EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, string.Empty);
                    uvxPathOverride.SetValueWithoutNotify($"Invalid override path: {overridePath}, no uv found");
                }
            }
            else
            {
                uvxPathOverride.SetValueWithoutNotify("uvx (uses PATH)");
            }

            string overrideSnapshot = EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, string.Empty);
            string validationPath = hasOverride ? overrideSnapshot : uvxPath;
            string identity = validationPath + "|" + hasFallback + "|" + Environment.GetEnvironmentVariable("PATH");
            try
            {
                var file = new FileInfo(validationPath);
                identity += file.Exists ? "|" + file.Length + ":" + file.LastWriteTimeUtc.Ticks : "|missing";
            }
            catch
            {
                identity += "|unresolved";
            }
            if (
                identity != uvxValidationIdentity
                || !ReferenceEquals(uvxValidationService, pathService)
                || (!uvxValidationSucceeded && DateTime.UtcNow - uvxValidationStarted > TimeSpan.FromSeconds(30))
            )
            {
                uvxValidationIdentity = identity;
                uvxValidationService = pathService;
                uvxValidationStarted = DateTime.UtcNow;
                uvxValidationSucceeded = false;
                uvxPathStatus.RemoveFromClassList("valid");
                uvxPathStatus.RemoveFromClassList("invalid");
                uvxPathStatus.RemoveFromClassList("warning");
                uvxValidationPoll?.Pause();
                int generation = ++uvxValidationGeneration;
                var validation = pathService.ValidateUvxExecutableAsync(validationPath);
                uvxPathStatus.AddToClassList("warning");
                uvxPathStatus.tooltip = "Checking uv executable...";
                // UITK schedules run on the editor thread; background probes never touch
                // EditorPrefs or visual elements. A newer refresh invalidates this result.
                uvxValidationPoll = Root
                    .schedule.Execute(() =>
                    {
                        if (generation != uvxValidationGeneration || !validation.IsCompleted)
                            return;
                        uvxValidationPoll?.Pause();
                        if (
                            generation != uvxValidationGeneration
                            || !ReferenceEquals(pathService, MCPServiceLocator.Paths)
                            || overrideSnapshot != EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, string.Empty)
                        )
                            return;
                        bool valid = validation.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && validation.Result != null;
                        uvxValidationSucceeded = valid;
                        if (hasOverride && !valid)
                        {
                            string fallback = pathService.GetUvxPath();
                            hasFallback = pathService.HasUvxPathFallback;
                            uvxPathOverride.SetValueWithoutNotify(
                                hasFallback
                                    ? $"Invalid override path: {overrideSnapshot} (fallback to uvx path) {fallback}"
                                    : $"Invalid override path: {overrideSnapshot}, no uv found"
                            );
                        }
                        uvxPathStatus.RemoveFromClassList("warning");
                        uvxPathStatus.AddToClassList(
                            valid ? "valid"
                            : hasFallback ? "warning"
                            : "invalid"
                        );
                        uvxPathStatus.tooltip = valid ? $"uv {validation.Result}" : "uv executable validation failed";
                        if (!valid)
                        {
                            var paths = Root.Q<Foldout>("settings-paths");
                            if (paths != null)
                                paths.value = true;
                        }
                    })
                    .Every(50);
            }

            RefreshProjectReconnect();
            RefreshServerSource();
            if (autoStartOnLoadToggle != null)
                autoStartOnLoadToggle.SetValueWithoutNotify(EditorPrefs.GetBool(EditorPrefKeys.AutoStartOnLoad, false));
            debugLogsToggle.SetValueWithoutNotify(EditorPrefs.GetBool(EditorPrefKeys.DebugLogs, false));
            if (logRecordToggle != null)
            {
                logRecordToggle.SetValueWithoutNotify(McpLogRecord.IsEnabled);
                RefreshLogRecordTooltip();
            }
            devModeForceRefreshToggle.SetValueWithoutNotify(EditorPrefs.GetBool(EditorPrefKeys.DevModeForceServerRefresh, false));
            if (allowLanHttpBindToggle != null)
            {
                allowLanHttpBindToggle.SetValueWithoutNotify(EditorPrefs.GetBool(EditorPrefKeys.AllowLanHttpBind, false));
            }
            if (allowInsecureRemoteHttpToggle != null)
            {
                allowInsecureRemoteHttpToggle.SetValueWithoutNotify(EditorPrefs.GetBool(EditorPrefKeys.AllowInsecureRemoteHttp, false));
            }
            UpdateDeploymentSection();
        }

        private void OnBrowseUvxClicked()
        {
            string suggested = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? "/opt/homebrew/bin"
                : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string picked = EditorUtility.OpenFilePanel("Select uv Executable", suggested, "");
            if (!string.IsNullOrEmpty(picked))
            {
                try
                {
                    MCPServiceLocator.Paths.SetUvxPathOverride(picked);
                    UpdatePathOverrides();
                    McpLog.Info($"uv path override set to: {picked}");
                }
                catch (Exception ex)
                {
                    EditorUtility.DisplayDialog("Invalid Path", ex.Message, "OK");
                }
            }
        }

        private void OnClearUvxClicked()
        {
            MCPServiceLocator.Paths.ClearUvxPathOverride();
            UpdatePathOverrides();
            McpLog.Info("uv path override cleared");
        }

        private void OnBrowseGitUrlClicked()
        {
            string picked = EditorUtility.OpenFolderPanel("Select Server folder (containing pyproject.toml)", string.Empty, string.Empty);
            if (!string.IsNullOrEmpty(picked))
            {
                gitUrlOverride.value = picked;
                serverSourceDraftDirty = true;
                CommitServerSource();
            }
        }

        /// <summary>
        /// Validates and auto-corrects a local server path to ensure it points to the directory
        /// containing pyproject.toml (the Python package root). If the user selects a parent
        /// directory (e.g. the repo root), this checks for a "Server" subdirectory with
        /// pyproject.toml and returns that instead.
        /// </summary>
        private static string ResolveServerPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            string resolved = AssetPathUtility.ResolveLocalServerPath(path);
            if (Path.IsPathFullyQualified(resolved) && !File.Exists(Path.Combine(resolved, "pyproject.toml")))
                throw new ArgumentException("The server folder must contain pyproject.toml.");
            return resolved;
        }

        private void UpdateDeploymentSection()
        {
            var deployService = MCPServiceLocator.Deployment;

            string sourcePath = deployService.GetStoredSourcePath();
            if (!deploymentDraftDirty)
                deploySourcePath.SetValueWithoutNotify(sourcePath ?? string.Empty);

            deployTargetLabel.text = $"Target: {deployService.GetTargetDisplayPath()}";

            string backupPath = deployService.GetLastBackupPath();
            if (deployService.HasBackup())
            {
                // Use forward slashes to avoid backslash escape sequence issues in UI text
                deployBackupLabel.text = $"Last backup: {backupPath?.Replace('\\', '/')}";
            }
            else
            {
                deployBackupLabel.text = "Last backup: none";
            }

            deployRestoreButton?.SetEnabled(deployService.HasBackup());
        }

        private void OnBrowseScreenshotsFolderClicked()
        {
            // Start the picker at the project's Assets/ since that's the most common target.
            string startDir = UnityEngine.Application.dataPath;
            string picked = EditorUtility.OpenFolderPanel("Select Screenshots Folder (inside this project)", startDir, string.Empty);
            if (string.IsNullOrEmpty(picked))
            {
                return;
            }

            string projectRoot = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "..")).Replace('\\', '/');
            string normalizedRoot = projectRoot.EndsWith("/") ? projectRoot : projectRoot + "/";
            string normalizedPicked = picked.Replace('\\', '/');

            if (normalizedPicked.Equals(projectRoot, StringComparison.OrdinalIgnoreCase))
            {
                // Storing "" would wipe the EditorPrefs key (= "unset"), so reject the project
                // root rather than silently revert the override the user just chose.
                EditorUtility.DisplayDialog(
                    "Pick a Subfolder",
                    "Please pick a subfolder of the project (for example 'Assets/Screenshots' or 'Captures'). "
                        + "Selecting the project root would mix screenshots in with your project files.",
                    "OK"
                );
                return;
            }

            if (!normalizedPicked.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                EditorUtility.DisplayDialog(
                    "Folder Outside Project",
                    $"The selected folder is outside the Unity project root.\n\nPicked: {normalizedPicked}\nProject: {projectRoot}\n\nPlease pick a folder inside the project.",
                    "OK"
                );
                return;
            }

            string projectRelative = normalizedPicked.Substring(normalizedRoot.Length);

            ScreenshotPreferences.DefaultFolder = projectRelative;
            screenshotsFolderOverride?.SetValueWithoutNotify(projectRelative);
            McpLog.Info($"Default screenshots folder set to '{projectRelative}'.");
        }

        private void OnBrowseDeploySourceClicked()
        {
            string picked = EditorUtility.OpenFolderPanel("Select MCPForUnity folder", string.Empty, string.Empty);
            if (string.IsNullOrEmpty(picked))
            {
                return;
            }

            deploySourcePath.value = picked;
            ApplyDeploymentSource();
        }

        private bool ApplyDeploymentSource()
        {
            try
            {
                MCPServiceLocator.Deployment.SetStoredSourcePath(deploySourcePath.value?.Trim());
                deploymentDraftDirty = false;
                UpdateDeploymentSection();
                SetDeployStatus("Source path saved for this project. The full package tree is checked when you Deploy.");
                return true;
            }
            catch (ArgumentException ex)
            {
                SetDeployStatus(ex.Message, true);
            }
            catch (Exception)
            {
                SetDeployStatus("Could not save the source path. Check folder access and try again.", true);
            }
            return false;
        }

        private void OnClearDeploySourceClicked()
        {
            MCPServiceLocator.Deployment.ClearStoredSourcePath();
            deploymentDraftDirty = false;
            UpdateDeploymentSection();
            SetDeployStatus("Source cleared");
        }

        private void OnDeployClicked()
        {
            if (deploymentDraftDirty && !ApplyDeploymentSource())
                return;
            var result = MCPServiceLocator.Deployment.DeployFromStoredSource();
            SetDeployStatus(result.Message, !result.Success);

            if (!result.Success)
            {
                EditorUtility.DisplayDialog("Deployment Failed", result.Message, "OK");
            }
            else
            {
                EditorUtility.DisplayDialog(
                    "Deployment Complete",
                    result.Message + (string.IsNullOrEmpty(result.BackupPath) ? string.Empty : $"\nBackup: {result.BackupPath}"),
                    "OK"
                );
                OnPackageDeployed?.Invoke();
            }

            UpdateDeploymentSection();
        }

        private void OnRestoreBackupClicked()
        {
            var result = MCPServiceLocator.Deployment.RestoreLastBackup();
            SetDeployStatus(result.Message, !result.Success);

            if (!result.Success)
            {
                EditorUtility.DisplayDialog("Restore Failed", result.Message, "OK");
            }
            else
            {
                EditorUtility.DisplayDialog("Restore Complete", result.Message, "OK");
                OnPackageDeployed?.Invoke();
            }

            UpdateDeploymentSection();
        }

        private void SetDeployStatus(string message, bool isError = false)
        {
            if (deployStatusLabel == null)
            {
                return;
            }

            deployStatusLabel.text = message;
            deployStatusLabel.EnableInClassList("status-error", isError);
        }

        internal void DisplayLastCheck((string status, long ageSeconds, bool current)? lastCheck)
        {
            if (!lastCheck.HasValue)
                return;
            var (status, ageSeconds, current) = lastCheck.Value;
            UpdateHealthStatus(current && status == HealthStatus.Healthy, current ? status : HealthStatus.Unknown);
            if (healthContext != null)
                healthContext.text = current ? $"Current session · {ageSeconds}s ago" : $"Previous session · {status} · {ageSeconds}s ago";
        }

        public void UpdateHealthStatus(bool isHealthy, string statusText)
        {
            if (healthStatus != null)
            {
                healthStatus.text = statusText;
            }

            if (healthIndicator != null)
            {
                healthIndicator.RemoveFromClassList("healthy");
                healthIndicator.RemoveFromClassList("disconnected");
                healthIndicator.RemoveFromClassList("unknown");

                if (isHealthy)
                {
                    healthIndicator.AddToClassList("healthy");
                }
                else if (statusText == HealthStatus.Unknown)
                {
                    healthIndicator.AddToClassList("unknown");
                }
                else
                {
                    healthIndicator.AddToClassList("disconnected");
                }
            }
        }
    }
}
