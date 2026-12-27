using System;
using System.IO;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Tools.Animation;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    public class AnimationRoundTripTests
    {
        private string folder;
        private string folderGuid;
        private string clipPath;
        private AnimationClip clip;
        private readonly EditorCurveBinding x = EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.x");
        private readonly EditorCurveBinding y = EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalPosition.y");
        private readonly EditorCurveBinding sprites = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite");

        [TestCase("clip_replace_curve", false)]
        [TestCase("clip_delete_curve", true)]
        public void CurveEditDoesNotUndoOrPublishSiblingCallback(string action, bool touchFile)
        {
            var sibling = new AnimationClip { name = "Sibling" };
            AssetDatabase.AddObjectToAsset(sibling, clipPath);
            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssetIfDirty(clip);
            var page = Data(Send("clip_get_curves", new JObject { ["clip_file_id"] = Id(clip) }, clipPath));
            var row = ((JArray)page["curves"]).Single(c => (string)c["property"] == x.propertyName);
            var p = new JObject
            {
                ["clip_file_id"] = Id(clip),
                ["binding_id"] = row["binding_id"],
                ["expected_revision"] = page["revision"],
            };
            if (action == "clip_replace_curve")
                p["keys"] = new JArray(new JObject { ["time"] = 0, ["value"] = 7 });
            bool hit = false;
            AnimationUtility.OnCurveWasModified callback = (changed, b, m) =>
            {
                if (changed != clip || hit)
                    return;
                hit = true;
                Undo.RegisterCompleteObjectUndo(sibling, "Unrelated edit");
                sibling.name = "UnsavedSibling";
                EditorUtility.SetDirty(sibling);
                if (touchFile)
                    File.AppendAllText(clipPath, "\n");
            };
            AnimationUtility.onCurveWasModified += callback;
            try
            {
                var response = Send(action, p, clipPath);
                Assert.IsTrue(hit, response.ToString());
                Assert.IsFalse((bool)response["success"]);
                Assert.AreEqual("UnsavedSibling", sibling.name);
                Assert.IsTrue(EditorUtility.IsDirty(sibling));
                StringAssert.DoesNotContain("UnsavedSibling", File.ReadAllText(clipPath));
            }
            finally
            {
                AnimationUtility.onCurveWasModified -= callback;
                Undo.ClearUndo(sibling);
            }
        }

        [SetUp]
        public void SetUp()
        {
            folder = "Assets/__McpAnimationRoundTrip_" + Guid.NewGuid().ToString("N");
            folderGuid = AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            Assert.IsNotEmpty(folderGuid);
            clipPath = folder + "/Clip.asset";
            clip = new AnimationClip { name = "Clip" };
            AssetDatabase.CreateAsset(clip, clipPath);
            AnimationUtility.SetEditorCurve(clip, x, new AnimationCurve(new Keyframe(0, 1), new Keyframe(1, 2)));
            AnimationUtility.SetEditorCurve(clip, y, new AnimationCurve(new Keyframe(0, 42)));
            AssetDatabase.SaveAssets();
        }

        [TearDown]
        public void TearDown()
        {
            if (!string.IsNullOrEmpty(folderGuid) && AssetDatabase.AssetPathToGUID(folder) == folderGuid)
            {
                foreach (string guid in AssetDatabase.FindAssets("", new[] { folder }))
                foreach (UnityEngine.Object asset in AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GUIDToAssetPath(guid)))
                    Undo.ClearUndo(asset);
                Assert.IsTrue(AssetDatabase.DeleteAsset(folder));
            }
        }

        private static JObject Send(string action, JObject properties, string clipPath = null, string controllerPath = null)
        {
            var request = new JObject { ["action"] = action, ["properties"] = properties };
            if (clipPath != null)
                request["clip_path"] = clipPath;
            if (controllerPath != null)
                request["controller_path"] = controllerPath;
            return JObject.FromObject(ManageAnimation.HandleCommand(request));
        }

        private static JObject Data(JObject response)
        {
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            return (JObject)response["data"];
        }

        private JObject Curves() => Data(Send("clip_get_curves", new JObject { ["page_size"] = 100 }, clipPath));

        [Test]
        public void ClipReadResolvesExplicitSceneNamesAndExactPrefabWithNamesake()
        {
            string path = folder + "/Binding.prefab";
            var named = new GameObject(path);
            var duplicate = new GameObject(path);
            try
            {
                var firstChild = new GameObject("Link").transform;
                var secondChild = new GameObject("Link").transform;
                firstChild.SetParent(named.transform);
                secondChild.SetParent(duplicate.transform);
                var binding = EditorCurveBinding.FloatCurve("Link", typeof(Transform), "m_LocalPosition.x");
                AnimationUtility.SetEditorCurve(clip, binding, new AnimationCurve(new Keyframe(0, 1)));
                AssetDatabase.SaveAssetIfDirty(clip);
                var prefab = PrefabUtility.SaveAsPrefabAsset(named, path);
                JObject ReadRoot(JToken selector, string method = null)
                {
                    var options = new JObject { ["target"] = selector };
                    if (method != null)
                        options["searchMethod"] = method;
                    return Send("clip_get_curves", options, clipPath);
                }
                Assert.IsFalse(ReadRoot(new JObject { ["find"] = path }, "by_name").Value<bool>("success"));
                var asset = Data(ReadRoot(new JObject { ["find"] = path }));
                Assert.AreEqual(prefab.GetInstanceIDCompat(), asset.SelectTokens("$..binding_root_instance_id").First().Value<int>());
                var exact = Data(ReadRoot(new JValue(duplicate.GetInstanceIDCompat()), "by_id"));
                Assert.AreEqual(duplicate.GetInstanceIDCompat(), exact.SelectTokens("$..binding_root_instance_id").First().Value<int>());
                int ChildId(JObject data) =>
                    data.SelectTokens("$..animated_object_instance_id").First(id => (string)id.Parent.Parent["path"] == "Link").Value<int>();
                Assert.AreEqual(prefab.transform.Find("Link").GetInstanceIDCompat(), ChildId(asset));
                Assert.AreEqual(secondChild.GetInstanceIDCompat(), ChildId(exact));
                Assert.AreEqual(firstChild.GetInstanceIDCompat(), ChildId(Data(ReadRoot(named.GetInstanceIDCompat(), "by_id"))));
                Assert.IsFalse(ReadRoot(new JObject { ["find"] = path, ["method"] = "invalid" }).Value<bool>("success"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(named);
                UnityEngine.Object.DestroyImmediate(duplicate);
            }
        }

        [TestCase("clip_set_curve")]
        [TestCase("clip_set_vector_curve")]
        [TestCase("clip_remove_event")]
        [TestCase("clip_assign")]
        [TestCase("clip_replace_curve")]
        [TestCase("clip_delete_curve")]
        public void FileWideWritesProtectTheSelectedClipsPendingEdit(string action)
        {
            AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { functionName = "Existing" } });
            AssetDatabase.SaveAssetIfDirty(clip);
            var before = File.ReadAllBytes(clipPath);
            string identity = Id(clip);
            clip.frameRate = 47;
            EditorUtility.SetDirty(clip);
            string live = EditorJsonUtility.ToJson(clip);
            var target = action == "clip_assign" ? new GameObject("ClipAssignment_" + folderGuid) : null;
            try
            {
                var properties = new JObject { ["clip_file_id"] = identity };
                switch (action)
                {
                    case "clip_set_curve":
                        properties["property_path"] = x.propertyName;
                        properties["keys"] = new JArray { new JArray(0, 7) };
                        break;
                    case "clip_set_vector_curve":
                        properties["property"] = "localPosition";
                        properties["keys"] = new JArray(new JObject { ["time"] = 0, ["value"] = new JArray(7, 8, 9) });
                        break;
                    case "clip_remove_event":
                        properties["function_name"] = "Existing";
                        break;
                    case "clip_assign":
                        properties["target"] = target.name;
                        break;
                    case "clip_replace_curve":
                    case "clip_delete_curve":
                        properties["binding_id"] = Binding(x.propertyName)["binding_id"];
                        properties["expected_revision"] = Curves()["revision"];
                        if (action == "clip_replace_curve")
                            properties["keys"] = new JArray(new JObject { ["time"] = 0, ["value"] = 7 });
                        break;
                }
                var result = Send(action, properties, clipPath);
                bool bytesChanged = !before.SequenceEqual(File.ReadAllBytes(clipPath));
                bool dirty = EditorUtility.IsDirty(clip);
                TestContext.WriteLine($"response={result} fileChanged={bytesChanged} dirty={dirty} sampleRate={clip.frameRate}");
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains("unsaved edits", result.ToString());
                Assert.IsFalse(bytesChanged);
                Assert.IsTrue(dirty);
                Assert.AreEqual(live, EditorJsonUtility.ToJson(clip));
                Assert.AreEqual(identity, Id(clip));
                if (target != null)
                    Assert.IsNull(target.GetComponent<UnityEngine.Animation>());
            }
            finally
            {
                if (target != null)
                    UnityEngine.Object.DestroyImmediate(target);
            }
        }

        [Test]
        public void NativeClipObservation_ReturnsCompleteRetainedFrameRate()
        {
            JObject report = AnimationObservation.Object(clip, clipPath, "m_SampleRate");
            Assert.AreEqual("passed", report.Value<string>("status"), report.ToString());
            Assert.IsTrue(report.Value<bool>("complete"));
            Assert.AreEqual(clip.frameRate, report["observed_values"][0]["value"].Value<float>());
        }

        [Test]
        public void ReplacementPreservesPendingSiblingEditsAndResumesAfterSave()
        {
            var sibling = new AnimationClip { name = "Sibling" };
            AssetDatabase.AddObjectToAsset(sibling, clipPath);
            AssetDatabase.SaveAssets();
            string siblingId = Id(sibling);
            string selectedId = Id(clip);
            string binding = Binding(x.propertyName).Value<string>("binding_id");
            string revision = Curves().Value<string>("revision");
            var bytes = File.ReadAllBytes(clipPath);
            sibling.frameRate = 27;
            EditorUtility.SetDirty(sibling);
            var keys = new JArray(new JObject { ["time"] = 0, ["value"] = 7 });
            var rejected = Replace(binding, revision, keys);
            Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
            StringAssert.Contains("unsaved edits", rejected.ToString());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(clipPath));
            Assert.AreEqual(27, sibling.frameRate);
            Assert.IsTrue(EditorUtility.IsDirty(sibling));
            Assert.AreEqual(1, AnimationUtility.GetEditorCurve(clip, x)[0].value);

            AssetDatabase.SaveAssetIfDirty(sibling);
            Data(Replace(binding, Curves().Value<string>("revision"), keys));
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate);
            var clips = AssetDatabase.LoadAllAssetsAtPath(clipPath).OfType<AnimationClip>().ToArray();
            Assert.AreEqual(27, clips.Single(item => Id(item) == siblingId).frameRate);
            Assert.AreEqual(7, AnimationUtility.GetEditorCurve(clips.Single(item => Id(item) == selectedId), x)[0].value);
        }

        [Test]
        public void ReplaceCurve_ReportsExactBindingAndRetainedRevision()
        {
            JObject selected = Binding("m_LocalPosition.x");
            JObject before = Curves();
            JObject result = Data(
                Replace(
                    selected.Value<string>("binding_id"),
                    before.Value<string>("revision"),
                    new JArray(new JObject { ["time"] = 0, ["value"] = 7 }, new JObject { ["time"] = 1, ["value"] = 8 })
                )
            );
            Assert.IsNotNull(result["verification"], result.ToString());
            Assert.AreEqual(selected.Value<string>("binding_id"), result["verification"].Value<string>("binding_id"));
            Assert.AreEqual(result.Value<string>("revision"), result["verification"].Value<string>("revision"));
            JObject verification = (JObject)result["verification"];
            if (verification.Value<bool>("complete"))
            {
                Assert.IsTrue(verification["observed_values"].Value<bool>("exists"));
                Assert.AreEqual(2, verification["observed_values"].Value<int>("key_count"));
                Assert.AreEqual(7f, verification["observed_values"]["keys"][0]["value"].Value<float>());
                Assert.AreEqual(8f, verification["observed_values"]["keys"][1]["value"].Value<float>());
            }
            else
                Assert.AreNotEqual("passed", verification.Value<string>("status"), verification.ToString());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DuplicatePropertiesContainersPreserveCurve(bool canonicalFirst)
        {
            var guarded = new JObject { ["binding_id"] = Binding(x.propertyName)["binding_id"], ["expectedRevision"] = Curves()["revision"] };
            var stale = new JObject { ["expected_revision"] = "older" };
            var request = new JObject { ["action"] = "clip_delete_curve", ["clip_path"] = clipPath };
            request[canonicalFirst ? "properties" : "Properties"] = canonicalFirst ? guarded : stale;
            request[canonicalFirst ? "Properties" : "properties"] = canonicalFirst ? stale : guarded;
            byte[] before = File.ReadAllBytes(clipPath);
            var result = JObject.FromObject(ManageAnimation.HandleCommand(request));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsNotNull(AnimationUtility.GetEditorCurve(clip, x));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(clipPath));
            Assert.IsFalse(EditorUtility.IsDirty(clip));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConflictingRevisionAliasesPreserveCurveInEitherOrder(bool freshLast)
        {
            string revision = Curves().Value<string>("revision");
            var properties = new JObject { ["binding_id"] = Binding(x.propertyName)["binding_id"] };
            properties[freshLast ? "expected_revision" : "expectedRevision"] = freshLast ? "older" : revision;
            properties[freshLast ? "expectedRevision" : "expected_revision"] = freshLast ? revision : "older";
            byte[] before = File.ReadAllBytes(clipPath);
            var response = Send("clip_delete_curve", properties, clipPath);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsNotNull(AnimationUtility.GetEditorCurve(clip, x));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(clipPath));
            Assert.IsFalse(EditorUtility.IsDirty(clip));
        }

        private JObject Binding(string property) => (JObject)((JArray)Curves()["curves"]).Single(row => row.Value<string>("property") == property);

        private JObject Read(string id, int offset = 0, int pageSize = 100) =>
            Data(
                Send(
                    "clip_get_curve",
                    new JObject
                    {
                        ["binding_id"] = id,
                        ["offset"] = offset,
                        ["page_size"] = pageSize,
                    },
                    clipPath
                )
            );

        private JObject Replace(string id, string revision, JArray keys) =>
            Send(
                "clip_replace_curve",
                new JObject
                {
                    ["binding_id"] = id,
                    ["expected_revision"] = revision,
                    ["keys"] = keys,
                },
                clipPath
            );

        private static string Id(UnityEngine.Object asset)
        {
            Assert.IsTrue(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long id));
            return id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        [Test]
        public void PageCreatesOnlySelectedDetailsAndValidatesBeforeCreation()
        {
            var type = typeof(ManageAnimation).Assembly.GetType("MCPForUnity.Editor.Tools.Animation.AnimationAssetAccess");
            var lazy = type.GetMethod(
                "Page",
                BindingFlags.Static | BindingFlags.NonPublic,
                null,
                new[] { typeof(int), typeof(Func<int, JToken>), typeof(JObject), typeof(string), typeof(string) },
                null
            );
            int created = 0;
            Func<int, JToken> detail = index =>
            {
                created++;
                return new JObject { ["index"] = index };
            };
            Func<JObject, JObject> page = request =>
            {
                object response;
                if (lazy != null)
                    response = lazy.Invoke(null, new object[] { 16384, detail, request, "revision", "keys" });
                else
                {
                    var eager = type.GetMethod("Page", BindingFlags.Static | BindingFlags.NonPublic);
                    response = eager.Invoke(null, new object[] { new JArray(Enumerable.Range(0, 16384).Select(detail)), request, "revision", "keys" });
                }
                return Data(JObject.FromObject(response));
            };
            var first = page(new JObject { ["pageSize"] = 1 });
            Assert.AreEqual(16384, first.Value<int>("total"));
            Assert.AreEqual(1, created, "A one-row page must construct one detail, not all 16,384 rows.");
            Assert.AreEqual(0, first["keys"][0].Value<int>("index"));
            created = 0;
            Assert.Throws<TargetInvocationException>(() =>
                page(
                    new JObject
                    {
                        ["offset"] = 1,
                        ["pageSize"] = 1,
                        ["expectedRevision"] = "stale",
                    }
                )
            );
            Assert.AreEqual(0, created, "Revision validation precedes detail creation.");
            Assert.Throws<TargetInvocationException>(() => page(new JObject { ["offset"] = 1 }));
            Assert.AreEqual(0, created, "Continuation validation precedes detail creation.");
            Assert.Throws<TargetInvocationException>(() => page(new JObject { ["offset"] = 16385 }));
            Assert.AreEqual(0, created, "Out-of-range validation precedes detail creation.");
            var end = page(new JObject { ["offset"] = 16384, ["expectedRevision"] = "revision" });
            Assert.AreEqual(0, end["keys"].Count());
            Assert.AreEqual(JTokenType.Null, end["next_offset"].Type);
            Assert.AreEqual(0, created);
        }

        private void MeasurePage(string shape, Func<JObject> read)
        {
            var expected = read();
            var method = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Public | BindingFlags.Static);
            var allocated = method == null ? null : (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), method);
            if (allocated != null)
            {
                long before = allocated();
                var probe = new byte[4096];
                long after = allocated();
                GC.KeepAlive(probe);
                if (after <= before)
                    allocated = null;
            }
            var process = System.Diagnostics.Process.GetCurrentProcess();
            for (int sample = 0; sample < 5; sample++)
            {
                long bytes = allocated?.Invoke() ?? 0;
                long heapBefore = GC.GetTotalMemory(false);
                int gc0 = GC.CollectionCount(0),
                    gc1 = GC.CollectionCount(1),
                    gc2 = GC.CollectionCount(2);
                var cpu = process.TotalProcessorTime;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var actual = read();
                watch.Stop();
                double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
                long? allocation = allocated == null ? (long?)null : allocated() - bytes;
                long heapAfter = GC.GetTotalMemory(false);
                int gc0Delta = GC.CollectionCount(0) - gc0,
                    gc1Delta = GC.CollectionCount(1) - gc1,
                    gc2Delta = GC.CollectionCount(2) - gc2;
                Assert.IsTrue(JToken.DeepEquals(expected, actual));
                TestContext.WriteLine(
                    "BPA12_MEASURE "
                        + new JObject
                        {
                            ["shape"] = shape,
                            ["sample"] = sample,
                            ["elapsed_ms"] = watch.Elapsed.TotalMilliseconds,
                            ["cpu_ms"] = cpuMs,
                            ["allocated_bytes"] = allocation,
                            ["managed_heap_after_bytes"] = heapAfter,
                            ["managed_heap_delta_bytes"] = heapAfter - heapBefore,
                            ["gc0"] = gc0Delta,
                            ["gc1"] = gc1Delta,
                            ["gc2"] = gc2Delta,
                        }.ToString(Newtonsoft.Json.Formatting.None)
                );
            }
        }

        [Test]
        public void ReplacingCurveAcrossSerializedRevisionLimitRestoresItsOriginalState()
        {
            const int limit = 2097152;
            var evt = new AnimationEvent { functionName = "Padding", stringParameter = "a" };
            AnimationUtility.SetAnimationEvents(clip, new[] { evt });
            AssetDatabase.SaveAssetIfDirty(clip);
            int header = AssetDatabase.AssetPathToGUID(clipPath).Length + 1 + 44 + 1 + Id(clip).Length + 1;
            int baseLength = header + EditorJsonUtility.ToJson(clip).Length;
            evt.stringParameter = new string('a', 1 + limit - 512 - baseLength);
            AnimationUtility.SetAnimationEvents(clip, new[] { evt });
            AssetDatabase.SaveAssetIfDirty(clip);
            Assert.That(header + EditorJsonUtility.ToJson(clip).Length, Is.InRange(limit - 1024, limit));
            AssertLimitFailurePreservesCurve("serialized state exceeds 2 MiB");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReplacingCurveAcrossSavedFileLimitRestoresItsOriginalBytes(bool pendingSelectedEdit)
        {
            const int limit = 16777216;
            var padding = ScriptableObject.CreateInstance<VerificationAsset>();
            padding.text = "a";
            AssetDatabase.AddObjectToAsset(padding, clipPath);
            EditorUtility.SetDirty(padding);
            AssetDatabase.SaveAssetIfDirty(padding);
            int baseLength = (int)new FileInfo(clipPath).Length;
            padding.text = new string('a', 1 + limit - 512 - baseLength);
            EditorUtility.SetDirty(padding);
            AssetDatabase.SaveAssetIfDirty(padding);
            Assert.That(new FileInfo(clipPath).Length, Is.InRange((long)limit - 1024, (long)limit));
            AssertLimitFailurePreservesCurve("source exceeds 16 MiB", pendingSelectedEdit);
        }

        private void AssertLimitFailurePreservesCurve(string expectedError, bool pendingSelectedEdit = false)
        {
            string[] existingStages = Directory.GetDirectories("Assets", "__McpCurve_*");
            string diskRevision = Curves().Value<string>("revision");
            if (pendingSelectedEdit)
            {
                clip.frameRate += 1;
                EditorUtility.SetDirty(clip);
            }
            var before = Curves();
            string id = before["curves"].Single(row => row.Value<string>("property") == x.propertyName).Value<string>("binding_id");
            string digest;
            using (var hash = System.Security.Cryptography.SHA256.Create())
            using (var input = File.OpenRead(clipPath))
                digest = Convert.ToBase64String(hash.ComputeHash(input));
            var keys = new JArray(Enumerable.Range(0, 256).Select(i => new JObject { ["time"] = i, ["value"] = i + 17 }));
            var rejected = Replace(id, before.Value<string>("revision"), keys);
            Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
            StringAssert.Contains(expectedError, rejected.ToString());
            StringAssert.DoesNotContain("Recovery was incomplete", rejected.ToString());
            using (var hash = System.Security.Cryptography.SHA256.Create())
            using (var input = File.OpenRead(clipPath))
                Assert.AreEqual(digest, Convert.ToBase64String(hash.ComputeHash(input)));
            Assert.AreEqual(pendingSelectedEdit, EditorUtility.IsDirty(clip));
            Assert.AreEqual(before.Value<string>("revision"), Curves().Value<string>("revision"));
            // Discard only the fixture's simulated, user-owned pending change.
            if (pendingSelectedEdit)
                EditorUtility.ClearDirty(clip);
            UnityEngine.Resources.UnloadAsset(clip);
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate);
            clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
            CollectionAssert.AreEqual(new[] { 1f, 2f }, AnimationUtility.GetEditorCurve(clip, x).keys.Select(k => k.value).ToArray());
            Assert.AreEqual(diskRevision, Curves().Value<string>("revision"));
            // This smaller replacement still fits in the same near-limit file.
            Data(Replace(id, diskRevision, new JArray(new JObject { ["time"] = 0, ["value"] = 7 })));
            Assert.AreEqual(7, AnimationUtility.GetEditorCurve(clip, x)[0].value);
            CollectionAssert.AreEquivalent(existingStages, Directory.GetDirectories("Assets", "__McpCurve_*"));
        }

        [Test]
        public void LargeCurveOneKeyPageRetainsFullRevisionAndNativeTangents()
        {
            int count = 4096;
            JObject curves;
            while (true)
            {
                var keys = Enumerable
                    .Range(0, count)
                    .Select(i => new Keyframe(i / 60f, i % 11, .25f, -.5f)
                    {
                        inWeight = .2f,
                        outWeight = .4f,
                        weightedMode = WeightedMode.Both,
                    })
                    .ToArray();
                AnimationUtility.SetEditorCurve(clip, x, new AnimationCurve(keys));
                AssetDatabase.SaveAssets();
                // Revision contains GUID:base64(SHA256(file)), then newline + ID:JSON.
                int stateCharacters = AssetDatabase.AssetPathToGUID(clipPath).Length + 1 + 44 + 1 + Id(clip).Length + 1 + EditorJsonUtility.ToJson(clip).Length;
                var response = Send("clip_get_curves", new JObject { ["page_size"] = 100 }, clipPath);
                bool admitted = response.Value<bool>("success");
                TestContext.WriteLine(
                    "BPA12_ADMISSION "
                        + new JObject
                        {
                            ["keys"] = count,
                            ["serialized_state_characters"] = stateCharacters,
                            ["existing_revision_cap_characters"] = 2097152,
                            ["admitted"] = admitted,
                        }.ToString(Newtonsoft.Json.Formatting.None)
                );
                if (admitted)
                {
                    Assert.LessOrEqual(stateCharacters, 2097152);
                    curves = Data(response);
                    break;
                }
                StringAssert.Contains("Round-trip serialized state exceeds 2 MiB", response.ToString());
                Assert.Greater(stateCharacters, 2097152);
                count /= 2;
                Assert.GreaterOrEqual(count, 512, "The public revision fixture must still cover a representative admitted curve.");
            }
            string id = curves["curves"].Single(row => row.Value<string>("property") == x.propertyName).Value<string>("binding_id");
            var first = Read(id, 0, 1);
            Assert.AreEqual(count, first.Value<int>("total"));
            Assert.AreEqual(1, first["keys"].Count());
            AnimationUtility.SetEditorCurve(clip, y, new AnimationCurve(new Keyframe(0, 100)));
            var stale = Send(
                "clip_get_curve",
                new JObject
                {
                    ["binding_id"] = id,
                    ["offset"] = 1,
                    ["page_size"] = 1,
                    ["expected_revision"] = first["revision"],
                },
                clipPath
            );
            Assert.IsFalse(stale.Value<bool>("success"), "An off-page curve mutation still invalidates the complete revision.");
            StringAssert.Contains("revision drifted", stale.ToString());
        }

        [Test]
        public void MaximumNativeCurveDetailsArePagedSeparatelyFromPublicRevisionAdmission()
        {
            // The original dense public fixture exceeded its existing 2 MiB revision limit.
            // Exercise the native detail reader separately; keep an admitted end-to-end
            // fixture above, and retain the existing public revision bound unchanged.
            var keys = Enumerable.Range(0, 16384).Select(i => new Keyframe(i, i % 11)).ToArray();
            AnimationUtility.SetEditorCurve(clip, x, new AnimationCurve(keys));
            var assembly = typeof(ManageAnimation).Assembly;
            var type = assembly.GetType("MCPForUnity.Editor.Tools.Animation.ClipRoundTrip");
            var bindingType = type.GetNestedType("Binding", BindingFlags.NonPublic);
            var binding = Activator.CreateInstance(bindingType, true);
            bindingType.GetField("Value", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(binding, x);
            var reader = type.GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic);
            Func<JObject> read = () =>
            {
                var request = new JObject { ["pageSize"] = 1 };
                object response;
                if (reader.GetParameters().Length == 4)
                    response = reader.Invoke(null, new object[] { clip, binding, request, "detail-fixture" });
                else
                {
                    var rows = (JArray)reader.Invoke(null, new object[] { clip, binding });
                    var page = assembly
                        .GetType("MCPForUnity.Editor.Tools.Animation.AnimationAssetAccess")
                        .GetMethod("Page", BindingFlags.Static | BindingFlags.NonPublic);
                    response = page.Invoke(null, new object[] { rows, request, "detail-fixture", "keys" });
                }
                return Data(JObject.FromObject(response));
            };
            var first = read();
            Assert.AreEqual(16384, first.Value<int>("total"));
            Assert.AreEqual(1, first["keys"].Count());
            MeasurePage("float_keys_16384_page_1_native_details_only", read);
        }

        [Test]
        public void ConcatenatedCurvePagesMatchEveryNativeKeyAndTangent()
        {
            var keys = Enumerable
                .Range(0, 257)
                .Select(i => new Keyframe(i, i % 7, .25f, -.5f)
                {
                    inWeight = .2f,
                    outWeight = .4f,
                    weightedMode = WeightedMode.Both,
                })
                .ToArray();
            var curve = new AnimationCurve(keys);
            for (int i = 0; i < curve.length; i++)
            {
                AnimationUtility.SetKeyBroken(curve, i, true);
                AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Free);
                AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Free);
            }
            AnimationUtility.SetEditorCurve(clip, x, curve);
            AssetDatabase.SaveAssets();
            string id = Binding(x.propertyName).Value<string>("binding_id");
            var all = new JArray();
            string revision = null;
            for (int offset = 0; offset < curve.length; offset += 19)
            {
                var properties = new JObject
                {
                    ["binding_id"] = id,
                    ["offset"] = offset,
                    ["page_size"] = 19,
                };
                if (revision != null)
                    properties["expected_revision"] = revision;
                var page = Data(Send("clip_get_curve", properties, clipPath));
                revision = page.Value<string>("revision");
                foreach (var row in page["keys"])
                    all.Add(row.DeepClone());
            }
            var native = AnimationUtility.GetEditorCurve(clip, x);
            Assert.AreEqual(native.length, all.Count);
            for (int i = 0; i < native.length; i++)
            {
                var key = native[i];
                Assert.AreEqual(key.time, all[i].Value<float>("time"));
                Assert.AreEqual(key.value, all[i].Value<float>("value"));
                Assert.AreEqual(key.inTangent, all[i].Value<float>("in_tangent"));
                Assert.AreEqual(key.outTangent, all[i].Value<float>("out_tangent"));
                Assert.AreEqual(key.inWeight, all[i].Value<float>("in_weight"));
                Assert.AreEqual(key.outWeight, all[i].Value<float>("out_weight"));
                Assert.AreEqual((int)key.weightedMode, all[i].Value<int>("weighted_mode"));
                Assert.AreEqual(AnimationUtility.GetKeyBroken(native, i), all[i].Value<bool>("broken"));
                Assert.AreEqual((int)AnimationUtility.GetKeyLeftTangentMode(native, i), all[i].Value<int>("left_tangent_mode"));
                Assert.AreEqual((int)AnimationUtility.GetKeyRightTangentMode(native, i), all[i].Value<int>("right_tangent_mode"));
            }
        }

        [Test]
        public void LargeControllerOneEntryPagePreservesCompleteGraphRevision()
        {
            var controller = AnimatorController.CreateAnimatorControllerAtPath(folder + "/Large.controller");
            var machine = controller.layers[0].stateMachine;
            AnimatorState previous = null;
            for (int i = 0; i < 768; i++)
            {
                var state = machine.AddState("State" + i);
                if (previous != null)
                    previous.AddTransition(state);
                previous = state;
            }
            AssetDatabase.SaveAssets();
            string path = AssetDatabase.GetAssetPath(controller);
            Func<JObject> read = () => Data(Send("controller_get_graph", new JObject { ["page_size"] = 1 }, controllerPath: path));
            var first = read();
            Assert.AreEqual(1536, first.Value<int>("total"));
            Assert.AreEqual(1, first["entries"].Count());
            MeasurePage("controller_entries_1536_page_1", read);
            previous.speed = 2;
            var stale = Send(
                "controller_get_graph",
                new JObject
                {
                    ["offset"] = 1,
                    ["page_size"] = 1,
                    ["expected_revision"] = first["revision"],
                },
                controllerPath: path
            );
            Assert.IsFalse(stale.Value<bool>("success"));
        }

        [Test]
        public void FloatCurvePageReplaceDelete_PreservesSiblingGuidAndSubassetIdentity()
        {
            var subclip = new AnimationClip { name = "UnrelatedSubclip" };
            AssetDatabase.AddObjectToAsset(subclip, clipPath);
            AssetDatabase.SaveAssets();
            string guid = AssetDatabase.AssetPathToGUID(clipPath);
            string localId = Id(clip);
            string subId = Id(subclip);
            var binding = Binding(x.propertyName);
            string id = binding.Value<string>("binding_id");
            var page = Read(id, 0, 1);
            Assert.AreEqual(2, page.Value<int>("total"));
            Assert.AreEqual(1, ((JArray)page["keys"]).Count);
            Assert.AreEqual(1, page.Value<int>("next_offset"));
            JObject applied = Replace(
                id,
                page.Value<string>("revision"),
                new JArray(
                    new JObject
                    {
                        ["time"] = 0,
                        ["value"] = 7,
                        ["in_tangent"] = 2,
                        ["out_tangent"] = 3,
                        ["in_weight"] = .2f,
                        ["out_weight"] = .3f,
                        ["weighted_mode"] = 3,
                    }
                )
            );
            Data(applied);
            var written = AnimationUtility.GetEditorCurve(clip, x).keys[0];
            Assert.AreEqual(2, written.inTangent);
            Assert.AreEqual(3, written.outTangent);
            Assert.AreEqual(.2f, written.inWeight, .0001f);
            Assert.AreEqual(.3f, written.outWeight, .0001f);
            Assert.AreEqual(WeightedMode.Both, written.weightedMode);
            Assert.AreEqual(7, AnimationUtility.GetEditorCurve(clip, x).keys[0].value);
            Assert.AreEqual(42, AnimationUtility.GetEditorCurve(clip, y).keys[0].value);
            byte[] beforeUndo = File.ReadAllBytes(clipPath);
            Undo.PerformUndo();
            Assert.AreEqual(1, AnimationUtility.GetEditorCurve(clip, x).keys[0].value);
            var current = Curves();
            string yid = Binding(y.propertyName).Value<string>("binding_id");
            var delete = new JObject { ["binding_id"] = yid, ["expected_revision"] = current["revision"] };
            var response = Send("clip_delete_curve", delete, clipPath);
            bool fileChanged = !beforeUndo.SequenceEqual(File.ReadAllBytes(clipPath));
            bool dirty = EditorUtility.IsDirty(clip);
            string copy = folder + "/AfterUndo.asset";
            File.Copy(clipPath, copy);
            AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport);
            var saved = AssetDatabase.LoadAllAssetsAtPath(copy).OfType<AnimationClip>().Single(c => Id(c) == localId);
            float savedX = AnimationUtility.GetEditorCurve(saved, x).keys[0].value;
            bool savedY = AnimationUtility.GetEditorCurve(saved, y) != null;
            TestContext.WriteLine($"deleteAfterUndo={response} fileChanged={fileChanged} dirty={dirty} savedX={savedX} savedY={savedY}");
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("unsaved edits", response.ToString());
            Assert.IsFalse(fileChanged);
            Assert.IsTrue(dirty);
            Assert.AreEqual(7, savedX);
            Assert.IsTrue(savedY);
            Assert.AreEqual(1, AnimationUtility.GetEditorCurve(clip, x).keys[0].value);
            Assert.AreEqual(42, AnimationUtility.GetEditorCurve(clip, y).keys[0].value);

            AssetDatabase.SaveAssetIfDirty(clip);
            delete["expected_revision"] = Curves()["revision"];
            Data(Send("clip_delete_curve", delete, clipPath));
            Assert.IsNull(AnimationUtility.GetEditorCurve(clip, y));
            Assert.IsNotNull(AnimationUtility.GetEditorCurve(clip, x));
            Undo.PerformUndo();
            AssetDatabase.SaveAssets();
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(clipPath));
            CollectionAssert.Contains(AssetDatabase.LoadAllAssetsAtPath(clipPath).Select(Id).ToArray(), localId);
            CollectionAssert.Contains(AssetDatabase.LoadAllAssetsAtPath(clipPath).Select(Id).ToArray(), subId);
        }

        [Test]
        public void ObjectReferenceCurve_ReadReplaceDelete_SurvivesImportAndPreservesUnrelatedReferences()
        {
            var texture = new Texture2D(2, 2);
            string path = folder + "/Sprites.asset";
            AssetDatabase.CreateAsset(texture, path);
            var a = Sprite.Create(texture, new Rect(0, 0, 1, 1), Vector2.zero);
            a.name = "A";
            AssetDatabase.AddObjectToAsset(a, path);
            var b = Sprite.Create(texture, new Rect(1, 0, 1, 1), Vector2.zero);
            b.name = "B";
            AssetDatabase.AddObjectToAsset(b, path);
            AnimationUtility.SetObjectReferenceCurve(
                clip,
                sprites,
                new[]
                {
                    new ObjectReferenceKeyframe { time = 0, value = a },
                    new ObjectReferenceKeyframe { time = 1, value = b },
                }
            );
            AssetDatabase.SaveAssets();
            string id = Binding("m_Sprite").Value<string>("binding_id");
            var read = Read(id);
            Assert.AreEqual(Id(a), read["keys"][0]["value"].Value<string>("file_id"));
            var replacement = (JArray)read["keys"].DeepClone();
            replacement[0]["value"] = replacement[1]["value"].DeepClone();
            Data(Replace(id, read.Value<string>("revision"), replacement));
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate);
            var loaded = AssetDatabase.LoadAllAssetsAtPath(clipPath).OfType<AnimationClip>().Single(c => c.name == "Clip");
            Assert.AreEqual(Id(b), Id(AnimationUtility.GetObjectReferenceCurve(loaded, sprites)[0].value));
            Assert.AreEqual(42, AnimationUtility.GetEditorCurve(loaded, y).keys[0].value);
            var current = Curves();
            Data(Send("clip_delete_curve", new JObject { ["binding_id"] = id, ["expected_revision"] = current["revision"] }, clipPath));
            Assert.IsFalse(
                AnimationUtility
                    .GetObjectReferenceCurveBindings(loaded)
                    .Any(binding => binding.path == sprites.path && binding.type == sprites.type && binding.propertyName == sprites.propertyName)
            );
            Assert.IsNotNull(AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Single(sprite => Id(sprite) == Id(a)));
        }

        [Test]
        public void StaleClipRevision_RefusesBeforeMutation()
        {
            var binding = Binding(x.propertyName);
            string revision = Curves().Value<string>("revision");
            AnimationUtility.SetEditorCurve(clip, y, new AnimationCurve(new Keyframe(0, 99)));
            Assert.IsFalse(
                Replace(binding.Value<string>("binding_id"), revision, new JArray(new JObject { ["time"] = 0, ["value"] = 8 })).Value<bool>("success")
            );
            Assert.AreEqual(1, AnimationUtility.GetEditorCurve(clip, x).keys[0].value);
            Assert.AreEqual(99, AnimationUtility.GetEditorCurve(clip, y).keys[0].value);
        }

        private AnimatorController Controller(
            out AnimatorState first,
            out AnimatorState second,
            out AnimatorState unrelated,
            out AnimatorStateTransition selected,
            out AnimatorStateTransition sibling
        )
        {
            var controller = AnimatorController.CreateAnimatorControllerAtPath(folder + "/Graph.controller");
            var root = controller.layers[0].stateMachine;
            var left = root.AddStateMachine("Left");
            var right = root.AddStateMachine("Right");
            first = left.AddState("Idle");
            second = left.AddState("Run");
            unrelated = right.AddState("Idle");
            right.AddState("Run");
            selected = first.AddTransition(second);
            selected.duration = .1f;
            sibling = first.AddTransition(second);
            sibling.duration = .2f;
            var other = unrelated.AddTransition(right.states.Single(s => s.state.name == "Run").state);
            other.duration = .3f;
            AssetDatabase.SaveAssets();
            return controller;
        }

        private JObject Graph(AnimatorController controller) =>
            Data(Send("controller_get_graph", new JObject { ["page_size"] = 100 }, controllerPath: AssetDatabase.GetAssetPath(controller)));

        [TestCase(false, false, "none")]
        [TestCase(false, true, "none")]
        [TestCase(true, false, "none")]
        [TestCase(true, true, "none")]
        [TestCase(false, false, "external")]
        [TestCase(false, false, "embedded")]
        [TestCase(true, false, "dirty")]
        public void DetachedBlendGraphsPreserveOnlyReferencedChildren(bool replace, bool shared, string consumer)
        {
            var controller = Controller(out var first, out _, out _, out _, out _);
            var machine = controller.layers[0].stateMachine;
            var selected = machine.AddState("Disposable");
            var root = new BlendTree { name = "OwnedRoot", hideFlags = HideFlags.HideInHierarchy };
            var child = new BlendTree { name = "OwnedChild", hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(root, controller);
            AssetDatabase.AddObjectToAsset(child, controller);
            root.AddChild(child);
            selected.motion = root;
            if (shared)
                first.motion = child;
            string referencePath = folder + "/Reference.asset";
            bool external = consumer == "external";
            VerificationAsset holder = null;
            if (consumer != "none")
            {
                holder = ScriptableObject.CreateInstance<VerificationAsset>();
                if (consumer == "embedded")
                    AssetDatabase.AddObjectToAsset(holder, controller);
                else
                    AssetDatabase.CreateAsset(holder, referencePath);
                if (consumer != "dirty")
                    holder.reference = external ? root : child;
                EditorUtility.SetDirty(holder);
            }
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
            if (consumer == "dirty")
            {
                holder.reference = child;
                EditorUtility.SetDirty(holder);
            }
            string childId = Id(child);
            string path = AssetDatabase.GetAssetPath(controller);
            string[] Trees() => AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Select(t => t.name).OrderBy(n => n).ToArray();
            var original = Trees();
            Assert.AreEqual(2, original.Length);
            string[] retained =
                external ? original
                : shared || holder != null ? new[] { "OwnedChild" }
                : Array.Empty<string>();
            var request = new JObject { ["state_id"] = Id(selected), ["expected_revision"] = Graph(controller)["revision"] };
            if (replace)
                request["changes"] = new JObject { ["motion"] = JValue.CreateNull() };
            var response = Send(replace ? "controller_modify_state" : "controller_delete_state", request, controllerPath: path);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(retained, Trees());
            if (consumer == "dirty")
            {
                Assert.AreSame(child, holder.reference);
                Assert.IsTrue(EditorUtility.IsDirty(holder));
            }
            Undo.PerformUndo();
            CollectionAssert.AreEqual(original, Trees());
            var restored = (BlendTree)machine.states.Single(s => s.state.name == "Disposable").state.motion;
            Assert.AreEqual("OwnedChild", restored.children.Single().motion.name);
            Undo.PerformRedo();
            AssetDatabase.SaveAssetIfDirty(controller);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            CollectionAssert.AreEqual(retained, Trees());
            if (consumer == "embedded")
            {
                var reopened = AssetDatabase.LoadAllAssetsAtPath(path).OfType<VerificationAsset>().Single();
                Assert.AreEqual(childId, Id(reopened.reference));
            }
            if (external)
            {
                AssetDatabase.ImportAsset(referencePath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                Assert.AreEqual("OwnedRoot", AssetDatabase.LoadAssetAtPath<VerificationAsset>(referencePath).reference.name);
            }
        }

        [TestCase("state")]
        [TestCase("transition")]
        public void DeleteRefusesSerializedGraphPeer(string kind)
        {
            var controller = Controller(out _, out _, out _, out var transition, out _);
            var machine = controller.layers[0].stateMachine;
            machine.AddState("Default");
            var state = machine.AddState("Referenced");
            string path = AssetDatabase.GetAssetPath(controller);
            string other = folder + "/GraphPeer.asset";
            var peer = ScriptableObject.CreateInstance<VerificationAsset>();
            peer.reference = kind == "state" ? (UnityEngine.Object)state : transition;
            AssetDatabase.CreateAsset(peer, other);
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
            string expected = Id(peer.reference);
            UnityEngine.Resources.UnloadAsset(peer);
            string revision = (string)Graph(controller)["revision"];
            var response = Send("controller_delete_" + kind, new JObject { [kind + "_id"] = expected, ["expected_revision"] = revision }, controllerPath: path);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("referenced", response.ToString());
            Assert.AreEqual(revision, (string)Graph(controller)["revision"]);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            AssetDatabase.ImportAsset(other, ImportAssetOptions.ForceSynchronousImport);
            Assert.AreEqual(expected, Id(AssetDatabase.LoadAssetAtPath<VerificationAsset>(other).reference));
            Assert.AreEqual(revision, (string)Graph(AssetDatabase.LoadAssetAtPath<AnimatorController>(path))["revision"]);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DeleteAndUndoOnlyRemoveAnUnsharedOwnedTree(bool shared)
        {
            var controller = Controller(out var first, out _, out _, out _, out _);
            var machine = controller.layers[0].stateMachine;
            var selected = machine.AddState("Disposable");
            var tree = new BlendTree { name = "OwnedTree", hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(tree, controller);
            selected.motion = tree;
            if (shared)
                first.motion = tree;
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
            string path = AssetDatabase.GetAssetPath(controller);
            int TreeCount() => AssetDatabase.LoadAllAssetsAtPath(path).OfType<BlendTree>().Count(t => t.name == "OwnedTree");
            Assert.AreEqual(1, TreeCount());
            Undo.IncrementCurrentGroup();
            var response = Send(
                "controller_delete_state",
                new JObject { ["state_id"] = Id(selected), ["expected_revision"] = Graph(controller)["revision"] },
                controllerPath: path
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(shared ? 1 : 0, TreeCount());
            Undo.PerformUndo();
            Assert.AreEqual(1, TreeCount());
            Assert.IsInstanceOf<BlendTree>(machine.states.Single(item => item.state.name == "Disposable").state.motion);
            Undo.PerformRedo();
            AssetDatabase.SaveAssetIfDirty(controller);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            Assert.AreEqual(shared ? 1 : 0, TreeCount());
        }

        [Test]
        public void NativeGraphAssets_ReturnCompleteRetainedFields()
        {
            AnimatorController controller = Controller(out AnimatorState state, out _, out _, out AnimatorStateTransition transition, out _);
            string path = AssetDatabase.GetAssetPath(controller);
            var tree = new BlendTree { blendParameter = "Speed" };
            AssetDatabase.AddObjectToAsset(tree, controller);
            AssetDatabase.SaveAssetIfDirty(controller);
            foreach (
                var request in new[]
                {
                    (asset: (UnityEngine.Object)controller, field: "m_AnimatorParameters"),
                    (asset: (UnityEngine.Object)state, field: "m_Speed"),
                    (asset: (UnityEngine.Object)transition, field: "m_TransitionDuration"),
                    (asset: (UnityEngine.Object)tree, field: "m_BlendParameter"),
                }
            )
            {
                JObject report = AnimationObservation.Object(request.asset, path, request.field);
                Assert.AreEqual("passed", report.Value<string>("status"), report.ToString());
                Assert.IsTrue(report.Value<bool>("complete"));
                Assert.AreEqual("available", report["observed_values"][0].Value<string>("value_status"));
            }
            Assert.AreEqual(state.speed, AnimationObservation.Object(state, path, "m_Speed")["observed_values"][0]["value"].Value<float>());
            Assert.AreEqual(
                transition.duration,
                AnimationObservation.Object(transition, path, "m_TransitionDuration")["observed_values"][0]["value"].Value<float>()
            );
            Assert.AreEqual("Speed", AnimationObservation.Object(tree, path, "m_BlendParameter")["observed_values"][0]["value"].Value<string>());
        }

        [Test]
        public void ControllerConcatenatedPagesMatchCompleteNestedGraph()
        {
            var controller = Controller(out _, out _, out _, out _, out _);
            var complete = Graph(controller);
            var joined = new JArray();
            string path = AssetDatabase.GetAssetPath(controller);
            for (int offset = 0; offset < complete.Value<int>("total"); offset += 2)
            {
                var page = Data(
                    Send(
                        "controller_get_graph",
                        new JObject
                        {
                            ["offset"] = offset,
                            ["page_size"] = 2,
                            ["expected_revision"] = complete["revision"],
                        },
                        controllerPath: path
                    )
                );
                foreach (var row in page["entries"])
                    joined.Add(row.DeepClone());
            }
            Assert.IsTrue(JToken.DeepEquals(complete["entries"], joined), "Every nested state, transition detail and ordering survives concatenation.");
            Assert.IsFalse(
                Send(
                        "controller_get_graph",
                        new JObject { ["offset"] = complete.Value<int>("total") + 1, ["expected_revision"] = complete["revision"] },
                        controllerPath: path
                    )
                    .Value<bool>("success")
            );
        }

        [Test]
        public void ExactNestedTransitionModifyDeleteAndUndo_PreservesSimilarlyNamedGraph()
        {
            var controller = Controller(out var first, out var second, out var other, out var selected, out var sibling);
            string selectedId = Id(selected);
            string siblingId = Id(sibling);
            var graph = Graph(controller);
            Assert.IsTrue(((JArray)graph["entries"]).Any(row => row.Value<string>("id") == selectedId && row.Value<string>("source_id") == Id(first)));
            Data(
                Send(
                    "controller_modify_transition",
                    new JObject
                    {
                        ["transition_id"] = selectedId,
                        ["expected_revision"] = graph["revision"],
                        ["changes"] = new JObject { ["duration"] = .75f },
                    },
                    controllerPath: AssetDatabase.GetAssetPath(controller)
                )
            );
            Assert.AreEqual(.75f, selected.duration);
            Assert.AreEqual(.2f, sibling.duration);
            Assert.AreEqual(.3f, other.transitions[0].duration);
            UndoModificationThenDelete(controller, selected, .75f, .1f, t => t.duration);
            CollectionAssert.AreEqual(new[] { siblingId }, first.transitions.Select(Id).ToArray());
            Assert.AreEqual(1, other.transitions.Length);
            Undo.PerformUndo();
            Assert.IsTrue(first.transitions.Any(t => Id(t) == selectedId));
            Assert.AreEqual(2, first.transitions.Length);
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(controller)))
                Undo.ClearUndo(asset);
        }

        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void RejectedGraphRevisionAndNestedMotionAliasesLeaveControllerUntouched(bool revisionConflict, bool freshFirst)
        {
            var controller = Controller(out var state, out _, out _, out _, out _);
            string path = AssetDatabase.GetAssetPath(controller);
            string revision = (string)Graph(controller)["revision"];
            string clipId = Id(clip);
            var motion = new JObject { ["guid"] = AssetDatabase.AssetPathToGUID(clipPath) };
            var props = new JObject
            {
                ["state_id"] = Id(state),
                ["changes"] = new JObject { ["motion"] = motion },
            };
            if (revisionConflict)
            {
                motion["file_id"] = clipId;
                props["expected_revision"] = freshFirst ? revision : "stale";
                props["expectedRevision"] = freshFirst ? "stale" : revision;
            }
            else
            {
                props["expected_revision"] = revision;
                motion["file_id"] = freshFirst ? clipId : "999";
                motion["fileId"] = freshFirst ? "999" : clipId;
            }
            var bytes = File.ReadAllBytes(path);
            var originalMotion = state.motion;
            bool dirty = EditorUtility.IsDirty(controller);
            int undoGroup = Undo.GetCurrentGroup();
            var reply = Send("controller_modify_state", props, controllerPath: path);
            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
            StringAssert.Contains("onflicting", reply.ToString());
            Assert.AreSame(originalMotion, state.motion);
            Assert.AreEqual(dirty, EditorUtility.IsDirty(controller));
            Assert.AreEqual(undoGroup, Undo.GetCurrentGroup());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }

        [Test]
        public void NestedStateModifyAndUnreferencedDelete_UsesStableIdentityAndUndo()
        {
            var controller = Controller(out var first, out var second, out var other, out var selected, out var sibling);
            var machine = controller.layers[0].stateMachine.stateMachines.Single(m => m.stateMachine.name == "Right").stateMachine;
            var state = machine.AddState("Unused");
            AssetDatabase.SaveAssets();
            string id = Id(state);
            Data(
                Send(
                    "controller_modify_state",
                    new JObject
                    {
                        ["state_id"] = id,
                        ["expected_revision"] = Graph(controller)["revision"],
                        ["changes"] = new JObject { ["speed"] = 2 },
                    },
                    controllerPath: AssetDatabase.GetAssetPath(controller)
                )
            );
            Assert.AreEqual(2, state.speed);
            Assert.AreEqual(1, first.speed);
            UndoModificationThenDelete(controller, state, 2f, 1f, s => s.speed);
            Assert.IsFalse(machine.states.Any(s => Id(s.state) == id));
            Assert.AreEqual(2, first.transitions.Length);
            Undo.PerformUndo();
            Assert.IsTrue(machine.states.Any(s => Id(s.state) == id));
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(AssetDatabase.GetAssetPath(controller)))
                Undo.ClearUndo(asset);
        }

        private void UndoModificationThenDelete<T>(AnimatorController controller, T selected, float originalOnDisk, float afterUndo, Func<T, float> value)
            where T : UnityEngine.Object
        {
            string path = AssetDatabase.GetAssetPath(controller);
            string id = Id(selected);
            string kind = selected is AnimatorState ? "state" : "transition";
            var bytes = File.ReadAllBytes(path);
            Undo.PerformUndo();
            Assert.AreEqual(afterUndo, value(selected));

            JObject Delete() =>
                Send(
                    "controller_delete_" + kind,
                    new JObject { [kind + "_id"] = id, ["expected_revision"] = Graph(controller)["revision"] },
                    controllerPath: path
                );
            var response = Delete();
            bool changed = !bytes.SequenceEqual(File.ReadAllBytes(path));
            bool dirty = AssetDatabase.LoadAllAssetsAtPath(path).Any(EditorUtility.IsDirty);
            string copy = folder + "/AfterGraphUndo.controller";
            File.Copy(path, copy);
            AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport);
            var disk = AssetDatabase.LoadAllAssetsAtPath(copy).OfType<T>().SingleOrDefault(asset => Id(asset) == id);
            float? saved = disk != null ? value(disk) : (float?)null;
            TestContext.WriteLine($"deleteAfterUndo={response} changed={changed} dirty={dirty} saved={saved}");
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("unsaved edits", response.ToString());
            Assert.IsFalse(changed);
            Assert.IsTrue(dirty);
            Assert.AreEqual(originalOnDisk, saved);
            Assert.AreEqual(afterUndo, value(selected));
            AssetDatabase.SaveAssetIfDirty(selected);
            Data(Delete());
        }

        [Test]
        public void AmbiguousNamesAndUnsavedControllerDrift_RefuseWithoutChangingGraph()
        {
            var controller = Controller(out var first, out var second, out var other, out var selected, out var sibling);
            string path = AssetDatabase.GetAssetPath(controller);
            var graph = Graph(controller);
            other.speed = 3;
            JObject rejected = Send(
                "controller_modify_transition",
                new JObject
                {
                    ["transition_id"] = Id(selected),
                    ["expected_revision"] = graph["revision"],
                    ["changes"] = new JObject { ["duration"] = .9f },
                },
                controllerPath: path
            );
            Assert.IsFalse(rejected.Value<bool>("success"));
            Assert.AreEqual(.1f, selected.duration);
            Assert.AreEqual(3, other.speed);
            rejected = Send(
                "controller_delete_transition",
                new JObject
                {
                    ["from_state"] = "Idle",
                    ["to_state"] = "Run",
                    ["expected_revision"] = Graph(controller)["revision"],
                },
                controllerPath: path
            );
            Assert.IsFalse(rejected.Value<bool>("success"));
            Assert.AreEqual(2, first.transitions.Length);
        }

        [Test]
        public void InvalidLateObjectReference_RejectsEntireReplacementBeforeUndo()
        {
            var texture = new Texture2D(2, 2);
            string path = folder + "/ObjectRefs.asset";
            AssetDatabase.CreateAsset(texture, path);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 1, 1), Vector2.zero);
            AssetDatabase.AddObjectToAsset(sprite, path);
            AnimationUtility.SetObjectReferenceCurve(
                clip,
                sprites,
                new[]
                {
                    new ObjectReferenceKeyframe { time = 0, value = sprite },
                }
            );
            AssetDatabase.SaveAssets();
            string id = Binding("m_Sprite").Value<string>("binding_id");
            JObject read = Read(id);
            int undo = Undo.GetCurrentGroup();
            var keys = new JArray(
                ((JArray)read["keys"])[0].DeepClone(),
                new JObject
                {
                    ["time"] = 1,
                    ["value"] = new JObject { ["guid"] = AssetDatabase.AssetPathToGUID(path), ["file_id"] = "9223372036854775807" },
                }
            );
            JObject rejected = Replace(id, read.Value<string>("revision"), keys);
            Assert.IsFalse(rejected.Value<bool>("success"));
            Assert.AreEqual(undo, Undo.GetCurrentGroup());
            Assert.AreEqual(1, AnimationUtility.GetObjectReferenceCurve(clip, sprites).Length);
            Assert.AreEqual(Id(sprite), Id(AnimationUtility.GetObjectReferenceCurve(clip, sprites)[0].value));
        }

        [Test]
        public void AssignmentAndInfoSelectTheSameClipBeforeLegacyConversion()
        {
            var second = new AnimationClip { name = "Second" };
            AssetDatabase.AddObjectToAsset(second, clipPath);
            AssetDatabase.SaveAssets();
            string secondId = Id(second);
            string mainId = Id(clip);
            var target = new GameObject("AssignSelected_" + Guid.NewGuid().ToString("N"));
            try
            {
                var properties = new JObject { ["target"] = target.name, ["search_method"] = "by_name" };
                byte[] before = File.ReadAllBytes(clipPath);
                foreach (string selector in new[] { null, "9223372036854775807" })
                {
                    if (selector != null)
                        properties["clip_file_id"] = selector;
                    foreach (string action in new[] { "clip_get_info", "clip_assign" })
                    {
                        var rejected = Send(action, properties, clipPath);
                        Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
                        StringAssert.Contains("clip_file_id", rejected.ToString());
                    }
                    Assert.IsNull(target.GetComponent<UnityEngine.Animation>());
                    Assert.IsFalse(clip.legacy);
                    Assert.IsFalse(second.legacy);
                    CollectionAssert.AreEqual(before, File.ReadAllBytes(clipPath));
                }
                properties["clip_file_id"] = secondId;
                var info = Data(Send("clip_get_info", properties, clipPath));
                Assert.AreEqual(secondId, info.Value<string>("clip_file_id"));
                Assert.AreEqual(second.name, info.Value<string>("name"));
                var file = new FileInfo(clipPath);
                var attributes = file.Attributes;
                try
                {
                    file.IsReadOnly = true;
                    var rejected = Send("clip_assign", properties, clipPath);
                    Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
                    StringAssert.Contains("read-only", rejected.ToString());
                    Assert.IsNull(target.GetComponent<UnityEngine.Animation>());
                    Assert.IsFalse(second.legacy);
                    CollectionAssert.AreEqual(before, File.ReadAllBytes(clipPath));
                }
                finally
                {
                    file.Attributes = attributes;
                }
                Data(Send("clip_assign", properties, clipPath));
                string prefab = folder + "/Assignment.prefab";
                PrefabUtility.SaveAsPrefabAsset(target, prefab);
                AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate);
                AssetDatabase.ImportAsset(prefab, ImportAssetOptions.ForceUpdate);
                var assigned = AssetDatabase.LoadAssetAtPath<GameObject>(prefab).GetComponent<UnityEngine.Animation>().clip;
                Assert.AreEqual(secondId, Id(assigned));
                Assert.IsTrue(assigned.legacy);
                Assert.IsFalse(AssetDatabase.LoadAllAssetsAtPath(clipPath).OfType<AnimationClip>().Single(item => Id(item) == mainId).legacy);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(target);
            }
        }

        [Test]
        public void ControllerMotionsSelectAnExactReadOnlyClipAcrossReimport()
        {
            var second = new AnimationClip { name = "Second" };
            AssetDatabase.AddObjectToAsset(second, clipPath);
            string path = folder + "/Motions.controller";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            AssetDatabase.SaveAssets();
            Data(Send("controller_create_blend_tree_1d", new JObject { ["state_name"] = "Tree", ["blend_parameter"] = "Speed" }, controllerPath: path));
            string secondId = Id(second);
            var file = new FileInfo(clipPath);
            var attributes = file.Attributes;
            try
            {
                file.IsReadOnly = true;
                foreach (string action in new[] { "controller_add_state", "controller_add_blend_tree_child" })
                {
                    string stateName = action == "controller_add_state" ? "State" : "Tree";
                    var properties = new JObject { ["state_name"] = stateName };
                    if (action == "controller_add_blend_tree_child")
                        properties["threshold"] = 1;
                    var before = File.ReadAllBytes(path);
                    foreach (string selector in new[] { null, "9223372036854775807" })
                    {
                        if (selector != null)
                            properties["clip_file_id"] = selector;
                        var rejected = Send(action, properties, clipPath, path);
                        Assert.IsFalse(rejected.Value<bool>("success"), rejected.ToString());
                        StringAssert.Contains("clip_file_id", rejected.ToString());
                        CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
                    }
                    properties["clip_file_id"] = secondId;
                    Assert.IsFalse(Send(action, properties, controllerPath: path).Value<bool>("success"));
                    Data(Send(action, properties, clipPath, path));
                }
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
                var states = controller.layers[0].stateMachine.states;
                Assert.AreEqual(secondId, Id(states.Single(s => s.state.name == "State").state.motion));
                var tree = (BlendTree)states.Single(s => s.state.name == "Tree").state.motion;
                Assert.AreEqual(secondId, Id(tree.children.Single().motion));
            }
            finally
            {
                file.Attributes = attributes;
            }
        }

        [Test]
        public void ExactClipWrites_EditOnlySelectedClipAcrossReimports()
        {
            string mainId = Id(clip);
            var subclip = new AnimationClip { name = "Second" };
            AssetDatabase.AddObjectToAsset(subclip, clipPath);
            AssetDatabase.SaveAssets();
            string id = Id(subclip);
            string original = EditorJsonUtility.ToJson(clip);

            Data(
                Send(
                    "clip_set_curve",
                    new JObject
                    {
                        ["clip_file_id"] = id,
                        ["property_path"] = x.propertyName,
                        ["keys"] = new JArray { new JArray(0, 7) },
                    },
                    clipPath
                )
            );
            Data(
                Send(
                    "clip_add_curve",
                    new JObject
                    {
                        ["clip_file_id"] = id,
                        ["property_path"] = x.propertyName,
                        ["keys"] = new JArray { new JArray(1, 8) },
                    },
                    clipPath
                )
            );
            Data(
                Send(
                    "clip_set_vector_curve",
                    new JObject
                    {
                        ["clip_file_id"] = id,
                        ["property"] = "m_LocalScale",
                        ["keys"] = new JArray(new JObject { ["time"] = 0, ["value"] = new JArray(3, 4, 5) }),
                    },
                    clipPath
                )
            );
            Data(Send("clip_add_event", new JObject { ["clip_file_id"] = id, ["function_name"] = "SecondOnly" }, clipPath));

            AnimationClip Load(string fileId) => AssetDatabase.LoadAllAssetsAtPath(clipPath).OfType<AnimationClip>().Single(item => Id(item) == fileId);
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate);
            subclip = Load(id);
            CollectionAssert.AreEqual(new[] { 7f, 8f }, AnimationUtility.GetEditorCurve(subclip, x).keys.Select(key => key.value));
            for (int axis = 0; axis < 3; axis++)
            {
                var binding = EditorCurveBinding.FloatCurve("", typeof(Transform), "m_LocalScale." + "xyz"[axis]);
                Assert.AreEqual(3f + axis, AnimationUtility.GetEditorCurve(subclip, binding).keys[0].value);
            }
            Assert.AreEqual("SecondOnly", AnimationUtility.GetAnimationEvents(subclip).Single().functionName);
            Assert.AreEqual(original, EditorJsonUtility.ToJson(Load(mainId)));
            Data(Send("clip_remove_event", new JObject { ["clip_file_id"] = id, ["event_index"] = 0 }, clipPath));
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate);
            Assert.IsEmpty(AnimationUtility.GetAnimationEvents(Load(id)));
            Assert.AreEqual(original, EditorJsonUtility.ToJson(Load(mainId)));
        }

        [TestCase(null)]
        [TestCase("9223372036854775807")]
        public void ClipWriteSelector_RejectsAmbiguousOrStaleWithoutSaving(string id)
        {
            var second = new AnimationClip { name = "Second" };
            AssetDatabase.AddObjectToAsset(second, clipPath);
            AssetDatabase.SaveAssets();
            var bytes = File.ReadAllBytes(clipPath);
            var parameters = new JObject { ["function_name"] = "Wrong" };
            if (id != null)
                parameters["clip_file_id"] = id;
            JObject result = Send("clip_add_event", parameters, clipPath);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("clip_file_id", result.Value<string>("error"));
            Assert.IsEmpty(AnimationUtility.GetAnimationEvents(clip));
            Assert.IsEmpty(AnimationUtility.GetAnimationEvents(second));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(clipPath));
        }

        [Test]
        [Combinatorial]
        public void ClipWriteSelector_ConflictingAliasesDoNotMutateEitherClip(
            [Values("clip_add_event", "clip_set_curve")] string action,
            [Values(false, true)] bool staleFirst,
            [Values(false, true)] bool splitLayers
        )
        {
            var second = new AnimationClip { name = "Second" };
            AssetDatabase.AddObjectToAsset(second, clipPath);
            AssetDatabase.SaveAssets();
            string mainBefore = EditorJsonUtility.ToJson(clip);
            string secondBefore = EditorJsonUtility.ToJson(second);
            byte[] bytes = File.ReadAllBytes(clipPath);
            var properties = new JObject
            {
                ["function_name"] = "Wrong",
                ["property_path"] = x.propertyName,
                ["keys"] = new JArray { new JArray(0, 99) },
            };
            string valid = Id(second);
            const string stale = "9223372036854775807";
            properties["clip_file_id"] = staleFirst ? stale : valid;
            var request = new JObject
            {
                ["action"] = action,
                ["clip_path"] = clipPath,
                ["properties"] = properties,
            };
            (splitLayers ? request : properties)["clipFileId"] = staleFirst ? valid : stale;
            JObject result = JObject.FromObject(ManageAnimation.HandleCommand(request));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("Conflicting aliases for clip_file_id", result.Value<string>("error"));
            Assert.AreEqual(mainBefore, EditorJsonUtility.ToJson(clip));
            Assert.AreEqual(secondBefore, EditorJsonUtility.ToJson(second));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(clipPath));
        }

        [Test]
        public void ClipWriteSelector_EqualAliasesMustAlsoAgreeOnEventName()
        {
            string id = Id(clip);
            var request = new JObject
            {
                ["action"] = "clip_add_event",
                ["clip_path"] = clipPath,
                ["clipFileId"] = id,
                ["functionName"] = "TopLevel",
                ["properties"] = new JObject { ["clip_file_id"] = id, ["function_name"] = "Nested" },
            };
            var conflict = JObject.FromObject(ManageAnimation.HandleCommand(request));
            Assert.IsFalse(conflict.Value<bool>("success"));
            StringAssert.Contains("Conflicting aliases for functionName", conflict.Value<string>("error"));
            Assert.IsEmpty(AnimationUtility.GetAnimationEvents(clip));
            request["properties"]["function_name"] = "TopLevel";
            Data(JObject.FromObject(ManageAnimation.HandleCommand(request)));
            Assert.AreEqual("TopLevel", AnimationUtility.GetAnimationEvents(clip).Single().functionName);
        }

        [Test]
        public void ClipWriteSelector_RejectsReadOnlyNativeFile()
        {
            var file = new FileInfo(clipPath);
            var attributes = file.Attributes;
            byte[] bytes = File.ReadAllBytes(clipPath);
            try
            {
                file.IsReadOnly = true;
                JObject result = Send("clip_add_event", new JObject { ["clip_file_id"] = Id(clip), ["function_name"] = "Wrong" }, clipPath);
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                StringAssert.Contains("read-only", result.Value<string>("error"));
                Assert.IsEmpty(AnimationUtility.GetAnimationEvents(clip));
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(clipPath));
            }
            finally
            {
                file.Attributes = attributes;
            }
        }

        [Test]
        public void ExactClipSubassetSelection_ModifiesOnlySelectedClipAndRetainsMotionReference()
        {
            var subclip = new AnimationClip { name = "SelectedSubclip" };
            AssetDatabase.AddObjectToAsset(subclip, clipPath);
            AnimationUtility.SetEditorCurve(subclip, x, new AnimationCurve(new Keyframe(0, 5)));
            var controller = AnimatorController.CreateAnimatorControllerAtPath(folder + "/Refs.controller");
            var state = controller.layers[0].stateMachine.AddState("UsesSubclip");
            state.motion = subclip;
            AssetDatabase.SaveAssets();
            string id = Id(subclip);
            string guid = AssetDatabase.AssetPathToGUID(clipPath);
            var rows = Data(Send("clip_get_curves", new JObject { ["clip_file_id"] = id }, clipPath));
            string binding = rows["curves"][0].Value<string>("binding_id");
            Data(
                Send(
                    "clip_replace_curve",
                    new JObject
                    {
                        ["clip_file_id"] = id,
                        ["binding_id"] = binding,
                        ["expected_revision"] = rows["revision"],
                        ["keys"] = new JArray(new JObject { ["time"] = 0, ["value"] = 9 }),
                    },
                    clipPath
                )
            );
            AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceUpdate);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(clipPath));
            Assert.AreEqual(id, Id(state.motion));
            var selectedClip = AssetDatabase.LoadAllAssetsAtPath(clipPath).OfType<AnimationClip>().Single(candidate => Id(candidate) == id);
            Assert.AreEqual(9, AnimationUtility.GetEditorCurve(selectedClip, x).keys[0].value);
            Assert.AreEqual(1, AnimationUtility.GetEditorCurve(clip, x).keys[0].value);
        }
    }
}
