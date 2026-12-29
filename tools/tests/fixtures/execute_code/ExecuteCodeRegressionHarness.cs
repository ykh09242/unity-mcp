// Managed process only: actual ExecuteCode, responses, assembly helper, converters and Unity math structs.
using System;
using System.CodeDom.Compiler;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using Microsoft.CSharp;
using Newtonsoft.Json.Linq;

public static class ExecuteCodeRegressionState
{
    public static int Executions;
}

internal static class ExecuteCodeRegressionHarness
{
    private static int cases,
        failures;
    private static string work,
        filter;

    private static int Main(string[] args)
    {
        try
        {
            return RunFixture(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int RunFixture(string[] args)
    {
        work = args[0];
        filter = args.Length > 1 ? args[1] : null;
        Console.WriteLine("RUNTIME: " + typeof(object).Assembly.FullName + "; Unity=" + typeof(UnityEngine.Vector3).Assembly.FullName);
        if (filter == "--isolated-reload")
        {
            filter = args.Length > 2 ? args[2] : null;
            Check("assembly reload detaches compiler and resolver caches", AssemblyReload);
            Console.WriteLine("RELOAD_RESULT: " + (cases - failures) + "/" + cases + " passed; failures=" + failures);
            return cases == 0 ? 2 : failures;
        }
        if (args.Length > 2 && args[2] == "isolated-cold")
        {
            Check("cold auto discovers Roslyn bootstrap references and stabilizes cache", ColdAuto);
            Console.WriteLine("ISOLATED_RESULT: " + (cases - failures) + "/" + cases + " passed; failures=" + failures);
            return failures == 0 ? 0 : 1;
        }
        if (args.Length > 2 && args[2].StartsWith("isolated-recovery", StringComparison.Ordinal))
        {
            Check("Roslyn followed by CodeDom isolated recovery", () => CompilerRecovery(args[2] == "isolated-recovery-error"));
            Console.WriteLine("ISOLATED_RESULT: " + (cases - failures) + "/" + cases + " passed; failures=" + failures);
            return failures == 0 ? 0 : 1;
        }
        Check("cold auto discovers Roslyn bootstrap references and stabilizes cache", () =>
        {
            Isolated("isolated-cold", "cold auto");
        });
        Check("roslyn compilation failure followed by codedom succeeds", () => Isolated("isolated-recovery-error", "isolated recovery"));
        Check("roslyn success followed by codedom succeeds", () => Isolated("isolated-recovery-success", "isolated recovery"));
        // Other cases deliberately start with both compiler assemblies already present.
        Assembly.Load("Microsoft.CodeAnalysis");
        Assembly.Load("Microsoft.CodeAnalysis.CSharp");
#if UNITY_7000_0_OR_NEWER
        Check("Unity7 simulated tracked path refreshes warmed references", Unity7LateReference);
        Check("Unity7 simulated fallback preserves distinct snippet results and reuse", Unity7FallbackResults);
        Check("Unity7 simulated snippets reuse modules and compile distinct source", Unity7SnippetCache);
        Check("Unity7 simulated dynamic and pathless loads preserve caches", Unity7ExcludedLoads);
#endif
        foreach (var test in typeof(MCPForUnityTests.EditMode.Tools.ExecuteCodeResultSafetyTests).GetMethods())
            if (test.GetCustomAttributes(typeof(NUnit.Framework.TestAttribute), false).Length != 0)
                Check("result safety: " + test.Name, () =>
                {
                    try
                    {
                        test.Invoke(new MCPForUnityTests.EditMode.Tools.ExecuteCodeResultSafetyTests(), null);
                    }
                    catch (TargetInvocationException exception)
                    {
                        throw exception.InnerException ?? exception;
                    }
                });
        foreach (var backend in new[] { "codedom", "roslyn" })
        {
            Check(backend + ": basic return", () => Require(Result(Execute("return 42;", backend)).Value<int>() == 42, "Wrong result"));
            Check(backend + ": statements without return", () =>
            {
                var response = Execute("int x = 1;", backend);
                Require(response is SuccessResponse, Describe(response));
                Require(Data(response)["result"] == null, "Expected no result");
            });
            Check(backend + ": conditional return and final comment fall through", () =>
            {
                var response = Execute("int x = 1; if (x == 2) return x; // final comment", backend);
                Require(response is SuccessResponse && Data(response)["result"] == null, Describe(response));
            });
            Check(backend + ": compilation diagnostics retain user line", () =>
            {
                var response = Execute("int x = 1;\nint y = \"bad\";\nreturn y;", backend) as ErrorResponse;
                Require(response != null, "Invalid C# accepted");
                var details = JObject.FromObject(response.Data);
                Require(details["errors"].Values<string>().Any(error => error.StartsWith("Line 2:", StringComparison.Ordinal)), details.ToString());
            });
            Check(backend + ": runtime exception retains cause", () =>
            {
                var response = Execute("throw new InvalidOperationException(\"fixture boom\");", backend) as ErrorResponse;
                Require(response != null && response.Error.Contains("fixture boom"), "Runtime failure was lost");
                Require(JObject.FromObject(response.Data)["exceptionType"].Value<string>() == "InvalidOperationException", "Wrong exception type");
            });
            foreach (var invalid in new JToken[] { new JValue(0.5), new JValue(-0.5), new JValue(true), new JObject(), new JArray() })
                Check(backend + ": replay rejects " + invalid.Type + " " + invalid.ToString(Newtonsoft.Json.Formatting.None), () =>
                {
                    Require(Execute("return ++ExecuteCodeRegressionState.Executions;", backend) is SuccessResponse, "Seed failed");
                    Require(Execute("return ++ExecuteCodeRegressionState.Executions;", backend) is SuccessResponse, "Second seed failed");
                    int before = HistoryCount();
                    var response = Command(new JObject { ["action"] = "replay", ["index"] = invalid });
                    Require(
                        response is ErrorResponse && ExecuteCodeRegressionState.Executions == 2 && HistoryCount() == before,
                        Describe(response) + "; executions=" + ExecuteCodeRegressionState.Executions + "; history=" + HistoryCount()
                    );
                });
            foreach (var invalid in new JToken[] { new JValue(0.5), new JValue(true), new JArray(), new JObject(), new JValue("bad") })
                Check(backend + ": limit rejects " + invalid.Type + " " + invalid.ToString(Newtonsoft.Json.Formatting.None), () =>
                    Require(Command(new JObject { ["action"] = "get_history", ["limit"] = invalid }) is ErrorResponse, "Invalid limit accepted")
                );
            foreach (var invalid in new JToken[] { new JValue(0), new JValue(1.5), new JArray(), new JObject(), new JValue("bad") })
                Check(backend + ": safety rejects " + invalid.Type + " " + invalid.ToString(Newtonsoft.Json.Formatting.None), () =>
                {
                    var response = Command(
                        new JObject
                        {
                            ["action"] = "execute",
                            ["code"] = "return ++ExecuteCodeRegressionState.Executions;",
                            ["compiler"] = backend,
                            ["safety_checks"] = invalid,
                        }
                    );
                    Require(
                        response is ErrorResponse && ExecuteCodeRegressionState.Executions == 0 && HistoryCount() == 0,
                        Describe(response) + "; executions=" + ExecuteCodeRegressionState.Executions
                    );
                });
            Check(backend + ": string integer/boolean compatibility", () =>
            {
                Require(
                    Command(
                        new JObject
                        {
                            ["action"] = "execute",
                            ["code"] = "return ++ExecuteCodeRegressionState.Executions;",
                            ["compiler"] = backend,
                            ["safety_checks"] = "false",
                        }
                    ) is SuccessResponse,
                    "Boolean string rejected"
                );
                Require(
                    Command(new JObject { ["action"] = "replay", ["index"] = "0" }) is SuccessResponse && ExecuteCodeRegressionState.Executions == 2,
                    "Integer string rejected"
                );
            });
            Check(backend + ": newly loaded assembly is referenceable", () =>
            {
                Require(Execute("return 1;", backend) is SuccessResponse, "Seed failed");
                string type = "LateType" + Guid.NewGuid().ToString("N");
                Assembly.LoadFrom(CompileLateReference(type));
                Require(Result(Execute("return " + type + ".Value;", backend)).Value<int>() == 73, "New reference unavailable");
            });
            Check(backend + ": identical source reuses assembly", () =>
            {
                const string snippet = "return ++ExecuteCodeRegressionState.Executions;";
                Require(Execute(snippet, backend) is SuccessResponse, "Seed failed");
                int before = SnippetAssemblies();
                Require(Execute(snippet, backend) is SuccessResponse, "Repeat failed");
                Require(SnippetAssemblies() == before && ExecuteCodeRegressionState.Executions == 2, "Repeated compilation or skipped execution");
            });
            Check(backend + ": hot snippet survives 70 unique fillers", () =>
            {
                const string hot = "return ++ExecuteCodeRegressionState.Executions;";
                Require(Execute(hot, backend) is SuccessResponse, "Seed failed");
                int unnecessary = 0;
                var watch = Stopwatch.StartNew();
                for (int i = 0; i < 70; i++)
                {
                    Require(Execute("return " + (1000 + i) + ";", backend) is SuccessResponse, "Filler failed: " + i);
                    int before = SnippetAssemblies();
                    Require(Execute(hot, backend) is SuccessResponse, "Hot execution failed");
                    unnecessary += SnippetAssemblies() - before;
                }
                Console.WriteLine(
                    "OBSERVATION: "
                        + backend
                        + ": 70 cold fillers + 70 hot calls: "
                        + watch.Elapsed.TotalMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                        + " ms; hot recompilations="
                        + unnecessary
                );
                Require(
                    unnecessary == 0 && ExecuteCodeRegressionState.Executions == 71,
                    "Hot recompilations=" + unnecessary + "; executions=" + ExecuteCodeRegressionState.Executions
                );
            });
            Check(backend + ": Vector3 structured components", () => Components(Result(Execute("return new Vector3(1, 2, 3);", backend)), "x", "y", "z"));
            Check(backend + ": Quaternion structured components", () =>
                Components(Result(Execute("return new Quaternion(1, 2, 3, 4);", backend)), "x", "y", "z", "w")
            );
            Check(backend + ": nested anonymous Unity result", () =>
            {
                var result = Result(Execute("return new { vector = new Vector3(1, 2, 3), nested = new { rotation = new Quaternion(1, 2, 3, 4) } };", backend));
                Require(result is JObject, "Expected object, got " + result);
                Components(result["vector"], "x", "y", "z");
                Components(result["nested"]["rotation"], "x", "y", "z", "w");
            });
        }
        Check("auto and explicit roslyn reuse actual backend assembly", () =>
        {
            const string snippet = "return Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString();";
            string first = Result(Execute(snippet, "auto")).Value<string>();
            string second = Result(Execute(snippet, "roslyn")).Value<string>();
            Require(first == second, "Different compiled module identities: " + first + "; " + second);
        });
        Check("roslyn: distinct compilation performance observation", () =>
        {
            Require(Execute("return 0;", "roslyn") is SuccessResponse, "Warmup failed");
            var allocationMethod = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Static | BindingFlags.Public);
            long before = allocationMethod == null ? 0 : (long)allocationMethod.Invoke(null, null);
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
                Require(Result(Execute("return " + (2000 + i) + ";", "roslyn")).Value<int>() == 2000 + i, "Wrong observed result");
            watch.Stop();
            long allocated = allocationMethod == null ? 0 : (long)allocationMethod.Invoke(null, null) - before;
            Console.WriteLine(
                "OBSERVATION: roslyn: 20 distinct compilations after warmup: "
                    + watch.Elapsed.TotalMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                    + " ms; thread allocations="
                    + (allocationMethod == null ? "unavailable" : allocated.ToString(System.Globalization.CultureInfo.InvariantCulture))
            );
        });
        Check("roslyn: failed metadata retries without reopening valid references", () =>
        {
            Require(RoslynCompiler.IsAvailable, "Roslyn unavailable");
            var getReferences = typeof(RoslynCompiler).GetMethod("GetMetadataReferences", BindingFlags.NonPublic | BindingFlags.Static);
            string missing = Path.Combine(work, "delayed-" + Guid.NewGuid().ToString("N") + ".dll");
            string[] paths = { typeof(object).Assembly.Location, missing, typeof(JObject).Assembly.Location };
            Array Read() => (Array)getReferences.Invoke(null, new object[] { paths, System.Threading.CancellationToken.None });
            try
            {
                getReferences.Invoke(null, new object[] { paths, new System.Threading.CancellationToken(true) });
                throw new InvalidOperationException("Canceled metadata reads should stop before the first reference");
            }
            catch (TargetInvocationException e) when (e.InnerException is OperationCanceledException) { }
            try
            {
                var partial = Read();
                Require(partial.Length == 2, "Expected a partial reference set");
                Require(ReferenceEquals(partial, Read()), "Unchanged missing metadata must reuse the compact reference array");
                File.Copy(typeof(ExecuteCode).Assembly.Location, missing);
                var recovered = Read();
                Require(recovered.Length == 3, "Missing reference did not recover");
                Require(ReferenceEquals(partial.GetValue(0), recovered.GetValue(0)), "First reference reopened");
                Require(ReferenceEquals(partial.GetValue(1), recovered.GetValue(2)), "Last reference reopened or reordered");
                Require(ReferenceEquals(recovered, Read()), "Recovered reference array not cached");
                RoslynCompiler.ResetCache();
                Require(RoslynCompiler.IsAvailable && !ReferenceEquals(Read().GetValue(0), recovered.GetValue(0)), "Reset kept old metadata");
            }
            finally
            {
                RoslynCompiler.ResetCache();
            }
        });
        foreach (bool intervening in new[] { false, true })
            Check("roslyn: a partial hit observes metadata recovery " + intervening, () =>
            {
                string suffix = Guid.NewGuid().ToString("N");
                string path = Path.Combine(work, "overload-" + suffix + ".dll");
                using (var provider = new CSharpCodeProvider())
                {
                    provider.CompileAssemblyFromSource(
                        new CompilerParameters { GenerateExecutable = false, OutputAssembly = path },
                        "namespace UnityEngine { public static class Extension"
                            + suffix
                            + " { public static int Probe"
                            + suffix
                            + "(this string value) => 73; } }"
                    );
                    Require(File.Exists(path), "Could not build test metadata");
                }
                Result(Execute("return 1301;", "roslyn"));
                Result(Execute("return 1302;", "roslyn"));
                var field = typeof(ExecuteCode).GetField("_cachedAssemblyPaths", BindingFlags.Static | BindingFlags.NonPublic);
                var original = (string[])field.GetValue(null);
                string delayed = Path.Combine(work, "late-" + suffix + ".dll");
                string code = "return Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString(); //" + suffix + "\n";
                try
                {
                    field.SetValue(null, original.Concat(new[] { delayed }).ToArray());
                    var first = Result(Execute(code, "roslyn")).Value<string>();
                    for (int i = 0; i < 3; i++)
                        Require(Result(Execute(code, "roslyn")).Value<string>() == first, "A permanently missing slot consumed another assembly");
                    File.Copy(path, delayed);
                    if (intervening)
                        Result(Execute("return 1303; //" + suffix + "\n", "roslyn"));
                    string recovered = Result(Execute(code, "roslyn")).Value<string>();
                    Require(first != recovered, "Recovered reference reused a partial snippet");
                    Require(recovered == Result(Execute(code, "roslyn")).Value<string>(), "Recovered snippet did not stabilize");
                }
                finally
                {
                    field.SetValue(null, original);
                    RoslynCompiler.ResetCache();
                }
            });
        Check("codedom: disappearing reference is retired after failure", () =>
        {
            Result(Execute("return 2101;", "codedom"));
            Result(Execute("return 2102;", "codedom"));
            var field = typeof(ExecuteCode).GetField("_cachedCodeDomAssemblyPaths", BindingFlags.Static | BindingFlags.NonPublic);
            var paths = (string[])field.GetValue(null);
            var missing = Path.Combine(work, "disappeared-" + Guid.NewGuid().ToString("N") + ".dll");
            field.SetValue(null, paths.Concat(new[] { missing }).ToArray());
            try
            {
                Require(Execute("return 2103;", "codedom") is ErrorResponse, "Expected diagnostic before recovery");
                Require(Result(Execute("return 2104;", "codedom")).Value<int>() == 2104, "Next call retained a stale /r argument");
            }
            finally
            {
                field.SetValue(null, null);
            }
        });
        Check("roslyn: repeated missing path observations", () =>
        {
            var field = typeof(ExecuteCode).GetField("_missingAssemblyPaths", BindingFlags.Static | BindingFlags.NonPublic);
            var original = field.GetValue(null);
            try
            {
                Result(Execute("return 1307;", "roslyn"));
                Result(Execute("return 1307;", "roslyn"));
                field.SetValue(null, Enumerable.Range(0, 500).Select(i => Path.Combine(work, "absent-" + i + ".dll")).ToArray());
                var times = new System.Collections.Generic.List<double>();
                for (int i = 0; i < 15; i++)
                {
                    var timer = Stopwatch.StartNew();
                    Require(Result(Execute("return 1307;", "roslyn")).Value<int>() == 1307, "Wrong value");
                    times.Add(timer.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                Console.WriteLine("OBSERVATION: warm cache 500 missing paths median milliseconds=" + times[7]);
            }
            finally
            {
                field.SetValue(null, original);
            }
        });
        Check("roslyn: reference set performance", () =>
        {
            var field = typeof(ExecuteCode).GetField("_cachedAssemblyPaths", BindingFlags.Static | BindingFlags.NonPublic);
            var accessor = typeof(ExecuteCode).GetMethod("GetAssemblyPaths", BindingFlags.Static | BindingFlags.NonPublic);
            Result(Execute("return 388;", "roslyn"));
            Result(Execute("return 389;", "roslyn"));
            var original = (string[])accessor.Invoke(null, null);
            var extras = Directory
                .GetFiles(Path.GetDirectoryName(typeof(object).Assembly.Location), "System*.dll")
                .Where(path =>
                    !original.Any(previous => string.Equals(Path.GetFileName(path), Path.GetFileName(previous), StringComparison.OrdinalIgnoreCase))
                );
            var many = original.Concat(extras).ToArray();
            try
            {
                foreach (bool missing in new[] { false, true })
                {
                    var paths = missing ? many.Concat(new[] { Path.Combine(work, "never-present.dll") }).ToArray() : many;
                    field.SetValue(null, paths);
                    int start = missing ? 6100 : 5100;
                    Result(Execute("return " + (start - 1) + ";", "roslyn"));
                    var measure = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", BindingFlags.Static | BindingFlags.Public);
                    if (missing)
                    {
                        var warm = RoslynCompiler.RetryReferences(paths, System.Threading.CancellationToken.None);
                        long startBytes = (long)measure.Invoke(null, null);
                        var timer = Stopwatch.StartNew();
                        int reused = 0;
                        for (int probe = 0; probe < 200; probe++)
                            if (ReferenceEquals(warm, RoslynCompiler.RetryReferences(paths, System.Threading.CancellationToken.None)))
                                reused++;
                        timer.Stop();
                        long bytes = (long)measure.Invoke(null, null) - startBytes;
                        Console.WriteLine(
                            $"OBSERVATION: partial references={paths.Length} 200 probes reused={reused} time={timer.Elapsed.TotalMilliseconds:F2} ms allocation={bytes}"
                        );
                        Require(reused == 200, "Missing metadata forced redundant reference arrays.");
                    }
                    long before = (long)measure.Invoke(null, null);
                    var watch = Stopwatch.StartNew();
                    for (int i = 0; i < 20; i++)
                        Require(Result(Execute("return " + (start + i) + ";", "roslyn")).Value<int>() == start + i, "Wrong result");
                    watch.Stop();
                    long allocated = (long)measure.Invoke(null, null) - before;
                    Require(ReferenceEquals(paths, accessor.Invoke(null, null)), "Unexpected reference change");
                    Console.WriteLine(
                        $"OBSERVATION: references={paths.Length} missing={missing} 20 new snippets time={watch.Elapsed.TotalMilliseconds:F1} ms allocation={allocated}"
                    );
                }
            }
            finally
            {
                field.SetValue(null, original);
                RoslynCompiler.ResetCache();
            }
        });
        Check("invalid compiler rejected without execution/history", () =>
        {
            var response = Execute("return ++ExecuteCodeRegressionState.Executions;", "typo");
            Require(
                response is ErrorResponse && ExecuteCodeRegressionState.Executions == 0 && HistoryCount() == 0,
                Describe(response) + "; executions=" + ExecuteCodeRegressionState.Executions
            );
        });
        Check("unavailable Roslyn directs users to Dependencies", () =>
        {
            // The first path refresh after OnDomainReload resets the compiler's availability cache.
            AssemblyPaths();
            var available = typeof(RoslynCompiler).GetField("_isAvailable", BindingFlags.NonPublic | BindingFlags.Static);
            var previous = available.GetValue(null);
            try
            {
                available.SetValue(null, false);
                var response = Execute("return 1;", "roslyn") as ErrorResponse;
                Require(response != null && response.Error.Contains("Install Roslyn from the Dependencies tab"), "Missing Roslyn installation direction");
                Require(!response.Error.Contains("codedom"), "Unavailable Roslyn advertised an unsupported fallback");
            }
            finally
            {
                available.SetValue(null, previous);
            }
        });
        Console.WriteLine("RESULT: " + (cases - failures) + "/" + cases + " passed; failures=" + failures);
        return cases == 0 ? 2
            : failures == 0 ? 0
            : 1;
    }

    private static void AssemblyReload()
    {
        string type = "BeforeReload" + Guid.NewGuid().ToString("N");
        string before = CompileLateReference(type);
        string after = CompileLateReference("AfterReload" + Guid.NewGuid().ToString("N"));
        // Observe the resolver's generation without enumerating types in every loaded assembly.
        int initial = ResolverGeneration();
        Require(!AssemblyPaths().Contains(before), "Late reference already visible");
        Assembly.LoadFrom(before);
        Require(ResolverGeneration() > initial, "Resolver did not observe the new assembly");
        Require(AssemblyPaths().Contains(before), "Cached references did not refresh");

        UnityEditor.AssemblyReloadEvents.RaiseBefore();
        int compiler = AssemblyGeneration();
        int resolver = ResolverGeneration();
        Assembly.LoadFrom(after);
        Require(
            compiler == AssemblyGeneration() && resolver == ResolverGeneration(),
            $"Retired caches observed load: compiler {compiler}->{AssemblyGeneration()}, resolver {resolver}->{ResolverGeneration()}"
        );
        Require(!UnityEditor.AssemblyReloadEvents.HasSubscribers, "Reload event retained stale callbacks");
    }

    private static int ResolverGeneration() =>
        (int)typeof(UnityTypeResolver).GetField("assemblyGeneration", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

    private static string CompileLateReference(string type)
    {
        string path = Path.Combine(work, type + ".dll");
        using (var provider = new CSharpCodeProvider())
        {
            var compiled = provider.CompileAssemblyFromSource(
                new CompilerParameters { GenerateExecutable = false, OutputAssembly = path },
                "public static class " + type + " { public static int Value = 73; }"
            );
            var errors = compiled
                .Errors.Cast<CompilerError>()
                .Where(error =>
                    !error.IsWarning && !(string.IsNullOrEmpty(error.ErrorNumber) && string.IsNullOrWhiteSpace(error.ErrorText?.Replace("\uFEFF", "")))
                )
                .ToArray();
            Require(errors.Length == 0 && File.Exists(path), string.Join(";", errors.Select(error => error.ToString())));
        }
        return path;
    }

#if UNITY_7000_0_OR_NEWER
    private static void Unity7LateReference()
    {
        string type = "TrackedLateType" + Guid.NewGuid().ToString("N");
        string path = CompileLateReference(type);
        var inner = Assembly.LoadFrom(path);
        UnityEngine.Assemblies.CurrentAssemblies.Hidden.Add(inner);
        var wrapped = new SimulatedUnity7Assembly(inner, path);
        Require(
            wrapped.Location == "" && MCPForUnity.Runtime.Helpers.UnityAssembliesCompat.GetAssemblyPath(wrapped) == path,
            "Fixture path contract incorrect"
        );
        const string warm = "return Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString();";
        Result(Execute(warm, "roslyn"));
        string settled = Result(Execute(warm, "roslyn")).Value<string>();
        Require(Result(Execute(warm, "roslyn")).Value<string>() == settled, "Warm cache did not settle");
        var paths = AssemblyPaths();
        Require(!paths.Contains(path), "Hidden assembly entered warm references");
        var delayed = Path.Combine(work, "restore-" + type + ".dll");
        var incomplete = new SimulatedUnity7Assembly(inner, delayed);
        UnityEngine.Assemblies.CurrentAssemblies.Published.Add(incomplete);
        NotifyAssemblyLoaded(incomplete);
        var partial = AssemblyPaths();
        Require(!partial.Contains(delayed), "Absent reference was admitted");
        Require(ReferenceEquals(partial, AssemblyPaths()), "Unchanged incomplete reference set was rebuilt");
        var prior = Result(Execute(warm, "roslyn")).Value<string>();
        File.Copy(path, delayed);
        Require(AssemblyPaths().Contains(delayed), "Restored DLL not detected without a second load event");
        Require(Result(Execute(warm, "roslyn")).Value<string>() != prior, "Restoration reused the old snippet generation");
        UnityEngine.Assemblies.CurrentAssemblies.Published.Remove(incomplete);
        UnityEngine.Assemblies.CurrentAssemblies.Published.Add(wrapped);
        NotifyAssemblyLoaded(wrapped);
        Require(AssemblyPaths().Contains(path), "Tracked Unity path missing after late load notification");
        Require(Result(Execute("return " + type + ".Value;", "roslyn")).Value<int>() == 73, "Late reference did not compile/execute");
    }

    private static void Unity7FallbackResults()
    {
        const string firstSource = "return new { value = 21, module = Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString() };";
        const string secondSource = "return new { value = 22, module = Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString() };";
        var first = Result(Execute(firstSource, "roslyn"));
        var second = Result(Execute(secondSource, "roslyn"));
        Require(first["value"].Value<int>() == 21 && second["value"].Value<int>() == 22, "Distinct snippets returned " + first + " and " + second);
        Require(first["module"].Value<string>() != second["module"].Value<string>(), "Distinct snippets reused one module");
        int loads = UnityEngine.Assemblies.CurrentAssemblies.ByteLoads;
        var repeated = Result(Execute(firstSource, "roslyn"));
        Require(
            repeated["value"].Value<int>() == 21 && repeated["module"].Value<string>() == first["module"].Value<string>(),
            "Repeated snippet lost its original result/module"
        );
        Require(UnityEngine.Assemblies.CurrentAssemblies.ByteLoads == loads, "Repeated snippet called byte loader again");
    }

    private static void Unity7SnippetCache()
    {
        const string source = "return Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString();";
        Result(Execute(source, "roslyn"));
        string first = Result(Execute(source, "roslyn")).Value<string>();
        int before = UnityEngine.Assemblies.CurrentAssemblies.ByteLoads;
        Require(Result(Execute(source, "roslyn")).Value<string>() == first, "Identical snippet changed module");
        Require(UnityEngine.Assemblies.CurrentAssemblies.ByteLoads == before, "Identical snippet loaded another assembly");
        string distinct = Result(Execute(source + " // distinct source", "roslyn")).Value<string>();
        Require(distinct != first && UnityEngine.Assemblies.CurrentAssemblies.ByteLoads == before + 1, "Distinct source did not compile independently");
        Require(Result(Execute(source, "roslyn")).Value<string>() == first, "Snippet load invalidated prior compiled cache");
    }

    private static void Unity7ExcludedLoads()
    {
        Result(Execute("return 5;", "roslyn"));
        var paths = AssemblyPaths();
        int generation = AssemblyGeneration();
        var inner = Assembly.GetExecutingAssembly();
        var pathless = new SimulatedUnity7Assembly(inner, "");
        string dynamicPath = Path.Combine(work, "SimulatedDynamic.dll");
        File.Copy(inner.Location, dynamicPath, true);
        var dynamic = new SimulatedUnity7Assembly(inner, dynamicPath, true);
        UnityEngine.Assemblies.CurrentAssemblies.Published.Add(pathless);
        UnityEngine.Assemblies.CurrentAssemblies.Published.Add(dynamic);
        NotifyAssemblyLoaded(pathless);
        NotifyAssemblyLoaded(dynamic);
        Require(AssemblyGeneration() == generation && ReferenceEquals(AssemblyPaths(), paths), "Excluded load invalidated cache");
        typeof(ExecuteCode).GetMethod("OnDomainReload", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
        Require(!AssemblyPaths().Contains(dynamicPath), "Dynamic assembly path admitted as reference");
    }
#endif

    private static string[] AssemblyPaths() =>
        (string[])typeof(ExecuteCode).GetMethod("GetAssemblyPaths", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);

    private static int AssemblyGeneration() =>
        (int)typeof(ExecuteCode).GetField("_assemblyGeneration", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

#if UNITY_7000_0_OR_NEWER
    private static void NotifyAssemblyLoaded(Assembly assembly) =>
        typeof(ExecuteCode)
            .GetMethod("OnAssemblyLoaded", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { null, new AssemblyLoadEventArgs(assembly) });
#endif

    private static void ColdAuto()
    {
        Require(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Microsoft.CodeAnalysis"), "Roslyn already loaded before cold test");
        const string snippet =
            "return new { compiler = typeof(Microsoft.CodeAnalysis.Compilation).Assembly.GetName().Name, module = Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString() };";
        var first = Execute(snippet, "auto");
        Require(Data(first)["compiler"].Value<string>() == "roslyn", "Auto did not select installed Roslyn");
        Require(Result(first)["compiler"].Value<string>() == "Microsoft.CodeAnalysis", "Bootstrap reference unavailable");
        var settled = Result(Execute(snippet, "auto"));
        int before = SnippetAssemblies();
        var repeated = Result(Execute(snippet, "auto"));
        Require(
            settled["module"].Value<string>() == repeated["module"].Value<string>() && SnippetAssemblies() == before,
            "Cache did not stabilize after bootstrap"
        );
    }

    private static void Isolated(string mode, string childFilter)
    {
        var domain = AppDomain.CreateDomain("ExecuteCodeRegression_" + mode);
        try
        {
            Require(
                domain.ExecuteAssembly(Assembly.GetExecutingAssembly().Location, new[] { work, childFilter, mode }) == 0,
                "Isolated case failed; see child result above"
            );
        }
        finally
        {
            AppDomain.Unload(domain);
        }
    }

    private static void CompilerRecovery(bool firstFails)
    {
        Require(!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Microsoft.CodeAnalysis"), "Roslyn already loaded before recovery");
        var first = Execute(firstFails ? "int x = \"bad\"; return x;" : "return 7;", "roslyn");
        Require(firstFails ? first is ErrorResponse : first is SuccessResponse, "Unexpected first result: " + Describe(first));
        var second = Execute("return 42;", "codedom");
        Require(Result(second).Value<int>() == 42, "CodeDom recovery result incorrect");
    }

    private static void Components(JToken result, params string[] names)
    {
        Require(result is JObject, "Expected structured components, got " + result);
        for (int i = 0; i < names.Length; i++)
            Require(result[names[i]] != null && result[names[i]].Value<double>() == i + 1, "Wrong component " + names[i]);
    }

    private static int SnippetAssemblies() => AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetType("MCPDynamicCode", false) != null);

    private static object Execute(string code, string compiler) =>
        Command(
            new JObject
            {
                ["action"] = "execute",
                ["code"] = code,
                ["compiler"] = compiler,
            }
        );

    private static object Command(JObject parameters) => ExecuteCode.HandleCommand(parameters);

    private static JObject Data(object response)
    {
        Require(response is SuccessResponse, Describe(response));
        return JObject.FromObject(((SuccessResponse)response).Data);
    }

    private static JToken Result(object response)
    {
        var data = Data(response);
        Require(data["result"] != null, "Missing result");
        return data["result"];
    }

    private static int HistoryCount() => Data(Command(new JObject { ["action"] = "get_history" }))["total"].Value<int>();

    private static string Describe(object response) =>
        response is ErrorResponse error
            ? error.Error + " " + (error.Data == null ? "" : JObject.FromObject(error.Data).ToString(Newtonsoft.Json.Formatting.None))
            : response.GetType().Name;

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static void Check(string name, Action test)
    {
        if (!string.IsNullOrEmpty(filter) && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
            return;
        cases++;
        typeof(ExecuteCode).GetMethod("OnDomainReload", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
        Command(new JObject { ["action"] = "clear_history" });
        ExecuteCodeRegressionState.Executions = 0;
        try
        {
            test();
            Console.WriteLine("PASS: " + name);
        }
        catch (Exception error)
        {
            failures++;
            Console.WriteLine("FAIL: " + name + " -- " + error.Message);
        }
    }
}

// Narrow seams: no Editor process, logging, registry initialization or asset access is required.
namespace UnityEditor
{
    public sealed class InitializeOnLoadMethodAttribute : Attribute { }

    public static class AssemblyReloadEvents
    {
        public static event Action beforeAssemblyReload;
        public static bool HasSubscribers => beforeAssemblyReload != null;

        public static void RaiseBefore() => beforeAssemblyReload?.Invoke();
    }
}

namespace MCPForUnity.Editor.Tools
{
    public sealed class McpForUnityToolAttribute : Attribute
    {
        public McpForUnityToolAttribute(string name) { }

        public bool AutoRegister { get; set; }
        public bool RequiresExplicitConsent { get; set; }
        public string Group { get; set; }
    }
}

namespace MCPForUnity.Editor.Helpers
{
    public static class McpLog
    {
        public static void Warn(string text)
        {
            Console.WriteLine("WARN: " + text);
        }

        public static void Error(string text)
        {
            Console.WriteLine("ERROR: " + text);
        }
    }
}

namespace MCPForUnity.Editor.Services.Transport
{
    // The command model declares this type, but this direct-dispatch fixture never resumes a command.
    internal static class CommandResumeJournal
    {
        internal sealed class Ticket { }
    }
}
#if EDITMODE_COMPILE
namespace MCPForUnityTests.Editor
{
    public static class TestUtilities
    {
        public static JObject ToJObject(object value) => JObject.FromObject(value);
    }
}
#endif

#if UNITY_7000_0_OR_NEWER
// The simulation compiles Unity 7 sources against Mono without Unity.Scripting.dll.
namespace Unity.Scripting.LifecycleManagement
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
    public sealed class NoAutoStaticsCleanupAttribute : Attribute { }
}

// Managed simulation of the Unity 7 API surface, not Unity's native implementation.
internal sealed class SimulatedUnity7Assembly : Assembly
{
    private readonly Assembly inner;
    private readonly bool dynamic;

    public SimulatedUnity7Assembly(Assembly inner, string trackedPath, bool dynamic = false)
    {
        this.inner = inner;
        TrackedPath = trackedPath;
        this.dynamic = dynamic;
    }

    public string TrackedPath { get; }
    public override string Location => "";
    public override bool IsDynamic => dynamic;
    public override string FullName => inner.FullName;

    public override AssemblyName GetName() => inner.GetName();

    public override AssemblyName GetName(bool copiedName) => inner.GetName(copiedName);

    public override AssemblyName[] GetReferencedAssemblies() => inner.GetReferencedAssemblies();

    public override Type GetType(string name, bool throwOnError, bool ignoreCase) => inner.GetType(name, throwOnError, ignoreCase);
}

namespace UnityEngine.Assemblies
{
    public static class CurrentAssemblies
    {
        internal static readonly System.Collections.Generic.HashSet<Assembly> Hidden = new System.Collections.Generic.HashSet<Assembly>();
        internal static readonly System.Collections.Generic.List<Assembly> Published = new System.Collections.Generic.List<Assembly>();
        internal static int ByteLoads;

        public static System.Collections.Generic.IReadOnlyList<Assembly> GetLoadedAssemblies() =>
            AppDomain.CurrentDomain.GetAssemblies().Where(assembly => !Hidden.Contains(assembly)).Concat(Published).ToArray();

        public static Assembly LoadFromBytes(byte[] bytes)
        {
            ByteLoads++;
            // Unity 7 a7's active-context and fallback loaders return an already
            // loaded assembly with the same simple name. Read metadata without loading
            // these bytes first so the simulation preserves that observable behavior.
            string metadataPath = Path.Combine(Path.GetTempPath(), "unity7-byte-metadata-" + Guid.NewGuid().ToString("N") + ".dll");
            string name;
            try
            {
                File.WriteAllBytes(metadataPath, bytes);
                name = AssemblyName.GetAssemblyName(metadataPath).Name;
            }
            finally
            {
                File.Delete(metadataPath);
            }
            var existing = GetLoadedAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == name);
            return existing ?? Assembly.Load(bytes);
        }
    }
}

namespace UnityEngine
{
    public static class AssemblyExtension
    {
        public static string GetLoadedAssemblyPath(Assembly assembly) => assembly is SimulatedUnity7Assembly tracked ? tracked.TrackedPath : assembly.Location;
    }
}
#endif
