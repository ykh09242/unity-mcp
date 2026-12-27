# CI validation

The workflows validate the server, repository tools and Unity package independently.
Compilation checks API compatibility; licensed Editor tests exercise runtime behavior.

## Default license-free mode

CI defaults to license-free validation. Registered Unity secrets do not enable native
Editor tests by themselves. Keep the repository Actions variable
`UNITY_RUN_LICENSED_TESTS` unset or set to `false` to retain this mode.

| Check | What runs without a license |
| --- | --- |
| Python 3.11–3.15 | Server and shared repository tool test suites, plus correctness lint |
| Windows, Linux and macOS bootstrap | Cold/offline server bootstrap checks |
| Credential stores and child processes | Synthetic .NET filesystem and process regressions on Windows, Linux and macOS |
| Codex interoperability | A checksum-pinned Codex CLI exercises the checked-out server on full fork-beta runs |
| Unity version matrix | Runtime, Editor and test assembly compilation for Windows, macOS and Linux defines |
| Optional packages | Pinned Cinemachine, ProBuilder and graphics dependency preparation and integrity checks |
| Unity asset metadata | One nonzero 32-digit hexadecimal asset GUID per supplied `.meta` file, unique within the package or test asset tree |
| Native EditMode, PlayMode and optional integration tests | **Skipped**; compilation and package preparation do not execute these tests |
| Live E2E bridge and manual NL suite | **Skipped**; no Editor activation or live tool calls |

The shared Unity workflow and both live workflows check this policy before reading
license secrets or starting their native jobs. Their summaries state the skipped scope;
the native jobs report `Skipped`, not a successful Editor test run. Python tests,
license-free compilation and optional package preparation keep their own failure gates.

To intentionally restore native execution later, set the repository variable to `true`
and provide usable license credentials as described below. A manual workflow dispatch
also respects this variable. Review the Personal-only activation limits before enabling
native jobs for an account that also has company entitlements.

## Runner images

All GitHub-hosted Linux jobs use `ubuntu-26.04` explicitly, including validation,
reporting and publication workflows. Windows and macOS bootstrap coverage remains.
Pinning the reviewed OS release keeps future `ubuntu-latest` migrations from changing
the execution environment silently; it does not freeze the image's weekly software updates.
There is no separate Ubuntu selector or duplicate candidate matrix. Existing publication
and licensed Unity execution conditions still control whether those jobs may run.

