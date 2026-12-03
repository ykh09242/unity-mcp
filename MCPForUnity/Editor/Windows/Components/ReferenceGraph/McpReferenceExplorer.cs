using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows.Components.ReferenceGraph
{
    internal sealed class McpReferenceExplorer
    {
        private const int PageSize = 25;
        private readonly VisualElement root,
            rows,
            fields,
            actionFeedback;
        private readonly ObjectField asset,
            target;
        private readonly Toggle exactObjects;
        private readonly TextField sourceFileId,
            targetFileId;
        private readonly DropdownField view,
            direction;
        private readonly Label status,
            collectionHint,
            explanation;
        private readonly Foldout details;
        private readonly Button next,
            release;
        private readonly Func<string, JObject, Task> request;
        private readonly List<Button> rowButtons = new();
        private string cursor,
            queryId,
            waitingAction,
            pageAction,
            pageStatus;
        private JObject pageOptions;
        private long? pageRevision;
        internal string OwnedQueryId => queryId;
        private int pageNumber;
        private bool available,
            waiting;

        internal static bool Handles(string action) =>
            action == "query" || action == "explain" || action == "impact" || action == "path" || action == "release_query";

        internal McpReferenceExplorer(VisualElement parent, Func<string, JObject, Task> request)
        {
            this.request = request;
            root = new VisualElement { name = "graph-explorer" };
            root.AddToClassList("graph-explorer");
            parent.Add(root);
            root.Add(new Button(ReviewReportWindow.Open) { text = "Review dependency report", name = "graph-review-report" });
            Note(root, "Explore an asset").AddToClassList("graph-section-heading");

            fields = new VisualElement();
            root.Add(fields);
            asset = AssetField(fields, "Asset", "graph-explorer-asset");
            fields.Add(new Button(() => asset.value = Selection.activeObject) { text = "Use selected asset", name = "graph-explorer-selection" });
            view = new DropdownField("View", new List<string> { "Direct references", "Impact", "Path" }, 0) { name = "graph-explorer-view" };
            direction = new DropdownField("Direction", new List<string> { "Incoming", "Outgoing" }, 0) { name = "graph-explorer-direction" };
            fields.Add(view);
            fields.Add(direction);
            target = AssetField(fields, "Path target", "graph-explorer-target");
            target.style.display = DisplayStyle.None;
            exactObjects = new Toggle("Match object file IDs") { name = "graph-explorer-exact-objects" };
            fields.Add(exactObjects);
            exactObjects.style.display = DisplayStyle.None;
            sourceFileId = FileIdField("Start file ID", "graph-explorer-source-file-id");
            targetFileId = FileIdField("Target file ID", "graph-explorer-target-file-id");
            asset.RegisterValueChangedCallback(evt => SelectObject(sourceFileId, evt.newValue));
            target.RegisterValueChangedCallback(evt => SelectObject(targetFileId, evt.newValue));
            exactObjects.RegisterValueChangedCallback(_ => SetPathMode());
            direction.RegisterValueChangedCallback(_ => ResetPage());
            view.RegisterValueChangedCallback(_ => SetPathMode());
            var actions = new VisualElement();
            actions.AddToClassList("graph-actions");
            fields.Add(actions);
            actions.Add(new Button(async () => await Search()) { text = "Explore / restart", name = "graph-explorer-search" });
            next = new Button(async () => await Continue()) { text = "Next page", name = "graph-explorer-next" };
            actions.Add(next);
            release = new Button(async () => await Release()) { text = "Release query", name = "graph-explorer-release" };
            actions.Add(release);
            status = Note(root, "", "graph-explorer-status");
            status.AddToClassList("hidden");
            collectionHint = Note(root, "", "graph-explorer-collection-hint");
            collectionHint.AddToClassList("hidden");
            actionFeedback = new VisualElement();
            root.Add(actionFeedback);
            rows = new VisualElement { name = "graph-explorer-rows" };
            root.Add(rows);
            details = new Foldout
            {
                text = "Reference explanation",
                value = false,
                name = "graph-explorer-details",
            };
            details.AddToClassList("hidden");
            root.Add(details);
            explanation = Note(details, "Select Explain on a reference to read its recorded evidence.", "graph-explorer-explanation");
            explanation.focusable = true;
            SetAvailable(false);
        }

        private static ObjectField AssetField(VisualElement parent, string label, string name)
        {
            var field = new ObjectField(label)
            {
                name = name,
                objectType = typeof(UnityEngine.Object),
                allowSceneObjects = false,
            };
            parent.Add(field);
            return field;
        }

        private TextField FileIdField(string label, string name)
        {
            var field = new TextField(label) { name = name };
            fields.Add(field);
            field.style.display = DisplayStyle.None;
            field.RegisterValueChangedCallback(_ => ResetPage());
            return field;
        }

        private void SelectObject(TextField fileId, UnityEngine.Object value)
        {
            fileId.SetValueWithoutNotify(
                value != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string _, out long id) && id != 0
                    ? id.ToString(CultureInfo.InvariantCulture)
                    : ""
            );
            ResetPage();
        }

        private void SetPathMode()
        {
            bool path = view.value == "Path";
            exactObjects.style.display = target.style.display = path ? DisplayStyle.Flex : DisplayStyle.None;
            sourceFileId.style.display = targetFileId.style.display = path && exactObjects.value ? DisplayStyle.Flex : DisplayStyle.None;
            ResetPage();
        }

        private static bool TryFileId(TextField field, out long id) =>
            long.TryParse(field.value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out id) && id != 0;

        private static Label Note(VisualElement parent, string text, string name = null)
        {
            var label = new Label(text) { name = name, enableRichText = false };
            label.AddToClassList("graph-note");
            parent.Add(label);
            return label;
        }

        private static string Node(UnityEngine.Object value)
        {
            string path = AssetDatabase.GetAssetPath(value);
            string guid = string.IsNullOrEmpty(path) ? "" : AssetDatabase.AssetPathToGUID(path);
            return string.IsNullOrEmpty(guid) ? null : "asset:" + guid;
        }

        private async Task Search()
        {
            if (!available)
                return;
            if (queryId != null)
            {
                await Release();
                if (queryId != null || !available)
                    return;
            }
            string node = Node(asset.value),
                destination = Node(target.value);
            if (node == null || (view.value == "Path" && destination == null))
            {
                status.RemoveFromClassList("hidden");
                status.text = "Choose a saved project asset" + (view.value == "Path" ? " and a path target." : ".");
                return;
            }
            ResetPage();
            pageAction =
                view.value == "Impact" ? "impact"
                : view.value == "Path" ? "path"
                : "query";
            pageOptions = new JObject
            {
                ["node"] = node,
                ["direction"] = direction.value == "Incoming" ? "incoming" : "outgoing",
                ["limit"] = PageSize,
            };
            if (pageAction == "path")
            {
                pageOptions["target"] = destination;
                if (exactObjects.value)
                {
                    if (!TryFileId(sourceFileId, out long startId) || !TryFileId(targetFileId, out long endId))
                    {
                        status.text = "Enter a nonzero signed 64-bit file ID for each object.";
                        return;
                    }
                    pageOptions["node_file_id"] = startId.ToString(CultureInfo.InvariantCulture);
                    pageOptions["target_file_id"] = endId.ToString(CultureInfo.InvariantCulture);
                }
            }
            await request(pageAction, (JObject)pageOptions.DeepClone());
        }

        private Task Continue()
        {
            if (!available || cursor == null || pageOptions == null)
                return Task.CompletedTask;
            var options = (JObject)pageOptions.DeepClone();
            options["cursor"] = cursor;
            return request(pageAction, options);
        }

        private Task Release() => !available || queryId == null ? Task.CompletedTask : request("release_query", new JObject { ["id"] = queryId });

        private void ResetPage()
        {
            cursor = pageAction = null;
            pageOptions = null;
            pageRevision = null;
            pageNumber = 0;
            SetCollectionHint(null);
            root.Add(details);
            details.AddToClassList("hidden");
            rows.Clear();
            rowButtons.Clear();
            pageStatus = null;
            explanation.text = "Select Explain on a reference to read its recorded evidence.";
            details.value = false;
            status.RemoveFromClassList("hidden");
            status.text = "Ready to explore. No references have been queried for this selection.";
            SetAvailable(available);
        }

        internal void SetCollectionHint(string hint)
        {
            collectionHint.text = pageNumber == 0 ? "" : hint ?? "";
            collectionHint.EnableInClassList("hidden", string.IsNullOrEmpty(collectionHint.text));
        }

        internal void Clear()
        {
            waiting = false;
            queryId = null;
            asset.SetValueWithoutNotify(null);
            target.SetValueWithoutNotify(null);
            sourceFileId.SetValueWithoutNotify("");
            targetFileId.SetValueWithoutNotify("");
            ResetPage();
            status.text = "";
            status.AddToClassList("hidden");
        }

        internal void SetAvailable(bool value)
        {
            available = value;
            fields.SetEnabled(value);
            next.SetEnabled(value && cursor != null && pageOptions != null);
            release.SetEnabled(value && queryId != null);
            foreach (var button in rowButtons)
                button.SetEnabled(value);
        }

        internal VisualElement FeedbackParent(string action) => action == "explain" ? details : actionFeedback;

        internal void Waiting(string action)
        {
            waiting = true;
            waitingAction = action;
            if (action == "explain")
            {
                details.RemoveFromClassList("hidden");
                details.value = true;
                explanation.text = "Loading recorded evidence…";
            }
            else
            {
                status.RemoveFromClassList("hidden");
                status.text = "Waiting for reference evidence; accepted server work may continue after stopping.";
            }
        }

        internal void StopWaiting(string message)
        {
            if (!waiting)
                return;
            waiting = false;
            if (waitingAction == "explain")
                Failed(waitingAction, message);
            else
                status.text = (pageStatus == null ? "" : pageStatus + "\n") + message;
        }

        internal void Failed(string action, string message, bool retryPage = false)
        {
            waiting = false;
            if (action == "explain")
            {
                explanation.text = message + " Use Explain reference again to retry.";
                details.RemoveFromClassList("hidden");
                details.value = true;
                status.text = pageStatus ?? status.text;
                return;
            }
            if (retryPage && cursor != null && pageOptions != null)
            {
                status.text = pageStatus + "\n" + message + " Use Next page to retry.";
                return;
            }
            ResetPage();
            status.RemoveFromClassList("hidden");
            status.text = message;
            SetAvailable(available);
        }

        internal bool RevisionChanged(JObject data)
        {
            long? revision = data.Value<long?>("revision") ?? data["graph_status"]?.Value<long?>("revision");
            return pageRevision.HasValue && revision.HasValue && revision != pageRevision;
        }

        internal void Receive(string action, JObject data, bool createsQuery = false)
        {
            waiting = false;
            if (action == "release_query")
            {
                queryId = null;
                ResetPage();
                status.text = "Query released. Choose Explore to start again.";
                return;
            }
            var edges = data["edges"] as JArray ?? new JArray();
            if (action == "explain")
            {
                explanation.text =
                    edges.Count == 0
                        ? "No retained evidence is available for this reference. Refresh the query."
                        : string.Join("\n\n", edges.OfType<JObject>().Select(edge => Describe(edge, true)));
                details.RemoveFromClassList("hidden");
                details.value = true;
                status.text = (pageStatus ?? "") + "\nExplanation loaded from recorded evidence.";
                return;
            }
            cursor = data.Value<string>("next_cursor");
            if (createsQuery)
                queryId = data.Value<string>("query_id");
            pageRevision = data.Value<long?>("revision") ?? data["graph_status"]?.Value<long?>("revision");
            pageNumber++;
            root.Add(details);
            details.AddToClassList("hidden");
            rows.Clear();
            rowButtons.Clear();
            if (data.Value<string>("reason") == "excluded_by_collection_policy")
            {
                pageStatus =
                    action == "path"
                        ? "The collection policy excludes the start or target asset. A path cannot be determined."
                        : "The collection policy excludes this asset. Its references are unavailable.";
                status.text = pageStatus;
                status.RemoveFromClassList("hidden");
                SetAvailable(available);
                return;
            }
            foreach (JObject edge in edges)
            {
                string id = edge.Value<string>("id");
                var row = new VisualElement { name = "graph-edge-" + id };
                row.AddToClassList("graph-edge");
                rows.Add(row);
                Note(row, Describe(edge, false));
                if (!string.IsNullOrEmpty(id))
                {
                    var button = new Button(async () =>
                    {
                        if (available)
                        {
                            row.Add(details);
                            details.RemoveFromClassList("hidden");
                            details.value = true;
                            explanation.text = "Loading recorded evidence…";
                            explanation.Focus();
                            root.schedule.Execute(() =>
                            {
                                if (details.parent != row || details.ClassListContains("hidden"))
                                    return;
                                for (var parent = root.parent; parent != null; parent = parent.parent)
                                    if (parent is ScrollView scroll)
                                    {
                                        scroll.ScrollTo(explanation);
                                        break;
                                    }
                            });
                            await request("explain", new JObject { ["id"] = id });
                        }
                    })
                    {
                        text = "Explain reference",
                        name = "graph-explorer-explain-" + id,
                    };
                    row.Add(button);
                    rowButtons.Add(button);
                }
            }
            string route =
                action == "path"
                    ? (
                        data.Value<bool?>("path_found") == true ? " Path found; pages follow target to start."
                        : cursor != null ? " Path search continues."
                        : " No path was recorded."
                    )
                    : "";
            if (data.Value<string>("path_scope") == "object")
            {
                route += " Matched by GUID and file ID.";
                if (data.Value<bool?>("asset_only_evidence_seen") == true)
                    route += " The search also encountered asset-only references.";
            }
            status.RemoveFromClassList("hidden");
            status.text =
                $"Page {pageNumber} · {edges.Count} references · revision {data["revision"] ?? data["graph_status"]?["revision"]}. "
                + (cursor != null ? "More work is available on the next page." : "End of this query.")
                + route
                + "\nCoverage is partial. External sources have separate verification times below. No result proves an asset safe to delete.";
            pageStatus = status.text;
            SetAvailable(available);
        }

        private static string Endpoint(JObject edge, string pathKey, string nodeKey)
        {
            string path = edge.Value<string>(pathKey);
            return !string.IsNullOrWhiteSpace(path) ? path : edge.Value<string>(nodeKey) ?? "Unknown reference";
        }

        private static string Describe(JObject edge, bool detailed)
        {
            string text =
                Endpoint(edge, "source_path", "owner")
                + " → "
                + Endpoint(edge, "target_path", "target")
                + "\nSource: "
                + edge["provider"]
                + " · Kind: "
                + edge["kind"]
                + " · Confidence: "
                + (edge.Value<string>("confidence") ?? "unknown")
                + " · "
                + (edge.Value<bool?>("stale") == true ? "Stale evidence" : "Recorded evidence")
                + " · Target: "
                + (
                    edge.Value<bool?>("target_exists") == true ? "present"
                    : edge.Value<bool?>("target_exists") == false ? "missing"
                    : "unknown"
                );
            if (!string.IsNullOrEmpty(edge.Value<string>("source_file_id")) && !string.IsNullOrEmpty(edge.Value<string>("target_file_id")))
                text += $"\nObject file IDs: {edge["source_file_id"]} → {edge["target_file_id"]}";
            if (detailed)
                text +=
                    "\nEvidence: "
                    + edge["evidence"]
                    + "\nSource line: "
                    + edge["line"]
                    + " · Pointer: "
                    + edge["source_pointer"]
                    + "\nPublished path: "
                    + edge["provenance"]?["path"]
                    + "\nSub-object: "
                    + edge["subobject"]
                    + " · File ID: "
                    + edge["target_file_id"];
            return text;
        }
    }
}
