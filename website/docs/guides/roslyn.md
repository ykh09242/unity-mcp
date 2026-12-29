---
id: roslyn
slug: /guides/roslyn
title: Roslyn Script Validation (Advanced)
sidebar_label: Roslyn Validation
description: Enable strict C# validation that catches undefined namespaces, types, and methods before the script reaches the Unity compiler.
---

# Roslyn Script Validation

By default, MCP for Unity uses a fast structural validator for scripts the LLM generates. For **strict** validation that catches undefined namespaces, types, and methods at write time — without a full Unity compile — install the optional Roslyn DLLs.

Most users don't need this. Enable it when:

- You're letting the LLM write a lot of unsupervised C# and want stricter feedback loops
- You're seeing recurring compile errors that survive the structural validator
- You're building custom tools that depend on accurate symbol resolution

## One-click installer (recommended)

1. Open **Window → Unity MCP (ykh09242) → Toggle MCP Window**.
2. On the **Dependencies** tab, find **Roslyn (C# 12+ Compiler)**.
3. Click **Install**.

The installer places missing DLLs in `Assets/Plugins/Roslyn/`. After Unity reloads, `execute_code` can use Roslyn with `compiler="roslyn"` or `"auto"`. To enable Roslyn for **script validation**, add `USE_ROSLYN` to **Player Settings → Scripting Define Symbols** for the active target and allow Unity to recompile. The installer leaves your defines unchanged.

All Editors use `Microsoft.CodeAnalysis` and `Microsoft.CodeAnalysis.CSharp` 4.12.0. The installer checks their exact versions and strong-name identities. Language support depends on this compiler version and may differ from the Editor's own compiler.

- **Unity 6.5 and later, including Unity 7**, [provide three dependencies](https://docs.unity.com/en-us/engine/7000.0/manual/upgrade-guides/upgrade-guide-unity65) even before they appear in the loaded assembly list. The installer uses Unity's `System.Collections.Immutable`, `System.Reflection.Metadata` and `System.Runtime.CompilerServices.Unsafe`. It leaves previous project copies in place when upgrading. Do not remove or replace DLLs in the Editor installation.
- **Earlier Editors** require `System.Collections.Immutable` and `System.Reflection.Metadata` 8.0.0 and `System.Runtime.CompilerServices.Unsafe` 6.0.0.

Compatible loaded dependencies from another package are reused. When an incompatible package or duplicate compiler is detected, the error identifies the assembly and its location. Resolve the conflict in the supplying package or move the duplicate out of the project, then restart Unity. **Uninstall** only removes unchanged files recorded by MCP.

Downloads show byte progress and a Cancel button. Cancellation aborts the active request, disposes it and discards private staging before publication. A transfer can continue beyond 30 seconds while receiving data: the default limits are 90 seconds without initial data and 120 seconds without further progress. There is no total deadline by default. Transient connection failures and HTTP 408, 429, 500, 502, 503 and 504 responses receive at most three GET attempts with increasing delays. Invalid archives and assembly identities are not retried. Programmatic callers may set `RoslynInstaller.InstallAsync`'s optional `totalDownloadTimeout` to bound each dependency's download and retries.

All downloaded DLLs are validated before the owned file set is published transactionally. A failed download or compatibility check preserves the previous installed set. Unowned or modified files are preserved and reported instead of overwritten.

If compatible assemblies are already loaded, the Dependencies tab shows their availability.

## Manual install (if the installer isn't available)

1. Install [NuGetForUnity](https://github.com/GlitchEnzo/NuGetForUnity).
2. Open **Window → NuGet Package Manager**.
3. Install the two compiler packages.
   - `Microsoft.CodeAnalysis.Common` v4.12.0
   - `Microsoft.CodeAnalysis.CSharp` v4.12.0
4. Only for Unity versions before 6.5, also install these dependencies.
   - `System.Collections.Immutable` v8.0.0
   - `System.Reflection.Metadata` v8.0.0
   - `System.Runtime.CompilerServices.Unsafe` v6.0.0
5. Add `USE_ROSLYN` to **Player Settings → Scripting Define Symbols** for script validation.
6. Restart Unity.

## Manual DLL install (no NuGetForUnity)

1. Download the packages listed above for your Unity version from [NuGet.org](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp/4.12.0) and extract the DLLs from `lib/netstandard2.0`.
2. Place DLLs in `Assets/Plugins/Roslyn/`.
3. Ensure .NET compatibility settings are correct for your Unity version.
4. Add `USE_ROSLYN` to Scripting Define Symbols.
5. Restart Unity.

## Verifying it's active

After restart, open **Advanced → Script Validation** and check for **Roslyn enabled**. Choose **Strict** for semantic checks and inspect the validation report for actual reference and partial-type coverage.

## Disabling

Remove `USE_ROSLYN` from Scripting Define Symbols on every target where you set it. Wait for recompilation before using **Uninstall**. You can also leave the DLLs installed for `execute_code` and use structural validation.
