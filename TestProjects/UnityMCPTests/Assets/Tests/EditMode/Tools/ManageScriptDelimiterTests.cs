using System;
using System.Reflection;
using MCPForUnity.Editor.Tools;
using NUnit.Framework;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    /// <summary>
    /// Tests for ManageScript delimiter-checking and token-finding logic,
    /// specifically covering C# string variants that the old lexer missed:
    /// verbatim strings, interpolated strings, raw string literals.
    /// </summary>
    public class ManageScriptDelimiterTests
    {
        [TestCase(@"^x$", @"(?:^|(?<=\r)(?!\n))x(?:(?=\r)|(?!(?<=\r)\n)$)")]
        [TestCase(@"\^\$", @"\^\$")]
        [TestCase(@"[]^$]", @"[]^$]")]
        [TestCase(@"(?#^ and $)x", @"(?#^ and $)x")]
        [TestCase(@"[a=-[]$]]", @"[a=-[]$]]")]
        [TestCase(@"[^]$]+$", @"[^]$]+(?:(?=\r)|(?!(?<=\r)\n)$)")]
        public void CrLineAnchors_RewritesOnlyBareAnchors(string pattern, string expected)
        {
            Assert.AreEqual(expected, ManageScript.CrLineAnchors(pattern));
        }

        [TestCase("\r", 7)]
        [TestCase("\n", 7)]
        [TestCase("\r\n", 8)]
        public void CrLineAnchors_MeetEveryLineEnding(string newline, int index)
        {
            var rx = new System.Text.RegularExpressions.Regex(ManageScript.CrLineAnchors(@"^int b;$"), System.Text.RegularExpressions.RegexOptions.Multiline);
            var match = rx.Match("int a;" + newline + "int b;" + newline);
            Assert.IsTrue(match.Success);
            Assert.AreEqual(index, match.Index);
        }

        [TestCase("\r")]
        [TestCase("\n")]
        [TestCase("\r\n")]
        public void ScopedAndVerboseAnchorsRespectEffectiveRegexOptions(string separator)
        {
            string source = "top" + separator + "int X;" + separator + "bottom";
            var options = System.Text.RegularExpressions.RegexOptions.Multiline;
            foreach (var pattern in new[] { @"(?-m:^int X;$)", @"(?-M:^int X;$)", @"(?-m+:^int X;$)", @"(?-m+X:^int X;$)", @"(?m:(?-m:^int X;$))" })
                Assert.IsFalse(new System.Text.RegularExpressions.Regex(ManageScript.CrLineAnchors(pattern), options).IsMatch(source));
            var literal = new System.Text.RegularExpressions.Regex(ManageScript.CrLineAnchors(@"^[a\-[ ]$"), options);
            Assert.AreEqual("a", literal.Match("z" + separator + "a" + separator + "z").Value);
            var leadingDash = new System.Text.RegularExpressions.Regex(ManageScript.CrLineAnchors(@"[-[]$"), options);
            Assert.AreEqual("-", leadingDash.Match("z" + separator + "-" + separator + "z").Value);
            string verbose = "(?+x)# [ ^ $" + "\n" + "^int\\ X;$";
            Assert.AreEqual("int X;", new System.Text.RegularExpressions.Regex(ManageScript.CrLineAnchors(verbose), options).Match(source).Value);
        }

        // ── CheckBalancedDelimiters ──────────────────────────────────────

        [Test]
        public void CheckBalancedDelimiters_VerbatimString_WithBackslashes()
        {
            // @"C:\Users\file" — backslashes are NOT escape chars in verbatim strings
            string code = "class C { string s = @\"C:\\Users\\file\"; }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Verbatim string with backslashes should not break delimiter balance");
        }

        [Test]
        public void CheckBalancedDelimiters_VerbatimString_DoubledQuotes()
        {
            // @"He said ""hello""" — doubled quotes are the escape in verbatim strings
            string code = "class C { string s = @\"He said \"\"hello\"\"\"; }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Verbatim string with doubled quotes should not break delimiter balance");
        }

        [Test]
        public void CheckBalancedDelimiters_InterpolatedString_WithBraces()
        {
            // $"Value: {x}" — the { } are interpolation holes, not real braces
            string code = "class C { void M() { int x = 1; string s = $\"Value: {x}\"; } }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Interpolated string braces should not be counted as delimiters");
        }

        [Test]
        public void CheckBalancedDelimiters_InterpolatedVerbatim_Combined()
        {
            // $@"Path: {dir}\file" — interpolated + verbatim combined
            string code = "class C { void M() { string dir = \"d\"; string s = $@\"Path: {dir}\\file\"; } }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Interpolated verbatim string should not break delimiter balance");
        }

        [Test]
        public void CheckBalancedDelimiters_NestedInterpolation()
        {
            // $"Outer {$"Inner {x}"}" — nested interpolated strings
            string code = "class C { void M() { int x = 1; string s = $\"Outer {$\"Inner {x}\"}\"; } }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Nested interpolated strings should not break delimiter balance");
        }

        [Test]
        public void CheckBalancedDelimiters_RawStringLiteral()
        {
            // C# 11 raw string literal: """{ }"""
            string code = "class C { string s = \"\"\"\n{ }\n\"\"\"; }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Raw string literal braces should not be counted as delimiters");
        }

        [Test]
        public void CheckBalancedDelimiters_MultilineVerbatimString()
        {
            // Verbatim string spanning multiple lines with braces
            string code = "class C { string s = @\"line1\n{ }\"; }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Multiline verbatim string with braces should not break balance");
        }

        [Test]
        public void CheckBalancedDelimiters_InterpolatedEscapedBraces()
        {
            // $"literal {{braces}}" — escaped braces in interpolated string
            string code = "class C { string s = $\"literal {{braces}}\"; }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Escaped braces in interpolated strings should not break balance");
        }

        [Test]
        public void CheckBalancedDelimiters_InterpolatedRawString()
        {
            // $"""...{expr}...""" — interpolated raw string literal (C# 11)
            string code = "class C { void M() { int x = 1; string s = $\"\"\"\n    Hello {x}\n    \"\"\"; } }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Interpolated raw string should not break delimiter balance");
        }

        [Test]
        public void CheckBalancedDelimiters_MultiDollarRawString()
        {
            // $$"""...{{expr}}...""" — multi-dollar interpolated raw string
            string code = "class C { void M() { int x = 1; string s = $$\"\"\"\n    {literal} {{x}}\n    \"\"\"; } }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Multi-dollar raw string should not break delimiter balance");
        }

        [Test]
        public void CheckBalancedDelimiters_BracesInComments_Ignored()
        {
            string code = "class C {\n// {\n/* { */\nvoid M() { }\n}";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Braces in comments should be ignored");
        }

        [Test]
        public void CheckBalancedDelimiters_BracesInRegularStrings_Ignored()
        {
            string code = "class C { string s = \"{ }\"; }";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Braces in regular strings should be ignored");
        }

        [Test]
        public void CheckBalancedDelimiters_ActuallyUnbalanced_ReturnsFalse()
        {
            string code = "class C { void M() { }";
            Assert.IsFalse(CallCheckBalancedDelimiters(code, out _, out _), "Actually unbalanced code should return false");
        }

        [Test]
        public void CheckBalancedDelimiters_ExtraClosingBrace_ReturnsFalse()
        {
            string code = "class C { } }";
            Assert.IsFalse(CallCheckBalancedDelimiters(code, out _, out _), "Extra closing brace should return false");
        }

        [Test]
        public void CheckBalancedDelimiters_RealWorldUnityScript()
        {
            string code =
                @"using UnityEngine;

public class PlayerHUD : MonoBehaviour
{
    private int score;
    private string playerName;

    void Start()
    {
        score = 0;
        playerName = ""Player"";
    }

    void OnGUI()
    {
        string label = $""Score: {score}"";
        string path = @""C:\Games\SaveData"";
        string msg = $@""Player {playerName} at path {path}"";
        Debug.Log($""HUD initialized for {playerName} with score {score}"");
        Debug.Log(""Literal {{braces}}"");
    }
}";
            Assert.IsTrue(CallCheckBalancedDelimiters(code, out _, out _), "Real-world Unity script with interpolated/verbatim strings should pass");
        }

        [TestCase("([)]", ']')]
        [TestCase("[(])", ')')]
        [TestCase("{(})", ')')]
        [TestCase("({)}", '}')]
        [TestCase("{[}]", ']')]
        [TestCase("[{]}", '}')]
        public void CheckBalancedDelimiters_CrossedPairs_ReturnsExpectedCloser(string text, char closer)
        {
            Assert.IsFalse(CallCheckBalancedDelimiters("\n" + text, out int line, out char expected));
            Assert.AreEqual(2, line);
            Assert.AreEqual(closer, expected);
        }

        [TestCase("{([])}")]
        [TestCase("class C { string s = \"([)]\"; char c = ')'; }")]
        [TestCase("class C { /* {[}] */ // ({)}\n void M() { } }")]
        [TestCase("class C { string s = @\"{[}]\"; }")]
        public void CheckBalancedDelimiters_OrderedPairsAndNonCode_ReturnsTrue(string text)
        {
            Assert.IsTrue(CallCheckBalancedDelimiters(text, out _, out _));
        }

        [Test]
        public void CheckBalancedDelimiters_UnclosedNestedPair_ReportsInnermostOpening()
        {
            Assert.IsFalse(CallCheckBalancedDelimiters("{\n[\n(", out int line, out char expected));
            Assert.AreEqual(3, line);
            Assert.AreEqual(')', expected);
        }

        // ── ClassSpan ────────────────────────────────────────────

        [Test]
        public void ClassSpan_FindsClass_NormalCode()
        {
            string code = "public class Foo { }";
            int idx = CallClassSpan(code, "Foo");
            Assert.GreaterOrEqual(idx, 0, "Should find class Foo in normal code");
        }

        [Test]
        public void ClassSpan_SkipsClassInComment()
        {
            string code = "// class Foo\npublic class Real { }";
            int idx = CallClassSpan(code, "Foo");
            Assert.AreEqual(-1, idx, "Should not find 'class Foo' inside a comment");
        }

        [Test]
        public void ClassSpan_SkipsClassInString()
        {
            string code = "class Real { string s = \"class Foo { }\"; }";
            int idx = CallClassSpan(code, "Foo");
            Assert.AreEqual(-1, idx, "Should not find 'class Foo' inside a string literal");
        }

        [Test]
        public void ClassSpan_FindsSecondClass_WhenFirstInComment()
        {
            string code = "// class Fake\npublic class Real { }";
            int idx = CallClassSpan(code, "Real");
            Assert.GreaterOrEqual(idx, 0, "Should find class Real even when a commented class precedes it");
        }

        // ── Reflection helpers ───────────────────────────────────────────

        private static bool CallCheckBalancedDelimiters(string text, out int line, out char expected)
        {
            line = 0;
            expected = '\0';

            var method = typeof(ManageScript).GetMethod("CheckBalancedDelimiters", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method, "CheckBalancedDelimiters method should exist");

            var parameters = new object[] { text, 0, '\0' };
            var result = (bool)method.Invoke(null, parameters);
            line = (int)parameters[1];
            expected = (char)parameters[2];
            return result;
        }

        private static int CallClassSpan(string source, string className)
        {
            var method = typeof(ManageScript).GetMethod("TryComputeClassSpanBalanced", BindingFlags.NonPublic | BindingFlags.Static);
            object[] args = { source, className, null, 0, 0, null };
            return (bool)method.Invoke(null, args) ? (int)args[3] : -1;
        }
    }
}
