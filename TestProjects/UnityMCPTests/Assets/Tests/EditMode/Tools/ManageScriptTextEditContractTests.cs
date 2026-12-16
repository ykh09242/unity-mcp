using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManageScriptTextEditContractTests
    {
        private MCPForUnityTests.Editor.Services.ScopedConsentTestState consent;
        private string _folder;
        private string _path;
        private const string Original = "using System;\npublic class ContractEditProbe\n{\n    public void A() { }\n    public void B() { }\n}\n";

        [SetUp]
        public void SetUp()
        {
            consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("manage_script");
            _folder = "Assets/TextEditContractTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(_folder));
            _path = _folder + "/ContractEditProbe.cs";
            File.WriteAllText(_path, Original, new UTF8Encoding(false));
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                AssetDatabase.DeleteAsset(_folder);
            }
            finally
            {
                consent?.Dispose();
            }
        }

        [TestCase("replacement")]
        [TestCase("text")]
        [TestCase("replacementBase64")]
        public void ExplicitEmptyAnchorTextRemovesOnlySelectedText(string key)
        {
            var result = Apply(
                new JArray(
                    new JObject
                    {
                        ["op"] = "anchor_replace",
                        ["anchor"] = "    public void A.*",
                        ["anchorText"] = "    public void A.*",
                        [key] = "",
                    }
                ),
                "edit"
            );
            Assert.IsTrue((bool)result["success"], result.ToString());
            Assert.AreEqual(Original.Replace("    public void A() { }", ""), File.ReadAllText(_path));
        }

        [TestCase("missing")]
        [TestCase("anchorText")]
        [TestCase("pattern")]
        public void AmbiguousAnchorsAndOmittedReplacementsNeverWrite(string invalid)
        {
            foreach (string action in new[] { "validate_edit", "edit" })
            {
                var edit = new JObject { ["op"] = "anchor_replace", ["anchor"] = "public void A" };
                if (invalid != "missing")
                {
                    edit[invalid] = "public void B";
                    edit["replacement"] = "public void C";
                }
                Assert.IsFalse(Apply(new JArray(edit), action).Value<bool>("success"));
                Assert.AreEqual(Original, File.ReadAllText(_path));
            }
        }

        [TestCase("anchorText")]
        [TestCase("pattern")]
        public void UnambiguousAliasSelectsOneAnchor(string selector)
        {
            var edit = new JObject
            {
                ["op"] = "anchor_replace",
                [selector] = "public void A",
                ["replacement"] = "public void C",
            };
            var result = Apply(new JArray(edit), "edit");
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(Original.Replace("void A", "void C"), File.ReadAllText(_path));
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void LegacyUpdatePreservesUnsupportedEncoding(bool bigEndian, bool utf32)
        {
            Encoding codec = utf32 ? (Encoding)new UTF32Encoding(bigEndian, true) : new UnicodeEncoding(bigEndian, true);
            File.WriteAllText(_path, Original, codec);
            byte[] original = File.ReadAllBytes(_path);
            var result = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "update",
                        ["name"] = "ContractEditProbe",
                        ["path"] = _folder,
                        ["contents"] = Original + "// Edit",
                    }
                )
            );
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            CollectionAssert.AreEqual(original, File.ReadAllBytes(_path));
        }

        [Test]
        public void ChildDeleteUnderScriptFilePreservesOuterSourceAndMeta()
        {
            AssetDatabase.ImportAsset(_path, ImportAssetOptions.ForceSynchronousImport);
            byte[] source = File.ReadAllBytes(_path);
            byte[] meta = File.ReadAllBytes(_path + ".meta");
            var reply = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "delete",
                        ["name"] = "ContractEditProbe",
                        ["path"] = _path + "/",
                    }
                )
            );
            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
            CollectionAssert.AreEqual(source, File.ReadAllBytes(_path));
            CollectionAssert.AreEqual(meta, File.ReadAllBytes(_path + ".meta"));
        }

        [Test]
        public void ScriptSuffixDirectoryKeepsItsOwnChildInsteadOfItsNamesake()
        {
            string dir = _folder + "/ContractEditProbe.cs";
            File.Delete(_path);
            Directory.CreateDirectory(dir);
            File.WriteAllText(dir + "/ContractEditProbe.cs", Original);
            var result = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "read",
                        ["name"] = "ContractEditProbe",
                        ["path"] = dir,
                    }
                )
            );
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            string child = dir + "/ContractEditProbe.cs";
            StringAssert.Contains("ContractEditProbe.cs/ContractEditProbe.cs", result.ToString());
            JObject Call(string action)
            {
                var request = BoundaryRequest(action);
                request["path"] = dir + "/";
                request["options"] = new JObject { ["refresh"] = "none" };
                return JObject.FromObject(ManageScript.HandleCommand(request));
            }
            var hash = Call("get_sha");
            Assert.AreEqual(child, (string)hash.SelectToken("data.path"), hash.ToString());
            Assert.AreEqual(result.SelectToken("data.sha256"), hash.SelectToken("data.sha256"));
            var preview = Call("preview_text_edits");
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            Assert.AreEqual(Original, File.ReadAllText(child));
            var applied = Call("apply_text_edits");
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            StringAssert.Contains("//ok", File.ReadAllText(child));
            var stale = Call("apply_text_edits");
            Assert.AreEqual("stale_file", (string)stale.SelectToken("data.status"), stale.ToString());
            AssetDatabase.ImportAsset(child, ImportAssetOptions.ForceSynchronousImport);
            var deleted = Call("delete");
            Assert.IsTrue(deleted.Value<bool>("success"), deleted.ToString());
            Assert.AreEqual(child, (string)deleted.SelectToken("data.path"));
            Assert.IsTrue(Directory.Exists(dir));
            Assert.IsFalse(File.Exists(child));
            Assert.IsFalse(Call("get_sha").Value<bool>("success"));
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void CaseAliasedScriptPathReportsItsActualFile(bool absolute, bool directory)
        {
            string alias = _folder + "/ContractEditProbe.CS";
            string expected = _path;
            if (directory)
            {
                File.Delete(_path);
                Directory.CreateDirectory(alias);
                expected = alias + "/ContractEditProbe.cs";
                File.WriteAllText(expected, Original);
            }
            string input = absolute && Path.DirectorySeparatorChar != '\\' ? alias : "assets" + alias.Substring("Assets".Length);
            if (absolute)
                input = Path.GetFullPath(input);
            foreach (string action in new[] { "read", "get_sha" })
            {
                var request = new JObject
                {
                    ["action"] = action,
                    ["name"] = "ContractEditProbe",
                    ["path"] = input,
                };
                var result = JObject.FromObject(ManageScript.HandleCommand(request));
                Assert.IsTrue(result.Value<bool>("success"), result.ToString());
                Assert.AreEqual(expected, (string)result.SelectToken("data.path"));
            }
            Assert.AreEqual(Original, File.ReadAllText(expected));
        }

        [Test]
        public void ReadWindowReturnsSnapshotShaAndStaleEditsAreRejected()
        {
            string source = "first\r\n한😀\n" + new string('x', 12000) + "\n";
            File.WriteAllText(_path, source, new UTF8Encoding(true));
            var read = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "read",
                        ["name"] = "ContractEditProbe",
                        ["path"] = _folder,
                        ["start_line"] = 2,
                        ["line_count"] = 1,
                    }
                )
            );
            Assert.IsTrue(read.Value<bool>("success"), read.ToString());
            var data = read["data"];
            Assert.AreEqual("한😀\n", data.Value<string>("contents"));
            Assert.IsTrue(data.Value<bool>("lineWindowApplied"));
            Assert.IsFalse(data.Value<bool>("contentsEncoded"));
            Assert.IsTrue(data["encodedContents"].Type == JTokenType.Null);
            string expected;
            using (var sha = SHA256.Create())
                expected = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(source))).Replace("-", "").ToLowerInvariant();
            Assert.AreEqual(expected, data.Value<string>("sha256"));
            using (var sha = SHA256.Create())
            {
                string raw = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(_path))).Replace("-", "").ToLowerInvariant();
                Assert.AreEqual(raw, data.Value<string>("bytes_sha256"));
                Assert.AreNotEqual(expected, raw, "The BOM belongs to the raw identity.");
            }
            File.WriteAllText(_path, source + "changed", new UTF8Encoding(false));
            var request = BoundaryRequest("apply_text_edits");
            request["precondition_sha256"] = expected;
            var rejected = JObject.FromObject(ManageScript.HandleCommand(request));
            Assert.IsFalse(rejected.Value<bool>("success"));
            Assert.AreEqual("stale_file", rejected["data"].Value<string>("status"));
            Assert.AreEqual(source + "changed", File.ReadAllText(_path));
        }

        [Test]
        public void RangeAcrossMethods_RemovesAllRequestedText()
        {
            var response = Apply("    public void A() { }\n", endLine: 6);

            Assert.IsTrue(response.Value<bool>("success"));
            Assert.AreEqual("using System;\npublic class ContractEditProbe\n{\n    public void A() { }\n}\n", File.ReadAllText(_path));
        }

        [Test]
        public void MethodHeaderEdit_PreservesDeferredRefreshOption()
        {
            var response = Apply("    public void A() { int n = 1; }\n", endLine: 5);

            Assert.IsTrue(response.Value<bool>("success"));
            Assert.IsTrue(response["data"]["scheduledRefresh"].Value<bool>());
            StringAssert.Contains("int n = 1;", File.ReadAllText(_path));
        }

        [Test]
        public void LargeMethodReplacementPreservesCompletePayload()
        {
            string replacement = "    public void A() { /*" + new string('x', 120000) + "*/ }\n";
            JObject response = Apply(replacement, endLine: 5);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains(replacement, File.ReadAllText(_path));
        }

        [Test]
        public void OversizedMethodReplacement_ReturnsTooLargeWithoutWriting()
        {
            var response = Apply("    public void A() { /*" + new string('x', 2 * 1024 * 1024) + "*/ }\n", endLine: 5);

            Assert.IsFalse(response.Value<bool>("success"));
            Assert.AreEqual("too_large", response["data"]["status"].Value<string>());
            Assert.AreEqual(Original, File.ReadAllText(_path));
        }

        [TestCase("\u2028")]
        [TestCase("\u0085")]
        [TestCase("\f")]
        public void ReadWindow_UsesEditLineNumbers(string separator)
        {
            File.WriteAllText(_path, "using System;\n// a" + separator + "b\npublic class ContractEditProbe\n{\n}\n", new UTF8Encoding(false));
            var read = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "read",
                        ["name"] = "ContractEditProbe",
                        ["path"] = _folder,
                        ["start_line"] = 3,
                        ["line_count"] = 1,
                    }
                )
            );

            Assert.IsTrue(read.Value<bool>("success"), read.ToString());
            Assert.AreEqual("public class ContractEditProbe\n", read["data"].Value<string>("contents"));
        }

        [Test]
        public void CarriageReturnOnlySource_EndsCommentsForBraceBalance()
        {
            string source = "using System;\r// note\rpublic class ContractEditProbe\r{\r    public void A() { }\r}\r";
            File.WriteAllText(_path, source, new UTF8Encoding(false));
            string hash;
            using (var sha = SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(source))).Replace("-", string.Empty).ToLowerInvariant();
            var response = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "apply_text_edits",
                        ["name"] = "ContractEditProbe",
                        ["path"] = _folder,
                        ["precondition_sha256"] = hash,
                        ["edits"] = new JArray(
                            new JObject
                            {
                                ["startLine"] = 5,
                                ["startCol"] = 1,
                                ["endLine"] = 5,
                                ["endCol"] = 1,
                                ["newText"] = "    // B\r",
                            }
                        ),
                        ["options"] = new JObject { ["refresh"] = "deferred", ["validate"] = "syntax" },
                    }
                )
            );

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(source.Replace("{\r    public", "{\r    // B\r    public"), File.ReadAllText(_path));
        }

        [TestCase("apply_text_edits")]
        [TestCase("edit")]
        public void Utf16Source_IsRefusedWithoutConversion(string action)
        {
            File.WriteAllText(_path, Original, new UnicodeEncoding(false, true));
            byte[] before = File.ReadAllBytes(_path);

            var response = JObject.FromObject(ManageScript.HandleCommand(BoundaryRequest(action)));

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(before, File.ReadAllBytes(_path));
        }

        [Test]
        public void ReversedRange_RejectsWithoutWriting()
        {
            var response = Apply(
                new JArray(
                    new JObject
                    {
                        ["startLine"] = 5,
                        ["startCol"] = 1,
                        ["endLine"] = 4,
                        ["endCol"] = 1,
                        ["newText"] = "    int X;\n",
                    }
                )
            );

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(Original, File.ReadAllText(_path));
        }

        [TestCase("apply_mode")]
        [TestCase("applyMode")]
        public void SequentialModeSpellingPreservesDependentAnchors(string mode)
        {
            var edits = new JArray(
                new JObject
                {
                    ["op"] = "anchor_replace",
                    ["anchor"] = "void A",
                    ["text"] = "void First",
                },
                new JObject
                {
                    ["op"] = "anchor_replace",
                    ["anchor"] = "void First",
                    ["text"] = "void Second",
                }
            );
            var response = Apply(edits, "edit", mode);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(Original.Replace("void A", "void Second"), File.ReadAllText(_path));
        }

        [Test]
        public void SamePositionInserts_FollowRequestOrderAroundReplacement()
        {
            JObject Insert(string text) =>
                new JObject
                {
                    ["startLine"] = 4,
                    ["startCol"] = 1,
                    ["endLine"] = 4,
                    ["endCol"] = 1,
                    ["newText"] = text,
                };
            var replace = new JObject
            {
                ["startLine"] = 4,
                ["startCol"] = 1,
                ["endLine"] = 5,
                ["endCol"] = 1,
                ["newText"] = "    public void R() { }\n",
            };

            var response = Apply(new JArray(Insert("    // A\n"), replace, Insert("    // B\n")));

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(
                "using System;\npublic class ContractEditProbe\n{\n    // A\n    // B\n    public void R() { }\n    public void B() { }\n}\n",
                File.ReadAllText(_path)
            );
        }

        [Test]
        public void AnchorInsert_AppliesTextAlreadyPresentInClass()
        {
            var response = Apply(
                new JArray(
                    new JObject
                    {
                        ["op"] = "anchor_insert",
                        ["anchor"] = @"public void A\(\) \{ \}",
                        ["position"] = "after",
                        ["text"] = "\n",
                    }
                ),
                "edit"
            );

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(
                "using System;\npublic class ContractEditProbe\n{\n    public void A() { }\n\n    public void B() { }\n}\n",
                File.ReadAllText(_path)
            );
        }

        private JObject Apply(string newText, int endLine)
        {
            return Apply(
                new JArray(
                    new JObject
                    {
                        ["startLine"] = 4,
                        ["startCol"] = 1,
                        ["endLine"] = endLine,
                        ["endCol"] = 1,
                        ["newText"] = newText,
                    }
                )
            );
        }

        [TestCase("validate_edit")]
        [TestCase("edit")]
        [TestCase("preview_edit")]
        public void InvalidStructuredInput_RejectsWithoutWriting(string action)
        {
            var malformed = new JToken[]
            {
                new JObject
                {
                    ["op"] = "anchor_replace",
                    ["anchor"] = "ContractEditProbe",
                    ["text"] = JValue.CreateNull(),
                    ["replacement"] = "fallback",
                },
                new JObject
                {
                    ["op"] = "anchor_replace",
                    ["anchor"] = "ContractEditProbe",
                    ["text"] = "One",
                    ["newText"] = "Two",
                },
                new JObject
                {
                    ["op"] = "anchor_replace",
                    ["anchor"] = "[",
                    ["text"] = "x",
                },
                new JObject
                {
                    ["op"] = "ANCHOR_REPLACE",
                    ["anchor"] = "[",
                    ["text"] = "x",
                },
                new JObject { ["op"] = "unknown" },
                new JObject
                {
                    ["op"] = "delete_method",
                    ["className"] = "ContractEditProbe",
                    ["methodName"] = 12,
                },
                new JObject
                {
                    ["op"] = "anchor_replace",
                    ["anchor"] = "A",
                    ["text"] = new JArray("x"),
                },
                new JObject
                {
                    ["op"] = "insert_method",
                    ["className"] = "ContractEditProbe",
                    ["replacementBase64"] = "!",
                },
                new JValue("not an edit"),
            };
            var bytes = File.ReadAllBytes(_path);
            var modified = File.GetLastWriteTimeUtc(_path);
            foreach (var invalid in malformed)
            {
                var response = Apply(new JArray(invalid.DeepClone()), action);
                Assert.IsFalse(response.Value<bool>("success"), response.ToString());
                Assert.AreEqual("invalid_edit", response.Value<string>("code"), response.ToString());
                CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
                Assert.AreEqual(modified, File.GetLastWriteTimeUtc(_path));
            }
        }

        [Test]
        public void StructuredPreflight_UsesDotNetSyntaxWithoutMatchingOrReadingScript()
        {
            File.Delete(_path);
            var response = Apply(
                new JArray(
                    new JObject
                    {
                        ["op"] = "AnChOr_RePlAcE",
                        ["anchor"] = @"(?<added>created)\k<added>",
                        ["text"] = "done",
                    }
                ),
                "validate_edit"
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(File.Exists(_path));
        }

        [TestCase("replace_class", "not a class", false)]
        [TestCase("replace_class", "not a class", true)]
        [TestCase("replace_class", "public class ContractEditProbe {", false)]
        [TestCase("replace_method", "public void A() {", false)]
        [TestCase("replace_method", "public void A() {", true)]
        [TestCase("insert_method", "public void Added() {", false)]
        public void StructuredSnippetPreflight_RejectsInvalidReplacementWithoutWriting(string op, string snippet, bool encoded)
        {
            var bytes = File.ReadAllBytes(_path);
            var modified = File.GetLastWriteTimeUtc(_path);
            var edit = new JObject
            {
                ["op"] = op,
                ["className"] = "ContractEditProbe",
                ["methodName"] = "A",
                [encoded ? "replacementBase64" : "replacement"] = encoded ? Convert.ToBase64String(Encoding.UTF8.GetBytes(snippet)) : snippet,
            };
            var response = Apply(new JArray(edit), "validate_edit");

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
            Assert.AreEqual(modified, File.GetLastWriteTimeUtc(_path));
        }

        [TestCase("replace_class", "public class ContractEditProbe { public void Added() { } }")]
        [TestCase("replace_method", "public void Added() { var value = @\"{ literal }\"; }")]
        [TestCase("insert_method", "public void Added() { var value = @\"{ literal }\"; }")]
        [TestCase("replace_method", "public void Added() { /* } unmatched comment ] */ }")]
        [TestCase("insert_method", "public void Added() { var value = $\"value: {1}\"; }")]
        public void StructuredSnippetPreflight_AcceptsValidReplacementWithoutLookingUpTargets(string op, string snippet)
        {
            File.Delete(_path);
            var response = Apply(
                new JArray(
                    new JObject
                    {
                        ["op"] = op,
                        ["className"] = "ContractEditProbe",
                        ["methodName"] = "Added",
                        ["replacement"] = snippet,
                    }
                ),
                "validate_edit"
            );

            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.IsFalse(File.Exists(_path));
        }

        [TestCase("apply_text_edits", false)]
        [TestCase("apply_text_edits", true)]
        [TestCase("preview_text_edits", false)]
        [TestCase("preview_text_edits", true)]
        public void MissingOrEmptyTextEdits_KeepOriginalErrorWithoutWriting(string action, bool missing)
        {
            var bytes = File.ReadAllBytes(_path);
            var modified = File.GetLastWriteTimeUtc(_path);
            var response = Apply(missing ? null : new JArray(), action);

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("No edits provided.", response.Value<string>("error"));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
            Assert.AreEqual(modified, File.GetLastWriteTimeUtc(_path));
        }

        [TestCase("startLine", false)]
        [TestCase("startCol", false)]
        [TestCase("endLine", false)]
        [TestCase("endCol", false)]
        [TestCase("newText", false)]
        [TestCase("startLine", true)]
        [TestCase("startCol", true)]
        [TestCase("endLine", true)]
        [TestCase("endCol", true)]
        [TestCase("newText", true)]
        public void MissingOrNullTextEditField_RejectsEntireBatchWithoutWriting(string missingField, bool explicitNull)
        {
            var invalid = new JObject
            {
                ["startLine"] = 4,
                ["startCol"] = 1,
                ["endLine"] = 5,
                ["endCol"] = 1,
                ["newText"] = "    public void A() { int n = 1; }\n",
            };
            if (explicitNull)
                invalid[missingField] = JValue.CreateNull();
            else
                invalid.Remove(missingField);
            var bytes = File.ReadAllBytes(_path);
            var modified = File.GetLastWriteTimeUtc(_path);
            var response = Apply(
                new JArray(
                    new JObject
                    {
                        ["startLine"] = 5,
                        ["startCol"] = 1,
                        ["endLine"] = 5,
                        ["endCol"] = 1,
                        ["newText"] = "    // valid first edit\n",
                    },
                    invalid
                )
            );

            Assert.IsFalse(response.Value<bool>("success"));
            StringAssert.Contains("requires startLine/startCol/endLine/endCol", response.Value<string>("error"));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
            Assert.AreEqual(modified, File.GetLastWriteTimeUtc(_path));
        }

        [TestCase("null")]
        [TestCase("true")]
        [TestCase("123")]
        [TestCase("{}")]
        [TestCase("[]")]
        public void NonStringReplacement_RejectsWithoutWriting(string json)
        {
            var edit = new JObject
            {
                ["startLine"] = 4,
                ["startCol"] = 1,
                ["endLine"] = 5,
                ["endCol"] = 1,
                ["newText"] = JToken.Parse(json),
            };
            var response = Apply(new JArray(edit));

            Assert.IsFalse(response.Value<bool>("success"));
            Assert.AreEqual(Original, File.ReadAllText(_path));
        }

        [Test]
        public void EmptyReplacement_DeletesRequestedRange()
        {
            var response = Apply(string.Empty, endLine: 5);

            Assert.IsTrue(response.Value<bool>("success"));
            Assert.AreEqual(Original.Replace("    public void A() { }\n", string.Empty), File.ReadAllText(_path));
        }

        [TestCase("basic")]
        [TestCase("standard")]
        public void PublicValidation_RejectsCrossedDelimiters(string level)
        {
            File.WriteAllText(_path, Original.Replace("public void A() { }", "public void A() { ([)] }"), new UTF8Encoding(false));
            var bytes = File.ReadAllBytes(_path);
            var response = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "validate",
                        ["name"] = "ContractEditProbe",
                        ["path"] = _folder,
                        ["level"] = level,
                    }
                )
            );

            Assert.IsFalse(response.Value<bool>("success"));
            Assert.AreEqual("error", response["data"]["diagnostics"][0].Value<string>("severity"));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
        }

        [TestCase("apply_text_edits")]
        [TestCase("preview_text_edits")]
        public void CrossedDelimiters_RejectWithoutWriting(string action)
        {
            var bytes = File.ReadAllBytes(_path);
            var modified = File.GetLastWriteTimeUtc(_path);
            var response = Apply(
                new JArray(
                    new JObject
                    {
                        ["startLine"] = 4,
                        ["startCol"] = 1,
                        ["endLine"] = 4,
                        ["endCol"] = 1,
                        ["newText"] = "    ([)]\n",
                    }
                ),
                action
            );

            Assert.IsFalse(response.Value<bool>("success"));
            Assert.AreEqual("unbalanced_braces", response["data"]["status"].Value<string>());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
            Assert.AreEqual(modified, File.GetLastWriteTimeUtc(_path));
        }

        [TestCase("\"{\\\"preview\\\":true}\"")]
        [TestCase("[]")]
        [TestCase("{\"refresh\":{},\"validate\":[]}")]
        [TestCase("{\"refresh\":123}")]
        [TestCase("{\"validate\":false}")]
        [TestCase("{\"applyMode\":{}}")]
        [TestCase("{\"apply_mode\":[]}")]
        [TestCase("{\"preview\":[]}")]
        public void MalformedOptions_RejectWithoutWritingOrScheduling(string json)
        {
            foreach (string action in new[] { "apply_text_edits", "edit", "preview_text_edits", "preview_edit" })
            {
                var request = BoundaryRequest(action);
                request["options"] = JToken.Parse(json);
                AssertRejectedWithoutChanges(request, "invalid_options");
            }
        }

        [TestCase("null")]
        [TestCase("{\"preview\":\"TrUe\",\"refresh\":\"sync\",\"validate\":\"syntax\",\"applyMode\":\"sequential\"}")]
        [TestCase("{\"refresh\":null,\"validate\":null,\"applyMode\":null}")]
        [TestCase("{\"refresh\":\"\",\"validate\":\"legacy\",\"applyMode\":\"legacy\",\"extension\":{}}")]
        public void ValidOptions_PreservePreviewAndLegacyDefaults(string json)
        {
            foreach (string action in new[] { "preview_text_edits", "preview_edit" })
            {
                var request = BoundaryRequest(action);
                request["options"] = JToken.Parse(json);
                var callbacks = EditorApplication.delayCall;
                var response = JObject.FromObject(ManageScript.HandleCommand(request));

                Assert.IsTrue(response.Value<bool>("success"), response.ToString());
                Assert.IsTrue(response["data"].Value<bool>("preview"));
                Assert.AreEqual(Original, File.ReadAllText(_path));
                Assert.AreSame(callbacks, EditorApplication.delayCall);
            }
        }

        [TestCase("missing")]
        [TestCase("null")]
        [TestCase("1234")]
        [TestCase("{}")]
        public void EncodedCreateRequiresStringPayloadBeforeCreatingFolders(string json)
        {
            string folder = _folder + "/Rejected";
            var request = new JObject
            {
                ["action"] = "create",
                ["name"] = "ContractEditProbe",
                ["path"] = folder,
                ["contentsEncoded"] = true,
            };
            if (json != "missing")
                request["encodedContents"] = JToken.Parse(json);
            AssertRejectedWithoutChanges(request, "invalid_contents");
            Assert.IsFalse(Directory.Exists(folder));
            Assert.IsFalse(File.Exists(folder + ".meta"));
        }

        [Test]
        public void MalformedUtf8CreateRejectsBeforeCreatingFolders()
        {
            string folder = _folder + "/Rejected";
            AssertRejectedWithoutChanges(
                new JObject
                {
                    ["action"] = "create",
                    ["name"] = "ContractEditProbe",
                    ["path"] = folder,
                    ["contentsEncoded"] = true,
                    ["encodedContents"] = InvalidUtf8Replacement(),
                }
            );
            Assert.IsFalse(Directory.Exists(folder));
            Assert.IsFalse(File.Exists(folder + ".meta"));
        }

        [TestCase("replace_class")]
        [TestCase("anchor_replace")]
        [TestCase("anchor_insert")]
        public void MalformedUtf8StructuredReplacementRejectsWithoutWritingOrScheduling(string operation)
        {
            var request = BoundaryRequest("edit");
            request["edits"] = new JArray(
                new JObject
                {
                    ["op"] = operation,
                    ["className"] = "ContractEditProbe",
                    ["anchor"] = "public class ContractEditProbe",
                    ["replacementBase64"] = InvalidUtf8Replacement(),
                }
            );
            AssertRejectedWithoutChanges(request, "invalid_edit");
        }

        [TestCase(0xD800)]
        [TestCase(0xDC00)]
        public void InvalidUnicodeRejectsBeforeCreateOrEditEffects(int surrogate)
        {
            string replacement = "public class ContractEditProbe { /* " + (char)surrogate + " */ }";
            var structured = BoundaryRequest("edit");
            structured["edits"][0]["replacement"] = replacement;
            AssertRejectedWithoutChanges(structured, "invalid_edit");

            var text = BoundaryRequest("apply_text_edits");
            text["edits"][0]["newText"] = "// " + (char)surrogate + "\n";
            AssertRejectedWithoutChanges(text);

            string folder = _folder + "/Rejected";
            AssertRejectedWithoutChanges(
                new JObject
                {
                    ["action"] = "create",
                    ["name"] = "ContractEditProbe",
                    ["path"] = folder,
                    ["contents"] = replacement,
                },
                "invalid_contents"
            );
            Assert.IsFalse(Directory.Exists(folder));
            Assert.IsFalse(File.Exists(folder + ".meta"));
        }

        private static string InvalidUtf8Replacement()
        {
            byte[] bytes = Encoding.ASCII.GetBytes("public class ContractEditProbe { /* X */ }");
            bytes[Array.IndexOf(bytes, (byte)'X')] = 0xFF;
            return Convert.ToBase64String(bytes);
        }

        private JObject BoundaryRequest(string action)
        {
            string hash;
            using (var sha = SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Original))).Replace("-", string.Empty).ToLowerInvariant();
            bool structured = action == "edit" || action == "preview_edit";
            return new JObject
            {
                ["action"] = action,
                ["name"] = "ContractEditProbe",
                ["path"] = _folder,
                ["precondition_sha256"] = hash,
                ["edits"] = structured
                    ? new JArray(
                        new JObject
                        {
                            ["op"] = "replace_class",
                            ["className"] = "ContractEditProbe",
                            ["replacement"] = "public class ContractEditProbe { int X; }",
                        }
                    )
                    : new JArray(
                        new JObject
                        {
                            ["startLine"] = 2,
                            ["startCol"] = 1,
                            ["endLine"] = 2,
                            ["endCol"] = 1,
                            ["newText"] = "//ok\n",
                        }
                    ),
            };
        }

        private void AssertRejectedWithoutChanges(JObject request, string code = null)
        {
            byte[] bytes = File.ReadAllBytes(_path);
            var modified = File.GetLastWriteTimeUtc(_path);
            var entries = Directory.GetFileSystemEntries(_folder);
            var callbacks = EditorApplication.delayCall;

            var response = JObject.FromObject(ManageScript.HandleCommand(request));

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            if (code != null)
                Assert.AreEqual(code, response.Value<string>("code"), response.ToString());
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
            Assert.AreEqual(modified, File.GetLastWriteTimeUtc(_path));
            CollectionAssert.AreEquivalent(entries, Directory.GetFileSystemEntries(_folder));
            Assert.AreSame(callbacks, EditorApplication.delayCall);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TextEditsRejectLeadingSignatureWithoutChangingFile(bool bom)
        {
            File.WriteAllText(_path, Original, new UTF8Encoding(bom));
            byte[] before = File.ReadAllBytes(_path);
            var edits = new JArray(
                new JObject
                {
                    ["startLine"] = 1,
                    ["startCol"] = 1,
                    ["endLine"] = 1,
                    ["endCol"] = 1,
                    ["newText"] = "\uFEFF",
                }
            );
            Assert.IsFalse(Apply(edits, "preview_text_edits").Value<bool>("success"));
            Assert.IsFalse(Apply(edits).Value<bool>("success"));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(_path));
            edits[0]["newText"] = " ";
            Assert.IsTrue(Apply(edits, "preview_text_edits").Value<bool>("success"));
            Assert.IsTrue(Apply(edits).Value<bool>("success"));
            Assert.AreEqual(" " + Original, File.ReadAllText(_path));
        }

        [TestCase("method_name")]
        [TestCase("method")]
        [TestCase("target")]
        [TestCase("replacementBase64")]
        [TestCase("replacement")]
        [TestCase("new_method")]
        public void StructuredAliasesCannotSilentlyChangeOrDeleteCode(string key)
        {
            var edit = key is "replacement" or "new_method" or "replacementBase64"
                ? new JObject
                {
                    ["op"] = "anchor_replace",
                    ["anchor"] = "void A",
                    [key] = JValue.CreateNull(),
                }
                : new JObject
                {
                    ["op"] = "delete_method",
                    ["className"] = "ContractEditProbe",
                    ["methodName"] = "A",
                    [key] = "B",
                };
            foreach (var action in new[] { "validate_edit", "edit" })
                Assert.IsFalse(Apply(new JArray(edit), action).Value<bool>("success"));
            Assert.AreEqual(Original, File.ReadAllText(_path));
        }

        [TestCase("range")]
        [TestCase("text")]
        [TestCase("op")]
        [TestCase("delete_method")]
        public void ConflictingTextEditsRejectBeforeWriting(string key)
        {
            var edit = new JObject
            {
                ["startLine"] = 1,
                ["startCol"] = 1,
                ["endLine"] = 1,
                ["endCol"] = 1,
                ["newText"] = " ",
            };
            edit[key] = key == "range" ? new JArray(1, 2) : new JValue("delete_method");
            foreach (var action in new[] { "preview_text_edits", "apply_text_edits" })
                Assert.IsFalse(Apply(new JArray(edit), action).Value<bool>("success"));
            Assert.AreEqual(Original, File.ReadAllText(_path));
        }

        [Test]
        public void ExplicitTextKeepsPrecedenceOverLegacyReplacement()
        {
            var edit = new JObject
            {
                ["startLine"] = 4,
                ["startCol"] = 1,
                ["endLine"] = 5,
                ["endCol"] = 1,
                ["newText"] = "",
                ["replacement"] = "fallback",
            };
            Assert.IsTrue(Apply(new JArray(edit)).Value<bool>("success"));
            Assert.AreEqual(Original.Replace("    public void A() { }\n", string.Empty), File.ReadAllText(_path));
        }

        [Test]
        public void RegexQuantifiersDoNotSelectBraceHeuristics()
        {
            const string source = "// AA\n// AA\nclass X {}";
            foreach (var pattern in new[] { "AA$", "A{2}$" })
                Assert.AreEqual(9, new ManageScript.AnchorSearch(true).Find(source, pattern).Index);
            foreach (var pattern in new[] { ".{1}$", ".{1,1}$", ".$", @"\P{Nd}$", @"\D$", "(?#}).$" })
                Assert.AreEqual(16, new ManageScript.AnchorSearch(true).Find("class Foo {}\n// A", pattern).Index);
        }

        private JObject Apply(JArray edits, string action = "apply_text_edits", string mode = null)
        {
            string hash;
            using (var sha = SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(Original))).Replace("-", string.Empty).ToLowerInvariant();
            var options = new JObject { ["refresh"] = "deferred", ["validate"] = "syntax" };
            if (mode != null)
                options[mode] = "sequential";
            return JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = action,
                        ["name"] = "ContractEditProbe",
                        ["path"] = _folder,
                        ["precondition_sha256"] = hash,
                        ["edits"] = edits,
                        ["options"] = options,
                    }
                )
            );
        }
    }

    public class ManageScriptUnicodeColumnTests
    {
        [Test]
        public void IndexedPositionsKeepMixedBoundariesDuringReverseReads()
        {
            var positions = new ManageScript.TextPositions(new string('x', 511) + "😀\r\n" + new string('y', 511) + "\r\nβ\rz\n");
            Assert.IsTrue(positions.TryGet(5, 1, out var end));
            Assert.AreEqual(1032, end);
            Assert.IsTrue(positions.TryGet(1, 513, out var first));
            Assert.AreEqual(513, first);
            Assert.IsTrue(positions.TryGet(3, 2, out var third));
            Assert.AreEqual(1029, third);
            Assert.IsFalse(positions.TryGet(1, 514, out _));
        }

        [TestCase("\n", "\v")]
        [TestCase("\r", "\f")]
        [TestCase("\r\n", "\u00a0")]
        [TestCase("\u0085", "\u2003")]
        [TestCase("\u2028", "\t")]
        [TestCase("\u2029", " ")]
        public void DisabledTextEndsAtCSharpLineBreaksAndIndentation(string separator, string indent)
        {
            string text =
                "class C {\nvoid Earlier(){\n}\n" + indent + "#if false" + separator + "/* ignored }" + separator + indent + "#endif\nvoid Active(){\n}\n}\n";
            foreach (bool sequential in new[] { false, true })
                Assert.AreEqual(text.LastIndexOf('}'), new ManageScript.AnchorSearch(sequential).Find(text, "}$").Index);
        }

        [TestCase("#region Tool's helper\n#endregion")]
        [TestCase("#warning User's note")]
        [TestCase("#error User's note")]
        [TestCase("#if false\nnot a valid ' literal }\n#endif")]
        public void ClosingAnchorsUseTheActiveBufferForBothSearches(string directive)
        {
            string text = "class C {\nvoid Awake() {\n}\n" + directive + "\nvoid Next(){\n}\n}\n";
            foreach (string pattern in new[] { "}$", @"[}]$" })
                Assert.AreEqual(text.LastIndexOf('}'), new ManageScript.AnchorSearch(true).Find(text, pattern).Index);
        }

        [Test]
        public void AnchorsPreferLatestShallowCodeBraceWithBoundedSequentialWork()
        {
            string source = "class A {}\nclass B {\n void M() {}\n}\n// }\n";
            var fixedSearch = new ManageScript.AnchorSearch(false, source.Length);
            var chosen = fixedSearch.Find(source, "}$");
            Assert.AreEqual(source.IndexOf("}\n//", StringComparison.Ordinal), chosen.Index);
            Assert.AreSame(chosen, fixedSearch.Find(source, "}$"));
            var sequential = new ManageScript.AnchorSearch(true, source.Length);
            Assert.AreEqual(chosen.Index, sequential.Find(source, "}$").Index);
            Assert.Throws<TimeoutException>(() => sequential.Find(source, "}$"));
            foreach (string anchor in new[] { "}$", @"\}$", @"[}]$" })
            {
                Assert.IsNull(new ManageScript.AnchorSearch(true).Find("class C { } // end\r\n// }\r\n// }\r", anchor));
                Assert.AreEqual(3, new ManageScript.AnchorSearch(true).Find("// }\n", anchor).Index);
                Assert.AreEqual(9, new ManageScript.AnchorSearch(true).Find("class C {}\r\n// }\r", anchor).Index);
            }
            int checks = 0;
            var budget = new ManageScript.AnchorSearch(true, 10000, () => ++checks > 7);
            Assert.Throws<TimeoutException>(() => budget.Find("aaaaaaaaaaaa", "a"));
            Assert.AreEqual(8, checks);
        }

        [TestCase("😀x", 1, 1, 0)]
        [TestCase("😀x", 1, 2, 2)]
        [TestCase("😀x", 1, 3, 3)]
        [TestCase("a😀b\r\nc", 1, 3, 3)]
        [TestCase("a😀b\r\nc", 2, 1, 6)]
        [TestCase("é\uAC00x", 1, 3, 2)]
        [TestCase("😀", 1, 3, -1)]
        public void LineColumn_UsesUnicodeCodepoints(string text, int line, int column, int expectedIndex)
        {
            var method = typeof(ManageScript).GetMethod("TryIndexFromLineCol", BindingFlags.Static | BindingFlags.NonPublic);
            var args = new object[] { text, line, column, 0 };

            bool found = (bool)method.Invoke(null, args);

            Assert.AreEqual(expectedIndex >= 0, found);
            Assert.AreEqual(expectedIndex, (int)args[3]);
        }
    }

    public class DeferredScriptRefreshTests
    {
        private Type scheduler;
        private System.Collections.Generic.HashSet<string> paths;
        private FieldInfo compilePending;
        private MethodInfo process;
        private string[] savedPaths;
        private bool savedCompilePending;

        [SetUp]
        public void SetUp()
        {
            scheduler = typeof(ManageScript).Assembly.GetType("MCPForUnity.Editor.Tools.RefreshDebounce", true);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            paths = (System.Collections.Generic.HashSet<string>)scheduler.GetField("_paths", flags).GetValue(null);
            compilePending = scheduler.GetField("_compilePending", flags);
            process = scheduler.GetMethod("ProcessPending", flags);
            savedPaths = new string[paths.Count];
            paths.CopyTo(savedPaths);
            savedCompilePending = (bool)compilePending.GetValue(null);
            paths.Clear();
            compilePending.SetValue(null, false);
        }

        [TearDown]
        public void TearDown()
        {
            paths.Clear();
            foreach (string path in savedPaths)
                paths.Add(path);
            compilePending.SetValue(null, savedCompilePending);
        }

        private void Run(Action<string> import, Action compile, Action<string> error) => process.Invoke(null, new object[] { import, compile, error });

        [Test]
        public void ScheduledRefreshPublishesAdmissionBeforeAnyNativeInvocation()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var scheduled = scheduler.GetField("_scheduled", flags);
            Assert.IsFalse((bool)scheduled.GetValue(null), "Run with no preexisting deferred script callback.");
            var reservation = MCPForUnity.Editor.Services.CompilationJobTracker.Reservation;
            Assert.IsNull(reservation.State, "Run with no owned compilation.");
            try
            {
                scheduler
                    .GetMethod("Schedule", BindingFlags.Static | BindingFlags.Public)
                    .Invoke(null, new object[] { "Assets/DeferredAdmissionProbe.cs", TimeSpan.FromMinutes(1) });
                Assert.IsTrue((bool)scheduler.GetProperty("HasPendingNativeRefresh", flags).GetValue(null));
                Assert.IsTrue(MCPForUnity.Editor.Services.Transport.NativeOperationBarriers.TryGetBlocker("manage_build", null, out var blocker));
                Assert.AreEqual("native_job_active", blocker.Reason);
                Assert.IsNull(reservation.State, "Queuing must not pretend that the native trigger already ran.");
            }
            finally
            {
                scheduler.GetMethod("CancelCallback", flags).Invoke(null, null);
            }
            Assert.IsFalse((bool)scheduler.GetProperty("HasPendingNativeRefresh", flags).GetValue(null));
        }

        [Test]
        public void FirstImportFailureRetainsWholeBatchAndReportsFailure()
        {
            paths.Add("Assets/One.cs");
            paths.Add("Assets/Two.cs");
            int imports = 0,
                compilations = 0;
            string failure = null;
            Run(
                _ =>
                {
                    imports++;
                    throw new InvalidOperationException("injected import failure");
                },
                () => compilations++,
                message => failure = message
            );
            Assert.AreEqual(1, imports);
            Assert.AreEqual(0, compilations);
            CollectionAssert.AreEquivalent(new[] { "Assets/One.cs", "Assets/Two.cs" }, paths);
            StringAssert.Contains("injected import failure", failure);
            Run(_ => imports++, () => compilations++, message => Assert.Fail(message));
            Assert.AreEqual(3, imports);
            Assert.AreEqual(1, compilations);
            Assert.IsEmpty(paths);
        }

        [Test]
        public void CompileFailureRetainsCompilationWithoutReimporting()
        {
            paths.Add("Assets/One.cs");
            paths.Add("Assets/Two.cs");
            int imports = 0,
                compilations = 0;
            string failure = null;
            Run(
                _ => imports++,
                () =>
                {
                    compilations++;
                    throw new InvalidOperationException("injected compile failure");
                },
                message => failure = message
            );
            Assert.AreEqual(2, imports);
            Assert.IsEmpty(paths);
            Assert.IsTrue((bool)compilePending.GetValue(null));
            StringAssert.Contains("injected compile failure", failure);
            Run(_ => imports++, () => compilations++, message => Assert.Fail(message));
            Assert.AreEqual(2, imports);
            Assert.AreEqual(2, compilations);
            Assert.IsFalse((bool)compilePending.GetValue(null));
        }

        [Test]
        public void TwoSuccessfulImportsRequestCompilationOnce()
        {
            paths.Add("Assets/One.cs");
            paths.Add("Assets/Two.cs");
            int imports = 0,
                compilations = 0;
            Run(_ => imports++, () => compilations++, message => Assert.Fail(message));
            Assert.AreEqual(2, imports);
            Assert.AreEqual(1, compilations);
            Assert.IsEmpty(paths);
            Assert.IsFalse((bool)compilePending.GetValue(null));
        }
    }
}
