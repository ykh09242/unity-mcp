using System.Reflection;
using MCPForUnity.Editor.Helpers;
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
    public class ManageSceneHierarchyPagingTests
    {
        private GameObject _root;
        private readonly System.Collections.Generic.List<GameObject> _created = new System.Collections.Generic.List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            for (int i = 0; i < _created.Count; i++)
            {
                if (_created[i] != null)
                    Object.DestroyImmediate(_created[i]);
            }
            _created.Clear();

            if (_root != null)
            {
                Object.DestroyImmediate(_root);
                _root = null;
            }
        }

        [Test, Explicit("Controller-owned large workload cohort only.")]
        public void LargeHierarchyCohortPreservesEveryChildInOrder()
        {
            const int count = 10000;
            _root = new GameObject("CohortParent");
            for (int i = 0; i < count; i++)
                new GameObject("Child" + i).transform.SetParent(_root.transform);
            MCPForUnityTests.WorkloadProbe.Run("hierarchy_references", "hierarchy", count, () =>
            {
                var names = new System.Text.StringBuilder();
                for (int cursor = 0; cursor < count; cursor += 100)
                {
                    var response = JObject.FromObject(
                        ManageScene.HandleCommand(
                            new JObject
                            {
                                ["action"] = "get_hierarchy",
                                ["parent"] = _root.GetInstanceIDCompat(),
                                ["cursor"] = cursor,
                                ["pageSize"] = 100,
                                ["maxNodes"] = 100,
                            }
                        )
                    );
                    Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                    var data = response["data"];
                    Assert.AreEqual(count, data.Value<int>("total"));
                    var items = (JArray)data["items"];
                    Assert.AreEqual(100, items.Count);
                    int end = cursor + items.Count;
                    Assert.AreEqual(end < count, data.Value<bool>("truncated"));
                    Assert.AreEqual(end < count ? end.ToString() : null, data.Value<string>("next_cursor"));
                    for (int i = 0; i < items.Count; i++)
                    {
                        Assert.AreEqual(_root.transform.GetChild(cursor + i).gameObject.GetInstanceIDCompat(), items[i].Value<int>("instanceID"));
                        names.Append(items[i].Value<string>("name")).Append('\n');
                    }
                }
                return names.ToString();
            });
        }

        [Test]
        public void GetHierarchy_AdditiveParentReportsItsSceneWhileRootPagesReportTheActiveScene()
        {
            const string template = "Assets/Tests/EditMode/Tools/UIEditingEmptyScene.unity";
            string folderName = "HierarchyPages_" + System.Guid.NewGuid().ToString("N");
            string folder = "Assets/" + folderName;
            var previous = SceneManager.GetActiveScene();
            Scene active = default;
            Scene additive = default;
            Assert.IsNotEmpty(AssetDatabase.CreateFolder("Assets", folderName));
            try
            {
                string activePath = folder + "/Active.unity";
                string additivePath = folder + "/Additive.unity";
                Assert.IsTrue(AssetDatabase.CopyAsset(template, activePath));
                Assert.IsTrue(AssetDatabase.CopyAsset(template, additivePath));
                active = EditorSceneManager.OpenScene(activePath, OpenSceneMode.Additive);
                additive = EditorSceneManager.OpenScene(additivePath, OpenSceneMode.Additive);
                if (SceneManager.GetActiveScene() != additive)
                    Assert.IsTrue(SceneManager.SetActiveScene(additive));
                var parent = new GameObject("AdditiveParent");
                var child = new GameObject("AdditiveChild");
                child.transform.SetParent(parent.transform);
                Assert.IsTrue(SceneManager.SetActiveScene(active));
                var command = new JObject { ["action"] = "get_hierarchy", ["parent"] = parent.GetInstanceIDCompat() };
                var children = JObject.FromObject(ManageScene.HandleCommand(command));
                Assert.IsTrue(children.Value<bool>("success"), children.ToString());
                StringAssert.Contains(additive.name, children.Value<string>("message"));
                Assert.AreEqual(additive.name, children["data"].Value<string>("sceneName"));
                Assert.AreEqual(additivePath, children["data"].Value<string>("scenePath"));
                Assert.IsTrue(JToken.DeepEquals(SceneValidation.SceneHandle(additive), children["data"]["scene_handle"]));
                Assert.AreEqual(child.GetInstanceIDCompat(), children["data"]["items"][0].Value<int>("instanceID"));

                command.Remove("parent");
                var roots = JObject.FromObject(ManageScene.HandleCommand(command));
                Assert.IsTrue(JToken.DeepEquals(SceneValidation.SceneHandle(active), roots["data"]["scene_handle"]));
                Assert.AreEqual(active.path, roots["data"].Value<string>("scenePath"));
                Assert.AreEqual(active, SceneManager.GetActiveScene());
            }
            finally
            {
                if (previous.IsValid() && previous.isLoaded)
                    SceneManager.SetActiveScene(previous);
                if (additive.IsValid() && additive.isLoaded)
                    EditorSceneManager.CloseScene(additive, true);
                if (active.IsValid() && active.isLoaded)
                    EditorSceneManager.CloseScene(active, true);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void GetHierarchy_PaginatesRoots_AndSupportsChildrenPaging()
        {
            // Arrange: create many roots so paging must occur.
            // Note: Keep counts modest to avoid slowing EditMode tests.
            const int rootCount = 40;
            for (int i = 0; i < rootCount; i++)
            {
                _created.Add(new GameObject($"HS_Root_{i:D2}"));
            }

            _root = new GameObject("HS_Parent");
            for (int i = 0; i < 15; i++)
            {
                var child = new GameObject($"HS_Child_{i:D2}");
                child.transform.SetParent(_root.transform);
            }

            // Act: request a small page to force truncation
            var p1 = new JObject { ["action"] = "get_hierarchy", ["pageSize"] = 10 };
            var raw1 = ManageScene.HandleCommand(p1);
            var res1 = raw1 as JObject ?? JObject.FromObject(raw1);

            // Assert: envelope success + payload shape
            Assert.IsTrue(res1.Value<bool>("success"), res1.ToString());
            var data1 = res1["data"] as JObject;
            Assert.IsNotNull(data1, "Expected data payload to be an object.");
            Assert.AreEqual("roots", data1.Value<string>("scope"));
            Assert.AreEqual(true, data1.Value<bool>("truncated"), "Expected truncation when pageSize < root count.");
            Assert.IsNotNull(data1["next_cursor"], "Expected next_cursor when truncated.");

            var items1 = data1["items"] as JArray;
            Assert.IsNotNull(items1, "Expected items array.");
            Assert.AreEqual(10, items1.Count, "Expected exactly pageSize items returned.");

            // Act: fetch next page of roots using next_cursor
            var cursor = data1.Value<string>("next_cursor");
            var p2 = new JObject
            {
                ["action"] = "get_hierarchy",
                ["pageSize"] = 10,
                ["cursor"] = cursor,
            };
            var raw2 = ManageScene.HandleCommand(p2);
            var res2 = raw2 as JObject ?? JObject.FromObject(raw2);
            Assert.IsTrue(res2.Value<bool>("success"), res2.ToString());
            var data2 = res2["data"] as JObject;
            Assert.IsNotNull(data2);
            var items2 = data2["items"] as JArray;
            Assert.IsNotNull(items2);
            Assert.AreEqual(10, items2.Count);

            // Act: page children of a specific parent via 'parent' param (instance ID)
            var pChildren = new JObject
            {
                ["action"] = "get_hierarchy",
                ["parent"] = _root.GetInstanceIDCompat(),
                ["pageSize"] = 7,
            };
            var rawChildren = ManageScene.HandleCommand(pChildren);
            var resChildren = rawChildren as JObject ?? JObject.FromObject(rawChildren);
            Assert.IsTrue(resChildren.Value<bool>("success"), resChildren.ToString());
            var dataChildren = resChildren["data"] as JObject;
            Assert.IsNotNull(dataChildren);
            Assert.AreEqual("children", dataChildren.Value<string>("scope"));
            Assert.AreEqual(true, dataChildren.Value<bool>("truncated"));
            Assert.IsNotNull(dataChildren["next_cursor"]);
            var childItems = dataChildren["items"] as JArray;
            Assert.IsNotNull(childItems);
            Assert.AreEqual(7, childItems.Count);
        }

        [TestCase(4, 4, 100, 4, true, "8")]
        [TestCase(4, 4, 2, 2, true, "6")]
        [TestCase(8, 4, 100, 3, false, null)]
        [TestCase(11, 4, 100, 0, false, null)]
        [TestCase(int.MaxValue, 4, 100, 0, false, null)]
        public void GetHierarchy_ChildPagesPreserveOrderAndClampEndCursor(
            int cursor,
            int pageSize,
            int maxNodes,
            int expectedCount,
            bool truncated,
            string nextCursor
        )
        {
            _root = new GameObject("HS_PagedParent");
            for (int i = 0; i < 11; i++)
                new GameObject($"HS_PagedChild_{i:D2}").transform.SetParent(_root.transform);

            var response = JObject.FromObject(
                ManageScene.HandleCommand(
                    new JObject
                    {
                        ["action"] = "get_hierarchy",
                        ["parent"] = _root.GetInstanceIDCompat(),
                        ["cursor"] = cursor,
                        ["pageSize"] = pageSize,
                        ["maxNodes"] = maxNodes,
                    }
                )
            );

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            var data = (JObject)response["data"];
            Assert.AreEqual("children", data.Value<string>("scope"));
            Assert.AreEqual(11, data.Value<int>("total"));
            Assert.AreEqual(System.Math.Min(cursor, 11), data.Value<int>("cursor"));
            Assert.AreEqual(truncated, data.Value<bool>("truncated"));
            Assert.AreEqual(nextCursor, data.Value<string>("next_cursor"));
            var items = (JArray)data["items"];
            Assert.AreEqual(expectedCount, items.Count);
            for (int i = 0; i < items.Count; i++)
                Assert.AreEqual(_root.transform.GetChild(cursor + i).gameObject.GetInstanceIDCompat(), items[i].Value<int>("instanceID"));
        }

        [Test]
        public void NamedCameraScreenshotKeepsTheCurrentWindowAndDoesNotOpenAGameView()
        {
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                Assert.Ignore("A graphics device is required.");
            string id = "CameraProbe" + System.Guid.NewGuid().ToString("N");
            var go = new GameObject(id);
            _created.Add(go);
            var camera = go.AddComponent<Camera>();
            camera.enabled = false;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = Color.green;
            var target = RenderTexture.GetTemporary(320, 180, 24);
            camera.targetTexture = target;
            var type = System.Type.GetType("UnityEditor.GameView,UnityEditor");
            var views = UnityEngine.Resources.FindObjectsOfTypeAll(type);
            var original = EditorWindow.focusedWindow;
            string folder = "Captures/" + id;
            try
            {
                if (!Application.isBatchMode)
                {
                    var view = SceneView.lastActiveSceneView;
                    if (view != null)
                        view.Focus();
                }
                var before = EditorWindow.focusedWindow;
                var result = JObject.FromObject(
                    ManageScene.HandleCommand(
                        new JObject
                        {
                            ["action"] = "screenshot",
                            ["camera"] = id,
                            ["fileName"] = id + ".png",
                            ["includeImage"] = true,
                            ["maxResolution"] = 128,
                            ["outputFolder"] = folder,
                        }
                    )
                );
                Assert.IsTrue((bool)result["success"], (string)result["error"]);
                var data = result["data"];
                Assert.AreEqual(id, (string)data["camera"]);
                Assert.IsTrue(System.IO.File.Exists((string)data["fullPath"]));
                Assert.IsNotEmpty((string)data["imageBase64"]);
                Assert.AreEqual(128, (int)data["imageWidth"]);
                Assert.AreEqual(72, (int)data["imageHeight"]);
                void AssertPng(byte[] bytes, int w, int h)
                {
                    int Big(int i) => (bytes[i] << 24) | (bytes[i + 1] << 16) | (bytes[i + 2] << 8) | bytes[i + 3];
                    Assert.AreEqual(w, Big(16));
                    Assert.AreEqual(h, Big(20));
                }
                AssertPng(System.IO.File.ReadAllBytes((string)data["fullPath"]), 320, 180);
                AssertPng(System.Convert.FromBase64String((string)data["imageBase64"]), 128, 72);
                CollectionAssert.AreEquivalent(views, UnityEngine.Resources.FindObjectsOfTypeAll(type));
                Assert.AreSame(before, EditorWindow.focusedWindow);
            }
            finally
            {
                camera.targetTexture = null;
                RenderTexture.ReleaseTemporary(target);
                if (original != null && EditorWindow.focusedWindow != original)
                    original.Focus();
                string path = System.IO.Path.Combine(folder, id + ".png");
                if (System.IO.File.Exists(path))
                    System.IO.File.Delete(path);
                if (System.IO.Directory.Exists(folder))
                    System.IO.Directory.Delete(folder);
            }
        }

        [Test]
        public void Screenshot_SceneViewRejectsSupersizeAboveOne()
        {
            var raw = ManageScene.HandleCommand(
                new JObject
                {
                    ["action"] = "screenshot",
                    ["captureSource"] = "scene_view",
                    ["superSize"] = 2,
                }
            );
            var response = raw as JObject ?? JObject.FromObject(raw);

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("does not support super_size above 1", response.Value<string>("error"));
        }

        [Test]
        public void EditorWindowScreenshotUtility_SanitizesFileName()
        {
            var helperType = typeof(ManageScene).Assembly.GetType("MCPForUnity.Editor.Helpers.EditorWindowScreenshotUtility");
            Assert.IsNotNull(helperType, "Expected EditorWindowScreenshotUtility type.");

            var sanitizeMethod = helperType.GetMethod("SanitizeFileName", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(sanitizeMethod, "Expected SanitizeFileName helper.");

            string sanitized = (string)sanitizeMethod.Invoke(null, new object[] { "../evil/path/shot" });
            Assert.AreEqual("shot", sanitized);
            Assert.IsFalse(sanitized.Contains("/"));
            Assert.IsFalse(sanitized.Contains("\\"));
            Assert.IsFalse(sanitized.Contains(".."));

            string[] reservedInputs = { "CON", "NUL", "PRN", "AUX", "../CON.txt", "folder/COM1.log", "nested\\LPT9", "CON ", "NUL." };
            foreach (string input in reservedInputs)
            {
                sanitized = (string)sanitizeMethod.Invoke(null, new object[] { input });
                string sanitizedStem = System.IO.Path.GetFileNameWithoutExtension(sanitized);
                Assert.IsFalse(
                    string.Equals(sanitizedStem, "CON", System.StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sanitizedStem, "NUL", System.StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sanitizedStem, "PRN", System.StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sanitizedStem, "AUX", System.StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sanitizedStem, "COM1", System.StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sanitizedStem, "LPT9", System.StringComparison.OrdinalIgnoreCase),
                    $"Expected reserved device name to be sanitized for input '{input}', got '{sanitized}'."
                );
                Assert.IsFalse(sanitized.Contains("/"));
                Assert.IsFalse(sanitized.Contains("\\"));
                Assert.IsFalse(sanitized.Contains(".."));
            }
        }

        [Test]
        public void EditorWindowScreenshotUtility_ClampsSceneViewSupersizeToOne()
        {
            var helperType = typeof(ManageScene).Assembly.GetType("MCPForUnity.Editor.Helpers.EditorWindowScreenshotUtility");
            Assert.IsNotNull(helperType, "Expected EditorWindowScreenshotUtility type.");

            var normalizeMethod = helperType.GetMethod("NormalizeSceneViewSuperSize", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(normalizeMethod, "Expected NormalizeSceneViewSuperSize helper.");

            int normalized = (int)normalizeMethod.Invoke(null, new object[] { 4 });
            Assert.AreEqual(1, normalized);

            normalized = (int)normalizeMethod.Invoke(null, new object[] { 0 });
            Assert.AreEqual(1, normalized);
        }

        [Test]
        public void Screenshot_ViewTargetAcceptedForGameView()
        {
            // view_target should be accepted for game_view (positioned capture path).
            // It will fail to resolve a non-existent GO, but should NOT reject the parameter itself.
            var raw = ManageScene.HandleCommand(new JObject { ["action"] = "screenshot", ["viewTarget"] = "NonExistentObject" });
            var response = raw as JObject ?? JObject.FromObject(raw);

            // Should attempt positioned capture and fail to resolve the GO — not reject the param
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("not found", response.Value<string>("error"));
        }

        [Test]
        public void CalculateFrameBounds_UsesCollider2D()
        {
            var helperType = typeof(ManageScene).GetMethod("CalculateFrameBounds", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(helperType, "Expected CalculateFrameBounds helper.");

            var root = new GameObject("HS_2D");
            _created.Add(root);
            var collider = root.AddComponent<BoxCollider2D>();
            collider.size = new Vector2(4f, 2f);
            collider.offset = new Vector2(1f, -1f);

            Bounds bounds = (Bounds)helperType.Invoke(null, new object[] { root });
            Assert.Greater(bounds.size.x, 0.1f);
            Assert.Greater(bounds.size.y, 0.1f);
        }
    }
}
