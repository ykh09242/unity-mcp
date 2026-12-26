using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Editor.Services.AssetGen.Import;
using MCPForUnity.Editor.Services.Blender;
using MCPForUnity.Editor.Tools.Blender;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace MCPForUnityTests.Editor.Blender
{
    /// <summary>
    /// Bridge validation, loopback protocol checks, and export-script generation without Blender.
    /// </summary>
    public class BlenderBridgeToolTests
    {
        private bool? savedEnabled;
        private bool? savedConsent;
        private MCPForUnityTests.Editor.Services.ScopedConsentTestState scopedConsent;
        private const string EnabledKey = EditorPrefKeys.ToolEnabledPrefix + "blender_bridge";
        private static string ConsentKey => ToolDiscoveryService.GetConsentPreferenceKey("blender_bridge");

        [SetUp]
        public void GrantConsent()
        {
            scopedConsent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("blender_bridge");
            savedEnabled = EditorPrefs.HasKey(EnabledKey) ? EditorPrefs.GetBool(EnabledKey) : (bool?)null;
            savedConsent = EditorPrefs.HasKey(ConsentKey) ? EditorPrefs.GetBool(ConsentKey) : (bool?)null;
            MCPServiceLocator.ToolDiscovery.SetToolEnabled("blender_bridge", true);
        }

        [TearDown]
        public void RestoreConsent()
        {
            scopedConsent?.Dispose();
            if (savedEnabled.HasValue)
                EditorPrefs.SetBool(EnabledKey, savedEnabled.Value);
            else
                EditorPrefs.DeleteKey(EnabledKey);
            if (savedConsent.HasValue)
                EditorPrefs.SetBool(ConsentKey, savedConsent.Value);
            else
                EditorPrefs.DeleteKey(ConsentKey);
        }

        private static JObject Call(JObject p) => JObject.Parse(JsonConvert.SerializeObject(BlenderBridgeTool.HandleCommand(p).GetAwaiter().GetResult()));

        [Test]
        public void NullParams_ReturnsError()
        {
            JObject resp = Call(null);
            Assert.AreEqual(false, (bool)resp["success"]);
        }

        [Test]
        public void UnknownAction_ListsValidActions()
        {
            JObject resp = Call(new JObject { ["action"] = "nope" });
            Assert.AreEqual(false, (bool)resp["success"]);
            string error = (string)resp["error"];
            StringAssert.Contains("nope", error);
            StringAssert.Contains("import_model", error);
            StringAssert.Contains("sync_addon", error);
        }

        [Test]
        public void RunPython_WithoutCode_ReturnsError()
        {
            JObject resp = Call(new JObject { ["action"] = "run_python" });
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("'code'", (string)resp["error"]);
        }

        [TestCase("{\"action\":\"object_info\"}")]
        [TestCase("{\"action\":\"object_info\",\"object_name\":\"  \"}")]
        [TestCase("{\"action\":\"object_info\",\"name\":\"Cube\"}")]
        public void ObjectInfo_WithoutObjectName_ReturnsError(string request)
        {
            JObject response = CallWithoutReachableBlender(JObject.Parse(request));
            Assert.IsFalse(response.Value<bool>("success"));
            Assert.AreEqual("'object_name' is required for object_info.", response.Value<string>("error"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ObjectInfo_SendsAddonNameAndPreservesResult(bool objectExists)
        {
            const string objectName = "Test Cube.001";
            var listener = new TcpListener(IPAddress.Loopback, 0);
            var savedEndpoint = BlenderBridgeTool.EndpointOverride;
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            listener.Start();
            Task<object> command = null;
            try
            {
                var endpoint = new BlenderEndpoint(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port);
                BlenderBridgeTool.EndpointOverride = () => endpoint;
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                command = BlenderBridgeTool.HandleCommand(new JObject { ["action"] = "object_info", ["object_name"] = objectName }, cancellation.Token);
                Assert.AreSame(accept, await Task.WhenAny(accept, command), "The bridge must connect to the loopback addon.");
                using TcpClient peer = await accept;
                peer.ReceiveTimeout = 5000;
                using NetworkStream stream = peer.GetStream();
                JObject request = await Task.Run(() => ReadAddonRequest(stream));
                Assert.AreEqual("get_object_info", request.Value<string>("type"));
                Assert.That(JToken.DeepEquals(new JObject { ["name"] = objectName }, request["params"]), Is.True, request.ToString());

                var objectInfo = new JObject { ["name"] = objectName, ["type"] = "MESH" };
                string addonError = $"Object not found: {objectName}";
                JObject addonResponse = objectExists
                    ? new JObject { ["status"] = "success", ["result"] = objectInfo }
                    : new JObject { ["status"] = "error", ["message"] = addonError };
                byte[] payload = Encoding.UTF8.GetBytes(addonResponse.ToString(Formatting.None));
                await stream.WriteAsync(payload, 0, payload.Length, cancellation.Token);
                JObject response = JObject.Parse(JsonConvert.SerializeObject(await command));
                Assert.AreEqual(objectExists, response.Value<bool>("success"));
                if (objectExists)
                    Assert.That(JToken.DeepEquals(objectInfo, response["data"]), Is.True, response.ToString());
                else
                    StringAssert.Contains(addonError, response.Value<string>("error"));
            }
            finally
            {
                cancellation.Cancel();
                listener.Stop();
                BlenderBridgeTool.EndpointOverride = savedEndpoint;
                if (command != null)
                {
                    try
                    {
                        await command;
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                }
            }
        }

        internal static JObject ReadAddonRequest(NetworkStream stream)
        {
            const int requestLimit = 4096;
            using var bytes = new MemoryStream();
            var chunk = new byte[1024];
            while (bytes.Length < requestLimit)
            {
                int read = stream.Read(chunk, 0, Math.Min(chunk.Length, requestLimit - (int)bytes.Length));
                if (read == 0)
                    break;
                bytes.Write(chunk, 0, read);
                if (BlenderSocketClient.TryParseResponse(bytes.GetBuffer(), (int)bytes.Length, out JObject request))
                    return request;
            }
            throw new InvalidDataException($"The loopback addon did not receive a complete request within {requestLimit} bytes.");
        }

        [Test]
        public void ImportModel_RejectsUnsupportedFormat()
        {
            JObject resp = Call(new JObject { ["action"] = "import_model", ["format"] = "obj" });
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("glb or fbx", (string)resp["error"]);
        }

        [TestCase("[0,1]")]
        [TestCase("[0,1,\"bad\"]")]
        public void ImportModel_InvalidPositionRejectsBeforeExport(string position)
        {
            JObject response = CallWithoutReachableBlender(
                new JObject
                {
                    ["action"] = "import_model",
                    ["format"] = "fbx",
                    ["position"] = JArray.Parse(position),
                }
            );
            Assert.IsFalse(response.Value<bool>("success"));
            StringAssert.Contains("Position", response.Value<string>("error"));
        }

        [Test]
        public void ImportModel_MissingGltfastRejectsBeforeExport()
        {
            FieldInfo availability = typeof(ModelImportPipeline).GetField("_gltfastAvailable", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(availability);
            object saved = availability.GetValue(null);
            try
            {
                availability.SetValue(null, false);
                JObject response = CallWithoutReachableBlender(new JObject { ["action"] = "import_model", ["format"] = "glb" });
                Assert.IsFalse(response.Value<bool>("success"));
                StringAssert.Contains("glTFast", response.Value<string>("error"));
            }
            finally
            {
                availability.SetValue(null, saved);
            }
        }

        [TestCase("screenshot", false)]
        [TestCase("screenshot", true)]
        [TestCase("import_model", false)]
        [TestCase("import_model", true)]
        public void OutputFolderFileConflictRejectsBeforeContactingBlender(string action, bool ancestor)
        {
            string relative = "Assets/__McpBlenderOutput_" + Guid.NewGuid().ToString("N") + ".txt";
            string absolute = AssetGenPaths.ToAbsolute(relative);
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                File.WriteAllText(absolute, "preserve");
                JObject response = CallWithoutReachableBlender(
                    new JObject
                    {
                        ["action"] = action,
                        ["format"] = "fbx",
                        ["output_folder"] = ancestor ? relative + "/new/child" : relative,
                    }
                );
                Assert.IsFalse(response.Value<bool>("success"));
                StringAssert.Contains("output_folder", response.Value<string>("error"));
                Assert.AreEqual("preserve", File.ReadAllText(absolute));
            }
            finally
            {
                File.Delete(absolute);
                AssetDatabase.AllowAutoRefresh();
            }
        }

        // An invalid raw port fails before a connection can be made, including on the old code.
        // Disable the synchronization context only for this deterministic failure path so awaiting
        // the async error cannot block the editor thread.
        private static JObject CallWithoutReachableBlender(JObject request)
        {
            bool hadPort = EditorPrefs.HasKey(EditorPrefKeys.BlenderPort);
            int savedPort = EditorPrefs.GetInt(EditorPrefKeys.BlenderPort);
            SynchronizationContext context = SynchronizationContext.Current;
            try
            {
                EditorPrefs.SetInt(EditorPrefKeys.BlenderPort, -1);
                SynchronizationContext.SetSynchronizationContext(null);
                return Call(request);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(context);
                if (hadPort)
                    EditorPrefs.SetInt(EditorPrefKeys.BlenderPort, savedPort);
                else
                    EditorPrefs.DeleteKey(EditorPrefKeys.BlenderPort);
            }
        }

        [Test]
        public void Screenshot_RejectsOutputFolderOutsideAssets()
        {
            JObject resp = Call(new JObject { ["action"] = "screenshot", ["output_folder"] = "Assets/../../outside" });
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("Assets", (string)resp["error"]);
        }

        [Test]
        public void ImportModel_RejectsOutputFolderBeforeContactingBlender()
        {
            JObject resp = Call(
                new JObject
                {
                    ["action"] = "import_model",
                    ["format"] = "fbx",
                    ["output_folder"] = "Assets/../../outside",
                }
            );
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("Assets", (string)resp["error"]);
        }

        [TestCase("origin", "\"origin\"")]
        [TestCase("quote\"remote", "\"quote\\\"remote\"")]
        [TestCase("trailing\\", "\"trailing\\\\\"")]
        public void QuoteGitArgument_PreservesOneLiteralArgument(string value, string expected)
        {
            Assert.AreEqual(expected, BlenderBridgeTool.QuoteGitArgument(value));
        }

        [Test]
        public void TemporaryExport_DownstreamFailureRemovesOnlyOwnedExport()
        {
            string root = Path.Combine(Path.GetTempPath(), "blender-export-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(root, "owned.fbx");
            string sibling = Path.Combine(root, "keep.fbx");
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(path, "owned");
                File.WriteAllText(sibling, "preserve");
                var error = Assert.Throws<InvalidOperationException>(() =>
                {
                    using var export = new BlenderBridgeTool.TemporaryBlenderExport(path);
                    throw new InvalidOperationException("primary import failure");
                });
                Assert.AreEqual("primary import failure", error.Message);
                Assert.IsFalse(File.Exists(path));
                Assert.AreEqual("preserve", File.ReadAllText(sibling));
                Assert.IsTrue(Directory.Exists(root));
            }
            finally
            {
                File.Delete(path);
                File.Delete(sibling);
                if (Directory.Exists(root))
                    Directory.Delete(root);
            }
        }

        [Test]
        public void TemporaryExport_SuccessPreservesReturnedFile()
        {
            string path = Path.Combine(Path.GetTempPath(), "blender-export-" + Guid.NewGuid().ToString("N") + ".fbx");
            try
            {
                File.WriteAllText(path, "export bytes");
                var response = new SuccessResponse("Imported", new { export_path = path });
                using (var export = new BlenderBridgeTool.TemporaryBlenderExport(path))
                    Assert.AreSame(response, export.Preserve(response));
                Assert.AreEqual("export bytes", File.ReadAllText(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void TemporaryExport_CleanupFailurePreservesPrimaryErrorAndDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), "blender-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                // Deleting a directory as a file fails deterministically on supported platforms.
                Directory.CreateDirectory(path);
                var error = Assert.Throws<InvalidOperationException>(() =>
                {
                    using var export = new BlenderBridgeTool.TemporaryBlenderExport(path);
                    throw new InvalidOperationException("primary import failure");
                });
                Assert.AreEqual("primary import failure", error.Message);
                Assert.IsTrue(Directory.Exists(path));
            }
            finally
            {
                Directory.Delete(path);
            }
        }

        [Test]
        public void StageExportForImport_ProducesAssetsContainedCopy()
        {
            string source = Path.Combine(Path.GetTempPath(), "blender-stage-" + Guid.NewGuid().ToString("N") + ".fbx");
            BlenderBridgeTool.StagedBlenderExport staged = null;
            try
            {
                File.WriteAllBytes(source, new byte[] { 1, 2, 3 });
                staged = BlenderBridgeTool
                    .StageExportForImportAsync(source, Path.GetDirectoryName(UnityEngine.Application.dataPath), CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                Assert.IsTrue(MCPForUnity.Editor.Helpers.AssetGenPaths.TryGetAssetsRelativePath(staged.Path, out string relative));
                StringAssert.StartsWith("Assets/.BlenderBridge/", relative);
                CollectionAssert.AreEqual(File.ReadAllBytes(source), File.ReadAllBytes(staged.Path));
            }
            finally
            {
                File.Delete(source);
                staged?.Dispose();
            }
        }

        [Test]
        public void StageExportForImport_DoesNotReclaimAReplacementDirectory()
        {
            string source = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".fbx");
            File.WriteAllBytes(source, new byte[] { 1, 2, 3 });
            try
            {
                var stage = BlenderBridgeTool
                    .StageExportForImportAsync(source, Path.GetDirectoryName(UnityEngine.Application.dataPath), CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                string dir = stage.StagingDirectory,
                    saved = dir + "-moved";
                Directory.Move(dir, saved);
                try
                {
                    Directory.CreateDirectory(dir);
                    stage.Dispose();
                    Assert.IsTrue(Directory.Exists(dir));
                    Assert.IsTrue(File.Exists(Path.Combine(saved, Path.GetFileName(stage.Path))));
                }
                finally
                {
                    if (Directory.Exists(dir))
                        Directory.Delete(dir);
                    Directory.Move(saved, dir);
                    stage.Dispose();
                }
                Assert.IsFalse(Directory.Exists(dir));
            }
            finally
            {
                File.Delete(source);
            }
        }

        [Test]
        public void StageExportForImport_CopyFailureRemovesNewStagingRoot()
        {
            string root = MCPForUnity.Editor.Helpers.AssetGenPaths.ToAbsolute("Assets/.BlenderBridge");
            if (Directory.Exists(root) || File.Exists(root))
                Assert.Ignore("An existing staging root must be preserved.");
            string missing = Path.Combine(Path.GetTempPath(), "missing-blender-export-" + Guid.NewGuid().ToString("N") + ".fbx");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                Assert.Throws<FileNotFoundException>(() =>
                    BlenderBridgeTool
                        .StageExportForImportAsync(missing, Path.GetDirectoryName(UnityEngine.Application.dataPath), CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()
                );
                Assert.IsFalse(Directory.Exists(root));
                Assert.IsFalse(File.Exists(root + ".meta"));
            }
            finally
            {
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [Test]
        public void StageExportForImport_CopyFailurePreservesExistingStagingRootAndSibling()
        {
            string root = MCPForUnity.Editor.Helpers.AssetGenPaths.ToAbsolute("Assets/.BlenderBridge");
            bool ownsRoot = !Directory.Exists(root);
            string sibling = Path.Combine(root, "keep-" + Guid.NewGuid().ToString("N") + ".txt");
            string missing = Path.Combine(Path.GetTempPath(), "missing-blender-export-" + Guid.NewGuid().ToString("N") + ".fbx");
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(sibling, "Keep existing staging data.");
                string[] before = Directory.GetFileSystemEntries(root);

                Assert.Throws<FileNotFoundException>(() =>
                    BlenderBridgeTool
                        .StageExportForImportAsync(missing, Path.GetDirectoryName(UnityEngine.Application.dataPath), CancellationToken.None)
                        .GetAwaiter()
                        .GetResult()
                );

                CollectionAssert.AreEquivalent(before, Directory.GetFileSystemEntries(root));
                Assert.AreEqual("Keep existing staging data.", File.ReadAllText(sibling));
            }
            finally
            {
                File.Delete(sibling);
                if (ownsRoot)
                    Directory.Delete(root);
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SavePrefab_FailedSaveRemovesOnlyNewEmptyPrefabFolder(bool preexisting)
        {
            string root = "Assets/__McpBlenderPrefabFailure_" + Guid.NewGuid().ToString("N");
            Assert.IsNotEmpty(AssetDatabase.CreateFolder("Assets", Path.GetFileName(root)));
            string folder = root + "/Prefabs";
            string guid = preexisting ? AssetDatabase.CreateFolder(root, "Prefabs") : null;
            var go = new GameObject("Prefab failure fixture");
            bool previousIgnore = LogAssert.ignoreFailingMessages;
            try
            {
                MethodInfo save = typeof(BlenderBridgeTool).GetMethod("SavePrefab", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.IsNotNull(save);
                LogAssert.ignoreFailingMessages = true;
                Assert.Throws<TargetInvocationException>(() => save.Invoke(null, new object[] { go, root + "/Model.fbx", "MissingParent/Result" }));
                LogAssert.ignoreFailingMessages = previousIgnore;

                Assert.AreEqual(preexisting, AssetDatabase.IsValidFolder(folder));
                Assert.AreEqual(preexisting, Directory.Exists(MCPForUnity.Editor.Helpers.AssetGenPaths.ToAbsolute(folder)));
                if (preexisting)
                    Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(folder));
            }
            finally
            {
                LogAssert.ignoreFailingMessages = previousIgnore;
                UnityEngine.Object.DestroyImmediate(go);
                AssetDatabase.DeleteAsset(root);
            }
        }

        [Test]
        public void ActionIsCaseInsensitive()
        {
            JObject resp = Call(new JObject { ["action"] = "RUN_PYTHON" });
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("'code'", (string)resp["error"]);
        }

        [Test]
        public void ExportScript_EmbedsValuesAsOneJsonLiteral()
        {
            string script = BlenderBridgeTool.BuildExportScript("C:/tmp/O'Brien_1.glb", new[] { "O'Brien", "__APPLY__" }, false, true, "glb");

            StringAssert.Contains("cfg = json.loads(\"", script);
            Assert.IsFalse(script.Contains("__CFG__"), "placeholder must be replaced exactly once");
            StringAssert.Contains("O'Brien", script);
            StringAssert.Contains("__APPLY__", script);

            // The literal between json.loads(" and ") must be the JSON-escaped config, so an
            // apostrophe or a placeholder-looking name never changes the program text.
            int start = script.IndexOf("json.loads(", System.StringComparison.Ordinal) + "json.loads(".Length;
            int end = script.IndexOf(")\n", start, System.StringComparison.Ordinal);
            string literal = script.Substring(start, end - start);
            string decoded = JsonConvert.DeserializeObject<string>(literal);
            JObject cfg = JObject.Parse(decoded);
            Assert.AreEqual("C:/tmp/O'Brien_1.glb", (string)cfg["out"]);
            Assert.AreEqual("O'Brien", (string)cfg["names"][0]);
            Assert.AreEqual("__APPLY__", (string)cfg["names"][1]);
            Assert.AreEqual(true, (bool)cfg["apply_modifiers"]);
            Assert.AreEqual(false, (bool)cfg["selection_only"]);
            Assert.AreEqual("glb", (string)cfg["format"]);
        }

        [Test]
        public void RedactRemoteUrl_StripsEmbeddedCredentials()
        {
            Assert.AreEqual("https://github.com/o/r.git", BlenderBridgeTool.RedactRemoteUrl("https://user:ghp_secret@github.com/o/r.git"));
            Assert.AreEqual("https://github.com/o/r.git", BlenderBridgeTool.RedactRemoteUrl("https://ghp_secret@github.com/o/r.git"));
            Assert.AreEqual("https://github.com/o/r.git", BlenderBridgeTool.RedactRemoteUrl("https://github.com/o/r.git"));
            Assert.AreEqual("git@github.com:o/r.git", BlenderBridgeTool.RedactRemoteUrl("git@github.com:o/r.git"));
            Assert.AreEqual(string.Empty, BlenderBridgeTool.RedactRemoteUrl(null));
        }

        [Test]
        public void RedactRemoteUrl_StripsQueryAndFragmentCredentials()
        {
            Assert.AreEqual("https://github.com/o/r.git", BlenderBridgeTool.RedactRemoteUrl("https://github.com/o/r.git?token=ghp_secret"));
            Assert.AreEqual("https://github.com/o/r.git", BlenderBridgeTool.RedactRemoteUrl("https://github.com/o/r.git#access_token=ghp_secret"));
            Assert.AreEqual("https://github.com/o/r.git", BlenderBridgeTool.RedactRemoteUrl("https://user:pw@github.com/o/r.git?x=1#y"));
        }

        [Test]
        public void SetupBloom_FailureReportBecomesAnError()
        {
            JObject failed = JObject.Parse("{\"success\": false, \"message\": \"Could not add Bloom: no volume\"}");
            JObject resp = JObject.Parse(JsonConvert.SerializeObject(BlenderBridgeTool.ToBloomResponse(failed)));
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("Could not add Bloom", (string)resp["error"]);

            JObject ok = JObject.Parse("{\"success\": true, \"message\": \"Bloom added to 'Global Volume'.\"}");
            JObject okResp = JObject.Parse(JsonConvert.SerializeObject(BlenderBridgeTool.ToBloomResponse(ok)));
            Assert.AreEqual(true, (bool)okResp["success"]);

            JObject skipped = JObject.Parse("{\"message\": \"Volume system (URP/HDRP) not available; nothing to do.\"}");
            Assert.AreEqual(true, (bool)JObject.Parse(JsonConvert.SerializeObject(BlenderBridgeTool.ToBloomResponse(skipped)))["success"]);
        }

        [Test]
        public void ExportScript_WithoutNames_UsesEmptyList()
        {
            string script = BlenderBridgeTool.BuildExportScript("C:/tmp/x.fbx", null, true, false, "fbx");
            int start = script.IndexOf("json.loads(", System.StringComparison.Ordinal) + "json.loads(".Length;
            int end = script.IndexOf(")\n", start, System.StringComparison.Ordinal);
            JObject cfg = JObject.Parse(JsonConvert.DeserializeObject<string>(script.Substring(start, end - start)));
            Assert.AreEqual(0, ((JArray)cfg["names"]).Count);
            Assert.AreEqual(true, (bool)cfg["selection_only"]);
            Assert.AreEqual(false, (bool)cfg["apply_modifiers"]);
        }
    }

    [Parallelizable(ParallelScope.None)]
    public class BlenderStagingBudgetTests
    {
        private string project;

        [SetUp]
        public void SetUp()
        {
            project = Path.Combine(Path.GetTempPath(), "mcp_blender_budget_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(project, "Assets"));
            AssetDiskBudget.FreeBytesForTests = _ => 1000;
            AssetDiskBudget.AggregateBytesForTests = 20;
            AssetDiskBudget.HeadroomBytesForTests = 1;
        }

        [TearDown]
        public void TearDown()
        {
            Assert.Zero(AssetDiskBudget.ReservedBytesForTests(project));
            AssetDiskBudget.FreeBytesForTests = null;
            AssetDiskBudget.AggregateBytesForTests = null;
            AssetDiskBudget.HeadroomBytesForTests = null;
            Directory.Delete(project, true);
        }

        [Test]
        public async Task CancellationBeforeAdmissionNeverCreatesStagingDirectories()
        {
            var source = Path.Combine(project, "source.fbx");
            File.WriteAllBytes(source, new byte[5]);
            using var first = await AssetDiskBudget.ReserveDownloadAsync(project, 0, CancellationToken.None);
            using var second = await AssetDiskBudget.ReserveDownloadAsync(project, 0, CancellationToken.None);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var stage = BlenderBridgeTool.StageExportForImportAsync(source, project, cts.Token);
            await Task.Delay(50);
            Assert.IsFalse(stage.IsCompleted);
            cts.Cancel();
            try
            {
                using var unexpected = await stage;
                Assert.Fail("Cancelled import was admitted");
            }
            catch (OperationCanceledException) { }
            Assert.IsFalse(Directory.Exists(Path.Combine(project, "Assets", ".BlenderBridge")));
        }

        [Test]
        public void OnlyExpiredBridgeExportsAreRetired()
        {
            var old = Path.Combine(project, "Model_20220102_003040_deadbeef.fbx");
            var recent = Path.Combine(project, "Scene_20220102_003040_deadbeef.glb");
            var unrelated = Path.Combine(project, "Important.fbx");
            foreach (var file in new[] { old, recent, unrelated })
                File.WriteAllText(file, "fixture");
            var now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(old, now.AddDays(-8));
            File.SetLastWriteTimeUtc(unrelated, now.AddDays(-8));
            BlenderBridgeTool.PruneOldExports(project, now, CancellationToken.None);
            Assert.IsFalse(File.Exists(old));
            Assert.IsTrue(File.Exists(recent));
            Assert.IsTrue(File.Exists(unrelated));
        }

        [Test]
        public void BlenderRejectsInsufficientCapacityBeforeCreatingStagingFiles()
        {
            AssetDiskBudget.AggregateBytesForTests = 11;
            using var source = new ObservedExport();
            Assert.Throws<IOException>(() => Stage(source));
            Assert.IsFalse(source.ReadRequested);
            Assert.IsEmpty(Directory.GetFileSystemEntries(Path.Combine(project, "Assets")));
        }

        [Test]
        public void BlenderPreservesDiskHeadroomBeforeReadingOrCreatingStagingFiles()
        {
            AssetDiskBudget.FreeBytesForTests = _ => 12;
            using var source = new ObservedExport();
            Assert.Throws<IOException>(() => Stage(source));
            Assert.IsFalse(source.ReadRequested);
            Assert.IsEmpty(Directory.GetFileSystemEntries(Path.Combine(project, "Assets")));
        }

        [Test]
        public void BlenderRejectsOversizedSourceBeforeReadingOrCreatingStagingFiles()
        {
            using var source = new OversizedExport();
            Assert.Throws<IOException>(() => Stage(source));
            Assert.IsEmpty(Directory.GetFileSystemEntries(Path.Combine(project, "Assets")));
        }

        [Test]
        [Platform("Win")]
        public void BlenderFailedCleanupKeepsCreditAfterOwnerLossUntilFileIsRemoved()
        {
            using var source = new MemoryStream(new byte[12]);
            var stage = Stage(source);
            string path = stage.Path;
            try
            {
                File.SetAttributes(path, FileAttributes.ReadOnly);
                stage.Dispose();
                stage = null;
                Assert.IsTrue(File.Exists(path));
                Assert.AreEqual(12, AssetDiskBudget.ReservedBytesForTests(project));
                Assert.ThrowsAsync<IOException>(async () => await AssetDiskBudget.ReserveDownloadAsync(project, 9, CancellationToken.None));
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                using var next = AssetDiskBudget.ReserveDownloadAsync(project, 9, CancellationToken.None).GetAwaiter().GetResult();
                Assert.AreEqual(9, AssetDiskBudget.ReservedBytesForTests(project));
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
                stage?.Dispose();
                using var reconciliation = AssetDiskBudget.ReserveDownloadAsync(project, 0, CancellationToken.None).GetAwaiter().GetResult();
            }
        }

        [Test]
        public void BlenderHoldsByteCreditWhileNestedImportCanAcquireBothTransferSlots()
        {
            using var source = new MemoryStream(new byte[12]);
            var stage = Stage(source);
            string path = stage.Path;
            try
            {
                Assert.IsTrue(File.Exists(path));
                Assert.AreEqual(12, AssetDiskBudget.ReservedBytesForTests(project));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var first = AssetDiskBudget.ReserveDownloadAsync(project, 0, timeout.Token).GetAwaiter().GetResult();
                using var second = AssetDiskBudget.ReserveDownloadAsync(project, 0, timeout.Token).GetAwaiter().GetResult();
                first.CompleteTransfer();
                second.CompleteTransfer();
                Assert.ThrowsAsync<IOException>(async () => await AssetDiskBudget.ReserveDownloadAsync(project, 9, CancellationToken.None));
                CollectionAssert.AreEqual(new byte[12], File.ReadAllBytes(path));
            }
            finally
            {
                stage.Dispose();
            }
            Assert.IsFalse(File.Exists(path));
            Assert.Zero(AssetDiskBudget.ReservedBytesForTests(project));
        }

        private BlenderBridgeTool.StagedBlenderExport Stage(Stream source) =>
            BlenderBridgeTool.StageExportForImportAsync(source, "export.fbx", project, CancellationToken.None).GetAwaiter().GetResult();

        private sealed class ObservedExport : MemoryStream
        {
            internal bool ReadRequested;

            internal ObservedExport()
                : base(new byte[12]) { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                ReadRequested = true;
                return base.Read(buffer, offset, count);
            }
        }

        private sealed class OversizedExport : MemoryStream
        {
            public override long Length => AssetDownloadTransport.MaxDownloadBytes + 1;

            public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Oversized export must not be read.");
        }
    }

    public class BlenderBridgeAnimationTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void LegacyClips_UseLoopingAnimationAndPreserveValidDefault(bool existingDefault)
        {
            var go = new GameObject("Model");
            var walk = new AnimationClip
            {
                name = "Walk",
                legacy = true,
                wrapMode = WrapMode.Once,
            };
            var idle = new AnimationClip
            {
                name = "Idle",
                legacy = true,
                wrapMode = WrapMode.Once,
            };
            try
            {
                UnityEngine.Animation existing = null;
                if (existingDefault)
                {
                    var rig = new GameObject("Rig");
                    rig.transform.SetParent(go.transform, false);
                    existing = rig.AddComponent<UnityEngine.Animation>();
                    existing.AddClip(idle, idle.name);
                    existing.clip = idle;
                }
                JObject report = BlenderBridgeTool.SetupAnimation(go, "Assets/unused.fbx", "Model", true, new[] { walk, idle });
                var animation = go.GetComponentInChildren<UnityEngine.Animation>(true);
                Assert.NotNull(animation);
                if (existingDefault)
                    Assert.AreSame(existing, animation);
                Assert.IsNull(go.GetComponentInChildren<Animator>(true));
                Assert.AreSame(existingDefault ? idle : walk, animation.clip);
                Assert.AreSame(walk, animation.GetClip("Walk"));
                Assert.AreSame(idle, animation.GetClip("Idle"));
                Assert.AreEqual(WrapMode.Loop, walk.wrapMode);
                Assert.AreEqual(WrapMode.Loop, idle.wrapMode);
                Assert.AreEqual(WrapMode.Loop, animation.wrapMode);
                Assert.IsTrue(animation.playAutomatically);
                Assert.IsTrue(animation.enabled);
                Assert.AreEqual("legacy", (string)report["system"]);
                Assert.AreEqual(animation.clip.name, (string)report["default_clip"]);
                Assert.AreEqual(animation.gameObject.name, (string)report["animation_on"]);
                Assert.IsNull(report["controller_path"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(walk);
                UnityEngine.Object.DestroyImmediate(idle);
            }
        }

        [Test]
        public void MecanimClips_KeepLoopingControllerWithFirstClipAsDefault()
        {
            string folder = "Assets/BlenderAnimationTest_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder));
            var go = new GameObject("Model");
            var walk = new AnimationClip { name = "Walk" };
            var idle = new AnimationClip { name = "Idle" };
            try
            {
                AssetDatabase.CreateAsset(walk, folder + "/Walk.anim");
                AssetDatabase.CreateAsset(idle, folder + "/Idle.anim");
                JObject report = BlenderBridgeTool.SetupAnimation(go, folder + "/model.fbx", "Model", true, new[] { walk, idle });
                Animator animator = go.GetComponentInChildren<Animator>(true);
                Assert.NotNull(animator);
                Assert.IsNull(go.GetComponentInChildren<UnityEngine.Animation>(true));
                var controller = animator.runtimeAnimatorController as UnityEditor.Animations.AnimatorController;
                Assert.NotNull(controller);
                Assert.AreEqual(2, controller.layers[0].stateMachine.states.Length);
                Assert.AreSame(walk, controller.layers[0].stateMachine.defaultState.motion);
                Assert.IsTrue(AnimationUtility.GetAnimationClipSettings(walk).loopTime);
                Assert.IsTrue(AnimationUtility.GetAnimationClipSettings(idle).loopTime);
                Assert.AreEqual("mecanim", (string)report["system"]);
                StringAssert.StartsWith(folder + "/", (string)report["controller_path"]);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AutoAnimateFalse_LeavesEitherClipKindUnconfigured(bool legacy)
        {
            var go = new GameObject("Model");
            var clip = new AnimationClip
            {
                name = "Walk",
                legacy = legacy,
                wrapMode = WrapMode.Once,
            };
            try
            {
                Assert.IsNull(BlenderBridgeTool.SetupAnimation(go, "invalid asset path", "Model", false, new[] { clip }));
                Assert.IsNull(go.GetComponentInChildren<Animator>(true));
                Assert.IsNull(go.GetComponentInChildren<UnityEngine.Animation>(true));
                Assert.AreEqual(WrapMode.Once, clip.wrapMode);
                Assert.AreEqual(legacy, clip.legacy);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(clip);
            }
        }

        [Test]
        public void MixedClipKinds_AreRejectedBeforeAddingPlaybackComponents()
        {
            var go = new GameObject("Model");
            var legacy = new AnimationClip { name = "Legacy", legacy = true };
            var mecanim = new AnimationClip { name = "Mecanim" };
            try
            {
                Assert.Throws<InvalidOperationException>(() =>
                    BlenderBridgeTool.SetupAnimation(go, "Assets/unused.fbx", "Model", true, new[] { legacy, mecanim })
                );
                Assert.IsNull(go.GetComponentInChildren<Animator>(true));
                Assert.IsNull(go.GetComponentInChildren<UnityEngine.Animation>(true));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(legacy);
                UnityEngine.Object.DestroyImmediate(mecanim);
            }
        }
    }

    public class BlenderBridgeGitTests
    {
        private string root;
        private string checkout;
        private string addon;
        private const string Canary = "REVIEW_FAKE_TOKEN_1375";

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "blender-git-test-" + Guid.NewGuid().ToString("N"));
            checkout = Path.Combine(root, "checkout");
            Directory.CreateDirectory(checkout);
            try
            {
                Git("--version");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Assert.Ignore("Git is required for update-check integration tests.");
            }
            Git("init --quiet --initial-branch=main");
            addon = Path.Combine(checkout, "addon.py");
            File.WriteAllText(addon, "# inert test addon\n");
            Git("add addon.py");
            Git("-c user.name=Test -c user.email=test@example.invalid commit --quiet -m initial");
        }

        [TearDown]
        public void TearDown()
        {
            if (root == null || !Directory.Exists(root))
                return;
            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, true);
        }

        private void Git(string args)
        {
            var start = new ProcessStartInfo("git", args)
            {
                WorkingDirectory = checkout,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            using var process = Process.Start(start);
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000))
            {
                process.Kill();
                Assert.Fail("Git fixture command timed out.");
            }
            Assert.AreEqual(0, process.ExitCode, error.Result);
            _ = output.Result;
        }

        [TestCase("?access_token=" + Canary)]
        [TestCase("#access_token=" + Canary)]
        [TestCase("?token=%52EVIEW_FAKE_TOKEN_1375")]
        [TestCase("userinfo")]
        public void FailedFetch_DoesNotExposeCredentialsInCompleteResponse(string suffix)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop(); // Deliberately unavailable local endpoint; no external request.
            string userInfo = suffix == "userinfo" ? "user:" + Canary + "@" : "";
            string url = $"http://{userInfo}127.0.0.1:{port}/repo.git" + (suffix == "userinfo" ? "" : suffix);
            Git($"remote add origin \"{url}\"");

            string serialized = JsonConvert.SerializeObject(BlenderBridgeTool.CheckUpdatesBlocking(checkout, addon, addon));
            StringAssert.DoesNotContain(Canary, serialized);
            StringAssert.DoesNotContain("%52EVIEW_FAKE_TOKEN_1375", serialized);
            JObject response = JObject.Parse(serialized);
            JObject remote = (JObject)response["data"]["remotes"][0];
            Assert.IsTrue((bool)response["success"], "Keep the partial update report available.");
            Assert.IsFalse((bool)remote["fetched"]);
            Assert.AreEqual($"http://127.0.0.1:{port}/repo.git", (string)remote["url"]);
            StringAssert.Contains("exited with code", (string)remote["fetch_error"]);
            StringAssert.Contains("exited with code", (string)remote["error"]);
        }

        [Test]
        public void SuccessfulFetch_PreservesUpdateAndAddonComparison()
        {
            string remotePath = Path.Combine(root, "remote.git");
            Git($"clone --quiet --bare . \"{remotePath}\"");
            Git($"remote add origin \"{remotePath}\"");
            // Publish one newer commit, then put the checkout back one commit.
            File.WriteAllText(Path.Combine(checkout, "upstream.txt"), "new upstream content");
            Git("add upstream.txt");
            Git("-c user.name=Test -c user.email=test@example.invalid commit --quiet -m upstream-update");
            Git("push --quiet origin main");
            Git("reset --hard HEAD~1");

            JObject response = JObject.FromObject(BlenderBridgeTool.CheckUpdatesBlocking(checkout, addon, addon));
            JObject remote = (JObject)response["data"]["remotes"][0];
            Assert.IsTrue((bool)remote["fetched"]);
            Assert.AreEqual(1, (int)remote["behind"]);
            Assert.AreEqual(0, (int)remote["local_ahead"]);
            StringAssert.Contains("upstream-update", remote["new_commits"].ToString());
            Assert.IsTrue((bool)response["data"]["addon_in_sync"]);
            Assert.IsNull(remote["fetch_error"]);
        }

        [Test]
        public void InvalidWorkingDirectory_DoesNotEchoExceptionDetails()
        {
            string serialized = JsonConvert.SerializeObject(BlenderBridgeTool.CheckUpdatesBlocking(Path.Combine(root, Canary), addon, addon));
            StringAssert.DoesNotContain(Canary, serialized);
            Assert.IsFalse((bool)JObject.Parse(serialized)["success"]);
        }
    }

    // Uses only an owned loopback socket and never touches Editor preferences.
    public class BlenderExportDeadlineTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task LegacyExportFallbackUsesTheOriginalBlenderDeadline(bool delayModernReply)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            listener.Start();
            try
            {
                var endpoint = new BlenderEndpoint(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port);
                var accept = listener.AcceptTcpClientAsync();
                var command = BlenderBridgeTool.ExportFromBlenderAsync(endpoint, "test.fbx", null, false, false, "fbx", 2, cancellation.Token);
                Assert.AreSame(accept, await Task.WhenAny(accept, command));
                using (TcpClient peer = await accept)
                {
                    peer.ReceiveTimeout = 5000;
                    using NetworkStream stream = peer.GetStream();
                    JObject request = await Task.Run(() => BlenderBridgeToolTests.ReadAddonRequest(stream));
                    Assert.AreEqual("export_scene", request.Value<string>("type"));
                    if (delayModernReply)
                        await Task.Delay(1250, cancellation.Token);
                    byte[] unsupported = Encoding.UTF8.GetBytes("{\"status\":\"error\",\"message\":\"Unknown command type: export_scene\"}");
                    await stream.WriteAsync(unsupported, 0, unsupported.Length, cancellation.Token);
                }

                accept = listener.AcceptTcpClientAsync();
                Assert.AreSame(accept, await Task.WhenAny(accept, command));
                using TcpClient legacyPeer = await accept;
                legacyPeer.ReceiveTimeout = 5000;
                using NetworkStream legacyStream = legacyPeer.GetStream();
                JObject fallback = await Task.Run(() => BlenderBridgeToolTests.ReadAddonRequest(legacyStream));
                Assert.AreEqual("execute_code", fallback.Value<string>("type"));
                if (delayModernReply)
                {
                    Assert.AreSame(command, await Task.WhenAny(command, Task.Delay(1250, cancellation.Token)));
                    Assert.ThrowsAsync<BlenderReplyTimeoutException>(() => command);
                }
                else
                {
                    byte[] success = Encoding.UTF8.GetBytes("{\"status\":\"success\",\"result\":{\"result\":\"exported\"}}");
                    await legacyStream.WriteAsync(success, 0, success.Length, cancellation.Token);
                    Assert.AreEqual("exported", await command);
                }
            }
            finally
            {
                cancellation.Cancel();
                listener.Stop();
            }
        }

        [Test]
        public async Task ExpiredBudgetIsRefusedBeforeConnectingForFallback()
        {
            var elapsed = Stopwatch.StartNew();
            await Task.Delay(1050);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var endpoint = new BlenderEndpoint(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port);
                var command = BlenderSocketClient.RunPythonAsync(endpoint, "pass", 1, CancellationToken.None, elapsed);
                Assert.ThrowsAsync<TimeoutException>(() => command);
                Assert.IsFalse(listener.Pending());
            }
            finally
            {
                listener.Stop();
            }
        }
    }
}
