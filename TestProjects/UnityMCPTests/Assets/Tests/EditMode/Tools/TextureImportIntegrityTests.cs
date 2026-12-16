using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using SpriteImportCounter = MCPForUnityTests.Editor.Tools.ManageSpriteTests.CountSpriteImports;

namespace MCPForUnityTests.EditMode.Tools
{
    public class TextureImportIntegrityTests
    {
        private string _root;
        private string _guid;
        private string _path;

        [SetUp]
        public void SetUp()
        {
            _guid = null;
            if (PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("The fixture does not modify an existing prefab stage.");
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string cwd = Path.GetFullPath(Directory.GetCurrentDirectory());
            if (!string.Equals(project.TrimEnd('/', '\\'), cwd.TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase))
                Assert.Ignore("The texture handler must run inside the owned Unity project.");

            string name = "__McpTextureImportIntegrity_" + Guid.NewGuid().ToString("N");
            _root = "Assets/" + name;
            Assert.IsFalse(AssetDatabase.IsValidFolder(_root));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(_root));
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(_root, AssetPathToGUIDOptions.OnlyExistingAssets));
            Assert.IsFalse(Directory.Exists(Path.Combine(Application.dataPath, name)));
            _guid = AssetDatabase.CreateFolder("Assets", name);
            Assert.IsNotEmpty(_guid);
            Assert.AreEqual(_root, AssetDatabase.GUIDToAssetPath(_guid));
            _path = _root + "/Fixture.png";
            File.WriteAllBytes(
                Absolute(_path),
                Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGMQkdP4DwAB/gFaQ7UOogAAAABJRU5ErkJggg==")
            );
            AssetDatabase.ImportAsset(_path, ImportAssetOptions.ForceSynchronousImport);
            Assert.IsNotNull(AssetImporter.GetAtPath(_path) as TextureImporter);
            LogAssert.NoUnexpectedReceived();
        }

        [TearDown]
        public void TearDown()
        {
            if (string.IsNullOrEmpty(_guid))
                return;
            Assert.AreEqual(_root, AssetDatabase.GUIDToAssetPath(_guid));
            Assert.AreEqual(_guid, AssetDatabase.AssetPathToGUID(_root, AssetPathToGUIDOptions.OnlyExistingAssets));
            Assert.IsTrue(AssetDatabase.DeleteAsset(_root));
            _guid = null;
        }

        private string Absolute(string path)
        {
            Assert.IsTrue(path.StartsWith(_root + "/", StringComparison.Ordinal));
            return Path.Combine(Application.dataPath, path.Substring("Assets/".Length));
        }

        private JObject Send(string action, JObject options, string path = null)
        {
            var request = (JObject)options.DeepClone();
            request["action"] = action;
            request["path"] = path ?? _path;
            return JObject.FromObject(ManageTexture.HandleCommand(request));
        }

