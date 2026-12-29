using System.IO;
using System.Linq;
using MCPForUnity.Editor.Tools.Animation;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class AnimationClipSaveTests : NativeAssetSaveFixture
    {
        private static readonly EditorCurveBinding ManualCurve = EditorCurveBinding.FloatCurve("Manual", typeof(Transform), "m_LocalScale.x");
        private static readonly EditorCurveBinding RequestedCurve = EditorCurveBinding.FloatCurve("Requested", typeof(Transform), "m_LocalScale.x");

        [TestCase("clip_add_curve", "selected")]
        [TestCase("clip_add_curve", "sibling")]
        [TestCase("clip_add_curve", "external")]
        [TestCase("clip_add_event", "selected")]
        [TestCase("clip_add_event", "sibling")]
        [TestCase("clip_add_event", "external")]
        public void SavePreservesIndependentEdits(string action, string pending)
        {
            string path = Folder + "/Selected.anim";
            var selected = new AnimationClip { name = "Selected" };
            var sibling = new AnimationClip { name = "Sibling" };
            AssetDatabase.CreateAsset(selected, path);
            AssetDatabase.AddObjectToAsset(sibling, path);
            SetManualCurve(selected, 3);
            SetManualEvent(selected, 3);
            SetManualCurve(sibling, 4);
            SetManualEvent(sibling, 4);
            AssetDatabase.SaveAssetIfDirty(selected);
            Assert.IsFalse(EditorUtility.IsDirty(selected));
            Assert.IsFalse(EditorUtility.IsDirty(sibling));
            string selectedId = Identity(selected);
            string siblingId = Identity(sibling);
            Assert.AreNotEqual(selectedId, siblingId);
            var savedSelected = Observe(selected);
            var savedSibling = Observe(sibling);
            byte[] original = File.ReadAllBytes(path);

            bool addCurve = action == "clip_add_curve";
            if (pending != "external")
            {
                var edited = pending == "selected" ? selected : sibling;
                if (addCurve)
                    SetManualEvent(edited, 9);
                else
                    SetManualCurve(edited, 9);
                EditorUtility.SetDirty(edited);
            }
            EditExternalFile();
            Assert.AreEqual(pending == "selected", EditorUtility.IsDirty(selected));
            Assert.AreEqual(pending == "sibling", EditorUtility.IsDirty(sibling));
            var liveSelected = Observe(selected);
            var liveSibling = Observe(sibling);

            var request = new JObject
            {
                ["action"] = action,
                ["clip_path"] = path,
                ["clip_file_id"] = selectedId.Split(':')[1],
            };
            if (addCurve)
            {
                request["relative_path"] = RequestedCurve.path;
                request["property_path"] = RequestedCurve.propertyName;
                request["keys"] = new JArray(new JArray(0f, 5f), new JArray(1f, 7f));
            }
            else
            {
                request["time"] = 0.75f;
                request["function_name"] = "Requested";
                request["int_parameter"] = 7;
            }
            TestContext.WriteLine("request=" + request.ToString(Newtonsoft.Json.Formatting.None));
            var response = JObject.FromObject(ManageAnimation.HandleCommand(request));
            bool success = response.Value<bool>("success");
            bool selectedDirty = EditorUtility.IsDirty(selected);
            bool siblingDirty = EditorUtility.IsDirty(sibling);
            bool fileChanged = !original.SequenceEqual(File.ReadAllBytes(path));
            string copy = ReadDiskCopy(path);
            var diskSelected = (AnimationClip)AssetDatabase.LoadMainAssetAtPath(copy);
            var diskSibling = AssetDatabase.LoadAllAssetsAtPath(copy).OfType<AnimationClip>().Single(clip => clip != diskSelected);
            var observed = new JObject
            {
                ["response"] = response,
                ["selected_live"] = Observe(selected),
                ["selected_disk"] = Observe(diskSelected),
                ["sibling_live"] = Observe(sibling),
                ["sibling_disk"] = Observe(diskSibling),
                ["selected_dirty"] = selectedDirty,
                ["sibling_dirty"] = siblingDirty,
                ["file_changed"] = fileChanged,
            };
            TestContext.WriteLine(observed.ToString(Newtonsoft.Json.Formatting.None));
            AssertExternalFilePreserved();
            Assert.AreEqual(selectedId, Identity(selected));
            Assert.AreEqual(siblingId, Identity(sibling));
            Assert.AreEqual(selectedId.Split(':')[1], Identity(diskSelected).Split(':')[1]);
            Assert.AreEqual(siblingId.Split(':')[1], Identity(diskSibling).Split(':')[1]);
            if (pending == "external")
                Assert.IsTrue(success, response.ToString());
            if (success)
            {
                foreach (var expected in new[] { liveSelected, savedSelected })
                {
                    if (addCurve)
                        expected["requested_curve"] = new JArray(new JArray(0f, 5f), new JArray(1f, 7f));
                    else
                        ((JArray)expected["events"]).Add(new JArray(0.75f, "Requested", 7));
                }
            }
            else
                StringAssert.Contains("unsaved edits", response.ToString());
            Assert.AreEqual(success, fileChanged);
            Assert.IsTrue(JToken.DeepEquals(savedSelected, observed["selected_disk"]), "Only the requested edit may reach disk. " + observed);
            Assert.IsTrue(JToken.DeepEquals(liveSelected, observed["selected_live"]), observed.ToString());
            Assert.IsTrue(JToken.DeepEquals(savedSibling, observed["sibling_disk"]), observed.ToString());
            Assert.IsTrue(JToken.DeepEquals(liveSibling, observed["sibling_live"]), observed.ToString());
            Assert.AreEqual(pending == "selected", selectedDirty);
            Assert.AreEqual(pending == "sibling", siblingDirty);
        }

        private static void SetManualCurve(AnimationClip clip, float value) =>
            AnimationUtility.SetEditorCurve(clip, ManualCurve, AnimationCurve.Linear(0, value, 1, value));

        private static void SetManualEvent(AnimationClip clip, int value) =>
            AnimationUtility.SetAnimationEvents(
                clip,
                new[]
                {
                    new AnimationEvent
                    {
                        time = 0.25f,
                        functionName = "Manual",
                        intParameter = value,
                    },
                }
            );

        private static JObject Observe(AnimationClip clip) =>
            new JObject
            {
                ["manual_curve"] = Keys(clip, ManualCurve),
                ["requested_curve"] = Keys(clip, RequestedCurve),
                ["events"] = new JArray(AnimationUtility.GetAnimationEvents(clip).Select(e => new JArray(e.time, e.functionName, e.intParameter))),
            };

        private static JArray Keys(AnimationClip clip, EditorCurveBinding binding)
        {
            var curve = AnimationUtility.GetEditorCurve(clip, binding);
            return curve == null ? new JArray() : new JArray(curve.keys.Select(k => new JArray(k.time, k.value)));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void CurveCallbackCannotPublishSiblingEdit(bool change)
        {
            string path = Folder + "/Selected.anim";
            var a = new AnimationClip { name = "Selected" };
            var b = new AnimationClip { name = "Sibling" };
            AssetDatabase.CreateAsset(a, path);
            AssetDatabase.AddObjectToAsset(b, path);
            SetManualCurve(b, 4);
            AssetDatabase.SaveAssetIfDirty(a);
            int hits = 0;
            AnimationUtility.OnCurveWasModified cb = (clip, binding, mode) =>
            {
                if (clip != a)
                    return;
                hits++;
                if (change)
                {
                    b.name = "PeerUnsaved";
                    EditorUtility.SetDirty(b);
                }
            };
            AnimationUtility.onCurveWasModified += cb;
            JObject response;
            try
            {
                response = JObject.FromObject(
                    ManageAnimation.HandleCommand(
                        new JObject
                        {
                            ["action"] = "clip_add_curve",
                            ["clip_path"] = path,
                            ["clip_file_id"] = Identity(a).Split(':')[1],
                            ["relative_path"] = "Requested",
                            ["property_path"] = "m_LocalScale.x",
                            ["keys"] = new JArray(new JArray(0f, 5f), new JArray(1f, 7f)),
                        }
                    )
                );
            }
            finally
            {
                AnimationUtility.onCurveWasModified -= cb;
            }
            bool dirty = EditorUtility.IsDirty(b);
            string copy = ReadDiskCopy(path);
            var disk = AssetDatabase.LoadAllAssetsAtPath(copy).OfType<AnimationClip>().Single(x => Identity(x).Split(':')[1] == Identity(b).Split(':')[1]);
            Assert.Greater(hits, 0);
            Assert.AreEqual(!change, (bool)response["success"], response.ToString());
            Assert.AreEqual(change, dirty);
            Assert.AreEqual("Sibling", disk.name);
        }
    }
}
