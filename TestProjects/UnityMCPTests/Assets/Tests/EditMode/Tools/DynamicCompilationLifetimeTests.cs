using System;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Tools
{
    public class DynamicCompilationLifetimeTests
    {
        [Test]
        public void SixtyFiveDistinctSnippets_DoNotEvictTheFirstLoadedAssembly()
        {
            string nonce = Guid.NewGuid().ToString("N");
            string first = "return 740001; // " + nonce;
            Execute(first);
            // The first compiler invocation can load its own file-backed dependencies.
            Execute(first);
            for (int index = 1; index < 65; index++)
                Execute("return " + (740001 + index) + "; // " + nonce);
            int loaded = LoadedSnippets();
            Execute(first);
            Assert.AreEqual(loaded, LoadedSnippets(), "Already loaded assemblies must remain reusable beyond the former 64-entry LRU.");
        }

        [Test]
        public void PendingSnippetReusesDigestAndRechecksConcurrentFillAndBudget()
        {
            var cache = new DynamicCompilationCache(2);
            var pending = new DynamicCompilationCache.Snippet("roslyn:1", "first");
            Assert.IsTrue(cache.TryGetOrCompileSnippet(ref pending, () => null, out var miss));
            Assert.IsNull(miss);
            var digest = pending.Digest;
            var expected = typeof(DynamicCompilationLifetimeTests).Assembly;
            Assert.IsTrue(cache.TryGetOrCompileSnippet("roslyn:1", "first", () => expected, out _));
            Assert.IsTrue(cache.TryGetOrCompileSnippet("roslyn:1", "other", () => expected, out _));
            Assert.IsTrue(cache.TryGetOrCompileSnippet(ref pending, () => throw new InvalidOperationException(), out var filled));
            Assert.AreSame(expected, filled);
            Assert.AreSame(digest, pending.Digest);
            var changed = new DynamicCompilationCache.Snippet("roslyn:2", "first");
            Assert.IsFalse(cache.TryGetOrCompileSnippet(ref changed, () => throw new InvalidOperationException(), out _));
            Assert.AreEqual(2, cache.Count);
        }

        [Test]
        public void LifetimeBudget_RefusesNewLoadsButStillReusesExistingSources()
        {
            Type cacheType = typeof(UnityObjectIdCompat).Assembly.GetType("MCPForUnity.Runtime.Helpers.DynamicCompilationCache");
            Assert.IsNotNull(cacheType, "Compilation needs an admission budget for non-unloadable assemblies.");
            object cache = Activator.CreateInstance(cacheType, new object[] { 2 });
            MethodInfo compile = cacheType.GetMethod("TryGetOrCompile");
            int calls = 0;
            Func<Assembly> factory = () =>
            {
                calls++;
                return typeof(DynamicCompilationLifetimeTests).Assembly;
            };
            Assert.IsTrue(Compile(cache, compile, "first", factory));
            Assert.IsTrue(Compile(cache, compile, "second", factory));
            Assert.IsFalse(Compile(cache, compile, "third", factory));
            Assert.IsTrue(Compile(cache, compile, "first", factory));
            Assert.AreEqual(2, calls);
        }

        [Test]
        public void FailedCompilation_DoesNotConsumeAdmission()
        {
            Type cacheType = typeof(UnityObjectIdCompat).Assembly.GetType("MCPForUnity.Runtime.Helpers.DynamicCompilationCache");
            Assert.IsNotNull(cacheType);
            object cache = Activator.CreateInstance(cacheType, new object[] { 1 });
            MethodInfo compile = cacheType.GetMethod("TryGetOrCompile");
            Assert.IsTrue(Compile(cache, compile, "bad", () => null));
            Assert.IsTrue(Compile(cache, compile, "good", () => typeof(DynamicCompilationLifetimeTests).Assembly));
            Assert.IsFalse(Compile(cache, compile, "different", () => typeof(DynamicCompilationLifetimeTests).Assembly));
        }

        [Test]
        public void ReentrantCompiler_CountsBothLoadsAgainstTheLifetimeBudget()
        {
            var cache = new DynamicCompilationCache(2);
            Assert.IsTrue(
                cache.TryGetOrCompile(
                    "same",
                    () =>
                    {
                        Assert.IsTrue(cache.TryGetOrCompile("same", () => typeof(DynamicCompilationLifetimeTests).Assembly, out _));
                        return typeof(DynamicCompilationLifetimeTests).Assembly;
                    },
                    out _
                )
            );
            Assert.AreEqual(2, cache.Count);
            Assert.IsFalse(cache.TryGetOrCompile("another", () => typeof(DynamicCompilationLifetimeTests).Assembly, out _));
        }

        [Test]
        public void ExactHitsReuseOnlyMatchingSourceBackendAndReferenceGeneration()
        {
            var cache = new DynamicCompilationCache(6);
            int calls = 0;
            Assembly Compile()
            {
                calls++;
                return GetType().Assembly;
            }
            string large = new string('x', 500000);
            Assert.IsTrue(cache.TryGetOrCompileSnippet("roslyn:1", large, Compile, out var assembly));
            Assert.IsTrue(cache.TryGetOrCompileSnippet("roslyn:1", new string('x', 500000), Compile, out var copy));
            Assert.AreSame(assembly, copy);
            Assert.AreEqual(1, calls);
            Assert.IsTrue(cache.TryGetOrCompileSnippet("roslyn:2", large, Compile, out _));
            Assert.IsTrue(cache.TryGetOrCompileSnippet("codedom:2", large, Compile, out _));
            Assert.IsTrue(cache.TryGetOrCompileSnippet("a", "bc", Compile, out _));
            Assert.IsTrue(cache.TryGetOrCompileSnippet("ab", "c", Compile, out _));
            Assert.IsTrue(cache.TryGetOrCompile("\ud800", Compile, out _));
            Assert.IsFalse(cache.TryGetOrCompile("\ud801", Compile, out _));
            Assert.IsTrue(cache.TryGetOrCompileSnippet("roslyn:1", large, Compile, out _));
            Assert.AreEqual(6, calls);
        }

        private static bool Compile(object cache, MethodInfo method, string key, Func<Assembly> factory)
        {
            object[] arguments = { key, factory, null };
            return (bool)method.Invoke(cache, arguments);
        }

        private static void Execute(string source)
        {
            var response = JObject.FromObject(ExecuteCode.HandleCommand(new JObject { ["action"] = "execute", ["code"] = source }));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
        }

        private static int LoadedSnippets() => UnityAssembliesCompat.GetLoadedAssemblies().Count(assembly => assembly.GetType("MCPDynamicCode", false) != null);
    }
}
