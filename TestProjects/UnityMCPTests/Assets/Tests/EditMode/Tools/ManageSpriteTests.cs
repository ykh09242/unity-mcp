using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Sprite2D;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.SceneManagement;
using UnityEngine;
using static MCPForUnityTests.Editor.TestUtilities;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManageSpriteTests
    {
        private const string TempRoot = "Assets/Temp/ManageSpriteTests";

        // Each cell is 16x16, so a 4x2 sheet is 64x32. Small enough to import fast,
        // big enough that a wrong row/column order is visible in the rects.
        private const int Cell = 16;

        [SetUp]
        public void SetUp() => EnsureFolder(TempRoot);

        [TearDown]
        public void TearDown()
        {
            if (AssetDatabase.IsValidFolder(TempRoot))
                AssetDatabase.DeleteAsset(TempRoot);
            CleanupEmptyParentFolders(TempRoot);
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        /// <summary>
        /// Writes a real PNG into the project and imports it, so the tools run against
        /// an actual TextureImporter rather than a stand-in.
        /// </summary>
        private static string CreateSheet(string name, int cols, int rows)
        {
            var tex = new Texture2D(cols * Cell, rows * Cell, TextureFormat.RGBA32, false);
            var pixels = new Color32[tex.width * tex.height];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = new Color32(255, 0, 0, 255);
            tex.SetPixels32(pixels);
            tex.Apply();

            string assetPath = $"{TempRoot}/{name}.png";
            string sysPath = Path.Combine(Directory.GetParent(Application.dataPath).FullName, assetPath);
            File.WriteAllBytes(sysPath, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);

            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);

            // Only the asset's existence: the texture is still Default-type here, and that
            // import rescales a non-power-of-two sheet. Slice() asserts the frame count.
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath), $"fixture: {assetPath} did not import");
            return assetPath;
        }

        /// <summary>
        /// A square PNG of incompressible noise, used to exceed the inline-image ceiling.
        /// Written through the same import path as CreateSheet.
        /// </summary>
        private static string CreateNoiseSheet(string name, int side, bool assertOverCeiling = true)
        {
            var tex = new Texture2D(side, side, TextureFormat.RGBA32, false);
            var pixels = new Color32[side * side];
            uint state = 0x13579BDFu; // fixed seed: the file size must not vary between runs
            for (int i = 0; i < pixels.Length; i++)
            {
                state = state * 1664525u + 1013904223u;
                pixels[i] = new Color32((byte)(state >> 24), (byte)(state >> 16), (byte)(state >> 8), 255);
            }
            tex.SetPixels32(pixels);
            tex.Apply();

            string assetPath = $"{TempRoot}/{name}.png";
            string sysPath = Path.Combine(Directory.GetParent(Application.dataPath).FullName, assetPath);
            File.WriteAllBytes(sysPath, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);

            // Asserts which side of SpriteImportSetup's 4 MB ceiling this landed on rather
            // than trusting the compressor; changing that ceiling breaks these lines loudly.
            if (assertOverCeiling)
                Assert.Greater(new FileInfo(sysPath).Length, 4 * 1024 * 1024, "fixture: the noise sheet must exceed the inline-image ceiling");
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
            return assetPath;
        }

        /// <summary>A flat sheet of an exact pixel size, for grids that do not divide evenly.</summary>
        private static string CreateSheetOfSize(string name, int width, int height)
        {
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false);
            var pixels = new Color32[width * height];
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = new Color32(255, 0, 0, 255);
            tex.SetPixels32(pixels);
            tex.Apply();

            string assetPath = $"{TempRoot}/{name}.png";
            string sysPath = Path.Combine(Directory.GetParent(Application.dataPath).FullName, assetPath);
            File.WriteAllBytes(sysPath, tex.EncodeToPNG());
            // A Texture2D built in an EditMode test is not collected on its own.
            Object.DestroyImmediate(tex);

            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
            return assetPath;
        }

        private static JObject Run(JObject p) => ToJObject(ManageSprite.HandleCommand(p));

        private static string ErrorText(JObject result) => result.Value<string>("message") ?? "";

        private static JObject Slice(string path, int cols, int rows)
        {
            var result = Run(
                new JObject
                {
                    ["action"] = "slice_sheet",
                    ["path"] = path,
                    ["cols"] = cols,
                    ["rows"] = rows,
                }
            );
            // The refusal tests call this helper too and check the failure themselves.
            if (result.Value<bool>("success"))
                Assert.AreEqual(cols * rows, SpritesOf(path).Length, "fixture: slice_sheet produced fewer frames than the grid asked for");
            return result;
        }

        /// <summary>The sliced frames, in the natural order their names imply.</summary>
        private static Sprite[] SpritesOf(string path) =>
            AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().OrderBy(s => int.Parse(s.name.Split('_').Last())).ToArray();

        /// <summary>
        /// Lowers Max Size until the import is smaller than the file, the case where the
        /// imported texture size and the source pixels that sprite rects use stop agreeing.
        /// </summary>
        private static void ShrinkImport(string path, int maxSize, int expectedImportedWidth)
        {
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.maxTextureSize = maxSize;
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
            Assert.AreEqual(
                expectedImportedWidth,
                AssetDatabase.LoadAssetAtPath<Texture2D>(path).width,
                "fixture: Max Size must make the import smaller than the source"
            );
        }

        /// <summary>Every importer field slice_sheet writes, as one comparable string.</summary>
        private static string ImportState(string path)
        {
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
#pragma warning disable CS0618 // same API the tool writes through
            int slices = importer.spritesheet.Length;
#pragma warning restore CS0618
            return $"type={importer.textureType} npot={importer.npotScale} mode={importer.spriteImportMode} " + $"filter={importer.filterMode} slices={slices}";
        }

        // =====================================================================
        // Dispatch
        // =====================================================================

        [Test]
        public void HandleCommand_MissingAction_ReturnsError()
        {
            var result = Run(new JObject());
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("'action' is required"));
        }

        [Test]
        public void HandleCommand_UnknownAction_NamesTheValidOnes()
        {
            var result = Run(new JObject { ["action"] = "not_an_action" });
            Assert.IsFalse(result.Value<bool>("success"));
            // Listing the alternatives is the difference between a dead end and a retry.
            Assert.That(ErrorText(result), Does.Contain("slice_sheet"));
            Assert.That(ErrorText(result), Does.Contain("full_setup"));
        }

        [TestCase("get_info", "Assets/bad?.png")]
        [TestCase("get_info", "C:/outside.png")]
        [TestCase("get_info", "Packages/com.test/hero.png")]
        public void HandleCommand_InvalidAssetPath_ReturnsBadParamWithoutLoggingAnInternalError(string action, string path)
        {
            var result = Run(new JObject { ["action"] = action, ["path"] = path });
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("BAD_PARAM"));
            Assert.That(result["diagnostics"].ToString(), Does.Not.Contain("INTERNAL"));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase("overwrite")]
        [TestCase("add_to_scene")]
        public void FullSetup_InvalidFlag_IsRefusedBeforeChangingTheImporter(string key)
        {
            string path = CreateSheet("bad_flag", 4, 2);
            string before = ImportState(path);
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    [key] = "maybe",
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("BAD_PARAM"));
            Assert.AreEqual(before, ImportState(path));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        private static IEnumerable<TestCaseData> NonStringSettings()
        {
            foreach (string key in new[] { "output_dir", "controller_path", "animation_name", "base_name" })
            foreach (JToken token in new JToken[] { new JValue(0), new JValue(false), new JArray("walk"), new JObject() })
                yield return new TestCaseData(key, token).SetName($"FullSetup_NonString_{key}_{token.Type}_DoesNotMutate");
        }

        [TestCaseSource(nameof(NonStringSettings))]
        public void FullSetup_NonStringSetting_IsRefusedBeforeChangingImporterOrWritingAssets(string key, JToken value)
        {
            string path = CreateSheet("string_preflight", 4, 1);
            string before = ImportState(path);
            string outputDir = $"{TempRoot}/Refused/Nested";
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["output_dir"] = outputDir,
                    [key] = value.DeepClone(),
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain($"'{key}' must be a string"));
            Assert.That(result["diagnostics"].ToString(), Does.Not.Contain("INTERNAL"));
            Assert.AreEqual(before, ImportState(path));
            Assert.IsEmpty(AssetDatabase.FindAssets("t:AnimationClip", new[] { TempRoot }));
            Assert.IsEmpty(AssetDatabase.FindAssets("t:AnimatorController", new[] { TempRoot }));
            Assert.IsFalse(Directory.Exists(AssetPathUtility.GetFullAssetPath($"{TempRoot}/Refused")));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase("slice_sheet", "base_name")]
        [TestCase("setup_clips", "output_dir")]
        public void SpriteAction_NonStringSetting_IsRefusedBeforeWriting(string action, string key)
        {
            string path = CreateSheet("setting_type", 4, 1);
            if (action == "setup_clips")
                Slice(path, 4, 1);
            string before = ImportState(path);
            var result = Run(
                new JObject
                {
                    ["action"] = action,
                    ["path"] = path,
                    ["cols"] = 4,
                    ["clips"] = OneClip("walk", 0, 3),
                    [key] = false,
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain($"'{key}' must be a string"));
            Assert.AreEqual(before, ImportState(path));
            Assert.IsEmpty(AssetDatabase.FindAssets("t:AnimationClip", new[] { TempRoot }));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase("base_name")]
        [TestCase("output_dir")]
        [TestCase("controller_path")]
        [TestCase("animation_name")]
        public void FullSetup_NullOptionalString_UsesTheDocumentedDefault(string key)
        {
            string path = CreateSheet("null_string", 4, 1);
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    [key] = JValue.CreateNull(),
                }
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual($"{TempRoot}/null_string_Controller.controller", result.Value<string>("controller_path"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/null_string.anim"));
            Assert.AreEqual("null_string_0", SpritesOf(path).First().name);
        }

        [Test]
        public void SetupClips_NullOutputDirectory_UsesTheSpriteFolder()
        {
            string path = CreateSheet("null_clip_dir", 4, 1);
            Slice(path, 4, 1);
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["clips"] = OneClip("walk", 0, 3),
                    ["output_dir"] = JValue.CreateNull(),
                }
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(1, result.Value<int>("clip_count"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim"));
        }

        private static IEnumerable<TestCaseData> NonStringClipNames()
        {
            foreach (JToken token in new JToken[] { new JValue(0), new JValue(false), new JArray("walk"), new JObject() })
                yield return new TestCaseData(token).SetName($"SetupClips_NonStringName_{token.Type}_IsSkipped");
        }

        [TestCaseSource(nameof(NonStringClipNames))]
        public void SetupClips_NonStringName_IsSkippedWithoutCreatingTheOutputFolder(JToken name)
        {
            string path = CreateSheet("name_type", 4, 1);
            Slice(path, 4, 1);
            string outputDir = $"{TempRoot}/Refused/Nested";
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["output_dir"] = outputDir,
                    ["clips"] = new JArray(new JObject { ["name"] = name.DeepClone() }),
                }
            );

            Assert.IsTrue(result.Value<bool>("success"), "Per-clip refusal stays a warning.");
            Assert.AreEqual(0, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_NAME"));
            Assert.IsEmpty(AssetDatabase.FindAssets("t:AnimationClip", new[] { TempRoot }));
            Assert.IsFalse(Directory.Exists(AssetPathUtility.GetFullAssetPath($"{TempRoot}/Refused")));
        }

        [Test]
        public void SetupClips_NonStringNameBetweenValidClips_PreservesPartialSuccess()
        {
            string path = CreateSheet("partial_name", 4, 1);
            Slice(path, 4, 1);
            var clips = OneClip("idle", 0, 1);
            clips.Add(new JObject { ["name"] = false });
            clips.Add(
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 2,
                    ["end_frame"] = 3,
                    ["loop"] = false,
                }
            );
            var result = SetupClips(path, clips);

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(2, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_NAME"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/idle.anim"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim"));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath($"{TempRoot}/False.anim"));
        }

        [Test]
        public void SetupController_NonStringClipName_IsSkippedBeforeWriting()
        {
            var clips = BuildClips("controller_name_type", "idle");
            ((JObject)clips[0])["name"] = new JObject();
            var result = SetupController(clips);

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_NAME"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("NO_CLIPS"));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath($"{TempRoot}/Hero.controller"));
        }

        [Test]
        public void SetupController_NonStringClipPath_IsSkippedWithTheParameterWarning()
        {
            var clips = BuildClips("controller_path_type", "idle");
            ((JObject)clips[0])["path"] = 0;
            var result = SetupController(clips);

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_PATH"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("'path' must be a string"));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath($"{TempRoot}/Hero.controller"));
        }

        [Test]
        public void FullSetup_ExplicitClips_KeepIgnoringTheUnusedAnimationName()
        {
            string path = CreateSheet("unused_name", 4, 1);
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["clips"] = OneClip("walk", 0, 3),
                    ["animation_name"] = false,
                }
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim"));
        }

        // =====================================================================
        // get_info
        // =====================================================================

        [Test]
        public void GetInfo_MissingPath_ReturnsError()
        {
            var result = Run(new JObject { ["action"] = "get_info" });
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("'path' is required"), "success alone would also be false on the importer-not-found branch");
        }

        [Test]
        public void GetInfo_PathIsNotATexture_ReturnsError()
        {
            var result = Run(new JObject { ["action"] = "get_info", ["path"] = $"{TempRoot}/nothing_here.png" });
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("TextureImporter"));
        }

        [Test]
        public void GetInfo_ReportsTheTextureDimensions()
        {
            string path = CreateSheet("info", 4, 2);
            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(4 * Cell, result.Value<int>("width"));
            Assert.AreEqual(2 * Cell, result.Value<int>("height"));
        }

        [Test]
        public void GetInfo_SheetLargerThanMaxSize_ReportsTheSourceSize()
        {
            // A caller sizes its grid from these numbers and slice_sheet cuts in source
            // pixels, so reporting the shrunken import would hand it the wrong frame size.
            string path = CreateSheet("maxsize_info", 8, 1);
            ShrinkImport(path, 32, 32);

            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(8 * Cell, result.Value<int>("width"));
            Assert.AreEqual(Cell, result.Value<int>("height"));
        }

        [Test]
        public void GetInfo_OnAnUnslicedSheet_ReportsNoSlices()
        {
            string path = CreateSheet("unsliced", 4, 2);
            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            Assert.IsNotNull(result["slice_count"], "an absent field also reads as 0, so the field itself has to be there");
            Assert.AreEqual(0, result.Value<int>("slice_count"));
            // The count alone would pass against a response that reported slices it never counted.
            Assert.AreEqual(0, ((JArray)result["slices"]).Count);
        }

        [Test]
        public void GetInfo_AfterSlicing_ReportsEverySlice()
        {
            string path = CreateSheet("sliced", 4, 2);
            Slice(path, 4, 2);

            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });
            Assert.AreEqual(8, result.Value<int>("slice_count"));
            // slice_count is independent of the projected list - measured 2026-08-21,
            // emptying `slices` entirely left this test green.
            var names = ((JArray)result["slices"]).Select(t => t.Value<string>("name")).ToArray();
            Assert.That(names, Is.EquivalentTo(SpritesOf(path).Select(s => s.name)), "every slice is reported, not just counted");
        }

        [Test]
        public void GetInfo_ModestSheet_ComesBackInOnePageWithNoCursor()
        {
            string path = CreateSheet("onepage", 4, 2);
            Slice(path, 4, 2);

            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            // Under the default page of 512, so this asserts the default, not a guarantee.
            Assert.AreEqual(8, ((JArray)result["slices"]).Count);
            // Value<int?> rather than indexing: an omitted property would throw instead of
            // asserting. Absent and null both mean "finished" - do not pin the shape.
            Assert.IsNull(result.Value<int?>("next_cursor"), "a finished list has no next cursor");
        }

        [Test]
        public void GetInfo_MoreSlicesThanThePage_ReturnsOnePageAndPointsAtTheRest()
        {
            string path = CreateSheet("paged", 4, 2);
            Slice(path, 4, 2);

            var result = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["page_size"] = 3,
                }
            );

            Assert.AreEqual(3, ((JArray)result["slices"]).Count, "the page is bounded");
            Assert.AreEqual(8, result.Value<int>("slice_count"), "slice_count stays the total, not the size of the page");
            Assert.AreEqual(3, result.Value<int?>("next_cursor"));
        }

        [Test]
        public void GetInfo_WalkingTheCursor_VisitsEverySliceOnceAndThenStops()
        {
            string path = CreateSheet("walk", 4, 2);
            Slice(path, 4, 2);

            var seen = new List<string>();
            int? cursor = 0;
            // Bounded so a cursor that never advances fails rather than hanging the run.
            for (int page = 0; page < 10 && cursor != null; page++)
            {
                var result = Run(
                    new JObject
                    {
                        ["action"] = "get_info",
                        ["path"] = path,
                        ["page_size"] = 3,
                        ["cursor"] = cursor.Value,
                    }
                );
                seen.AddRange(((JArray)result["slices"]).Select(t => t.Value<string>("name")));
                cursor = result.Value<int?>("next_cursor");
            }

            Assert.IsNull(cursor, "the walk has to terminate on its own");
            Assert.AreEqual(8, seen.Count, "no slice returned twice and none skipped");
            CollectionAssert.AllItemsAreUnique(seen);
        }

        [TestCase(32)]
        [TestCase(2048)]
        public void GetInfo_PagedFrameIndicesIdentifyTheSpritesInSavedClips(int maxSize)
        {
            string path = CreateSheet("manual_frame_order", 4, 1);
            string[] importerOrder = { "hero_10", "hero_2", "hero_1", "hero_01" };
            string[] frameOrder = { "hero_01", "hero_1", "hero_2", "hero_10" };
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Multiple;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.maxTextureSize = maxSize;
#pragma warning disable CS0618 // Configure a hand-sliced source sheet without the optional provider package.
            importer.spritesheet = importerOrder.Select((name, i) => new SpriteMetaData { name = name, rect = new Rect(i * Cell, 0, Cell, Cell) }).ToArray();
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
            CollectionAssert.AreEqual(importerOrder, ((TextureImporter)AssetImporter.GetAtPath(path)).spritesheet.Select(slice => slice.name));
#pragma warning restore CS0618
            Assert.AreEqual(Mathf.Min(maxSize, 4 * Cell), AssetDatabase.LoadAssetAtPath<Texture2D>(path).width);

            int? cursor = 0;
            var seenFileIds = new List<string>();
            for (int i = 0; i < frameOrder.Length; i++)
            {
                Assert.AreEqual(i, cursor);
                var page = Run(
                    new JObject
                    {
                        ["action"] = "get_info",
                        ["path"] = path,
                        ["cursor"] = cursor.Value,
                        ["page_size"] = 1,
                    }
                );
                Assert.IsTrue(page.Value<bool>("success"), page.ToString());
                Assert.AreEqual(frameOrder.Length, page.Value<int>("slice_count"));
                var row = ((JArray)page["slices"]).Single();
                Assert.AreEqual(i, row.Value<int>("frame_index"));
                Assert.AreEqual(frameOrder[i], row.Value<string>("name"));
                Assert.AreEqual((frameOrder.Length - 1 - i) * Cell, row.Value<int>("x"));
                Assert.AreEqual(Cell, row.Value<int>("width"));
                Assert.AreEqual(JTokenType.String, row["file_id"].Type);

                string clipName = "page_" + i;
                int index = row.Value<int>("frame_index");
                var result = SetupClips(path, OneClip(clipName, index, index));
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                string clipPath = result["clips"][0].Value<string>("path");
                AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
                var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
                var frame = AnimationUtility.GetObjectReferenceCurve(clip, binding).Single().value;
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(frame, out string guid, out long fileId));
                Assert.AreEqual(AssetDatabase.AssetPathToGUID(path), guid);
                Assert.AreEqual(row.Value<string>("file_id"), fileId.ToString(CultureInfo.InvariantCulture));
                seenFileIds.Add(row.Value<string>("file_id"));
                cursor = page.Value<int?>("next_cursor");
            }
            Assert.IsNull(cursor);
            CollectionAssert.AllItemsAreUnique(seenFileIds);
        }

        [Test]
        [SetCulture("ko-KR")]
        public void GetInfoAndSetupClips_NativeAssetPreservesNameOrderAndBreaksTiesByFileId()
        {
            string path = $"{TempRoot}/tied_frames.asset";
            var texture = new Texture2D(8, 2);
            AssetDatabase.CreateAsset(texture, path);
            string[] inputNames = { "Bat_1", "same_name", "ant_1", "same_name" };
            var fileIds = new List<long>();
            for (int i = 0; i < inputNames.Length; i++)
            {
                var sprite = Sprite.Create(texture, new Rect(2 * i, 0, 2, 2), Vector2.zero);
                sprite.name = inputNames[i];
                AssetDatabase.AddObjectToAsset(sprite, path);
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out _, out long id));
                fileIds.Add(id);
            }
            AssetDatabase.SaveAssetIfDirty(texture);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            CollectionAssert.AllItemsAreUnique(fileIds);
            CollectionAssert.AreEquivalent(inputNames, AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Select(s => s.name));

            string[] expectedNames = { "ant_1", "Bat_1", "same_name", "same_name" };
            long[] expectedIds = new[] { fileIds[2], fileIds[0] }.Concat(new[] { fileIds[1], fileIds[3] }.OrderBy(id => id)).ToArray();
            var firstPage = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["page_size"] = 3,
                }
            );
            Assert.IsTrue(firstPage.Value<bool>("success"), firstPage.ToString());
            Assert.AreEqual(4, firstPage.Value<int>("slice_count"));
            Assert.AreEqual(8, firstPage.Value<int>("width"));
            Assert.AreEqual(2, firstPage.Value<int>("height"));
            Assert.IsNull(firstPage.Value<string>("sprite_mode"));
            Assert.AreEqual(3, firstPage.Value<int?>("next_cursor"));
            var lastPage = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["cursor"] = firstPage["next_cursor"],
                }
            );
            Assert.IsTrue(lastPage.Value<bool>("success"), lastPage.ToString());
            Assert.IsNull(lastPage.Value<int?>("next_cursor"));
            var rows = ((JArray)firstPage["slices"]).Concat((JArray)lastPage["slices"]).ToArray();
            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, rows.Select(row => row.Value<int>("frame_index")));
            CollectionAssert.AreEqual(expectedNames, rows.Select(row => row.Value<string>("name")));
            CollectionAssert.AreEqual(expectedIds.Select(id => id.ToString(CultureInfo.InvariantCulture)), rows.Select(row => row.Value<string>("file_id")));

            var result = SetupClips(path, OneClip("tied", rows.First().Value<int>("frame_index"), rows.Last().Value<int>("frame_index")));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            string clipPath = result["clips"][0].Value<string>("path");
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
            var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
            var actualIds = AnimationUtility
                .GetObjectReferenceCurve(clip, binding)
                .Select(frame =>
                {
                    Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(frame.value, out _, out long id));
                    return id;
                });
            CollectionAssert.AreEqual(expectedIds, actualIds);
        }

        [Test]
        public void GetInfo_CursorAtTheEnd_ReturnsAnEmptyPageRatherThanAnError()
        {
            string path = CreateSheet("tail", 4, 2);
            Slice(path, 4, 2);

            var result = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["cursor"] = 8,
                }
            );

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(0, ((JArray)result["slices"]).Count);
        }

        // Skip(-3) yields the whole list, so without the guard a negative cursor answers
        // with every slice and reports success - a right-looking answer, hence the refusal.
        [TestCase(-3)]
        [TestCase(9)]
        public void GetInfo_CursorOutsideTheList_IsRefused(int cursor)
        {
            string path = CreateSheet("cursor", 4, 2);
            Slice(path, 4, 2);

            var result = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["cursor"] = cursor,
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("cursor"));
        }

        [Test]
        public void GetInfo_MissingFileOnDisk_DoesNotPutTheAbsolutePathInTheResponse()
        {
            string path = CreateSheet("nofile", 4, 2);
            // Deleted WITHOUT Refresh, so the importer still resolves and the File.Exists
            // branch answers - the only branch that used to leak the absolute path.
            string full = Path.Combine(Directory.GetParent(Application.dataPath).FullName, path);
            File.Delete(full);

            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });
            string reason = result.Value<string>("image_omitted_reason");

            Assert.IsNotNull(reason, "fixture: the image was supposed to be dropped here");
            Assert.That(reason, Does.Not.Contain(Application.dataPath), "the response must not disclose where the project lives on disk");
            Assert.That(reason, Does.Contain(path), "it still has to say which asset it could not read");
        }

        [Test]
        public void SliceSheet_GridThatDoesNotCoverTheTexture_SucceedsButSaysSo()
        {
            // 100 / 6 = 16, so the grid covers 96px and drops four. Measured before the
            // warning existed: success, six sprites, empty diagnostics.
            string path = CreateSheetOfSize("remainder", 100, 16);

            var result = Run(
                new JObject
                {
                    ["action"] = "slice_sheet",
                    ["path"] = path,
                    ["cols"] = 6,
                    ["rows"] = 1,
                }
            );

            // Still a success: a trailing margin is ordinary and refusing would break it.
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(6, SpritesOf(path).Length);
            Assert.That(result["diagnostics"].ToString(), Does.Contain("SLICE_GRID_REMAINDER"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("100"), "the warning has to name the texture size, or it cannot be acted on");
        }

        [Test]
        public void SliceSheet_GridThatCoversTheTextureExactly_WarnsAboutNothing()
        {
            // Without this, a warning firing on every slice looks like one firing correctly.
            string path = CreateSheetOfSize("exact", 96, 16);

            var result = Run(
                new JObject
                {
                    ["action"] = "slice_sheet",
                    ["path"] = path,
                    ["cols"] = 6,
                    ["rows"] = 1,
                }
            );

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Not.Contain("SLICE_GRID_REMAINDER"));
        }

        [TestCase("cols")]
        [TestCase("rows")]
        [TestCase("frame_width")]
        [TestCase("frame_height")]
        public void SliceSheet_GridValueTooLargeForAnInt_IsRefusedNotThrown(string key)
        {
            string path = CreateSheet($"gridovf{key}", 4, 2);
            var request = new JObject
            {
                ["action"] = "slice_sheet",
                ["path"] = path,
                ["cols"] = 4,
                ["rows"] = 2,
            };
            request[key] = 2147483648L;

            // Measured 2026-08-21, before the guard: all four raised an uncaught
            // OverflowException, so reaching the assertions at all is half of this test.
            var result = Run(request);

            Assert.IsFalse(result.Value<bool>("success"));
            // "32-bit", not just the key name: a wrapped value lands on a different message
            // that also contains the key - measured, the weaker assertion passed the mutation.
            Assert.That(ErrorText(result), Does.Contain(key).And.Contain("32-bit"));
        }

        [Test]
        public void SliceSheet_FractionalGridValue_IsRefusedRatherThanRounded()
        {
            string path = CreateSheet("gridfrac", 4, 2);
            var result = Run(
                new JObject
                {
                    ["action"] = "slice_sheet",
                    ["path"] = path,
                    ["cols"] = 2.7,
                    ["rows"] = 2,
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("cols"));
        }

        [TestCase("page_size")]
        [TestCase("cursor")]
        public void GetInfo_PagingValueTooLargeForAnInt_IsRefusedNotThrown(string key)
        {
            string path = CreateSheet($"overflow{key}", 4, 2);
            Slice(path, 4, 2);

            var request = new JObject { ["action"] = "get_info", ["path"] = path };
            request[key] = 2147483648L;

            // Measured before the guard: ToObject<int> raised an uncaught OverflowException,
            // so reaching the assertions at all is half of this test.
            var result = Run(request);

            Assert.IsFalse(result.Value<bool>("success"));
            // A wrapped value is still refused, but by the range guard downstream; only this
            // phrase tells the two apart.
            Assert.That(ErrorText(result), Does.Contain(key).And.Contain("32-bit"));
        }

        [Test]
        public void GetInfo_FractionalPageSize_IsRefusedRatherThanRounded()
        {
            string path = CreateSheet("fractional", 4, 2);
            Slice(path, 4, 2);

            var result = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["page_size"] = 2.7,
                }
            );

            // Measured before the guard: returned three slices and reported success.
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("page_size"));
        }

        [TestCase(0)]
        [TestCase(-1)]
        [TestCase(4097)]
        public void GetInfo_PageSizeOutsideItsRange_IsRefused(int pageSize)
        {
            string path = CreateSheet($"pagesize{pageSize}", 4, 2);
            Slice(path, 4, 2);

            var result = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["page_size"] = pageSize,
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("page_size"));
        }

        [Test]
        public void GetInfo_PagesAfterTheFirst_DropTheImageAndSayWhy()
        {
            string path = CreateSheet("imageonce", 4, 2);
            Slice(path, 4, 2);

            var first = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["page_size"] = 3,
                }
            );
            var second = Run(
                new JObject
                {
                    ["action"] = "get_info",
                    ["path"] = path,
                    ["page_size"] = 3,
                    ["cursor"] = 3,
                }
            );

            Assert.IsNotNull(first.Value<string>("image_base64"), "fixture: the first page is supposed to carry the image");
            Assert.IsNull(second.Value<string>("image_base64"));
            Assert.That(second.Value<string>("image_omitted_reason"), Does.Contain("first page"));
        }

        // =====================================================================
        // slice_sheet
        // =====================================================================

        [TestCase("slice_sheet")]
        [TestCase("full_setup")]
        public void WithoutColsOrFrameWidth_ReturnsError(string action)
        {
            string path = CreateSheet("nogrid", 4, 2);
            var result = Run(new JObject { ["action"] = action, ["path"] = path });

            Assert.IsFalse(result.Value<bool>("success"));
            // Not just success=false: Newtonsoft reads an absent "success" as false too.
            Assert.That(ErrorText(result), Does.Contain("frame_width"));
        }

        [Test]
        public void SliceSheet_PendingImporterEditPreservesMemoryMetaAndDirtyFlag()
        {
            string path = CreateSheet("dirtyImporter", 4, 1);
            string metaPath = AssetPathUtility.GetFullAssetPath(path) + ".meta";
            byte[] metaBefore = File.ReadAllBytes(metaPath);
            string sliceSettingsBefore = ImportState(path);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            bool pendingReadable = !importer.isReadable;
            importer.isReadable = pendingReadable;
            EditorUtility.SetDirty(importer);

            var refused = Slice(path, 4, 1);

            Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
            Assert.That(refused["diagnostics"].ToString(), Does.Contain("IMPORTER_DIRTY"));
            importer = (TextureImporter)AssetImporter.GetAtPath(path);
            Assert.IsTrue(EditorUtility.IsDirty(importer));
            Assert.AreEqual(pendingReadable, importer.isReadable);
            Assert.AreEqual(sliceSettingsBefore, ImportState(path));
            CollectionAssert.AreEqual(metaBefore, File.ReadAllBytes(metaPath));

            importer.SaveAndReimport();
            var applied = Slice(path, 4, 1);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(pendingReadable, ((TextureImporter)AssetImporter.GetAtPath(path)).isReadable);
        }

        [Test]
        public void IdenticalGridPreservesAuthoredSpriteMetadata()
        {
            string path = CreateSheet("preserve", 2, 2);
            Assert.IsTrue(Slice(path, 2, 2).Value<bool>("success"));
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
#pragma warning disable CS0618
            var frames = importer.spritesheet;
            frames[1].alignment = (int)SpriteAlignment.Custom;
            frames[1].pivot = new Vector2(.3f, .7f);
            frames[1].border = new Vector4(1, 2, 2, 1);
            importer.spritesheet = frames;
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
            Assert.IsTrue(Slice(path, 2, 2).Value<bool>("success"));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var after = ((TextureImporter)AssetImporter.GetAtPath(path)).spritesheet.Single(frame => frame.name == frames[1].name);
#pragma warning restore CS0618
            Assert.AreEqual(frames[1].pivot, after.pivot);
            Assert.AreEqual(frames[1].alignment, after.alignment);
            Assert.AreEqual(frames[1].border, after.border);
        }

        [Test]
        public void SliceSheet_ProducesOneSpritePerGridCell()
        {
            string path = CreateSheet("grid", 4, 2);
            var result = Slice(path, 4, 2);

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(8, result.Value<int>("total_frames"));
            // The reported count is a claim; the sub-assets on disk are the fact.
            Assert.AreEqual(8, SpritesOf(path).Length);
        }

        [Test]
        public void SliceSheet_FrameZeroIsTheTopLeftCell()
        {
            // Sheets read top-to-bottom, but Unity's texture origin is bottom-left; getting
            // this backwards silently plays the animation in the wrong order.
            string path = CreateSheet("order", 4, 2);
            Slice(path, 4, 2);

            var first = SpritesOf(path).First();
            Assert.AreEqual(0, (int)first.rect.x, "frame 0 should sit at the left edge");
            Assert.AreEqual(Cell, (int)first.rect.y, "frame 0 should sit on the top row");
        }

        [Test]
        public void SliceSheet_LastFrameIsTheBottomRightCell()
        {
            string path = CreateSheet("order2", 4, 2);
            Slice(path, 4, 2);

            var last = SpritesOf(path).Last();
            Assert.AreEqual(3 * Cell, (int)last.rect.x);
            Assert.AreEqual(0, (int)last.rect.y);
        }

        [Test]
        public void SliceSheet_EveryFrameHasTheCellSize()
        {
            string path = CreateSheet("size", 4, 2);
            Slice(path, 4, 2);

            foreach (var s in SpritesOf(path))
            {
                Assert.AreEqual(Cell, (int)s.rect.width, $"{s.name} width");
                Assert.AreEqual(Cell, (int)s.rect.height, $"{s.name} height");
            }
        }

        [Test]
        public void SliceSheet_NonPowerOfTwoSheet_KeepsEveryFrame()
        {
            // 96px is not a power of two: a Default-type import rescales it to 128, giving
            // 21px cells whose last two frames fall outside the real texture - success anyway.
            string path = CreateSheet("npot", 6, 1);
            var result = Slice(path, 6, 1);

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(Cell, result.Value<int>("frame_width"), "the grid must be measured against the sheet's real width");
            Assert.AreEqual(6, SpritesOf(path).Length, "no frame may be dropped");
        }

        [Test]
        public void SliceSheet_TextureAlreadyConvertedToSprite_KeepsEveryFrame()
        {
            // Pins the branch where the texture is already a Sprite, which used to skip the
            // conversion block and so never normalised npotScale. On 2021.3.45f2 that made
            // Unity refuse sprite generation and slice_sheet report six frames over an empty
            // asset; reverting the npotScale line turns this case red there.
            string path = CreateSheet("npot_preset", 6, 1);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.npotScale = TextureImporterNPOTScale.ToNearest;
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();

            var result = Slice(path, 6, 1);
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(6, SpritesOf(path).Length, "no frame may be dropped");
        }

        [Test]
        public void SliceSheet_SheetLargerThanMaxSize_CutsTheGridInSourcePixels()
        {
            // A 128x16 sheet imported at Max Size 32 is a 32x4 texture, but Unity reads
            // sprite rects in source pixels. A grid cut from the imported size gave 4px
            // cells over the left quarter of the sheet and still reported success.
            string path = CreateSheet("maxsize", 8, 1);
            ShrinkImport(path, 32, 32);

            var result = Slice(path, 8, 1);

            Assert.IsTrue(result.Value<bool>("success"), ErrorText(result));
            Assert.AreEqual(Cell, result.Value<int>("frame_width"));
            Assert.AreEqual(Cell, result.Value<int>("frame_height"));
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
#pragma warning disable CS0618 // same API the tool writes through
            var rects = importer.spritesheet.Select(m => m.rect).ToArray();
#pragma warning restore CS0618
            for (int i = 0; i < rects.Length; i++)
                Assert.AreEqual(new Rect(i * Cell, 0, Cell, Cell), rects[i], $"frame {i}");
            // The frames must cover the whole sheet, read on the imported texture.
            Assert.AreEqual(32f, SpritesOf(path).Last().rect.xMax, "the last frame must reach the right edge");
        }

        [Test]
        public void SliceSheet_FrameWidthAloneDerivesTheColumnCount()
        {
            string path = CreateSheet("derive", 4, 1);
            var result = Run(
                new JObject
                {
                    ["action"] = "slice_sheet",
                    ["path"] = path,
                    ["frame_width"] = Cell,
                    ["frame_height"] = Cell,
                }
            );

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.AreEqual(4, result.Value<int>("cols"));
            Assert.AreEqual(4, SpritesOf(path).Length);
        }

        [Test]
        public void SliceSheet_BaseNameOverridesTheFileName()
        {
            string path = CreateSheet("filename", 2, 1);
            Run(
                new JObject
                {
                    ["action"] = "slice_sheet",
                    ["path"] = path,
                    ["cols"] = 2,
                    ["base_name"] = "hero",
                }
            );

            Assert.That(SpritesOf(path).Select(s => s.name), Is.EquivalentTo(new[] { "hero_0", "hero_1" }));
        }

        [Test]
        public void SliceSheet_FrameHeightAloneDerivesTheRowCount()
        {
            // rows defaulted to 1 even when frame_height was there to derive it from, so the
            // documented alternative produced a single row and a remainder warning.
            string path = CreateSheet("derive_rows", 4, 4);
            var result = Run(
                new JObject
                {
                    ["action"] = "slice_sheet",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["frame_height"] = Cell,
                }
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(4, result.Value<int>("rows"));
            Assert.AreEqual(16, SpritesOf(path).Length);
        }

        [TestCase("slice_sheet", null, FilterMode.Point)]
        [TestCase("slice_sheet", "bilinear", FilterMode.Bilinear)]
        // Mixed case, and through full_setup, which hands its own params to the slice step.
        [TestCase("full_setup", "Trilinear", FilterMode.Trilinear)]
        public void FilterMode_IsWhatTheSliceSets_PointUnlessAsked(string action, string filterMode, FilterMode expected)
        {
            string path = CreateSheet("filter", 4, 1);
            Assert.AreEqual(
                FilterMode.Bilinear,
                ((TextureImporter)AssetImporter.GetAtPath(path)).filterMode,
                "fixture: a sheet that starts as Point would let the Point case pass without the slice setting it"
            );
            var request = new JObject
            {
                ["action"] = action,
                ["path"] = path,
                ["cols"] = 4,
            };
            if (filterMode != null)
                request["filter_mode"] = filterMode;

            var result = Run(request);

            Assert.AreEqual(expected, ((TextureImporter)AssetImporter.GetAtPath(path)).filterMode, result.ToString(Newtonsoft.Json.Formatting.None));
        }

        private static IEnumerable<TestCaseData> RefusedGrids()
        {
            TestCaseData Case(int sheetCols, int sheetRows, JObject grid, string code) =>
                new TestCaseData(sheetCols, sheetRows, grid, code).SetName(
                    $"{code} from {string.Join(",", grid.Properties().Select(p => p.Name + "=" + p.Value))}"
                );

            // A frame wider than the sheet derives 0 columns.
            yield return Case(2, 1, new JObject { ["frame_width"] = 4096 }, "SLICE_EMPTY");
            // `?? 1` only covers a missing key; an explicit 0 reaches the `texH / rows` division.
            yield return Case(4, 1, new JObject { ["cols"] = 4, ["rows"] = 0 }, "BAD_PARAM");
            // Only reachable after the texture is measured, so moving the argument checks
            // earlier could not close this form of the class; the height axis reaches it too.
            yield return Case(2, 1, new JObject { ["cols"] = 2, ["frame_width"] = 4096 }, "SLICE_OUT_OF_BOUNDS");
            yield return Case(
                2,
                1,
                new JObject
                {
                    ["cols"] = 2,
                    ["rows"] = 1,
                    ["frame_height"] = 4096,
                },
                "SLICE_OUT_OF_BOUNDS"
            );
            // 64 columns across 32 pixels derives a 0-wide frame, whose product passes any
            // "does it fit" test - 64 degenerate rects, reported as success.
            yield return Case(2, 1, new JObject { ["cols"] = 64 }, "SLICE_OUT_OF_BOUNDS");
            yield return Case(2, 1, new JObject { ["cols"] = 2, ["rows"] = 32 }, "SLICE_OUT_OF_BOUNDS");
            // 65536 * 65536 wraps to 0 in 32-bit arithmetic and slipped under the comparison.
            // The code, not just the failure: measured 2026-08-21, with the (long) cast
            // removed this stayed GREEN because the frame ceiling refused it instead.
            yield return Case(2, 1, new JObject { ["cols"] = 65536, ["frame_width"] = 65536 }, "SLICE_OUT_OF_BOUNDS");
            // 16,384 entries that fit inside the texture: only the frame ceiling stops this.
            yield return Case(8, 8, new JObject { ["cols"] = 128, ["rows"] = 128 }, "SLICE_TOO_MANY_FRAMES");
            // A negative alternative used to be silently replaced by the value derived from cols.
            yield return Case(2, 1, new JObject { ["cols"] = 2, ["frame_width"] = -1 }, "BAD_PARAM");
            // "nearest" is another engine's name for Point: refused like a bad grid value, not mapped.
            yield return Case(2, 1, new JObject { ["cols"] = 2, ["filter_mode"] = "nearest" }, "BAD_PARAM");
        }

        [TestCaseSource(nameof(RefusedGrids))]
        public void SliceSheet_GridThatCannotBeCut_IsRefusedAndLeavesTheTextureAlone(int sheetCols, int sheetRows, JObject grid, string code)
        {
            string path = CreateSheet("badgrid", sheetCols, sheetRows);
            string before = ImportState(path);

            var request = new JObject { ["action"] = "slice_sheet", ["path"] = path };
            foreach (var p in grid.Properties())
                request[p.Name] = p.Value;
            var result = Run(request);

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain(code));
            Assert.AreEqual(0, SpritesOf(path).Length, "a refused grid must not write any frame");
            // Every refusal after the conversion owes a restore call, an obligation the code
            // cannot enforce; this assertion makes a forgotten one fail.
            Assert.AreEqual(before, ImportState(path), "a refused request must not leave the importer modified behind it");
        }

        [Test]
        public void SliceSheet_RefusedGridOnADefaultNpotSheet_RestoresNpotScaleNotJustTheType()
        {
            string path = CreateSheet("npot_default_refused", 6, 1);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            Assert.AreEqual(TextureImporterType.Default, importer.textureType, "fixture: expected a Default-type sheet");
            Assert.AreNotEqual(TextureImporterNPOTScale.None, importer.npotScale, "fixture: the conversion only touches npotScale when it is not None");
            var npotBefore = importer.npotScale;

            var result = Run(
                new JObject
                {
                    ["action"] = "slice_sheet",
                    ["path"] = path,
                    ["cols"] = 6,
                    ["frame_width"] = 4096,
                }
            );

            Assert.That(result["diagnostics"].ToString(), Does.Contain("SLICE_OUT_OF_BOUNDS"));
            Assert.AreEqual(npotBefore, ((TextureImporter)AssetImporter.GetAtPath(path)).npotScale);
        }

        /// <summary>
        /// Turns the slice import of one armed path back into a Default texture, which yields
        /// no sprites: the only way found to make Unity accept a spritesheet and generate nothing.
        /// </summary>
