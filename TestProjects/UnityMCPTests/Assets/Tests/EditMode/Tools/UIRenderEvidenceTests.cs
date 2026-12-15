using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace MCPForUnityTests.EditMode.Tools
{
    // These tests require a real graphics-enabled Editor. No texture/capture completion
    // injection: assertions compare the saved native capture with independently decoded PNGs.
    public class UIRenderEvidenceTests
    {
        private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;
        private Fixture fixture;
        private bool ownsSlot;

        [TestCase(true)]
        [TestCase(false)]
        public void SetupCallbackCannotAcquireAnUnpublishedSlot(bool samePanel)
        {
            fixture = new Fixture(Color.clear);
            using var other = new Fixture(Color.blue);
            JObject nested = null;
            void Hook()
            {
                Canvas.willRenderCanvases -= Hook;
                nested = Send((samePanel ? fixture : other).Request("other.png", 2));
            }
            Canvas.willRenderCanvases += Hook;
            JObject first;
            try
            {
                first = Send(fixture.Request("primary.png", 2));
            }
            finally
            {
                Canvas.willRenderCanvases -= Hook;
            }
            Assert.IsTrue(first.Value<bool>("success"), first.ToString());
            Assert.IsNotNull(nested);
            Assert.IsFalse(nested.Value<bool>("success"), nested.ToString());
            var cancel = Poll(first);
            cancel["cancel_capture"] = true;
            Assert.IsTrue(Send(cancel).Value<bool>("success"));
            Assert.IsTrue(Send(fixture.Request("again.png", 2)).Value<bool>("success"));
        }

        private sealed class Fixture : IDisposable
        {
            internal readonly GameObject Object;
            internal readonly UIDocument Document;
            internal readonly PanelSettings Panel;
            internal readonly string Folder = "Temp/UIRenderEvidence-" + Guid.NewGuid().ToString("N");
            internal string FullFolder => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Application.dataPath), Folder));

            internal Fixture(Color clear)
            {
                Panel = ScriptableObject.CreateInstance<PanelSettings>();
                Panel.name = "UI12EvidencePanel-" + Guid.NewGuid().ToString("N");
                Panel.scaleMode = PanelScaleMode.ConstantPixelSize;
                Panel.scale = 1;
                Panel.clearColor = true;
                Panel.colorClearValue = clear;
                Object = new GameObject("UI12Evidence-" + Guid.NewGuid().ToString("N"));
                Document = Object.AddComponent<UIDocument>();
                Document.panelSettings = Panel;
                var root = Document.rootVisualElement;
                Assert.IsNotNull(root);
                root.style.width = 64;
                root.style.height = 64;
                root.style.backgroundColor = Color.clear;
            }

            internal JObject Request(string name, int warmup = 4) =>
                new JObject
                {
                    ["action"] = "render_ui",
                    ["target"] = Object.GetInstanceIDCompat().ToString(),
                    ["component_type"] = "ui_document",
                    ["width"] = 64,
                    ["height"] = 64,
                    ["warmup_updates"] = warmup,
                    ["file_name"] = name,
                    ["output_folder"] = Folder,
                };

            public void Dispose()
            {
                // Release only this fixture's cached target, preserving all other panel caches.
                var cache = (Dictionary<int, RenderTexture>)typeof(ManageUI).GetField("s_panelRTs", StaticPrivate).GetValue(null);
                int id = Panel.GetInstanceIDCompat();
                if (cache.TryGetValue(id, out var target))
                    typeof(ManageUI).GetMethod("FinishPanelRender", StaticPrivate | BindingFlags.Public).Invoke(null, new object[] { id, Panel, target });
                UnityEngine.Object.DestroyImmediate(Object);
                UnityEngine.Object.DestroyImmediate(Panel);
                // PNGs and JSON receipts intentionally remain in this unique Temp folder for
                // the isolated native runner to collect. No project asset or existing output is removed.
            }
        }

        [SetUp]
        public void SetUp()
        {
            if (Read<bool>("s_pendingCaptureStarted") || Read<bool>("s_pendingCaptureDone") || Read<Texture2D>("s_pendingCaptureTex") != null)
                Assert.Ignore("An unrelated capture owns the slot.");
            ownsSlot = true;
        }

        [TearDown]
        public void TearDown() => CleanupOwnedState();

        private void CleanupOwnedState()
        {
            if (ownsSlot)
                Invoke("CleanupPendingCapture");
            fixture?.Dispose();
            fixture = null;
            ownsSlot = false;
        }

        [UnityTearDown]
        public IEnumerator ExitPlay()
        {
            CleanupOwnedState();
            if (EditorApplication.isPlaying)
                yield return new ExitPlayMode();
        }

        [Test]
        public void RenderTargetCollisionPreservesSentinelAcrossAllCleanupPaths()
        {
            fixture = new Fixture(Color.clear);
            int panelId = fixture.Panel.GetInstanceIDCompat();
            string sentinelPath = $"Assets/UI/RT_MCP_UI_Render_{panelId}.renderTexture";
            bool createdFolder = !AssetDatabase.IsValidFolder("Assets/UI");
            if (createdFolder)
                Assert.IsNotEmpty(AssetDatabase.CreateFolder("Assets", "UI"));
            Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(sentinelPath), "The fixture must never replace a pre-existing asset.");
            var sentinel = new RenderTexture(7, 9, 0) { name = "UserRenderTargetSentinel" };
            AssetDatabase.CreateAsset(sentinel, sentinelPath);
            AssetDatabase.SaveAssetIfDirty(sentinel);
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sentinel, out string guid, out long localId));
            byte[] originalBytes = File.ReadAllBytes(sentinelPath);
            var cache = (Dictionary<int, RenderTexture>)typeof(ManageUI).GetField("s_panelRTs", StaticPrivate).GetValue(null);
            try
            {
                var cold = Send(fixture.Request("collision-cold.png", 0));
                Assert.IsTrue(cold.Value<bool>("success"), cold.ToString());
                Assert.IsFalse(cache.ContainsKey(panelId), "An immediate render releases its target before it returns.");
                AssertSentinel();

                var resize = fixture.Request("collision-resize.png", 0);
                resize["width"] = 32;
                var resized = Send(resize);
                Assert.IsTrue(resized.Value<bool>("success"), resized.ToString());
                Assert.IsFalse(cache.ContainsKey(panelId));
                AssertSentinel();

                var warmup = fixture.Request("collision-cancel.png");
                warmup["width"] = 32;
                var started = Send(warmup);
                Assert.IsTrue(started.Value<bool>("success"), started.ToString());
                var pendingTarget = cache[panelId];
                string pendingPath = AssetDatabase.GetAssetPath(pendingTarget);
                Assert.IsEmpty(pendingPath);
                Assert.AreNotEqual(sentinelPath, pendingPath);
                warmup["capture_id"] = started["data"]["capture_id"];
                warmup["cancel_capture"] = true;
                Assert.IsTrue(Send(warmup).Value<bool>("success"));
                Assert.IsFalse(cache.ContainsKey(panelId));
                Assert.IsTrue(pendingTarget == null);
                Assert.IsEmpty(pendingPath);
                AssertSentinel();

                Assert.IsTrue(Send(fixture.Request("collision-global.png")).Value<bool>("success"));
                var globalTarget = cache[panelId];
                string globalPath = AssetDatabase.GetAssetPath(globalTarget);
                Invoke("CleanupRenderTextures");
                Assert.IsTrue(globalTarget == null);
                Assert.IsFalse(cache.ContainsKey(panelId));
                Assert.IsEmpty(globalPath);
                AssertSentinel();
            }
            finally
            {
                CleanupOwnedState();
                AssetDatabase.DeleteAsset(sentinelPath);
                if (createdFolder && Directory.GetFileSystemEntries("Assets/UI").Length == 0)
                    AssetDatabase.DeleteAsset("Assets/UI");
            }

            void AssertSentinel()
            {
                var current = AssetDatabase.LoadAssetAtPath<RenderTexture>(sentinelPath);
                Assert.IsTrue(current == sentinel, "An existing asset must retain its object identity.");
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(current, out string actualGuid, out long actualId));
                Assert.AreEqual(guid, actualGuid);
                Assert.AreEqual(localId, actualId);
                CollectionAssert.AreEqual(originalBytes, File.ReadAllBytes(sentinelPath));
                Assert.AreEqual(7, current.width);
                Assert.AreEqual(9, current.height);
            }
        }

        [Test]
        public void RenderReleasesATargetThatAnInterruptedCleanupLeftBehind()
        {
            fixture = new Fixture(Color.clear);
            int panelId = fixture.Panel.GetInstanceIDCompat();
            var cache = (Dictionary<int, RenderTexture>)typeof(ManageUI).GetField("s_panelRTs", StaticPrivate).GetValue(null);
            var bindings =
                (Dictionary<int, (PanelSettings panel, RenderTexture previousTarget)>)
                    typeof(ManageUI).GetField("s_panelBindings", StaticPrivate).GetValue(null);
            var stale = new RenderTexture(64, 64, 0) { hideFlags = HideFlags.HideAndDontSave };
            cache[panelId] = stale;
            bindings[panelId] = (fixture.Panel, null);
            fixture.Panel.targetTexture = stale;

            var response = Send(fixture.Request("stale.png", 0));

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("target_just_assigned", response["data"].Value<string>("readiness"));
            Assert.IsTrue(stale == null, "The leftover target is released, never read.");
            Assert.IsFalse(cache.ContainsKey(panelId));
            Assert.IsNull(fixture.Panel.targetTexture);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReplacingOwnedRenderAssetPreservesReplacementDuringCleanup(bool cancel)
        {
            fixture = new Fixture(Color.clear);
            string path = null;
            try
            {
                var request = fixture.Request("replace-owned.png");
                var started = Send(request);
                Assert.IsTrue(started.Value<bool>("success"), started.ToString());
                int panelId = fixture.Panel.GetInstanceIDCompat();
                var cache = (Dictionary<int, RenderTexture>)typeof(ManageUI).GetField("s_panelRTs", StaticPrivate).GetValue(null);
                var previous = cache[panelId];
                previous.hideFlags = HideFlags.None;
                path = "Assets/OwnedRenderReplacement_" + Guid.NewGuid().ToString("N") + ".renderTexture";
                AssetDatabase.CreateAsset(previous, path);
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(previous, out string ownedGuid, out long ownedId));
                Read<Dictionary<int, (RenderTexture, string, string, long)>>("s_panelRTAssets")[panelId] = (previous, path, ownedGuid, ownedId);
                var replacement = new RenderTexture(7, 9, 0) { name = "ExternalReplacement" };
                AssetDatabase.CreateAsset(replacement, path);
                AssetDatabase.SaveAssetIfDirty(replacement);
                byte[] bytes = File.ReadAllBytes(path);
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(replacement, out string guid, out long localId));
                Assert.IsTrue(previous == null, "The previous cached native object is destroyed by replacement.");
                if (cancel)
                {
                    request["capture_id"] = started["data"]["capture_id"];
                    request["cancel_capture"] = true;
                    Assert.IsTrue(Send(request).Value<bool>("success"));
                }
                else
                    Invoke("CleanupRenderTextures");
                Assert.IsFalse(cache.ContainsKey(panelId));
                Assert.IsTrue(AssetDatabase.LoadAssetAtPath<RenderTexture>(path) == replacement);
                Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(replacement, out string actualGuid, out long actualId));
                Assert.AreEqual(guid, actualGuid);
                Assert.AreEqual(localId, actualId);
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
            }
            finally
            {
                CleanupOwnedState();
                if (path != null)
                    AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnidentifiedRenderTargetRollbackReleasesOnlyExactOwnedAsset(bool replaced)
        {
            fixture = new Fixture(Color.clear);
            int panelId = fixture.Panel.GetInstanceIDCompat();
            string path = $"Assets/UI/RT_Rollback_{Guid.NewGuid():N}.renderTexture";
            bool createdFolder = !AssetDatabase.IsValidFolder("Assets/UI");
            if (createdFolder)
                Assert.IsNotEmpty(AssetDatabase.CreateFolder("Assets", "UI"));
            var pendingAssets =
                (Dictionary<int, (RenderTexture target, string path, string guid, long localId)>)
                    typeof(ManageUI).GetField("s_panelRTAssets", StaticPrivate).GetValue(null);
            try
            {
                var target = new RenderTexture(16, 16, 0);
                target.Create();
                AssetDatabase.CreateAsset(target, path);
                pendingAssets[panelId] = (target, path, null, 0);
                RenderTexture replacement = null;
                byte[] bytes = null;
                if (replaced)
                {
                    replacement = new RenderTexture(7, 9, 0) { name = "ReplacementDuringCreation" };
                    AssetDatabase.CreateAsset(replacement, path);
                    AssetDatabase.SaveAssetIfDirty(replacement);
                    bytes = File.ReadAllBytes(path);
                }
                Invoke("ReleasePanelTarget", panelId, target);
                Assert.IsFalse(pendingAssets.ContainsKey(panelId));
                if (replaced)
                {
                    Assert.IsTrue(AssetDatabase.LoadAssetAtPath<RenderTexture>(path) == replacement);
                    CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                }
                else
                {
                    Assert.IsTrue(target == null, "A failed creation must release its native target even before GUID identification completes.");
                    Assert.IsNull(AssetDatabase.LoadMainAssetAtPath(path));
                }
            }
            finally
            {
                pendingAssets.Remove(panelId);
                CleanupOwnedState();
                AssetDatabase.DeleteAsset(path);
                if (createdFolder && Directory.GetFileSystemEntries("Assets/UI").Length == 0)
                    AssetDatabase.DeleteAsset("Assets/UI");
            }
        }

        [UnityTest]
        public IEnumerator Transparent64CaptureIsSuccessfulAndMatchesEveryDecodedPixel()
        {
            fixture = new Fixture(Color.clear);
            JObject result = null;
            yield return Capture(fixture.Request("transparent.png"), value => result = value);
            AssertEvidence(result, false, 64, 64, 0);
            Assert.AreEqual("bounded_editor_updates_elapsed", result["data"].Value<string>("readiness"));
            Assert.AreEqual(4, result["data"].Value<int>("warmup_updates_observed"));
            Assert.IsNull(fixture.Panel.targetTexture, "Deferred readback restores the previous panel target.");
            Assert.AreEqual(1, Directory.GetFiles(fixture.FullFolder, "*.png").Length);
        }

        [UnityTest]
        public IEnumerator TinyOpaqueElementBetweenOldSamplePositionsIsDetected()
        {
            fixture = new Fixture(Color.clear);
            var tiny = new VisualElement { name = "off-sample-one-pixel" };
            tiny.style.position = Position.Absolute;
            tiny.style.left = 2;
            tiny.style.top = 2;
            tiny.style.width = 1;
            tiny.style.height = 1;
            tiny.style.backgroundColor = Color.red;
            fixture.Document.rootVisualElement.Add(tiny);
            JObject result = null;
            yield return Capture(fixture.Request("tiny.png"), value => result = value);
            var pixels = AssertEvidence(result, false, 64, 64, 1);
            int oldStep = pixels.Length / 100;
            for (int i = 0; i < pixels.Length; i += oldStep)
                Assert.AreEqual(0, pixels[i].a, "The fixture must demonstrate a pixel missed by the previous sparse sampler.");
            Assert.AreEqual(1, Directory.GetFiles(fixture.FullFolder, "*.png").Length);
        }

        [Test]
        public void DeferredWorldSpacePanelRefusesBeforeWritingAnEmptyImage()
        {
            var mode = typeof(PanelSettings).GetProperty("renderMode");
            if (mode == null)
                Assert.Ignore("This Unity version does not have world-space panels.");
            fixture = new Fixture(Color.clear);
            mode.SetValue(fixture.Panel, Enum.Parse(mode.PropertyType, "WorldSpace"));
            var result = Send(fixture.Request("world-space.png"));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsFalse(File.Exists(Path.Combine(fixture.FullFolder, "world-space.png")));
            Assert.IsNull(fixture.Panel.targetTexture);
        }

        [UnityTest]
        public IEnumerator SmallerCaptureReflowsRelativeElementAgainstRequestedSize()
        {
            fixture = new Fixture(Color.clear);
            var original = new RenderTexture(128, 128, 24);
            original.Create();
            fixture.Panel.targetTexture = original;
            try
            {
                var root = fixture.Document.rootVisualElement;
                root.style.width = Length.Percent(100);
                root.style.height = Length.Percent(100);
                var mark = new VisualElement();
                mark.style.position = Position.Absolute;
                mark.style.right = 0;
                mark.style.top = 0;
                mark.style.width = mark.style.height = 8;
                mark.style.backgroundColor = Color.red;
                root.Add(mark);
                JObject result = null;
                yield return Capture(fixture.Request("scaled.png"), value => result = value);
                AssertEvidence(result, false, 64, 64, 64);
                Assert.AreSame(original, fixture.Panel.targetTexture);
            }
            finally
            {
                fixture.Panel.targetTexture = null;
                original.Release();
                UnityEngine.Object.DestroyImmediate(original);
            }
        }

        [UnityTest]
        public IEnumerator OpaquePanelBackgroundDoesNotClaimUIPresence()
        {
            fixture = new Fixture(Color.black);
            Assert.AreEqual(0, fixture.Document.rootVisualElement.childCount);
            JObject result = null;
            yield return Capture(fixture.Request("opaque-background.png"), value => result = value);
            AssertEvidence(result, false, 64, 64, 4096);
            Assert.AreEqual("not_determined", result["data"]["content_check"].Value<string>("ui_presence"));
        }

        [UnityTest]
        public IEnumerator ColdDefaultAndSingleBoundedWarmupReportDifferentReadiness()
        {
            fixture = new Fixture(Color.clear);
            fixture.Document.rootVisualElement.style.backgroundColor = Color.green;
            var cold = Send(fixture.Request("cold.png", 0));
            AssertEvidence(cold, false, 64, 64, null);
            Assert.AreEqual("target_just_assigned", cold["data"].Value<string>("readiness"));
            Assert.AreEqual(0, cold["data"].Value<int>("warmup_updates_observed"));
            JObject warm = null;
            yield return Capture(fixture.Request("warm.png"), value => warm = value);
            AssertEvidence(warm, false, 64, 64, 4096);
            Assert.AreEqual("bounded_editor_updates_elapsed", warm["data"].Value<string>("readiness"));
            Assert.AreEqual(4, warm["data"].Value<int>("warmup_updates_observed"));
            var after = Send(fixture.Request("after.png", 0));
            Assert.AreEqual("target_just_assigned", after["data"].Value<string>("readiness"), "An immediate render never reads the warmed target again.");
            Assert.AreEqual(3, Directory.GetFiles(fixture.FullFolder, "*.png").Length, "One PNG per requested capture, no hidden retry outputs.");
        }

        [Test]
        public void WarmupRejectsForeignOwnersAndChangedSettingsBeforeCancellation()
        {
            fixture = new Fixture(Color.clear);
            var start = Send(fixture.Request("cancelled.png"));
            Assert.IsTrue(start.Value<bool>("success"), start.ToString());
            Assert.IsNull(fixture.Panel.targetTexture, "Warmup keeps the persisted panel target unchanged.");
            var target = Read<Dictionary<int, RenderTexture>>("s_panelRTs")[fixture.Panel.GetInstanceIDCompat()];
            Assert.IsNotNull(target);
            Assert.IsFalse(Send(fixture.Request("foreign.png")).Value<bool>("success"));
            var foreign = Poll(start);
            foreign["capture_id"] = "foreign";
            foreign["cancel_capture"] = true;
            Assert.IsFalse(Send(foreign).Value<bool>("success"));
            var changed = Poll(start);
            changed["warmup_updates"] = 1;
            Assert.IsFalse(Send(changed).Value<bool>("success"));
            Assert.IsNull(fixture.Panel.targetTexture);
            var cancel = Poll(start);
            cancel["cancel_capture"] = true;
            Assert.IsTrue(Send(cancel).Value<bool>("success"));
            Assert.IsNull(fixture.Panel.targetTexture);
            Assert.IsNull(Read<object>("s_pendingPanelCapture"));
            Assert.IsFalse(Directory.Exists(fixture.FullFolder));
        }

        [Test]
        public void ExpiryRestoresPanelWithoutWritingAndModeCleanupInvalidatesOwner()
        {
            fixture = new Fixture(Color.clear);
            var expired = Send(fixture.Request("expired.png"));
            typeof(ManageUI).GetField("s_pendingCaptureExpiresAt", StaticPrivate).SetValue(null, EditorApplication.timeSinceStartup - 1);
            Invoke("ExpirePendingCapture");
            Assert.IsNull(fixture.Panel.targetTexture);
            Assert.IsFalse(Send(Poll(expired)).Value<bool>("success"));
            var cancelled = Send(fixture.Request("transition.png"));
            Invoke("OnPlayModeStateChanged", PlayModeStateChange.ExitingEditMode);
            Assert.IsNull(fixture.Panel.targetTexture);
            Assert.IsFalse(Send(Poll(cancelled)).Value<bool>("success"));
            Assert.IsNull(Read<object>("s_pendingPanelCapture"));
            Assert.IsFalse(Directory.Exists(fixture.FullFolder));
        }

        [UnityTest]
        public IEnumerator ExternalTargetReplacementFailsOwnedWarmupWithoutOverwritingReplacement()
        {
            fixture = new Fixture(Color.clear);
            var started = Send(fixture.Request("replaced.png"));
            var replacement = new RenderTexture(8, 8, 0);
            try
            {
                fixture.Panel.targetTexture = replacement;
                JObject result = null;
                yield return PollUntilComplete(started, value => result = value);
                Assert.IsFalse(result.Value<bool>("success"));
                StringAssert.Contains("binding changed", result.Value<string>("error"));
                Assert.AreSame(replacement, fixture.Panel.targetTexture);
                Assert.IsFalse(Directory.Exists(fixture.FullFolder));
            }
            finally
            {
                fixture.Panel.targetTexture = null;
                UnityEngine.Object.DestroyImmediate(replacement);
            }
        }

        [UnityTest]
        public IEnumerator ResizedOwnedTargetCannotBypassTheRequestedPixelBudget()
        {
            fixture = new Fixture(Color.clear);
            var started = Send(fixture.Request("resized.png"));
            Assert.IsNull(fixture.Panel.targetTexture, "Warmup keeps the persisted panel target unchanged.");
            var target = Read<Dictionary<int, RenderTexture>>("s_panelRTs")[fixture.Panel.GetInstanceIDCompat()];
            Assert.IsNotNull(target);
            target.Release();
            target.width = 65;
            target.Create();
            JObject result = null;
            yield return PollUntilComplete(started, value => result = value);
            Assert.IsFalse(result.Value<bool>("success"));
            StringAssert.Contains("binding changed", result.Value<string>("error"));
            Assert.IsNull(fixture.Panel.targetTexture);
            Assert.IsFalse(Directory.Exists(fixture.FullFolder));
        }

        [UnityTest]
        public IEnumerator PlayCaptureCountsOneRealFullGameViewPngWithoutInferringUI()
        {
            yield return new EnterPlayMode();
            fixture = new Fixture(Color.clear);
            fixture.Panel.clearColor = false;
            var cameraObject = new GameObject("UI12OwnedBackgroundCamera");
            try
            {
                var camera = cameraObject.AddComponent<Camera>();
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.blue;
                camera.cullingMask = 0;
                camera.depth = 1000;
                yield return null;
                var rejected = Send(fixture.Request("must-not-start.png", 1));
                Assert.IsFalse(rejected.Value<bool>("success"));
                Assert.IsNull(Read<object>("s_pendingCaptureRequest"));
                JObject result = null;
                yield return Capture(fixture.Request("full-game-view.png", 0), value => result = value);
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                int width = result["data"].Value<int>("width");
                int height = result["data"].Value<int>("height");
                AssertEvidence(result, true, width, height, width * height);
                Assert.AreEqual("end_of_frame_capture", result["data"].Value<string>("readiness"));
                Assert.AreEqual(1, Directory.GetFiles(fixture.FullFolder, "*.png").Length);
                Assert.IsNull(Read<object>("s_pendingCaptureRequest"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(cameraObject);
            }
        }

        private static IEnumerator Capture(JObject request, Action<JObject> completed)
        {
            var start = Send(request);
            Assert.IsTrue(start.Value<bool>("success"), start.ToString());
            Assert.IsTrue(start["data"].Value<bool>("pending"), start.ToString());
            yield return PollUntilComplete(start, completed);
        }

        private static IEnumerator PollUntilComplete(JObject start, Action<JObject> completed)
        {
            double deadline = EditorApplication.timeSinceStartup + 8;
            for (int poll = 0; poll < 240 && EditorApplication.timeSinceStartup < deadline; poll++)
            {
                yield return null;
                var result = Send(Poll(start));
                if (result["data"]?.Value<bool?>("pending") == true)
                    continue;
                completed(result);
                yield break;
            }
            Assert.Fail("The bounded capture did not finish within 240 polls / 8 seconds.");
        }

        private Color32[] AssertEvidence(JObject response, bool fullGameView, int width, int height, int? expectedNonzero)
        {
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var data = response["data"];
            Assert.AreEqual(fullGameView ? "game_view" : "panel_render_texture", data.Value<string>("capture_source"));
            Assert.AreEqual(fullGameView, data.Value<bool>("full_game_view"));
            Assert.AreEqual(width, data.Value<int>("width"));
            Assert.AreEqual(height, data.Value<int>("height"));
            Assert.AreEqual("not_observed", data.Value<string>("ui_repaint_completion"));
            string path = data.Value<string>("fullPath");
            Assert.AreEqual(fixture.FullFolder, Path.GetDirectoryName(Path.GetFullPath(path)));
            var decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            Color32[] pixels;
            try
            {
                Assert.IsTrue(decoded.LoadImage(File.ReadAllBytes(path)));
                Assert.AreEqual(width, decoded.width);
                Assert.AreEqual(height, decoded.height);
                pixels = decoded.GetPixels32();
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(decoded);
            }
            int count = 0;
            foreach (var pixel in pixels)
                if (pixel.a != 0)
                    count++;
            var evidence = data["content_check"];
            Assert.AreEqual("full_alpha_scan", evidence.Value<string>("method"));
            Assert.AreEqual("image_alpha_occupancy", evidence.Value<string>("meaning"));
            Assert.AreEqual("full_resolution_saved_png", evidence.Value<string>("pixel_basis"));
            Assert.AreEqual("not_determined", evidence.Value<string>("ui_presence"));
            Assert.AreEqual(pixels.Length, evidence.Value<int>("pixels_examined"));
            Assert.AreEqual(count, evidence.Value<int>("nonzero_alpha_pixels"));
            Assert.AreEqual(count != 0, data.Value<bool>("hasContent"));
            Assert.AreEqual((double)count / pixels.Length, evidence.Value<double>("alpha_occupancy"), 1e-12);
            if (expectedNonzero.HasValue)
                Assert.AreEqual(expectedNonzero.Value, count, "The real renderer must exercise the intended fixture, not merely return matching bookkeeping.");
            File.WriteAllText(
                Path.ChangeExtension(path, ".evidence.json"),
                new JObject
                {
                    ["native_response"] = response.DeepClone(),
                    ["decoded_pixels"] = pixels.Length,
                    ["decoded_nonzero_alpha_pixels"] = count,
                    ["expected_nonzero_alpha_pixels"] = expectedNonzero.HasValue ? new JValue(expectedNonzero.Value) : JValue.CreateNull(),
                    ["fixture"] = TestContext.CurrentContext.Test.Name,
                }.ToString()
            );
            return pixels;
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CancellingPathCapturePreservesAdoptedPanel(bool attach)
        {
            var suffix = "PanelCaptureOwner_" + Guid.NewGuid().ToString("N");
            string folder = "Assets/" + suffix;
            AssetDatabase.CreateFolder("Assets", suffix);
            string panelPath = folder + "/Control.asset",
                uxmlPath = folder + "/Source.uxml";
            File.WriteAllText(uxmlPath, "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:Label text=\"Review\" /></ui:UXML>");
            AssetDatabase.ImportAsset(uxmlPath);
            var root = ScriptableObject.CreateInstance<PanelSettings>();
            AssetDatabase.CreateAsset(root, panelPath);
            AssetDatabase.SaveAssetIfDirty(root);
            var guid = AssetDatabase.AssetPathToGUID(panelPath);
            JObject cancel = null;
            try
            {
                var first = Send(
                    new JObject
                    {
                        ["action"] = "render_ui",
                        ["path"] = uxmlPath,
                        ["component_type"] = "ui_document",
                        ["width"] = 32,
                        ["height"] = 32,
                        ["warmup_updates"] = 2,
                        ["file_name"] = "path.png",
                        ["output_folder"] = "Temp/" + suffix,
                    }
                );
                Assert.IsTrue((bool)first["success"], first.ToString());
                cancel = Poll(first);
                cancel["cancel_capture"] = true;
                var doc = Array.Find(Resources.FindObjectsOfTypeAll<UIDocument>(), x => x != null && x.name == "__MCP_UI_Render_Temp__");
                Assert.NotNull(doc);
                var owned = doc.panelSettings;
                if (attach)
                {
                    owned.hideFlags = HideFlags.None;
                    AssetDatabase.AddObjectToAsset(owned, root);
                    AssetDatabase.SaveAssetIfDirty(root);
                    Assert.IsTrue(AssetDatabase.IsSubAsset(owned));
                    Assert.AreEqual(panelPath, AssetDatabase.GetAssetPath(owned));
                }
                Assert.IsTrue(File.Exists(panelPath) && AssetDatabase.AssetPathToGUID(panelPath) == guid);
                var result = Send(cancel);
                cancel = null;
                Assert.IsTrue((bool)result["success"], result.ToString());
                Assert.IsTrue(File.Exists(panelPath) && File.Exists(panelPath + ".meta"));
                AssetDatabase.ImportAsset(panelPath, ImportAssetOptions.ForceSynchronousImport);
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(panelPath));
                Assert.AreEqual(attach ? 2 : 1, AssetDatabase.LoadAllAssetsAtPath(panelPath).Length);
            }
            finally
            {
                if (cancel != null)
                    Send(cancel);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [UnityTest]
        public IEnumerator ImmediateRenderRestoresProjectPanelTargetAndCleanState()
        {
            string folder = "Assets/Temp/UIRenderRestore-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(folder);
            AssetDatabase.Refresh();
            string panelPath = folder + "/Shared.asset";
            string uxmlPath = folder + "/Shared.uxml";
            File.WriteAllText(uxmlPath, "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:Label text=\"Shared\" /></ui:UXML>");
            AssetDatabase.ImportAsset(uxmlPath);
            var panel = ScriptableObject.CreateInstance<PanelSettings>();
            AssetDatabase.CreateAsset(panel, panelPath);
            AssetDatabase.SaveAssetIfDirty(panel);
            byte[] panelBytes = File.ReadAllBytes(panelPath);
            var go = new GameObject("UIRenderRestore-" + Guid.NewGuid().ToString("N"));
            var other = new GameObject("UIRenderRestoreOther-" + Guid.NewGuid().ToString("N"));
            string output = "Temp/UIRenderRestore-" + Guid.NewGuid().ToString("N");
            try
            {
                go.AddComponent<UIDocument>().panelSettings = panel;
                other.AddComponent<UIDocument>().panelSettings = panel;
                Assert.IsFalse(EditorUtility.IsDirty(panel));
                bool hadUIFolder = AssetDatabase.IsValidFolder("Assets/UI");

                var component = Send(
                    new JObject
                    {
                        ["action"] = "render_ui",
                        ["target"] = go.GetInstanceIDCompat().ToString(),
                        ["component_type"] = "ui_document",
                        ["width"] = 32,
                        ["height"] = 32,
                        ["file_name"] = "component.png",
                        ["output_folder"] = output,
                    }
                );
                Assert.IsTrue(component.Value<bool>("success"), component.ToString());
                Assert.IsNull(panel.targetTexture, "The shared panel draws on screen again after the call.");
                var renderCache = (Dictionary<int, RenderTexture>)typeof(ManageUI).GetField("s_panelRTs", StaticPrivate).GetValue(null);
                Assert.IsFalse(renderCache.ContainsKey(panel.GetInstanceIDCompat()), "No render target outlives the call.");
                Assert.IsEmpty(AssetDatabase.FindAssets($"RT_MCP_UI_Render_{panel.GetInstanceIDCompat()}"), "No render target asset outlives the call.");
                Assert.AreEqual(hadUIFolder, AssetDatabase.IsValidFolder("Assets/UI"), "A folder made only for the render target is removed with it.");
                Assert.IsFalse(EditorUtility.IsDirty(panel), "Render-only retargeting leaves no unsaved change.");
                // A callback may save the shared asset even if publishing the PNG later fails.
                var originalTarget = new RenderTexture(32, 32, 0);
                AssetDatabase.CreateAsset(originalTarget, folder + "/Original.renderTexture");
                panel.targetTexture = originalTarget;
                float originalOrder = panel.sortingOrder;
                JObject Render(string fileName) =>
                    Send(
                        new JObject
                        {
                            ["action"] = "render_ui",
                            ["target"] = go.GetInstanceIDCompat().ToString(),
                            ["component_type"] = "ui_document",
                            ["width"] = 32,
                            ["height"] = 32,
                            ["file_name"] = fileName,
                            ["output_folder"] = output,
                        }
                    );
                EditorUtility.SetDirty(panel);
                var dirty = Render("dirty.png");
                Assert.IsTrue(dirty.Value<bool>("success"), dirty.ToString());
                Assert.IsTrue(EditorUtility.IsDirty(panel));
                Assert.AreEqual(originalTarget, panel.targetTexture);

                foreach (bool blockOutput in new[] { false, true })
                {
                    panel.sortingOrder = originalOrder;
                    EditorUtility.SetDirty(panel);
                    AssetDatabase.SaveAssetIfDirty(panel);
                    string name = blockOutput ? "blocked.png" : "callback.png";
                    string blocked = Path.Combine(output, name);
                    if (blockOutput)
                        Directory.CreateDirectory(blocked);
                    bool edited = false;
                    void EditDuringRender()
                    {
                        if (edited)
                            return;
                        Assert.AreEqual(originalTarget, panel.targetTexture);
                        EditorUtility.SetDirty(panel);
                        AssetDatabase.SaveAssetIfDirty(panel);
                        panel.sortingOrder = originalOrder + 7;
                        EditorUtility.SetDirty(panel);
                        edited = true;
                    }
                    Canvas.willRenderCanvases += EditDuringRender;
                    try
                    {
                        var result = Render(name);
                        Assert.AreEqual(!blockOutput, result.Value<bool>("success"), result.ToString());
                    }
                    finally
                    {
                        Canvas.willRenderCanvases -= EditDuringRender;
                        if (blockOutput)
                            Directory.Delete(blocked);
                    }
                    Assert.IsTrue(edited);
                    Assert.AreEqual(originalTarget, panel.targetTexture);
                    Assert.IsTrue(EditorUtility.IsDirty(panel));
                    Assert.IsFalse(renderCache.ContainsKey(panel.GetInstanceIDCompat()));
                    PanelSettings ReloadCopy(string suffix)
                    {
                        string path = folder + "/" + name + suffix + ".asset";
                        File.Copy(panelPath, path);
                        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                        return AssetDatabase.LoadAssetAtPath<PanelSettings>(path);
                    }
                    Assert.AreEqual(originalTarget, ReloadCopy("During").targetTexture);
                    AssetDatabase.SaveAssetIfDirty(panel);
                    var saved = ReloadCopy("After");
                    Assert.AreEqual(originalTarget, saved.targetTexture);
                    Assert.AreEqual(originalOrder + 7, saved.sortingOrder);
                }
                panel.targetTexture = null;
                panel.sortingOrder = originalOrder;
                EditorUtility.SetDirty(panel);
                AssetDatabase.SaveAssetIfDirty(panel);

                var deferred = new JObject
                {
                    ["action"] = "render_ui",
                    ["target"] = go.GetInstanceIDCompat().ToString(),
                    ["component_type"] = "ui_document",
                    ["width"] = 32,
                    ["height"] = 32,
                    ["warmup_updates"] = 2,
                    ["file_name"] = "deferred.png",
                    ["output_folder"] = output,
                };
                var start = Send(deferred);
                Assert.IsTrue(start.Value<bool>("success"), start.ToString());
                Assert.IsNull(panel.targetTexture);
                Assert.IsFalse(EditorUtility.IsDirty(panel));
                AssetDatabase.SaveAssetIfDirty(panel);
                CollectionAssert.AreEqual(panelBytes, File.ReadAllBytes(panelPath));
                panel.scale = 2;
                EditorUtility.SetDirty(panel);
                deferred["capture_id"] = start["data"]["capture_id"];
                deferred["cancel_capture"] = true;
                Assert.IsTrue(Send(deferred).Value<bool>("success"));
                Assert.IsTrue(EditorUtility.IsDirty(panel), "Cleanup retained the independent user edit.");
                panel.scale = 1;
                AssetDatabase.SaveAssetIfDirty(panel);

                var pathForm = Send(
                    new JObject
                    {
                        ["action"] = "render_ui",
                        ["path"] = uxmlPath,
                        ["width"] = 32,
                        ["height"] = 32,
                        ["file_name"] = "path.png",
                        ["output_folder"] = output,
                    }
                );
                Assert.IsTrue(pathForm.Value<bool>("success"), pathForm.ToString());
                Assert.IsNull(panel.targetTexture, "The UXML path form never borrows a project PanelSettings.");
                Assert.IsFalse(EditorUtility.IsDirty(panel));

                AssetDatabase.SaveAssetIfDirty(panel);
                CollectionAssert.AreEqual(panelBytes, File.ReadAllBytes(panelPath), "Saving persists no render target reference.");

                foreach (bool expire in new[] { false, true })
                {
                    deferred.Remove("capture_id");
                    deferred.Remove("cancel_capture");
                    deferred["file_name"] = expire ? "expired.png" : "completed.png";
                    start = Send(deferred);
                    Assert.IsTrue(start.Value<bool>("success"), start.ToString());
                    if (expire)
                    {
                        typeof(ManageUI).GetField("s_pendingCaptureExpiresAt", StaticPrivate).SetValue(null, EditorApplication.timeSinceStartup - 1);
                        Invoke("ExpirePendingCapture");
                        Assert.IsFalse(Send(Poll(start)).Value<bool>("success"));
                    }
                    else
                    {
                        JObject captured = null;
                        yield return PollUntilComplete(start, response => captured = response);
                        Assert.IsTrue(captured.Value<bool>("success"), captured.ToString());
                    }
                    Assert.IsNull(panel.targetTexture);
                    Assert.AreSame(panel, other.GetComponent<UIDocument>().panelSettings);
                    Assert.IsFalse(EditorUtility.IsDirty(panel));
                    int order = expire ? 5 : 3;
                    var update = Send(
                        new JObject
                        {
                            ["action"] = "update_panel_settings",
                            ["path"] = panelPath,
                            ["settings"] = new JObject { ["sortingOrder"] = order },
                        }
                    );
                    Assert.IsTrue(update.Value<bool>("success"), update.ToString());
                    string coldPath = folder + "/Cold" + order + ".asset";
                    File.Copy(panelPath, coldPath);
                    AssetDatabase.ImportAsset(coldPath, ImportAssetOptions.ForceSynchronousImport);
                    var cold = AssetDatabase.LoadAssetAtPath<PanelSettings>(coldPath);
                    Assert.AreEqual(order, cold.sortingOrder);
                    Assert.IsNull(cold.targetTexture);
                }
            }
            finally
            {
                var cache = (Dictionary<int, RenderTexture>)typeof(ManageUI).GetField("s_panelRTs", StaticPrivate).GetValue(null);
                int id = panel.GetInstanceIDCompat();
                if (cache.TryGetValue(id, out var target))
                    ManageUI.FinishPanelRender(id, panel, target);
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(other);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        private static JObject Send(JObject request) => JObject.FromObject(ManageUI.HandleCommand(request));

        private static JObject Poll(JObject start) => new JObject { ["action"] = "render_ui", ["capture_id"] = start["data"]["capture_id"].DeepClone() };

        private static T Read<T>(string name) => (T)typeof(ManageUI).GetField(name, StaticPrivate).GetValue(null);

        private static object Invoke(string name, params object[] args) => typeof(ManageUI).GetMethod(name, StaticPrivate).Invoke(null, args);
    }
}
