"""Check the beta history in CHANGELOG.md against a complete local Git checkout."""

import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
BASE = "ykh09242-v2.7.0"
SQUASH = "549fdbba3"
CATEGORIES = (
    "Tool discovery, permissions and resources",
    "Setup, connected clients and credentials",
    "Transport, batching and recovery",
    "Editor refresh, compilation and test execution",
    "Project analysis and script edits",
    "Reference graph, snapshots and storage",
    "Verification, selection and evidence",
    "Assets, search and packages",
    "Addressables, localization and input",
    "Scenes, components, prefabs and Editor state",
    "Animation, sprites, Timeline and physics",
    "UI, graphics and effects",
    "Media generation, audio and Blender",
    "Play scenarios, standalone Players and reports",
    "Command-line interface",
    "Builds, distribution, dependency updates and qualification",
    "Diagnostics, documentation and maintenance",
)
LABELS = {
    "build": "Build",
    "chore": "Maintenance",
    "ci": "Automation",
    "docs": "Docs",
    "feat": "Feature",
    "fix": "Fix",
    "perf": "Performance",
    "refactor": "Refactor",
    "style": "Formatting",
    "test": "Test",
}
INTRO = re.compile(r"cover all ([\d,]+) commits from the 2\.7\.0 tag through `([a-f0-9]{9})`")
GROUP = re.compile(r"<details>\s*<summary>([^<>\n]+?) \((\d+)\)</summary>\s*(.*?)</details>", re.S)
ROW = re.compile(r"^- `([a-f0-9]{9})` · (.+)$", re.M)
MARKER = r"(?:[-*+]|\d+[.)])[ \t]+"
COMMIT_LIST = re.compile(r"^[ \t]*" + MARKER + r"`[a-f0-9]{9}` · ", re.M)
CHILD_LIST = re.compile(r"^[ \t]+" + MARKER + r"(.+)$", re.M)


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, encoding="utf-8").rstrip("\n")


def render(subject):
    match = re.fullmatch(r"(\w+)(?:\((.+?)\))?: (.+)", subject)
    if not match or match[1] not in LABELS:
        raise ValueError(f"Unrecognized subject {subject!r}")
    scope = f" · {match[2]}" if match[2] else ""
    return f"{LABELS[match[1]]}{scope} — {match[3]}"


def validate(section, history, nested, tail):
    intro = INTRO.search(section)
    if not intro or not history or intro[2] != history[-1][0]:
        raise ValueError("Missing or inconsistent beta cutoff")
    # The entry describing this change cannot refer to its own commit.
    # Only a changelog-only follow-up is exempt from the current index.
    for sha, paths in tail:
        if paths != ["CHANGELOG.md"]:
            raise ValueError(f"Changes after the cutoff at {sha}. Update the history.")
    expected = {sha: (position, render(title)) for position, (sha, title) in enumerate(history)}
    if len(expected) != len(history) or int(intro[1].replace(",", "")) != len(expected):
        raise ValueError("Ambiguous commit prefixes or incorrect total")
    seen = set()
    children = []
    index = section[intro.end() :]
    groups = list(GROUP.finditer(index))
    if (
        tuple(g[1] for g in groups) != CATEGORIES
        or index.count("<details>") != len(groups)
        or index.count("</details>") != len(groups)
    ):
        raise ValueError("Unexpected or missing workflow categories")
    for group in groups:
        name, count, body = group.groups()
        records = list(ROW.finditer(body))
        if not records or len(records) != int(count):
            raise ValueError(f"Wrong count in {name}")
        previous = -1
        for i, row in enumerate(records):
            sha, title = row.groups()
            if sha not in expected or sha in seen:
                raise ValueError(f"Unknown or repeated commit {sha}")
            position, subject = expected[sha]
            if position <= previous or title != subject:
                raise ValueError(f"Wrong order or subject at {sha}")
            seen.add(sha)
            previous = position
            end = records[i + 1].start() if i + 1 < len(records) else len(body)
            items = re.findall(r"^  - (.+)$", body[row.end() : end], re.M)
            if items and sha != SQUASH:
                raise ValueError(f"Unexpected nested entries at {sha}")
            children.extend(items)
    if seen != expected.keys() or len(COMMIT_LIST.findall(section)) != len(seen):
        raise ValueError(f"Missing or ungrouped commits {sorted(expected.keys() - seen)[:5]}")
    if (
        len(children) != len(nested)
        or CHILD_LIST.findall(section) != children
        or f"the {len(nested)} changes combined in `{SQUASH}`" not in section
    ):
        raise ValueError("Incorrect squash count")
    for title, subject in zip(children, nested, strict=True):
        # A few entries add a second sentence explaining the original change.
        actual = title.replace("`", "")
        first = render(subject).replace("`", "")
        if actual != first and not actual.startswith(first + ". "):
            raise ValueError(f"Unexpected squash subject {title!r}")


def check():
    text = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    section, separator, _ = text.partition("\n## [2.7.0 ")
    intro = INTRO.search(section)
    if not separator or not intro:
        raise ValueError("Missing 2.7.0 boundary or cutoff")
    cutoff = intro[2]
    if git("rev-parse", "--is-shallow-repository") != "false":
        raise ValueError("A complete local history with the 2.7.0 tag is required")
    for start, end in ((BASE, cutoff), (cutoff, "HEAD")):
        git("merge-base", "--is-ancestor", start, end)
    log = git("log", "--reverse", "--format=%H%x09%s", f"{BASE}..{cutoff}")
    history = [(line[:9], line.split("\t", 1)[1]) for line in log.splitlines()]
    nested = re.findall(r"^\* (.+)$", git("show", "-s", "--format=%b", SQUASH), re.M)
    tail = [
        (sha, git("diff-tree", "--no-commit-id", "--name-only", "-r", sha).splitlines())
        for sha in git("rev-list", f"{cutoff}..HEAD").splitlines()
    ]
    validate(section, history, nested, tail)
    print(f"Verified {len(history)} commits through {cutoff} and {len(nested)} squash entries.")


if __name__ == "__main__":
    try:
        check()
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        print(f"Changelog check failed. {error}", file=sys.stderr)
        raise SystemExit(1) from error
