using System;
using System.IO;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using MCPForUnityTests.Editor.Tools.Fixtures;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    [Parallelizable(ParallelScope.None)]
    public class ManageScriptableObjectContractTests
    {
        private string _root;
        private string _path;
        private ScriptableObjectContractDefinition _asset;
        private string[] _replacementEntries;

        private static string[] ReplacementEntries() => Directory.GetFileSystemEntries(Application.dataPath, "__mcp_so_replacement_*");

        [SetUp]
        public void SetUp()
        {
            _replacementEntries = ReplacementEntries();
            string folder = "__scriptable_object_contract_" + Guid.NewGuid().ToString("N");
            _root = "Assets/" + folder;
            AssetDatabase.CreateFolder("Assets", folder);
            _path = _root + "/Existing.asset";
            _asset = ScriptableObject.CreateInstance<ScriptableObjectContractDefinition>();
            _asset.intValue = 99;
            AssetDatabase.CreateAsset(_asset, _path);
            AssetDatabase.SaveAssetIfDirty(_asset);
        }

        [TearDown]
        public void TearDown()
        {
            ManageScriptableObject.BeforeReplacementOperation = null;
            if (_asset != null)
                Undo.ClearUndo(_asset);
            if (!string.IsNullOrEmpty(_root) && AssetDatabase.IsValidFolder(_root))
                AssetDatabase.DeleteAsset(_root);
            foreach (string directory in Directory.GetDirectories(Application.dataPath, "__mcp_so_replacement_*"))
                if (Array.IndexOf(_replacementEntries, directory) < 0)
                    AssetDatabase.DeleteAsset("Assets/" + Path.GetFileName(directory));
        }

        private JObject Modify(JObject patch, bool dryRun = false, JObject target = null) =>
            JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = target ?? new JObject { ["path"] = _path },
                        ["patches"] = new JArray(patch),
                        ["dryRun"] = dryRun,
                    }
                )
            );

        [TestCase(false)]
        [TestCase(true)]
        public void Modify_RejectsConflictingTargetsBeforePatching(bool dryRun)
        {
            string otherPath = _root + "/Other.asset";
            var other = ScriptableObject.CreateInstance<ScriptableObjectContractDefinition>();
            other.intValue = 22;
            AssetDatabase.CreateAsset(other, otherPath);
            AssetDatabase.SaveAssetIfDirty(other);
            string guid = AssetDatabase.AssetPathToGUID(_path);
            byte[] first = File.ReadAllBytes(_path);
            byte[] second = File.ReadAllBytes(otherPath);
            var patch = new JObject { ["path"] = "intValue", ["value"] = 77 };
            var response = Modify(patch, dryRun, new JObject { ["guid"] = guid, ["path"] = otherPath });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("invalid_params", response.Value<string>("error"));
            Assert.AreEqual(99, _asset.intValue);
            Assert.AreEqual(22, other.intValue);
            CollectionAssert.AreEqual(first, File.ReadAllBytes(_path));
            CollectionAssert.AreEqual(second, File.ReadAllBytes(otherPath));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Modify_RejectsMaterialBeforePatching(bool dryRun)
        {
            string path = _root + "/Material.mat";
            var material = new Material(Shader.Find("Hidden/InternalErrorShader")) { renderQueue = 2000 };
            AssetDatabase.CreateAsset(material, path);
            AssetDatabase.SaveAssetIfDirty(material);
            byte[] before = File.ReadAllBytes(path);
            var patch = new JObject { ["path"] = "m_CustomRenderQueue", ["value"] = 2537 };
            var response = Modify(patch, dryRun, new JObject { ["path"] = path });
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("invalid_params", response.Value<string>("error"));
            Assert.AreEqual(2000, material.renderQueue);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void Modify_PersistsOnIdentifiedScriptableObject(bool useGuid, bool usePath)
        {
            var target = new JObject();
            if (useGuid)
                target["guid"] = Guid.Parse(AssetDatabase.AssetPathToGUID(_path)).ToString("D").ToUpperInvariant();
            if (usePath)
                target["path"] = _path;
            var response = Modify(new JObject { ["path"] = "intValue", ["value"] = 77 }, target: target);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            AssetDatabase.ImportAsset(_path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            Assert.AreEqual(77, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path).intValue);
        }

        private JObject Create(JToken patches) =>
            JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create",
                        ["typeName"] = typeof(ScriptableObjectContractDefinition).FullName,
                        ["folderPath"] = _root,
                        ["assetName"] = "Existing",
                        ["overwrite"] = true,
                        ["patches"] = patches,
                    }
                )
            );

        private JObject CreationRequest() =>
            new JObject
            {
                ["action"] = "create",
                ["typeName"] = typeof(ScriptableObjectContractDefinition).FullName,
                ["folderPath"] = _root + "/RejectedScalar/Nested",
                ["assetName"] = "Scalar_" + Guid.NewGuid().ToString("N"),
            };

        [TestCase("create", "dryRun", false)]
        [TestCase("create_so", "dry_run", false)]
        [TestCase("CREATE-SO", "dryRun", true)]
        [TestCase("create", "dry_run", true)]
        public void CreateDryRun_RejectsWithoutChangingAssets(string action, string flag, bool missingFolder)
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            byte[] bytes = File.ReadAllBytes(_path);
            bool dirty = EditorUtility.IsDirty(_asset);
            string[] entries = Directory.GetFileSystemEntries(_root);
            var request = new JObject
            {
                ["action"] = action,
                ["typeName"] = typeof(ScriptableObjectContractDefinition).FullName,
                ["folderPath"] = missingFolder ? _root + "/Missing/Nested" : _root,
                ["assetName"] = missingFolder ? "New" : "Existing",
                ["overwrite"] = true,
                [flag] = true,
            };
            // A conflicting alias must not hide an affirmative dry-run request.
            request[flag == "dryRun" ? "dry_run" : "dryRun"] = false;
            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(request));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("invalid_params", response.Value<string>("error"));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            Assert.AreEqual(dirty, EditorUtility.IsDirty(_asset));
            Assert.AreEqual(99, _asset.intValue);
            CollectionAssert.AreEquivalent(entries, Directory.GetFileSystemEntries(_root));
        }

        [Test]
        public void BatchCreateDryRun_DoesNotOverwriteExistingAsset()
        {
            using var consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("batch_execute", "manage_scriptable_object");
            CommandRegistry.Initialize();
            var discovery = MCPServiceLocator.ToolDiscovery;
            bool enabled = discovery.IsToolEnabled("manage_scriptable_object");
            discovery.SetToolEnabled("manage_scriptable_object", true);
            try
            {
                byte[] bytes = File.ReadAllBytes(_path);
                string guid = AssetDatabase.AssetPathToGUID(_path);
                bool dirty = EditorUtility.IsDirty(_asset);
                var request = new JObject
                {
                    ["commands"] = new JArray(
                        new JObject
                        {
                            ["tool"] = "manage_scriptable_object",
                            ["params"] = new JObject
                            {
                                ["action"] = "create",
                                ["typeName"] = typeof(ScriptableObjectContractDefinition).FullName,
                                ["folderPath"] = _root,
                                ["assetName"] = "Existing",
                                ["overwrite"] = true,
                                ["dry_run"] = true,
                            },
                        }
                    ),
                };
                var response = JObject.FromObject(BatchExecute.HandleCommand(request).GetAwaiter().GetResult());
                Assert.IsFalse(response.SelectToken("data.results[0].result.success").Value<bool>(), response.ToString());
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
                Assert.AreEqual(dirty, EditorUtility.IsDirty(_asset));
                Assert.AreEqual(99, _asset.intValue);
            }
            finally
            {
                discovery.SetToolEnabled("manage_scriptable_object", enabled);
            }
        }

        [TestCase("typeName", "type_name", false)]
        [TestCase("folderPath", "folder_path", false)]
        [TestCase("assetName", "asset_name", false)]
        [TestCase("typeName", "type_name", true)]
        [TestCase("folderPath", "folder_path", true)]
        [TestCase("assetName", "asset_name", true)]
        public void Create_NonStringSelectedFieldRejectsBeforeAssetOrFolderMutation(string primary, string alias, bool useAlias)
        {
            var request = CreationRequest();
            // Keep even a pre-fix native run inside the fixture's ownership: a malformed folder
            // uses a nonexistent type, so it cannot allocate or create a generic Assets/False folder.
            if (primary == "folderPath")
                request["typeName"] = "Missing_Scriptable_Type_" + Guid.NewGuid().ToString("N");
            string guid = AssetDatabase.AssetPathToGUID(_path);
            bool dirty = EditorUtility.IsDirty(_asset);
            // A valid fallback cannot rescue a malformed primary; an absent primary selects the fallback.
            request[alias] = request[primary];
            if (useAlias)
                request.Remove(primary);
            request[useAlias ? alias : primary] = false;
            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(request));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("invalid_params", response.Value<string>("error"));
            Assert.AreEqual("'" + primary + "' must be a string.", response["data"].Value<string>("message"));
            Assert.AreEqual(99, _asset.intValue);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            Assert.IsTrue(_asset == AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path));
            Assert.AreEqual(dirty, EditorUtility.IsDirty(_asset));
            Assert.IsFalse(AssetDatabase.IsValidFolder(_root + "/RejectedScalar"));
        }

        [TestCase("0")]
        [TestCase("1.5")]
        [TestCase("{}")]
        [TestCase("[]")]
        public void Create_NonStringAssetNameRejectsWithoutCreatingFolder(string encoded)
        {
            var request = CreationRequest();
            request["assetName"] = JToken.Parse(encoded);
            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(request));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("invalid_params", response.Value<string>("error"));
            Assert.IsFalse(AssetDatabase.IsValidFolder(_root + "/RejectedScalar"));
            Assert.AreEqual(99, _asset.intValue);
        }

        [TestCase("typeName", "type_name")]
        [TestCase("folderPath", "folder_path")]
        [TestCase("assetName", "asset_name")]
        public void Create_NullPrimaryStillMasksValidFallback(string primary, string alias)
        {
            var request = CreationRequest();
            request[alias] = request[primary];
            request[primary] = JValue.CreateNull();
            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(request));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("invalid_params", response.Value<string>("error"));
            Assert.AreEqual("'" + primary + "' is required.", response["data"].Value<string>("message"));
            Assert.IsFalse(AssetDatabase.IsValidFolder(_root + "/RejectedScalar"));
        }

        [TestCase("type_name")]
        [TestCase("folder_path")]
        [TestCase("asset_name")]
        public void Create_UnusedMalformedFallbackDoesNotRejectValidPrimary(string alias)
        {
            var request = CreationRequest();
            request[alias] = new JObject();
            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(request));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(response["data"].Value<string>("path")));
        }

        [TestCase("False")]
        [TestCase("0")]
        public void Create_StringScalarLookingNamesAndSnakeAliasesRemainValid(string name)
        {
            var response = JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = " CREATE_SO ",
                        ["type_name"] = typeof(ScriptableObjectContractDefinition).FullName,
                        ["folder_path"] = _root,
                        ["asset_name"] = name,
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(_root + "/" + name + ".asset", response["data"].Value<string>("path"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_root + "/" + name + ".asset"));
        }

        [TestCase("sett", false)]
        [TestCase("delete", false)]
        [TestCase("sett", true)]
        public void UnknownOperation_DoesNotWrite(string op, bool dryRun)
        {
            JObject response = Modify(
                new JObject
                {
                    ["path"] = "intValue",
                    ["op"] = op,
                    ["value"] = 0,
                },
                dryRun
            );
            bool accepted = dryRun ? (bool)response["data"]["valid"] : (bool)response["data"]["results"][0]["ok"];
            Assert.IsFalse(accepted, response.ToString());
            Assert.AreEqual(99, _asset.intValue);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("  ")]
        [TestCase("SeT")]
        public void DefaultAndCaseOperations_StillWriteZero(string op)
        {
            JObject response = Modify(
                new JObject
                {
                    ["path"] = "intValue",
                    ["op"] = op,
                    ["value"] = 0,
                }
            );
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(0, _asset.intValue);
        }

        [TestCase("{}")]
        [TestCase("{broken")]
        [TestCase("5")]
        [TestCase("[false]")]
        [TestCase("[{\"path\":\"intValue\",\"op\":\"sett\",\"value\":0}]")]
        [TestCase("[{\"path\":\"intValue\"}]")]
        [TestCase("[{\"path\":\"items\",\"op\":\"array_resize\"}]")]
        public void MalformedCreatePatches_PreserveExistingAsset(string encoded)
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            JObject response = Create(new JValue(encoded));
            Assert.IsFalse((bool)response["success"], response.ToString());
            Assert.AreEqual(99, _asset.intValue);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path));
        }

        [TestCase("array_resize", "true")]
        [TestCase("array_resize", "{}")]
        [TestCase("array_resize", "[]")]
        [TestCase("array_resize", "1.5")]
        [TestCase("array_resize", "-1")]
        [TestCase("array_resize", "2147483648")]
        [TestCase("set", "true")]
        [TestCase("set", "{}")]
        [TestCase("set", "[]")]
        [TestCase("set", "1.5")]
        [TestCase("set", "-1")]
        [TestCase("set", "2147483648")]
        [TestCase("set", "null")]
        public void InvalidCreateArraySizePreservesExistingAsset(string op, string encoded)
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            int dirtyCount = EditorUtility.GetDirtyCount(_asset);
            JObject response = Create(
                new JArray(
                    new JObject
                    {
                        ["path"] = op == "set" ? "items.Array.size" : "items",
                        ["op"] = op,
                        ["value"] = JToken.Parse(encoded),
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("invalid_params", response.Value<string>("code"));
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            Assert.AreEqual(99, _asset.intValue);
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            Assert.AreEqual(dirtyCount, EditorUtility.GetDirtyCount(_asset));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("  ")]
        public void BlankCreateResizePathKeepsPartialPatchSuccess(string path)
        {
            JObject response = Create(
                new JArray(
                    new JObject
                    {
                        ["path"] = path,
                        ["op"] = "array_resize",
                        ["value"] = true,
                    },
                    new JObject { ["path"] = "intValue", ["value"] = 42 }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response["data"]["patchResults"][0].Value<bool>("ok"));
            Assert.IsTrue(response["data"]["patchResults"][1].Value<bool>("ok"));
            Assert.AreEqual(42, _asset.intValue);
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
        }

        [Test]
        public void EmptyCreatePatches_PreserveOverwriteAndGuidBehavior()
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            JObject response = Create(new JArray());
            Assert.IsTrue((bool)response["success"], response.ToString());
            Assert.AreEqual(7, _asset.intValue);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CreatePartialPatchesKeepValidNeighborsAndOverwriteIdentity(bool overwrite)
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            _asset.floatValue = 99;
            AssetDatabase.SaveAssetIfDirty(_asset);
            string name = overwrite ? "Existing" : "Created";
            JObject response = JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create",
                        ["typeName"] = typeof(ScriptableObjectContractDefinition).FullName,
                        ["folderPath"] = _root,
                        ["assetName"] = name,
                        ["overwrite"] = overwrite,
                        ["patches"] = new JArray(
                            new JObject { ["path"] = "intValue", ["value"] = 42 },
                            new JObject { ["path"] = "missing", ["value"] = 0 },
                            new JObject
                            {
                                ["path"] = "items",
                                ["op"] = "array_resize",
                                ["value"] = "3",
                            }
                        ),
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            JToken results = response["data"]["patchResults"];
            Assert.IsTrue(results[0].Value<bool>("ok"));
            Assert.IsFalse(results[1].Value<bool>("ok"));
            Assert.IsTrue(results[2].Value<bool>("ok"));
            var created = AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_root + "/" + name + ".asset");
            Assert.IsNotNull(created);
            Assert.AreEqual(42, created.intValue);
            Assert.AreEqual(7f, created.floatValue);
            Assert.AreEqual(3, created.items.Length);
            Assert.AreEqual(response["data"].Value<string>("guid"), AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(created)));
            if (overwrite)
            {
                Assert.AreSame(_asset, created);
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            }
            else
            {
                Assert.AreNotSame(_asset, created);
                Assert.AreEqual(99, _asset.intValue);
                Assert.AreEqual(99f, _asset.floatValue);
            }
            Undo.ClearUndo(created);
        }

        [TestCase("omitted")]
        [TestCase("null")]
        [TestCase("invalidproperty")]
        public void CreateWithoutAppliedPatchesStillResetsDefaultsAndPreservesGuid(string shape)
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            var request = new JObject
            {
                ["action"] = "create",
                ["typeName"] = typeof(ScriptableObjectContractDefinition).FullName,
                ["folderPath"] = _root,
                ["assetName"] = "Existing",
                ["overwrite"] = true,
            };
            if (shape == "null")
                request["patches"] = JValue.CreateNull();
            else if (shape == "invalidproperty")
                request["patches"] = new JArray(new JObject { ["path"] = "missing", ["value"] = 0 });
            JObject response = JObject.FromObject(ManageScriptableObject.HandleCommand(request));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            Assert.AreEqual(7, _asset.intValue);
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            if (shape == "invalidproperty")
                Assert.IsFalse(response["data"]["patchResults"][0].Value<bool>("ok"));
        }

        private JObject ReplaceTypeRequest() =>
            new JObject
            {
                ["action"] = "create",
                ["typeName"] = typeof(ManageScriptableObjectTestDefinition).FullName,
                ["folderPath"] = _root,
                ["assetName"] = "Existing",
                ["overwrite"] = true,
                ["patches"] = new JArray(new JObject { ["path"] = "displayName", ["value"] = "Replacement" }),
            };

        [TestCase("create", false)]
        [TestCase("create", true)]
        [TestCase("stage_save", true)]
        [TestCase("stage_import", true)]
        [TestCase("final_save", false)]
        [TestCase("final_save", true)]
        [TestCase("final_import", false)]
        [TestCase("final_import", true)]
        public void Create_DifferentTypeFailurePreservesOriginal(string phase, bool dirty)
        {
            var holder = ScriptableObject.CreateInstance<ScriptableObjectContractDefinition>();
            holder.objectReference = _asset;
            string holderPath = _root + "/Holder.asset";
            AssetDatabase.CreateAsset(holder, holderPath);
            AssetDatabase.SaveAssetIfDirty(holder);
            string guid = AssetDatabase.AssetPathToGUID(_path);
            string fullPath = Path.Combine(Application.dataPath, _path.Substring("Assets/".Length));
            byte[] bytes = File.ReadAllBytes(fullPath);
            byte[] meta = File.ReadAllBytes(fullPath + ".meta");
            byte[] holderBytes = File.ReadAllBytes(Path.Combine(Application.dataPath, holderPath.Substring("Assets/".Length)));
            string[] entries = Directory.GetFileSystemEntries(Path.GetDirectoryName(fullPath), "*", SearchOption.AllDirectories);
            if (dirty)
            {
                _asset.intValue = 4321;
                _asset.objectReference = _asset;
                _asset.nested.objectReference = holder;
                EditorUtility.SetDirty(_asset);
            }
            bool injected = false;
            ManageScriptableObject.BeforeReplacementOperation = operation =>
            {
                if (operation == phase)
                {
                    injected = true;
                    throw new IOException("Injected replacement " + phase + " failure.");
                }
            };

            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));

            Assert.IsTrue(injected, "The native replacement did not reach the requested failure boundary.");
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("asset_create_failed", response.Value<string>("error"));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            Assert.IsTrue(_asset != null, "The original loaded object was destroyed.");
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path));
            Assert.AreSame(_asset, holder.objectReference);
            Assert.AreEqual(dirty ? 4321 : 99, _asset.intValue);
            Assert.AreEqual(dirty, EditorUtility.IsDirty(_asset));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(fullPath));
            CollectionAssert.AreEqual(meta, File.ReadAllBytes(fullPath + ".meta"));
            CollectionAssert.AreEqual(holderBytes, File.ReadAllBytes(Path.Combine(Application.dataPath, holderPath.Substring("Assets/".Length))));
            CollectionAssert.AreEquivalent(entries, Directory.GetFileSystemEntries(Path.GetDirectoryName(fullPath), "*", SearchOption.AllDirectories));
            CollectionAssert.AreEquivalent(_replacementEntries, ReplacementEntries());
            AssetDatabase.ImportAsset(holderPath, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(holderPath).objectReference);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path));
            Assert.AreEqual(dirty ? 4321 : 99, _asset.intValue, "Refreshing after rollback must retain unsaved values.");
            Assert.AreEqual(dirty, EditorUtility.IsDirty(_asset), "Refreshing after rollback must retain dirty state.");
            if (dirty)
            {
                Assert.AreSame(_asset, _asset.objectReference, "Dirty self references must still point to the original object.");
                Assert.AreSame(holder, _asset.nested.objectReference, "Dirty external references must survive snapshot cleanup.");
            }
        }

        [Test]
        public void Create_DifferentTypeFailureRestoresDirtySubassetsAndCrossReferences()
        {
            var child = ScriptableObject.CreateInstance<ScriptableObjectContractDefinition>();
            child.name = "Child";
            child.intValue = 17;
            AssetDatabase.AddObjectToAsset(child, _asset);
            AssetDatabase.SaveAssetIfDirty(_asset);
            string fullPath = Path.Combine(Application.dataPath, _path.Substring("Assets/".Length));
            byte[] bytes = File.ReadAllBytes(fullPath);
            byte[] meta = File.ReadAllBytes(fullPath + ".meta");
            _asset.intValue = 4321;
            _asset.objectReference = _asset;
            _asset.nested.objectReference = child;
            child.intValue = 8765;
            child.objectReference = _asset;
            child.nested.objectReference = child;
            EditorUtility.SetDirty(_asset);
            EditorUtility.SetDirty(child);
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase == "final_import")
                    throw new IOException("Injected failure with dirty original subassets.");
            };

            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(response["data"].Value<bool>("originalRestored"), response.ToString());
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path));
            CollectionAssert.Contains(AssetDatabase.LoadAllAssetsAtPath(_path), child);
            Assert.AreEqual(4321, _asset.intValue);
            Assert.AreEqual(8765, child.intValue);
            Assert.IsTrue(EditorUtility.IsDirty(_asset));
            Assert.IsTrue(EditorUtility.IsDirty(child));
            Assert.AreSame(_asset, _asset.objectReference);
            Assert.AreSame(child, _asset.nested.objectReference);
            Assert.AreSame(_asset, child.objectReference);
            Assert.AreSame(child, child.nested.objectReference);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(fullPath));
            CollectionAssert.AreEqual(meta, File.ReadAllBytes(fullPath + ".meta"));
        }

        [TestCase("guid", false, false)]
        [TestCase("instanceID", false, false)]
        [TestCase("guid", false, true)]
        [TestCase("instanceID", false, true)]
        [TestCase("guid", true, false)]
        [TestCase("instanceID", true, false)]
        public void Create_DifferentTypeRejectsRetainedOriginalReferences(string referenceKind, bool nested, bool failAfterPatching)
        {
            AssetDatabase.DeleteAsset(_path);
            var original = ScriptableObject.CreateInstance<ManageScriptableObjectTestDefinition>();
            AssetDatabase.CreateAsset(original, _path);
            AssetDatabase.SaveAssetIfDirty(original);
            string guid = AssetDatabase.AssetPathToGUID(_path);
            var reference = referenceKind == "guid" ? new JObject { ["guid"] = guid } : new JObject { ["instanceID"] = original.GetInstanceIDCompat() };
            var request = ReplaceTypeRequest();
            request["typeName"] = typeof(ScriptableObjectContractDefinition).FullName;
            request["patches"] = new JArray(
                nested
                    ? new JObject
                    {
                        ["path"] = "nested",
                        ["value"] = new JObject { ["objectReference"] = reference, ["text"] = "Valid sibling" },
                    }
                    : new JObject { ["path"] = "objectReference", ["ref"] = reference },
                new JObject { ["path"] = "intValue", ["value"] = 321 }
            );
            bool rejectedBeforeCommit = false;
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase != "final_import")
                    return;
                var candidate = AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path);
                rejectedBeforeCommit = (nested ? candidate.nested.objectReference : candidate.objectReference) == null;
                if (failAfterPatching)
                    throw new IOException("Injected failure after reference patch validation.");
            };

            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(request));

            Assert.IsTrue(rejectedBeforeCommit, "A candidate cannot retain a reference to the original that will be deleted on commit.");
            if (failAfterPatching)
            {
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.IsTrue(response["data"].Value<bool>("originalRestored"), response.ToString());
                Assert.AreSame(original, AssetDatabase.LoadAssetAtPath<ManageScriptableObjectTestDefinition>(_path));
                Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
                return;
            }
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(
                nested,
                response["data"]["patchResults"][0].Value<bool>("ok"),
                "A nested mapping keeps its valid sibling; a direct rejected reference fails."
            );
            Assert.IsTrue(response["data"]["patchResults"][1].Value<bool>("ok"));
            var replacement = AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path);
            Assert.AreEqual(321, replacement.intValue);
            if (nested)
                Assert.AreEqual("Valid sibling", replacement.nested.text);
            using var serialized = new SerializedObject(replacement);
