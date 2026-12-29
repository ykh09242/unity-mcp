using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Newtonsoft.Json;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace MCPForUnityTests.Editor.Services
{
    // Only the owned, disposable EditMode project launches this entry point.
    // UTF sends -testFilter through a regex constructor for every candidate.
    // Resolve the same literal inventory once and run only exact leaf names.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public sealed class OwnedEditModeRun : IErrorCallbacks
    {
        private const string Pending = "UnityMCP.QA.OwnedEditModeRun.Expected";
        private const string PendingExit = Pending + ".Exit";
        private const string FirstLeaf = Pending + ".FirstLeaf";
        private static readonly MethodInfo Active = typeof(TestRunnerApi).GetMethod(
            "IsRunActive",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            null,
            Type.EmptyTypes,
            null
        );
        private static TestRunnerApi api;
        private static string[] expected;
        private static int exit = -1;
        private static bool registered;
        private static bool first;

        private static string Argument(string key)
        {
            string[] args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, key);
            if (i < 0 || i + 1 >= args.Length || Array.LastIndexOf(args, key) != i)
                throw new InvalidOperationException("Missing or repeated QA argument " + key);
            return args[i + 1];
        }

        private static void Mark(string phase) => Debug.Log($"Owned EditMode {phase} at {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");

        private static bool Owned =>
            Application.isBatchMode
            && Environment.GetEnvironmentVariable("UNITY_MCP_OWNED_TRANSPORT_TESTS") == "1"
            && Path.GetFullPath(Path.GetDirectoryName(Application.dataPath))
                == Path.GetFullPath(Environment.GetEnvironmentVariable("UNITY_MCP_SOURCE_RELOAD_PROJECT") ?? ".");

        public static void Run()
        {
            if (!Owned)
                throw new InvalidOperationException("Expected an owned EditMode batch project.");
            try
            {
                if (
                    Environment.GetCommandLineArgs().Any(s => string.Equals(s, "-runTests", StringComparison.OrdinalIgnoreCase))
                    || Active == null
                    || (bool)Active.Invoke(null, null)
                    || File.Exists(Argument("-testResults"))
                )
                    throw new InvalidOperationException("Expected one idle test runner and a fresh result path.");
                byte[] bytes = File.ReadAllBytes(Argument("-mcpMethods"));
                using var hash = SHA256.Create();
                if (BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant() != Argument("-mcpMethodsSha256"))
                    throw new InvalidOperationException("Test method inventory changed before discovery.");
                var names = System.Text.Encoding.UTF8.GetString(bytes).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (names.Length == 0 || names.Any(name => name.StartsWith("!", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Expected explicit test methods.");
                api = ScriptableObject.CreateInstance<TestRunnerApi>();
                Mark("discovery");
                api.RetrieveTestList(TestMode.EditMode, root => Launch(root, new HashSet<string>(names, StringComparer.Ordinal)));
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        // UTF decorates duplicate display names with a child index. The
        // underlying NUnit filter and its XML both use the undecorated name.
        private static string NativeName(ITestAdaptor node)
        {
            string full = node.FullName ?? "";
            if (node.ChildIndex < 0)
                return full;
            string marker = " GeneratedTestCase" + node.ChildIndex;
            int end = full.EndsWith(")", StringComparison.Ordinal) ? full.Length - 1 : full.Length;
            int start = end - marker.Length;
            if (start < 0 || string.CompareOrdinal(full, start, marker, 0, marker.Length) != 0)
                return full;
            string raw = full.Remove(start, marker.Length);
            return node.Name != null && raw.EndsWith(node.Name, StringComparison.Ordinal) ? raw : full;
        }

        private static void Launch(ITestAdaptor root, HashSet<string> methods)
        {
            try
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                var leaves = new List<string>();
                var excluded = new HashSet<string>(StringComparer.Ordinal);
                bool Walk(ITestAdaptor node, string parent = null)
                {
                    string name = NativeName(node);
                    if (node.IsSuite)
                    {
                        bool complete = true;
                        foreach (var child in node.Children)
                            complete &= Walk(child, name);
                        // An overload can give a method and a suite the same
                        // name. It is safe only when every child was selected.
                        if (!complete)
                            excluded.Add(name);
                        if (node.IsTestAssembly)
                            excluded.Add(node.Name);
                        return complete;
                    }

                    // A TestName override can be unrelated to its method.
                    int start = name.IndexOf('(');
                    string displayed = start < 0 ? name : name.Substring(0, start);
                    string method = node.Method != null && node.TypeInfo != null ? node.TypeInfo.FullName + "." + node.Method.Name : displayed;
                    if (!methods.Contains(method))
                    {
                        if (methods.Contains(parent))
                            throw new InvalidOperationException("Cannot verify all children of " + parent);
                        excluded.Add(name);
                        return false;
                    }
                    if (string.IsNullOrEmpty(name) || name.StartsWith("!", StringComparison.Ordinal))
                        throw new InvalidOperationException("A selected name is not a literal Unity filter.");
                    found.Add(method);
                    leaves.Add(name);
                    return true;
                }

                Walk(root);
                if (!found.SetEquals(methods))
                    throw new InvalidOperationException("Missing test methods: " + string.Join(", ", methods.Except(found)));
                if (leaves.Any(excluded.Contains))
                    throw new InvalidOperationException("A selected name would also select unrelated tests.");
                expected = leaves.ToArray();
                SessionState.SetString(Pending, JsonConvert.SerializeObject(expected));
                Register();
                Mark("dispatch");
                api.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode, testNames = leaves.Distinct(StringComparer.Ordinal).ToArray() }));
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        [InitializeOnLoadMethod]
        private static void Resume()
        {
            string saved = SessionState.GetString(Pending, "");
            if (saved.Length == 0 || !Owned)
                return;
            exit = SessionState.GetInt(PendingExit, -1);
            first = SessionState.GetBool(FirstLeaf, false);
            expected = JsonConvert.DeserializeObject<string[]>(saved);
            Register();
        }

        private static void Register()
        {
            TestRunnerApi.RegisterTestCallback(new OwnedEditModeRun(), int.MinValue);
            EditorApplication.update += FinishWhenIdle;
            registered = true;
        }

        private static void FinishWhenIdle()
        {
            if (exit < 0 || (bool)Active.Invoke(null, null))
                return;
            EditorApplication.update -= FinishWhenIdle;
            SessionState.EraseString(Pending);
            SessionState.EraseInt(PendingExit);
            SessionState.EraseBool(FirstLeaf);
            Mark("idle");
            EditorApplication.Exit(exit);
        }

        // RunFinished and OnError precede UTF's cleanup tasks. They may
        // restore editor preferences and even reload the domain.
        private static void ScheduleExit(int code)
        {
            exit = Math.Max(exit, code);
            SessionState.SetInt(PendingExit, exit);
        }

        private static void Fail(Exception error)
        {
            Debug.LogException(error);
            if (registered)
                ScheduleExit(3);
            else
            {
                SessionState.EraseString(Pending);
                EditorApplication.Exit(3);
            }
        }

        public void OnError(string message) => Fail(new InvalidOperationException(message));

        public void RunStarted(ITestAdaptor testsToRun) => Mark("started");

        public void TestStarted(ITestAdaptor test)
        {
            if (first || test.IsSuite)
                return;
            first = true;
            SessionState.SetBool(FirstLeaf, true);
            Mark("first leaf");
        }

        public void TestFinished(ITestResultAdaptor result) { }

        public void RunFinished(ITestResultAdaptor result)
        {
            try
            {
                string path = Argument("-testResults");
                TestRunnerApi.SaveResultToFile(result, path);
                var counts = expected.GroupBy(name => name).ToDictionary(group => group.Key, group => group.Count());
                using var reader = System.Xml.XmlReader.Create(path);
                while (reader.ReadToFollowing("test-case"))
                {
                    string name = reader.GetAttribute("fullname");
                    if (!counts.TryGetValue(name, out int count) || count == 0)
                        throw new InvalidOperationException("Unexpected test case in NUnit output: " + name);
                    counts[name] = count - 1;
                }
                if (counts.Values.Any(count => count != 0))
                    throw new InvalidOperationException("Missing test case in NUnit output.");
                ScheduleExit(result.FailCount == 0 && result.InconclusiveCount == 0 ? 0 : 2);
                Mark("finished");
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }
    }
}
