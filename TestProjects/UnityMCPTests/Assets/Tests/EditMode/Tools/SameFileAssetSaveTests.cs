using System;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Capabilities;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
#if UNITY_6000_0_OR_NEWER
using Material3D = UnityEngine.PhysicsMaterial;
#else
using Material3D = UnityEngine.PhysicMaterial;
#endif

namespace MCPForUnityTests.Editor.Tools
{
    public abstract class NativeAssetSaveFixture
    {
        protected string Folder;
        private string folderGuid;
        private AnimationClip external;
        private byte[] externalBytes;
        private string externalIdentity;

        [SetUp]
        public void CreateOwnedFolder()
        {
            folderGuid = null;
            string leaf = "__McpSameFileSave_" + new string(TestContext.CurrentContext.Test.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
            if (File.Exists("Assets/" + leaf) || Directory.Exists("Assets/" + leaf) || File.Exists("Assets/" + leaf + ".meta"))
                leaf += "_" + Guid.NewGuid().ToString("N");
            Folder = "Assets/" + leaf;
            Assert.IsFalse(Directory.Exists(Folder));
            Assert.IsFalse(File.Exists(Folder));
            Assert.IsFalse(File.Exists(Folder + ".meta"));
            folderGuid = AssetDatabase.CreateFolder("Assets", leaf);
            Assert.IsNotEmpty(folderGuid);
            external = new AnimationClip { name = "External", frameRate = 30 };
            AssetDatabase.CreateAsset(external, Folder + "/External.anim");
            externalIdentity = Identity(external);
            externalBytes = File.ReadAllBytes(AssetDatabase.GetAssetPath(external));
        }

        [TearDown]
        public void RemoveOwnedFolder()
        {
            if (!string.IsNullOrEmpty(folderGuid) && AssetDatabase.AssetPathToGUID(Folder) == folderGuid)
                Assert.IsTrue(AssetDatabase.DeleteAsset(Folder));
        }

        protected static string Identity(Object asset)
        {
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long localId));
            Assert.IsNotEmpty(guid);
            Assert.AreNotEqual(0L, localId);
            return guid + ":" + localId;
        }

        protected void EditExternalFile()
        {
            external.frameRate = 47;
            EditorUtility.SetDirty(external);
            Assert.IsTrue(EditorUtility.IsDirty(external));
        }

        protected void AssertExternalFilePreserved()
        {
            Assert.AreEqual(externalIdentity, Identity(external));
            Assert.AreEqual(47, external.frameRate);
            Assert.IsTrue(EditorUtility.IsDirty(external));
            CollectionAssert.AreEqual(externalBytes, File.ReadAllBytes(AssetDatabase.GetAssetPath(external)));
        }

