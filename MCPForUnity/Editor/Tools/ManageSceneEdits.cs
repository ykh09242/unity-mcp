using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.SceneEdits;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Tools
{
    /// <summary>
    /// Bounded native serialized scene edits. Compensation restores recorded component
    /// state only, not arbitrary Editor callbacks, dirty flags, filesystem or external effects.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_scene_edits")]
    public static class ManageSceneEdits
    {
        private const int MaxEdits = 1000;
        private const int MaxPreviews = 32;
        private const double PreviewLifetimeSeconds = 600;
        private static readonly Dictionary<string, Plan> Previews = new Dictionary<string, Plan>(StringComparer.Ordinal);

        private sealed class Edit
        {
            internal Component Component;
            internal GameObject Target;
            internal Transform Parent;
            internal Scene Scene;
            internal JValue SceneHandle;
            internal string ScenePath;
            internal string TargetPath;
            internal int ComponentIndex;
            internal int TargetId;
            internal int ComponentId;
            internal string Property;
            internal string RequestedProperty;
            internal JToken Before;
            internal JToken After;
            internal string PrefabSourceId;
            internal int BeforeOverrides;
            internal int AfterOverrides;
            internal int RestoreLeaves;

            internal Edit Reverse()
            {
                var inverse = (Edit)MemberwiseClone();
                inverse.Before = After;
                inverse.After = Before;
                // The retained Component is the identity. Rebind drift checks to its current
                // placement so a later rename or same-type component reorder is preserved.
                inverse.Parent = Target.transform.parent;
                inverse.TargetPath = GameObjectLookup.GetGameObjectPath(Target);
                inverse.ScenePath = Target.scene.path;
                inverse.ComponentIndex = Array.IndexOf(Target.GetComponents(Component.GetType()), Component);
                return inverse;
            }

            internal JObject Describe() =>
                new JObject
                {
                    ["target_id"] = TargetId,
                    ["target_path"] = TargetPath,
                    ["scene_path"] = ScenePath,
                    ["scene_handle"] = SceneHandle,
                    ["component_type"] = Component.GetType().FullName,
                    ["component_id"] = ComponentId,
                    ["component_index"] = ComponentIndex,
                    ["property"] = Property,
                    ["requested_property"] = RequestedProperty,
                    ["before"] = Before.DeepClone(),
                    ["after"] = After.DeepClone(),
                };
        }

        private sealed class Plan
        {
            internal List<Edit> Edits;
            internal string UndoName;
            internal double ExpiresAt;
        }

        public static object HandleCommand(JObject parameters) => HandleCommandCore(parameters, false, CancellationToken.None).GetAwaiter().GetResult();

        public static Task<object> HandleCommand(JObject parameters, CancellationToken cancellationToken) =>
            HandleCommandCore(parameters, true, cancellationToken);

        private static async Task<object> HandleCommandCore(JObject parameters, bool background, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureEditMode();
                if (parameters == null)
                    throw new ArgumentException("Parameters are required.");
                parameters = (JObject)parameters.DeepClone();
                GameObjects.ManageGameObject.ResolveParameterAlias(parameters, "preview_id", "previewId");
                GameObjects.ManageGameObject.ResolveParameterAlias(parameters, "undo_name", "undoName");
                if (parameters.ToString(Newtonsoft.Json.Formatting.None).Length > 4 * 1024 * 1024)
                    throw new ArgumentException("Scene edit request exceeds 4 Mi characters.");
                string action = RequiredString(parameters, "action");
                switch (action)
                {
                    case "undo":
                        if (parameters.Properties().Any(p => p.Name != "receipt_id" && p.Name != "action"))
                            throw new ArgumentException("Property undo accepts only receipt_id.");
                        return await PropertyUndoReceipts.Restore(RequiredString(parameters, "receipt_id"), background, cancellationToken);
                    case "preview_structure":
                        return SceneStructurePlans.Preview(parameters);
                    case "apply_structure":
                        return SceneStructurePlans.Apply(parameters);
                    case "preview":
                        if (parameters["preview_id"] != null)
                            throw new ArgumentException("preview_id is only valid for apply.");
                        Plan previewPlan = Prepare(parameters["edits"], false);
                        // An apply that names no Undo group keeps the one chosen at preview.
                        previewPlan.UndoName = parameters["undo_name"] == null ? null : RequiredString(parameters, "undo_name");
                        if (previewPlan.UndoName?.Length > 80)
                            throw new ArgumentException("undo_name must be at most 80 characters.");
                        return Preview(previewPlan);
                    case "apply":
                        Plan plan;
                        if (parameters["preview_id"] != null)
                        {
                            if (parameters["edits"] != null)
                                throw new ArgumentException("Apply accepts either preview_id or edits, not both.");
                            string token = RequiredString(parameters, "preview_id");
                            if (!Previews.TryGetValue(token, out plan))
                                throw new ArgumentException("Unknown or already consumed preview_id. Preview again.");
                            Previews.Remove(token); // A token is one attempt, including drift/expiry failures.
                            if (EditorApplication.timeSinceStartup >= plan.ExpiresAt)
                                throw new ArgumentException("The preview has expired. Preview again.");
                        }
                        else
                            plan = Prepare(parameters["edits"], true);
                        string undoName = parameters["undo_name"] == null ? plan.UndoName ?? "MCP Scene Edits" : RequiredString(parameters, "undo_name");
                        if (undoName.Length > 80)
                            throw new ArgumentException("undo_name must be at most 80 characters.");
                        Verify(plan, false);
                        return Apply(plan, undoName);
                    default:
                        throw new ArgumentException("action must be preview or apply.");
                }
            }
            catch (Exception exception) when (!(exception is OperationCanceledException))
            {
                return new ErrorResponse(exception.Message);
            }
        }

        private static double nextSweep;

        internal static void WatchPreviews()
        {
            EditorApplication.update -= SweepPreviews;
            EditorApplication.update += SweepPreviews;
            EditorSceneManager.sceneClosed -= OnSceneClosed;
            EditorSceneManager.sceneClosed += OnSceneClosed;
        }

        private static void OnSceneClosed(Scene scene) => PrunePreviews(EditorApplication.timeSinceStartup, scene);

        private static void SweepPreviews()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < nextSweep)
                return;
            nextSweep = now + 2;
            PrunePreviews(now, null);
        }

        private static void PrunePreviews(double now, Scene? closed)
        {
            foreach (
                var key in Previews
                    .Where(p => p.Value.ExpiresAt <= now || (closed.HasValue && p.Value.Edits.Any(e => e.Scene == closed.Value)))
                    .Select(p => p.Key)
                    .ToArray()
            )
                Previews.Remove(key);
            if (SceneStructurePlans.Prune(now, closed) || Previews.Count != 0)
                return;
            EditorApplication.update -= SweepPreviews;
            EditorSceneManager.sceneClosed -= OnSceneClosed;
        }

        private static object Preview(Plan plan)
        {
            PrunePreviews(EditorApplication.timeSinceStartup, null);
            if (Previews.Count >= MaxPreviews)
                throw new ArgumentException("Preview capacity reached. Apply a preview or wait for expiry.");
            string token = Guid.NewGuid().ToString("N");
            WatchPreviews();
            Previews.Add(token, plan);
            return new SuccessResponse(
                "Preview prepared; no scene values were changed.",
                new
                {
                    preview_id = token,
                    expires_in_seconds = PreviewLifetimeSeconds,
                    edits = Describe(plan),
                }
            );
        }

        private static Plan Prepare(JToken token, bool requireExpected)
        {
            if (!(token is JArray edits) || edits.Count < 1 || edits.Count > MaxEdits)
                throw new ArgumentException($"edits must contain 1 to {MaxEdits} edit objects.");
            var prepared = new List<Edit>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (JToken entry in edits)
            {
                if (!(entry is JObject request))
                    throw new ArgumentException("Each edit must be an object.");
                GameObject target = ResolveTarget(request);
                string typeName = RequiredString(request, "component_type");
                if (typeName.StartsWith("UnityEngine.", StringComparison.Ordinal))
                    typeName = typeName.Substring("UnityEngine.".Length);
                if (!SceneEditValues.Types.TryGetValue(typeName, out Type type))
                    throw new ArgumentException(
                        "Supported component types: Transform, BoxCollider, SphereCollider, CapsuleCollider, Rigidbody. Custom components are excluded."
                    );
                Component[] components = target.GetComponents(type);
                int index = 0;
                if (request["component_index"] != null)
                {
                    if (request["component_index"].Type != JTokenType.Integer)
                        throw new ArgumentException("component_index must be a nonnegative integer.");
                    index = request["component_index"].Value<int>();
                }
                else if (components.Length > 1)
                    throw new ArgumentException("Ambiguous component; specify component_index.");
                if (index < 0 || index >= components.Length || components[index].GetType() != type)
                    throw new ArgumentException("An existing exact component and valid component_index are required.");
                Component component = components[index];
                string requested = RequiredString(request, "property");
                using (var serialized = new SerializedObject(component))
                {
                    string path = SceneEditValues.ResolvePath(serialized, requested);
                    if (!keys.Add(component.GetInstanceIDCompat() + ":" + path))
                        throw new ArgumentException("Duplicate edits to the same component property are not supported.");
                    using var property = serialized.FindProperty(path);
                    if (property == null || !property.editable)
                        throw new ArgumentException($"Serialized property '{path}' is unavailable or read-only in this Unity version.");
                    JToken before = SceneEditValues.Read(property);
                    SceneEditValues.Normalize(property, before);
                    JToken after = SceneEditValues.Normalize(property, request["value"]);
                    if (requireExpected && request["expected_old"] == null)
                        throw new ArgumentException("Direct apply requires expected_old on every edit, or a preview_id.");
                    if (
                        request["expected_old"] != null
                        && !PropertyUndoReceipts.SameField(before, SceneEditValues.Normalize(property, request["expected_old"]))
                    )
                        throw new ArgumentException($"expected_old drift for '{path}' on '{target.name}'.");
                    string sourceId = SourceId(component);
                    prepared.Add(
                        new Edit
                        {
                            Component = component,
                            Target = target,
                            Parent = target.transform.parent,
                            Scene = target.scene,
                            SceneHandle = DescribeSceneHandle(target.scene),
                            ScenePath = target.scene.path,
                            TargetPath = GameObjectLookup.GetGameObjectPath(target),
                            ComponentIndex = index,
                            TargetId = target.GetInstanceIDCompat(),
                            ComponentId = component.GetInstanceIDCompat(),
                            Property = path,
                            RequestedProperty = requested,
                            Before = before,
                            After = after,
                            PrefabSourceId = sourceId,
                            BeforeOverrides = sourceId == null ? 0 : OverrideMask(property),
                        }
                    );
                }
            }
            return new Plan
            {
                Edits = prepared
                    .OrderBy(edit => edit.SceneHandle.Value<decimal>())
                    .ThenBy(edit => edit.TargetPath, StringComparer.Ordinal)
                    .ThenBy(edit => edit.Component.GetInstanceIDCompat())
                    .ThenBy(edit => edit.Property, StringComparer.Ordinal)
                    .ToList(),
                ExpiresAt = EditorApplication.timeSinceStartup + PreviewLifetimeSeconds,
            };
        }

        private static GameObject ResolveTarget(JObject request)
        {
            JToken target = request["target"];
            if (target == null || (target.Type != JTokenType.String && target.Type != JTokenType.Integer) || target.ToString().Length > 1024)
                throw new ArgumentException("target must be an instance ID or bounded name/path.");
            string method = request["search_method"] == null ? "by_id" : RequiredString(request, "search_method");
            if (method != "by_id" && method != "by_name" && method != "by_path")
                throw new ArgumentException("search_method must be by_id, by_name, or by_path.");
            List<int> matches = GameObjectLookup.SearchGameObjects(method, target.ToString(), true, 2);
            if (matches.Count != 1)
                throw new ArgumentException("Target must resolve to exactly one scene GameObject; use an instance ID or unique path.");
            GameObject go = GameObjectLookup.FindById(matches[0]);
            EnsureSceneTarget(go);
            if (GameObjectLookup.GetGameObjectPath(go).Length > 4096 || go.scene.path.Length > 1024)
                throw new ArgumentException("Resolved target identity exceeds preview output limits.");
            return go;
        }

        private static void EnsureEditMode()
        {
            if (
                EditorApplication.isPlayingOrWillChangePlaymode
                || EditorApplication.isCompiling
                || EditorApplication.isUpdating
                || PrefabStageUtility.GetCurrentPrefabStage() != null
            )
                throw new ArgumentException("Scene edits require a stable Edit-mode scene outside prefab stages.");
        }

        private static void EnsureSceneTarget(GameObject go)
        {
            if (go == null || EditorUtility.IsPersistent(go) || !go.scene.IsValid() || !go.scene.isLoaded || EditorSceneManager.IsPreviewScene(go.scene))
                throw new ArgumentException("Only GameObjects in loaded ordinary scenes are supported.");
        }

        private static void Verify(Plan plan, bool applied)
        {
            foreach (Edit edit in plan.Edits)
            {
                EnsureSceneTarget(edit.Target);
                if (
                    edit.Component == null
                    || edit.Component.gameObject != edit.Target
                    || edit.Target.scene != edit.Scene
                    || edit.Target.scene.path != edit.ScenePath
                    || edit.Target.transform.parent != edit.Parent
                    || GameObjectLookup.GetGameObjectPath(edit.Target) != edit.TargetPath
                )
                    throw new InvalidOperationException("Preview target identity, scene, or hierarchy drifted. Preview again.");
                Component[] components = edit.Target.GetComponents(edit.Component.GetType());
                if (edit.ComponentIndex < 0 || edit.ComponentIndex >= components.Length || components[edit.ComponentIndex] != edit.Component)
                    throw new InvalidOperationException("Preview component selection drifted. Preview again.");
                using var serialized = new SerializedObject(edit.Component);
                using var property = serialized.FindProperty(edit.Property);
                if (
                    SourceId(edit.Component) != edit.PrefabSourceId
                    || (edit.PrefabSourceId != null && OverrideMask(property) != (applied ? edit.AfterOverrides : edit.BeforeOverrides))
                )
                    throw new InvalidOperationException($"Prefab ownership drift for '{edit.Property}' on '{edit.TargetPath}'.");
                if (!PropertyUndoReceipts.SameField(SceneEditValues.Read(property), applied ? edit.After : edit.Before))
                    throw new InvalidOperationException($"Serialized value drift for '{edit.Property}' on '{edit.TargetPath}'.");
            }
        }

        private static string SourceId(Component component)
        {
            var source = PrefabUtility.GetCorrespondingObjectFromSource(component);
            return source == null ? null : GlobalObjectId.GetGlobalObjectIdSlow(source).ToString();
        }

        // Unity stores individual vector/quaternion axes as prefab modifications.
        private static int LeafCount(SerializedProperty property) =>
            property.propertyType == SerializedPropertyType.Vector3 ? 3
            : property.propertyType == SerializedPropertyType.Quaternion ? 4
            : 1;

        private static SerializedProperty Leaf(SerializedProperty property, int index) =>
            LeafCount(property) == 1 ? property.Copy() : property.FindPropertyRelative("xyzw"[index].ToString());

        private static int OverrideMask(SerializedProperty property)
        {
            int mask = 0;
            for (int i = 0; i < LeafCount(property); i++)
            {
                using var leaf = Leaf(property, i);
                if (leaf.prefabOverride || leaf.isDefaultOverride)
                    mask |= 1 << i;
            }
            return mask;
        }

        private static JToken LeafValue(JToken value, int index) => value is JArray ? value[index] : value;

        private static Edit PreparePrefabUndo(Edit edit, SerializedProperty property, JToken current)
        {
            // An inherited leaf follows its source at any value. A local leaf is still
            // ours only while its authored value and override state both match.
            using var source = new SerializedObject(PrefabUtility.GetCorrespondingObjectFromSource(edit.Component));
            using var sourceProperty = source.FindProperty(edit.Property);
            JToken sourceValue = SceneEditValues.Read(sourceProperty);
            var inverse = edit.Reverse();
            inverse.Before = current;
            inverse.After = current.DeepClone();
            inverse.BeforeOverrides = OverrideMask(property);
            inverse.AfterOverrides = inverse.BeforeOverrides;
            for (int i = 0; i < LeafCount(property); i++)
            {
                int bit = 1 << i;
                bool beforeLocal = (edit.BeforeOverrides & bit) != 0;
                bool afterLocal = (edit.AfterOverrides & bit) != 0;
                bool currentLocal = (inverse.BeforeOverrides & bit) != 0;
                JToken before = LeafValue(edit.Before, i);
                JToken after = LeafValue(edit.After, i);
                JToken now = LeafValue(current, i);
                if (beforeLocal == afterLocal && (!beforeLocal || PropertyUndoReceipts.SameField(before, after)))
                    continue;
                if (currentLocal == beforeLocal && (!beforeLocal || PropertyUndoReceipts.SameField(now, before)))
                    continue;
                if (currentLocal != afterLocal || (currentLocal && !PropertyUndoReceipts.SameField(now, after)))
                    throw new InvalidOperationException("The prefab override state or its local value changed after the edit.");
                inverse.RestoreLeaves |= bit;
                inverse.AfterOverrides = beforeLocal ? inverse.AfterOverrides | bit : inverse.AfterOverrides & ~bit;
                JToken desired = beforeLocal ? before : LeafValue(sourceValue, i);
                if (inverse.After is JArray array)
                    array[i] = desired.DeepClone();
                else
                    inverse.After = desired;
            }
            return inverse.RestoreLeaves == 0 ? null : inverse;
        }

        private static object Restore(Plan original)
        {
            var conflicts = new JArray();
            var restored = new JArray();
            var inverse = new Plan { Edits = new List<Edit>() };
            var pending = new Plan { Edits = new List<Edit>() };
            foreach (var edit in original.Edits)
            {
                var identity = new JObject
                {
                    ["component_id"] = edit.ComponentId,
                    ["target_id"] = edit.TargetId,
                    ["target_path"] = edit.TargetPath,
                    ["scene_path"] = edit.ScenePath,
                    ["property"] = edit.Property,
                };
                try
                {
                    EnsureSceneTarget(edit.Target);
                    if (edit.Component == null || edit.Component.gameObject != edit.Target || edit.Target.scene != edit.Scene)
                        throw new InvalidOperationException("The original scene component is no longer loaded.");
                    if (SourceId(edit.Component) != edit.PrefabSourceId)
                        throw new InvalidOperationException("The prefab source component changed after the edit.");
                    using var serialized = new SerializedObject(edit.Component);
                    var property = serialized.FindProperty(edit.Property);
                    if (property == null || !property.editable)
                        throw new InvalidOperationException("The original property is unavailable or read-only.");
                    var current = SceneEditValues.Read(property);
                    if (edit.PrefabSourceId != null)
                    {
                        Edit prefabUndo = PreparePrefabUndo(edit, property, current);
                        if (prefabUndo != null)
                        {
                            inverse.Edits.Add(prefabUndo);
                            restored.Add(identity);
                        }
                        continue;
                    }
                    switch (PropertyUndoReceipts.Compare(edit.Before, edit.After, current, identity, conflicts))
                    {
                        case PropertyUndoReceipts.Decision.Restore:
                            inverse.Edits.Add(edit.Reverse());
                            restored.Add(identity);
                            break;
                        case PropertyUndoReceipts.Decision.Conflict:
                            pending.Edits.Add(edit);
                            break;
                    }
                }
                catch (Exception exception)
                {
                    identity["reason"] = exception.Message;
                    conflicts.Add(identity);
                    pending.Edits.Add(edit);
                }
            }
            if (inverse.Edits.Count > 0)
            {
                Verify(inverse, false);
                var result = Apply(inverse, "Undo MCP property edits", false);
                if (result is ErrorResponse)
                    return result;
            }
            return PropertyUndoReceipts.Report(restored, conflicts, (_, __) => Task.FromResult(Restore(pending)));
        }

        private static object Apply(Plan plan, string undoName, bool retainReceipt = true)
        {
            // Authoring validates the entire request before reaching this point. Receipt
            // restoration can change prefab inheritance even when the numeric values match.
            int unchanged = retainReceipt ? plan.Edits.RemoveAll(edit => PropertyUndoReceipts.SameField(edit.Before, edit.After)) : 0;
            if (plan.Edits.Count == 0)
                return new SuccessResponse(
                    "All requested scene fields already have the requested values.",
                    new
                    {
                        changed_count = 0,
                        unchanged_count = unchanged,
                        undo_group = (int?)null,
                        receipt_id = (string)null,
                        edits = Describe(plan),
                    }
                );
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(undoName);
            try
            {
                UnityEngine.Object[] objects = plan.Edits.Select(edit => (UnityEngine.Object)edit.Component).Distinct().ToArray();
                Undo.RegisterCompleteObjectUndo(objects, undoName);
                foreach (Edit edit in plan.Edits)
                {
                    using var serialized = new SerializedObject(edit.Component);
                    using var property = serialized.FindProperty(edit.Property);
                    if (edit.RestoreLeaves != 0)
                        RestorePrefabLeaves(edit, serialized, property);
                    else
                    {
                        SceneEditValues.Write(property, edit.After);
                        serialized.ApplyModifiedPropertiesWithoutUndo();
                        if (PrefabUtility.IsPartOfPrefabInstance(edit.Component))
                            PrefabUtility.RecordPrefabInstancePropertyModifications(edit.Component);
                        if (edit.PrefabSourceId != null)
                        {
                            serialized.Update();
                            edit.AfterOverrides = OverrideMask(property);
                        }
                    }
                }
                Verify(plan, true);
                foreach (var scene in plan.Edits.Select(edit => edit.Target.scene).Distinct())
                    MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(scene);
                Undo.CollapseUndoOperations(group);
                return new SuccessResponse(
                    "Scene edits applied in one Undo group.",
                    new
                    {
                        changed_count = plan.Edits.Count,
                        unchanged_count = unchanged,
                        undo_name = undoName,
                        undo_group = group,
                        receipt_id = retainReceipt ? PropertyUndoReceipts.Retain((_, __) => Task.FromResult(Restore(plan))) : null,
                        edits = Describe(plan),
                        atomicity = "recorded_native_component_state",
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
                    Verify(plan, false);
                    restored = true;
                }
                catch (Exception rollbackException)
                {
                    rollbackError = rollbackException.Message;
                }
                if (!retainReceipt && restored)
                    throw new InvalidOperationException("Property undo rolled back: " + exception.Message, exception);
                return new ErrorResponse(
                    "Scene edit apply failed: " + exception.Message,
                    new
                    {
                        rollback_verified = restored,
                        rollback_error = rollbackError,
                        atomicity = "recorded_native_component_state",
                    }
                );
            }
            finally
            {
                Undo.IncrementCurrentGroup();
            }
        }

        private static void RestorePrefabLeaves(Edit edit, SerializedObject serialized, SerializedProperty property)
        {
            int local = edit.RestoreLeaves & edit.AfterOverrides;
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(edit.Component);
            if (local != 0)
                Undo.RegisterCompleteObjectUndo(PrefabUtility.GetPrefabInstanceHandle(root), "Undo MCP property edits");
            // Reverting an axis reloads its siblings from the prefab modifications.
            // Finish those reverts before writing any local axes of the same field.
            for (int i = 0; i < LeafCount(property); i++)
            {
                if ((edit.RestoreLeaves & ~edit.AfterOverrides & (1 << i)) == 0)
                    continue;
                serialized.Update();
                using var leaf = Leaf(property, i);
                PrefabUtility.RevertPropertyOverride(leaf, InteractionMode.UserAction);
            }
            if (local == 0)
                return;
            serialized.Update();
            for (int i = 0; i < LeafCount(property); i++)
            {
                if ((local & (1 << i)) == 0)
                    continue;
                using var leaf = Leaf(property, i);
                SceneEditValues.Write(leaf, LeafValue(edit.After, i));
            }
            serialized.ApplyModifiedPropertiesWithoutUndo();
            serialized.Update();
            int missing = local & ~OverrideMask(property);
            if (missing == 0)
                return;

            // Unity removes an override when the assigned value equals today's source.
            // Reinsert just these authored leaves into the current instance modifications.
            string path = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
            Component source = PrefabUtility.GetCorrespondingObjectFromSourceAtPath(edit.Component, path);
            if (source == null)
                throw new InvalidOperationException("The original prefab modification target is unavailable.");
            var modifications = (PrefabUtility.GetPropertyModifications(root) ?? Array.Empty<PropertyModification>()).ToList();
            for (int i = 0; i < LeafCount(property); i++)
            {
                if ((missing & (1 << i)) == 0)
                    continue;
                using var leaf = Leaf(property, i);
                string propertyPath = leaf.propertyPath;
                modifications.RemoveAll(mod => mod.target == source && mod.propertyPath == propertyPath);
                JToken value = LeafValue(edit.After, i);
                modifications.Add(
                    new PropertyModification
                    {
                        target = source,
                        propertyPath = propertyPath,
                        value =
                            value.Type == JTokenType.Boolean
                                ? (value.Value<bool>() ? "1" : "0")
                                : value.Value<float>().ToString("R", CultureInfo.InvariantCulture),
                    }
                );
            }
            PrefabUtility.SetPropertyModifications(root, modifications.ToArray());
        }

        private static JArray Describe(Plan plan) => new JArray(plan.Edits.Select(edit => edit.Describe()));

        private static JValue DescribeSceneHandle(Scene scene)
        {
#if UNITY_6000_4_OR_NEWER
            return new JValue(scene.handle.GetRawData());
#else
            return new JValue((int)scene.handle);
#endif
        }

        private static string RequiredString(JObject request, string key)
        {
            if (request[key]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(request[key].Value<string>()))
                throw new ArgumentException($"'{key}' must be a nonempty string.");
            return request[key].Value<string>();
        }
    }
}
