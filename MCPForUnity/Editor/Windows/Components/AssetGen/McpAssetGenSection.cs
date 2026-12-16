using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Services.AssetGen.Import;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows.Components.AssetGen
{
    /// <summary>
    /// Controller for the AI Asset Generation settings tab. This tab is CONFIG ONLY:
    /// it lets users enter/clear per-provider API keys, toggle providers on/off,
    /// presence-check a key, and set non-secret generation preferences.
    /// Generation itself is never triggered here — only via MCP tools / CLI. The one exception is
    /// the Blender Bridge block (<see cref="McpBlenderBridgePanel"/>): its buttons run local socket
    /// and file operations against a Blender on this machine, never a paid provider call.
    ///
    /// Keys are written to the OS secure store (<see cref="SecureKeyStore"/>), never to
    /// EditorPrefs or the project. The stored key is never read back into the field; only
    /// its presence is surfaced through the status label.
    /// </summary>
    public class McpAssetGenSection
    {
        internal interface ISettings
        {
            string DefaultFormat { get; set; }
            string OutputRoot { get; set; }
            bool AutoNormalize { get; set; }
            bool IsProviderEnabled(string id);
            void SetProviderEnabled(string id, bool value);
            string GetSelectedModel(string kind, string provider);
            void SetSelectedModel(string kind, string provider, string value);
        }

        private sealed class Preferences : ISettings
        {
            public string DefaultFormat
            {
                get => AssetGenPrefs.DefaultFormat;
                set => AssetGenPrefs.DefaultFormat = value;
            }
            public string OutputRoot
            {
                get => AssetGenPrefs.OutputRoot;
                set => AssetGenPrefs.OutputRoot = value;
            }
            public bool AutoNormalize
            {
                get => AssetGenPrefs.AutoNormalize;
                set => AssetGenPrefs.AutoNormalize = value;
            }

            public bool IsProviderEnabled(string id) => AssetGenPrefs.IsProviderEnabled(id);

            public void SetProviderEnabled(string id, bool value) => AssetGenPrefs.SetProviderEnabled(id, value);

            public string GetSelectedModel(string kind, string provider) => AssetGenPrefs.GetSelectedModel(kind, provider);

            public void SetSelectedModel(string kind, string provider, string value) => AssetGenPrefs.SetSelectedModel(kind, provider, value);
        }

        private readonly ISettings settings;

        // Fixed provider lists. Each Id is both the SecureKeyStore key and the
        // AssetGenPrefs enable-flag id. All model/marketplace providers below emit GLB.
        // Each provider has one credential/enablement row, shared across media categories.
        private static readonly (string Id, string Label)[] ModelProviders =
        {
            ("tripo", "Tripo"),
            ("meshy", "Meshy"),
            ("fal", "fal (3D)"),
            ("sketchfab", "Sketchfab"),
        };

        // Editor dropdowns open a native menu with no search, so long catalogs are capped and
        // the per-provider search field reaches the remaining models.
        internal const int MenuLimit = 25;

        private static readonly (string Id, string Label)[] ImageProviders = { ("fal", "fal"), ("openrouter", "OpenRouter") };

        // UI Elements
        private VisualElement providersContainer;
        private VisualElement gltfastNotice;
        private DropdownField formatDropdown;
        private TextField outputRootField;
        private Label outputValidationLabel;
        private Label outputEffectiveLabel;
        private bool outputDraftDirty;
        private Toggle autoNormalizeToggle;
        private Button refreshButton;
        private Label refreshStatusLabel;
        private McpBlenderBridgePanel blenderPanel;
        private string activeKind,
            activeProvider;
        private int refreshRevision;

        // Per-provider enable toggles for the GLB-capable (model) providers, used to
        // recompute the glTFast notice when a toggle changes.
        private readonly List<(string Id, Toggle Toggle)> modelEnableToggles = new();
        private readonly List<(VisualElement Container, string Kind, string Provider)> modelControls = new();
        private readonly Dictionary<string, string> searches = new();
        private readonly Dictionary<string, bool> providerCategoryStates = new();
        private readonly Dictionary<string, Toggle> providerToggles = new();
        private readonly Dictionary<string, Label> providerStatuses = new();
        private readonly Dictionary<string, List<Label>> sharedStatuses = new();
        private Foldout credentials;

        private sealed class Verification
        {
            public bool Checking = true;
            public ModelEntry Model;
            public string Error;
        }

        private readonly Dictionary<string, Verification> verifications = new();
        private int verificationLifetime;

        public VisualElement Root { get; private set; }
        public event Action OnDependenciesRequested;
        public event Action OnConsentSettingsRequested;

        public McpAssetGenSection(VisualElement root)
            : this(root, new Preferences()) { }

        internal McpAssetGenSection(VisualElement root, ISettings settings)
        {
            this.settings = settings;
            Root = root;
            CacheUIElements();
            InitializeUI();
            RegisterCallbacks();
            Root.RegisterCallback<AttachToPanelEvent>(evt =>
            {
                if (!ReferenceEquals(evt.target, Root))
                    return;
                refreshButton?.SetEnabled(true);
                SubscribeCatalogs();
                // Catch up on catalog changes that fired while the tab was detached.
                RebuildModelControls(null, null);
            });
            Root.RegisterCallback<DetachFromPanelEvent>(evt =>
            {
                if (!ReferenceEquals(evt.target, Root))
                    return;
                refreshRevision++;
                verificationLifetime++;
                verifications.Clear();
                FalModelCatalog.Changed -= OnFalChanged;
                OpenRouterModelCatalog.Changed -= OnRouterChanged;
            });
            if (Root.panel != null)
                SubscribeCatalogs();
            Root.schedule.Execute(() =>
                {
                    if (IsVisible() && activeKind != null)
                        _ = RefreshCatalog(false);
                })
                .Every(60000);
            if (refreshStatusLabel != null)
                SetStatus(refreshStatusLabel, "Cached models · select a model control to check for updates.", true);
        }

        private bool IsVisible()
        {
            if (Root.panel == null)
                return false;
            for (var element = Root; element != null; element = element.parent)
                if (element.resolvedStyle.display == DisplayStyle.None)
                    return false;
            return true;
        }

        private Task SelectCatalogAsync(string kind, string provider)
        {
            activeKind = kind;
            activeProvider = provider;
            refreshRevision++;
            refreshButton?.SetEnabled(true);
            if (provider != "fal" && provider != "openrouter" && refreshStatusLabel != null)
                SetStatus(refreshStatusLabel, "Bundled models · no catalog download needed.", true);
            return RefreshCatalog(false);
        }

        private void SubscribeCatalogs()
        {
            FalModelCatalog.Changed -= OnFalChanged;
            FalModelCatalog.Changed += OnFalChanged;
            OpenRouterModelCatalog.Changed -= OnRouterChanged;
            OpenRouterModelCatalog.Changed += OnRouterChanged;
        }

        private void OnFalChanged(string kind) => RebuildModelControls(kind, "fal");

        private void OnRouterChanged() => RebuildModelControls("image", "openrouter");

        private void CacheUIElements()
        {
            providersContainer = Root.Q<VisualElement>("assetgen-providers-container");
            gltfastNotice = Root.Q<VisualElement>("gltfast-notice");
            var dependencies = Root.Q<Button>("assetgen-open-dependencies");
            if (dependencies != null)
                dependencies.clicked += () => OnDependenciesRequested?.Invoke();
            formatDropdown = Root.Q<DropdownField>("assetgen-format-dropdown");
            outputRootField = Root.Q<TextField>("assetgen-output-root");
            outputValidationLabel = Root.Q<Label>("assetgen-output-validation");
            outputEffectiveLabel = Root.Q<Label>("assetgen-output-effective");
            autoNormalizeToggle = Root.Q<Toggle>("assetgen-auto-normalize");
            refreshButton = Root.Q<Button>("assetgen-refresh");
            refreshStatusLabel = Root.Q<Label>("assetgen-refresh-status");

            var blenderRoot = Root.Q<VisualElement>("blender-bridge-panel");
            if (blenderRoot != null)
            {
                blenderPanel = new McpBlenderBridgePanel(blenderRoot);
                blenderPanel.OnConsentSettingsRequested += () => OnConsentSettingsRequested?.Invoke();
            }
        }

        private void InitializeUI()
        {
            // One-time choices + tooltips; the field values are populated by SyncFromPrefs.
            if (formatDropdown != null)
            {
                formatDropdown.choices = new List<string> { "glb", "fbx", "obj" };
                formatDropdown.tooltip = "Default container format for generated 3D models.";
            }

            if (outputRootField != null)
            {
                outputRootField.tooltip = $"Project-relative folder where generated assets are written. Empty = {AssetGenPrefs.DefaultOutputRoot}.";
            }

            if (autoNormalizeToggle != null)
            {
                autoNormalizeToggle.tooltip = "Uniformly scale imported models to the target size on import.";
            }

            SyncFromPrefs();
        }

        private void RegisterCallbacks()
        {
            if (formatDropdown != null)
            {
                formatDropdown.RegisterValueChangedCallback(evt =>
                {
                    settings.DefaultFormat = evt.newValue;
                });
            }

            if (outputRootField != null)
            {
                outputRootField.RegisterValueChangedCallback(_ => outputDraftDirty = true);
                outputRootField.RegisterCallback<FocusOutEvent>(_ => CommitOutputRoot());
                outputRootField.RegisterCallback<KeyDownEvent>(evt =>
                {
                    if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                        CommitOutputRoot();
                });
            }

            if (autoNormalizeToggle != null)
            {
                autoNormalizeToggle.RegisterValueChangedCallback(evt =>
                {
                    settings.AutoNormalize = evt.newValue;
                });
            }

            if (refreshButton != null)
            {
                refreshButton.tooltip = "Refresh all model catalogs. Selecting a model control checks only its provider and media kind.";
                refreshButton.text = "Refresh All";
                refreshButton.clicked += OnRefreshClicked;
            }
        }

        private void CommitOutputRoot()
        {
            string draft = outputRootField.text?.Trim();
            string candidate = string.IsNullOrWhiteSpace(draft) ? AssetGenPrefs.DefaultOutputRoot : draft;
            if (!AssetGenPaths.NormalizeOutputFolder(candidate, out string normalized, out _))
            {
                if (outputValidationLabel != null)
                    outputValidationLabel.text = "Enter a folder under Assets, without a file at the destination or an ancestor. Draft not saved.";
                UpdateEffectiveOutput();
                return;
            }
            settings.OutputRoot = normalized;
            outputRootField.SetValueWithoutNotify(normalized);
            outputDraftDirty = false;
            if (outputValidationLabel != null)
                outputValidationLabel.text = "";
            UpdateEffectiveOutput();
        }

        private void UpdateEffectiveOutput()
        {
            if (outputEffectiveLabel == null)
                return;
            string root = settings.OutputRoot;
            if (!AssetGenPaths.TryGetAssetsRelativePath(root + "/Images", out _))
                root = AssetGenPrefs.DefaultOutputRoot;
            if (AssetGenPaths.NormalizeOutputFolder(root, out string normalized, out _))
                outputEffectiveLabel.text = "Saved destination: " + normalized + " (media subfolders).";
            else
                outputEffectiveLabel.text = "Saved destination is unavailable. Choose a valid Output Root before generating.";
        }

        /// <summary>
        /// Explicitly refreshes every provider without rebuilding key input fields.
        /// </summary>
        private void OnRefreshClicked() => _ = RefreshCatalog(true);

        /// <summary>
        /// Re-reads secure-store presence and prefs and rebuilds the rows. Called when the
        /// tab becomes visible so keys set elsewhere (e.g. via CLI) are reflected.
        /// </summary>
        public void Refresh()
        {
            SyncFromPrefs();
            blenderPanel?.Refresh();
        }

        private async Task RefreshCatalog(bool force)
        {
            string kind = activeKind,
                provider = activeProvider;
            if (!force && (kind == null || (provider != "fal" && provider != "openrouter")))
                return;
            int revision = ++refreshRevision;
            refreshButton?.SetEnabled(false);
            if (refreshStatusLabel != null)
                SetStatus(refreshStatusLabel, force ? "Checking all catalogs…" : $"Checking {provider} {kind} models…", true);
            try
            {
                string error,
                    verified;
                if (force)
                {
                    await Task.WhenAll(
                        FalModelCatalog.RefreshAsync("image", true),
                        FalModelCatalog.RefreshAsync("audio", true),
                        FalModelCatalog.RefreshAsync("model", true),
                        OpenRouterModelCatalog.RefreshAsync(true)
                    );
                    error = FalModelCatalog.LastError("image")
                        ?? FalModelCatalog.LastError("audio")
                        ?? FalModelCatalog.LastError("model")
                        ?? OpenRouterModelCatalog.LastError;
                    verified = OpenRouterModelCatalog.CheckedAt ?? FalModelCatalog.VerifiedAt("image");
                }
                else if (provider == "fal")
                {
                    await FalModelCatalog.RefreshAsync(kind);
                    error = FalModelCatalog.LastError(kind);
                    verified = FalModelCatalog.VerifiedAt(kind);
                }
                else
                {
                    await OpenRouterModelCatalog.RefreshAsync();
                    error = OpenRouterModelCatalog.LastError;
                    verified = OpenRouterModelCatalog.CheckedAt;
                }
                if (revision != refreshRevision)
                    return;
                string when = DateTime.TryParse(verified, out var time) ? time.ToLocalTime().ToString("g") : "unknown";
                if (refreshStatusLabel != null)
                    SetStatus(
                        refreshStatusLabel,
                        error ?? $"{(force ? "All catalogs" : provider + " " + kind)} checked {when} · cached for 24 hours",
                        error == null
                    );
            }
            catch (Exception error)
            {
                if (revision == refreshRevision && refreshStatusLabel != null)
                    SetStatus(refreshStatusLabel, SecretRedactor.Scrub(error.Message), false);
            }
            finally
            {
                if (revision == refreshRevision)
                    refreshButton?.SetEnabled(true);
            }
        }

        /// <summary>Refreshes model selection without replacing credential fields; null filters match all providers.</summary>
        private void RebuildModelControls(string kind, string provider)
        {
            foreach (var control in modelControls)
            {
                if (kind != null && control.Kind != kind || provider != null && control.Provider != provider)
                    continue;
                control.Container.Clear();
                PopulateModelDropdown(control.Container, control.Kind, control.Provider);
            }
        }

        /// <summary>Rebuild the provider rows and reflect current prefs into the fields.</summary>
        private void SyncFromPrefs()
        {
            BuildProviderRows();
            formatDropdown?.SetValueWithoutNotify(NormalizeFormat(settings.DefaultFormat));
            if (!outputDraftDirty)
                outputRootField?.SetValueWithoutNotify(settings.OutputRoot);
            UpdateEffectiveOutput();
            autoNormalizeToggle?.SetValueWithoutNotify(settings.AutoNormalize);
            UpdateGltfastNotice();
        }

        private void BuildProviderRows()
        {
            if (providersContainer == null)
                return;
            if (credentials != null)
            {
                // Keep unsaved masked input attached while refreshing non-secret state.
                foreach (var entry in providerToggles)
                    entry.Value.SetValueWithoutNotify(settings.IsProviderEnabled(entry.Key));
                foreach (var entry in providerStatuses)
                    UpdateKeyStatus(entry.Value, entry.Key);
                foreach (string id in sharedStatuses.Keys)
                    RebuildIfSharedKey(id);
                RebuildModelControls(null, null);
                return;
            }

            bool anyEnabled = ModelProviders.Any(provider => settings.IsProviderEnabled(provider.Id)) || settings.IsProviderEnabled("openrouter");
            credentials = (Foldout)AddCategoryPanel("Provider credentials", !anyEnabled);
            credentials.name = "provider-credentials";
            var hint = new Label("Keys: select Save to store in the OS secure store. Presence does not verify authentication.");
            hint.AddToClassList("help-text");
            credentials.Add(hint);
            foreach (var provider in ModelProviders)
            {
                string label = provider.Id == "fal" ? "fal.ai" : provider.Label;
                var toggle = AddProviderRow(credentials, provider.Id, label, provider.Id == "fal" ? "3D, 2D and sound" : "3D");
                modelEnableToggles.Add((provider.Id, toggle));
            }
            AddProviderRow(credentials, "openrouter", "OpenRouter", "2D");

            var modelPanel = AddCategoryPanel("3D Models", ModelProviders.Any(provider => settings.IsProviderEnabled(provider.Id)));
            foreach (var provider in ModelProviders)
                AddModelSelectionRow(modelPanel, "model", provider.Id, provider.Label);
            var imagePanel = AddCategoryPanel("2D Images", ImageProviders.Any(provider => settings.IsProviderEnabled(provider.Id)));
            foreach (var provider in ImageProviders)
                AddModelSelectionRow(imagePanel, "image", provider.Id, provider.Label);
            var audioPanel = AddCategoryPanel("Sound (fal.ai)", settings.IsProviderEnabled("fal"));
            AddSharedFalRow(audioPanel, "audio", "fal (audio)");
        }

        /// <summary>
        /// Groups provider controls by output type using the current Editor theme.
        /// </summary>
        private VisualElement AddCategoryPanel(string title, bool initiallyExpanded)
        {
            var panel = new Foldout { text = title, value = providerCategoryStates.TryGetValue(title, out var expanded) ? expanded : initiallyExpanded };
            panel.RegisterValueChangedCallback(evt =>
            {
                if (evt.target == panel)
                    providerCategoryStates[title] = evt.newValue;
            });
            panel.AddToClassList("settings-group");
            panel.AddToClassList("provider-category");

            providersContainer.Add(panel);
            return panel;
        }

        private Toggle AddProviderRow(VisualElement parent, string id, string displayName, string media)
        {
            var row = new VisualElement { name = "provider-credential-" + id };
            row.AddToClassList("provider-row");

            var statusLabel = new Label();
            statusLabel.AddToClassList("help-text");

            // Keep provider identity, key state and enablement readable when the row wraps.
            var header = new VisualElement();
            header.AddToClassList("provider-header");

            var nameLabel = new Label(displayName);
            nameLabel.AddToClassList("provider-name");
            header.Add(nameLabel);

            statusLabel.AddToClassList("provider-status");
            header.Add(statusLabel);

            var enableToggle = new Toggle { text = "Enabled" };
            enableToggle.AddToClassList("field-toggle");
            enableToggle.SetValueWithoutNotify(settings.IsProviderEnabled(id));
            enableToggle.tooltip = $"Enable the {displayName} provider for asset generation.";
            header.Add(enableToggle);

            row.Add(header);
            var usage = new Label("Used by: " + media);
            usage.AddToClassList("help-text");
            row.Add(usage);
            providerToggles[id] = enableToggle;
            providerStatuses[id] = statusLabel;

            // Masked key field with storage and presence-check actions.
            var fieldRow = new VisualElement();
            fieldRow.AddToClassList("provider-key-row");

            var keyField = new TextField("API key") { name = "provider-key-" + id };
            keyField.isPasswordField = true;
            keyField.maskChar = '*';
            keyField.AddToClassList("provider-key-field");
            keyField.tooltip =
                $"Paste your {displayName} API key, then press Save. " + "The key is stored in your OS secure store and is never read back into this field.";
            fieldRow.Add(keyField);
            var keyActions = new VisualElement();
            keyActions.AddToClassList("provider-key-actions");
            fieldRow.Add(keyActions);

            var saveButton = new Button { text = "Save", name = "provider-save-" + id };
            saveButton.AddToClassList("icon-button");
            keyActions.Add(saveButton);

            var clearButton = new Button { text = "Remove saved key" };
            clearButton.AddToClassList("icon-button");
            keyActions.Add(clearButton);

            var testButton = new Button { text = "Check key" };
            testButton.tooltip = "Check whether a key is stored. This does not contact the provider or validate authentication.";
            testButton.AddToClassList("icon-button");
            keyActions.Add(testButton);

            row.Add(fieldRow);

            // A confirmed Set, rather than presence of an older key, determines save success.
            void SaveKeyFromField()
            {
                string text = keyField.text?.Trim();
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                try
                {
                    SecureKeyStore.Current.Set(id, text);
                    bool environmentKey = SecureKeyStore.Current is EnvOverlayKeyStore overlay && overlay.HasEnvironmentKey(id);
                    RebuildIfSharedKey(id);
                    keyField.SetValueWithoutNotify(string.Empty);
                    SetStatus(
                        statusLabel,
                        environmentKey
                            ? "Key saved · environment override remains active · authentication not checked"
                            : "Key saved · authentication not checked",
                        true
                    );
                }
                catch (Exception)
                {
                    SetStatus(statusLabel, "Save failed. Check secure-store access and retry.", false);
                }
            }

            saveButton.clicked += SaveKeyFromField;

            clearButton.clicked += () =>
            {
                try
                {
                    var store = SecureKeyStore.Current;
                    store.Delete(id);
                    if (store is EnvOverlayKeyStore overlay ? overlay.HasStoredKey(id) : store.Has(id))
                    {
                        SetStatus(statusLabel, "Removal failed: key is still stored. Check secure-store access and retry.", false);
                        return;
                    }
                }
                catch (Exception)
                {
                    SetStatus(
                        statusLabel,
                        "Removal failed or unconfirmed. The key may already be absent or storage unavailable. Check secure-store access.",
                        false
                    );
                    return;
                }

                keyField.SetValueWithoutNotify(string.Empty);
                bool environmentKey = SecureKeyStore.Current is EnvOverlayKeyStore env && env.HasEnvironmentKey(id);
                SetStatus(statusLabel, environmentKey ? "Saved key removed; environment override remains active" : "not set", environmentKey);
                RebuildIfSharedKey(id);
            };

            // v1 surfaces presence only. Live endpoint validation (an actual auth ping to the
            // provider) is a future enhancement and intentionally not performed here.
            testButton.clicked += () =>
            {
                UpdateKeyStatus(statusLabel, id);
                RebuildIfSharedKey(id);
            };

            enableToggle.RegisterValueChangedCallback(evt =>
            {
                settings.SetProviderEnabled(id, evt.newValue);
                UpdateGltfastNotice();
            });

            // Initial status reflects secure-store presence (existence only; never the value).
            UpdateKeyStatus(statusLabel, id);

            parent.Add(row);
            return enableToggle;
        }

        /// <summary>
        /// Adds a "Model" dropdown + metadata line for a (kind, provider) pair, if the catalog has
        /// any models for it. The dropdown shows friendly labels; the pref stores the model id.
        /// Selecting a model becomes the default that generate_* uses when no explicit model is passed.
        /// </summary>
        private void AddModelDropdown(VisualElement parent, string kind, string providerId)
        {
            bool live = providerId == "fal" || providerId == "openrouter";
            // Bundled-only providers with no models (the Sketchfab marketplace) get no selector at all.
            if (!live && AssetGenModelCatalog.ForProvider(providerId, kind).Count == 0)
                return;
            if (live)
            {
                // Same .setting-row / .setting-label layout as the Model row below, so both align.
                var searchRow = new VisualElement();
                searchRow.AddToClassList("setting-row");
                var searchLabel = new Label("Search");
                searchLabel.AddToClassList("setting-label");
                searchRow.Add(searchLabel);

                var search = new TextField { name = "model-search-" + kind + "-" + providerId };
                search.AddToClassList("setting-dropdown-inline");
                search.RegisterCallback<FocusInEvent>(evt => _ = SelectCatalogAsync(kind, providerId));
                search.tooltip = "Filter this provider's models by name, id or use case.";
                string key = kind + "/" + providerId;
                search.SetValueWithoutNotify(searches.TryGetValue(key, out var term) ? term : "");
                search.RegisterValueChangedCallback(evt =>
                {
                    searches[key] = evt.newValue ?? "";
                    RebuildModelControls(kind, providerId);
                });
                searchRow.Add(search);
                parent.Add(searchRow);
            }
            var container = new VisualElement();
            parent.Add(container);
            modelControls.Add((container, kind, providerId));
            PopulateModelDropdown(container, kind, providerId);
        }

        private void PopulateModelDropdown(VisualElement parent, string kind, string providerId)
        {
            var all = AssetGenModelCatalog.ForProvider(providerId, kind);
            string key = kind + "/" + providerId;
            string selectedId = settings.GetSelectedModel(kind, providerId);
            if (string.IsNullOrEmpty(selectedId))
                selectedId = all.FirstOrDefault(model => model.Modes == null || model.Modes.Contains("text"))?.Id;
            string term = searches.TryGetValue(key, out var query) ? query : "";
            var models = new List<ModelEntry>();
            int matchCount = 0;
            ModelEntry selected = null;
            foreach (var model in all)
            {
                if (model.Id == selectedId)
                    selected = model;
                if ((model.Id + " " + model.Label + " " + model.UseCase).IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                matchCount++;
                if (models.Count < MenuLimit)
                    models.Add(model);
            }

            var current = new Label { name = "model-current-" + kind + "-" + providerId };
            current.AddToClassList("help-text");
            current.text =
                selected != null ? "Current: " + selected.Label + " (" + selected.Id + ")"
                : string.IsNullOrEmpty(selectedId) ? "No current model selected."
                : "Saved model unavailable: " + selectedId;
            parent.Add(current);

            if (models.Count == 0)
            {
                var empty = new Label("No models found. Clear the search or refresh the catalog.") { name = "model-empty-" + kind + "-" + providerId };
                empty.AddToClassList("help-text");
                parent.Add(empty);
            }
            else
            {
                var choices = models.Select(model => model.Label + " (" + model.Id + ")").ToList();
                int selectedIndex = selected == null ? -1 : models.IndexOf(selected);
                if (selectedIndex < 0)
                {
                    selectedIndex = choices.Count;
                    choices.Add("Choose a matching model");
                }
                var dropdownRow = new VisualElement();
                dropdownRow.AddToClassList("setting-row");
                var modelLabel = new Label("Model");
                modelLabel.AddToClassList("setting-label");
                dropdownRow.Add(modelLabel);
                var dropdown = new DropdownField(choices, 0, null, MenuItemText);
                dropdown.AddToClassList("setting-dropdown-inline");
                dropdown.tooltip = "The model generate_* uses for this provider when no explicit model is passed.";
                dropdown.RegisterCallback<FocusInEvent>(evt => _ = SelectCatalogAsync(kind, providerId));
                dropdown.SetValueWithoutNotify(choices[selectedIndex]);
                dropdownRow.Add(dropdown);
                parent.Add(dropdownRow);
                dropdown.RegisterValueChangedCallback(evt =>
                {
                    int index = choices.IndexOf(evt.newValue);
                    if (index < 0 || index >= models.Count)
                        return;
                    ModelEntry picked = models[index];
                    settings.SetSelectedModel(kind, providerId, picked.Id);
                    RebuildModelControls(kind, providerId);
                    if (providerId == "fal" || providerId == "openrouter")
                        _ = VerifySelection(picked);
                });
            }
            if (matchCount > MenuLimit)
            {
                var more = new Label($"The menu shows {MenuLimit} of {matchCount} models. Use Search to find the others.");
                more.AddToClassList("help-text");
                parent.Add(more);
            }
            var meta = new Label { name = "model-meta-" + kind + "-" + providerId };
            meta.AddToClassList("help-text");
            parent.Add(meta);
            var caveat = new Label();
            caveat.AddToClassList("validation-description");
            parent.Add(caveat);
            UpdateModelCaveat(caveat, selected);
            if (selected != null)
            {
                UpdateModelMeta(meta, selected);
                if (verifications.TryGetValue(key + "/" + selected.Id, out var state))
                {
                    if (state.Checking)
                        meta.text = "Checking compatibility…";
                    else if (state.Error != null)
                        ShowVerifyError(meta, state.Error);
                    else
                        UpdateModelMeta(meta, state.Model);
                }
            }
            else
                meta.text = string.IsNullOrEmpty(selectedId)
                    ? "Choose a model before generating."
                    : "Your saved selection is preserved. Choose an available model before generating.";
        }

        private async Task VerifySelection(ModelEntry picked)
        {
            string key = picked.Kind + "/" + picked.Provider + "/" + picked.Id;
            int lifetime = verificationLifetime;
            var state = new Verification();
            verifications[key] = state;
            RebuildModelControls(picked.Kind, picked.Provider);
            bool IsCurrentRequest() => lifetime == verificationLifetime && verifications.TryGetValue(key, out var current) && ReferenceEquals(current, state);
            try
            {
                string apiKey = null;
                if (picked.Provider == "fal")
                    try
                    {
                        SecureKeyStore.Current.TryGet("fal", out apiKey);
                    }
                    catch { }
                string mode = picked.Modes?.FirstOrDefault() ?? "text";
                var verified =
                    picked.Provider == "fal"
                        ? await FalModelCatalog.VerifyForGeneration(picked.Id, picked.Kind, mode, CancellationToken.None, apiKey)
                        : await OpenRouterModelCatalog.VerifyForGeneration(picked.Id, mode, CancellationToken.None);
                if (!IsCurrentRequest())
                    return;
                state.Model = verified;
            }
            catch (Exception error)
            {
                if (!IsCurrentRequest())
                    return;
                state.Error = "Compatibility check failed: " + SecretRedactor.Scrub(error.Message);
            }
            if (!IsCurrentRequest())
                return;
            state.Checking = false;
            // Resolve attached controls now; search and catalog refreshes may have replaced the original labels.
            RebuildModelControls(picked.Kind, picked.Provider);
        }

        /// <summary>
        /// Editor dropdowns open a native GenericMenu, which reads every '/' in a model id as a
        /// submenu separator. The menu shows a look-alike slash; the field keeps the real text.
        /// </summary>
        internal static string MenuItemText(string choice) => choice.Replace('/', '\u2215');

        private static void ShowVerifyError(Label meta, string message)
        {
            meta.text = message;
            meta.AddToClassList("warning-banner-text");
        }

        private void AddSharedFalRow(VisualElement parent, string kind, string displayName) => AddModelSelectionRow(parent, kind, "fal", displayName);

        private void AddModelSelectionRow(VisualElement parent, string kind, string id, string displayName)
        {
            var row = new VisualElement { name = "provider-model-" + kind + "-" + id };
            row.AddToClassList("provider-row");
            var header = new VisualElement();
            header.AddToClassList("provider-header");
            var label = new Label(displayName);
            label.AddToClassList("provider-name");
            header.Add(label);
            var status = new Label();
            status.AddToClassList("help-text");
            status.AddToClassList("provider-status");
            UpdateKeyStatus(status, id);
            header.Add(status);
            if (!sharedStatuses.TryGetValue(id, out var labels))
                sharedStatuses[id] = labels = new List<Label>();
            labels.Add(status);
            var settings = new Button(() => FocusProviderCredentials(id)) { name = "provider-settings-" + kind + "-" + id, text = "Key & enablement" };
            settings.AddToClassList("icon-button");
            header.Add(settings);
            row.Add(header);
            AddModelDropdown(row, kind, id);
            parent.Add(row);
        }

        internal void FocusProviderCredentials(string id)
        {
            if (credentials == null)
                return;
            credentials.value = true;
            int attempts = 0;
            void Reveal()
            {
                // Rebuilding a provider row can replace the original field before layout.
                var key = Root.Q<TextField>("provider-key-" + id);
                if (key?.panel == null || !credentials.value)
                    return;
                var scroll = key.GetFirstAncestorOfType<ScrollView>();
                if (
                    scroll != null
                    && (key.parent.worldBound.height <= 0 || scroll.contentViewport.worldBound.height <= 0 || scroll.verticalScroller.highValue <= 0)
                    && ++attempts < 3
                )
                {
                    Root.schedule.Execute(Reveal);
                    return;
                }
                key.Focus();
                // The entire card can exceed the viewport. Keep the key and actions together.
                scroll?.ScrollTo(key.parent);
            }
            Root.schedule.Execute(Reveal);
        }

        private static void UpdateKeyStatus(Label label, string id)
        {
            try
            {
                var store = SecureKeyStore.Current;
                bool present = store.Has(id);
                bool environment = store is EnvOverlayKeyStore overlay && overlay.HasEnvironmentKey(id);
                SetStatus(
                    label,
                    environment ? "Environment override active · authentication not checked"
                        : present ? "Saved key present · authentication not checked"
                        : "not set",
                    present
                );
            }
            catch (Exception)
            {
                SetStatus(label, "Key presence unavailable. Check secure-store access.", false);
            }
        }

        // Refresh presence labels without rebuilding another provider's unsaved key field.
        private void RebuildIfSharedKey(string id)
        {
            if (sharedStatuses.TryGetValue(id, out var labels))
                foreach (var label in labels)
                    UpdateKeyStatus(label, id);
        }

        private static void UpdateModelMeta(Label label, ModelEntry m)
        {
            if (label == null || m == null)
                return;
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(m.UseCase))
                parts.Add(m.UseCase);
            if (!string.IsNullOrEmpty(m.PriceLabel))
                parts.Add(m.PriceLabel);
            // Only surface the "≤Ns" hint for models with an actual duration control (DurationField);
            // Lyria advertises a max but takes no duration input, so showing a hint would mislead.
            if (m.MaxDurationSeconds > 0f && !string.IsNullOrEmpty(m.DurationField))
                parts.Add($"≤{m.MaxDurationSeconds:0}s");
            if (m.Loopable)
                parts.Add("loopable");
            // Only live-catalog providers have a verification state; Tripo/Meshy are bundled by design.
            if (m.Provider == "fal" || m.Provider == "openrouter")
                parts.Add(
                    m.VerifiedAt != null ? "compatibility verified"
                    : m.FromRefresh ? "discovered · checked before generation"
                    : "bundled · checked before generation"
                );
            if (!string.IsNullOrEmpty(m.LicenseType))
                parts.Add("license: " + m.LicenseType);
            label.text = string.Join(" · ", parts);
            label.tooltip = m.ModelUrl ?? m.Id;
            label.RemoveFromClassList("warning-banner-text");
        }

        private static void UpdateModelCaveat(Label label, ModelEntry m)
        {
            if (label == null)
                return;
            bool show = m != null && !string.IsNullOrEmpty(m.CommercialNote);
            label.text = show ? m.CommercialNote : string.Empty;
            label.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private static void SetStatus(Label label, string text, bool ok)
        {
            if (label == null)
            {
                return;
            }

            label.text = text;
            label.EnableInClassList("status-success", ok);
            label.EnableInClassList("status-warning", !ok);
        }

        private static string NormalizeFormat(string format)
        {
            switch ((format ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "glb":
                case "fbx":
                case "obj":
                    return format.Trim().ToLowerInvariant();
                default:
                    return AssetGenPrefs.DefaultFormatValue;
            }
        }

        private void UpdateGltfastNotice()
        {
            if (gltfastNotice == null)
            {
                return;
            }

            bool anyGlbProviderEnabled = false;
            foreach (var entry in modelEnableToggles)
            {
                bool enabled = entry.Toggle != null ? entry.Toggle.value : settings.IsProviderEnabled(entry.Id);
                if (enabled)
                {
                    anyGlbProviderEnabled = true;
                    break;
                }
            }

            bool show = anyGlbProviderEnabled && !ModelImportPipeline.IsGltfastAvailable();
            gltfastNotice.EnableInClassList("visible", show);
        }
    }
}
