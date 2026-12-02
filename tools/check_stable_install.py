"""Verify the public stable release selected by the onboarding guides."""

import subprocess
from dataclasses import dataclass
from pathlib import Path
from typing import Final

from check_release_evidence import BASE, EvidenceError, digest, load_json, require, text
from fork_release_tag import STABLE_TAG, resolve_stable_tag

STABLE_SELECTION: Final = "website/current-stable-release.json"


@dataclass(frozen=True, slots=True)
class StableInstall:
    tag: str
    package_commit: str

    @property
    def release_url(self) -> str:
        return f"{BASE}/releases/tag/{self.tag}"


def read_selection(repo: Path) -> StableInstall:
    record = load_json((repo / STABLE_SELECTION).read_bytes())
    require(record.keys() == {"tag", "package_commit"}, "Expected only tag and package_commit")
    tag = text(record.get("tag"), "stable tag")
    require(STABLE_TAG.fullmatch(tag) is not None, "Expected a stable fork release tag")
    commit = text(record.get("package_commit"), "stable package commit")
    require(digest(commit, 40), "Expected a full lowercase stable package commit")
    return StableInstall(tag, commit)


def verify_public_selection(selection: StableInstall) -> None:
    """Check the exact public release and tag while allowing a newer release to exist."""
    result = subprocess.run(
        ["gh", "api", f"repos/ykh09242/unity-mcp/releases/tags/{selection.tag}"],
        capture_output=True,
        timeout=45,
        check=False,
    )
    require(result.returncode == 0, f"Cannot read public release {selection.tag}")
    release = load_json(result.stdout)
    require(
        release.get("tag_name") == selection.tag
        and release.get("draft") is False
        and release.get("prerelease") is False
        and bool(text(release.get("published_at"), "release publication timestamp")),
        f"{selection.tag} must be a published stable release",
    )
    require(
        resolve_stable_tag(selection.tag) == selection.package_commit,
        f"Public tag {selection.tag} differs from the selected package commit",
    )


def main() -> int:
    try:
        selection = read_selection(Path(__file__).resolve().parents[1])
        verify_public_selection(selection)
    except (EvidenceError, OSError, subprocess.SubprocessError) as error:
        raise SystemExit(f"Stable install verification failed: {error}") from error
    print(f"Verified stable install {selection.tag} at {selection.package_commit}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
