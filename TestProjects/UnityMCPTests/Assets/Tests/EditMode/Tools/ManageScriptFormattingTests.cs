using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Editor.Tools;
using MCPForUnityTests.Editor.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Tools
{
    public class ManageScriptFormattingTests
    {
        private ScopedConsentTestState consent;
        private string _folder;
        private string _path;

        [SetUp]
        public void SetUp()
        {
            _folder = "Assets/ScriptFormattingTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(_folder));
            _path = _folder + "/FormattingProbe.cs";
            consent = new ScopedConsentTestState("manage_script");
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

        [TestCase("\n", "  ")]
        [TestCase("\r\n", "  ")]
        [TestCase("\n", "    ")]
        [TestCase("\r\n", "    ")]
        [TestCase("\n", "\t")]
        [TestCase("\r\n", "\t")]
        public void MethodReplacement_AdaptsLocalStyleAndPreservesOutsideText(string eol, string unit)
        {
            string prefix = "// prefix" + eol + "namespace Demo" + eol + "{" + eol + unit + "public class FormattingProbe" + eol + unit + "{" + eol;
            string suffix = eol + unit + "}" + eol + "}" + eol + "// suffix" + eol;
            string before = prefix + unit + unit + "public void Anchor() { }" + suffix;
            Write(before);
            Edit("replace_method", "public void Anchor()\n{\n    int value = 1;\n}\n");
            Assert.AreEqual(
                prefix
                    + unit
                    + unit
                    + "public void Anchor()"
                    + eol
                    + unit
                    + unit
                    + "{"
                    + eol
                    + unit
                    + unit
                    + unit
                    + "int value = 1;"
                    + eol
                    + unit
                    + unit
                    + "}"
                    + suffix,
                Read()
            );
        }

        [TestCase("start")]
        [TestCase("end")]
        [TestCase("after")]
        [TestCase("before")]
        public void MethodInsertion_UsesExistingLineBoundariesWithoutGrowingBlankLines(string position)
        {
            const string prefix = "public class FormattingProbe\r\n{\r\n";
            const string anchor = "  public void Anchor() { }\r\n";
            const string suffix = "\r\n}\r\n// suffix\r\n";
            Write(prefix + anchor + suffix);
            Edit("insert_method", "\npublic void Added()\n{\n    int n = 1;\n}\n\n", position);
            string added = "  public void Added()\r\n  {\r\n    int n = 1;\r\n  }\r\n";
            string expected =
                position == "start" || position == "before" ? prefix + added + anchor + suffix
                : position == "after" ? prefix + anchor + added + suffix
                : prefix + anchor + "\r\n" + added + "}\r\n// suffix\r\n";
            Assert.AreEqual(expected, Read());
        }

        [TestCase("@\"a\r\nb\"")]
        [TestCase("$@\"a\r\n{string.Join(\"x\", vals)}\r\nb\"")]
        [TestCase("\"\"\"\n    a\n    b\n    \"\"\"")]
        [TestCase("$$\"\"\"\n    a{{value}}\n    \"\"\"")]
        [TestCase("@\"a\"\"b\r\nc\"")]
        [TestCase("\"\"\"\"\n    a\"\"\"b\n    \"\"\"\"")]
        [TestCase("$@\"a\r\n{1 /* } \"\"\" */ + 2}\r\nb\"")]
        [TestCase("$$\"\"\"\n    a{{1 /* } \"\"\" */ + 2}}\n    \"\"\"")]
        [TestCase("$$\"\"\"\n    a{{ @\"a\\\"\"b\" }}\n    \"\"\"")]
        [TestCase("$@\"a\r\n{ \"\"\"x\"\"\" }\r\nb\"")]
        public void StructuralReplacement_PreservesEveryMultilineLiteralByte(string literal)
        {
            Write("public class FormattingProbe\r\n{\r\n\tpublic void Anchor() { }\r\n}\r\n");
            string snippet = "public void Anchor()\n{\n    var s = " + literal + ";\n}";
            Edit("replace_method", snippet);
            string expected = "public class FormattingProbe\r\n{\r\n\tpublic void Anchor()\r\n\t{\r\n\t\tvar s = " + literal + ";\r\n\t}\r\n}\r\n";
            Assert.AreEqual(expected, Read());
        }

        [Test]
        public void AnchorInsertAndReplace_UseExactLiteralPayloads()
        {
            const string original = "public class FormattingProbe\r\n{\r\n    // anchor\r\n}\r\n";
            Write(original);
            var insert = new JObject
            {
                ["mode"] = "anchor_insert",
                ["anchor"] = "// anchor",
                ["text"] = "/* x */",
                ["position"] = "before",
            };
            Apply(insert);
            Assert.AreEqual(original.Replace("// anchor", "/* x */// anchor"), Read());
            Apply(
                new JObject
                {
                    ["mode"] = "anchor_replace",
                    ["anchor"] = "/\\* x \\*/",
                    ["text"] = "/* a\r\nb */",
                }
            );
            Assert.AreEqual(original.Replace("// anchor", "/* a\r\nb */// anchor"), Read());
        }

        [Test]
        public void EmptyClassInsertion_UsesDeterministicFourSpaceFallback()
        {
            Write("public class FormattingProbe\r\n{\r\n}\r\n");
            Edit("insert_method", "public void Added() { }", "end");
            Assert.AreEqual("public class FormattingProbe\r\n{\r\n    public void Added() { }\r\n}\r\n", Read());
        }

        [Test]
        public void AlreadyIndentedReplacement_IsStableAcrossRepeatedEdits()
        {
            const string original = "public class FormattingProbe\n{\n  public void Anchor()\n  {\n    int n = 1;\n  }\n}\n";
            Write(original);
            string snippet = "  public void Anchor()\n  {\n    int n = 1;\n  }\n";
            Edit("replace_method", snippet);
            Assert.AreEqual(original, Read());
            Edit("replace_method", snippet);
            Assert.AreEqual(original, Read());
        }

        [Test]
        public void ClassReplacement_AdaptsNamespaceIndentAndLeavesSurroundingBytes()
        {
            Write("// prefix\r\nnamespace Demo\r\n{\r\n  public class FormattingProbe\r\n  {\r\n    public void Anchor() { }\r\n  }\r\n}\r\n// suffix\r\n");
            Apply(
                new JObject
                {
                    ["mode"] = "replace_class",
                    ["className"] = "FormattingProbe",
                    ["replacement"] = "public class FormattingProbe\n{\n    public void Changed() { }\n}\n",
                }
            );
            Assert.AreEqual(
                "// prefix\r\nnamespace Demo\r\n{\r\n  public class FormattingProbe\r\n  {\r\n    public void Changed() { }\r\n  }\r\n}\r\n// suffix\r\n",
                Read()
            );
        }

        [TestCase(true, "replace_class")]
        [TestCase(false, "replace_class")]
        [TestCase(true, "delete_class")]
        [TestCase(false, "delete_class")]
        public void ClassEdits_PreserveFileDirectivesAndSiblingBytes(bool first, string mode)
        {
            string prefix = "// Project license\r\n#nullable enable\r\n" + (first ? "" : "class Previous {}\r\n#pragma warning disable CS0618\r\n");
            const string metadata = "/// <summary>Owned by the probe.</summary>\r\n[System.Obsolete]\r\n";
            const string declaration = "public class FormattingProbe {}";
            const string suffix = " // unrelated comment\r\n#pragma warning restore CS0618\r\nclass Next {}";
            Write(prefix + metadata + declaration + suffix);
            const string replacement = "public class FormattingProbe { int changed; }";
            Edit(mode, replacement);
            CollectionAssert.AreEqual(
                Encoding.UTF8.GetBytes(prefix + (mode == "replace_class" ? metadata + replacement : "") + suffix),
                File.ReadAllBytes(_path)
            );
        }

        [Test]
        public void ClassReplacement_ExplicitDocumentationAndAttributesReplaceOwnedMetadata()
        {
            const string prefix = "/* license */\n#pragma warning disable CS0618\n";
            const string suffix = "\nclass Next {}\n";
            Write(prefix + "/** Old documentation. */\n[System.Obsolete]\npublic class FormattingProbe {}" + suffix);
            const string replacement = "/// New documentation.\n[System.Serializable]\npublic class FormattingProbe {}";
            Edit("replace_class", replacement);
            Assert.AreEqual(prefix + replacement + suffix, Read());
        }

        [TestCase(true, "replace_class")]
        [TestCase(true, "delete_class")]
        [TestCase(false, "replace_class")]
        [TestCase(false, "delete_class")]
        public void ClassEdits_RefuseToDetachConditionalAttributes(bool enabled, string mode)
        {
            string source =
                (enabled ? "#define FEATURE\n" : "#undef FEATURE\n")
                + "#if FEATURE\n[System.Obsolete]\n#endif\npublic class FormattingProbe {}\npublic class Next {}\n";
            AssertBoundaryRefusal(source, mode);
        }

        [TestCase("replace_class", "#if F\n[System.Obsolete]\n#else\nclass Auxiliary {}\n#endif\n")]
        [TestCase("delete_class", "#if F\n[System.Obsolete]\n\u2003#\telse\nclass Auxiliary {}\n#endif\n")]
        [TestCase("replace_class", "#if F\n[System.Obsolete]\u2028#\u2003else\nclass Auxiliary {}\n#endif\n")]
        [TestCase("delete_class", "#if F\n[System.Obsolete]\n#else\nclass Auxiliary {}\n#endif\n")]
        [TestCase("delete_class", "#if F\nclass A {}\n#elif G\n#if H\n[System.Obsolete]\n#endif\n#else\nclass Auxiliary {}\n#endif\n")]
        public void ClassEdits_RefuseAttributesFromEarlierConditionalArms(string mode, string conditional)
        {
            AssertBoundaryRefusal("#undef F\n#undef G\n" + conditional + "public class FormattingProbe {}\nclass Next {}\n", mode);
        }

        [TestCase("replace_class")]
        [TestCase("delete_class")]
        public void ClassEdits_AllowCompleteConditionalSiblings(string mode)
        {
            const string prefix = "#undef F\n#if F\n[System.Obsolete]\nclass A {}\n#else\nclass B {}\n#endif\n";
            const string suffix = "\nclass Next {}\n";
            const string replacement = "public class FormattingProbe { int changed; }";
            Write(prefix + "public class FormattingProbe {}" + suffix);
            Edit(mode, replacement);
            Assert.AreEqual(prefix + (mode == "replace_class" ? replacement : "") + suffix, Read());
        }

        [TestCase("replace_class")]
        [TestCase("delete_class")]
        [TestCase("replace_method")]
        [TestCase("delete_method")]
        public void StructuralEdits_RefuseHeadersThatShareABodyAcrossBranches(string mode)
        {
            string source = mode.EndsWith("_class")
                ? "#if true\npublic class FormattingProbe {\n#else\npublic class Other {\n#endif\n}\nclass Next {}\n"
                : "public class FormattingProbe {\n#if true\nvoid Anchor() {\n#else\nvoid Other() {\n#endif\n}\n}\n";
            AssertBoundaryRefusal(source, mode);
        }

        private void AssertBoundaryRefusal(string source, string mode)
        {
            Write(source);
            var edit = new JObject
            {
                ["mode"] = mode,
                ["className"] = "FormattingProbe",
                ["methodName"] = "Anchor",
                ["replacement"] = mode.EndsWith("_class") ? "public class FormattingProbe { int changed; }" : "void Anchor() {}",
            };
            var response = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "edit",
                        ["name"] = "FormattingProbe",
                        ["path"] = _folder,
                        ["edits"] = new JArray(edit),
                        ["options"] = new JObject { ["refresh"] = "deferred", ["validate"] = "basic" },
                    }
                )
            );
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("conditional_declaration", response.ToString());
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(source), File.ReadAllBytes(_path));
        }

        [Test]
        public void BeforeInsertion_KeepsDocumentationAndAttributeWithAnchor()
        {
            const string prefix = "public class FormattingProbe\n{\n";
            const string anchor = "  /// <summary>Keep with Anchor.</summary>\n  [Obsolete]\n  public void Anchor() { }\n}\n";
            Write(prefix + anchor);
            Edit("insert_method", "public void Added() { }", "before");
            Assert.AreEqual(prefix + "  public void Added() { }\n" + anchor, Read());
        }

        [Test]
        public void NestedClassInsertion_PreservesClosingIndentAndNoFinalNewline()
        {
            const string prefix =
                "namespace Demo\r\n{\r\n  public class Outer\r\n  {\r\n    public class FormattingProbe\r\n    {\r\n      public void Anchor() { }\r\n";
            const string suffix = "    }\r\n  }\r\n}";
            Write(prefix + suffix);
            Edit("insert_method", "public void Added() { }", "end");
            Assert.AreEqual(prefix + "      public void Added() { }\r\n" + suffix, Read());
        }

        [Test]
        public void CommentsAndDirectives_DoNotConfuseLiteralDetectionOrIndentInference()
        {
            Write("public class FormattingProbe\r\n{\r\n  public void Anchor() { }\r\n}\r\n");
            Edit(
                "replace_method",
                "public void Anchor()\n{\n#if DEBUG\n    // @\" and \"\"\" are only comment markers\n    /* \"quoted\"\n       continuation */\n    int n = 1;\n#endif\n}"
            );
            Assert.AreEqual(
                "public class FormattingProbe\r\n{\r\n  public void Anchor()\r\n  {\r\n#if DEBUG\r\n    // @\" and \"\"\" are only comment markers\r\n    /* \"quoted\"\r\n       continuation */\r\n    int n = 1;\r\n#endif\r\n  }\r\n}\r\n",
                Read()
            );
        }

        [Test]
        public void NestedVerbatimInterpolation_PreservesLiteralBytes()
        {
            const string prefix = "public class FormattingProbe\r\n{\r\n";
            const string suffix = "\r\n}\r\n";
            const string literal = "$@\"first\r\n{ @\"a\\\"\"b\" }\r\nlast\"";
            Write(prefix + "  public void Anchor() { }" + suffix);
            Edit("replace_method", "public void Anchor()\n{\n    var s = " + literal + ";\n}");
            StringAssert.Contains(literal, Read());
            Assert.IsTrue(Read().StartsWith(prefix, StringComparison.Ordinal));
            Assert.IsTrue(Read().EndsWith(suffix, StringComparison.Ordinal));
        }

        [TestCase("replace_method")]
        [TestCase("insert_method")]
        public void FullyUnindentedMethod_AddsLocalNestedCodeIndent(string mode)
        {
            Write("namespace Demo\r\n{\r\n\tpublic class FormattingProbe\r\n\t{\r\n\t\tpublic void Anchor() { }\r\n\t}\r\n}\r\n");
            string method = mode == "insert_method" ? "Added" : "Anchor";
            Edit(mode, "public void " + method + "()\n{\nif (true)\n{\nCall();\n}\n}", "end");
            StringAssert.Contains("\t\tpublic void " + method + "()\r\n\t\t{\r\n\t\t\tif (true)\r\n\t\t\t{\r\n\t\t\t\tCall();\r\n\t\t\t}\r\n\t\t}", Read());
        }

        [Test]
        public void UniformlyIndentedFlatMethod_StillAddsNestedBodyIndent()
        {
            Write("public class FormattingProbe\n{\n  public void Anchor() { }\n}\n");
            Edit("replace_method", "    public void Anchor()\n    {\n    if (true)\n    {\n    Call();\n    }\n    }");
            Assert.AreEqual("public class FormattingProbe\n{\n  public void Anchor()\n  {\n    if (true)\n    {\n      Call();\n    }\n  }\n}\n", Read());
        }

        [Test]
        public void RelativeInitializerAlignment_DoesNotBecomeTheIndentUnit()
        {
            Write("public class FormattingProbe\n{\n  public void Anchor() { }\n}\n");
            Edit("replace_method", "public void Anchor()\n{\n    var xs = new[] {\n      1,\n      2\n    };\n}");
            Assert.AreEqual("public class FormattingProbe\n{\n  public void Anchor()\n  {\n    var xs = new[] {\n      1,\n      2\n    };\n  }\n}\n", Read());
        }

        [Test]
        public void SourceInitializerAlignment_DoesNotBecomeTheLocalIndentUnit()
        {
            Write(
                "public class FormattingProbe\n{\n    public void Anchor()\n    {\n        var xs = new[] {\n          1,\n          2\n        };\n    }\n}\n"
            );
            Edit("replace_method", "public void Anchor()\n{\n    int n = 1;\n}");
            Assert.AreEqual("public class FormattingProbe\n{\n    public void Anchor()\n    {\n        int n = 1;\n    }\n}\n", Read());
        }

        [TestCase("end")]
        [TestCase("before")]
        public void RepeatedInsertions_AddNoBlankLines(string position)
        {
            Write("public class FormattingProbe\r\n{\r\n  public void Anchor() { }\r\n}\r\n");
            Edit("insert_method", "public void A() { }", position);
            Edit("insert_method", "public void B() { }", position);
            string anchor = "  public void Anchor() { }\r\n";
            string added = "  public void A() { }\r\n  public void B() { }\r\n";
            Assert.AreEqual("public class FormattingProbe\r\n{\r\n" + (position == "end" ? anchor + added : added + anchor) + "}\r\n", Read());
        }

        [Test]
        public void LiteralRangeEdit_PreservesExactWhitespaceAndNewlinePayload()
        {
            const string original = "public class FormattingProbe\n{\n    // anchor\n}\n";
            const string payload = "\t // literal\r\n";
            Write(original);
            string hash;
            using (var sha = SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(original))).Replace("-", string.Empty).ToLowerInvariant();
            var response = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "apply_text_edits",
                        ["name"] = "FormattingProbe",
                        ["path"] = _folder,
                        ["precondition_sha256"] = hash,
                        ["edits"] = new JArray(
                            new JObject
                            {
                                ["startLine"] = 3,
                                ["startCol"] = 1,
                                ["endLine"] = 3,
                                ["endCol"] = 14,
                                ["newText"] = payload,
                            }
                        ),
                        ["options"] = new JObject { ["refresh"] = "deferred", ["validate"] = "syntax" },
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("public class FormattingProbe\n{\n" + payload + "\n}\n", Read());
        }

        [Test]
        public void BeforeInsertion_DoesNotMovePastPreviousMethodInlineComment()
        {
            const string prefix = "public class FormattingProbe\n{\n  public void Previous() { } /* previous comment */\n";
            const string suffix = "  public void Anchor() { }\n}\n";
            Write(prefix + suffix);
            Edit("insert_method", "public void Added() { }", "before");
            Assert.AreEqual(prefix + "  public void Added() { }\n" + suffix, Read());
        }

        [Test]
        public void FullyUnindentedClass_AddsLocalNestedCodeIndent()
        {
            Write("namespace Demo\r\n{\r\n  public class FormattingProbe\r\n  {\r\n    public void Anchor() { }\r\n  }\r\n}\r\n");
            Apply(
                new JObject
                {
                    ["mode"] = "replace_class",
                    ["className"] = "FormattingProbe",
                    ["replacement"] = "public class FormattingProbe\n{\npublic void Anchor()\n{\nCall();\n}\n}",
                }
            );
            Assert.AreEqual(
                "namespace Demo\r\n{\r\n  public class FormattingProbe\r\n  {\r\n    public void Anchor()\r\n    {\r\n      Call();\r\n    }\r\n  }\r\n}\r\n",
                Read()
            );
        }

        [TestCase("end")]
        [TestCase("before")]
        public void AtomicInsertionsAtSameBoundary_KeepOrderingWithoutExtraBlankLine(string position)
        {
            Write(position == "end" ? "public class FormattingProbe {}" : "public class FormattingProbe\n{\n    public void Anchor() { }\n}");
            var a = new JObject
            {
                ["mode"] = "insert_method",
                ["className"] = "FormattingProbe",
                ["position"] = position,
                ["beforeMethodName"] = "Anchor",
                ["replacement"] = "public void A() { }",
            };
            var b = (JObject)a.DeepClone();
            b["replacement"] = "public void B() { }";
            Apply(a, b);
            string expected =
                position == "end"
                    ? "public class FormattingProbe {\n    public void A() { }\n    public void B() { }\n}"
                    : "public class FormattingProbe\n{\n    public void A() { }\n    public void B() { }\n    public void Anchor() { }\n}";
            Assert.AreEqual(expected, Read());
        }

        private void Edit(string mode, string snippet, string position = null)
        {
            Apply(
                new JObject
                {
                    ["mode"] = mode,
                    ["className"] = "FormattingProbe",
                    ["methodName"] = "Anchor",
                    ["replacement"] = snippet,
                    ["position"] = position,
                    ["afterMethodName"] = "Anchor",
                    ["beforeMethodName"] = "Anchor",
                }
            );
        }

        private void Apply(params JObject[] edits)
        {
            var response = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "edit",
                        ["name"] = "FormattingProbe",
                        ["path"] = _folder,
                        ["edits"] = new JArray(edits),
                        ["options"] = new JObject { ["refresh"] = "deferred", ["validate"] = "basic" },
                    }
                )
            );
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
        }

        private void Write(string text)
        {
            File.WriteAllText(_path, text, new UTF8Encoding(false));
        }

        private string Read()
        {
            return File.ReadAllText(_path);
        }

        [TestCase("")]
        [TestCase("\u00a0")]
        [TestCase(" ")]
        public void DirectoryWhitespaceCannotSelectNeighbor(string suffix)
        {
            string original = "public class FormattingProbe {}\n";
            Write(original);
            foreach (string action in new[] { "read", "preview_script_buffer" })
            {
                var reply = JObject.FromObject(
                    ManageScript.HandleCommand(
                        new JObject
                        {
                            ["action"] = action,
                            ["name"] = "FormattingProbe",
                            ["path"] = _folder + suffix,
                        }
                    )
                );
                Assert.AreEqual(suffix == "", reply.Value<bool>("success"), reply.ToString());
            }
            if (suffix != "")
            {
                var reply = JObject.FromObject(
                    ManageScript.HandleCommand(
                        new JObject
                        {
                            ["action"] = "delete",
                            ["name"] = "FormattingProbe",
                            ["path"] = _folder + suffix,
                        }
                    )
                );
                Assert.IsFalse(reply.Value<bool>("success"));
            }
            Assert.AreEqual(original, Read());
        }

        [TestCase("#define FEATURE\n", false)]
        [TestCase("#undef FEATURE\n", false)]
        [TestCase("", true)]
        [TestCase("#undef FEATURE\n", false, true)]
        [TestCase("#define FEATURE\n", false, true)]
        [TestCase("", true, false, "preview_edit")]
        [TestCase("#undef FEATURE\n", false, true, "edit", true)]
        [TestCase("#define FEATURE\n", false, true, "edit", true)]
        public void BeforeMethodNeverSplitsConditionalAttributesOrPublishesNul(
            string define,
            bool nul,
            bool modifier = false,
            string action = "edit",
            bool qualified = false
        )
        {
            string source =
                define
                + "public class FormattingProbe\n{\n"
                + (nul ? "" : "#if FEATURE\n[System.Obsolete]\n" + (modifier ? "public\n" : "") + "#endif\n")
                + (modifier ? "" : "  public ")
                + "void Anchor() { }\n}\n";
            if (qualified)
                source = source.Replace("public\n#endif\nvoid Anchor() { }", "public global::\n#endif\nSystem.Int32 Anchor() => 1;");
            Write(source);
            var edit = new JObject
            {
                ["op"] = "insert_method",
                ["className"] = "FormattingProbe",
                ["position"] = "before",
                ["beforeMethodName"] = "Anchor",
                ["replacement"] = nul ? "public void Added() { /* X\0Y */ }" : "public void Added() { }",
            };
            var reply = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = action,
                        ["name"] = "FormattingProbe",
                        ["path"] = _folder,
                        ["edits"] = new JArray(edit),
                        ["options"] = new JObject { ["refresh"] = "deferred", ["validate"] = "basic" },
                    }
                )
            );
            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
            Assert.AreEqual(source, Read());
            var read = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "preview_script_buffer",
                        ["name"] = "FormattingProbe",
                        ["path"] = _folder,
                    }
                )
            );
            Assert.IsTrue(read.Value<bool>("success"), read.ToString());
        }

        [Test]
        public void TextPreviewRejectsNulWithoutPublishing()
        {
            const string source = "public class FormattingProbe {}\n";
            Write(source);
            using var sha = SHA256.Create();
            var reply = JObject.FromObject(
                ManageScript.HandleCommand(
                    new JObject
                    {
                        ["action"] = "preview_text_edits",
                        ["precondition_sha256"] = BitConverter
                            .ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(source)))
                            .Replace("-", string.Empty)
                            .ToLowerInvariant(),
                        ["name"] = "FormattingProbe",
                        ["path"] = _folder,
                        ["edits"] = new JArray(
                            new JObject
                            {
                                ["startLine"] = 1,
                                ["startCol"] = 1,
                                ["endLine"] = 1,
                                ["endCol"] = 1,
                                ["newText"] = "/*\0*/",
                            }
                        ),
                        ["options"] = new JObject { ["validate"] = "basic" },
                    }
                )
            );
            Assert.IsFalse(reply.Value<bool>("success"), reply.ToString());
            StringAssert.Contains("invalid_script_contents", reply.ToString());
        }
    }
}
