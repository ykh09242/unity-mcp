using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows.Components.Activity
{
    internal sealed class McpActivitySection : IDisposable
    {
        private readonly VisualElement root,
            list,
            selection,
            paging;
        private readonly Label empty;
        private readonly Dictionary<(string owner, string id), RowView> views = new();
        private readonly HashSet<(string owner, string id)> retained = new();
        private readonly List<(string owner, string id)> removed = new();
        private readonly List<RowView> ordered = new();
        private const int PageSize = 25;
        private const string AllStates = "All states",
            AllOwners = "All owners";
        private readonly DropdownField stateFilter,
            ownerFilter;
        private readonly Label pageLabel,
            selectedSummary;
        private readonly Button previous,
            next,
            selectedEvidence,
            selectedCancel,
            selectedReturn;
        private IVisualElementScheduledItem reveal;
        private List<OperationActivityRow> snapshot = new();
        private readonly List<OperationActivityRow> matching = new();
        private int page;
        private string selectedOwner,
            selectedId,
            selectedRetainedSummary;
        private (bool state, bool owner) returnClears;
        private bool emptyShown = true;
        private readonly Func<List<OperationActivityRow>> capture;
        private readonly Func<long> revision;
        private readonly Action<OperationActivityRow> cancel,
            evidence;
        private readonly IVisualElementScheduledItem tick;
        private long observed = -1;
        private bool visible,
            disposed;
        internal int CaptureCount { get; private set; }
        internal event Action DiagnosticsRequested;

        internal bool HasDiagnosticSelection => !disposed && selectedId != null;

        internal Newtonsoft.Json.Linq.JObject CaptureDiagnosticSelection()
        {
            if (!HasDiagnosticSelection)
                return null;
            // Hidden panels stop ticking; the job may have finished or left retention.
            var rows = observed == revision() ? snapshot : capture();
            return McpDiagnosticBundle.OperationSummary(rows?.FirstOrDefault(row => row.Owner == selectedOwner && row.Id == selectedId));
        }

        internal McpActivitySection(
            VisualElement root,
            Func<List<OperationActivityRow>> capture = null,
            Func<long> revision = null,
            Action<OperationActivityRow> cancel = null,
            Action<OperationActivityRow> evidence = null
        )
        {
            this.root = root;
            this.capture = capture ?? OperationActivity.Capture;
            this.revision = revision ?? (() => OperationActivity.Revision);
            this.cancel = cancel ?? RequestCancellation;
            this.evidence = evidence ?? OperationEvidenceWindow.Show;
            root.AddToClassList("activity-section");
            root.RegisterCallback<FocusInEvent>(OnFocusIn);
            var title = new Label("Activity in this Editor") { name = "activity-heading" };
            title.AddToClassList("section-title");
            root.Add(title);
            AddText("Project: " + Path.GetFileName(Path.GetDirectoryName(Application.dataPath)), "activity-project");
            AddText("Tests, builds, Play scenarios, packages and asset generation. Client wait timeouts do not stop these jobs.", "activity-scope");
            var filters = new VisualElement();
            filters.AddToClassList("activity-filters");
            root.Add(filters);
            stateFilter = new DropdownField("State", new List<string> { AllStates, "Active", "Failed", "Finished" }, 0) { name = "activity-state-filter" };
            ownerFilter = new DropdownField("Owner", new List<string> { AllOwners }, 0) { name = "activity-owner-filter" };
            filters.Add(stateFilter);
            filters.Add(ownerFilter);
            stateFilter.RegisterValueChangedCallback(_ =>
            {
                page = 0;
                RenderRows();
            });
            ownerFilter.RegisterValueChangedCallback(_ =>
            {
                page = 0;
                RenderRows();
            });
            root.Add(new Button(() => DiagnosticsRequested?.Invoke()) { text = "Diagnostic bundle", name = "activity-diagnostics" });
            selection = new VisualElement { name = "activity-selection" };
            selection.style.display = DisplayStyle.None;
            root.Add(selection);
            selectedSummary = new Label
            {
                name = "activity-selected-summary",
                enableRichText = false,
                focusable = true,
            };
            selectedSummary.AddToClassList("activity-note");
            selection.Add(selectedSummary);
            var selectionActions = new VisualElement();
            selectionActions.AddToClassList("activity-actions");
            selection.Add(selectionActions);
            selectedEvidence = new Button(() =>
            {
                var row = Selected();
                if (row != null)
                    this.evidence(row);
            })
            {
                text = "Open evidence",
                name = "activity-selected-evidence",
            };
            selectedEvidence.SetEnabled(false);
            selectionActions.Add(selectedEvidence);
            selectedCancel = new Button(() =>
            {
                var row = Selected();
                if (row?.CanCancel == true)
                    this.cancel(row);
            })
            {
                text = "Request cancellation",
                name = "activity-cancel",
            };
            selectionActions.Add(selectedCancel);
            selectionActions.Add(
                new Button(() => EditorGUIUtility.systemCopyBuffer = selectedSummary.text) { text = "Copy summary", name = "activity-copy-summary" }
            );
            selectedReturn = new Button(ReturnToRow) { text = "Back to job", name = "activity-return" };
            selectedReturn.SetEnabled(false);
            selectionActions.Add(selectedReturn);
            paging = new VisualElement { name = "activity-paging" };
            paging.AddToClassList("activity-actions");
            paging.style.display = DisplayStyle.None;
            root.Add(paging);
            previous = new Button(() =>
            {
                page--;
                RenderRows();
            })
            {
                text = "Previous",
                name = "activity-previous",
            };
            next = new Button(() =>
            {
                page++;
                RenderRows();
            })
            {
                text = "Next",
                name = "activity-next",
            };
            pageLabel = new Label { name = "activity-page" };
            paging.Add(previous);
            paging.Add(pageLabel);
            paging.Add(next);
            empty = AddText("No recent operations. Run a test, build, Play scenario or generation task to see progress here.", "activity-empty");
            list = new VisualElement { name = "activity-rows" };
            root.Add(list);
            AddText(
                "Rows follow each owner's retention. Build rows reset on domain reload; retained reports remain available through report_history. A missing row is not proof of cancellation.",
                "activity-retention"
            );
            tick = root.schedule.Execute(Tick).Every(1000);
            tick.Pause();
        }

        private Label AddText(string text, string name)
        {
            var label = new Label(text) { name = name, enableRichText = false };
            label.AddToClassList("activity-note");
            root.Add(label);
            return label;
        }

        internal void SetVisible(bool value)
        {
            if (disposed || visible == value)
                return;
            visible = value;
            if (value)
            {
                observed = -1;
                Tick();
                tick.Resume();
            }
            else
            {
                tick.Pause();
                reveal?.Pause();
            }
        }

        internal void Tick()
        {
            if (!visible || disposed)
                return;
            long current = revision();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (current != observed)
            {
                snapshot = capture() ?? new List<OperationActivityRow>();
                CaptureCount++;
                observed = current;
                var owners = snapshot
                    .Select(row => row.Owner)
                    .Where(owner => !string.IsNullOrEmpty(owner))
                    .Distinct()
                    .OrderBy(owner => owner, StringComparer.Ordinal)
                    .ToList();
                if (ownerFilter.value != AllOwners && !owners.Contains(ownerFilter.value))
                    owners.Add(ownerFilter.value);
                owners.Insert(0, AllOwners);
                if (!ownerFilter.choices.SequenceEqual(owners))
                    ownerFilter.choices = owners;
                RenderRows();
            }
            foreach (var view in views.Values)
                if (view.Active)
                    view.UpdateElapsed(now);
        }

        private bool MatchesOwner(OperationActivityRow row) => ownerFilter.value == AllOwners || row.Owner == ownerFilter.value;

        private bool MatchesState(OperationActivityRow row)
        {
            switch (stateFilter.value)
            {
                case "Active":
                    return row.Active;
                case "Finished":
                    return !row.Active;
                case "Failed":
                    return row.State == "failed" || row.State == "error" || row.State == "interrupted" || row.State == "timed_out";
                default:
                    return true;
            }
        }

        private OperationActivityRow Selected() => snapshot.FirstOrDefault(row => row.Owner == selectedOwner && row.Id == selectedId);

        private void Select(OperationActivityRow row)
        {
            selectedOwner = row.Owner;
            selectedId = row.Id;
            RenderSelection();
            Reveal(selectedSummary);
        }

        private void Reveal(VisualElement target)
        {
            reveal?.Pause();
            var source = root.focusController?.focusedElement;
            int attempts = 0;
            // A newly attached row or newly visible summary can have no layout on the first scheduled update.
            reveal = root
                .schedule.Execute(() =>
                {
                    if (disposed || !visible || target.panel != root.panel || root.focusController?.focusedElement != source || ++attempts > 8)
                    {
                        reveal.Pause();
                        return;
                    }
                    if (!(target.layout.height > 0))
                        return;
                    reveal.Pause();
                    target.Focus();
                    root.GetFirstAncestorOfType<ScrollView>()?.ScrollTo(target);
                })
                .Every(1);
        }

        private void OnFocusIn(FocusInEvent evt)
        {
            if (visible && evt.target is VisualElement target)
                root.GetFirstAncestorOfType<ScrollView>()?.ScrollTo(target);
        }

        private void ReturnToRow()
        {
            if (Selected() == null)
                return;
            var shown = returnClears;
            if (observed != revision())
                Tick();
            // A job can finish or expire between the last refresh and activation of Back to job.
            if (Selected() is not { } selected || (!shown.state && returnClears.state) || (!shown.owner && returnClears.owner))
                return;
            if (returnClears.state)
                stateFilter.SetValueWithoutNotify(AllStates);
            if (returnClears.owner)
                ownerFilter.SetValueWithoutNotify(AllOwners);
            RenderRows(returnToSelection: true);
            if (views.TryGetValue((selected.Owner, selected.Id), out var view))
                Reveal(view.Root.Q<Button>("activity-select"));
        }

        private void RenderSelection()
        {
            var selected = Selected();
            selection.style.display = selectedId == null ? DisplayStyle.None : DisplayStyle.Flex;
            selectedEvidence.SetEnabled(selected?.EvidenceId != null);
            selectedCancel.style.display = selected?.CanCancel == true ? DisplayStyle.Flex : DisplayStyle.None;
            selectedCancel.SetEnabled(selected?.CanCancel == true);
            selectedCancel.tooltip = selected?.Cancellation;
            selectedReturn.SetEnabled(selected != null);
            returnClears = (selected != null && !MatchesState(selected), selected != null && !MatchesOwner(selected));
            selectedReturn.text = returnClears switch
            {
                (true, true) => "Clear filters and show job",
                (true, false) => "Clear state filter and show job",
                (false, true) => "Clear owner filter and show job",
                _ => "Back to job",
            };
            if (selected != null)
                selectedSummary.text = selectedRetainedSummary = OperationEvidenceWindow.Summary(selected);
            else if (selectedId != null)
                selectedSummary.text = "Selected operation is no longer retained. Check the owner or saved reports.\n\n" + selectedRetainedSummary;
            foreach (var pair in views)
                pair.Value.Root.EnableInClassList("activity-selected", pair.Key.owner == selectedOwner && pair.Key.id == selectedId);
        }

        private void RenderRows(bool returnToSelection = false)
        {
            if (disposed)
                return;
            matching.Clear();
            foreach (var row in snapshot)
                if (MatchesOwner(row) && MatchesState(row))
                    matching.Add(row);
            if (returnToSelection)
                page = matching.FindIndex(row => row.Owner == selectedOwner && row.Id == selectedId) / PageSize;
            page = Math.Max(0, Math.Min(page, Math.Max(0, (matching.Count - 1) / PageSize)));
            int first = page * PageSize,
                last = Math.Min(first + PageSize, matching.Count);
            pageLabel.text = (matching.Count == 0 ? "0" : (first + 1) + "–" + last) + " of " + matching.Count + " matching · " + snapshot.Count + " retained";
            previous.SetEnabled(page > 0);
            next.SetEnabled(last < matching.Count);
            paging.style.display = matching.Count > PageSize ? DisplayStyle.Flex : DisplayStyle.None;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try
            {
                for (int i = first; i < last; i++)
                {
                    var row = matching[i];
                    var key = (row.Owner, row.Id);
                    if (!retained.Add(key))
                        continue;
                    if (!views.TryGetValue(key, out var view))
                    {
                        view = new RowView(row.Key, Select);
                        views.Add(key, view);
                        list.Add(view.Root);
                    }
                    view.Update(row, now);
                    ordered.Add(view);
                }
                foreach (var pair in views)
                    if (!retained.Contains(pair.Key))
                    {
                        pair.Value.Root.RemoveFromHierarchy();
                        removed.Add(pair.Key);
                    }
                foreach (var key in removed)
                    views.Remove(key);
                for (int i = 0; i < ordered.Count; i++)
                    if (list[i] != ordered[i].Root)
                        ordered[i].Root.PlaceBehind(list[i]);
                bool showEmpty = matching.Count == 0;
                if (showEmpty != emptyShown)
                {
                    empty.style.display = showEmpty ? DisplayStyle.Flex : DisplayStyle.None;
                    emptyShown = showEmpty;
                }
                empty.text =
                    snapshot.Count == 0
                        ? "No recent operations. Run a test, build, Play scenario or generation task to see progress here."
                        : "No jobs match these filters. Change the filters to inspect other retained jobs.";
                RenderSelection();
            }
            finally
            {
                retained.Clear();
                removed.Clear();
                ordered.Clear();
            }
        }

        private static void RequestCancellation(OperationActivityRow row)
        {
            if (
                EditorUtility.DisplayDialog(
                    "Request cancellation",
                    "Request cancellation for " + row.Id + "? The owner determines when native work has stopped.",
                    "Request cancellation",
                    "Keep running"
                )
            )
                OperationEvidenceWindow.ShowResult("Cancellation request", OperationActivity.Cancel(row), row);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            visible = false;
            tick.Pause();
            reveal?.Pause();
            root.UnregisterCallback<FocusInEvent>(OnFocusIn);
            DiagnosticsRequested = null;
            snapshot = new List<OperationActivityRow>();
            matching.Clear();
            views.Clear();
            retained.Clear();
            removed.Clear();
            ordered.Clear();
            root.Clear();
        }

        private sealed class RowView
        {
            internal readonly VisualElement Root = new();
            private readonly Label title = new(),
                state = new(),
                elapsed = new();
            private readonly OperationActivityRow row = new();
            private bool initialized;
            internal bool Active => row.Active;
            private long lastSecond = long.MinValue;

            internal RowView(string key, Action<OperationActivityRow> onSelect)
            {
                Root.name = "activity-" + key;
                Root.AddToClassList("activity-card");
                foreach (var label in new[] { title, state, elapsed })
                {
                    label.enableRichText = false;
                    label.AddToClassList("activity-note");
                    Root.Add(label);
                }
                title.AddToClassList("activity-title");
                state.AddToClassList("activity-state");
                var actions = new VisualElement();
                actions.AddToClassList("activity-actions");
                Root.Add(actions);
                actions.Add(new Button(() => onSelect(row)) { text = "Inspect", name = "activity-select" });
            }

            internal void Update(OperationActivityRow value, long now)
            {
                if (!initialized || row.Operation != value.Operation)
                    title.text = value.Operation;
                if (!initialized || row.Owner != value.Owner || row.Id != value.Id)
                    Root.tooltip = value.Owner + " · " + value.Id;
                if (!initialized || row.Active != value.Active)
                    Root.EnableInClassList("activity-active", value.Active);
                if (!initialized || row.State != value.State || row.Phase != value.Phase)
                    state.text = value.Owner + " · " + value.State + " · " + value.Phase;
                bool elapsedChanged = !initialized || row.Started != value.Started || row.Finished != value.Finished || row.Active != value.Active;
                row.Owner = value.Owner;
                row.Id = value.Id;
                row.Operation = value.Operation;
                row.State = value.State;
                row.Phase = value.Phase;
                row.Detail = value.Detail;
                row.Cancellation = value.Cancellation;
                row.EvidenceId = value.EvidenceId;
                row.CanCancel = value.CanCancel;
                row.Active = value.Active;
                row.Started = value.Started;
                row.Finished = value.Finished;
                initialized = true;
                if (elapsedChanged)
                    UpdateElapsed(now);
            }

            internal void UpdateElapsed(long now)
            {
                long seconds = row.Started <= 0 ? -1 : Math.Max(0, ((row.Active ? now : row.Finished ?? row.Started) - row.Started) / 1000);
                if (seconds == lastSecond)
                    return;
                lastSecond = seconds;
                elapsed.text = seconds < 0 ? "Elapsed time unavailable" : "Elapsed: " + TimeSpan.FromSeconds(seconds).ToString("g");
            }
        }
    }

    internal sealed class OperationEvidenceWindow : EditorWindow
    {
        [SerializeField]
        private string owner,
            operationId,
            evidenceId,
            projectScope,
            summary,
            heading;
        private string text;
        private object temporaryResult;
        private bool hasTemporaryResult,
            disabled,
            rawVisible;
        private int identity;
        internal Func<OperationActivityRow, object> resolve = null;

        internal static string Summary(OperationActivityRow row) =>
            row.Operation
            + " · "
            + row.Owner
            + " · "
            + row.Id
            + "\nState: "
            + row.State
            + " · Phase: "
            + row.Phase
            + "\n"
            + row.Detail
            + "\n"
            + row.Cancellation;

        internal void SetOperation(OperationActivityRow row)
        {
            identity++;
            disabled = false;
            owner = row.Owner;
            operationId = row.Id;
            evidenceId = row.EvidenceId;
            projectScope = Application.dataPath;
            summary = Summary(row);
            heading = row.Operation + " · " + owner + " · " + operationId;
            string shortId = operationId?.Length > 12 ? operationId.Substring(operationId.Length - 12) : operationId;
            titleContent = new GUIContent(owner + " · " + shortId, heading);
            text = null;
            temporaryResult = null;
            hasTemporaryResult = rawVisible = false;
            if (rootVisualElement.childCount > 0)
                CreateGUI();
        }

        internal static void Show(OperationActivityRow row)
        {
            var window = CreateInstance<OperationEvidenceWindow>();
            window.SetOperation(row);
            window.minSize = new Vector2(360, 180);
            window.Show();
        }

        internal static void ShowResult(string title, object result, OperationActivityRow row = null)
        {
            var window = CreateInstance<OperationEvidenceWindow>();
            if (row != null)
                window.SetOperation(row);
            else
            {
                window.heading = title;
                window.summary = title + ". Open Raw to inspect the result.";
                window.titleContent = new GUIContent(title);
                window.projectScope = Application.dataPath;
            }
            window.temporaryResult = result;
            window.hasTemporaryResult = true;
            window.minSize = new Vector2(360, 180);
            window.Show();
        }

        private string ReadEvidence()
        {
            if (projectScope != Application.dataPath)
                return "Evidence belongs to a different project. Open the operation from this project's Activity page.";
            int request = identity;
            var row = new OperationActivityRow
            {
                Owner = owner,
                Id = operationId,
                EvidenceId = evidenceId,
            };
            object result =
                hasTemporaryResult ? temporaryResult
                : !string.IsNullOrEmpty(owner) ? (resolve ?? OperationActivity.Evidence)(row)
                : null;
            if (disabled || request != identity)
                return null;
            return result is string raw
                ? raw
                : JsonConvert.SerializeObject(result ?? new { observation = "Job no longer retained; evidence is unavailable." }, Formatting.Indented);
        }

        private bool LoadRaw(bool refresh = false)
        {
            if (disabled)
                return false;
            if (text != null && !refresh)
                return true;
            int request = identity;
            string loaded;
            try
            {
                loaded = ReadEvidence();
            }
            catch
            {
                loaded = "Evidence is unavailable. Inspect the existing operation owner or saved reports; no work was restarted.";
            }
            if (disabled || request != identity)
                return false;
            text = loaded;
            rootVisualElement.Q<TextField>("operation-evidence-text")?.SetValueWithoutNotify(text);
            return true;
        }

        private void ShowRaw(bool refresh = false)
        {
            if (!LoadRaw(refresh))
                return;
            rawVisible = true;
            UpdateView();
        }

        private void UpdateView()
        {
            rootVisualElement.Q("operation-evidence-summary").style.display = rawVisible ? DisplayStyle.None : DisplayStyle.Flex;
            rootVisualElement.Q("operation-evidence-raw").style.display = rawVisible ? DisplayStyle.Flex : DisplayStyle.None;
            rootVisualElement.Q<Button>("operation-evidence-summary-tab").SetEnabled(rawVisible);
        }

        private void CreateGUI()
        {
            disabled = false;
            rootVisualElement.Clear();
            string basePath = MCPForUnity.Editor.Helpers.AssetPathUtility.GetMcpPackageRootPath() + "/Editor/Windows/";
            foreach (string path in new[] { "Components/Common.uss", "MCPForUnityEditorWindow.uss" })
            {
                var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(basePath + path);
                if (sheet != null && !rootVisualElement.styleSheets.Contains(sheet))
                    rootVisualElement.styleSheets.Add(sheet);
            }
            rootVisualElement.AddToClassList("mcp-editor");
            rootVisualElement.EnableInClassList("unity-theme-light", !EditorGUIUtility.isProSkin);
            rootVisualElement.EnableInClassList("unity-theme-dark", EditorGUIUtility.isProSkin);
            rootVisualElement.AddToClassList("activity-evidence-window");
            var header = new Label(heading ?? "Operation evidence")
            {
                name = "operation-evidence-heading",
                tooltip = heading ?? "Operation evidence",
                enableRichText = false,
            };
            header.AddToClassList("activity-note");
            header.AddToClassList("activity-title");
            rootVisualElement.Add(header);
            var actions = new VisualElement();
            actions.AddToClassList("activity-actions");
            rootVisualElement.Add(actions);
            actions.Add(
                new Button(() =>
                {
                    rawVisible = false;
                    UpdateView();
                })
                {
                    text = "Summary",
                    name = "operation-evidence-summary-tab",
                }
            );
            actions.Add(new Button(() => ShowRaw()) { text = "Raw", name = "operation-evidence-raw-tab" });
            var refresh = new Button(() => ShowRaw(true)) { text = "Refresh raw", name = "operation-evidence-refresh" };
            refresh.SetEnabled(!string.IsNullOrEmpty(owner) && !hasTemporaryResult);
            actions.Add(refresh);
            actions.Add(
                new Button(() =>
                {
                    if (LoadRaw())
                        EditorGUIUtility.systemCopyBuffer = text;
                })
                {
                    text = "Copy raw evidence",
                    name = "operation-evidence-copy",
                }
            );
            var scroll = new ScrollView();
            scroll.AddToClassList("activity-evidence-scroll");
            rootVisualElement.Add(scroll);
            var details = new Label(summary ?? "This temporary result is unavailable after script reload. Inspect the existing operation from Activity.")
            {
                name = "operation-evidence-summary",
                enableRichText = false,
            };
            details.AddToClassList("activity-note");
            scroll.Add(details);
            var raw = new VisualElement { name = "operation-evidence-raw" };
            scroll.Add(raw);
            raw.Add(
                new TextField
                {
                    name = "operation-evidence-text",
                    value = text ?? "",
                    multiline = true,
                    isReadOnly = true,
                }
            );
            UpdateView();
        }

        private void OnDisable()
        {
            identity++;
            disabled = true;
            text = null;
            temporaryResult = null;
            hasTemporaryResult = rawVisible = false;
            resolve = null;
            rootVisualElement.Clear();
        }
    }
}
