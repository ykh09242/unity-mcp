using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace MCPForUnityTests.EditMode.Tools
{
    public class MaterialCommandIntegrityTests
    {
        private string _root;
        private bool _ownsRoot;
        private Scene _scene;
        private readonly PrefabTestSceneFixture _sceneFixture = new PrefabTestSceneFixture();
        private UnityEngine.Object[] _selection;
        private UnityEngine.Object _activeSelection;
        private Shader _shader;
        private Material _material;
        private GameObject _target;
        private MeshRenderer _renderer;
        private readonly List<UnityEngine.Object> _transient = new List<UnityEngine.Object>();

        [OneTimeSetUp]
        public void OneTimeSetUp() => _sceneFixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void OneTimeTearDown() => _sceneFixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            _ownsRoot = false;
            _scene = default;
            _target = null;
            _renderer = null;
            _transient.Clear();
            _selection = Selection.objects;
            _activeSelection = Selection.activeObject;
            _root = "Assets/__McpMaterialCommandIntegrity_" + Guid.NewGuid().ToString("N");
            Assert.That(AssetDatabase.IsValidFolder(_root), Is.False);
            string guid = AssetDatabase.CreateFolder("Assets", Path.GetFileName(_root));
            _ownsRoot = !string.IsNullOrEmpty(guid) && AssetDatabase.GUIDToAssetPath(guid) == _root;
            Assert.That(_ownsRoot, Is.True);
            string shaderName = "Hidden/McpMaterialCommandIntegrity_" + Guid.NewGuid().ToString("N");
            string shaderPath = _root + "/Fixture.shader";
            string absoluteShaderPath = Path.Combine(Path.GetDirectoryName(Application.dataPath), shaderPath.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllText(
                absoluteShaderPath,
                "Shader \""
                    + shaderName
                    + "\" { Properties { "
                    + "_Color (\"Color\", Color) = (0.5,0.5,0.5,1) "
                    + "_Vector (\"Vector\", Vector) = (0,0,0,0) "
                    + "_Float (\"Float\", Float) = 0 "
                    + "_Integer (\"Integer\", Integer) = 17 "
                    + "_MainTex (\"Texture\", 2D) = \"white\" {} } SubShader { Pass {} } }"
            );
            AssetDatabase.ImportAsset(shaderPath, ImportAssetOptions.ForceSynchronousImport);
            _shader = AssetDatabase.LoadAssetAtPath<Shader>(shaderPath);
            Assert.That(_shader, Is.Not.Null);
            _material = new Material(_shader);
            _transient.Add(_material);
            AssetDatabase.CreateAsset(_material, _root + "/Fixture.mat");
            Assert.That(AssetDatabase.Contains(_material), Is.True);
            _scene = _sceneFixture.Create("McpMaterialCommandIntegrity_", Guid.NewGuid().ToString("N"));
            Assert.That(EditorSceneManager.SaveScene(_scene, _root + "/McpMaterialCommandIntegrity_Fixture.unity"), Is.True);
            _target = new GameObject("Fixture");
            _renderer = _target.AddComponent<MeshRenderer>();
            _renderer.sharedMaterials = new[] { _material, _material };
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (_renderer != null)
                    foreach (var material in _renderer.sharedMaterials)
                        if (material != null && !EditorUtility.IsPersistent(material) && !_transient.Contains(material))
                            _transient.Add(material);
                if (_target != null)
                    UnityEngine.Object.DestroyImmediate(_target);
                foreach (var item in _transient)
                    if (item != null && !EditorUtility.IsPersistent(item))
                        UnityEngine.Object.DestroyImmediate(item);
                _sceneFixture.Close();
                if (_ownsRoot)
                {
                    Assert.That(_root.StartsWith("Assets/__McpMaterialCommandIntegrity_", StringComparison.Ordinal), Is.True);
                    Assert.That(AssetDatabase.DeleteAsset(_root), Is.True);
                }
            }
            finally
            {
                Selection.objects = _selection;
                Selection.activeObject = _activeSelection;
                _ownsRoot = false;
                _transient.Clear();
            }
        }

        private JObject Call(JObject request) => JObject.FromObject(ManageMaterial.HandleCommand(request));

        private void Succeeds(JObject request) => Assert.That(Call(request).Value<bool>("success"), Is.True);

        private void Fails(JObject request) => Assert.That(Call(request).Value<bool>("success"), Is.False);

        [Test]
        public void DirtyInvalidShaderRemainsAssignedWhenSharedColorIsRejected()
        {
            string path = AssetDatabase.GetAssetPath(_material);
            AssetDatabase.SaveAssetIfDirty(_material);
            string physical = AssetPathUtility.GetFullAssetPath(path);
            byte[] originalBytes = File.ReadAllBytes(physical);
            var errorShader = Shader.Find("Hidden/InternalErrorShader");
            Assert.IsNotNull(errorShader);
            _material.shader = errorShader;
            EditorUtility.SetDirty(_material);
            int rendererDirty = EditorUtility.GetDirtyCount(_renderer);
            var originalSlots = _renderer.sharedMaterials;
            var result = Call(ColorRequest("shared", 0));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("pending unsaved edits", result.Value<string>("error"));
            CollectionAssert.AreEqual(originalSlots, _renderer.sharedMaterials);
            Assert.AreEqual(rendererDirty, EditorUtility.GetDirtyCount(_renderer));
            Assert.AreSame(errorShader, _material.shader);
            Assert.IsTrue(EditorUtility.IsDirty(_material));
            CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(physical));
        }

        [TestCase("set_material_color")]
        [TestCase("set_material_shader_property")]
        [TestCase("texture_instruction")]
        [TestCase("set_renderer_color")]
        public void PendingChangesInTargetMaterialRemainUnsavedAndUnmodified(string action)
        {
            string path = AssetDatabase.GetAssetPath(_material);
            AssetDatabase.SaveAssetIfDirty(_material);
            string physical = AssetPathUtility.GetFullAssetPath(path);
            byte[] originalBytes = File.ReadAllBytes(physical);
            var texture = new Texture2D(1, 1);
            _transient.Add(texture);
            string texturePath = _root + "/Replacement.asset";
            AssetDatabase.CreateAsset(texture, texturePath);
            _material.SetFloat("_Float", 13);
            EditorUtility.SetDirty(_material);
            string pending = EditorJsonUtility.ToJson(_material);

            var request =
                action == "set_renderer_color"
                    ? ColorRequest("shared", 0)
                    : new JObject
                    {
                        ["action"] = action == "texture_instruction" ? "set_material_shader_property" : action,
                        ["materialPath"] = path,
                        ["property"] = action == "texture_instruction" ? "_MainTex" : "_Color",
                        ["color"] = new JArray(1, 0, 0, 1),
                        ["value"] = action == "texture_instruction" ? (JToken)new JObject { ["find"] = texturePath } : new JArray(1, 0, 0, 1),
                    };
            var result = Call(request);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("pending unsaved edits", result.Value<string>("error"));
            Assert.AreEqual(pending, EditorJsonUtility.ToJson(_material));
            Assert.IsTrue(EditorUtility.IsDirty(_material));
            CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(physical));
        }

        [TestCase("set_material_color")]
        [TestCase("set_material_shader_property")]
        [TestCase("texture_instruction")]
        [TestCase("set_renderer_color")]
        public void PersistentMaterialEditSavesOnlyTargetAndSurvivesReimport(string action)
        {
            string path = AssetDatabase.GetAssetPath(_material);
            AssetDatabase.SaveAssetIfDirty(_material);
            byte[] targetBefore = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path));
            Material unrelated = Persist(_root + "/Unrelated.mat");
            AssetDatabase.SaveAssetIfDirty(unrelated);
            string unrelatedFile = AssetPathUtility.GetFullAssetPath(AssetDatabase.GetAssetPath(unrelated));
            byte[] unrelatedBefore = File.ReadAllBytes(unrelatedFile);
            unrelated.SetColor("_Color", Color.magenta);
            EditorUtility.SetDirty(unrelated);

            JObject request;
            Texture2D texture = null;
            if (action == "set_renderer_color")
                request = ColorRequest("shared", 1);
            else if (action == "texture_instruction")
            {
                texture = new Texture2D(1, 1);
                AssetDatabase.CreateAsset(texture, _root + "/Replacement.asset");
                request = new JObject
                {
                    ["action"] = "set_material_shader_property",
                    ["materialPath"] = path,
                    ["property"] = "_MainTex",
                    ["value"] = new JObject { ["find"] = AssetDatabase.GetAssetPath(texture) },
                };
            }
            else
                request = new JObject
                {
                    ["action"] = action,
                    ["materialPath"] = path,
                    ["property"] = "_Color",
                    ["color"] = new JArray(0, 0, 0, 0),
                    ["value"] = new JArray(0, 0, 0, 0),
                };

            JObject result = Call(request);

            Assert.That(result.Value<bool>("success"), Is.True, result.ToString());
            Assert.That(File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)), Is.Not.EqualTo(targetBefore), "The selected asset must be serialized.");
            CollectionAssert.AreEqual(unrelatedBefore, File.ReadAllBytes(unrelatedFile));
            Assert.That(EditorUtility.IsDirty(unrelated), Is.True, "Unrelated unsaved edits must remain dirty.");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            _material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (texture != null)
                Assert.That(_material.GetTexture("_MainTex"), Is.EqualTo(texture));
            else
                Assert.That(_material.GetColor("_Color"), Is.EqualTo(Color.clear));
            CollectionAssert.AreEqual(unrelatedBefore, File.ReadAllBytes(unrelatedFile));
            Assert.That(unrelated.GetColor("_Color"), Is.EqualTo(Color.magenta));
            Assert.That(EditorUtility.IsDirty(unrelated), Is.True);
        }

        [TestCase("shared")]
        [TestCase("create_unique")]
        public void PrefabMaterialAssignmentSupportsUndoAndSurvivesSceneReload(string mode)
        {
            string prefabPath = _root + "/Fixture.prefab";
            _target.transform.localPosition = new Vector3(2, 3, 4);
            GameObject prefab = PrefabUtility.SaveAsPrefabAsset(_target, prefabPath);
            Assert.That(prefab, Is.Not.Null);
            byte[] prefabBefore = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(prefabPath));
            UnityEngine.Object.DestroyImmediate(_target);
            _target = (GameObject)PrefabUtility.InstantiatePrefab(prefab, _scene);
            _renderer = _target.GetComponent<MeshRenderer>();
            Material replacement = Persist(_root + "/Replacement.mat");
            Undo.IncrementCurrentGroup();

            JObject request =
                mode == "create_unique"
                    ? ColorRequest(mode, 1)
                    : new JObject
                    {
                        ["action"] = "assign_material_to_renderer",
                        ["target"] = _target.GetInstanceIDCompat().ToString(),
                        ["searchMethod"] = "by_id",
                        ["materialPath"] = AssetDatabase.GetAssetPath(replacement),
                        ["slot"] = 1,
                        ["mode"] = mode,
                    };
            JObject result = Call(request);
            Assert.That(result.Value<bool>("success"), Is.True, result.ToString());
            Material assigned = _renderer.sharedMaterials[1];
            string assignedPath = AssetDatabase.GetAssetPath(assigned);
            Assert.That(assigned, Is.Not.EqualTo(_material));
            Assert.That(
                PrefabUtility.GetPropertyModifications(_target)?.Any(modification => modification.propertyPath == "m_Materials.Array.data[1]"),
                Is.True,
                "The renderer slot assignment must be recorded as a prefab instance override."
            );
            Undo.FlushUndoRecordObjects();
            Undo.IncrementCurrentGroup();
            Undo.PerformUndo();
            Assert.That(_renderer.sharedMaterials[1], Is.EqualTo(_material));
            Undo.PerformRedo();
            Assert.That(_renderer.sharedMaterials[1], Is.EqualTo(assigned));
            Assert.That(EditorSceneManager.SaveScene(_scene), Is.True);
            _scene = _sceneFixture.ReopenSavedScene();
            _target = _scene.GetRootGameObjects().Single(go => go.name == "Fixture");
            _renderer = _target.GetComponent<MeshRenderer>();

            Assert.That(AssetDatabase.GetAssetPath(_renderer.sharedMaterials[1]), Is.EqualTo(assignedPath));
            Assert.That(_renderer.sharedMaterials[0], Is.EqualTo(_material));
            Assert.That(_target.transform.localPosition, Is.EqualTo(new Vector3(2, 3, 4)));
            Assert.That(prefab.GetComponent<MeshRenderer>().sharedMaterials, Is.EqualTo(new[] { _material, _material }));
            CollectionAssert.AreEqual(prefabBefore, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(prefabPath)));
        }

        private sealed class AssetIdentity
        {
            private readonly UnityEngine.Object _asset;
            private readonly string _path;
            private readonly string _guid;

            public AssetIdentity(UnityEngine.Object asset)
            {
                _asset = asset;
                _path = AssetDatabase.GetAssetPath(asset);
                _guid = AssetDatabase.AssetPathToGUID(_path);
            }

            public void AssertUnchanged(UnityEngine.Object actual)
            {
                Assert.That(actual == _asset, Is.True, "The native Unity object must be retained across asset reimport.");
                Assert.That(AssetDatabase.GetAssetPath(actual), Is.EqualTo(_path));
                Assert.That(AssetDatabase.AssetPathToGUID(_path), Is.EqualTo(_guid));
            }
        }

        private JObject Create(string path = null) =>
            new JObject
            {
                ["action"] = "create",
                ["materialPath"] = path ?? _root + "/Created.mat",
                ["shader"] = _shader.name,
            };

        [TestCase("create", false)]
        [TestCase("set_material_color", true)]
        [TestCase("set_renderer_color", false)]
        public void ExplicitByteColorsMatchTransportAndSurviveReimport(string action, bool batch)
        {
            var req = action == "create" ? Create() : new JObject { ["action"] = action };
            string path = action == "create" ? req.Value<string>("materialPath") : AssetDatabase.GetAssetPath(_material);
            if (action == "set_renderer_color")
            {
                req["target"] = _target.GetInstanceIDCompat().ToString();
                req["searchMethod"] = "by_id";
                req["mode"] = "shared";
            }
            if (action == "set_material_color")
                req["material_path"] = path;
            req["color_range"] = "byte";
            req["color"] =
                action == "create"
                    ? (JToken)
                        new JObject
                        {
                            ["r"] = 1,
                            ["g"] = 0,
                            ["b"] = 0,
                        }
                    : new JArray(1, 0, 0, 1);
            if (batch)
                req = BatchExecute.NormalizeParameterKeys(req, "manage_material");
            var reply = Call(req);
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            string persistedPath = _root + "/Reload.mat";
            File.Copy(path, persistedPath);
            AssetDatabase.ImportAsset(persistedPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var value = AssetDatabase.LoadAssetAtPath<Material>(persistedPath).GetColor("_Color");
            Assert.That(value.r, Is.EqualTo(1f / 255).Within(0.00001f));
            Assert.That(value.a, Is.EqualTo(action == "create" ? 1f : 1f / 255).Within(0.00001f));
        }

        [Test]
        public void InvalidByteChannelsAndConflictingAliasesPreserveOriginal()
        {
            string path = AssetDatabase.GetAssetPath(_material);
            byte[] before = File.ReadAllBytes(path);
            var req = new JObject
            {
                ["action"] = "set_material_color",
                ["materialPath"] = path,
                ["color"] = new JArray(256, 0, 0),
                ["colorRange"] = "byte",
            };
            Fails(req);
            foreach (double outOfRange in new[] { -1e-50, 255.000001 })
            {
                req["color"] = new JArray(outOfRange, 0, 0);
                Fails(BatchExecute.NormalizeParameterKeys(req, "manage_material"));
            }
            req["color"] = new JArray(1, 0, 0);
            req["color_range"] = "float";
            Fails(req);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            req.Remove("color_range");
            req["color"] = new JArray(255, 0, 0);
            Succeeds(req);
            Assert.AreEqual(1f, _material.GetColor("_Color").r);
            req.Remove("colorRange");
            req["color"] = new JArray(3, 0, 0);
            Succeeds(req);
            Assert.That(_material.GetColor("_Color").r, Is.EqualTo(3f));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PanelCreationRespectsUnimportedSidecars(bool orphan)
        {
            string path = _root + "/Panel.asset",
                file = AssetPathUtility.GetFullAssetPath(path),
                id = Guid.NewGuid().ToString("N");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                if (orphan)
                    File.WriteAllText(file + ".meta", "fileFormatVersion: 2\nguid: " + id + "\n");
                var reply = JObject.FromObject(ManageUI.HandleCommand(new JObject { ["action"] = "create_panel_settings", ["path"] = path }));
                Assert.AreEqual(!orphan, (bool)reply["success"], reply.ToString());
                Assert.AreEqual(!orphan, File.Exists(file));
                if (orphan)
                    StringAssert.Contains(id, File.ReadAllText(file + ".meta"));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public void OrphanSidecarProtectsEveryMaterialCreationPath()
        {
            Persist(_root + "/Materials/FolderControl.mat");
            var path = UniquePath();
            var file = AssetPathUtility.GetFullAssetPath(path);
            var original = _renderer.sharedMaterial;
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                File.WriteAllText(file + ".meta", "fileFormatVersion: 2\nguid: " + Guid.NewGuid().ToString("N") + "\n");
                var prior = File.ReadAllBytes(file + ".meta");
                Assert.IsFalse((bool)Call(ColorRequest("create_unique", 0))["success"]);
                var response = JObject.FromObject(
                    ManageAsset.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create",
                            ["path"] = path,
                            ["assetType"] = "material",
                        }
                    )
                );
                Assert.IsFalse((bool)response["success"]);
                using (var tx = new MCPForUnity.Editor.Tools.Prefabs.ManagePrefabs.RuntimeMaterialTransaction())
                    Assert.Throws<InvalidOperationException>(() => tx.CreateMaterial(_shader, path));
                Assert.IsFalse(File.Exists(file));
                CollectionAssert.AreEqual(prior, File.ReadAllBytes(file + ".meta"));
                Assert.AreSame(original, _renderer.sharedMaterial);
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public void CreateUniquePreservesUnimportedFile()
        {
            Persist(_root + "/Materials/FolderControl.mat");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                var full = AssetPathUtility.GetFullAssetPath(UniquePath());
                File.Copy(AssetPathUtility.GetFullAssetPath(AssetDatabase.GetAssetPath(_material)), full);
                var prior = File.ReadAllBytes(full);
                bool known = !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(UniquePath()));
                var result = Call(ColorRequest("create_unique", 0));
                Assert.IsFalse(known);
                Assert.IsFalse((bool)result["success"]);
                CollectionAssert.AreEqual(prior, File.ReadAllBytes(full));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [TestCase("by_name")]
        [TestCase("by_id")]
        [TestCase("default")]
        public void PrefabPathRejectsExplicitSceneSearch(string selector)
        {
            string path = _root + "/Same.prefab";
            var p = Persist(_root + "/Blue.mat");
            p.color = Color.blue;
            _material.color = Color.green;
            EditorUtility.SetDirty(p);
            EditorUtility.SetDirty(_material);
            AssetDatabase.SaveAssets();
            _renderer.sharedMaterials = new[] { p };
            PrefabUtility.SaveAsPrefabAsset(_target, path);
            _renderer.sharedMaterials = new[] { _material };
            _target.name = path;
            var req = ColorRequest("shared", 0);
            req["target"] = path;
            req["color"] = new JArray(1, 0, 0, 1);
            if (selector == "default")
                req.Remove("searchMethod");
            else
                req["searchMethod"] = selector;
            if (selector != "default")
            {
                foreach (var action in new[] { "get_render_state", "set_render_state", "assign_material_to_renderer" })
                {
                    var check = new JObject
                    {
                        ["target"] = path,
                        ["action"] = action,
                        ["searchMethod"] = selector,
                    };
                    if (action == "assign_material_to_renderer")
                        check["materialPath"] = _root + "/Fixture.mat";
                    Assert.IsFalse(Call(check).Value<bool>("success"), action);
                }
            }
            var result = Call(req);
            AssetDatabase.ImportAsset(_root + "/Blue.mat", ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(_root + "/Fixture.mat", ImportAssetOptions.ForceUpdate);
            var c = AssetDatabase.LoadAssetAtPath<Material>(_root + "/Blue.mat").color;
            var s = AssetDatabase.LoadAssetAtPath<Material>(_root + "/Fixture.mat").color;
            Assert.AreEqual(selector == "default", result.Value<bool>("success"));
            Assert.AreEqual(selector == "default", c.r > 0.9);
            Assert.Greater(s.g, 0.9f);
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class MaterialCreationHooks : UnityEditor.AssetModificationProcessor
        {
            public static System.Action<string> callback;

            public static void OnWillCreateAsset(string name) => callback?.Invoke(name);
        }

        [TestCase(-2)]
        [TestCase(-1)]
        [TestCase(0)]
        [TestCase(1)]
        public void OnlyUnchangedSelectedSlotIsPublished(int slot)
        {
            var c = Persist(_root + "/Third.mat");
            var request = ColorRequest("create_unique", 0);
            var transient = slot == -2 ? new Material(c) : null;
            if (slot == -2)
                _renderer.sharedMaterials = new[] { transient };
            bool called = false;
            MaterialCreationHooks.callback = (name) =>
            {
                if (slot == -1 || called || !name.Replace('\\', '/').EndsWith("_mat.mat"))
                    return;
                called = true;
                var arr = _renderer.sharedMaterials;
                if (slot == -2)
                    arr[0] = null;
                else
                    arr[slot] = c;
                _renderer.sharedMaterials = arr;
                if (slot == -2)
                    UnityEngine.Object.DestroyImmediate(transient);
            };
            try
            {
                var response = Call(request);
                var r = _renderer.sharedMaterials;
                Assert.AreEqual(slot != 0 && slot != -2, response.Value<bool>("success"));
                if (slot == -2)
                    Assert.IsTrue(called && r[0] == null);
                else if (slot != -1)
                    Assert.IsTrue(called && c == r[slot]);
            }
            finally
            {
                MaterialCreationHooks.callback = null;
                if (transient != null)
                    UnityEngine.Object.DestroyImmediate(transient);
            }
        }

        [Test]
        public void InstanceColorRestoresEmptySlotWithOneUndo()
        {
            var r = _target.GetComponent<Renderer>();
            r.sharedMaterial = null;
            Undo.IncrementCurrentGroup();
            var result = Call(ColorRequest("instance", 0));
            Undo.FlushUndoRecordObjects();
            Assert.IsTrue((bool)result["success"]);
            var clone = r.sharedMaterial;
            Undo.IncrementCurrentGroup();
            Undo.PerformUndo();
            Assert.IsNull(r.sharedMaterial);
            Undo.PerformRedo();
            Assert.IsNotNull(r.sharedMaterial);
            Assert.AreEqual(clone, r.sharedMaterial);
        }

        [TestCase("set_renderer_color", "instance")]
        [TestCase("set_renderer_color", "property_block")]
        [TestCase("assign_material_to_renderer", "instance")]
        [TestCase("set_render_state", "instance")]
        public void PrefabAssetRejectsTransientRendererStateBeforeAnySlotEdit(string action, string mode)
        {
            var path = _root + "/Saved.prefab";
            _renderer.sharedMaterials = new[] { _material };
            var asset = PrefabUtility.SaveAsPrefabAsset(_target, path);
            var renderer = asset.GetComponent<Renderer>();
            var before = renderer.sharedMaterial;
            Assert.IsNotNull(before);
            var request = new JObject
            {
                ["action"] = action,
                ["mode"] = mode,
                ["target"] = path,
                ["slot"] = 0,
            };
            if (action == "set_renderer_color")
                request["color"] = new JArray(1, 0, 0, 1);
            if (action == "assign_material_to_renderer")
                request["materialPath"] = AssetDatabase.GetAssetPath(_material);
            if (action == "set_render_state")
                request["renderState"] = new JObject { ["render_queue"] = 2401 };
            var result = Call(request);
            Assert.IsFalse((bool)result["success"], result.ToString());
            StringAssert.Contains("prefab", result.ToString().ToLowerInvariant());
            Assert.AreSame(before, renderer.sharedMaterial);
            Assert.IsFalse(renderer.HasPropertyBlock());
        }

        [Test]
        public void DefaultRendererTintReportsLoadedOnly()
        {
            var request = ColorRequest("property_block", 1);
            request.Remove("mode");
            var reply = Call(request);
            Assert.AreEqual("loaded_only", (string)reply["data"]?["persistence"], reply.ToString());
        }

        private JObject ColorRequest(string mode, int slot) =>
            new JObject
            {
                ["action"] = "set_renderer_color",
                ["target"] = _target.GetInstanceIDCompat().ToString(),
                ["searchMethod"] = "by_id",
                ["mode"] = mode,
                ["slot"] = slot,
                ["color"] = new JArray(0, 0, 0, 0),
            };

        private string UniquePath(int slot = 0) =>
            _root + "/Materials/Fixture_" + _target.GetInstanceIDCompat() + (slot == 0 ? "" : "_slot" + slot) + "_mat.mat";

        private Material Persist(string path)
        {
            if (!AssetDatabase.IsValidFolder(_root + "/Materials"))
                Assert.That(AssetDatabase.CreateFolder(_root, "Materials"), Is.Not.Empty);
            var material = new Material(_shader);
            _transient.Add(material);
            AssetDatabase.CreateAsset(material, path);
            Assert.That(AssetDatabase.Contains(material), Is.True);
            return material;
        }

        private Texture2D PersistOccupiedTexture(string path)
        {
            var texture = new Texture2D(1, 1);
            _transient.Add(texture);
            var vendorStacks = new List<string>();
            void CaptureFixtureLog(string condition, string stack, LogType type)
            {
                bool builtIn =
                    stack.Contains("UnityEditor.Rendering.BuiltIn.MaterialPostprocessor.OnPostprocessAllAssets")
                    && stack.Contains("MaterialPostprocessor.cs:77");
                bool universal =
                    stack.Contains("UnityEditor.Rendering.Universal.MaterialPostprocessor.OnPostprocessAllAssets")
                    && stack.Contains("MaterialPostprocessor.cs:137");
                if (
                    type == LogType.Exception
                    && condition == "NullReferenceException: Object reference not set to an instance of an object"
                    && (builtIn || universal)
                )
                {
                    vendorStacks.Add(stack);
                    LogAssert.Expect(LogType.Exception, condition);
                }
            }

            // ShaderGraph and URP 17.0.4 dereference a Material for every .mat main asset.
            // Recognize only their observed setup stacks while creating this non-Material fixture.
            Application.logMessageReceived += CaptureFixtureLog;
            try
            {
                AssetDatabase.CreateAsset(texture, path);
            }
            finally
            {
                Application.logMessageReceived -= CaptureFixtureLog;
            }
            Assert.That(
                vendorStacks.Count(stack => stack.Contains("UnityEditor.Rendering.BuiltIn.MaterialPostprocessor.OnPostprocessAllAssets")),
                Is.LessThanOrEqualTo(1)
            );
            Assert.That(
                vendorStacks.Count(stack => stack.Contains("UnityEditor.Rendering.Universal.MaterialPostprocessor.OnPostprocessAllAssets")),
                Is.LessThanOrEqualTo(1)
            );
            Assert.That(AssetDatabase.Contains(texture), Is.True);
            new AssetIdentity(texture).AssertUnchanged(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path));
            LogAssert.NoUnexpectedReceived();
            return texture;
        }

        [Test]
        public void CreatePreservesUnrelatedAssetAtMaterialPath()
        {
            string path = _root + "/Occupied.mat";
            var texture = PersistOccupiedTexture(path);
            Assert.That(AssetDatabase.Contains(texture), Is.True);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var identity = new AssetIdentity(texture);
            Fails(Create(path));
            identity.AssertUnchanged(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path));
            Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
        }

        private JObject MissingTextureProperties() =>
            new JObject
            {
                ["shader"] = _shader.name,
                ["color"] = new JArray(1, 0, 0, 1),
                ["texture"] = new JObject { ["name"] = "_MainTex", ["path"] = _root + "/Missing.png" },
            };

        [TestCase(true)]
        [TestCase(false)]
        public void CreateRejectsUnsavedTexture(bool viaAsset)
        {
            string path = _root + "/Transient.mat";
            var texture = new Texture2D(1, 1);
            try
            {
                var props = new JObject
                {
                    ["shader"] = "Unlit/Texture",
                    ["_MainTex"] = new JObject { ["instanceID"] = texture.GetInstanceIDCompat() },
                };
                var request = new JObject
                {
                    ["action"] = "create",
                    ["assetType"] = "Material",
                    ["path"] = path,
                    ["materialPath"] = path,
                    ["properties"] = props,
                };
                var response = viaAsset ? JObject.FromObject(ManageAsset.HandleCommand(request)) : Call(request);
                Assert.IsFalse((bool)response["success"], response.ToString());
                Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath(path)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        [TestCase(" ")]
        [TestCase("Unlit/Color")]
        public void AmbiguousCreateShaderFailsBeforePublication(string shader)
        {
            string path = _root + "/Conflict.mat";
            var request = Create(path);
            request["shader"] = shader;
            request["properties"] = new JObject { ["shader"] = "Unlit/Texture" };
            request["color"] = new JArray(1, 0, 0, 1);
            Assert.IsFalse((bool)Call(request)["success"]);
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath(path)));
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath(path) + ".meta"));
        }

        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public void InvalidCreateNeverPublishesAMaterial(bool viaAsset, bool invalidShader)
        {
            string path = _root + "/Invalid.mat";
            var properties = new JObject { ["_Color"] = new JArray(1, 0, 0, 1) };
            if (!invalidShader)
                properties["_Misspelled"] = 12;
            string shader = invalidShader ? "Missing/NoSuchRequestedShader" : _shader.name;
            var request = Create(path);
            request["properties"] = properties;
            request["shader"] = shader;
            if (viaAsset)
            {
                properties["shader"] = shader;
                request = new JObject
                {
                    ["action"] = "create",
                    ["assetType"] = "Material",
                    ["path"] = path,
                    ["properties"] = properties,
                };
            }
            var reply = viaAsset ? JObject.FromObject(ManageAsset.HandleCommand(request)) : Call(request);
            Assert.IsFalse((bool)reply["success"], reply.ToString());
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath(path)));
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath(path) + ".meta"));
        }

        [Test]
        public void AssetModifyMissingStructuredTexturePreservesEarlierProperties()
        {
            string before = EditorJsonUtility.ToJson(_material);
            int dirty = EditorUtility.GetDirtyCount(_material);
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = _root + "/Fixture.mat",
                        ["properties"] = MissingTextureProperties(),
                    }
                )
            );
            Assert.That(response.Value<bool>("success"), Is.False, response.ToString());
            Assert.That(EditorJsonUtility.ToJson(_material), Is.EqualTo(before));
            Assert.That(EditorUtility.GetDirtyCount(_material), Is.EqualTo(dirty));
        }

        [Test]
        public void AssetCreateMissingStructuredTextureDoesNotImportExistingFolder()
        {
            string folder = _root + "/Unimported";
            string physical = AssetPathUtility.GetFullAssetPath(folder);
            Directory.CreateDirectory(physical);
            Assert.That(File.Exists(physical + ".meta"), Is.False);
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create",
                        ["assetType"] = "Material",
                        ["path"] = folder + "/Rejected.mat",
                        ["properties"] = MissingTextureProperties(),
                    }
                )
            );
            Assert.That(response.Value<bool>("success"), Is.False, response.ToString());
            Assert.That(Directory.Exists(physical), Is.True);
            Assert.That(File.Exists(physical + ".meta"), Is.False);
            Assert.That(File.Exists(physical + "/Rejected.mat"), Is.False);
            Assert.That(File.Exists(physical + "/Rejected.mat.meta"), Is.False);
        }

        [Test]
        public void AssetModifyMissingDirectTexturePreservesEarlierColorAndSavedFile()
        {
            var texture = _material.GetTexture("_MainTex");
            Color originalColor = _material.GetColor("_Color");
            string physical = AssetPathUtility.GetFullAssetPath(AssetDatabase.GetAssetPath(_material));
            byte[] original = File.ReadAllBytes(physical);
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = _root + "/Fixture.mat",
                        ["properties"] = new JObject { ["color"] = new JArray(1, 0, 0, 1), ["_MainTex"] = _root + "/Missing.png" },
                    }
                )
            );
            Assert.That(response.Value<bool>("success"), Is.False, response.ToString());
            StringAssert.Contains("_MainTex", response.ToString());
            Assert.That(_material.GetColor("_Color"), Is.EqualTo(originalColor));
            Assert.That(_material.GetTexture("_MainTex"), Is.SameAs(texture));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(physical));
        }

        [TestCase("property_block")]
        [TestCase("shared")]
        [TestCase("create_unique")]
        public void NonzeroColorDoesNotPopulateUnrelatedNullSlot(string mode)
        {
            _renderer.sharedMaterials = new Material[] { null, _material };
            var identity = new AssetIdentity(_material);
            var untouched = new MaterialPropertyBlock();
            untouched.SetFloat("_Unrelated", 7);
            _renderer.SetPropertyBlock(untouched, 0);
            Succeeds(ColorRequest(mode, 1));
            Assert.That(_renderer.sharedMaterials[0], Is.Null);
            _renderer.GetPropertyBlock(untouched, 0);
            Assert.That(untouched.GetFloat("_Unrelated"), Is.EqualTo(7));
            if (mode == "shared" || mode == "property_block")
                identity.AssertUnchanged(_renderer.sharedMaterials[1]);
        }

        [Test]
        public void InstanceColorPreservesUnrelatedNullSlotAndReusesSelectedClone()
        {
            string original = EditorJsonUtility.ToJson(_material);
            _renderer.sharedMaterials = new Material[] { null, _material };

            Succeeds(ColorRequest("instance", 1));
            LogAssert.NoUnexpectedReceived();

            var actual = _renderer.sharedMaterials;
            Assert.That(actual.Length, Is.EqualTo(2));
            Assert.That(actual[0], Is.Null);
            Assert.That(EditorUtility.IsPersistent(actual[1]), Is.False);
            Assert.That(actual[1] != _material, Is.True);
            Assert.That(actual[1].GetColor("_Color"), Is.EqualTo(new Color(0, 0, 0, 0)));
            Succeeds(ColorRequest("instance", 1));
            Assert.That(_renderer.sharedMaterials[0], Is.Null);
            Assert.That(_renderer.sharedMaterials[1], Is.EqualTo(actual[1]));
            Assert.That(EditorJsonUtility.ToJson(_material), Is.EqualTo(original));
        }

        [TestCase("shared")]
        [TestCase("instance")]
        public void MissingSelectedSlotFailsWithoutMaterialInstantiation(string mode)
        {
            _renderer.sharedMaterials = new Material[] { _material, null };
            var identity = new AssetIdentity(_material);
            int dirty = EditorUtility.GetDirtyCount(_renderer);
            Fails(ColorRequest(mode, 1));
            identity.AssertUnchanged(_renderer.sharedMaterials[0]);
            Assert.That(_renderer.sharedMaterials[1], Is.Null);
            Assert.That(EditorUtility.GetDirtyCount(_renderer), Is.EqualTo(dirty));
        }

        [Test]
        public void UniqueEmptySlotIsAssignedOnlyPersistentMaterial()
        {
            _renderer.sharedMaterials = Array.Empty<Material>();
            Succeeds(ColorRequest("create_unique", 0));
            Assert.That(_renderer.sharedMaterials.Length, Is.EqualTo(1));
            Assert.That(AssetDatabase.Contains(_renderer.sharedMaterial), Is.True);
            Assert.That(AssetDatabase.GetAssetPath(_renderer.sharedMaterial), Is.EqualTo(UniquePath()));
        }

        [Test]
        public void UniqueBlockedMaterialFolderPreservesFileAndCreatesNoAlternateFolder()
        {
            string blocking = AssetPathUtility.GetFullAssetPath(_root + "/Materials");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                File.WriteAllText(blocking, "Existing file at the requested folder.");
                string[] before = Directory.GetFileSystemEntries(Path.GetDirectoryName(blocking));

                Fails(ColorRequest("create_unique", 0));

                CollectionAssert.AreEquivalent(before, Directory.GetFileSystemEntries(Path.GetDirectoryName(blocking)));
                Assert.That(File.ReadAllText(blocking), Is.EqualTo("Existing file at the requested folder."));
                Assert.That(_renderer.sharedMaterials, Is.EqualTo(new[] { _material, _material }));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [TestCase(0, 1)]
        [TestCase(1, 0)]
        public void GeneratedColorsDoNotAliasAnotherSlot(int first, int second)
        {
            Succeeds(ColorRequest("create_unique", first));
            var original = _renderer.sharedMaterials[first];
            var identity = new AssetIdentity(original);
            string before = EditorJsonUtility.ToJson(original);
            var request = ColorRequest("create_unique", second);
            request["color"] = new JArray(1, 0, 0, 1);
            Succeeds(request);
            identity.AssertUnchanged(_renderer.sharedMaterials[first]);
            Assert.That(_renderer.sharedMaterials[second] != original, Is.True);
            Assert.That(EditorJsonUtility.ToJson(original), Is.EqualTo(before));
        }

        [Test]
        public void SharedLegacyRetryPreservesOtherSlotAndThenReusesSafeMaterial()
        {
            var legacy = Persist(UniquePath());
            var legacyIdentity = new AssetIdentity(legacy);
            _renderer.sharedMaterials = new[] { legacy, legacy };
            string before = EditorJsonUtility.ToJson(legacy);
            Succeeds(ColorRequest("create_unique", 0));
            var selected = _renderer.sharedMaterials[0];
            Assert.That(selected != legacy, Is.True);
            var selectedIdentity = new AssetIdentity(selected);
            Succeeds(ColorRequest("create_unique", 0));
            selectedIdentity.AssertUnchanged(_renderer.sharedMaterials[0]);
            legacyIdentity.AssertUnchanged(_renderer.sharedMaterials[1]);
            Assert.That(EditorJsonUtility.ToJson(legacy), Is.EqualTo(before));
        }

        [Test]
        public void MatchingLegacyRetryRetainsMaterialIdentityGuidAndBytes()
        {
            var legacy = Persist(UniquePath());
            legacy.SetColor("_Color", Color.clear);
            EditorUtility.SetDirty(legacy);
            AssetDatabase.SaveAssetIfDirty(legacy);
            var identity = new AssetIdentity(legacy);
            string physical = AssetPathUtility.GetFullAssetPath(UniquePath());
            byte[] original = File.ReadAllBytes(physical);
            Succeeds(ColorRequest("create_unique", 0));
            identity.AssertUnchanged(_renderer.sharedMaterials[0]);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(physical));
        }

        [Test]
        public void GeneratedMaterialWithoutSupportedColorRejectsRetriesBeforeAssetCreationOrAssignment()
        {
            string shaderPath = _root + "/TintOnly.shader";
            File.WriteAllText(
                AssetPathUtility.GetFullAssetPath(shaderPath),
                $"Shader \"Hidden/{Guid.NewGuid():N}\" {{ Properties {{ _Tint (\"Tint\", Color) = (1,1,1,1) }} SubShader {{ Pass {{}} }} }}"
            );
            AssetDatabase.ImportAsset(shaderPath, ImportAssetOptions.ForceSynchronousImport);
            var legacy = Persist(UniquePath());
            legacy.shader = AssetDatabase.LoadAssetAtPath<Shader>(shaderPath);
            Assert.IsTrue(legacy.HasProperty("_Tint"));
            EditorUtility.SetDirty(legacy);
            AssetDatabase.SaveAssetIfDirty(legacy);
            string physical = AssetPathUtility.GetFullAssetPath(UniquePath());
            byte[] original = File.ReadAllBytes(physical);
            string[] files = Directory.GetFiles(Path.GetDirectoryName(physical));
            var slots = _renderer.sharedMaterials;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var response = Call(ColorRequest("create_unique", 0));
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains("_BaseColor or _Color", (string)response["error"]);
                CollectionAssert.AreEqual(slots, _renderer.sharedMaterials);
                CollectionAssert.AreEquivalent(files, Directory.GetFiles(Path.GetDirectoryName(physical)));
                CollectionAssert.AreEqual(original, File.ReadAllBytes(physical));
            }
        }

        [Test]
        public void DifferentColorForksUnassignedLegacyMaterialWithoutChangingItsBytes()
        {
            var legacy = Persist(UniquePath());
            legacy.SetFloat("_Float", 13);
            EditorUtility.SetDirty(legacy);
            AssetDatabase.SaveAssetIfDirty(legacy);
            var identity = new AssetIdentity(legacy);
            string physical = AssetPathUtility.GetFullAssetPath(UniquePath());
            byte[] before = File.ReadAllBytes(physical);
            Color original = legacy.GetColor("_Color");

            Succeeds(ColorRequest("create_unique", 0));

            Material assigned = _renderer.sharedMaterials[0];
            Assert.AreNotEqual(legacy, assigned);
            Assert.AreEqual(Color.clear, assigned.GetColor("_Color"));
            Assert.AreEqual(13f, assigned.GetFloat("_Float"));
            identity.AssertUnchanged(AssetDatabase.LoadAssetAtPath<Material>(UniquePath()));
            Assert.AreEqual(original, legacy.GetColor("_Color"));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(physical));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ChangedUniqueColorPreservesDuplicateAndSavedPrefab(bool keepDuplicateLoaded)
        {
            Succeeds(ColorRequest("create_unique", 0));
            Material original = _renderer.sharedMaterial;
            var identity = new AssetIdentity(original);
            string physical = AssetPathUtility.GetFullAssetPath(AssetDatabase.GetAssetPath(original));
            byte[] originalBytes = File.ReadAllBytes(physical);
            var duplicate = UnityEngine.Object.Instantiate(_target);
            string prefabPath = _root + "/Duplicate.prefab";
            try
            {
                Assert.AreSame(original, duplicate.GetComponent<Renderer>().sharedMaterial);
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(duplicate, prefabPath));
                if (!keepDuplicateLoaded)
                    UnityEngine.Object.DestroyImmediate(duplicate);
                string prefabPhysical = AssetPathUtility.GetFullAssetPath(prefabPath);
                byte[] prefabBytes = File.ReadAllBytes(prefabPhysical);

                var request = ColorRequest("create_unique", 0);
                request["color"] = new JArray(1, 0, 0, 1);
                Succeeds(request);
                Material changed = _renderer.sharedMaterial;
                Assert.AreNotEqual(original, changed);
                string colorProperty = changed.HasProperty("_BaseColor") ? "_BaseColor" : "_Color";
                Assert.AreEqual(Color.red, changed.GetColor(colorProperty));
                var changedIdentity = new AssetIdentity(changed);
                Succeeds(request);
                changedIdentity.AssertUnchanged(_renderer.sharedMaterial);
                if (keepDuplicateLoaded)
                    identity.AssertUnchanged(duplicate.GetComponent<Renderer>().sharedMaterial);
                AssetDatabase.ImportAsset(prefabPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                identity.AssertUnchanged(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).GetComponent<Renderer>().sharedMaterial);
                Assert.AreEqual(Color.clear, original.GetColor(colorProperty));
                CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(physical));
                CollectionAssert.AreEqual(prefabBytes, File.ReadAllBytes(prefabPhysical));
            }
            finally
            {
                if (duplicate != null)
                    UnityEngine.Object.DestroyImmediate(duplicate);
            }
        }

        [Test]
        public void UniquePreservesUnrelatedOccupiedAsset()
        {
            Persist(_root + "/Materials/FolderControl.mat");
            var texture = PersistOccupiedTexture(UniquePath());
            Assert.That(AssetDatabase.Contains(texture), Is.True);
            var identity = new AssetIdentity(texture);
            var materialIdentity = new AssetIdentity(_material);
            identity.AssertUnchanged(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(UniquePath()));
            string guid = AssetDatabase.AssetPathToGUID(UniquePath());
            Fails(ColorRequest("create_unique", 0));
            identity.AssertUnchanged(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(UniquePath()));
            Assert.That(AssetDatabase.AssetPathToGUID(UniquePath()), Is.EqualTo(guid));
            materialIdentity.AssertUnchanged(_renderer.sharedMaterials[0]);
        }

        [TestCase(-1)]
        [TestCase(2)]
        public void InvalidAssignmentLeavesSlotsAndDirtyCountUnchanged(int slot)
        {
            int dirty = EditorUtility.GetDirtyCount(_renderer);
            Fails(
                new JObject
                {
                    ["action"] = "assign_material_to_renderer",
                    ["target"] = _target.GetInstanceIDCompat().ToString(),
                    ["searchMethod"] = "by_id",
                    ["materialPath"] = _root + "/Fixture.mat",
                    ["slot"] = slot,
                }
            );
            Assert.That(_renderer.sharedMaterials, Is.EqualTo(new[] { _material, _material }));
            Assert.That(EditorUtility.GetDirtyCount(_renderer), Is.EqualTo(dirty));
        }

        [TestCase("_Float", false)]
        [TestCase("_MainTex", false)]
        [TestCase("_Float", true)]
        [TestCase("_MainTex", true)]
        public void WrongDeclaredColorTypeIsRejectedBeforeMutation(string property, bool create)
        {
            string before = EditorJsonUtility.ToJson(_material);
            int dirty = EditorUtility.GetDirtyCount(_material);
            var request = create ? Create() : new JObject { ["action"] = "set_material_color", ["materialPath"] = _root + "/Fixture.mat" };
            request["property"] = property;
            request["color"] = new JArray(1, 0, 0);
            Fails(request);
            Assert.That(EditorJsonUtility.ToJson(_material), Is.EqualTo(before));
            Assert.That(EditorUtility.GetDirtyCount(_material), Is.EqualTo(dirty));
            Assert.That(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(_root + "/Created.mat"), Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DeclaredVectorRetainsAcceptedColorAlpha(bool create)
        {
            var request = create ? Create() : new JObject { ["action"] = "set_material_color", ["materialPath"] = _root + "/Fixture.mat" };
            request["property"] = "_Vector";
            request["color"] = new JArray(1, 0, -2);
            Succeeds(request);
            var material = create ? AssetDatabase.LoadAssetAtPath<Material>(_root + "/Created.mat") : _material;
            Assert.That(material.GetVector("_Vector"), Is.EqualTo(new Vector4(1, 0, -2, 1)));
        }

        [Test]
        public void MissingPropertyDoesNotDirtyMaterial()
        {
            int dirty = EditorUtility.GetDirtyCount(_material);
            Fails(
                new JObject
                {
                    ["action"] = "set_material_shader_property",
                    ["materialPath"] = _root + "/Fixture.mat",
                    ["property"] = "_Missing",
                    ["value"] = 1,
                }
            );
            Fails(
                new JObject
                {
                    ["action"] = "set_material_color",
                    ["materialPath"] = _root + "/Fixture.mat",
                    ["property"] = "_Missing",
                    ["color"] = new JArray(0, 0, 0),
                }
            );
            Assert.That(EditorUtility.GetDirtyCount(_material), Is.EqualTo(dirty));
        }

        [Test]
        public void TrueIntegerSetAndInfoPreserveExactValue()
        {
            Assert.That(_shader.GetPropertyType(_shader.FindPropertyIndex("_Integer")), Is.EqualTo(UnityEngine.Rendering.ShaderPropertyType.Int));
            Succeeds(
                new JObject
                {
                    ["action"] = "set_material_shader_property",
                    ["materialPath"] = _root + "/Fixture.mat",
                    ["property"] = "_Integer",
                    ["value"] = 16777217,
                }
            );
            var response = Call(new JObject { ["action"] = "get_material_info", ["materialPath"] = _root + "/Fixture.mat" });
            Assert.That(response.Value<bool>("success"), Is.True);
            Assert.That(_material.GetInteger("_Integer"), Is.EqualTo(16777217));
            Assert.That(response["data"]["properties"].First(p => p.Value<string>("name") == "_Integer").Value<int>("value"), Is.EqualTo(16777217));
        }

        [Test]
        public void PredictablyMissingTextureDoesNotPersistCreatedMaterial()
        {
            var request = Create();
            request["properties"] = new JObject
            {
                ["texture"] = new JObject { ["name"] = "_MainTex", ["path"] = _root + "/Missing.png" },
            };
            Fails(request);
            Assert.That(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(_root + "/Created.mat"), Is.Null);
        }

        [Test]
        public void CreatePropertiesOverrideSeparateColorIncludingZeroAlpha()
        {
            var request = Create();
            request["color"] = new JArray(1, 0, 0);
            request["properties"] = new JObject { ["_Color"] = new JArray(0, 0, 0, 0) };
            Succeeds(request);
            Assert.That(AssetDatabase.LoadAssetAtPath<Material>(_root + "/Created.mat").GetColor("_Color"), Is.EqualTo(new Color(0, 0, 0, 0)));
        }

        [TestCase(0, 0)]
        [TestCase(1, 1)]
        public void NativeIntegerSlotTokenPreservesIntegerIdentity(object token, int expected)
        {
            if (expected == 0 && (!_shader.isSupported || RenderPipelineUtility.IsMaterialInvalidForActivePipeline(_material, out _)))
                Assert.Ignore("The owned shader is not compatible with the active pipeline; do not create a cached fallback.");
            var request = ColorRequest("property_block", 0);
            request["slot"] = JToken.FromObject(token);
            Succeeds(request);
            var selected = new MaterialPropertyBlock();
            _renderer.GetPropertyBlock(selected, expected);
            Assert.That(selected.isEmpty, Is.False);
            var other = new MaterialPropertyBlock();
            _renderer.GetPropertyBlock(other, 1 - expected);
            Assert.That(other.isEmpty, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void BooleanSlotTokenIsRejectedBeforeRendererMutation(bool token)
        {
            var before = _renderer.sharedMaterials;
            int dirty = EditorUtility.GetDirtyCount(_renderer);
            var request = ColorRequest("property_block", 0);
            request["slot"] = token;
            Fails(request);
            CollectionAssert.AreEqual(before, _renderer.sharedMaterials);
            Assert.That(EditorUtility.GetDirtyCount(_renderer), Is.EqualTo(dirty));
            var block = new MaterialPropertyBlock();
            for (int slot = 0; slot < before.Length; slot++)
            {
                _renderer.GetPropertyBlock(block, slot);
                Assert.That(block.isEmpty, Is.True);
            }
        }

        [Test]
        public void InvalidRendererModeDoesNotPopulateNullSlot()
        {
            _renderer.sharedMaterials = new Material[] { null, _material };
            int dirty = EditorUtility.GetDirtyCount(_renderer);
            Fails(ColorRequest("invalid", 0));
            Assert.That(_renderer.sharedMaterials[0], Is.Null);
            Assert.That(EditorUtility.GetDirtyCount(_renderer), Is.EqualTo(dirty));
        }
    }
}
