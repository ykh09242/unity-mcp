# Unity MCP repository guidance

Read the ancestor workspace guidance and any guide on the target file's ancestor path.

## Language

- Write repository documentation and skills in English; keep literal Hangul out of documentation.
- Scripts, tests and UI strings may contain literal Korean, including translations and Unicode regression fixtures. Unicode escapes are optional; preserve the intended text and test coverage.

## Formatting

- [docs/FORMATTING.md](docs/FORMATTING.md) owns formatter versions, source scope, setup and commands. Root `.editorconfig`, `ruff.toml` and `.config/dotnet-tools.json` are the canonical machine settings.
- Keep touched/new authored scripts consistent with those settings. Check the changed scope with `python tools/format_scripts.py --check`; use explicit file arguments for a narrower task.
- Repository-wide formatting requires an explicit request. Keep broad formatting separate from functional changes and preserve other contributors' edits. Do not commit, reset or discard work without authorization; staging already-authorized work does not require a separate approval.
- Do not format generated references, Unity metadata/assets, third-party code, caches, or `.env*`. Regenerate owned references with their generator.
- Formatting is separate from correctness checks. Preserve literal payloads, templates, fixtures, shell heredocs and PowerShell here-strings; do not apply blind whitespace replacement to source.

## Verification

Use the existing Python environment and relevant checks. `tools/lint_python.py` runs correctness lint; formatting does not replace it. Compilation is distinct from native Unity execution. Do not launch Unity, install optional packages, or mutate sibling projects merely to verify formatting or documentation.

## Improvement reviews

- Start project improvement reviews with [the improvement record](docs/improvements.md). Compare its baseline and open items with subsequent commits and implementation evidence. Prioritize unfinished work, untested branches and callers affected by those changes.
- Update the record after a review or a fix to a listed item. Keep stable item IDs, the reviewed revision, actual coverage and exclusions. Record the trigger, observed behavior, affected paths, proposed fix and acceptance check. Keep optional proposals and unverified paths identifiable. When revisiting a closed item, identify the earlier passing case and the new evidence that changes its scope or status.
- Close an item after tracing the same cause through related callers, readers, writers and recovery paths. Record which variants share the fix, which have a justified different contract and which still need evidence. Verify the triggering case and a valid neighboring case at the relevant public boundary, including persisted or reloaded state when applicable. Record the fixing revision and results, and keep any unverified affected variant open.
- Put the latest disposition and its comparison revision at the top of the record. Reconcile independent reviews by cause after all assigned areas report. Retain each earlier passing case alongside the new input or observation that changes the decision.
- Before reviewing, list the record's open, unconfirmed and optional IDs and run `git log <reviewed revision>..HEAD` against the record's latest revision. Reproduce each open item at the new revision before reporting it again, and state when no product code changed since the last entry.
- Give each new finding a fresh ID in its family (`EDIT-`, `OPS-`, `SCRIPT-`, `INPUT-`, `CLIENT-`, `SETUP-`, `OPT-`, ...). Never reuse or renumber an ID. Label every observation as executed, natively executed or static trace, and record the environment that limited it.
- Same-type completion check: when a fix addresses a shared mechanism (a resolver, save call, quoting helper, line rule or renderer), search the repository for every caller of that mechanism and of equivalent spellings, and classify each as fixed, different contract with a reason, or open. Where the pattern is lexically detectable, add a test or check that fails when a new unclassified caller appears. An item whose same-type scan is incomplete or whose native verification did not run stays open, even when its triggering case is fixed.
- Use the affected entry points and representations as the closure checklist. For each candidate, identify the producer, consumer and last point where the original input or identity is still available. Record an observed failure, a passing control, a different contract with a reason, or an explicit coverage gap. For timing or persistence defects, check both sides of the relevant handoff or save.
- When fixes reach the reviewed branch through a squash, read the last independent review and the last integrated product revision in [the improvement record](docs/improvements.md). Update its latest disposition with both comparisons, their tree IDs and any working-tree changes that affect the evidence.
- For each shared cause, record which input each public caller actually emits and what the final consumer selects, writes or returns. Exercise the variants that can lose evidence, including explicit defaults, terminal pages, older records and interrupted saves where applicable. For persistence or import, read the saved bytes or load a fresh object and verify its owner, type and identity. Tie remaining variants to their item and a concrete next check before changing the disposition.

