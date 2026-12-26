# AI Asset Generation — Manual Verification Checklist

Live provider behavior requires genuine provider keys and a licensed interactive
Unity Editor. Run the provider sections below manually before shipping. Isolated
native tests cover local model import with tiny owned OBJ fixtures and fake provider
transports; those tests do not verify live services or optional glTF import success.

Job status metadata retains the 100 most recently finished jobs (done, failed, or
canceled), plus every active job. This history survives an unrelated domain reload;
older finished job IDs become unknown. Eviction removes only status metadata and
never deletes generated assets or output files.

## Prerequisites

- [ ] A licensed Unity Editor with the package installed and the bridge connected.
- [ ] Enable the group: `manage_tools` → enable `asset_gen` (it is off by default).
- [ ] Open **Window → Unity MCP (ykh09242) → Toggle MCP Window**, then the **Generation** tab to enter provider keys
      (stored in the OS secure store — Keychain / Windows Credential Manager / libsecret).

## Tripo (default 3D, text→3D)

- [ ] Enter the Tripo key in the **Generation** tab.
- [ ] Ensure the optional GLB importer is available as described below.
- [ ] `generate_model(provider=tripo, mode=text, prompt="a low-poly oak tree", format=glb)`.
- [ ] Poll `generate_model(action=status, job_id=<id>)` until it reports done.
- [ ] Confirm a GLB appears under `Assets/Generated/Models/` and the returned asset has
      usable geometry and materials. Normalization may return a prefab variant referencing
      the GLB; follow the [model normalization checks](model-normalization.md).
- [ ] Repeat with `texture=false` and `model=v3.1-20260211`; confirm the request produces
      geometry without textures. The adapter sends both `texture=false` and `pbr=false`.
- [ ] Request `format=fbx`, `format=obj`, or a nonblank `tier`: confirm a synchronous
      unsupported-option error, no job ID, no provider submission, and no output file.
- [ ] Request `texture=false` with `model=v1.4-20240625`: confirm the same early rejection.

Tripo generation defaults to GLB with textures and no tier. Geometry-only generation is
supported here for `v3.0-20250812`, `v3.1-20260211`, and `P1-20260311`. Other formats need
Tripo's separate conversion task; this integration does not submit it. A GLB container
check before saving does not establish usable mesh content or installed importer support.

Tripo text/image generation and task polling use the v3 API. Hosted image URLs require
no extra upload and take precedence over `image_path`. Local PNG/JPEG input requires
explicit per-call `allow_image_upload=true`, or the CLI `--allow-image-upload` flag.
This sends the original file, including embedded metadata, to Tripo and can incur
provider charges. Use only an image you intend to share. Local input is limited to
20,000,000 raw bytes and an existing regular file inside `Assets`; WebP, URI paths,
traversal, links, empty files and mismatched PNG/JPEG signatures are refused.

For a deliberately authorized provider smoke check:

- [ ] `generate_model(provider=tripo, mode=image, image_path=Assets/refs/x.png, allow_image_upload=true)`;
      poll the returned job and verify the resulting model through the existing GLB import checks.
- [ ] CLI equivalent: `unity-mcp asset-gen generate-model --provider tripo --mode image --image-path Assets/refs/x.png --allow-image-upload`.
- [ ] Omit the consent option for local input and confirm refusal before any upload.
- [ ] Supply a hosted `image_url` and an invalid local path; confirm URL precedence with no file upload.
- [ ] Cancel while upload is pending; confirm no generation submission follows local cancellation.
      A remote upload may remain. Cancellation does not promise remote cleanup or a refund.
- [ ] Inspect job status/recovery evidence for the generation task receipt, with no upload token,
      source path, image bytes, prompt or provider key in the saved checkpoint.

The automated upload tests use synthetic files, in-memory keys and fake HTTP. They do
not establish provider availability, model quality, image decoding or importer support.

## Model import evidence

A model is `usable` only after Unity loads a GameObject hierarchy containing a
MeshFilter or SkinnedMeshRenderer with vertices and an indexed primitive. This is
basic geometry evidence, not a guarantee of materials, rigs, topology quality or rendering.

Direct `import_model_file` responses and terminal model job status include
`data.model_import_stage`:

