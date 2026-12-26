# December 26, 2026 .NET dependency comparison

The optional script host and its test project already selected the latest stable direct packages. Keep their locks. The [transport experiment](../../tools/experiments/transport/README.md) now runs the newer C# SDK against the same four source files with `RunProbes.ps1 -CurrentSdk`. Its original project remains the default so the [October measurements](../../tools/experiments/transport/RESULTS.md) stay reproducible. Neither experiment ships in the server or Unity package.

## Inputs and selection

Compared the December 21 [Roslyn refresh](dependency-refresh-2026-12-21.md) and the [December 26 plan](dependency-refresh-plan-2026-12-26.md) with beta `ccb697ed47388ecab3189eb73f1e6462aa3e9217`, tree `f47f2ffb2726d34911ae45a4525df7600918ad23`, and local changes. Windows 10 build 19045 x64, .NET SDK 11.0.101 and runtime 10.0.16. The seven workflow SDK pins move from 11.0.100 to 11.0.101. Hosted jobs and other platforms remain separate checks.

| Consumer | Resolved and latest stable direct versions | Decision |
| --- | --- | --- |
| [Host](../../MCPForUnity/Editor/ScriptDiagnosticsHost~/ScriptDiagnosticsHost.csproj), net10.0 | [Workspaces](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp.Workspaces/5.13.0) and [CodeStyle](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp.CodeStyle/5.13.0) 5.13.0, [Unity.Analyzers 1.28.0](https://www.nuget.org/packages/Microsoft.Unity.Analyzers/1.28.0), [Bcl.AsyncInterfaces 11.0.1](https://www.nuget.org/packages/Microsoft.Bcl.AsyncInterfaces/11.0.1) | All four match. Both Roslyn manifests point to [efce038](https://github.com/dotnet/roslyn/commit/efce03834f5f09f0113627c85de5a2fab93c0950). Retain the three private analyzer DLLs and their exclusion from SDK compilation. |
| [Host tests](../../tools/tests/fixtures/script_diagnostics_host/ScriptDiagnosticsHost.Tests.csproj), net10.0 | [Newtonsoft.Json 13.0.4](https://www.nuget.org/packages/Newtonsoft.Json/13.0.4), [Test.Sdk 18.13.0](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/18.13.0), [NUnit 5.0.0](https://www.nuget.org/packages/NUnit/5.0.0), [NUnit3TestAdapter 6.4.0](https://www.nuget.org/packages/NUnit3TestAdapter/6.4.0) | All four match. Excluded Newtonsoft.Json 14.0.1-beta2 and NUnit 5.1.0-beta.1. |
| [Local tool](../../.config/dotnet-tools.json) | [CSharpier 1.4.3](https://www.nuget.org/packages/CSharpier/1.4.3) | Matches. Restored and checked actual version. MIT. |
| [Transport](../../tools/experiments/transport/current/TransportProbe.csproj), net10.0 | [ModelContextProtocol 2.2.0 → 2.5.0](https://www.nuget.org/packages/ModelContextProtocol/2.5.0) and [Hosting 10.0.1 → 11.0.1](https://www.nuget.org/packages/Microsoft.Extensions.Hosting/11.0.1) | Both latest stable releases run on net10.0. Hosting 10.0.16 is the latest 10.x but the new SDK requires 11.0.1 abstractions even on net10.0. Test the matched pair. Keep separate project, output directories and lock. |

Queried the [NuGet flat container](https://learn.microsoft.com/en-us/nuget/api/package-base-address-resource) for 63 distinct names in the original three locks and tool manifest, then the four new transitives. All four resolve to the latest stable version. The remaining eight tracked projects target net11.0 without PackageReference. No new host, test or formatter direct release interval exists. Keep the dependencies resolved by [Roslyn](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp.Workspaces/5.13.0#dependencies-body-tab) and the [test adapter](https://www.nuget.org/packages/NUnit3TestAdapter/6.4.0#dependencies-body-tab). Versions below the newest stable include Humanizer.Core 2.14.1 (3.0.10 available), Microsoft.CodeAnalysis.Analyzers 5.9.0 (5.13.0), System.Composition and its five parts 10.0.10 (11.0.1), AdapterUtilities 18.12.0 (18.13.0), DependencyModel 8.0.2 (11.0.1) and ApplicationInsights 2.23.0 (3.2.0). None has a new direct consumer here. Revisit their selections on a parent update, advisory or observed failure before introducing a direct override.

## C# SDK and dependency changes

Dates below use upstream releases or NuGet publication dates in UTC. The [low-level server](../../tools/experiments/transport/dotnet/Program.cs) exports descriptors, serves preloaded JSON and writes a text block plus structured content through stdio. It uses no HTTP session, OAuth, client function adapter or AI model.

| SDK release | Project impact and check |
| --- | --- |
| [2.3.0](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.3.0), Oct 21 | Ordering and stdio shutdown warranted descriptor and process checks. The C# client changes, including nullable server identity, do not reach the Python harness. |
| [2.3.1](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.3.1), Nov 3 | Authenticated stateful session hardening. No such session in either project. Do not use the historical baseline as a deployed server. |
| [2.4.0](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.4.0), Nov 7 | Cancellation, discovery and notification fixes. No subscription or discovery probe in this legacy initialize/list/call experiment. Keep exported descriptors and test their exact order and schema. |
| [2.4.1](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.4.1), Dec 4 | Fixes the 2.4.0 annotation regression, null omission for user data and double encoding in sampling. Preserve the existing JsonElement path. No sampling or annotation workaround to remove. |
| [2.5.0](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.5.0), Dec 18 | The [new SDK](https://github.com/modelcontextprotocol/csharp-sdk/commit/4e4544d127659e0966aeaa404c12932cc0e1572f) drops net8.0 and net9.0 targets, retains net10.0 and adds net11.0. Align dependency floors. Plain text function-result changes and experimental result marshaling do not affect manually constructed CallToolResult. |

Executed a separate net10.0 serializer check with [McpJsonUtilities.DefaultOptions](https://github.com/modelcontextprotocol/csharp-sdk/blob/v2.5.0/src/ModelContextProtocol.Core/McpJsonUtilities.cs). A user object containing a nullable member, zero and false produced `{"count":0,"flag":false}` on 2.2.0 and 2.4.0. Versions 2.4.1 and 2.5.0 produced `{"optional":null,"count":0,"flag":false}`. The equivalent preloaded JsonElement preserved all three members on all four versions. A direct CallToolResult serialization with one text block and a user audience also succeeded on all four. That narrower check did not reproduce the upstream 2.4.0 annotation failure. The Context7 index lacked a versioned 2.5.0 entry, so the tagged source, NuGet binaries and upstream notes determined this comparison.

The new lock grows from 32 to 36 packages. It adds System.Diagnostics.DiagnosticSource, System.IO.Pipelines, System.Text.Encodings.Web and System.Text.Json 11.0.1. The Hosting, configuration, logging and related packages previously at 10.0.1 or 10.0.10 align at 11.0.1. Microsoft.Extensions.AI.Abstractions moves from 10.8.3 to 11.1.0. The following intermediate [Extensions releases](https://github.com/dotnet/extensions/releases) do not require application code changes.

| Extensions release | Decision |
| --- | --- |
| [10.9.0](https://github.com/dotnet/extensions/releases/tag/v10.9.0), Aug 12 | Concurrent AIFunction creation can affect schema exclusions. Our descriptors come from the Python fixture. |
| [10.10.0](https://github.com/dotnet/extensions/releases/tag/v10.10.0), Sep 14 and [10.10.1](https://github.com/dotnet/extensions/releases/tag/v10.10.1), Sep 25 | Removed experimental Assistants integration and changed the OpenAI adapter dependency. Neither adapter is loaded. |
| [10.11.0](https://github.com/dotnet/extensions/releases/tag/v10.11.0), Oct 15 and [10.11.1](https://github.com/dotnet/extensions/releases/tag/v10.11.1), Nov 20 | Continuation tokens, data URI decoding, tool rejection and target-framework warnings. The host does not stream AI responses or decode media. Keep warnings as errors on net10.0. |
| [11.0.0](https://github.com/dotnet/extensions/releases/tag/v11.0.0), Nov 11 and [11.0.1](https://github.com/dotnet/extensions/releases/tag/v11.0.1), Nov 21 | Reverted the tool rejection wording, updated the OpenAI adapter and telemetry. None supplies the probe's response. |
| [11.1.0](https://github.com/dotnet/extensions/releases/tag/v11.1.0), Dec 9 | Accept the SDK dependency floor without enabling experimental decision APIs. |

## Hosting and SDK servicing

The [10.0](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json) and [11.0](https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json) bulletins cover more components than Microsoft.Extensions.Hosting. A matching product version alone does not establish exposure. Only the selected endpoints ran. No intermediate runtime was installed.

| 2026 release | Relevance to the transport experiment |
| --- | --- |
| [10.0.2](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.2/10.0.2.md), Jan 13 | Non-security servicing. No Hosting-specific migration in the bulletin. |
| [10.0.3](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.3/10.0.3.md), Feb 10 | COSE advisory. No COSE input in the experiment. |
| [10.0.4](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.4/10.0.4.md), Mar 10 | Base64Url, SignalR and packaging fixes. The probe uses local JSON pipes. |
| [10.0.5](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.5/10.0.5.md), Mar 12 | Follow-up for the macOS debugger regression in 10.0.4. No debugger attached. |
| [10.0.6](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.6/10.0.6.md), Apr 14 | XML and other security fixes. No XML encryption in the handlers. |
| [10.0.7](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.7/10.0.7.md), Apr 21 | DataProtection correction. No ASP.NET Core DataProtection package. |
| [10.0.8](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.8/10.0.8.md), May 12 | Runtime, file handling and privilege fixes. Keep the serviced runtime and controlled fixture paths. |
| [10.0.9](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.9/10.0.9.md), Jun 9 | SDK pipe, tar and SignalR updates. Raw transport uses application-owned pipes, separate from SDK build pipes. |
| [10.0.10](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.10/10.0.10.md), Jul 14 | Prior SDK abstraction floor. No specific Hosting migration identified. |
| [10.0.11](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.11/10.0.11.md), Aug 11 | Security servicing. No new required stdio or logging configuration identified. |
| [10.0.12](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.12/10.0.12.md), Sep 8 | Runtime used in the historical measurements. Use a serviced installation for new runs. |
| [10.0.13](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.13/10.0.13.md), Oct 13 | SDK security fixes and earlier comparison point. The subsequent out-of-band bulletin supersedes this choice. |
| [10.0.14](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.14/10.0.14.md), Oct 25 | Brotli and Linux ownership corrections. No compressed input in the experiment. |
| [10.0.15](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.15/10.0.15.md), Nov 10 | Servicing includes Identity guidance. No Identity scaffolding here. |
| [10.0.16](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.16/10.0.16.md), Dec 8 | Actual framework-dependent host and experiment runtime. Retain bounded I/O and cancellation. |
| [11.0.0](https://github.com/dotnet/core/blob/main/release-notes/11.0/11.0.0/11.0.0.md), Nov 10 | New Hosting major. Keep net10.0 as the application target and clear logging providers before stdio. |
| [11.0.1](https://github.com/dotnet/core/blob/main/release-notes/11.0/11.0.1/11.0.1.md), Dec 8 | Accept the SDK 11.0.101 servicing update and MCP package floors. Test net10.0 assets with warnings as errors. |

The December bulletins include fixes for [JSON property name caching](https://github.com/dotnet/announcements/issues/537), [asynchronous socket operations on Windows](https://github.com/dotnet/announcements/issues/533) and [TLS authentication on Linux](https://github.com/dotnet/announcements/issues/528). The new experiment resolves System.Text.Json 11.0.1. The framework-dependent host still needs its own serviced 10.x runtime. Updating a build SDK alone does not patch an installed 10.x runtime. No security reproduction or Linux TLS run was performed.

## Verification and rollback

A clean archive of the baseline paths and an isolated package directory reproduced all three original locks using [locked restore](https://learn.microsoft.com/en-us/nuget/consume-packages/package-references-in-project-files#locking-dependencies). Restoring the candidate from a copy of the old project with both direct pins updated produced the same new lock as generating it in the new sibling project. All four Release builds passed with warnings as errors. NuGet.org reported no vulnerable or deprecated direct or transitive packages for the four projects. Across 98 distinct package/version pairs, each lock content hash matched NuGet's `.nupkg.metadata` and each archive's computed SHA-512 matched its local `.sha512` sidecar. These checks compare two different hash representations. Nuspec licenses were MIT for 94 pairs and Apache-2.0 for four MCP packages. This was not an independent signature audit.

| File | SHA-256 |
| --- | --- |
| [Host lock](../../MCPForUnity/Editor/ScriptDiagnosticsHost~/packages.lock.json) | `a146c81cb8f48ebc229c26d306b6caadd6d510526f5949438301c5e79192226a` |
| [Test lock](../../tools/tests/fixtures/script_diagnostics_host/packages.lock.json) | `9842d64579fbc14df010624f51a80544a8667f2ddcbd2ff68e17351841060a2c` |
| [Original transport lock](../../tools/experiments/transport/dotnet/packages.lock.json) | `8439550d829eb39a558330f745d3ac93957a82ad7b8517cdad025c2c297424af` |
| [Current transport lock](../../tools/experiments/transport/current/packages.lock.json) | `90e8fcc608583574fb44e87211f96133798c0de6b2a0199debee5830f100dc22` |
| [Tool manifest](../../.config/dotnet-tools.json) | `30ae6540ddcfb2e09ab67f073ff76dce6c66847bca7173087b7fda109b3c38c9` |

The original and strengthened [host tests](../../tools/tests/fixtures/script_diagnostics_host/InstallationTests.cs) passed 33/33 each. A capability response alone can pass without loading any analyzer. The updated test sends a framed request to the actual installed process after a canceled replacement and compares provider names and versions against the lock. It checks an unsuppressed Unity null conditional (UNT0008, error, line 2), the ordinary string control (IDE0031, info, line 3), and an unknown symbol (CS0103, error, line 4), with positive columns, selected source path and token. Retained readers, deferred cleanup, a successful successor and stale-source refusal still passed. No source fixes or edits are generated by this protocol.

For SCRIPT-51 and SCRIPT-55 the host tests check backing field and former names, setter signature, base class, fixed buffer size and serializable state. These use synthetic source and Unity stubs. SCRIPT-49/50 need native oversized observations through SDK delivery. SCRIPT-52–54 involve a separate Editor reflection path. No Editor, Player, serialized scene reload or end-to-end impact test ran here. Keep those native checks open in the [improvement record](../improvements.md).

The Windows probes compared the same generated descriptors and all four payloads, five warmups and 30 measured calls per workload. In a separate original → candidate → original run, all 420 C# calls retained the same canonical text and structured results. The small, state, 4 MiB and job responses were respectively 321, 10,349, 8,388,899 and 667 bytes on all three runs. That verifies semantic rollback on the same fixture set. Selecting the original project requires no conversion of persisted data. No product transport or cache was migrated.

Both profiles also passed raw TCP, Named Pipe, Unix domain socket and backpressure checks. All six invalid binding cases were rejected. Closing control canceled the data read within the two-second budget. Each matched the Python descriptors and payloads on the full stdio probe with Python 3.14.11, FastMCP 4.2.6, MCP 2.3.0 and Pydantic 2.14.4.

The current profile completed five startup pairs. The original profile's first startup run exceeded the five-second process-exit bound after stdio verification. A repeat of that stage on the same generated fixtures passed five pairs without changing the bound. The cause remains unconfirmed. Timing varied under shared machine load. Repeat on an idle machine before drawing latency or cleanup conclusions. The three Python transport tests, scoped formatting, Pylint and basedpyright checks passed.

The normal runner selects `Server/.venv` for its Python child. A separate run explicitly selected the isolated candidate Python libraries for that child (FastMCP 4.2.11, MCP 2.4.1, Pydantic 2.14.4). One C# measurement attempt timed out in the external PowerShell process-counter read. Repeating the C# stage with the same ten-second sampling bound passed. The current C# SDK and candidate Python child returned identical tool descriptors and all four canonical response hashes.
