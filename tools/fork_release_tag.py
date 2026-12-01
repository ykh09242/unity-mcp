"""Resolve a published stable fork tag through public Git."""

import json
import os
import re
import subprocess
from pathlib import Path

from check_release_evidence import BASE, EvidenceError, digest, require

REMOTE = BASE + ".git"
STABLE_TAG = re.compile(r"ykh09242-v(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}")


def latest_stable_tag(releases: list[list[dict]]) -> str:
    published = [
        (release["published_at"], release["tag_name"])
        for page in releases
        for release in page
        if not release["draft"]
        and not release["prerelease"]
        and release["published_at"]
        and STABLE_TAG.fullmatch(release["tag_name"])
    ]
    require(bool(published), "No published stable fork release found")
    return max(published)[1]


def resolve_stable_tag(tag: str, *, remote: str = REMOTE) -> str:
    require(STABLE_TAG.fullmatch(tag) is not None, "Expected a stable fork release tag")
    ref = f"refs/tags/{tag}"
    peeled_ref = ref + "^{}"
    refs = subprocess.check_output(
        ["git", "ls-remote", "--exit-code", remote, ref, peeled_ref],
        env={**os.environ, "GIT_TERMINAL_PROMPT": "0"},
        text=True,
        timeout=90,
    )
    observed = {}
    for line in refs.splitlines():
        sha, name = line.split("\t")
        require(
            name in {ref, peeled_ref} and name not in observed and digest(sha, 40),
            f"Invalid public Git response for {tag}",
        )
        observed[name] = sha
    require(ref in observed, f"Stable release tag {tag} is missing from public Git")
    return observed.get(peeled_ref, observed[ref])


def main() -> int:
    try:
        pages = subprocess.check_output(
            ["gh", "api", "--paginate", "--slurp", "repos/ykh09242/unity-mcp/releases"],
            timeout=90,
        )
        tag = latest_stable_tag(json.loads(pages))
        sha = resolve_stable_tag(tag)
        with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
            output.write(f"tag={tag}\nsha={sha}\n")
        print(f"Published stable fork origin: {tag} at {sha}")
    except (EvidenceError, OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        raise SystemExit(f"Stable distribution canary: {error}") from error
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
