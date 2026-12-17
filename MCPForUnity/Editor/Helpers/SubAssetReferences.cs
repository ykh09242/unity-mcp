using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using MCPForUnity.Runtime.Helpers;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MCPForUnity.Editor.Helpers
{
    // Dependency results identify the containing file, not the referenced
    // subasset. A prefab that only uses a controller must not pin every old tree.
    internal static class SubAssetReferences
    {
        internal static bool ArrayMayHoldReferences(SerializedProperty array)
        {
            // Inspect the serialized shape because type names are ambiguous. A user type
            // can share a primitive's name. Managed elements can vary by index.
            // Copying an iterator for every tiny array in a large serialized
            // object can cost more than simply visiting those elements.
            if (array.arraySize < 32)
                return true;
            using var element = array.GetArrayElementAtIndex(0);
            return element == null
                || element.propertyType
                    is not (
                        SerializedPropertyType.Integer
                        or SerializedPropertyType.Boolean
                        or SerializedPropertyType.Float
                        or SerializedPropertyType.String
                        or SerializedPropertyType.Character
                        or SerializedPropertyType.Enum
                        or SerializedPropertyType.Color
                        or SerializedPropertyType.Vector2
                        or SerializedPropertyType.Vector3
                        or SerializedPropertyType.Vector4
                        or SerializedPropertyType.Quaternion
                        or SerializedPropertyType.Rect
                        or SerializedPropertyType.Bounds
                        or SerializedPropertyType.Vector2Int
                        or SerializedPropertyType.Vector3Int
                        or SerializedPropertyType.RectInt
                        or SerializedPropertyType.BoundsInt
                    );
        }

        internal static bool Visit(Object item, Action<Object> keep)
        {
            if (item == null)
                return false;
            using var serialized = new SerializedObject(item);
            using var property = serialized.GetIterator();
            bool descend = true;
            HashSet<long> managed = null;
            int remaining = 65536;
            while (property.Next(descend))
            {
                if (--remaining < 0)
                    return false;
                if (property.propertyType == SerializedPropertyType.ObjectReference)
                    keep(property.objectReferenceValue);
                else if (property.propertyType == SerializedPropertyType.ExposedReference)
                    keep(property.exposedReferenceValue);
                descend = property.propertyType == SerializedPropertyType.Generic;
                if (property.propertyType == SerializedPropertyType.ManagedReference)
                    descend = (managed ??= new HashSet<long>()).Add(property.managedReferenceId);
                if (descend && property.isArray)
                    descend = ArrayMayHoldReferences(property);
            }
            return true;
        }

        internal static IEnumerable<ScriptableObject> DirtyScriptableObjects()
        {
            // A scene can serialize a new holder inline before it has an asset path.
            foreach (var item in UnityEngine.Resources.FindObjectsOfTypeAll<ScriptableObject>())
                if (item != null && EditorUtility.IsDirty(item))
                    yield return item;
        }

        internal static void KeepExternal(string owner, Object[] candidates, Action<Object> keep, bool includeScripts)
        {
            if (candidates.Length == 0)
                return;
            var pending = new HashSet<Object>(candidates);
            void Retain(Object value)
            {
                if (value != null && pending.Remove(value))
                    keep(value);
            }

            void KeepRemaining()
            {
                foreach (var item in pending)
                    keep(item);
            }

            // Saved dependencies miss newly assigned fields. Do not open a
            // scene, instantiate prefabs or run user callbacks to inspect them.
            foreach (var item in UnityEngine.Resources.FindObjectsOfTypeAll<Behaviour>())
                if (item != null && EditorUtility.IsDirty(item) && !Visit(item, Retain))
                {
                    KeepRemaining();
                    return;
                }
            if (pending.Count == 0)
                return;
            VisitUnsavedClips(Retain, () => pending.Count == 0);
            if (includeScripts && pending.Count > 0)
            {
                foreach (var item in DirtyScriptableObjects())
                {
                    if (pending.Contains(item))
                        continue;
                    if (!Visit(item, Retain))
                    {
                        KeepRemaining();
                        return;
                    }
                }
            }
            if (pending.Count == 0)
                return;

            var ids = new Dictionary<long, Object>();
            foreach (var item in pending)
            {
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(item, out string _, out long id) || id == 0)
                {
                    KeepRemaining();
                    return;
                }
                ids.Add(id, item);
            }

            // Check only direct dependents. Decimal local IDs suffice for a
            // conservative rejection test on Unity text. An unrelated match
            // can retain a candidate, but cannot authorize its destruction.
            string filter = "t:Scene t:Prefab t:AnimationClip" + (includeScripts ? " t:ScriptableObject" : "");
            char[] buffer = null;
            long budget = 16 * 1024 * 1024;
            foreach (string path in AssetPathUtility.DirectDependents(owner, filter))
            {
                if (!InspectSaved(path))
                {
                    KeepRemaining();
                    return;
                }
                if (pending.Count == 0)
                    return;
            }

            bool InspectSaved(string path)
            {
                try
                {
                    UnityAssetPath.ResolveRead(path, true, false, null, out string physical);
                    if (physical == null)
                        return false;
                    using var file = File.OpenRead(physical);
                    if (file.Length > budget)
                        return false;
                    budget -= file.Length;
                    buffer ??= new char[16384];
                    using var reader = new StreamReader(file);
                    return InspectText(reader, buffer, ids, Retain);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }

        internal static void VisitUnsavedClips(Action<Object> keep, Func<bool> complete)
        {
            // The dependency database only sees saved keyframes and events.
            foreach (var clip in UnityEngine.Resources.FindObjectsOfTypeAll<AnimationClip>())
            {
                if (clip == null || (EditorUtility.IsPersistent(clip) && !EditorUtility.IsDirty(clip)))
                    continue;
                VisitClip(clip, keep, complete);
                if (complete())
                    return;
            }
        }

        internal static void VisitClip(AnimationClip clip, Action<Object> keep, Func<bool> complete = null)
        {
            foreach (var entry in AnimationUtility.GetAnimationEvents(clip))
                keep(entry.objectReferenceParameter);
            // Each native query allocates the entire result array.
            if (complete?.Invoke() == true)
                return;
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                foreach (var key in AnimationUtility.GetObjectReferenceCurve(clip, binding))
                    keep(key.value);
                if (complete?.Invoke() == true)
                    return;
            }
        }

        // Scan each character once regardless of the number of old tree and
        // behaviour IDs. Carry the longest signed Int64 across block boundaries.
        internal static bool InspectText(TextReader reader, char[] buffer, Dictionary<long, Object> ids, Action<Object> keep)
        {
            const int overlap = 20;
            if (buffer.Length <= overlap)
                throw new ArgumentException("Buffer must hold a complete local ID.", nameof(buffer));
            int start = 0;
            while (true)
            {
                int length = start + reader.ReadBlock(buffer, start, buffer.Length - start);
                var chunk = buffer.AsSpan(0, length);
                if ((start == 0 && !chunk.StartsWith("%YAML ".AsSpan())) || chunk.IndexOf('\0') >= 0)
                    return false;
                for (int i = 0; i < length; )
                {
                    if (buffer[i] < '0' || buffer[i] > '9')
                    {
                        i++;
                        continue;
                    }
                    int begin = i > 0 && buffer[i - 1] == '-' ? i - 1 : i;
                    do
                    {
                        i++;
                    } while (i < length && buffer[i] >= '0' && buffer[i] <= '9');
                    if (i == length && length == buffer.Length)
                        break;
                    if (
                        long.TryParse(chunk.Slice(begin, i - begin), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long id)
                        && ids.TryGetValue(id, out var item)
                    )
                    {
                        ids.Remove(id);
                        keep(item);
                        if (ids.Count == 0)
                            return true;
                    }
                }
                if (length < buffer.Length)
                    return true;
                Array.Copy(buffer, length - overlap, buffer, 0, overlap);
                start = overlap;
            }
        }
    }
}