- `saved`: bytes exist on disk; no registered GUID has been observed.
- `registered`: a GUID exists, but usable model geometry has not been established.
- `usable`: the final imported hierarchy passed the geometry check and any requested normalization.

See [model size normalization](model-normalization.md) for preference priority,
nonpositive targets, transformed bounds and retained-source prefab variants.

An import failure can retain staged bytes and return `asset_path`, `asset_guid`,
`model_import_stage` and `model_import_error_code` for repair. The original local
source is preserved. A failed import does not claim placement or a usable derived asset.
A corrupt model can have a GUID and still fail with `unusable_model`.
If bounded hierarchy/mesh inspection cannot finish, `model_validation_limit` means
unverified rather than usable; simplify or split the retained model and reimport.

- [ ] Import a tiny valid OBJ with `import_model_file` and confirm success,
      `model_import_stage=usable`, a loadable hierarchy and actual mesh geometry.
- [ ] Import a syntactically supported but mesh-less OBJ (an object declaration and one
      vertex, without a face) directly and from a ZIP. Confirm failure with retained staged
      path/GUID and `registered` evidence; confirm original source bytes are unchanged.
      Unsupported direct OBJ dependency syntax instead fails before staging.
- [ ] Repair or re-export the model, inspect Unity's Console, and reimport; do not use
      a saved file or GUID alone as proof that import succeeded.

## Local model dependency bundles

Direct `import_model_file` discovers core text glTF buffer/image references and
OBJ `mtllib` references. MTL files must be beside the OBJ; unoptioned texture-map
references may use subdirectories beneath that source folder. Supported buffer
files are `.bin`, `.glbin`, `.glbuf`; textures are PNG/JPEG. Recognized base64
buffer/PNG/JPEG data URIs stay embedded and count toward the byte budget.

Multi-file inputs use a fresh destination directory named by `name`, preserving
the original model basename, relative layout and source bytes. Existing outputs
are not merged or overwritten; source metadata is not copied or rewritten.

The supported subset rejects traversal, links/junctions, absolute/network paths,
query/fragment syntax, ambiguous names, executable dependencies, text glTF
extensions, nested MTL locations, map options, quoted/escaped-space filenames,
continuations and unknown resource directives. Limits are 8192 files, 65536
references, 16 GiB combined file/embedded bytes, 64 MiB JSON, 16 MiB per MTL,
128 MiB total JSON/MTL metadata, JSON depth 64 and 256 KiB per text line. Relative
paths have 1024 characters, 32 segments and 255 UTF-8 bytes per segment.

`data.dependency_bundle` distinguishes staging from import:

- `inspection=complete` covers the supported dependency forms; it does not
  certify materials, rigs or rendering.
- `stage=not_staged` means this operation copied no model bytes. Preflight
  failures create no output.
- `stage=partial` reports retained files after a write/consistency failure.
  `staged_file_count` counts completed copies; `staged_bytes` includes observed
  retained partial bytes.
- `stage=staged` means all planned bytes were copied. The separate
  `model_import_stage` still decides whether usable geometry exists.
- GLB inspection covers core buffer/image resources only. Known external core
  references fail before staging: export core text glTF with its files or a
  self-contained GLB. Embedded extensions such as `KHR_materials_unlit` stay
  intact and report `inspection=not_scanned` and
  `inspection_scope=glb_core_resources_only`.
- FBX reports `not_scanned`; ZIP reports `archive_managed`. Neither label promises
  a full dependency audit. ZIP selection is described below.

Missing dependencies, unsafe paths, unsupported forms and limits have distinct
preflight error codes. Source changes/write failures retain partial evidence.
Importer failure after complete staging retains the bundle and GEN-03's
saved/registered path, GUID and error evidence.

- [ ] Import owned OBJ + MTL + PNG into a fresh folder. Inspect actual indexed
      mesh, renderer material and the bound texture's asset path. It must point
      inside the staged bundle, not to the original or a same-name decoy.
      Compare source/output bytes and repeat to verify collision isolation.
- [ ] Import core glTF + BIN + PNG and compare copied paths/bytes. Without an
      active compatible importer, require actual `missing_gltf_importer` failure
      and retained bundle evidence; copying alone is not successful glTF import.
- [ ] Only in an authorized environment with an already installed compatible
      glTF importer, check actual mesh/material/texture connections and record
      its version. Do not manufacture a hierarchy or mark an unavailable branch
      passed.
