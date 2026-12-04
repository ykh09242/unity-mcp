namespace MCPForUnityTests.Editor.Tools
{
    using System.IO;
    using System.Linq;
    using MCPForUnity.Editor.Tools;
    using MCPForUnity.Editor.Tools.Graphics;
    using Newtonsoft.Json.Linq;
    using NUnit.Framework;
    using UnityEditor;
    using UnityEngine;
    using UnityEngine.UIElements;

    public class NarrowAssetSaveTests : NativeAssetSaveFixture
    {
        [TestCase(true)]
        [TestCase(false)]
        public void SkyboxPropertiesPreservePendingMaterialEdits(bool pending)
        {
            var shader = Shader.Find("Skybox/Procedural");
            Assert.IsNotNull(shader);
            var mat = new Material(shader) { renderQueue = 2000 };
            string path = Folder + "/Requested.mat";
            AssetDatabase.CreateAsset(mat, path);
            var bytes = File.ReadAllBytes(path);
            EditExternalFile();
            var original = RenderSettings.skybox;
            try
            {
                RenderSettings.skybox = mat;
                if (pending)
                {
                    mat.renderQueue = 2451;
                    EditorUtility.SetDirty(mat);
                }
                var props = pending ? new JObject() : new JObject { ["_Exposure"] = .75f };
                var response = JObject.FromObject(ManageGraphics.HandleCommand(new JObject { ["action"] = "skybox_set_properties", ["properties"] = props }));
                bool dirty = EditorUtility.IsDirty(mat);
                bool changed = !bytes.SequenceEqual(File.ReadAllBytes(path));
                var disk = AssetDatabase.LoadAssetAtPath<Material>(ReadDiskCopy(path));
                AssertExternalFilePreserved();
                if (pending)
                {
                    Assert.IsFalse(changed);
                    Assert.IsTrue(dirty);
                    Assert.AreEqual(2451, mat.renderQueue);
                    Assert.AreEqual(2000, disk.renderQueue);
                }
                else
                {
                    Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                    Assert.AreEqual(.75f, disk.GetFloat("_Exposure"));
                    Assert.AreEqual(2000, disk.renderQueue);
                }
            }
            finally
            {
                RenderSettings.skybox = original;
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void PanelSettingsPreservePendingProperties(bool pending)
        {
            const int initial = 11;
            string path = Folder + "/Requested.asset";
            var panel = ScriptableObject.CreateInstance<PanelSettings>();
            panel.sortingOrder = initial;
            panel.referenceDpi = 96f;
            AssetDatabase.CreateAsset(panel, path);
            var bytes = File.ReadAllBytes(path);
            EditExternalFile();
            if (pending)
            {
                panel.sortingOrder = 37;
                EditorUtility.SetDirty(panel);
            }
            var response = JObject.FromObject(
                ManageUI.HandleCommand(
                    new JObject
                    {
                        ["action"] = "update_panel_settings",
                        ["path"] = path,
                        ["settings"] = new JObject { ["referenceDpi"] = 125f },
                    }
                )
            );
            bool dirty = EditorUtility.IsDirty(panel);
            bool changed = !bytes.SequenceEqual(File.ReadAllBytes(path));
            var disk = AssetDatabase.LoadAssetAtPath<PanelSettings>(ReadDiskCopy(path));
            AssertExternalFilePreserved();
            Assert.AreEqual(initial, disk.sortingOrder);
            Assert.AreEqual(pending ? 37 : initial, panel.sortingOrder);
            Assert.AreEqual(pending, dirty);
            if (pending)
            {
                Assert.IsFalse(response.Value<bool>("success"));
                Assert.IsFalse(changed);
            }
            if (!pending)
            {
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(125f, disk.referenceDpi);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SameTypeOverwritePreservesPendingSubasset(bool pending)
        {
            string path = Folder + "/Requested.asset";
            var main = ScriptableObject.CreateInstance<PanelSettings>();
            main.sortingOrder = 11;
            AssetDatabase.CreateAsset(main, path);
            var child = new AnimationClip { name = "UnrelatedClip", frameRate = 30 };
            AssetDatabase.AddObjectToAsset(child, main);
            EditorUtility.SetDirty(main);
            AssetDatabase.SaveAssetIfDirty(main);
            string identity = Identity(child);
            var bytes = File.ReadAllBytes(path);
            EditExternalFile();
            if (pending)
            {
                child.frameRate = 47;
                EditorUtility.SetDirty(child);
            }
            var response = JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create",
                        ["typeName"] = typeof(PanelSettings).FullName,
                        ["folderPath"] = Folder,
                        ["assetName"] = "Requested",
                        ["overwrite"] = true,
                    }
                )
            );
            bool dirty = EditorUtility.IsDirty(child);
            bool changed = !bytes.SequenceEqual(File.ReadAllBytes(path));
            string copy = ReadDiskCopy(path);
            var disk = AssetDatabase.LoadAllAssetsAtPath(copy).OfType<AnimationClip>().Single();
            AssertExternalFilePreserved();
            Assert.AreEqual(identity, Identity(child));
            Assert.AreEqual(30, disk.frameRate);
            Assert.AreEqual(pending ? 47 : 30, child.frameRate);
            Assert.AreEqual(pending, dirty);
            if (pending)
            {
                Assert.IsFalse(response.Value<bool>("success"));
                Assert.IsFalse(changed);
            }
            if (!pending)
            {
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(0, AssetDatabase.LoadAssetAtPath<PanelSettings>(copy).sortingOrder);
            }
        }
    }
}
