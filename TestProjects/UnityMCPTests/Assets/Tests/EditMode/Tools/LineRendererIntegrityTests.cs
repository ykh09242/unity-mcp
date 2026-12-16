using System;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Vfx;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnityTests.Editor.Tools
{
    public class LineRendererIntegrityTests
    {
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private GameObject root;
        private LineRenderer line;
        private Material material;
        private UnityEngine.Object[] previousSelection;
        private UnityEngine.Object previousActiveObject;
        private readonly Vector3[] originalPositions = { new Vector3(1, 2, 3), new Vector3(4, 5, 6) };
        private const int PointLimit = 65536;

        [OneTimeSetUp]
        public void OneTimeSetUp() => sceneFixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void OneTimeTearDown() => sceneFixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            material = null;
            previousSelection = Selection.objects;
            previousActiveObject = Selection.activeObject;
            sceneFixture.Create("McpLineIntegrity_", Guid.NewGuid().ToString("N"));
            root = new GameObject("__McpLineIntegrity_" + Guid.NewGuid().ToString("N"));
            line = root.AddComponent<LineRenderer>();
            line.sharedMaterial = null;
            line.positionCount = originalPositions.Length;
            line.SetPositions(originalPositions);
            line.startWidth = 2;
            line.endWidth = 4;
            line.loop = false;
        }

        [TearDown]
        public void TearDown()
        {
            if (root != null)
                UnityEngine.Object.DestroyImmediate(root);
            if (material != null)
                UnityEngine.Object.DestroyImmediate(material);
            sceneFixture.Close();
            Selection.objects = previousSelection;
            Selection.activeObject = previousActiveObject;
        }

        [TestCase("{color:[1,'bad',0,1]}", false)]
        [TestCase("{startColor:[1,0,0,1],endColor:[0,'bad',0,1]}", false)]
        [TestCase("{startColor:[1,0,0,1],endColor:[0,'bad',0,1]}", true)]
        [TestCase("{color:[1,0,0,1],gradient:{colorKeys:[{color:[0,'bad',0,1],time:0}]}}", false)]
        public void InvalidColorPreservesColorsMaterialAndDirtyCount(string json, bool existingMaterial)
        {
            if (existingMaterial)
                AssignUsableMaterial();
            sceneFixture.ClearDirtiness();
            Color start = line.startColor;
            Color end = line.endColor;
            GradientColorKey[] colors = line.colorGradient.colorKeys;
            GradientAlphaKey[] alphas = line.colorGradient.alphaKeys;
            int dirty = EditorUtility.GetDirtyCount(line);
            JObject response = Call("line_set_color", JObject.Parse(json));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(start, line.startColor);
            Assert.AreEqual(end, line.endColor);
            CollectionAssert.AreEqual(colors, line.colorGradient.colorKeys);
            CollectionAssert.AreEqual(alphas, line.colorGradient.alphaKeys);
            Assert.AreSame(material, line.sharedMaterial);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(line));
            Assert.IsFalse(SceneManager.GetActiveScene().isDirty);
        }

        [Test]
        public void ValidColorKeepsOverrideOrderAndMaterialIdentity()
        {
            AssignUsableMaterial();
            JObject response = Call("line_set_color", JObject.Parse("{color:[1,0,0,0.5],startColor:[0,'1',0,1],endColor:[0,0,1,0]}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(Color.green, line.startColor);
            Assert.AreEqual(new Color(0, 0, 1, 0), line.endColor);
            Assert.AreEqual("Updated: color, startColor, endColor", response.Value<string>("message"));
            Assert.AreSame(material, line.sharedMaterial);
            response = Call("line_set_color", JObject.Parse("{color:[0,1,0,1],gradient:{startColor:[0,0,1,1],endColor:[1,0,0,0]}}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(Color.blue, line.startColor);
            Assert.AreEqual(new Color(1, 0, 0, 0), line.endColor);
            Assert.IsTrue(Call("line_set_color", JObject.Parse("{color:null}")).Value<bool>("success"));
            Assert.AreEqual(Color.white, line.startColor);
            Assert.AreEqual(Color.white, line.endColor);
        }

        [TestCase("line_set_positions", "{}")]
        [TestCase("line_set_positions", "{positions:null}")]
        [TestCase("line_set_positions", "{positions:'bad'}")]
        [TestCase("line_set_positions", "{positions:[[7,8,9],[1,2]]}")]
        [TestCase("line_set_positions", "{positions:[[1,'bad',3]]}")]
        [TestCase("line_set_positions", "{positions:[null]}")]
        [TestCase("line_add_position", "{position:[1,2]}")]
        [TestCase("line_add_position", "{position:{x:1,y:2,z:'bad'}}")]
        [TestCase("line_set_position", "{index:0,position:'bad'}")]
        [TestCase("line_set_position", "{index:9,position:[1,2,3]}")]
        [TestCase("line_set_position", "{position:[1,2,3]}")]
        [TestCase("line_set_position", "{index:'bad',position:[1,2,3]}")]
        [TestCase("line_set_properties", "{positions:123,loop:true}")]
        [TestCase("line_set_properties", "{positions:[[7,8,9],[1]],materialPath:'Assets/__MissingLineMaterial.mat',loop:true}")]
        [TestCase("line_set_properties", "{positionCount:-1,loop:true}")]
        [TestCase("line_set_properties", "{positionCount:'bad'}")]
        [TestCase("line_set_properties", "{positions:[[9,9,9]],loop:'bad'}")]
        [TestCase("line_set_properties", "{positions:[[9,9,9]],loop:true,sortingOrder:'bad'}")]
        [TestCase("line_set_properties", "{positionCount:0,receiveShadows:false,renderingLayerMask:-1}")]
        [TestCase("line_set_width", "{width:3,endWidth:'bad'}")]
        [TestCase("line_set_width", "{startWidth:0,endWidth:-2,widthMultiplier:'bad'}")]
        [TestCase("line_set_width", "{width:'NaN'}")]
        [TestCase("line_set_width", "{width:'Infinity'}")]
        [TestCase("line_set_width", "{width:1e100}")]
        [TestCase("line_set_width", "{width:3,startWidth:'NaN'}")]
        [TestCase("line_set_width", "{width:3,endWidth:'-Infinity'}")]
        [TestCase("line_set_width", "{width:3,widthMultiplier:'Infinity'}")]
        [TestCase("line_create_circle", "{segments:0}")]
        [TestCase("line_create_circle", "{segments:-1}")]
        [TestCase("line_create_arc", "{segments:0}")]
        [TestCase("line_create_arc", "{segments:-1}")]
        [TestCase("line_create_arc", "{segments:2147483647}")]
        [TestCase("line_create_bezier", "{segments:0}")]
        [TestCase("line_create_bezier", "{segments:-1}")]
        [TestCase("line_create_bezier", "{segments:2147483647}")]
        [TestCase("line_create_line", "{start:[7,8,9],end:[10,11,12],width:3,endWidth:'bad'}")]
        [TestCase("line_create_circle", "{segments:4,width:3,endWidth:'bad'}")]
        [TestCase("line_create_arc", "{segments:4,width:3,endWidth:'bad'}")]
        [TestCase("line_create_bezier", "{segments:4,width:3,endWidth:'bad'}")]
        public void InvalidWritePreservesPositionsAndDoesNotAssignMaterial(string action, string properties)
        {
            int dirtyCount = EditorUtility.GetDirtyCount(line);
            var response = Call(action, JObject.Parse(properties));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsNull(line.sharedMaterial);
            CollectionAssert.AreEqual(originalPositions, Positions(line));
            Assert.AreEqual(2f, line.startWidth);
            Assert.AreEqual(4f, line.endWidth);
            Assert.IsFalse(line.loop);
            Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(line));
        }

        [Test]
        public void InvalidLateVectorPreservesExistingMaterial()
        {
            AssignUsableMaterial();
            var response = Call("line_set_positions", JObject.Parse("{positions:[[9,9,9],[1]]}"));
            Assert.IsFalse(response.Value<bool>("success"));
            Assert.AreSame(material, line.sharedMaterial);
            CollectionAssert.AreEqual(originalPositions, Positions(line));
        }

        [TestCase("line_create_circle", "segments", PointLimit + 1)]
        [TestCase("line_create_circle", "segments", int.MaxValue)]
        [TestCase("line_create_circle", "segments", int.MaxValue - 1)]
        [TestCase("line_create_arc", "segments", PointLimit)]
        [TestCase("line_create_arc", "segments", int.MaxValue)]
        [TestCase("line_create_arc", "segments", int.MaxValue - 1)]
        [TestCase("line_create_bezier", "segments", PointLimit)]
        [TestCase("line_create_bezier", "segments", int.MaxValue)]
        [TestCase("line_create_bezier", "segments", int.MaxValue - 1)]
        [TestCase("line_set_properties", "positionCount", PointLimit + 1)]
        [TestCase("line_set_properties", "positionCount", int.MaxValue)]
        [TestCase("line_set_properties", "positionCount", int.MaxValue - 1)]
        public void ExcessivePointWorkPreservesRendererAndScene(string action, string key, int count)
        {
            AssertRejectedPointWork(action, new JObject { [key] = count, ["loop"] = true });
        }

        [TestCase("line_set_positions", false)]
        [TestCase("line_set_positions", true)]
        [TestCase("line_set_properties", false)]
        [TestCase("line_set_properties", true)]
        public void OversizedPositionsAreRejectedBeforeParsingOrAssigningMaterial(string action, bool existingMaterial)
        {
            if (existingMaterial)
                AssignUsableMaterial();
            // Null entries also prove the budget is checked before traversing vectors.
            var positions = new JArray();
            for (int i = 0; i <= PointLimit; i++)
                positions.Add(JValue.CreateNull());
            AssertRejectedPointWork(action, new JObject { ["positions"] = positions, ["loop"] = true });
        }

        [TestCase("line_create_circle", PointLimit)]
        [TestCase("line_create_arc", PointLimit - 1)]
        [TestCase("line_create_bezier", PointLimit - 1)]
        [TestCase("line_set_properties", PointLimit)]
        public void PointBudgetAcceptsBoundary(string action, int count)
        {
            AssignUsableMaterial();
            string key = action == "line_set_properties" ? "positionCount" : "segments";
            JObject response = Call(action, new JObject { [key] = count });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(PointLimit, line.positionCount);
            Assert.AreSame(material, line.sharedMaterial);
        }

        [TestCase("line_set_positions")]
        [TestCase("line_set_properties")]
        public void BulkPositionsAcceptBoundary(string action)
        {
            AssignUsableMaterial();
            var positions = new JArray();
            for (int i = 0; i < PointLimit; i++)
                positions.Add(new JArray(i, 0, 0));
            JObject response = Call(action, new JObject { ["positions"] = positions });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(PointLimit, line.positionCount);
            Assert.AreEqual(new Vector3(PointLimit - 1, 0, 0), line.GetPosition(PointLimit - 1));
            Assert.AreSame(material, line.sharedMaterial);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AddAtPointBudgetPreservesRendererAndScene(bool existingMaterial)
        {
            if (existingMaterial)
                AssignUsableMaterial();
            line.positionCount = PointLimit;
            AssertRejectedPointWork("line_add_position", new JObject { ["position"] = new JArray(1, 2, 3) });
        }

        [TestCase(0, PointLimit, 10f)]
        [TestCase(PointLimit, 1, 20f)]
        public void ReadLargeAuthoredLineReturnsBoundedPositionsAndContinuation(int offset, int rows, float firstX)
        {
            line.positionCount = PointLimit + 1;
            line.SetPosition(0, new Vector3(10, 0, 0));
            line.SetPosition(PointLimit - 1, new Vector3(15, 0, 0));
            line.SetPosition(PointLimit, new Vector3(20, 0, 0));

            var result = Call("line_get_info", offset == 0 ? null : new JObject { ["position_offset"] = offset });

            Assert.IsTrue(result.Value<bool>("success"));
            var data = (JObject)result["data"];
            Assert.AreEqual(PointLimit + 1, data.Value<int>("positionCount"));
            Assert.AreEqual(offset, data.Value<int>("positionOffset"));
            Assert.AreEqual(offset == 0 ? PointLimit : (int?)null, data.Value<int?>("nextPositionOffset"));
            var page = (JArray)data["positions"];
            Assert.AreEqual(rows, page.Count);
            Assert.AreEqual(firstX, page[0].Value<float>("x"));
            Assert.AreEqual(offset == 0 ? 15f : 20f, page[rows - 1].Value<float>("x"));
        }

        [Test]
        public void AddAcceptsPointBudgetBoundary()
        {
            AssignUsableMaterial();
            line.positionCount = PointLimit - 1;
            Assert.IsTrue(Call("line_add_position", new JObject { ["position"] = new JArray(9, 8, 7) }).Value<bool>("success"));
            Assert.AreEqual(PointLimit, line.positionCount);
            Assert.AreEqual(new Vector3(9, 8, 7), line.GetPosition(PointLimit - 1));
            Assert.AreSame(material, line.sharedMaterial);
        }

        [TestCase("LineCreate", "CreateCircle", "segments")]
        [TestCase("LineCreate", "CreateArc", "segments")]
        [TestCase("LineCreate", "CreateBezier", "segments")]
        [TestCase("LineWrite", "SetProperties", "positionCount")]
        public void NativeBoundaryRejectsExcessiveCountsWithoutPublicValidation(string typeName, string methodName, string key)
        {
            var properties = new JObject
            {
                ["target"] = root.GetInstanceIDCompat(),
                ["searchMethod"] = "by_id",
                [key] = int.MaxValue - 1,
            };
            Type type = typeof(ManageVFX).Assembly.GetType("MCPForUnity.Editor.Tools.Vfx." + typeName);
            var method = type.GetMethod(methodName, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            AssertRejectedPointWork(null, properties, () => JObject.FromObject(method.Invoke(null, new object[] { properties })));
        }

        private void AssertRejectedPointWork(string action, JObject properties, Func<JObject> invoke = null)
        {
            Vector3[] before = Positions(line);
            Material beforeMaterial = line.sharedMaterial;
            sceneFixture.ClearDirtiness();
            int dirtyCount = EditorUtility.GetDirtyCount(line);
            JObject response = invoke != null ? invoke() : Call(action, properties);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("65536", response.Value<string>("message"));
            CollectionAssert.AreEqual(before, Positions(line));
            Assert.AreSame(beforeMaterial, line.sharedMaterial);
            Assert.IsFalse(line.loop);
            Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(line));
            Assert.IsFalse(SceneManager.GetActiveScene().isDirty);
        }

        [TestCase("line_set_positions")]
        [TestCase("line_set_properties")]
        public void EmptyPositionsClearsAndPreservesExistingMaterial(string action)
        {
            AssignUsableMaterial();
            var response = Call(action, JObject.Parse("{positions:[],positionCount:7,loop:false}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(0, line.positionCount);
            Assert.AreSame(material, line.sharedMaterial);
        }

        [Test]
        public void ValidVectorFormatsPreserveExtrasNumericStringsZeroAndNegativeCoordinates()
        {
            AssignUsableMaterial();
            Assert.IsTrue(Call("line_set_positions", JObject.Parse("{positions:[[0,'-2',3,99],{x:4,y:0,z:-6}]}")).Value<bool>("success"));
            CollectionAssert.AreEqual(new[] { new Vector3(0, -2, 3), new Vector3(4, 0, -6) }, Positions(line));
        }

        [TestCase("line_add_position", "{}")]
        [TestCase("line_add_position", "{position:null}")]
        [TestCase("line_set_position", "{index:'0'}")]
        [TestCase("line_set_position", "{index:0,position:null}")]
        public void OmittedOrNullSinglePositionRetainsZeroDefault(string action, string properties)
        {
            AssignUsableMaterial();
            Assert.IsTrue(Call(action, JObject.Parse(properties)).Value<bool>("success"));
            int index = action == "line_add_position" ? 2 : 0;
            Assert.AreEqual(action == "line_add_position" ? 3 : 2, line.positionCount);
            Assert.AreEqual(Vector3.zero, line.GetPosition(index));
        }

        [TestCase("{loop:false,useWorldSpace:false}")]
        [TestCase("{positions:null,positionCount:7}")]
        public void OmittedAndNullBulkPositionsRetainExistingPositions(string properties)
        {
            AssignUsableMaterial();
            Assert.IsTrue(Call("line_set_properties", JObject.Parse(properties)).Value<bool>("success"));
            CollectionAssert.AreEqual(originalPositions, Positions(line));
        }

        [Test]
        public void ValidWidthOverridesRetainZeroNegativeAndNumericStringValues()
        {
            AssignUsableMaterial();
            Assert.IsTrue(Call("line_set_width", JObject.Parse("{width:3,start_width:0,endWidth:'-2'}")).Value<bool>("success"));
            Assert.AreEqual(0f, line.startWidth);
            Assert.AreEqual(-2f, line.endWidth);
            Assert.IsTrue(Call("line_set_width", JObject.Parse("{width_multiplier:0,widthCurve:null}")).Value<bool>("success"));
            Assert.AreEqual(0f, line.widthMultiplier);
            Assert.IsNotNull(line.widthCurve);
            Assert.AreSame(material, line.sharedMaterial);
        }

        [Test]
        public void InvalidComponentIndexPreservesTheExistingLine()
        {
            Assert.IsFalse(Call("line_clear", JObject.Parse("{component_index:9}")).Value<bool>("success"));
            CollectionAssert.AreEqual(originalPositions, Positions(line));
            Assert.IsNull(line.sharedMaterial);
        }

        [TestCase("line_create_circle", "{center:[3e38,0,0],radius:3e38,segments:4}", false)]
        [TestCase("line_create_arc", "{center:[3e38,0,0],radius:3e38,segments:4}", false)]
        [TestCase("line_create_circle", "{center:[-3e38,0,0],radius:3e38,segments:4}", false)]
        [TestCase("line_create_arc", "{center:[-3e38,0,0],radius:3e38,segments:4}", false)]
        [TestCase("line_create_circle", "{center:[-3e38,0,0],radius:3e38,segments:4}", true)]
        [TestCase("line_create_arc", "{center:[-3e38,0,0],radius:3e38,segments:4}", true)]
        [TestCase("line_create_circle", "{center:[0,3e38,0],normal:[0,0,1],radius:3e38,segments:4}", false)]
        [TestCase("line_create_arc", "{center:[0,3e38,0],normal:[0,0,1],radius:3e38,segments:4}", false)]
        [TestCase("line_create_circle", "{center:[0,0,3e38],radius:3e38,segments:4}", false)]
        [TestCase("line_create_arc", "{center:[0,0,3e38],radius:3e38,segments:4}", false)]
        public void GeneratedNonfiniteShapePreservesRendererAndScene(string action, string properties, bool existingMaterial)
        {
            if (existingMaterial)
                AssignUsableMaterial();
            sceneFixture.ClearDirtiness();
            int dirtyCount = EditorUtility.GetDirtyCount(line);
            JObject response = Call(action, JObject.Parse(properties));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("must be finite", response.Value<string>("message"));
            CollectionAssert.AreEqual(originalPositions, Positions(line));
            Assert.AreSame(material, line.sharedMaterial);
            Assert.AreEqual(2f, line.startWidth);
            Assert.AreEqual(4f, line.endWidth);
            Assert.IsFalse(line.loop);
            Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(line));
            Assert.IsFalse(SceneManager.GetActiveScene().isDirty);
        }

        [TestCase("line_create_circle")]
        [TestCase("line_create_arc")]
        public void MissingShapeTargetKeepsPrecedenceOverInvalidScalar(string action)
        {
            UnityEngine.Object.DestroyImmediate(line);
            sceneFixture.ClearDirtiness();
            JObject response = Call(action, JObject.Parse("{radius:'Infinity'}"));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("LineRenderer not found", response.Value<string>("message"));
            Assert.IsNull(root.GetComponent<LineRenderer>());
            Assert.IsFalse(SceneManager.GetActiveScene().isDirty);
        }

        [Test]
        public void HugeFiniteArcAnglesRemainAcceptedWithFinitePoints()
        {
            AssignUsableMaterial();
            JObject response = Call("line_create_arc", JObject.Parse("{startAngle:-3e38,endAngle:3e38,segments:4}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(5, line.positionCount);
            foreach (Vector3 point in Positions(line))
            {
                Assert.IsFalse(float.IsNaN(point.x) || float.IsInfinity(point.x));
                Assert.IsFalse(float.IsNaN(point.y) || float.IsInfinity(point.y));
                Assert.IsFalse(float.IsNaN(point.z) || float.IsInfinity(point.z));
            }
            Assert.AreSame(material, line.sharedMaterial);
        }

        [TestCase("line_create_line", 2)]
        [TestCase("line_create_circle", 1)]
        [TestCase("line_create_arc", 2)]
        [TestCase("line_create_bezier", 2)]
        public void ValidShapeCreationPreservesOneSegmentAndAppearanceOverrides(string action, int count)
        {
            AssignUsableMaterial();
            var response = Call(
                action,
                JObject.Parse(
                    "{start:[7,8,9],end:[10,11,12],controlPoint1:[1,2,3],segments:1,width:3,startWidth:0,endWidth:'-2',color:[1,0,0,1],endColor:[0,1,0,0]}"
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(count, line.positionCount);
            Assert.AreEqual(0f, line.startWidth);
            Assert.AreEqual(-2f, line.endWidth);
            Assert.AreEqual(Color.red, line.startColor);
            Assert.AreEqual(new Color(0, 1, 0, 0), line.endColor);
            Assert.AreSame(material, line.sharedMaterial);
            foreach (Vector3 point in Positions(line))
            {
                Assert.IsFalse(float.IsNaN(point.x) || float.IsInfinity(point.x));
                Assert.IsFalse(float.IsNaN(point.y) || float.IsInfinity(point.y));
                Assert.IsFalse(float.IsNaN(point.z) || float.IsInfinity(point.z));
            }
            if (action == "line_create_bezier")
            {
                Assert.AreEqual(new Vector3(7, 8, 9), line.GetPosition(0));
                Assert.AreEqual(new Vector3(10, 11, 12), line.GetPosition(1));
            }
        }

        [TestCase("line_set_properties", "material")]
        [TestCase("line_set_material", "materialPath")]
        public void ExplicitMaterialMustResolveBeforeChangingOtherFields(string action, string selector)
        {
            string name = "McpVermilion" + System.Guid.NewGuid().ToString("N");
            string path = "Assets/QzDark" + name + ".mat";
            var owned = new Material(Shader.Find("Sprites/Default"));
            AssetDatabase.CreateAsset(owned, path);
            try
            {
                var saved = line.loop;
                var props = new JObject { [selector] = name };
                if (action.EndsWith("_properties"))
                    props["loop"] = true;
                var response = Call(action, props);
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains(path, response.ToString());
                Assert.IsNull(line.sharedMaterial);
                Assert.AreEqual(saved, line.loop);
                props[selector] = "QzDark" + name;
                response = Call(action, props);
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(path, AssetDatabase.GetAssetPath(line.sharedMaterial));
            }
            finally
            {
                AssetDatabase.DeleteAsset(path);
            }
        }

        private JObject Call(string action, JObject properties)
        {
            return JObject.FromObject(
                ManageVFX.HandleCommand(
                    new JObject
                    {
                        ["action"] = action,
                        ["target"] = root.GetInstanceIDCompat(),
                        ["searchMethod"] = "by_id",
                        ["properties"] = properties,
                    }
                )
            );
        }

        private void AssignUsableMaterial()
        {
            Shader shader = RenderPipelineUtility.ResolveShader("Standard");
            if (shader == null || !shader.isSupported)
                Assert.Ignore("An active-pipeline-compatible shader is required.");
            material = new Material(shader);
            if (RenderPipelineUtility.IsMaterialInvalidForActivePipeline(material, out string reason))
                Assert.Ignore("A usable material is required: " + reason);
            line.sharedMaterial = material;
        }

        private static Vector3[] Positions(LineRenderer renderer)
        {
            var positions = new Vector3[renderer.positionCount];
            renderer.GetPositions(positions);
            return positions;
        }
    }
}