- [ ] Reject external-core GLB before staging; preserve an embedded GLB with
      `KHR_materials_unlit` and report limited inspection even if import fails.
- [ ] Check missing/unsafe sidecars, source changes, limits and later-copy
      failure. Confirm no preflight output, accurate partial evidence, no
      overwrite and unchanged source/pre-existing files.

## glTFast / GLB

- [ ] Install **glTFast** from the **Dependencies** tab.
- [ ] `generate_model(provider=tripo, mode=text, prompt="...", format=glb)`, poll status.
- [ ] Confirm the GLB imports correctly and reports `model_import_stage=usable`.
- [ ] In a project without an active glTF importer, import a valid GLB container and
      confirm `missing_gltf_importer`, retained staged output and no success claim.
- [ ] With an active importer, try a model that imports without usable geometry:
      confirm `unusable_model` and an instruction to inspect/repair/reimport.

Importer availability is determined from the importer Unity actually selected and
the resulting model, not just a runtime assembly being loaded. A compatible alternate
importer can supply usable geometry. A valid downloaded GLB container alone does not
establish importer availability or usable model content.

## Automatic model discovery

- [ ] Open **Generation** and search live fal image/audio/3D and OpenRouter image choices; catalogs refresh every 24 hours while open.
- [ ] Run `unity-mcp asset-gen list-models --kind model --provider fal --refresh`; repeat while `catalogs[].refreshing` is true. Use `--search`, `--mode`, `--limit` and `--offset` to browse.
- [ ] Confirm failed refreshes preserve cached choices, missing models preserve the saved ID, and background refreshes preserve unsaved key input.
- [ ] Set `MCPFORUNITY_RUN_LIVE_CATALOG=1` and run both catalog fixtures' `LivePublicCatalog*` tests. They check public discovery and compatibility without paid generation.

## fal.ai (default 2D image)

- [ ] Enter the fal key.
- [ ] `generate_image(provider=fal, prompt="a pixel-art coin", transparent=true)`.
- [ ] Confirm a PNG sprite under `Assets/Generated/Images/` with **alpha** preserved
      and **correct sRGB** color.

## Image background removal availability

Background removal is unsupported in this version. Image provider capabilities
advertise `text` and `image` generation modes; `remove_background` is excluded from
the supported action enum and native supported-action list.

Existing direct Python/native calls using `action=remove_background` receive an
explicit failure with `data.reason=unsupported_capability`,
`data.capability=remove_background` and `data.supported=false`. Python rejects the
request before Unity instance resolution or transport dispatch; native rejection
precedes provider lookup, job creation and output writes. Source images are not
modified. MCP SDK clients reject the removed action during enum validation before
dispatch; that validation error is separate from the direct-call error envelope.

Use `generate` for supported text-to-image or image-to-image work. The
`transparent` option only controls Unity's `TextureImporter.alphaIsTransparency`
flag. It preserves available alpha during import and does not generate or remove
a background. It does not enable the unsupported operation.

## OpenRouter (2D image)

- [ ] Enter the OpenRouter key.
- [ ] `generate_image(provider=openrouter, prompt="...")`.
- [ ] Confirm the inline-image path works (image bytes decode and import as a sprite).

## ZIP model selection

`import_model_file(source_path="Assets/source.zip", archive_model_path="models/main.obj")`
and `import_model(action="import", uid=..., archive_model_path="models/main.obj")`
select an exact, case-sensitive relative entry. Both CLI import commands expose
`--archive-model-path`. Backslashes normalize to slashes; URLs, rooted paths,
traversal, wildcards, directory paths and basename searches are unsupported.
Omit the selector to prefer FBX/OBJ, then GLB/glTF, with ordinal full-path ordering
within each group. Names such as `main`, `preview` and `LOD` have no special meaning.
A selected model that fails import never falls back to another candidate.

Inspection allows at most 1024 model candidates, 512 UTF-8 bytes per normalized
entry path and 32 path segments. It rejects duplicate/case-colliding destinations
and file/directory conflicts before extraction. Existing extraction limits remain
16384 entries, 8 GiB per entry, 8 GiB combined and compression ratio 200, with
16 MiB of ZIP metadata. Limits fail explicitly rather than returning a partial
candidate list. Output folders use fresh suffixes within 1000 attempts; existing
files, metadata and linked paths are not overwritten or adopted.

