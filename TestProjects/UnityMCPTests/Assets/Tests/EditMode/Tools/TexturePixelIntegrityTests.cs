using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Rendering;

namespace MCPForUnityTests.EditMode.Tools
{
    public class TexturePixelIntegrityTests
    {
        private Texture2D _texture;

        [SetUp]
        public void SetUp()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                Assert.Ignore("Texture pixel tests require a graphics device.");
            _texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            TextureOps.FillTexture(_texture, new Color32(20, 30, 40, 255));
        }

        [Test]
        public void PixelEditsUseHighestJpegQualityButKeepTheCreationDefault()
        {
            _texture.Apply();
            CollectionAssert.AreEqual(_texture.EncodeToJPG(100), TextureOps.EncodeTexture(_texture, "Assets/Test.jpg", true));
            CollectionAssert.AreEqual(_texture.EncodeToJPG(), TextureOps.EncodeTexture(_texture, "Assets/Test.jpeg"));
        }

        [TearDown]
        public void TearDown()
        {
            if (_texture != null)
                Object.DestroyImmediate(_texture);
        }

        [Test]
        public void RgbaFillDoesNotAllocateAnImageSizedManagedBuffer()
        {
            var texture = new Texture2D(512, 512, TextureFormat.RGBA32, false);
            try
            {
                var color = new Color32(19, 41, 83, 127);
                TextureOps.FillTexture(texture, color);
                Assert.Greater(ManagedAllocation.Count(() => System.GC.KeepAlive(new byte[65536])), 0);
                long allocated = ManagedAllocation.Count(() => TextureOps.FillTexture(texture, color));
                Assert.That(allocated, Is.EqualTo(0), "RGBA32 fill must write to the owned pixel storage.");
                foreach (var pixel in texture.GetPixels32())
                    Assert.AreEqual(color, pixel);
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        [TestCase("[[1,2,3],false]")]
        [TestCase("[[1,2,3],['bad',2,3]]")]
        [TestCase("[[1,2,3],[NaN,2,3]]")]
        [TestCase("[[1,2,3],[Infinity,2,3]]")]
        [TestCase("[[1,2,3]]")]
        [TestCase("'base64:AQI='")]
        [TestCase("'base64:!!!!'")]
        [TestCase("{}")]
        [TestCase("null")]
        public void InvalidPayloadPreservesEveryPixel(string json)
        {
            var before = _texture.GetPixels32();
            Assert.Catch(() => TextureOps.ApplyPixelDataToRegion(_texture, JToken.Parse(json), 0, 0, 2, 1));
            CollectionAssert.AreEqual(before, _texture.GetPixels32());
        }

        [TestCase("modify")]
        [TestCase("create")]
        [TestCase("create_sprite")]
        public void EditsNeverReencodeHighPrecisionSourcesInPlace(string action)
        {
            string path = "Assets/__McpPrecision_" + System.Guid.NewGuid().ToString("N") + ".png";
            var png = System.Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACEAYAAAAiJtFnAAAAD0lEQVR4nGMQ0EaFDOgCAD36A7EwZrqHAAAAAElFTkSuQmCC");
            try
            {
                System.IO.File.WriteAllBytes(path, png);
                UnityEditor.AssetDatabase.ImportAsset(path, UnityEditor.ImportAssetOptions.ForceSynchronousImport);
                var parameters = new JObject { ["action"] = action, ["path"] = path };
                if (action == "modify")
                    parameters["setPixels"] = JObject.Parse("{x:0,y:0,width:1,height:1,color:[255,0,0,255]}");
                else
                    parameters["imagePath"] = path;
                var response = JObject.FromObject(ManageTexture.HandleCommand(parameters));
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains(action == "modify" ? "16-bit" : "different output path", response.ToString());
                CollectionAssert.AreEqual(png, System.IO.File.ReadAllBytes(path));
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase("pixels", "[[1,2,3,255]]")]
        [TestCase("pixels", "'base64:AQID/w=='")]
        [TestCase("color", "[1,2,3,255]")]
        public void PublicRegionUpdateWritesOnlyTheSelectedSourcePixel(string key, string payload)
        {
            string path = "Assets/__RegionUpdate_" + System.Guid.NewGuid().ToString("N") + ".png";
            Texture2D decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                System.IO.File.WriteAllBytes(path, _texture.EncodeToPNG());
                UnityEditor.AssetDatabase.ImportAsset(path, UnityEditor.ImportAssetOptions.ForceSynchronousImport);
                var region = new JObject
                {
                    ["x"] = 1,
                    ["y"] = 0,
                    ["width"] = 1,
                    ["height"] = 1,
                    [key] = JToken.Parse(payload),
                };
                var result = JObject.FromObject(
                    ManageTexture.HandleCommand(
                        new JObject
                        {
                            ["action"] = "modify",
                            ["path"] = path,
                            [key == "color" ? "setPixels" : "set_pixels"] = region,
                        }
                    )
                );
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.IsTrue(ImageConversion.LoadImage(decoded, System.IO.File.ReadAllBytes(path)));
                var before = new Color32(20, 30, 40, 255);
                CollectionAssert.AreEqual(new[] { before, new Color32(1, 2, 3, 255), before, before }, decoded.GetPixels32());
            }
            finally
            {
                Object.DestroyImmediate(decoded);
                UnityEditor.AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase("apply_noise", "false")]
        [TestCase("apply_noise", "null")]
        [TestCase("apply_gradient", "false")]
        [TestCase("apply_gradient", "null")]
        [TestCase("apply_gradient", "true")]
        [TestCase("apply_gradient", "{pixels_per_unit:37}")]
        [TestCase("apply_noise", "{pixelsPerUnit:37}")]
        public void ProceduralSpriteOptInSurvivesReimport(string action, string sprite)
        {
            string path = "Assets/__ProceduralSprite_" + System.Guid.NewGuid().ToString("N") + ".png";
            try
            {
                var result = JObject.FromObject(
                    ManageTexture.HandleCommand(
                        new JObject
                        {
                            ["action"] = action,
                            ["path"] = path,
                            ["width"] = 8,
                            ["height"] = 8,
                            ["as_sprite"] = JToken.Parse(sprite),
                        }
                    )
                );
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                UnityEditor.AssetDatabase.ImportAsset(path, UnityEditor.ImportAssetOptions.ForceUpdate | UnityEditor.ImportAssetOptions.ForceSynchronousImport);
                var importer = (UnityEditor.TextureImporter)UnityEditor.AssetImporter.GetAtPath(path);
                bool configured = sprite.StartsWith("{");
                Assert.AreEqual(
                    sprite == "true" || configured ? UnityEditor.TextureImporterType.Sprite : UnityEditor.TextureImporterType.Default,
                    importer.textureType
                );
                if (configured)
                    Assert.AreEqual(37, importer.spritePixelsPerUnit);
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void RawImageAndGradientAliasesPersistTheRequestedPixels()
        {
            string root = "Assets/__TextureAlias_" + System.Guid.NewGuid().ToString("N");
            UnityEditor.AssetDatabase.CreateFolder("Assets", System.IO.Path.GetFileName(root));
            var decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                string input = root + "/Input.png";
                System.IO.File.WriteAllBytes(input, _texture.EncodeToPNG());
                UnityEditor.AssetDatabase.ImportAsset(input);
                string copied = root + "/Copy.png";
                var copy = JObject.FromObject(
                    ManageTexture.HandleCommand(
                        new JObject
                        {
                            ["action"] = "create",
                            ["path"] = copied,
                            ["image_path"] = input,
                            ["fill_color"] = JValue.CreateNull(),
                            ["import_settings"] = JValue.CreateNull(),
                        }
                    )
                );
                Assert.IsTrue(copy.Value<bool>("success"), copy.ToString());
                Assert.IsTrue(ImageConversion.LoadImage(decoded, System.IO.File.ReadAllBytes(copied)));
                Assert.AreEqual(2, decoded.width);
                CollectionAssert.AreEqual(_texture.GetPixels32(), decoded.GetPixels32());
                foreach (string alias in new[] { "gradient_type", "gradientType" })
                {
                    var path = root + "/" + alias + ".png";
                    var result = JObject.FromObject(
                        ManageTexture.HandleCommand(
                            new JObject
                            {
                                ["action"] = "apply_gradient",
                                ["path"] = path,
                                ["width"] = 8,
                                ["height"] = 8,
                                [alias] = "radial",
                            }
                        )
                    );
                    Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                }
                CollectionAssert.AreEqual(System.IO.File.ReadAllBytes(root + "/gradientType.png"), System.IO.File.ReadAllBytes(root + "/gradient_type.png"));
            }
            finally
            {
                Object.DestroyImmediate(decoded);
                UnityEditor.AssetDatabase.DeleteAsset(root);
            }
        }

        [Test]
        public void NegativeOriginUsesTheCorrectSourcePixel()
        {
            TextureOps.ApplyPixelDataToRegion(_texture, JArray.Parse("[[1,2,3],[4,5,6]]"), -1, 0, 2, 1);
            var after = _texture.GetPixels32();
            Assert.AreEqual(new Color32(4, 5, 6, 255), after[0]);
            Assert.AreEqual(new Color32(20, 30, 40, 255), after[1]);
        }

        [Test]
        public void FullyOutsideRegionPreservesEveryPixel()
        {
            var before = _texture.GetPixels32();
            TextureOps.ApplyPixelDataToRegion(_texture, JArray.Parse("[[1,2,3]]"), int.MaxValue, 0, 1, 1);
            CollectionAssert.AreEqual(before, _texture.GetPixels32());
        }

        [Test]
        public void OverflowingRequestedCountRejectsBeforeAnyPixelChanges()
        {
            var before = _texture.GetPixels32();
            Assert.Catch(() => TextureOps.ApplyPixelDataToRegion(_texture, JArray.Parse("[[1,2,3]]"), 0, 0, int.MaxValue, int.MaxValue));
            CollectionAssert.AreEqual(before, _texture.GetPixels32());
        }

        [TestCase("'AQIDBA=='")]
        [TestCase("'base64:AQIDBA=='")]
        [TestCase("[['1','2','3','4']]")]
        public void CreatePixelHelperAcceptsExistingArrayAndBase64Forms(string json)
        {
            TextureOps.ApplyPixelData(_texture, JToken.Parse(json), 1, 1);
            Assert.AreEqual(new Color32(1, 2, 3, 4), _texture.GetPixels32()[0]);
        }

        [TestCase(-1, -1)]
        [TestCase(0, 0)]
        [TestCase(1, 1)]
        [TestCase(-1, 1)]
        [TestCase(1, -1)]
        [TestCase(2, 0)]
        [TestCase(0, 2)]
        [TestCase(int.MinValue, int.MinValue)]
        [TestCase(int.MaxValue, int.MaxValue)]
        public void ClippedArrayAndBase64PreserveRowOrderAndOutsidePixels(int x, int y)
        {
            var colors = new JArray();
            var bytes = new byte[3 * 3 * 4];
            for (int i = 0; i < 9; i++)
            {
                byte red = (byte)(i + 1);
                colors.Add(new JArray(red, 10, 20, 255));
                bytes[i * 4] = red;
                bytes[i * 4 + 1] = 10;
                bytes[i * 4 + 2] = 20;
                bytes[i * 4 + 3] = 255;
            }
            foreach (var payload in new JToken[] { colors, new JValue("base64:" + System.Convert.ToBase64String(bytes)) })
            {
                TextureOps.FillTexture(_texture, new Color32(20, 30, 40, 255));
                TextureOps.ApplyPixelDataToRegion(_texture, payload, x, y, 3, 3);
                var after = _texture.GetPixels32();
                for (int py = 0; py < 2; py++)
                {
                    for (int px = 0; px < 2; px++)
                    {
                        long sourceX = (long)px - x,
                            sourceY = (long)py - y;
                        var expected =
                            sourceX >= 0 && sourceX < 3 && sourceY >= 0 && sourceY < 3
                                ? new Color32((byte)(sourceY * 3 + sourceX + 1), 10, 20, 255)
                                : new Color32(20, 30, 40, 255);
                        Assert.AreEqual(expected, after[py * 2 + px]);
                    }
                }
            }
        }

        [TestCase(-1)]
        [TestCase(int.MaxValue)]
        public void InvalidInvisibleColorsStillRejectBeforeAnyPixelChanges(int x)
        {
            var before = _texture.GetPixels32();
            Assert.Catch(() => TextureOps.ApplyPixelDataToRegion(_texture, JArray.Parse("[['bad',2,3],[4,5,6]]"), x, 0, 2, 1));
            CollectionAssert.AreEqual(before, _texture.GetPixels32());
        }

        [TestCase(TextureFormat.RGB24)]
        [TestCase(TextureFormat.ARGB32)]
        [TestCase(TextureFormat.RGBA32)]
        public void PixelRegionsWorkWithLoadedPngAndJpegFormats(TextureFormat format)
        {
            var texture = new Texture2D(2, 2, format, false);
            try
            {
                foreach (
                    var payload in new JToken[]
                    {
                        JArray.Parse("[[1,2,3,255],[4,5,6,255]]"),
                        new JValue("base64:" + System.Convert.ToBase64String(new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 })),
                    }
                )
                {
                    TextureOps.ApplyPixelDataToRegion(texture, payload, 1, 0, 1, 2);
                    var after = texture.GetPixels32();
                    Assert.AreEqual(new Color32(1, 2, 3, 255), after[1]);
                    Assert.AreEqual(new Color32(4, 5, 6, 255), after[3]);
                }
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        [TestCase("en-US", "CHECKERBOARD")]
        [TestCase("en-US", "cHeCkErBoArD")]
        [TestCase("en-US", "STRIPES_H")]
        [TestCase("en-US", "UNKNOWN")]
        [TestCase("tr-TR", "STRIPES")]
        [TestCase("tr-TR", "GRID")]
        public void PatternApplicationPreservesCurrentCultureCasingAndUnknownFallback(string culture, string pattern)
        {
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
                var method = typeof(ManageTexture).GetMethod(
                    "ApplyPatternToTexture",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
                );
                Assert.IsNotNull(method);
                var palette = new System.Collections.Generic.List<Color32> { new Color32(20, 30, 40, 255), new Color32(255, 0, 0, 255) };
                method.Invoke(null, new object[] { _texture, pattern.ToLower(), palette, 1 });
                var expected = _texture.GetPixels32();

                method.Invoke(null, new object[] { _texture, pattern, palette, 1 });

                CollectionAssert.AreEqual(expected, _texture.GetPixels32());
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }

        [Test]
        public void NullPatternApplicationStillRejectsBeforeChangingPixels()
        {
            var before = _texture.GetPixels32();
            var method = typeof(ManageTexture).GetMethod(
                "ApplyPatternToTexture",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
            );
            Assert.IsNotNull(method);
            var palette = new System.Collections.Generic.List<Color32> { new Color32(255, 0, 0, 255) };

            var error = Assert.Throws<System.Reflection.TargetInvocationException>(() => method.Invoke(null, new object[] { _texture, null, palette, 1 }));

            Assert.IsInstanceOf<System.NullReferenceException>(error.InnerException);
            CollectionAssert.AreEqual(before, _texture.GetPixels32());
        }

        [TestCase(32768)]
        [TestCase(46341)]
        [TestCase(int.MaxValue)]
        public void LargeDotSizesDoNotOverflowDistanceCalculations(int size)
        {
            var method = typeof(ManageTexture).GetMethod("GetPatternColor", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var background = new Color32(20, 30, 40, 255);
            var palette = new System.Collections.Generic.List<Color32> { background, new Color32(255, 0, 0, 255) };
            var actual = method.Invoke(null, new object[] { 0, 0, "dots", palette, size, 2, 2 });
            Assert.AreEqual(background, actual);
        }
    }
}
