using System;
using System.IO;
using System.Linq;
using System.Text;
using MCPForUnity.Editor.Services.ScriptQuality;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;

namespace MCPForUnityTests.Editor.Tools
{
    public class SerializedScriptImpactTests
    {
        private const string GuidValue = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        private static JArray Members =>
            JArray.Parse(
                "[{\"name\":\"count\",\"kind\":\"field\",\"container\":\"global::C\"},{\"name\":\"Click\",\"kind\":\"method\",\"container\":\"global::C\"}]"
            );
        private const string Text =
            "%YAML 1.1\n--- !u!114 &42\nMonoBehaviour:\n  m_Script: {fileID: 11500000, guid: "
            + GuidValue
            + ", type: 3}\n  count: 2\n  clicked:\n    m_PersistentCalls:\n      m_Calls:\n      - m_Target: {fileID: 42}\n        m_MethodName: Click\n";

        [TestCase("absent")]
        [TestCase("present")]
        [TestCase("indeterminate")]
        public void BaselineIdentityChecksActualAbsenceAndRetainsDeletedScriptReferences(string state)
        {
            string stem = "MCPDeletedImpact_" + Guid.NewGuid().ToString("N");
            string script = "Assets/" + stem + ".cs",
                asset = "Assets/" + stem + ".prefab";
            string scriptDisk = Path.Combine(Application.dataPath, stem + ".cs"),
                assetDisk = Path.Combine(Application.dataPath, stem + ".prefab");
            try
            {
                File.WriteAllText(assetDisk, Text);
                if (state == "present")
                    File.WriteAllText(scriptDisk, "class " + stem + " {}");
                if (state == "indeterminate")
                    File.WriteAllText(scriptDisk + ".meta", "guid: " + GuidValue);
                var request = new JObject
                {
                    ["action"] = "identity",
                    ["script_path"] = script,
                    ["script_guid"] = GuidValue,
                };
                var identity = JObject.FromObject(ManageScriptQuality.HandleCommand(request));
                Assert.That((bool)identity["success"], Is.True);
                Assert.That((string)identity["data"]["state"], Is.EqualTo(state));
                request["action"] = "impact";
                request["source_hash"] = new string('c', 64);
                request["expected_missing"] = true;
                request["assets"] = new JArray(asset);
                var members = Members;
                foreach (var member in members)
                    member["container"] = "global::" + stem;
                request["members"] = members;
                var result = JObject.FromObject(ManageScriptQuality.HandleCommand(request));
                Assert.That((bool)result["success"], Is.EqualTo(state == "absent"));
                if (state == "absent")
                {
                    Assert.That((string)result["data"]["source_state"], Is.EqualTo("absent"));
                    Assert.That(result["data"]["assets"][0]["members"].Count(), Is.EqualTo(2));
                    File.WriteAllText(scriptDisk, "class " + stem + " {}");
                    Assert.That((bool)JObject.FromObject(ManageScriptQuality.HandleCommand(request))["success"], Is.False);
                }
            }
            finally
            {
                foreach (string path in new[] { scriptDisk, scriptDisk + ".meta", assetDisk, assetDisk + ".meta" })
                    File.Delete(path);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OversizedInputPreservesAdjacentBackingFieldAndSetterEvidence(bool metadata)
        {
            string stem = "MCPBoundedImpact_" + Guid.NewGuid().ToString("N");
            string large = stem + ".asset",
                small = stem + ".prefab";
            string script = Path.Combine(Application.dataPath, stem + ".cs");
            string largeDisk = Path.Combine(Application.dataPath, large),
                smallDisk = Path.Combine(Application.dataPath, small);
            try
            {
                File.WriteAllText(largeDisk, Text);
                File.WriteAllBytes(metadata ? largeDisk + ".meta" : largeDisk, new byte[(metadata ? 65536 : 2 * 1024 * 1024) + 1]);
                File.WriteAllText(smallDisk, Text.Replace("count:", "<Health>k__BackingField:").Replace("Click", "set_Health"));
                var members = Members;
                members[0]["name"] = "<Health>k__BackingField";
                members[1]["name"] = "set_Health";
                foreach (var member in members)
                    member["container"] = "global::" + stem;
                var request = new JObject
                {
                    ["action"] = "impact",
                    ["script_path"] = "Assets/" + stem + ".cs",
                    ["script_guid"] = GuidValue,
                    ["expected_missing"] = true,
                    ["assets"] = new JArray("Assets/" + large, "Assets/" + small),
                    ["members"] = members,
                };
                var response = JObject.FromObject(ManageScriptQuality.HandleCommand(request));
                Assert.IsTrue((bool)response["success"], response.ToString());
                var rows = response["data"]["assets"];
                Assert.AreEqual("analysis_file_bytes_limit", (string)rows[0]["coverage_gaps"][0]);
                Assert.AreEqual(2, rows[1]["members"].Count());
                Assert.IsTrue(rows[1]["members"].All(row => (string)row["certainty"] == "confirmed_reference"));
                members[0]["kind"] = "method";
                Assert.IsFalse((bool)JObject.FromObject(ManageScriptQuality.HandleCommand(request))["success"]);
                members[0]["kind"] = "field";
                request["expected_missing"] = false;
                File.WriteAllBytes(script, new byte[2 * 1024 * 1024 + 1]);
                var refused = JObject.FromObject(ManageScriptQuality.HandleCommand(request));
                Assert.IsFalse((bool)refused["success"]);
                Assert.AreEqual("analysis_file_bytes_limit", (string)refused["data"]["reason"]);
            }
            finally
            {
                foreach (string path in new[] { largeDisk, smallDisk, script })
                {
                    File.Delete(path);
                    File.Delete(path + ".meta");
                }
            }
        }

        [TestCase(1)]
        [TestCase(5)]
        [TestCase(20)]
        public void LargeAssetFindsCallsForAnyMemberCount(int count)
        {
            var methods = new JArray(Members[1]);
            for (int i = 1; i < count; i++)
                methods.Add(
                    new JObject
                    {
                        ["kind"] = "method",
                        ["name"] = "Other" + i,
                        ["container"] = "global::C",
                    }
                );
            string text = Text + string.Concat(Enumerable.Repeat("  value: 0123456789\n", 50000));
            var result = SerializedScriptImpact.InspectText(text, GuidValue, "C", methods);
            Assert.AreEqual(1, result["members"].Count(), result.ToString());
            Assert.IsEmpty((JArray)result["coverage_gaps"]);
        }

        [Test]
        public void ExcessCallsKeepEarlierConfirmedObservations()
        {
            string text = Text + string.Concat(Enumerable.Repeat("      - m_Target: {fileID: 42}\n        m_MethodName: Click\n", 520));
            var result = SerializedScriptImpact.InspectText(text, GuidValue, "C", Members);
            Assert.AreEqual(512, result["members"].Count());
            Assert.IsTrue(result["members"].All(m => (string)m["certainty"] == "confirmed_reference"));
            CollectionAssert.Contains(result["coverage_gaps"].Values<string>().ToArray(), "impact_observation_limit");
        }

        [Test]
        public void TextEvidenceConfirmsFieldAndLocallyBoundPersistentCall()
        {
            var result = SerializedScriptImpact.InspectText(Text, GuidValue, "C", Members);
            Assert.That(((JArray)result["members"]).Count, Is.EqualTo(2));
            Assert.That(result["members"].All(m => (string)m["certainty"] == "confirmed_reference"), Is.True);
        }

        [Test]
        public void ReimportMigratesAliasedFieldButLeavesOldPersistentMethodUnbound()
        {
            string asset = "Assets/__McpRename_" + Guid.NewGuid().ToString("N") + ".prefab";
            string physical = Path.Combine(Path.GetDirectoryName(Application.dataPath), asset);
            var root = new GameObject("Counter");
            try
            {
                var component = root.AddComponent<SerializedRenameFixture>();
                component.newCount = 73;
                UnityEventTools.AddPersistentListener(component.clicked, component.RenamedClick);
                Assert.IsNotNull(PrefabUtility.SaveAsPrefabAsset(root, asset));
                string scriptGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(MonoScript.FromMonoBehaviour(component)));
                string saved = File.ReadAllText(physical);
                StringAssert.Contains("  newCount: 73", saved);
                StringAssert.Contains("m_MethodName: RenamedClick", saved);
                string original = saved.Replace("  newCount: 73", "  oldCount: 73").Replace("m_MethodName: RenamedClick", "m_MethodName: OldClick");
                File.WriteAllText(physical, original);
                AssetDatabase.ImportAsset(asset, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                var reopened = AssetDatabase.LoadAssetAtPath<GameObject>(asset).GetComponent<SerializedRenameFixture>();
                Assert.AreEqual(73, reopened.newCount);
                Assert.AreEqual(reopened, reopened.clicked.GetPersistentTarget(0));
                Assert.AreEqual("OldClick", reopened.clicked.GetPersistentMethodName(0));
                Assert.IsNull(UnityEventBase.GetValidMethodInfo(reopened, "OldClick", Type.EmptyTypes));
                Assert.IsNotNull(UnityEventBase.GetValidMethodInfo(reopened, "RenamedClick", Type.EmptyTypes));
                var members = new JArray();
                foreach (var pair in new[] { ("field", "oldCount"), ("method", "OldClick") })
                    members.Add(
                        new JObject
                        {
                            ["kind"] = pair.Item1,
                            ["name"] = pair.Item2,
                            ["container"] = "global::" + typeof(SerializedRenameFixture).FullName,
                        }
                    );
                var evidence = SerializedScriptImpact.InspectText(original, scriptGuid, nameof(SerializedRenameFixture), members);
                CollectionAssert.AreEquivalent(
                    new[] { "oldCount", "OldClick" },
                    evidence["members"].Where(row => (string)row["certainty"] == "confirmed_reference").Values<string>("name")
                );
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                AssetDatabase.DeleteAsset(asset);
            }
        }

        [Test]
        public void CrossFileOrMissingTargetsNeverConfirmAMethod()
        {
            foreach (string target in new[] { "{fileID: 99}", "{fileID: 42, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}" })
            {
                var result = SerializedScriptImpact.InspectText(Text.Replace("{fileID: 42}", target), GuidValue, "C", Members);
                Assert.That(result["members"].Any(m => (string)m["kind"] == "method" && (string)m["certainty"] == "confirmed_reference"), Is.False);
            }
        }

        [Test]
        public void DuplicateFileIdsCannotBindPersistentTargets()
        {
            var result = SerializedScriptImpact.InspectText(Text + "--- !u!1 &42\nGameObject:\n  m_Name: Duplicate\n", GuidValue, "C", Members);
            Assert.That(result["members"].Any(), Is.False);
            Assert.That(result["coverage_gaps"].Values<string>(), Does.Contain("ambiguous_file_id"));
        }

        [Test]
        public void BinaryMissingScriptAndAmbiguousYamlRetainCoverageGaps()
        {
            Assert.That(
                SerializedScriptImpact.InspectText("binary\0payload", GuidValue, "C", Members)["coverage_gaps"].Values<string>(),
                Does.Contain("binary_or_unsupported_serialization")
            );
            Assert.That(
                SerializedScriptImpact
                    .InspectText(Text.Replace("{fileID: 11500000, guid: " + GuidValue + ", type: 3}", "{fileID: 0}"), GuidValue, "C", Members)["coverage_gaps"]
                    .Values<string>(),
                Does.Contain("missing_script_reference")
            );
            var ambiguous = SerializedScriptImpact.InspectText(Text + "  text: |\n    m_MethodName: Click\n", GuidValue, "C", Members);
            Assert.That(ambiguous["members"].Any(), Is.False);
        }

        [Test]
        public void ImpactReadPreservesSceneStageAssetAndMetadataAndRefusesSourceDrift()
        {
            string stem = "MCPImpact_" + Guid.NewGuid().ToString("N");
            string script = "Assets/" + stem + ".cs",
                asset = "Assets/" + stem + ".prefab";
            string scriptDisk = Path.Combine(Application.dataPath, stem + ".cs"),
                assetDisk = Path.Combine(Application.dataPath, stem + ".prefab");
            string meta = "fileFormatVersion: 2\nguid: " + GuidValue + "\n";
            var scenes = EditorSceneManager.GetSceneManagerSetup();
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            try
            {
                File.WriteAllText(scriptDisk, "class " + stem + " {}", new UTF8Encoding(false));
                File.WriteAllText(scriptDisk + ".meta", meta);
                File.WriteAllText(assetDisk, Text);
                File.WriteAllText(assetDisk + ".meta", meta.Replace(GuidValue, new string('d', 32)));
                byte[] bytes = File.ReadAllBytes(assetDisk),
                    metadata = File.ReadAllBytes(assetDisk + ".meta");
                var selection = ScriptSelection.Resolve(new JObject { ["paths"] = new JArray(script) });
                var request = new JObject
                {
                    ["action"] = "impact",
                    ["script_path"] = script,
                    ["script_guid"] = GuidValue,
                    ["source_hash"] = selection.Files[0].Hash,
                    ["assets"] = new JArray(asset),
                    ["members"] = Members,
                };
                Assert.That((bool)JObject.FromObject(ManageScriptQuality.HandleCommand(request))["success"], Is.True);
                Assert.That(File.ReadAllBytes(assetDisk), Is.EqualTo(bytes));
                Assert.That(File.ReadAllBytes(assetDisk + ".meta"), Is.EqualTo(metadata));
                Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.SameAs(stage));
                Assert.That(EditorSceneManager.GetSceneManagerSetup().Select(s => s.path), Is.EqualTo(scenes.Select(s => s.path)));
                File.AppendAllText(scriptDisk, "\n// changed");
                Assert.That((bool)JObject.FromObject(ManageScriptQuality.HandleCommand(request))["success"], Is.False);
            }
            finally
            {
                foreach (string path in new[] { scriptDisk, scriptDisk + ".meta", assetDisk, assetDisk + ".meta" })
                    File.Delete(path);
            }
        }

        [Test]
        public void DenseImpactPageReturnsEvidenceForEveryRequestedAsset()
        {
            string stem = "MCPImpact_" + Guid.NewGuid().ToString("N");
            string script = "Assets/" + stem + ".cs";
            var assets = Enumerable.Range(0, 10).Select(i => "Assets/" + stem + i + ".prefab").ToArray();
            try
            {
                File.WriteAllText(script, "class " + stem + " {}");
                File.WriteAllText(script + ".meta", "fileFormatVersion: 2\nguid: " + GuidValue + "\n");
                string text = Text + string.Concat(Enumerable.Repeat("      - m_Target: {fileID: 42}\n        m_MethodName: Click\n", 520));
                foreach (string asset in assets)
                    File.WriteAllText(asset, text);
                var members = Members;
                foreach (var member in members)
                    member["container"] = "global::" + stem;
                var request = new JObject
                {
                    ["action"] = "impact",
                    ["script_path"] = script,
                    ["script_guid"] = GuidValue,
                    ["source_hash"] = ScriptSelection.Resolve(new JObject { ["paths"] = new JArray(script) }).Files.Single().Hash,
                    ["assets"] = new JArray(assets),
                    ["members"] = members,
                };
                var response = JObject.FromObject(ManageScriptQuality.HandleCommand(request));
                Assert.IsTrue((bool)response["success"]);
                var data = response["data"];
                Assert.AreEqual(10, data["assets"].Count());
                Assert.IsTrue(data["assets"].All(a => a["members"].Any(e => (string)e["certainty"] == "confirmed_reference")));
                Assert.Contains("impact_page_limit", data["coverage_gaps"].Values<string>().ToArray());
                Assert.LessOrEqual(Encoding.UTF8.GetByteCount(data.ToString(Newtonsoft.Json.Formatting.None)), 480 * 1024);
            }
            finally
            {
                foreach (string file in assets.Concat(new[] { script }))
                {
                    File.Delete(file);
                    File.Delete(file + ".meta");
                }
            }
        }
    }
}
