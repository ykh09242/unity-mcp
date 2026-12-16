using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    public class RenderAssetFailureTests
    {
        private string _root;
        private string _texturePath;
        private Material _material;
        private GameObject _go;
        private string _generatedMaterialPath;

        [SetUp]
        public void SetUp()
        {
            string folderName = "RenderAssetFailure_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", folderName);
            _root = "Assets/" + folderName;
            _texturePath = _root + "/Source.png";
            var source = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                File.WriteAllBytes(AbsolutePath(_texturePath), source.EncodeToPNG());
            }
            finally
            {
                Object.DestroyImmediate(source);
            }
            AssetDatabase.ImportAsset(_texturePath, ImportAssetOptions.ForceSynchronousImport);
            _material = new Material(RenderPipelineUtility.ResolveShader("Standard"));
            AssetDatabase.CreateAsset(_material, _root + "/Source.mat");
            _go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _go.name = folderName;
            _go.GetComponent<Renderer>().sharedMaterial = _material;

            string materialFolder = "Assets/Materials";
            if (!string.IsNullOrEmpty(_go.scene.path) && _go.scene.path.StartsWith("Assets/"))
                materialFolder = Path.GetDirectoryName(_go.scene.path).Replace('\\', '/') + "/Materials";
            _generatedMaterialPath = $"{materialFolder}/{_go.name}_{_go.GetInstanceIDCompat()}_mat.mat";
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null)
                Object.DestroyImmediate(_go);
            if (!string.IsNullOrEmpty(_generatedMaterialPath) && File.Exists(AbsolutePath(_generatedMaterialPath)))
                AssetDatabase.DeleteAsset(_generatedMaterialPath);
            if (!string.IsNullOrEmpty(_root))
                AssetDatabase.DeleteAsset(_root);
        }

        private static string AbsolutePath(string assetPath)
        {
            return Path.Combine(Application.dataPath, assetPath.Substring("Assets/".Length));
        }

        private JObject SetRendererColor(string mode, int slot)
        {
            return JObject.FromObject(
                ManageMaterial.HandleCommand(
                    new JObject
                    {
                        ["action"] = "set_renderer_color",
                        ["target"] = _go.GetInstanceIDCompat(),
                        ["searchMethod"] = "by_id",
                        ["mode"] = mode,
                        ["slot"] = slot,
                        ["color"] = new JArray(1, 0, 0, 1),
                    }
                )
            );
        }

        [TestCase("set_renderer_color")]
        [TestCase("assign_material_to_renderer")]
        [TestCase("set_render_state")]
        public void AmbiguousRendererEditPreservesBothMaterialsUntilSelectedById(string action)
        {
            var other = GameObject.CreatePrimitive(PrimitiveType.Cube);
            other.transform.SetParent(_go.transform);
            other.name = _go.name;
            var otherRenderer = other.GetComponent<Renderer>();
            var otherMaterial = new Material(_material);
            string otherPath = _root + "/Other.mat";
            string firstPath = _root + "/Source.mat";
            AssetDatabase.CreateAsset(otherMaterial, otherPath);
            otherRenderer.sharedMaterial = otherMaterial;
            var firstRenderer = _go.GetComponent<Renderer>();
            string firstGuid = AssetDatabase.AssetPathToGUID(firstPath);
            string otherGuid = AssetDatabase.AssetPathToGUID(otherPath);
            Assert.AreNotEqual(firstGuid, otherGuid);
            void AssertSlot(Renderer renderer, string path, string guid)
            {
                string actual = AssetDatabase.GetAssetPath(renderer.sharedMaterial);
                Assert.AreEqual(path, actual);
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(actual));
            }
            byte[] firstBytes = File.ReadAllBytes(AbsolutePath(firstPath));
            byte[] otherBytes = File.ReadAllBytes(AbsolutePath(otherPath));
            string property = MaterialOps.GetMainColorPropertyName(_material);
            Color firstColor = _material.GetColor(property);
            Color otherColor = otherMaterial.GetColor(property);
            int queue = otherMaterial.renderQueue + 1;
            var request = new JObject
            {
                ["action"] = action,
                ["target"] = _go.name,
                ["mode"] = "shared",
            };
            if (action == "set_renderer_color")
                request["color"] = new JArray(1, 0, 0, 1);
            else if (action == "assign_material_to_renderer")
                request["materialPath"] = firstPath;
            else
                request["renderState"] = new JObject { ["render_queue"] = queue };

            var refused = JObject.FromObject(ManageMaterial.HandleCommand(request));

            Assert.AreEqual("ambiguous_target", refused.Value<string>("code"), refused.ToString());
            CollectionAssert.AreEquivalent(
                new[] { _go.GetInstanceIDCompat(), other.GetInstanceIDCompat() },
                refused["data"]["candidates"].Select(candidate => candidate.Value<int>("instanceID"))
            );
            AssertSlot(firstRenderer, firstPath, firstGuid);
            AssertSlot(otherRenderer, otherPath, otherGuid);
            Assert.AreEqual(firstColor, firstRenderer.sharedMaterial.GetColor(property));
            Assert.AreEqual(otherColor, otherRenderer.sharedMaterial.GetColor(property));
            Assert.AreNotEqual(queue, otherRenderer.sharedMaterial.renderQueue);
            CollectionAssert.AreEqual(firstBytes, File.ReadAllBytes(AbsolutePath(firstPath)));
            CollectionAssert.AreEqual(otherBytes, File.ReadAllBytes(AbsolutePath(otherPath)));

            request["target"] = other.GetInstanceIDCompat().ToString();
            request["searchMethod"] = "by_id";
            var applied = JObject.FromObject(ManageMaterial.HandleCommand(request));

            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            AssertSlot(firstRenderer, firstPath, firstGuid);
            Assert.AreEqual(firstColor, firstRenderer.sharedMaterial.GetColor(property));
            CollectionAssert.AreEqual(firstBytes, File.ReadAllBytes(AbsolutePath(firstPath)));
            if (action == "set_renderer_color")
            {
                AssertSlot(otherRenderer, otherPath, otherGuid);
                Assert.AreEqual(Color.red, otherRenderer.sharedMaterial.GetColor(property));
                CollectionAssert.AreNotEqual(otherBytes, File.ReadAllBytes(AbsolutePath(otherPath)));
                AssetDatabase.ImportAsset(otherPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                Assert.AreEqual(Color.red, AssetDatabase.LoadAssetAtPath<Material>(otherPath).GetColor(property));
            }
            else if (action == "assign_material_to_renderer")
                AssertSlot(otherRenderer, firstPath, firstGuid);
            else
            {
                AssertSlot(otherRenderer, otherPath, otherGuid);
                Assert.AreEqual(queue, otherRenderer.sharedMaterial.renderQueue);
            }
        }

        [TestCase("instance", 2)]
        [TestCase("shared", -1)]
        [TestCase("create_unique", 2)]
        [TestCase("unknown", 0)]
        public void RejectedRendererColorPreservesMaterialAndCreatesNoAsset(string mode, int slot)
        {
            var renderer = _go.GetComponent<Renderer>();
            string property = MaterialOps.GetMainColorPropertyName(_material);
            Color originalColor = _material.GetColor(property);

            JObject response = SetRendererColor(mode, slot);

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(_material.GetInstanceIDCompat(), renderer.sharedMaterial.GetInstanceIDCompat());
            Assert.AreEqual(originalColor, _material.GetColor(property));
            Assert.IsFalse(File.Exists(AbsolutePath(_generatedMaterialPath)));
        }

        [TestCase("shared", -1)]
        [TestCase("instance", 2)]
        [TestCase("unknown", 0)]
        public void RejectedRendererColorDoesNotPopulateEmptyRenderer(string mode, int slot)
        {
            var renderer = _go.GetComponent<Renderer>();
            renderer.sharedMaterials = new Material[0];

            JObject response = SetRendererColor(mode, slot);

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsEmpty(renderer.sharedMaterials);
        }

        [Test]
        public void EmptyRendererDefaultSlotStillSucceeds()
        {
            var renderer = _go.GetComponent<Renderer>();
            renderer.sharedMaterials = new Material[0];
            try
            {
                JObject response = SetRendererColor("property_block", 0);
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(1, renderer.sharedMaterials.Length);
            }
            finally
            {
                Material temporary = renderer.sharedMaterial;
                renderer.sharedMaterials = new Material[0];
                if (temporary != null && !EditorUtility.IsPersistent(temporary))
                    Object.DestroyImmediate(temporary);
            }
        }

        [Test]
        public void MissingShaderUpdateCreatesNoDirectory()
        {
            string directory = _root + "/MissingParent/Nested";
            var response = JObject.FromObject(
                ManageShader.HandleCommand(
                    new JObject
                    {
                        ["action"] = "update",
                        ["path"] = directory,
                        ["name"] = "Missing",
                        ["contents"] = "sentinel",
                    }
                )
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("not found", response.ToString().ToLowerInvariant());
            Assert.IsFalse(Directory.Exists(AbsolutePath(_root + "/MissingParent")));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InvalidPixelDataDestroysTemporaryTextureWithoutWriting(bool modify)
        {
            AssetDatabase.LoadAssetAtPath<Texture2D>(_texturePath);
            byte[] original = File.ReadAllBytes(AbsolutePath(_texturePath));
            var before = new HashSet<Texture2D>(UnityEngine.Resources.FindObjectsOfTypeAll<Texture2D>());
            string path = modify ? _texturePath : _root + "/Invalid.png";
            JObject parameters = new JObject { ["action"] = modify ? "modify" : "create", ["path"] = path };
            if (modify)
            {
                parameters["setPixels"] = new JObject
                {
                    ["width"] = 2,
                    ["height"] = 2,
                    ["pixels"] = "base64:!invalid",
                };
            }
            else
            {
                parameters["width"] = 2;
                parameters["height"] = 2;
                parameters["pixels"] = "base64:!invalid";
            }

            Texture2D[] leaked = null;
            try
            {
                var response = JObject.FromObject(ManageTexture.HandleCommand(parameters));
                leaked = UnityEngine
                    .Resources.FindObjectsOfTypeAll<Texture2D>()
                    .Where(texture => !before.Contains(texture) && !EditorUtility.IsPersistent(texture))
                    .ToArray();
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.IsEmpty(leaked, "Rejected pixel data must release its editable texture.");
                CollectionAssert.AreEqual(original, File.ReadAllBytes(AbsolutePath(_texturePath)));
                if (!modify)
                    Assert.IsFalse(File.Exists(AbsolutePath(path)));
            }
            finally
            {
                if (leaked != null)
                    foreach (Texture2D texture in leaked)
                        Object.DestroyImmediate(texture);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ImportSettingsOnNonTextureReturnFailure(bool sprite)
        {
            string path = _root + "/Plain.txt";
            File.WriteAllText(AbsolutePath(path), "sentinel");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var parameters = new JObject { ["action"] = "set_import_settings", ["path"] = path };
            if (sprite)
                parameters["as_sprite"] = true;
            else
                parameters["import_settings"] = new JObject { ["isReadable"] = true };

            var response = JObject.FromObject(ManageTexture.HandleCommand(parameters));

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("TextureImporter", response.ToString());
            Assert.AreEqual("sentinel", File.ReadAllText(AbsolutePath(path)));
        }

        [Test]
        public void MixedInvalidMaterialEditsLeaveSavedMaterialUnchanged()
        {
            string property = MaterialOps.GetMainColorPropertyName(_material);
            Color original = _material.GetColor(property);
            AssetDatabase.SaveAssetIfDirty(_material);
            byte[] saved = File.ReadAllBytes(AbsolutePath(_root + "/Source.mat"));
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = _root + "/Source.mat",
                        ["properties"] = new JObject
                        {
                            ["color"] = new JArray(0.13, 0.24, 0.35, 1),
                            ["_UnknownProperty"] = 3,
                            ["float"] = new JObject { ["name"] = property, ["value"] = "bad" },
                        },
                    }
                )
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("float", response.ToString());
            Assert.AreEqual(original, _material.GetColor(property));
            CollectionAssert.AreEqual(saved, File.ReadAllBytes(AbsolutePath(_root + "/Source.mat")));
            var unknownResponse = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = _root + "/Source.mat",
                        ["properties"] = new JObject { ["color"] = new JArray(0.13, 0.24, 0.35, 1), ["_UnknownProperty"] = 3 },
                    }
                )
            );
            Assert.IsFalse(unknownResponse.Value<bool>("success"), unknownResponse.ToString());
            StringAssert.Contains("_UnknownProperty", unknownResponse.ToString());
            Assert.AreEqual(original, _material.GetColor(property));
            CollectionAssert.AreEqual(saved, File.ReadAllBytes(AbsolutePath(_root + "/Source.mat")));
            AssetDatabase.ImportAsset(_root + "/Source.mat", ImportAssetOptions.ForceUpdate);
            Assert.AreEqual(original, AssetDatabase.LoadAssetAtPath<Material>(_root + "/Source.mat").GetColor(property));
        }

        [Test]
        public void MaterialNoOpIsReportedAndMalformedStructuredValueIsRejected()
        {
            string property = MaterialOps.GetMainColorPropertyName(_material);
            Color original = _material.GetColor(property);
            JObject Modify(JObject properties) =>
                JObject.FromObject(
                    ManageAsset.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify",
                            ["path"] = _root + "/Source.mat",
                            ["properties"] = properties,
                        }
                    )
                );

            var unchanged = Modify(new JObject { ["color"] = new JArray(original.r, original.g, original.b, original.a) });
            Assert.IsTrue(unchanged.Value<bool>("success"), unchanged.ToString());
            StringAssert.Contains("no changes", unchanged.ToString().ToLowerInvariant());
            var invalid = Modify(
                new JObject
                {
                    ["float"] = new JObject { ["name"] = property, ["value"] = "bad" },
                }
            );
            Assert.IsFalse(invalid.Value<bool>("success"), invalid.ToString());
            Assert.AreEqual(original, _material.GetColor(property));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MaterialModifyPreservesPendingEditsInSameFile(bool dirtySubasset)
        {
            string path = AssetDatabase.GetAssetPath(_material);
            string color = MaterialOps.GetMainColorPropertyName(_material);
            Assert.IsTrue(_material.HasProperty("_Metallic"));
            _material.SetFloat("_Metallic", 0.25f);
            Material edited = _material;
            if (dirtySubasset)
            {
                edited = new Material(_material) { name = "PendingSubasset" };
                AssetDatabase.AddObjectToAsset(edited, _material);
            }
            edited.SetColor(color, Color.blue);
            EditorUtility.SetDirty(edited);
            EditorUtility.SetDirty(_material);
            AssetDatabase.SaveAssetIfDirty(_material);
            byte[] saved = File.ReadAllBytes(AbsolutePath(path));
            edited.SetColor(color, Color.red);
            EditorUtility.SetDirty(edited);

            JObject Modify(float metallic) =>
                JObject.FromObject(
                    ManageAsset.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify",
                            ["path"] = path,
                            ["properties"] = new JObject { ["_Metallic"] = metallic },
                        }
                    )
                );

            JObject unchanged = Modify(0.25f);
            Assert.IsTrue(unchanged.Value<bool>("success"), unchanged.ToString());
            StringAssert.Contains("no changes", unchanged.ToString());
            JObject denied = Modify(0.75f);
            Assert.IsFalse(denied.Value<bool>("success"), denied.ToString());
            StringAssert.Contains("unsaved", denied.ToString());
            Assert.AreEqual(0.25f, _material.GetFloat("_Metallic"));
            Assert.AreEqual(Color.red, edited.GetColor(color));
            Assert.IsTrue(EditorUtility.IsDirty(edited));
            CollectionAssert.AreEqual(saved, File.ReadAllBytes(AbsolutePath(path)));
        }

        [Test]
        public void MaterialEditPreservesSubassetIdentityAndUnrelatedStateAfterReimport()
        {
            string path = _root + "/Source.mat";
            var subasset = new Texture2D(1, 1) { name = "RetainedSubasset" };
            AssetDatabase.AddObjectToAsset(subasset, _material);
            _material.renderQueue = 2350;
            _material.enableInstancing = true;
            EditorUtility.SetDirty(_material);
            AssetDatabase.SaveAssetIfDirty(_material);
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(subasset, out string guid, out long localId));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            _material = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.AreEqual(2350, _material.renderQueue, "The saved preimage must retain the custom queue before the edit.");
            Assert.IsTrue(_material.enableInstancing, "The saved preimage must retain instancing before the edit.");
            string property = MaterialOps.GetMainColorPropertyName(_material);
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = path,
                        ["properties"] = new JObject { ["color"] = new JArray(0.2, 0.3, 0.4, 1) },
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var reopened = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.AreEqual(2350, reopened.renderQueue);
            Assert.IsTrue(reopened.enableInstancing);
            Assert.AreEqual(new Color(0.2f, 0.3f, 0.4f, 1), reopened.GetColor(property));
            var retained = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Texture2D>().Single(texture => texture.name == "RetainedSubasset");
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(retained, out string reopenedGuid, out long reopenedLocalId));
            Assert.AreEqual(guid, reopenedGuid);
            Assert.AreEqual(localId, reopenedLocalId);
        }

