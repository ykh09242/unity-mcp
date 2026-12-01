using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows
{
    internal sealed class McpDiagnosticWindow : EditorWindow
    {
        private Func<int, JObject> capture;
        internal Func<string, bool> OpenObservation;
        internal Func<string> GraphIdentity;
        internal Func<bool?> GraphToolEnabled;
        internal Func<string, bool, CancellationToken, Task<bool>> CollectGraph;
        private CancellationTokenSource graphRequest;
        internal TimeSpan GraphTimeout = TimeSpan.FromSeconds(30);
        private string previewText;
        private readonly Dictionary<int, Toggle> categories = new();
        internal Action<string> CopyText = null;
        internal Func<string> ChooseSavePath = null;
        internal Action<string, string> SaveText = null;
        private TextField preview;
        private VisualElement nextSteps;
        private Label status;
        private Button generate,
            copy,
            save;

        internal static void Open(
            Func<int, JObject> capture,
            Func<string, bool> openObservation,
            Func<string> graphIdentity,
            Func<bool?> graphToolEnabled,
            Func<string, bool, CancellationToken, Task<bool>> collectGraph
        )
        {
            var window = CreateInstance<McpDiagnosticWindow>();
            window.Configure(capture);
            window.OpenObservation = openObservation;
            window.GraphIdentity = graphIdentity;
            window.GraphToolEnabled = graphToolEnabled;
            window.CollectGraph = collectGraph;
            window.titleContent = new GUIContent("Diagnostic bundle");
            window.minSize = new Vector2(360, 320);
            window.Show();
        }

        internal void Configure(Func<int, JObject> source) => capture = source;

        internal void CreateGUI()
        {
            StopGraphRequest();
            var root = rootVisualElement;
            root.Clear();
            categories.Clear();
            previewText = null;
            root.AddToClassList("mcp-editor");
            root.EnableInClassList("unity-theme-light", !EditorGUIUtility.isProSkin);
            root.EnableInClassList("unity-theme-dark", EditorGUIUtility.isProSkin);
            string common = AssetPathUtility.GetMcpPackageRootPath() + "/Editor/Windows/Components/Common.uss";
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(common);
            if (sheet != null && !root.styleSheets.Contains(sheet))
                root.styleSheets.Add(sheet);
            root.style.paddingLeft = root.style.paddingRight = root.style.paddingTop = root.style.paddingBottom = 12;
            var body = new ScrollView { name = "diagnostics-body" };
            body.style.flexGrow = 1;
            body.style.minHeight = 0;
            root.Add(body);
            var content = body.contentContainer;
            Note(content, "Choose categories, generate a preview, then copy or save it. Nothing is uploaded.");
            Note(content, "Excluded: API keys, endpoints, paths, configuration values, raw results and free-form error text.");
            var options = new VisualElement();
            options.style.flexDirection = FlexDirection.Row;
            options.style.flexWrap = Wrap.Wrap;
            content.Add(options);
            foreach (
                var category in new[]
                {
                    (McpDiagnosticBundle.Versions, "Versions"),
                    (McpDiagnosticBundle.Connection, "Connection"),
                    (McpDiagnosticBundle.Capabilities, "Capabilities"),
                    (McpDiagnosticBundle.Graph, "Reference freshness"),
                    (McpDiagnosticBundle.Operation, "Selected operation"),
                }
            )
            {
                var toggle = new Toggle(category.Item2) { name = "diagnostics-category-" + category.Item1, value = true };
                toggle.style.minWidth = 150;
                toggle.style.marginRight = 8;
                toggle.style.marginBottom = 6;
                toggle.RegisterValueChangedCallback(_ => InvalidatePreview());
                categories.Add(category.Item1, toggle);
                options.Add(toggle);
            }
            var actions = new VisualElement();
            actions.style.flexDirection = FlexDirection.Row;
            actions.style.flexWrap = Wrap.Wrap;
            content.Add(actions);
            generate = Action(actions, "Generate preview", "diagnostics-generate", Generate);
            generate.SetEnabled(capture != null);
            copy = Action(actions, "Copy preview", "diagnostics-copy", Copy);
            save = Action(actions, "Save preview", "diagnostics-save", Save);
            status = Note(
                content,
                capture != null
                    ? "Preview has not been generated. Missing observations will be marked unavailable."
                    : "Reopen diagnostics from the main window after script reload or when its owner is available."
            );
            status.name = "diagnostics-status";
            nextSteps = new VisualElement();
            nextSteps.style.flexDirection = FlexDirection.Row;
            nextSteps.style.flexWrap = Wrap.Wrap;
            content.Add(nextSteps);
            preview = new TextField
            {
                name = "diagnostics-preview",
                multiline = true,
                isReadOnly = true,
            };
            preview.style.minWidth = 0;
            preview.style.minHeight = 180;
            preview.style.whiteSpace = WhiteSpace.Normal;
            content.Add(preview);
            copy.SetEnabled(false);
            save.SetEnabled(false);
        }

        private static Label Note(VisualElement root, string text)
        {
            var label = new Label(text) { enableRichText = false };
            label.style.whiteSpace = WhiteSpace.Normal;
            label.style.marginBottom = 8;
            root.Add(label);
            return label;
        }

        private static Button Action(VisualElement root, string text, string name, System.Action clicked)
        {
            var button = new Button(clicked) { text = text, name = name };
            button.style.minHeight = 28;
            button.style.marginRight = 8;
            button.style.marginBottom = 6;
            root.Add(button);
            return button;
        }

        private void InvalidatePreview()
        {
            StopGraphRequest();
            previewText = null;
            preview?.SetValueWithoutNotify("");
            nextSteps?.Clear();
            copy?.SetEnabled(false);
            save?.SetEnabled(false);
            if (status != null)
                status.text = "Categories changed. Generate a new preview before exporting.";
        }

        private void Generate()
        {
            if (graphRequest != null)
                return;
            InvalidatePreview();
            if (capture == null)
                return;
            if (categories[McpDiagnosticBundle.Graph].value && CollectGraph != null)
                RefreshGraph(generatingPreview: true);
            else
                RenderPreview();
        }

        private void RenderPreview(string graphFailure = null)
        {
            int selected = 0;
            foreach (var pair in categories)
                if (pair.Value.value)
                    selected |= pair.Key;
            try
            {
                var input = capture(selected);
                if (input == null)
                {
                    status.text = "The owner is unavailable. Reopen diagnostics from the main window.";
                    return;
                }
                var report = McpDiagnosticBundle.Build(input, selected, DateTimeOffset.UtcNow, graphReadFailed: graphFailure != null);
                previewText = report.ToString(Formatting.Indented);
                preview.SetValueWithoutNotify(previewText);
                nextSteps.Clear();
                copy.SetEnabled(true);
                save.SetEnabled(true);
                status.text = graphFailure ?? "Preview generated from available observations. Copy and Save export exactly this preview.";
                if (graphFailure == null && (string)report["operation"]?["reason"] == "no_operation_selected")
                    status.text += " No job selected.";
                if (report["graph"] != null && (string)input["graph_transport"] == "http" && CollectGraph != null)
                    Action(nextSteps, "Refresh graph status", "diagnostics-" + McpDiagnosticBundle.RefreshGraphStatus, () =>
                        RefreshGraph(generatingPreview: false)
                    );
                OfferObservation(report["operation"]);
                OfferObservation(report["capabilities"]?["tools"]);
                OfferObservation(report["capabilities"]?["resources"]);
            }
            catch (Exception)
            {
                status.text = "Could not collect diagnostics. Review the main window and generate the preview again.";
            }
        }

        private void OfferObservation(JToken section)
        {
            string action = section?.Value<string>("next_action");
            string label = action switch
            {
                McpDiagnosticBundle.SelectActivityJob => "Select a job in Activity",
                McpDiagnosticBundle.OpenTools => "Open Tools",
                McpDiagnosticBundle.OpenResources => "Open Resources",
                _ => null,
            };
            if (label == null || OpenObservation == null)
                return;
            Action(nextSteps, label, "diagnostics-" + action, () => OpenNextStep(action));
        }

        private void StopGraphRequest()
        {
            var request = graphRequest;
            graphRequest = null;
            request?.Cancel();
            generate?.SetEnabled(capture != null);
        }

        private async void RefreshGraph(bool generatingPreview)
        {
            if (graphRequest != null)
                return;
            using var request = new CancellationTokenSource();
            using var timeout = new CancellationTokenSource(GraphTimeout);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(request.Token, timeout.Token);
            var token = lifetime.Token;
            IVisualElementScheduledItem ownerWatch = null;
            var refresh = nextSteps.Q<Button>("diagnostics-" + McpDiagnosticBundle.RefreshGraphStatus);
            Button cancel = null;
            string failure = null;
            graphRequest = request;
            try
            {
                // A diagnostic identity exists only for the currently registered HTTP bridge.
                string owner = GraphIdentity?.Invoke();
                bool? enabled = owner == null ? null : GraphToolEnabled?.Invoke();
                if (generatingPreview && (owner == null || enabled != true))
                {
                    RenderPreview();
                    return;
                }
                if (owner == null || enabled == false)
                {
                    status.text =
                        owner == null
                            ? "Connect the HTTP bridge before collecting graph status."
                            : "Enable Reference Graph (manage_reference_graph) in Tools, then generate a new preview.";
                    return;
                }
                generate.SetEnabled(false);
                refresh?.SetEnabled(false);
                cancel = Action(nextSteps, "Cancel refresh", "diagnostics-cancel-graph", request.Cancel);
                status.text = generatingPreview
                    ? "Reading the current graph status for the preview."
                    : "Collecting graph status. The server may resume its configured watcher.";
                ownerWatch = rootVisualElement
                    .schedule.Execute(() =>
                    {
                        try
                        {
                            if (owner != GraphIdentity?.Invoke())
                                request.Cancel();
                        }
                        catch (Exception)
                        {
                            request.Cancel();
                        }
                    })
                    .Every(500);
                Task<bool> collect = CollectGraph(owner, generatingPreview, token);
                // A cancelled HTTP/provider continuation must never replace a newer reviewed preview.
                var ended = Task.Delay(Timeout.Infinite, token);
                if (await Task.WhenAny(collect, ended) != collect)
                {
                    _ = collect.ContinueWith(
                        task =>
                        {
                            _ = task.Exception;
                        },
                        TaskContinuationOptions.OnlyOnFaulted
                    );
                    token.ThrowIfCancellationRequested();
                }
                bool observed = await collect;
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(graphRequest, request))
                    return;
                if (observed && owner == GraphIdentity?.Invoke())
                    RenderPreview();
                else
                    failure = "Graph status was unavailable for this connection.";
            }
            catch (OperationCanceledException)
            {
                failure = timeout.IsCancellationRequested ? "Graph refresh timed out." : "Graph refresh cancelled.";
            }
            catch (Exception)
            {
                failure = "Could not collect graph status for this connection.";
            }
            finally
            {
                ownerWatch?.Pause();
                cancel?.RemoveFromHierarchy();
                refresh?.SetEnabled(true);
                if (ReferenceEquals(graphRequest, request))
                {
                    graphRequest = null;
                    generate.SetEnabled(capture != null);
                    if (failure != null)
                    {
                        if (generatingPreview)
                            RenderPreview(failure);
                        else
                            status.text = failure;
                    }
                }
            }
        }

        private void OpenNextStep(string action)
        {
            bool opened;
            try
            {
                opened = OpenObservation?.Invoke(action) == true;
            }
            catch (Exception)
            {
                opened = false;
            }
            if (status == null)
                return;
            if (!opened)
            {
                status.text = "This action is unavailable. Reopen diagnostics from the current connection.";
                return;
            }
            InvalidatePreview();
            status.text = "Generate a new preview after reviewing the observation in the main window.";
        }

        private void Copy()
        {
            if (previewText == null)
                return;
            try
            {
                (CopyText ?? (text => EditorGUIUtility.systemCopyBuffer = text))(previewText);
                status.text = "Diagnostic preview copied.";
            }
            catch (Exception)
            {
                status.text = "Could not copy the diagnostic preview. Try Save preview instead.";
            }
        }

        private void Save()
        {
            if (previewText == null)
                return;
            try
            {
                string path = (ChooseSavePath ?? (() => EditorUtility.SaveFilePanel("Save diagnostic bundle", "", "unity-mcp-diagnostics.json", "json")))();
                if (string.IsNullOrEmpty(path))
                {
                    status.text = "Save cancelled; the preview is still available.";
                    return;
                }
                (SaveText ?? ((file, text) => File.WriteAllText(file, text, new UTF8Encoding(false))))(path, previewText);
                status.text = "Diagnostic preview saved.";
            }
            catch (Exception)
            {
                status.text = "Could not save the diagnostic preview. Choose another location and retry.";
            }
        }

        private void OnDisable()
        {
            StopGraphRequest();
            CollectGraph = null;
            GraphIdentity = null;
            GraphToolEnabled = null;
            capture = null;
            OpenObservation = null;
            previewText = null;
            CopyText = null;
            ChooseSavePath = null;
            SaveText = null;
            categories.Clear();
            rootVisualElement.Clear();
            preview = null;
            nextSteps = null;
            status = null;
            generate = copy = save = null;
        }
    }
}