### Evidence across reviews

- Read the latest disposition and the underlying case in [the improvement record](docs/improvements.md) before retesting. In the update, distinguish the last independent review, the last tested implementation and the current checkout. Carry forward each prior control, the new counterexample or blocker, and the next observable check. Keep a review-only entry distinct from a fixing revision.
- Before closing a shared cause, compare the caller inventory with the regression cases. Include aliases, generated adapters, batch members and supported older peers even when their files did not change. Record where each case was exercised, mark simulated boundaries, and explain every exclusion. A passing helper test cannot close an untested public route.

### Reading and updating the record

- Take an item's state from its own newest dated row. Roll-up sentences and carried-forward lists are orientation: check them against that row and the code before reporting an item as open or closed. Record a changed state as a new dated row under the same ID in the current entry and name the earlier passage that it makes outdated. Leave the earlier text as written.
- Refer to the record by item ID and entry heading, never by line number: every new entry moves the lines. Give each new heading a text that no existing heading has, because a repeated heading takes over the anchor of the older section. After adding an entry, check that every internal link still opens the intended section.
- Search for IDs as the record spells them (`EDIT-04`, `MENU-02`; only `DEPS-`, `RELEASE-` and `SDK-` use one digit). Take the next free number of a family from the whole record. An ID can head more than one section, because the oldest reviews record further variants under the original ID: read every heading and row of an ID before stating what it covers.
- Give each repository-wide review entry a ledger snapshot: every earlier ID that is open, partly fixed, unconfirmed or optional and not implemented at the reviewed revision, with its state there, what remains and the next check. Count items that are fixed with evidence still missing separately from closed items, and say which groups were not rechecked. A review of one area lists the IDs of that area the same way.
- State coverage so that it can be recomputed: the inventory rule and, per area, the files read in full, read in part and not opened, and how many of them no earlier entry names. List what did not run (native Unity, hosted CI, other platforms, pinned dependency versions) and any rule that an investigator broke.
- Record a delegated finding as confirmed only after a second reader who did not write it has opened the cited code or repeated the reproduction. Keep the candidates that this check narrowed, lowered or refuted, with the reason.
- Keep five classes apart: confirmed defects, likely defects that need native or platform evidence, contract questions that a test or document pins and a maintainer has to decide, unconfirmed candidates, and optional improvements. Besides the fields named above, give each defect its cause, impact and completion condition.
- Record one item per mechanism that a single change with its tests can close at every listed site. Split a finding whose parts need separate changes, and say in each part where the others are.
- Compare the commit that added the latest entry with its stated review target. Account for fixes made inside that documentation commit and for later product commits with no ledger edit. Map each intervening change to its affected IDs, including tests and consumers outside the normal source inventory.
- Mark a disposition carried from an earlier entry with its evidence date and next check. Keep it out of the current reproduction count. When a local pass and a hosted failure coexist, record the exact revisions, jobs, environments and failing cases before attributing a cause. A skipped gate supplies no passing evidence.
- Reconcile each review against its starting list. For each changed ID, name the earlier passing input, the first new input or ordering that changes the result, and the boundary where the two diverge. Count a shared cause once even when several reviewers or historical IDs describe it. Keep each ID searchable and link it to the owning decision. State which counts overlap.
- Preserve a reproducible case when the regression is outside the committed tests. Name the fixture, the smallest input change or synchronization point, the control, and the observable result. Distinguish a reply injected by a test from one emitted by the current producer. Check the final entry against the reviewed tree and verify that earlier text and link targets survived insertion.
- For each carried or reopened ID, identify the exact assertion that previously passed and the first boundary it did not cover. Check the current implementation and its published contract before assigning a defect. If two consumers intentionally serve different purposes, record the decision needed and the evidence for each interpretation.
- Reconcile the starting inventory against the final rows in both directions. List IDs added, extended or transferred to another owner and explain any overlapping counts. Keep fixture failures, setup errors and reruns separate. Report a missing investigation and its replacement coverage explicitly.

### Same-type completion criteria

