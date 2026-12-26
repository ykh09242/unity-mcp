# Pillow and visual checkpoints, December 26, 2026

Keep `pillow>=13.0.0,<14` and the 13.0.0 lock. The [PyPI release](https://pypi.org/project/pillow/13.0.0/)
was both the newest stable release and the newest compatible one at review time.
There were no intervening releases since `ccb697ed4`. The [registry metadata](https://pypi.org/pypi/pillow/13.0.0/json)
reported Python >=3.11, MIT-CMU and no withdrawal. All 82 wheel digests and the
source archive digest appeared in the candidate `Server/uv.lock`. This checks
published SHA256 metadata. Local execution covered the Windows x64 CPython 3.14 wheel.

## Advisory and release decisions

[GHSA-rr9w-vmjp-9cg9](https://github.com/advisories/GHSA-rr9w-vmjp-9cg9)
(December 21, updated December 22) covers versions through 13.0.0 and lists no
patched release. The affected integer operations require `ImageMath`. A static
scan of tracked Python files for `ImageMath|_imagingmath|lambda_eval|unsafe_eval`
found no matches. The comparison code uses `ImageChops` on 8-bit channels.
Keep tracking the advisory and recheck before adding image arithmetic or
adopting a patched wheel. Downgrading remains inside the affected range.

The [13.0.0 release notes](https://pillow.readthedocs.io/en/stable/releasenotes/13.0.0.html)
describe the following behavior already present in the baseline.

| Upstream change | Project decision and check |
| --- | --- |
| Saving mode `I` as PNG no longer clips 32-bit samples automatically. | The heatmap and diff writers emit RGB. Grayscale 16-bit fixtures use `I;16` explicitly. |
| Fixed selected 16-bit filters, conversions, drawing and offsets. | These changes do not preserve all samples through conversion to 8-bit RGBA. Keep the IHDR depth check before comparison in `_load_png`. Retention checks original hashes and dimensions independently. |
| Optimized palette conversion and `ImageChops.difference`. | Exercise exact pixel counts with grayscale, RGB, indexed and RGBA files. No performance threshold was measured. |
| Changed palette output with explicit `bits`, APNG frame palettes and alpha-aware resizing. | Comparisons accept a single frame at the declared size. The output writer supplies no palette or `bits` argument. No resampling or animation support was added. |

## REPORT-62 checks

The [visual checkpoint contract](../play-scenario-regressions.md#compare-visual-checkpoints)
and the December 26 fixes in [the improvement record](../improvements.md#december-26-earlier-implementation-ledger)
remain in force. A static scan of non-test Python files for
`from PIL|import PIL|Image\.open\(|_load_png\(|compare_visual\(` returned
15 lines across five files. The two PNG-only opens verify and decode the same
bytes. The four comparison calls and separate retention call are covered below.
`tools/run_shader_variant_pair.py` checks a fixture-owned 64 x 64 RGBA frame
against readback bytes and uses no comparison policy.

| Entry point | Executed on temporary files |
| --- | --- |
| `compare-visual` | Identical 8-bit L, RGB and palette files exit 0. A one-level change to one pixel exits 1 and counts exactly one pixel. Grayscale, RGB, grayscale-alpha and RGBA 16-bit pairs exit 2 with `not_comparable`. |
| `compare-visual-reports` | Matching 8-bit reports pass. A correctly fingerprinted 16-bit candidate paired with an 8-bit reference exits 2 and identifies the precision limit. |
| Regression profile admission and execution | A 16-bit reference prevents launch. A successful simulated Player with a 16-bit candidate leaves the visual gate unavailable, exits 2 and writes no diff directory. Equal and changed 8-bit candidates preserve the pass and fail results. |
| Checkpoint retention | Both 8-bit and 16-bit files survive initial retention and leave with the owning child on eviction. Hash mismatches prevent deletion. |

On Windows x64, Python 3.14.11, Pillow 13.0.0, Click 8.5.1 and Pydantic 2.14.4,
the original selection passed 115 tests. With the five added cases, 120 passed
on each of FastMCP/MCP 4.2.10/2.4.0 and 4.2.11/2.4.1. The selection was
`Server/tests/test_play_scenario_{analysis,visual_reports,regression_visual,checkpoint_retention,html}.py`.
The [Python workflow](../../.github/workflows/python-tests.yml) includes these
files in its Server suite for matching pull requests. Four separate shader
fixture checks passed in the candidate environment with warnings treated as
errors. They use synthetic images and do not launch the native shader fixture.

Native Unity HDR capture depth and replay of retained real Player checkpoints
remain open under REPORT-62. Read the saved PNG header on each runtime and
compare a retained capture against a matching and a changed reference. These
local tests do not establish hosted CI or other platform results.
