using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine.UIElements;
#if UNITY_2022_1_OR_NEWER
using IntegerField = UnityEngine.UIElements.IntegerField;
#else
using IntegerField = UnityEditor.UIElements.IntegerField;
#endif

namespace MCPForUnity.Editor.Windows.Components.ReferenceGraph
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class McpReferenceGraphSection : IDisposable
    {
        private readonly VisualElement root,
            providers,
            configurationRows,
            summary,
            metrics,
            sourceSummary,
            toolbar,
            waitFeedback;
        private readonly Label identity,
            status,
            storage,
            message,
            summaryDetail,
            readyCount,
            pendingCount,
            issueCount,
            diskCount,
            updated;
        private readonly McpReferenceExplorer explorer;
        private readonly DropdownField kind;
        private readonly TextField itemId,
            payload,
            policyExclude;
        private readonly IntegerField expectedVersion;
        private readonly Toggle reauthorize,
            sourceEnabled,
            respectGitignore;
        private readonly Func<string, JObject, CancellationToken, Task<JObject>> send;
        private readonly Func<string> connectionIdentity;
        private readonly McpDiagnosticGraph diagnosticGraph;
        internal event Action DiagnosticsRequested;

        internal JObject CaptureDiagnostics() => disposed ? null : diagnosticGraph.Capture();

        private readonly List<Button> buttons = new();
        private readonly List<Button> sourceAccessButtons = new();
        private CancellationTokenSource pending;
        private readonly Button stopWaiting;
        private readonly Label waitStatus,
            formMessage;
        private readonly IVisualElementScheduledItem waitClock;
        private DateTime waitStarted;
        private string pendingAction;
        private bool pendingCreatesQuery;
        private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(15);
        private static readonly HashSet<string> Releasing = new();
        private int currentKind;
        private bool draftDirty;
        private Func<bool> confirmDiscard = () =>
            EditorUtility.DisplayDialog("Replace unsaved item?", "Loading another item will discard this draft.", "Discard draft", "Keep editing");
        private readonly Dictionary<int, FormDraft> drafts = new();

        private sealed class FormDraft
        {
            internal string Id,
                Json;
            internal int Version;
            internal bool Enabled,
                Reauthorize,
                Dirty;
        }

        private string nextAfter,
            exportKind,
            exportPage,
            viewScope,
            viewIdentity;
        private bool visible,
            disposed;

        internal McpReferenceGraphSection(
            VisualElement root,
            Func<string, JObject, CancellationToken, Task<JObject>> send = null,
            Func<string> connectionIdentity = null,
            McpDiagnosticGraph diagnosticGraph = null
        )
        {
            this.root = root;
            this.send = send ?? McpReferenceGraphClient.Send;
            this.connectionIdentity = connectionIdentity ?? McpReferenceGraphClient.Identity;
            this.diagnosticGraph = diagnosticGraph ?? new McpDiagnosticGraph(connectionIdentity ?? McpReferenceGraphClient.DiagnosticIdentity);
            root.AddToClassList("graph-section");
            toolbar = Box(root, "graph-toolbar");
            AddButton(toolbar, "Refresh status", "graph-refresh", () => Run("overview", new JObject())).AddToClassList("graph-primary");
            stopWaiting = new Button(StopWaiting)
            {
                name = "graph-stop",
                text = "Stop waiting",
                tooltip = "Stop this request wait. Accepted server work may continue.",
            };
            waitFeedback = Box(toolbar, "graph-wait-feedback");
            waitFeedback.name = "graph-wait-feedback";
            waitFeedback.Add(stopWaiting);
            toolbar.Add(new Button(() => DiagnosticsRequested?.Invoke()) { text = "Diagnostic bundle", name = "graph-diagnostics" });
            waitStatus = Text(waitFeedback, "", "graph-wait-status");
            waitStatus.AddToClassList("graph-muted");
            waitClock = root
                .schedule.Execute(() =>
                    waitStatus.text = "Waiting " + Math.Max(0, (DateTime.UtcNow - waitStarted).TotalSeconds).ToString("0", CultureInfo.InvariantCulture) + "s"
                )
                .Every(1000);
            waitClock.Pause();
            updated = Text(toolbar, "Updates on request");
            updated.AddToClassList("graph-muted");
            updated.AddToClassList("hidden");
            identity = Text(root, "Refresh status to verify this Editor and account before exploring references.", "graph-identity");
            identity.AddToClassList("graph-scope");
            summary = Box(root, "graph-summary");
            status = Text(summary, "Connect your graph", "graph-status");
            status.AddToClassList("graph-summary-title");
            summaryDetail = Text(summary, "Refresh to check collection progress and source access for this Editor.");
            AddButton(summary, "Retry collection", "graph-retry", () => Run("retry", new JObject()));
            summary.AddToClassList("hidden");
            metrics = Box(root, "graph-metrics");
            metrics.AddToClassList("hidden");
            readyCount = Metric(metrics, "Ready");
            pendingCount = Metric(metrics, "Pending");
            issueCount = Metric(metrics, "Issues");
            diskCount = Metric(metrics, "Database");
            message = Text(root, "", "graph-message");
            message.AddToClassList("hidden");
            explorer = new McpReferenceExplorer(root, Run);
            sourceSummary = Box(root, "graph-source-summary");
            sourceSummary.AddToClassList("hidden");
            Text(sourceSummary, "Collection sources").AddToClassList("graph-section-heading");
            providers = Box(sourceSummary, "graph-providers");
            providers.name = "graph-providers";
            Text(sourceSummary, "Static analysis is partial. Reference evidence alone does not prove an asset safe to delete.").AddToClassList("graph-muted");
            var transfer = new Foldout
            {
                text = "Rules & source configuration",
                value = false,
                name = "graph-transfer",
            };
            transfer.AddToClassList("graph-foldout");
            root.Add(transfer);
            Text(transfer, "Read this account's settings, select an item to edit, or copy a page to transfer it.").AddToClassList("graph-muted");
            kind = new DropdownField("Configuration", new List<string> { "Wrapper rules", "External sources", "Collection policy" }, 0) { name = "graph-kind" };
            transfer.Add(kind);
            var exportActions = Box(transfer, "graph-actions");
            AddButton(exportActions, "Load settings", "graph-export", () => Export(false));
            AddButton(exportActions, "Next page", "graph-next", () => Export(true));
            AddButton(exportActions, "Copy page", "graph-copy", () =>
            {
                if (exportPage != null)
                    EditorGUIUtility.systemCopyBuffer = exportPage;
                return Task.CompletedTask;
            });
            configurationRows = Box(transfer, "graph-config-list");
            var editor = new Foldout
            {
                text = "Edit or import an item",
                value = false,
                name = "graph-item-editor",
            };
            transfer.Add(editor);
            Text(
                    editor,
                    "Select an existing item first. To create one, use a new ID and version 0. A changed destination version prevents overwriting someone else's update."
                )
                .AddToClassList("graph-muted");
            itemId = new TextField("Item ID") { name = "graph-item-id" };
            editor.Add(itemId);
            expectedVersion = new IntegerField("Destination version") { value = 0 };
            editor.Add(expectedVersion);
            payload = new TextField("Configuration JSON")
            {
                multiline = true,
                value = "{}",
                name = "graph-config",
            };
            payload.AddToClassList("graph-json");
            editor.Add(payload);
            respectGitignore = new Toggle("Respect .gitignore") { name = "graph-respect-gitignore", value = true };
            respectGitignore.tooltip = "Exclude paths matched by project and nested .gitignore files. Enabled by default.";
            editor.Add(respectGitignore);
            policyExclude = new TextField("Additional exclusions (one pattern per line)")
            {
                name = "graph-policy-exclude",
                multiline = true,
                tooltip = "Graph-only glob patterns, added to .gitignore exclusions. For example: Assets/Generated/**",
            };
            policyExclude.AddToClassList("graph-json");
            editor.Add(policyExclude);
            formMessage = Text(editor, "", "graph-form-message");
            formMessage.AddToClassList("hidden");
            sourceEnabled = new Toggle { text = "Enable this external source", value = false };
            editor.Add(sourceEnabled);
            reauthorize = new Toggle { text = "Approve this source's read access for this account", value = false };
            editor.Add(reauthorize);
            AddButton(editor, "Apply item", "graph-import", Import).AddToClassList("graph-primary");
            itemId.RegisterValueChangedCallback(_ => draftDirty = true);
            payload.RegisterValueChangedCallback(_ =>
            {
                draftDirty = true;
                SyncPolicyFields();
            });
            respectGitignore.RegisterValueChangedCallback(_ => EditPolicy());
            policyExclude.RegisterValueChangedCallback(_ => EditPolicy());
            expectedVersion.RegisterValueChangedCallback(_ => draftDirty = true);
            sourceEnabled.RegisterValueChangedCallback(_ => draftDirty = true);
            reauthorize.RegisterValueChangedCallback(_ => draftDirty = true);
            kind.RegisterValueChangedCallback(_ =>
            {
                drafts[currentKind] = CaptureDraft();
                currentKind = kind.index;
                nextAfter = exportKind = exportPage = null;
                configurationRows.Clear();
                RestoreDraft(drafts.TryGetValue(currentKind, out var draft) ? draft : null);
                SourceFields();
                UpdateControls();
            });
            var maintenance = new Foldout
            {
                text = "Storage & maintenance",
                value = false,
                name = "graph-maintenance",
            };
            maintenance.AddToClassList("graph-foldout");
            root.Add(maintenance);
            storage = Text(maintenance, "Refresh to inspect storage and retained work.", "graph-storage");
            Text(
                    maintenance,
                    "Clear completed query scratch and unclaimed automatic receipts with known outcomes older than one day, plus abandoned staging. Active work, explicit or awaited receipts, snapshots and settings are preserved."
                )
                .AddToClassList("graph-muted");
            AddButton(maintenance, "Clear eligible history", "graph-cleanup", () =>
                Run("cleanup", new JObject { ["before"] = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds(), ["limit"] = 100 })
            );
            SourceFields();
            UpdateControls();
            EditorConfigurationCache.Instance.OnConfigurationChanged += ConfigurationChanged;
        }

        private FormDraft CaptureDraft() =>
            new FormDraft
            {
                Id = itemId.value,
                Json = payload.value,
                Version = expectedVersion.value,
                Enabled = sourceEnabled.value,
                Reauthorize = reauthorize.value,
                Dirty = draftDirty,
            };

        private void RestoreDraft(FormDraft draft)
        {
            itemId.SetValueWithoutNotify(draft?.Id ?? "");
            payload.SetValueWithoutNotify(draft?.Json ?? "{}");
            SyncPolicyFields();
            expectedVersion.SetValueWithoutNotify(draft?.Version ?? 0);
            sourceEnabled.SetValueWithoutNotify(draft?.Enabled ?? false);
            reauthorize.SetValueWithoutNotify(draft?.Reauthorize ?? false);
            draftDirty = draft?.Dirty ?? false;
            formMessage.text = draftDirty ? "Unsaved draft retained for this configuration and account." : "";
            formMessage.EnableInClassList("hidden", !draftDirty);
        }

        private void LoadItem(JObject item)
        {
            if (!IsCurrentIdentity())
            {
                Invalidate();
                return;
            }
            if (draftDirty && !confirmDiscard())
                return;
            RestoreDraft(
                new FormDraft
                {
                    Id = item.Value<string>("id"),
                    Version = item.Value<int>("version"),
                    Json = item["config"].ToString(Formatting.Indented),
                    Enabled = item.Value<bool?>("enabled") ?? false,
                }
            );
            root.Q<Foldout>("graph-item-editor").value = true;
        }

        private bool IsCurrentIdentity(string expected = null)
        {
            try
            {
                return (expected ?? viewIdentity) != null && (expected ?? viewIdentity) == connectionIdentity();
            }
            catch
            {
                return false;
            }
        }

        // Only IDs returned by this panel's own traversals enter the close/recovery queue.
        // Store opaque handles per connection and server-confirmed scope, never the page or credentials.
        private static string ReleaseKey(string owner, string scope) => "MCPForUnity.ReferenceGraph.ClosedQueries/" + owner + "/" + scope;

        private static List<string> ClosedQueries(string key) =>
            SessionState.GetString(key, "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();

        private static void QueueRelease(string owner, string scope, string id)
        {
            if (owner == null || string.IsNullOrEmpty(id))
                return;
            string key = ReleaseKey(owner, scope);
            var ids = ClosedQueries(key);
            if (!ids.Contains(id))
            {
                ids.Add(id);
                SessionState.SetString(key, string.Join("\n", ids));
            }
        }

        private static void RemoveRelease(string owner, string scope, string id)
        {
            string key = ReleaseKey(owner, scope);
            var ids = ClosedQueries(key);
            if (ids.Remove(id))
                SessionState.SetString(key, string.Join("\n", ids));
        }

        private void RetireQuery(string owner, string scope, string id)
        {
            if (id == null)
                return;
            QueueRelease(owner, scope, id);
            if (IsCurrentIdentity(owner) && viewScope == scope)
                _ = ReleaseClosedQuery(owner, scope, id);
        }

        private Task RetryRelease(string owner, string scope)
        {
            string key = ReleaseKey(owner, scope);
            string id = ClosedQueries(key).FirstOrDefault(item => !Releasing.Contains(key + "/" + item));
            return id == null ? Task.CompletedTask : ReleaseClosedQuery(owner, scope, id);
        }

        private async Task ReleaseClosedQuery(string owner, string scope, string id)
        {
            string releaseKey = ReleaseKey(owner, scope) + "/" + id;
            if (!IsCurrentIdentity(owner) || !Releasing.Add(releaseKey))
                return;
            try
            {
                using var cancellation = new CancellationTokenSource(CloseGrace);
                JObject response = await send("release_query", new JObject { ["id"] = id }, cancellation.Token);
                if ((response.Value<string>("scope") ?? scope) == scope)
                    RemoveRelease(owner, scope, id);
            }
            catch (Exception)
            {
                // The next verified overview for this owner may retry this idempotent release.
            }
            finally
            {
                Releasing.Remove(releaseKey);
            }
        }

        private void StopWaiting()
        {
            var cancellation = pending;
            string action = pendingAction;
            pending = null;
            pendingAction = null;
            waitClock.Pause();
            waitStatus.text = "";
            if (pendingCreatesQuery || action == "release_query")
                cancellation?.CancelAfter(CloseGrace);
            else
                cancellation?.Cancel();
            pendingCreatesQuery = false;

            if (!disposed)
            {
                if (cancellation != null)
                {
                    const string stopped =
                        "Request wait stopped; accepted server work may continue. The remote outcome is unknown. Refresh before repeating a change.";
                    if (McpReferenceExplorer.Handles(action))
                        explorer.StopWaiting(stopped);
                    else
                        Feedback(action, stopped);
                }
                UpdateControls();
            }
        }

        private void FormFeedback(string text, VisualElement field = null)
        {
            formMessage.text = text;
            formMessage.RemoveFromClassList("hidden");
            root.Q<Foldout>("graph-transfer").value = true;
            root.Q<Foldout>("graph-item-editor").value = true;
            field?.Focus();
            root.schedule.Execute(() =>
            {
                if (disposed || !visible)
                    return;
                for (var parent = root.parent; parent != null; parent = parent.parent)
                    if (parent is ScrollView scroll)
                    {
                        scroll.ScrollTo(pendingAction == "import_config" ? waitFeedback : formMessage);
                        break;
                    }
            });
        }

        private void Feedback(string action, string text, bool retryPage = false)
        {
            if (McpReferenceExplorer.Handles(action))
                explorer.Failed(action, text, retryPage);
            else if (action == "import_config")
                FormFeedback(text);
            else
            {
                message.RemoveFromClassList("hidden");
                message.text = text;
            }
        }

        private string Kind =>
            kind.index == 1 ? "source"
            : kind.index == 2 ? "policy"
            : "rule";

        private void SourceFields()
        {
            sourceEnabled.EnableInClassList("hidden", Kind != "source");
            reauthorize.EnableInClassList("hidden", Kind != "source");
            itemId.EnableInClassList("hidden", Kind == "policy");
            respectGitignore.EnableInClassList("hidden", Kind != "policy");
            policyExclude.EnableInClassList("hidden", Kind != "policy");
        }

        private void SyncPolicyFields()
        {
            try
            {
                JObject config = JObject.Parse(payload.value ?? "{}");
                respectGitignore.SetValueWithoutNotify(
                    config["respect_gitignore"]?.Type == JTokenType.Boolean ? config.Value<bool>("respect_gitignore") : true
                );
                policyExclude.SetValueWithoutNotify(config["exclude"] is JArray patterns ? string.Join("\n", patterns.Values<string>()) : "");
            }
            catch (Exception error) when (error is JsonException || error is InvalidCastException || error is ArgumentException)
            {
                // Keep invalid JSON editable and retain the last valid field values.
            }
        }

        private void EditPolicy()
        {
            if (Kind != "policy")
                return;
            try
            {
                JObject config = JObject.Parse(payload.value ?? "{}");
                config["respect_gitignore"] = respectGitignore.value;
                config["exclude"] = new JArray((policyExclude.value ?? "").Replace("\r\n", "\n").Split('\n').Where(pattern => pattern.Length != 0));
                payload.value = config.ToString(Formatting.Indented);
            }
            catch (JsonReaderException error)
            {
                FormFeedback(
                    $"Invalid JSON at line {error.LineNumber}, column {error.LinePosition}. Correct the JSON before editing collection fields.",
                    payload
                );
            }
        }

        private static VisualElement Box(VisualElement parent, string className)
        {
            var element = new VisualElement();
            element.AddToClassList(className);
            parent.Add(element);
            return element;
        }

        private static Label Metric(VisualElement parent, string title)
        {
            var card = Box(parent, "graph-metric");
            var value = Text(card, "—");
            value.AddToClassList("graph-metric-value");
            Text(card, title).AddToClassList("graph-muted");
            return value;
        }

        private void UpdateControls()
        {
            bool idle = pending == null;
            explorer?.SetAvailable(idle && viewIdentity != null);
            stopWaiting.SetEnabled(!idle);
            waitFeedback.EnableInClassList("hidden", idle);
            foreach (var button in buttons)
                button.SetEnabled(idle && (button.name == "graph-refresh" || viewIdentity != null));
            foreach (var button in sourceAccessButtons)
                button.SetEnabled(idle && viewIdentity != null);
            root.Q<Button>("graph-next")?.SetEnabled(idle && nextAfter != null);
            root.Q<Button>("graph-copy")?.SetEnabled(idle && exportPage != null);
            foreach (
                var field in new VisualElement[]
                {
                    kind,
                    itemId,
                    payload,
                    expectedVersion,
                    reauthorize,
                    sourceEnabled,
                    respectGitignore,
                    policyExclude,
                    configurationRows,
                }
            )
                field.SetEnabled(idle && viewIdentity != null);
        }

        private static Label Text(VisualElement parent, string text, string name = null)
        {
            var label = new Label(text) { name = name, enableRichText = false };
            label.AddToClassList("graph-note");
            parent.Add(label);
            return label;
        }

        private Button AddButton(VisualElement parent, string text, string name, Func<Task> operation)
        {
            var button = new Button(async () =>
            {
                try
                {
                    await operation();
                }
                catch (Exception)
                {
                    if (!disposed && visible)
                    {
                        message.RemoveFromClassList("hidden");
                        message.text = "Check the configuration fields and retry.";
                    }
                }
            })
            {
                text = text,
                name = name,
            };
            buttons.Add(button);
            parent.Add(button);
            return button;
        }

        private void ConfigurationChanged(string key)
        {
            if (
                key == nameof(EditorConfigurationCache.UseHttpTransport)
                || key == nameof(EditorConfigurationCache.HttpBaseUrl)
                || key == nameof(EditorConfigurationCache.HttpRemoteBaseUrl)
                || key == nameof(EditorConfigurationCache.HttpTransportScope)
                || key == "ApiKey"
                || key == "All"
            )
            {
                if (viewIdentity != null && !IsCurrentIdentity())
                    Invalidate();
            }
        }

        private void Invalidate()
        {
            StopWaiting();
            drafts.Clear();
            QueueRelease(viewIdentity, viewScope, explorer.OwnedQueryId);
            explorer.Clear();
            viewScope = null;
            viewIdentity = null;
            identity.text = "Connection changed · refresh to verify this account";
            identity.tooltip = null;
            status.text = "Refresh required";
            summary.AddToClassList("hidden");
            metrics.AddToClassList("hidden");
            sourceSummary.AddToClassList("hidden");
            updated.AddToClassList("hidden");
            summary.EnableInClassList("graph-attention", false);
            summary.EnableInClassList("graph-current", false);
            summaryDetail.text = "The previous view was cleared to keep accounts and Editors separate.";
            readyCount.text = pendingCount.text = issueCount.text = diskCount.text = "—";
            updated.text = "Updates on request";
            storage.text = message.text = "";
            providers.Clear();
            sourceAccessButtons.Clear();
            configurationRows.Clear();
            nextAfter = exportKind = exportPage = null;
            RestoreDraft(null);
            UpdateControls();
        }

        internal void SetVisible(bool value)
        {
            if (disposed || visible == value)
                return;
            visible = value;
            if (!value)
                StopWaiting();
            else if (viewIdentity != null && !IsCurrentIdentity())
                Invalidate();
        }

        private Task Export(bool next)
        {
            if (next && (nextAfter == null || exportKind != Kind))
            {
                message.text = "Read the first page, then continue while another page is available.";
                return Task.CompletedTask;
            }
            return Run(
                "export_config",
                new JObject
                {
                    ["kind"] = Kind,
                    ["after"] = next ? nextAfter : "",
                    ["limit"] = 20,
                }
            );
        }

        private Task Import()
        {
            JObject config;
            try
            {
                config = JObject.Parse(payload.value ?? "");
            }
            catch (JsonReaderException error)
            {
                FormFeedback($"Invalid JSON at line {error.LineNumber}, column {error.LinePosition}. Enter a JSON object and retry.", payload);
                return Task.CompletedTask;
            }
            if (Kind != "policy" && string.IsNullOrWhiteSpace(itemId.value))
            {
                FormFeedback("Enter an item ID before applying this configuration.", itemId);
                return Task.CompletedTask;
            }
            if (expectedVersion.value < 0)
            {
                FormFeedback("Destination version must be zero or greater.", expectedVersion);
                return Task.CompletedTask;
            }
            var options = new JObject
            {
                ["kind"] = Kind,
                ["id"] = Kind == "policy" ? "policy" : itemId.value,
                ["config"] = config,
                ["expected_version"] = expectedVersion.value,
            };
            if (Kind == "source")
            {
                options["reauthorize"] = reauthorize.value;
                options["enabled"] = sourceEnabled.value;
            }
            return Run("import_config", options);
        }

        internal async Task Run(string action, JObject options)
        {
            if (disposed || !visible || pending != null)
                return;
            string before;
            try
            {
                before = connectionIdentity();
            }
            catch
            {
                Invalidate();
                Feedback("overview", "Check the connection before retrying this request.");
                return;
            }
            if (viewIdentity == null || viewIdentity != before)
                Invalidate();
            if (action != "overview" && viewIdentity != before)
            {
                Invalidate();
                return;
            }
            using var cancellation = new CancellationTokenSource();
            pending = cancellation;
            pendingAction = action;
            bool createsQuery = (action == "impact" || action == "path") && options["cursor"] == null;
            pendingCreatesQuery = createsQuery;
            string scope = viewScope;
            string releaseId = action == "release_query" ? options.Value<string>("id") : null;
            string releaseKey = releaseId == null ? null : ReleaseKey(before, scope) + "/" + releaseId;
            if (releaseKey != null && !Releasing.Add(releaseKey))
            {
                pending = null;
                pendingAction = null;
                return;
            }
            var feedbackParent =
                action == "import_config" ? formMessage.parent
                : McpReferenceExplorer.Handles(action) ? explorer.FeedbackParent(action)
                : action == "export_config" ? configurationRows.parent
                : action == "cleanup" ? storage.parent
                : toolbar;
            if (action == "import_config")
                feedbackParent.Insert(feedbackParent.IndexOf(formMessage) + 1, waitFeedback);
            else
                feedbackParent.Add(waitFeedback);
            waitStarted = DateTime.UtcNow;
            waitStatus.text = "Waiting 0s";
            waitClock.Resume();
            UpdateControls();
            if (McpReferenceExplorer.Handles(action))
                explorer.Waiting(action);
            else
                Feedback(action, "Working… Stop waiting abandons this wait; server work may continue.");
            try
            {
                string diagnosticOwner = diagnosticGraph.Identity();
                JObject data = await send(action, options, cancellation.Token);
                string responseScope = data.Value<string>("scope");
                if (releaseKey != null && (responseScope ?? scope) == scope)
                    RemoveRelease(before, scope, releaseId);
                if (disposed || !visible || cancellation.IsCancellationRequested || !ReferenceEquals(pending, cancellation))
                {
                    if (createsQuery)
                        RetireQuery(before, responseScope ?? scope, data.Value<string>("query_id"));
                    if (releaseKey != null && explorer.OwnedQueryId == releaseId && !disposed && IsCurrentIdentity(before) && viewScope == scope)
                    {
                        explorer.Receive("release_query", data);
                        UpdateControls();
                    }
                    return;
                }
                if (!IsCurrentIdentity(before) || (scope != null && responseScope != null && responseScope != scope))
                {
                    if (createsQuery)
                        QueueRelease(before, responseScope ?? scope, data.Value<string>("query_id"));
                    Invalidate();
                    return;
                }
                viewIdentity = before;
                viewScope = responseScope ?? scope;
                if (action != "release_query" && explorer.RevisionChanged(data))
                {
                    RetireQuery(before, scope, explorer.OwnedQueryId);
                    explorer.Clear();
                    if (action == "explain" || options["cursor"] != null)
                    {
                        Feedback(action == "explain" ? "query" : action, "The graph revision changed. Explore again for current evidence.");
                        return;
                    }
                }
                diagnosticGraph.Record(diagnosticOwner, data["graph_status"] as JObject);
                Render(data);
                updated.RemoveFromClassList("hidden");
                updated.text = "Updated " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                if (McpReferenceExplorer.Handles(action))
                {
                    explorer.Receive(action, data, createsQuery);
                    message.AddToClassList("hidden");
                }
                else if (action == "export_config")
                {
                    exportKind = data.Value<string>("kind");
                    nextAfter = data.Value<string>("next_after");
                    exportPage = new JObject
                    {
                        ["schema_version"] = 1,
                        ["kind"] = exportKind,
                        ["items"] = data["items"].DeepClone(),
                        ["next_after"] = nextAfter,
                    }.ToString(Formatting.Indented);
                    configurationRows.Clear();
                    foreach (JObject item in (JArray)data["items"])
                    {
                        var row = new Button(() => LoadItem(item))
                        {
                            text = item.Value<string>("id") + "   ·   v" + item.Value<int>("version") + "   ·   Edit",
                            enableRichText = false,
                        };
                        configurationRows.Add(row);
                    }
                    message.text =
                        nextAfter == null ? "Settings loaded. Select an item to edit." : "Settings loaded. More items are available on the next page.";
                }
                else if (action == "cleanup")
                    message.text =
                        "Removed "
                        + data["completed_queries_removed"]
                        + " completed queries, "
                        + (data.Value<int?>("automatic_receipts_removed") ?? 0)
                        + " automatic receipts and "
                        + data["abandoned_staging_removed"]
                        + " abandoned staging records. More: "
                        + data["more"]
                        + ". SQLite space is reusable.";
                else if (action == "import_config")
                {
                    expectedVersion.SetValueWithoutNotify(data.Value<int>("version"));
                    reauthorize.SetValueWithoutNotify(false);
                    draftDirty = false;
                    FormFeedback("Item updated. Refresh to inspect reconciliation progress.");
                }
                else
                    message.text =
                        action == "retry"
                            ? "Collection retry scheduled. Refresh to inspect progress."
                            : "Status loaded. Provider freshness is reported separately from native progress.";
                if (action == "overview")
                    message.AddToClassList("hidden");
                if (action == "overview" || action == "status" || McpReferenceExplorer.Handles(action))
                    explorer.SetCollectionHint(data["graph_status"]?.Value<string>("hint"));
                if (action == "overview")
                    _ = RetryRelease(before, viewScope);
            }
            catch (OperationCanceledException error)
            {
                if (createsQuery && error is McpReferenceGraphClient.DetachedReply late && late.Owner == before)
                    RetireQuery(before, late.Scope ?? scope, late.QueryId);
                if (!disposed && visible && ReferenceEquals(pending, cancellation))
                {
                    if (!IsCurrentIdentity(before))
                        Invalidate();
                    else
                        Feedback(action, "Request wait stopped; accepted server work may continue. Refresh before repeating a change.");
                }
            }
            catch (UnauthorizedAccessException error)
            {
                if (!disposed && visible && ReferenceEquals(pending, cancellation))
                {
                    Invalidate();
                    message.RemoveFromClassList("hidden");
                    message.text = error.Message;
                }
            }
            catch (McpReferenceGraphClient.GraphChangedException error) when (McpReferenceExplorer.Handles(action) || action == "overview")
            {
                if (!disposed && visible && ReferenceEquals(pending, cancellation))
                {
                    Invalidate();
                    Feedback("overview", error.Message);
                }
            }
            catch (HttpRequestException)
            {
                if (!disposed && visible && ReferenceEquals(pending, cancellation))
                {
                    if (!IsCurrentIdentity(before))
                        Invalidate();
                    else
                        Feedback(action, "The graph service could not be reached.", options["cursor"] != null);
                }
            }
            catch (InvalidOperationException error)
            {
                if (!disposed && visible && ReferenceEquals(pending, cancellation))
                {
                    if (!IsCurrentIdentity(before))
                        Invalidate();
                    else
                        Feedback(action, error.Message);
                }
            }
            catch (Exception)
            {
                if (!disposed && visible && ReferenceEquals(pending, cancellation))
                {
                    if (!IsCurrentIdentity(before))
                        Invalidate();
                    else
                        Feedback(action, "Graph request failed. Check the connection and refresh; no automatic retry was issued.");
                }
            }
            finally
            {
                if (releaseKey != null)
                    Releasing.Remove(releaseKey);
                if (ReferenceEquals(pending, cancellation))
                {
                    pending = null;
                    pendingAction = null;
                    pendingCreatesQuery = false;
                    waitClock.Pause();
                    waitStatus.text = "";
                }
                if (!disposed)
                    UpdateControls();
            }
        }

        internal void Render(JObject data)
        {
            var label = data["identity"];
            if (label != null)
            {
                identity.text =
                    (label.Value<string>("mode") == "remote" ? "Remote account " : "Local account ")
                    + Short(label["principal"])
                    + "   ·   Editor "
                    + Short(label["instance_id"])
                    + "   ·   Project "
                    + Short(label["project_id"]);
                identity.tooltip = "Account: " + label["principal"] + "\nEditor: " + label["instance_id"] + "\nProject: " + label["project_id"];
            }
            var graph = data["graph_status"];
            if (graph == null)
                return;
            summary.RemoveFromClassList("hidden");
            metrics.RemoveFromClassList("hidden");
            sourceSummary.RemoveFromClassList("hidden");
            long errors = graph?.Value<long?>("errors") ?? 0;
            string workerError = graph?.Value<string>("worker_error");
            string phase = graph["progress"]?.Value<string>("phase");
            bool failed = errors > 0 || !string.IsNullOrEmpty(workerError) || phase == "error";
            bool current = graph?.Value<bool?>("native_current") == true;
            status.text =
                failed ? "Collection needs attention"
                : current ? "Editor references are up to date"
                : phase == "waiting_for_editor" ? "Waiting for the Editor"
                : "Collecting references";
            summary.EnableInClassList("graph-attention", failed);
            summary.EnableInClassList("graph-current", !failed && current);
            summaryDetail.text = graph.Value<string>("hint")
                ?? (
                    failed ? "Some evidence is incomplete. Review the source status below, fix access or compilation, then retry."
                    : current ? "Native collection is current. External sources keep their own verification time."
                    : "Refresh to see the latest collection status."
                );
            if (!string.IsNullOrEmpty(workerError))
                summaryDetail.text += "\n" + workerError;
            readyCount.text = Number(graph?["ready"]);
            pendingCount.text = Number(graph?["pending"]);
            issueCount.text = Number(graph?["errors"]);
            if (data["storage"] != null)
            {
                diskCount.text = Bytes(data["storage"]["allocated_bytes"]);
                storage.text =
                    "Database: "
                    + diskCount.text
                    + "   ·   Reusable space: "
                    + Bytes(data["storage"]["reusable_bytes"])
                    + "\nWAL files are excluded. Cleanup reuses space without blocking on a database shrink."
                    + "\nMemory caches: catalog "
                    + Presence(data["memory"]?["catalog_cached"])
                    + ", analysis "
                    + Presence(data["memory"]?["analysis_cached"])
                    + ". Heap bytes are not measured.";
                if (data["jobs"] is JObject jobs)
                    foreach (var job in jobs.Properties())
                    {
                        string title =
                            job.Name == "graph_queries" ? "Queries"
                            : job.Name == "graph_snapshots" ? "Snapshots"
                            : job.Name == "graph_mutations" ? "Mutation receipts"
                            : "Runtime captures";
                        var counts = ((JObject)job.Value)
                            .Properties()
                            .Select(p =>
                                (
                                    p.Name == "0" ? "active"
                                    : p.Name == "1" ? "completed"
                                    : p.Name.Replace('_', ' ')
                                )
                                + " "
                                + Number(p.Value)
                            );
                        storage.text += "\n" + title + ": " + string.Join(", ", counts);
                    }
            }
            providers.Clear();
            sourceAccessButtons.Clear();
            Provider(
                "Unity assets & scripts",
                current ? "Current" : "Collecting",
                "Revision " + graph?["revision"] + " · " + (graph?["progress"]?.Value<string>("phase") ?? "not started").Replace('_', ' '),
                false
            );
            if (graph?["providers"] is JObject providerRows)
                foreach (var provider in providerRows.Properties())
                {
                    var value = provider.Value;
                    string state = value.Value<string>("state");
                    long failures = value.Value<long?>("errors") ?? 0;
                    string error = value.Value<string>("error");
                    bool issue = failures > 0 || state == "failed" || !string.IsNullOrEmpty(error);
                    bool addressables = provider.Name == "addressables";
                    string title = addressables ? "Addressables" : "External source · " + provider.Name.Replace("external:", "");
                    string badge =
                        issue ? "Needs attention"
                        : state == "verified_at_scan" ? "Verified at scan"
                        : state == "available" ? "Available"
                        : "Not verified";
                    string detail = error;
                    if (addressables && value["states"] is JObject states)
                    {
                        detail = string.Join(" · ", states.Properties().Select(p => p.Name.Replace('_', ' ') + ": " + Number(p.Value)));
                        if (states.HasValues && !issue)
                            badge = states["available"] != null ? "Available" : "Partial coverage";
                    }
                    long? checkedAt = value.Value<long?>("last_verified_at");
                    if (checkedAt.HasValue && checkedAt > 0)
                        detail =
                            (string.IsNullOrEmpty(detail) ? "" : detail + "\n")
                            + "Last verified "
                            + DateTimeOffset.FromUnixTimeSeconds(checkedAt.Value).ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
                    Provider(
                        title,
                        badge,
                        string.IsNullOrEmpty(detail)
                            ? (
                                badge == "Available"
                                    ? "Catalog information is available for reference analysis."
                                    : "Refresh or retry collection to check this source."
                            )
                            : detail,
                        issue,
                        !addressables
                    );
                }
        }

        private void Provider(string title, string badge, string detail, bool issue, bool sourceAccess = false)
        {
            var card = Box(providers, "graph-provider");
            var heading = Box(card, "graph-provider-heading");
            Text(heading, title).AddToClassList("graph-provider-title");
            var state = Text(heading, badge);
            state.AddToClassList("graph-badge");
            state.EnableInClassList("graph-badge-warning", issue);
            Text(card, detail).AddToClassList("graph-muted");
            if (issue && sourceAccess)
            {
                var button = new Button(ReviewSourceAccess) { text = "Review source access", name = "graph-review-source-access" };
                card.Add(button);
                sourceAccessButtons.Add(button);
            }
        }

        private void ReviewSourceAccess()
        {
            if (disposed || !visible || pending != null)
                return;
            if (!IsCurrentIdentity())
            {
                Invalidate();
                return;
            }
            root.Q<Foldout>("graph-transfer").value = true;
            kind.value = "External sources";
            root.schedule.Execute(() =>
            {
                if (disposed || !visible)
                    return;
                kind.Focus();
                for (var parent = root.parent; parent != null; parent = parent.parent)
                    if (parent is ScrollView scroll)
                    {
                        scroll.ScrollTo(kind);
                        break;
                    }
            });
        }

        private static string Short(JToken value)
        {
            string text = value?.ToString() ?? "unknown";
            return text.Length <= 24 ? text : text.Substring(0, 12) + "…";
        }

        private static string Number(JToken value) => (value?.Value<long>() ?? 0).ToString("N0", CultureInfo.CurrentCulture);

        private static string Presence(JToken value) => value?.Value<bool>() == true ? "loaded" : "not retained";

        private static string Bytes(JToken value)
        {
            double bytes = value?.Value<double>() ?? 0;
            return bytes >= 1073741824 ? (bytes / 1073741824).ToString("0.0", CultureInfo.CurrentCulture) + " GiB"
                : bytes >= 1048576 ? (bytes / 1048576).ToString("0.0", CultureInfo.CurrentCulture) + " MiB"
                : (bytes / 1024).ToString("0.0", CultureInfo.CurrentCulture) + " KiB";
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            visible = false;
            StopWaiting();
            RetireQuery(viewIdentity, viewScope, explorer.OwnedQueryId);
            drafts.Clear();
            DiagnosticsRequested = null;
            EditorConfigurationCache.Instance.OnConfigurationChanged -= ConfigurationChanged;
            buttons.Clear();
            sourceAccessButtons.Clear();
            root.Clear();
        }
    }
}
