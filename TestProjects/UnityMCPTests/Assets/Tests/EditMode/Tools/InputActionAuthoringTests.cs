using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnityTests.Editor.Tools
{
    public class InputActionCapabilityTests
    {
        [Test]
        public void AdvertisedActionsFollowTheInstalledJsonApi()
        {
            Type asset = Type.GetType("UnityEngine.InputSystem.InputActionAsset, Unity.InputSystem")
                ?? Type.GetType("UnityEngine.Experimental.Input.InputActionAsset, Unity.InputSystem");
            var reply = JObject.FromObject(MCPForUnity.Editor.Tools.InputActions.ManageInputActions.HandleCommand(new JObject { ["action"] = "capabilities" }));
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            bool read = asset != null && typeof(ScriptableObject).IsAssignableFrom(asset);
            bool import =
                asset?.GetMethod("FromJson", new[] { typeof(string) })?.IsStatic == true
                || asset?.GetMethod("LoadFromJson", new[] { typeof(string) })?.IsStatic == false;
            bool write = read && import && asset.GetMethod("ToJson", Type.EmptyTypes)?.ReturnType == typeof(string);
            string[] actions = reply["data"]["actions"].Values<string>().ToArray();
            Assert.AreEqual(read, reply["data"].Value<bool>("read_available"));
            Assert.AreEqual(write, reply["data"].Value<bool>("authoring_available"));
            Assert.AreEqual(read, actions.Contains("read"));
            Assert.AreEqual(write, actions.Contains("edit"));
            bool bindingIds = asset?.Assembly.GetType(asset.Namespace + ".InputBinding")?.GetProperty("id")?.PropertyType == typeof(Guid);
            Assert.AreEqual(bindingIds, reply["data"].Value<bool>("binding_ids_available"));
            Assert.AreEqual(write && bindingIds, actions.Contains("set_binding"));
        }
    }

    public class InputActionAuthoringTests
    {
        private string folder,
            path;
        private int undoGroup;
        private Scene preview;
        private Type assetType;

        [SetUp]
        public void SetUp()
        {
            assetType = Type.GetType("UnityEngine.InputSystem.InputActionAsset, Unity.InputSystem")
                ?? Type.GetType("UnityEngine.Experimental.Input.InputActionAsset, Unity.InputSystem");
            Assert.IsNotNull(assetType, "Controller fixture requires com.unity.inputsystem; package absence is not product RED.");
            folder = "Assets/Play17_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            Directory.CreateDirectory(AssetPathUtility.GetFullAssetPath(folder));
            path = folder + "/Controls.inputactions";
            Undo.IncrementCurrentGroup();
            undoGroup = Undo.GetCurrentGroup();
        }

        [TearDown]
        public void TearDown()
        {
            if (undoGroup > 0)
                Undo.RevertAllDownToGroup(undoGroup);
            if (preview.IsValid())
                EditorSceneManager.ClosePreviewScene(preview);
            if (folder != null)
            {
                AssetDatabase.DeleteAsset(folder);
                string full = AssetPathUtility.GetFullAssetPath(folder);
                if (Directory.Exists(full))
                    Directory.Delete(full, true);
                if (File.Exists(full + ".meta"))
                    File.Delete(full + ".meta");
            }
        }

        private JObject Call(string action, JObject values = null)
        {
            Type handler = UnityAssembliesCompat
                .GetLoadedAssemblies()
                .Select(assembly => assembly.GetType("MCPForUnity.Editor.Tools.InputActions.ManageInputActions"))
                .FirstOrDefault(type => type != null);
            Assert.IsNotNull(handler, "PLAY17 public InputAction authoring handler is missing.");
            MethodInfo method = handler.GetMethod("HandleCommand", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(method);
            var request = values == null ? new JObject() : (JObject)values.DeepClone();
            request["action"] = action;
            request["path"] = path;
            return JObject.FromObject(method.Invoke(null, new object[] { request }));
        }

        private JObject Succeed(string action, JObject values = null)
        {
            JObject reply = Call(action, values);
            Assert.IsTrue(reply.Value<bool>("success"), reply.ToString());
            return (JObject)reply["data"];
        }

        private JObject Edit(string action, JObject values)
        {
            values["expected_revision"] = Succeed("read")["revision"];
            return Succeed(action, values);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MapAndActionEditsPreserveBindingsFromPackagesWithoutBindingIds(bool actionLocal)
        {
            string map = Guid.NewGuid().ToString("D");
            var binding = new JObject
            {
                ["path"] = "<Keyboard>/space",
                ["action"] = "Jump",
                ["groups"] = "keyboard",
            };
            var source = new JObject
            {
                ["name"] = "Controls",
                ["maps"] = new JArray(
                    new JObject
                    {
                        ["name"] = "Main",
                        ["id"] = map,
                        ["actions"] = new JArray(new JObject { ["name"] = "Jump", ["id"] = Guid.NewGuid().ToString("D") }),
                        ["bindings"] = new JArray(binding.DeepClone()),
                    }
                ),
                ["controlSchemes"] = new JArray(),
            };
            string sourceBinding = "maps[0].bindings[0]";
            if (actionLocal)
            {
                binding.Remove("action");
                binding["interactions"] = "";
                binding["modifiers"] = "press";
                source["maps"][0]["bindings"] = new JArray();
                source["maps"][0]["actions"][0]["bindings"] = new JArray(binding.DeepClone());
                sourceBinding = "maps[0].actions[0].bindings[0]";
            }
            string full = AssetPathUtility.GetFullAssetPath(path);
            File.WriteAllText(full, source.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            JObject caps = (JObject)
                JObject.FromObject(MCPForUnity.Editor.Tools.InputActions.ManageInputActions.HandleCommand(new JObject { ["action"] = "capabilities" }))["data"];
            if (caps.Value<bool>("binding_ids_available"))
            {
                Assert.IsFalse(Call("read").Value<bool>("success"), "Modern identity checks require every source binding GUID.");
                return;
            }
            Edit("add_map", new JObject { ["name"] = "Secondary" });
            if (caps["action_types"].Values<string>().Contains("PassThrough"))
                Edit(
                    "add_action",
                    new JObject
                    {
                        ["map_id"] = map,
                        ["name"] = "Aim",
                        ["action_type"] = "PassThrough",
                    }
                );
            Assert.IsTrue(JToken.DeepEquals(binding, JObject.Parse(File.ReadAllText(full)).SelectToken(sourceBinding)));
            Assert.IsNull(
                JObject.Parse((string)assetType.GetMethod("ToJson", Type.EmptyTypes).Invoke(AssetDatabase.LoadAssetAtPath(path, assetType), null))["maps"][0][
                    "bindings"
                ][0]["id"]
            );
        }

        private JObject Batch(string action, JObject values)
        {
            CommandRegistry.Initialize();
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_input_actions");
            using var availability = new MCPForUnityTests.Editor.Services.ScopedRegistryAvailabilityTestState(new[] { "manage_input_actions" });
            var request = (JObject)values.DeepClone();
            request["action"] = action;
            request["path"] = path;
            var original = request.DeepClone();
            var envelope = JObject.FromObject(
                BatchExecute
                    .HandleCommand(new JObject { ["commands"] = new JArray(new JObject { ["tool"] = "manage_input_actions", ["params"] = request }) })
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.IsTrue(JToken.DeepEquals(original, request), "Batch dispatch must preserve the caller's request.");
            var result = envelope.SelectToken("data.results[0].result") as JObject;
            Assert.IsNotNull(result, envelope.ToString());
            return result;
        }

        [Test]
        public void MapEditPreservesSourceFormat([Values("\n", "\r\n")] string newline, [Values] bool trailing, [Values] bool bom)
        {
            Succeed("create_asset");
            string full = AssetPathUtility.GetFullAssetPath(path);
            string source = File.ReadAllText(full);
            Assert.That(source, Does.Not.Contain("\r").And.EndWith("\n"));
            source = source.TrimEnd('\n').Replace("\n", newline) + (trailing ? newline : "");
            File.WriteAllText(full, source, new System.Text.UTF8Encoding(bom));
            Edit("add_map", new JObject { ["name"] = "Added" });
            string saved = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(full));
            Assert.AreEqual(bom, saved.StartsWith("\uFEFF", StringComparison.Ordinal));
            Assert.AreEqual(trailing, saved.EndsWith(newline, StringComparison.Ordinal));
            Assert.That(saved.Replace(newline, ""), Does.Not.Contain("\n").And.Not.Contain("\r"));
            Assert.That(saved, Does.Contain("Added"));
        }

        private (string map, string action, string binding) CreateOneBinding()
        {
            Succeed("create_asset");
            string map = (string)Edit("add_map", new JObject { ["name"] = "Gameplay" })["created_id"];
            string action = (string)
                Edit(
                    "add_action",
                    new JObject
                    {
                        ["map_id"] = map,
                        ["name"] = "Fire",
                        ["action_type"] = "Button",
                    }
                )["created_id"];
            string binding = (string)
                Edit(
                    "add_binding",
                    new JObject
                    {
                        ["map_id"] = map,
                        ["action_id"] = action,
                        ["binding_path"] = "<Keyboard>/space",
                    }
                )["created_id"];
            return (map, action, binding);
        }

        private JObject NativeJson()
        {
            var asset = AssetDatabase.LoadAssetAtPath(path, assetType);
            Assert.IsNotNull(asset, "The real Input System importer must produce a native asset.");
            return JObject.Parse((string)assetType.GetMethod("ToJson", Type.EmptyTypes).Invoke(asset, null));
        }

        [Test]
        public void EditingActionLocalBindingUsesItsGuidAndKeepsTheSourceLocation()
        {
            var ids = CreateOneBinding();
            string full = AssetPathUtility.GetFullAssetPath(path);
            JObject source = JObject.Parse(File.ReadAllText(full));
            JToken map = source["maps"][0];
            var binding = (JObject)map["bindings"][0];
            binding.Remove();
            binding.Remove("action");
            map["actions"][0]["bindings"] = new JArray(binding);
            File.WriteAllText(full, source.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var row = Succeed("read")["rows"].Children<JObject>().Single(item => (string)item["kind"] == "binding");
            Assert.AreEqual(ids.binding, (string)row["id"]);
            Assert.AreEqual("Fire", (string)row["action"]);
            Edit(
                "set_binding",
                new JObject
                {
                    ["map_id"] = ids.map,
                    ["binding_id"] = ids.binding,
                    ["binding_path"] = "<Keyboard>/y",
                }
            );
            JToken saved = JObject.Parse(File.ReadAllText(full))["maps"][0];
            Assert.IsEmpty((JArray)saved["bindings"]);
            Assert.IsNull(saved["actions"][0]["bindings"][0]["action"]);
            Assert.AreEqual("<Keyboard>/y", (string)saved["actions"][0]["bindings"][0]["path"]);
            Assert.AreEqual("<Keyboard>/y", (string)NativeJson()["maps"][0]["bindings"][0]["path"]);
        }

        [Test]
        public void OrderedEdit_CreatesAndResolvesLocalIdentitiesWithOneImport()
        {
            InputActionEditImportObserver.Path = path;
            InputActionEditImportObserver.Count = 0;
            JObject result;
            try
            {
                result = Succeed("edit", new JObject { ["commands"] = CreationCommands() });
                Assert.AreEqual(1, InputActionEditImportObserver.Count, "A multi-command candidate imports exactly once.");
            }
            finally
            {
                InputActionEditImportObserver.Path = null;
            }
            Assert.IsTrue((bool)result["changed"]);
            Assert.IsTrue((bool)result["saved"]);
            Assert.AreEqual(3, ((JArray)result["created_identities"]).Count);
            Assert.AreEqual("passed", (string)result["verification"]["status"]);
            JObject native = NativeJson();
            Assert.AreEqual("<Keyboard>/enter", (string)native["maps"][0]["bindings"][0]["path"]);
            Assert.AreEqual((string)result["revision"], (string)Succeed("read")["revision"]);
        }

        [Test]
        public void OrderedEdit_RejectsEntireCandidateBeforeCreatingOrImporting()
        {
            JArray commands = CreationCommands();
            commands.Add(new JObject { ["action"] = "add_map", ["name"] = "Gameplay" });
            JObject rejected = Call("edit", new JObject { ["commands"] = commands });
            Assert.IsFalse((bool)rejected["success"], rejected.ToString());
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath(path)));
            Assert.IsFalse(File.Exists(AssetPathUtility.GetFullAssetPath(path) + ".meta"));
        }

        [Test]
        public void OrderedEdit_RejectsStaleRevisionRepeatedRefsAndCompositeFieldsWithoutChangingBytes()
        {
            Succeed("edit", new JObject { ["commands"] = CreationCommands() });
            string revision = (string)Succeed("read")["revision"];
            byte[] before = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path));
            foreach (
                JArray commands in new[]
                {
                    new JArray(
                        new JObject
                        {
                            ["action"] = "add_map",
                            ["name"] = "One",
                            ["ref"] = "same",
                        },
                        new JObject
                        {
                            ["action"] = "add_map",
                            ["name"] = "Two",
                            ["ref"] = "same",
                        }
                    ),
                    new JArray(
                        new JObject
                        {
                            ["action"] = "add_map",
                            ["name"] = "One",
                            ["isComposite"] = true,
                        }
                    ),
                    new JArray(
                        new JObject
                        {
                            ["action"] = "add_action",
                            ["map_id"] = "$future",
                            ["name"] = "Fire",
                            ["action_type"] = "Button",
                        }
                    ),
                }
            )
            {
                JObject rejected = Call("edit", new JObject { ["expected_revision"] = revision, ["commands"] = commands });
                Assert.IsFalse((bool)rejected["success"], rejected.ToString());
                CollectionAssert.AreEqual(before, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)));
            }
            JObject stale = Call(
                "edit",
                new JObject
                {
                    ["expected_revision"] = new string('0', 64),
                    ["commands"] = new JArray(new JObject { ["action"] = "add_map", ["name"] = "Other" }),
                }
            );
            Assert.IsFalse((bool)stale["success"]);
            StringAssert.Contains("stale_revision", stale.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)));
        }

        private static JArray CreationCommands() =>
            new JArray
            {
                new JObject { ["action"] = "create_asset" },
                new JObject
                {
                    ["action"] = "add_map",
                    ["name"] = "Gameplay",
                    ["ref"] = "map",
                },
                new JObject
                {
                    ["action"] = "add_action",
                    ["map_id"] = "$map",
                    ["name"] = "Fire",
                    ["action_type"] = "Button",
                    ["ref"] = "fire",
                },
                new JObject
                {
                    ["action"] = "add_binding",
                    ["map_id"] = "$map",
                    ["action_id"] = "$fire",
                    ["binding_path"] = "<Keyboard>/space",
                    ["ref"] = "binding",
                },
                new JObject
                {
                    ["action"] = "set_binding",
                    ["map_id"] = "$map",
                    ["binding_id"] = "$binding",
                    ["binding_path"] = "<Keyboard>/enter",
                },
            };

        [Test]
        public void BatchMutationAndPagedRead_PreserveExactSnakeCaseRevisionAndSelectors()
        {
            var ids = CreateOneBinding();
            string guid = AssetDatabase.AssetPathToGUID(path);
            string revision = (string)Succeed("read")["revision"];
            JObject edited = Batch(
                "set_binding",
                new JObject
                {
                    ["map_id"] = ids.map,
                    ["binding_id"] = ids.binding,
                    ["binding_path"] = "<Keyboard>/enter",
                    ["expected_revision"] = revision,
                }
            );
            Assert.IsTrue(edited.Value<bool>("success"), edited.ToString());
            JObject read = Batch(
                "read",
                new JObject
                {
                    ["page_size"] = 1,
                    ["cursor"] = 1,
                    ["expected_revision"] = edited["data"]["revision"],
                }
            );
            Assert.IsTrue(read.Value<bool>("success"), read.ToString());
            Assert.AreEqual(1, read["data"]["rows"].Count());
            Assert.AreEqual(edited["data"]["revision"], read["data"]["revision"]);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreEqual(ids.binding, (string)NativeJson()["maps"][0]["bindings"][0]["id"]);
            Assert.AreEqual("<Keyboard>/enter", (string)NativeJson()["maps"][0]["bindings"][0]["path"]);
        }

        [TestCase("expected_revision", "null")]
        [TestCase("expected_revision", "true")]
        [TestCase("map_id", "[]")]
        [TestCase("binding_id", "false")]
        [TestCase("binding_path", "42")]
        [TestCase("expectedRevision", "\"alias\"")]
        public void BatchMalformedMutation_RefusesBeforeSourceChanges(string field, string value)
        {
            var ids = CreateOneBinding();
            string full = AssetPathUtility.GetFullAssetPath(path);
            byte[] before = File.ReadAllBytes(full);
            string revision = (string)Succeed("read")["revision"];
            var request = new JObject
            {
                ["map_id"] = ids.map,
                ["binding_id"] = ids.binding,
                ["binding_path"] = "<Keyboard>/enter",
                ["expected_revision"] = revision,
            };
            request[field] = JToken.Parse(value);
            JObject result = Batch("set_binding", request);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(full));
            Assert.AreEqual(revision, (string)Succeed("read")["revision"]);
            Assert.AreEqual("<Keyboard>/space", (string)NativeJson()["maps"][0]["bindings"][0]["path"]);
        }

        [TestCase("null")]
        [TestCase("true")]
        [TestCase("\"1\"")]
        [TestCase("0")]
        public void BatchMalformedPageSize_RefusesInsteadOfFallingBack(string value)
        {
            CreateOneBinding();
            byte[] before = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path));
            JObject result = Batch("read", new JObject { ["page_size"] = JToken.Parse(value) });
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("page_size", result.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)));
        }

        [Test]
        public void PublicationFailure_PreservesOriginalBytesAndReleasesUnusableUndoState()
        {
            CreateOneBinding();
            string full = AssetPathUtility.GetFullAssetPath(path);
            byte[] before = File.ReadAllBytes(full),
                metadata = File.ReadAllBytes(full + ".meta");
            string guid = AssetDatabase.AssetPathToGUID(path);
            Type undo = typeof(BatchExecute).Assembly.GetType("MCPForUnity.Editor.Tools.InputActions.InputActionFileUndo");
            Type state = undo.Assembly.GetType("MCPForUnity.Editor.Tools.InputActions.InputActionUndoState");
            var records = (ICollection)undo.GetField("Records", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            int recordCount = records.Count,
                stateCount = UnityEngine.Resources.FindObjectsOfTypeAll(state).Length;
            var marker = new GameObject("PublicationFailureUndoMarker");
            try
            {
                Undo.IncrementCurrentGroup();
                Undo.RegisterCompleteObjectUndo(marker.transform, "Publication failure boundary");
                marker.transform.position = Vector3.right;
                Undo.FlushUndoRecordObjects();
                bool reachedPublication = false;
                Action failPublication = () =>
                {
                    // Remove this attempt's complete stage so the real atomic publication fails.
                    string stage = Directory.GetFiles(Path.GetDirectoryName(full), ".mcp-*.tmp").Single();
                    Assert.Greater(new FileInfo(stage).Length, 0);
                    File.Delete(stage);
                    reachedPublication = true;
                };
                var error = Assert.Throws<TargetInvocationException>(() =>
                    undo.GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Static)
                        .Invoke(null, new object[] { path, guid, before, before.Concat(new byte[] { 10 }).ToArray(), failPublication })
                );
                Assert.IsInstanceOf<IOException>(error.InnerException);
                Assert.IsTrue(reachedPublication);
                CollectionAssert.AreEqual(before, File.ReadAllBytes(full));
                CollectionAssert.AreEqual(metadata, File.ReadAllBytes(full + ".meta"));
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
                Assert.AreEqual(recordCount, records.Count, "Failed publication must not retain a source restoration promise.");
                Assert.AreEqual(
                    stateCount,
                    UnityEngine.Resources.FindObjectsOfTypeAll(state).Length,
                    "Failed publication must clear native Undo and destroy its state."
                );
                Assert.IsEmpty(Directory.GetFiles(Path.GetDirectoryName(full), ".mcp-*"), "Known failed publication must leave no staging artifacts.");
                Undo.PerformUndo();
                Assert.AreEqual(Vector3.zero, marker.transform.position);
                CollectionAssert.AreEqual(before, File.ReadAllBytes(full));
                Undo.PerformRedo();
                Assert.AreEqual(Vector3.right, marker.transform.position);
                CollectionAssert.AreEqual(before, File.ReadAllBytes(full));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(marker);
            }
        }

        [Test]
        public void PublicationAdmission_RefusesExternalRenameWithoutOverwritingItsBytes()
        {
            CreateOneBinding();
            string full = AssetPathUtility.GetFullAssetPath(path);
            byte[] before = File.ReadAllBytes(full),
                external = before.Concat(new byte[] { 10, 32 }).ToArray();
            string guid = AssetDatabase.AssetPathToGUID(path);
            Type undo = typeof(BatchExecute).Assembly.GetType("MCPForUnity.Editor.Tools.InputActions.InputActionFileUndo");
            Action replaceExternally = () =>
            {
                File.Move(full, full + ".external-preimage");
                File.WriteAllBytes(full, external);
            };
            var error = Assert.Throws<TargetInvocationException>(() =>
                undo.GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new object[] { path, guid, before, before.Concat(new byte[] { 10 }).ToArray(), replaceExternally })
            );
            Assert.IsInstanceOf<IOException>(error.InnerException);
            CollectionAssert.AreEqual(external, File.ReadAllBytes(full));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(full + ".external-preimage"));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.IsEmpty(Directory.GetFiles(Path.GetDirectoryName(full), ".mcp-*"));
        }

        [Test]
        public void LargeActionDocumentPreservesAllNativeIdentities()
        {
            var maps = new JArray();
            for (int mapIndex = 0; mapIndex < 40; mapIndex++)
            {
                var actions = new JArray();
                var bindings = new JArray();
                for (int index = 0; index < 10; index++)
                {
                    string name = "Action" + index;
                    actions.Add(
                        new JObject
                        {
                            ["name"] = name,
                            ["id"] = Guid.NewGuid().ToString("D"),
                            ["type"] = "Button",
                        }
                    );
                    for (int bindingIndex = 0; bindingIndex < 4; bindingIndex++)
                        bindings.Add(
                            new JObject
                            {
                                ["name"] = "",
                                ["id"] = Guid.NewGuid().ToString("D"),
                                ["action"] = name,
                                ["path"] = "<Keyboard>/space",
                                ["groups"] = "Group" + bindingIndex,
                                ["isComposite"] = false,
                                ["isPartOfComposite"] = false,
                            }
                        );
                }
                maps.Add(
                    new JObject
                    {
                        ["name"] = "Map" + mapIndex,
                        ["id"] = Guid.NewGuid().ToString("D"),
                        ["actions"] = actions,
                        ["bindings"] = bindings,
                    }
                );
            }
            var document = new JObject
            {
                ["name"] = "Controls",
                ["maps"] = maps,
                ["controlSchemes"] = new JArray(),
            };
            File.WriteAllText(AssetPathUtility.GetFullAssetPath(path), document.ToString());
            Assert.Greater(new FileInfo(AssetPathUtility.GetFullAssetPath(path)).Length, 256 * 1024);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            JObject data = Succeed("read");
            Assert.IsNotNull(data["revision"]);
            Assert.AreEqual(40, ((JArray)NativeJson()["maps"]).Count);
            JObject added = Edit("add_map", new JObject { ["name"] = "ExtraMap" });
            Assert.IsNotNull(added["created_id"]);
            JObject native = NativeJson();
            Assert.AreEqual(41, ((JArray)native["maps"]).Count);
            for (int index = 0; index < 40; index++)
                Assert.AreEqual((string)maps[index]["id"], (string)native["maps"][index]["id"]);
        }

        [Test]
        public void ReadPagesReachTheLastBindingWithTheOriginalRevision()
        {
            string mapId = Guid.NewGuid().ToString("D");
            var bindings = new JArray(
                Enumerable
                    .Range(0, 2199)
                    .Select(index => new JObject
                    {
                        ["id"] = Guid.NewGuid().ToString("D"),
                        ["action"] = "Jump",
                        ["path"] = "<Keyboard>/space",
                        ["groups"] = "Group" + index,
                    })
            );
            var document = new JObject
            {
                ["name"] = "Controls",
                ["maps"] = new JArray(
                    new JObject
                    {
                        ["id"] = mapId,
                        ["name"] = "Main",
                        ["actions"] = new JArray(
                            new JObject
                            {
                                ["id"] = Guid.NewGuid().ToString("D"),
                                ["name"] = "Jump",
                                ["type"] = "Button",
                            }
                        ),
                        ["bindings"] = bindings,
                    }
                ),
                ["controlSchemes"] = new JArray(),
            };
            File.WriteAllText(AssetPathUtility.GetFullAssetPath(path), document.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);

            JObject page = Succeed("read");
            string revision = page.Value<string>("revision");
            int count = page["rows"].Count();
            while (page["next_cursor"].Type != JTokenType.Null)
            {
                int cursor = page.Value<int>("next_cursor");
                Assert.AreEqual(count, cursor);
                page = Succeed("read", new JObject { ["cursor"] = cursor, ["expected_revision"] = revision });
                Assert.AreEqual(revision, page.Value<string>("revision"));
                count += page["rows"].Count();
            }

            Assert.AreEqual(2201, page.Value<int>("total"));
            Assert.AreEqual(2201, count);
            Assert.AreEqual((string)bindings.Last["id"], (string)page["rows"].Last["id"]);
        }

        [Test]
        public void ReadRoundTripsAuthoredActionOptionsAndDeviceRequirements()
        {
            Type actionType = assetType.Assembly.GetType(assetType.Namespace + ".InputAction");
            if (actionType?.GetProperty("processors") == null || actionType.GetProperty("interactions") == null)
                Assert.Ignore("This Input System generation has no action-level processors or interactions.");
            string mapId = Guid.NewGuid().ToString("D");
            var document = new JObject
            {
                ["name"] = "Controls",
                ["maps"] = new JArray(
                    new JObject
                    {
                        ["id"] = mapId,
                        ["name"] = "Main",
                        ["actions"] = new JArray(),
                        ["bindings"] = new JArray(),
                    }
                ),
                ["controlSchemes"] = new JArray(
                    new JObject
                    {
                        ["name"] = "Desktop",
                        ["bindingGroup"] = "Keyboard",
                        ["devices"] = new JArray(
                            new JObject
                            {
                                ["devicePath"] = "<Keyboard>",
                                ["isOptional"] = false,
                                ["isOR"] = false,
                            }
                        ),
                    },
                    new JObject
                    {
                        ["name"] = "Controller",
                        ["bindingGroup"] = "Gamepad",
                        ["devices"] = new JArray(
                            new JObject
                            {
                                ["devicePath"] = "<Gamepad>",
                                ["isOptional"] = false,
                                ["isOR"] = false,
                            },
                            new JObject
                            {
                                ["devicePath"] = "<Joystick>",
                                ["isOptional"] = true,
                                ["isOR"] = true,
                            }
                        ),
                    }
                ),
            };
            File.WriteAllText(AssetPathUtility.GetFullAssetPath(path), document.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);

            const string processors = "scale(factor=2)";
            const string interactions = "hold(duration=0.3)";
            string id = Edit(
                    "add_action",
                    new JObject
                    {
                        ["map_id"] = mapId,
                        ["name"] = "Charge",
                        ["action_type"] = "Value",
                        ["expected_control_type"] = "Axis",
                        ["processors"] = processors,
                        ["interactions"] = interactions,
                    }
                )
                .Value<string>("created_id");
            JToken[] rows = Succeed("read")["rows"].ToArray();

            JToken action = rows.Single(row => (string)row["id"] == id);
            Assert.AreEqual("Axis", (string)action["expected_control_type"]);
            Assert.AreEqual(processors, (string)action["processors"]);
            Assert.AreEqual(interactions, (string)action["interactions"]);
            JToken[] schemes = rows.Where(row => (string)row["kind"] == "control_scheme").ToArray();
            CollectionAssert.AreEqual(new[] { "Desktop", "Controller" }, schemes.Select(row => (string)row["name"]));
            CollectionAssert.AreEqual(new[] { "Keyboard", "Gamepad" }, schemes.Select(row => (string)row["binding_group"]));
            JToken[] devices = rows.Where(row => (string)row["kind"] == "device_requirement").ToArray();
            CollectionAssert.AreEqual(new[] { "<Keyboard>", "<Gamepad>", "<Joystick>" }, devices.Select(row => (string)row["device_path"]));
            CollectionAssert.AreEqual(new[] { 0, 1, 1 }, devices.Select(row => (int)row["scheme_index"]));
            CollectionAssert.AreEqual(new[] { false, false, true }, devices.Select(row => (bool)row["is_optional"]));
            CollectionAssert.AreEqual(new[] { false, false, true }, devices.Select(row => (bool)row["is_or"]));
        }

        [Test]
        public void Author_MapAndTwoBindings_ReimportPreservesNativeIds()
        {
            // Given an actual imported action asset and its first map/action/binding.
            var ids = CreateOneBinding();
            string second = (string)
                Edit(
                    "add_binding",
                    new JObject
                    {
                        ["map_id"] = ids.map,
                        ["action_id"] = ids.action,
                        ["binding_path"] = "<Gamepad>/buttonSouth",
                    }
                )["created_id"];
            string guid = AssetDatabase.AssetPathToGUID(path);
            // When Unity force-reimports the serialized .inputactions source.
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            JObject native = NativeJson();
            // Then native, serialized and public readback identities agree, including both bindings.
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreEqual(ids.map, (string)native["maps"][0]["id"]);
            Assert.AreEqual(ids.action, (string)native["maps"][0]["actions"][0]["id"]);
            CollectionAssert.AreEquivalent(new[] { ids.binding, second }, native["maps"][0]["bindings"].Select(row => (string)row["id"]).ToArray());
            JObject read = Succeed("read");
            Assert.AreEqual(2, read["rows"].Count(row => (string)row["kind"] == "binding"));
            Assert.AreEqual(guid, (string)read["asset_guid"]);
        }

        [Test]
        public void DuplicateMapAndBinding_RefuseWithoutChangingSource()
        {
            // Given a uniquely named map and an existing simple binding.
            var ids = CreateOneBinding();
            byte[] before = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path));
            string revision = (string)Succeed("read")["revision"];
            // When exact duplicate authoring is requested.
            JObject duplicateMap = Call("add_map", new JObject { ["name"] = "gameplay", ["expected_revision"] = revision });
            JObject duplicateBinding = Call(
                "add_binding",
                new JObject
                {
                    ["map_id"] = ids.map,
                    ["action_id"] = ids.action,
                    ["binding_path"] = "<Keyboard>/space",
                    ["expected_revision"] = revision,
                }
            );
            // Then both duplicate guards refuse and native identities/source bytes survive.
            Assert.IsFalse(duplicateMap.Value<bool>("success"), duplicateMap.ToString());
            Assert.IsFalse(duplicateBinding.Value<bool>("success"), duplicateBinding.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)));
            Assert.AreEqual(ids.binding, (string)NativeJson()["maps"][0]["bindings"][0]["id"]);
        }

        [Test]
        public void GuidFormActionReference_DuplicateBindingRefusesAndOriginalReferenceSurvives()
        {
            // Given a valid imported binding that refers to its action by GUID instead of name.
            var ids = CreateOneBinding();
            string full = AssetPathUtility.GetFullAssetPath(path);
            JObject source = JObject.Parse(File.ReadAllText(full));
            source["maps"][0]["actions"][0]["name"] = "Move";
            string reference = ids.action;
            source["maps"][0]["bindings"][0]["action"] = reference;
            source["maps"][0]["bindings"][0]["path"] = "<Keyboard>/w";
            source["maps"][0]["bindings"][0]["groups"] = "Keyboard";
            File.WriteAllText(full, source.ToString());
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var native = AssetDatabase.LoadAssetAtPath(path, assetType);
            object action = assetType.GetMethod("FindAction", new[] { typeof(string), typeof(bool) }).Invoke(native, new object[] { ids.action, true });
            object bindings = action.GetType().GetProperty("bindings").GetValue(action);
            Assert.AreEqual(
                1,
                bindings.GetType().GetProperty("Count").GetValue(bindings),
                "Real Input System must resolve the GUID-form binding to this action."
            );
            byte[] before = File.ReadAllBytes(full);
            string guid = AssetDatabase.AssetPathToGUID(path);
            // When adding the same action/path/group through the public action GUID selector.
            JObject refused = Call(
                "add_binding",
                new JObject
                {
                    ["map_id"] = ids.map,
                    ["action_id"] = ids.action,
                    ["binding_path"] = "<Keyboard>/w",
                    ["groups"] = "Keyboard",
                    ["expected_revision"] = Succeed("read")["revision"],
                }
            );
            // Then equivalent name/GUID references cannot bypass the duplicate guard or rewrite source.
            Assert.IsFalse(refused.Value<bool>("success"), "Equivalent GUID-form existing binding was accepted: " + refused);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(full));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            string second = (string)
                Edit(
                    "add_binding",
                    new JObject
                    {
                        ["map_id"] = ids.map,
                        ["action_id"] = ids.action,
                        ["binding_path"] = "<Keyboard>/s",
                        ["groups"] = "Keyboard",
                    }
                )["created_id"];
            Assert.AreEqual(reference, (string)JObject.Parse(File.ReadAllText(full))["maps"][0]["bindings"][0]["action"]);
            before = File.ReadAllBytes(full);
            refused = Call(
                "set_binding",
                new JObject
                {
                    ["map_id"] = ids.map,
                    ["binding_id"] = second,
                    ["binding_path"] = "<Keyboard>/w",
                    ["groups"] = "Keyboard",
                    ["expected_revision"] = Succeed("read")["revision"],
                }
            );
            Assert.IsFalse(refused.Value<bool>("success"), "Changing another binding to the equivalent GUID-form target was accepted: " + refused);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(full));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            Assert.AreEqual(ids.binding, (string)NativeJson()["maps"][0]["bindings"][0]["id"]);
        }

        [Test]
        public void TemporarilyMissingMemberDoesNotEvictHalfAnUndoGroup()
        {
            string first = path;
            var a = CreateOneBinding();
            path = folder + "/Other.inputactions";
            var b = CreateOneBinding();
            string second = path;
            string fa = AssetPathUtility.GetFullAssetPath(first),
                fb = AssetPathUtility.GetFullAssetPath(second);
            byte[] priorA = File.ReadAllBytes(fa),
                priorB = File.ReadAllBytes(fb);
            Undo.IncrementCurrentGroup();
            path = first;
            Edit(
                "set_binding",
                new JObject
                {
                    ["map_id"] = a.map,
                    ["binding_id"] = a.binding,
                    ["binding_path"] = "<Keyboard>/enter",
                }
            );
            path = second;
            Edit(
                "set_binding",
                new JObject
                {
                    ["map_id"] = b.map,
                    ["binding_id"] = b.binding,
                    ["binding_path"] = "<Keyboard>/enter",
                }
            );
            var afterA = File.ReadAllBytes(fa);
            var afterB = File.ReadAllBytes(fb);
            File.Move(fa, fa + ".tmp");
            try
            {
                Type undo = typeof(BatchExecute).Assembly.GetType("MCPForUnity.Editor.Tools.InputActions.InputActionFileUndo");
                var error = Assert.Throws<TargetInvocationException>(() =>
                    undo.GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Static)
                        .Invoke(
                            null,
                            new object[] { path, AssetDatabase.AssetPathToGUID(path), afterB, priorB, (Action)(() => throw new IOException("refused")) }
                        )
                );
                Assert.IsInstanceOf<IOException>(error.InnerException);
            }
            finally
            {
                File.Move(fa + ".tmp", fa);
            }
            Undo.PerformUndo();
            CollectionAssert.AreEqual(priorA, File.ReadAllBytes(fa));
            CollectionAssert.AreEqual(priorB, File.ReadAllBytes(fb));
            Undo.PerformRedo();
            CollectionAssert.AreEqual(afterA, File.ReadAllBytes(fa));
            CollectionAssert.AreEqual(afterB, File.ReadAllBytes(fb));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MoreThanThirtyTwoEditsKeepTheLatestUndoGroup(bool separate)
        {
            var ids = CreateOneBinding();
            Undo.IncrementCurrentGroup();
            byte[] beforeLast = null;
            for (int i = 0; i < 40; i++)
            {
                if (separate)
                    Undo.IncrementCurrentGroup();
                if (i == (separate ? 39 : 32))
                    beforeLast = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path));
                Edit(
                    "set_binding",
                    new JObject
                    {
                        ["map_id"] = ids.map,
                        ["binding_id"] = ids.binding,
                        ["binding_path"] =
                            i == 39 ? "<Keyboard>/tab"
                            : i % 2 == 0 ? "<Keyboard>/enter"
                            : "<Keyboard>/space",
                    }
                );
            }
            Undo.FlushUndoRecordObjects();
            byte[] afterLast = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path));
            Assert.AreNotEqual(beforeLast, afterLast);
            Undo.PerformUndo();
            CollectionAssert.AreEqual(beforeLast, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)));
            Assert.AreEqual(separate ? "<Keyboard>/enter" : "<Keyboard>/space", (string)NativeJson()["maps"][0]["bindings"][0]["path"]);
            Undo.PerformRedo();
            CollectionAssert.AreEqual(afterLast, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)));
            Assert.AreEqual("<Keyboard>/tab", (string)NativeJson()["maps"][0]["bindings"][0]["path"]);
            var type = typeof(BatchExecute).Assembly.GetType("MCPForUnity.Editor.Tools.InputActions.InputActionUndoState");
            Assert.LessOrEqual(UnityEngine.Resources.FindObjectsOfTypeAll(type).Length, 32);
        }

        [Test]
        public void UndoRedo_PersistsBindingEditAndPreservesExistingPlayerInputLink()
        {
            // Given a real PlayerInput component already linked to this imported asset.
            var ids = CreateOneBinding();
            preview = EditorSceneManager.NewPreviewScene();
            var player = new GameObject("OwnedPlayer");
            player.SetActive(false);
            SceneManager.MoveGameObjectToScene(player, preview);
            Type playerType = Type.GetType("UnityEngine.InputSystem.PlayerInput, Unity.InputSystem");
            Assert.IsNotNull(playerType);
            Component component = player.AddComponent(playerType);
            PropertyInfo actions = playerType.GetProperty("actions");
            actions.SetValue(component, AssetDatabase.LoadAssetAtPath(path, assetType));
            string guid = AssetDatabase.AssetPathToGUID(path);
            Undo.IncrementCurrentGroup();
            // When one binding path changes and native Undo/Redo is exercised.
            Edit(
                "set_binding",
                new JObject
                {
                    ["map_id"] = ids.map,
                    ["binding_id"] = ids.binding,
                    ["binding_path"] = "<Keyboard>/enter",
                }
            );
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            Assert.AreEqual("<Keyboard>/space", (string)NativeJson()["maps"][0]["bindings"][0]["path"]);
            Assert.AreEqual(
                "<Keyboard>/space",
                (string)JObject.Parse(File.ReadAllText(AssetPathUtility.GetFullAssetPath(path)))["maps"][0]["bindings"][0]["path"]
            );
            Undo.PerformRedo();
            // Then redo keeps the same binding and the component's existing asset reference.
            Assert.AreEqual("<Keyboard>/enter", (string)NativeJson()["maps"][0]["bindings"][0]["path"]);
            Assert.AreEqual(ids.binding, (string)NativeJson()["maps"][0]["bindings"][0]["id"]);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            var linked = (UnityEngine.Object)actions.GetValue(component);
            Assert.IsNotNull(linked);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(linked)));
        }

        [Test]
        public void StaleRevisionAndUndoExternalEdit_PreserveExternalBytes()
        {
            // Given a valid edited binding and its previous revision.
            var ids = CreateOneBinding();
            string stale = (string)Succeed("read")["revision"];
            Undo.IncrementCurrentGroup();
            Edit(
                "set_binding",
                new JObject
                {
                    ["map_id"] = ids.map,
                    ["binding_id"] = ids.binding,
                    ["binding_path"] = "<Keyboard>/enter",
                }
            );
            byte[] changed = File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path));
            // When a stale mutation is requested, then an external owner changes the file before Undo.
            JObject refused = Call(
                "remove_binding",
                new JObject
                {
                    ["map_id"] = ids.map,
                    ["binding_id"] = ids.binding,
                    ["expected_revision"] = stale,
                }
            );
            Assert.IsFalse(refused.Value<bool>("success"), refused.ToString());
            CollectionAssert.AreEqual(changed, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)));
            byte[] external = changed.Concat(new byte[] { 10, 32 }).ToArray();
            File.WriteAllBytes(AssetPathUtility.GetFullAssetPath(path), external);
            Undo.FlushUndoRecordObjects();
            Undo.PerformUndo();
            // Then file-backed Undo refuses drift instead of silently replacing external bytes.
            CollectionAssert.AreEqual(external, File.ReadAllBytes(AssetPathUtility.GetFullAssetPath(path)));
            Assert.AreEqual("conflict", (string)Succeed("read")["undo_status"]);
        }
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public class InputActionEditImportObserver : AssetPostprocessor
    {
        internal static string Path;
        internal static int Count;

        protected static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            if (Path != null && imported.Contains(Path))
                Count++;
        }
    }
}
