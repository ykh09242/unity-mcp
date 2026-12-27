# Prefab target regression

Run from the repository root with an installed Unity Editor's `Editor/Data` path in
`$unityData` and the compiler's .NET SDK directory in `$sdkPath`.

```powershell
& tools/tests/fixtures/prefab_targets/RunPrefabTargetRegression.ps1 -UnityData $unityData -SdkPath $sdkPath
```

The runner extracts the prefab resolver, create method, material transaction
checks and hierarchy path matcher from `ManagePrefabs.cs` and
`GameObjectLookup.cs`. It compiles them against controlled scene, Prefab Stage,
material, asset persistence and Undo boundaries. The 24 checks cover instance
IDs, names, absolute and relative hierarchy paths, rejection of literal slashes
in names when resolving a path, ambiguity, inactive objects and stage
precedence. They also check saved root identification, refusal to publish when
the prepared material or renderer state changes during unpack, restoration of
the source link on refusal, and publication and relinking for the unchanged
control. `-SourcePath` accepts a compatible `ManagePrefabs.cs` snapshot. The
runner prints its source hash and runs under Unity Mono in an owned temporary
directory.

The Windows package-shapes smoke step executes the standalone assertions. For
native asset persistence and stage behavior, run `ManagePrefabsCrudTests`,
`ManagePrefabsStageTests` and `PrefabLifecycleIntegrityTests` in Unity EditMode.
