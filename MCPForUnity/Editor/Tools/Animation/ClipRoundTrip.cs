using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Animation
{
    internal static class ClipRoundTrip
    {
        private sealed class Binding
        {
            internal EditorCurveBinding Value;
            internal bool Objects;
            internal string Id =>
                Hash128
                    .Compute(
                        new JArray(Objects ? "object" : "float", Value.path, Value.type.AssemblyQualifiedName, Value.propertyName).ToString(
                            Newtonsoft.Json.Formatting.None
                        )
                    )
                    .ToString();
        }

        internal static object Handle(JObject request, string action)
        {
            AnimationAssetAccess.Stable();
            if (request.ToString(Newtonsoft.Json.Formatting.None).Length > 1048576)
                throw new ArgumentException("Animation round-trip request exceeds 1 MiB.");
            string path = AnimationAssetAccess.Path(request, "clipPath");
            // The binding and expected revision must come from a read of the same clip.
            AnimationClip clip = AnimationAssetAccess.LoadClip(request, path, forWrite: false, defaultToMainClip: true);
            if (clip == null)
                throw new ArgumentException($"AnimationClip not found at '{path}'.");
            if (action == "replace_curve" || action == "delete_curve")
                AnimationAssetAccess.RequireWritableClipPath(path);
            var bindings = AnimationUtility
                .GetCurveBindings(clip)
                .Select(binding => new Binding { Value = binding })
                .Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip).Select(binding => new Binding { Value = binding, Objects = true }))
                .OrderBy(binding => binding.Id, StringComparer.Ordinal)
                .ToArray();
            if (bindings.Length > 2048)
                throw new ArgumentException("Clip exceeds 2048 curve bindings.");
            var assets = new UnityEngine.Object[] { clip };
            byte[] source = AnimationAssetAccess.ReadRevisionSource(path);
            string revision = AnimationAssetAccess.Revision(path, assets, source);
            if (action == "get_curves")
            {
                GameObject root = null;
                if (request["target"] != null)
                {
                    var selector = request["target"];
                    string method = GameObjectLookup.InstructionSearchMethod(selector as JObject, (string)request["searchMethod"]);
                    if (
                        !string.IsNullOrEmpty(method)
                        && !string.Equals(method, "by_id_or_name_or_path", StringComparison.OrdinalIgnoreCase)
                        && !GameObjectLookup.KnownSearchMethod(method).HasValue
                    )
                        throw new ArgumentException($"Unknown search method '{method}'.");
                    string find = (selector as JObject)?["find"]?.ToString();
                    string asset = find == null ? null : AssetPathUtility.NormalizeSeparators(find);
                    root =
                        asset != null
                        && asset.StartsWith("Assets/", StringComparison.Ordinal)
                        && (
                            string.IsNullOrEmpty(method)
                            || method.Equals("by_path", StringComparison.OrdinalIgnoreCase)
                            || method.Equals("by_id_or_name_or_path", StringComparison.OrdinalIgnoreCase)
                        )
                            ? AssetDatabase.LoadAssetAtPath<GameObject>(AssetPathUtility.GetContainedAssetPath(asset))
                            : GameObjectLookup.FindMutationTarget(selector, method, includeInactive: true);
                    if (root == null)
                        throw new ArgumentException("Animation binding root was not found.");
                }
                return AnimationAssetAccess.Page(
                    bindings.Length,
                    index =>
                    {
                        var binding = bindings[index];
                        var row = new JObject
                        {
                            ["binding_id"] = binding.Id,
                            ["kind"] = binding.Objects ? "object" : "float",
                            ["path"] = binding.Value.path,
                            ["property"] = binding.Value.propertyName,
                            ["type"] = binding.Value.type.AssemblyQualifiedName,
                            ["clip_file_id"] = AnimationAssetAccess.Id(clip),
                        };
                        if (root != null)
                        {
                            var animated = AnimationUtility.GetAnimatedObject(root, binding.Value);
                            row["binding_root_instance_id"] = root.GetInstanceIDCompat();
                            row["animated_object_status"] = animated != null ? "resolved" : "unresolved";
                            row["animated_object_instance_id"] = animated != null ? new JValue(animated.GetInstanceIDCompat()) : JValue.CreateNull();
                        }
                        return row;
                    },
                    request,
                    revision,
                    "curves"
                );
            }
            string id = AnimationAssetAccess.Text(request, "bindingId");
            Binding selected = bindings.SingleOrDefault(binding => binding.Id == id);
            if (selected == null)
                throw new ArgumentException("binding_id is stale or does not belong to this clip.");
            if (action == "get_curve")
                return Read(clip, selected, request, revision);
            AnimationAssetAccess.Expected(request, revision);
            AnimationCurve curve = null;
            ObjectReferenceKeyframe[] objects = null;
            if (action == "replace_curve")
            {
                if (!(request["keys"] is JArray keys) || keys.Count < 1 || keys.Count > 1024)
                    throw new ArgumentException("Replacement requires 1-1024 ordered keys; use clip_delete_curve to remove a curve.");
                if (selected.Objects)
                    objects = ObjectKeys(keys);
                else
                    curve = FloatKeys(keys, AnimationUtility.GetEditorCurve(clip, selected.Value));
            }
            string fullPath = AssetPathUtility.GetFullAssetPath(path);
            string originalDigest = AtomicAssetFile.Digest(source);
            bool staged = ValidateCandidate(clip, path, source, selected, objects, curve);
            // A staged import can run Editor callbacks. Check the whole file after validation, before touching the live clip.
            AnimationAssetAccess.RequireWritableClip(path, clip);
            if (staged)
                AnimationAssetAccess.Expected(request, AnimationAssetAccess.Revision(path, assets));
            string savedDigest = null;
            var checkBeforeSave = AssetPathUtility.CheckBeforeSave(clip);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            string name = action == "delete_curve" ? "Delete Animation Curve" : "Replace Animation Curve";
            Undo.SetCurrentGroupName(name);
            try
            {
                Undo.RegisterCompleteObjectUndo(clip, name);
                SetCurve(clip, selected, objects, curve);
                EditorUtility.SetDirty(clip);
                // Unity's serialized object limit is knowable before persistence. Its on-disk
                // size also depends on sibling subassets and the project's serialization mode.
                AnimationAssetAccess.Revision(path, assets, source);
                if (AtomicAssetFile.DigestFile(fullPath) != originalDigest)
                    throw new ArgumentException("The clip file changed while preparing the edit. Read it again.");
                if (checkBeforeSave() is string conflict)
                {
                    throw new ArgumentException(conflict);
                }
                try
                {
                    AssetDatabase.SaveAssetIfDirty(clip);
                }
                finally
                {
                    savedDigest = AtomicAssetFile.DigestFile(fullPath);
                }
                if (EditorUtility.IsDirty(clip))
                    throw new ArgumentException("The selected clip remained dirty after saving.");
                string finalRevision = AnimationAssetAccess.Revision(path, assets);
                JObject verification = AnimationObservation.Curve(clip, selected.Value, selected.Objects, path, finalRevision);
                verification["binding_id"] = id;
                Undo.CollapseUndoOperations(group);
                return new SuccessResponse(
                    "Selected curve edited; unrelated curves and asset identity retained.",
                    new
                    {
                        binding_id = id,
                        clip_file_id = AnimationAssetAccess.Id(clip),
                        revision = finalRevision,
                        undo_group = group,
                        verification,
                    }
                );
            }
            catch (Exception failure)
            {
                try
                {
                    // A callback can register an unrelated sibling in our Undo group.
                    // Leave both edits visible instead of reverting the callback's work.
                    if (checkBeforeSave() != null)
                        throw new InvalidOperationException("Unsaved callback edits share the Undo group.");
                    Undo.RevertAllDownToGroup(group);
                    EditorUtility.ClearDirty(clip);
                    if (savedDigest != null && savedDigest != originalDigest)
                        AtomicAssetFile.Replace(fullPath, source, savedDigest);
                    if (AnimationAssetAccess.Revision(path, assets) != revision || EditorUtility.IsDirty(clip))
                        throw new InvalidOperationException("The file or live clip differs from its pre-edit revision.");
                }
                catch (Exception recovery)
                {
                    throw new ArgumentException(
                        $"Curve edit failed ({failure.Message}). Recovery was incomplete: {recovery.Message} Inspect '{path}' before retrying."
                    );
                }
                throw;
            }
            finally
            {
                Undo.IncrementCurrentGroup();
            }
        }

        private static void SetCurve(AnimationClip clip, Binding binding, ObjectReferenceKeyframe[] objects, AnimationCurve curve)
        {
            if (binding.Objects)
                AnimationUtility.SetObjectReferenceCurve(clip, binding.Value, objects);
            else
                AnimationUtility.SetEditorCurve(clip, binding.Value, curve);
        }

        private static bool ValidateCandidate(
            AnimationClip clip,
            string path,
            byte[] source,
            Binding binding,
            ObjectReferenceKeyframe[] objects,
            AnimationCurve curve
        )
        {
            string id = AnimationAssetAccess.Id(clip);
            var candidate = new AnimationClip();
            try
            {
                EditorUtility.CopySerialized(clip, candidate);
                SetCurve(candidate, binding, objects, curve);
                int stateSize = AnimationAssetAccess.CheckClipRevisionSize(path, id, candidate);
                // Close to either limit, let Unity serialize the complete file, including its
                // sibling subassets and generated binding data, without touching the live clip.
                if (source.Length >= AnimationAssetAccess.MaxSourceBytes / 2 || stateSize >= AnimationAssetAccess.MaxStateCharacters / 2)
                {
                    CheckSavedCandidate(path, id, candidate, source);
                    return true;
                }
                return false;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(candidate);
            }
        }

        private static void CheckSavedCandidate(string path, string id, AnimationClip candidate, byte[] source)
        {
            using var folders = new AssetFolderScope();
            string stage = "Assets/__McpCurve_" + Guid.NewGuid().ToString("N") + "/" + System.IO.Path.GetFileName(path);
            folders.EnsureParentDirectory(stage);
            if (AssetPathUtility.IsAssetDestinationOccupied(stage))
                throw new ArgumentException("The curve staging path is already occupied.");
            string full = AssetPathUtility.GetFullAssetPath(stage);
            string guid = null;
            bool created = false;
            try
            {
                // CopyAsset can flush pending changes on the source as a side effect.
                AtomicAssetFile.Create(full, source);
                created = true;
                AssetDatabase.ImportAsset(stage, ImportAssetOptions.ForceSynchronousImport);
                guid = AssetDatabase.AssetPathToGUID(stage, AssetPathToGUIDOptions.OnlyExistingAssets);
                if (string.IsNullOrEmpty(guid))
                    throw new ArgumentException("Could not stage the complete clip file for size validation.");
                var copies = AssetDatabase.LoadAllAssetsAtPath(stage).Where(asset => asset != null).ToDictionary(AnimationAssetAccess.Id);
                if (!copies.TryGetValue(id, out var selected) || !(selected is AnimationClip stagedClip))
                    throw new ArgumentException("Could not identify the selected clip in its staged file.");
                EditorUtility.CopySerialized(candidate, stagedClip);
                // References to siblings must stay local when Unity measures the staged file.
                using (var serialized = new SerializedObject(stagedClip))
                using (var field = serialized.GetIterator())
                {
                    while (field.Next(true))
                    {
                        if (field.propertyType != SerializedPropertyType.ObjectReference)
                            continue;
                        var target = field.objectReferenceValue;
                        if (target != null && AssetDatabase.GetAssetPath(target) == path)
                            field.objectReferenceValue = copies[AnimationAssetAccess.Id(target)];
                    }
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
                EditorUtility.SetDirty(stagedClip);
                AssetDatabase.SaveAssetIfDirty(stagedClip);
                AnimationAssetAccess.CheckSourceSize(new System.IO.FileInfo(AssetPathUtility.GetFullAssetPath(stage)).Length);
                AnimationAssetAccess.CheckClipRevisionSize(path, id, stagedClip);
            }
            finally
            {
                if (created)
                {
                    string current = AssetDatabase.AssetPathToGUID(stage, AssetPathToGUIDOptions.OnlyExistingAssets);
                    if (
                        !string.IsNullOrEmpty(current)
                        && (current == guid || guid == null && AtomicAssetFile.DigestFile(full) == AtomicAssetFile.Digest(source))
                    )
                    {
                        if (!AssetDatabase.DeleteAsset(stage))
                            throw new InvalidOperationException($"Could not remove the temporary clip size check at '{stage}'.");
                    }
                    else if (
                        string.IsNullOrEmpty(current)
                        && !System.IO.File.Exists(full + ".meta")
                        && AtomicAssetFile.DigestFile(full) == AtomicAssetFile.Digest(source)
                    )
                        System.IO.File.Delete(full);
                    else
                        throw new InvalidOperationException($"Staging identity changed. Inspect '{stage}' before retrying.");
                }
            }
        }

        private static object Read(AnimationClip clip, Binding binding, JObject request, string revision)
        {
            if (binding.Objects)
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding.Value);
                if (keys.Length > 16384)
                    throw new ArgumentException("Curve exceeds 16384 keys.");
                return AnimationAssetAccess.Page(
                    keys.Length,
                    index => new JObject { ["time"] = keys[index].time, ["value"] = AnimationAssetAccess.Reference(keys[index].value) },
                    request,
                    revision,
                    "keys"
                );
            }
            AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, binding.Value);
            if (curve.length > 16384)
                throw new ArgumentException("Curve exceeds 16384 keys.");
            return AnimationAssetAccess.Page(
                curve.length,
                index =>
                {
                    var key = curve[index];
                    return new JObject
                    {
                        ["time"] = key.time,
                        ["value"] = key.value,
                        ["in_tangent"] = Tangent(key.inTangent),
                        ["out_tangent"] = Tangent(key.outTangent),
                        ["in_weight"] = key.inWeight,
                        ["out_weight"] = key.outWeight,
                        ["weighted_mode"] = (int)key.weightedMode,
                        ["broken"] = AnimationUtility.GetKeyBroken(curve, index),
                        ["left_tangent_mode"] = (int)AnimationUtility.GetKeyLeftTangentMode(curve, index),
                        ["right_tangent_mode"] = (int)AnimationUtility.GetKeyRightTangentMode(curve, index),
                    };
                },
                request,
                revision,
                "keys"
            );
        }

        private static JToken Tangent(float value) =>
            float.IsPositiveInfinity(value) ? new JValue("Infinity")
            : float.IsNegativeInfinity(value) ? new JValue("-Infinity")
            : new JValue(value);

        private static ObjectReferenceKeyframe[] ObjectKeys(JArray input)
        {
            var keys = new List<ObjectReferenceKeyframe>();
            float previous = -1;
            foreach (JToken token in input)
            {
                if (!(token is JObject key))
                    throw new ArgumentException("Every key must be an object.");
                AnimationAssetAccess.Keys(key, "time", "value");
                float time = Time(key, previous);
                previous = time;
                UnityEngine.Object value = AnimationAssetAccess.ResolveReference(key["value"]);
                keys.Add(new ObjectReferenceKeyframe { time = time, value = value });
            }
            return keys.ToArray();
        }

        private static AnimationCurve FloatKeys(JArray input, AnimationCurve previousCurve)
        {
            var keys = new List<Keyframe>();
            float previous = -1;
            foreach (JToken token in input)
            {
                if (!(token is JObject key))
                    throw new ArgumentException("Every key must be an object.");
                AnimationAssetAccess.Keys(
                    key,
                    "time",
                    "value",
                    "inTangent",
                    "outTangent",
                    "inWeight",
                    "outWeight",
                    "weightedMode",
                    "broken",
                    "leftTangentMode",
                    "rightTangentMode"
                );
                float time = Time(key, previous);
                previous = time;
                var item = new Keyframe(
                    time,
                    AnimationAssetAccess.Number(key["value"]),
                    key["inTangent"] == null ? 0 : AnimationAssetAccess.Number(key["inTangent"], true),
                    key["outTangent"] == null ? 0 : AnimationAssetAccess.Number(key["outTangent"], true)
                );
                item.weightedMode = (WeightedMode)AnimationAssetAccess.Integer(key, "weightedMode", 0, 0, 3);
                item.inWeight = key["inWeight"] == null ? 1f / 3 : AnimationAssetAccess.Number(key["inWeight"]);
                item.outWeight = key["outWeight"] == null ? 1f / 3 : AnimationAssetAccess.Number(key["outWeight"]);
                if (item.inWeight < 0 || item.inWeight > 1 || item.outWeight < 0 || item.outWeight > 1)
                    throw new ArgumentException("Tangent weights must be in [0,1].");
                keys.Add(item);
            }
            var curve = new AnimationCurve(keys.ToArray()) { preWrapMode = previousCurve.preWrapMode, postWrapMode = previousCurve.postWrapMode };
            for (int i = 0; i < input.Count; i++)
            {
                var key = (JObject)input[i];
                bool broken = key["broken"] == null || AnimationAssetAccess.Boolean(key["broken"]);
                var left = (AnimationUtility.TangentMode)AnimationAssetAccess.Integer(key, "leftTangentMode", 0, 0, 4);
                var right = (AnimationUtility.TangentMode)AnimationAssetAccess.Integer(key, "rightTangentMode", 0, 0, 4);
                AnimationUtility.SetKeyBroken(curve, i, broken);
                AnimationUtility.SetKeyLeftTangentMode(curve, i, left);
                AnimationUtility.SetKeyRightTangentMode(curve, i, right);
            }
            return curve;
        }

        private static float Time(JObject key, float previous)
        {
            float time = AnimationAssetAccess.Number(key["time"]);
            if (time < 0 || time <= previous)
                throw new ArgumentException("Key times must be nonnegative and strictly increasing.");
            return time;
        }
    }
}