GitHub announced the `ubuntu-latest` migration for October 19 through November 19, 2026.
See the [runner image announcement](https://github.com/actions/runner-images/issues/14748)
and [Ubuntu 26.04 image inventory](https://github.com/actions/runner-images/blob/main/images/ubuntu/Ubuntu2604-Readme.md).
The pinned actionlint release accepts the GA label through `.github/actionlint.yaml`.

## Python

[`python-tests.yml`](../../.github/workflows/python-tests.yml) defaults to both complete suites on
Python 3.11, 3.12, 3.13, 3.14 and 3.15. Minor-version selectors allow the available patch release to
advance without editing every workflow. The server and tool suites use separate matrix jobs,
so tool tests do not wait for the longer server suite.

Run the focused transport and catalog regressions from the repository root with the locked
server development environment.

```sh
uv run --project Server --python 3.14 --locked --extra dev python tools/check_transport_catalog.py
```

The check covers disconnected Editor selection, remote tool membership isolation, catalog
scope ownership, and actual SDK tool, resource and resource-template inventory. It also
compares the bundled tool manifest with the registry and the search vocabulary with
advertised observations. It treats warnings as errors, disables telemetry, and fails if a
selected case is skipped. The [installed SDK comparison workflow](../../.github/workflows/dependency-sdk-comparison.yml)
runs the same command before its Python 3.14 comparison on affected pull requests and beta
pushes, and on manual runs. The complete Python matrix continues to exercise broader behavior.

- Pylint runs once, in the Python 3.15 tools job. Its two independent source groups run
  concurrently with isolated import roots and complete, ordered diagnostics. Each group
  retains `--jobs=1` on 3.15 until dill supports the interpreter's code-object changes.
- Server and tool jobs use four pytest-xdist workers with `--dist=loadfile`. Each file stays in one
  worker so module fixtures remain together. Worker crashes fail without automatic restarts.
  The 30-minute job limit includes installation, test execution and artifact upload.
  Individual test deadlines are unchanged. Mutable fixtures remain isolated per test.
- Server jobs start the measured long HTTP wrapper first with `pytest_ci_schedule` and
  `--no-loadscope-reorder --ci-first-file=test_http_security.py`. Other file groups retain
  xdist's stable descending case-count order; order within each file is unchanged.
  The plugin is opt-in, requires active `loadfile` workers, and rejects a missing exact
  file selection. Tool jobs use the same scheduler with
  `--ci-first-file=tools/tests/test_bench_transport.py`.
- Workers select separate rotating-log directories before importing the application. Child
  processes inherit that worker directory unless their fixture supplies its own directory.
- The complete Python 3.14 server suite collects coverage, including the isolated HTTP child.
  The child joins its private coverage data into its owning outer worker. Other versions run
  the same tests without duplicate coverage collection.
- Every suite treats warnings as errors, reports its 20 slowest tests, and uploads JUnit results.
  Artifact names include both the Python minor and suite, preventing parallel uploads colliding.
  The isolated HTTP child suite writes `test-results-http.xml` alongside the outer report so
  its individual cases and durations are visible. Its process isolation and warning policy remain.
- Dependency caching is keyed by the Python minor and the server manifest/lock. Only the tools
  job saves a cache for each minor. Jobs still install from the committed lock.
- The Windows, Linux and macOS cold/offline bootstrap checks retain separate empty cache
  directories. Candidate server startup is also checked once on every Python minor with an
  independent dependency resolution, rather than relying on the locked test environment.
- The locked and candidate-archive suites exercise py-key-value-aio's runtime type
  checks on Python 3.15 with warnings treated as errors. Version 0.5.0 fixes its
  runtime-checkable protocol. [Upstream storage fix](https://github.com/strawgate/py-key-value/pull/397)

The installed-candidate archive job retains Python 3.11 checks on Windows, Linux and macOS
and adds one Linux Python 3.15 check. Each installs the checked commit's server archive with
an independent, unlocked dependency resolution, then runs the public HTTP/CLI behavior,
registration and real MCP protocol probes. A supervised worker initializes MCP, lists tools
and calls the pure `debug_request_context` tool over both stdio and authenticated loopback
HTTP. The HTTP child must publish its private launch credential after binding before the
probe contacts that port; invalid credentials must be rejected. Server responses must name
the installed entry module and neutral working directory, and confirm a running lifespan.
The worker has a 90-second deadline followed by bounded process-tree/log settlement,
bounded diagnostic logs and owned configuration, credentials, processes and ports.
The HTTP child is reaped, closing
its listener handles; the SDK owns stdio shutdown. No Editor or external service is contacted.
The behavior report records the actual Python and dependency versions, available installer
archive hashes, the installed distribution RECORD digest, import origins and both protocol
proofs. Isolated mode and the source-origin gate reject checkout imports and undeclared
application modules; both probes explicitly use `-W error`, since isolated mode ignores
`PYTHONWARNINGS`. The 3.15
archive job uses the same optional beartype setting as the locked suites. These small probes
complement the complete locked test suites without repeating them.

The archive checker compares installed `direct_url.json` with the actual selected input.
For a candidate ZIP, `--archive-file` verifies its file URI and independently computed
SHA256 against installed archive metadata; the candidate SHA remains a separate source
label. This path works for an unpublished local commit without remote access. For the
selected launcher archive, `--archive-source` checks its immutable commit URL and `Server`
subdirectory against the installed origin. An unrelated installed archive cannot pass by
echoing a requested candidate SHA.

Archive hashes are optional in installer metadata. The selected remote archive is bound
by its exact immutable URL and `Server` subdirectory; an unrecorded SHA256 is reported as
`archive_sha256: null`. Malformed or conflicting provided digests still fail. Candidate
installation supplies the independently computed ZIP SHA256 in its file-URL fragment,
which uv verifies and retains even when `archive_info` is empty. The checker accepts only
one supported `sha256` fragment, requires agreement with any recorded SHA256 metadata,
and independently rehashes the local ZIP. Missing local content proof still fails.

Reference graph jobs allow 20 minutes on macOS to include cold cryptography source
builds before test execution; Windows and Linux retain their 10-minute deadline.
The workflow records locked installation, pytest collection, two execution shards,
Windows launch checks and private-store initialization as distinct GitHub Actions
steps. The shards run the original graph test files with fresh temporary directories.
If a core test fails, the service shard still runs after successful collection and
the job retains the failure. Test phases use the already-synced environment.

Each matrix row uploads the exact checked revision before toolchain setup. The
checkout artifact includes the workflow run ID, attempt number, OS and Python
minor and is retained for 30 days. The attempt report reads Actions job and
step metadata independently of job logs and verifies the checkout artifact
when available. Validation continues when receipt storage is unavailable.
A timeout or runner loss confirms only the phases Actions recorded as
successful. Missing records leave later phases unknown.

With GitHub CLI read access, run this from the repository root.

```sh
uv run --project Server --locked --extra dev python tools/ci_reference_graph_attempts.py \
  --repository OWNER/REPO --run-id RUN_ID --through-attempt ATTEMPT --checked-sha FULL_SHA
```

The report retains each actual attempt and selects the latest recorded job for
each matrix row. A retry of failed jobs leaves earlier successful rows attached
to their original attempts. When Actions assigns a new job ID to an earlier
success, the report records both IDs if the runner and execution timeline match,
the original checkout receipt verifies and the new listing has no receipt.
An unavailable later job inventory leaves the
effective result uncertain. Older runs expose their combined step as
`legacy_combined`, since their metadata does not distinguish installation,
collection or execution. [GitHub Actions jobs API](https://docs.github.com/en/rest/actions/workflow-jobs#list-jobs-for-a-workflow-run-attempt)

[`distribution-canary.yml`](../../.github/workflows/distribution-canary.yml) runs Python
3.11 probes on Linux, Windows and Intel macOS, plus Linux Python 3.14 and 3.15 probes, each Monday
at 04:23 UTC and supports manual dispatch. Each row selects the immutable
`mcpServerSource` from its launcher commit's `MCPForUnity/package.json`, using the shared
source-pin validator to require consistent launcher metadata. The fork's weekly run
checks both the scheduled `beta` commit and the latest published stable fork release.
The stable job uses the public Git tag resolved once for the run and reads that exact
commit's metadata, even when its pin differs from beta. Drafts, previews and inherited
upstream releases are excluded. Manual runs use the selected workflow ref.
Each lane reports its launcher ref, launcher commit and server archive commit together.
Source-pin changes in PRs to main/beta and pushes to beta select the complete matrix above,
as do scheduled, manual and reusable qualification runs. Each platform executes the full
installed behavior probe; a Linux-only archive smoke does not qualify a changed pin. Candidate archive
coverage remains independent and continues to exercise the checked source commit.

The canary creates an empty environment and installs that archive with fresh, unlocked
dependency resolution and no shared uv cache. It reuses the installed-archive HTTP/CLI,
stdio/authenticated HTTP MCP exchanges and startup-registration probes, including
warnings-as-errors and source-import rejection. The canary checks the installed interpreter
and dependency versions before running those probes. It leaves `PY_KEY_VALUE_DISABLE_BEARTYPE`
unset for the current pin so the probes use default type checks. On Python 3.15, the canary sets
the flag to `true` only when a historical archive resolves `py-key-value-aio` 0.4.x. The run
summary and `runtime-type-checks.json` record the applied setting and resolved versions.
Each OS/Python artifact retains source identity, install output, toolchain versions,
every resolved distribution version, and successful probe reports for 30 days. Stable
jobs and artifacts carry a stable label. The existing archive attempt history follows the
primary canary matrix. Both lanes fail their own job on installation or probe errors.
The read-only check detects dependency changes between source commits.

The candidate container job runs `python tools/check_deployment_config.py --negative-controls`
when either Compose file, the remote Caddyfile or another container input changes.
It loads each standalone deployment with `docker compose config` in an isolated directory
with synthetic hostnames, then runs `caddy validate` on the remote proxy's read-only
configuration using its declared image and disabled networking. Both parsers must reject
an unknown configuration field or directive. No deployed service is started.

The job then runs `--help` with the image's unchanged entrypoint and
environment under `--network none`, bounded to 60 seconds. Its subsequent registration
probe explicitly selects the installed Python and controlled offline/no-sync environment.
Both probes clean only their exact unique container names, including after a timeout.
Command-contract tests verify the distinction without requiring a local Docker daemon;
actual image startup is established only by an executed container job.

Reference-only PRs already select the reference drift job. That job also executes
`Server/tests/test_resource_uri_references.py`, including authored example blocks that the
reference generator preserves. A resource name without its required URI cannot bypass the
contract merely because generated catalog content remains fresh.

To inspect local server test durations, run from `Server/`:

```sh
uv run --python 3.14 --locked --extra dev pytest tests/ -q -W error --tb=short --durations=20
uv run --python 3.14 --locked --extra dev pytest tests/ -n 2 --dist=loadfile --max-worker-restart=0 -q -W error --tb=short --durations=20
```

Run the tool suite from the repository root so `tools` imports resolve. `--project Server`
selects the server environment without changing the command's working directory:

```sh
uv run --project Server --python 3.14 --locked --extra dev python -m pytest tools/tests/ -o asyncio_default_fixture_loop_scope=function -q -W error --tb=short --durations=20
uv run --project Server --python 3.14 --locked --extra dev python -m pytest tools/tests/ -o asyncio_default_fixture_loop_scope=function -n 2 --dist=loadfile --max-worker-restart=0 -q -W error --tb=short --durations=20
```

Keep test-node selection and failure behavior intact when optimizing. Deadline tests can use a
controlled clock at the tested module's boundary while preserving the configured budget and
refusal assertions. Do not shorten production timeouts to accelerate tests. Local runs remain
serial unless workers are explicitly requested; avoid `-n auto` for these subprocess-heavy
tests. The isolated HTTP subprocess uses four workers; the outer wrapper file occupies one
server-suite worker while the child suite runs.

### Exact beta release qualification

[`release-qualification.yml`](../../.github/workflows/release-qualification.yml) is a
read-only qualification entry point for the exact receiving beta SHA. Relevant package,
server, test, helper and workflow changes select it on beta pushes; it can also be
dispatched on reviewed beta. It rejects other refs and never creates a release, tag,
publication or version commit. Package checks verify the caller's immutable `github.sha`.
The selected-server Python job verifies the immutable server checkout independently.

With `UNITY_RUN_LICENSED_TESTS=true`, qualification requires all of these jobs:

- The license-free compile matrix for every supported Unity version on Windows, macOS
  and Linux targets. Each row verifies the receiving checkout before compiling. The
  final gate requires matrix success and a matching checked SHA. Qualification invokes
  the matrix directly even when the ordinary compile workflow's push paths do not match
  or qualification was dispatched manually. On overlapping licensed beta pushes, the
  standalone run delegates when its checked push range confirms qualification was selected.
- The [focused selected-server Python suite](../../website/docs/contributing/releases.md#validate-the-selected-server-commit).
  Its checkout and test evidence use S, the immutable server commit selected by the receiving
  package. The final gate compares its tested SHA to that selection.
- The untouched UPM install workflow on both the minimum supported and current supported
  Editors, using a bare Git mirror of the exact receiving SHA. Each Editor resolves
  `?path=/MCPForUnity#<sha>`, and its native `OriginalManifestImportsAndResolvesDependencies`
  test checks the resolved Git commit, manifest digest, dependencies and Editor assembly.
  Both rows verify the Git subfolder and commit in Unity's package lock before the
  workflow returns the installed package SHA.
- The real E2E bridge using the receiving package and its installed immutable selected
  server archive, with smoke, EditMode and strict PlayMode legs. The reusable
  `require_native=true` input passes `--strict-playmode`, so any failing PlayMode
  leg fails the harness and qualification. Ordinary bridge runs keep their existing
  nonblocking PlayMode policy. Candidate checkout-server
  results do not substitute for this selected pair.
- Both AssetGen real domain reload probes, each in a fresh owned disposable project.
- Windows VFX file-lock sentinels in the existing protected `windows-vfx` environment.
- Actual Windows standalone Player builds and process execution using the existing
  Mono `standard` profile at the same receiving SHA. The reusable Player workflow receives
  `require_player_e2e=true`; unavailable policy or Windows serial credentials fail its
  prerequisite gate, and its independent checker must accept fresh persisted evidence.
- [Windows native package shapes](../../.github/workflows/unity-package-shapes.yml) at the
  exact receiving SHA. Unity 6000.0.69f1 exercises Sprite Atlas V1 and V2, Addressables
  1.1.5 and Project Auditor with and without its UPM package. Unity 6000.6.4f1 exercises
  the integrated Project Auditor with and without its optional rules package. Each
  row requires fresh NUnit XML, launch records and bounded process logs for every
  phase, plus each profile's package resolution receipt. The workflow retains the
  available evidence after failures and uploads the signed Editor provisioning
  receipts separately.
- The complete five-row selected-server unlocked distribution canary described above.

The final job runs even after dependency failure and requires every job to report actual
success. The bridge's reusable required-evidence gate rejects a missing or skipped native
matrix; the reload and VFX runners retain their required-case NUnit checks. The Player's
required gate checks both license admission and actual Player job success. A skipped,
missing, cancelled or failed required job cannot qualify the commit. License seats are
returned by the existing owners; qualification runs are not automatically cancelled on
new pushes, and the Linux reload runs after the bridge has settled. Player qualification
waits for both reload and protected Windows VFX completion. The two Windows package
shape rows start after reload, Windows VFX and Player have settled. They run one at
a time on fresh runners through the shared Windows license concurrency gate, attempt
to return each activated seat even if tests fail and require success on both rows.
Only complete success writes the qualified evidence summary, identifying the receiving
SHA, the required Windows Mono `standard` profile and the Windows package shape coverage.

An ordinary beta push with licensed execution disabled reports native qualification as
**SKIPPED** and does not run the final qualification job. Its other license-free checks
can still pass, but that is not release qualification. Explicit dispatch requests all
evidence and fails when policy, credentials or native execution is unavailable. Linux
callers forward only the four named Unity license secrets. The Player and package shape
callers forward only `UNITY_EMAIL`, `UNITY_PASSWORD` and `UNITY_SERIAL`. The package shape
workflow passes them only to private activation after checking the beta event and checkout
SHA. The Windows VFX caller explicitly
passes only `WINDOWS_VFX_UNITY_EMAIL`, `WINDOWS_VFX_UNITY_PASSWORD` and
`WINDOWS_VFX_UNITY_SERIAL`; the reusable contract requires all three names, and activation
remains inside the protected `windows-vfx` environment. Required secret declarations
verify name forwarding, while the existing activation helper rejects empty values.
The entry point has no PR or `pull_request_target` trigger.
Changes to the reusable Player workflow, its execution/evidence scripts, profiles and
pinned provisioning inputs select qualification on beta and offline workflow contracts on PRs.
Fork PRs retain their ordinary secret-free validation and never enter this qualification
path. A later receiving commit requires its own qualification; earlier PR evidence is
not reused as proof for it. Run URLs and artifacts must be inspected before any separately
authorized publication; this workflow does not change publication automation.

### Conservative fork-beta selection

The fork-beta caller checks the complete push range with `tools/ci_scope.py`. Only
modifications entirely within its exact tooling/reporting allowlist select `tools-only`:
all tool tests on all five Python minors plus Pylint. That profile omits server tests,
bootstrap, Unity and Codex interoperability. It does not filter individual test cases.
Product changes, shared fixtures, dependencies, CI definitions, unknown or mixed paths,
file additions/deletions/renames, missing history and unverifiable ranges select `full`.
Reduced validation also requires a completed successful fork-beta push run for the exact
previous commit. The wrapper's `Selected validation` gate records whether it delegated
native Editor, Player and UPM checks. When it delegated, the previous commit also needs
a successful `Require complete release qualification` gate on beta at that exact SHA.
Pending, failed, cancelled or unavailable predecessor results and wrapper attempts
without a recorded ownership decision fall back to full validation.
The existing push trigger also includes CustomTools and tool-reference documentation,
which are consumed by server regression tests. Unrelated documentation-only pushes
retain the existing workflow path filters.

`Selected validation` evaluates the classifier and the Python, Unity and Codex jobs.
A full run requires all three jobs to succeed. A `tools-only` run requires Python
to succeed and both Unity and Codex to report `skipped`. Failed classification,
cancellation and unexpected skips fail this gate. Manual runs, pull requests,
release callers and unspecified reusable
inputs retain full validation. The independent license-free compile workflow retains its
existing path/matrix policy. No branch-protection settings are changed automatically.

For full beta validation, `codex-interop.yml` checks out the caller's commit and
verifies the event SHA and Git checkout before starting the pinned Codex 0.172.0
binary. The isolated client exercises all five protocol, transport and sharing
cases and checks discovery and thread inventory reuse across MCP status pages.
The artifact name, job summary and `receiving_sha` in the execution receipt
identify the tested commit. The same workflow also supports pull requests and
manual runs.

The advisory performance report runs alongside `Selected validation` after the selected
test callers finish. The gate does not wait for artifact downloads, timing comparisons or
stage reporting. The overall workflow still waits for the report, and conservative
predecessor validation continues to require a completed successful workflow run.

### Performance investigation (2026-10-12)

The [baseline CI run](https://github.com/ykh09242/unity-mcp/actions/runs/38207027373)
spent 461.31 seconds in the Python 3.15 server suite and 85.43 seconds in the tool suite.
The server's 183 cases lasting between one and two seconds accounted for 238.67 seconds;
many exercise the real SDK in fresh processes to avoid legacy module stubs. Dependency
installation was a much smaller part of the critical path. Two bounded workers overlap these
isolated tests without dropping cases or supported interpreters.

Profiling the isolated HTTP suite found 149 complete tool registrations, largely repeated
schema construction. Local-control authentication and texture-budget fixtures now reuse
their invariant registered server per module while creating new ASGI apps/clients, call
ledgers and patched dependencies per case. On Windows/Python 3.15, these same 70 tests took
13.65 seconds before and 2.86 seconds after the fixture change (79% less elapsed time).
These local measurements are separate from CI timing and exclude profiler overhead.

A follow-up profile found 24 server registrations in the shutdown module. Reusing its
invariant registration reduces this to three while retaining 24 fresh applications and
per-case clients, owners and hub state. Heartbeat failure cases now await actual command
and heartbeat completion with the original deadline instead of always sleeping until it.
Across three serial Windows/Python 3.15 runs, the same 29 shutdown/heartbeat cases fell
from a 16.19-second median to 11.12 seconds (31% less elapsed time). Request-body and
admission-lock timeout assertions retain their original budgets, and heartbeat subprocess
isolation is unchanged. Tests that mutate registrations must construct their own server.

A third profile isolated repeated SDK schema parsing in remote-authentication,
instance-routing and request-body fixtures. These modules now prepare private tool
descriptor templates once and deep-copy matching descriptors into every fresh production
server. The factory matches declaration identity, registration options and supported
wrapper/signature/annotation state; changed or unfamiliar state uses the real SDK parser.
Production registration loops, resource registration, visibility, providers, apps, clients
and session managers remain independent. Public catalog, mutation-isolation and
changed-wrapper regressions verify this boundary.

On Windows/Python 3.14, the same 65 original cases took a median 15.108 seconds before
and 7.598 seconds after across three serial samples per state (49.71% less elapsed time).
The profile retained 59 server constructions and 60 app constructions while SDK parsing
fell from 3,363 to 570 calls. Both Python 3.14 and 3.15 retain all 515 HTTP cases and add
three regressions. These local timings exclude profiler overhead and do not predict the
full CI speedup. Removing a preflight child import showed no repeatable benefit, so that
experiment was reverted and its subprocess boundaries remain intact.

With that fixture optimization already present, the
[case-count control](https://github.com/ykh09242/unity-mcp/actions/runs/38271938238) and
[HTTP-first run](https://github.com/ykh09242/unity-mcp/actions/runs/38274998388) both passed
on Ubuntu 26.04 with two `loadfile` workers. Every server row retained the same 7,593
outer cases, including 24 expected skips, and 518 passing HTTP cases. Starting the long
HTTP wrapper first reduced the gap between the workers' final test completions:

| Python | Case-count finish gap | HTTP-first finish gap |
| --- | ---: | ---: |
| 3.11 | 32.060 s | 0.679 s |
| 3.12 | 26.370 s | 0.023 s |
| 3.13 | 24.693 s | 0.267 s |
| 3.14 | 26.682 s | 0.071 s |
| 3.15 | 20.814 s | 1.937 s |

The wrapper began 6.7-9.9 seconds after startup, instead of 164-234 seconds, and was
the first file executed on its worker in every row. The selected ten-job Python workload
span was 308 versus 291 seconds, with summed job time of 1,780 versus 1,728 seconds and
peak concurrency of ten in both runs. All original tool cases and outcomes remained;
the final run added ten scheduling/report regressions. These individual CI observations
support the reduced worker tail, but runner variation and changed tool inventories mean
they are not a controlled estimate of overall runtime or compute savings.

Use the uploaded JUnit reports and job-step timings for future comparisons. Do not sum the
outer HTTP wrapper duration and its child report when computing total elapsed time. Timing
varies with runner load; preserve test counts, outcomes, coverage and isolation when comparing.

The first compile harness optimization replaced three source enumerations per assembly
compilation with one and counted sources/references while writing the response file.
Three-run Windows medians fell from 2.650 to 1.620 seconds for a legacy fixture and 3.854 to
2.465 seconds for Unity 7; all 36 normalized response files were unchanged. Fixture setup was
only about 0.018 seconds, so mutable fixture directories remain isolated per case. These are
local shell measurements, not a prediction of Linux runner or full-pipeline improvement.

A further profile found repeated inventories across platforms and a shell subprocess for
each ordinary manifest reference. Source inventories now live for one script invocation,
and ordinary references resolve in the calling shell. Source membership and asmdef ownership
are fixed inputs during that invocation; subsequent invocations enumerate them afresh.
Each compile still checks listed source and reference files, invokes Roslyn and checks its
output. The same two legacy/Unity 7 fixture cases fell from a 9.723-second median to 7.487
seconds across three serial Windows/Python 3.15 runs per revision (23% less elapsed time).
All 36 normalized response files and ordered compiler calls matched; all 190 existing
compile cases remain alongside six new regressions. These synthetic harness timings are
separate from real Linux compiler and workflow measurements.

The compile matrix starts newer Editor versions first through `tools/compile_matrix.py`,
which uses the same complete manifest validation. Recent warm runs put the longest jobs
at the newer end of the matrix; starting them earlier reduces the expected final tail.
All versions and Windows, macOS and Linux defines remain covered, with at most three jobs
running concurrently. Scheduling code is separate from the hashed compiler preparation
scripts, so an ordering-only change does not invalidate compiler inputs. Runner scheduling
and cache state still affect the actual elapsed time.

The three-job default follows four sequential manual runs on commit
`f5e9e04a90fc2690905e02c2f302e9b62b2469b0`, using Ubuntu 26.04 image
`20260927.149.1`. Other validation runs had finished before this comparison. The order
was two, three, three, two to check execution-order effects. Every run passed all seven
versions with seven identical warm SDK cache keys and the same 258 ordered compiler calls,
source/reference counts and outputs across Windows, macOS and Linux defines.

| Run | Concurrent jobs | Compiler span | Summed compiler job time |
| --- | ---: | ---: | ---: |
| [2 A](https://github.com/ykh09242/unity-mcp/actions/runs/38246196973) | 2 | 286 s | 495 s |
| [3 A](https://github.com/ykh09242/unity-mcp/actions/runs/38246817070) | 3 | 232 s | 551 s |
| [3 B](https://github.com/ykh09242/unity-mcp/actions/runs/38247340289) | 3 | 219 s | 517 s |
| [2 B](https://github.com/ykh09242/unity-mcp/actions/runs/38247841508) | 2 | 292 s | 533 s |

Compiler span measures the first compiler job's start through the last one's completion.
The median fell from 289 to 225.5 seconds (22%); observed whole-workflow latency fell from
311 to 249 seconds (20%). Summed compiler job time rose from a median of 514 to 534 seconds
(4%). This small sample supports the shorter completion time, not a compute or billing
saving. Manual dispatch accepts only two or three concurrent jobs for future comparisons;
ordinary push/PR runs and unspecified or unrecognized input use three. Failure gates,
cancel-in-progress behavior and the complete compile matrix remain unchanged.

### Timing trends

Each Python matrix job turns its existing JUnit report into a compact JSON snapshot.
The warning-only `Python timing report` job downloads those small snapshots and compares
them with up to five recent successful runs of the same workflow, branch and event.
It never reruns tests or downloads historical coverage/HTML artifacts. Its read-only
Actions permission is granted only to classification/reporting jobs and the
reusable-workflow callers.

`python-performance.yml` contains the shared report job. The fork-beta caller opts into
`defer_performance_report` and invokes it outside the required test dependency path.
Direct Python workflow runs and release callers retain the default report after the Python
matrix. Report failures remain observational in both paths.

Comparisons require identical Python minor, runner OS/architecture and OS release, worker count, coverage
mode and test/skip inventory, including the nested HTTP inventory. At least three matching
samples are required. New snapshots also fingerprint each module's cases and outcomes, so
unchanged modules retain their baseline when another module changes. Legacy snapshots
without these fingerprints require a matching whole suite. Nested HTTP workload changes
invalidate its wrapper's baseline; when the wrapper cannot be identified, all enclosing-suite
module baselines are conservatively invalidated. A suite warns only when it is both 25% and
10 seconds slower than the median; the five slowest modules use 25% and 5 seconds. Module durations sum testcase
setup/call/teardown and are not wall time when workers overlap. Nested HTTP is displayed
separately without adding its wrapper time twice. Job summaries show the slowest modules
and cases. Missing, expired or unreadable history reports current measurements without
blocking the test gate. At upload time, successful Python jobs retain their JUnit reports,
XML/HTML coverage and individual timing snapshots for seven days; failed or cancelled jobs
retain available artifacts for 30 days. Compiler package-resolution artifacts follow the
same policy. Combined performance and stage reports remain available for 30 days, including
`python-test-timings`, so routine artifact expiry does not shorten the timing baseline.

Snapshots also record the actual OS release, `ImageOS`, `ImageVersion`, Python patch
version and default .NET SDK. OS release changes start a fresh baseline; older snapshots
without OS metadata are not assumed compatible. Weekly image builds and Python/.NET
patch changes remain visible in the report without continually resetting history.
SDK discovery for this metadata is bounded to five seconds and reports unavailable
information explicitly, without failing the test gate.

CI also opts into `tools/pytest_ci_timing.py` for same-host worker observations. Its raw
`test-worker-timings.json` accompanies JUnit artifacts; compact worker summaries are retained
in the combined report. Collection includes module imports. Setup, call and teardown are
measured independently, and remaining worker time includes scheduling waits and framework
overhead rather than claiming pure CPU idle time. The finish gap compares the last testcase
on each worker with the last testcase on any worker. Per-file protocol spans in the raw
artifact support scheduling investigations without changing case order or file grouping.
The HTTP child remains serial and its time is already included in the wrapper's protocol.

The plugin is inactive without `--ci-timing-output`. It preserves test failures, collection
errors and abrupt worker failures; incomplete observations are explicitly marked. Output
write failures cannot change the test exit status. Distribution and file-ordering policy
are part of the comparison context, so unknown or changed policies start a separate
baseline. To capture locally from `Server/`, with the existing environment:

```sh
PYTHONPATH=../tools uv run --python 3.14 --locked --extra dev pytest tests/ -n 2 --dist=loadfile --max-worker-restart=0 -p pytest_ci_schedule --no-loadscope-reorder --ci-first-file=test_http_security.py -p pytest_ci_timing --ci-timing-output=test-worker-timings.json -q -W error
```

The large-result interoperability tests attach SDK discovery, direct C# compilation and
child execution durations to JUnit. The report shows their call counts, totals and maxima,
plus the SDK/framework actually selected by the fixture, which can differ from the default
.NET SDK. Compilation remains once per module; all real C# writer and WebSocket cases
remain. Phase durations are already part of testcase time and are never added to suite
elapsed time. Failed subprocess phases retain their measurements; SDK enumeration now
has the same 30-second timeout as compilation. A past 15.145-second first-case spike did
not reproduce locally, so these measurements support diagnosis without claiming a cause
or an unmeasured speedup.

The report also records completed Pylint, cache and preparation steps from the current
workflow's read-only Jobs API. The fork report records stages after both callers finish,
even when its timing comparison or snapshot download fails. The independent compile
workflow has a small warning-only report after its compile matrix.
Their `ci-stage-timings` and `compile-stage-timings` JSON/Markdown artifacts last 30 days.
Stage observations have one-second API precision, include result status and do not compare
unlike cold/warm paths or gate tests. API outages never turn a failed selected check green.

The existing combined reports additionally select the complete Python matrix or compiler
matrix as an explicit workload. Workload span is the first selected job's start through
the last selected job's completion; summed job-seconds include each selected job's setup
and post steps. Average and peak concurrency use overlapping job intervals. These metrics
exclude gates, reporting and unrelated jobs, and are neither full workflow latency nor
billed minutes. The report retains exact selected job IDs, timestamps, attempts, exclusions
and platform labels. Missing jobs, mixed attempts and incomplete cohorts are not compared.

Workload history reuses the bounded artifact lookup. Comparisons require matching workflow,
branch, event, job/platform inventory and workload selection; Python selection includes test
and nested HTTP inventories. Compiler history also matches the configured concurrency
reported by the workflow. An unknown policy is displayed without a baseline, since measured
peak concurrency cannot establish the intended limit. Legacy records without workload
metrics are skipped. A warning requires two consecutive comparable increases against at
least three earlier successful samples: 25% and 10 seconds for workload span, or 25% and
30 seconds for summed job time. All such warnings remain outside the validation gate.

For offline inspection from the repository root:

Create snapshots on the test host with the same Python interpreter that ran the tests.
For downloaded CI evidence, inspect the saved timing snapshot/report directly rather than
attaching the local machine's environment to historical JUnit results.

```sh
python tools/ci_test_performance.py snapshot --junit Server/test-results.xml --python 3.15 --suite tools --workers 2 --output .tmp/test-timings/3.15-tools.json
python tools/ci_test_performance.py report --current .tmp/test-timings --output .tmp/performance-report
```

### Workflow validation

The independent `Workflow validation` workflow checks every workflow on relevant pushes
and pull requests. Run the same gate locally with Python 3.11 or newer:

```sh
python tools/check_workflows.py --download
python tools/check_workflows.py
```

The first command downloads actionlint 1.7.12 only when its archive is absent. Every run
verifies a committed SHA-256 checksum and recreates the executable in a temporary directory;
subsequent runs work offline. The archive stays in `.tmp/actionlint/`. Optional workflow
paths restrict local checks. No globally installed actionlint is used. Native workflow,
expression and reusable-workflow checks are enabled; optional ShellCheck/Pyflakes integrations
are disabled consistently across local and CI hosts. Python correctness lint remains separate.
The existing configuration adds only the verified Ubuntu runner label missing from this
actionlint release. See [actionlint usage](https://github.com/rhysd/actionlint/blob/v1.7.12/docs/usage.md).

### Windows hermetic regressions

The required Windows hermetic gate executes 68 cases with no skips, including the HTTP
wrapper's owned subprocess exit/output checks, timeout output modes and controller,
worker and grandchild termination. It uses synthetic processes without Unity or a license.
Run it locally with `python tools/check_windows_regressions.py --output .tmp/windows-hermetic`.
Its JUnit inventory rejects missing, skipped, failed or errored cases.

### Credential store assurance

`credential-assurance.yml` runs when a pull request to `main` or `beta`, or a
push to `beta`, changes the key store, its fixtures or their workflow contract.
Each operating system runs two .NET 9 fixtures against temporary stores and
synthetic child programs. They check concurrent first use, preservation of
derivation material, complete authenticated ciphertext, process cleanup and
explicit failure when credential removal cannot be confirmed. The Windows
fixture also exercises file sharing conflicts during publication. Synthetic
credential material stays in the runner's temporary directory.

## Unity

[`unity-versions.json`](../../tools/unity-versions.json) is the authoritative matrix consumed by
the compile and licensed-test workflows. Keep supported/LTS rows when adding a new preview.
Track the current beta and alpha releases; retire superseded preview rows when advancing
those channels instead of retaining every earlier alpha from the same release family.
Stable rows pin GameCI images by digest; preview rows pin official Editor/module downloads by
version, size and publisher integrity metadata. The Unity 6 images and the preview base use
GameCI 4 on Ubuntu 24.04. The 2021.3 and 2022.3 compatibility rows use their pinned GameCI 3
images. The local Unity test project and package support floor are independent of the CI pins.
[GameCI Docker 4.0.0](https://github.com/game-ci/docker/releases/tag/v4.0.0)

[`compile-check.sh`](../../tools/compile-check.sh) compiles each matrix version with Windows,
macOS and Linux platform defines, including runtime, Editor, custom Roslyn and test assemblies.
[`unity-ci-packages.json`](../../tools/unity-ci-packages.json) selects the matching package
profile. Validate actual archive layouts, bundled compilers and references before adding a new
major version; a new version number alone does not establish compatibility.

Unity 7 is currently represented by the official `7000.0.0a20` alpha. The CoreCLR profile
targets the package's C# 9 and .NET Standard 2.1 compatibility level. Treat language and API
upgrades separately and verify them against the corresponding release's real inputs.

The Unity 7 profile uses the archive's bundled SDK and .NET Standard 2.1 references for both
Editor and runtime assemblies. It compiles the bundled uGUI runtime and Editor sources before
their consumers. Its cache validates those source inputs, and its defines select CoreCLR.

Unity 7 a20 ships Test Framework 1.9.0. Its Editor test runner reads portable PDBs and writes
test protocol JSON using Unity's .NET Standard 2.1 BCL extensions. The cache copies the
published `BCLExtensions/TargetingPacks/netstandard2.1/ref` directory, validates the required
DLLs, and binds the [TestRunner reference manifest](../../tools/compile-refs/7000.0/EditorTestRunner.txt)
to the a20 cache key. Only the vendor Editor TestRunner compile includes these references.
When advancing the alpha pin, inspect the new bundled Test Framework asmdefs and the
targeting pack's `FrameworkList.xml`, verify the extension DLL dependencies against the
base references, and update the qualified version after license-free compilation.
[Unity compilation pipeline](https://github.com/Unity-Technologies/UnityCsReference/blob/7000.0/Editor/Mono/Scripting/ScriptCompilation/CompilationPipeline.cs)

Camera render fixtures subscribe to the active pipeline's events. Unity 7 uses the
Scriptable Render Pipeline's per-camera begin and end hooks. Earlier Editors also use the
Built-in Render Pipeline callbacks when that pipeline is active. The fixtures count
renders from the camera under test and verify that the observer sees a real render before
using it to assert the absence of rendering.
[Unity render pipeline callbacks](https://docs.unity.com/en-us/engine/7000.0/script-reference/unityengine/rendering/renderpipeline/render)

The native-execution policy and license gate stay explicit. A skipped licensed-test job is
not runtime test evidence, and a successful compile is not proof that an Editor session was
executed.

### PlayMode bodies and domain reload

The existing licensed Unity matrix has one EditMode execution and two PlayMode executions
per supported version. PlayMode varies domain reload `on`/`off` while retaining scene reload.
The job-level license policy is unchanged. Adding these rows does not establish that any
row executed, and a skipped row provides no PlayMode assurance.

`PlayModeEvidenceSettings` applies an explicit `--mcp-playmode-reload on|off` before the test
runner starts. `--mcp-playmode-session` supplies a fresh 32-hex nonce. The required body asserts
that it is actually playing, that the Editor setting matches the request and that a per-domain
identity actually changed (`on`) or stayed the same (`off`) across the transition. Its NUnit output
records the nonce, mode and actual Unity version. `check_unity_playmode_evidence.py` requires
that body plus the four observation bodies to pass. Skipped, missing, duplicate or stale
evidence fails the gate. A headless screenshot body can pass by verifying explicit capture
unavailability; that result is not rendered screenshot evidence.

The settings hook restores prior values on orderly Editor shutdown, including failed test
runs. An external runner reusing a warm isolated project must additionally snapshot
`ProjectSettings/EditorSettings.asset` and restore it in its own cleanup after its owned Editor
has exited, including cancellation or forced termination. A killed process cannot execute
managed cleanup. Never use a developer's open project for this matrix.

For a local licensed execution, pass these arguments to the existing isolated-project runner:

```text
-runTests -testPlatform PlayMode -testCategory playmode_evidence
--mcp-playmode-reload on --mcp-playmode-session <fresh-32-hex>
-testResults <fresh-results.xml>
```

Repeat with `off`, a new nonce and a new results file. Then check each actual result:

```sh
python tools/check_unity_playmode_evidence.py <fresh-results.xml> --runner-outcome success --session <fresh-32-hex> --reload on --unity-version <actual-version>
```

### Windows Player backend evidence

Windows Mono remains the default. Explicit scenario builds accept `--mcp-scenario-backend
il2cpp`; the backend is selected only for the build and restored afterward. The fixture
builder accepts the same flag. Builds refuse missing backend modules before output creation.
The temporary build assets contain a linker preservation rule for the scenario runtime's
reflection-based JSON models; ordinary builds do not acquire that rule or the scenario define.

The Player assurance workflow accepts `backend: mono|il2cpp` (or `player_backend` through the
parent workflow). Both choices use the existing licensed-execution policy and Windows serial
credentials. IL2CPP explicitly adds only the pinned `windows-il2cpp` module from
`tools/unity-windows-il2cpp.json` to the owned CI Editor. Download size, official integrity and
Windows publisher signature must pass before installation. The job retains module installation
logs and a receipt. Selection does not enable licensed execution or establish a successful run.

The same assurance profiles and cancellation/finalization gates apply to both backends:

```sh
python tools/run_play_scenario_player_e2e.py --editor <Unity.exe> --project <owned-project> --output <fresh-evidence-root> --session-id <fresh-session> --source-revision <revision> --profile standard --backend il2cpp
```

Initialize the evidence root with the existing `--initialize --profile standard` command first.
The launcher records its actual host separately from the bundle's backend declaration. Native
reports must independently identify the same platform and backend. A Mono run cannot satisfy
an IL2CPP selection. Reuse the same fixture/profile for parity and retain both evidence roots.

Linux and macOS executable layouts and host guards are represented for future native validation;
their build, signal/cancellation and graphics behavior remains unverified. This delivery's native
Player verification scope is Windows. Headless screenshot unavailability stays explicit, and
compilation with another OS's defines does not establish execution on that OS.

### Optional package integrations

The separate optional profile in `tools/unity-ci-packages.json` enables Cinemachine 3,
ProBuilder 6, Input System, URP/Core volumes and VFX Graph on the reviewed Unity 6000.0
matrix row. `optional-matrix` selects that row from the existing version manifest; it
does not introduce a second Editor version pin or claim coverage on every matrix version.
Registry versions are pinned and checked against the registry archive digest, package
minimum Editor versions and the complete dependency closure. Graphics packages come from
the selected Editor's BuiltInPackages. The generated project enables both input backends
and Input System test helpers without changing the source project's settings or manifest.
The profile also stages the official uGUI package's TMP Essential Resources into the
generated project, retaining font/settings GUIDs. It excludes example resources and
rejects archive path escapes or collisions with existing project assets before writing.

`optionalPackageInputs` runs without license secrets and always retains the successful
package resolution receipt as `optional-package-resolution-<version>`. When
`UNITY_RUN_LICENSED_TESTS` is `true`, it also archives and uploads the prepared source
project for licensed consumers, preserving package modes and relative `file:` references.
With native execution disabled, the dependency checks still run but the unused large
archive and upload are skipped. Opting in without usable credentials still prepares the
archive; the separate license gate decides whether native execution can proceed.
This proves package preparation only. The small reference-compiler cache lacks graphics
package sources and cannot substitute for the complete Editor image in this job.

Licensed `optionalIntegrations` jobs execute the fixtures listed in
`tools/unity-optional-tests.json` in separate Editor processes. Their Library cache is
isolated from the base profile. `check_unity_test_results.py --require-test` requires each
listed method to appear as an actual passed NUnit case; every parameterized variant must
pass. Missing, ignored or skipped required cases fail even when unrelated cases pass.
Each job retains NUnit XML, Editor logs and the package resolution receipt. These tests
exercise package APIs and mutation boundaries, not rendered image quality or user scenes.
Coverage includes native ProBuilder creation/conversion/UVs, volume texture references,
TMP font sizing and Undo, and shared-font preview preservation. The renderer-feature
tests temporarily activate their own URP asset/renderer and restore the original pipeline
selection afterward. Installing URP alone would leave those tests skipped.
Linux CI requires the platform-independent methods. To run the Windows VFX
file-lock cases, dispatch **Windows VFX Assurance** from the protected `beta`
branch. GitHub exposes manual dispatch after the workflow exists on the default
branch. Restrict the `windows-vfx` GitHub Environment to the `beta` branch,
set `UNITY_RUN_LICENSED_TESTS=true`, and store `WINDOWS_VFX_UNITY_EMAIL`,
`WINDOWS_VFX_UNITY_PASSWORD` and `WINDOWS_VFX_UNITY_SERIAL` in that environment.

The hosted Windows job verifies the dispatched SHA, installs the signed Editor
pinned in `tools/unity-player-e2e.json` (6000.0.69f1) and prepares the reviewed
`unity-six-lts` packages in an isolated project. Passing requires a successful
Editor exit and a fresh passing NUnit result for every method in
`vfx-graph.requiredTestsWindows`. The workflow attempts to return the license
after the run. Its artifact retains the NUnit XML and installation and package
receipts for 14 days, labelled with the commit and run attempt.

Fork beta pushes enter through `fork-beta-tools.yml`, including changes limited to test
sources or package profiles. The upstream beta release caller remains upstream-only, so
mixed product/tooling pushes do not start the same Unity workflow twice on a fork.

### Configure the Unity license

In the GitHub repository, open **Settings > Secrets and variables > Actions** and create
repository secrets with **New repository secret**. Keep `${{ secrets.NAME }}` references
in YAML; enter the actual values only in GitHub's secret fields.

| Secret | Personal | Pro |
| --- | --- | --- |
| `UNITY_EMAIL` | Unity account email | Unity account email |
| `UNITY_PASSWORD` | Unity account password | Unity account password |
| `UNITY_LICENSE` | Entire activated `.ulf` file contents, not its path | Not required |
| `UNITY_SERIAL` | Not required | Serial issued by Unity |

For Personal, activate the license in **Unity Hub > Preferences > Licenses > Add > Get a
free personal license**. GameCI documents the Windows license file at
`C:\ProgramData\Unity\Unity_lic.ulf`. Follow its
[current activation guide](https://game.ci/docs/github/activation/) if the file is absent.
Do not commit or attach license files. For an intentionally enabled native run, set
`UNITY_RUN_LICENSED_TESTS` to `true` and rerun the latest workflow after registering the
secrets. The gate requires email and password plus either license contents or a serial;
the Editor activation step still verifies whether those credentials are valid. Fork PRs
do not receive repository secrets and retain an explicit native-test skip.

### Diagnose activation failures

Personal secrets use the complete, unchanged XML from the Hub-generated `.ulf` file,
including its opening and closing tags. Do not wrap it in quotes or paste an `.alf`
activation request. Register credentials for the account that issued that license.
The secret-presence gate does not validate activation or choose a license based on other
machines signed in to the same account. The pinned GameCI CLI chooses a configured
serial before a license file; Personal does not need `UNITY_SERIAL`.

For Personal-only CI, omitting `UNITY_SERIAL` does not isolate a mixed account from its
other entitlements. The pinned CLI can fall back from file activation to account login
when machine bindings differ. Its modern-client account path uses
[`--activate-all --include-personal`](https://github.com/game-ci/cli/blob/ea4877aaf5687239842efbb5d5e6fe1c457493ca/dist/platforms/ubuntu/steps/resolve_unity_path.sh#L49),
which does not select Personal exclusively. Before enabling native jobs with that
fallback, use an account configuration restricted to Personal or obtain a Unity-supported
way to select only Personal. Do not try credentials-only activation on a mixed account
as a supposedly Personal-only diagnostic.

Both licensed jobs prepare `$HOME/.local/share/unity3d/Unity` before GameCI mounts the
host home at `/root`. This supplies the parent directories required for Editor preferences
and license storage. It does not renew a license or resolve a rejected license timestamp.

Read the first failure in the Unity runner step before interpreting result-upload errors:

- [GameCI CLI v0.1.86](https://github.com/game-ci/cli/releases/tag/v0.1.86)
  retries transient activation failures up to 12 total attempts. If the bridge
  reports a missing license file after seat assignment, check the return step
  and the account's seat inventory before another run. A seat may still be held.
  An unavailable seat is a separate failure. The bridge withholds raw licensing logs.
- `Code 500` with `No ULF license found` / `Token not found in cache` reports unavailable
  license state; inspect the subsequent activation attempt before judging the final cause.
- `Code 400` with `TimeStamp validation failed` during manual file activation means Unity
  rejected that attempt. The message alone does not establish expiration, clock skew or
  a conflict between Personal and Pro licenses on the same account.
- If activation fails before tests start, missing NUnit XML is a consequence. Keep the
  result gate failing; do not mark a skipped or unstarted suite as successful.
- `Unable to find image ... locally` can precede a successful Docker pull. Check the pull's
  final status and the later Unity failure instead of treating that line alone as the cause.

If an existing Personal file is rejected, repeat the explicit Hub activation step in the
[GameCI guide](https://game.ci/docs/github/activation/#setting-up-your-unity-license), then
replace the secret with the newly issued file. Updating a secret with the same old file
is not a renewal. If a newly issued file also fails, consult
[Unity license troubleshooting](https://docs.unity3d.com/6000.6/Documentation/Manual/ActivationFAQ.html)
or Unity Support; retain sanitized diagnostics and do not attach credentials or license files.
After changing credentials, verify one licensed job before rerunning the remaining matrix.

## Warning policy

Repository-owned Unity assemblies compile with warnings as errors. The existing CS1701/CS1702
reference-facade exceptions remain. Bundled `UnityEditor.TestRunner` suppresses CS0169/CS0649,
matching native Unity's unused-field policy. The historical `6000.0.84f1` build has an explicit
CS0618 exception for UTF 1.6.0's obsolete Switch host-I/O call. The package and its tests
compile under the repository warning policy.

The documentation build disables Node's experimental Web Storage because static rendering
does not need file-backed browser storage. Only the pinned Pages deploy action filters DEP0040
while its bundled code still imports `node:punycode`; other diagnostics remain visible. Remove
that exception when the action fixes its dependency. These are scoped vendor/runtime policies,
not a claim that third-party source has been repaired.

The website pins a nested `encoding-sniffer` override for search-local's Cheerio dependency to
remove deprecated `whatwg-encoding`. Dependency contracts exercise its CommonJS API and HTML
buffer/stream decoding. Reassess the override when Cheerio publishes the newer dependency.

The npm audit output remains enabled. As of 2026-10-08,
[GHSA-vfj7-8cjw-p6xm](https://github.com/advisories/GHSA-vfj7-8cjw-p6xm) affects `braces` through
3.0.3 and has no published fix. npm also counts its affected parent dependencies, so multiple
high-severity entries can refer to this single advisory. The existing braces contract test
demonstrates the library's explicit `maxLength` option; it does not install a guard in every
transitive caller. Keep this limitation visible, recheck upstream releases, and review the
dependency paths instead of applying npm's suggested breaking downgrade automatically.
The checked deployment uses these packages during site generation and publishes static files;
repository and plugin glob configuration remain inputs to review.

## Release evidence attribution

The [fork release guide](../../website/docs/contributing/releases.md) defines two small tables for component inputs and actual capability evidence. Validate a prepared fork release body with `tools/check_release_evidence.py`; it reads local committed inputs and saved records without starting jobs, fetching history or publishing a release. This adds no dedicated CI workflow.

The Unity package commit, its selected immutable server archive and its independent skill revision can differ. A workflow's API head SHA is retained separately from the full actual checkout SHA printed by its checkout step; PR merge tests and earlier receiving commits do not automatically verify the release target. Executed CI checkout and execution roles must use the identical complete saved job log, so a checkout snippet cannot be grafted onto another execution. A trigger head differing from a legitimately tested PR merge commit is not itself a refusal; the actual execution checkout controls attribution. Source maps containing only selected local files are historical-only because matching entries do not prove that required sources, tests, metadata or configuration were included.

Keep compilation, package preparation and native execution distinct. A successful parent workflow or prepared dependency cache cannot turn skipped native jobs into passes. A successful native evidence row requires coherent NUnit records, a matching Editor invocation and log, and a successful runner and originating job, including all applicable required-case gates. Use the [release guide's result format for all-pass runs and runs with expected platform skips](../../website/docs/contributing/releases.md#record-successful-test-runs-with-skips). A passing family inside a failed combined batch remains historical factual evidence with aggregate disclosure.

Current CI release evidence also requires the execution association described in the
[release guide](../../website/docs/contributing/releases.md#associate-execution-and-saved-outputs).
Wrapped commands emit completion from their own step; native actions use distinct fresh
reservation and later observation steps, retaining exact NUnit/Editor-log digests. The
checker uses the actual REST job steps and run attempt without treating a workflow job key
as a numeric job ID. Older unassociated evidence is explicitly historical and visibly
limited, never silently credited as a current result. Offline export retains these same
records and acceptance rules.

The checker accepts only its documented GitHub Actions, pytest/JUnit, Unity/NUnit and historical local-native formats. Unsupported manual/live executions retain their original evidence in ordinary release prose outside the checked block; they must not be relabelled as not-run. Human review still owns whether the selected tests substantiate a capability and whether public evidence remains available. No release or tag is authorized by a successful notes check.

## Reference material

- [Unity alpha releases](https://unity.com/releases/editor/alpha)
- [Unity October 2026 CoreCLR update](https://discussions.unity.com/t/coreclr-scripting-and-net-update-october-2026/1738338)
- [GitHub matrix jobs](https://docs.github.com/en/actions/how-tos/write-workflows/choose-what-workflows-do/run-job-variations)
- [GitHub workflow runs API](https://docs.github.com/en/rest/actions/workflow-runs?apiVersion=2022-11-28)
- [GitHub workflow jobs API](https://docs.github.com/en/rest/actions/workflow-jobs?apiVersion=2022-11-28)
- [GitHub workflow artifact retention](https://docs.github.com/en/enterprise-cloud%40latest/actions/tutorials/store-and-share-data)
- [Pinned setup-uv inputs](https://github.com/astral-sh/setup-uv/blob/c18668ad3cf93ea998bef934396af7bb5c839dc7/action.yml)
- [Node 26.10 command-line options](https://github.com/nodejs/node/blob/v26.10.0/doc/api/cli.md)

## Optional dependency input cache

`optionalPackageInputs` restores immutable dependency inputs independently of the license
policy. The cache contains complete Editor package directories from the validated optional
dependency closure, including transitive modules, from the version-matching, digest-pinned
test Editor image. It also retains exact official-registry package trees and an integrity
receipt. It contains no prepared product package, test project, Unity `Library` or credentials.
Both paths call the normal package preparer and freshly copy the current
product/test sources, preserving Unity metadata and registry executable file modes.
Cold preparation reads the complete stopped-image inputs first to establish the closure,
then publishes only the selected directories; resources, metadata and empty directories
inside each selected package are preserved. Receipt schema 2 records exact Editor package
membership and invalidates older full-image cache keys.

The exact key includes the selected validated Unity row and matching base/optional package
profiles, shared schema/module requirements, product/project package manifests, and all
preparation scripts plus the Editor Dockerfile. JSON inputs are hashed canonically, so
whitespace and object-key order do not invalidate dependencies. Changes to unrelated Unity
rows or package profiles also preserve the selected key; invalid manifest data and ambiguous
profile matches still fail validation. Relevant package pins, image digests, resource
requirements or preparation-script bytes continue to invalidate the key.
Source-body changes reuse dependencies while still staging the changed source. There are
no broad restore keys. A restored receipt must match the expected input identity and the
complete file/directory inventory, including SHA256 hashes and modes. Archive SHA256
provenance remains in `resolved-packages.json`. Package identity, minimum Editor versions,
transitive dependency closure and required reference/resource inputs are checked every run.
A warm cache never skips the preparation job or turns native integration tests into a pass.
The freshly resolved Editor closure must also agree exactly with the receipt's membership.

The workflow uses the separately pinned `actions/cache/restore` and `actions/cache/save`
actions. Restore sets `TAR_OPTIONS=--same-permissions` so GNU tar preserves the publisher
modes required by the exact integrity receipt instead of subtracting the runner umask.
PRs and manual runs restore/read; saves require a successful preparation during a
`beta`/`main` push with the current triggering source. Cache entries are immutable. A corrupt,
partial or mismatched restore fails closed with its exact key in the error; delete that exact
Actions cache entry and rerun, or change the cache schema after changing its contract. For
local recovery remove only `.unity-ci/optional-inputs/VERSION`, never source directories.

```sh
python tools/unity_ci_package_cache.py identity 6000.0.86f1
python tools/unity_ci_package_cache.py prepare 6000.0.86f1 --output .unity-ci/optional-6000.0.86f1
```

The output directory must be new and isolated. A cold run needs Docker and registry access;
a warm run hashes restored inputs and prepares source without pulling an Editor image or
downloading packages. Neither path launches the Unity Editor. See the
[GitHub dependency caching reference](https://docs.github.com/en/actions/reference/workflows-and-actions/dependency-caching)
for branch access and immutable cache behavior.

### Cache retention

Run `tools/ci_cache_retention.py` from an up-to-date checkout after CI finishes when
repository cache usage grows. Its default is a read-only JSON plan. Only recognized
Unity compiler and optional-input cache namespaces on the selected branch are eligible.
The tool derives current keys from the same validated manifests and identity helpers as
CI, preserves the current and immediately preceding distinct key for each active Unity
version, and leaves unknown namespaces, future schemas and other refs untouched. If a
current key has not been published, the entire version group is preserved. Newer,
unconfirmed generations are also preserved. Older generations and retired Unity versions
must be at least 24 hours old and unused for at least 24 hours before they qualify.

```sh
python tools/ci_cache_retention.py --repository ykh09242/unity-mcp --ref refs/heads/beta --output .tmp/ci-cache-plan.json
# Inspect candidate IDs, keys, sizes and preservation reasons before applying.
python tools/ci_cache_retention.py --repository ykh09242/unity-mcp --ref refs/heads/beta --apply-plan .tmp/ci-cache-plan.json
```

The repository must match the checkout's explicit GitHub `origin`, not `gh`'s implicit
repository, which can resolve to the upstream of a fork. The selected branch and local
HEAD must match the live origin ref, and cache identity inputs must be tracked and clean.
Apply accepts a reviewed plan no older than one hour, rechecks full paginated cache and
active-workflow inventories, and deletes only still-eligible exact IDs. These checks repeat
before each deletion. Incomplete API responses, source drift, active runs and changed
candidate metadata stop deletion; partial progress is reported per deleted ID so a new
plan can be generated. Current/previous caches are protected independently of their age.
This on-demand tool does not change GitHub's repository-wide cache quota or eviction rules.