#if UNITY_6000_0_OR_NEWER
        [Test]
        public void MaterialVariantEditPreservesParentAfterReimport()
        {
            string path = _root + "/Variant.mat";
            var variant = new Material(_material) { parent = _material };
            AssetDatabase.CreateAsset(variant, path);
            AssetDatabase.SaveAssetIfDirty(variant);
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = path,
                        ["properties"] = new JObject { ["color"] = new JArray(0.2, 0.3, 0.4, 1) },
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var reopened = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.AreEqual(_material, reopened.parent);
            Assert.AreEqual(new Color(0.2f, 0.3f, 0.4f, 1), reopened.GetColor(MaterialOps.GetMainColorPropertyName(reopened)));
        }
#endif

        [Test]
        public void MaterialShaderSwitchValidatesPropertiesAgainstNewShader()
        {
            var targetShader = RenderPipelineUtility.ResolveShader("unlit");
            Assert.IsNotNull(targetShader);
            string path = _root + "/Source.mat";
            string guid = AssetDatabase.AssetPathToGUID(path);
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = _root + "/Source.mat",
                        ["properties"] = new JObject { ["shader"] = "unlit", ["_BaseColor"] = new JArray(0.2, 0.3, 0.4, 1) },
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(targetShader, _material.shader);
            Assert.AreEqual(new Color(0.2f, 0.3f, 0.4f, 1), _material.GetColor(MaterialOps.ResolvePropertyName(_material, "_BaseColor")));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var reopened = AssetDatabase.LoadAssetAtPath<Material>(path);
            Assert.AreEqual(targetShader, reopened.shader);
            Assert.AreEqual(new Color(0.2f, 0.3f, 0.4f, 1), reopened.GetColor(MaterialOps.ResolvePropertyName(reopened, "_BaseColor")));
        }

        [TestCase("urp_lit")]
        [TestCase("hdrp_lit")]
        public void UnavailableShaderAliasDoesNotFallBackOrPublishOtherChanges(string alias)
        {
            if (RenderPipelineUtility.ResolveRequestedShader(alias) != null)
                Assert.Ignore($"Shader alias '{alias}' is available in this project.");
            Shader originalShader = _material.shader;
            string property = MaterialOps.GetMainColorPropertyName(_material);
            Color original = _material.GetColor(property);
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = _root + "/Source.mat",
                        ["properties"] = new JObject { ["shader"] = alias, ["color"] = new JArray(0.2, 0.3, 0.4, 1) },
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(originalShader, _material.shader);
            Assert.AreEqual(original, _material.GetColor(property));
        }

        [Test]
        public void InvalidMaterialShaderDoesNotApplyOtherChanges()
        {
            Shader originalShader = _material.shader;
            string colorProperty = MaterialOps.GetMainColorPropertyName(_material);
            Color original = _material.GetColor(colorProperty);
            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = _root + "/Source.mat",
                        ["properties"] = new JObject { ["shader"] = "__MissingShader__", ["color"] = new JArray(0.2, 0.3, 0.4, 1) },
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(originalShader, _material.shader);
            Assert.AreEqual(original, _material.GetColor(colorProperty));
        }

        [Test]
        public void MissingStructuredTextureReturnsCallerErrorAndPreservesAssignment()
        {
            string property = MaterialOps.ResolvePropertyName(_material, "_BaseMap");
            Texture original = AssetDatabase.LoadAssetAtPath<Texture>(_texturePath);
            _material.SetTexture(property, original);
            string missingPath = _root + "/Missing.png";

            var response = JObject.FromObject(
                ManageAsset.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["path"] = _root + "/Source.mat",
                        ["properties"] = new JObject
                        {
                            ["texture"] = new JObject { ["name"] = property, ["path"] = missingPath },
                        },
                    }
                )
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("Texture not found at path: " + missingPath, response.Value<string>("error"));
            Assert.AreSame(original, _material.GetTexture(property));
        }

        [Test]
        public void ValidAndEmptyStructuredTexturePathsPreserveExistingContract()
        {
            string property = MaterialOps.ResolvePropertyName(_material, "_BaseMap");
            var properties = new JObject
            {
                ["texture"] = new JObject { ["name"] = property, ["path"] = _texturePath },
            };
            Assert.IsTrue(MaterialOps.ApplyModification(_material, properties, UnityJsonSerializer.Instance));
            Texture assigned = _material.GetTexture(property);
            Assert.AreSame(AssetDatabase.LoadAssetAtPath<Texture>(_texturePath), assigned);

            properties["texture"]["path"] = "";
            Assert.IsFalse(MaterialOps.ApplyModification(_material, properties, UnityJsonSerializer.Instance));
            Assert.AreSame(assigned, _material.GetTexture(property));
            Assert.IsFalse(MaterialOps.ApplyModification(_material, new JObject(), UnityJsonSerializer.Instance));
            Assert.AreSame(assigned, _material.GetTexture(property));
        }
    }
}