#if UNITY_6000_4_OR_NEWER
            Assert.AreEqual(default(EntityId), serialized.FindProperty(nested ? "nested.objectReference" : "objectReference").objectReferenceEntityIdValue);
#else
            Assert.AreEqual(0, serialized.FindProperty(nested ? "nested.objectReference" : "objectReference").objectReferenceInstanceIDValue);
#endif
        }

        [Test]
        public void Create_DifferentTypeSuccessKeepsReplacementGuidContractAndPatches()
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            string directory = Path.Combine(Application.dataPath, _root.Substring("Assets/".Length));
            string[] entries = Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories);
            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            string replacementGuid = AssetDatabase.AssetPathToGUID(_path);
            Assert.IsNotEmpty(replacementGuid);
            Assert.AreNotEqual(guid, replacementGuid);
            Assert.AreEqual(replacementGuid, response["data"].Value<string>("guid"));
            var replacement = AssetDatabase.LoadAssetAtPath<ManageScriptableObjectTestDefinition>(_path);
            Assert.IsNotNull(replacement);
            Assert.AreEqual("Existing", replacement.name);
            Assert.AreEqual("Replacement", replacement.DisplayName);
            Assert.IsFalse(EditorUtility.IsDirty(replacement));
            Assert.IsTrue(_asset == null, "The replaced object should be removed only after a successful replacement.");
            CollectionAssert.AreEquivalent(entries, Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories));
            CollectionAssert.AreEquivalent(_replacementEntries, ReplacementEntries());
        }

        [Test]
        public void Create_DifferentTypeSuccessDoesNotSaveUnrelatedDirtyAssets()
        {
            var unrelated = ScriptableObject.CreateInstance<ScriptableObjectContractDefinition>();
            string path = _root + "/Unrelated.asset";
            AssetDatabase.CreateAsset(unrelated, path);
            AssetDatabase.SaveAssetIfDirty(unrelated);
            string fullPath = Path.Combine(Application.dataPath, path.Substring("Assets/".Length));
            byte[] bytes = File.ReadAllBytes(fullPath);
            unrelated.intValue = 1234;
            EditorUtility.SetDirty(unrelated);

            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(EditorUtility.IsDirty(unrelated));
            Assert.AreEqual(1234, unrelated.intValue);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(fullPath));
        }

        [TestCase("stage_save", false)]
        [TestCase("final_save", false)]
        [TestCase("final_import", true)]
        public void ReplacementPreservesPeerDirtinessOrMetadata(string hook, bool meta)
        {
            bool reached = false;
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase != hook)
                    return;
                reached = true;
                if (meta)
                    File.AppendAllText(AssetDatabase.GetAssetPath(_asset) + ".meta", "\n# peer\n");
                else
                {
                    _asset.intValue = 77;
                    EditorUtility.SetDirty(_asset);
                }
            };
            var result = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            Assert.IsTrue(reached, result.ToString());
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(_asset != null);
            if (meta)
                Assert.That(File.ReadAllText(AssetDatabase.GetAssetPath(_asset) + ".meta"), Does.Contain("# peer"));
            else
            {
                Assert.AreEqual(77, _asset.intValue);
                Assert.IsTrue(EditorUtility.IsDirty(_asset));
            }
        }

        [Test]
        public void ReplacementDoesNotDeleteUnownedStagingFiles()
        {
            string peer = null;
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase != "create")
                    return;
                string staging = Array.Find(ReplacementEntries(), p => Array.IndexOf(_replacementEntries, p) < 0);
                peer = Path.Combine(staging, "new", "Existing.asset");
                File.WriteAllText(peer, "other writer");
            };
            var result = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual("other writer", File.ReadAllText(peer));
        }

        [Test]
        public void Create_DifferentTypePartialStageFailureCleansUnregisteredFiles()
        {
            string directory = Path.Combine(Application.dataPath, _root.Substring("Assets/".Length));
            string[] entries = Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories);
            string guid = AssetDatabase.AssetPathToGUID(_path);
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase != "create_partial")
                    return;
                string staging = Array.Find(Directory.GetDirectories(Application.dataPath, "__mcp_so_replacement_*"), path =>
                    Array.IndexOf(_replacementEntries, path) < 0
                );
                string partial = Path.Combine(staging, "new", "Existing.asset");
                File.WriteAllText(partial, "partial native asset output");
                File.WriteAllText(partial + ".meta", "partial native metadata");
                throw new IOException("Injected failure after partial file output.");
            };

            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue(response["data"].Value<bool>("originalRestored"), response.ToString());
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(_path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            CollectionAssert.AreEquivalent(entries, Directory.GetFileSystemEntries(directory, "*", SearchOption.AllDirectories));
            CollectionAssert.AreEquivalent(_replacementEntries, ReplacementEntries());
        }

        [Test]
        public void FailedRollbackLeavesPeerMetadataAtVacatedStage()
        {
            string peer = null;
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase == "rollback_restore")
                {
                    peer = AssetDatabase.GetAssetPath(_asset).Replace("/original/", "/new/") + ".meta";
                    File.WriteAllText(peer, "peer");
                }
                if (phase == "final_import" || phase == "rollback_restore")
                    throw new IOException("Blocked " + phase);
            };
            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsNotNull(peer, response.ToString());
            Assert.That(File.ReadAllText(peer), Is.EqualTo("peer"));
        }

        [Test]
        public void Create_DifferentTypeBlockedRollbackReportsRetainedOriginal()
        {
            string guid = AssetDatabase.AssetPathToGUID(_path);
            string fullPath = Path.Combine(Application.dataPath, _path.Substring("Assets/".Length));
            byte[] bytes = File.ReadAllBytes(fullPath);
            byte[] meta = File.ReadAllBytes(fullPath + ".meta");
            _asset.intValue = 4321;
            EditorUtility.SetDirty(_asset);
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase == "final_import" || phase == "rollback_restore")
                    throw new IOException("Injected blocked " + phase + ".");
            };

            var response = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response["data"].Value<bool>("originalRestored"));
            string recoveryPath = response["data"].Value<string>("recoveryPath");
            Assert.IsNotEmpty(recoveryPath, response.ToString());
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(recoveryPath));
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(recoveryPath));
            Assert.AreEqual(4321, _asset.intValue);
            Assert.IsTrue(EditorUtility.IsDirty(_asset));
            string recoveryFullPath = Path.Combine(Application.dataPath, recoveryPath.Substring("Assets/".Length));
            Assert.IsTrue(File.Exists(recoveryFullPath), response.ToString());
            Assert.IsTrue(File.Exists(recoveryFullPath + ".meta"), response.ToString());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(recoveryFullPath));
            CollectionAssert.AreEqual(meta, File.ReadAllBytes(recoveryFullPath + ".meta"));
            Assert.That(response["data"].Value<string>("rollbackError"), Does.Contain("rollback_restore"));
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            Assert.AreSame(_asset, AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(recoveryPath));
            Assert.AreEqual(4321, _asset.intValue);
            Assert.IsTrue(EditorUtility.IsDirty(_asset));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(recoveryFullPath));
            CollectionAssert.AreEqual(meta, File.ReadAllBytes(recoveryFullPath + ".meta"));
        }

        [TestCase("missing")]
        [TestCase("wrong")]
        [TestCase("abstract")]
        public void InvalidType_DoesNotCreateFolders(string selection)
        {
            string type =
                selection == "missing" ? "NoSuchScriptableObjectType_Contract"
                : selection == "wrong" ? typeof(Material).FullName
                : typeof(AbstractScriptableObjectContractDefinition).FullName;
            string folder = _root + "/Rejected/Nested";
            JObject response = JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create",
                        ["typeName"] = type,
                        ["folderPath"] = folder,
                        ["assetName"] = "New",
                    }
                )
            );
            Assert.IsFalse((bool)response["success"], response.ToString());
            Assert.IsFalse(AssetDatabase.IsValidFolder(_root + "/Rejected"));
        }

        [Test]
        public void FolderPreparationFailurePreservesPreexistingContent()
        {
            string parent = _root + "/Existing";
            Assert.IsNotEmpty(AssetDatabase.CreateFolder(_root, "Existing"));
            string guid = AssetDatabase.AssetPathToGUID(parent);
            string occupied = parent + "/Occupied";
            string physical = Path.Combine(Application.dataPath, occupied.Substring("Assets/".Length));
            File.WriteAllText(physical, "retain existing content");
            AssetDatabase.ImportAsset(occupied, ImportAssetOptions.ForceSynchronousImport);
            string occupiedGuid = AssetDatabase.AssetPathToGUID(occupied);

            var response = JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create",
                        ["typeName"] = typeof(ScriptableObjectContractDefinition).FullName,
                        ["folderPath"] = occupied + "/Nested",
                        ["assetName"] = "Rejected",
                    }
                )
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(parent));
            Assert.AreEqual(occupiedGuid, AssetDatabase.AssetPathToGUID(occupied));
            Assert.AreEqual("retain existing content", File.ReadAllText(physical));
            Assert.IsFalse(Directory.Exists(physical + "/Nested"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SameValuePatch_PreservesDiskBytesAndDirtyState(bool alreadyDirty)
        {
            byte[] bytes = File.ReadAllBytes(_path);
            if (alreadyDirty)
            {
                _asset.textValue = "pending user edit";
                EditorUtility.SetDirty(_asset);
            }
            int dirty = EditorUtility.GetDirtyCount(_asset);
            var response = Modify(new JObject { ["path"] = "intValue", ["value"] = _asset.intValue });
            var receipt = response["data"]["results"][0];
            Assert.AreEqual("skipped", (string)receipt["status"], response.ToString());
            Assert.AreEqual("unchanged", (string)receipt["skip_reason"]);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(_asset));
            Assert.AreEqual(alreadyDirty, EditorUtility.IsDirty(_asset));
            Assert.AreEqual(alreadyDirty ? "pending user edit" : "fixture", _asset.textValue);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ChangedPatch_DefersSaveForExistingDirtyMainOrSubAsset(bool dirtySubAsset)
        {
            var pending = _asset;
            if (dirtySubAsset)
            {
                pending = ScriptableObject.CreateInstance<ScriptableObjectContractDefinition>();
                AssetDatabase.AddObjectToAsset(pending, _asset);
                EditorUtility.SetDirty(_asset);
                AssetDatabase.SaveAssetIfDirty(_asset);
            }
            byte[] bytes = File.ReadAllBytes(_path);
            pending.textValue = "pending user edit";
            EditorUtility.SetDirty(pending);

            var response = Modify(new JObject { ["path"] = "intValue", ["value"] = 42 });
            Assert.AreEqual("applied", (string)response["data"]["results"][0]["status"], response.ToString());
            Assert.That((string)response["data"]["warnings"][0], Does.Contain("unsaved"));
            Assert.AreEqual(42, _asset.intValue);
            Assert.AreEqual("pending user edit", pending.textValue);
            Assert.IsTrue(EditorUtility.IsDirty(_asset));
            Assert.IsTrue(EditorUtility.IsDirty(pending));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
        }

        [Test]
        public void IndexedGrowth_WithSameLeafValue_SavesPreviouslyCleanAsset()
        {
            byte[] bytes = File.ReadAllBytes(_path);
            var response = Modify(new JObject { ["path"] = "materials[3]", ["ref"] = JValue.CreateNull() });
            Assert.AreEqual("applied", (string)response["data"]["results"][0]["status"], response.ToString());
            Assert.AreEqual(4, _asset.materials.Length);
            Assert.IsFalse(EditorUtility.IsDirty(_asset));
            CollectionAssert.AreNotEqual(bytes, File.ReadAllBytes(_path));
        }

        [Test]
        public void MissingSetValue_DoesNotGrowArray()
        {
            JObject response = Modify(new JObject { ["path"] = "items[3]" });
            Assert.IsFalse((bool)response["data"]["results"][0]["ok"]);
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            JObject dryRun = Modify(new JObject { ["path"] = "items[3]" }, true);
            Assert.IsFalse((bool)dryRun["data"]["valid"]);
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
        }

        [Test]
        public void ValidSet_StillGrowsArray()
        {
            JObject response = Modify(new JObject { ["path"] = "items[3]", ["value"] = 0 });
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(4, _asset.items.Length);
            Assert.AreEqual(0, _asset.items[3]);
        }

        [TestCase("items[3]")]
        [TestCase("groups[2].numbers[3]")]
        [TestCase("groups[2].missing")]
        public void InvalidIndexedSet_DoesNotGrowAnyArray(string path)
        {
            var patch = new JObject { ["path"] = path, ["value"] = "not-a-number" };
            int dirty = EditorUtility.GetDirtyCount(_asset);
            byte[] bytes = File.ReadAllBytes(_path);
            var preview = Modify(patch, true);
            Assert.IsFalse((bool)preview["data"]["valid"], preview.ToString());
            var response = Modify(patch);
            Assert.IsFalse((bool)response["data"]["results"][0]["ok"], response.ToString());
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            Assert.AreEqual(1, _asset.groups.Length);
            CollectionAssert.AreEqual(new[] { 1, 2 }, _asset.groups[0].numbers);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(_asset));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
        }

        [Test]
        public void AllInvalidBulkElements_DoNotResizeOrWrite()
        {
            int dirty = EditorUtility.GetDirtyCount(_asset);
            var response = Modify(new JObject { ["path"] = "items", ["value"] = new JArray("bad", "bad", "bad", "bad") });
            Assert.IsFalse((bool)response["data"]["results"][0]["ok"], response.ToString());
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(_asset));
        }

        [Test]
        public void InvalidIndexedObjectReference_DoesNotGrowArrayOrWriteSibling()
        {
            int dirty = EditorUtility.GetDirtyCount(_asset);
            var patch = new JObject
            {
                ["path"] = "materials[3]",
                ["ref"] = new JObject { ["path"] = _root + "/Missing.mat" },
            };
            var preview = Modify(patch, true);
            Assert.IsFalse((bool)preview["data"]["valid"], preview.ToString());
            var response = Modify(patch);
            Assert.IsFalse((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(2, _asset.materials.Length);
            Assert.IsNull(_asset.materials[0]);
            Assert.IsNull(_asset.materials[1]);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(_asset));
        }

        [TestCase("groups[2].numbers[3]", "Integer")]
        [TestCase("groups[2].objectReference", "ObjectReference")]
        public void DryRun_EmptyNestedArrayChecksNewLeafAndPreservesPendingEdits(string path, string propertyType)
        {
            byte[] bytes = File.ReadAllBytes(_path);
            _asset.groups = Array.Empty<ScriptableObjectContractNested>();
            EditorUtility.SetDirty(_asset);
            int dirty = EditorUtility.GetDirtyCount(_asset);
            var patch = new JObject { ["path"] = path };
            if (propertyType == "Integer")
                patch["value"] = 73;
            else
                patch["ref"] = new JObject { ["path"] = _path };

            var preview = Modify(patch, true);
            Assert.IsTrue((bool)preview["data"]["valid"], preview.ToString());
            Assert.AreEqual(propertyType, (string)preview["data"]["validationResults"][0]["propertyType"]);
            Assert.IsEmpty(_asset.groups);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(_asset));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));

            var applied = Modify(patch);
            Assert.IsTrue((bool)applied["data"]["results"][0]["ok"], applied.ToString());
            if (propertyType == "Integer")
                Assert.AreEqual(73, _asset.groups[2].numbers[3]);
            else
                Assert.AreSame(_asset, _asset.groups[2].objectReference);
        }

        [Test]
        public void InvalidNestedBulkChild_PreservesItsArrayAndAppliesValidSibling()
        {
            var response = Modify(
                new JObject
                {
                    ["path"] = "nested",
                    ["value"] = new JObject { ["numbers"] = new JArray("bad", "bad", "bad"), ["text"] = "accepted" },
                }
            );
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            CollectionAssert.AreEqual(new[] { 1, 2 }, _asset.nested.numbers);
            Assert.AreEqual("accepted", _asset.nested.text);
        }

        [Test]
        public void FailedIndexedPatch_DoesNotDiscardValidNeighborPatches()
        {
            var response = ModifyMany(
                new JArray(
                    new JObject { ["path"] = "intValue", ["value"] = 42 },
                    new JObject { ["path"] = "items[3]", ["value"] = "bad" },
                    new JObject { ["path"] = "textValue", ["value"] = "accepted" }
                )
            );
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.IsFalse((bool)response["data"]["results"][1]["ok"], response.ToString());
            Assert.IsTrue((bool)response["data"]["results"][2]["ok"], response.ToString());
            Assert.AreEqual(42, _asset.intValue);
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            Assert.AreEqual("accepted", _asset.textValue);
        }

        [Test]
        public void PartiallyValidBulkElements_KeepValidWritesAndRejectedValues()
        {
            var response = Modify(new JObject { ["path"] = "items", ["value"] = new JArray(42, "bad", 99) });
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            CollectionAssert.AreEqual(new[] { 42, 8, 99 }, _asset.items);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DryRun_OrderedArrayPatchesRetainOnlySuccessfulProjection(bool alreadyDirty)
        {
            byte[] bytes = File.ReadAllBytes(_path);
            if (alreadyDirty)
            {
                _asset.textValue = "unsaved";
                EditorUtility.SetDirty(_asset);
            }
            int dirty = EditorUtility.GetDirtyCount(_asset);
            var patches = new JArray(
                new JObject { ["path"] = "groups[2].numbers[0]", ["value"] = 7 },
                new JObject { ["path"] = "groups[2].numbers.Array.size", ["value"] = 2 },
                new JObject { ["path"] = "groups[4].missing", ["value"] = 0 },
                new JObject
                {
                    ["path"] = "groups[4].numbers",
                    ["op"] = "array_resize",
                    ["value"] = 2,
                },
                new JObject
                {
                    ["path"] = "groups[2].numbers",
                    ["op"] = "array_resize",
                    ["value"] = 3,
                }
            );

            var preview = ModifyMany(patches, true);
            Assert.IsFalse((bool)preview["data"]["valid"], preview.ToString());
            CollectionAssert.AreEqual(new[] { true, true, false, false, true }, preview["data"]["validationResults"].Values<bool>("ok"));
            Assert.AreEqual(2, (int)preview["data"]["validationResults"][4]["currentSize"]);
            Assert.AreEqual(1, _asset.groups.Length);
            CollectionAssert.AreEqual(new[] { 1, 2 }, _asset.groups[0].numbers);
            Assert.AreEqual(alreadyDirty ? "unsaved" : "fixture", _asset.textValue);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(_asset));
            Assert.AreEqual(alreadyDirty, EditorUtility.IsDirty(_asset));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));

            var applied = ModifyMany(patches);
            CollectionAssert.AreEqual(preview["data"]["validationResults"].Values<bool>("ok"), applied["data"]["results"].Values<bool>("ok"));
            Assert.AreEqual(3, _asset.groups.Length);
            Assert.AreEqual(3, _asset.groups[2].numbers.Length);
            Assert.AreEqual(7, _asset.groups[2].numbers[0]);
        }

        [Test]
        public void DryRunIndexedGrowth_DoesNotWriteArrayOrDirtyAsset()
        {
            int dirty = EditorUtility.GetDirtyCount(_asset);
            var response = Modify(new JObject { ["path"] = "items[3]", ["value"] = 42 }, true);
            Assert.IsTrue((bool)response["data"]["valid"], response.ToString());
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            Assert.AreEqual(dirty, EditorUtility.GetDirtyCount(_asset));
        }

        [Test]
        public void AcceptedPatchesRemainUndoableWithRejectedGrowthBetweenThem()
        {
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            var response = ModifyMany(
                new JArray(
                    new JObject { ["path"] = "intValue", ["value"] = 42 },
                    new JObject { ["path"] = "items[3]", ["value"] = "bad" },
                    new JObject { ["path"] = "textValue", ["value"] = "accepted" }
                )
            );
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.IsTrue((bool)response["data"]["results"][2]["ok"], response.ToString());
            Assert.AreEqual(42, _asset.intValue);
            Assert.AreEqual("accepted", _asset.textValue);
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(group);
            Undo.PerformUndo();
            Assert.AreEqual(99, _asset.intValue);
            Assert.AreEqual("fixture", _asset.textValue);
            CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            Undo.IncrementCurrentGroup();
        }

        [TestCase("2147483648")]
        [TestCase("-2147483649")]
        [TestCase("1e100")]
        public void Int32Overflow_IsRejectedInApplyAndDryRun(string number)
        {
            JObject patch = new JObject { ["path"] = "intValue", ["value"] = JToken.Parse(number) };
            JObject response = Modify(patch);
            Assert.IsFalse((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(99, _asset.intValue);
            JObject dryRun = Modify(patch, true);
            Assert.IsFalse((bool)dryRun["data"]["valid"], dryRun.ToString());
            Assert.AreEqual(99, _asset.intValue);
        }

        [TestCase("inSlope", "inTangent", "Infinity")]
        [TestCase("outSlope", "outTangent", "-Infinity")]
        public void CurveTangent_NullSlopeFallsBackToInfiniteAlias(string slope, string alias, string value)
        {
            // Given a null primary slope and an explicitly infinite alias.
            var key = new JObject
            {
                ["time"] = 0,
                ["value"] = 1,
                [slope] = JValue.CreateNull(),
                [alias] = value,
            };
            var patch = new JObject { ["path"] = "curveValue", ["value"] = new JArray(key) };
            // When the patch crosses the actual ScriptableObject modification boundary.
            var response = Modify(patch);
            // Then the alias is preserved, rather than becoming zero or rejecting a stepped tangent.
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            float tangent = slope == "inSlope" ? _asset.curveValue.keys[0].inTangent : _asset.curveValue.keys[0].outTangent;
            Assert.AreEqual(value == "Infinity" ? float.PositiveInfinity : float.NegativeInfinity, tangent);
        }

        [TestCase("inSlope", "Infinity")]
        [TestCase("outTangent", "-Infinity")]
        public void CurveTangent_DryRunAcceptsInfiniteTangentWithoutWrite(string field, string value)
        {
            // Given a valid infinite tangent and an existing serialized curve.
            var patch = new JObject
            {
                ["path"] = "curveValue",
                ["value"] = new JArray(
                    new JObject
                    {
                        ["time"] = 0,
                        ["value"] = 1,
                        [field] = value,
                    }
                ),
            };
            // When checking the patch without applying it.
            var response = Modify(patch, true);
            // Then validation accepts stepped tangents while preserving the existing curve.
            Assert.IsTrue((bool)response["data"]["valid"], response.ToString());
            Assert.AreEqual(2, _asset.curveValue.length);
            Assert.AreEqual(7, _asset.curveValue.keys[0].value);
            Assert.AreEqual(8, _asset.curveValue.keys[1].value);
        }

        [TestCase("9223372036854775808")]
        [TestCase("-9223372036854775809")]
        public void LongOverflow_IsRejectedWithoutWrite(string number)
        {
            JObject response = Modify(new JObject { ["path"] = "longValue", ["value"] = JToken.Parse(number) });
            Assert.IsFalse((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(7, _asset.longValue);
        }

        [TestCase("2147483648")]
        [TestCase("9223372036854775807")]
        [TestCase("-9223372036854775808")]
        public void LongField_PreservesFullSignedRange(string number)
        {
            var serialized = new SerializedObject(_asset);
            var property = serialized.FindProperty("longValue");
            Assert.AreEqual(SerializedPropertyType.Integer, property.propertyType);
            Assert.AreEqual("long", property.type);
            JObject response = Modify(new JObject { ["path"] = "longValue", ["value"] = JToken.Parse(number) });
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(long.Parse(number), _asset.longValue);
        }

        [Test]
        public void SupportedScalarControls_RetainIntegerStringFalseAndStringNull()
        {
            Assert.IsTrue((bool)Modify(new JObject { ["path"] = "intValue", ["value"] = "42" })["data"]["results"][0]["ok"]);
            Assert.AreEqual(42, _asset.intValue);
            Assert.IsTrue((bool)Modify(new JObject { ["path"] = "enabledValue", ["value"] = false })["data"]["results"][0]["ok"]);
            Assert.IsFalse(_asset.enabledValue);
            Assert.IsTrue((bool)Modify(new JObject { ["path"] = "textValue", ["value"] = JValue.CreateNull() })["data"]["results"][0]["ok"]);
            Assert.IsTrue(string.IsNullOrEmpty(_asset.textValue));
        }

        [TestCase("-2.75")]
        [TestCase("2.0")]
        [TestCase("\"4.75\"")]
        [TestCase("\"4e0\"")]
        public void FractionalOrExponentIntegerInputs_AreRejectedWithoutWrite(string encoded)
        {
            var patch = new JObject { ["path"] = "intValue", ["value"] = JToken.Parse(encoded) };
            JObject response = Modify(patch);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(response["data"]["results"][0].Value<bool>("ok"), response.ToString());
            Assert.AreEqual(99, _asset.intValue);
            JObject dryRun = Modify(patch, true);
            Assert.IsTrue(dryRun.Value<bool>("success"), dryRun.ToString());
            Assert.IsFalse(dryRun["data"].Value<bool>("valid"), dryRun.ToString());
            Assert.AreEqual(99, _asset.intValue);
        }

        [TestCase("1.2345678901234567", false)]
        [TestCase("16777217", false)]
        [TestCase("1e100", false)]
        [TestCase("1.2345678901234567", true)]
        [TestCase("1e100", true)]
        public void DoubleField_PreservesPrecisionAndRange(string number, bool asString)
        {
            using var serialized = new SerializedObject(_asset);
            var property = serialized.FindProperty("doubleValue");
            Assert.AreEqual(SerializedPropertyType.Float, property.propertyType);
            Assert.AreEqual("double", property.type);
            JToken value = asString ? new JValue(number) : JToken.Parse(number);
            JObject response = Modify(new JObject { ["path"] = "doubleValue", ["value"] = value });
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            double expected = double.Parse(number, System.Globalization.CultureInfo.InvariantCulture);
            Assert.AreEqual(expected, _asset.doubleValue);
            serialized.Update();
            Assert.AreEqual(expected, serialized.FindProperty("doubleValue").doubleValue);
        }

        [TestCase("1.25", false)]
        [TestCase("0", false)]
        [TestCase("-2.5", false)]
        [TestCase("1.25", true)]
        [TestCase("0", true)]
        [TestCase("-2.5", true)]
        public void FloatField_PreservesExistingNumericAndStringInputs(string number, bool asString)
        {
            float expected = float.Parse(number, System.Globalization.CultureInfo.InvariantCulture);
            JToken value = asString ? new JValue(number) : JToken.Parse(number);
            JObject response = Modify(new JObject { ["path"] = "floatValue", ["value"] = value });
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(expected, _asset.floatValue);
        }

        [TestCase("null")]
        [TestCase("\"invalid\"")]
        [TestCase("\"NaN\"")]
        [TestCase("true")]
        [TestCase("{}")]
        [TestCase("[]")]
        public void MalformedDoubleValues_DoNotWrite(string encoded)
        {
            JObject response = Modify(new JObject { ["path"] = "doubleValue", ["value"] = JToken.Parse(encoded) });
            Assert.IsFalse((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(7, _asset.doubleValue);
        }

        private JObject ModifyMany(JArray patches, bool dryRun = false) =>
            JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "modify",
                        ["target"] = new JObject { ["path"] = _path },
                        ["patches"] = patches,
                        ["dryRun"] = dryRun,
                    }
                )
            );

        [TestCase("4")]
        [TestCase(" +4 ")]
        public void SupportedIntegerStringResize_PreservesExactSize(string value)
        {
            var response = Modify(
                new JObject
                {
                    ["path"] = "items",
                    ["op"] = "array_resize",
                    ["value"] = value,
                }
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(4, _asset.items.Length);
        }

        [TestCase("4.75")]
        [TestCase("4e0")]
        public void DecimalOrExponentStringResize_RejectsWholeRequestWithoutWrite(string value)
        {
            var patches = new JArray(
                new JObject { ["path"] = "intValue", ["value"] = 0 },
                new JObject
                {
                    ["path"] = "items",
                    ["op"] = "array_resize",
                    ["value"] = value,
                }
            );
            foreach (bool dryRun in new[] { false, true })
            {
                JObject response = ModifyMany(patches, dryRun);
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual("invalid_params", response.Value<string>("error"));
                Assert.AreEqual(99, _asset.intValue);
                CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
            }
        }

        [TestCase("items", "array_resize", "1048577")]
        [TestCase("items.Array.size", "set", "1048577")]
        [TestCase("items", "array_resize", "2147483648")]
        [TestCase("items", "array_resize", "9223372036854775808")]
        [TestCase("items[2147483647]", "set", "0")]
        [TestCase("items[9999999999999999999999999]", "set", "0")]
        [TestCase("groups[2].numbers[1048576]", "set", "0")]
        public void ExcessiveGrowth_RejectsWholeRequestBeforeFirstPatch(string path, string op, string value)
        {
            var patches = new JArray(
                new JObject { ["path"] = "intValue", ["value"] = 0 },
                new JObject
                {
                    ["path"] = path,
                    ["op"] = op,
                    ["value"] = JToken.Parse(value),
                }
            );
            foreach (bool dryRun in new[] { false, true })
            {
                var response = ModifyMany(patches, dryRun);
                Assert.IsFalse((bool)response["success"], response.ToString());
                Assert.AreEqual(99, _asset.intValue);
                CollectionAssert.AreEqual(new[] { 7, 8 }, _asset.items);
                Assert.AreEqual(1, _asset.groups.Length);
            }
        }

        [Test]
        public void RepeatedShrinkRegrow_DoesNotRefundRequestBudget()
        {
            var patches = new JArray(new JObject { ["path"] = "intValue", ["value"] = 0 });
            for (int i = 0; i < 3; i++)
            {
                patches.Add(
                    new JObject
                    {
                        ["path"] = "items",
                        ["op"] = "array_resize",
                        ["value"] = 1048576,
                    }
                );
                patches.Add(
                    new JObject
                    {
                        ["path"] = "items",
                        ["op"] = "array_resize",
                        ["value"] = 0,
                    }
                );
            }
            Assert.IsFalse((bool)ModifyMany(patches)["success"]);
            Assert.AreEqual(99, _asset.intValue);
            Assert.AreEqual(2, _asset.items.Length);
        }

        [Test]
        public void PlannedNestedCopies_AreChargedBeforeAnyMutation()
        {
            var patches = new JArray(
                new JObject
                {
                    ["path"] = "groups[0].numbers",
                    ["op"] = "array_resize",
                    ["value"] = 200000,
                },
                new JObject
                {
                    ["path"] = "groups",
                    ["op"] = "array_resize",
                    ["value"] = 600,
                }
            );
            Assert.IsFalse((bool)ModifyMany(patches)["success"]);
            Assert.AreEqual(2, _asset.groups[0].numbers.Length);
            Assert.AreEqual(1, _asset.groups.Length);
        }

        [Test]
        public void CopiedStrings_AreBoundedWithoutLargeAllocation()
        {
            _asset.groups[0].text = new string('x', 2048);
            var response = Modify(
                new JObject
                {
                    ["path"] = "groups",
                    ["op"] = "array_resize",
                    ["value"] = 65536,
                }
            );
            Assert.IsFalse((bool)response["success"], response.ToString());
            Assert.AreEqual(1, _asset.groups.Length);
        }

        [Test]
        public void ExpensiveFirstElement_IsBudgetedEvenWhenLastElementIsCheap()
        {
            _asset.groups = new[]
            {
                new ScriptableObjectContractNested { numbers = new int[1000], text = "first" },
                new ScriptableObjectContractNested { numbers = new int[0], text = "last" },
            };
            var response = Modify(
                new JObject
                {
                    ["path"] = "groups",
                    ["op"] = "array_resize",
                    ["value"] = 3000,
                }
            );
            Assert.IsFalse((bool)response["success"], response.ToString());
            Assert.AreEqual(2, _asset.groups.Length);
        }

        [Test]
        public void ManagedReferenceDescendants_UseTheSameCopyBudget()
        {
            _asset.managed[0].numbers = new int[1000];
            var response = Modify(
                new JObject
                {
                    ["path"] = "managed",
                    ["op"] = "array_resize",
                    ["value"] = 3000,
                }
            );
            Assert.IsFalse((bool)response["success"], response.ToString());
            Assert.AreEqual(1, _asset.managed.Length);
            response = Modify(new JObject { ["path"] = "managed[0].numbers[1000]", ["value"] = 9 });
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.AreEqual(9, _asset.managed[0].numbers[1000]);
        }

        [Test]
        public void OversizedCreate_PreservesOverwriteAndDoesNotCreateFolder()
        {
            var patch = new JArray(
                new JObject
                {
                    ["path"] = "items",
                    ["op"] = "array_resize",
                    ["value"] = 1048577,
                }
            );
            string guid = AssetDatabase.AssetPathToGUID(_path);
            Assert.IsFalse((bool)Create(patch)["success"]);
            Assert.AreEqual(99, _asset.intValue);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            string folder = _root + "/RejectedGrowth/Nested";
            var response = JObject.FromObject(
                ManageScriptableObject.HandleCommand(
                    new JObject
                    {
                        ["action"] = "create",
                        ["typeName"] = typeof(ScriptableObjectContractDefinition).FullName,
                        ["folderPath"] = folder,
                        ["assetName"] = "New",
                        ["patches"] = patch,
                    }
                )
            );
            Assert.IsFalse((bool)response["success"]);
            Assert.IsFalse(AssetDatabase.IsValidFolder(_root + "/RejectedGrowth"));
        }

        [Test]
        public void SmallNestedMappingsAndMultipleIndexedPrefixes_StillApply()
        {
            var response = ModifyMany(
                new JArray(
                    new JObject
                    {
                        ["path"] = "nested",
                        ["value"] = new JObject { ["numbers"] = new JArray(3, 4, 5) },
                    },
                    new JObject { ["path"] = "groups[1].numbers[3]", ["value"] = 9 }
                )
            );
            Assert.IsTrue((bool)response["success"], response.ToString());
            Assert.IsTrue((bool)response["data"]["results"][0]["ok"], response.ToString());
            Assert.IsTrue((bool)response["data"]["results"][1]["ok"], response.ToString());
            CollectionAssert.AreEqual(new[] { 3, 4, 5 }, _asset.nested.numbers);
            Assert.AreEqual(2, _asset.groups.Length);
            Assert.AreEqual(9, _asset.groups[1].numbers[3]);
        }

        [Test]
        public void CreateOverwriteRefusesTypedSubasset()
        {
            string path = _root + "/Mixed.asset";
            var main = new Mesh { name = "MainMesh" };
            AssetDatabase.CreateAsset(main, path);
            var sub = ScriptableObject.CreateInstance<ScriptableObjectContractDefinition>();
            sub.intValue = 321;
            sub.name = "Sub";
            AssetDatabase.AddObjectToAsset(sub, path);
            AssetDatabase.SetMainObject(main, path);
            EditorUtility.SetDirty(main);
            AssetDatabase.SaveAssetIfDirty(main);
            var req = ReplaceTypeRequest();
            req["typeName"] = typeof(ScriptableObjectContractDefinition).FullName;
            req["assetName"] = "Mixed";
            req.Remove("patches");
            var resp = JObject.FromObject(ManageScriptableObject.HandleCommand(req));
            var copy = _root + "/New.asset";
            File.Copy(path, copy);
            AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport);
            var saved = AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(copy);
            Assert.IsFalse((bool)resp["success"], resp.ToString());
            Assert.AreSame(main, AssetDatabase.LoadMainAssetAtPath(path));
            Assert.AreEqual(321, saved.intValue);
            Assert.AreEqual("Sub", saved.name);
        }

        [TestCase("create", true)]
        [TestCase("stage_save", true)]
        [TestCase("create", false)]
        public void FailureBeforeMovePreservesConcurrentSave(string phase, bool peer)
        {
            var guid = AssetDatabase.AssetPathToGUID(_path);
            bool reached = false;
            ManageScriptableObject.BeforeReplacementOperation = op =>
            {
                if (phase != op)
                    return;
                reached = true;
                if (peer)
                {
                    _asset.intValue = 77;
                    EditorUtility.SetDirty(_asset);
                    AssetDatabase.SaveAssetIfDirty(_asset);
                    Assert.That(File.ReadAllText(_path), Does.Contain("intValue: 77"));
                }
                throw new IOException("Test before moving original");
            };
            var result = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            var copy = _root + "/Copy.asset";
            File.Copy(_path, copy);
            AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport);
            var disk = AssetDatabase.LoadAssetAtPath<ScriptableObjectContractDefinition>(copy);
            Assert.IsTrue(reached);
            Assert.IsFalse((bool)result["success"]);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(_path));
            Assert.AreEqual(peer ? 77 : 99, _asset.intValue);
            Assert.AreEqual(peer ? 77 : 99, disk.intValue);
        }

        [Test]
        public void FailedFinalImportKeepsDirtyReplacementAndOriginalBackup()
        {
            UnityEngine.Object peer = null;
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase != "final_import")
                    return;
                peer = AssetDatabase.LoadMainAssetAtPath(_path);
                peer.name = "PeerUnsaved";
                EditorUtility.SetDirty(peer);
                throw new IOException("Simulate an interrupted import.");
            };
            var result = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue(peer != null, result.ToString());
            Assert.AreEqual("PeerUnsaved", peer.name);
            Assert.IsTrue(EditorUtility.IsDirty(peer));
            Assert.AreSame(_asset, AssetDatabase.LoadMainAssetAtPath((string)result["data"]["recoveryPath"]));
        }

        [TestCase(true, true)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void ConcurrentEditDuringMoveKeepsOriginalAtRecoveryPath(bool dirtyBefore, bool save)
        {
            if (dirtyBefore)
            {
                _asset.intValue = 123;
                EditorUtility.SetDirty(_asset);
            }
            var guid = AssetDatabase.AssetPathToGUID(_path);
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase != "original_moved")
                    return;
                _asset.intValue = 77;
                EditorUtility.SetDirty(_asset);
                if (save)
                    AssetDatabase.SaveAssetIfDirty(_asset);
            };
            var result = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            var recovery = (string)result["data"]["recoveryPath"];
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(recovery));
            Assert.AreSame(_asset, AssetDatabase.LoadMainAssetAtPath(recovery));
            Assert.AreEqual(77, _asset.intValue);
            if (save)
                Assert.That(File.ReadAllText(recovery), Does.Contain("intValue: 77"));
            else
                Assert.IsTrue(EditorUtility.IsDirty(_asset));
        }

        [Test]
        public void ConcurrentSaveDuringMoveCannotHideBehindMatchingDirtyValue()
        {
            _asset.intValue = 123;
            EditorUtility.SetDirty(_asset);
            ManageScriptableObject.BeforeReplacementOperation = phase =>
            {
                if (phase != "original_moved")
                    return;
                _asset.intValue = 77;
                EditorUtility.SetDirty(_asset);
                AssetDatabase.SaveAssetIfDirty(_asset);
                _asset.intValue = 123;
                EditorUtility.SetDirty(_asset);
            };
            var result = JObject.FromObject(ManageScriptableObject.HandleCommand(ReplaceTypeRequest()));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            var path = (string)result["data"]["recoveryPath"];
            Assert.That(File.ReadAllText(path), Does.Contain("intValue: 77"));
            Assert.AreEqual(123, _asset.intValue);
            Assert.IsTrue(EditorUtility.IsDirty(_asset));
        }
    }
}