        [TestCase("color", 16, 0, false)]
        [TestCase("color", 16, 0, true)]
        [TestCase("array", 0, 16, true)]
        [TestCase("base64", -1, 0, true)]
        [TestCase("color", 0, -1, true)]
        [TestCase("array", int.MaxValue, 0, true)]
        [TestCase("base64", int.MinValue, 0, true)]
        public void FullyOutsideJpegEditPreservesSourceAndAppliesRequestedImporterSettings(string payload, int x, int y, bool applyImporterSettings)
        {
            string path = _root + "/Original.jpg";
            WritePixelFixture(path, true);
            byte[] before = File.ReadAllBytes(Absolute(path));
            byte[] metaBefore = File.ReadAllBytes(Absolute(path) + ".meta");
            string guid = AssetDatabase.AssetPathToGUID(path);
            var region = new JObject
            {
                ["x"] = x,
                ["y"] = y,
                ["width"] = 1,
                ["height"] = 1,
            };
            if (payload == "color")
                region["color"] = JArray.Parse("[251,1,17,255]");
            else if (payload == "array")
                region["pixels"] = JArray.Parse("[[251,1,17,255]]");
            else
                region["pixels"] = "base64:" + Convert.ToBase64String(new byte[] { 251, 1, 17, 255 });

            var options = new JObject { ["setPixels"] = region };
            if (applyImporterSettings)
                options["importSettings"] = new JObject { ["filterMode"] = "Point" };
            var response = Send("modify", options, path);

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response["data"].Value<bool>("source_saved"), response.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Absolute(path)));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            if (applyImporterSettings)
                Assert.AreEqual(FilterMode.Point, ((TextureImporter)AssetImporter.GetAtPath(path)).filterMode);
            else
                CollectionAssert.AreEqual(metaBefore, File.ReadAllBytes(Absolute(path) + ".meta"));
        }

        [TestCase("color", false)]
        [TestCase("array", false)]
        [TestCase("base64", false)]
        [TestCase("color", true)]
        [TestCase("array", true)]
        [TestCase("base64", true)]
        public void JpegEditSavesOnlyWhenClippedPixelsChange(string payload, bool changePixel)
        {
            string path = _root + "/Commented.jpg";
            WritePixelFixture(path, true);
            string absolute = Absolute(path);
            byte[] encoded = File.ReadAllBytes(absolute);
            byte[] commentSegment = { 0xff, 0xfe, 0, 6, 77, 67, 80, 33 };
            var before = new byte[encoded.Length + commentSegment.Length];
            Array.Copy(encoded, before, 2);
            Array.Copy(commentSegment, 0, before, 2, commentSegment.Length);
            Array.Copy(encoded, 2, before, 2 + commentSegment.Length, encoded.Length - 2);
            File.WriteAllBytes(absolute, before);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            string guid = AssetDatabase.AssetPathToGUID(path);

            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                Assert.IsTrue(texture.LoadImage(before));
                var beforePixels = texture.GetPixels32();
                Color32 requested = changePixel ? new Color32(250, 250, 250, 255) : beforePixels[0];
                var color = new JArray(requested.r, requested.g, requested.b, requested.a);
                var region = new JObject { ["x"] = -1, ["width"] = 2 };
                if (payload == "color")
                    region["color"] = color;
                else if (payload == "array")
                    region["pixels"] = new JArray(new JArray(255, 0, 0, 255), color);
                else
                    region["pixels"] = "base64:" + Convert.ToBase64String(new byte[] { 255, 0, 0, 255, requested.r, requested.g, requested.b, requested.a });

                var response = Send(
                    "modify",
                    new JObject
                    {
                        ["setPixels"] = region,
                        ["importSettings"] = new JObject { ["filterMode"] = "Point" },
                    },
                    path
                );

                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(changePixel, response["data"].Value<bool>("source_saved"), response.ToString());
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
                Assert.AreEqual(FilterMode.Point, ((TextureImporter)AssetImporter.GetAtPath(path)).filterMode);
                byte[] after = File.ReadAllBytes(absolute);
                Assert.IsTrue(texture.LoadImage(after));
                if (changePixel)
                {
                    CollectionAssert.AreNotEqual(before, after);
                    Assert.Greater(texture.GetPixels32()[0].r, beforePixels[0].r + 64);
                }
                else
                {
                    CollectionAssert.AreEqual(before, after);
                    CollectionAssert.AreEqual(beforePixels, texture.GetPixels32());
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        [TestCase("{color:['invalid',2,3]}")]
        [TestCase("{pixels:[[1,2,3],['invalid',2,3]]}")]
        [TestCase("{pixels:'base64:!!!!!!!!!!!!'}")]
        public void FullyOutsideEditStillValidatesCompletePayloadBeforeImporterChanges(string payload)
        {
            byte[] before = File.ReadAllBytes(Absolute(_path));
            byte[] metaBefore = File.ReadAllBytes(Absolute(_path) + ".meta");
            var region = JObject.Parse(payload);
            region["x"] = int.MaxValue;
            region["width"] = 2;
            region["height"] = 1;

            var response = Send(
                "modify",
                new JObject
                {
                    ["setPixels"] = region,
                    ["importSettings"] = new JObject { ["filterMode"] = "Point" },
                }
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Absolute(_path)));
            CollectionAssert.AreEqual(metaBefore, File.ReadAllBytes(Absolute(_path) + ".meta"));
        }

        [TestCase("color")]
        [TestCase("array")]
        [TestCase("base64")]
        public void PartiallyIntersectingEditChangesOnlyInBoundsPixels(string payload)
        {
            WritePixelFixture(_path, false);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                Assert.IsTrue(texture.LoadImage(File.ReadAllBytes(Absolute(_path))));
                var before = texture.GetPixels32();
                var region = new JObject
                {
                    ["x"] = -1,
                    ["y"] = 15,
                    ["width"] = 2,
                    ["height"] = 1,
                };
                var changed = new Color32(251, 1, 17, 255);
                if (payload == "color")
                    region["color"] = new JArray(changed.r, changed.g, changed.b, changed.a);
                else if (payload == "array")
                    region["pixels"] = new JArray(new JArray(1, 2, 3, 255), new JArray(changed.r, changed.g, changed.b, changed.a));
                else
                    region["pixels"] = "base64:" + Convert.ToBase64String(new byte[] { 1, 2, 3, 255, changed.r, changed.g, changed.b, changed.a });

                var response = Send("modify", new JObject { ["setPixels"] = region });

                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.IsTrue(response["data"].Value<bool>("source_saved"), response.ToString());
                Assert.IsTrue(texture.LoadImage(File.ReadAllBytes(Absolute(_path))));
                var after = texture.GetPixels32();
                for (int i = 0; i < before.Length; i++)
                    Assert.AreEqual(i == 15 * 16 ? changed : before[i], after[i], $"pixel {i}");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        private void WritePixelFixture(string path, bool jpeg)
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("Texture source encoding requires a graphics device.");
            var texture = new Texture2D(16, 16, TextureFormat.RGBA32, false);
            try
            {
                for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                    texture.SetPixel(x, y, new Color32((byte)(x * 17), (byte)(y * 17), (byte)((x + y) * 8), 255));
                texture.Apply();
                File.WriteAllBytes(Absolute(path), jpeg ? texture.EncodeToJPG(81) : texture.EncodeToPNG());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
        }

        [Test]
        public void CreateSpriteMergesExplicitImporterSettingsAndReadsBackSprite()
        {
            var response = Send("create_sprite", JObject.Parse("{width:2,height:2,importSettings:{filterMode:'Point'}}"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            Assert.AreEqual(TextureImporterType.Sprite, importer.textureType);
            Assert.AreEqual(SpriteImportMode.Single, importer.spriteImportMode);
            Assert.AreEqual(FilterMode.Point, importer.filterMode);
            Assert.IsTrue(response["data"].Value<bool>("asSprite"));
        }

        [Test]
        public void CreateMergesLegacySpriteSettingsAndExplicitOverrides()
        {
            var response = Send(
                "create",
                JObject.Parse(
                    "{width:2,height:2,spriteSettings:{pivot:[0.25,0.75],pixelsPerUnit:32},importSettings:{filterMode:'Point',spritePixelsPerUnit:48}}"
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            Assert.AreEqual(TextureImporterType.Sprite, importer.textureType);
            Assert.AreEqual(FilterMode.Point, importer.filterMode);
            Assert.AreEqual(48f, importer.spritePixelsPerUnit);
            Assert.AreEqual(new Vector2(0.25f, 0.75f), importer.spritePivot);
        }

        [Test]
        public void ConflictingSpriteTextureTypeIsRejectedBeforePublication()
        {
            AssertRejectedWithoutChanges("create_sprite", JObject.Parse("{importSettings:{textureType:'Default'}}"));
        }

        [Test]
        public void PublicationFailureReportsSavedSourceAfterContinuationThrows()
        {
            string path = _root + "/Published.png";
            byte[] bytes = File.ReadAllBytes(Absolute(_path));
            var method = typeof(ManageTexture).GetMethod("PublishImageAndContinue", BindingFlags.NonPublic | BindingFlags.Static);
            var response = JObject.FromObject(
                method.Invoke(null, new object[] { path, bytes, null, new Action(() => throw new InvalidOperationException("fixture")) })
            );
            Assert.IsFalse(response.Value<bool>("success"));
            Assert.IsTrue(response["data"].Value<bool>("source_saved"));
            Assert.AreEqual(path, response["data"].Value<string>("path"));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Absolute(path)));
        }

        [Test]
        public void PublicationFailureReportsUnsavedSourceWhenWriteThrows()
        {
            string path = _root + "/Missing/Published.png";
            byte[] bytes = File.ReadAllBytes(Absolute(_path));
            var method = typeof(ManageTexture).GetMethod("PublishImageAndContinue", BindingFlags.NonPublic | BindingFlags.Static);
            var response = JObject.FromObject(
                method.Invoke(null, new object[] { path, bytes, null, new Action(() => Assert.Fail("Continuation must not run.")) })
            );
            Assert.IsFalse(response.Value<bool>("success"));
            Assert.IsFalse(response["data"].Value<bool>("source_saved"));
            Assert.AreEqual(path, response["data"].Value<string>("path"));
            Assert.IsFalse(File.Exists(Absolute(path)));
        }

        [Test]
        public void TextureWritesCannotReplaceScriptsOrDeleteTheirFolder()
        {
            string script = _root + "/Victim.cs";
            File.WriteAllText(Absolute(script), "// Owned texture admission fixture.");
            AssetDatabase.ImportAsset(script, ImportAssetOptions.ForceSynchronousImport);
            string guid = AssetDatabase.AssetPathToGUID(script, AssetPathToGUIDOptions.OnlyExistingAssets);
            Assert.IsNotEmpty(guid);
            byte[] source = File.ReadAllBytes(Absolute(script));
            byte[] meta = File.ReadAllBytes(Absolute(script) + ".meta");
            foreach (string action in new[] { "create", "create_sprite", "apply_pattern", "apply_gradient", "apply_noise", "delete" })
            foreach (string suffix in new[] { "", "_checked" })
            {
                var response = Send(action + suffix, new JObject(), script);
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            }
            Assert.IsFalse(Send("delete_checked", new JObject(), _root).Value<bool>("success"));
            CollectionAssert.AreEqual(source, File.ReadAllBytes(Absolute(script)));
            CollectionAssert.AreEqual(meta, File.ReadAllBytes(Absolute(script) + ".meta"));
            Assert.AreEqual(script, AssetDatabase.GUIDToAssetPath(guid));
            Assert.AreEqual(_root, AssetDatabase.GUIDToAssetPath(_guid));
            Assert.IsTrue(File.Exists(Absolute(_path)));
        }

        [Test]
        public void TextureGenerationRejectsAnExistingNonImageWithAStaleTextureImport()
        {
            byte[] invalid = { 1, 2, 3, 4 };
            string guid = AssetDatabase.AssetPathToGUID(_path);
            File.WriteAllBytes(Absolute(_path), invalid);
            Assert.IsFalse(Send("create_checked", new JObject()).Value<bool>("success"));
            CollectionAssert.AreEqual(invalid, File.ReadAllBytes(Absolute(_path)));
            Assert.AreEqual(_path, AssetDatabase.GUIDToAssetPath(guid));
        }

        [TestCase(".png", "create_sprite_checked")]
        [TestCase(".jpg", "apply_noise_checked")]
        [TestCase(".jpeg", "apply_gradient_checked")]
        public void CheckedActionsCreateReplaceAndDeleteAnImage(string extension, string create)
        {
            string path = _root + "/Generated" + extension;
            var options = new JObject { ["width"] = 2, ["height"] = 2 };
            var response = Send(create, options, path);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            byte[] encoded = File.ReadAllBytes(Absolute(path));
            Assert.AreEqual(extension == ".png" ? 0x89 : 0xff, encoded[0]);
            string guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            Assert.IsNotEmpty(guid);
            response = Send("create_checked", options, path);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(path, AssetDatabase.GUIDToAssetPath(guid));
            response = Send("delete_checked", new JObject(), path);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(File.Exists(Absolute(path)));
        }

        [TestCase("{fillColor:['bad',0,0]}")]
        [TestCase("{pattern:'checkerboard',palette:[[1,2,3],['bad',0,0]]}")]
        [TestCase("{pixels:[[1,2,3],['bad',0,0]]}")]
        [TestCase("{pixels:'base64:!!!!'}")]
        public void TextureContentsRejectMalformedInputsWithoutAllocatingNativeTexture(string json)
        {
            var prepare = typeof(ManageTexture).GetMethod("PrepareTextureContents", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(prepare);
            int count = UnityEngine.Resources.FindObjectsOfTypeAll<Texture2D>().Length;
            var error = Assert.Throws<TargetInvocationException>(() => prepare.Invoke(null, new object[] { JObject.Parse(json), 2, 1, 8 }));
            Assert.That(error.InnerException, Is.InstanceOf<ArgumentException>().Or.InstanceOf<FormatException>());
            Assert.AreEqual(count, UnityEngine.Resources.FindObjectsOfTypeAll<Texture2D>().Length);
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void EightKTextureEdgeIsWrittenAndReimportedWithoutClamping()
        {
            JObject response = Send(
                "create",
                new JObject
                {
                    ["width"] = 8192,
                    ["height"] = 1,
                    ["fillColor"] = new JArray(12, 34, 56, 255),
                    ["importSettings"] = new JObject
                    {
                        ["maxTextureSize"] = 8192,
                        ["isReadable"] = true,
                        ["textureCompression"] = "Uncompressed",
                    },
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Texture2D texture = AssetDatabase.LoadAssetAtPath<Texture2D>(_path);
            Assert.AreEqual(8192, texture.width);
            Assert.AreEqual(1, texture.height);
            Assert.AreEqual(new Color32(12, 34, 56, 255), (Color32)texture.GetPixel(8191, 0));
        }

        [Test]
        public void PreparedTextureContentsApplyCachedPixelsAfterPayloadChanges()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("Pixel application requires a graphics device.");
            var prepare = typeof(ManageTexture).GetMethod("PrepareTextureContents", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(prepare);
            var request = JObject.Parse("{pixels:[[1,2,3,4],[5,6,7,8]]}");
            var apply = (Action<Texture2D>)prepare.Invoke(null, new object[] { request, 2, 1, 8 });
            ((JArray)request["pixels"])[0] = new JValue("changed after preparation");
            var texture = new Texture2D(2, 1, TextureFormat.RGBA32, false);
            try
            {
                apply(texture);
                CollectionAssert.AreEqual(new[] { new Color32(1, 2, 3, 4), new Color32(5, 6, 7, 8) }, texture.GetPixels32());
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        [TestCase("{color:[1]}", "Pixel colors must contain")]
        [TestCase("{}", "setPixels requires")]
        [TestCase("{pixels:[[1,2,'bad']]}", "Invalid parameter")]
        public void InvalidPixelEditRejectsBeforeInspectingOrDecodingImage(string options, string errorText)
        {
            byte[] incompleteImage = new byte[] { 1, 2, 3, 4 };
            File.WriteAllBytes(Absolute(_path), incompleteImage);
            var response = Send("modify", new JObject { ["setPixels"] = JObject.Parse(options) });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains(errorText, response.Value<string>("error"));
            CollectionAssert.AreEqual(incompleteImage, File.ReadAllBytes(Absolute(_path)));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("[[1,2,3,4],[5,6,7,8]]")]
        [TestCase("'base64:AQIDBAUGBwg='")]
        public void PreparedPixelDataCachesConvertedColorsWithoutNativeAllocation(string json)
        {
            var prepare = typeof(TextureOps).GetMethod("PreparePixelData", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(prepare);
            int count = UnityEngine.Resources.FindObjectsOfTypeAll<Texture2D>().Length;
            var colors = (TextureOps.PreparedPixelData)prepare.Invoke(null, new object[] { JToken.Parse(json), 2, 1 });
            CollectionAssert.AreEqual(new[] { new Color32(1, 2, 3, 4), new Color32(5, 6, 7, 8) }, new[] { colors[0], colors[1] });
            Assert.AreEqual(count, UnityEngine.Resources.FindObjectsOfTypeAll<Texture2D>().Length);
        }

        [TestCase("create", 8193, 1, 1)]
        [TestCase("create_sprite", 1, 8193, 1)]
        [TestCase("apply_pattern", 8193, 8193, 1)]
        [TestCase("apply_gradient", int.MaxValue, int.MaxValue, 1)]
        [TestCase("apply_noise", 8192, 8192, 9)]
        [TestCase("apply_noise", 1, 1, int.MaxValue)]
        [TestCase("apply_noise", 1, 1, 17)]
        public void OverBudgetGenerationDoesNotReplaceExistingTexture(string action, int width, int height, int octaves)
        {
            byte[] before = File.ReadAllBytes(Absolute(_path));
            int texturesBefore = Resources.FindObjectsOfTypeAll<Texture2D>().Length;
            var response = Send(
                action,
                new JObject
                {
                    ["width"] = width,
                    ["height"] = height,
                    ["octaves"] = octaves,
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Absolute(_path)));
            Assert.AreEqual(texturesBefore, Resources.FindObjectsOfTypeAll<Texture2D>().Length);
            LogAssert.NoUnexpectedReceived();
        }

        // A manually pumped synchronization context runs real native generation slices on
        // this Editor thread while allowing deterministic cancellation between callbacks.
        private sealed class TextureSliceContext : SynchronizationContext, IDisposable
        {
            private readonly SynchronizationContext previous = Current;
            private readonly Queue<(SendOrPostCallback callback, object state)> pending = new();
            internal int Callbacks { get; private set; }
            internal double MaximumMilliseconds { get; private set; }

            internal TextureSliceContext() => SetSynchronizationContext(this);

            public override void Post(SendOrPostCallback callback, object state) => pending.Enqueue((callback, state));

            internal void RunNext()
            {
                Assert.IsNotEmpty(pending, "An incomplete generation must have a queued continuation.");
                var next = pending.Dequeue();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                next.callback(next.state);
                MaximumMilliseconds = Math.Max(MaximumMilliseconds, watch.Elapsed.TotalMilliseconds);
                Callbacks++;
            }

            internal void Drain(Task task)
            {
                for (int remaining = 100000; !task.IsCompleted && remaining > 0; remaining--)
                    RunNext();
                Assert.IsTrue(task.IsCompleted, "Generation did not finish within the controlled callback budget.");
            }

            public void Dispose() => SetSynchronizationContext(previous);
        }

        [TestCase(false, 512)]
        [TestCase(true, 2048)]
        public void NoiseCancellationAfterMultipleSlicesPreservesDestinationAndReleasesTemporaryTexture(bool newDestination, int size)
        {
            // Given an existing asset, or a not-yet-created nested destination, and real
            // work large enough to require several independent Editor callbacks.
            string destination = newDestination ? _root + "/Unpublished/Nested/Noise.png" : _path;
            byte[] before = File.ReadAllBytes(Absolute(_path));
            byte[] metadata = File.ReadAllBytes(Absolute(_path) + ".meta");
            string[] filesBefore = Directory.GetFiles(Absolute(_root + "/"), "*", SearchOption.AllDirectories);
            int assetId = AssetDatabase.LoadMainAssetAtPath(_path).GetInstanceIDCompat();
            var originals = new HashSet<int>(Resources.FindObjectsOfTypeAll<Texture2D>().Select(texture => texture.GetInstanceIDCompat()));
            using var cancellation = new CancellationTokenSource();
            using var context = new TextureSliceContext();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Task<object> task = ManageTexture.HandleCommand(
                new JObject
                {
                    ["action"] = "apply_noise_checked",
                    ["path"] = destination,
                    ["width"] = size,
                    ["height"] = size,
                    ["octaves"] = 8,
                    ["spriteSettings"] = new JObject(),
                },
                cancellation.Token
            );
            double firstSliceMilliseconds = watch.Elapsed.TotalMilliseconds;
            Assert.IsFalse(task.IsCompleted);
            var temporary = Resources.FindObjectsOfTypeAll<Texture2D>().Single(texture => !originals.Contains(texture.GetInstanceIDCompat()));
            int firstFilled = temporary.GetPixelData<Color32>(0).Count(pixel => pixel.a == 255);
            Assert.Greater(firstFilled, 0);

            // When the second real slice has filled more pixels, cancellation runs before
            // the third slice, encoding, publication, folder creation or importer changes.
            context.RunNext();
            int secondFilled = temporary.GetPixelData<Color32>(0).Count(pixel => pixel.a == 255);
            Assert.Greater(secondFilled, firstFilled);
            Assert.Less(secondFilled, size * size);
            cancellation.Cancel();
            context.Drain(task);

            // Then bytes, importer identity and metadata remain intact and the native
            // temporary texture is destroyed. New destinations leave no parent directories.
            Assert.Catch<OperationCanceledException>(() => task.GetAwaiter().GetResult());
            Assert.IsTrue(temporary == null);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Absolute(_path)));
            CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Absolute(_path) + ".meta"));
            CollectionAssert.AreEquivalent(filesBefore, Directory.GetFiles(Absolute(_root + "/"), "*", SearchOption.AllDirectories));
            Assert.AreEqual(assetId, AssetDatabase.LoadMainAssetAtPath(_path).GetInstanceIDCompat());
            if (newDestination)
            {
                Assert.IsFalse(Directory.Exists(Absolute(_root + "/Unpublished")));
                Assert.IsFalse(File.Exists(Absolute(_root + "/Unpublished") + ".meta"));
                Assert.IsFalse(File.Exists(Absolute(destination)));
            }
            TestContext.WriteLine(
                $"F07 cancellation size={size} callbacks={context.Callbacks} first_slice_ms={firstSliceMilliseconds:F3} max_callback_ms={context.MaximumMilliseconds:F3} pixels_before_cancel={secondFilled}"
            );
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase(1)]
        [TestCase(4)]
        [TestCase(16)]
        public void StagedNoisePublicHandlerMatchesFrozenSeededPngDespiteInterleavedRandomUse(int octaves)
        {
            // Given a byte-for-byte baseline produced with the original algorithm.
            var random = UnityEngine.Random.state;
            var baseline = new Texture2D(257, 129, TextureFormat.RGBA32, false);
            try
            {
                UnityEngine.Random.InitState(104729);
                FrozenTextureGeneration.ApplyPerlinNoise(baseline, new List<Color32> { new(0, 0, 0, 255), new(255, 255, 255, 255) }, 0.1f, octaves);
                baseline.Apply();
                byte[] expected = baseline.EncodeToPNG();
                UnityEngine.Random.InitState(104729);
                using var context = new TextureSliceContext();

                // When the public cooperative handler runs, unrelated callbacks consume
                // Random between slices, as they may in a real interactive Editor.
                Task<object> task = ManageTexture.HandleCommand(
                    new JObject
                    {
                        ["action"] = "apply_noise",
                        ["path"] = _path,
                        ["width"] = 257,
                        ["height"] = 129,
                        ["octaves"] = octaves,
                    },
                    CancellationToken.None
                );
                Assert.IsFalse(task.IsCompleted);
                while (!task.IsCompleted)
                {
                    UnityEngine.Random.Range(0f, 1000f);
                    context.RunNext();
                }

                // Then the published PNG and legacy success payload remain equivalent.
                JObject response = JObject.FromObject(task.GetAwaiter().GetResult());
                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(octaves, response["data"].Value<int>("octaves"));
                Assert.IsTrue(response["data"].Value<bool>("source_saved"));
                CollectionAssert.AreEqual(expected, File.ReadAllBytes(Absolute(_path)));
                Assert.Greater(context.Callbacks, 0);
                TestContext.WriteLine(
                    $"F07 equivalence octaves={octaves} callbacks={context.Callbacks} max_callback_ms={context.MaximumMilliseconds:F3} (includes final native encode/import)"
                );
            }
            finally
            {
                UnityEngine.Random.state = random;
                UnityEngine.Object.DestroyImmediate(baseline);
            }
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void OverBudgetPixelRegionDoesNotReplaceExistingTexture()
        {
            byte[] before = File.ReadAllBytes(Absolute(_path));
            var response = Send(
                "modify",
                new JObject
                {
                    ["setPixels"] = new JObject
                    {
                        ["width"] = int.MaxValue,
                        ["height"] = int.MaxValue,
                        ["color"] = new JArray(255, 0, 0, 255),
                    },
                }
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Absolute(_path)));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("create")]
        [TestCase("create_sprite")]
        public void ImageHeaderOverBudgetRejectsBeforeReplacingTexture(string action)
        {
            byte[] before = File.ReadAllBytes(Absolute(_path));
            byte[] image = (byte[])before.Clone();
            // Change PNG IHDR width to 8193 and repair its CRC so size is the rejection reason.
            image[16] = 0;
            image[17] = 0;
            image[18] = 32;
            image[19] = 1;
            uint crc = 0xffffffff;
            for (int i = 12; i < 29; i++)
            {
                crc ^= image[i];
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
            }
            crc ^= 0xffffffff;
            for (int i = 0; i < 4; i++)
                image[29 + i] = (byte)(crc >> (24 - 8 * i));
            string source = _root + "/OverBudget.png";
            File.WriteAllBytes(Absolute(source), image);
            var response = Send(action, new JObject { ["imagePath"] = source });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("dimensions exceed max", response.Value<string>("error"));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Absolute(_path)));
            LogAssert.NoUnexpectedReceived();
        }

        private void AssertRejectedWithoutChanges(string action, JObject options)
        {
            var importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            string before = EditorJsonUtility.ToJson(importer);
            int dirtyCount = EditorUtility.GetDirtyCount(importer);
            var image = File.ReadAllBytes(Absolute(_path));
            var metadata = File.ReadAllBytes(Absolute(_path) + ".meta");
            var response = Send(action, options);
            Assert.IsFalse((bool)response["success"], response.ToString());
            Assert.AreEqual(before, EditorJsonUtility.ToJson(importer));
            Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(importer));
            CollectionAssert.AreEqual(image, File.ReadAllBytes(Absolute(_path)));
            CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Absolute(_path) + ".meta"));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("{textureType:'Sprite',anisoLevel:'bad'}")]
        [TestCase("{isReadable:true,mipmapEnabled:'bad'}")]
        [TestCase("{spritePixelsPerUnit:5,spriteExtrude:'bad'}")]
        [TestCase("{sRGBTexture:false,maxTextureSize:'bad'}")]
        [TestCase("{compressionQuality:0,spritePivot:[0,'bad']}")]
        [TestCase("{isReadable:true,crunchedCompression:'bad'}")]
        public void LateImporterConversionsPreserveStateAndFiles(string json)
        {
            AssertRejectedWithoutChanges("set_import_settings", new JObject { ["import_settings"] = JObject.Parse(json) });
        }

        [TestCase("{pivot:[0,0],pixelsPerUnit:'bad'}")]
        [TestCase("{pivot:[0,'bad']}")]
        public void SpriteConversionsPreserveTypeAndPivot(string json)
        {
            AssertRejectedWithoutChanges("set_import_settings", new JObject { ["as_sprite"] = JObject.Parse(json) });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RejectedSettingsPrecedePixelEditsAndReadableChanges(bool pixels)
        {
            var importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            Assert.IsFalse(importer.isReadable, "The fixture starts with an unreadable imported texture.");
            var options = new JObject { ["importSettings"] = JObject.Parse("{isReadable:true,anisoLevel:'bad'}") };
            if (pixels)
                options["setPixels"] = JObject.Parse("{color:[255,0,0,255]}");
            AssertRejectedWithoutChanges("modify", options);
        }

        [TestCase("create")]
        [TestCase("create_sprite")]
        [TestCase("apply_pattern")]
        [TestCase("apply_gradient")]
        [TestCase("apply_noise")]
        public void RejectedSpriteSettingsDoNotPrepareNewAssetDirectories(string action)
        {
            string parent = _root + "/Unprepared";
            string path = parent + "/New.png";
            var response = Send(
                action,
                new JObject
                {
                    ["width"] = 1,
                    ["height"] = 1,
                    ["spriteSettings"] = JObject.Parse("{pivot:[0,0],pixelsPerUnit:'bad'}"),
                },
                path
            );
            Assert.IsFalse((bool)response["success"], response.ToString());
            Assert.IsFalse(Directory.Exists(Absolute(parent)));
            Assert.IsFalse(File.Exists(Absolute(path)));
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("create")]
        [TestCase("create_sprite")]
        [TestCase("apply_pattern")]
        public void RejectedImportSettingsPreserveExistingDestination(string action)
        {
            AssertRejectedWithoutChanges(action, JObject.Parse("{width:1,height:1,importSettings:{textureType:'Sprite',anisoLevel:'bad'}}"));
        }

        [Test]
        public void ValidFalseAndZeroImportSettingsRemainSupported()
        {
            var response = Send(
                "set_import_settings",
                JObject.Parse("{import_settings:{sRGBTexture:false,isReadable:false,mipmapEnabled:false,anisoLevel:0,compressionQuality:0}}")
            );
            Assert.IsTrue((bool)response["success"], response.ToString());
            var importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            Assert.IsFalse(importer.sRGBTexture);
            Assert.IsFalse(importer.isReadable);
            Assert.IsFalse(importer.mipmapEnabled);
            Assert.AreEqual(0, importer.anisoLevel);
            Assert.AreEqual(0, importer.compressionQuality);
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("image-conflict")]
        [TestCase("pattern-size")]
        [TestCase("missing-image")]
        public void InvalidGenerationInputDoesNotPrepareDirectories(string scenario)
        {
            string parent = _root + "/Unprepared";
            string path = parent + "/New.png";
            var options = new JObject { ["width"] = 1, ["height"] = 1 };
            if (scenario == "image-conflict")
            {
                options["imagePath"] = _path;
                options["fillColor"] = new JArray(1, 2, 3, 4);
            }
            else if (scenario == "pattern-size")
            {
                options["pattern"] = "checkerboard";
                options["patternSize"] = 0;
            }
            else
            {
                string missing = _root + "/Missing.png";
                Assert.IsFalse(File.Exists(Absolute(missing)));
                options["imagePath"] = missing;
            }
            var response = Send("create", options, path);
            Assert.IsFalse((bool)response["success"], response.ToString());
            Assert.IsFalse(Directory.Exists(Absolute(parent)));
            Assert.IsFalse(File.Exists(Absolute(path)));
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("create")]
        [TestCase("create_sprite")]
        [TestCase("apply_pattern")]
        [TestCase("apply_gradient")]
        [TestCase("apply_noise")]
        public void OccupiedOutputParentRejectsWithoutChangingExistingFiles(string action)
        {
            string parent = _root + "/Occupied.txt";
            File.WriteAllText(Absolute(parent), "Preserve existing parent file.");
            byte[] image = File.ReadAllBytes(Absolute(_path));
            var response = Send(
                action,
                new JObject
                {
                    ["width"] = 2,
                    ["height"] = 2,
                    ["pattern"] = action == "apply_gradient" || action == "apply_noise" ? JValue.CreateNull() : new JValue("CHECKERBOARD"),
                },
                parent + "/New.png"
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("occupied by a file", response.Value<string>("error"));
            Assert.AreEqual("Preserve existing parent file.", File.ReadAllText(Absolute(parent)));
            CollectionAssert.AreEqual(image, File.ReadAllBytes(Absolute(_path)));
            Assert.IsFalse(File.Exists(Absolute(parent + "/New.png")));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("create")]
        [TestCase("create_sprite")]
        [TestCase("apply_pattern")]
        [TestCase("apply_gradient")]
        [TestCase("apply_noise")]
        public void InvalidGenerationPaletteRejectsBeforePreparingOutputFolders(string action)
        {
            string parent = _root + "/InvalidPalette";
            var options = JObject.Parse("{width:2,height:2,palette:[[1,2,3],['bad',2,3]]}");
            if (action != "apply_gradient" && action != "apply_noise")
                options["pattern"] = "checkerboard";
            var response = Send(action, options, parent + "/New.png");

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("Invalid parameter", response.Value<string>("error"));
            Assert.IsFalse(Directory.Exists(Absolute(parent)));
            Assert.IsFalse(File.Exists(Absolute(parent + ".meta")));
            Assert.IsEmpty(AssetDatabase.AssetPathToGUID(parent, AssetPathToGUIDOptions.OnlyExistingAssets));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("create")]
        [TestCase("create_sprite")]
        public void MalformedImageHeaderRejectsBeforePreparingOutputFolders(string action)
        {
            string source = _root + "/Malformed.png";
            string parent = _root + "/MalformedImageOutput";
            File.WriteAllBytes(Absolute(source), new byte[] { 1, 2, 3, 4 });
            var response = Send(action, new JObject { ["imagePath"] = source }, parent + "/New.png");

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("PNG or JPEG", response.Value<string>("error"));
            Assert.IsFalse(Directory.Exists(Absolute(parent)));
            Assert.IsFalse(File.Exists(Absolute(parent + ".meta")));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(Absolute(source)));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("import_settings", "spritePivot")]
        [TestCase("as_sprite", "pivot")]
        public void PartialPivotStillKeepsExistingPivot(string container, string property)
        {
            var importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            importer.textureType = TextureImporterType.Sprite;
            importer.spritePivot = new Vector2(.25f, .75f);
            importer.SaveAndReimport();
            importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            Assert.AreEqual(new Vector2(.25f, .75f), importer.spritePivot, "The owned importer must retain the seeded pivot before dispatch.");
            var response = Send("set_import_settings", new JObject { [container] = new JObject { [property] = new JArray(0) } });
            Assert.IsTrue((bool)response["success"], response.ToString());
            importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            Assert.AreEqual(new Vector2(.25f, .75f), importer.spritePivot);
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("set_import_settings", "{isReadable:true}")]
        [TestCase("modify", "{isReadable:true}")]
        [TestCase("set_import_settings", "{spriteMeshType:'future-enum',isReadable:true}")]
        [TestCase("modify", "{spriteMeshType:'future-enum',isReadable:true}")]
        public void BasicImporterSettingsPreserveSpriteGeometry(string action, string json)
        {
            var importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            importer.textureType = TextureImporterType.Sprite;
            var seeded = new TextureImporterSettings();
            importer.ReadTextureSettings(seeded);
            seeded.spriteMeshType = SpriteMeshType.FullRect;
            seeded.spriteExtrude = 3;
            importer.SetTextureSettings(seeded);
            importer.SaveAndReimport();
            importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            var before = new TextureImporterSettings();
            importer.ReadTextureSettings(before);
            Assert.AreEqual(SpriteMeshType.FullRect, before.spriteMeshType);
            Assert.AreEqual(3u, before.spriteExtrude);
            string guid = AssetDatabase.AssetPathToGUID(_path);

            var response = Send(action, new JObject { ["import_settings"] = JObject.Parse(json) });

            Assert.IsTrue((bool)response["success"], response.ToString());
            importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            var after = new TextureImporterSettings();
            importer.ReadTextureSettings(after);
            Assert.AreEqual(before.spriteMeshType, after.spriteMeshType);
            Assert.AreEqual(before.spriteExtrude, after.spriteExtrude);
            Assert.IsTrue(importer.isReadable);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void UnknownEnumStillLeavesTheTypeUnchanged()
        {
            var importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            var type = importer.textureType;
            var response = Send("set_import_settings", JObject.Parse("{import_settings:{textureType:'future-enum',isReadable:true}}"));
            Assert.IsTrue((bool)response["success"], response.ToString());
            importer = AssetImporter.GetAtPath(_path) as TextureImporter;
            Assert.AreEqual(type, importer.textureType);
            Assert.IsTrue(importer.isReadable);
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("set_import_settings")]
        [TestCase("modify")]
        public void MixedImporterOutcomesReportRejectedAndActualAppliedSettings(string action)
        {
            // Given an owned imported image and valid plus rejected setting requests.
            byte[] source = File.ReadAllBytes(Absolute(_path));
            string guid = AssetDatabase.AssetPathToGUID(_path);
            var requested = JObject.Parse("{textureType:'future-enum',isReadable:true,unrecognizedSetting:42}");

            // When importer settings are applied through either public update path.
            var response = Send(action, new JObject { ["import_settings"] = requested });

            // Then valid partial writes remain, while rejected requests are visible.
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var report = response["data"]?["import_settings"];
            Assert.IsNotNull(report, "Importer outcomes must not be silently discarded.");
            Assert.IsTrue(JToken.DeepEquals(requested, report["requested"]));
            Assert.IsTrue(report["applied"].Value<bool>("isReadable"));
            Assert.IsTrue(report["effective"].Value<bool>("isReadable"));
            Assert.IsNotNull(report["rejected"]["textureType"]);
            Assert.IsNotNull(report["rejected"]["unrecognizedSetting"]);
            Assert.AreEqual("partial", report.Value<string>("status"));
            Assert.AreEqual(((TextureImporter)AssetImporter.GetAtPath(_path)).textureType.ToString(), report["effective"].Value<string>("textureType"));
            CollectionAssert.AreEqual(source, File.ReadAllBytes(Absolute(_path)));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void AssetModifyComparesNonemptySpritesheetByValue(bool dirty, bool changeName)
        {
            var importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Multiple;
#pragma warning disable CS0618 // Exercise the spritesheet property supported by manage_asset.modify.
            importer.spritesheet = new[]
            {
                new SpriteMetaData { name = "original", rect = new Rect(0, 0, 1, 1) },
            };
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
            importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            var requested = JArray.FromObject(importer.spritesheet, UnityJsonSerializer.Instance);
            Assert.AreEqual(1, requested.Count);
            if (changeName)
                requested[0]["name"] = "renamed";
            var metadata = File.ReadAllBytes(Absolute(_path) + ".meta");
            if (dirty)
            {
                importer.userData = "pending";
                EditorUtility.SetDirty(importer);
            }

            SpriteImportCounter.ArmedPath = _path;
            SpriteImportCounter.Count = 0;
            try
            {
                var response = JObject.FromObject(
                    ManageAsset.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify",
                            ["path"] = _path,
                            ["properties"] = new JObject { ["spritesheet"] = requested },
                        }
                    )
                );
                bool shouldSave = changeName && !dirty;
                Assert.AreEqual(!changeName || !dirty, response.Value<bool>("success"), response.ToString());
                Assert.AreEqual(shouldSave ? 1 : 0, SpriteImportCounter.Count);
                var observed = (TextureImporter)AssetImporter.GetAtPath(_path);
                Assert.AreEqual(shouldSave ? "renamed" : "original", observed.spritesheet.Single().name);
                Assert.AreEqual(dirty, EditorUtility.IsDirty(observed));
                if (dirty)
                    Assert.AreEqual("pending", observed.userData);
                if (!shouldSave)
                    CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Absolute(_path) + ".meta"));
            }
            finally
            {
                SpriteImportCounter.ArmedPath = null;
            }
#pragma warning restore CS0618
        }

        [TestCase("set_import_settings", true)]
        [TestCase("set_import_settings", false)]
        [TestCase("modify", true)]
        [TestCase("modify", false)]
        [TestCase("manage_asset", true)]
        [TestCase("manage_asset", false)]
        public void ImporterEditPreservesPendingChangesAndMeta(string entryPoint, bool change)
        {
            var importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            bool readable = importer.isReadable;
            byte[] metadata = File.ReadAllBytes(Absolute(_path) + ".meta");
            importer.userData = "pending inspector edit";
            EditorUtility.SetDirty(importer);
            var properties = new JObject { ["isReadable"] = change ? !readable : readable };

            var response =
                entryPoint == "manage_asset"
                    ? JObject.FromObject(
                        ManageAsset.HandleCommand(
                            new JObject
                            {
                                ["action"] = "modify",
                                ["path"] = _path,
                                ["properties"] = properties,
                            }
                        )
                    )
                    : Send(entryPoint, new JObject { ["import_settings"] = properties });

            Assert.AreEqual(!change, response.Value<bool>("success"), response.ToString());
            if (change)
                StringAssert.Contains("unsaved", response.Value<string>("error"));
            if (entryPoint != "manage_asset")
            {
                var report = response["data"]["import_settings"];
                Assert.IsFalse(report.Value<bool>("reimported"));
                Assert.IsFalse(report.Value<bool>("persisted"));
            }
            var observed = (TextureImporter)AssetImporter.GetAtPath(_path);
            Assert.AreEqual(readable, observed.isReadable);
            Assert.AreEqual("pending inspector edit", observed.userData);
            Assert.IsTrue(EditorUtility.IsDirty(observed));
            CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Absolute(_path) + ".meta"));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("modify")]
        [TestCase("create")]
        public void ReplacingTextureSourcePreservesPendingImporterEdits(string action)
        {
            byte[] source = File.ReadAllBytes(Absolute(_path));
            byte[] metadata = File.ReadAllBytes(Absolute(_path) + ".meta");
            var importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            importer.userData = "pending source edit";
            EditorUtility.SetDirty(importer);
            var options = new JObject { ["import_settings"] = new JObject { ["isReadable"] = !importer.isReadable } };
            if (action == "modify")
                options["setPixels"] = new JObject { ["color"] = new JArray(255, 0, 0, 255) };
            else
                options["fillColor"] = new JArray(255, 0, 0, 255);

            var response = Send(action, options);

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("unsaved", response.Value<string>("error"));
            Assert.IsFalse(response["data"].Value<bool>("source_saved"));
            var observed = AssetImporter.GetAtPath(_path);
            Assert.AreEqual("pending source edit", observed.userData);
            Assert.IsTrue(EditorUtility.IsDirty(observed));
            CollectionAssert.AreEqual(source, File.ReadAllBytes(Absolute(_path)));
            CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Absolute(_path) + ".meta"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ImportReportDistinguishesNoOpAndRealChange(bool readable)
        {
            // Given a freshly imported unreadable texture.
            var importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            Assert.IsFalse(importer.isReadable);
            byte[] metadata = File.ReadAllBytes(Absolute(_path) + ".meta");

            // When the request either matches current state or changes it.
            var response = Send("set_import_settings", new JObject { ["import_settings"] = new JObject { ["isReadable"] = readable } });

            // Then reported change and effective value agree with a fresh native importer.
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var report = response["data"]?["import_settings"];
            Assert.IsNotNull(report);
            Assert.AreEqual(readable, report.Value<bool>("changed"));
            Assert.AreEqual(readable, report["effective"].Value<bool>("isReadable"));
            Assert.AreEqual(readable ? "applied" : "unchanged", report["per_setting"]["isReadable"].Value<string>("status"));
            if (!readable)
                CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Absolute(_path) + ".meta"));
            LogAssert.NoUnexpectedReceived();
        }

        [TestCase("anisoLevel", "17")]
        [TestCase("compressionQuality", "101")]
        [TestCase("maxTextureSize", "33")]
        [TestCase("spriteExtrude", "-1")]
        [TestCase("spritePixelsPerUnit", "0")]
        public void InvalidImporterRangeRejectsBeforeAnyAcceptedSettingMutates(string key, string json)
        {
            // Given a range violation following an otherwise valid change.
            var settings = new JObject { ["isReadable"] = true, [key] = JToken.Parse(json) };

            // When preflight validates all scalar values, then no changes are permitted.
            AssertRejectedWithoutChanges("set_import_settings", new JObject { ["import_settings"] = settings });
        }

        [Test]
        public void UndefinedNumericEnumIsRejectedWhileValidSettingApplies()
        {
            // Given an integer that is not defined by this Editor's enum.
            var before = ((TextureImporter)AssetImporter.GetAtPath(_path)).filterMode;

            // When a valid readable setting accompanies it.
            var response = Send("set_import_settings", JObject.Parse("{import_settings:{filterMode:999,isReadable:true}}"));

            // Then the enum is explicitly rejected rather than assigned as a native value.
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(before, ((TextureImporter)AssetImporter.GetAtPath(_path)).filterMode);
            Assert.IsNotNull(response["data"]?["import_settings"]?["rejected"]?["filterMode"]);
            Assert.IsTrue(((TextureImporter)AssetImporter.GetAtPath(_path)).isReadable);
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void PlatformOverrideReportsFreshNativeSettingsAndPreservesSource()
        {
            // Given a platform override request for the owned image.
            byte[] source = File.ReadAllBytes(Absolute(_path));
            string guid = AssetDatabase.AssetPathToGUID(_path);
            var options = JObject.Parse(
                "{import_settings:{platformSettings:{Standalone:{overridden:true,maxTextureSize:64,format:'RGBA32',textureCompression:'Uncompressed'}}}}"
            );

            // When the override is saved and reimported.
            var response = Send("set_import_settings", options);

            // Then actual native override values agree with the serialized readback.
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var platform = ((TextureImporter)AssetImporter.GetAtPath(_path)).GetPlatformTextureSettings("Standalone");
            Assert.IsTrue(platform.overridden);
            Assert.AreEqual(64, platform.maxTextureSize);
            Assert.AreEqual(TextureImporterFormat.RGBA32, platform.format);
            var report = response["data"]?["import_settings"];
            Assert.IsNotNull(report);
            Assert.AreEqual(platform.maxTextureSize, report["effective"]["platformSettings"]["Standalone"].Value<int>("maxTextureSize"));
            Assert.AreEqual(platform.format.ToString(), report["effective"]["platformSettings"]["Standalone"].Value<string>("format"));
            CollectionAssert.AreEqual(source, File.ReadAllBytes(Absolute(_path)));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void DisabledOverrideReportsInheritedEffectiveValuesSeparatelyFromStoredValues()
        {
            // Given an existing native override with a value different from the default.
            var importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            var platform = importer.GetPlatformTextureSettings("Standalone");
            platform.overridden = true;
            platform.maxTextureSize = 64;
            importer.SetPlatformTextureSettings(platform);
            importer.SaveAndReimport();

            // When the override is disabled while its stored size is updated.
            var response = Send(
                "set_import_settings",
                JObject.Parse("{import_settings:{platformSettings:{Standalone:{overridden:false,maxTextureSize:128}}}}")
            );

            // Then effective values come from the native default, not the requested copy.
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            importer = (TextureImporter)AssetImporter.GetAtPath(_path);
            Assert.IsFalse(importer.GetPlatformTextureSettings("Standalone").overridden);
            var report = response["data"]?["import_settings"];
            Assert.IsNotNull(report);
            Assert.AreEqual(
                importer.GetDefaultPlatformTextureSettings().maxTextureSize,
                report["effective"]["platformSettings"]["Standalone"].Value<int>("maxTextureSize")
            );
            Assert.AreEqual(
                importer.GetPlatformTextureSettings("Standalone").maxTextureSize,
                report["platform_overrides"]["Standalone"]["stored"].Value<int>("maxTextureSize")
            );
            LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void UnsupportedPlatformAndSettingAreExplicitlyRejectedWithoutMasqueradingAsChange()
        {
            // Given settings the Editor/tool contract does not support.
            var options = JObject.Parse("{import_settings:{unrecognizedSetting:true,platformSettings:{FutureConsole:{overridden:true}}}}");
            byte[] metadata = File.ReadAllBytes(Absolute(_path) + ".meta");

            // When every requested setting is rejected.
            var response = Send("set_import_settings", options);

            // Then the response exposes rejection and preserves the original importer metadata.
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            var report = response["data"]?["import_settings"];
            Assert.IsNotNull(report);
            Assert.AreEqual("rejected", report.Value<string>("status"));
            Assert.IsFalse(report.Value<bool>("changed"));
            Assert.IsNotNull(report["rejected"]["unrecognizedSetting"]);
            Assert.IsNotNull(report["rejected"]["platformSettings.FutureConsole"]);
            CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Absolute(_path) + ".meta"));
            LogAssert.NoUnexpectedReceived();
        }
    }
}
