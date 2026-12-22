using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Runtime.Helpers;
using MCPForUnity.Runtime.Serialization;
using Microsoft.CSharp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MCPForUnity.Editor.Tools
{
    [McpForUnityTool("execute_code", AutoRegister = false, RequiresExplicitConsent = true, Group = "scripting_ext")]
    public static class ExecuteCode
    {
        private const int MaxCodeLength = 512 * 1024;
        private const int MaxHistoryCodeCharacters = 8 * 1024 * 1024;
        private const int MaxHistoryEntries = 50;
        private const int MaxHistoryCodePreview = 500;
        internal const int WrapperLineOffset = 11;
        private const string WrapperClassName = "MCPDynamicCode";
        private const string WrapperMethodName = "Execute";

        private const string ActionExecute = "execute";
        private const string ActionGetHistory = "get_history";
        private const string ActionClearHistory = "clear_history";
        private const string ActionReplay = "replay";

        private static readonly List<HistoryEntry> _history = new List<HistoryEntry>();
        private static int _historyCodeCharacters;
        private static string[] _cachedAssemblyPaths;
        private static string[] _cachedCodeDomAssemblyPaths;
        private static int _assemblyGeneration;
        private static int _cachedAssemblyGeneration = -1;

        static ExecuteCode()
        {
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
        }

        private static void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            // AssemblyLoad may run on another thread. Only publish a generation here;
            // mutate compilation caches on the command thread. In-memory snippets have
            // no reference path and must not invalidate their own compiled cache entry.
            try
            {
                if (!args.LoadedAssembly.IsDynamic && !string.IsNullOrEmpty(UnityAssembliesCompat.GetAssemblyPath(args.LoadedAssembly)))
                    Interlocked.Increment(ref _assemblyGeneration);
            }
            catch (NotSupportedException)
            {
                // Dynamic assemblies may not expose an assembly path.
            }
        }

        [UnityEditor.InitializeOnLoadMethod]
        private static void OnDomainReload()
        {
            _cachedAssemblyPaths = null;
            _cachedCodeDomAssemblyPaths = null;
            _cachedAssemblyGeneration = -1;
            RoslynCompiler.ResetCache();
        }

        private static readonly HashSet<string> _blockedPatterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.IO.File.Delete",
            "System.IO.Directory.Delete",
            "FileUtil.DeleteFileOrDirectory",
            "AssetDatabase.DeleteAsset",
            "AssetDatabase.MoveAssetToTrash",
            "EditorApplication.Exit",
            // Quit through the menu, the runtime or the process, which EditorApplication.Exit alone misses.
            "File/Exit",
            "File/Quit",
            "Unity/Quit",
            "File/New Project",
            "File/Open Project",
            "File/Open Recent Project",
            "EditorApplication.OpenProject",
            "Environment.Exit",
            "Environment.FailFast",
            "GetCurrentProcess().Kill",
            "Process.Start",
            "Process.Kill",
            "while(true)",
            "while (true)",
            "for(;;)",
            "for (;;)",
        };

        public static object HandleCommand(JObject @params)
        {
            if (@params == null)
                return new ErrorResponse("Parameters cannot be null.");

            var p = new ToolParams(@params);
            var actionResult = p.GetRequired("action");
            if (!actionResult.IsSuccess)
                return new ErrorResponse(actionResult.ErrorMessage);

            string action = actionResult.Value.ToLowerInvariant();

            switch (action)
            {
                case ActionExecute:
                    return HandleExecute(@params);
                case ActionGetHistory:
                    return HandleGetHistory(@params);
                case ActionClearHistory:
                    return HandleClearHistory();
                case ActionReplay:
                    return HandleReplay(@params);
                default:
                    return new ErrorResponse(
                        $"Unknown action: '{action}'. Valid actions: {ActionExecute}, {ActionGetHistory}, {ActionClearHistory}, {ActionReplay}"
                    );
            }
        }

        private static object HandleExecute(JObject @params)
        {
            if (@params["code"] != null && @params["code"].Type != JTokenType.String && @params["code"].Type != JTokenType.Null)
                return new ErrorResponse("Invalid parameter 'code': expected String.");
            string code = @params["code"]?.ToString();
            if (string.IsNullOrWhiteSpace(code))
                return new ErrorResponse("Required parameter 'code' is missing or empty.");

            if (code.Length > MaxCodeLength)
                return new ErrorResponse($"Code exceeds maximum length of {MaxCodeLength} characters.");

            if (!TryReadOptionalValue<bool>(@params, "safety_checks", out bool? requestedSafetyChecks, out ErrorResponse inputError))
                return inputError;
            bool safetyChecks = requestedSafetyChecks ?? true;
            var compilerToken = @params["compiler"];
            if (compilerToken != null && compilerToken.Type != JTokenType.Null && compilerToken.Type != JTokenType.String)
                return new ErrorResponse("Invalid parameter 'compiler': expected String.");
            string compiler = compilerToken == null || compilerToken.Type == JTokenType.Null ? "auto" : compilerToken.Value<string>().ToLowerInvariant();
            if (compiler != "auto" && compiler != "roslyn" && compiler != "codedom")
                return new ErrorResponse("Invalid compiler. Valid options: auto, roslyn, codedom.");

            if (safetyChecks)
            {
                var violation = CheckBlockedPatterns(code);
                if (violation != null)
                    return new ErrorResponse($"Blocked pattern detected: {violation}");
            }

            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = CompileAndExecute(code, compiler);

                AddToHistory(code, result, timer.Elapsed.TotalMilliseconds, safetyChecks, compiler);
                return result;
            }
            catch (Exception e)
            {
                McpLog.Error($"[ExecuteCode] Execution failed: {e}");
                var errorResult = new ErrorResponse($"Execution failed: {e.Message}");
                AddToHistory(code, errorResult, timer.Elapsed.TotalMilliseconds, safetyChecks, compiler);
                return errorResult;
            }
        }

        private static object HandleGetHistory(JObject @params)
        {
            if (!TryReadOptionalValue<int>(@params, "limit", out int? requestedLimit, out ErrorResponse inputError))
                return inputError;
            int limit = requestedLimit ?? 10;
            limit = Math.Clamp(limit, 1, MaxHistoryEntries);

            if (_history.Count == 0)
                return new SuccessResponse("No execution history.", new { total = 0, entries = new object[0] });

            var entries = _history.Skip(Math.Max(0, _history.Count - limit)).ToList();
            return new SuccessResponse(
                $"Returning {entries.Count} of {_history.Count} history entries.",
                new
                {
                    total = _history.Count,
                    entries = entries
                        .Select(
                            (e, i) =>
                                new
                                {
                                    index = _history.Count - entries.Count + i,
                                    codePreview = e.code.Length > MaxHistoryCodePreview ? e.code.Substring(0, MaxHistoryCodePreview) + "..." : e.code,
                                    e.success,
                                    e.resultPreview,
                                    e.elapsedMs,
                                    e.timestamp,
                                    e.safetyChecksEnabled,
                                    e.compiler,
                                }
                        )
                        .ToList(),
                }
            );
        }

        private static object HandleClearHistory()
        {
            int count = _history.Count;
            _history.Clear();
            _historyCodeCharacters = 0;
            return new SuccessResponse($"Cleared {count} history entries.");
        }

        private static object HandleReplay(JObject @params)
        {
            if (_history.Count == 0)
                return new ErrorResponse("No execution history to replay.");

            if (!TryReadOptionalValue<int>(@params, "index", out int? index, out ErrorResponse inputError))
                return inputError;
            if (index == null || index < 0 || index >= _history.Count)
                return new ErrorResponse($"Invalid history index. Valid range: 0-{_history.Count - 1}");

            var entry = _history[index.Value];
            var replayParams = JObject.FromObject(
                new
                {
                    action = ActionExecute,
                    code = entry.code,
                    safety_checks = entry.safetyChecksEnabled,
                    compiler = entry.compiler ?? "auto",
                }
            );
            return HandleExecute(replayParams);
        }

        private static bool TryReadOptionalValue<T>(JObject @params, string field, out T? value, out ErrorResponse error)
            where T : struct
        {
            value = null;
            error = null;
            var token = @params[field];
            if (token == null || token.Type == JTokenType.Null)
                return true;

            // JSON.NET rounds floating-point numbers to integers and converts numeric
            // zero to false. Neither is safe for replay indices or safety_checks.
            var expectedType = typeof(T) == typeof(int) ? JTokenType.Integer : JTokenType.Boolean;
            if (token.Type != expectedType && token.Type != JTokenType.String)
            {
                error = new ErrorResponse($"Invalid parameter '{field}': expected {typeof(T).Name}.");
                return false;
            }
            try
            {
                value = token.Value<T?>();
                return true;
            }
            catch (Exception e) when (e is FormatException || e is InvalidCastException || e is OverflowException || e is ArgumentException)
            {
                error = new ErrorResponse($"Invalid parameter '{field}': expected {typeof(T).Name}.");
                return false;
            }
        }

        // ──────────────────── Compilation ────────────────────

        private static object CompileAndExecute(string code, string compiler)
        {
            // Refresh before selecting a backend so a newly loaded Roslyn package can
            // recover a previous unavailable result. Initialization itself can load more
            // dependencies, so refresh the reference snapshot once more afterward.
            GetAssemblyPaths();
            string usedCompiler = compiler;
            if (compiler == "auto")
                usedCompiler = RoslynCompiler.IsAvailable ? "roslyn" : "codedom";
            else if (compiler == "roslyn" && !RoslynCompiler.IsAvailable)
                return new ErrorResponse("Roslyn (Microsoft.CodeAnalysis) is not available. Install it via NuGet or use compiler='codedom'.");

            string[] assemblyPaths = GetAssemblyPaths();
            string cacheKey = usedCompiler + "\n" + _cachedAssemblyGeneration;
            List<string> errors = null;
            var cache = DynamicCompilationCache.Shared;
            if (
                !cache.TryGetOrCompileSnippet(
                    cacheKey,
                    code,
                    () =>
                    {
                        string wrappedSource = WrapUserCode(code);
                        return usedCompiler == "roslyn"
                            ? RoslynCompiler.Compile(wrappedSource, assemblyPaths, out errors)
                            : CodeDomCompile(wrappedSource, assemblyPaths, out errors);
                    },
                    out Assembly compiled
                )
            )
                return new ErrorResponse(
                    "compilation_budget_exhausted",
                    new
                    {
                        loaded = cache.Count,
                        limit = cache.Limit,
                        hint = "Existing compiled snippets remain reusable. Save your work, then explicitly reload the scripting domain before compiling new code. Clearing history does not unload assemblies.",
                    }
                );

            if (compiled == null)
                return new ErrorResponse(
                    "Compilation failed",
                    new
                    {
                        errors,
                        compiler = usedCompiler,
                        hint = usedCompiler == "codedom"
                            ? "CodeDom uses the CSharpCodeProvider compiler available in this Unity installation; its language support may differ from Unity's script compiler. Rewrite unsupported syntax, or use compiler='roslyn' when Microsoft.CodeAnalysis is available. execute_code accepts a method body, not a complete script."
                            : "execute_code accepts a method body, not a complete script. Roslyn language support depends on the installed Microsoft.CodeAnalysis version.",
                    }
                );

            return InvokeCompiled(compiled, usedCompiler);
        }

        private static object InvokeCompiled(Assembly assembly, string compilerUsed)
        {
            var type = assembly.GetType(WrapperClassName);
            if (type == null)
                return new ErrorResponse("Internal error: failed to find compiled type.");

            var method = type.GetMethod(WrapperMethodName, BindingFlags.Public | BindingFlags.Static);
            if (method == null)
                return new ErrorResponse("Internal error: failed to find Execute method.");

            object result = null;
            Exception executionError = null;

            try
            {
                result = method.Invoke(null, null);
            }
            catch (TargetInvocationException tie)
            {
                executionError = tie.InnerException ?? tie;
            }
            catch (Exception e)
            {
                executionError = e;
            }

            if (executionError != null)
            {
                var detail = new JObject
                {
                    ["exceptionType"] = executionError.GetType().Name,
                    ["stackTrace"] = executionError.StackTrace,
                    ["compiler"] = compilerUsed,
                };
                // Reflection inside the snippet can introduce more wrappers.
                // Preserve the outer error for clients matching its type or code.
                Exception cause = executionError;
                for (int depth = 0; depth < 8 && cause is TargetInvocationException && cause.InnerException != null; depth++)
                    cause = cause.InnerException;
                if (cause != executionError)
                {
                    detail["innerExceptionType"] = cause.GetType().Name;
                    string message = cause.Message ?? "";
                    if (message.Length > 1024)
                        message = message.Substring(0, char.IsHighSurrogate(message[1023]) ? 1023 : 1024) + "…";
                    detail["innerMessage"] = message;
                }
                return new ErrorResponse($"Runtime error: {executionError.Message}", detail);
            }

            if (result != null)
            {
                try
                {
                    return new SuccessResponse("Code executed successfully.", new { result = SerializeResult(result), compiler = compilerUsed });
                }
                catch (Exception exception) when (exception is ResponseLimitException || exception is UnsupportedAwaitableResultException)
                {
                    return new ErrorResponse($"Result serialization failed: {exception.Message}", new { compiler = compilerUsed });
                }
            }

            return new SuccessResponse("Code executed successfully.", new { compiler = compilerUsed });
        }

        // ──────────────────── CodeDom compiler ────────────────────

        private static Assembly CodeDomCompile(string source, string[] assemblyPaths, out List<string> errors)
        {
            errors = new List<string>();

            // CodeDom needs the netstandard-aware filtered paths
            var filtered = FilterAssemblyPathsForCodeDom(assemblyPaths);

            // CSharpCodeProvider turns every ReferencedAssemblies entry into a literal /r:"..." flag
            // on the csc command line. Projects with ~100+ asmdefs blow past Windows' 32 KB
            // CreateProcess argument limit and fail with "The filename or extension is too long."
            // Route references through a response file (@responsefile is supported by both mcs and
            // Roslyn csc) so we pass exactly one short argument regardless of reference count.
            string responseFilePath = Path.Combine(Path.GetTempPath(), $"mcp-codedom-{Guid.NewGuid():N}.rsp");
            string referenceDirectory = null;
            var stagedReferences = new List<string>();

            try
            {
                using (var writer = new StreamWriter(responseFilePath, append: false, Encoding.UTF8))
                {
                    foreach (var path in filtered)
                    {
                        string compilerPath = path;
                        // Mono's Windows compiler reports valid DLLs beyond MAX_PATH as
                        // invalid metadata. Stage only those references, never their originals.
                        if (Path.DirectorySeparatorChar == '\\' && path.Length >= 260)
                        {
                            if (referenceDirectory == null)
                            {
                                referenceDirectory = Path.Combine(Path.GetTempPath(), $"mcp-codedom-refs-{Guid.NewGuid():N}");
                                Directory.CreateDirectory(referenceDirectory);
                            }
                            compilerPath = Path.Combine(referenceDirectory, stagedReferences.Count + ".dll");
                            stagedReferences.Add(compilerPath);
                            File.Copy(path, compilerPath);
                        }
                        writer.Write("/r:\"");
                        writer.Write(compilerPath);
                        writer.WriteLine("\"");
                    }
                }

                // Compile to a controlled DLL path instead of in-memory. mcs prints a stray BOM line on
                // stdout that Mono's CodeDom can't parse, so it fabricates a bogus error (no error number,
                // text is just the BOM) and refuses to surface the assembly — even though mcs exits 0 and
                // wrote the DLL. We skip that bogus error and Assembly.Load the produced DLL ourselves.
                string outputAssemblyPath = Path.Combine(Path.GetTempPath(), $"mcp-codedom-{Guid.NewGuid():N}.dll");
                using (var provider = new CSharpCodeProvider())
                {
                    var parameters = new CompilerParameters
                    {
                        GenerateInMemory = false,
                        OutputAssembly = outputAssemblyPath,
                        GenerateExecutable = false,
                        TreatWarningsAsErrors = false,
                        CompilerOptions = "@\"" + responseFilePath + "\"",
                    };

                    try
                    {
                        var results = provider.CompileAssemblyFromSource(parameters, source);

                        bool hasRealErrors = false;
                        foreach (CompilerError error in results.Errors)
                        {
                            if (error.IsWarning)
                                continue;

                            // The bogus BOM "error": no error number, text is just the BOM/whitespace.
                            string text = (error.ErrorText ?? "").Trim('\uFEFF', ' ', '\t', '\r', '\n');
                            if (string.IsNullOrEmpty(error.ErrorNumber) && string.IsNullOrEmpty(text))
                                continue;

                            hasRealErrors = true;
                            int userLine = Math.Max(1, error.Line - WrapperLineOffset);
                            errors.Add($"Line {userLine}: {error.ErrorText}");
                        }

                        if (hasRealErrors)
                            return null;

                        if (!File.Exists(outputAssemblyPath))
                        {
                            errors.Add("CodeDom reported success but produced no assembly.");
                            return null;
                        }

                        return UnityAssembliesCompat.LoadFromBytes(File.ReadAllBytes(outputAssemblyPath));
                    }
                    finally
                    {
                        try
                        {
                            if (File.Exists(outputAssemblyPath))
                                File.Delete(outputAssemblyPath);
                        }
                        catch { /* best effort cleanup */ }
                    }
                }
            }
            finally
            {
                foreach (string staged in stagedReferences)
                {
                    try
                    {
                        File.Delete(staged);
                    }
                    catch { /* best effort cleanup of this invocation's copies only */ }
                }
                if (referenceDirectory != null)
                {
                    try
                    {
                        Directory.Delete(referenceDirectory, false);
                    }
                    catch { /* never recursively delete unexpected contents */ }
                }
                try
                {
                    if (File.Exists(responseFilePath))
                        File.Delete(responseFilePath);
                }
                catch { /* best effort */ }
            }
        }

        // CSharpCodeProvider can't resolve type-forwarding, so when netstandard.dll is loaded
        // alongside mscorlib/System.Runtime/System.Collections, types like List<T> appear in
        // multiple assemblies causing "type defined multiple times" errors.
        private static readonly HashSet<string> _codedomDuplicateAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mscorlib",
            "System.Runtime",
            "System.Private.CoreLib",
            "System.Collections",
        };

        internal static string[] FilterAssemblyPathsForCodeDom(string[] allPaths)
        {
            var useCache = ReferenceEquals(allPaths, _cachedAssemblyPaths);
            if (useCache && _cachedCodeDomAssemblyPaths != null)
                return _cachedCodeDomAssemblyPaths;

            var hasNetstandard = allPaths.Any(p => string.Equals(Path.GetFileNameWithoutExtension(p), "netstandard", StringComparison.OrdinalIgnoreCase));

            var filtered = hasNetstandard
                ? allPaths.Where(p => !_codedomDuplicateAssemblies.Contains(Path.GetFileNameWithoutExtension(p))).ToArray()
                : allPaths;

            var result = DeduplicateAssemblyPathsForCodeDom(filtered);
            if (useCache)
                _cachedCodeDomAssemblyPaths = result;
            return result;
        }

        private static string[] DeduplicateAssemblyPathsForCodeDom(string[] paths)
        {
            var candidates = new List<CodeDomAssemblyCandidate>();
            var unresolvedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var path in paths)
            {
                try
                {
                    candidates.Add(new CodeDomAssemblyCandidate(path, AssemblyName.GetAssemblyName(path)));
                }
                catch
                {
                    unresolvedPaths.Add(path);
                }
            }

            var groups = candidates.GroupBy(candidate => candidate.AssemblyName.Name, StringComparer.OrdinalIgnoreCase).ToArray();

            if (groups.All(group => group.Count() == 1))
                return paths;

            var referenceCounts = GetLoadedAssemblyReferenceCounts();
            var selectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var group in groups)
            {
                var selected = group
                    .OrderByDescending(candidate => GetReferenceCount(referenceCounts, candidate.AssemblyName.FullName))
                    .ThenByDescending(candidate => candidate.AssemblyName.Version)
                    .ThenBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
                    .First();
                selectedPaths.Add(selected.Path);
            }

            return paths.Where(path => unresolvedPaths.Contains(path) || selectedPaths.Contains(path)).ToArray();
        }

        private static Dictionary<string, int> GetLoadedAssemblyReferenceCounts()
        {
            var referenceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var assembly in UnityAssembliesCompat.GetLoadedAssemblies())
            {
                if (assembly.IsDynamic)
                    continue;

                AssemblyName[] referencedAssemblies;
                try
                {
                    referencedAssemblies = assembly.GetReferencedAssemblies();
                }
                catch (NotSupportedException)
                {
                    continue;
                }

                foreach (var referencedAssembly in referencedAssemblies)
                {
                    var fullName = referencedAssembly.FullName;
                    referenceCounts.TryGetValue(fullName, out var count);
                    referenceCounts[fullName] = count + 1;
                }
            }

            return referenceCounts;
        }

        private static int GetReferenceCount(Dictionary<string, int> referenceCounts, string fullName)
        {
            return referenceCounts.TryGetValue(fullName, out var count) ? count : 0;
        }

        private sealed class CodeDomAssemblyCandidate
        {
            public CodeDomAssemblyCandidate(string path, AssemblyName assemblyName)
            {
                Path = path;
                AssemblyName = assemblyName;
            }

            public string Path { get; }
            public AssemblyName AssemblyName { get; }
        }

        // ──────────────────── Shared helpers ────────────────────

        private static string WrapUserCode(string code)
        {
            var sb = new StringBuilder();
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using System.Linq;");
            sb.AppendLine("using System.Reflection;");
            sb.AppendLine("using UnityEngine;");
            sb.AppendLine("using UnityEditor;");
            sb.AppendLine("using Object = UnityEngine.Object;");
            sb.AppendLine($"public static class {WrapperClassName}");
            sb.AppendLine("{");
            sb.AppendLine($"    public static object {WrapperMethodName}()");
            sb.AppendLine("    {");
            sb.AppendLine(code);
            sb.AppendLine("#pragma warning disable CS0162");
            sb.AppendLine("        return null;");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static string[] GetAssemblyPaths()
        {
            int generation = Volatile.Read(ref _assemblyGeneration);
            if (_cachedAssemblyPaths == null || _cachedAssemblyGeneration != generation)
            {
                _cachedCodeDomAssemblyPaths = null;
                RoslynCompiler.ResetCache();
                _cachedAssemblyPaths = ResolveAssemblyPaths();
                // A load during enumeration must remain visible to the next refresh.
                _cachedAssemblyGeneration = generation;
            }
            return _cachedAssemblyPaths;
        }

        private static string[] ResolveAssemblyPaths()
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var assembly in UnityAssembliesCompat.GetLoadedAssemblies())
            {
                try
                {
                    if (assembly.IsDynamic)
                        continue;
                    var location = UnityAssembliesCompat.GetAssemblyPath(assembly);
                    if (string.IsNullOrEmpty(location))
                        continue;
                    if (!File.Exists(location))
                        continue;
                    paths.Add(location);
                }
                catch (NotSupportedException)
                {
                    // Some assemblies don't expose an assembly path.
                }
            }

            var result = new string[paths.Count];
            paths.CopyTo(result);
            return result;
        }

        private static string CheckBlockedPatterns(string code)
        {
            foreach (var pattern in _blockedPatterns)
            {
                if (code.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0)
                    return $"Code contains blocked pattern: '{pattern}'. Disable safety checks with safety_checks=false if this is intentional.";
            }
            return null;
        }

        private static void AddToHistory(string code, object result, double elapsedMs, bool safetyChecks, string compiler = "auto")
        {
            string preview;
            if (result is SuccessResponse sr)
                preview = sr.Data == null ? sr.Message : CreateResultPreview(sr.Data);
            else if (result is ErrorResponse er)
                preview = er.Error;
            else
                preview = result?.GetType().Name ?? "null";

            if (preview != null && preview.Length > 200)
                preview = preview.Substring(0, 200) + "...";

            _history.Add(
                new HistoryEntry
                {
                    code = code,
                    success = result is SuccessResponse,
                    resultPreview = preview,
                    elapsedMs = Math.Round(elapsedMs, 1),
                    timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    safetyChecksEnabled = safetyChecks,
                    compiler = compiler,
                }
            );

            _historyCodeCharacters += code.Length;
            while (_history.Count > MaxHistoryEntries || _historyCodeCharacters > MaxHistoryCodeCharacters)
            {
                _historyCodeCharacters -= _history[0].code.Length;
                _history.RemoveAt(0);
            }
        }

        private static object SerializeResult(object result)
        {
            if (result == null)
                return null;

            var budget = new BoundedResponseJson.Budget();
            var awaitables = new AwaitableResultConverter();
            var serializer = CreateResultSerializer(awaitables);
            try
            {
                var frozen = BoundedResponseJson.Freeze(result, serializer, budget);
                awaitables.Check();
                return frozen;
            }
            catch
            {
                // Neither a nested OnError callback nor the compatibility string fallback
                // may turn a refusal into partial success or enumerate the result again.
                budget.Check();
                awaitables.Check();
                return BoundedResponseJson.Freeze(result.ToString(), budget: budget);
            }
        }

        private static JsonSerializer CreateResultSerializer(AwaitableResultConverter awaitables)
        {
            // Reuse the existing converters without modifying the shared serializer or
            // the project's JsonConvert.DefaultSettings. Computed Unity properties can
            // recurse, lose precision through ToString(), or invoke native Editor APIs.
            var serializer = JsonSerializer.Create();
            serializer.Converters.Add(awaitables);
            foreach (var converter in UnityJsonSerializer.Instance.Converters)
                serializer.Converters.Add(converter);
            serializer.Converters.Add(new Matrix4x4Converter());
            serializer.Converters.Add(new UnityMathematicsConverter());
            return serializer;
        }

        private sealed class UnsupportedAwaitableResultException : JsonSerializationException
        {
            internal UnsupportedAwaitableResultException()
                : base("Task and ValueTask results, including nested values, are not supported. Return a synchronous value.") { }
        }

        private sealed class AwaitableResultConverter : JsonConverter
        {
            private bool rejected;

            public override bool CanConvert(Type type) =>
                typeof(Task).IsAssignableFrom(type)
                || type.FullName == "System.Threading.Tasks.ValueTask"
                || (type.IsGenericType && type.GetGenericTypeDefinition().FullName == "System.Threading.Tasks.ValueTask`1");

            internal void Check()
            {
                if (rejected)
                    throw new UnsupportedAwaitableResultException();
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                rejected = true;
                Check();
            }

            public override bool CanRead => false;

            public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer) =>
                throw new NotSupportedException();
        }

        private static string CreateResultPreview(object data)
        {
            using var output = new ResultPreviewWriter();
            using var writer = new ResultPreviewJsonWriter(output) { AutoCompleteOnClose = false };
            try
            {
                JsonSerializer.Create().Serialize(writer, data);
                writer.Flush();
            }
            catch (Exception) when (output.Truncated)
            {
                // A preview is deliberately incomplete JSON; stop at its own small bound.
            }
            return output.Finish();
        }

        private sealed class ResultPreviewJsonWriter : JsonTextWriter
        {
            internal ResultPreviewJsonWriter(TextWriter output)
                : base(output) { }

            // Json.NET can buffer a string up to its last escaped character before
            // writing anything to the bounded sink. Clip first, including JToken writes.
            // One extra character guarantees the sink still observes truncation.
            private static string Prefix(string value) =>
                value != null && value.Length > ResultPreviewWriter.Limit + 1 ? value.Substring(0, ResultPreviewWriter.Limit + 1) : value;

            public override void WriteValue(string value) => base.WriteValue(Prefix(value));

            public override void WriteValue(Uri value) => WriteValue(value?.OriginalString);

            public override void WritePropertyName(string name) => base.WritePropertyName(Prefix(name));

            public override void WritePropertyName(string name, bool escape) => base.WritePropertyName(Prefix(name), escape);

            public override void WriteComment(string text) => base.WriteComment(Prefix(text));

            public override void WriteRaw(string json) => base.WriteRaw(Prefix(json));

            public override void WriteRawValue(string json) => base.WriteRawValue(Prefix(json));

            public override void WriteStartConstructor(string name) => base.WriteStartConstructor(Prefix(name));
        }

        private sealed class ResultPreviewWriter : TextWriter
        {
            internal const int Limit = 200;
            private readonly StringBuilder text = new StringBuilder(Limit);
            internal bool Truncated { get; private set; }
            public override Encoding Encoding => Encoding.UTF8;

            public override void Write(char value)
            {
                if (text.Length == Limit)
                    Stop();
                text.Append(value);
            }

            public override void Write(string value)
            {
                if (value == null)
                    return;
                int count = Math.Min(value.Length, Limit - text.Length);
                text.Append(value, 0, count);
                if (count < value.Length)
                    Stop();
            }

            public override void Write(char[] buffer, int index, int count)
            {
                int admitted = Math.Min(count, Limit - text.Length);
                text.Append(buffer, index, admitted);
                if (admitted < count)
                    Stop();
            }

            private void Stop()
            {
                Truncated = true;
                throw new IOException("Result preview complete.");
            }

            internal string Finish()
            {
                if (Truncated && text.Length > 0 && char.IsHighSurrogate(text[text.Length - 1]))
                    text.Length--;
                return text.ToString() + (Truncated ? "..." : "");
            }
        }

        private class HistoryEntry
        {
            public string code;
            public bool success;
            public string resultPreview;
            public double elapsedMs;
            public string timestamp;
            public bool safetyChecksEnabled;
            public string compiler;
        }
    }

    /// <summary>
    /// Roslyn compiler backend accessed entirely via reflection.
    /// No compile-time dependency on Microsoft.CodeAnalysis — works only if the package is installed.
    /// </summary>
    internal static class RoslynCompiler
    {
        private static bool? _isAvailable;
        private static Type _syntaxTreeType;
        private static Type _compilationType;
        private static Type _compilationOptionsType;
        private static Type _parseOptionsType;
        private static Type _metadataReferenceType;
        private static Type _outputKindEnum;
        private static Type _languageVersionEnum;
        private static MethodInfo _parseText;
        private static MethodInfo _createCompilation;
        private static MethodInfo _createFromFile;
        private static MethodInfo _emit;
        private static object _parseOptions;
        private static object _compilationOptions;
        private static string[] _cachedReferencePaths;
        private static Array _cachedReferences;

        public static bool IsAvailable
        {
            get
            {
                if (_isAvailable == null)
                    _isAvailable = Initialize();
                return _isAvailable.Value;
            }
        }

        public static void ResetCache()
        {
            _isAvailable = null;
            _cachedReferencePaths = null;
            _cachedReferences = null;
        }

        private static bool Initialize()
        {
            try
            {
                _syntaxTreeType = Type.GetType("Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree, Microsoft.CodeAnalysis.CSharp");
                _compilationType = Type.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilation, Microsoft.CodeAnalysis.CSharp");
                _compilationOptionsType = Type.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions, Microsoft.CodeAnalysis.CSharp");
                _parseOptionsType = Type.GetType("Microsoft.CodeAnalysis.CSharp.CSharpParseOptions, Microsoft.CodeAnalysis.CSharp");
                _metadataReferenceType = Type.GetType("Microsoft.CodeAnalysis.MetadataReference, Microsoft.CodeAnalysis");
                _outputKindEnum = Type.GetType("Microsoft.CodeAnalysis.OutputKind, Microsoft.CodeAnalysis");
                _languageVersionEnum = Type.GetType("Microsoft.CodeAnalysis.CSharp.LanguageVersion, Microsoft.CodeAnalysis.CSharp");

                if (
                    _syntaxTreeType == null
                    || _compilationType == null
                    || _compilationOptionsType == null
                    || _parseOptionsType == null
                    || _metadataReferenceType == null
                    || _outputKindEnum == null
                    || _languageVersionEnum == null
                )
                    return false;

                // CSharpSyntaxTree.ParseText(string, CSharpParseOptions, string, Encoding, CancellationToken)
                var syntaxTreeBase = Type.GetType("Microsoft.CodeAnalysis.SyntaxTree, Microsoft.CodeAnalysis");
                _parseText = _syntaxTreeType.GetMethod(
                    "ParseText",
                    new[] { typeof(string), _parseOptionsType, typeof(string), typeof(Encoding), typeof(System.Threading.CancellationToken) }
                );
                if (_parseText == null)
                    return false;

                // CSharpCompilation.Create(string, IEnumerable<SyntaxTree>, IEnumerable<MetadataReference>, CSharpCompilationOptions)
                var metadataRefBase = _metadataReferenceType;
                var syntaxTreeEnumerable = typeof(IEnumerable<>).MakeGenericType(syntaxTreeBase);
                var metadataRefEnumerable = typeof(IEnumerable<>).MakeGenericType(metadataRefBase);
                _createCompilation = _compilationType.GetMethod(
                    "Create",
                    new[] { typeof(string), syntaxTreeEnumerable, metadataRefEnumerable, _compilationOptionsType }
                );
                if (_createCompilation == null)
                    return false;

                // MetadataReference.CreateFromFile(string, MetadataReferenceProperties, DocumentationProvider)
                _createFromFile = _metadataReferenceType.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "CreateFromFile");
                if (_createFromFile == null)
                    return false;

                // Emit has no single-param overload; the simplest is
                // Emit(Stream, Stream, Stream, Stream, IEnumerable<ResourceDescription>, EmitOptions, CancellationToken)
                var compilationBase = Type.GetType("Microsoft.CodeAnalysis.Compilation, Microsoft.CodeAnalysis");
                if (compilationBase == null)
                    return false;
                _emit = compilationBase
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => m.Name == "Emit")
                    .OrderBy(m => m.GetParameters().Length)
                    .FirstOrDefault();
                if (_emit == null)
                    return false;

                // Build CSharpParseOptions — constructor has optional params, use reflection
                var latestValue = Enum.Parse(_languageVersionEnum, "Latest");
                var parseOptionsCtor = _parseOptionsType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)[0];
                var parseCtorParams = parseOptionsCtor.GetParameters();
                var parseArgs = new object[parseCtorParams.Length];
                for (int i = 0; i < parseCtorParams.Length; i++)
                {
                    if (parseCtorParams[i].Name == "languageVersion")
                        parseArgs[i] = latestValue;
                    else if (parseCtorParams[i].HasDefaultValue)
                        parseArgs[i] = parseCtorParams[i].DefaultValue;
                    else
                        parseArgs[i] = null;
                }
                _parseOptions = parseOptionsCtor.Invoke(parseArgs);

                // Build CSharpCompilationOptions — use the first constructor (has most defaults)
                var dllKind = Enum.Parse(_outputKindEnum, "DynamicallyLinkedLibrary");
                var compOptionsCtor = _compilationOptionsType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)[0];
                var compCtorParams = compOptionsCtor.GetParameters();
                var compArgs = new object[compCtorParams.Length];
                for (int i = 0; i < compCtorParams.Length; i++)
                {
                    if (compCtorParams[i].Name == "outputKind")
                        compArgs[i] = dllKind;
                    else if (compCtorParams[i].HasDefaultValue)
                        compArgs[i] = compCtorParams[i].DefaultValue;
                    else
                        compArgs[i] = null;
                }
                _compilationOptions = compOptionsCtor.Invoke(compArgs);

                return true;
            }
            catch (Exception e)
            {
                McpLog.Warn($"[ExecuteCode] Roslyn initialization failed: {e.Message}");
                return false;
            }
        }

        public static Assembly Compile(string source, string[] assemblyPaths, out List<string> errors)
        {
            errors = new List<string>();

            try
            {
                // Parse source
                var syntaxTree = _parseText.Invoke(null, new object[] { source, _parseOptions, null, null, default(System.Threading.CancellationToken) });

                var refs = GetMetadataReferences(assemblyPaths);

                // Build syntax tree array
                var syntaxTreeBase = Type.GetType("Microsoft.CodeAnalysis.SyntaxTree, Microsoft.CodeAnalysis");
                var treeArray = Array.CreateInstance(syntaxTreeBase, 1);
                treeArray.SetValue(syntaxTree, 0);

                // Create compilation
#if UNITY_7000_0_OR_NEWER
                // Unity 7's byte loader can reuse an already loaded assembly
                // by simple name. Distinct compilations need distinct identities; repeated
                // snippets still reuse their assembly through the compiled source cache.
                string assemblyName = "MCPDynamic_" + Guid.NewGuid().ToString("N");
#else
                const string assemblyName = "MCPDynamic";
#endif
                var compilation = _createCompilation.Invoke(null, new object[] { assemblyName, treeArray, refs, _compilationOptions });

                // Emit to memory
                using (var ms = new MemoryStream())
                {
                    // Build args for the Emit overload (fill non-stream params with defaults)
                    var emitParams = _emit.GetParameters();
                    var emitArgs = new object[emitParams.Length];
                    emitArgs[0] = ms; // peStream
                    for (int i = 1; i < emitParams.Length; i++)
                    {
                        if (emitParams[i].HasDefaultValue)
                            emitArgs[i] = emitParams[i].DefaultValue;
                        else
                            emitArgs[i] = null;
                    }
                    var emitResult = _emit.Invoke(compilation, emitArgs);

                    // Check emitResult.Success
                    var successProp = emitResult.GetType().GetProperty("Success");
                    bool success = (bool)successProp.GetValue(emitResult);

                    if (!success)
                    {
                        // Read emitResult.Diagnostics
                        var diagProp = emitResult.GetType().GetProperty("Diagnostics");
                        var diagnostics = (System.Collections.IEnumerable)diagProp.GetValue(emitResult);
                        var severityError = Enum.Parse(Type.GetType("Microsoft.CodeAnalysis.DiagnosticSeverity, Microsoft.CodeAnalysis"), "Error");

                        foreach (var diag in diagnostics)
                        {
                            var sevProp = diag.GetType().GetProperty("Severity");
                            var severity = sevProp.GetValue(diag);
                            if (!severity.Equals(severityError))
                                continue;

                            var locProp = diag.GetType().GetProperty("Location");
                            var loc = locProp.GetValue(diag);
                            var spanProp = loc.GetType().GetMethod("GetLineSpan");
                            var lineSpan = spanProp.Invoke(loc, null);
                            var startProp = lineSpan.GetType().GetProperty("StartLinePosition");
                            var startPos = startProp.GetValue(lineSpan);
                            var lineProp = startPos.GetType().GetProperty("Line");
                            int line = (int)lineProp.GetValue(startPos);

                            var msgProp = diag.GetType().GetMethod("GetMessage", new[] { typeof(System.Globalization.CultureInfo) });
                            string msg = (string)msgProp.Invoke(diag, new object[] { null });

                            int userLine = Math.Max(1, line + 1 - ExecuteCode.WrapperLineOffset);
                            errors.Add($"Line {userLine}: {msg}");
                        }
                        return null;
                    }

                    ms.Seek(0, SeekOrigin.Begin);
                    return UnityAssembliesCompat.LoadFromBytes(ms.ToArray());
                }
            }
            catch (Exception e)
            {
                // Walk to the deepest cause: TargetInvocationException (and friends) wrap the real
                // failure inside .InnerException, and reporting only e.Message hides everything
                // useful (e.g. a missing transitive dep manifests as the generic "Exception has been
                // thrown by the target of an invocation.").
                Exception root = e;
                while (root.InnerException != null)
                    root = root.InnerException;
                errors.Add($"Roslyn compilation error: {root.GetType().Name}: {root.Message}");
                return null;
            }
        }

        private static Array GetMetadataReferences(string[] assemblyPaths)
        {
            // ExecuteCode keeps this path array stable until the loaded reference set
            // changes. Roslyn references are reusable across distinct compilations.
            if (ReferenceEquals(assemblyPaths, _cachedReferencePaths))
                return _cachedReferences;

            var references = new List<object>(assemblyPaths.Length);
            var parameters = _createFromFile.GetParameters();
            var args = new object[parameters.Length];
            for (int i = 1; i < parameters.Length; i++)
                args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;

            bool allReferencesLoaded = true;
            foreach (var path in assemblyPaths)
            {
                try
                {
                    args[0] = path;
                    references.Add(_createFromFile.Invoke(null, args));
                }
                catch
                {
                    // Preserve the existing skip behavior, but retry failed metadata
                    // on the next compilation instead of caching an incomplete set.
                    allReferencesLoaded = false;
                }
            }

            var result = Array.CreateInstance(_metadataReferenceType, references.Count);
            for (int i = 0; i < references.Count; i++)
                result.SetValue(references[i], i);

            if (allReferencesLoaded)
            {
                _cachedReferencePaths = assemblyPaths;
                _cachedReferences = result;
            }
            return result;
        }
    }
}
