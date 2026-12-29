using System;
using System.Collections.Generic;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Prefabs;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManagePrefabsMaterialIntegrityTests
    {
        private string assetRoot;
        private string folderGuid;
        private Scene ownedScene;
        private Object[] originalSelection;
        private Object originalActiveSelection;
        private readonly List<Object> runtimeObjects = new List<Object>();
        private readonly PrefabTestSceneFixture testScene = new PrefabTestSceneFixture();
        private bool capturedState;

        [OneTimeSetUp]
        public void PrepareRunnerBootstrap() => testScene.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void RestoreRunnerBootstrap() => testScene.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            ownedScene = default;
            assetRoot = null;
            folderGuid = null;
            originalSelection = null;
            originalActiveSelection = null;
            capturedState = false;
            runtimeObjects.Clear();
            originalSelection = Selection.objects;
            originalActiveSelection = Selection.activeObject;
            capturedState = true;
            string suffix = Guid.NewGuid().ToString("N");
            ownedScene = testScene.Create("McpPrefabMaterialIntegrity_", suffix);
            assetRoot = "Assets/__McpPrefabMaterialIntegrity_" + suffix;
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot));
            folderGuid = AssetDatabase.CreateFolder("Assets", "__McpPrefabMaterialIntegrity_" + suffix);
            Assert.IsNotEmpty(folderGuid);
        }

        [TearDown]
        public void TearDown()
        {
            if (!capturedState)
                return;
            try
            {
                foreach (Object item in runtimeObjects)
                    if (item != null && !EditorUtility.IsPersistent(item))
                        Object.DestroyImmediate(item);
                runtimeObjects.Clear();
                if (!string.IsNullOrEmpty(folderGuid))
                {
                    Assert.IsTrue(assetRoot.StartsWith("Assets/__McpPrefabMaterialIntegrity_", StringComparison.Ordinal));
                    Assert.AreEqual(32, assetRoot.Substring("Assets/__McpPrefabMaterialIntegrity_".Length).Length);
                    Assert.AreEqual(folderGuid, AssetDatabase.AssetPathToGUID(assetRoot));
                    Assert.IsTrue(AssetDatabase.DeleteAsset(assetRoot));
                }
            }
            finally
            {
                try
                {
                    testScene.Close();
                }
                finally
                {
                    Selection.objects = originalSelection ?? Array.Empty<Object>();
                    Selection.activeObject = originalActiveSelection;
                    capturedState = false;
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void HelpersExcludedFromPrefabCannotAllocateOrBlockMaterialPaths(bool ancestor)
        {
            GameObject root = Root();
            var parent = new GameObject("Transient");
            parent.transform.SetParent(root.transform);
            var transient = Material(Color.red);
            var helper = Child(parent, "Helper/Glyph", transient);
            (ancestor ? parent : helper.gameObject).hideFlags |= HideFlags.DontSaveInEditor;
            var visible = Child(root, "Included", Material(Color.blue));
            Create(root, "WithoutHelpers");
            Assert.AreSame(transient, helper.sharedMaterial);
            Assert.IsTrue(EditorUtility.IsPersistent(visible.sharedMaterial));
            Assert.AreEqual(1, AssetDatabase.FindAssets("t:Material", new[] { assetRoot }).Length);
            Assert.AreEqual(1, Saved("WithoutHelpers").GetComponentsInChildren<Renderer>(true).Length);
        }

        [Test]
        public void SameNameSiblingsSaveDistinctMaterialReferencesAndColors()
        {
            GameObject root = Root();
            Renderer first = Child(root, "Shared", Material(Color.red));
            Renderer second = Child(root, "Shared", Material(Color.blue));

            Create(root, "One");

            // Imports may recreate managed wrappers; compare the native Unity object identity.
            Assert.IsTrue(first.sharedMaterials[0] != second.sharedMaterials[0]);
            AssertColor(first.sharedMaterials[0], Color.red);
            AssertColor(second.sharedMaterials[0], Color.blue);
            Renderer[] saved = Saved("One").GetComponentsInChildren<Renderer>(true);
            Assert.AreEqual(2, saved.Length);
            Assert.IsTrue(saved[0].sharedMaterials[0] != saved[1].sharedMaterials[0]);
            AssertColor(saved[0].sharedMaterials[0], Color.red);
            AssertColor(saved[1].sharedMaterials[0], Color.blue);
        }

        [Test]
        public void ExistingCollidingMaterialAndItsOtherUserRemainUnchanged()
        {
            Material existing = Persist(Material(Color.green), "Shared_mat.mat");
            string originalGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(existing));
            GameObject otherRoot = Root();
            Renderer otherUser = Child(otherRoot, "ExternalUser", existing);
            GameObject root = Root();
            Renderer source = Child(root, "Shared", Material(Color.red));

            Create(root, "One");

            Assert.IsTrue(existing == otherUser.sharedMaterials[0]);
            Assert.IsTrue(existing != source.sharedMaterials[0]);
            AssertColor(existing, Color.green);
            AssertColor(source.sharedMaterials[0], Color.red);
            Assert.AreEqual(originalGuid, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(existing)));
        }

        [Test]
        public void SavingAnotherPrefabWithSameRendererNamePreservesFirstPrefabMaterial()
        {
            GameObject firstRoot = Root();
            Renderer first = Child(firstRoot, "Shared", Material(Color.red));
            Create(firstRoot, "One");
            Material firstAsset = first.sharedMaterials[0];
            GameObject secondRoot = Root();
            Renderer second = Child(secondRoot, "Shared", Material(Color.blue));

            Create(secondRoot, "Two");

            Assert.IsTrue(firstAsset != second.sharedMaterials[0]);
            AssertColor(firstAsset, Color.red);
            AssertColor(Saved("One").GetComponentInChildren<Renderer>().sharedMaterials[0], Color.red);
            AssertColor(Saved("Two").GetComponentInChildren<Renderer>().sharedMaterials[0], Color.blue);
        }

        [Test]
        public void CollidingFolderIsPreservedAndMaterialUsesAnotherPath()
        {
            EnsureMaterialsFolder();
            string collision = assetRoot + "/Materials/Shared_mat.mat";
            // Some Shader Graph versions treat a folder ending in .mat as a material.
            // Acknowledge only that optional package's exact fixture-creation exception.
            void ObservePackageFolderImport(string message, string stack, LogType type)
            {
                if (
                    type == LogType.Exception
                    && message == "NullReferenceException: Object reference not set to an instance of an object"
                    && (
                        stack.Contains("UnityEditor.Rendering.BuiltIn.MaterialPostprocessor.OnPostprocessAllAssets")
                        || stack.Contains("UnityEditor.Rendering.Universal.MaterialPostprocessor.OnPostprocessAllAssets")
                    )
                )
                    LogAssert.Expect(type, message);
            }
            Application.logMessageReceived += ObservePackageFolderImport;
            try
            {
                AssetDatabase.CreateFolder(assetRoot + "/Materials", "Shared_mat.mat");
            }
            finally
            {
                Application.logMessageReceived -= ObservePackageFolderImport;
            }
            string guid = AssetDatabase.AssetPathToGUID(collision);
            GameObject root = Root();
            Renderer source = Child(root, "Shared", Material(Color.red));

            Create(root, "One");

            Assert.IsTrue(AssetDatabase.IsValidFolder(collision));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(collision));
            Assert.AreNotEqual(collision, AssetDatabase.GetAssetPath(source.sharedMaterials[0]));
            AssertColor(source.sharedMaterials[0], Color.red);
        }

        [Test]
        public void PersistentSlotOverridesSurviveNeighborRuntimeMaterialPersistence()
        {
            Material existing = Persist(Material(Color.green), "Existing.mat");
            GameObject root = Root();
            Renderer source = Child(root, "Shared", Material(Color.red), existing);
            var block = new MaterialPropertyBlock();
            block.SetColor("_Color", Color.blue);
            block.SetFloat("_SyntheticFloat", 2.5f);
            source.SetPropertyBlock(block, 1);

            Create(root, "One");

            Assert.IsTrue(existing == source.sharedMaterials[1]);
            Assert.AreEqual(Color.blue, Read(source, 1).GetColor("_Color"));
            Assert.AreEqual(2.5f, Read(source, 1).GetFloat("_SyntheticFloat"));
            Assert.IsTrue(existing == Saved("One").GetComponentInChildren<Renderer>().sharedMaterials[1]);
        }

        [TestCase(0f)]
        [TestCase(2.5f)]
        public void FloatOnlyOverrideDoesNotCreateAMaterialOrClearTheBlock(float value)
        {
            GameObject root = Root();
            Renderer source = Child(root, "Shared", (Material)null);
            var block = new MaterialPropertyBlock();
            block.SetFloat("_SyntheticFloat", value);
            source.SetPropertyBlock(block, 0);

            JObject response = Create(root, "One");

            Assert.AreEqual(0, (int)response["data"]["materialsPersisted"]);
            Assert.IsNull(source.sharedMaterials[0]);
            Assert.IsFalse(Read(source, 0).isEmpty);
            Assert.AreEqual(value, Read(source, 0).GetFloat("_SyntheticFloat"));
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot + "/Materials"));
            Assert.IsNull(Saved("One").GetComponentInChildren<Renderer>().sharedMaterials[0]);
        }

        [Test]
        public void TextureOnlyOverrideDoesNotCreateAMaterialOrClearTheBlock()
        {
            GameObject root = Root();
            Renderer source = Child(root, "Shared", (Material)null);
            var texture = new Texture2D(1, 1);
            runtimeObjects.Add(texture);
            var block = new MaterialPropertyBlock();
            block.SetTexture("_SyntheticTexture", texture);
            source.SetPropertyBlock(block, 0);

            JObject response = Create(root, "One");

            Assert.AreEqual(0, (int)response["data"]["materialsPersisted"]);
            Assert.IsNull(source.sharedMaterials[0]);
            Assert.IsTrue(texture == Read(source, 0).GetTexture("_SyntheticTexture"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void IndexedColorIsBakedWhileMixedSourceOverridesRemain(bool runtimeMaterial)
        {
            GameObject root = Root();
            Renderer source = Child(root, "Shared", runtimeMaterial ? Material(Color.red) : null);
            string colorProperty = ColorProperty(source.sharedMaterials[0]);
            var block = new MaterialPropertyBlock();
            block.SetColor(colorProperty, Color.blue);
            block.SetFloat("_SyntheticFloat", 2.5f);
            source.SetPropertyBlock(block, 0);

            Create(root, "One");

            AssertColor(source.sharedMaterials[0], Color.blue, colorProperty);
            AssertColor(Saved("One").GetComponentInChildren<Renderer>().sharedMaterials[0], Color.blue, colorProperty);
            Assert.AreEqual(Color.blue, Read(source, 0).GetColor(colorProperty));
            Assert.AreEqual(2.5f, Read(source, 0).GetFloat("_SyntheticFloat"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RendererLevelColorIsBakedWhenIndexedBlockIsAbsent(bool runtimeMaterial)
        {
            GameObject root = Root();
            Renderer source = Child(root, "Shared", runtimeMaterial ? Material(Color.red) : null);
            string colorProperty = ColorProperty(source.sharedMaterials[0]);
            var block = new MaterialPropertyBlock();
            block.SetColor(colorProperty, Color.blue);
            source.SetPropertyBlock(block);

            Create(root, "One");

            AssertColor(source.sharedMaterials[0], Color.blue, colorProperty);
            AssertColor(Saved("One").GetComponentInChildren<Renderer>().sharedMaterials[0], Color.blue, colorProperty);
            var actual = new MaterialPropertyBlock();
            source.GetPropertyBlock(actual);
            Assert.AreEqual(Color.blue, actual.GetColor(colorProperty));
        }

        [Test]
        public void IndexedColorOverridesRendererLevelColorWithoutClearingEither()
        {
            GameObject root = Root();
            Renderer source = Child(root, "Shared", Material(Color.red));
            var global = new MaterialPropertyBlock();
            global.SetColor("_Color", Color.green);
            source.SetPropertyBlock(global);
            var indexed = new MaterialPropertyBlock();
            indexed.SetColor("_Color", Color.blue);
            source.SetPropertyBlock(indexed, 0);

            Create(root, "One");

            AssertColor(Saved("One").GetComponentInChildren<Renderer>().sharedMaterials[0], Color.blue);
            Assert.AreEqual(Color.blue, Read(source, 0).GetColor("_Color"));
            source.GetPropertyBlock(global);
            Assert.AreEqual(Color.green, global.GetColor("_Color"));
        }

        [Test]
        public void IndexedNonColorBlockSuppressesRendererLevelColor()
        {
            GameObject root = Root();
            Renderer source = Child(root, "Shared", (Material)null);
            string colorProperty = ColorProperty(null);
            var global = new MaterialPropertyBlock();
            global.SetColor(colorProperty, Color.green);
            source.SetPropertyBlock(global);
            var indexed = new MaterialPropertyBlock();
            indexed.SetFloat("_SyntheticFloat", 0f);
            source.SetPropertyBlock(indexed, 0);

            JObject response = Create(root, "One");

            Assert.AreEqual(0, (int)response["data"]["materialsPersisted"]);
            Assert.IsNull(source.sharedMaterials[0]);
            Assert.IsFalse(Read(source, 0).isEmpty);
            source.GetPropertyBlock(global);
            Assert.AreEqual(Color.green, global.GetColor(colorProperty));
        }

        [Test]
        public void PersistentMaterialAndEmptySlotsRemainUnchanged()
        {
            Material existing = Persist(Material(Color.green), "Existing.mat");
            GameObject root = Root();
            Renderer source = Child(root, "Shared", existing, null);
            var block = new MaterialPropertyBlock();
            block.SetColor("_Color", Color.blue);
            source.SetPropertyBlock(block, 0);
            string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(existing));

            JObject response = Create(root, "One");

            Assert.AreEqual(0, (int)response["data"]["materialsPersisted"]);
            Assert.IsTrue(existing == source.sharedMaterials[0]);
            Assert.IsNull(source.sharedMaterials[1]);
            Assert.AreEqual(Color.blue, Read(source, 0).GetColor("_Color"));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(existing)));
        }

        [Test]
        public void SharedRuntimeMaterialSupportsIndependentSlotColors()
        {
            GameObject root = Root();
            Material original = Material(Color.red);
            Renderer source = Child(root, "Shared", original, original);
            var first = new MaterialPropertyBlock();
            first.SetColor("_Color", Color.blue);
            source.SetPropertyBlock(first, 0);
            var second = new MaterialPropertyBlock();
            second.SetColor("_Color", Color.green);
            source.SetPropertyBlock(second, 1);

            Create(root, "One");

            Assert.IsTrue(source.sharedMaterials[0] != source.sharedMaterials[1]);
            AssertColor(source.sharedMaterials[0], Color.blue);
            AssertColor(source.sharedMaterials[1], Color.green);
            AssertColor(original, Color.red);
        }

        [Test]
        public void AbortedPreparationRestoresSlotsAndRollsBackOnlyEmptyOwnedFolders()
        {
            GameObject root = Root();
            Material original = Material(Color.red);
            Renderer source = Child(root, "Shared", original);
            var block = new MaterialPropertyBlock();
            block.SetColor("_Color", Color.blue);
            block.SetFloat("_SyntheticFloat", 2.5f);
            source.SetPropertyBlock(block, 0);
            string path = assetRoot + "/Prepared/Materials/Owned.mat";
            Material owned;
            using (var folders = new AssetFolderScope())
            {
                folders.EnsureParentDirectory(path);
                using var transaction = new ManagePrefabs.RuntimeMaterialTransaction();
                owned = transaction.CreateMaterial(original.shader, path);
                transaction.Assign(source, 0, original, owned);
            }
            Assert.IsTrue(source.sharedMaterials[0] == original);
            Assert.IsTrue(owned == null);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(path));
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot + "/Prepared"));
            Assert.AreEqual(Color.blue, Read(source, 0).GetColor("_Color"));
            Assert.AreEqual(2.5f, Read(source, 0).GetFloat("_SyntheticFloat"));
        }

        [Test]
        public void CommittedPreparationKeepsOwnedAssetAndAssignment()
        {
            GameObject root = Root();
            Material original = Material(Color.red);
            Renderer source = Child(root, "Shared", original);
            EnsureMaterialsFolder();
            string path = assetRoot + "/Materials/Owned.mat";
            Material owned;
            using (var transaction = new ManagePrefabs.RuntimeMaterialTransaction())
            {
                owned = transaction.CreateMaterial(original.shader, path);
                transaction.Assign(source, 0, original, owned);
                transaction.Commit();
            }
            Assert.IsTrue(source.sharedMaterials[0] == owned);
            Assert.IsTrue(EditorUtility.IsPersistent(owned));
            Assert.IsTrue(AssetDatabase.LoadAssetAtPath<Material>(path) == owned);
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class MaterialPublicationHook : UnityEditor.AssetModificationProcessor
        {
            public static Action<string> trigger;

            public static void OnWillCreateAsset(string p) => trigger?.Invoke(p);

            public static Action<string> deleting;

            public static AssetDeleteResult OnWillDeleteAsset(string path, RemoveAssetOptions options)
            {
                deleting?.Invoke(path);
                return AssetDeleteResult.DidNotDelete;
            }
        }

        [Test]
        public void RollbackRechecksAdoptionAfterPreservationWarning()
        {
            var other = Child(Root(), "Peer", Material(Color.blue));
            var owner = Child(Root(), "Owner", Material(Color.green));
            var a = assetRoot + "/First.mat";
            var b = assetRoot + "/Second.mat";
            Material second = null;
            bool adopted = false;
            void Adopt(string message, string stack, LogType type)
            {
                if (adopted || !message.Contains("Preserved shared runtime material") || !message.Contains(a))
                    return;
                adopted = true;
                other.sharedMaterial = second;
            }
            Application.logMessageReceived += Adopt;
            try
            {
                using var tx = new ManagePrefabs.RuntimeMaterialTransaction();
                owner.sharedMaterial = tx.CreateMaterial(other.sharedMaterial.shader, a);
                second = tx.CreateMaterial(other.sharedMaterial.shader, b);
            }
            finally
            {
                Application.logMessageReceived -= Adopt;
            }
            Assert.IsTrue(adopted);
            Assert.IsTrue(second != null && other.sharedMaterial == second && AssetDatabase.LoadAssetAtPath<Material>(b) == second);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RollbackRetainsMaterialReferencedByPreservedSibling(bool reverse)
        {
            var shader = Material(Color.blue).shader;
            var a = assetRoot + "/First.mat";
            var b = assetRoot + "/Second.mat";
            using (var tx = new ManagePrefabs.RuntimeMaterialTransaction())
            {
                var first = tx.CreateMaterial(shader, reverse ? b : a);
                var second = tx.CreateMaterial(shader, reverse ? a : b);
                var holder = ScriptableObject.CreateInstance<VerificationAsset>();
                holder.reference = reverse ? second : first;
                AssetDatabase.AddObjectToAsset(holder, b);
                EditorUtility.SetDirty(holder);
                AssetDatabase.SaveAssetIfDirty(holder);
                UnityEngine.Resources.UnloadAsset(holder);
            }
            AssetDatabase.ImportAsset(b, ImportAssetOptions.ForceSynchronousImport);
            var saved = System.Linq.Enumerable.Single(System.Linq.Enumerable.OfType<VerificationAsset>(AssetDatabase.LoadAllAssetsAtPath(b)));
            Assert.IsTrue(saved.reference != null && saved.reference == AssetDatabase.LoadAssetAtPath<Material>(a));
        }

#if UNITY_2022_3_OR_NEWER
        [TestCase(false)]
        [TestCase(true)]
        public void RollbackRetainsMaterialParentOfAdoptedVariant(bool reverse)
        {
            var other = Child(Root(), "Peer", Material(Color.blue));
            var shader = other.sharedMaterial.shader;
            var a = assetRoot + "/First.mat";
            var b = assetRoot + "/Second.mat";
            using (var tx = new ManagePrefabs.RuntimeMaterialTransaction())
            {
                var first = tx.CreateMaterial(shader, reverse ? b : a);
                var second = tx.CreateMaterial(shader, reverse ? a : b);
                var variant = reverse ? first : second;
                variant.parent = reverse ? second : first;
                EditorUtility.SetDirty(variant);
                AssetDatabase.SaveAssetIfDirty(variant);
                other.sharedMaterial = variant;
                Assert.IsTrue(variant.parent != null);
            }
            AssetDatabase.ImportAsset(b, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            var saved = AssetDatabase.LoadAssetAtPath<Material>(b);
            Assert.IsTrue(saved != null && saved.parent != null && saved.parent == AssetDatabase.LoadAssetAtPath<Material>(a));
        }
#endif

        [TestCase("event")]
        [TestCase("curve")]
        public void RollbackRetainsMaterialReferencedByUnloadedAnimationClip(string source)
        {
            string materialPath = assetRoot + "/Referenced.mat";
            string clipPath = assetRoot + "/Saved.anim";
            using (var tx = new ManagePrefabs.RuntimeMaterialTransaction())
            {
                var material = tx.CreateMaterial(Material(Color.blue).shader, materialPath);
                var clip = new AnimationClip();
                AssetDatabase.CreateAsset(clip, clipPath);
                MaterialClipReference.Assign(clip, source, material);
                AssetDatabase.SaveAssetIfDirty(clip);
                UnityEngine.Resources.UnloadAsset(clip);
            }
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            var saved = MaterialClipReference.Read(AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath), source);
            Assert.IsTrue(saved != null && saved == AssetDatabase.LoadAssetAtPath<Material>(materialPath));
        }

        [TestCase("Persisted runtime material for")]
        [TestCase("runtime material(s) before prefab save.")]
        public void SlotLogCannotRedirectMaterialSaveToAReplacement(string trigger)
        {
            var root = Root();
            var original = Material(Color.red);
            var source = Child(root, "Shared", original);
            string path = null;
            Material replacement = null;
            void Replace(string message, string stack, LogType type)
            {
                if (path != null || !message.Contains(trigger))
                    return;
                path = AssetDatabase.GetAssetPath(source.sharedMaterial);
                replacement = new Material(source.sharedMaterial.shader);
                AssetDatabase.DeleteAsset(path);
                AssetDatabase.CreateAsset(replacement, path);
                replacement.color = Color.yellow;
                EditorUtility.SetDirty(replacement);
            }
            Application.logMessageReceived += Replace;
            try
            {
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("Error creating prefab"));
                var response = JObject.FromObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = root.name,
                            ["prefabPath"] = assetRoot + "/Owner.prefab",
                        }
                    )
                );
                Assert.IsNotNull(path);
                Assert.IsFalse((bool)response["success"], response.ToString());
                Assert.IsTrue(replacement != null && AssetDatabase.LoadAssetAtPath<Material>(path) == replacement);
                Assert.IsTrue(EditorUtility.IsDirty(replacement));
                Assert.AreEqual(original, source.sharedMaterial);
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(assetRoot + "/Owner.prefab"));
            }
            finally
            {
                Application.logMessageReceived -= Replace;
            }
        }

        [Test]
        public void RollbackRechecksAdoptionAfterEarlierDeletion()
        {
            var other = Child(Root(), "Peer", Material(Color.blue));
            string a = assetRoot + "/First.mat",
                b = assetRoot + "/Second.mat";
            Material second = null;
            string guid = null;
            try
            {
                using (var tx = new ManagePrefabs.RuntimeMaterialTransaction())
                {
                    var first = tx.CreateMaterial(other.sharedMaterial.shader, a);
                    second = tx.CreateMaterial(first.shader, b);
                    guid = AssetDatabase.AssetPathToGUID(b);
                    MaterialPublicationHook.deleting = p =>
                    {
                        if (p == a)
                            other.sharedMaterial = second;
                    };
                }
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(a));
                Assert.IsNotEmpty(guid);
                AssetDatabase.ImportAsset(b, ImportAssetOptions.ForceSynchronousImport);
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(b));
                var saved = AssetDatabase.LoadAssetAtPath<Material>(b);
                Assert.IsTrue(saved != null && other.sharedMaterial == saved);
            }
            finally
            {
                MaterialPublicationHook.deleting = null;
            }
        }

        [TestCase("unshared")]
        [TestCase("renderer")]
        [TestCase("asset")]
        [TestCase("unloaded")]
        [TestCase("texture")]
        [TestCase("init")]
        [TestCase("terrain")]
        [TestCase("event")]
        [TestCase("curve")]
        [TestCase("exposed")]
        [TestCase("director")]
        [TestCase("subasset")]
        public void RollbackChecksWhetherAnotherOwnerAdoptedPublishedMaterial(string adopter)
        {
            bool adopt = adopter != "unshared";
            var external = ScriptableObject.CreateInstance<VerificationAsset>();
            AssetDatabase.CreateAsset(external, assetRoot + "/Peer.asset");
            GameObject root = Root();
            var first = Material(Color.red);
            var original = Material(Color.green);
            Renderer source = Child(root, "Shared", first, original);
            var other = Child(Root(), "Peer", Material(Color.blue));
            var later = Material(Color.white);
            CustomRenderTexture texture = null;
            AnimationClip clip = null;
            var key = new PropertyName("held-material");
            string path = null;
            MaterialPublicationHook.trigger = n =>
            {
                if (path != null || !n.EndsWith(".mat"))
                    return;
                var slots = source.sharedMaterials;
                if (slots[0] == first || !EditorUtility.IsPersistent(slots[0]))
                    return;
                path = AssetDatabase.GetAssetPath(slots[0]);
                if (adopter == "asset" || adopter == "unloaded")
                {
                    external.reference = slots[0];
                    EditorUtility.SetDirty(external);
                    AssetDatabase.SaveAssetIfDirty(external);
                    if (adopter == "unloaded")
                        UnityEngine.Resources.UnloadAsset(external);
                }
                else if (adopter == "subasset")
                {
                    AssetDatabase.AddObjectToAsset(ScriptableObject.CreateInstance<VerificationAsset>(), slots[0]);
                    AssetDatabase.SaveAssetIfDirty(slots[0]);
                }
                else if (adopter is "texture" or "init")
                {
                    texture = new CustomRenderTexture(16, 16);
                    if (adopter == "texture")
                        texture.material = slots[0];
                    else
                        texture.initializationMaterial = slots[0];
                }
                else if (adopter == "terrain")
                    other.gameObject.AddComponent<Terrain>().materialTemplate = slots[0];
                else if (adopter is "event" or "curve")
                {
                    clip = new AnimationClip();
                    MaterialClipReference.Assign(clip, adopter, slots[0]);
                }
                else if (adopter == "exposed")
                    other.gameObject.AddComponent<PrefabAssignmentFixture>().exposed.defaultValue = slots[0];
                else if (adopter == "director")
                    other.gameObject.AddComponent<UnityEngine.Playables.PlayableDirector>().SetReferenceValue(key, slots[0]);
                else if (adopter == "renderer")
                    other.sharedMaterial = slots[0];
                slots[1] = later;
                source.sharedMaterials = slots;
            };
            try
            {
                LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("Error creating prefab"));
                var response = JObject.FromObject(
                    ManagePrefabs.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create_from_gameobject",
                            ["target"] = root.name,
                            ["prefabPath"] = assetRoot + "/One.prefab",
                        }
                    )
                );
                Assert.IsNotNull(path, response.ToString());
                Assert.IsFalse((bool)response["success"]);
                var kept = AssetDatabase.LoadAssetAtPath<Material>(path);
                Assert.AreEqual(adopt, kept != null);
                Assert.AreSame(first, source.sharedMaterials[0]);
                Assert.AreSame(later, source.sharedMaterials[1]);
                if (adopt)
                {
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                    Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
                    if (adopter == "renderer")
                    {
                        Assert.IsNotNull(other.sharedMaterial);
                        Assert.AreEqual(AssetDatabase.LoadAssetAtPath<Material>(path), other.sharedMaterial);
                    }
                    if (adopter == "unloaded")
                        Assert.AreEqual(kept, AssetDatabase.LoadAssetAtPath<VerificationAsset>(assetRoot + "/Peer.asset").reference);
                    if (texture != null)
                        Assert.AreSame(kept, adopter == "texture" ? texture.material : texture.initializationMaterial);
                    if (adopter == "terrain")
                        Assert.AreEqual(kept, other.GetComponent<Terrain>().materialTemplate);
                    if (clip != null)
                        Assert.AreEqual(kept, MaterialClipReference.Read(clip, adopter));
                    if (adopter == "exposed")
                        Assert.AreEqual(kept, other.GetComponent<PrefabAssignmentFixture>().exposed.defaultValue);
                    if (adopter == "director")
                    {
                        Assert.AreEqual(kept, other.GetComponent<UnityEngine.Playables.PlayableDirector>().GetReferenceValue(key, out bool valid));
                        Assert.IsTrue(valid);
                    }
                    if (adopter == "asset")
                        Assert.AreEqual(kept, external.reference);
                    if (adopter == "subasset")
                        Assert.AreEqual(2, AssetDatabase.LoadAllAssetsAtPath(path).Length);
                }
            }
            finally
            {
                if (clip != null)
                    Object.DestroyImmediate(clip);
                if (texture != null)
                    UnityEngine.Object.DestroyImmediate(texture);
                MaterialPublicationHook.trigger = null;
            }
        }

        [Test]
        public void RollbackPreservesExternalSlotChangesAndPersistentNeighbors()
        {
            GameObject root = Root();
            Material original = Material(Color.red);
            Material persistent = Persist(Material(Color.green), "Existing.mat");
            Renderer source = Child(root, "Shared", original, persistent);
            Material external = Material(Color.blue);
            string path = assetRoot + "/Materials/Owned.mat";
            using (var transaction = new ManagePrefabs.RuntimeMaterialTransaction())
            {
                Material owned = transaction.CreateMaterial(original.shader, path);
                transaction.Assign(source, 0, original, owned);
                source.sharedMaterials = new[] { external, persistent };
            }
            Assert.IsTrue(source.sharedMaterials[0] == external);
            Assert.IsTrue(source.sharedMaterials[1] == persistent);
            Assert.IsTrue(EditorUtility.IsPersistent(persistent));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(path));
        }

        [Test]
        public void PreparationDoesNotOverwriteSlotChangedDuringAssetCreation()
        {
            GameObject root = Root();
            Material original = Material(Color.red);
            Renderer source = Child(root, "Shared", original);
            Material external = Material(Color.blue);
            EnsureMaterialsFolder();
            string path = assetRoot + "/Materials/Owned.mat";
            using (var transaction = new ManagePrefabs.RuntimeMaterialTransaction())
            {
                Material owned = transaction.CreateMaterial(original.shader, path);
                source.sharedMaterials = new[] { external };
                Assert.Throws<InvalidOperationException>(() => transaction.Assign(source, 0, original, owned));
            }
            Assert.IsTrue(source.sharedMaterials[0] == external);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(path));
        }

        [Test]
        public void RollbackPreservesReplacementAtPreviouslyOwnedAssetPath()
        {
            Material original = Material(Color.red);
            EnsureMaterialsFolder();
            string path = assetRoot + "/Materials/Owned.mat";
            Material replacement = Material(Color.blue);
            using (var transaction = new ManagePrefabs.RuntimeMaterialTransaction())
            {
                transaction.CreateMaterial(original.shader, path);
                Assert.IsTrue(AssetDatabase.DeleteAsset(path));
                AssetDatabase.CreateAsset(replacement, path);
            }
            Assert.IsTrue(AssetDatabase.LoadAssetAtPath<Material>(path) == replacement);
            AssertColor(replacement, Color.blue);
        }

        [Test]
        public void PreparationRejectsCallerOwnedDestination()
        {
            Material existing = Persist(Material(Color.green), "Existing.mat");
            string path = AssetDatabase.GetAssetPath(existing);
            string guid = AssetDatabase.AssetPathToGUID(path);
            using (var transaction = new ManagePrefabs.RuntimeMaterialTransaction())
                Assert.Throws<InvalidOperationException>(() => transaction.CreateMaterial(existing.shader, path));
            Assert.IsTrue(AssetDatabase.LoadAssetAtPath<Material>(path) == existing);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            AssertColor(existing, Color.green);
        }

        [Test]
        public void ObservedSavedDependencyRetainsMaterialWhileSourceSlotIsRestored()
        {
            GameObject root = Root();
            Material original = Material(Color.red);
            Renderer source = Child(root, "Shared", original);
            EnsureMaterialsFolder();
            string materialPath = assetRoot + "/Materials/Owned.mat";
            string prefabPath = assetRoot + "/Partial.prefab";
            Material owned;
            using (var transaction = new ManagePrefabs.RuntimeMaterialTransaction())
            {
                owned = transaction.CreateMaterial(original.shader, materialPath);
                transaction.Assign(source, 0, original, owned);
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath, out bool saved);
                Assert.IsTrue(saved);
                transaction.RetainSavedDependencies(prefabPath);
            }
            Assert.IsTrue(source.sharedMaterials[0] == original);
            Assert.IsTrue(AssetDatabase.LoadAssetAtPath<Material>(materialPath) == owned);
            Assert.IsTrue(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).GetComponentInChildren<Renderer>().sharedMaterials[0] == owned);
        }

        [Test]
        public void InactiveLoadedSceneSkyboxRetainsItsSharedQueue()
        {
            var renderer = Child(Root(), "Owner", Material(Color.red));
            Assert.IsTrue(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(ownedScene, assetRoot + "/" + ownedScene.name + ".unity"));
            Material Edit(int queue)
            {
                var response = JObject.FromObject(
                    MCPForUnity.Editor.Tools.ManageMaterial.HandleCommand(
                        new JObject
                        {
                            ["action"] = "set_render_state",
                            ["target"] = renderer.gameObject.GetInstanceIDCompat().ToString(),
                            ["mode"] = "instance",
                            ["slot"] = 0,
                            ["renderState"] = new JObject { ["render_queue"] = queue },
                        }
                    )
                );
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                var result = renderer.sharedMaterial;
                runtimeObjects.Add(result);
                return result;
            }
            var clone = Edit(2501);
            Scene added = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                SceneManager.SetActiveScene(added);
                RenderSettings.skybox = clone;
                SceneManager.SetActiveScene(ownedScene);
                Assert.AreEqual(2502, Edit(2502).renderQueue);
                SceneManager.SetActiveScene(added);
                Assert.AreSame(clone, RenderSettings.skybox);
                Assert.AreEqual(2501, clone.renderQueue);
            }
            finally
            {
                SceneManager.SetActiveScene(ownedScene);
                EditorSceneManager.CloseScene(added, true);
            }
        }

        private GameObject Root()
        {
            var root = new GameObject("PrefabIntegrity_" + Guid.NewGuid().ToString("N"));
            SceneManager.MoveGameObjectToScene(root, ownedScene);
            runtimeObjects.Add(root);
            return root;
        }

        private Renderer Child(GameObject root, string name, params Material[] materials)
        {
            var child = new GameObject(name);
            child.transform.SetParent(root.transform);
            var renderer = child.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = materials;
            return renderer;
        }

        private Material Material(Color color)
        {
            Shader shader = TestUtilities.FindFirstShader("Standard", "Unlit/Color");
            if (shader == null)
                Assert.Ignore("Requires an installed shader with _Color for the serialization fixture.");
            var material = new Material(shader);
            Assert.IsTrue(material.HasProperty("_Color"));
            material.SetColor("_Color", color);
            runtimeObjects.Add(material);
            return material;
        }

        private void EnsureMaterialsFolder()
        {
            if (!AssetDatabase.IsValidFolder(assetRoot + "/Materials"))
                AssetDatabase.CreateFolder(assetRoot, "Materials");
        }

        private Material Persist(Material material, string fileName)
        {
            EnsureMaterialsFolder();
            AssetDatabase.CreateAsset(material, assetRoot + "/Materials/" + fileName);
            return material;
        }

        private JObject Create(GameObject root, string fileName)
        {
            var response = JObject.FromObject(
                ManagePrefabs.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create_from_gameobject",
                        ["target"] = root.name,
                        ["prefabPath"] = assetRoot + "/" + fileName + ".prefab",
                    }
                )
            );
            Assert.IsTrue((bool)response["success"], response.ToString());
            return response;
        }

        private GameObject Saved(string fileName)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetRoot + "/" + fileName + ".prefab");
            Assert.IsNotNull(prefab);
            return prefab;
        }

        private static MaterialPropertyBlock Read(Renderer renderer, int slot)
        {
            var block = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(block, slot);
            return block;
        }

        private string ColorProperty(Material material)
        {
            if (material == null)
            {
                Shader shader = RenderPipelineUtility.ResolveShader("Standard");
                if (shader == null)
                    Assert.Ignore("Requires a resolved pipeline shader for missing-material color persistence.");
                material = new Material(shader);
                runtimeObjects.Add(material);
            }
            if (material.HasProperty("_BaseColor"))
                return "_BaseColor";
            if (material.HasProperty("_Color"))
                return "_Color";
            Assert.Ignore("Resolved shader must expose _BaseColor or _Color for this color-persistence fixture.");
            return null;
        }

        private static void AssertColor(Material material, Color expected, string colorProperty = "_Color")
        {
            Assert.IsNotNull(material);
            Assert.IsTrue(material.HasProperty(colorProperty));
            Assert.AreEqual(expected, material.GetColor(colorProperty));
        }
    }
}
