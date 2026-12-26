using System;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Vfx;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnityTests.Editor.Tools
{
    public class ParticleWriteIntegrityTests
    {
        private readonly PrefabTestSceneFixture sceneFixture = new PrefabTestSceneFixture();
        private Scene ownedScene;
        private GameObject root;
        private static readonly Pose InitialPose = new Pose(new Vector3(-1, 2, 3), new Quaternion(0, 1, 0, 0));
        private ParticleSystem particles;
        private ParticleSystem child;
        private ParticleSystemRenderer renderer;
        private Material material;
        private string assetRoot;
        private bool ownsAssetFolder;
        private UnityEngine.Object[] previousSelection;
        private UnityEngine.Object previousActiveObject;

        [TestCase("particle_set_main", "maxParticles", 50)]
        [TestCase("particle_set_emission", "rateOverTime", 10)]
        public void ModuleWritesObserveMaterialAfterAnySceneRepair(string action, string key, int value)
        {
            renderer.sharedMaterial = null;
            var response = Call(action, new JObject { [key] = value });
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var report = response["data"]["verification"];
            Assert.IsNotNull(renderer.sharedMaterial, "Scene writes should keep the ordinary default-material repair.");
            Assert.IsEmpty((JArray)report["findings"]);
            renderer.renderMode = ParticleSystemRenderMode.None;
            var hidden = Call(action, new JObject { [key] = value + 1 });
            Assert.IsEmpty((JArray)hidden["data"]["verification"]["findings"]);
            renderer.renderMode = ParticleSystemRenderMode.Billboard;
            AssignUsableMaterial();
            var repaired = Call(action, new JObject { [key] = value + 2 });
            Assert.IsEmpty((JArray)repaired["data"]["verification"]["findings"]);
        }

        [Test]
        public void MainWrite_ObservesExactSystemWithoutPlaying()
        {
            JObject result = Call("particle_set_main", new JObject { ["duration"] = 8, ["maxParticles"] = 42 });
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(result["data"]?["verification"], result.ToString());
            Assert.AreEqual(particles.GetInstanceIDCompat(), result["data"]["verification"].Value<int>("target_instance_id"));
            Assert.IsFalse(particles.isPlaying);
            Assert.IsFalse(child.isPlaying);
        }

        [Test]
        public void AmbiguousOrNestedSelectorsAreRefusedWithoutWriting()
        {
            var twin = new GameObject(root.name);
            var twinSystem = twin.AddComponent<ParticleSystem>();
            var twinMain = twinSystem.main;
            twinMain.duration = 5;
            var requests = new[]
            {
                new JObject
                {
                    ["action"] = "particle_set_main",
                    ["target"] = root.name,
                    ["properties"] = new JObject { ["duration"] = 9 },
                },
                new JObject
                {
                    ["action"] = "particle_set_main",
                    ["target"] = root.name,
                    ["searchMethod"] = "by_tga",
                    ["properties"] = new JObject { ["duration"] = 9 },
                },
                new JObject
                {
                    ["action"] = "particle_set_main",
                    ["properties"] = new JObject
                    {
                        ["target"] = root.GetInstanceIDCompat(),
                        ["search_method"] = "by_id",
                        ["duration"] = 9,
                    },
                },
            };

            foreach (var request in requests)
            {
                JObject result = JObject.FromObject(ManageVFX.HandleCommand(request));
                Assert.IsFalse(result.Value<bool>("success"), request + " => " + result);
                Assert.AreEqual(5f, particles.main.duration);
                Assert.AreEqual(5f, twinSystem.main.duration);
            }

            JObject exact = Call("particle_set_main", new JObject { ["duration"] = 9 });
            Assert.IsTrue(exact.Value<bool>("success"), exact.ToString());
            Assert.AreEqual(9f, particles.main.duration);
            Assert.AreEqual(5f, twinSystem.main.duration);
        }

        [Test]
        public void ComponentAddByDuplicateNameIsRefused()
        {
            var twin = new GameObject(root.name);
            JObject result = JObject.FromObject(
                MCPForUnity.Editor.Tools.ManageComponents.HandleCommand(
                    new JObject
                    {
                        ["action"] = "add",
                        ["target"] = root.name,
                        ["componentType"] = "BoxCollider",
                    }
                )
            );

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsNull(root.GetComponent<BoxCollider>());
            Assert.IsNull(twin.GetComponent<BoxCollider>());
        }

        [Test]
        public void FindMutationTargetRefusesAmbiguityAndUnknownMethods()
        {
            Assert.AreSame(root, GameObjectLookup.FindMutationTarget(root.GetInstanceIDCompat(), null));
            Assert.AreSame(root, GameObjectLookup.FindMutationTarget(root.name, "by_name"));
            Assert.IsNull(GameObjectLookup.FindMutationTarget("__McpMissing_" + Guid.NewGuid().ToString("N"), null));
            Assert.Throws<ArgumentException>(() => GameObjectLookup.FindMutationTarget(root.name, "by_tga"));
            Assert.IsNull(GameObjectLookup.FindMutationTarget(new JObject { ["find"] = "Assets/__McpMissing.prefab" }, null));
            var twin = new GameObject(root.name);
            Assert.Throws<ArgumentException>(() => GameObjectLookup.FindMutationTarget(root.name, null));
            Assert.IsNotNull(twin);
        }

        [OneTimeSetUp]
        public void OneTimeSetUp() => sceneFixture.PrepareRunnerBootstrap();

        [OneTimeTearDown]
        public void OneTimeTearDown() => sceneFixture.RestoreRunnerBootstrap();

        [SetUp]
        public void SetUp()
        {
            ownsAssetFolder = false;
            material = null;
            previousSelection = Selection.objects;
            previousActiveObject = Selection.activeObject;
            string suffix = Guid.NewGuid().ToString("N");
            ownedScene = sceneFixture.Create("McpParticleWriteIntegrity_", suffix);
            assetRoot = "Assets/__McpParticleWriteIntegrity_" + suffix;
            Assert.IsFalse(AssetDatabase.IsValidFolder(assetRoot));
            root = new GameObject("__McpParticleWriteIntegrity_" + suffix);
            particles = root.AddComponent<ParticleSystem>();
            renderer = root.GetComponent<ParticleSystemRenderer>();
            var childObject = new GameObject("Child");
            childObject.transform.SetParent(root.transform, false);
            child = childObject.AddComponent<ParticleSystem>();
            particles.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = particles.main;
            main.duration = 5;
            main.loop = true;
            main.prewarm = false;
            main.playOnAwake = false;
            main.startLifetime = 20;
            main.startSpeed = 6;
            main.maxParticles = 100;
            var childMain = child.main;
            childMain.playOnAwake = false;
            childMain.startLifetime = 20;
            var emission = particles.emission;
            emission.rateOverTime = 7;
            var size = particles.sizeOverLifetime;
            size.enabled = false;
            size.separateAxes = true;
            size.size = 2;
            var noise = particles.noise;
            noise.enabled = false;
            noise.frequency = 2;
            renderer.sharedMaterial = null;
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (root != null)
                    UnityEngine.Object.DestroyImmediate(root);
                if (material != null && !EditorUtility.IsPersistent(material))
                    UnityEngine.Object.DestroyImmediate(material);
                if (ownsAssetFolder)
                {
                    const string prefix = "Assets/__McpParticleWriteIntegrity_";
                    Assert.IsTrue(assetRoot.StartsWith(prefix, StringComparison.Ordinal));
                    Assert.AreEqual(32, assetRoot.Substring(prefix.Length).Length);
                    Assert.IsTrue(Guid.TryParseExact(assetRoot.Substring(prefix.Length), "N", out _));
                    Assert.IsTrue(AssetDatabase.DeleteAsset(assetRoot), "Only the successfully created fixture folder may be removed.");
                }
            }
            finally
            {
                sceneFixture.Close();
                Selection.objects = previousSelection;
                Selection.activeObject = previousActiveObject;
            }
        }

        [TestCase("{target:0,searchMethod:'by_id'}")]
        [TestCase("{target:-2147483648}")]
        [TestCase("{target:'__McpMissingParent__/__McpMissingParticle__'}")]
        [TestCase("{target:'__McpMissingParticle__',searchMethod:'by_path'}")]
        [TestCase("{target:{find:'0',method:'by_id'}}")]
        [TestCase("{target:{find:'__McpMissingParent__/__McpMissingParticle__',method:'by_path'}}")]
        public void CreateMissingExplicitIdentityDoesNotCreateRootOrDirtyScene(string json)
        {
            sceneFixture.ClearDirtiness();
            int rootCount = ownedScene.rootCount;
            string before = Snapshot();
            var request = JObject.Parse(json);
            request["action"] = "particle_create";
            request["properties"] = new JObject { ["position"] = new JArray(9, 8, 7), ["looping"] = false };

            JObject response = JObject.FromObject(ManageVFX.HandleCommand(request));

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(rootCount, ownedScene.rootCount);
            Assert.AreEqual(before, Snapshot());
            Assert.IsFalse(ownedScene.isDirty);
        }

        [Test]
        public void CreateByNameCreatesObjectAndUndoRedoRestoresConfiguredSystem()
        {
            string name = "__McpCreatedParticle_" + Guid.NewGuid().ToString("N");
            JObject response = JObject.FromObject(
                ManageVFX.HandleCommand(
                    new JObject
                    {
                        ["action"] = "particle_create",
                        ["target"] = name,
                        ["searchMethod"] = "by_name",
                        ["properties"] = new JObject
                        {
                            ["position"] = new JArray(9, 8, 7),
                            ["looping"] = false,
                            ["playOnAwake"] = false,
                        },
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(response.Value<bool>("createdGameObject"));
            Assert.IsTrue(response.Value<bool>("addedParticleSystem"));
            GameObject created = GameObject.Find(name);
            Assert.IsNotNull(created);
            Undo.PerformUndo();
            Assert.IsTrue(created == null);
            Undo.PerformRedo();
            created = GameObject.Find(name);
            Assert.IsNotNull(created);
            Assert.AreEqual(new Vector3(9, 8, 7), created.transform.position);
            Assert.IsFalse(created.GetComponent<ParticleSystem>().main.loop);
            Assert.IsFalse(created.GetComponent<ParticleSystem>().main.playOnAwake);
            Assert.IsNotNull(created.GetComponent<ParticleSystemRenderer>().sharedMaterial);
        }

        [Test]
        public void CreateByNameReusesInactiveNamesakeInsteadOfAddingRoot()
        {
            root.SetActive(false);
            int rootCount = ownedScene.rootCount;
            JObject response = JObject.FromObject(
                ManageVFX.HandleCommand(
                    new JObject
                    {
                        ["action"] = "particle_create",
                        ["target"] = root.name,
                        ["searchMethod"] = "by_name",
                        ["properties"] = new JObject { ["looping"] = false },
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response.Value<bool>("createdGameObject"));
            Assert.AreEqual(rootCount, ownedScene.rootCount);
            Assert.AreSame(particles, root.GetComponent<ParticleSystem>());
            Assert.IsFalse(particles.main.loop);
            Assert.IsFalse(root.activeSelf);
        }

        [Test]
        public void CreateExistingInactiveIdRecordsTransformSystemAndMaterialForUndoRedo()
        {
            root.SetActive(false);
            root.transform.SetPositionAndRotation(InitialPose.position, InitialPose.rotation);
            Vector3 scale = root.transform.localScale;
            int rootCount = ownedScene.rootCount;
            JObject response = Call(
                "particle_create",
                new JObject
                {
                    ["position"] = new JArray(9, 8, 7),
                    ["rotation"] = new JArray(10, 20, 30),
                    ["scale"] = new JArray(2, 3, 4),
                    ["looping"] = false,
                    ["playOnAwake"] = true,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response.Value<bool>("createdGameObject"));
            Assert.IsFalse(response.Value<bool>("addedParticleSystem"));
            Assert.AreEqual(rootCount, ownedScene.rootCount);
            Assert.AreSame(particles, root.GetComponent<ParticleSystem>());
            Material assigned = renderer.sharedMaterial;
            Assert.IsNotNull(assigned);

            Undo.PerformUndo();
            Assert.AreEqual(InitialPose.position, root.transform.position);
            Assert.AreEqual(InitialPose.rotation, root.transform.rotation);
            Assert.AreEqual(scale, root.transform.localScale);
            Assert.IsTrue(particles.main.loop);
            Assert.IsFalse(particles.main.playOnAwake);
            Assert.IsNull(renderer.sharedMaterial);
            Assert.IsFalse(root.activeSelf);

            Undo.PerformRedo();
            Assert.AreEqual(new Vector3(9, 8, 7), root.transform.position);
            Assert.That(Quaternion.Angle(Quaternion.Euler(10, 20, 30), root.transform.rotation), Is.LessThan(0.001f));
            Assert.AreEqual(new Vector3(2, 3, 4), root.transform.localScale);
            Assert.IsFalse(particles.main.loop);
            Assert.IsTrue(particles.main.playOnAwake);
            Assert.AreSame(assigned, renderer.sharedMaterial);
            Assert.IsFalse(root.activeSelf);
        }

        [Test]
        public void CreateExistingObjectAddsUndoableComponentsAndDirtiesOnlyOwnerScene()
        {
            var target = new GameObject("__McpParticleComponentTarget");
            target.transform.SetParent(root.transform, false);
            // Batch Edit Mode requires the first owned scene to be saved before additive creation.
            string folderGuid = AssetDatabase.CreateFolder("Assets", assetRoot.Substring("Assets/".Length));
            Assert.IsFalse(string.IsNullOrEmpty(folderGuid));
            ownsAssetFolder = true;
            Assert.IsTrue(
                EditorSceneManager.SaveScene(ownedScene, assetRoot + "/" + ownedScene.name + ".unity"),
                "Save the named fixture scene before opening the second scene."
            );
            Assert.IsFalse(ownedScene.isDirty);
            Scene unrelated = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            try
            {
                Assert.IsTrue(
                    EditorSceneManager.SaveScene(unrelated, assetRoot + "/Unrelated.unity"),
                    "Save the unrelated scene inside the owned fixture folder."
                );
                if (SceneManager.GetActiveScene() != unrelated)
                    Assert.IsTrue(SceneManager.SetActiveScene(unrelated), "The unrelated scene must become active.");
                Assert.AreEqual(unrelated, SceneManager.GetActiveScene());
                Assert.AreEqual(ownedScene, target.scene);
                Assert.IsFalse(unrelated.isDirty);
                JObject response = JObject.FromObject(
                    ManageVFX.HandleCommand(
                        new JObject
                        {
                            ["action"] = "particle_create",
                            ["target"] = target.GetInstanceIDCompat(),
                            ["searchMethod"] = "by_id",
                            ["properties"] = new JObject
                            {
                                ["position"] = new JArray(9, 8, 7),
                                ["looping"] = false,
                                ["playOnAwake"] = false,
                            },
                        }
                    )
                );
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.IsFalse(response.Value<bool>("createdGameObject"));
                Assert.IsTrue(response.Value<bool>("addedParticleSystem"), response.ToString());
                Assert.IsNotNull(target.GetComponent<ParticleSystem>());
                Assert.IsNotNull(target.GetComponent<ParticleSystemRenderer>());
                Assert.IsTrue(ownedScene.isDirty, "Creating the system must dirty its owning scene.");
                Assert.IsFalse(unrelated.isDirty);
                Assert.AreEqual(unrelated, SceneManager.GetActiveScene());

                Undo.PerformUndo();
                Assert.IsNotNull(target);
                Assert.IsNull(target.GetComponent<ParticleSystem>());
                Assert.IsNull(target.GetComponent<ParticleSystemRenderer>());
                Assert.AreEqual(Vector3.zero, target.transform.localPosition);

                Undo.PerformRedo();
                Assert.AreEqual(new Vector3(9, 8, 7), target.transform.position);
                Assert.IsNotNull(target.GetComponent<ParticleSystem>());
                Assert.IsFalse(target.GetComponent<ParticleSystem>().main.loop);
                Assert.IsFalse(target.GetComponent<ParticleSystem>().main.playOnAwake);
                Assert.IsNotNull(target.GetComponent<ParticleSystemRenderer>().sharedMaterial);
                Assert.IsFalse(unrelated.isDirty);
            }
            finally
            {
                SceneManager.SetActiveScene(ownedScene);
                if (unrelated.IsValid() && unrelated.isLoaded)
                    EditorSceneManager.CloseScene(unrelated, true);
            }
        }

        [TestCase("{position:[9,8,7],componentIndex:99,looping:false}")]
        [TestCase("{position:[9,8,7],rotation:[0,'bad',0]}")]
        [TestCase("{position:[9,8,7],rotation:[0,20,0],scale:[1,'bad',1]}")]
        [TestCase("{position:[9,8,7],playOnAwake:'bad'}")]
        [TestCase("{position:[9,8,7],playOnAwake:true,looping:'bad'}")]
        public void InvalidCreatePreservesExistingObjectComponentsAndTransforms(string json)
        {
            root.transform.SetPositionAndRotation(InitialPose.position, InitialPose.rotation);
            sceneFixture.ClearDirtiness();
            Vector3 scale = root.transform.localScale;
            string before = Snapshot();
            int dirty = EditorUtility.GetDirtyCount(root);
            int particleDirty = EditorUtility.GetDirtyCount(particles);
            int rendererDirty = EditorUtility.GetDirtyCount(renderer);
            JObject response = Call("particle_create", JObject.Parse(json));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreSame(particles, root.GetComponent<ParticleSystem>());
            Assert.AreSame(renderer, root.GetComponent<ParticleSystemRenderer>());
            Assert.AreEqual(InitialPose.position, root.transform.position);
            Assert.AreEqual(InitialPose.rotation, root.transform.rotation);
            Assert.AreEqual(scale, root.transform.localScale);
            Assert.AreEqual(before, Snapshot());
            Assert.IsNull(renderer.sharedMaterial);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(root));
            Assert.AreEqual(particleDirty, EditorUtility.GetDirtyCount(particles));
            Assert.AreEqual(rendererDirty, EditorUtility.GetDirtyCount(renderer));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [TestCase("{position:[9,8,7],looping:'bad'}")]
        [TestCase("{position:[9,8,7],rotation:[0,'bad',0]}")]
        public void InvalidCreateDoesNotAllocateNewObjectOrParticleComponent(string json)
        {
            sceneFixture.ClearDirtiness();
            string name = "McpRejectedParticle_" + Guid.NewGuid().ToString("N");
            int count = ownedScene.rootCount;
            JObject response = JObject.FromObject(
                ManageVFX.HandleCommand(
                    new JObject
                    {
                        ["action"] = "particle_create",
                        ["target"] = name,
                        ["properties"] = JObject.Parse(json),
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(count, ownedScene.rootCount);
            Assert.IsNull(GameObject.Find(name));
            Assert.IsFalse(ownedScene.isDirty);
            var empty = new GameObject(name);
            sceneFixture.ClearDirtiness();
            int dirty = EditorUtility.GetDirtyCount(empty);
            response = JObject.FromObject(
                ManageVFX.HandleCommand(
                    new JObject
                    {
                        ["action"] = "particle_create",
                        ["target"] = empty.GetInstanceIDCompat(),
                        ["searchMethod"] = "by_id",
                        ["properties"] = JObject.Parse(json),
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsNull(empty.GetComponent<ParticleSystem>());
            Assert.IsNull(empty.GetComponent<ParticleSystemRenderer>());
            Assert.AreEqual(Vector3.zero, empty.transform.position);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(empty));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [TestCase("particle_play", "{withChildren:'bad'}")]
        [TestCase("particle_restart", "{withChildren:'bad'}")]
        [TestCase("particle_add_burst", "{time:'bad'}")]
        [TestCase("particle_add_burst", "{time:1,count:'bad'}")]
        [TestCase("particle_add_burst", "{time:1,minCount:2,maxCount:'bad'}")]
        [TestCase("particle_add_burst", "{time:1,count:2,cycles:'bad'}")]
        [TestCase("particle_add_burst", "{time:1,count:2,interval:'bad'}")]
        [TestCase("particle_add_burst", "{time:1,count:2,probability:'bad'}")]
        public void InvalidControlDoesNotAssignMaterialOrChangeParticles(string action, string json)
        {
            sceneFixture.ClearDirtiness();
            string before = Snapshot();
            int bursts = particles.emission.burstCount;
            int dirty = EditorUtility.GetDirtyCount(particles);
            int rendererDirty = EditorUtility.GetDirtyCount(renderer);
            JObject response = Call(action, JObject.Parse(json));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(before, Snapshot());
            Assert.AreEqual(bursts, particles.emission.burstCount);
            Assert.IsNull(renderer.sharedMaterial);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(particles));
            Assert.AreEqual(rendererDirty, EditorUtility.GetDirtyCount(renderer));
            Assert.IsFalse(ownedScene.isDirty);
        }

        [Test]
        public void ValidCreateAndControlPreserveOverridesAndBurstConversions()
        {
            AssignUsableMaterial();
            JObject response = Call("particle_create", JObject.Parse("{position:[0,'-2',3],rotation:[0,20,0],scale:[1,2,1],playOnAwake:false,looping:false}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response.Value<bool>("createdGameObject"));
            Assert.IsFalse(response.Value<bool>("addedParticleSystem"));
            Assert.AreEqual(new Vector3(0, -2, 3), root.transform.position);
            Assert.AreEqual(new Vector3(1, 2, 1), root.transform.localScale);
            Assert.IsFalse(particles.main.playOnAwake);
            Assert.IsFalse(particles.main.loop);
            Assert.IsTrue(Call("particle_play", JObject.Parse("{withChildren:false}")).Value<bool>("success"));
            Assert.IsTrue(particles.isPlaying);
            Assert.IsFalse(child.isPlaying);
            Assert.IsTrue(Call("particle_restart", JObject.Parse("{withChildren:false}")).Value<bool>("success"));
            response = Call("particle_add_burst", JObject.Parse("{time:'1',minCount:-2,maxCount:40000,cycles:'2',interval:'0.5',probability:'0.75'}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var burst = particles.emission.GetBurst(response.Value<int>("burstIndex"));
            Assert.AreEqual(1f, burst.time);
            Assert.AreEqual(0, burst.minCount);
            Assert.AreEqual(short.MaxValue, burst.maxCount);
            Assert.AreEqual(2, burst.cycleCount);
            Assert.AreEqual(0.5f, burst.repeatInterval);
            Assert.AreEqual(0.75f, burst.probability);
            Assert.AreSame(material, renderer.sharedMaterial);
        }

        [TestCase("particle_create", "{scale:null}")]
        [TestCase("particle_create", "{position:[1,2,3],playOnAwake:null}")]
        [TestCase("particle_stop", "{withChidren:false}")]
        [TestCase("particle_set_main", "{duration:3,startSpeeed:4}")]
        [TestCase("particle_set_main", "{duration:3,looping:null}")]
        [TestCase("particle_set_main", "{duration:'bad'}")]
        [TestCase("particle_set_main", "{duration:3,looping:'bad'}")]
        [TestCase("particle_set_renderer", "{minParticleSize:0.1,shadowCastingMode:'999'}")]
        [TestCase("particle_set_renderer", "{minParticleSize:0.1,lightProbeUsage:999}")]
        [TestCase("particle_set_renderer", "{minParticleSize:0.1,reflectionProbeUsage:999}")]
        [TestCase("particle_set_renderer", "{minParticleSize:0.1,motionVectorGenerationMode:'999'}")]
        [TestCase("particle_set_main", "{duration:3,startSpeed:[null,3]}")]
        [TestCase("particle_set_main", "{duration:3,startColor:{r:1,g:0,b:null}}")]
        [TestCase("particle_set_main", "{duration:3,simulationSpace:'777'}")]
        [TestCase("particle_set_main", "{duration:3,startLifetime:null}")]
        [TestCase("particle_set_size_over_lifetime", "{size:null}")]
        [TestCase("particle_set_main", "{duration:3,startDelay:{mode:'unknown'}}")]
        [TestCase("particle_set_main", "{duration:3,startColor:'#zzzzzz'}")]
        [TestCase("particle_set_main", "{duration:3,startSpeed:'bad'}")]
        [TestCase("particle_set_shape", "{enabled:true,shapeType:'Cylinder'}")]
        [TestCase("particle_set_renderer", "{sortMode:'Distance',alignment:'-30'}")]
        [TestCase("particle_set_main", "{duration:3,startSpeed:2,maxParticles:'bad'}")]
        [TestCase("particle_set_main", "{duration:3,startDelay:{value:'bad'}}")]
        [TestCase("particle_set_emission", "{enabled:false,rateOverTime:{value:'bad'}}")]
        [TestCase("particle_set_emission", "{rateOverTime:3,rateOverDistance:{mode:'two_constants',min:1,max:'bad'}}")]
        [TestCase("particle_set_shape", "{enabled:false,radius:3,angle:'bad'}")]
        [TestCase("particle_set_shape", "{enabled:'bad'}")]
        [TestCase("particle_set_color_over_lifetime", "{enabled:'bad',color:[1,0,0]}")]
        [TestCase("particle_set_size_over_lifetime", "{size:3,separateAxes:'bad'}")]
        [TestCase("particle_set_size_over_lifetime", "{size:{value:'bad'}}")]
        [TestCase("particle_set_size_over_lifetime", "{enabled:false,sizeX:3,sizeY:{value:'bad'}}")]
        [TestCase("particle_set_velocity_over_lifetime", "{enabled:true,x:3,y:{value:'bad'}}")]
        [TestCase("particle_set_velocity_over_lifetime", "{enabled:true,x:3,speedModifier:{mode:'curve',multiplier:'bad',keys:[]}}")]
        [TestCase("particle_set_noise", "{enabled:true,strength:3,frequency:'bad'}")]
        [TestCase("particle_set_noise", "{frequency:3,damping:'bad'}")]
        [TestCase("particle_set_renderer", "{renderMode:'Billboard',minParticleSize:0.1,maxParticleSize:'bad'}")]
        [TestCase("particle_set_renderer", "{minParticleSize:0.1,allowRoll:false,sortingOrder:'bad'}")]
        [TestCase("particle_set_renderer", "{renderMode:'Billboard',receiveShadows:false,renderingLayerMask:-1}")]
        public void InvalidConversionPreservesAllModuleAndRendererState(string action, string properties)
        {
            string before = Snapshot();
            int dirtyCount = EditorUtility.GetDirtyCount(particles);
            int rendererDirtyCount = EditorUtility.GetDirtyCount(renderer);
            JObject response = Call(action, JObject.Parse(properties));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(before, Snapshot());
            Assert.IsNull(renderer.sharedMaterial);
            Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(particles));
            Assert.AreEqual(rendererDirtyCount, EditorUtility.GetDirtyCount(renderer));
        }

        [TestCase("{duration:'bad'}")]
        [TestCase("{duration:3,looping:'bad'}")]
        [TestCase("{duration:3,startSpeed:2,maxParticles:'bad'}")]
        public void InvalidMainRequestPreservesPlayingRootAndChildParticles(string properties)
        {
            AssignUsableMaterial();
            particles.Play(true);
            particles.Emit(3);
            child.Emit(2);
            Assert.IsTrue(particles.isPlaying);
            Assert.IsTrue(child.isPlaying);
            Assert.Greater(particles.particleCount, 0);
            Assert.Greater(child.particleCount, 0);
            string before = Snapshot();
            Assert.IsFalse(Call("particle_set_main", JObject.Parse(properties)).Value<bool>("success"));
            Assert.AreEqual(before, Snapshot());
            Assert.IsTrue(particles.isPlaying);
            Assert.IsTrue(child.isPlaying);
        }

        [TestCase("stopped")]
        [TestCase("paused")]
        [TestCase("playing")]
        public void ValidDurationChangeRestartsOnlyRoot(string childState)
        {
            AssignUsableMaterial();
            particles.Play(true);
            particles.Emit(3);
            if (childState == "stopped")
                child.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            else
                child.Emit(2);
            if (childState == "paused")
                child.Pause(false);
            Assert.AreEqual(childState == "stopped", child.isStopped);
            Assert.AreEqual(childState == "paused", child.isPaused);
            Assert.AreEqual(childState == "playing", child.isPlaying);
            int childParticleCount = childState == "stopped" ? 0 : 2;
            Assert.AreEqual(childParticleCount, child.particleCount);

            JObject response = Call("particle_set_main", JObject.Parse("{duration:'3',looping:false,maxParticles:0}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(3f, particles.main.duration);
            Assert.IsFalse(particles.main.loop);
            Assert.IsTrue(particles.isPlaying);
            Assert.AreEqual(childState == "stopped", child.isStopped);
            Assert.AreEqual(childState == "paused", child.isPaused);
            Assert.AreEqual(childState == "playing", child.isPlaying);
            Assert.AreEqual(0, particles.particleCount);
            Assert.AreEqual(childParticleCount, child.particleCount);
            Assert.AreEqual("Updated: duration, looping, maxParticles, (restarted after duration change)", response.Value<string>("message"));
        }

        [Test]
        public void StoppedDurationChangeDoesNotStartPlayback()
        {
            AssignUsableMaterial();
            Assert.IsFalse(particles.isPlaying);
            Assert.IsTrue(Call("particle_set_main", JObject.Parse("{duration:3,looping:false}")).Value<bool>("success"));
            Assert.AreEqual(3f, particles.main.duration);
            Assert.IsFalse(particles.isPlaying);
            Assert.IsFalse(child.isPlaying);
        }

        [Test]
        public void SimpleGradientRetainsExplicitAlpha()
        {
            AssignUsableMaterial();
            var result = Call(
                "particle_set_color_over_lifetime",
                JObject.Parse("{enabled:true,color:{mode:'gradient',startColor:'#ff0000',endColor:'#00ff00',startAlpha:0.25,endAlpha:0.75}}")
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var gradient = particles.colorOverLifetime.color.gradient;
            Assert.AreEqual(.25f, gradient.Evaluate(0).a, .005f);
            Assert.AreEqual(.75f, gradient.Evaluate(1).a, .005f);
        }

        [Test]
        public void NullDurationRetainsNativeZeroClamp()
        {
            AssignUsableMaterial();
            var main = particles.main;
            float duration = main.duration;
            main.duration = 0;
            float nativeZeroDuration = main.duration;
            main.duration = duration;
            JObject response = Call("particle_set_main", JObject.Parse("{duration:null}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(nativeZeroDuration, particles.main.duration);
            Assert.IsFalse(particles.isPlaying);
            Assert.AreSame(material, renderer.sharedMaterial);
        }

        [TestCase("{size:3,separateAxes:false}", true, 3f)]
        [TestCase("{enabled:false,size:3}", false, 3f)]
        public void SizeAutoEnableAndExplicitDisableRemainCompatible(string properties, bool enabled, float size)
        {
            AssignUsableMaterial();
            Assert.IsTrue(Call("particle_set_size_over_lifetime", JObject.Parse(properties)).Value<bool>("success"));
            Assert.AreEqual(enabled, particles.sizeOverLifetime.enabled);
            Assert.AreEqual(size, particles.sizeOverLifetime.size.constant);
        }

        [TestCase("[1,3]", "'#ff0000'")]
        [TestCase("{min:1,max:3}", "{r:1,g:0,b:0,a:1}")]
        [TestCase("{mode:'TwoConstants',min:1,max:3}", "{mode:'Color',color:[1,0,0]}")]
        public void MainCurveAndColorUseRequestedValues(string curve, string color)
        {
            AssignUsableMaterial();
            var response = Call("particle_set_main", JObject.Parse("{startSpeed:" + curve + ",startColor:" + color + "}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(1f, particles.main.startSpeed.constantMin);
            Assert.AreEqual(3f, particles.main.startSpeed.constantMax);
            Assert.AreEqual(Color.red, particles.main.startColor.color);
        }

        [Test]
        public void RendererAcceptsOwnedExplicitMaterialAndPreservesLastCheckMetadata()
        {
            AssignUsableMaterial();
            string folderGuid = AssetDatabase.CreateFolder("Assets", assetRoot.Substring("Assets/".Length));
            Assert.IsFalse(string.IsNullOrEmpty(folderGuid));
            ownsAssetFolder = true;
            string path = assetRoot + "/Explicit.mat";
            AssetDatabase.CreateAsset(material, path);
            Material importedMaterial = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.IsTrue(material == importedMaterial, "Import may return another managed wrapper for the same native material.");
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(importedMaterial));
            material = importedMaterial;
            renderer.sharedMaterial = null;
            JObject response = Call(
                "particle_set_renderer",
                new JObject
                {
                    ["materialPath"] = path,
                    ["allowRoll"] = false,
                    ["sortingOrder"] = 0,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(material == renderer.sharedMaterial);
            Assert.AreEqual(path, AssetDatabase.GetAssetPath(renderer.sharedMaterial));
            Assert.IsFalse(response.Value<bool>("materialReplaced"));
            Assert.AreEqual(string.Empty, response.Value<string>("replacementReason"));
        }

        [TestCase("materialPath")]
        [TestCase("trailMaterialPath")]
        public void MissingExplicitMaterialRejectsEveryRendererEdit(string field)
        {
            AssignUsableMaterial();
            int before = renderer.sortingOrder;
            JObject response = Call("particle_set_renderer", new JObject { [field] = assetRoot + "/Missing.mat", ["sortingOrder"] = before - 2 });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreSame(material, renderer.sharedMaterial);
            Assert.AreEqual(before, renderer.sortingOrder);
        }

        [Test]
        public void RendererReportsMissingMaterialRepair()
        {
            var properties = new JObject { ["sortingOrder"] = -2, ["allowRoll"] = false };
            JObject response = Call("particle_set_renderer", properties);

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsNotNull(renderer.sharedMaterial, "The default particle material must be assigned.");
            Assert.IsTrue(response.Value<bool>("materialReplaced"), response.ToString());
            Assert.AreEqual("missing_material", response.Value<string>("replacementReason"));
            Assert.AreEqual(-2, renderer.sortingOrder);
            Assert.IsFalse(renderer.allowRoll);
        }

        [Test]
        public void RendererReportsInvalidExistingMaterialRepair()
        {
            Shader shader = Shader.Find("Hidden/InternalErrorShader");
            if (shader == null)
                Assert.Ignore("The internal error shader is required for an invalid material.");

            material = new Material(shader);
            renderer.sharedMaterial = material;
            RenderPipelineUtility.IsMaterialInvalidForActivePipeline(material, out string reason);
            string expectedReason = !string.IsNullOrWhiteSpace(reason) ? reason : "invalid_material";

            JObject response = Call("particle_set_renderer", new JObject { ["sortingOrder"] = 2 });

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsNotNull(renderer.sharedMaterial);
            Assert.IsTrue(material != renderer.sharedMaterial);
            Assert.IsTrue(response.Value<bool>("materialReplaced"), response.ToString());
            Assert.AreEqual(expectedReason, response.Value<string>("replacementReason"));
            Assert.AreEqual(2, renderer.sortingOrder);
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
                Assert.Ignore("An active-pipeline usable shader is required.");
            material = new Material(shader);
            if (RenderPipelineUtility.IsMaterialInvalidForActivePipeline(material, out string reason))
                Assert.Ignore("An active-pipeline usable material is required: " + reason);
            renderer.sharedMaterial = material;
        }

        private string Snapshot()
        {
            var main = particles.main;
            var emission = particles.emission;
            var shape = particles.shape;
            var color = particles.colorOverLifetime;
            var size = particles.sizeOverLifetime;
            var velocity = particles.velocityOverLifetime;
            var noise = particles.noise;
            return JObject
                .FromObject(
                    new
                    {
                        main = new
                        {
                            main.duration,
                            main.loop,
                            main.prewarm,
                            startDelay = CurveSnapshot(main.startDelay),
                            startLifetime = CurveSnapshot(main.startLifetime),
                            startSpeed = CurveSnapshot(main.startSpeed),
                            startSize = CurveSnapshot(main.startSize),
                            startRotation = CurveSnapshot(main.startRotation),
                            startColor = GradientSnapshot(main.startColor),
                            gravityModifier = CurveSnapshot(main.gravityModifier),
                            main.simulationSpace,
                            main.scalingMode,
                            main.playOnAwake,
                            main.maxParticles,
                        },
                        emission = new
                        {
                            emission.enabled,
                            rateOverTime = CurveSnapshot(emission.rateOverTime),
                            rateOverDistance = CurveSnapshot(emission.rateOverDistance),
                        },
                        shape = new
                        {
                            shape.enabled,
                            shape.shapeType,
                            shape.radius,
                            shape.radiusThickness,
                            shape.angle,
                            shape.arc,
                            position = VectorSnapshot(shape.position),
                            rotation = VectorSnapshot(shape.rotation),
                            scale = VectorSnapshot(shape.scale),
                        },
                        color = new { color.enabled, color = GradientSnapshot(color.color) },
                        size = new
                        {
                            size.enabled,
                            size.separateAxes,
                            size = CurveSnapshot(size.size),
                            x = CurveSnapshot(size.x),
                            y = CurveSnapshot(size.y),
                            z = CurveSnapshot(size.z),
                        },
                        velocity = new
                        {
                            velocity.enabled,
                            velocity.space,
                            x = CurveSnapshot(velocity.x),
                            y = CurveSnapshot(velocity.y),
                            z = CurveSnapshot(velocity.z),
                            speedModifier = CurveSnapshot(velocity.speedModifier),
                        },
                        noise = new
                        {
                            noise.enabled,
                            strength = CurveSnapshot(noise.strength),
                            noise.frequency,
                            scrollSpeed = CurveSnapshot(noise.scrollSpeed),
                            noise.damping,
                            noise.octaveCount,
                            noise.quality,
                        },
                        renderer = new
                        {
                            material = renderer.sharedMaterial != null ? renderer.sharedMaterial.GetInstanceIDCompat() : 0,
                            trailMaterial = renderer.trailMaterial != null ? renderer.trailMaterial.GetInstanceIDCompat() : 0,
                            renderer.renderMode,
                            renderer.sortMode,
                            renderer.minParticleSize,
                            renderer.maxParticleSize,
                            renderer.lengthScale,
                            renderer.velocityScale,
                            renderer.cameraVelocityScale,
                            renderer.normalDirection,
                            renderer.alignment,
                            pivot = VectorSnapshot(renderer.pivot),
                            flip = VectorSnapshot(renderer.flip),
                            renderer.allowRoll,
                            renderer.shadowBias,
                            renderer.receiveShadows,
                            renderer.shadowCastingMode,
                            renderer.lightProbeUsage,
                            renderer.reflectionProbeUsage,
                            renderer.motionVectorGenerationMode,
                            renderer.sortingOrder,
                            renderer.sortingLayerID,
                            renderer.sortingLayerName,
                            renderer.renderingLayerMask,
                        },
                        particles.isPlaying,
                        particles.particleCount,
                        childPlaying = child.isPlaying,
                        childParticleCount = child.particleCount,
                    }
                )
                .ToString(Formatting.None);
        }

        private static float[] VectorSnapshot(Vector3 value) => new[] { value.x, value.y, value.z };

        private static float[] ColorSnapshot(Color value) => new[] { value.r, value.g, value.b, value.a };

        private static object CurveSnapshot(ParticleSystem.MinMaxCurve curve) =>
            new
            {
                curve.mode,
                curve.constantMin,
                curve.constantMax,
                curve.curveMultiplier,
                min = AnimationSnapshot(curve.curveMin),
                max = AnimationSnapshot(curve.curveMax),
            };

        private static object AnimationSnapshot(AnimationCurve curve) =>
            curve
                ?.keys.Select(key => new
                {
                    key.time,
                    key.value,
                    key.inTangent,
                    key.outTangent,
                    key.inWeight,
                    key.outWeight,
                    key.weightedMode,
                })
                .ToArray();

        private static object GradientSnapshot(ParticleSystem.MinMaxGradient gradient) =>
            new
            {
                gradient.mode,
                // Inactive native color slots are unspecified and can contain changing garbage.
                minColor = gradient.mode == ParticleSystemGradientMode.TwoColors ? ColorSnapshot(gradient.colorMin) : null,
                maxColor = gradient.mode == ParticleSystemGradientMode.Color || gradient.mode == ParticleSystemGradientMode.TwoColors
                    ? ColorSnapshot(gradient.colorMax)
                    : null,
                minGradient = gradient.mode == ParticleSystemGradientMode.TwoGradients ? GradientKeys(gradient.gradientMin) : null,
                maxGradient = gradient.mode == ParticleSystemGradientMode.Gradient
                || gradient.mode == ParticleSystemGradientMode.TwoGradients
                || gradient.mode == ParticleSystemGradientMode.RandomColor
                    ? GradientKeys(gradient.gradientMax)
                    : null,
            };

        private static object GradientKeys(Gradient gradient) =>
            gradient == null
                ? null
                : new
                {
                    color = gradient.colorKeys.Select(key => new { key.time, color = ColorSnapshot(key.color) }).ToArray(),
                    alpha = gradient.alphaKeys.Select(key => new { key.time, key.alpha }).ToArray(),
                };

        [TestCase("direct")]
        [TestCase("batch")]
        [TestCase("nested")]
        public void SizeAliasReachesParticleModule(string style)
        {
            var req = new JObject
            {
                ["action"] = "particle_set_size_over_lifetime",
                ["target"] = root.GetInstanceIDCompat(),
                ["searchMethod"] = "by_id",
            };
            if (style == "nested")
                req["properties"] = new JObject { ["size_over_lifetime"] = 2 };
            else
                req["size_over_lifetime"] = 2;
            var r = JObject.FromObject(
                ManageVFX.HandleCommand(style == "direct" ? req : MCPForUnity.Editor.Tools.BatchExecute.NormalizeParameterKeys(req, "manage_vfx"))
            );
            Assert.IsTrue((bool)r["success"], r.ToString());
            Assert.AreEqual(2f, particles.sizeOverLifetime.size.constant);
            req["size"] = 3;
            var conflict = JObject.FromObject(ManageVFX.HandleCommand(req));
            Assert.IsFalse((bool)conflict["success"]);
            Assert.AreEqual(2f, particles.sizeOverLifetime.size.constant);
        }

        [Test]
        public void NestedParticleAliasesCannotDisagree()
        {
            var p = JObject.Parse(
                @"{'action':'particle_set_main','properties':{'start_color':{'mode':'two_colors','color_min':[1,0,0,1],'colorMin':[0,1,0,1],'color_max':[1,1,1,1]}}}"
            );
            p["target"] = root.GetInstanceIDCompat();
            var response = JObject.FromObject(ManageVFX.HandleCommand(p));
            Assert.IsFalse((bool)response["success"]);
            StringAssert.Contains("Conflicting", response.ToString());
        }
    }
}
