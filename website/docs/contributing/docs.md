---
id: docs
slug: /contributing/docs
title: Docs Workflow
sidebar_label: Docs Workflow
description: How the documentation site is built, what's auto-generated, and how to ship a docs change.
---

# Docs Workflow

The documentation site you're reading is built with **Docusaurus 3** and lives under `/website` in the same repo as the code. Every doc change goes through normal PRs.

## What's hand-written vs. auto-generated

| Section | Source | Authored by |
|---|---|---|
| Getting Started, Guides, Architecture, Contributing, Migrations | `website/docs/<section>/*.md` | hand-written |
| **Tool reference** (`/reference/tools/**`) | generated from `Server/src/services/tools/` | `tools/generate_docs_reference.py` |
| **Resource catalog** (`/reference/resources/`) | generated from `Server/src/services/resources/` | same generator |

The generator owns tool/resource page metadata and reference content outside authored markers. Only the **examples block** between `<!-- examples:start -->` and `<!-- examples:end -->` is hand-written and preserved across regenerations. Do not infer that a generated section is safe to edit because it has no visible banner.

## Editing a hand-written page

1. Find the file under `website/docs/`.
2. Edit the markdown.
3. Check relative links, route anchors, JSON/command examples and manifest pins. Pure Markdown does not need a Unity/MCP launch. For presentation changes, preview from `website/` with `npm run start` at http://localhost:3000/unity-mcp/ and inspect desktop/mobile layouts.
4. Commit and PR against `beta`.

CI runs `npm run build` on every PR via `.github/workflows/docs-deploy.yml`. The PR check fails if the build fails, so dead links and missing pages surface before merge.

Keep task instructions canonical: installation/client setup in Getting Started; routing, consent and troubleshooting in Guides; schemas in generated Reference. Use short README pointers rather than copying inventories. Current maintained content describes the fork; retained upstream release/migration snapshots must stay clearly labeled historical. Do not change published release tags or source pins for a docs-only improvement.

## Adding examples to a generated tool page

Find the page at `website/docs/reference/tools/<group>/<tool-name>.md`. Look for:

```html
<!-- examples:start -->
*No examples yet. Add usage examples here — they will be preserved across regenerations.*
<!-- examples:end -->
```

Replace the placeholder text with your example. **Don't move or rename the markers** — the generator uses them to know where your content is.

Run the generator to verify your examples survive a regeneration round-trip:

```bash
uv run --directory Server --locked --extra dev python ../tools/generate_docs_reference.py
git diff website/docs/reference/tools/<group>/<tool-name>.md
# Should show only your additions; the rest of the file is regenerated identically.
```

## Adding a new doc page

1. Create the `.md` file under the appropriate `website/docs/<section>/`. Front-matter at minimum:

   ```yaml
   ---
   id: my-page
   slug: /<section>/my-page
   title: Page Title
   sidebar_label: Short Label
   description: One-line description (used in search and OG).
   ---
   ```

2. Add the page to `website/sidebars.js` under the right category.
3. Use **brand-neutral slugs** — never put `mcp-for-unity` or `unity-mcp` in a URL path. The product name lives in `docusaurus.config.js`.

## When a slug must change

URL changes break external links. Always add a redirect:

```js
// website/docusaurus.config.js → plugins → @docusaurus/plugin-client-redirects
{
  redirects: [
    { from: '/old/slug', to: '/new/slug' },
  ],
}
```

## When tool/resource registries change

The pre-commit hook installed by `tools/install-hooks.sh` regenerates the website reference and `Server/tests/fixtures/public_mcp_contracts.json` for tool, resource, registry and generator changes, including `tools/public_contracts.py`. To refresh both manually, run

```bash
uv run --directory Server --locked --extra dev python ../tools/generate_docs_reference.py
git add website/docs/reference/ Server/tests/fixtures/public_mcp_contracts.json
```

CI (`.github/workflows/docs-generate.yml`) fails the PR if the committed reference is stale.

## Upstream release notes sync

