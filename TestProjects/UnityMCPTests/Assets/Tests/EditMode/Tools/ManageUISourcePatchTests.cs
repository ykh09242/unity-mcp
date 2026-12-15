using System;
using System.IO;
using System.Reflection;
using System.Text;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManageUISourcePatchTests
    {
        private string folder;

        private string Full(string path) => Path.Combine(Application.dataPath, path.Substring(7));

        private static JObject Send(JObject request) => JObject.FromObject(ManageUI.HandleCommand(request));

        private string Create(string extension, string source, bool bom = false, bool import = true)
        {
            folder = "Assets/ui-source-patch-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Full(folder));
            string path = folder + "/Owned." + extension;
            File.WriteAllText(Full(path), source, new UTF8Encoding(bom));
            if (import)
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return path;
        }

        private static JObject Request(string path, string selector, JObject changes, bool preview = true, string hash = null) =>
            new JObject
            {
                ["action"] = "patch_source",
                ["path"] = path,
                ["source_selector"] = selector,
                ["source_changes"] = changes,
                ["preview"] = preview,
                ["expected_source_hash"] = hash,
            };

        [TearDown]
        public void Cleanup()
        {
            if (folder != null)
                AssetDatabase.DeleteAsset(folder);
            folder = null;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PublicationFailure_LeavesCompleteOriginalAndMetadata(bool preventCleanup)
        {
            // Given a BOM source with existing native metadata and an injected publication fault.
            string path = Create("uss", ".title { color: red; }", true);
            byte[] original = File.ReadAllBytes(Full(path));
            byte[] metadata = File.ReadAllBytes(Full(path) + ".meta");
            JObject preview = Send(Request(path, ".title", new JObject { ["color"] = "blue" }));
            var hook = typeof(ManageUI)
                .Assembly.GetType("MCPForUnity.Editor.Tools.UISourcePatch")
                .GetField("BeforeCommitForTests", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(hook, "Publication must expose its deterministic failure boundary.");
            FileStream lockedStage = null;
            string stagePath = null;
            hook.SetValue(
                null,
                (Action)(
                    () =>
                    {
                        stagePath = Directory.GetFiles(Full(folder), ".mcp-*.tmp")[0];
                        if (preventCleanup)
                            lockedStage = new FileStream(stagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        throw new IOException("injected before atomic commit");
                    }
                )
            );
            try
            {
                // When publication fails, even when the temporary file cannot be cleaned up.
                JObject result = Send(Request(path, ".title", new JObject { ["color"] = "blue" }, false, preview["data"].Value<string>("source_hash")));
                // Then the authoritative bytes and GUID metadata remain complete and unchanged.
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                CollectionAssert.AreEqual(original, File.ReadAllBytes(Full(path)));
                CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Full(path) + ".meta"));
                if (lockedStage != null)
                {
                    byte[] candidate = new byte[lockedStage.Length];
                    Assert.AreEqual(candidate.Length, lockedStage.Read(candidate, 0, candidate.Length));
                    CollectionAssert.AreEqual(new byte[] { 239, 187, 191 }, new ArraySegment<byte>(candidate, 0, 3));
                    Assert.AreEqual(".title { color: blue; }", Encoding.UTF8.GetString(candidate, 3, candidate.Length - 3));
                }
            }
            finally
            {
                hook.SetValue(null, null);
                lockedStage?.Dispose();
                if (stagePath != null && File.Exists(stagePath))
                    File.Delete(stagePath);
            }
        }

        [Test]
        public void ConcurrentPublication_RejectsChangedSourceBeforeCommit()
        {
            // Given a preview followed by a competing complete replacement at the commit boundary.
            string path = Create("uss", ".title { color: red; }");
            JObject preview = Send(Request(path, ".title", new JObject { ["color"] = "blue" }));
            byte[] metadata = File.ReadAllBytes(Full(path) + ".meta");
            var hook = typeof(ManageUI)
                .Assembly.GetType("MCPForUnity.Editor.Tools.UISourcePatch")
                .GetField("BeforeCommitForTests", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(hook);
            hook.SetValue(
                null,
                (Action)(
                    () =>
                    {
                        string replacement = Full(path) + ".external";
                        File.WriteAllText(replacement, ".title { color: green; }", new UTF8Encoding(false));
                        File.Replace(replacement, Full(path), null);
                    }
                )
            );
            try
            {
                // When a stale candidate reaches atomic publication.
                JObject result = Send(Request(path, ".title", new JObject { ["color"] = "blue" }, false, preview["data"].Value<string>("source_hash")));
                // Then the other writer's complete source and metadata are retained.
                Assert.IsFalse(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(".title { color: green; }", File.ReadAllText(Full(path)));
                CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Full(path) + ".meta"));
            }
            finally
            {
                hook.SetValue(null, null);
            }
        }

        [TestCase("uss")]
        [TestCase("uxml")]
        public void LargeSourcePatchPreservesCompleteSource(string extension)
        {
            string padding = new string('x', 2 * 1024 * 1024);
            string source =
                extension == "uss"
                    ? "/*" + padding + "*/\n.title { color: red; }"
                    : "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><!--" + padding + "--><ui:Label name='title' text='Before' /></ui:UXML>";
            string path = Create(extension, source, import: false);
            JObject changes = extension == "uss" ? new JObject { ["color"] = "blue" } : new JObject { ["text"] = "After" };
            string selector = extension == "uss" ? ".title" : "#title";
            JObject preview = Send(Request(path, selector, changes));
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            Assert.AreEqual(source, File.ReadAllText(Full(path)));
            JObject result = Send(Request(path, selector, changes, false, preview["data"].Value<string>("source_hash")));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(extension == "uss" ? source.Replace("color: red", "color: blue") : source.Replace("Before", "After"), File.ReadAllText(Full(path)));
        }

        [Test]
        public void Preview_LabelText_DoesNotWrite_AndApplyPersistsAfterImportWithSameGuid()
        {
            // Given
            const string source = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\">\r\n<!-- keep -->\r\n<ui:Label name='title' text='Before' />\r\n</ui:UXML>";
            string path = Create("uxml", source);
            byte[] before = File.ReadAllBytes(Full(path));
            string guid = AssetDatabase.AssetPathToGUID(path);
            // When
            var preview = Send(Request(path, "#title", new JObject { ["text"] = "After & more" }));
            // Then
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Full(path)));
            Assert.AreEqual("Before", preview["data"]["changes"][0].Value<string>("before"));
            Assert.AreEqual("After &amp; more", preview["data"]["changes"][0].Value<string>("after"));
            var applied = Send(Request(path, "#title", new JObject { ["text"] = "After & more" }, false, preview["data"].Value<string>("source_hash")));
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(source.Replace("Before", "After &amp; more"), File.ReadAllText(Full(path)));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            Assert.AreEqual("After & more", AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(path).CloneTree().Q<Label>("title").text);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
        }

        [Test]
        public void Apply_UssDeclaration_PreservesBomCommentsAndOtherRules()
        {
            // Given
            const string source = "/* keep */\r\n.title { color: red; /* keep too */ width: 10px; }\r\n.other { color: green; }";
            string path = Create("uss", source, true);
            string guid = AssetDatabase.AssetPathToGUID(path);
            var preview = Send(Request(path, ".title", new JObject { ["color"] = "blue" }));
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            // When
            var result = Send(Request(path, ".title", new JObject { ["color"] = "blue" }, false, preview["data"].Value<string>("source_hash")));
            // Then
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            byte[] written = File.ReadAllBytes(Full(path));
            Assert.AreEqual(239, written[0]);
            Assert.AreEqual(187, written[1]);
            Assert.AreEqual(191, written[2]);
            Assert.AreEqual(source.Replace("color: red", "color: blue"), File.ReadAllText(Full(path)));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<StyleSheet>(path));
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
        }

        [Test]
        public void Apply_StaleHash_LeavesExternalWriterBytesUnchanged()
        {
            // Given
            string path = Create("uss", ".title { color: red; }");
            var preview = Send(Request(path, ".title", new JObject { ["color"] = "blue" }));
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            File.WriteAllText(Full(path), ".title { color: green; }", new UTF8Encoding(false));
            byte[] external = File.ReadAllBytes(Full(path));
            // When
            var result = Send(Request(path, ".title", new JObject { ["color"] = "blue" }, false, preview["data"].Value<string>("source_hash")));
            // Then
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(external, File.ReadAllBytes(Full(path)));
        }

        [TestCase(".title { color: red; } .title { color: green; }", "blue")]
        [TestCase(".title { color: red; color: green; }", "blue")]
        [TestCase(".title { color: red; }", "blue; width: 50px")]
        [TestCase(".title { color: red; }", "url('unclosed)")]
        public void UnsupportedUssPatch_RejectsWithoutWriting(string source, string value)
        {
            // Given
            string path = Create("uss", source, import: false);
            byte[] before = File.ReadAllBytes(Full(path));
            // When
            var result = Send(Request(path, ".title", new JObject { ["color"] = value }));
            // Then
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Full(path)));
        }

        [Test]
        public void Apply_WithoutPreviewHash_RejectsWithoutWriting()
        {
            // Given
            string path = Create("uss", ".title { color: red; }");
            byte[] before = File.ReadAllBytes(Full(path));
            // When
            var result = Send(Request(path, ".title", new JObject { ["color"] = "blue" }, false));
            // Then
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Full(path)));
        }

        [TestCase("<ui:Label name='title' text='A'/><ui:Label name='title' text='B'/>", "#title")]
        [TestCase("<ui:Instance template='Card' name='title'/>", "#title")]
        public void UnsupportedOrAmbiguousOwnership_RejectsWithoutWriting(string body, string selector)
        {
            // Given
            string path = Create("uxml", "<ui:UXML xmlns:ui='UnityEngine.UIElements'>" + body + "</ui:UXML>", import: false);
            byte[] before = File.ReadAllBytes(Full(path));
            // When
            var result = Send(Request(path, selector, new JObject { ["text"] = "Changed" }));
            // Then
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(Full(path)));
        }

        [TestCase("text")]
        [TestCase("한text")]
        [TestCase("p:text")]
        public void UxmlSourceMatchesTheEntireAttributeName(string attr)
        {
            string source =
                "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\" xmlns:p=\"urn:fixture\">\n<ui:Label name='title' " + attr + "='Before' />\n</ui:UXML>";
            string path = Create("uxml", source);
            byte[] original = File.ReadAllBytes(Full(path));
            byte[] metadata = File.ReadAllBytes(Full(path) + ".meta");
            string guid = AssetDatabase.AssetPathToGUID(path);
            Assert.IsNotEmpty(guid);
            var changes = new JObject { ["text"] = "After" };
            var preview = Send(Request(path, "#title", changes));
            Assert.AreEqual(attr == "text", preview.Value<bool>("success"), preview.ToString());
            using var sha = System.Security.Cryptography.SHA256.Create();
            string hash = BitConverter.ToString(sha.ComputeHash(original)).Replace("-", "").ToLowerInvariant();
            int imports = 0;
            var previous = ManageUI.BeforeSourceImportForTests;
            ManageUI.BeforeSourceImportForTests = _ => imports++;
            try
            {
                var reply = Send(Request(path, "#title", changes, false, hash));
                Assert.AreEqual(attr == "text", reply.Value<bool>("success"), reply.ToString());
            }
            finally
            {
                ManageUI.BeforeSourceImportForTests = previous;
            }
            Assert.AreEqual(attr == "text" ? 1 : 0, imports);
            Assert.AreEqual(guid, AssetDatabase.AssetPathToGUID(path));
            if (attr != "text")
            {
                CollectionAssert.AreEqual(original, File.ReadAllBytes(Full(path)));
                CollectionAssert.AreEqual(metadata, File.ReadAllBytes(Full(path) + ".meta"));
            }
            Assert.AreEqual(attr == "text" ? source.Replace("Before", "After") : source, File.ReadAllText(Full(path)));
        }

        [Test]
        public void LargeUnchangedUxmlAttributeDoesNotHideTheRequestedValue()
        {
            string source =
                "<ui:UXML xmlns:ui='UnityEngine.UIElements'><ui:Label name='title' tooltip='"
                + new string('x', 5 * 1024 * 1024)
                + "' text='Before' /></ui:UXML>";
            string path = Create("uxml", source, import: false);
            var result = Send(Request(path, "#title", new JObject { ["text"] = "After" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(source.IndexOf("Before", StringComparison.Ordinal), (int)result["data"]["changes"][0]["offset"]);
            Assert.AreEqual(source, File.ReadAllText(Full(path)));
            var applied = Send(Request(path, "#title", new JObject { ["text"] = "After" }, false, result["data"].Value<string>("source_hash")));
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(source.Replace("Before", "After"), File.ReadAllText(Full(path)));
        }

        [TestCase("\n")]
        [TestCase("\r\n")]
        [TestCase("\r")]
        public void UxmlUsesRawValueOffsetsAcrossMixedMarkup(string newline)
        {
            string source = string.Join(
                newline,
                new[]
                {
                    "<?xml version='1.0'?>",
                    "<ui:UXML xmlns:ui='UnityEngine.UIElements' xmlns:p='urn:fixture'>",
                    "<!-- <ui:Label name='title' text='ignored'/> -->",
                    "<ui:Template><ui:Label name='other'/></ui:Template>",
                    "<?ignored text='wrong'?> <![CDATA[<ui:Label name='title'/>]]>",
                    "<ui:Label name='ti&#116;le' p:text='foreign' tooltip='long",
                    "line' class='😀' text",
                    " = \"Before &amp; More\"/>",
                    "</ui:UXML>",
                }
            );
            string path = Create("uxml", source, true, import: false);
            var result = Send(Request(path, "#title", new JObject { ["text"] = "A\"B", ["class"] = "after" }));
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            var edits = (JArray)result["data"]["changes"];
            Assert.AreEqual("Before &amp; More", edits[0].Value<string>("before"));
            Assert.AreEqual("A&quot;B", edits[0].Value<string>("after"));
            Assert.AreEqual(source.IndexOf("Before", StringComparison.Ordinal), edits[0].Value<int>("offset"));
            Assert.AreEqual(source.IndexOf("😀", StringComparison.Ordinal), edits[1].Value<int>("offset"));
            Assert.AreEqual(source, File.ReadAllText(Full(path)));
        }

        [TestCase("<ui:Template><ui:Label name='title' text='Before'/></ui:Template>")]
        [TestCase("<ui:Label name='title' text='Before'/><ui:Label>")]
        public void UxmlValidatesOwnershipAndRemainderBeforeEditing(string body)
        {
            string path = Create("uxml", "<ui:UXML xmlns:ui='UnityEngine.UIElements'>" + body + "</ui:UXML>", import: false);
            byte[] bytes = File.ReadAllBytes(Full(path));
            var result = Send(Request(path, "#title", new JObject { ["text"] = "After" }));
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Full(path)));
        }
    }
}