        // Import a fresh identity to read the exact saved bytes without reimporting the user's dirty objects.
        protected string ReadDiskCopy(string path)
        {
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(Folder, "DiskCopy"));
            string copy = Folder + "/DiskCopy/" + Path.GetFileName(path);
            File.Copy(path, copy);
            AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport);
            return copy;
        }
    }

    public class SameFileAssetSaveTests : NativeAssetSaveFixture
    {
        private const float InitialFriction = 0.125f;
        private const float RequestedFriction = 0.75f;
        private const float PendingBounce = 0.375f;
        private const string PendingName = "PendingClipName";

        [TestCase("asset_edit", "sibling", false)]
        [TestCase("asset_edit", "target", false)]
        [TestCase("asset_edit", "clean", false)]
        [TestCase("2d", "sibling", false)]
        [TestCase("2d", "target", false)]
        [TestCase("2d", "clean", false)]
        [TestCase("3d", "sibling", false)]
        [TestCase("3d", "target", false)]
        [TestCase("3d", "clean", false)]
        [TestCase("2d", "sibling", true)]
        [TestCase("2d", "clean", true)]
        [TestCase("asset_edit", "no-op", false)]
        public void SavePreservesPendingEdits(string route, string edit, bool embeddedMaterial)
        {
            bool threeD = route == "3d";
            Object material = threeD
                ? (Object)new Material3D("Material") { dynamicFriction = InitialFriction, bounciness = 0 }
                : new PhysicsMaterial2D("Material") { friction = InitialFriction, bounciness = 0 };
            var clip = new AnimationClip { name = "StoredClip", frameRate = 30 };
            string path = Folder + (embeddedMaterial ? "/StoredClip.anim" : (threeD ? "/Material.physicMaterial" : "/Material.physicsMaterial2D"));
            Object main = embeddedMaterial ? (Object)clip : material;
            Object child = embeddedMaterial ? material : clip;
            AssetDatabase.CreateAsset(main, path);
            AssetDatabase.AddObjectToAsset(child, path);
            EditorUtility.SetDirty(main);
            AssetDatabase.SaveAssetIfDirty(main);
            Assert.AreEqual(main, AssetDatabase.LoadMainAssetAtPath(path));
            Assert.AreEqual(
                material,
                threeD ? (Object)AssetDatabase.LoadAssetAtPath<Material3D>(path) : AssetDatabase.LoadAssetAtPath<PhysicsMaterial2D>(path)
            );
            string materialIdentity = Identity(material);
            string clipIdentity = Identity(clip);
            Assert.AreNotEqual(materialIdentity, clipIdentity);
            Assert.AreEqual(AssetDatabase.GetAssetPath(material), AssetDatabase.GetAssetPath(clip));
            Assert.IsFalse(EditorUtility.IsDirty(material));
            Assert.IsFalse(EditorUtility.IsDirty(clip));
            byte[] before = File.ReadAllBytes(path);
            string clipName = clip.name;
            bool pendingClip = edit == "sibling" || edit == "no-op";
            bool pendingMaterial = edit == "target";
            bool noOp = edit == "no-op";
            if (pendingClip)
            {
                clip.name = PendingName;
                clip.frameRate = 59;
                EditorUtility.SetDirty(clip);
            }
            if (pendingMaterial)
            {
                if (material is Material3D m)
                    m.bounciness = PendingBounce;
                else
                    ((PhysicsMaterial2D)material).bounciness = PendingBounce;
                EditorUtility.SetDirty(material);
            }
            Assert.AreEqual(pendingMaterial, EditorUtility.IsDirty(material));
            Assert.AreEqual(pendingClip, EditorUtility.IsDirty(clip));
            EditExternalFile();
            var request = new JObject
            {
                ["action"] = route == "asset_edit" ? "modify" : "configure_physics_material",
                ["path"] = path,
                ["properties"] = new JObject { [threeD ? "dynamicFriction" : "friction"] = noOp ? InitialFriction : RequestedFriction },
            };
            if (route != "asset_edit")
                request["dimension"] = route;
            TestContext.WriteLine("request=" + request.ToString(Newtonsoft.Json.Formatting.None));
            JObject response = JObject.FromObject(route == "asset_edit" ? AssetEdit.HandleCommand(request) : ManagePhysicsMaterials.HandleCommand(request));
            bool success = response.Value<bool>("success");
            byte[] after = File.ReadAllBytes(path);
            bool fileChanged = !before.SequenceEqual(after);
            bool dirtyMaterial = EditorUtility.IsDirty(material);
            bool dirtyClip = EditorUtility.IsDirty(clip);
            float friction = Friction(material);
            float bounce = Bounce(material);
            string retainedName = clip.name;
            float retainedRate = clip.frameRate;
            Assert.AreEqual(materialIdentity, Identity(material));
            Assert.AreEqual(clipIdentity, Identity(clip));
            AssertExternalFilePreserved();
            string copy = ReadDiskCopy(path);
            Object saved = threeD ? (Object)AssetDatabase.LoadAssetAtPath<Material3D>(copy) : AssetDatabase.LoadAssetAtPath<PhysicsMaterial2D>(copy);
            float savedFriction = Friction(saved);
            float savedBounce = Bounce(saved);
            var savedClip = AssetDatabase.LoadAllAssetsAtPath(copy).OfType<AnimationClip>().Single();
            Assert.AreEqual(clipIdentity.Split(':')[1], Identity(savedClip).Split(':')[1]);
            Assert.AreEqual(materialIdentity.Split(':')[1], Identity(saved).Split(':')[1]);
            string observed =
                $"response={response} fileChanged={fileChanged} dirtyMaterial={dirtyMaterial} dirtyClip={dirtyClip} "
                + $"friction={friction}/{savedFriction} bounce={bounce}/{savedBounce} clip={retainedName}/{savedClip.name} rate={retainedRate}/{savedClip.frameRate}";
            TestContext.WriteLine(observed);
            if (edit == "clean" || noOp)
                Assert.IsTrue(success, observed);
            if (!success)
                StringAssert.IsMatch("(?i)dirty|unsaved|pending", response.ToString(), observed);
            bool writes = success && !noOp;
            Assert.AreEqual(writes, fileChanged, observed);
            Assert.AreEqual(writes ? RequestedFriction : InitialFriction, friction, observed);
            Assert.AreEqual(friction, savedFriction, observed);
            Assert.AreEqual(pendingMaterial ? PendingBounce : 0, bounce, observed);
            Assert.AreEqual(0, savedBounce, observed);
            Assert.AreEqual(pendingClip ? PendingName : clipName, retainedName, observed);
            Assert.AreEqual(clipName, savedClip.name, observed);
            Assert.AreEqual(pendingClip ? 59 : 30, retainedRate, observed);
            Assert.AreEqual(30, savedClip.frameRate, observed);
            Assert.AreEqual(pendingMaterial, dirtyMaterial, observed);
            Assert.AreEqual(pendingClip, dirtyClip, observed);
        }

        private static float Friction(Object material) => material is Material3D m ? m.dynamicFriction : ((PhysicsMaterial2D)material).friction;

        private static float Bounce(Object material) => material is Material3D m ? m.bounciness : ((PhysicsMaterial2D)material).bounciness;
    }
}