The release bodies in `website/docs/releases.md` and the README's upstream history block are retained output of `tools/sync_release_notes.py` from the original repository. They describe CoplayDev releases, not fork releases. The inherited script:

- Uses `gh api` when available, falls back to `urllib` (with `certifi` if installed) otherwise.
- Renders the full release history into `releases.md`, grouped by minor version, with each release body in a collapsible `<details>` block.
- Replaces the block between `<!-- recent-updates:start -->` and `<!-- recent-updates:end -->` in the root `README.md` with the latest five releases.

The inherited `.github/workflows/sync-releases.yml` is restricted to upstream. It opens and merges a PR into `beta` for the release notes, README and release metadata. The following triggers describe that upstream workflow, not automatic fork synchronization:

| Trigger | What happens |
|---|---|
| `workflow_dispatch` | The canonical entry point: `release.yml` dispatches the sync right after it creates a release. Also the manual escape hatch (re-run after a one-off UI edit, or to backfill). |
| `release.{published,edited,unpublished,deleted}` | Covers releases a person creates or edits in the GitHub UI. Releases made by `release.yml` never fire it: they are created with `GITHUB_TOKEN`, and events made with that token start no workflows. |

**Not triggered on `pull_request`.** A drift check at PR time would fail outsider PRs that edit README for unrelated reasons (typo fix, citation tweak), and the contributor wouldn't have push access to regenerate. The synced files are maintained by the release pipeline, not by PR authors.

For upstream maintenance only, the retained commands are:

```bash
python tools/sync_release_notes.py            # write
python tools/sync_release_notes.py --check    # exit non-zero on drift
```

Preserve the historical release bodies and their original links. Keep the fork's upstream-history labels intact; do not run the legacy synchronizer to relabel inherited releases as fork releases. See [fork version preparation](releases.md).

## Deploy

The GitHub Pages deployment target is [https://ykh09242.github.io/unity-mcp/](https://ykh09242.github.io/unity-mcp/). The site configuration defaults to the production origin `https://ykh09242.github.io` with `/unity-mcp/` as its base path. Internal routes and assets keep that base path. `WEBSITE_URL` remains an optional origin override; the local development server still uses `http://localhost:3000/unity-mcp/`.

### First-time setup (maintainers only)

The fork uses the `Docs — Build & Deploy` GitHub Actions workflow for Pages:

1. **Settings → Pages → Source** → choose **GitHub Actions** (not "Deploy from a branch").
2. Verify the production origin and `/unity-mcp/` base path with a local build.
3. Run **Actions → Docs — Build & Deploy → Run workflow** on `beta`, or push a qualifying documentation change to `beta`.
4. Confirm the build and Pages deployment jobs succeed, then check the published site and an internal documentation route. Verify that the repository's Pages URL matches the configured deployment target.

PRs build without publishing. Push and manual deployment jobs are allowed only in `ykh09242/unity-mcp` and `CoplayDev/unity-mcp`, so an arbitrary fork does not inherit automatic publication. The workflow run and live-site checks establish whether a particular deployment succeeded.

### Custom domain

Only document a custom domain after the maintainer owns and configures it. Update the deployment origin and base path to match that verified configuration.

## Markdown format

Pages use **CommonMark** (Docusaurus `format: 'detect'` mode), not full MDX. That means `{...}` and `<tag>` in body text are literals — no JS-expression parsing. If you need React components, name the file `.mdx` instead of `.md`.

## Translations

Chinese versions of `README-DEV.md` and the overview live under `docs/i18n/` and `docs/development/README-DEV-zh.md`. Full Docusaurus i18n setup (with `locales: ['en', 'zh']`) is deferred until the English site is stable.

## Search

Local lunr search ships today via `@easyops-cn/docusaurus-search-local`. The Algolia DocSearch application is queued (free for OSS, 4–6 week approval); the swap-in is a config change when the time comes.

## Typography

The site uses **Satoshi** (Fontshare) for body and headings and **JetBrains Mono** (Google Fonts) for code. Both load via stylesheet links in `docusaurus.config.js`. Theme overrides live in `website/src/css/custom.css`.
