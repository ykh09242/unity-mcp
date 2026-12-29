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
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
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
        private const string RoslynInstallHint = "Install Roslyn from the Dependencies tab in the MCP for Unity window.";

        private const string ActionExecute = "execute";
        private const string ActionGetHistory = "get_history";
        private const string ActionClearHistory = "clear_history";
        private const string ActionReplay = "replay";

        private static readonly List<HistoryEntry> _history = new List<HistoryEntry>();
        private static int _historyCodeCharacters;
        private static string[] _cachedAssemblyPaths;
        private static string[] _missingAssemblyPaths = Array.Empty<string>();
        private static string[] _cachedCodeDomAssemblyPaths;
        private static int _assemblyGeneration;
        private static int _cachedAssemblyGeneration = -1;

        static ExecuteCode()
        {
            // CoreCLR keeps the AppDomain alive across Editor code reloads.
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += BeforeAssemblyReload;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
        }

        private static void BeforeAssemblyReload()
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= BeforeAssemblyReload;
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
            _missingAssemblyPaths = Array.Empty<string>();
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

        // Direct in-process callers have a synchronous API. The command registry
        // selects the cancellable overload, including when composing a batch.
        public static object HandleCommand(JObject @params) => Dispatch(@params, null);

#if UNITY_EDITOR
        public static Task<object> HandleCommand(JObject @params, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            object result = Dispatch(@params, cancellationToken);
            return result as Task<object> ?? Task.FromResult(result);
        }
