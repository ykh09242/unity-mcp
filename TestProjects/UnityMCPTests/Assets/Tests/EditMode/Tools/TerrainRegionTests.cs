using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class TerrainRegionTests
    {
        private readonly PrefabTestSceneFixture scenes = new PrefabTestSceneFixture();
        private readonly List<GameObject> objects = new List<GameObject>();
        private TerrainData data,
            neighborData;
        private Terrain terrain,
            neighbor;
        private TerrainLayer first,
            second,
            replacement;
        private string root,
            rootGuid,
            dataGuid;

        [OneTimeSetUp]
        public void Prepare() => scenes.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void Restore() => scenes.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            root = null;
            objects.Clear();
            scenes.Create("McpTerrain_", Guid.NewGuid().ToString("N"));
            root = "Assets/__McpTerrain_" + Guid.NewGuid().ToString("N");
            rootGuid = AssetDatabase.CreateFolder("Assets", root.Substring("Assets/".Length));
            first = Layer("First");
            second = Layer("Second");
            replacement = Layer("Replacement");
            data = CreateData("Main");
            neighborData = CreateData("Neighbor");
            terrain = CreateTerrain(data, Vector3.zero);
            neighbor = CreateTerrain(neighborData, new Vector3(32, 0, 0));
            terrain.SetNeighbors(null, null, neighbor, null);
            neighbor.SetNeighbors(terrain, null, null, null);
            dataGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(data));
            var texture = new Texture2D(2, 2);
            AssetDatabase.CreateAsset(texture, root + "/Detail.asset");
            data.detailPrototypes = new[]
            {
                new DetailPrototype
                {
                    prototypeTexture = texture,
                    minWidth = 1,
                    maxWidth = 1,
                    minHeight = 1,
                    maxHeight = 1,
                    renderMode = DetailRenderMode.GrassBillboard,
                },
            };
            data.SetDetailResolution(32, 8);
            var tree = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var prefab = PrefabUtility.SaveAsPrefabAsset(tree, root + "/Tree.prefab");
            UnityEngine.Object.DestroyImmediate(tree);
            data.treePrototypes = new[] { new TreePrototype { prefab = prefab } };
            data.SetTreeInstances(
                new[]
                {
                    new TreeInstance
                    {
                        position = new Vector3(.2f, .1f, .2f),
                        widthScale = 1,
                        heightScale = 1,
                        color = Color.white,
                        lightmapColor = Color.white,
                        prototypeIndex = 0,
                    },
                    new TreeInstance
                    {
                        position = new Vector3(.8f, .1f, .8f),
                        widthScale = 1,
                        heightScale = 1,
                        color = Color.white,
                        lightmapColor = Color.white,
                        prototypeIndex = 0,
                    },
                },
                false
            );
        }

        private TerrainLayer Layer(string name)
        {
            var value = new TerrainLayer();
            AssetDatabase.CreateAsset(value, root + "/" + name + ".terrainlayer");
            return value;
        }

        private TerrainData CreateData(string name)
        {
            var value = new TerrainData
            {
                heightmapResolution = 33,
                alphamapResolution = 16,
                size = new Vector3(32, 10, 32),
            };
            AssetDatabase.CreateAsset(value, root + "/" + name + ".asset");
            var heights = new float[33, 33];
            for (int y = 0; y < 33; y++)
            for (int x = 0; x < 33; x++)
                heights[y, x] = .1f;
            value.SetHeights(0, 0, heights);
            value.terrainLayers = new[] { first, second };
            var alpha = new float[16, 16, 2];
            for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
                alpha[y, x, 0] = 1;
            value.SetAlphamaps(0, 0, alpha);
            return value;
        }

        private Terrain CreateTerrain(TerrainData value, Vector3 position)
        {
            var go = new GameObject("Terrain_" + Guid.NewGuid().ToString("N"));
            objects.Add(go);
            go.transform.position = position;
            var component = go.AddComponent<Terrain>();
            component.terrainData = value;
            return component;
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                Type edit = Type.GetType("MCPForUnity.Editor.Tools.Terrain.TerrainEdit, MCPForUnity.Editor");
                edit?.GetField("AfterWriteForTests", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
                foreach (var go in objects)
                    if (go != null)
                    {
                        Undo.ClearUndo(go);
                        UnityEngine.Object.DestroyImmediate(go);
                    }
                if (data != null)
                    Undo.ClearUndo(data);
                if (neighborData != null)
                    Undo.ClearUndo(neighborData);
                if (root != null)
                {
                    StringAssert.StartsWith("Assets/__McpTerrain_", root);
                    Assert.AreEqual(rootGuid, AssetDatabase.AssetPathToGUID(root), "Delete only this fixture's owned asset folder.");
                    Assert.IsTrue(AssetDatabase.DeleteAsset(root));
                }
            }
            finally
            {
                scenes.Close();
            }
        }

        private JObject Call(string action, JObject args = null, CancellationToken? cancellation = null)
        {
            Type handler = Type.GetType("MCPForUnity.Editor.Tools.Terrain.ManageTerrain, MCPForUnity.Editor");
            Assert.IsNotNull(handler, "SPEC18 dedicated Terrain handler is missing.");
            var request = args == null ? new JObject() : (JObject)args.DeepClone();
            request["action"] = action;
            request["target"] = terrain.gameObject.GetInstanceIDCompat().ToString();
            request["searchMethod"] = "by_id";
            object response;
            if (cancellation.HasValue)
            {
                var method = handler.GetMethod("HandleCommand", new[] { typeof(JObject), typeof(CancellationToken) });
                Assert.IsNotNull(method, "Terrain edits must expose the registry's cooperative cancellation overload.");
                response = ((Task<object>)method.Invoke(null, new object[] { request, cancellation.Value })).GetAwaiter().GetResult();
            }
            else
                response = handler.GetMethod("HandleCommand", new[] { typeof(JObject) }).Invoke(null, new object[] { request });
            return JObject.FromObject(response);
        }

        private static JObject Region(string channel, int x = 2, int y = 2, int width = 2, int height = 2) =>
            new JObject
            {
                ["channel"] = channel,
                ["region"] = new JObject
                {
                    ["x"] = x,
                    ["y"] = y,
                    ["width"] = width,
                    ["height"] = height,
                },
            };

        private JObject Read(string action, JObject args)
        {
            JObject response = Call(action, args);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            return (JObject)response["data"];
        }

        private JObject Guard(string action, JObject args)
        {
            JObject observation = Read(action, args);
            var result = (JObject)args.DeepClone();
            result["expected_revision"] = observation["revision"];
            result["expected_data_guid"] = dataGuid;
            return result;
        }

        private static JArray Grid(float value) => new JArray(new JArray(value, value), new JArray(value, value));

        private JObject BatchCall(string action, JObject args)
        {
            var request = (JObject)args.DeepClone();
            request["action"] = action;
            request["target"] = terrain.gameObject.GetInstanceIDCompat().ToString();
            request["searchMethod"] = "by_id";
            var envelope = JObject.FromObject(
                MCPForUnity
                    .Editor.Tools.BatchExecute.HandleCommand(
                        new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_terrain", ["params"] = request }) }
                    )
                    .GetAwaiter()
                    .GetResult()
            );
            var result = envelope.SelectToken("data.results[0].result") as JObject;
            Assert.IsNotNull(result, envelope.ToString());
            return result;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GuardedHeightPatch_HasDirectBatchParity(bool batch)
        {
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute");
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "manage_terrain" });
            MCPForUnity.Editor.Tools.CommandRegistry.Initialize();
            var patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.4f);
            var original = patch.DeepClone();
            var result = batch ? BatchCall("set_region", patch) : Call("set_region", patch);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(.4f, data.GetHeights(2, 2, 1, 1)[0, 0], .00002f);
            Assert.AreEqual(.1f, data.GetHeights(1, 1, 1, 1)[0, 0], .00002f);
            Assert.IsTrue(JToken.DeepEquals(original, patch));
        }

        [TestCase("invalid_revision", "invalid_terrain_request")]
        [TestCase("stale_revision", "stale_terrain_revision")]
        [TestCase("wrong_guid", "terrain_identity_mismatch")]
        public void GuardRefusals_HaveDirectBatchParityWithoutWrites(string scenario, string code)
        {
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute");
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "manage_terrain" });
            MCPForUnity.Editor.Tools.CommandRegistry.Initialize();
            var patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.5f);
            if (scenario == "invalid_revision")
                patch["expected_revision"] = "invalid";
            else if (scenario == "wrong_guid")
                patch["expected_data_guid"] = new string('0', 32);
            else
                data.SetHeights(
                    2,
                    2,
                    new[,]
                    {
                        { .8f },
                    }
                );
            var before = data.GetHeights(0, 0, 33, 33);
            int dirtyCount = EditorUtility.GetDirtyCount(data);
            var direct = Call("set_region", patch);
            var batched = BatchCall("set_region", patch);
            Assert.IsFalse(direct.Value<bool>("success"), direct.ToString());
            Assert.AreEqual(code, direct.Value<string>("code"));
            Assert.IsTrue(JToken.DeepEquals(direct, batched), batched.ToString());
            CollectionAssert.AreEqual(before, data.GetHeights(0, 0, 33, 33));
            Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(data));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void AcknowledgementFlags_HaveDirectBatchParity(bool shared, bool batch)
        {
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute");
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "manage_terrain" });
            MCPForUnity.Editor.Tools.CommandRegistry.Initialize();
            if (shared)
                CreateTerrain(data, new Vector3(0, 0, 64));
            var patch = Guard("get_region", shared ? Region("heights") : Region("heights", 32, 2, 1, 1));
            patch["values"] = shared ? Grid(.3f) : new JArray { new JArray(.3f) };
            var values = (JArray)patch["values"];
            Assert.AreEqual(patch["region"].Value<int>("height"), values.Count, "Fixture rows must match the selected region.");
            foreach (var row in values)
            {
                Assert.IsInstanceOf<JArray>(row, "Each fixture row must remain a nested array.");
                Assert.AreEqual(patch["region"].Value<int>("width"), ((JArray)row).Count, "Fixture columns must match the selected region.");
            }
            string flag = shared ? "allow_shared_data" : "allow_boundary";
            patch[flag] = false;
            var before = data.GetHeights(0, 0, 33, 33);
            var direct = Call("set_region", patch);
            var batched = BatchCall("set_region", patch);
            Assert.AreEqual(shared ? "terrain_shared_data_ack_required" : "terrain_boundary_ack_required", direct.Value<string>("code"));
            Assert.IsTrue(JToken.DeepEquals(direct, batched), batched.ToString());
            CollectionAssert.AreEqual(before, data.GetHeights(0, 0, 33, 33));
            var adjacent = neighborData.GetHeights(0, 0, 33, 33);
            patch[flag] = true;
            var accepted = batch ? BatchCall("set_region", patch) : Call("set_region", patch);
            Assert.IsTrue(accepted.Value<bool>("success"), accepted.ToString());
            Assert.AreEqual(.3f, data.GetHeights(shared ? 2 : 32, 2, 1, 1)[0, 0], .00002f);
            CollectionAssert.AreEqual(adjacent, neighborData.GetHeights(0, 0, 33, 33));
        }

        private static void AssertSameNativeAsset(UnityEngine.Object expected, UnityEngine.Object actual, string context)
        {
            Assert.IsTrue(expected != null && actual != null, context + ": both native assets must exist.");
            Assert.IsTrue(expected == actual, context + ": Unity native object equality must hold.");
            Assert.AreEqual(expected.GetInstanceIDCompat(), actual.GetInstanceIDCompat(), context + ": native instance identity must be preserved.");
            Assert.IsTrue(
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(expected, out string expectedGuid, out long expectedLocalId),
                context + ": expected asset must be persistent."
            );
            Assert.IsTrue(
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(actual, out string actualGuid, out long actualLocalId),
                context + ": actual asset must be persistent."
            );
            Assert.AreEqual(expectedGuid, actualGuid, context + ": asset GUID must be preserved.");
            Assert.AreEqual(expectedLocalId, actualLocalId, context + ": local file ID must be preserved.");
        }

        [Test]
        public void IntegerHeightEndpointsLeaveCleanUndoAndNeighboringChangePersists()
        {
            data.SetHeights(
                2,
                2,
                new float[,]
                {
                    { 0f, 1f },
                }
            );
            EditorUtility.SetDirty(data);
            AssetDatabase.SaveAssetIfDirty(data);
            Assert.IsFalse(EditorUtility.IsDirty(data));

            var patch = Guard("get_region", Region("heights", width: 2, height: 1));
            patch["values"] = new JArray { new JArray(0, 1) };
            int originalUndoGroup = Undo.GetCurrentGroup();
            int originalDirtyCount = EditorUtility.GetDirtyCount(data);
            JObject unchanged = Call("set_region", patch);
            Assert.IsTrue(unchanged.Value<bool>("success"), unchanged.ToString());
            Assert.AreEqual("Terrain unchanged", unchanged.Value<string>("message"));
            Assert.IsFalse(unchanged["data"].Value<bool>("undo_registered"));
            Assert.AreEqual(originalUndoGroup, Undo.GetCurrentGroup());
            Assert.AreEqual(originalDirtyCount, EditorUtility.GetDirtyCount(data));
            Assert.IsFalse(EditorUtility.IsDirty(data));

            patch["values"][0][1] = 0.75;
            JObject changed = Call("set_region", patch);
            Assert.IsTrue(changed.Value<bool>("success"), changed.ToString());
            Assert.IsTrue(changed["data"].Value<bool>("undo_registered"));
            string path = AssetDatabase.GetAssetPath(data);
            AssetDatabase.SaveAssetIfDirty(data);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            float[,] retained = AssetDatabase.LoadAssetAtPath<TerrainData>(path).GetHeights(2, 2, 2, 1);
            Assert.AreEqual(0f, retained[0, 0]);
            Assert.AreEqual(.75f, retained[0, 1], .00002f);
        }

        [Test]
        public void HeightPatchPreservesOutsideNeighborsLayersGuidAndNativeUndo()
        {
            float[,] before = data.GetHeights(0, 0, 33, 33);
            float[,] adjacent = neighborData.GetHeights(0, 0, 33, 33);
            TerrainLayer[] layers = data.terrainLayers;
            JObject patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.4f);
            JObject result = Call("set_region", patch);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            float[,] after = data.GetHeights(0, 0, 33, 33);
            for (int y = 0; y < 33; y++)
            for (int x = 0; x < 33; x++)
                Assert.AreEqual(x >= 2 && x < 4 && y >= 2 && y < 4 ? .4f : before[y, x], after[y, x], 0.00002f, "Height at " + x + "," + y);
            CollectionAssert.AreEqual(adjacent, neighborData.GetHeights(0, 0, 33, 33));
            CollectionAssert.AreEqual(layers, data.terrainLayers);
            AssertSameNativeAsset(data, terrain.terrainData, "Height patch TerrainData");
            Assert.AreEqual(dataGuid, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(data)));
            Assert.IsTrue(result["data"].Value<bool>("undo_registered"), result.ToString());
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            CollectionAssert.AreEqual(before, data.GetHeights(0, 0, 33, 33), "Native Undo must restore the real heightmap.");
        }

        [Test]
        public void SingleHoleFillRequiresTheMatchingCellReadAndPreservesEveryOtherCell()
        {
            data.SetHoles(
                5,
                7,
                new bool[,]
                {
                    { false, false },
                }
            );
            int size = data.holesResolution;
            var expected = data.GetHoles(0, 0, size, size);
            JObject wide = Read("get_region", Region("holes", 5, 7, 2, 1));
            Assert.AreEqual("surface", (string)wide["value_semantics"]["true"]);
            Assert.AreEqual("hole", (string)wide["value_semantics"]["false"]);
            Assert.IsFalse((bool)wide["values"][0][1]);

            JObject cell = Region("holes", 5, 7, 1, 1);
            JObject observed = Read("get_region", cell);
            cell["expected_data_guid"] = observed["data_guid"];
            cell["expected_revision"] = wide["revision"];
            cell["values"] = new JArray { new JArray(true) };
            Assert.AreEqual("stale_terrain_revision", (string)Call("set_region", cell)["code"]);
            CollectionAssert.AreEqual(expected, data.GetHoles(0, 0, size, size));

            cell["expected_revision"] = observed["revision"];
            Assert.IsTrue((bool)Read("set_region", cell)["values"][0][0]);
            expected[7, 5] = true;
            CollectionAssert.AreEqual(expected, data.GetHoles(0, 0, size, size));
        }

        [Test]
        public void SplatHolesAndDetailPatchesPreserveOutsideData()
        {
            var splat = Guard("get_region", Region("alphamaps"));
            splat["values"] = new JArray(new JArray(new JArray(0, 1), new JArray(0, 1)), new JArray(new JArray(0, 1), new JArray(0, 1)));
            JObject alphaResult = Call("set_region", splat);
            Assert.IsTrue(alphaResult.Value<bool>("success"), alphaResult.ToString());
            var weights = data.GetAlphamaps(0, 0, 16, 16);
            for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
                Assert.AreEqual(x >= 2 && x < 4 && y >= 2 && y < 4 ? 1 : 0, weights[y, x, 1], .005f);
            var hole = Guard("get_region", Region("holes"));
            hole["values"] = new JArray(new JArray(false, false), new JArray(false, false));
            JObject holesResult = Call("set_region", hole);
            Assert.IsTrue(holesResult.Value<bool>("success"), holesResult.ToString());
            bool[,] holes = data.GetHoles(0, 0, 32, 32);
            for (int y = 0; y < 32; y++)
            for (int x = 0; x < 32; x++)
                Assert.AreEqual(!(x >= 2 && x < 4 && y >= 2 && y < 4), holes[y, x]);
            var detailArgs = Region("details");
            detailArgs["detail_layer"] = 0;
            var detail = Guard("get_region", detailArgs);
            detail["values"] = new JArray(new JArray(2, 2), new JArray(2, 2));
            JObject detailResult = Call("set_region", detail);
            Assert.IsTrue(detailResult.Value<bool>("success"), detailResult.ToString());
            int[,] map = data.GetDetailLayer(0, 0, 32, 32, 0);
            for (int y = 0; y < 32; y++)
            for (int x = 0; x < 32; x++)
                Assert.AreEqual(x >= 2 && x < 4 && y >= 2 && y < 4 ? 2 : 0, map[y, x]);
            Assert.AreSame(first, data.terrainLayers[0]);
            Assert.AreSame(second, data.terrainLayers[1]);
        }

        [TestCase("success")]
        [TestCase("failure")]
        [TestCase("cancelled")]
        public void TerrainAndFollowingComponentEditHaveSeparateNativeUndo(string outcome)
        {
            var collider = neighbor.gameObject.AddComponent<BoxCollider>();
            Vector3 originalSize = collider.size;
            float[,] before = data.GetHeights(0, 0, 33, 33);
            var patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.4f);
            using (var cancelled = new CancellationTokenSource())
            {
                if (outcome != "success")
                    Stage(value =>
                    {
                        // A conflicting native cell survives compensation, so both Undo steps have observable work.
                        value.SetHeights(
                            2,
                            2,
                            new[,]
                            {
                                { .8f },
                            }
                        );
                        if (outcome == "cancelled")
                            cancelled.Cancel();
                        else
                            throw new InvalidOperationException("Owned fixture fails after a conflicting native write.");
                    });
                JObject result = Call("set_region", patch, cancelled.Token);
                Assert.AreEqual(outcome == "success", result.Value<bool>("success"), result.ToString());
                if (outcome != "success")
                    Assert.AreEqual(outcome == "cancelled" ? "terrain_cancelled" : "terrain_edit_failed", result.Value<string>("code"));
                float[,] terrainAfter = data.GetHeights(0, 0, 33, 33);
                Assert.AreEqual(outcome == "success" ? .4f : .8f, terrainAfter[2, 2], .00002f);

                // Keep both commands in one synchronous Editor turn: no event boundary advances the group for us.
                SetColliderSize(collider);
                Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                Assert.AreEqual(originalSize, collider.size, "The first Undo must restore only the following component edit.");
                CollectionAssert.AreEqual(terrainAfter, data.GetHeights(0, 0, 33, 33), "The first Undo must preserve the Terrain result.");
                Undo.PerformUndo();
                CollectionAssert.AreEqual(before, data.GetHeights(0, 0, 33, 33), "The second Undo must restore Terrain independently.");
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TerrainDoesNotCollapseAGroupOpenedByAnotherWriter(bool fail)
        {
            var collider = neighbor.gameObject.AddComponent<BoxCollider>();
            Vector3 originalSize = collider.size;
            float[,] before = data.GetHeights(0, 0, 33, 33);
            var patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.4f);
            int foreignGroup = -1;
            Stage(value =>
            {
                Undo.IncrementCurrentGroup();
                foreignGroup = Undo.GetCurrentGroup();
                SetColliderSize(collider);
                if (fail)
                {
                    value.SetHeights(
                        2,
                        2,
                        new[,]
                        {
                            { .8f },
                        }
                    );
                    throw new InvalidOperationException("Owned fixture opens a separate writer group before failing.");
                }
            });
            JObject result = Call("set_region", patch);
            Assert.AreEqual(!fail, result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(foreignGroup, Undo.GetCurrentGroup(), "Terrain must leave another writer's current group intact.");
            float[,] terrainAfter = data.GetHeights(0, 0, 33, 33);
            Assert.AreEqual(fail ? .8f : .4f, terrainAfter[2, 2], .00002f);
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.AreEqual(originalSize, collider.size);
            CollectionAssert.AreEqual(terrainAfter, data.GetHeights(0, 0, 33, 33), "Another writer's Undo must not include Terrain.");
            Undo.PerformUndo();
            CollectionAssert.AreEqual(before, data.GetHeights(0, 0, 33, 33));
        }

        private static void SetColliderSize(BoxCollider collider)
        {
            JObject response = JObject.FromObject(
                MCPForUnity.Editor.Tools.ManageComponents.HandleCommand(
                    new JObject
                    {
                        ["action"] = "set_property",
                        ["target"] = collider.gameObject.GetInstanceIDCompat().ToString(),
                        ["search_method"] = "by_id",
                        ["component_type"] = "BoxCollider",
                        ["property"] = "size",
                        ["value"] = new JArray(2f, 3f, 4f),
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(new Vector3(2, 3, 4), collider.size);
        }

        [Test]
        public void IndexedTreeAndLayerEditsPreserveOtherInstancesAndSplatWeights()
        {
            TreeInstance before = data.GetTreeInstance(0);
            var trees = Guard("get_trees", new JObject { ["indices"] = new JArray(1) });
            trees["values"] = new JArray(new JObject { ["width_scale"] = 2f, ["rotation"] = .5f });
            JObject treeResult = Call("set_trees", trees);
            Assert.IsTrue(treeResult.Value<bool>("success"), treeResult.ToString());
            Assert.AreEqual(2, data.GetTreeInstance(1).widthScale);
            Assert.AreEqual(.5f, data.GetTreeInstance(1).rotation);
            Assert.AreEqual(before.position, data.GetTreeInstance(0).position);
            Assert.AreEqual(before.widthScale, data.GetTreeInstance(0).widthScale);
            Assert.AreEqual(0, data.GetTreeInstance(1).prototypeIndex);
            float[,,] weights = data.GetAlphamaps(0, 0, 16, 16);
            var layer = Guard("get_layer", new JObject { ["index"] = 1 });
            layer["layer_path"] = AssetDatabase.GetAssetPath(replacement);
            layer["layer_guid"] = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(replacement));
            JObject layerResult = Call("set_layer", layer);
            Assert.IsTrue(layerResult.Value<bool>("success"), layerResult.ToString());
            Assert.AreSame(first, data.terrainLayers[0]);
            Assert.AreSame(replacement, data.terrainLayers[1]);
            CollectionAssert.AreEqual(weights, data.GetAlphamaps(0, 0, 16, 16), "Layer replacement must preserve all splat weights.");
            Assert.AreEqual(dataGuid, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(data)));
        }

        [Test]
        public void LayerSubassetRoundTripsAndCancellationRestoresTheObservedLocalFileId()
        {
            string path = root + "/SharedLayers.asset";
            var mainLayer = new TerrainLayer { name = "MainLayer" };
            var subLayer = new TerrainLayer { name = "SubLayer" };
            AssetDatabase.CreateAsset(mainLayer, path);
            AssetDatabase.AddObjectToAsset(subLayer, path);
            AssetDatabase.SaveAssetIfDirty(mainLayer);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            var layers = AssetDatabase.LoadAllAssetsAtPath(path).OfType<TerrainLayer>().ToArray();
            Assert.AreEqual(2, layers.Length);
            subLayer = layers.Single(layer => layer.name == "SubLayer");

            var slot = new JObject { ["index"] = 1 };
            data.terrainLayers = new[] { first, subLayer };
            var observed = (JObject)Read("get_layer", slot)["values"];
            data.terrainLayers = new[] { first, second };
            var replace = Guard("get_layer", slot);
            replace["layer_path"] = observed["path"];
            replace["layer_guid"] = observed["guid"];
            int originalUndoGroup = Undo.GetCurrentGroup();
            JObject ambiguous = Call("set_layer", replace);
            Assert.AreEqual("terrain_layer_identity_ambiguous", ambiguous.Value<string>("code"), ambiguous.ToString());
            Assert.AreEqual(originalUndoGroup, Undo.GetCurrentGroup());
            AssertSameNativeAsset(second, data.terrainLayers[1], "Ambiguous reference preserves the original layer");

            replace["layer_local_id"] = observed["local_id"];
            JObject updated = Read("set_layer", replace);
            Assert.AreEqual(observed.Value<string>("local_id"), updated["values"].Value<string>("local_id"));
            AssertSameNativeAsset(subLayer, data.terrainLayers[1], "Explicit local ID selects the subasset");

            float[,,] weights = data.GetAlphamaps(0, 0, 16, 16);
            var cancelEdit = Guard("get_layer", slot);
            string replacementPath = AssetDatabase.GetAssetPath(replacement);
            cancelEdit["layer_path"] = replacementPath;
            cancelEdit["layer_guid"] = AssetDatabase.AssetPathToGUID(replacementPath);
            using var cancelled = new CancellationTokenSource();
            Stage(_ => cancelled.Cancel());
            JObject failure = Call("set_layer", cancelEdit, cancelled.Token);
            Assert.AreEqual("terrain_cancelled", failure.Value<string>("code"), failure.ToString());
            Assert.AreEqual("restored_verified_values", failure["data"]["recovery"].Value<string>("state"), failure.ToString());
            Assert.AreEqual(1, failure["data"]["recovery"].Value<int>("restored_cells"));
            AssertSameNativeAsset(subLayer, data.terrainLayers[1], "Cancellation restores the original subasset");
            CollectionAssert.AreEqual(weights, data.GetAlphamaps(0, 0, 16, 16));
        }

        [Test]
        public void TreePositionEditPreservesUnselectedInstanceAndSupportsNativeUndo()
        {
            TreeInstance[] before = data.treeInstances;
            var trees = Guard("get_trees", new JObject { ["indices"] = new JArray(1) });
            trees["values"] = new JArray(new JObject { ["position"] = new JArray(.6f, .65f, .7f), ["width_scale"] = 2f });
            JObject result = Call("set_trees", trees);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(new Vector3(.6f, .65f, .7f), data.GetTreeInstance(1).position, "Authored height must not snap to the heightmap.");
            Assert.AreEqual(2f, data.GetTreeInstance(1).widthScale);
            Assert.AreEqual(before[1].prototypeIndex, data.GetTreeInstance(1).prototypeIndex);
            Assert.AreEqual(before[0], data.GetTreeInstance(0), "Every field of an unselected tree must remain unchanged.");
            Assert.AreEqual(dataGuid, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(data)));
            Assert.IsTrue(EditorUtility.IsDirty(data));
            Assert.IsTrue(result["data"].Value<bool>("undo_registered"), result.ToString());
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            CollectionAssert.AreEqual(before, data.treeInstances, "Native Undo must restore tree positions and the rest of the array.");
        }

        [TestCase("cancelled")]
        [TestCase("failed")]
        [TestCase("external")]
        public void TreePositionFailureRestoresOwnedFieldsAndPreservesExternalChanges(string outcome)
        {
            TreeInstance[] before = data.treeInstances;
            var trees = Guard("get_trees", new JObject { ["indices"] = new JArray(1) });
            trees["values"] = new JArray(new JObject { ["position"] = new JArray(.6f, .65f, .7f), ["width_scale"] = 2f });
            using var cancelled = new CancellationTokenSource();
            Stage(value =>
            {
                if (outcome == "cancelled")
                {
                    cancelled.Cancel();
                    return;
                }
                if (outcome == "external")
                {
                    TreeInstance[] external = value.treeInstances;
                    external[1].position = new Vector3(.3f, .4f, .5f);
                    external[0].heightScale = 3f;
                    value.SetTreeInstances(external, false);
                }
                throw new InvalidOperationException("Owned fixture fails after verified tree position authoring.");
            });
            JObject result = Call("set_trees", trees, cancelled.Token);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(outcome == "cancelled" ? "terrain_cancelled" : "terrain_edit_failed", result.Value<string>("code"));
            Assert.AreEqual(outcome == "external" ? 1 : 2, result["data"]["recovery"].Value<int>("restored_cells"), result.ToString());
            Assert.AreEqual(outcome == "external" ? 1 : 0, result["data"]["recovery"].Value<int>("conflicted_cells"), result.ToString());
            Assert.IsTrue(result["data"].Value<bool>("undo_registered"), result.ToString());
            if (outcome == "external")
            {
                before[1].position = new Vector3(.3f, .4f, .5f);
                before[0].heightScale = 3f;
            }
            CollectionAssert.AreEqual(before, data.treeInstances, "Recovery restores only verified owned fields and preserves unselected external edits.");
        }

        [Test]
        public void TreePositionBatchUsesRequestedIndexOrderAndPreservesUnselectedInstance()
        {
            TreeInstance extra = data.GetTreeInstance(0);
            extra.position = new Vector3(.9f, .2f, .3f);
            data.SetTreeInstances(data.treeInstances.Concat(new[] { extra }).ToArray(), false);
            TreeInstance[] before = data.treeInstances;
            var trees = Guard("get_trees", new JObject { ["indices"] = new JArray(1, 0) });
            trees["values"] = new JArray(
                new JObject { ["position"] = new JArray(.6f, .65f, .7f), ["width_scale"] = 2f },
                new JObject { ["position"] = new JArray(.1f, .3f, .4f), ["rotation"] = .5f }
            );
            JObject result = Call("set_trees", trees);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(new Vector3(.6f, .65f, .7f), data.GetTreeInstance(1).position);
            Assert.AreEqual(2f, data.GetTreeInstance(1).widthScale);
            Assert.AreEqual(new Vector3(.1f, .3f, .4f), data.GetTreeInstance(0).position);
            Assert.AreEqual(.5f, data.GetTreeInstance(0).rotation);
            Assert.AreEqual(before[2], data.GetTreeInstance(2));
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            CollectionAssert.AreEqual(before, data.treeInstances);
        }

        [Test]
        public void BoundaryAcknowledgementNeverChangesAdjacentTerrain()
        {
            var args = Region("heights", 32, 2, 1, 1);
            var patch = Guard("get_region", args);
            patch["values"] = new JArray { new JArray(.7f) };
            var denied = Call("set_region", patch);
            Assert.IsFalse(denied.Value<bool>("success"), denied.ToString());
            Assert.AreEqual("terrain_boundary_ack_required", denied.Value<string>("code"));
            var before = neighborData.GetHeights(0, 0, 33, 33);
            patch["allow_boundary"] = true;
            var allowed = Call("set_region", patch);
            Assert.IsTrue(allowed.Value<bool>("success"), allowed.ToString());
            Assert.IsTrue(allowed["data"].Value<bool>("boundary_touched"), allowed.ToString());
            CollectionAssert.AreEqual(before, neighborData.GetHeights(0, 0, 33, 33));
            Assert.IsTrue(neighbor == terrain.rightNeighbor, "The connected neighbor native object must be preserved.");
            Assert.AreEqual(
                neighbor.GetInstanceIDCompat(),
                terrain.rightNeighbor.GetInstanceIDCompat(),
                "The connected neighbor instance ID must be preserved."
            );
            AssertSameNativeAsset(neighborData, terrain.rightNeighbor.terrainData, "Adjacent TerrainData");
        }

        [Test]
        public void SharedTerrainDataRequiresExplicitAcknowledgement()
        {
            Terrain shared = CreateTerrain(data, new Vector3(0, 0, 64));
            var patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.3f);
            JObject denied = Call("set_region", patch);
            Assert.IsFalse(denied.Value<bool>("success"), denied.ToString());
            Assert.AreEqual("terrain_shared_data_ack_required", denied.Value<string>("code"));
            patch["allow_shared_data"] = true;
            JObject allowed = Call("set_region", patch);
            Assert.IsTrue(allowed.Value<bool>("success"), allowed.ToString());
            AssertSameNativeAsset(data, shared.terrainData, "Shared TerrainData");
            Assert.AreEqual(.3f, shared.terrainData.GetHeights(2, 2, 1, 1)[0, 0], .00002f);
        }

        [Test]
        public void InvalidShapeIdentityRevisionAndIndicesRefuseBeforeWrites()
        {
            var patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.5f);
            var before = data.GetHeights(0, 0, 33, 33);
            JObject invalid = (JObject)patch.DeepClone();
            invalid["values"] = new JArray(new JArray(.2f));
            Assert.IsFalse(Call("set_region", invalid).Value<bool>("success"));
            invalid = (JObject)patch.DeepClone();
            invalid["expected_data_guid"] = new string('0', 32);
            Assert.IsFalse(Call("set_region", invalid).Value<bool>("success"));
            Assert.IsFalse(Call("get_trees", new JObject { ["indices"] = new JArray(2) }).Value<bool>("success"));
            CollectionAssert.AreEqual(before, data.GetHeights(0, 0, 33, 33));
            data.SetHeights(
                2,
                2,
                new[,]
                {
                    { .8f },
                }
            );
            float[,] external = data.GetHeights(0, 0, 33, 33);
            JObject stale = Call("set_region", patch);
            Assert.IsFalse(stale.Value<bool>("success"), stale.ToString());
            Assert.AreEqual("stale_terrain_revision", stale.Value<string>("code"));
            CollectionAssert.AreEqual(external, data.GetHeights(0, 0, 33, 33));
        }

        private static void Stage(Action<TerrainData> callback)
        {
            Type type = Type.GetType("MCPForUnity.Editor.Tools.Terrain.TerrainEdit, MCPForUnity.Editor");
            Assert.IsNotNull(type, "The conditional recovery implementation is required.");
            FieldInfo field = type.GetField("AfterWriteForTests", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "A narrow after-verified-write fault seam is required for causal recovery coverage.");
            field.SetValue(null, callback);
        }

        [Test]
        public void CancellationBeforeWriteAndAfterVerifiedWritePreservesOriginal()
        {
            var patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.4f);
            float[,] before = data.GetHeights(0, 0, 33, 33);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                JObject early = Call("set_region", patch, cancelled.Token);
                Assert.IsFalse(early.Value<bool>("success"), early.ToString());
                Assert.AreEqual("terrain_cancelled", early.Value<string>("code"));
            }
            using (var cancelled = new CancellationTokenSource())
            {
                Stage(_ => cancelled.Cancel());
                JObject late = Call("set_region", patch, cancelled.Token);
                Assert.IsFalse(late.Value<bool>("success"), late.ToString());
                Assert.AreEqual("terrain_cancelled", late.Value<string>("code"));
                Assert.AreEqual(4, late["data"]["recovery"].Value<int>("restored_cells"), late.ToString());
            }
            CollectionAssert.AreEqual(before, data.GetHeights(0, 0, 33, 33));
        }

        [Test]
        public void ConditionalRecoveryRestoresOwnedCellsAndPreservesExternalWriter()
        {
            var patch = Guard("get_region", Region("heights"));
            patch["values"] = Grid(.4f);
            float original = data.GetHeights(2, 2, 1, 1)[0, 0];
            Stage(value =>
            {
                value.SetHeights(
                    2,
                    2,
                    new[,]
                    {
                        { .8f },
                    }
                );
                throw new InvalidOperationException("Owned fixture injects a failure after native readback.");
            });
            JObject response = Call("set_region", patch);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(3, response["data"]["recovery"].Value<int>("restored_cells"), response.ToString());
            Assert.AreEqual(1, response["data"]["recovery"].Value<int>("conflicted_cells"), response.ToString());
            Assert.AreEqual(.8f, data.GetHeights(2, 2, 1, 1)[0, 0], .00002f);
            Assert.AreEqual(original, data.GetHeights(3, 2, 1, 1)[0, 0]);
            Assert.AreEqual(original, data.GetHeights(2, 3, 1, 1)[0, 0]);
            Assert.AreEqual(original, data.GetHeights(3, 3, 1, 1)[0, 0]);
        }
    }
}
