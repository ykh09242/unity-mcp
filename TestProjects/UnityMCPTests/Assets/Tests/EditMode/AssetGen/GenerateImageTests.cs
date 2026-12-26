using System;
using System.IO;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Services.AssetGen.Http;
using MCPForUnity.Editor.Services.AssetGen.Import;
using MCPForUnity.Editor.Services.AssetGen.Providers;
using MCPForUnity.Editor.Tools.AssetGen;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.Editor.AssetGen
{
    public class GenerateImageTests
    {
        private const string TestFolder = "Assets/Generated/__assetgen_imgtest";
        private string _dir;
        private EncryptedFileKeyStore _store;

        [SetUp]
        public void SetUp()
        {
            AssetGenJobManager.ResetForTests();
            AssetGenModelCatalog.ResetForTests(true);
            AssetGenJobManager.SkipModelVerificationForTests = true;
            Environment.SetEnvironmentVariable("MCPFORUNITY_FAL_API_KEY", null);
            Environment.SetEnvironmentVariable("MCPFORUNITY_OPENROUTER_API_KEY", null);
            _dir = Path.Combine(Path.GetTempPath(), "mcp_imghandler_" + Guid.NewGuid().ToString("N"));
            _store = new EncryptedFileKeyStore(_dir);
            SecureKeyStore.OverrideForTests(_store);
            AssetGenJobManager.TransportOverrideForTests = new FakeHttpTransport();
        }

        [TearDown]
        public void TearDown()
        {
            AssetGenJobManager.ResetForTests();
            SecureKeyStore.ResetForTests();
            try
            {
                if (Directory.Exists(_dir))
                    Directory.Delete(_dir, true);
            }
            catch { }
            try
            {
                // Keep Unity's folder registration synchronized with fixture cleanup.
                AssetDatabase.DeleteAsset(TestFolder);
                string dp = Application.dataPath.Replace('\\', '/');
                string abs = Path.Combine(dp.Substring(0, dp.Length - "Assets".Length), TestFolder);
                if (Directory.Exists(abs))
                    Directory.Delete(abs, true);
                if (File.Exists(abs + ".meta"))
                    File.Delete(abs + ".meta");
            }
            catch { }
        }

        private static JObject Call(JObject p) => JObject.Parse(JsonConvert.SerializeObject(GenerateImage.HandleCommand(p)));

        [TestCase(false)]
        [TestCase(true)]
        public void RemoveBackground_IsExplicitlyUnsupportedWithoutProviderJobsOrFileMutation(bool configured)
        {
            if (configured)
                _store.Set("fal", "fixture-only");
            var transport = new FakeHttpTransport();
            AssetGenJobManager.TransportOverrideForTests = transport;
            const string source = TestFolder + "/original.png";
            byte[] original = { 137, 80, 78, 71, 1, 2, 3, 4 };
            WriteProjectFile(source, original);
            string output = TestFolder + "/must-not-create";

            JObject response = Call(
                new JObject
                {
                    ["action"] = "remove_background",
                    ["provider"] = "fal",
                    ["image_path"] = source,
                    ["output_folder"] = output,
                }
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("unsupported", response.Value<string>("error").ToLowerInvariant());
            Assert.AreEqual("unsupported_capability", response["data"]?.Value<string>("reason"));
            Assert.AreEqual("remove_background", response["data"]?.Value<string>("capability"));
            Assert.AreEqual(false, response["data"]?.Value<bool>("supported"));
            Assert.IsNull(response["data"]?["job_id"]);
            Assert.AreEqual(0, AssetGenJobManager.RecentJobs().Count);
            Assert.AreEqual(0, transport.RecordedRequests.Count);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(AssetGenPaths.ToAbsolute(source)));
            Assert.IsFalse(Directory.Exists(AssetGenPaths.ToAbsolute(output)));
        }

        [Test]
        public void UnknownAction_DoesNotAdvertiseUnsupportedBackgroundRemoval()
        {
            JObject response = Call(new JObject { ["action"] = "unknown" });

            Assert.IsFalse(response.Value<bool>("success"));
            StringAssert.Contains("Supported:", response.Value<string>("error"));
            StringAssert.DoesNotContain("remove_background", response.Value<string>("error"));
        }

        [Test]
        public void ImageProviderCapabilitiesAdvertiseOnlySupportedGenerationModes()
        {
            JObject response = Call(new JObject { ["action"] = "list_providers" });

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(2, ((JArray)response["data"]["providers"]).Count);
            foreach (var provider in response["data"]["providers"])
            {
                CollectionAssert.AreEquivalent(new[] { "text", "image" }, provider["capabilities"].ToObject<string[]>());
                CollectionAssert.DoesNotContain(provider["capabilities"].ToObject<string[]>(), "remove_background");
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Generate_ExplicitModelAndOutputStillSubmitWithTransparentOption(bool transparent)
        {
            _store.Set("fal", "fixture-only");
            var transport = new FakeHttpTransport();
            AssetGenJobManager.TransportOverrideForTests = transport;

            JObject response = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = "fal",
                    ["model"] = FalAdapter.DefaultModel,
                    ["mode"] = "text",
                    ["prompt"] = "fixture",
                    ["output_folder"] = TestFolder,
                    ["transparent"] = transparent,
                }
            );

            Assert.AreEqual("pending", response.Value<string>("_mcp_status"), response.ToString());
            Assert.IsNotEmpty(response["data"].Value<string>("job_id"));
            Assert.AreEqual(1, AssetGenJobManager.RecentJobs().Count);
            AssetGenJobManager.TryAdvanceForTests(response["data"].Value<string>("job_id"));
            Assert.AreEqual(1, transport.RecordedRequests.Count);
        }

        [TestCase("image", false)]
        [TestCase("image", true)]
        [TestCase("audio", false)]
        [TestCase("audio", true)]
        [TestCase("model", false)]
        [TestCase("model", true)]
        public void Generate_OutputFolderFileConflict_DoesNotCreateJobOrSubmit(string kind, bool ancestor)
        {
            _store.Set("fal", "fixture-only");
            _store.Set("tripo", "fixture-only");
            var transport = new FakeHttpTransport();
            AssetGenJobManager.TransportOverrideForTests = transport;
            string relative = "Assets/__McpGenerationOutput_" + Guid.NewGuid().ToString("N") + ".txt";
            string absolute = AssetGenPaths.ToAbsolute(relative);
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                File.WriteAllText(absolute, "preserve");
                var request = new JObject
                {
                    ["action"] = "generate",
                    ["prompt"] = "fixture",
                    ["output_folder"] = ancestor ? relative + "/new/child" : relative,
                };
                object result =
                    kind == "image" ? GenerateImage.HandleCommand(request)
                    : kind == "audio" ? GenerateAudio.HandleCommand(request)
                    : GenerateModel.HandleCommand(request);
                var response = JObject.FromObject(result);
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                StringAssert.Contains("output_folder", response.Value<string>("error"));
                Assert.AreEqual(0, AssetGenJobManager.RecentJobs().Count);
                Assert.AreEqual(0, transport.RecordedRequests.Count);
                Assert.AreEqual("preserve", File.ReadAllText(absolute));
            }
            finally
            {
                File.Delete(absolute);
                AssetDatabase.AllowAutoRefresh();
            }
        }

        [TestCase("fal", "width")]
        [TestCase("fal", "height")]
        [TestCase("openrouter", "width")]
        [TestCase("openrouter", "height")]
        public void IncompleteDimensionsAreRefusedBeforeJobCreation(string provider, string dimension)
        {
            _store.Set(provider, "fixture-only");
            var http = new FakeHttpTransport();
            AssetGenJobManager.TransportOverrideForTests = http;
            var response = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = provider,
                    ["prompt"] = "cat",
                    [dimension] = 512,
                }
            );
            Assert.IsFalse((bool)response["success"]);
            StringAssert.Contains("width", (string)response["error"]);
            StringAssert.Contains("height", (string)response["error"]);
            Assert.IsEmpty(AssetGenJobManager.RecentJobs());
            Assert.IsEmpty(http.RecordedRequests);
        }

        [TestCase("list_models")]
        [TestCase("refresh_models")]
        public void CatalogModeIsCaseInsensitiveAndRejectsUnknownValues(string action)
        {
            var request = new JObject
            {
                ["action"] = action,
                ["provider"] = "fal",
                ["mode"] = "invalid",
            };
            var response = Call(request);
            Assert.IsFalse((bool)response["success"]);
            StringAssert.Contains("mode", (string)response["error"]);
            request["mode"] = "TeXt";
            var valid = Call(request);
            Assert.IsTrue((bool)valid["success"]);
            Assert.IsNotEmpty((JArray)valid["data"]["models"]);
        }

        [TestCase("fal", "garbage")]
        [TestCase("openrouter", "text_typo")]
        public void Generate_UnknownMode_DoesNotCreateJobOrSubmit(string provider, string mode)
        {
            _store.Set(provider, "fixture-only");
            var transport = new FakeHttpTransport();
            AssetGenJobManager.TransportOverrideForTests = transport;
            JObject response = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = provider,
                    ["mode"] = mode,
                    ["prompt"] = "a cat",
                }
            );
            Assert.AreEqual(false, (bool)response["success"]);
            StringAssert.Contains("mode", (string)response["error"]);
            Assert.AreEqual(0, AssetGenJobManager.RecentJobs().Count);
            Assert.AreEqual(0, transport.RecordedRequests.Count);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("TeXt")]
        [TestCase("ImAgE")]
        public void Generate_DefaultAndMixedCaseModes_StillSubmit(string mode)
        {
            _store.Set("fal", "fixture-only");
            var transport = new FakeHttpTransport();
            AssetGenJobManager.TransportOverrideForTests = transport;
            JObject response = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["mode"] = mode,
                    ["prompt"] = "a cat",
                    ["imageUrl"] = "https://fixture.invalid/source.png",
                    ["transparent"] = false,
                    ["width"] = 0,
                    ["height"] = 0,
                }
            );
            Assert.AreEqual(true, (bool)response["success"]);
            Assert.AreEqual(1, AssetGenJobManager.RecentJobs().Count);
            AssetGenJobManager.TryAdvanceForTests((string)response["data"]["job_id"]);
            Assert.AreEqual(1, transport.RecordedRequests.Count);
        }

        private static string ProjectRoot()
        {
            string dp = Application.dataPath.Replace('\\', '/');
            return dp.Substring(0, dp.Length - "Assets".Length);
        }

        private static string WriteProjectFile(string rel, byte[] bytes)
        {
            string abs = Path.Combine(ProjectRoot(), rel).Replace('\\', '/');
            Directory.CreateDirectory(Path.GetDirectoryName(abs));
            File.WriteAllBytes(abs, bytes);
            return rel;
        }

        [Test]
        public void Generate_WithKey_ReturnsPendingJobId()
        {
            _store.Set("fal", "falkey");
            JObject gen = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = "fal",
                    ["mode"] = "text",
                    ["prompt"] = "a cat",
                }
            );
            Assert.AreEqual("pending", (string)gen["_mcp_status"]);
            Assert.IsFalse(string.IsNullOrEmpty((string)gen["data"]["job_id"]));
        }

        [Test]
        public void Generate_NoKey_ReturnsError()
        {
            JObject resp = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = "fal",
                    ["mode"] = "text",
                    ["prompt"] = "a cat",
                }
            );
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("No API key", (string)resp["error"]);
        }

        [Test]
        public void Generate_ImageMode_MissingFile_ReturnsError()
        {
            _store.Set("fal", "falkey");
            JObject resp = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = "fal",
                    ["mode"] = "image",
                    ["imagePath"] = "Assets/does_not_exist_zzz.png",
                    ["allowImageUpload"] = true,
                }
            );
            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("not found", ((string)resp["error"]).ToLowerInvariant());
        }

        [Test]
        public void Generate_ImageMode_PathOutsideAssets_ReturnsError()
        {
            _store.Set("fal", "falkey");
            string tmp = Path.Combine(Path.GetTempPath(), "mcp_imgin_" + Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(tmp, new byte[] { 137, 80, 78, 71 });
            try
            {
                JObject resp = Call(
                    new JObject
                    {
                        ["action"] = "generate",
                        ["provider"] = "fal",
                        ["mode"] = "image",
                        ["imagePath"] = tmp,
                        ["allowImageUpload"] = true,
                        ["prompt"] = "edit it",
                    }
                );
                Assert.AreEqual(false, (bool)resp["success"]);
                StringAssert.Contains("Assets", (string)resp["error"]);
            }
            finally
            {
                try
                {
                    File.Delete(tmp);
                }
                catch { }
            }
        }

        [Test]
        public void Generate_ImageMode_ProjectLocalPath_Accepted_ReturnsPending()
        {
            _store.Set("fal", "falkey");
            string rel = WriteProjectFile(TestFolder + "/ref.png", new byte[] { 137, 80, 78, 71 });

            JObject gen = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = "fal",
                    ["mode"] = "image",
                    ["imagePath"] = rel,
                    ["allowImageUpload"] = true,
                    ["prompt"] = "edit it",
                }
            );

            Assert.AreEqual("pending", (string)gen["_mcp_status"]);
        }

        [Test]
        public void Generate_ImageMode_UnsupportedExtension_ReturnsError()
        {
            _store.Set("fal", "falkey");
            string rel = WriteProjectFile(TestFolder + "/bad.tga", new byte[] { 0, 0, 2 });

            JObject resp = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = "fal",
                    ["mode"] = "image",
                    ["imagePath"] = rel,
                    ["allowImageUpload"] = true,
                    ["prompt"] = "x",
                }
            );

            Assert.AreEqual(false, (bool)resp["success"]);
            StringAssert.Contains("Unsupported", (string)resp["error"]);
        }

        [Test]
        public void ListProviders_ImageOnly()
        {
            JObject resp = Call(new JObject { ["action"] = "list_providers" });
            Assert.AreEqual(true, (bool)resp["success"]);
            string s = resp.ToString();
            StringAssert.Contains("fal", s);
            StringAssert.Contains("openrouter", s);
            StringAssert.DoesNotContain("tripo", s); // model providers excluded
        }

        [Test]
        public void Generate_UnknownProvider_ReturnsError()
        {
            _store.Set("bogus", "k");
            JObject resp = Call(
                new JObject
                {
                    ["action"] = "generate",
                    ["provider"] = "bogus",
                    ["mode"] = "text",
                    ["prompt"] = "a cat",
                }
            );
            Assert.AreEqual(false, (bool)resp["success"]);
        }

        private static HttpResult FalStatus(HttpRequestSpec spec) =>
            spec.Url.EndsWith("/status")
                ? new HttpResult
                {
                    Status = 200,
                    IsSuccess = true,
                    Text = "{\"status\":\"IN_PROGRESS\"}",
                }
                : new HttpResult
                {
                    Status = 200,
                    IsSuccess = true,
                    Text = "{\"response_url\":\"https://queue.fal.run/x/requests/r1\"}",
                };

        [Test]
        public void Generate_NoModelParam_UsesSelectedImageModelPref()
        {
            _store.Set("fal", "falkey");
            AssetGenPrefs.SetSelectedModel("image", "fal", "fal-ai/flux-2-pro");
            var fake = new FakeHttpTransport { Handler = FalStatus };
            AssetGenJobManager.TransportOverrideForTests = fake;
            AssetGenJobManager.PollIntervalSeconds = 0;
            try
            {
                JObject gen = Call(
                    new JObject
                    {
                        ["action"] = "generate",
                        ["provider"] = "fal",
                        ["mode"] = "text",
                        ["prompt"] = "a cat",
                    }
                );
                string jobId = (string)gen["data"]["job_id"];
                for (int i = 0; i < 6; i++)
                    AssetGenJobManager.TryAdvanceForTests(jobId);

                HttpRequestSpec post = fake.RecordedRequests.Find(r => r.Method == "POST");
                Assert.IsNotNull(post, "expected a submit POST");
                StringAssert.Contains("flux-2-pro", post.Url); // pref drove the model when none was passed
            }
            finally
            {
                AssetGenPrefs.SetSelectedModel("image", "fal", "");
            }
        }

        [Test]
        public void Generate_ExplicitModel_OverridesPref()
        {
            _store.Set("fal", "falkey");
            AssetGenPrefs.SetSelectedModel("image", "fal", "fal-ai/flux-2-pro");
            var fake = new FakeHttpTransport { Handler = FalStatus };
            AssetGenJobManager.TransportOverrideForTests = fake;
            AssetGenJobManager.PollIntervalSeconds = 0;
            try
            {
                JObject gen = Call(
                    new JObject
                    {
                        ["action"] = "generate",
                        ["provider"] = "fal",
                        ["mode"] = "text",
                        ["prompt"] = "a cat",
                        ["model"] = "fal-ai/flux-2/flash",
                    }
                );
                string jobId = (string)gen["data"]["job_id"];
                for (int i = 0; i < 6; i++)
                    AssetGenJobManager.TryAdvanceForTests(jobId);

                HttpRequestSpec post = fake.RecordedRequests.Find(r => r.Method == "POST");
                Assert.IsNotNull(post);
                StringAssert.Contains("flux-2/flash", post.Url);
                StringAssert.DoesNotContain("flux-2-pro", post.Url);
            }
            finally
            {
                AssetGenPrefs.SetSelectedModel("image", "fal", "");
            }
        }

        [TestCase(true, true, true)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, true)]
        public void ImageImport_ValidPng_AppliesSettingsAndProducesRequestedAsset(bool asSprite, bool transparent, bool isColor)
        {
            const string path = TestFolder + "/usable.png";
            // Complete one-pixel RGBA PNG, including valid image data and checksums.
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAEElEQVR4AQEFAPr/AP8A//8G/gL+712xfAAAAABJRU5ErkJggg==");
            WriteProjectFile(path, png);
            UnityEditor.AssetDatabase.Refresh();
            var job = new AssetGenJob { State = AssetGenJobState.Importing };

            Assert.AreSame(job, ImageImportPipeline.ImportInto(job, path, asSprite, transparent, isColor));
            Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
            Assert.AreEqual(path, job.AssetPath);
            Assert.IsNotEmpty(job.AssetGuid);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Texture2D>(path));
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            Assert.IsNotNull(importer);
            Assert.AreEqual(asSprite ? TextureImporterType.Sprite : TextureImporterType.Default, importer.textureType);
            Assert.AreEqual(transparent, importer.alphaIsTransparency);
            Assert.AreEqual(isColor, importer.sRGBTexture);
            if (asSprite)
            {
                Assert.AreEqual(SpriteImportMode.Single, importer.spriteImportMode);
                Assert.IsFalse(importer.mipmapEnabled);
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Sprite>(path));
            }
        }

        [Test]
        public void ImageImport_FolderWithImageExtension_DoesNotPublishUsableAsset()
        {
            const string path = TestFolder + "/folder.png";
            Directory.CreateDirectory(AssetGenPaths.ToAbsolute(path));
            AssetDatabase.Refresh();
            Assert.IsTrue(AssetDatabase.IsValidFolder(path), "The control must be a registered folder.");
            Assert.IsNotEmpty(AssetDatabase.AssetPathToGUID(path), "A GUID alone must not indicate a usable image.");
            var job = new AssetGenJob { State = AssetGenJobState.Importing };

            ImageImportPipeline.ImportInto(job, path, true, true, true);

            Assert.AreEqual(AssetGenJobState.Failed, job.State);
            StringAssert.Contains("image path is a directory", job.Error);
            Assert.IsNull(job.AssetPath);
            Assert.IsNull(job.AssetGuid);
            Assert.IsTrue(Directory.Exists(AssetGenPaths.ToAbsolute(path)));
        }

        [Test]
        public void OpenRouterInline_EndToEnd_ReachesDone()
        {
            _store.Set("openrouter", "orkey");
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAEElEQVR4AQEFAPr/AP8A//8G/gL+712xfAAAAABJRU5ErkJggg==");
            string b64 = Convert.ToBase64String(png);
            AssetGenJobManager.TransportOverrideForTests = new FakeHttpTransport
            {
                Handler = spec => new HttpResult
                {
                    Status = 200,
                    IsSuccess = true,
                    Text = "{\"choices\":[{\"message\":{\"images\":[{\"image_url\":{\"url\":\"data:image/png;base64," + b64 + "\"}}]}}]}",
                },
            };
            AssetGenJobManager.PollIntervalSeconds = 0;
            AssetGenJobManager.ImportOverrideForTests = (job, path) =>
            {
                job.AssetPath = path;
                return job;
            };

            var req = new ImageGenRequest
            {
                Provider = "openrouter",
                Mode = "text",
                Prompt = "a cat",
                Name = "imgtest",
                OutputFolder = TestFolder,
            };
            AssetGenJob job = AssetGenJobManager.StartImageGeneration(req);

            int guard = 0;
            while (!AssetGenJobManager.TryAdvanceForTests(job.JobId) && guard++ < 50) { }
            Assert.Less(guard, 50);
            Assert.AreEqual(AssetGenJobState.Done, job.State, job.Error);
            StringAssert.EndsWith("imgtest.png", job.AssetPath);
        }
    }
}
