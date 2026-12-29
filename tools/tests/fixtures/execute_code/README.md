# ExecuteCode managed regression fixture

The runner compiles the selected **actual `ExecuteCode.cs`** together with the repository's responses, assembly compatibility helper, Unity JSON serializer, Unity converters and object ID helper. It runs on the installed Unity Mono runtime with real Newtonsoft.Json, Roslyn, CodeDom and `UnityEngine.CoreModule` math structs. It does not download packages or launch an Editor/server.

```powershell
& tools/tests/fixtures/execute_code/RunExecuteCodeRegression.ps1 `
  -UnityData 'C:/Program Files/Unity/Hub/Editor/6000.0.69f1/Editor/Data' `
  -SdkPath 'C:/Program Files/dotnet/sdk/10.0.401'
```

Use `-SourcePath '<absolute path to baseline ExecuteCode.cs>'` to test an unchanged source snapshot with the same assertions. Optional `-CaseFilter 'performance'` selects case names by a case-insensitive substring; no matching cases returns exit code 2. A failing behavior returns exit code 1; setup/compilation failures throw. Output includes the selected source path/hash, runtime identity, every case and an aggregate result.

The `performance` filter also measures 20 distinct Roslyn bodies against the
installed Mono System libraries, then repeats with one unavailable reference.
It prints times and thread allocations without machine-dependent thresholds.
The `failed metadata` case supplies the missing file after the first read,
checks reference order and identity, then resets the compiler cache. The
runtime fixture exercises the synchronous entry point. The registered async
path, interruption and batch ordering require the Editor tests in
`ExecuteCodeTests.cs`. Run the explicit Roslyn case only in the disposable
Unity 6 Mono QA project. It loads the bundled compiler until domain reload.

The runner also executes the actual `ExecuteCodeResultSafetyTests` NUnit methods against the production result serializer and bounded response writer. Use `-CaseFilter 'result safety'` for these cases: unfinished root/nested Task and ValueTask rejection, completed awaitable rejection, early disposal at the node budget, scalar/depth limits (including handled errors), normal Unity values and string fallback, returned/history error status, and a streaming history preview. Unfinished-task probes have a bounded wait and complete their task in `finally`, so the baseline reports a failure without leaving a blocked worker. Native Editor signals are not used by these methods.

The preview allocation regression uses 16 MiB strings and property names with a final escaped character, ensuring the small preview is bounded before Json.NET allocates an escaping buffer. Another case preserves exact small JSON, including escapes and nulls. Allocations are measured after warmup, with the original input retained unchanged.

Optional `-CompileEditModeTests` additionally compiles the repository's actual `ExecuteCodeTests.cs` against installed NUnit and the same actual production sources, using only a `TestUtilities.ToJObject` seam. It prints the test source hash and a distinct `COMPILE_ONLY` result. This does not execute the native-dependent Editor tests.

Use `-CaseFilter 'followed by codedom'` for the two isolated recovery cases: a fresh Roslyn compilation failure or success followed by a successful CodeDom return. Both use fresh managed AppDomains, unloaded in `finally`, to avoid changing unrelated cases.

Each backend must execute a basic return, statements without a return and conditional fallthrough ending in a comment; compilation diagnostics must retain the user's line number and runtime exceptions their cause. Cases reject malformed replay/limit/safety tokens without side effects, preserve accepted scalar strings, see an assembly loaded after reference discovery, reuse an identical compiled snippet and retain a regularly touched snippet across 70 unique fillers. Real Vector3/Quaternion values and nested anonymous values must expose numeric components. An invalid compiler must be rejected without execution or history mutation. The cache assertions count actual loaded assemblies containing `MCPDynamicCode`, and an independent counter confirms that cached calls still execute.

Before any explicit Roslyn load, cold auto compilation must discover a compiler assembly loaded during initialization and settle into stable cache reuse. This case runs in an isolated temporary managed AppDomain, unloaded in `finally`, so its Roslyn bootstrap dependencies do not change later backend cases. The child prints `ISOLATED_RESULT`; the enclosing case contributes once to the final aggregate. Subsequent auto and explicit Roslyn calls must return the same compiled module identity. The performance case observes elapsed time and thread allocations for 20 distinct Roslyn compilations after warmup; it verifies the returned values and sets no timing threshold. Compare observations on the same machine/runtime as evidence, not as a portable performance guarantee.

The fixture uses the real `ToolParams`, Unity math types and conversion implementations. It supplies Editor load attributes, a simulated `beforeAssemblyReload` event, tool registration, console logging and a placeholder journal ticket. The runner checks event detachment in a separate process before the other cases because the simulated unload retires the compiler and resolver subscriptions. The regular cases invoke the private reload handler between tests.

Editor-only asset conversion branches are excluded. Scene objects, native Unity APIs, the actual reload lifecycle, Editor compilation and transport integration require separate Unity tests. Unity's Mono `4.5` runtime references provide `Math.Clamp`, which the shipped `4.8-api` reference assemblies lack. A baseline serializer may touch native computed quaternion getters and print missing-internal-call diagnostics. The resulting string fallback fails the structured-value assertions.

Dependencies are copied into a unique runner-owned temporary directory. TEMP/TMP are set only for the child Mono run so CodeDom artifacts stay there. Environment values are restored and the owned directory is removed in `finally`, including failed runs. The runner never deletes caller-supplied source files. The DLL-loading case ignores only Mono CodeDom's empty-number output artifact; numbered compiler errors or a missing DLL still fail.

Optional `-SimulateUnity7Assemblies -CaseFilter 'Unity7 simulated'` compiles the actual compatibility helper's Unity 7 branch against a narrow managed simulation of `CurrentAssemblies` and `AssemblyExtension`. It hides a real late-loaded DLL behind an `Assembly` wrapper whose CLR `Location` is empty while its simulated Unity tracking path points to the DLL. After warming references and compilation caches, publishing that wrapper and invoking the actual assembly-load callback must refresh references and allow a Roslyn snippet to return the DLL's value. Additional cases verify stable module identity and byte-load counts for repeated snippets, independent compilation for distinct source, and exclusion of dynamic/pathless loads. The simulation's `LoadFromBytes` models Unity 7 a7's simple-name reuse in both active-context and fallback paths: it reads the byte image's simple assembly name and returns the first already loaded assembly with that name, otherwise loading bytes pathlessly on Mono. A focused case requires distinct snippets to return 21 and 22 from distinct modules, and a repeated first snippet to reuse its original module without another byte-load. The production compiler assigns a unique assembly name on Unity 7 to prevent the loader from executing a previous snippet. This does not establish native Unity 7 byte-load path semantics or event ordering. These cases execute managed production code, not a Unity 7 Editor or CoreCLR process.