#endif

        private static bool _compilingSnippet = false;

        private static object Dispatch(JObject @params, CancellationToken? cancellationToken)
        {
            if (@params == null)
                return new ErrorResponse("Parameters cannot be null.");

            var p = new ToolParams(@params);
            var actionResult = p.GetRequired("action");
            if (!actionResult.IsSuccess)
                return new ErrorResponse(actionResult.ErrorMessage);

            string action = actionResult.Value.ToLowerInvariant();

            if (action != ActionReplay && p.RefuseIgnored(action, "history_id", "index") is ErrorResponse selector)
                return selector;
            if (action != ActionExecute && p.RefuseIgnored(action, "code", "safety_checks", "compiler") is ErrorResponse execution)
                return execution;
            if (action != ActionGetHistory && p.RefuseIgnored(action, "limit") is ErrorResponse limit)
                return limit;

            // Transport commands already have an exclusive lease. A direct call
            // during a yield must not reset the worker's compiler or clear history.
            if (_compilingSnippet && action != ActionGetHistory)
                return new ErrorResponse("A snippet is being compiled. Wait for its result.");

            switch (action)
            {
                case ActionExecute:
                    return HandleExecute(@params, cancellationToken);
                case ActionGetHistory:
                    return HandleGetHistory(@params);
                case ActionClearHistory:
                    return HandleClearHistory();
                case ActionReplay:
                    return HandleReplay(@params, cancellationToken);
                default:
                    return new ErrorResponse(
                        $"Unknown action: '{action}'. Valid actions: {ActionExecute}, {ActionGetHistory}, {ActionClearHistory}, {ActionReplay}"
                    );
            }
        }

        private static object HandleExecute(JObject @params, CancellationToken? cancellationToken)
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

            return new Execution(code, compiler, safetyChecks).Start(cancellationToken);
        }

        private static object HandleGetHistory(JObject @params)
        {
            if (!TryReadOptionalValue<int>(@params, "limit", out int? requestedLimit, out ErrorResponse inputError))
                return inputError;
            int limit = requestedLimit ?? 10;
            limit = Math.Clamp(limit, 1, MaxHistoryEntries);

            if (_history.Count == 0)
                return SuccessResponse.FromFrozenData("No execution history.", new { total = 0, entries = new object[0] });

            var entries = _history.Skip(Math.Max(0, _history.Count - limit)).ToList();
            return SuccessResponse.FromFrozenData(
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
                                    history_id = e.historyId,
                                    codePreview = Preview(e.code, MaxHistoryCodePreview),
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

        private static object HandleReplay(JObject @params, CancellationToken? cancellationToken)
        {
            if (_history.Count == 0)
                return new ErrorResponse("No execution history to replay.");

            HistoryEntry entry;
            var identifier = @params["history_id"];
            if (identifier != null && identifier.Type != JTokenType.Null)
            {
                if (@params["index"] != null && @params["index"].Type != JTokenType.Null)
                    return new ErrorResponse("Use either history_id or index for replay.");
                if (identifier.Type != JTokenType.String || !Guid.TryParseExact((string)identifier, "N", out _))
                    return new ErrorResponse("Invalid history_id.");
                entry = _history.FirstOrDefault(item => item.historyId == (string)identifier);
                if (entry == null)
                    return new ErrorResponse("History entry no longer available. Read get_history before retrying.");
            }
            else
            {
                if (!TryReadOptionalValue<int>(@params, "index", out int? index, out ErrorResponse inputError))
                    return inputError;
                if (index == null || index < 0 || index >= _history.Count)
                    return new ErrorResponse($"Invalid history index. Valid range: 0-{_history.Count - 1}");
                entry = _history[index.Value];
            }
            var replayParams = JObject.FromObject(
                new
                {
                    action = ActionExecute,
                    code = entry.code,
                    safety_checks = entry.safetyChecksEnabled,
                    compiler = entry.compiler ?? "auto",
                }
            );
            return HandleExecute(replayParams, cancellationToken);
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

        private sealed class Execution
        {
            private readonly string code;
            private readonly string compiler;
            private readonly bool safetyChecks;
            private readonly System.Diagnostics.Stopwatch timer = System.Diagnostics.Stopwatch.StartNew();
            private readonly DynamicCompilationCache cache = DynamicCompilationCache.Shared;
            private string usedCompiler;
            private DynamicCompilationCache.Snippet snippet;
            private string[] paths;
            private int pathGeneration;
            private Assembly partialHit;
            private Assembly validatedHit;
            private CancellationToken executionToken;
            private bool invoked;
#if UNITY_EDITOR
            private readonly TransportCommandDispatcher.HandlerGuard guard = TransportCommandDispatcher.CurrentGuard;
            private bool Interrupted => guard?.Interrupted == true;
#else
            private bool Interrupted => false;
#endif

            private void CheckExecution(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
#if UNITY_EDITOR
                guard?.ThrowIfInterrupted();
#endif
            }

            private string[] codeDomPaths;
            private bool codeDomSelectionComplete;
            private Assembly[] loadedAssemblies;
            private List<string> errors;

            internal Execution(string code, string compiler, bool safetyChecks)
            {
                this.code = code;
                this.compiler = compiler;
                this.safetyChecks = safetyChecks;
            }

            internal object Start(CancellationToken? cancellationToken)
            {
#if UNITY_EDITOR
                // A warm hit is normally synchronous. Only a known missing DLL
                // requires filesystem work before the cache can be trusted.
                var missing = _missingAssemblyPaths;
                int generation = _cachedAssemblyGeneration;
                if (cancellationToken.HasValue && generation == Volatile.Read(ref _assemblyGeneration) && missing.Length != 0)
                {
                    return RunWorkerAsync(
                        cancellationToken.Value,
                        token => AnyRestored(missing, token),
                        restored =>
                        {
                            if (restored && ReferenceEquals(missing, _missingAssemblyPaths))
                                Interlocked.CompareExchange(ref _assemblyGeneration, unchecked(generation + 1), generation);
                            return StartCore(cancellationToken, ReferenceEquals(missing, _missingAssemblyPaths));
                        }
                    );
                }
#endif
                return StartCore(cancellationToken, false);
            }

            private object StartCore(CancellationToken? cancellationToken, bool probed)
            {
                executionToken = cancellationToken.GetValueOrDefault();
                try
                {
                    // Discovery can load compiler dependencies. Repeat path resolution
                    // only if an assembly actually loaded during discovery.
                    paths = probed ? RefreshAssemblyPaths() : GetAssemblyPaths();
                    usedCompiler = compiler;
                    if (compiler == "auto")
                        usedCompiler = RoslynCompiler.IsAvailable ? "roslyn" : "codedom";
                    else if (compiler == "roslyn" && !RoslynCompiler.IsAvailable)
                        return Record(new ErrorResponse("Roslyn (Microsoft.CodeAnalysis) is not available. " + RoslynInstallHint));

                    if (_cachedAssemblyGeneration != Volatile.Read(ref _assemblyGeneration))
                        paths = GetAssemblyPaths();
                    pathGeneration = _cachedAssemblyGeneration;
                    snippet = CurrentSnippet();
                    // A null compiler result reserves nothing. Check capacity again
                    // at load time without holding the shared lock across a yield.
                    if (!cache.TryGetOrCompileSnippet(ref snippet, () => null, out var hit))
                        return Record(BudgetExceeded());
                    CheckExecution(cancellationToken.GetValueOrDefault());
                    if (hit != null)
                    {
                        if (usedCompiler != "roslyn" || !RoslynCompiler.HasIncompleteReferences(paths))
                            return Record(InvokeCompiled(hit, usedCompiler, cancellationToken.GetValueOrDefault()));
                        partialHit = hit;
                    }

                    if (usedCompiler == "codedom")
                    {
                        codeDomPaths = _cachedCodeDomAssemblyPaths;
                        // The Unity assembly API stays on the command thread. The
                        // worker can inspect files and managed reference metadata.
                        if (codeDomPaths == null)
                            loadedAssemblies = UnityAssembliesCompat.GetLoadedAssemblies();
                    }
#if UNITY_EDITOR
                    if (cancellationToken.HasValue)
                        return RunWorkerAsync(cancellationToken.Value, Emit, image => Record(LoadAndExecute(image, cancellationToken.Value)));
#endif
                    return Record(LoadAndExecute(Emit(), CancellationToken.None));
                }
                catch (OperationCanceledException) when (cancellationToken?.IsCancellationRequested == true || Interrupted)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    return Failed(exception);
                }
            }

            private DynamicCompilationCache.Snippet CurrentSnippet()
            {
                string environment = usedCompiler + "\n" + pathGeneration;
                if (usedCompiler == "roslyn" && RoslynCompiler.HasIncompleteReferences(paths))
                    environment += "\npartial:" + RoslynCompiler.PartialRevision;
                return new DynamicCompilationCache.Snippet(environment, code);
            }

            // Only source-to-bytes work belongs on the worker. Assembly discovery,
            // loading, the snippet itself, serialization and history all stay on Unity.
            private byte[] Emit(CancellationToken token = default)
            {
                if (usedCompiler == "roslyn")
                {
                    int priorRevision = RoslynCompiler.HasIncompleteReferences(paths) ? RoslynCompiler.PartialRevision : 0;
                    Array prepared = null;
                    if (partialHit != null)
                    {
                        // A transient metadata failure can change overload resolution even
                        // when the path exists and no AssemblyLoad notification is raised.
                        int revision = RoslynCompiler.PartialRevision;
                        prepared = RoslynCompiler.RetryReferences(paths, token);
                        if (RoslynCompiler.HasIncompleteReferences(paths) && revision == RoslynCompiler.PartialRevision)
                        {
                            validatedHit = partialHit;
                            return null;
                        }
                    }
                    var bytes = RoslynCompiler.Emit(WrapUserCode(code), paths, token, out errors, prepared);
                    int currentRevision = RoslynCompiler.HasIncompleteReferences(paths) ? RoslynCompiler.PartialRevision : 0;
                    if (bytes != null && priorRevision != currentRevision)
                        snippet = CurrentSnippet();
                    return bytes;
                }
                string source = WrapUserCode(code);
                codeDomPaths ??= PrepareCodeDomPaths(paths, loadedAssemblies, token, out codeDomSelectionComplete);
                byte[] image = null;
                try
                {
                    image = CodeDomEmit(source, codeDomPaths, token, out errors);
                    return image;
                }
                catch (PlatformNotSupportedException error)
                {
                    throw new PlatformNotSupportedException(
                        $"CodeDom is unavailable on this runtime. Use compiler='roslyn'. {RoslynInstallHint} {error.Message}",
                        error
                    );
                }
                finally
                {
                    // Removal is not an AssemblyLoad event. Retire a stale /r list
                    // after a failed emit. Never retry a user command automatically.
                    if (image == null && codeDomPaths.Any(p => !File.Exists(p)))
                        Interlocked.CompareExchange(ref _assemblyGeneration, unchecked(pathGeneration + 1), pathGeneration);
                }
            }

#if UNITY_EDITOR
            private async Task<object> RunWorkerAsync<T>(CancellationToken cancellationToken, Func<CancellationToken, T> work, Func<T, object> finish)
            {
                // A round-trip with domain reload disabled can end in the same mode.
                bool modeChanged = false;
                void Changed(UnityEditor.PlayModeStateChange state) => modeChanged = true;
                UnityEditor.EditorApplication.playModeStateChanged += Changed;
                _compilingSnippet = true;
                T value = default;
                Exception failure = null;
                try
                {
                    value = await Task.Run(() => work(cancellationToken), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                // Always settle on the main thread, even after cancellation. The
                // command owns its lease until the worker and any file cleanup exit.
                object result = await TransportCommandDispatcher
                    .RunOnMainThreadAsync<object>(
                        () =>
                        {
                            _compilingSnippet = false;
                            UnityEditor.EditorApplication.playModeStateChanged -= Changed;
                            CheckExecution(cancellationToken);
                            CommandRegistry.RequireAvailable("execute_code");
                            if (modeChanged)
                                return new ErrorResponse("Play mode changed during compilation. Code was not executed.");
                            if (NativeOperationBarriers.TryGetBlocker("execute_code", null, out var blocker))
                                return new ErrorResponse($"Editor state changed during compilation ({blocker.Reason}). Code was not executed.");
                            if (failure != null)
                                return Failed(failure);
                            try
                            {
                                return finish(value);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || Interrupted)
                            {
                                throw;
                            }
                            catch (Exception exception)
                            {
                                return Failed(exception);
                            }
                        },
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
                // A recovered reference can turn a cache hit into a new compilation.
                return result is Task<object> pending ? await pending.ConfigureAwait(false) : result;
            }
#endif

            private object Record(object result)
            {
                // Path discovery, compiler probing and cache admission can
                // outlast the command even when they return a diagnostic.
                // Once user code ran, retain its outcome for safe recovery.
                if (!invoked)
                    CheckExecution(executionToken);
                AddToHistory(code, result, timer.Elapsed.TotalMilliseconds, safetyChecks, compiler);
                return result;
            }

            private object Failed(Exception exception)
            {
                McpLog.Error($"[ExecuteCode] Execution failed: {exception}");
                return Record(new ErrorResponse($"Execution failed: {exception.Message}"));
            }

            private object BudgetExceeded()
            {
                return ErrorResponse.FromFrozenData(
                    "compilation_budget_exhausted",
                    new
                    {
                        loaded = cache.Count,
                        limit = cache.Limit,
                        hint = "Existing compiled snippets remain reusable. Save your work, then explicitly reload the scripting domain before compiling new code. Clearing history does not unload assemblies.",
                    }
                );
            }

            private object LoadAndExecute(byte[] image, CancellationToken cancellationToken)
            {
                if (validatedHit != null)
                {
                    return InvokeCompiled(validatedHit, usedCompiler, cancellationToken);
                }
                if (codeDomSelectionComplete && ReferenceEquals(paths, _cachedAssemblyPaths))
                    _cachedCodeDomAssemblyPaths = codeDomPaths;
                if (image == null)
                    return ErrorResponse.FromFrozenData(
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

                CheckExecution(cancellationToken);
                Assembly Load()
                {
                    // Key hashing and a competing cache owner can delay this callback.
                    CheckExecution(cancellationToken);
                    return UnityAssembliesCompat.LoadFromBytes(image);
                }
                if (!cache.TryGetOrCompileSnippet(ref snippet, Load, out var compiled))
                    return BudgetExceeded();
                return InvokeCompiled(compiled, usedCompiler, cancellationToken);
            }

            private object InvokeCompiled(Assembly assembly, string compilerUsed, CancellationToken token)
            {
                var type = assembly.GetType(WrapperClassName);
                if (type == null)
                    return new ErrorResponse("Internal error: failed to find compiled type.");

                var method = type.GetMethod(WrapperMethodName, BindingFlags.Public | BindingFlags.Static);
                if (method == null)
                    return new ErrorResponse("Internal error: failed to find Execute method.");

                object result = null;
                Exception executionError = null;
                CheckExecution(token);

                try
                {
                    invoked = true;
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
                    return ErrorResponse.FromFrozenData($"Runtime error: {executionError.Message}", detail);
                }

                if (result != null)
                {
                    try
                    {
                        return SuccessResponse.FromFrozenData("Code executed successfully.", new { result = SerializeResult(result), compiler = compilerUsed });
                    }
                    catch (Exception exception)
                        when (exception is ResponseLimitException
                            || exception is InvalidResponseJsonException
                            || exception is UnsupportedAwaitableResultException
                        )
                    {
                        return ErrorResponse.FromFrozenData($"Result serialization failed: {exception.Message}", new { compiler = compilerUsed });
                    }
                }

                return SuccessResponse.FromFrozenData("Code executed successfully.", new { compiler = compilerUsed });
            }
        }

        // ──────────────────── CodeDom compiler ────────────────────

        private static byte[] CodeDomEmit(string source, string[] filtered, CancellationToken token, out List<string> errors)
        {
            errors = new List<string>();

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
                        token.ThrowIfCancellationRequested();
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
                        token.ThrowIfCancellationRequested();
                        var results = provider.CompileAssemblyFromSource(parameters, source);
                        token.ThrowIfCancellationRequested();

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

                        return File.ReadAllBytes(outputAssemblyPath);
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

            var result = PrepareCodeDomPaths(allPaths, null, CancellationToken.None, out var complete);
            if (useCache && complete)
                _cachedCodeDomAssemblyPaths = result;
            return result;
        }

        private static string[] PrepareCodeDomPaths(string[] allPaths, Assembly[] assemblies, CancellationToken token, out bool complete)
        {
            token.ThrowIfCancellationRequested();
            var hasNetstandard = allPaths.Any(p => string.Equals(Path.GetFileNameWithoutExtension(p), "netstandard", StringComparison.OrdinalIgnoreCase));

            var filtered = hasNetstandard
                ? allPaths.Where(p => !_codedomDuplicateAssemblies.Contains(Path.GetFileNameWithoutExtension(p))).ToArray()
                : allPaths;

            var candidates = new List<CodeDomAssemblyCandidate>();
            var unresolvedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var path in filtered)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    candidates.Add(new CodeDomAssemblyCandidate(path, AssemblyName.GetAssemblyName(path)));
                }
                catch
                {
                    unresolvedPaths.Add(path);
                }
            }

            // A DLL can exist but still be mid-write. Pass it through for the
            // current compile and retry version selection on the next miss.
            complete = unresolvedPaths.Count == 0;
            var groups = candidates.GroupBy(candidate => candidate.AssemblyName.Name, StringComparer.OrdinalIgnoreCase).ToArray();

            if (groups.All(group => group.Count() == 1))
                return filtered;

            var referenceCounts = GetLoadedAssemblyReferenceCounts(assemblies ?? UnityAssembliesCompat.GetLoadedAssemblies(), token);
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

            return filtered.Where(path => unresolvedPaths.Contains(path) || selectedPaths.Contains(path)).ToArray();
        }

        private static Dictionary<string, int> GetLoadedAssemblyReferenceCounts(Assembly[] assemblies, CancellationToken token)
        {
            var referenceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var assembly in assemblies)
            {
                token.ThrowIfCancellationRequested();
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

        private static bool AnyRestored(string[] missing, CancellationToken token)
        {
            foreach (string path in missing)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(path))
                    return true;
            }
            return false;
        }

        private static string[] GetAssemblyPaths()
        {
            // A restored file need not produce an AssemblyLoad event.
            if (Volatile.Read(ref _assemblyGeneration) == _cachedAssemblyGeneration && AnyRestored(_missingAssemblyPaths, CancellationToken.None))
                Interlocked.Increment(ref _assemblyGeneration);
            return RefreshAssemblyPaths();
        }

        private static string[] RefreshAssemblyPaths()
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
            var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
                    {
                        missing.Add(location);
                        continue;
                    }
                    paths.Add(location);
                }
                catch (NotSupportedException)
                {
                    // Some assemblies don't expose an assembly path.
                }
            }

            _missingAssemblyPaths = missing.Count == 0 ? Array.Empty<string>() : missing.ToArray();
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

        private static string Preview(string value, int limit) =>
            value != null && value.Length > limit ? value.Substring(0, char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit) + "..." : value;

        private static void AddToHistory(string code, object result, double elapsedMs, bool safetyChecks, string compiler = "auto")
        {
            string preview;
            if (result is SuccessResponse sr)
                preview = sr.Data == null ? sr.Message : CreateResultPreview(sr.Data);
            else if (result is ErrorResponse er)
                preview = er.Error;
            else
                preview = result?.GetType().Name ?? "null";

            preview = Preview(preview, 200);

            _history.Add(
                new HistoryEntry
                {
                    historyId = Guid.NewGuid().ToString("N"),
                    code = code,
                    success = result is SuccessResponse,
                    resultPreview = preview,
                    elapsedMs = Math.Round(elapsedMs, 1),
                    timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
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

            var budget = new BoundedResponseJson.Budget { ProtectDecimalPrecision = true };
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
            public string historyId;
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
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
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
        private static object[] _partialReferences;
        internal static int PartialRevision { get; private set; }

        internal static bool HasIncompleteReferences(string[] paths) => ReferenceEquals(paths, _cachedReferencePaths) && _partialReferences != null;

        internal static Array RetryReferences(string[] paths, CancellationToken token) => GetMetadataReferences(paths, token);

#if !UNITY_7000_0_OR_NEWER
        private static MethodInfo _addSyntaxTrees;
        private static object _emptyCompilation;
#endif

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
            _partialReferences = null;
#if !UNITY_7000_0_OR_NEWER
            _emptyCompilation = null;
#endif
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
#if !UNITY_7000_0_OR_NEWER
                _addSyntaxTrees = compilationBase.GetMethod("AddSyntaxTrees", new[] { syntaxTreeEnumerable });
#endif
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

        public static byte[] Emit(string source, string[] assemblyPaths, CancellationToken token, out List<string> errors, Array prepared = null)
        {
            errors = new List<string>();

            try
            {
                // Parse source
                token.ThrowIfCancellationRequested();
                var syntaxTree = _parseText.Invoke(null, new object[] { source, _parseOptions, null, null, token });

                var refs = prepared ?? GetMetadataReferences(assemblyPaths, token);
                token.ThrowIfCancellationRequested();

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
                object compilation;
#if !UNITY_7000_0_OR_NEWER
                // Keep no user syntax trees. A derived compilation can share bound
                // references only while the reference set and assembly name are stable.
                if (_addSyntaxTrees != null && ReferenceEquals(refs, _cachedReferences))
                {
                    _emptyCompilation ??= _createCompilation.Invoke(null, new object[] { assemblyName, null, refs, _compilationOptions });
                    compilation = _addSyntaxTrees.Invoke(_emptyCompilation, new object[] { treeArray });
                }
                else
#endif
                    compilation = _createCompilation.Invoke(null, new object[] { assemblyName, treeArray, refs, _compilationOptions });

                // Emit to memory
                using (var ms = new MemoryStream())
                {
                    // Build args for the Emit overload (fill non-stream params with defaults)
                    var emitParams = _emit.GetParameters();
                    var emitArgs = new object[emitParams.Length];
                    emitArgs[0] = ms; // peStream
                    for (int i = 1; i < emitParams.Length; i++)
                    {
                        if (emitParams[i].ParameterType == typeof(CancellationToken))
                            emitArgs[i] = token;
                        else if (emitParams[i].HasDefaultValue)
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

                    return ms.ToArray();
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

        private static Array GetMetadataReferences(string[] assemblyPaths, CancellationToken token)
        {
            // ExecuteCode keeps this path array stable until the loaded reference set
            // changes. Roslyn references are reusable across distinct compilations.
            if (!ReferenceEquals(assemblyPaths, _cachedReferencePaths))
            {
                _cachedReferencePaths = assemblyPaths;
                _cachedReferences = null;
                _partialReferences = new object[assemblyPaths.Length];
                PartialRevision++;
#if !UNITY_7000_0_OR_NEWER
                _emptyCompilation = null;
#endif
            }
            if (_partialReferences == null)
                return _cachedReferences;

            var parameters = _createFromFile.GetParameters();
            var args = new object[parameters.Length];
            for (int i = 1; i < parameters.Length; i++)
                args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;

            int loaded = 0;
            for (int i = 0; i < assemblyPaths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    args[0] = assemblyPaths[i];
                    if (_partialReferences[i] == null)
                    {
                        _partialReferences[i] = _createFromFile.Invoke(null, args);
                        if (_partialReferences[i] == null)
                            continue;
                        // Invalidate immediately. A cancellation on a later slot must
                        // not leave the old compact array or compilation reusable.
                        _cachedReferences = null;
#if !UNITY_7000_0_OR_NEWER
                        _emptyCompilation = null;
#endif
                        PartialRevision++;
                    }
                    loaded++;
                }
                catch
                {
                    // A missing or temporarily unreadable DLL must not make us
                    // reopen every successful reference. Retry only missing slots.
                }
            }

            if (_cachedReferences != null)
                return _cachedReferences;
            var result = Array.CreateInstance(_metadataReferenceType, loaded);
            int index = 0;
            foreach (object reference in _partialReferences)
                if (reference != null)
                    result.SetValue(reference, index++);

            _cachedReferences = result;
            if (loaded == assemblyPaths.Length)
                _partialReferences = null;
            return result;
        }
    }
}
