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
    public class ManageScriptPreviewTests
    {
        private MCPForUnityTests.Editor.Services.ScopedConsentTestState consent;
        private string _folder;
        private string _path;
        private const string Original = "namespace Demo\r\n{\r\n  public class PreviewProbe\r\n  {\r\n    public void Anchor() { }\r\n  }\r\n}\r\n";

        [SetUp]
        public void SetUp()
        {
            consent = new MCPForUnityTests.Editor.Services.ScopedConsentTestState("manage_script");
            _folder = "Assets/ScriptPreviewTests_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(_folder));
            _path = _folder + "/PreviewProbe.cs";
            Write(Original);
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

        [TestCase("insert_method", "top")]
        [TestCase("anchor_insert", "end")]
        public void UnsupportedPositionIsRefusedWithoutChangingScript(string mode, string position)
        {
            var request = Structural("insert_method");
            if (mode == "anchor_insert")
                request["edits"][0] = new JObject
                {
                    ["mode"] = mode,
                    ["anchor"] = "public void Anchor",
                    ["text"] = "public int inserted; ",
                };
            request["edits"][0]["position"] = position;
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var result = Send(request);
            Assert.IsFalse(result.Value<bool>("success"), result.ToString());
            StringAssert.Contains("position", result.ToString());
            AssertUnchanged(before, mtime);
        }

        [TestCase("replace_method")]
        [TestCase("insert_method")]
        [TestCase("replace_class")]
        public void StructuralPreview_IsReadOnlyAndReturnsCompleteValidatedProposal(string mode)
        {
            var request = Structural(mode);
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            File.WriteAllText(_path + ".tmp", "keep tmp");
            File.WriteAllText(_path + ".bak", "keep bak");
            var response = Send(request);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            AssertUnchanged(before, mtime);
            AssertProposal(response["data"], Original, false, 1);
            Assert.AreEqual("keep tmp", File.ReadAllText(_path + ".tmp"));
            Assert.AreEqual("keep bak", File.ReadAllText(_path + ".bak"));
        }

        [Test]
        public void TextPreview_IsReadOnlyAndKeepsExactLiteralPayload()
        {
            var request = Text("    public void Anchor() { /* exact */ }\r\n");
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var response = Send(request);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            AssertUnchanged(before, mtime);
            AssertProposal(response["data"], Original, false, 1);
            Assert.AreEqual(
                Original.Replace("    public void Anchor() { }\r\n", "    public void Anchor() { /* exact */ }\r\n"),
                response["data"].Value<string>("new_contents")
            );
            AssertUnchanged(before, mtime);
            Assert.IsFalse(File.Exists(_path + ".tmp"));
            Assert.IsFalse(File.Exists(_path + ".bak"));
        }

        [TestCase("edit", false)]
        [TestCase("apply_text_edits", false)]
        [TestCase("edit", true)]
        [TestCase("apply_text_edits", true)]
        public void PreviewNoOp_IsReadOnlyAndExplicitlyPreparesNoEdits(string action, bool bom)
        {
            Write(Original, bom);
            var request = action == "edit" ? Structural("replace_method", "    public void Anchor() { }") : Text("    public void Anchor() { }\r\n");
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var response = Send(request);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            AssertProposal(response["data"], Original, true, 0);
            AssertUnchanged(before, mtime);
        }

        [TestCase("edit")]
        [TestCase("apply_text_edits")]
        public void PreviewCandidate_EqualsDirectWriteIncludingUtf8BomPolicy(string action)
        {
            Write(Original, true);
            var request = action == "edit" ? Structural("replace_method") : Text("    public void Anchor() { /* exact */ }\r\n");
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var proposal = Send(request);
            Assert.IsTrue(proposal.Value<bool>("success"), proposal.ToString());
            AssertUnchanged(before, mtime);
            AssertProposal(proposal["data"], Original, false, 1);
            string candidate = proposal["data"].Value<string>("new_contents");
            request["precondition_sha256"] = proposal["data"]["original_sha256"].DeepClone();
            request["options"]["preview"] = false;
            var applied = Send(request);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(candidate, File.ReadAllText(_path));
            CollectionAssert.AreEqual(new UTF8Encoding(false).GetBytes(candidate), File.ReadAllBytes(_path));
            Assert.AreEqual(proposal["data"].Value<string>("candidate_sha256"), applied["data"].Value<string>("sha256"));
        }

        [TestCase("edit")]
        [TestCase("preview_edit")]
        public void StructuredPrecondition_RefusesSourceChangedAfterPreparation(string action)
        {
            var request = Structural("replace_class");
            var proposal = Send(request);
            Assert.IsTrue(proposal.Value<bool>("success"), proposal.ToString());
            request["precondition_sha256"] = proposal["data"]["original_sha256"].DeepClone();
            request["action"] = action;
            request["options"]["preview"] = false;
            string competing = "// external writer\r\n" + Original;
            Write(competing);
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);

            var response = Send(request);

            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual("stale_file", response.Value<string>("error"));
            AssertUnchanged(before, mtime);
            Assert.AreEqual(competing, File.ReadAllText(_path));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PreviewBatch_UsesSameAtomicAndSequentialFormattingAsDirectEdit(bool sequential)
        {
            var request = Structural("insert_method", "public void Added() { }");
            request["options"]["applyMode"] = sequential ? "sequential" : "atomic";
            if (sequential)
                ((JArray)request["edits"]).Add(
                    new JObject
                    {
                        ["mode"] = "replace_method",
                        ["className"] = "PreviewProbe",
                        ["methodName"] = "Added",
                        ["replacement"] = "public void Added() { int n = 1; }",
                    }
                );
            else
                ((JArray)request["edits"]).Add(
                    new JObject
                    {
                        ["mode"] = "insert_method",
                        ["className"] = "PreviewProbe",
                        ["replacement"] = "public void Second() { }",
                    }
                );
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var proposal = Send(request);
            Assert.IsTrue(proposal.Value<bool>("success"), proposal.ToString());
            AssertProposal(proposal["data"], Original, false, 2);
            AssertUnchanged(before, mtime);
            request["options"]["preview"] = false;
            var applied = Send(request);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(proposal["data"].Value<string>("new_contents"), File.ReadAllText(_path));
        }

        [TestCase("missing")]
        [TestCase("false")]
        public void DirectEdit_DefaultBehaviorStillWrites(string option)
        {
            var request = Structural("replace_method");
            if (option == "missing")
                ((JObject)request["options"]).Remove("preview");
            else
                request["options"]["preview"] = false;
            var response = Send(request);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreNotEqual(Original, File.ReadAllText(_path));
            Assert.AreEqual(1, response["data"].Value<int>("editsApplied"));
            Assert.IsNull(response["data"]["preview"]);
        }

        [Test]
        public void PreviewFailure_RejectsUnbalancedCandidateWithoutSideEffects()
        {
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var response = Send(Structural("replace_method", "public void Anchor() {"));
            Assert.IsFalse(response.Value<bool>("success"));
            Assert.AreEqual("unbalanced_braces", response["data"].Value<string>("status"));
            AssertUnchanged(before, mtime);
        }

        [Test]
        public void PreviewFailure_RetainsTextShaDriftGuard()
        {
            var request = Text("    public void Anchor() { /* exact */ }\r\n");
            request["precondition_sha256"] = new string('0', 64);
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var response = Send(request);
            Assert.IsFalse(response.Value<bool>("success"));
            Assert.AreEqual("stale_file", response["data"].Value<string>("status"));
            AssertUnchanged(before, mtime);
        }

        [Test]
        public void LongLeadingCommentDoesNotExhaustDuplicateSignatureValidation()
        {
            string source = "// " + new string('x', 1400000) + "\r\n" + Original;
            var check = typeof(ManageScript).GetMethod(
                "CheckDuplicateMethodSignatures",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
            );
            var errors = new System.Collections.Generic.List<string>();
            check.Invoke(null, new object[] { source, errors });
            Assert.IsEmpty(errors);
            string duplicates = source + "\nclass DuplicateProbe { void Run() {} void Run() {} }";
            typeof(ManageScript)
                .GetMethod("CheckDuplicateMethodSignatures", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { duplicates, errors });
            Assert.IsTrue(errors.Exists(error => error.Contains("Duplicate method signature")));
        }

        [TestCase("edit")]
        [TestCase("apply_text_edits")]
        public void PreviewOverBound_IsReadOnlyAndReturnsNoPartialProposal(string action)
        {
            string original = "// " + new string('\uAC00', 1400000) + "\r\n" + Original;
            Write(original);
            var request = action == "edit" ? Structural("replace_method") : Text("    public void Anchor() { /* exact */ }\r\n");
            if (action == "apply_text_edits")
            {
                request["precondition_sha256"] = Hash(original);
                request["edits"][0]["startLine"] = 6;
                request["edits"][0]["endLine"] = 7;
            }
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var response = Send(request);
            Assert.IsFalse(response.Value<bool>("success"));
            Assert.IsNotNull(response["data"], response.ToString());
            Assert.AreEqual("too_large", response["data"].Value<string>("status"));
            Assert.IsNull(response["data"]["new_contents"]);
            Assert.IsNull(response["data"]["original_contents"]);
            AssertUnchanged(before, mtime);
        }

        [Test]
        public void PreviewAtBound_IsReadOnlyAndComplete()
        {
            string original = "/*" + new string('x', 4 * 1024 * 1024 - Encoding.UTF8.GetByteCount(Original) - 4) + "*/" + Original;
            Write(original);
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var response = Send(Structural("replace_method", "    public void Anchor() { }"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            AssertProposal(response["data"], original, true, 0);
            AssertUnchanged(before, mtime);
        }

        [TestCase("preview_edit", false)]
        [TestCase("preview_text_edits", false)]
        [TestCase("preview_edit", true)]
        [TestCase("preview_text_edits", true)]
        public void ReadOnlyAlias_ForcesPreviewWithoutChangingCallerOptions(string action, bool missing)
        {
            var request = action == "preview_edit" ? Structural("replace_method") : Text("    public void Anchor() { /* exact */ }\r\n");
            request["action"] = action;
            if (missing)
                ((JObject)request["options"]).Remove("preview");
            else
                request["options"]["preview"] = false;
            var before = File.ReadAllBytes(_path);
            var mtime = File.GetLastWriteTimeUtc(_path);
            var response = Send(request);
            // Old dispatchers reject these aliases before mutation. Assert the safety
            // invariant first so baseline evidence also exercises that protection.
            AssertUnchanged(before, mtime);
            Assert.IsFalse(File.Exists(_path + ".tmp"));
            Assert.IsFalse(File.Exists(_path + ".bak"));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            AssertProposal(response["data"], Original, false, 1);
            if (missing)
                Assert.IsNull(request["options"]["preview"]);
            else
                Assert.IsFalse(request["options"].Value<bool>("preview"));
        }

        [TestCase("replace_method", null)]
        [TestCase("delete_method", null)]
        [TestCase("insert_method", "before")]
        [TestCase("insert_method", "after")]
        public void MethodEdit_OnlyTargetsDirectDeclaringClass(string mode, string position)
        {
            const string prefix =
                "public class PreviewProbe\n{\n"
                + "    /*\n    public int Tick() => -1;\n    */\n"
                + "    const string Text = @\"\n    public int Tick() => -2;\n\";\n"
                + "    class Inner {\n        public int Tick() => 1;\n    }\n"
                + "    int Calculate() { int Tick() => 2; return Tick(); }\n";
            const string outer = "    public int Tick() => 3;";
            const string changed = "    public int Changed() => 4;";
            const string suffix = "\n}\n";
            Write(prefix + outer + suffix);
            var request = Structural(mode, changed.TrimStart());
            var edit = request["edits"][0];
            edit["methodName"] = "Tick";
            if (position != null)
            {
                edit["position"] = position;
                edit[position + "MethodName"] = "Tick";
            }
            string expected =
                prefix
                + (
                    position == "before" ? changed + "\n" + outer
                    : position == "after" ? outer + "\n" + changed
                    : mode == "delete_method" ? ""
                    : changed
                )
                + suffix;
            var preview = Send(request);
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            Assert.AreEqual(expected, preview["data"].Value<string>("new_contents"));
            Assert.AreEqual(prefix + outer + suffix, File.ReadAllText(_path));
            request["options"]["preview"] = false;
            var applied = Send(request);
            Assert.IsTrue(applied.Value<bool>("success"), applied.ToString());
            Assert.AreEqual(expected, File.ReadAllText(_path));
        }

        [Test]
        public void MethodEdit_RefusesAmbiguousOverloadsAndHonorsSignatureAndAttribute()
        {
            const string first = "    [System.Obsolete(\"old\")]\n    public int Tick() => 1;";
            const string second = "    public int Tick(int value) => value;";
            string source = "public class PreviewProbe\n{\n" + first + "\n" + second + "\n}\n";
            Write(source);
            var request = Structural("delete_method");
            request["edits"][0]["methodName"] = "Tick";
            request["options"]["preview"] = false;
            var ambiguous = Send(request);
            Assert.IsFalse(ambiguous.Value<bool>("success"), ambiguous.ToString());
            StringAssert.Contains("ambiguous", ambiguous.Value<string>("error"));
            Assert.AreEqual(source, File.ReadAllText(_path));
            request["options"]["preview"] = true;
            request["edits"][0]["parametersSignature"] = "(int value)";
            var signature = Send(request);
            Assert.IsTrue(signature.Value<bool>("success"), signature.ToString());
            Assert.AreEqual(source.Replace(second, ""), signature["data"].Value<string>("new_contents"));
            ((JObject)request["edits"][0]).Remove("parametersSignature");
            request["edits"][0]["attributesContains"] = "Obsolete(\"old\")";
            var attribute = Send(request);
            Assert.IsTrue(attribute.Value<bool>("success"), attribute.ToString());
            Assert.AreEqual(source.Replace(first, ""), attribute["data"].Value<string>("new_contents"));
        }

        [TestCase("replace_method", "To")]
        [TestCase("delete_method", "Other")]
        [TestCase("delete_method", "true")]
        public void MethodEdit_RefusesOperatorDeclarationsWithoutWriting(string mode, string requestedName)
        {
            const string source =
                "public class PreviewProbe {\n"
                + "    public static implicit operator To(PreviewProbe value) => new To();\n"
                + "    public static explicit operator Other(PreviewProbe value) => new Other();\n"
                + "    public static bool operator true(PreviewProbe value) => true;\n"
                + "    public static bool operator false(PreviewProbe value) => false;\n"
                + "}\npublic class To {} public class Other {}\n";
            Write(source);
            var request = Structural(mode, "public void Changed() {}");
            request["edits"][0]["methodName"] = requestedName;
            request["options"]["preview"] = false;
            var response = Send(request);
            Assert.IsFalse(response.Value<bool>("success"), response.ToString());
            StringAssert.Contains("not found", response.Value<string>("error"));
            Assert.AreEqual(source, File.ReadAllText(_path));
        }

        [TestCase("position", true)]
        [TestCase("replacement", false)]
        [TestCase("methodName", false)]
        public void MethodEdit_NullStringUsesOptionalOrRequiredFieldRules(string field, bool allowed)
        {
            var request = Structural("replace_method");
            request["edits"][0][field] = new JValue((string)null);
            var response = Send(request);
            Assert.AreEqual(allowed, response.Value<bool>("success"), response.ToString());
            if (!allowed)
                Assert.AreEqual("invalid_edit", response.Value<string>("code"));
            Assert.AreEqual(Original, File.ReadAllText(_path));
        }

        [TestCase("int")]
        [TestCase("readonly int")]
        [TestCase("ref readonly int")]
        public void MethodEdit_PreservesRefReturnTypeFilters(string returnType)
        {
            const string anchor = "    public ref readonly int Anchor() => ref field;";
            string source = "public class PreviewProbe {\n    int field;\n" + anchor + "\n}\n";
            Write(source);
            var request = Structural("delete_method");
            request["edits"][0]["returnType"] = returnType;
            var preview = Send(request);
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            Assert.AreEqual(source.Replace(anchor, ""), preview["data"].Value<string>("new_contents"));
        }

        [Test]
        public void MethodEdit_PreservesFunctionPointerReturnWithoutMatchingDelegateTypes()
        {
            const string anchor = "    public unsafe delegate*<int,int> Anchor() => null;";
            string source = "public class PreviewProbe {\n    public delegate void Callback();\n" + anchor + "\n}\n";
            Write(source);
            var request = Structural("delete_method");
            request["edits"][0]["returnType"] = "delegate*<int,int>";
            var preview = Send(request);
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            Assert.AreEqual(source.Replace(anchor, ""), preview["data"].Value<string>("new_contents"));
            request["edits"][0]["methodName"] = "Callback";
            ((JObject)request["edits"][0]).Remove("returnType");
            Assert.IsFalse(Send(request).Value<bool>("success"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MethodEdit_UsesExactDeclaringNamespaceRegardlessOfOrder(bool longerFirst)
        {
            const string longer = "namespace Acme.Editor { class PreviewProbe {\n    int Tick() => 1;\n} }\n";
            const string shorter = "namespace Acme { class PreviewProbe {\n    int Tick() => 2;\n} }\n";
            string source = (longerFirst ? longer + shorter : shorter + longer) + "// namespace Wrong\n";
            Write(source);
            var request = Structural("replace_method", "int Tick() => 3;");
            request["namespace"] = "Acme";
            request["edits"][0]["methodName"] = "Tick";
            var result = Send(request);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.AreEqual(source.Replace("=> 2;", "=> 3;"), result["data"].Value<string>("new_contents"));
            request["edits"][0]["namespace"] = "Acme.Editor";
            var overridden = Send(request);
            Assert.IsTrue(overridden.Value<bool>("success"), overridden.ToString());
            Assert.AreEqual(source.Replace("=> 1;", "=> 3;"), overridden["data"].Value<string>("new_contents"));
        }

        [TestCase("namespace Acme.Editor { class Target {} }", "Acme", false)]
        [TestCase("namespace Acme {} class Target {}", "Acme", false)]
        [TestCase("// namespace Acme\nclass Target {}", "Acme", false)]
        [TestCase("class Other { const string Text = \"namespace Acme\"; } class Target {}", "Acme", false)]
        [TestCase("namespace Acme { namespace Editor { class Target {} } }", "Acme.Editor", true)]
        [TestCase("namespace Acme.Editor; class Target {}", "Acme.Editor", true)]
        [TestCase("namespace Acme { partial class Target {} partial class Target {} }", "Acme", false)]
        public void BalancedClassLocator_RequiresUniqueExactNamespaceOwner(string source, string requestedNamespace, bool found)
        {
            var locator = typeof(ManageScript).GetMethod("TryComputeClassSpanBalanced", BindingFlags.NonPublic | BindingFlags.Static);
            object[] arguments = { source, "Target", requestedNamespace, 0, 0, null };
            Assert.AreEqual(found, locator.Invoke(null, arguments), arguments[5]?.ToString());
            if (found)
                Assert.AreEqual("class Target {}", source.Substring((int)arguments[3], (int)arguments[4]));
        }

        private JObject Structural(string mode, string replacement = null)
        {
            replacement = replacement
                ?? (
                    mode == "replace_class"
                        ? "public class PreviewProbe\n{\n    public void Changed() { }\n}"
                        : "public void " + (mode == "insert_method" ? "Added" : "Anchor") + "()\n{\n    var s = @\"a\r\nb\";\n}"
                );
            return new JObject
            {
                ["action"] = "edit",
                ["name"] = "PreviewProbe",
                ["path"] = _folder,
                ["edits"] = new JArray(
                    new JObject
                    {
                        ["mode"] = mode,
                        ["className"] = "PreviewProbe",
                        ["methodName"] = "Anchor",
                        ["replacement"] = replacement,
                    }
                ),
                ["options"] = Options(),
            };
        }

        [TestCase("UNITY_EDITOR")]
        [TestCase("MCP_FOR_UNITY_AI_MODULE")]
        public void StructuralPreview_UsesOwningAssemblySymbolsForClassAndMethod(string symbol)
        {
            // Use a buffer for a real imported path. This assembly's version define belongs only to its asmdef.
            const string folder = "Assets/Tests/EditMode/Tools";
            const string name = "ManageScriptPreviewTests";
            const string declaration = "class PreviewProbe {\r\n    int Tick() => 1;\r\n}";
            string source =
                "#if "
                + symbol
                + "\r\nclass PreviewProbe {\r\n#if "
                + symbol
                + "\r\n    int Tick() => 2;\r\n#else\r\n    int Tick() => 3;\r\n#endif\r\n}\r\n#else\r\n"
                + declaration
                + "\r\n#endif\r\n";
            var command = new JObject
            {
                ["action"] = "preview_script_buffer",
                ["name"] = name,
                ["path"] = folder,
            };
            var snapshot = Send(command);
            Assert.IsTrue(snapshot.Value<bool>("success"), snapshot.ToString());
            var original = snapshot["data"];
            bool bom = original.Value<bool>("bom");
            command["original_sha256"] = original["original_sha256"];
            command["original_bytes_sha256"] = original["original_bytes_sha256"];
            command["original_bom"] = command["bom"] = bom;
            command["source_contents"] = source;
            command["source_sha256"] = Hash(source);
            command["source_bytes_sha256"] = Hash((bom ? "\ufeff" : "") + source);
            command["validate_final"] = true;
            command["edit"] = new JObject
            {
                ["mode"] = "replace_method",
                ["className"] = "PreviewProbe",
                ["methodName"] = "Tick",
                ["replacement"] = "int Tick() => 4;",
            };
            var response = Send(command);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            string activeBody = "=> 2;";
#if !MCP_FOR_UNITY_AI_MODULE
            if (symbol == "MCP_FOR_UNITY_AI_MODULE")
                activeBody = "=> 1;";
#endif
            Assert.AreEqual(source.Replace(activeBody, "=> 4;"), response["data"].Value<string>("new_contents"));
        }

        private JObject Text(string replacement)
        {
            return new JObject
            {
                ["action"] = "apply_text_edits",
                ["name"] = "PreviewProbe",
                ["path"] = _folder,
                ["precondition_sha256"] = Hash(Original),
                ["edits"] = new JArray(
                    new JObject
                    {
                        ["startLine"] = 5,
                        ["startCol"] = 1,
                        ["endLine"] = 6,
                        ["endCol"] = 1,
                        ["newText"] = replacement,
                    }
                ),
                ["options"] = Options(),
            };
        }

        private static JObject Options()
        {
            return new JObject
            {
                ["preview"] = true,
                ["refresh"] = "immediate",
                ["validate"] = "basic",
            };
        }

        private static JObject Send(JObject request)
        {
            return JObject.FromObject(ManageScript.HandleCommand(request));
        }

        private void AssertProposal(JToken data, string original, bool noOp, int prepared)
        {
            Assert.IsTrue(data.Value<bool>("preview"));
            Assert.AreEqual(noOp, data.Value<bool>("no_op"));
            Assert.AreEqual(0, data.Value<int>("editsApplied"));
            Assert.AreEqual(prepared, data.Value<int>("editsPrepared"));
            Assert.IsFalse(data.Value<bool>("scheduledRefresh"));
            Assert.IsTrue(data.Value<bool>("complete"));
            Assert.IsFalse(data.Value<bool>("truncated"));
            Assert.AreEqual(_path, data.Value<string>("path"));
            Assert.AreEqual(Path.GetFullPath(_path), Path.GetFullPath(data.Value<string>("absolute_path")));
            Assert.AreEqual(Path.GetFullPath("."), Path.GetFullPath(data.Value<string>("project_root")));
            Assert.AreEqual(Hash(original), data.Value<string>("original_sha256"));
            Assert.AreEqual(original, data.Value<string>("original_contents"));
            Assert.AreEqual(Hash(original), data.Value<string>("sha256"));
            Assert.AreEqual(Hash(data.Value<string>("new_contents")), data.Value<string>("candidate_sha256"));
            Assert.AreEqual(data.Value<string>("candidate_sha256"), data.Value<string>("candidate_bytes_sha256"));
            Assert.AreEqual("utf-8", data.Value<string>("encoding"));
            Assert.IsFalse(data.Value<bool>("bom"));
        }

        private void AssertUnchanged(byte[] bytes, DateTime mtime)
        {
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(_path));
            Assert.AreEqual(mtime, File.GetLastWriteTimeUtc(_path));
        }

        private void Write(string text, bool bom = false)
        {
            File.WriteAllText(_path, text, new UTF8Encoding(bom));
            File.SetLastWriteTimeUtc(_path, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        private static string Hash(string text)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
