"""Verify promotion against published release metadata and an exact public tag."""

import json
import subprocess
from pathlib import Path

import pytest
from check_release_evidence import EvidenceError
from check_stable_install import (
    STABLE_SELECTION,
    StableInstall,
    read_selection,
    verify_public_selection,
)

from tests.test_update_source_pins import git


def test_public_selection_checks_annotated_tag_commit(tmp_path, monkeypatch):
    monkeypatch.setenv("GIT_COMMITTER_EMAIL", "release@example.invalid")
    monkeypatch.setenv("GIT_COMMITTER_NAME", "Release Tests")
    monkeypatch.setenv("GIT_AUTHOR_EMAIL", "release@example.invalid")
    monkeypatch.setenv("GIT_AUTHOR_NAME", "Release Tests")
    git(tmp_path, "init", "-q")
    git(tmp_path, "commit", "--allow-empty", "-m", "stable")
    tag = "ykh09242-v2.7.0"
    git(tmp_path, "tag", "-a", tag, "-m", "stable")
    commit = git(tmp_path, "rev-parse", "HEAD")
    selection = StableInstall(tag, commit)
    live_run = subprocess.run

    def public_api(command, **kwargs):
        if command[0] != "gh":
            return live_run(command, **kwargs)
        assert command == ["gh", "api", f"repos/ykh09242/unity-mcp/releases/tags/{tag}"]
        return subprocess.CompletedProcess(
            command,
            0,
            json.dumps(
                {
                    "tag_name": tag,
                    "published_at": "2026-11-30T01:34:07Z",
                    "draft": False,
                    "prerelease": False,
                }
            ).encode(),
        )

    config_key = "url." + tmp_path.as_uri() + ".insteadOf"
    monkeypatch.setenv("GIT_CONFIG_COUNT", "1")
    monkeypatch.setenv("GIT_CONFIG_KEY_0", config_key)
    monkeypatch.setenv("GIT_CONFIG_VALUE_0", "https://github.com/ykh09242/unity-mcp.git")
    monkeypatch.setattr(subprocess, "run", public_api)
    verify_public_selection(selection)
    with pytest.raises(EvidenceError, match="differs from"):
        verify_public_selection(StableInstall(tag, "a" * 40))


@pytest.mark.parametrize(
    ("status", "override", "message"),
    [
        (1, {}, "Cannot read public release"),
        (0, {"draft": True}, "published stable release"),
        (0, {"prerelease": True}, "published stable release"),
        (0, {"published_at": None}, "publication timestamp"),
        (0, {"tag_name": "ykh09242-v2.6.0"}, "published stable release"),
    ],
)
def test_public_selection_rejects_unpublished_or_unrelated_release(
    monkeypatch, status, override, message
):
    tag = "ykh09242-v2.7.0"
    release = {
        "tag_name": tag,
        "draft": False,
        "prerelease": False,
        "published_at": "2026-11-30T01:34:07Z",
        **override,
    }

    def public_api(command, **_kwargs):
        assert command[0] == "gh", "An invalid release should fail before resolving its tag"
        return subprocess.CompletedProcess(command, status, json.dumps(release).encode())

    monkeypatch.setattr(subprocess, "run", public_api)
    with pytest.raises(EvidenceError, match=message):
        verify_public_selection(StableInstall(tag, "a" * 40))


@pytest.mark.parametrize("tag", ["beta", "v2.8.0", "ykh09242-v2.8.0-beta.1"])
def test_record_rejects_moving_upstream_and_prerelease_tags(tmp_path: Path, tag):
    record = tmp_path / STABLE_SELECTION
    record.parent.mkdir()
    record.write_text(json.dumps({"tag": tag, "package_commit": "a" * 40}), encoding="utf-8")

    with pytest.raises(EvidenceError, match="stable fork release tag"):
        read_selection(tmp_path)
