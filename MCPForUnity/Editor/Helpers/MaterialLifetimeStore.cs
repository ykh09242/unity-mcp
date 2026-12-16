using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    // No FilePath: ownership survives domain reloads without creating project files.
    // Undo owns historical objects. Pruning drops our references; it never destroys a material
    // that a scene, another renderer or an Undo record could still use.
    internal sealed class MaterialLifetimeStore : ScriptableSingleton<MaterialLifetimeStore>
    {
        [Serializable]
        private sealed class Entry
        {
            public Renderer Owner;
            public int Slot;
            public Material Material;
        }

        [SerializeField]
        private List<Entry> entries = new List<Entry>();

        [NonSerialized]
        private double nextPrune;

        [NonSerialized]
        private bool scheduled;

        [NonSerialized]
        private readonly Dictionary<Renderer, Material[]> pruneSlots = new Dictionary<Renderer, Material[]>();

        internal int OwnedCount => entries.Count;

        private void OnEnable()
        {
            Undo.undoRedoPerformed -= OnUndoRedo;
            Undo.undoRedoPerformed += OnUndoRedo;
            StopUpdating();
            if (entries.Count > 0)
                Schedule();
        }

        private void OnDisable()
        {
            Undo.undoRedoPerformed -= OnUndoRedo;
            StopUpdating();
        }

        private void OnUndoRedo()
        {
            // Undo can restore serialized ownership after an empty registry stopped
            // polling; its nonserialized scheduling flag is not part of Undo state.
            if (entries.Count > 0)
                Schedule();
            else
                StopUpdating();
        }

        private void StopUpdating()
        {
            EditorApplication.update -= Update;
            scheduled = false;
        }

        private void Schedule()
        {
            if (scheduled)
                return;
            nextPrune = EditorApplication.timeSinceStartup + 10;
            EditorApplication.update += Update;
            scheduled = true;
        }

        private void Update()
        {
            if (EditorApplication.timeSinceStartup < nextPrune)
                return;
            Prune();
            nextPrune = EditorApplication.timeSinceStartup + 10;
        }

        private void Prune()
        {
            int retained = 0;
            try
            {
                for (int index = 0; index < entries.Count; index++)
                {
                    Entry entry = entries[index];
                    if (entry.Owner == null || entry.Material == null || EditorUtility.IsPersistent(entry.Material))
                        continue;
                    if (!pruneSlots.TryGetValue(entry.Owner, out var slots))
                    {
                        slots = entry.Owner.sharedMaterials;
                        pruneSlots.Add(entry.Owner, slots);
                    }
                    if (entry.Slot >= slots.Length || slots[entry.Slot] != entry.Material)
                        continue;
                    entries[retained++] = entry;
                }
                if (retained < entries.Count)
                    entries.RemoveRange(retained, entries.Count - retained);
            }
            finally
            {
                // Reuse the lookup storage without retaining renderers, slot arrays or historical materials.
                pruneSlots.Clear();
            }
            if (entries.Count == 0)
                StopUpdating();
        }

        // The caller owns the Undo group and rolls it back if a later edit/readback fails.
        internal Material PrepareInstance(Renderer renderer, int slot, Material source, string undoLabel)
        {
            RendererHelpers.RequireInstanceTarget(renderer);
            Entry owned = entries.Find(entry => entry.Owner == renderer && entry.Slot == slot);
            Material current = renderer.sharedMaterials[slot];
            if (
                owned != null
                && owned.Material != null
                && owned.Material == current
                && !EditorUtility.IsPersistent(current)
                && IsExclusive(current, renderer, slot)
            )
            {
                Undo.RegisterCompleteObjectUndo(current, undoLabel);
                if (source != current)
                {
                    current.shader = source.shader;
                    current.CopyPropertiesFromMaterial(source);
                }
                return current;
            }

            var material = new Material(source) { name = source.name + " (MCP Instance)" };
            Undo.RegisterCreatedObjectUndo(material, undoLabel);
            // Redo must recreate the material before restoring ownership references.
            Undo.RegisterCompleteObjectUndo(this, undoLabel);
            Undo.RegisterCompleteObjectUndo(renderer, undoLabel);
            var slots = renderer.sharedMaterials;
            slots[slot] = material;
            renderer.sharedMaterials = slots;
            entries.RemoveAll(entry => entry.Owner == renderer && entry.Slot == slot);
            entries.Add(
                new Entry
                {
                    Owner = renderer,
                    Slot = slot,
                    Material = material,
                }
            );
            EditorUtility.SetDirty(this);
            EditorUtility.SetDirty(renderer);
            PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
            Schedule();
            return material;
        }

        // Direct serialized fields may hold a material before a component (e.g. an inactive
        // Graphic) publishes any renderer slots. Never follow references back into the owner.
        private static bool VisitReferences(UnityEngine.Object candidate, Func<SerializedProperty, bool> visit)
        {
            if (candidate == null || candidate is MaterialLifetimeStore || candidate is UnityEditor.Editor || candidate is EditorWindow)
                return false;
            if (candidate.GetType().Assembly == typeof(UnityEditor.Editor).Assembly)
                return false;
            using var serialized = new SerializedObject(candidate);
            using var property = serialized.GetIterator();
            bool descend = true;
            HashSet<long> managed = null;
            while (property.Next(descend))
            {
                if (property.propertyType == SerializedPropertyType.ObjectReference)
                {
                    if (visit(property))
                        return true;
                }
                descend = property.propertyType == SerializedPropertyType.Generic;
                if (property.propertyType == SerializedPropertyType.ManagedReference)
                    descend = (managed ??= new HashSet<long>()).Add(property.managedReferenceId);
                if (descend && property.isArray)
                    descend = ArrayMayHoldReferences(property);
            }
            return false;
        }

        internal static bool ArrayMayHoldReferences(SerializedProperty array)
        {
            // Inspect the serialized shape, not a type-name string. A user type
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

        internal static bool IsExclusive(Material material, Renderer owner = null, int slot = -1) =>
            ExclusiveMaterials(new[] { material }, owner, slot).Contains(material);

        internal static HashSet<Material> ExclusiveMaterials(IEnumerable<Material> candidates, Renderer owner = null, int slot = -1)
        {
            // Evaluate the whole transaction in one pass. Comparing IDs avoids
            // loading arbitrary serialized references while visiting a field.
            var remaining = new HashSet<Material>(candidates.Where(m => m != null));
            if (remaining.Count == 0)
                return remaining;
            remaining.Remove(RenderSettings.skybox);
            foreach (var texture in UnityEngine.Resources.FindObjectsOfTypeAll<CustomRenderTexture>())
            {
                remaining.Remove(texture.material);
                remaining.Remove(texture.initializationMaterial);
            }
            // Existing legacy projectors can still hold a material even where creation is obsolete.
#pragma warning disable CS0618
            foreach (var projector in UnityEngine.Resources.FindObjectsOfTypeAll<Projector>())
                remaining.Remove(projector.material);
#pragma warning restore CS0618
            if (UnityEngine.SceneManagement.SceneManager.sceneCount > 1)
            {
                foreach (var settings in UnityEngine.Resources.FindObjectsOfTypeAll<RenderSettings>())
                {
                    using var serialized = new SerializedObject(settings);
                    var skyboxProperty = serialized.FindProperty("m_SkyboxMaterial");
                    if (skyboxProperty == null)
                    {
                        remaining.Clear();
                        return remaining;
                    }
                    remaining.Remove(skyboxProperty.objectReferenceValue as Material);
                }
            }
            foreach (var skybox in UnityEngine.Resources.FindObjectsOfTypeAll<Skybox>())
                remaining.Remove(skybox.material);
            foreach (Renderer renderer in UnityEngine.Resources.FindObjectsOfTypeAll<Renderer>())
            {
                var materials = renderer.sharedMaterials;
                for (int index = 0; index < materials.Length; index++)
                    if (renderer != owner || index != slot)
                        remaining.Remove(materials[index]);
            }
            foreach (var canvas in UnityEngine.Resources.FindObjectsOfTypeAll<CanvasRenderer>())
            {
                for (int i = 0; i < canvas.materialCount; i++)
                    remaining.Remove(canvas.GetMaterial(i));
                for (int i = 0; i < canvas.popMaterialCount; i++)
                    remaining.Remove(canvas.GetPopMaterial(i));
            }
            if (remaining.Count == 0)
                return remaining;
#if UNITY_6000_4_OR_NEWER
            var byId = remaining.ToDictionary(m => m.GetEntityId());
#else
            var byId = remaining.ToDictionary(m => m.GetInstanceID());
#endif
            bool Check(SerializedProperty property)
            {
#if UNITY_6000_4_OR_NEWER
                var id = property.objectReferenceEntityIdValue;
#else
                var id = property.objectReferenceInstanceIDValue;
#endif
                if (byId.TryGetValue(id, out var referenced))
                    remaining.Remove(referenced);
                return remaining.Count == 0;
            }
            // Keep Terrain optional for projects without the module.
            var terrain = Type.GetType("UnityEngine.Terrain, UnityEngine.TerrainModule");
            if (terrain != null)
                foreach (var component in UnityEngine.Resources.FindObjectsOfTypeAll(terrain))
                    if (VisitReferences(component, Check))
                        return remaining;
            foreach (var component in UnityEngine.Resources.FindObjectsOfTypeAll<MonoBehaviour>())
                if (VisitReferences(component, Check))
                    return remaining;
            foreach (var asset in UnityEngine.Resources.FindObjectsOfTypeAll<ScriptableObject>())
                if (VisitReferences(asset, Check))
                    return remaining;
            return remaining;
        }
    }
}