#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        public class StripSpritesFromSliceImport : AssetPostprocessor
        {
            internal static string ArmedPath;

            protected void OnPreprocessTexture()
            {
                if (assetPath != ArmedPath)
                    return;
                var importer = (TextureImporter)assetImporter;
                if (importer.spriteImportMode == SpriteImportMode.Multiple)
                    importer.textureType = TextureImporterType.Default;
            }
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        public class CountSpriteImports : AssetPostprocessor
        {
            internal static string ArmedPath;
            internal static int Count;

            protected void OnPreprocessTexture()
            {
                if (assetPath == ArmedPath)
                    Count++;
            }
        }

        [TestCase(false, 1)]
        [TestCase(true, 0)]
        public void SliceSheet_DefaultNpotTexture_ImportsOnlyAfterValidation(bool invalidGrid, int expectedImports)
        {
            string path = CreateSheet("import_count", 6, 1);
            string before = ImportState(path);
            var request = new JObject
            {
                ["action"] = "slice_sheet",
                ["path"] = path,
                ["cols"] = 6,
            };
            if (invalidGrid)
                request["frame_width"] = 4096;

            CountSpriteImports.ArmedPath = path;
            CountSpriteImports.Count = 0;
            try
            {
                var result = Run(request);
                Assert.AreEqual(!invalidGrid, result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(expectedImports, CountSpriteImports.Count);
                if (invalidGrid)
                    Assert.AreEqual(before, ImportState(path));
                else
                    Assert.AreEqual(6, SpritesOf(path).Length);
            }
            finally
            {
                CountSpriteImports.ArmedPath = null;
            }
        }

        [Test]
        public void SliceSheet_SpritesNotGenerated_RollsTheImporterBack()
        {
            string path = CreateSheet("not_generated", 4, 1);
            string before = ImportState(path);

            JObject result;
            StripSpritesFromSliceImport.ArmedPath = path;
            try
            {
                result = Run(
                    new JObject
                    {
                        ["action"] = "slice_sheet",
                        ["path"] = path,
                        ["cols"] = 4,
                    }
                );
            }
            finally
            {
                StripSpritesFromSliceImport.ArmedPath = null;
            }

            Assert.That(
                result["diagnostics"].ToString(),
                Does.Contain("SLICE_NOT_GENERATED"),
                "fixture: the postprocessor did not stop sprite generation; " + result.ToString(Newtonsoft.Json.Formatting.None)
            );
            Assert.AreEqual(before, ImportState(path), "a slice Unity did not generate must not leave its settings on the asset");
        }

        [Test]
        public void SliceSheet_ReslicingWithADifferentGrid_ReplacesTheOldFrames()
        {
            string path = CreateSheet("reslice", 4, 2);
            Slice(path, 4, 2);
            Assert.AreEqual(8, SpritesOf(path).Length);

            var smaller = Slice(path, 2, 1);
            var after = SpritesOf(path).Select(s => s.name).ToArray();
#pragma warning disable CS0618 // same API the tool writes through
            int configured = ((TextureImporter)AssetImporter.GetAtPath(path)).spritesheet.Length;
#pragma warning restore CS0618
            Assert.AreEqual(
                2,
                after.Length,
                $"stale frames must not survive a reslice; importer holds {configured}, " + "project holds: " + string.Join(", ", after)
            );
            // A clip that played reslice_2..7 loses those frames, so the slice has to name them.
            Assert.That(smaller["diagnostics"].ToString(), Does.Contain("SLICE_REMOVED_FRAMES").And.Contain("reslice_7").And.Not.Contain("reslice_1"));
            Assert.That(Slice(path, 2, 1)["diagnostics"].ToString(), Does.Not.Contain("SLICE_REMOVED_FRAMES"), "the same grid again removes nothing");
        }

        // =====================================================================
        // setup_clips
        // =====================================================================

        private static JObject SetupClips(string path, JArray clips) =>
            Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["clips"] = clips,
                    ["output_dir"] = TempRoot,
                }
            );

        private static JArray OneClip(string name, int start, int end, float? fps = null, bool? loop = null)
        {
            var clip = new JObject
            {
                ["name"] = name,
                ["start_frame"] = start,
                ["end_frame"] = end,
            };
            if (fps.HasValue)
                clip["fps"] = fps.Value;
            if (loop.HasValue)
                clip["loop"] = loop.Value;
            return new JArray { clip };
        }

        [Test]
        public void SetupClips_OnAnUnslicedSheet_TellsYouToSliceFirst()
        {
            string path = CreateSheet("noslice", 4, 1);
            var result = SetupClips(path, OneClip("walk", 0, 3));

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("slice_sheet"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SubassetSelectionIsExactForScalarsListsArraysAndNestedData(bool byName)
        {
            string path = CreateSheet("icons", 4, 1);
            Slice(path, 4, 1);
            var last = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Last();
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(last, out string guid, out long id));
            var selector = new JObject { ["guid"] = guid, [byName ? "spriteName" : "fileID"] = byName ? new JValue(last.name) : new JValue(id) };
            var go = new GameObject("selector");
            try
            {
                var probe = go.AddComponent<ObjectReferenceProbe>();
                Assert.IsTrue(ComponentOps.SetProperty(probe, "icon", selector, out string error), error);
                Assert.IsTrue(ComponentOps.SetProperty(probe, "icons", new JArray(selector, JValue.CreateNull()), out error), error);
                Assert.IsTrue(ComponentOps.SetProperty(probe, "frames", new JArray(selector), out error), error);
                Assert.IsTrue(
                    ComponentOps.SetProperty(probe, "data", new JObject { ["icon"] = selector, ["frames"] = new JArray(selector) }, out error),
                    error
                );
                Assert.IsNull(probe.icons[1]);
                foreach (var loaded in new[] { probe.icon, probe.icons[0], probe.frames[0], probe.data.icon, probe.data.frames[0] })
                    Assert.AreEqual(last, loaded);
                selector["spriteName"] = "absent";
                Assert.IsFalse(ComponentOps.SetProperty(probe, "frames", new JArray(selector), out error));
                Assert.AreEqual(last, probe.frames[0]);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void SetupClips_WritesAClipAssetWithOneKeyPerFrame()
        {
            string path = CreateSheet("clips", 4, 1);
            Slice(path, 4, 1);

            var result = SetupClips(path, OneClip("walk", 0, 3));
            Assert.IsTrue(result.Value<bool>("success"));

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim");
            Assert.IsNotNull(clip, "the .anim asset should exist on disk");

            var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
            Assert.AreEqual(typeof(SpriteRenderer), binding.type);
            Assert.AreEqual("m_Sprite", binding.propertyName, "anything else animates the wrong property and shows nothing");
            Assert.AreEqual(4, AnimationUtility.GetObjectReferenceCurve(clip, binding).Length);
        }

        [Test]
        public void SetupClips_FpsDrivesTheFrameRateAndTheKeyTimes()
        {
            string path = CreateSheet("fps", 4, 1);
            Slice(path, 4, 1);
            SetupClips(path, OneClip("walk", 0, 3, fps: 8f));

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim");
            Assert.AreEqual(8f, clip.frameRate);

            var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
            Assert.AreEqual(0f, keys[0].time, 0.0001f);
            Assert.AreEqual(1f / 8f, keys[1].time, 0.0001f);
        }

        [TestCase(float.Epsilon)]
        [TestCase(1e-38f)]
        public void SetupClips_OverflowingDuration_IsSkippedWithoutCreatingTheOutputFolder(float fps)
        {
            string path = CreateSheet("duration_overflow", 4, 2);
            Slice(path, 4, 2);
            string outputDir = $"{TempRoot}/Unused/Nested";

            var result = Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["clips"] = OneClip("walk", 0, 7, fps),
                    ["output_dir"] = outputDir,
                }
            );

            Assert.AreEqual(0, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_FPS"));
            Assert.IsFalse(AssetDatabase.IsValidFolder($"{TempRoot}/Unused"));
            Assert.AreEqual(0, AssetDatabase.FindAssets("t:AnimationClip", new[] { TempRoot }).Length);
        }

        [Test]
        public void SetupClips_SkippedExistingClip_DoesNotSaveUnrelatedDirtyAssets()
        {
            string path = CreateSheet("no_write", 4, 1);
            Slice(path, 4, 1);
            SetupClips(path, OneClip("walk", 0, 3));
            var dirtyClip = new AnimationClip();
            AssetDatabase.CreateAsset(dirtyClip, $"{TempRoot}/unrelated.anim");
            EditorUtility.SetDirty(dirtyClip);

            var result = SetupClips(path, OneClip("walk", 0, 3));

            Assert.AreEqual(0, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_EXISTS"));
            Assert.IsTrue(EditorUtility.IsDirty(dirtyClip), "A no-op request must not save unrelated edits.");
        }

        [Test]
        public void SetupClips_SubrangeInNewNestedFolder_PreservesFrameOrderAndTiming()
        {
            string path = CreateSheet("subrange", 4, 2);
            Slice(path, 4, 2);
            string outputDir = $"{TempRoot}/Clips/Nested";
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["clips"] = OneClip("walk", 2, 5, 8f),
                    ["output_dir"] = outputDir,
                }
            );

            Assert.AreEqual(1, result.Value<int>("clip_count"));
            Assert.AreEqual(0.5f, result["clips"][0].Value<float>("duration"));
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{outputDir}/walk.anim");
            var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
            Assert.AreEqual(SpritesOf(path).Skip(2).Take(4).Select(s => s.name).ToArray(), keys.Select(k => k.value.name).ToArray());
            Assert.AreEqual(new[] { 0f, 0.125f, 0.25f, 0.375f }, keys.Select(k => k.time).ToArray());
        }

        [Test]
        public void SetupClips_LaterRefusal_PreservesSuccessfulClipInNewFolder()
        {
            string path = CreateSheet("partialfolders", 4, 1);
            Slice(path, 4, 1);
            string outputDir = $"{TempRoot}/Partial/Nested";
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["output_dir"] = outputDir,
                    ["clips"] = new JArray
                    {
                        new JObject
                        {
                            ["name"] = "idle",
                            ["start_frame"] = 0,
                            ["end_frame"] = 1,
                        },
                        new JObject
                        {
                            ["name"] = "walk",
                            ["start_frame"] = 2,
                            ["end_frame"] = 3,
                            ["fps"] = 0,
                        },
                    },
                }
            );

            Assert.AreEqual(1, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_FPS"));
            Assert.IsTrue(AssetDatabase.IsValidFolder(outputDir));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{outputDir}/idle.anim"));
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath($"{outputDir}/walk.anim")));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void SetupClips_KeyframesFollowTheSlicedOrder()
        {
            string path = CreateSheet("seq", 4, 1);
            Slice(path, 4, 1);
            SetupClips(path, OneClip("walk", 0, 3));

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim");
            var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);

            var expected = SpritesOf(path).Select(s => s.name).ToArray();
            var actual = keys.Select(k => k.value.name).ToArray();
            Assert.AreEqual(expected, actual, "frames must play in sheet order");
        }

        [Test]
        public void SetupClips_TenthFrameSortsAfterTheSecond()
        {
            // A plain string sort puts hero_10 between hero_1 and hero_2.
            string path = CreateSheet("natural", 11, 1);
            Slice(path, 11, 1);
            SetupClips(path, OneClip("walk", 0, 10));

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim");
            var binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);

            Assert.AreEqual("natural_2", keys[2].value.name);
            Assert.AreEqual("natural_10", keys[10].value.name);
        }

        [Test]
        public void SetupClips_LoopIsInferredFromTheClipName()
        {
            string path = CreateSheet("loopname", 4, 1);
            Slice(path, 4, 1);
            SetupClips(
                path,
                new JArray
                {
                    new JObject
                    {
                        ["name"] = "walk",
                        ["start_frame"] = 0,
                        ["end_frame"] = 1,
                    },
                    new JObject
                    {
                        ["name"] = "attack",
                        ["start_frame"] = 2,
                        ["end_frame"] = 3,
                    },
                }
            );

            var walk = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim");
            var attack = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/attack.anim");

            Assert.IsTrue(AnimationUtility.GetAnimationClipSettings(walk).loopTime, "locomotion should loop");
            Assert.IsFalse(AnimationUtility.GetAnimationClipSettings(attack).loopTime, "a one-shot attack should not loop");
        }

        [Test]
        public void SetupClips_ExplicitLoopBeatsTheNameGuess()
        {
            string path = CreateSheet("loopflag", 4, 1);
            Slice(path, 4, 1);
            SetupClips(path, OneClip("walk", 0, 3, loop: false));

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim");
            Assert.IsFalse(AnimationUtility.GetAnimationClipSettings(clip).loopTime);
        }

        private static IEnumerable<TestCaseData> RefusedClips()
        {
            TestCaseData Case(string label, JToken clip, string code) => new TestCaseData(clip, code).SetName($"{code}: {label}");

            // Measured 2026-08-21: `loop: "maybe"` raised an uncaught FormatException, and
            // `loop: 2` was accepted silently. loop is the one flag with no type above C#.
            yield return Case(
                "loop is not a bool",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 0,
                    ["end_frame"] = 3,
                    ["loop"] = "maybe",
                },
                "CLIP_BAD_LOOP"
            );
            // Before the guard these threw OverflowException out of the tool.
            yield return Case(
                "start_frame overflows int",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 2147483648L,
                    ["end_frame"] = 3,
                },
                "CLIP_BAD_RANGE"
            );
            yield return Case(
                "end_frame overflows int",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 0,
                    ["end_frame"] = 2147483648L,
                },
                "CLIP_BAD_RANGE"
            );
            // Measured before the guard: rounded to 3, wrote a clip, reported success.
            yield return Case(
                "fractional start_frame",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 2.7,
                    ["end_frame"] = 5,
                },
                "CLIP_BAD_RANGE"
            );
            // `fps <= 0f` is false for NaN, so the clip was written with NaN keyframe times.
            yield return Case(
                "NaN fps",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 0,
                    ["end_frame"] = 5,
                    ["fps"] = double.NaN,
                },
                "CLIP_BAD_FPS"
            );
            yield return Case(
                "zero fps",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 0,
                    ["end_frame"] = 3,
                    ["fps"] = 0f,
                },
                "CLIP_BAD_FPS"
            );
            // Skip/Take clamps silently: an eight-frame clip for a hundred-frame request.
            yield return Case(
                "end_frame past the sheet",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 0,
                    ["end_frame"] = 99,
                },
                "CLIP_BAD_RANGE"
            );
            yield return Case(
                "range beyond the sheet",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = 90,
                    ["end_frame"] = 99,
                },
                "CLIP_BAD_RANGE"
            );
            // Skip ignores a negative count, so [-2,3] used to select frames 0..5.
            yield return Case(
                "negative start_frame",
                new JObject
                {
                    ["name"] = "walk",
                    ["start_frame"] = -2,
                    ["end_frame"] = 3,
                },
                "CLIP_BAD_RANGE"
            );
            yield return Case("no name", new JObject { ["start_frame"] = 0, ["end_frame"] = 3 }, "CLIP_NO_NAME");
            // The name is joined into a file path, so separators would escape output_dir.
            yield return Case(
                "name escapes output_dir",
                new JObject
                {
                    ["name"] = "../../evil",
                    ["start_frame"] = 0,
                    ["end_frame"] = 3,
                },
                "CLIP_BAD_NAME"
            );
            yield return Case(
                "name with a separator",
                new JObject
                {
                    ["name"] = "nested/walk",
                    ["start_frame"] = 0,
                    ["end_frame"] = 3,
                },
                "CLIP_BAD_NAME"
            );
            // Forwarded unchanged by the Python surface; the typed cast threw on them.
            yield return Case("entry is a string", new JValue("not_an_object"), "CLIP_NOT_AN_OBJECT");
            yield return Case("entry is a number", new JValue(7), "CLIP_NOT_AN_OBJECT");
            // Legal in an asset path as far as SanitizeAssetPath is concerned, illegal in a file name.
            yield return Case(
                "name with a character no file name allows",
                new JObject
                {
                    ["name"] = "bad:name",
                    ["start_frame"] = 0,
                    ["end_frame"] = 3,
                },
                "CLIP_BAD_NAME"
            );
        }

        [TestCaseSource(nameof(RefusedClips))]
        public void SetupClips_ClipThatCannotBeBuilt_IsSkippedWithACode(JToken clip, string code)
        {
            string path = CreateSheet("badclip", 4, 2);
            Slice(path, 4, 2);

            var result = SetupClips(path, new JArray { clip });

            Assert.AreEqual(0, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain(code));
            Assert.AreEqual(0, AssetDatabase.FindAssets("t:AnimationClip", new[] { TempRoot }).Length, "a skipped clip must not leave an asset behind");
        }

        [Test]
        public void SetupClips_OutputDirEscapingAssets_IsRefused()
        {
            string path = CreateSheet("escape", 4, 1);
            Slice(path, 4, 1);

            var result = Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["clips"] = OneClip("walk", 0, 3),
                    ["output_dir"] = $"{TempRoot}/../../../outside",
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("output_dir"));
        }

        [Test]
        public void SetupClips_ExistingClipWithoutOverwrite_IsLeftAlone()
        {
            // Clips used to delete whatever sat at the composed path, so an unrelated clip
            // sharing a name was destroyed by a request that never asked for a replacement.
            string path = CreateSheet("existing", 4, 1);
            Slice(path, 4, 1);

            var sentinel = new AnimationClip { frameRate = 99f };
            AssetDatabase.CreateAsset(sentinel, $"{TempRoot}/walk.anim");
            AssetDatabase.SaveAssets();

            var result = SetupClips(path, OneClip("walk", 0, 3));

            var after = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim");
            Assert.IsNotNull(after, "the existing clip must survive");
            Assert.AreEqual(99f, after.frameRate, "the existing clip must not be replaced");
            Assert.AreEqual(0, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_EXISTS"));
        }

        [Test]
        public void SetupClips_ExistingClipWithOverwrite_IsReplaced()
        {
            string path = CreateSheet("existing2", 4, 1);
            Slice(path, 4, 1);

            var sentinel = new AnimationClip { frameRate = 99f };
            AssetDatabase.CreateAsset(sentinel, $"{TempRoot}/walk.anim");
            AssetDatabase.SaveAssets();

            string guid = AssetDatabase.AssetPathToGUID($"{TempRoot}/walk.anim");
            var peer = AnimatorController.CreateAnimatorControllerAtPath($"{TempRoot}/Peer.controller");
            var state = peer.layers[0].stateMachine.AddState("Walk");
            state.motion = sentinel;
            AssetDatabase.SaveAssets();
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["clips"] = OneClip("walk", 0, 3),
                    ["output_dir"] = TempRoot,
                    ["overwrite"] = true,
                }
            );

            Assert.AreEqual(1, result.Value<int>("clip_count"));
            var after = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim");
            Assert.IsTrue(sentinel != null && sentinel == after, "The loaded clip must retain its native identity");
            Assert.IsTrue(state.motion != null && state.motion == after, "The peer must still reference the clip");
            Assert.That(File.ReadAllText($"{TempRoot}/Peer.controller"), Does.Contain(guid));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID($"{TempRoot}/walk.anim"));
            Assert.AreEqual(12f, after.frameRate, "an authorised overwrite must actually replace it");
        }

        [TestCase("setup_clips", true, "walk")]
        [TestCase("full_setup", true, "walk")]
        [TestCase("setup_clips", false, "WALK")]
        [TestCase("full_setup", false, "WALK")]
        public void ClipSetup_DuplicateDestinationsPreserveSourceAndOutputs(string action, bool overwrite, string duplicateName)
        {
            string path = CreateSheet("duplicateClips", 4, 1);
            Assert.IsTrue(Slice(path, action == "full_setup" ? 2 : 4, 1).Value<bool>("success"));
            string metaPath = AssetPathUtility.GetFullAssetPath(path) + ".meta";
            byte[] metaBefore = File.ReadAllBytes(metaPath);
            var spritesBefore = SpritesOf(path);
            string clipPath = $"{TempRoot}/walk.anim";
            string clipFile = AssetPathUtility.GetFullAssetPath(clipPath);
            string existingGuid = null;
            byte[] existingClip = null;
            if (overwrite)
            {
                var sentinel = new AnimationClip { frameRate = 99 };
                AssetDatabase.CreateAsset(sentinel, clipPath);
                AssetDatabase.SaveAssetIfDirty(sentinel);
                existingGuid = AssetDatabase.AssetPathToGUID(clipPath);
                existingClip = File.ReadAllBytes(clipFile);
            }

            string controllerPath = $"{TempRoot}/Duplicate.controller";
            var request = new JObject
            {
                ["action"] = action,
                ["path"] = path,
                ["output_dir"] = TempRoot,
                ["overwrite"] = overwrite,
                ["clips"] = new JArray
                {
                    new JObject { ["name"] = "idle", ["end_frame"] = 3 },
                    new JObject
                    {
                        ["name"] = "walk",
                        ["end_frame"] = 1,
                        ["fps"] = 12,
                    },
                    new JObject
                    {
                        ["name"] = duplicateName,
                        ["start_frame"] = 2,
                        ["end_frame"] = 3,
                        ["fps"] = 24,
                    },
                },
            };
            if (action == "full_setup")
            {
                request["cols"] = 4;
                request["controller_path"] = controllerPath;
            }

            var refused = Run(request);

            Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
            Assert.That(refused["diagnostics"].ToString(), Does.Contain("CLIP_DESTINATION_CONFLICT"));
            if (action == "full_setup")
                Assert.AreEqual("setup_clips", refused.Value<string>("step"));
            CollectionAssert.AreEqual(metaBefore, File.ReadAllBytes(metaPath));
            CollectionAssert.AreEqual(spritesBefore, SpritesOf(path));
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath($"{TempRoot}/idle.anim")));
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath(controllerPath)));
            if (overwrite)
            {
                Assert.AreEqual(existingGuid, AssetDatabase.AssetPathToGUID(clipPath));
                CollectionAssert.AreEqual(existingClip, File.ReadAllBytes(clipFile));
            }
            else
                Assert.IsFalse(File.Exists(clipFile));

            request["clips"] = OneClip("walk", 0, 3, fps: 18);
            var applied = Run(request);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(1, applied.Value<int>("clip_count"));
            Assert.AreEqual(18f, AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath).frameRate);
        }

        [Test]
        public void SetupClips_UnimportedDestinationWithoutOverwrite_IsLeftAlone()
        {
            string path = CreateSheet("unimported", 4, 1);
            Slice(path, 4, 1);
            string destination = $"{TempRoot}/walk.anim";
            string fullPath = Path.Combine(Directory.GetParent(Application.dataPath).FullName, destination);
            byte[] sentinel = { 10, 20, 30, 40 };
            File.WriteAllBytes(fullPath, sentinel);

            var result = SetupClips(path, OneClip("walk", 0, 3));

            CollectionAssert.AreEqual(sentinel, File.ReadAllBytes(fullPath));
            Assert.AreEqual(0, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_EXISTS"));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetupClips_DestinationFolder_IsLeftAlone(bool overwrite)
        {
            string path = CreateSheet("foldercollision", 4, 1);
            Slice(path, 4, 1);
            string destination = $"{TempRoot}/walk.anim";
            string guid = AssetDatabase.CreateFolder(TempRoot, "walk.anim");

            var result = Run(
                new JObject
                {
                    ["action"] = "setup_clips",
                    ["path"] = path,
                    ["clips"] = OneClip("walk", 0, 3),
                    ["output_dir"] = TempRoot,
                    ["overwrite"] = overwrite,
                }
            );

            Assert.AreEqual(0, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_PATH"));
            Assert.IsTrue(AssetDatabase.IsValidFolder(destination));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(destination));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void SetupClips_NameThatMerelyContainsAKeyword_IsNotTreatedAsLocomotion()
        {
            // 'grunt' contains the letters of 'run'; substring matching makes it loop.
            string path = CreateSheet("substr", 4, 1);
            Slice(path, 4, 1);
            SetupClips(path, OneClip("grunt", 0, 3));

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/grunt.anim");
            Assert.IsFalse(AnimationUtility.GetAnimationClipSettings(clip).loopTime);
        }

        // =====================================================================
        // setup_controller
        // =====================================================================

        private static JObject SetupController(JArray clips, bool overwrite = false) =>
            Run(
                new JObject
                {
                    ["action"] = "setup_controller",
                    ["clips"] = clips,
                    ["controller_path"] = $"{TempRoot}/Hero.controller",
                    ["overwrite"] = overwrite,
                }
            );

        /// <summary>Slices a sheet and builds the named clips, returning [{name, path}] for the controller.</summary>
        private static JArray BuildClips(string sheet, params string[] names)
        {
            string path = CreateSheet(sheet, names.Length * 2, 1);
            Slice(path, names.Length * 2, 1);

            var defs = new JArray();
            for (int i = 0; i < names.Length; i++)
                defs.Add(
                    new JObject
                    {
                        ["name"] = names[i],
                        ["start_frame"] = i * 2,
                        ["end_frame"] = i * 2 + 1,
                    }
                );
            var clipResult = SetupClips(path, defs);

            var refs = new JArray();
            foreach (string n in names)
            {
                string clipPath = $"{TempRoot}/{n}.anim";
                Assert.IsNotNull(
                    AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath),
                    $"fixture: clip '{n}' was not written to {clipPath}; setup_clips said " + clipResult.ToString(Newtonsoft.Json.Formatting.None)
                );
                refs.Add(new JObject { ["name"] = n, ["path"] = clipPath });
            }
            return refs;
        }

        [Test]
        public void SetupController_WithoutClips_ReturnsError()
        {
            var result = Run(new JObject { ["action"] = "setup_controller", ["controller_path"] = $"{TempRoot}/Hero.controller" });
            Assert.IsFalse(result.Value<bool>("success"));
            // Not just success=false: Newtonsoft reads an absent "success" as false too.
            Assert.That(ErrorText(result), Does.Contain("clips"));
        }

        [Test]
        public void SetupController_WithoutControllerPath_ReturnsError()
        {
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_controller",
                    ["clips"] = new JArray
                    {
                        new JObject { ["name"] = "walk", ["path"] = "x.anim" },
                    },
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("controller_path"));
        }

        // 'Assets' passes SanitizeAssetPath, and the suffix then made it 'Assets.controller' at
        // the project root; 'Assets/' became 'Assets/.controller', a file with no name.
        [TestCase("Assets", "Assets.controller")]
        [TestCase("Assets/", "Assets/.controller")]
        [TestCase("   ", "Assets/   .controller")]
        [TestCase(TempRoot, TempRoot + ".controller")] // an existing folder, no trailing slash
        public void SetupController_ControllerPathThatIsOnlyAFolder_IsRefusedBeforeWriting(string controllerPath, string strayRelative)
        {
            var clips = BuildClips("folderctrl", "idle", "walk");
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_controller",
                    ["clips"] = clips,
                    ["controller_path"] = controllerPath,
                }
            );

            string stray = Path.Combine(Directory.GetParent(Application.dataPath).FullName, strayRelative);
            bool leaked = File.Exists(stray);
            if (leaked)
            {
                File.Delete(stray);
                File.Delete(stray + ".meta");
            }

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("controller_path"));
            Assert.IsFalse(leaked, $"nothing may be written at {strayRelative}");
        }

        [Test]
        public void SetupController_ClipEntryWithoutAName_IsSkippedWithAWarning()
        {
            var clips = BuildClips("nonamectrl", "idle", "walk");
            clips.Add(new JObject { ["path"] = $"{TempRoot}/walk.anim" });

            var result = SetupController(clips);

            Assert.IsTrue(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_NO_NAME"));
        }

        [Test]
        public void SetupController_ClipsThatDoNotExist_ReturnsError()
        {
            var result = SetupController(
                new JArray
                {
                    new JObject { ["name"] = "walk", ["path"] = $"{TempRoot}/missing.anim" },
                }
            );
            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_NOT_FOUND"));
        }

        [Test]
        public void SetupController_EveryEntrySkipped_StillReportsWhy()
        {
            // The all-skipped path returns a generic error, so the caller learned the clips
            // did not load without learning why.
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_controller",
                    ["clips"] = new JArray { 7 },
                    ["controller_path"] = $"{TempRoot}/Skipped.controller",
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result.ToString(), Does.Contain("CLIP_NOT_AN_OBJECT"), "the response must carry the reason the builder recorded");
        }

        [Test]
        public void SetupController_IdleAndWalk_WritesAControllerWithBothStates()
        {
            var result = SetupController(BuildClips("ctrl", "idle", "walk"));
            Assert.IsTrue(result.Value<bool>("success"));

            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Hero.controller");
            Assert.IsNotNull(controller);

            var states = controller.layers[0].stateMachine.states.Select(s => s.state.name).ToArray();
            Assert.That(states, Contains.Item("Idle"));
            Assert.That(states, Contains.Item("walk"));
            Assert.AreEqual(
                "Idle",
                controller.layers[0].stateMachine.defaultState.name,
                "idle is the state a character rests in, so it should be the entry point"
            );
        }

        [Test]
        public void SetupController_OneShotWithoutAnIdleClip_ExitsToLocomotion()
        {
            // The exit was built only toward an Idle state, so without one 'attack' had no way out.
            var result = SetupController(BuildClips("noidle", "walk", "attack"));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());

            var sm = AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Hero.controller").layers[0].stateMachine;
            var walk = sm.states.Select(s => s.state).Single(s => s.name == "walk");
            var attack = sm.states.Select(s => s.state).Single(s => s.name == "attack");
            Assert.That(attack.transitions.Where(t => t.hasExitTime).Select(t => t.destinationState), Contains.Item(walk));
        }

        [Test]
        public void SetupController_OneShotsWithoutALoopingState_DoNotExitIntoEachOther()
        {
            // With no idle or locomotion the default state is itself a one-shot; exiting
            // into it would chain jump into attack and leave the Animator stuck there.
            var result = SetupController(BuildClips("oneshots", "attack", "jump"));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());

            var sm = AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Hero.controller").layers[0].stateMachine;
            Assert.That(sm.states.Select(s => s.state.name), Is.EquivalentTo(new[] { "attack", "jump" }));
            foreach (var state in sm.states.Select(s => s.state))
                Assert.That(state.transitions.Where(t => t.hasExitTime), Is.Empty, $"'{state.name}' got an exit-time transition");
        }

        [Test]
        public void SetupController_TriggersFireFromAnyStateWithoutBlending()
        {
            // Trigger transitions used to come only from states that already existed, so
            // 'attack' could not interrupt 'hurt', which is built after it.
            var result = SetupController(BuildClips("anystate", "idle", "walk", "attack", "hurt"));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());

            var sm = AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Hero.controller").layers[0].stateMachine;
            foreach (var (state, trigger) in new[] { ("attack", "Attack"), ("hurt", "Hurt") })
                Assert.IsTrue(
                    sm.anyStateTransitions.Any(t =>
                        t.destinationState != null
                        && t.destinationState.name == state
                        && t.conditions.Any(c => c.mode == AnimatorConditionMode.If && c.parameter == trigger)
                    ),
                    $"'{state}' needs an Any State transition on '{trigger}'; without one, states built "
                        + "after it cannot be interrupted by it ('attack' could not interrupt 'hurt')"
                );
            Assert.That(
                sm.anyStateTransitions.Where(t => !t.canTransitionToSelf).Select(t => t.destinationState != null ? t.destinationState.name : null),
                Is.Empty,
                "a repeated trigger must restart its clip; with canTransitionToSelf off, Unity keeps " + "the trigger set and replays the state after it ends"
            );

            var blended = sm
                .states.SelectMany(s => s.state.transitions.Select(t => (source: s.state.name, t)))
                .Concat(sm.anyStateTransitions.Select(t => (source: "Any State", t)))
                .Where(x => x.t.duration != 0f)
                .Select(x => $"{x.source} -> {(x.t.destinationState != null ? x.t.destinationState.name : null)} ({x.t.duration})")
                .ToArray();
            Assert.That(blended, Is.Empty, "sprite keys cannot blend, so any blend time only delays the frame change");
        }

        // Each case leaves one clip that no transition plays, so only a warning tells the caller.
        // `named`: what the warning must name, the clip it is about first.
        [TestCase("STATE_UNREACHABLE", "idle,taunt", "'taunt'")]
        // One Idle state: the second idle clip was dropped without a word.
        [TestCase("IDLE_CLIP_UNUSED", "idle,idle_blink", "'idle_blink'", "'idle'")]
        // Both clips got an Any State transition on Attack, and only the first could ever fire.
        [TestCase("TRIGGER_SHARED", "idle,attack,hero_attack", "'hero_attack'", "'attack'", "'Attack'")]
        public void SetupController_ClipThatNoTransitionPlays_IsNamedInAWarning(string code, string clips, params string[] named)
        {
            var result = SetupController(BuildClips("unplayed", clips.Split(',')));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());

            // Not even a transition that can never fire: for a shared trigger the builder used to
            // add a second Any State transition anyway.
            string clip = named[0].Trim('\'');
            var sm = AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Hero.controller").layers[0].stateMachine;
            var incoming = sm
                .anyStateTransitions.Concat(sm.states.SelectMany(s => s.state.transitions))
                .Where(t => t.destinationState != null && t.destinationState.name == clip);
            Assert.That(incoming, Is.Empty, $"a transition leads to '{clip}'");

            var warnings = result["diagnostics"].Where(d => d.Value<string>("code") == code).Select(d => d.Value<string>("message")).ToArray();
            Assert.AreEqual(1, warnings.Length, "diagnostics were " + result["diagnostics"]);
            foreach (string name in named)
                Assert.That(warnings[0], Does.Contain(name));
        }

        [Test]
        public void SetupController_WalkAndRun_BuildsASpeedDrivenBlendTree()
        {
            var result = SetupController(BuildClips("blend", "idle", "walk", "run"));
            Assert.IsTrue(result.Value<bool>("success"));

            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Hero.controller");
            Assert.That(controller.parameters.Select(p => p.name), Contains.Item("Speed"));

            var loco = controller.layers[0].stateMachine.states.Select(s => s.state).SingleOrDefault(s => s.name == "Locomotion");
            Assert.IsNotNull(
                loco,
                "two locomotion clips should collapse into one blend tree state; states were: "
                    + string.Join(", ", controller.layers[0].stateMachine.states.Select(s => s.state.name))
            );

            var tree = loco.motion as BlendTree;
            Assert.IsNotNull(tree);
            Assert.AreEqual("Speed", tree.blendParameter);
            // walk sits below run on the axis, otherwise the character sprints while strolling.
            Assert.AreEqual(new[] { "walk", "run" }, tree.children.Select(c => c.motion.name).ToArray());
            // The values, not just the order: with automatic thresholds left on, Unity
            // overwrote 1/2 with 0/1 and this line is what notices.
            Assert.AreEqual(new[] { 1f, 2f }, tree.children.Select(c => c.threshold).ToArray());
        }

        [TestCase("attack", "Attack")]
        // Naming the trigger after the first segment would give 'Hero', not 'Attack'.
        [TestCase("hero_attack", "Attack", "Hero")]
        // The letters of 'hit' sit inside 'white', which under substring matching arms
        // a trigger the clip never asked for.
        [TestCase("white_flash", null, "Hit", "White")]
        // Detect used to lowercase before tokenizing, and the tokenizer splits camelCase
        // on char.IsUpper - so 'heroAttack' became one word and matched no keyword.
        [TestCase("heroAttack", "Attack")]
        // 'heroXMLAttack' has no lower-to-upper boundary at the acronym's end, so it
        // tokenized as 'xmlattack' and lost the trigger its snake_case twin gets.
        [TestCase("heroXMLAttack", "Attack")]
        // 'heroATTACK' held already - the break comes from the lowercase 'o' - so it is a
        // parity tripwire; 'XMLSlash' has no lowercase at the boundary and depends on the fix.
        [TestCase("heroATTACK", "Attack")]
        [TestCase("XMLSlash", "Slash")]
        public void SetupController_TriggerIsNamedAfterTheActionWord(string clipName, string trigger, params string[] absent)
        {
            var result = SetupController(BuildClips("trig", "idle", clipName));
            Assert.IsTrue(result.Value<bool>("success"));

            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Hero.controller");
            var names = controller.parameters.Select(p => p.name).ToArray();
            if (trigger != null)
            {
                var found = controller.parameters.SingleOrDefault(p => p.name == trigger);
                Assert.IsNotNull(found, $"expected trigger '{trigger}'; parameters present: " + string.Join(", ", names));
                Assert.AreEqual(AnimatorControllerParameterType.Trigger, found.type);
            }
            foreach (string name in absent)
                Assert.That(names, Has.No.Member(name));
        }

        [Test]
        public void SetupController_ControllerPathEscapingAssets_FailsWithAMessage()
        {
            var clips = BuildClips("escapectrl", "idle", "walk");
            var result = Run(
                new JObject
                {
                    ["action"] = "setup_controller",
                    ["clips"] = clips,
                    ["controller_path"] = $"{TempRoot}/../../../Hero.controller",
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain("controller_path"));
        }

        [Test]
        public void SetupController_ExistingControllerWithoutOverwrite_RefusesInsteadOfReplacing()
        {
            var clips = BuildClips("exists", "idle", "walk");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));

            var second = SetupController(clips);
            Assert.IsFalse(second.Value<bool>("success"));
            Assert.That(second["diagnostics"].ToString(), Does.Contain("CONTROLLER_EXISTS"));
        }

        [TestCase("state")]
        [TestCase("machine")]
        [TestCase("transition")]
        public void SetupController_RebuildKeepsSerializedGraphPeer(string kind)
        {
            var clips = BuildClips("peer", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string path = $"{TempRoot}/Hero.controller";
            var machine = AssetDatabase.LoadAssetAtPath<AnimatorController>(path).layers[0].stateMachine;
            var state = machine.states[0].state;
            var transition = state.AddTransition(state);
            EditorUtility.SetDirty(state);
            AssetDatabase.SaveAssetIfDirty(state);
            var peer = ScriptableObject.CreateInstance<VerificationAsset>();
            string other = $"{TempRoot}/GraphPeer.asset";
            peer.reference =
                kind == "state" ? state
                : kind == "machine" ? machine
                : (UnityEngine.Object)transition;
            AssetDatabase.CreateAsset(peer, other);
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(peer.reference, out string guid, out long local));
            Assert.AreNotEqual(0, local);
            UnityEngine.Resources.UnloadAsset(peer);
            AssetDatabase.ImportAsset(other, ImportAssetOptions.ForceSynchronousImport);
            Assert.IsTrue(AssetDatabase.LoadAssetAtPath<VerificationAsset>(other).reference != null);
            Assert.IsTrue(SetupController(clips, true).Value<bool>("success"));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            AssetDatabase.ImportAsset(other, ImportAssetOptions.ForceSynchronousImport);
            var saved = AssetDatabase.LoadAssetAtPath<VerificationAsset>(other).reference;
            Assert.IsTrue(saved != null, kind);
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(saved, out string after, out long current));
            Assert.AreEqual((guid, local), (after, current));
            var retained =
                saved is AnimatorStateMachine group ? group.states[0].state
                : saved is AnimatorStateTransition edge ? edge.destinationState
                : (AnimatorState)saved;
            Assert.IsTrue(retained != null && retained.transitions.Any(t => t != null && t.destinationState == retained));
        }

        [Test]
        public void SetupController_RebuildKeepsSharedBlendTree()
        {
            var clips = BuildClips("sharedLocomotion", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string path = $"{TempRoot}/Hero.controller";
            var old = AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Single();
            var peer = AnimatorController.CreateAnimatorControllerAtPath($"{TempRoot}/TreePeer.controller");
            var state = peer.layers[0].stateMachine.AddState("Other");
            state.motion = old;
            AssetDatabase.SaveAssets();
            Assert.IsTrue(SetupController(clips, true).Value<bool>("success"));
            Assert.IsTrue(old != null && old == state.motion);
        }

        [TestCase("exposed")]
        [TestCase("director")]
        [TestCase("embedded")]
        public void SetupController_RebuildKeepsUnsavedSceneReference(string source)
        {
            var clips = BuildClips("exposed", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string path = $"{TempRoot}/Hero.controller";
            var tree = AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Single();
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(tree, out string guid, out long id));
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var key = new PropertyName("held-motion");
            VerificationAsset embedded = null;
            Object Read(GameObject root)
            {
                if (source == "embedded")
                    return ((VerificationAsset)root.GetComponent<PrefabAssignmentFixture>().reference).reference;
                if (source == "exposed")
                    return root.GetComponent<PrefabAssignmentFixture>().exposed.defaultValue;
                var value = root.GetComponent<UnityEngine.Playables.PlayableDirector>().GetReferenceValue(key, out bool valid);
                Assert.IsTrue(valid);
                return value;
            }
            try
            {
                var root = new GameObject("holder");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, scene);
                string scenePath = $"{TempRoot}/Exposed.unity";
                if (source == "director")
                    root.AddComponent<UnityEngine.Playables.PlayableDirector>();
                else
                    root.AddComponent<PrefabAssignmentFixture>();
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, scenePath));
                if (source == "director")
                {
                    var binding = root.GetComponent<UnityEngine.Playables.PlayableDirector>();
                    binding.SetReferenceValue(key, tree);
                    EditorUtility.SetDirty(binding);
                }
                else
                {
                    var component = root.GetComponent<PrefabAssignmentFixture>();
                    if (source == "embedded")
                    {
                        embedded = ScriptableObject.CreateInstance<VerificationAsset>();
                        embedded.reference = tree;
                        component.reference = embedded;
                        EditorUtility.SetDirty(embedded);
                        Assert.IsFalse(EditorUtility.IsPersistent(embedded));
                    }
                    else
                        component.exposed.defaultValue = tree;
                    EditorUtility.SetDirty(component);
                }
                Assert.AreSame(tree, Read(root));
                Assert.IsTrue(SetupController(clips, true).Value<bool>("success"));
                Assert.IsTrue(Read(root) != null);
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, scenePath));
                Assert.IsTrue(EditorSceneManager.CloseScene(scene, true));
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
                var saved = Read(scene.GetRootGameObjects().Single());
                Assert.IsTrue(saved != null);
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(saved, out string kept, out long keptId));
                Assert.AreEqual((guid, id), (kept, keptId));
            }
            finally
            {
                if (scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.CloseScene(scene, true);
                if (embedded != null && !EditorUtility.IsPersistent(embedded))
                    Object.DestroyImmediate(embedded);
            }
        }

        [Test]
        public void SetupController_RebuildKeepsSameFileClipEvent()
        {
            var clips = BuildClips("embedded", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string path = $"{TempRoot}/Hero.controller";
            var tree = AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Single();
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(tree, out string guid, out long id));
            var clip = new AnimationClip { name = "Embedded" };
            AssetDatabase.AddObjectToAsset(clip, path);
            AnimationUtility.SetAnimationEvents(
                clip,
                new[]
                {
                    new AnimationEvent { functionName = "Sample", objectReferenceParameter = tree },
                }
            );
            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssets();
            Assert.IsFalse(EditorUtility.IsDirty(clip));
            Assert.IsTrue(SetupController(clips, true).Value<bool>("success"));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var saved = AssetDatabase.LoadAllAssetsAtPath(path).OfType<AnimationClip>().Single(x => x.name == "Embedded");
            var target = AnimationUtility.GetAnimationEvents(saved).Single().objectReferenceParameter;
            Assert.IsTrue(target != null);
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string kept, out long keptId));
            Assert.AreEqual((guid, id), (kept, keptId));
        }

        [Test]
        public void ExternalSubAssets_ObserveSplitIdsAndRejectUnsupportedFiles()
        {
            var ids = Enumerable.Range(1, 4096).ToDictionary(n => (long)n + 1000000, _ => (Object)null);
            ids.Add(long.MinValue, null);
            char[] buffer = new char[64];
            int matches = 0;
            bool Inspect(string text)
            {
                using var reader = new StringReader(text);
                return SubAssetReferences.InspectText(reader, buffer, ids, _ => matches++);
            }
            Assert.IsFalse(Inspect("binary"));
            Assert.IsFalse(Inspect("%YAML 1.1\n\0"));
            Assert.IsTrue(Inspect("%YAML 1.1\n" + new string(' ', 38) + "fileID: -9223372036854775808, other: 1004096"));
            Assert.AreEqual(2, matches);
            Assert.AreEqual(4095, ids.Count);
        }

        [Test]
        public void SetupController_KeepsUnsavedObjectReferenceKeyframe()
        {
            var clips = BuildClips("curve", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string path = $"{TempRoot}/Hero.controller";
            var tree = AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Single();
            var clip = new AnimationClip();
            AssetDatabase.CreateAsset(clip, $"{TempRoot}/Curve.anim");
            AssetDatabase.SaveAssetIfDirty(clip);
            var binding = EditorCurveBinding.PPtrCurve("", typeof(PrefabAssignmentFixture), "reference");
            AnimationUtility.SetObjectReferenceCurve(
                clip,
                binding,
                new[]
                {
                    new ObjectReferenceKeyframe { time = 0, value = tree },
                }
            );
            EditorUtility.SetDirty(clip);
            Assert.IsTrue(SetupController(clips, true).Value<bool>("success"));
            var kept = AnimationUtility.GetObjectReferenceCurve(clip, binding).Single().value;
            Assert.IsTrue(kept != null && kept == tree);
            Assert.IsTrue(EditorUtility.IsDirty(clip));
        }

        [TestCase("prefab")]
        [TestCase("scene")]
        [TestCase("clip")]
        [TestCase("unsaved")]
        public void SetupController_RebuildKeepsMotionUsedOutsideControllers(string kind)
        {
            var clips = BuildClips("external", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            var path = $"{TempRoot}/Hero.controller";
            var tree = AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Single();
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(tree, out string guid, out long localId));
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var target = $"{TempRoot}/Holder";
            try
            {
                var root = new GameObject("holder");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, scene);
                var child = new GameObject("inactive");
                child.transform.SetParent(root.transform);
                child.SetActive(false);
                var holder = child.AddComponent<PrefabAssignmentFixture>();
                if (kind == "clip")
                {
                    var clip = new AnimationClip();
                    AssetDatabase.CreateAsset(clip, target + ".anim");
                    AnimationUtility.SetAnimationEvents(
                        clip,
                        new[]
                        {
                            new AnimationEvent { functionName = "Sample", objectReferenceParameter = tree },
                        }
                    );
                    AssetDatabase.SaveAssetIfDirty(clip);
                }
                else
                {
                    holder.reference = tree;
                    EditorUtility.SetDirty(holder);
                    if (kind == "scene")
                        Assert.IsTrue(EditorSceneManager.SaveScene(scene, target + ".unity"));
                    if (kind == "prefab")
                        Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(root, target + ".prefab"));
                }
                if (kind != "unsaved")
                    Assert.IsTrue(EditorSceneManager.CloseScene(scene, true));
                Assert.IsTrue(SetupController(clips, true).Value<bool>("success"));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                Object retained;
                if (kind == "clip")
                {
                    AssetDatabase.ImportAsset(target + ".anim", ImportAssetOptions.ForceSynchronousImport);
                    retained = AnimationUtility
                        .GetAnimationEvents(AssetDatabase.LoadAssetAtPath<AnimationClip>(target + ".anim"))
                        .Single()
                        .objectReferenceParameter;
                }
                else
                {
                    if (kind == "scene")
                    {
                        scene = EditorSceneManager.OpenScene(target + ".unity", OpenSceneMode.Additive);
                        root = scene.GetRootGameObjects().Single();
                    }
                    if (kind == "prefab")
                    {
                        AssetDatabase.ImportAsset(target + ".prefab", ImportAssetOptions.ForceSynchronousImport);
                        root = AssetDatabase.LoadAssetAtPath<GameObject>(target + ".prefab");
                    }
                    retained = root.GetComponentInChildren<PrefabAssignmentFixture>(true).reference;
                }
                Assert.IsTrue(retained is BlendTree && retained != null, kind);
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(retained, out string actual, out long id));
                Assert.AreEqual((guid, localId), (actual, id));
            }
            finally
            {
                if (scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.CloseScene(scene, true);
            }
        }

        [Test]
        public void SetupController_RebuildKeepsSavedTreeWhenPeerHasUnsavedRemoval()
        {
            var clips = BuildClips("dirtyPeer", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            var old = AssetDatabase.LoadAllAssetsAtPath($"{TempRoot}/Hero.controller").OfType<BlendTree>().Single();
            var peer = AnimatorController.CreateAnimatorControllerAtPath($"{TempRoot}/TreePeer.controller");
            var state = peer.layers[0].stateMachine.AddState("Other");
            state.motion = old;
            EditorUtility.SetDirty(state);
            AssetDatabase.SaveAssets();
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(old, out string guid, out long fileId));
            state.motion = null;
            EditorUtility.SetDirty(state);
            Assert.IsTrue(SetupController(clips, true).Value<bool>("success"));
            Assert.IsTrue(old != null, "The on-disk peer still refers to this tree");
            Assert.IsNull(state.motion);
            Assert.IsTrue(EditorUtility.IsDirty(state));
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(old, out string kept, out long keptId));
            Assert.AreEqual(guid, kept);
            Assert.AreEqual(fileId, keptId);

            // Import a copy of the peer's saved bytes without saving its dirty state.
            string snapshot = $"{TempRoot}/SavedPeer.controller";
            System.IO.File.Copy(AssetDatabase.GetAssetPath(peer), snapshot);
            AssetDatabase.ImportAsset(snapshot, ImportAssetOptions.ForceSynchronousImport);
            var reopened = AssetDatabase.LoadAssetAtPath<AnimatorController>(snapshot);
            var restored = reopened.layers[0].stateMachine.states.Single().state.motion;
            Assert.IsTrue(restored is BlendTree);
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(restored, out string saved, out long savedId));
            Assert.AreEqual(guid, saved);
            Assert.AreEqual(fileId, savedId);
        }

        [Test]
        public void SetupController_ExistingControllerWithOverwrite_Replaces()
        {
            var clips = BuildClips("overwrite", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));

            // Marked so reuse is distinguishable from replacement: two successes fit both.
            string ctrlPath = $"{TempRoot}/Hero.controller";
            var first = AssetDatabase.LoadAssetAtPath<AnimatorController>(ctrlPath);
            first.AddParameter("SentinelFromFirstBuild", AnimatorControllerParameterType.Bool);
            AssetDatabase.SaveAssets();

            string guid = AssetDatabase.AssetPathToGUID(ctrlPath);
            var root = new GameObject("Loaded");
            try
            {
                var animator = root.AddComponent<Animator>();
                animator.runtimeAnimatorController = first;
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, $"{TempRoot}/Loaded.prefab");
                Assert.AreEqual(1, AssetDatabase.LoadAllAssetsAtPath(ctrlPath).OfType<BlendTree>().Count());
                int count = AssetDatabase.LoadAllAssetsAtPath(ctrlPath).Length;
                for (int i = 0; i < 2; i++)
                {
                    var result = SetupController(clips, overwrite: true);
                    Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                    Assert.AreSame(first, animator.runtimeAnimatorController);
                    Assert.AreSame(first, prefab.GetComponent<Animator>().runtimeAnimatorController);
                    Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(ctrlPath));
                    Assert.AreEqual(count, AssetDatabase.LoadAllAssetsAtPath(ctrlPath).Length);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }

            var second = AssetDatabase.LoadAssetAtPath<AnimatorController>(ctrlPath);
            Assert.That(
                second.parameters.Select(p => p.name),
                Has.No.Member("SentinelFromFirstBuild"),
                "An overwrite replaces the state graph while retaining the controller."
            );
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SavedControllerHasNoPartialUndoRecord(bool overwrite)
        {
            var clips = BuildClips("undo", "idle", "walk");
            string path = $"{TempRoot}/Hero.controller";
            if (overwrite)
                Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            var marker = new GameObject("prior");
            try
            {
                Undo.IncrementCurrentGroup();
                Undo.RegisterCompleteObjectUndo(marker, "unrelated change");
                marker.name = "later";
                Undo.IncrementCurrentGroup();
                Assert.IsTrue(SetupController(clips, overwrite).Value<bool>("success"));
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
                int parameters = controller.parameters.Length;
                int states = controller.layers[0].stateMachine.states.Length;
                Assert.Greater(states, 0);
                Undo.PerformUndo();
                CheckGraph();
                Undo.PerformRedo();
                CheckGraph();
                void CheckGraph()
                {
                    AssetDatabase.SaveAssetIfDirty(controller);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                    controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
                    Assert.AreEqual(1, controller.layers.Length);
                    Assert.AreEqual(states, controller.layers[0].stateMachine.states.Length);
                    Assert.AreEqual(parameters, controller.parameters.Length);
                }
            }
            finally
            {
                Undo.ClearUndo(marker);
                Object.DestroyImmediate(marker);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RebuildPreservesNestedBehaviourReferencesRetainedFromAnotherFile(bool cycle)
        {
            var clips = BuildClips("nestedBehaviour", "walk", "run");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string path = $"{TempRoot}/Hero.controller";
            var owner = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            var state = owner.layers[0].stateMachine.states[0].state;
            var tree = AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Single();
            var holder = ScriptableObject.CreateInstance<VerificationAsset>();
            var first = ScriptableObject.CreateInstance<SpriteBehaviourFixture>();
            var second = ScriptableObject.CreateInstance<SpriteBehaviourFixture>();
            AssetDatabase.AddObjectToAsset(first, owner);
            AssetDatabase.AddObjectToAsset(second, owner);
            state.behaviours = new StateMachineBehaviour[] { first, second };
            first.reference = cycle ? (Object)second : tree;
            second.reference = first;
            second.other = tree;
            holder.reference = first;
            string peerPath = $"{TempRoot}/Peer.asset";
            AssetDatabase.CreateAsset(holder, peerPath);
            foreach (Object item in new Object[] { owner, state, first, second, holder })
                EditorUtility.SetDirty(item);
            AssetDatabase.SaveAssets();
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(tree, out string guid, out long id));

            Assert.IsTrue(SetupController(clips, true).Value<bool>("success"));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(peerPath, ImportAssetOptions.ForceUpdate);
            var restored = (SpriteBehaviourFixture)AssetDatabase.LoadAssetAtPath<VerificationAsset>(peerPath).reference;
            Assert.IsTrue(restored != null);
            Assert.IsTrue(restored.reference != null);
            var target = cycle ? ((SpriteBehaviourFixture)restored.reference).other : restored.reference;
            Assert.IsTrue(target is BlendTree);
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(target, out string kept, out long keptId));
            Assert.AreEqual(guid, kept);
            Assert.AreEqual(id, keptId);
            Assert.AreEqual(cycle ? 2 : 1, AssetDatabase.LoadAllAssetsAtPath(path).OfType<SpriteBehaviourFixture>().Count());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RebuildRetiresStateMachineStateAndSyncedLayerBehaviours(bool shared)
        {
            var clips = BuildClips("behaviours", "idle", "walk");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string path = $"{TempRoot}/Hero.controller";
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            var root = controller.layers[0].stateMachine;
            var state = root.states[0].state;
            var stateBehaviour = ScriptableObject.CreateInstance<SpriteBehaviourFixture>();
            var machineBehaviour = ScriptableObject.CreateInstance<SpriteBehaviourFixture>();
            AssetDatabase.AddObjectToAsset(stateBehaviour, controller);
            AssetDatabase.AddObjectToAsset(machineBehaviour, controller);
            state.behaviours = new StateMachineBehaviour[] { stateBehaviour };
            root.behaviours = new StateMachineBehaviour[] { machineBehaviour };
            EditorUtility.SetDirty(state);
            EditorUtility.SetDirty(root);
            var extra = ScriptableObject.CreateInstance<SpriteBehaviourFixture>();
            AssetDatabase.AddObjectToAsset(extra, controller);
            var layer = new AnimatorControllerLayer { name = "Sync", syncedLayerIndex = 0 };
            layer.SetOverrideBehaviours(state, new StateMachineBehaviour[] { extra });
            var tree = new BlendTree { name = "Override" };
            AssetDatabase.AddObjectToAsset(tree, controller);
            layer.SetOverrideMotion(state, tree);
            string peerPath = $"{TempRoot}/SyncPeer.controller";
            if (shared)
            {
                var peer = AnimatorController.CreateAnimatorControllerAtPath(peerPath);
                var peerState = peer.layers[0].stateMachine.AddState("Other");
                var synced = new AnimatorControllerLayer { name = "PeerSync", syncedLayerIndex = 0 };
                synced.SetOverrideMotion(peerState, tree);
                synced.SetOverrideBehaviours(peerState, new StateMachineBehaviour[] { extra });
                peer.layers = new[] { peer.layers[0], synced };
                EditorUtility.SetDirty(peer);
                AssetDatabase.SaveAssetIfDirty(peer);
            }
            controller.layers = new[] { controller.layers[0], layer };
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            Assert.AreEqual(3, AssetDatabase.LoadAllAssetsAtPath(path).OfType<SpriteBehaviourFixture>().Count());
            string Identity(Object asset)
            {
                Assert.IsNotNull(asset);
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long localId));
                return guid + "/" + localId;
            }
            string treeId = Identity(tree),
                behaviourId = Identity(extra);
            var replacement = SetupController(clips, true);
            Assert.IsTrue(replacement.Value<bool>("success"), replacement.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var assets = AssetDatabase.LoadAllAssetsAtPath(path);
            Assert.AreEqual(shared ? 1 : 0, assets.OfType<SpriteBehaviourFixture>().Count());
            Assert.AreEqual(shared ? 1 : 0, assets.OfType<BlendTree>().Count(item => item.name == "Override"));
            if (shared)
            {
                AssetDatabase.ImportAsset(peerPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                var layers = AssetDatabase.LoadAssetAtPath<AnimatorController>(peerPath).layers;
                var other = layers[0].stateMachine.states.Single().state;
                Assert.AreEqual(treeId, Identity(layers[1].GetOverrideMotion(other)));
                Assert.AreEqual(behaviourId, Identity(layers[1].GetOverrideBehaviours(other).Single()));
            }
        }

        [Test]
        public void PendingControllerEditsPreventOverwrite()
        {
            var clips = BuildClips("pending", "idle");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string path = $"{TempRoot}/Hero.controller";
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            controller.AddParameter("Unsaved", AnimatorControllerParameterType.Float);
            EditorUtility.SetDirty(controller);
            var refusal = SetupController(clips, overwrite: true);
            Assert.IsFalse(refusal.Value<bool>("success"));
            StringAssert.Contains("unsaved edits", refusal.ToString());
            Assert.AreEqual("Unsaved", controller.parameters.Last().name);
        }

        [Test]
        public void SetupController_UnimportedDestinationWithoutOverwrite_IsLeftAlone()
        {
            var clips = BuildClips("unimportedcontroller", "idle");
            string destination = $"{TempRoot}/Hero.controller";
            string fullPath = Path.Combine(Directory.GetParent(Application.dataPath).FullName, destination);
            byte[] sentinel = { 10, 20, 30, 40 };
            File.WriteAllBytes(fullPath, sentinel);

            var result = SetupController(clips);

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CONTROLLER_EXISTS"));
            CollectionAssert.AreEqual(sentinel, File.ReadAllBytes(fullPath));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SetupController_SuffixedDestinationFolder_IsLeftAlone(bool overwrite)
        {
            var clips = BuildClips("suffixedfolder", "idle");
            string destination = $"{TempRoot}/Hero.controller";
            string guid = AssetDatabase.CreateFolder(TempRoot, "Hero.controller");

            var result = Run(
                new JObject
                {
                    ["action"] = "setup_controller",
                    ["clips"] = clips,
                    ["controller_path"] = $"{TempRoot}/Hero",
                    ["overwrite"] = overwrite,
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("BAD_PARAM"));
            Assert.IsTrue(AssetDatabase.IsValidFolder(destination));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(destination));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase("output_dir")]
        [TestCase("controller_path")]
        [TestCase("clips")]
        public void FullSetup_InvalidDestinationOrClips_IsRefusedBeforeChangingTheImporter(string key)
        {
            string path = CreateSheet("preflight", 4, 1);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            string before = EditorJsonUtility.ToJson(importer);
            var parameters = new JObject
            {
                ["action"] = "full_setup",
                ["path"] = path,
                ["cols"] = 4,
                [key] = key == "clips" ? (JToken)new JObject() : "Assets/../outside",
            };

            var result = Run(parameters);

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("BAD_PARAM"));
            Assert.AreEqual(before, EditorJsonUtility.ToJson(importer));
            Assert.IsEmpty(AssetDatabase.FindAssets("t:AnimationClip", new[] { TempRoot }));
            Assert.IsEmpty(AssetDatabase.FindAssets("t:AnimatorController", new[] { TempRoot }));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void SetupController_OverwriteThatCannotBuildAReplacement_KeepsTheOldController()
        {
            var clips = BuildClips("s2", "idle", "walk");
            Assert.IsTrue(SetupController(clips).Value<bool>("success"));
            string ctrl = $"{TempRoot}/Hero.controller";
            var before = AssetDatabase.LoadAssetAtPath<AnimatorController>(ctrl);
            Assert.IsNotNull(before);

            // Every replacement clip is unloadable, so the rebuild cannot succeed.
            var doomed = new JArray
            {
                new JObject { ["name"] = "idle", ["path"] = $"{TempRoot}/does_not_exist.anim" },
            };
            Run(
                new JObject
                {
                    ["action"] = "setup_controller",
                    ["clips"] = doomed,
                    ["controller_path"] = ctrl,
                    ["overwrite"] = true,
                }
            );

            Assert.IsNotNull(
                AssetDatabase.LoadAssetAtPath<AnimatorController>(ctrl),
                "a failed rebuild must not leave the caller without the controller they had"
            );
        }

        // =====================================================================
        // full_setup
        // =====================================================================

        // A second run without overwrite refuses the predictable collision before slicing or
        // writing a new clip. `fixes`: what the refusal must offer.
        [TestCase(null, "setup_clips", "ALL_CLIPS_EXIST", "overwrite=true", "setup_controller")]
        [TestCase("s5_new", "setup_controller", "CONTROLLER_EXISTS", "overwrite=true")]
        public void FullSetup_RerunWithoutOverwrite_StopsAtTheRefusingStepBeforeTouchingTheScene(
            string secondClip,
            string step,
            string code,
            params string[] fixes
        )
        {
            string path = CreateSheet("s5", 4, 1);
            var go = new GameObject("SpriteTest_S5");
            try
            {
                string ctrl = $"{TempRoot}/S5.controller";
                Run(
                    new JObject
                    {
                        ["action"] = "full_setup",
                        ["path"] = path,
                        ["cols"] = 4,
                        ["output_dir"] = TempRoot,
                        ["controller_path"] = ctrl,
                    }
                );

                var rerun = new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["output_dir"] = TempRoot,
                    ["controller_path"] = ctrl,
                    ["add_to_scene"] = true,
                    ["scene_target"] = "SpriteTest_S5",
                };
                if (secondClip != null)
                    rerun["animation_name"] = secondClip;
                var result = Run(rerun);

                Assert.IsFalse(result.Value<bool>("success"));
                Assert.AreEqual(step, result.Value<string>("step"), "the response must name the step that refused; it was " + result);
                var refusal = result["diagnostics"].FirstOrDefault(d => d.Value<string>("code") == code);
                Assert.IsNotNull(refusal, "diagnostics were " + result["diagnostics"]);
                Assert.AreEqual("error", refusal.Value<string>("severity"));
                string offered = string.Join(" ", refusal["fix_options"].Values<string>());
                foreach (string fix in fixes)
                    Assert.That(offered, Does.Contain(fix));
                Assert.IsNull(go.GetComponent<Animator>(), "a refused step must not go on to modify the scene");
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void FullSetup_RequestedSceneTargetMissing_IsNotReportedAsSuccess()
        {
            string path = CreateSheet("s6", 4, 1);
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["output_dir"] = TempRoot,
                    ["controller_path"] = $"{TempRoot}/S6.controller",
                    ["add_to_scene"] = true,
                    ["scene_target"] = "NoSuchObject",
                }
            );

            Assert.IsFalse(result.Value<bool>("success"), "an attachment that was asked for and did not happen is not a success");
            Assert.That(result["diagnostics"].ToString(), Does.Contain("SCENE_TARGET_NOT_FOUND"));
            // Asserted on the message rather than only the diagnostics array, because reading
            // the array was what let this refusal keep a shape no other refusal in the tool has.
            Assert.AreEqual("add_to_scene", result.Value<string>("step"));
            Assert.That(ErrorText(result), Does.Contain("NoSuchObject"));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void FullSetup_InvalidSceneTarget_PreservesImporterAssetsAndDirtyState(int targetCase)
        {
            string path = CreateSheet("targetpreflight", 4, 1);
            string clipPath = $"{TempRoot}/walk.anim";
            string controllerPath = $"{TempRoot}/Target.controller";
            AssetDatabase.CreateAsset(new AnimationClip { frameRate = 37 }, clipPath);
            var controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
            AssetDatabase.SaveAssets();
            var first = targetCase == 2 ? new GameObject("SpritePreflightDuplicate") : null;
            var second = targetCase == 2 ? new GameObject("SpritePreflightDuplicate") : null;
            var importer = AssetImporter.GetAtPath(path);
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
            string importerBefore = EditorJsonUtility.ToJson(importer);
            string clipBefore = EditorJsonUtility.ToJson(clip);
            byte[] controllerBefore = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(controllerPath));
            bool importerDirty = EditorUtility.IsDirty(importer);
            bool clipDirty = EditorUtility.IsDirty(clip);
            bool controllerDirty = EditorUtility.IsDirty(controller);
            bool sceneDirty = EditorSceneManager.GetActiveScene().isDirty;
            try
            {
                var parameters = new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["animation_name"] = "walk",
                    ["output_dir"] = TempRoot,
                    ["controller_path"] = controllerPath,
                    ["overwrite"] = true,
                    ["add_to_scene"] = true,
                };
                if (targetCase != 0)
                    parameters["scene_target"] = targetCase == 2 ? "SpritePreflightDuplicate" : "SpritePreflightMissing";
                var result = Run(parameters);

                Assert.IsFalse(result.Value<bool>("success"));
                Assert.AreEqual("add_to_scene", result.Value<string>("step"));
                string code =
                    targetCase == 0 ? "SCENE_TARGET_MISSING"
                    : targetCase == 2 ? "SCENE_TARGET_AMBIGUOUS"
                    : "SCENE_TARGET_NOT_FOUND";
                Assert.That(result["diagnostics"].ToString(), Does.Contain(code));
                Assert.AreEqual(importerBefore, EditorJsonUtility.ToJson(importer));
                Assert.AreEqual(clipBefore, EditorJsonUtility.ToJson(AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath)));
                CollectionAssert.AreEqual(controllerBefore, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(controllerPath)));
                Assert.AreEqual(importerDirty, EditorUtility.IsDirty(importer));
                Assert.AreEqual(clipDirty, EditorUtility.IsDirty(clip));
                Assert.AreEqual(controllerDirty, EditorUtility.IsDirty(controller));
                Assert.AreEqual(sceneDirty, EditorSceneManager.GetActiveScene().isDirty);
                Assert.IsNull(result["controller_path"], "preflight did not write a controller");
                UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
            }
            finally
            {
                if (first != null)
                    Object.DestroyImmediate(first);
                if (second != null)
                    Object.DestroyImmediate(second);
            }
        }

        [Test]
        public void FullSetup_ExistingPrefabAnimatorSurvivesUndoRedoAndSceneReopen()
        {
            var fixture = new PrefabTestSceneFixture();
            fixture.PrepareRunnerBootstrap();
            try
            {
                var scene = fixture.Create("McpSpritePersistence_", System.Guid.NewGuid().ToString("N"));
                string sheet = CreateSheet("persistent", 4, 1);
                string prefabPath = TempRoot + "/Sprite.prefab";
                string controllerPath = TempRoot + "/Assigned.controller";
                string targetName = "SpritePersistence_" + System.Guid.NewGuid().ToString("N");
                var root = new GameObject("SpriteRoot");
                var sourceChild = new GameObject(targetName, typeof(Animator), typeof(SpriteRenderer));
                sourceChild.transform.SetParent(root.transform, false);
                GameObject prefab;
                try
                {
                    prefab = PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                    Assert.IsNotNull(prefab);
                }
                finally
                {
                    Object.DestroyImmediate(root);
                }
                byte[] source = File.ReadAllBytes(prefabPath);
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                string instanceName = instance.name;
                var animator = instance.GetComponentInChildren<Animator>();
                Undo.IncrementCurrentGroup();
                var result = Run(
                    new JObject
                    {
                        ["action"] = "full_setup",
                        ["path"] = sheet,
                        ["cols"] = 4,
                        ["output_dir"] = TempRoot,
                        ["controller_path"] = controllerPath,
                        ["add_to_scene"] = true,
                        ["scene_target"] = targetName,
                    }
                );
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.AreSame(animator, instance.GetComponentInChildren<Animator>());
                var controller = AssetDatabase.LoadAssetAtPath<RuntimeAnimatorController>(controllerPath);
                Assert.AreSame(controller, animator.runtimeAnimatorController);
                Assert.IsTrue(
                    PrefabUtility
                        .GetPropertyModifications(instance)
                        .Any(mod => mod.target == PrefabUtility.GetCorrespondingObjectFromSource(animator) && mod.propertyPath == "m_Controller")
                );
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Undo.PerformUndo();
                Assert.IsNull(animator.runtimeAnimatorController);
                Undo.PerformRedo();
                Assert.AreSame(controller, animator.runtimeAnimatorController);
                Assert.IsTrue(EditorSceneManager.SaveScene(scene, TempRoot + "/" + scene.name + ".unity"));
                scene = fixture.ReopenSavedScene();
                animator = scene.GetRootGameObjects().Single(go => go.name == instanceName).GetComponentInChildren<Animator>();
                Assert.AreSame(controller, animator.runtimeAnimatorController);
                Assert.IsNull(PrefabUtility.GetCorrespondingObjectFromSource(animator).runtimeAnimatorController);
                CollectionAssert.AreEqual(source, File.ReadAllBytes(prefabPath));
            }
            finally
            {
                fixture.Close();
                fixture.RestoreRunnerBootstrap();
            }
        }

        [Test]
        public void FullSetup_ControllerPathWithoutExtension_StillReachesTheSceneObject()
        {
            string path = CreateSheet("s7", 4, 1);
            var go = new GameObject("SpriteTest_S7");
            try
            {
                var result = Run(
                    new JObject
                    {
                        ["action"] = "full_setup",
                        ["path"] = path,
                        ["cols"] = 4,
                        ["output_dir"] = TempRoot,
                        ["controller_path"] = $"{TempRoot}/S7", // no .controller suffix
                        ["add_to_scene"] = true,
                        ["scene_target"] = "SpriteTest_S7",
                    }
                );

                // Count the components rather than null-checking GetComponent: a missing one
                // compares equal to null without being a null reference.
                Assert.AreEqual(
                    1,
                    go.GetComponents<Animator>().Length,
                    "the object should have received an Animator; result was " + result.ToString(Newtonsoft.Json.Formatting.None)
                );
                Assert.IsTrue(
                    go.GetComponents<Animator>()[0].runtimeAnimatorController != null,
                    "the suffix the builder added must not lose the controller on the way to the scene"
                );
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void FullSetup_SceneTargetWithoutASpriteRenderer_GetsOneAndSaysSo()
        {
            string path = CreateSheet("s8", 4, 1);
            var go = new GameObject("SpriteTest_S8");
            try
            {
                var result = Run(
                    new JObject
                    {
                        ["action"] = "full_setup",
                        ["path"] = path,
                        ["cols"] = 4,
                        ["output_dir"] = TempRoot,
                        ["controller_path"] = $"{TempRoot}/S8.controller",
                        ["add_to_scene"] = true,
                        ["scene_target"] = "SpriteTest_S8",
                    }
                );

                Assert.IsTrue(result.Value<bool>("success"));
                Assert.AreEqual(1, go.GetComponents<SpriteRenderer>().Length, "the clips animate a SpriteRenderer, so the attachment has to leave one behind");
                Assert.That(
                    result["diagnostics"].ToString(),
                    Does.Contain("SCENE_SPRITE_RENDERER_ADDED"),
                    "a component added to the caller's object must be reported"
                );
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void FullSetup_SceneTargetThatAlreadyHasASpriteRenderer_KeepsTheOneItHas()
        {
            string path = CreateSheet("s9", 4, 1);
            var go = new GameObject("SpriteTest_S9");
            var existing = go.AddComponent<SpriteRenderer>();
            try
            {
                var result = Run(
                    new JObject
                    {
                        ["action"] = "full_setup",
                        ["path"] = path,
                        ["cols"] = 4,
                        ["output_dir"] = TempRoot,
                        ["controller_path"] = $"{TempRoot}/S9.controller",
                        ["add_to_scene"] = true,
                        ["scene_target"] = "SpriteTest_S9",
                    }
                );

                // The scene step has to have run for the renderer assertions to mean anything.
                Assert.IsTrue(result.Value<bool>("success"));
                Assert.AreEqual(1, go.GetComponents<Animator>().Length);
                Assert.IsTrue(go.GetComponent<Animator>().runtimeAnimatorController != null);
                Assert.AreEqual(1, go.GetComponents<SpriteRenderer>().Length);
                Assert.AreSame(existing, go.GetComponent<SpriteRenderer>());
                Assert.That(result["diagnostics"].ToString(), Does.Not.Contain("SCENE_SPRITE_RENDERER_ADDED"));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void FullSetup_InactiveSceneTarget_StillReceivesTheComponents()
        {
            string path = CreateSheet("s10", 4, 1);
            var go = new GameObject("SpriteTest_S10");
            go.SetActive(false);
            try
            {
                var result = Run(
                    new JObject
                    {
                        ["action"] = "full_setup",
                        ["path"] = path,
                        ["cols"] = 4,
                        ["output_dir"] = TempRoot,
                        ["controller_path"] = $"{TempRoot}/S10.controller",
                        ["add_to_scene"] = true,
                        ["scene_target"] = "SpriteTest_S10",
                    }
                );

                Assert.IsTrue(
                    result.Value<bool>("success"),
                    "an inactive object is still the object the caller named; result was " + result.ToString(Newtonsoft.Json.Formatting.None)
                );
                Assert.AreEqual(1, go.GetComponents<Animator>().Length);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void FullSetup_DuplicateSceneTargetNames_AreRefusedBeforeTouchingEither()
        {
            string path = CreateSheet("s11", 4, 1);
            var first = new GameObject("SpriteTest_S11");
            var second = new GameObject("SpriteTest_S11");
            try
            {
                var result = Run(
                    new JObject
                    {
                        ["action"] = "full_setup",
                        ["path"] = path,
                        ["cols"] = 4,
                        ["output_dir"] = TempRoot,
                        ["controller_path"] = $"{TempRoot}/S11.controller",
                        ["add_to_scene"] = true,
                        ["scene_target"] = "SpriteTest_S11",
                    }
                );

                Assert.IsFalse(result.Value<bool>("success"));
                Assert.That(result["diagnostics"].ToString(), Does.Contain("SCENE_TARGET_AMBIGUOUS"));
                Assert.AreEqual(
                    0,
                    first.GetComponents<Animator>().Length + second.GetComponents<Animator>().Length,
                    "with two candidates the tool must not guess which one the caller meant"
                );
            }
            finally
            {
                Object.DestroyImmediate(first);
                Object.DestroyImmediate(second);
            }
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, true, true)]
        public void FullSetup_AllClipsInvalid_PreservesExistingSlicesAndMeta(bool deriveCols, bool deriveRows, bool missingName)
        {
            int cols = deriveRows && !deriveCols ? 1 : 2;
            int rows = cols == 1 ? 2 : 1;
            string path = CreateSheet("range", cols, rows);
            Assert.IsTrue(Slice(path, 1, 1).Value<bool>("success"));
            var spritesBefore = SpritesOf(path);
            string meta = AssetPathUtility.GetFullAssetPath(path) + ".meta";
            byte[] metaBefore = File.ReadAllBytes(meta);
            string output = $"{TempRoot}/NewClips";

            var request = new JObject
            {
                ["action"] = "full_setup",
                ["path"] = path,
                ["output_dir"] = output,
                ["clips"] = new JArray(missingName ? new JObject() : new JObject { ["name"] = "walk", ["end_frame"] = 2 }),
            };
            request[deriveCols ? "frame_width" : "cols"] = deriveCols ? Cell : cols;
            request[deriveRows ? "frame_height" : "rows"] = deriveRows ? Cell : rows;
            var result = Run(request);

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.AreEqual("setup_clips", result.Value<string>("step"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain(missingName ? "CLIP_NO_NAME" : "CLIP_BAD_RANGE"));
            Assert.That(ErrorText(result), Does.Contain(missingName ? "name is missing" : "end_frame 2"));
            CollectionAssert.AreEqual(spritesBefore, SpritesOf(path));
            CollectionAssert.AreEqual(metaBefore, File.ReadAllBytes(meta));
            Assert.IsFalse(AssetDatabase.IsValidFolder(output));
        }

        [Test]
        public void FullSetup_RefusedClip_IsNotCountedAsCreated()
        {
            string path = CreateSheet("s4", 6, 1);
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 6,
                    ["output_dir"] = TempRoot,
                    ["controller_path"] = $"{TempRoot}/S4.controller",
                    ["clips"] = new JArray
                    {
                        new JObject
                        {
                            ["name"] = "idle",
                            ["start_frame"] = 0,
                            ["end_frame"] = 1,
                        },
                        new JObject
                        {
                            ["name"] = "attack",
                            ["start_frame"] = 2,
                            ["end_frame"] = 3,
                            ["fps"] = 0,
                        },
                        new JObject
                        {
                            ["name"] = "walk",
                            ["start_frame"] = 4,
                            ["end_frame"] = 5,
                        },
                    },
                }
            );

            int onDisk = AssetDatabase.FindAssets("t:AnimationClip", new[] { TempRoot }).Length;
            Assert.AreEqual(2, onDisk, "idle and walk are valid, attack is refused");
            Assert.AreEqual(onDisk, result.Value<int>("clip_count"), "clip_count must count the clips that exist, not the ones that were asked for");
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_FPS"));
        }

        // The controller re-derived looping from the clip name, so 'attack' with loop=true
        // still got a one-shot exit to idle while its .anim looped. A death got that exit too,
        // and returning to idle stood the dead character back up.
        [TestCase("attack", true, false)]
        [TestCase("attack", null, true)]
        [TestCase("die", null, false)]
        [TestCase("hero_death", null, false)]
        public void FullSetup_LoopAndName_DecideTheOneShotExit(string clipName, bool? loop, bool expectExit)
        {
            string path = CreateSheet("loopflag", 4, 1);
            var oneShotDef = new JObject
            {
                ["name"] = clipName,
                ["start_frame"] = 2,
                ["end_frame"] = 3,
            };
            if (loop.HasValue)
                oneShotDef["loop"] = loop.Value;
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["output_dir"] = TempRoot,
                    ["controller_path"] = $"{TempRoot}/Loop.controller",
                    ["clips"] = new JArray
                    {
                        new JObject
                        {
                            ["name"] = "idle",
                            ["start_frame"] = 0,
                            ["end_frame"] = 1,
                        },
                        oneShotDef,
                    },
                }
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());

            var sm = AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Loop.controller").layers[0].stateMachine;
            var oneShot = sm.states.Select(s => s.state).Single(s => s.name == clipName);
            bool exitsToIdle = oneShot.transitions.Any(t => t.destinationState != null && t.destinationState.name == "Idle");
            Assert.AreEqual(expectExit, exitsToIdle);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FullSetupRejectsOrphanControllerMetadataBeforeImporterChanges(bool overwrite)
        {
            string path = CreateSheet("orphanController", 4, 1);
            string controllerPath = $"{TempRoot}/Orphan.controller";
            string outputDir = $"{TempRoot}/OrphanClips";
            var importer = AssetImporter.GetAtPath(path);
            string importerBefore = EditorJsonUtility.ToJson(importer);
            bool importerDirty = EditorUtility.IsDirty(importer);
            string meta = AssetPathUtility.GetFullAssetPath(controllerPath) + ".meta";
            string contents = "fileFormatVersion: 2\nguid: " + System.Guid.NewGuid().ToString("N") + "\n";
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                File.WriteAllText(meta, contents);
                var result = Run(
                    new JObject
                    {
                        ["action"] = "full_setup",
                        ["path"] = path,
                        ["overwrite"] = overwrite,
                        ["cols"] = 4,
                        ["animation_name"] = "walk",
                        ["output_dir"] = outputDir,
                        ["controller_path"] = controllerPath,
                    }
                );

                Assert.IsFalse(result.Value<bool>("success"));
                Assert.AreEqual("setup_controller", result.Value<string>("step"));
                Assert.That(result["diagnostics"].ToString(), Does.Contain("CONTROLLER_EXISTS"));
                Assert.IsFalse(AssetDatabase.IsValidFolder(outputDir));
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{outputDir}/walk.anim"));
                Assert.AreEqual(importerBefore, EditorJsonUtility.ToJson(importer));
                Assert.AreEqual(importerDirty, EditorUtility.IsDirty(importer));

                Assert.AreEqual(contents, File.ReadAllText(meta));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public void FullSetup_ControllerRefusal_PreservesImporterAndDoesNotWriteClips()
        {
            string path = CreateSheet("controllerrefusal", 4, 1);
            string controllerPath = $"{TempRoot}/Existing.controller";
            var existing = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
            AssetDatabase.SaveAssets();
            string controllerGuid = AssetDatabase.AssetPathToGUID(controllerPath);
            string outputDir = $"{TempRoot}/CompletedClips/Nested";
            var importer = AssetImporter.GetAtPath(path);
            string importerBefore = EditorJsonUtility.ToJson(importer);
            bool importerDirty = EditorUtility.IsDirty(importer);
            byte[] controllerBefore = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(controllerPath));
            bool controllerDirty = EditorUtility.IsDirty(existing);

            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["animation_name"] = "walk",
                    ["output_dir"] = outputDir,
                    ["controller_path"] = controllerPath,
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.AreEqual("setup_controller", result.Value<string>("step"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CONTROLLER_EXISTS"));
            Assert.IsFalse(AssetDatabase.IsValidFolder(outputDir));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{outputDir}/walk.anim"));
            Assert.AreEqual(importerBefore, EditorJsonUtility.ToJson(importer));
            Assert.AreEqual(importerDirty, EditorUtility.IsDirty(importer));
            CollectionAssert.AreEqual(controllerBefore, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(controllerPath)));
            Assert.AreEqual(controllerDirty, EditorUtility.IsDirty(existing));
            Assert.AreEqual(controllerGuid, AssetDatabase.AssetPathToGUID(controllerPath));
            Assert.AreEqual(existing, AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FullSetup_MixedSkippedAndNewClips_StillBuildsFreshController(bool folderCollision)
        {
            string path = CreateSheet("mixedcollision", 4, 1);
            string skippedPath = $"{TempRoot}/walk.anim";
            if (folderCollision)
                EnsureFolder(skippedPath);
            else
                AssetDatabase.CreateAsset(new AnimationClip { frameRate = 37 }, skippedPath);
            AssetDatabase.SaveAssets();
            string skippedGuid = AssetDatabase.AssetPathToGUID(skippedPath);
            byte[] skippedBytes = folderCollision ? null : File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(skippedPath));
            var skippedClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(skippedPath);
            bool skippedDirty = skippedClip != null && EditorUtility.IsDirty(skippedClip);
            string controllerPath = $"{TempRoot}/Mixed.controller";

            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["output_dir"] = TempRoot,
                    ["controller_path"] = controllerPath,
                    ["clips"] = new JArray
                    {
                        new JObject { ["name"] = "walk" },
                        new JObject { ["name"] = "idle" },
                    },
                }
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(1, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain(folderCollision ? "CLIP_BAD_PATH" : "CLIP_EXISTS"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/idle.anim"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath));
            Assert.AreEqual(skippedGuid, AssetDatabase.AssetPathToGUID(skippedPath));
            if (folderCollision)
                Assert.IsTrue(AssetDatabase.IsValidFolder(skippedPath));
            else
            {
                CollectionAssert.AreEqual(skippedBytes, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(skippedPath)));
                Assert.AreEqual(skippedClip, AssetDatabase.LoadAssetAtPath<AnimationClip>(skippedPath));
                Assert.AreEqual(skippedDirty, EditorUtility.IsDirty(skippedClip));
            }
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase("fps", 0, "CLIP_BAD_FPS")]
        [TestCase("fps", -1, "CLIP_BAD_FPS")]
        [TestCase("fps", "bad", "CLIP_BAD_FPS")]
        [TestCase("fps", double.NaN, "CLIP_BAD_FPS")]
        [TestCase("fps", 1e-40, "CLIP_BAD_FPS")]
        [TestCase("start_frame", -1, "CLIP_BAD_RANGE")]
        [TestCase("start_frame", 4, "CLIP_BAD_RANGE")]
        [TestCase("start_frame", 0.5, "CLIP_BAD_RANGE")]
        [TestCase("end_frame", 4, "CLIP_BAD_RANGE")]
        [TestCase("end_frame", -1, "CLIP_BAD_RANGE")]
        [TestCase("loop", "bad", "CLIP_BAD_LOOP")]
        [TestCase("loop", 1, "CLIP_BAD_LOOP")]
        public void FullSetup_SkippedInvalidClip_DoesNotConflictWithControllerFolder(string key, object invalidValue, string code) =>
            AssertSkippedClipAllowsControllerFolder(key, invalidValue, code, derivedGrid: false);

        [TestCase("fps", 0, "CLIP_BAD_FPS")]
        [TestCase("fps", 1e-40, "CLIP_BAD_FPS")]
        [TestCase("end_frame", 4, "CLIP_BAD_RANGE")]
        [TestCase("loop", "bad", "CLIP_BAD_LOOP")]
        public void FullSetup_DerivedGridSkippedClip_DoesNotConflictWithControllerFolder(string key, object invalidValue, string code) =>
            AssertSkippedClipAllowsControllerFolder(key, invalidValue, code, derivedGrid: true);

        private static void AssertSkippedClipAllowsControllerFolder(string key, object invalidValue, string code, bool derivedGrid)
        {
            string path = CreateSheet("invalidclipancestor", 4, 1);
            string outputDir = $"{TempRoot}/Clips";
            string controllerPath = $"{outputDir}/walk.anim/Hero.controller";
            var parameters = new JObject
            {
                ["action"] = "full_setup",
                ["path"] = path,
                ["cols"] = 4,
                ["output_dir"] = outputDir,
                ["controller_path"] = controllerPath,
                ["clips"] = new JArray
                {
                    new JObject { ["name"] = "walk", [key] = JToken.FromObject(invalidValue) },
                    new JObject { ["name"] = "idle" },
                },
            };
            if (derivedGrid)
            {
                parameters.Remove("cols");
                parameters["frame_width"] = Cell;
                parameters["frame_height"] = Cell;
            }
            var result = Run(parameters);

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(1, result.Value<int>("clip_count"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain(code));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{outputDir}/idle.anim"));
            Assert.IsTrue(AssetDatabase.IsValidFolder($"{outputDir}/walk.anim"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [TestCase("output_dir")]
        [TestCase("controller_path")]
        [TestCase("clip_path")]
        [TestCase("planned_ancestor")]
        public void FullSetup_DestinationConflict_PreservesImporterAndExistingAssets(string conflict)
        {
            string path = CreateSheet("destinationpreflight", 4, 1);
            var importer = AssetImporter.GetAtPath(path);
            string before = EditorJsonUtility.ToJson(importer);
            bool dirty = EditorUtility.IsDirty(importer);
            string blocker = $"{TempRoot}/Blocker.txt";
            File.WriteAllText(AssetPathUtility.GetFullAssetPath(blocker), "preserve");
            AssetDatabase.ImportAsset(blocker, ImportAssetOptions.ForceSynchronousImport);
            string output = $"{TempRoot}/NewClips";
            string controller = $"{TempRoot}/NewController.controller";
            if (conflict == "output_dir")
                output = blocker + "/Nested";
            else if (conflict == "controller_path")
                controller = blocker + "/Nested.controller";
            else if (conflict == "clip_path")
            {
                output = TempRoot;
                EnsureFolder($"{TempRoot}/walk.anim");
            }
            else
                controller = output + "/walk.anim/Nested.controller";

            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["animation_name"] = "walk",
                    ["output_dir"] = output,
                    ["controller_path"] = controller,
                    ["overwrite"] = true,
                }
            );

            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(before, EditorJsonUtility.ToJson(importer));
            Assert.AreEqual(dirty, EditorUtility.IsDirty(importer));
            Assert.AreEqual("preserve", File.ReadAllText(AssetPathUtility.GetFullAssetPath(blocker)));
            Assert.IsEmpty(AssetDatabase.FindAssets("t:AnimationClip", new[] { TempRoot }));
            Assert.IsEmpty(AssetDatabase.FindAssets("t:AnimatorController", new[] { TempRoot }));
            Assert.IsFalse(AssetDatabase.IsValidFolder($"{TempRoot}/NewClips"));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void FullSetup_SlicesBuildsClipsAndWritesAController()
        {
            string path = CreateSheet("full", 4, 1);
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["animation_name"] = "walk",
                    ["output_dir"] = TempRoot,
                    ["controller_path"] = $"{TempRoot}/Full.controller",
                }
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(4, SpritesOf(path).Length, "the sheet should end up sliced");
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/walk.anim"), "the clip should end up on disk");
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimatorController>($"{TempRoot}/Full.controller"), "the controller should end up on disk");
        }

        [Test]
        public void FullSetup_DefaultsTheClipNameToTheFileName()
        {
            string path = CreateSheet("hero_idle", 4, 1);
            var result = Run(
                new JObject
                {
                    ["action"] = "full_setup",
                    ["path"] = path,
                    ["cols"] = 4,
                    ["output_dir"] = TempRoot,
                    ["controller_path"] = $"{TempRoot}/Named.controller",
                }
            );

            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<AnimationClip>($"{TempRoot}/hero_idle.anim"));
        }

        // =====================================================================
        // Refused paths
        //
        // The fork sanitizer throws for unsafe paths. The sprite adapter must translate
        // those refusals into BAD_PARAM rather than an internal-error log.
        // =====================================================================

        [TestCase("get_info")]
        [TestCase("slice_sheet")]
        [TestCase("setup_clips")]
        [TestCase("full_setup")]
        public void PathEscapingAssets_IsRefusedInsteadOfLookedUp(string action)
        {
            var result = Run(
                new JObject
                {
                    ["action"] = action,
                    ["path"] = $"{TempRoot}/../../../outside.png",
                    ["cols"] = 4,
                    ["clips"] = OneClip("walk", 0, 3),
                    ["output_dir"] = TempRoot,
                }
            );

            Assert.IsFalse(result.Value<bool>("success"));
            Assert.That(ErrorText(result), Does.Contain(".."));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("BAD_PARAM"));
            UnityEngine.TestTools.LogAssert.NoUnexpectedReceived();
        }

        [Test]
        public void SetupController_ClipPathEscapingAssets_SkipsThatClipAndSaysWhy()
        {
            var clips = BuildClips("badclippath", "idle", "walk");
            clips.Add(new JObject { ["name"] = "attack", ["path"] = $"{TempRoot}/../../../outside.anim" });

            var result = SetupController(clips);

            // The refused entry must be reported as refused, not as merely missing.
            Assert.IsTrue(result.Value<bool>("success"));
            Assert.That(result["diagnostics"].ToString(), Does.Contain("CLIP_BAD_PATH"));
        }

        // =====================================================================
        // Inline image bound
        // =====================================================================

        [Test]
        public void GetInfo_SmallSheet_CarriesTheImageInline()
        {
            string path = CreateSheet("inline", 4, 2);
            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            Assert.That(result.Value<string>("image_base64"), Does.StartWith("data:image/png;base64,"));
            Assert.IsNull(result.Value<string>("image_omitted_reason"));
        }

        [Test]
        public void GetInfo_OversizeSheet_DropsTheImageAndSaysWhy()
        {
            // Noise, not a flat colour, which would compress below the ceiling; and a
            // power-of-two side, since a Default-type import rescales anything else
            // (measured: a 1200px sheet read back as 1024).
            string path = CreateNoiseSheet("oversize", 2048);
            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            Assert.IsTrue(result.Value<bool>("success"), "the call still answers");
            Assert.IsNull(result.Value<string>("image_base64"));
            Assert.That(result.Value<string>("image_omitted_reason"), Does.Contain("limit"));
            // Everything a caller needs to work out a grid is still here.
            Assert.AreEqual(2048, result.Value<int>("width"));
            Assert.AreEqual(2048, result.Value<int>("height"));
        }

        [Test]
        public void GetInfo_ImageJustUnderTheSourceLimit_StillDoesNotBlowThePayloadLimit()
        {
            // The ceiling is checked against the file, but base64 emits 4 bytes for every 3,
            // so a source under the limit still produces a payload above it.
            string path = CreateNoiseSheet("midsize", 1024, assertOverCeiling: false);
            long sourceBytes = new FileInfo(Path.Combine(Directory.GetParent(Application.dataPath).FullName, path)).Length;
            Assert.Less(sourceBytes, 4 * 1024 * 1024, "fixture: this sheet must pass the source-size check to test what happens after it");

            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            string b64 = result.Value<string>("image_base64");
            if (b64 != null)
                Assert.LessOrEqual(
                    System.Text.Encoding.UTF8.GetByteCount(b64),
                    4 * 1024 * 1024,
                    $"inline payload is {System.Text.Encoding.UTF8.GetByteCount(b64)} bytes "
                        + $"from a {sourceBytes}-byte source; the bound must cover what is sent, not what was read"
                );
            else
                Assert.IsNotEmpty(result.Value<string>("image_omitted_reason") ?? "", "an omitted image must say why");
        }

        [Test]
        public void GetInfo_SourceThatIsNotPngOrJpeg_IsNotSentAsAnImage()
        {
            // The inline image is the source file's bytes. A TGA used to go out labelled
            // image/png, which a client that checks the image refuses.
            var tex = new Texture2D(4 * Cell, 2 * Cell, TextureFormat.RGBA32, false);
            string path = $"{TempRoot}/targa.tga";
            File.WriteAllBytes(Path.Combine(Directory.GetParent(Application.dataPath).FullName, path), tex.EncodeToTGA());
            Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);

            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            Assert.IsTrue(result.Value<bool>("success"), "the call still answers");
            Assert.IsNull(result.Value<string>("image_base64"));
            Assert.That(result.Value<string>("image_omitted_reason"), Does.Contain(".tga"));
        }

        [Test]
        public void GetInfo_SourceOver8000PixelsOnASide_IsNotSentAsAnImage()
        {
            // Small on disk, so the byte limit lets it through; image inputs commonly refuse
            // anything over 8000 px on a side, and that refusal fails the whole request.
            string path = CreateSheetOfSize("wide", 8192, Cell);

            var result = Run(new JObject { ["action"] = "get_info", ["path"] = path });

            Assert.IsTrue(result.Value<bool>("success"), "the call still answers");
            Assert.IsNull(result.Value<string>("image_base64"));
            Assert.That(result.Value<string>("image_omitted_reason"), Does.Contain("8000"));
            Assert.AreEqual(8192, result.Value<int>("width"), "the source width, not the import");
        }
    }
}
