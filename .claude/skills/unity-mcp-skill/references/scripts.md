# Script Edits And Native File Handoff

Use this reference for C# source changes in the selected Unity project. The explicit `manage_script` consent applies to the wrappers, including reads/previews routed to that handler. Discover the exposed tools and `manage_script_capabilities` when supported before relying on edit operations.

## Choose An Edit Route

- For a new file, `create_script` takes a complete `Assets/.../*.cs` path and contents.
- For an existing file, `script_apply_edits` takes a script `name` without `.cs`, a containing `path`, and structured/text edits. Do not pass its locator as `uri`.
- For exact text spans, `apply_text_edits` takes a `uri`, edits and optional `precondition_sha256`. Explicit line/column coordinates are 1-based Unicode codepoints, with exclusive end positions; LSP ranges are 0-based UTF-16. Do not mix the conventions.
- `manage_script` is a compatibility router exposed for create/read/delete, not an `update` shortcut.
- Repository-only file edits do not require MCP; use the user's requested editor/file workflow without opening or launching Unity merely to satisfy this skill.

A structured proposal for an existing class/method:

```json
{"tool":"script_apply_edits","params":{"name":"PlayerController","path":"Assets/Scripts","edits":[{"op":"replace_method","className":"PlayerController","methodName":"HasTarget","replacement":"public bool HasTarget() { return currentTarget != null; }"}],"options":{"preview":true,"validate":"standard"}}}
```

Names, members and replacements are task-specific examples, not a request to add this behavior. Text/range/regex payloads are literal: supply all intended whitespace and line endings. Structured method/class edits can adapt formatting. Mixed structured/text preview is unsupported; split the proposal or use the direct route after assessing partial application risk.

## Preserve Spacing At Edit Boundaries

Prefer `insert_method` and `replace_method` for whole methods. Supply the member without extra leading/trailing blank lines; structural edits adapt local indentation and line endings.

For literal range, anchor or regex edits, inspect the text immediately before and after the selected span. The result is the unchanged prefix, the exact payload, then the unchanged suffix. Line endings and blank lines outside the span survive, so include only the separators needed to produce the intended spacing. The same boundary check applies to prepend/append and native file edits.

For example, if a replacement span ends immediately after a method's `}` and the untouched suffix begins with `\n\n    void Next()`, end the replacement at `}` to retain the existing single blank line. Adding `\n` to that payload would create a second blank line. If the selected span also consumes a line ending, include that line ending in the replacement when it should remain. Apply the same reasoning to leading boundaries and CRLF files, preserving each `\r\n` pair.

Inspect the preview when available and the actual diff after applying: preserve the existing spacing around neighboring members unless the requested change calls for different spacing. Correct only blank lines introduced unintentionally by this edit. Preserve intentional blank lines and whitespace inside strings, templates and fixtures; do not globally trim or collapse blank lines.

## Validate A Proposal

`options.preview=true` prepares content only. It does not write files, apply edits or schedule refresh. Require a successful, complete, nontruncated proposal with both original/candidate contents, target identity and hashes. A no-op needs no application.

The preparation includes `project_root`, `absolute_path`, Assets-relative `path`, `original_sha256`, `candidate_sha256`, `candidate_bytes_sha256`, `encoding` and `bom`. Combined original and candidate UTF-8 content is bounded to 8 MiB. Use the complete candidate as the replacement source and the bounded diff to inspect the changes.

## Native Application Is Independently Checked

Preparation is not automatic permission or proof of local-host provenance. Use an available native file tool only when all of these are established:

1. The selected Unity Editor and agent share the same verified local project, and the exact target is inside a permitted workspace/`Assets` root without links or traversal. A returned remote absolute path does not establish this.
2. The original logical SHA still matches immediately before writing. On mismatch, reread and prepare again; do not overwrite intervening edits.
3. The native tool can preserve the candidate's exact UTF-8 bytes, BOM and newline/final-newline policy. Do not normalize raw string contents or fabricate file-edit events.
4. After writing, compare the raw file-byte SHA against `candidate_bytes_sha256` before Unity validation/refresh. If mismatched, stop, inspect the difference and correct only your own authorized edit; do not continue claiming the proposal was applied.

Hosted mode reports native application unavailable. If provenance, write permission or exact-byte preservation cannot be established, use the original direct Unity edit request without `options.preview`, within the same authorization. Never silently fall back to writing a similarly named local file. Older packages that reject preview need an upgrade or a supported direct edit, not a batch workaround.

## Native Patch Failures And Repeated Inserts

Native file tools are separate from Unity MCP. A multi-file `apply_patch` or shell write can save earlier files before failing on a later file. A tool-level permission retry can then apply the same insertion again. An error does not establish rollback, and a single visible call does not prove a single write.

For native writes, prefer one independently verifiable file per operation and a writer that checks the expected original bytes/hash at the write boundary. Retain the exact original and candidate bytes. If the current bytes already equal the candidate, the write is complete; if they differ from both, reread and prepare again. Avoid multi-file insert-only patches when the writer can retry without those preconditions. Check the actual diff after each operation, including failed operations, before import/compilation or further edits.

After a failure or uncertain result, inspect every touched file and classify it as unchanged, fully applied or conflicting/partly applied. Rebuild only the remaining authorized edits from current contents; do not resubmit the original batch or switch tools and assume nothing was saved. Correct only the duplicate introduced by the observed edit. Do not globally collapse repeated statements: repeated property assignments and calls can have intentional side effects.

## Direct Text Edits And Concurrency

Get a fresh SHA for the intended script:

```json
{"tool":"get_sha","params":{"uri":"Assets/Scripts/PlayerController.cs"}}
```

Supply the returned `data.sha256` as `precondition_sha256` for span edits. Recompute ranges from that exact content, reject overlaps, and preserve codepoint boundaries. A stale-file response requires a new read/proposal; repeatedly sending the same mutation cannot resolve it.

## Import, Compile And Verify

Successful direct script writes request Unity import/compilation. Wait for `data.compilation.is_compiling` and pending reload to clear, with readiness advice and a bounded timeout. No immediate extra force-refresh is needed just because a write succeeded.

Native file changes require import/refresh through the supported workflow if Unity has not already observed them:

```json
{"tool":"refresh_unity","params":{"mode":"if_dirty","scope":"scripts","compile":"request","wait_for_ready":true}}
```

When the compile request returns a `compile_id`, keep it and follow its `get_compile_job` observation on the same Editor. Inspect the terminal compiler outcome before treating a ready Editor as evidence of a successful compilation. Then validate and inspect diagnostics:

```json
{"tool":"validate_script","params":{"uri":"Assets/Scripts/PlayerController.cs","level":"standard","include_diagnostics":true}}
```

```json
{"tool":"read_console","params":{"action":"get","types":["error"],"count":10,"include_stacktrace":true}}
```

Validation is not a substitute for compiling the project with its real assemblies. An observed compile cycle with no assembly events reports `unknown/no_assembly_compilation`; it does not certify a successful rebuild. If a compile request overlaps an active cycle, wait for that cycle before requesting attributable compilation. Attach a new component only after successful compilation; a write acknowledgement alone does not prove the class is usable. After a disconnect or reference-graph receipt error, inspect the script/hash and mutation outcome before repeating create/edit/delete; a graph reconciliation failure must not replay an already successful write.
