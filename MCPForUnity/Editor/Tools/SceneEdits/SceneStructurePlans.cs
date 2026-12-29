using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Tools.SceneEdits
{
    // This plan deliberately excludes component lifecycle, prefab instances and callbacks.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class SceneStructurePlans
    {
        private const int MaxNodes = 10000;

        // Keep both public arrays under the response envelope even for repeated subtree moves.
        private const int MaxAffectedIds = 131072;
        private const double Lifetime = 600;
        private static readonly Dictionary<string, Plan> Previews = new Dictionary<string, Plan>(StringComparer.Ordinal);

        private sealed class Plan
        {
            internal GameObject Root;
            internal Scene Scene;
            internal string Hash;
            internal JArray Operations;
            internal List<string[]> Affected;
            internal Dictionary<string, string> Parents;
            internal string UndoName;
            internal double ExpiresAt;
        }

        internal static object Preview(JObject request)
        {
            Keys(request, "action", "target", "operations", "undo_name");
            if (request["target"]?.Type != JTokenType.Integer)
                throw new ArgumentException("Structural target must be a scene root instance ID.");
            GameObject root = GameObjectLookup.FindById(request["target"].Value<int>());
            string hash = Snapshot(root);
            if (!(request["operations"] is JArray operations) || operations.Count < 1 || operations.Count > 256)
                throw new ArgumentException("operations must contain 1-256 ordered operations.");
            var parents = Objects(root)
                .ToDictionary(node => Key(node.gameObject), node => node.parent == null ? null : Key(node.parent.gameObject), StringComparer.Ordinal);
            string rootKey = Key(root);
            var prepared = new JArray();
            var affected = new List<string[]>();
            var latest = new Dictionary<string, string[]>(StringComparer.Ordinal);
            int remaining = MaxAffectedIds;
            var allocated = new HashSet<string>(StringComparer.Ordinal);
            foreach (JToken entry in operations)
            {
                if (!(entry is JObject operation))
                    throw new ArgumentException("Every structural operation must be an object.");
                string op = Text(operation, "op");
                var item = (JObject)operation.DeepClone();
                string[] ids;
                string target;
                switch (op)
                {
                    case "create":
                        Keys(operation, "op", "temp_id", "name", "parent");
                        target = Text(operation, "temp_id");
                        if (!Regex.IsMatch(target, @"^\$[A-Za-z][A-Za-z0-9_]{0,31}$") || !allocated.Add(target))
                            throw new ArgumentException("create requires a unique $temporary ID.");
                        string name = Text(operation, "name");
                        if (name.Length > 128 || name.IndexOf('/') >= 0 || name.Any(char.IsControl))
                            throw new ArgumentException("Created names must contain 1-128 characters without slashes or control characters.");
                        string createParent = Reference(operation, "parent", parents);
                        if (parents.Count >= MaxNodes)
                            throw new ArgumentException($"Structural scope may contain at most {MaxNodes} objects.");
                        parents.Add(target, createParent);
                        ids = new[] { target };
                        break;
                    case "delete":
                        Keys(operation, "op", "target");
                        target = Reference(operation, "target", parents);
                        if (target == rootKey)
                            throw new ArgumentException("The structural scope root cannot be deleted.");
                        string[] removed = parents.Keys.Where(key => DescendsFrom(key, target, parents)).ToArray();
                        ids = removed;
                        foreach (string key in removed)
                            parents.Remove(key);
                        break;
                    case "reparent":
                        Keys(operation, "op", "target", "parent");
                        target = Reference(operation, "target", parents);
                        string parent = Reference(operation, "parent", parents);
                        if (target == rootKey || DescendsFrom(parent, target, parents))
                            throw new ArgumentException("Cannot reparent the scope root or create a hierarchy cycle.");
                        ids = parents.Keys.Where(key => DescendsFrom(key, target, parents)).Take(remaining + 1).ToArray();
                        if (latest.TryGetValue(target, out var previous) && previous.SequenceEqual(ids))
                            ids = previous;
                        else
                            latest[target] = ids;
                        parents[target] = parent;
                        break;
                    default:
                        throw new ArgumentException("Structural operations support create, delete and reparent only.");
                }
                if (ids.Length > remaining)
                    throw new ArgumentException($"Structural preview exceeds {MaxAffectedIds} affected IDs. Split the operations.");
                remaining -= ids.Length;
                affected.Add(ids);
                item["index"] = prepared.Count;
                prepared.Add(item);
            }
            Prune(EditorApplication.timeSinceStartup);
            if (Previews.Count >= 32)
                throw new ArgumentException("Structural preview capacity reached; wait for expiry.");
            // An apply that names no Undo group keeps the one chosen at preview, so check it now.
            string previewUndoName = request["undo_name"] == null ? null : Text(request, "undo_name");
            if (previewUndoName?.Length > 80)
                throw new ArgumentException("undo_name must contain 1-80 characters.");
            string token = Guid.NewGuid().ToString("N");
            var preview = Describe(prepared, affected);
            ManageSceneEdits.WatchPreviews();
            Previews.Add(
                token,
                new Plan
                {
                    Root = root,
                    Scene = root.scene,
                    Hash = hash,
                    Operations = prepared,
                    Affected = affected,
                    Parents = parents,
                    UndoName = previewUndoName,
                    ExpiresAt = EditorApplication.timeSinceStartup + Lifetime,
                }
            );
            return new SuccessResponse(
                "Structural preview prepared; no scene objects changed.",
                new
                {
                    preview_id = token,
                    expires_in_seconds = Lifetime,
                    hierarchy_hash = hash,
                    scope_id = root.GetInstanceIDCompat(),
                    operations = preview,
                    impact = preview,
                    atomicity = "recorded_plain_scene_hierarchy",
                    reparent_transform = "preserve_local",
                }
            );
        }

        private static JArray Describe(JArray operations, List<string[]> affected)
        {
            var rows = (JArray)operations.DeepClone();
            for (int i = 0; i < rows.Count; i++)
                rows[i]["affected_ids"] = new JArray(affected[i]);
            return rows;
        }

        internal static bool Prune(double now, Scene? closed = null)
        {
            foreach (
                var key in Previews
                    .Where(p => p.Value.ExpiresAt <= now || p.Value.Root == null || (closed.HasValue && p.Value.Scene == closed.Value))
                    .Select(p => p.Key)
                    .ToArray()
            )
                Previews.Remove(key);
            return Previews.Count > 0;
        }

        internal static object Apply(JObject request)
        {
            Keys(request, "action", "preview_id", "undo_name");
            string token = Text(request, "preview_id");
            if (!Previews.TryGetValue(token, out Plan plan))
                throw new ArgumentException("Unknown or consumed structural preview_id. Preview again.");
            Previews.Remove(token);
            if (EditorApplication.timeSinceStartup >= plan.ExpiresAt)
                throw new ArgumentException("Structural preview expired. Preview again.");
            Verify(plan);
            string undoName = request["undo_name"] == null ? plan.UndoName ?? "MCP Scene Structure" : Text(request, "undo_name");
            if (undoName.Length > 80)
                throw new ArgumentException("undo_name must contain 1-80 characters.");
            var objects = Objects(plan.Root).ToDictionary(node => Key(node.gameObject), node => node.gameObject, StringComparer.Ordinal);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(undoName);
            try
            {
                Undo.RegisterFullObjectHierarchyUndo(plan.Root, undoName);
                foreach (JObject operation in plan.Operations)
                {
                    switch (operation.Value<string>("op"))
                    {
                        case "create":
                            var created = new GameObject(operation.Value<string>("name"));
                            // Register before parenting so compensation also owns a partially created object.
                            Undo.RegisterCreatedObjectUndo(created, undoName);
                            if (created.scene != plan.Scene)
                                SceneManager.MoveGameObjectToScene(created, plan.Scene);
                            created.transform.SetParent(objects[operation["parent"].ToString()].transform, false);
                            objects.Add(operation.Value<string>("temp_id"), created);
                            break;
                        case "reparent":
                            Transform transform = objects[operation["target"].ToString()].transform;
                            Vector3 position = transform.localPosition;
                            Quaternion rotation = transform.localRotation;
                            Vector3 scale = transform.localScale;
                            Undo.SetTransformParent(transform, objects[operation["parent"].ToString()].transform, undoName);
                            transform.localPosition = position;
                            transform.localRotation = rotation;
                            transform.localScale = scale;
                            break;
                        case "delete":
                            Undo.DestroyObjectImmediate(objects[operation["target"].ToString()]);
                            break;
                        default:
                            throw new InvalidOperationException("Stored structural operation is unsupported.");
                    }
                }
                foreach (var parent in plan.Parents)
                {
                    GameObject node = objects[parent.Key];
                    if (node == null || node.transform.parent != (parent.Value == null ? null : objects[parent.Value].transform))
                        throw new InvalidOperationException("Applied hierarchy does not match the structural plan.");
                }
                MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(plan.Scene);
                Undo.CollapseUndoOperations(group);
                var temporary = new JObject();
                foreach (var pair in objects.Where(pair => pair.Key.StartsWith("$", StringComparison.Ordinal) && pair.Value != null))
                    temporary[pair.Key] = pair.Value.GetInstanceIDCompat();
                return new SuccessResponse(
                    "Structural edits applied in one Undo group.",
                    new
                    {
                        undo_name = undoName,
                        undo_group = group,
                        operations = Describe(plan.Operations, plan.Affected),
                        temporary_ids = temporary,
                        atomicity = "recorded_plain_scene_hierarchy",
                    }
                );
            }
            catch (Exception exception)
            {
                bool restored = false;
                string rollbackError = null;
                try
                {
                    Undo.RevertAllDownToGroup(group);
                    Verify(plan);
                    restored = true;
                }
                catch (Exception rollback)
                {
                    rollbackError = rollback.Message;
                }
                return new ErrorResponse(
                    "Structural apply failed: " + exception.Message,
                    new
                    {
                        rollback_verified = restored,
                        rollback_error = rollbackError,
                        atomicity = "recorded_plain_scene_hierarchy",
                    }
                );
            }
            finally
            {
                Undo.IncrementCurrentGroup();
            }
        }

        private static void Verify(Plan plan)
        {
            if (plan.Root == null || plan.Root.scene != plan.Scene || Snapshot(plan.Root) != plan.Hash)
                throw new InvalidOperationException("Structural preview hierarchy or object state drifted. Preview again.");
        }

        private static string Snapshot(GameObject root)
        {
            if (
                root == null
                || root.transform.parent != null
                || EditorUtility.IsPersistent(root)
                || !root.scene.IsValid()
                || !root.scene.isLoaded
                || EditorSceneManager.IsPreviewScene(root.scene)
            )
                throw new ArgumentException("Structural scope must be a root GameObject in a loaded ordinary scene.");
            var nodes = new JArray();
            foreach (Transform transform in Objects(root))
            {
                GameObject go = transform.gameObject;
                if (PrefabUtility.IsPartOfPrefabInstance(go) || go.GetComponents<Component>().Length != 1 || transform.GetType() != typeof(Transform))
                    throw new ArgumentException(
                        "Structural plans require Transform-only subtrees; prefab instances, native/custom components and RequireComponent dependencies are excluded."
                    );
                nodes.Add(
                    new JObject
                    {
                        ["id"] = Key(go),
                        ["parent"] = transform.parent == null ? null : Key(transform.parent.gameObject),
                        ["sibling"] = transform.GetSiblingIndex(),
                        ["name"] = go.name,
                        ["active"] = go.activeSelf,
                        ["layer"] = go.layer,
                        ["tag"] = go.tag,
                        ["flags"] = (int)go.hideFlags,
                        ["static_flags"] = (int)GameObjectUtility.GetStaticEditorFlags(go),
                        ["position"] = new JArray(transform.localPosition.x, transform.localPosition.y, transform.localPosition.z),
                        ["rotation"] = new JArray(transform.localRotation.x, transform.localRotation.y, transform.localRotation.z, transform.localRotation.w),
                        ["scale"] = new JArray(transform.localScale.x, transform.localScale.y, transform.localScale.z),
                    }
                );
            }
            string state = new JObject { ["scene_path"] = root.scene.path, ["nodes"] = nodes }.ToString(Formatting.None);
            if (state.Length > 262144)
                throw new ArgumentException("Structural scope state exceeds 262144 characters.");
            return Hash128.Compute(state).ToString();
        }

        private static List<Transform> Objects(GameObject root)
        {
            var nodes = new List<Transform>();
            var pending = new Stack<Transform>();
            pending.Push(root.transform);
            while (pending.Count > 0)
            {
                Transform node = pending.Pop();
                nodes.Add(node);
                if (nodes.Count > MaxNodes || pending.Count + node.childCount > MaxNodes)
                    throw new ArgumentException($"Structural scope may contain at most {MaxNodes} objects.");
                for (int i = node.childCount - 1; i >= 0; i--)
                    pending.Push(node.GetChild(i));
            }
            return nodes;
        }

        private static bool DescendsFrom(string key, string ancestor, Dictionary<string, string> parents)
        {
            while (key != null)
            {
                if (key == ancestor)
                    return true;
                key = parents[key];
            }
            return false;
        }

        private static string Reference(JObject operation, string field, Dictionary<string, string> parents)
        {
            JToken token = operation[field];
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.String))
                throw new ArgumentException(field + " must be an instance ID or earlier temporary ID.");
            string key = token.ToString();
            if (!parents.ContainsKey(key))
                throw new ArgumentException(field + " is outside the scope, deleted, or references a future temporary ID.");
            return key;
        }

        private static string Key(GameObject go) => go.GetInstanceIDCompat().ToString(CultureInfo.InvariantCulture);

        private static string Text(JObject request, string field)
        {
            if (request[field]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(request[field].Value<string>()))
                throw new ArgumentException(field + " must be a nonempty string.");
            return request[field].Value<string>();
        }

        private static void Keys(JObject request, params string[] allowed)
        {
            if (request.Properties().Any(property => !allowed.Contains(property.Name)))
                throw new ArgumentException("Unsupported structural plan field.");
        }
    }
}
