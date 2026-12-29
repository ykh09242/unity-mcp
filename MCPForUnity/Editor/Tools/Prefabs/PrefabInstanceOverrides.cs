using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MCPForUnity.Editor.Tools.Prefabs
{
    /// <summary>Explicit, bounded selection of overrides on the nearest scene instance root.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class PrefabInstanceOverrides
    {
        private const int MaxObjects = 100000;
        private const int MaxProperties = 4000000;
        private const int MaxRows = 250000;
        internal static Action DetailMaterializedForTests;
        private static readonly RemovedGameObjectApi NativeRemovedObjects = new RemovedGameObjectApi(typeof(PrefabUtility));
        private static readonly PropertyInfo ContentHash = typeof(SerializedProperty).GetProperty("contentHash");

        internal sealed class RemovedGameObjectApi
        {
            private readonly Func<GameObject, IEnumerable> read;
            private readonly PropertyInfo parent;
            private readonly PropertyInfo asset;
            internal readonly Action<GameObject, GameObject, InteractionMode> Apply;
            internal readonly Action<GameObject, GameObject, InteractionMode> Revert;
            internal bool CanList => read != null;

            internal RemovedGameObjectApi(Type prefabUtility)
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.ExactBinding;
                var list = prefabUtility.GetMethod("GetRemovedGameObjects", flags, null, new[] { typeof(GameObject) }, null);
                Type result = list?.ReturnType;
                if (result == null || list.ContainsGenericParameters || !result.IsGenericType || result.GetGenericTypeDefinition() != typeof(List<>))
                    return;
                Type item = result.GetGenericArguments()[0];
                PropertyInfo GameObjectProperty(string name) =>
                    item.GetProperty(name, BindingFlags.Public | BindingFlags.Instance, null, typeof(GameObject), Type.EmptyTypes, null);
                parent = GameObjectProperty("parentOfRemovedGameObjectInInstance");
                asset = GameObjectProperty("assetGameObject");
                if (parent?.GetGetMethod() == null || asset?.GetGetMethod() == null)
                    return;
                read = (Func<GameObject, IEnumerable>)Delegate.CreateDelegate(typeof(Func<GameObject, IEnumerable>), list);
                Action<GameObject, GameObject, InteractionMode> Writer(string name)
                {
                    var method = prefabUtility.GetMethod(name, flags, null, new[] { typeof(GameObject), typeof(GameObject), typeof(InteractionMode) }, null);
                    return method?.ReturnType == typeof(void) && !method.ContainsGenericParameters
                        ? (Action<GameObject, GameObject, InteractionMode>)
                            Delegate.CreateDelegate(typeof(Action<GameObject, GameObject, InteractionMode>), method)
                        : null;
                }
                Apply = Writer("ApplyRemovedGameObject");
                Revert = Writer("RevertRemovedGameObject");
            }

            internal IEnumerable<(GameObject parent, GameObject asset)> Read(GameObject root)
            {
                if (CanList)
                    foreach (object item in read(root))
                        yield return ((GameObject)parent.GetValue(item), (GameObject)asset.GetValue(item));
            }
        }

        private sealed class Entry
        {
            public string Id;
            public string Kind;
            public Object Instance;
            public Object Asset;
            public string PropertyPath;
            public JToken ExpectedValue;
            public GameObject Owner => Instance is Component c ? c.gameObject : (GameObject)Instance;
        }

        public static object Handle(GameObject target, string action, JObject args) => Handle(target, action, args, NativeRemovedObjects);

        internal static object TraceProperty(GameObject target, JObject args)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorUtility.IsPersistent(target) || PrefabStageUtility.GetPrefabStage(target) != null)
                return new ErrorResponse("Trace a connected scene prefab instance in Edit Mode.");
            if (PrefabUtility.GetPrefabInstanceStatus(target) != PrefabInstanceStatus.Connected)
                return new ErrorResponse("Target must belong to a connected prefab instance.");
            var token = args["propertyPath"];
            if (token?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)token) || ((string)token).Length > 512)
                return new ErrorResponse("Provide an exact serialized propertyPath of 1-512 characters.");
            string path = (string)token;
            Object current = target;
            if (args["objectId"] != null)
            {
                var id = args["objectId"];
                if (id.Type != JTokenType.Integer || !int.TryParse(id.ToString(), out int objectId))
                    return new ErrorResponse("objectId must be a 32-bit GameObject or component instance ID.");
                current = UnityObjectIdCompat.InstanceIDToObjectCompat(objectId);
                if (current != target && !(current is Component component && component.gameObject == target))
                    return new ErrorResponse("objectId must identify the selected GameObject or one of its own components.");
            }

            var layers = new JArray();
            int origin = -1;
            var visited = new HashSet<int>();
            while (current != null)
            {
                if (layers.Count >= 64 || !visited.Add(current.GetInstanceIDCompat()))
                    return new ErrorResponse("The source chain is cyclic or exceeds 64 layers.");
                if (PrefabUtility.GetPrefabInstanceStatus(current) == PrefabInstanceStatus.MissingAsset)
                    return new ErrorResponse("A source prefab is missing; property origin is unavailable.");
                Object source = PrefabUtility.GetCorrespondingObjectFromSource(current);
                using var serialized = new SerializedObject(current);
                using var property = serialized.FindProperty(path);
                if (property == null)
                    return new ErrorResponse($"Property '{path}' is absent on source layer {layers.Count}.");
                if (property.propertyType != SerializedPropertyType.String && (property.hasChildren || property.isArray))
                    return new ErrorResponse("Trace one leaf property. Compound properties can inherit different fields from different layers.");
                if (property.propertyType == SerializedPropertyType.String && property.stringValue.Length > 4096)
                    return new ErrorResponse("String exceeds the 4096-character property trace limit.");
                JToken value = Value(property);
                if (value is JObject detail && detail.Value<bool?>("valueAvailable") == false)
                    return new ErrorResponse($"Unsupported leaf type '{property.type}' on layer {layers.Count}.");
                bool overridden = source != null && property.prefabOverride;
                bool storedHere = source == null || overridden;
                if (origin < 0 && storedHere)
                    origin = layers.Count;
                layers.Add(
                    new JObject
                    {
                        ["kind"] =
                            !EditorUtility.IsPersistent(current) ? "scene"
                            : PrefabUtility.GetPrefabAssetType(current) == PrefabAssetType.Variant ? "variant"
                            : "prefab",
                        ["assetPath"] = AssetDatabase.GetAssetPath(current),
                        ["object"] = Describe(current),
                        ["value"] = value,
                        ["status"] =
                            source == null ? "defined"
                            : overridden ? "override"
                            : "inherited",
                        ["defaultOverride"] = source != null && property.isDefaultOverride,
                    }
                );
                current = source;
            }
            return new SuccessResponse(
                "Traced the selected serialized property through its immediate sources.",
                new
                {
                    propertyPath = path,
                    scenePath = target.scene.path,
                    sceneDirty = target.scene.isDirty,
                    originIndex = origin,
                    layers,
                }
            );
        }

        internal static object Handle(GameObject target, string action, JObject args, RemovedGameObjectApi removedObjects)
        {
            try
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                    return new ErrorResponse("Prefab overrides require Edit Mode.");
                if (EditorUtility.IsPersistent(target) || !target.scene.IsValid() || PrefabStageUtility.GetPrefabStage(target) != null)
                    return new ErrorResponse("Target must be a scene prefab instance, outside Prefab Mode.");
                GameObject root = PrefabUtility.GetNearestPrefabInstanceRoot(target);
                if (root == null || PrefabUtility.GetPrefabInstanceStatus(root) != PrefabInstanceStatus.Connected)
                    return new ErrorResponse("Target must belong to a connected prefab instance.");
                var pending = new Stack<Transform>();
                pending.Push(root.transform);
                int objectCount = 0;
                while (pending.Count > 0)
                {
                    Transform current = pending.Pop();
                    if (++objectCount > MaxObjects)
                        return new ErrorResponse($"Instance exceeds {MaxObjects} objects; target a smaller nested instance.");
                    if (objectCount + pending.Count + current.childCount > MaxObjects)
                        return new ErrorResponse($"Instance exceeds {MaxObjects} objects; target a smaller nested instance.");
                    for (int i = 0; i < current.childCount; i++)
                        pending.Push(current.GetChild(i));
                }
                string assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
                int offset = Integer(args, "offset", 0);
                int pageSize = Integer(args, "pageSize", 100);
                if (offset < 0 || pageSize < 1 || pageSize > 500)
                    return new ErrorResponse("offset must be nonnegative and pageSize between 1 and 500.");
                if (action == "list_overrides")
                {
                    if (args["expectedFingerprints"] != null)
                        return new ErrorResponse("expectedFingerprints is only accepted for apply_overrides and revert_overrides.");
                    int? objectId = args["objectId"] == null ? (int?)null : Integer(args, "objectId", 0);
                    if (
                        args["propertyFilter"] != null
                        && (args["propertyFilter"].Type != JTokenType.String || args["propertyFilter"].Value<string>().Length > 512)
                    )
                        return new ErrorResponse("propertyFilter must be a string of at most 512 characters.");
                    string filter = args["propertyFilter"]?.Value<string>();
                    var filtered = Collect(root, assetPath, removedObjects)
                        .Where(e =>
                            (!objectId.HasValue || e.Instance.GetInstanceIDCompat() == objectId || e.Owner.GetInstanceIDCompat() == objectId)
                            && (
                                string.IsNullOrEmpty(filter)
                                || (e.PropertyPath != null && e.PropertyPath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                            )
                        )
                        .ToList();
                    var page = filtered.Skip(offset).Take(pageSize).ToList();
                    return new SuccessResponse(
                        "Prefab instance overrides listed.",
                        new
                        {
                            instanceRoot = Describe(root),
                            prefabPath = assetPath,
                            total = filtered.Count,
                            offset,
                            pageSize,
                            nextOffset = offset + page.Count < filtered.Count ? (int?)(offset + page.Count) : null,
                            removedGameObjectsSupported = removedObjects.CanList && removedObjects.Apply != null && removedObjects.Revert != null,
                            removedGameObjectCapabilities = new
                            {
                                list = removedObjects.CanList,
                                apply = removedObjects.Apply != null,
                                revert = removedObjects.Revert != null,
                            },
                            entries = page.Select(Materialize).ToArray(),
                            groups = page.GroupBy(e => e.Instance.GetInstanceIDCompat())
                                .Select(g => new { target = Describe(g.First().Instance), overrideIds = g.Select(e => e.Id).ToArray() })
                                .ToArray(),
                        }
                    );
                }
                if (args["objectId"] != null || args["propertyFilter"] != null || offset != 0 || pageSize != 100)
                    return new ErrorResponse("Paging/filtering are for list_overrides only; writes require explicit overrideIds.");
                if (
                    !(args["overrideIds"] is JArray ids)
                    || ids.Count < 1
                    || ids.Count > 100
                    || ids.Any(id => id.Type != JTokenType.String || string.IsNullOrWhiteSpace(id.Value<string>()) || id.Value<string>().Length > 2048)
                )
                    return new ErrorResponse("overrideIds must contain 1 to 100 explicit IDs returned by list_overrides.");
                var selectedIds = ids.Values<string>().ToArray();
                if (selectedIds.Distinct(StringComparer.Ordinal).Count() != selectedIds.Length)
                    return new ErrorResponse("overrideIds must be unique.");
                var expected = args["expectedFingerprints"] as JObject;
                if (
                    args["expectedFingerprints"] != null
                    && (expected == null || expected.Count != selectedIds.Length || selectedIds.Any(id => expected[id]?.Type != JTokenType.String))
                )
                    return new ErrorResponse("expectedFingerprints must map every selected property override ID to its listed reviewFingerprint.");
                bool apply = action == "apply_overrides";
                var removedWriter = apply ? removedObjects.Apply : removedObjects.Revert;
                if (removedWriter == null && selectedIds.Any(id => id.StartsWith("removed_gameobject:", StringComparison.Ordinal)))
                    return new ErrorResponse($"The active Editor does not expose the removed GameObject APIs required for {action}.");
                List<Entry> entries = Collect(root, assetPath, removedObjects);
                var selected = new List<Entry>();
                foreach (string id in selectedIds)
                {
                    Entry entry = entries.FirstOrDefault(e => e.Id == id);
                    if (entry == null)
                        return new ErrorResponse($"Override '{id}' no longer exists on this instance. List overrides again.");
                    selected.Add(entry);
                }
                if (apply)
                {
                    string requested = args["prefabPath"]?.Value<string>();
                    if (string.IsNullOrWhiteSpace(requested))
                        return new ErrorResponse("apply_overrides requires prefabPath explicitly.");
                    string contained = AssetPathUtility.GetContainedAssetPath(requested);
                    if (contained != assetPath)
                        return new ErrorResponse(
                            "prefabPath must equal the nearest instance root's prefabPath returned by list_overrides. Target a different nested root to select a different asset."
                        );
                    if (ManagePrefabs.IsDirtyStageForAsset(contained))
                        return new ErrorResponse(
                            $"Prefab '{contained}' has unsaved changes in Prefab Mode. Save or discard the changes before applying overrides."
                        );
                    GameObject assetRoot = AssetDatabase.LoadAssetAtPath<GameObject>(contained);
                    if (assetRoot == null || PrefabUtility.GetPrefabAssetType(assetRoot) == PrefabAssetType.Model || !AssetDatabase.IsOpenForEdit(assetRoot))
                        return new ErrorResponse("The destination prefab must be an editable prefab asset.");
                }
                // Structural changes can invalidate other selected IDs or imply dependency changes.
                if (selected.Any(e => e.Kind != "property") && selected.Count != 1)
                    return new ErrorResponse("Select one structural override per call; property overrides may be batched.");
                foreach (Entry entry in selected)
                    Validate(entry, assetPath, apply);
                foreach (Entry entry in selected)
                {
                    if (entry.Kind != "property")
                    {
                        if (expected != null)
                            return new ErrorResponse("Review fingerprints are available only for property overrides.");
                        continue;
                    }
                    using var serialized = new SerializedObject(apply ? entry.Instance : entry.Asset);
                    using var property = serialized.FindProperty(entry.PropertyPath);
                    if (expected != null)
                    {
                        using var other = new SerializedObject(apply ? entry.Asset : entry.Instance);
                        using var otherProperty = other.FindProperty(entry.PropertyPath);
                        string current = ReviewFingerprint(entry, apply ? property : otherProperty, apply ? otherProperty : property);
                        if (current == null || current != expected[entry.Id].Value<string>())
                            return new ErrorResponse($"Review fingerprint mismatch for '{entry.Id}'. List overrides again before writing.");
                    }
                    entry.ExpectedValue = Value(property);
                }
                Undo.IncrementCurrentGroup();
                int group = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName(apply ? "Apply selected prefab overrides" : "Revert selected prefab overrides");
                try
                {
                    foreach (Entry entry in selected)
                        Mutate(entry, assetPath, apply, removedWriter);
                    MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(root.scene);
                    Undo.CollapseUndoOperations(group);
                }
                catch
                {
                    Undo.RevertAllDownToGroup(group);
                    throw;
                }
                return new SuccessResponse(
                    apply ? "Selected overrides applied." : "Selected overrides reverted.",
                    new
                    {
                        instanceRoot = Describe(root),
                        prefabPath = assetPath,
                        overrideIds = selectedIds,
                        count = selected.Count,
                        dispositions = selected.Select(entry => new { overrideId = entry.Id, disposition = apply ? "applied" : "reverted" }).ToArray(),
                        verification = ObserveRemaining(root, assetPath, selected, apply),
                    }
                );
            }
            catch (ArgumentException ex)
            {
                return new ErrorResponse(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return new ErrorResponse(ex.Message);
            }
        }

        private static int Integer(JObject args, string key, int fallback)
        {
            if (args[key] == null)
                return fallback;
            if (args[key].Type != JTokenType.Integer || !int.TryParse(args[key].ToString(), out int value))
                throw new ArgumentException($"{key} must be a 32-bit integer.");
            return value;
        }

        private static JObject ObserveRemaining(GameObject root, string assetPath, List<Entry> selected, bool apply)
        {
            try
            {
                var remaining = new Stack<Transform>();
                remaining.Push(root.transform);
                int objects = 0,
                    fields = 0,
                    count = 0;
                bool CountOverrides(Object instance) =>
                    instance == null
                    || PrefabUtility.GetCorrespondingObjectFromSourceAtPath(instance, assetPath) == null
                    || VisitPropertyOverrides(instance, ref fields, 1024, property => count++);

                bool complete = true;
                while (remaining.Count > 0)
                {
                    Transform current = remaining.Pop();
                    if (++objects > 128 || current.childCount > 128 - objects - remaining.Count)
                    {
                        complete = false;
                        break;
                    }
                    for (int i = 0; i < current.childCount; i++)
                        remaining.Push(current.GetChild(i));
                    complete = CountOverrides(current.gameObject) && current.GetComponents<Component>().All(CountOverrides);
                    if (!complete)
                        break;
                }
                bool countExact = complete;
                var findings = new JArray();
                var dispositions = new JArray();
                var fieldsToObserve = new PostEditVerification.Batch();
                foreach (Entry entry in selected)
                {
                    bool? retained = null;
                    if (entry.Kind == "property" && entry.Instance != null)
                    {
                        using var serialized = new SerializedObject(entry.Instance);
                        using var property = serialized.FindProperty(entry.PropertyPath);
                        if (property != null)
                            retained = property.prefabOverride && !property.isDefaultOverride;
                    }
                    dispositions.Add(
                        new JObject
                        {
                            ["override_id"] = entry.Id,
                            ["requested_disposition"] = apply ? "applied" : "reverted",
                            ["still_overridden"] = retained.HasValue ? new JValue(retained.Value) : JValue.CreateNull(),
                        }
                    );
                    if (retained == true)
                        findings.Add(new JObject { ["code"] = "selected_override_remaining", ["override_id"] = entry.Id });
                    if (!retained.HasValue)
                        complete = false;
                    if (entry.Kind == "property" && (apply ? entry.Asset : entry.Instance) is Component component)
                        fieldsToObserve.Capture(component, new JObject { [entry.PropertyPath] = entry.ExpectedValue?.DeepClone() });
                }
                JObject fieldReport = fieldsToObserve.Observe();
                complete &= (bool)fieldReport["complete"];
                foreach (JToken finding in (JArray)fieldReport["findings"])
                    if (findings.Count < 32)
                        findings.Add(finding.DeepClone());
                return PostEditVerification.Summary(
                    "selected_disposition_and_bounded_remaining_property_overrides",
                    new JObject
                    {
                        ["selected"] = dispositions,
                        ["remaining_property_count"] = count,
                        ["remaining_count_exact"] = countExact,
                        ["objects_scanned"] = objects,
                        ["fields_scanned"] = fields,
                        ["selected_field_verification"] = fieldReport,
                    },
                    findings,
                    complete
                );
            }
            catch (Exception)
            {
                return PostEditVerification.Unavailable("selected_prefab_overrides", "post_mutation_observation_failed");
            }
        }

        private static bool VisitPropertyOverrides(Object instance, ref int visited, int limit, Action<SerializedProperty> visit)
        {
            using var serialized = new SerializedObject(instance);
            using var property = serialized.GetIterator();
            bool enter = true;
            while (property.Next(enter))
            {
                if (visited >= limit)
                    return false;
                visited++;
                // Serializable classes are containers. Expose overridden values once, at the same paths used for selection.
                bool overridden = property.propertyType != SerializedPropertyType.Generic && property.prefabOverride && !property.isDefaultOverride;
                enter = !overridden;
                if (overridden)
                    visit(property);
            }
            return true;
        }

        private static List<Entry> Collect(GameObject root, string assetPath, RemovedGameObjectApi removedObjects)
        {
            var entries = new List<Entry>();
            int visited = 0;
            void Add(Entry entry)
            {
                if (entries.Count >= MaxRows)
                    throw new InvalidOperationException($"Instance exceeds {MaxRows} overrides; target a smaller nested instance.");
                entry.Id =
                    entry.Kind
                    + ":"
                    + entry.Instance.GetInstanceIDCompat()
                    + ":"
                    + (entry.PropertyPath ?? (entry.Asset != null ? entry.Asset.GetInstanceIDCompat().ToString() : "added"));
                entries.Add(entry);
            }
            foreach (var item in PrefabUtility.GetObjectOverrides(root, false))
            {
                Object instance = item.instanceObject;
                Object source = PrefabUtility.GetCorrespondingObjectFromSourceAtPath(instance, assetPath);
                if (source == null)
                    continue;
                bool complete = VisitPropertyOverrides(instance, ref visited, MaxProperties, property =>
                    Add(
                        new Entry
                        {
                            Kind = "property",
                            Instance = instance,
                            Asset = source,
                            PropertyPath = property.propertyPath,
                        }
                    )
                );
                if (!complete)
                    throw new InvalidOperationException($"Instance exceeds the {MaxProperties} serialized property inspection limit.");
            }
            foreach (var item in PrefabUtility.GetAddedComponents(root))
                Add(new Entry { Kind = "added_component", Instance = item.instanceComponent });
            foreach (var item in PrefabUtility.GetRemovedComponents(root))
                Add(
                    new Entry
                    {
                        Kind = "removed_component",
                        Instance = item.containingInstanceGameObject,
                        Asset = item.assetComponent,
                    }
                );
            foreach (var item in PrefabUtility.GetAddedGameObjects(root))
                Add(new Entry { Kind = "added_gameobject", Instance = item.instanceGameObject });
            foreach (var item in removedObjects.Read(root))
                Add(
                    new Entry
                    {
                        Kind = "removed_gameobject",
                        Instance = item.parent,
                        Asset = item.asset,
                    }
                );
            return entries.OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
        }

        private static JObject Materialize(Entry entry)
        {
            DetailMaterializedForTests?.Invoke();
            var data = new JObject
            {
                ["overrideId"] = entry.Id,
                ["kind"] = entry.Kind,
                ["target"] = Describe(entry.Instance),
                ["assetTarget"] = Describe(entry.Asset),
                ["propertyPath"] = entry.PropertyPath,
            };
            if (entry.Kind == "property")
            {
                using var serialized = new SerializedObject(entry.Instance);
                using var prefab = new SerializedObject(entry.Asset);
                using var property = serialized.FindProperty(entry.PropertyPath);
                using var prefabProperty = prefab.FindProperty(entry.PropertyPath);
                data["currentValue"] = Value(property);
                data["prefabValue"] = Value(prefabProperty);
                data["propertyType"] = property.propertyType.ToString();
                data["applySupported"] = IsSelectiveProperty(property);
                data["reviewFingerprint"] = ReviewFingerprint(entry, property, prefabProperty);
            }
            return data;
        }

        private static string ReviewFingerprint(Entry entry, SerializedProperty instance, SerializedProperty source)
        {
            if (
                source == null
                || !IsSelectiveProperty(instance)
                || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(entry.Asset, out string guid, out long fileId)
            )
                return null;
            JToken localValue = FingerprintValue(instance);
            JToken sourceValue = FingerprintValue(source);
            if (localValue == null || sourceValue == null)
                return null;
            var snapshot = new JArray(entry.Id, guid, fileId, instance.type, source.type, localValue, sourceValue);
            return Hash128.Compute(snapshot.ToString(Newtonsoft.Json.Formatting.None)).ToString();
        }

        private static JToken FingerprintValue(SerializedProperty property)
        {
            // Display values truncate strings and describe referenced objects. Compare the
            // complete field, including a missing reference's ID, without hashing its owner.
            switch (property.propertyType)
            {
                case SerializedPropertyType.String:
                    return Hash128.Compute(property.stringValue).ToString();
                case SerializedPropertyType.ObjectReference:
#if UNITY_6000_4_OR_NEWER
                    return new JValue(EntityId.ToULong(property.objectReferenceEntityIdValue));
#else
                    return new JValue(property.objectReferenceInstanceIDValue);
#endif
                default:
                    var value = Value(property);
                    if (value is JObject unavailable && unavailable.Value<bool?>("valueAvailable") == false)
                        return ContentHash == null ? null : new JValue(ContentHash.GetValue(property).ToString());
                    return value;
            }
        }

        private static JObject Describe(Object obj)
        {
            if (obj == null)
                return null;
            GameObject go = obj is Component component ? component.gameObject : obj as GameObject;
            return new JObject
            {
                ["instanceId"] = obj.GetInstanceIDCompat(),
                ["name"] = obj.name,
                ["type"] = obj.GetType().FullName,
                ["gameObjectInstanceId"] = go != null ? go.GetInstanceIDCompat() : (int?)null,
                ["path"] = go == null ? null : GameObjectLookup.GetGameObjectPath(go),
                ["assetPath"] = AssetDatabase.GetAssetPath(obj),
            };
        }

        private static JToken Value(SerializedProperty property)
        {
            if (property == null)
                return JValue.CreateNull();
            switch (property.propertyType)
            {
                case SerializedPropertyType.Boolean:
                    return new JValue(property.boolValue);
                case SerializedPropertyType.Integer:
                    return new JValue(property.longValue);
                case SerializedPropertyType.Float:
                    return new JValue(property.doubleValue);
                case SerializedPropertyType.String:
                    return new JValue(property.stringValue.Length > 4096 ? property.stringValue.Substring(0, 4096) : property.stringValue);
                case SerializedPropertyType.Enum:
                    return new JValue(property.intValue);
                case SerializedPropertyType.ObjectReference:
                    return Describe(property.objectReferenceValue) ?? (JToken)JValue.CreateNull();
                case SerializedPropertyType.Vector2:
                    return new JArray(property.vector2Value.x, property.vector2Value.y);
                case SerializedPropertyType.Vector3:
                    return new JArray(property.vector3Value.x, property.vector3Value.y, property.vector3Value.z);
                case SerializedPropertyType.Vector4:
                    return new JArray(property.vector4Value.x, property.vector4Value.y, property.vector4Value.z, property.vector4Value.w);
                case SerializedPropertyType.Quaternion:
                    return new JArray(property.quaternionValue.x, property.quaternionValue.y, property.quaternionValue.z, property.quaternionValue.w);
                case SerializedPropertyType.Color:
                    return new JArray(property.colorValue.r, property.colorValue.g, property.colorValue.b, property.colorValue.a);
                default:
                    return new JObject { ["serializedType"] = property.type, ["valueAvailable"] = false };
            }
        }

        private static bool IsSelectiveProperty(SerializedProperty property) =>
            !property.isArray && !property.propertyPath.Contains(".Array.") && property.propertyType != SerializedPropertyType.Generic;

        private static void Validate(Entry entry, string path, bool apply)
        {
            if (entry.Kind == "property")
            {
                using var serialized = new SerializedObject(entry.Instance);
                using var property = serialized.FindProperty(entry.PropertyPath);
                if (property == null || !property.prefabOverride)
                    throw new ArgumentException("Property override no longer exists; list overrides again.");
                if (!IsSelectiveProperty(property))
                    throw new ArgumentException(
                        "Array and compound serialized properties cannot be changed selectively; Unity may change additional overrides."
                    );
                if (
                    apply
                    && property.propertyType == SerializedPropertyType.ObjectReference
                    && property.objectReferenceValue != null
                    && !EditorUtility.IsPersistent(property.objectReferenceValue)
                )
                    throw new ArgumentException("Applying a scene object reference is unsupported. Select a persistent asset reference first.");
            }
            else
            {
                if (apply && entry.Asset != null && AssetDatabase.GetAssetPath(entry.Asset) != path)
                    throw new ArgumentException("Structural override belongs to a different nested prefab asset. Target that nested instance directly.");
                // Component operations may implicitly affect coupled/required components or open dialogs.
                // Reject those before invoking Unity, including dependencies on the asset being restored.
                GameObject owner = entry.Owner;
                Component selected = entry.Instance as Component;
                if (selected == null)
                    selected = entry.Asset as Component;
                if (selected != null)
                {
                    if (selected is ParticleSystem || selected is ParticleSystemRenderer)
                        throw new ArgumentException("Coupled ParticleSystem component overrides must be handled together in the Unity Inspector.");
                    var components = owner.GetComponents<Component>().Where(c => c != null).ToList();
                    GameObject assetOwner =
                        selected == entry.Instance ? PrefabUtility.GetCorrespondingObjectFromSourceAtPath(owner, path) : selected.gameObject;
                    if (assetOwner != null)
                        components.AddRange(assetOwner.GetComponents<Component>().Where(c => c != null));
                    bool stableTransform =
                        assetOwner != null && PrefabUtility.GetCorrespondingObjectFromSourceAtPath(owner.transform, path) == assetOwner.transform;
                    if (
                        components.Any(c =>
                            c.GetType()
                                .GetCustomAttributes(typeof(RequireComponent), true)
                                .Cast<RequireComponent>()
                                .SelectMany(requirement => new[] { requirement.m_Type0, requirement.m_Type1, requirement.m_Type2 })
                                .Any(required => required != null && !(required == typeof(Transform) && stableTransform))
                        )
                    )
                        throw new ArgumentException("Component overrides involving RequireComponent dependencies must be handled in the Unity Inspector.");
                }
                if (apply && entry.Kind.StartsWith("added_", StringComparison.Ordinal))
                {
                    var objects = entry.Kind == "added_gameobject" ? owner.GetComponentsInChildren<Component>(true).Cast<Object>() : new[] { entry.Instance };
                    foreach (Object obj in objects)
                    {
                        if (obj == null)
                            throw new ArgumentException("Added objects with missing scripts cannot be applied.");
                        using var serialized = new SerializedObject(obj);
                        using var property = serialized.GetIterator();
                        int scanned = 0;
                        while (property.Next(true))
                        {
                            if (++scanned > MaxProperties)
                                throw new ArgumentException("Added object exceeds serialized property inspection limit.");
                            if (property.propertyType != SerializedPropertyType.ObjectReference)
                                continue;
                            Object value = property.objectReferenceValue;
                            if (value == null || EditorUtility.IsPersistent(value))
                                continue;
                            GameObject reference = value is Component c ? c.gameObject : value as GameObject;
                            bool inAddedSubtree =
                                entry.Kind == "added_gameobject" && reference != null && (reference == owner || reference.transform.IsChildOf(owner.transform));
                            if (!inAddedSubtree && PrefabUtility.GetCorrespondingObjectFromSourceAtPath(value, path) == null)
                                throw new ArgumentException("Added override references a scene object absent from the destination prefab.");
                        }
                    }
                }
            }
        }

        private static void Mutate(Entry entry, string path, bool apply, Action<GameObject, GameObject, InteractionMode> removedWriter)
        {
            const InteractionMode mode = InteractionMode.UserAction;
            switch (entry.Kind)
            {
                case "property":
                    using (var serialized = new SerializedObject(entry.Instance))
                    {
                        using var property = serialized.FindProperty(entry.PropertyPath);
                        if (apply)
                            PrefabUtility.ApplyPropertyOverride(property, path, mode);
                        else
                            PrefabUtility.RevertPropertyOverride(property, mode);
                    }
                    break;
                case "added_component":
                    if (apply)
                        PrefabUtility.ApplyAddedComponent((Component)entry.Instance, path, mode);
                    else
                        PrefabUtility.RevertAddedComponent((Component)entry.Instance, mode);
                    break;
                case "removed_component":
                    if (apply)
                        PrefabUtility.ApplyRemovedComponent(entry.Owner, (Component)entry.Asset, mode);
                    else
                        PrefabUtility.RevertRemovedComponent(entry.Owner, (Component)entry.Asset, mode);
                    break;
                case "added_gameobject":
                    if (apply)
                        PrefabUtility.ApplyAddedGameObject(entry.Owner, path, mode);
                    else
                        PrefabUtility.RevertAddedGameObject(entry.Owner, mode);
                    break;
                case "removed_gameobject":
                    removedWriter(entry.Owner, (GameObject)entry.Asset, mode);
                    break;
            }
        }
    }
}
