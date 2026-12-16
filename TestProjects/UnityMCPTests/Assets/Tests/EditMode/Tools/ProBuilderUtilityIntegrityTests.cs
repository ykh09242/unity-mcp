using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Tools.ProBuilder;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnityTests.Editor.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class ProBuilderUtilityIntegrityTests
    {
        [Test]
        public void CenterPivot_ReturnsBoundedExactMeshObservation()
        {
            JObject result = JObject.FromObject(
                ManageProBuilder.HandleCommand(
                    new JObject
                    {
                        ["action"] = "center_pivot",
                        ["target"] = mesh.gameObject.GetInstanceIDCompat().ToString(),
                        ["searchMethod"] = "by_id",
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]?["verification"], result.ToString());
            Assert.That(result["data"]["verification"].ToString(), Does.Contain(mesh.GetInstanceIDCompat().ToString()));
        }

        [Test]
        public void MeshObservation_RefusesOversizedGeometryBeforeTriangleWalk()
        {
            using var serialized = new SerializedObject(mesh);
            var positions = serialized.FindProperty("m_Positions");
            Assert.IsNotNull(positions);
            positions.arraySize = 8193;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            JObject report = ProBuilderMeshUtils.Observe(mesh);
            Assert.IsFalse(report.Value<bool>("complete"));
            Assert.AreEqual(0, report["observed_values"].Value<int>("index_entries_checked"));
        }

        [Test]
        public void MeshObservation_ReportsInvalidIndicesWithoutDereferencingThem()
        {
            var faces = (IList)mesh.GetType().GetProperty("faces").GetValue(mesh);
            var indices = (int[])faces[0].GetType().GetField("m_Indexes", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(faces[0]);
            indices[0] = 100000; // Corrupt the owned fixture without invoking ProBuilder OnValidate.
            JObject report = ProBuilderMeshUtils.Observe(mesh);
            Assert.AreEqual("issues_found", report.Value<string>("status"));
            Assert.That(report["findings"].ToString(), Does.Contain("invalid_triangle_indices"));
        }

        private readonly List<GameObject> ownedObjects = new List<GameObject>();
        private readonly HashSet<Mesh> ownedMeshes = new HashSet<Mesh>();
        private readonly Dictionary<FieldInfo, object> savedResolutionFields = new Dictionary<FieldInfo, object>();
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private Scene originalScene;
        private Scene ownedScene;
        private Component mesh;
        private Type meshType;
        private bool capturedScene;
        private string assetRoot;
        private string assetRootGuid;

        [OneTimeSetUp]
        public void OneTimeSetUp() => sceneFixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void OneTimeTearDown() => sceneFixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            capturedScene = false;
            assetRoot = null;
            assetRootGuid = null;
            ownedScene = default(Scene);
            ownedObjects.Clear();
            ownedMeshes.Clear();
            savedResolutionFields.Clear();
            mesh = null;
            meshType = Type.GetType("UnityEngine.ProBuilder.ProBuilderMesh, Unity.ProBuilder");
            if (meshType == null)
                Assert.Ignore("Optional ProBuilder package is not installed.");
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("An unowned prefab stage is open.");

            // Use real package types without probing unrelated optional operations.
            foreach (FieldInfo field in typeof(ManageProBuilder).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (field.FieldType == typeof(Type) || field.FieldType == typeof(bool))
                    savedResolutionFields.Add(field, field.GetValue(null));
            SetResolutionField("_typesResolved", true);
            SetResolutionField("_proBuilderAvailable", true);
            SetResolutionField("_proBuilderMeshType", meshType);
            SetResolutionField("_faceType", Type.GetType("UnityEngine.ProBuilder.Face, Unity.ProBuilder", true));
            SetResolutionField("_smoothingType", Type.GetType("UnityEngine.ProBuilder.Smoothing, Unity.ProBuilder", true));
            SetResolutionField("_editorMeshUtilityType", Type.GetType("UnityEditor.ProBuilder.EditorMeshUtility, Unity.ProBuilder.Editor"));
            SetResolutionField("_combineMeshesType", Type.GetType("UnityEngine.ProBuilder.MeshOperations.CombineMeshes, Unity.ProBuilder", true));
            SetResolutionField("_meshImporterType", Type.GetType("UnityEngine.ProBuilder.MeshOperations.MeshImporter, Unity.ProBuilder", true));
            SetResolutionField("_appendElementsType", Type.GetType("UnityEngine.ProBuilder.MeshOperations.AppendElements, Unity.ProBuilder", true));
            SetResolutionField("_connectElementsType", Type.GetType("UnityEngine.ProBuilder.MeshOperations.ConnectElements, Unity.ProBuilder", true));
            SetResolutionField("_edgeType", Type.GetType("UnityEngine.ProBuilder.Edge, Unity.ProBuilder", true));
            SetResolutionField("_vertexEditingType", Type.GetType("UnityEngine.ProBuilder.MeshOperations.VertexEditing, Unity.ProBuilder", true));
            SetResolutionField("_deleteElementsType", Type.GetType("UnityEngine.ProBuilder.MeshOperations.DeleteElements, Unity.ProBuilder", true));

            originalScene = SceneManager.GetActiveScene();
            capturedScene = true;
            ownedScene = sceneFixture.Create("McpProBuilderUtility_", Guid.NewGuid().ToString("N"));

            Type faceType = Type.GetType("UnityEngine.ProBuilder.Face, Unity.ProBuilder", true);
            Array faces = Array.CreateInstance(faceType, 2);
            faces.SetValue(Activator.CreateInstance(faceType, new object[] { new[] { 0, 1, 2 } }), 0);
            faces.SetValue(Activator.CreateInstance(faceType, new object[] { new[] { 3, 4, 5 } }), 1);
            var positions = new[]
            {
                new Vector3(1, 2, 3),
                new Vector3(-2, 1, 0),
                new Vector3(0, -1, 2),
                new Vector3(3, 0, 1),
                new Vector3(0, 4, -1),
                new Vector3(-1, 0, 3),
            };
            MethodInfo create = meshType.GetMethod(
                "Create",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { typeof(IEnumerable<Vector3>), typeof(IEnumerable<>).MakeGenericType(faceType) },
                null
            );
            Assert.IsNotNull(create, "Expected the documented ProBuilder Create overload.");
            mesh = (Component)create.Invoke(null, new object[] { positions, faces });
            Assert.IsNotNull(mesh);
            ownedObjects.Add(mesh.gameObject);
            mesh.gameObject.name = "__McpProBuilderUtility_" + Guid.NewGuid().ToString("N");
            CaptureMesh();
            JObject available = JObject.FromObject(ManageProBuilder.HandleCommand(new JObject { ["action"] = "ping" }));
            Assert.IsTrue(available.Value<bool>("success"), available.ToString());
            Assert.AreEqual(meshType, typeof(ManageProBuilder).GetField("_proBuilderMeshType", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null));
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (mesh != null)
                    CaptureMesh();
                foreach (GameObject go in ownedObjects)
                {
                    if (go == null)
                        continue;
                    foreach (Component component in go.GetComponents<Component>())
                        if (component != null)
                            Undo.ClearUndo(component);
                    Undo.ClearUndo(go);
                }
                for (int i = ownedObjects.Count - 1; i >= 0; i--)
                    if (ownedObjects[i] != null)
                        UnityEngine.Object.DestroyImmediate(ownedObjects[i]);
                foreach (Mesh value in ownedMeshes)
                    if (value != null && !AssetDatabase.Contains(value))
                        UnityEngine.Object.DestroyImmediate(value);
            }
            finally
            {
                foreach (var saved in savedResolutionFields)
                    saved.Key.SetValue(null, saved.Value);
                savedResolutionFields.Clear();
                if (capturedScene && originalScene.IsValid() && originalScene.isLoaded)
                    SceneManager.SetActiveScene(originalScene);
                sceneFixture.Close();
                if (assetRootGuid != null)
                {
                    StringAssert.StartsWith("Assets/__McpProBuilderIntegrity_", assetRoot);
                    Assert.AreEqual(assetRootGuid, AssetDatabase.AssetPathToGUID(assetRoot));
                    Assert.IsTrue(AssetDatabase.DeleteAsset(assetRoot), "Only the folder created by this fixture is removed.");
                }
                ownedObjects.Clear();
                ownedMeshes.Clear();
                capturedScene = false;
            }
        }

        private static void SetResolutionField(string name, object value)
        {
            typeof(ManageProBuilder).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, value);
        }

        private void CaptureMesh()
        {
            MeshFilter filter = mesh.GetComponent<MeshFilter>();
            if (filter != null && filter.sharedMesh != null && !AssetDatabase.Contains(filter.sharedMesh))
                ownedMeshes.Add(filter.sharedMesh);
        }

        private void SaveOwnedScene()
        {
            assetRoot = "Assets/__McpProBuilderIntegrity_" + Guid.NewGuid().ToString("N");
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot));
            assetRootGuid = AssetDatabase.CreateFolder("Assets", assetRoot.Substring("Assets/".Length));
            Assert.IsNotEmpty(assetRootGuid);
            Assert.IsTrue(EditorSceneManager.SaveScene(ownedScene, assetRoot + "/" + ownedScene.name + ".unity"));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [TestCase("ping")]
        [TestCase("create_shape")]
        public void TypeDiscoveryDoesNotPatchDefaultMaterial(string action)
        {
            var material = AssetDatabase.LoadAssetAtPath<Material>("Packages/com.unity.probuilder/Content/Resources/Materials/ProBuilderDefault.mat");
            if (material == null)
                Assert.Ignore("Optional ProBuilder default material is unavailable.");
            string before = EditorJsonUtility.ToJson(material);
            int dirty = EditorUtility.GetDirtyCount(material);
            SetResolutionField("_typesResolved", false);
            var response = JObject.FromObject(ManageProBuilder.HandleCommand(new JObject { ["action"] = action }));
            Assert.AreEqual(action == "ping", response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(before, EditorJsonUtility.ToJson(material));
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(material));
        }

        [Test]
        public void SuccessfulShapeCreationPreservesTheSharedPackageMaterial()
        {
            var material = AssetDatabase.LoadAssetAtPath<Material>("Packages/com.unity.probuilder/Content/Resources/Materials/ProBuilderDefault.mat");
            if (material == null)
                Assert.Ignore("Optional ProBuilder default material is unavailable.");
            string before = EditorJsonUtility.ToJson(material);
            int dirty = EditorUtility.GetDirtyCount(material);
            SetResolutionField("_typesResolved", false);
            var response = JObject.FromObject(
                ManageProBuilder.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create_shape",
                        ["properties"] = new JObject { ["shapeType"] = "Cube" },
                    }
                )
            );
            if (response.Value<bool>("success"))
            {
                var created = ownedScene.GetRootGameObjects().Single(go => go.GetInstanceIDCompat() == response["data"].Value<int>("instanceId"));
                ownedObjects.Add(created);
                var filter = created.GetComponent<MeshFilter>();
                if (filter != null && filter.sharedMesh != null)
                    ownedMeshes.Add(filter.sharedMesh);
            }
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(before, EditorJsonUtility.ToJson(material));
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(material));
        }

        private GameObject Parent(string name)
        {
            var go = new GameObject(name + Guid.NewGuid().ToString("N"));
            ownedObjects.Add(go);
            return go;
        }

        private Vector3[] WorldVertices()
        {
            return ((IEnumerable<Vector3>)meshType.GetProperty("positions").GetValue(mesh)).Select(mesh.transform.TransformPoint).ToArray();
        }

        private JObject Send(string action, JObject properties = null)
        {
            var request = new JObject
            {
                ["action"] = action,
                ["target"] = mesh.gameObject.GetInstanceIDCompat().ToString(),
                ["searchMethod"] = "by_id",
            };
            if (properties != null)
                request["properties"] = properties;
            JObject result = JObject.FromObject(ManageProBuilder.HandleCommand(request));
            CaptureMesh();
            return result;
        }

        [TestCase("merge_objects", false)]
        [TestCase("combine_meshes", false)]
        [TestCase("merge_objects", true)]
        [TestCase("combine_meshes", true)]
        public void MergeBoundProtectsAllPublicSources(string action, bool oversized)
        {
            var other = UnityEngine.Object.Instantiate(mesh.gameObject);
            ownedObjects.Add(other);
            other.name = "__McpSecond_" + Guid.NewGuid().ToString("N");
            var secondMesh = other.GetComponent(meshType);
            if (oversized)
            {
                using var serialized = new SerializedObject(secondMesh);
                serialized.FindProperty("m_Positions").arraySize = 65530;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            var result = Send(action, new JObject { ["targets"] = new JArray(mesh.gameObject.name, other.name) });
            Assert.AreEqual(!oversized, result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(other != null && secondMesh != null);
            if (oversized)
                StringAssert.Contains("65,534", result.ToString());
            else
                Assert.IsTrue(result["data"].Value<bool>("sourcesRetained"), result.ToString());
            Assert.AreEqual(oversized ? 6 : 12, ManageProBuilder.GetVertexCount(mesh));
            Assert.AreEqual(oversized ? 65530 : 6, ManageProBuilder.GetVertexCount(secondMesh));
        }

        [TestCase("center_pivot")]
        [TestCase("set_pivot")]
        public void PivotPreservesChildWorldPose(string action)
        {
            GameObject child = Parent("Child");
            child.transform.SetParent(mesh.transform, false);
            child.transform.position = new Vector3(5, 2, 0);
            Vector3 saved = child.transform.position;
            JObject result = Send(action, new JObject { ["position"] = new JArray(5, 0, 10) });
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.Less(Vector3.Distance(saved, child.transform.position), .001f);
        }

        [TestCase(-1, 1, 1, true)]
        [TestCase(-1, -1, 1, false)]
        [TestCase(-1, -1, -1, true)]
        public void FreezePinsUvsAndCompensatesForReflections(int x, int y, int z, bool flip)
        {
            mesh.transform.localScale = new Vector3(x, y, z);
            var before = mesh.GetComponent<MeshFilter>().sharedMesh.triangles;
            var result = Send("freeze_transform");
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var after = mesh.GetComponent<MeshFilter>().sharedMesh.triangles;
            Assert.AreEqual(before.Length, after.Length);
            for (int i = 0; i < before.Length; i += 3)
                Assert.AreEqual(flip ? before[i + 2] : before[i], after[i]);
            foreach (var face in (System.Collections.IEnumerable)meshType.GetProperty("faces").GetValue(mesh))
                Assert.IsTrue((bool)face.GetType().GetProperty("manualUV").GetValue(face));
        }

        [Test]
        public void MeshLimitIncludesTheTargetAndEveryConvertedSource()
        {
            Assert.IsTrue(ManageProBuilder.FitsOneMesh(new[] { 2, 65532 }));
            Assert.IsFalse(ManageProBuilder.FitsOneMesh(new[] { 2, 65532, 1 }));
            Assert.IsFalse(ManageProBuilder.FitsOneMesh(new[] { -1, 1 }));
        }

        [Test]
        public void RepairMesh_BindsInstalledPackageBoolContract()
        {
            Type validation = Type.GetType("UnityEngine.ProBuilder.MeshOperations.MeshValidation, Unity.ProBuilder", true);
            MethodInfo method = ProBuilderMeshUtils.GetRepairMethod(validation, meshType);
            Assert.IsNotNull(method, "The installed package must expose the supported repair signature.");
            Assert.AreEqual(typeof(bool), method.ReturnType);
            Assert.AreEqual(typeof(List<int>), method.GetParameters()[1].ParameterType);
            Assert.IsTrue(method.GetParameters()[1].IsOptional);
        }

        [Test]
        public void RepairMesh_RemovesRealDegenerateTriangleAndReportsTrianglesNotVertices()
        {
            SetResolutionField("_meshValidationType", Type.GetType("UnityEngine.ProBuilder.MeshOperations.MeshValidation, Unity.ProBuilder", true));
            var positions = ((IEnumerable<Vector3>)meshType.GetProperty("positions").GetValue(mesh)).ToList();
            positions[2] = (positions[0] + positions[1]) * 0.5f;
            meshType.GetProperty("positions").SetValue(mesh, positions);
            Assert.AreEqual(2, meshType.GetProperty("triangleCount").GetValue(mesh));

            JObject result = Send("repair_mesh");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(1, result["data"].Value<int>("degenerateTrianglesRemoved"), "One deleted triangle can remove three unused vertices.");
            Assert.AreEqual(1, meshType.GetProperty("triangleCount").GetValue(mesh));
            Assert.AreEqual(3, meshType.GetProperty("vertexCount").GetValue(mesh));
            Assert.AreEqual(3, mesh.GetComponent<MeshFilter>().sharedMesh.triangles.Length);
        }

        [Test]
        public void RepairMesh_CleanMeshRetainsTopologyAndReportsZero()
        {
            SetResolutionField("_meshValidationType", Type.GetType("UnityEngine.ProBuilder.MeshOperations.MeshValidation, Unity.ProBuilder", true));
            Vector3[] before = WorldVertices();
            JObject result = Send("repair_mesh");

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(0, result["data"].Value<int>("degenerateTrianglesRemoved"));
            Assert.AreEqual(2, meshType.GetProperty("triangleCount").GetValue(mesh));
            CollectionAssert.AreEqual(before, WorldVertices());
        }

        private static class IncompatibleMeshValidation<T>
        {
            public static int RemoveDegenerateTriangles(T mesh, List<int> removed = null) => 0;
        }

        private static class FailingMeshValidation<T>
        {
            public static bool RemoveDegenerateTriangles(T mesh, List<int> removed = null) => throw new InvalidOperationException("Fixture repair failure");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RepairMesh_UnsupportedApiFailsWithoutMutation(bool incompatible)
        {
            SetResolutionField("_meshValidationType", incompatible ? typeof(IncompatibleMeshValidation<>).MakeGenericType(meshType) : null);
            SaveOwnedScene();
            Vector3[] before = WorldVertices();
            int dirty = EditorUtility.GetDirtyCount(mesh);

            JObject result = Send("repair_mesh");

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Unsupported ProBuilder mesh repair API", result.Value<string>("error"));
            CollectionAssert.AreEqual(before, WorldVertices());
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(mesh));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [Test]
        public void RepairMesh_PackageInvocationFailureIsReported()
        {
            SetResolutionField("_meshValidationType", typeof(FailingMeshValidation<>).MakeGenericType(meshType));
            JObject result = Send("repair_mesh");
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Fixture repair failure", result.Value<string>("error"));
        }

        [Test]
        public void MergeObjects_InvalidLaterMeshPreservesEarlierOrdinaryMesh()
        {
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "__McpMergeCube_" + Guid.NewGuid().ToString("N");
            ownedObjects.Add(cube);
            var empty = Parent("__McpMergeEmpty_");
            var filter = cube.GetComponent<MeshFilter>();
            var source = filter.sharedMesh;
            var components = cube.GetComponents<Component>();
            SaveOwnedScene();
            int dirty = EditorUtility.GetDirtyCount(cube);

            var result = Send("merge_objects", new JObject { ["targets"] = new JArray(cube.name, empty.name) });

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            // Track any output even on a regression so cleanup remains ownership scoped.
            if (filter.sharedMesh != null && filter.sharedMesh != source && !AssetDatabase.Contains(filter.sharedMesh))
                ownedMeshes.Add(filter.sharedMesh);
            CollectionAssert.AreEqual(components, cube.GetComponents<Component>());
            Assert.AreSame(source, filter.sharedMesh);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(cube));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetFaceColor_ReusesCompatibleMaterialAcrossRepeatedRequests(bool alreadyCompatible)
        {
            var vertexShader = TestUtilities.FindFirstShader("ProBuilder/Standard Vertex Color", "ProBuilder/Diffuse Vertex Color", "Sprites/Default");
            var standardShader = Shader.Find("Standard");
            Assert.IsNotNull(vertexShader, "A supported vertex-color shader fallback must be available.");
            Assert.IsNotNull(standardShader, "The Standard conversion-source shader must be available.");
            var renderer = mesh.GetComponent<Renderer>();
            Assert.IsNotNull(renderer);
            var borrowed = renderer.sharedMaterial;
            var owned = new HashSet<Material>();
            try
            {
                var initial = new Material(alreadyCompatible ? vertexShader : standardShader);
                owned.Add(initial);
                renderer.sharedMaterial = initial;
                Material selected = null;
                for (int i = 0; i < 20; i++)
                {
                    var result = Send("set_face_color", new JObject { ["color"] = new JArray(i / 20.0, .4, .7, 1) });
                    var current = renderer.sharedMaterial;
                    if (current != null && current != borrowed && !AssetDatabase.Contains(current))
                        owned.Add(current);
                    Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                    Assert.AreSame(vertexShader, current.shader);
                    if (i == 0)
                    {
                        selected = current;
                        selected.renderQueue = 3199;
                    }
                    Assert.AreSame(selected, current, "Later color edits must reuse the compatible material.");
                    Assert.AreEqual(3199, current.renderQueue, "Color edits preserve existing material settings.");
                }
                Assert.AreEqual(alreadyCompatible ? 1 : 2, owned.Count, "Only the initial material and a necessary first shader conversion are allocated.");
                if (alreadyCompatible)
                    Assert.AreSame(initial, selected);
                var colors = ((IEnumerable<Color>)meshType.GetProperty("colors").GetValue(mesh)).ToArray();
                Assert.IsNotEmpty(colors);
                foreach (var color in colors)
                    Assert.AreEqual(new Color(.95f, .4f, .7f, 1), color, "Repeated requests still update vertex colors.");
            }
            finally
            {
                renderer.sharedMaterial = borrowed;
                foreach (var material in owned)
                    if (material != null && !AssetDatabase.Contains(material))
                        UnityEngine.Object.DestroyImmediate(material);
            }
        }

        [TestCase("skipMaterialSwap")]
        [TestCase("skip_material_swap")]
        public void SetFaceColor_InvalidSkipSwapPreservesColorsAndMaterial(string field)
        {
            var colorsProperty = meshType.GetProperty("colors");
            var before = ((IEnumerable<Color>)colorsProperty.GetValue(mesh))?.ToArray();
            var renderer = mesh.GetComponent<Renderer>();
            var materials = renderer.sharedMaterials;
            SaveOwnedScene();
            int dirty = EditorUtility.GetDirtyCount(mesh);
            var props = new JObject { ["color"] = new JArray(.2, .4, .7, 1), [field] = "invalid_bool" };

            var result = Send("set_face_color", props);

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(before, ((IEnumerable<Color>)colorsProperty.GetValue(mesh))?.ToArray());
            CollectionAssert.AreEqual(materials, renderer.sharedMaterials);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(mesh));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [TestCase("rotation", "\"invalid_float\"")]
        [TestCase("flipU", "\"invalid_bool\"")]
        [TestCase("flipV", "\"invalid_bool\"")]
        [TestCase("offset", "[]")]
        public void SetFaceUVs_InvalidLaterSettingPreservesAllFaces(string field, string json)
        {
            var faces = ((IEnumerable)meshType.GetProperty("faces").GetValue(mesh)).Cast<object>().ToArray();
            var uvProperty = faces[0].GetType().GetProperty("uv");
            var before = faces.Select(face => JsonUtility.ToJson(uvProperty.GetValue(face))).ToArray();
            SaveOwnedScene();
            int dirty = EditorUtility.GetDirtyCount(mesh);
            var props = new JObject { ["scale"] = new JArray(2, 3), [field] = JToken.Parse(json) };

            var result = Send("set_face_uvs", props);

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(before, faces.Select(face => JsonUtility.ToJson(uvProperty.GetValue(face))).ToArray());
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(mesh));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [TestCase("set_pivot", "{\"position\":null}")]
        [TestCase("set_pivot", "{\"position\":true}")]
        [TestCase("set_pivot", "{\"position\":[0,1]}")]
        [TestCase("set_pivot", "{\"position\":[1,\"bad\",3]}")]
        [TestCase("set_pivot", "{\"position\":{\"x\":1,\"y\":2}}")]
        [TestCase("set_pivot", "{\"position\":null,\"worldPosition\":[1,2,3]}")]
        [TestCase("move_vertices", "{\"vertexIndices\":[0,999],\"offset\":[1,2,3]}")]
        [TestCase("insert_vertex", "{\"point\":[0,0,0]}")]
        [TestCase("insert_vertex", "{\"point\":[0,0,0],\"faceIndex\":999}")]
        [TestCase("append_vertices_to_edge", "{\"edgeIndices\":[999]}")]
        [TestCase("subdivide", "{\"faceIndices\":[999]}")]
        [TestCase("connect_elements", "{}")]
        [TestCase("connect_elements", "{\"faceIndices\":[999]}")]
        [TestCase("connect_elements", "{\"edgeIndices\":[999]}")]
        [TestCase("weld_vertices", "{\"vertexIndices\":[-1]}")]
        [TestCase("weld_vertices", "{\"vertexIndices\":[0,999]}")]
        [TestCase("create_polygon", "{\"vertexIndices\":[-1]}")]
        [TestCase("create_polygon", "{\"vertexIndices\":[0,999]}")]
        [TestCase("bridge_edges", "{\"edgeA\":{\"a\":-1,\"b\":0},\"edgeB\":{\"a\":1,\"b\":2},\"allowNonManifold\":true}")]
        [TestCase("weld_vertices", "{\"vertexIndices\":null}")]
        [TestCase("create_polygon", "{\"vertexIndices\":null}")]
        [TestCase("split_vertices", "{\"vertexIndices\":null}")]
        [TestCase("delete_faces", "{\"faceIndices\":null}")]
        public void InvalidMeshEdit_PreservesPositionsAndCleanScene(string action, string json)
        {
            SaveOwnedScene();
            var before = WorldVertices();
            int dirty = EditorUtility.GetDirtyCount(mesh);

            var result = Send(action, JObject.Parse(json));

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(before, WorldVertices());
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(mesh));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public void FreezeKeepsEveryWorldVertexAndExistingResetSemantics(int hierarchy)
        {
            mesh.transform.SetPositionAndRotation(new Vector3(3, 2, -4), Quaternion.Euler(31, -17, 23));
            if (hierarchy > 0)
            {
                GameObject parent = Parent("Parent_");
                parent.transform.SetPositionAndRotation(new Vector3(4, -2, 3), Quaternion.Euler(20, 37, -11));
                parent.transform.localScale = hierarchy == 1 ? Vector3.one : new Vector3(2, 3, .5f);
                mesh.transform.SetParent(parent.transform, false);
                if (hierarchy >= 3)
                {
                    GameObject ancestor = Parent("Ancestor_");
                    ancestor.transform.SetPositionAndRotation(new Vector3(-3, 5, 1), Quaternion.Euler(-13, 29, 41));
                    ancestor.transform.localScale = hierarchy == 4 ? new Vector3(-1.5f, 2, .75f) : new Vector3(1.5f, 2, .75f);
                    parent.transform.SetParent(ancestor.transform, false);
                }
            }
            mesh.transform.localScale = new Vector3(1.25f, .7f, 2);
            Transform parentBefore = mesh.transform.parent;
            Vector3[] before = WorldVertices();
            JObject result = Send("freeze_transform");
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Vector3[] after = WorldVertices();
            Assert.AreEqual(before.Length, after.Length);
            for (int i = 0; i < before.Length; i++)
                Assert.That(Vector3.Distance(before[i], after[i]), Is.LessThan(.001f), "Vertex " + i);
            Assert.AreSame(parentBefore, mesh.transform.parent);
            Assert.That(mesh.transform.position.sqrMagnitude, Is.LessThan(.000001f));
            Assert.That(Quaternion.Angle(Quaternion.identity, mesh.transform.rotation), Is.LessThan(.001f));
            Assert.AreEqual(Vector3.one, mesh.transform.localScale);
        }

        private sealed class MissingSmoothingApi { }

        [TestCase("[0]")]
        [TestCase("[]")]
        [TestCase(null)]
        public void MissingSmoothingMethodRejectsWithoutChangingMeshOrScene(string indices)
        {
            SetResolutionField("_smoothingType", typeof(MissingSmoothingApi));
            SaveOwnedScene();
            Vector3[] before = WorldVertices();
            int dirty = EditorUtility.GetDirtyCount(mesh);
            var properties = new JObject { ["angleThreshold"] = 0 };
            if (indices != null)
                properties["faceIndices"] = JToken.Parse(indices);

            JObject result = Send("auto_smooth", properties);

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("ApplySmoothingGroups method not found", result.Value<string>("error"));
            CollectionAssert.AreEqual(before, WorldVertices());
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(mesh));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [Test]
        public void SetPivotRejectsEmptyPositionsWithoutMovingTransform()
        {
            meshType.GetProperty("positions").SetValue(mesh, new List<Vector3>());
            SaveOwnedScene();
            Vector3 before = mesh.transform.position;
            int dirty = EditorUtility.GetDirtyCount(mesh);

            JObject result = Send("set_pivot", new JObject { ["position"] = new JArray(4, 5, 6) });

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Could not read vertex positions", result.Value<string>("error"));
            Assert.AreEqual(before, mesh.transform.position);
            Assert.IsEmpty((IEnumerable)meshType.GetProperty("positions").GetValue(mesh));
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(mesh));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [TestCase("[1]", 1)]
        [TestCase("[]", 0)]
        [TestCase(null, 2)]
        public void AutoSmoothReportsFacesSuppliedToSmoothing(string indices, int expected)
        {
            var properties = new JObject { ["angleThreshold"] = 0 };
            if (indices != null)
                properties["faceIndices"] = JToken.Parse(indices);
            JObject result = Send("auto_smooth", properties);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(expected, result["data"].Value<int>("faceCount"));
        }
    }
}