These criteria extend the same-type completion check above.

- Run the scan when a finding is recorded, not only when it is fixed. Record the search expressions, the scope and the number of sites opened. Classify each site as affected, different contract with the reason, passing control, or unknown with the evidence that would decide it. When the entry lists only some of the affected sites, name the others or the expression that finds them.
- Count the MCP tool, the CLI command (a separate implementation), the `batch_execute` member, direct C# callers, generated reference or skill text, and persisted or resumed state as separate entry points of one contract. A fix at one of them leaves the others open until each is classified.
- Before closing an item, run its recorded search expressions again at the fixing revision and after integration, and compare the result with the recorded scan. Classify every new site. An item with a site still unknown stays open and names that site with its next check.
- Search for hand-kept lists, copied constants, documents, tool descriptions and generated references that state the changed behavior, and update or regenerate them in the same change.
- Close the item in its own dated row and in the ledger snapshot, with the fixing revision, the rerun scan and the evidence label of each check.
- Exercise combinations of changes that meet at the same consumer. Include a new alias alongside the old spelling in both orders, an interrupted operation followed by reuse of the same ID, or a replacement with the same revision when relevant. Compare the accepted request with the final object, saved bytes or report. Check that a refusal leaves unrelated work untouched.
- Reconcile the scan with the test selectors that run those cases. Include callers outside the usual directory roots and both sides of file comparisons. Record which cases a changed path actually selects and name any remaining gap between a local regression test and the receiving branch's checks.
- For a handoff that loses information, compare each route immediately before and after normalization, dispatch or publication. Vary which copy of an identity, status or option is present and which copy conflicts. Include a second validation or replay when the same value can return through another reader. Record what a caller can act on, including follow-up addresses, counts, exit status and saved output.
- When independent stores or callbacks publish one decision, put a reader before, between and after the publications. Check both completion and interruption, then repeat with a fresh reader. Keep the issue open if an older observation can still authorize a later decision. For path-filtered checks, test each input changed alone and trace the selected job to the assertion it actually runs.
- At each adapter, vary the enclosing result, member and nested evidence independently. Exercise positive and negative replies, equal and conflicting aliases, and an exact replay of any proposed follow-up. Verify the final decision and number of effects, including retries. For time budgets, delay each preparation pass and observe both the last permitted send and the allowance actually handed off.
- For cleanup, identify the objects the operation acquired, the ones it must keep and references between them. Fail before ownership is established and after partial publication. Reverse creation order and verify surviving references after reload. Include test teardown in the scan.
- For automation that publishes an artifact, trace a failed assertion to the job that can release that exact artifact. A selected check alone proves only that it will run. Verify both a passing input and a single-input failure against the publication dependency.

## Tool guidance

- Put reusable decision rules in shared server instructions: scope, ownership/lifetime, state preservation, bounded observation and recovery after uncertain results. Keep tool descriptions focused on their capabilities and actual contracts.
- Generalize lessons from individual failures when the same principle applies elsewhere. Keep case-specific recipes and longer examples in the relevant skill reference, loaded when needed. Do not turn one example into an unconditional create/reset/cleanup sequence.
- Preserve concrete parameter names, limits, prerequisites and failure semantics needed for correct calls. Avoid unsupported performance claims and repeated common guidance that inflates every tool description.

## Task coordination

Use the applicable installed Superpowers skills for general workflow: `superpowers:writing-plans`, `superpowers:executing-plans`, `superpowers:requesting-code-review`, `superpowers:verification-before-completion` and `superpowers:finishing-a-development-branch`. Preserve existing user authorization and task scope; do not add redundant approval or tracking steps. Keep checks proportionate and reuse evidence whose inputs are unchanged.

- For authorized squash delivery, inspect review status and applicable CI for the exact PR head and base immediately before merging. Then inspect applicable beta CI for the actual receiving commit.
- Delete completed branches and worktrees when the user requests it, preserving work the user wants to retain.
- For compaction or transfer, update one short ignored handoff under `.work/handoffs/` with the actual repository/worktree, branch and commit, changed paths, checks and results, unresolved work, and next action. Resume without repeating completed work; keep temporary status out of this guide and never force-add private notes.
