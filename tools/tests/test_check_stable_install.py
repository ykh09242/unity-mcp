"""Verify promotion against published release metadata and an exact public tag."""

import json
import runpy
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


@pytest.mark.parametrize("wrong_commit", [False, True])
def test_publication_check_uses_the_checkout_selection(tmp_path, monkeypatch, capsys, wrong_commit):
    root = Path(__file__).resolve().parents[2]
    selection = read_selection(root)
    candidate = tmp_path / STABLE_SELECTION
    candidate.parent.mkdir()
    record = json.loads((root / STABLE_SELECTION).read_bytes())
    if wrong_commit:
        package = json.loads((root / "MCPForUnity/package.json").read_bytes())
        server_commit = package["mcpServerSource"].split("/archive/", 1)[1].split(".zip", 1)[0]
        assert server_commit != record["package_commit"]
        record["package_commit"] = server_commit
    candidate.write_text(json.dumps(record), encoding="utf-8")
    script = tmp_path / "tools/check_stable_install.py"
    script.parent.mkdir()
    script.write_bytes((root / "tools/check_stable_install.py").read_bytes())

    release = ["gh", "api", f"repos/ykh09242/unity-mcp/releases/tags/{selection.tag}"]
    ref = f"refs/tags/{selection.tag}"
    tag = [
        "git",
        "ls-remote",
        "--exit-code",
        "https://github.com/ykh09242/unity-mcp.git",
        ref,
        ref + "^{}",
    ]
    calls = []

    def public_api(command, **_kwargs):
        calls.append(command)
        if command == release:
            return subprocess.CompletedProcess(
                command,
                0,
                json.dumps(
                    {
                        "tag_name": selection.tag,
                        "published_at": "2026-11-30T01:34:07Z",
                        "draft": False,
                        "prerelease": False,
                    }
                ).encode(),
            )
        assert command == tag
        return subprocess.CompletedProcess(
            command, 0, f"{'f' * 40}\t{ref}\n{selection.package_commit}\t{ref}^{{}}\n"
        )

    monkeypatch.setattr(subprocess, "run", public_api)
    with pytest.raises(SystemExit) as result:
        runpy.run_path(str(script), run_name="__main__")
    assert calls == [release, tag]
    if wrong_commit:
        assert "differs from the selected package commit" in str(result.value.code)
        assert not capsys.readouterr().out
    else:
        assert result.value.code == 0
        assert f"Verified stable install {selection.tag} at {selection.package_commit}" in (
            capsys.readouterr().out
        )


def test_public_selection_checks_annotated_tag_commit(tmp_path, monkeypatch):
    git(tmp_path, "init", "-q")
    git(tmp_path, "commit", "--allow-empty", "-m", "stable")
    tag = "ykh09242-v2.7.0"
    git(tmp_path, "tag", "-a", tag, "-m", "stable")
    commit = git(tmp_path, "rev-parse", "HEAD")
    selection = StableInstall(tag, commit)
    live_run = subprocess.run

    def public_api(command, **kwargs):
        if command[0] == "git":
            redirect = (
                f"url.{tmp_path.as_uri()}.insteadOf=https://github.com/ykh09242/unity-mcp.git"
            )
            return live_run(["git", "-c", redirect, *command[1:]], **kwargs)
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