`archive_selection` reports the retained `archive_path`, requested and selected
relative paths, complete candidates, selection policy and extraction state.
`selected_asset_path` identifies the original extracted model; a normalized prefab
variant may become the final `asset_path`. Before extraction, failure evidence
refers to the retained ZIP. Completed extraction followed by an importer failure
can retain extracted files for repair. All allowed inert files in the archive
are extracted and imported; the selector determines which model is returned and
normalized. Source bytes are preserved. These fields do not establish usable mesh,
material, texture or optional importer success; inspect `model_import_stage` too.

- [ ] Put distinct preview, main and LOD models in one owned archive. Select each
      exact entry and inspect its actual mesh. Reverse archive order and confirm
      the omitted selector still chooses the same default.
- [ ] Select a nested OBJ with MTL and PNG dependencies. Confirm its renderer's
      texture asset path is inside the extracted folder, not the source or a decoy.
- [ ] Request a missing entry and inspect complete candidates; verify no extraction
      folder remains. Try a basename shared by two nested folders and require an
      exact full path. Duplicate full paths, traversal and limits must fail safely.
- [ ] Select a corrupt model beside a valid model and confirm failure without
      fallback. Without an installed compatible glTF importer, require an actual
      `missing_gltf_importer` failure with retained ZIP/selected-file evidence.
- [ ] Confirm original ZIP bytes/GUID and existing output sentinels survive repeat
      imports and failures. Never use metadata-only FBX or glTF selection as proof
      of native importer success.

## Sketchfab (3D import)

- [ ] Enter the Sketchfab token.
- [ ] `import_model(action=search, query="wooden chair")`, then
      `import_model(action=import, uid=<from search>)`.
- [ ] Confirm the downloaded zip extracts and the model imports.
- [ ] Confirm the **path-traversal guard** holds (no files written outside the target dir).

## Meshy (3D)

- [ ] Enter the Meshy key.
- [ ] `generate_model(provider=meshy, mode=text, prompt="...")`, poll status.
- [ ] Confirm the model imports.

## Image input & provider params (verify the post-review fixes)

These paths are covered by unit tests at the request-shaping layer only — confirm them against
**real provider APIs** (the unit tests can't validate that the provider accepts the shape).

- [ ] **Meshy text→3D textures:** `generate_model(provider=meshy, mode=text, prompt="...", texture=true)`
      → confirm the result is **textured** (Meshy runs a preview then a refine task internally).
- [ ] **Local image→3D (Meshy):** `generate_model(provider=meshy, mode=image, image_path=Assets/refs/x.png, allow_image_upload=true)`
      → confirm it imports a model derived from the local image.
- [ ] **Local image→image (fal):** `generate_image(provider=fal, mode=image, image_path=Assets/refs/x.png, prompt="make it night", allow_image_upload=true)`
      → confirm fal's `/edit` endpoint accepts the request and returns an edited image.
- [ ] **Local image→image (OpenRouter):** `generate_image(provider=openrouter, mode=image, image_path=..., prompt="...", allow_image_upload=true)`
      → confirm the reference image influences the result.
- [ ] **fal output size:** `generate_image(provider=fal, width=512, height=512, prompt="...")`
      → confirm the returned image is 512×512.
- [ ] **Local image transmission consent:** repeat local image requests for Tripo, Meshy and fal models, and fal/OpenRouter images without consent.
      → confirm omission of `allow_image_upload=true` refuses before any upload or generation POST.
- [ ] **Sketchfab search filters/paging:** `import_model(action=search, query="chair", categories=furniture-home, count=12, cursor=<from prior cursors.next>)`
      → confirm filtering works and `cursors.next` advances the page.
- [ ] **Transparency is import-only:** `generate_image(transparent=true)` sets the Unity alpha-is-transparency
      flag but does NOT produce a transparent background (fal/FLUX limitation) — confirm the expectation.

## Multi-agent / security spot-check

- [ ] Confirm no key value ever appears in MCP tool output.
- [ ] Confirm no key value appears in logs.
- [ ] Confirm no key value appears in the job `status` payload.
- [ ] Confirm no key value is committed to git.
