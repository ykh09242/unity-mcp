"""The smaller installation must select exactly the Server tree at the committed pin."""

import hashlib
import json
import subprocess
from io import BytesIO
from pathlib import Path

import pytest
from check_release_evidence import EvidenceError
from check_release_evidence import git as read_git
from server_tree_launcher import BuildDiagnostics, installed_build, sources, transferred_archive

from tests.test_check_source_pin_drift import commit
from tests.test_check_source_pin_drift import history as history  # noqa: PLC0414 - pytest fixture
from tests.test_update_source_pins import git, put

ROOT = Path(__file__).resolve().parents[2]


def test_server_only_source_uses_pinned_server_tree_not_the_package_commit(history):
    repo, pin, package = history
    result = sources(repo, package)
    tree = git(repo, "rev-parse", f"{pin}:Server")
    assert result["server_commit"] == pin
    assert result["server_tree"] == tree
    assert result["tree_url"].endswith(f"/archive/{tree}.zip")
    assert result["repository_url"].endswith(f"/archive/{pin}.zip#subdirectory=Server")


def test_repository_fallback_supports_package_metadata_without_generated_inputs(history):
    repo, pin, _ = history
    git(repo, "rm", "release-source-inputs.json")
    historical_package = commit(repo)
    with pytest.raises(EvidenceError, match="Missing release-source-inputs.json"):
        sources(repo, historical_package)

    assert sources(repo, historical_package, repository_only=True) == {
        "package_commit": historical_package,
        "server_commit": pin,
        "repository_url": f"https://github.com/ykh09242/unity-mcp/archive/{pin}.zip#subdirectory=Server",
    }
    selected = sources(repo, historical_package, repository_only=True, check_identity=True)
    assert selected["build_diagnostics"] == BuildDiagnostics.UNAVAILABLE


def test_repository_fallback_does_not_accept_inconsistent_generated_inputs(history):
    repo, _, _ = history
    put(repo, "release-source-inputs.json", "{}")
    with pytest.raises(EvidenceError, match="Generated source inputs differ"):
        sources(repo, commit(repo), repository_only=True)


def test_beta_identity_requires_the_build_module(history):
    repo, _, package = history
    with pytest.raises(EvidenceError, match="requires the tree-aware build parser"):
        sources(repo, package, check_identity=True, require_tree_aware=True)


@pytest.mark.parametrize(
    ("tag", "pin", "repository", "expected"),
    [
        (
            "ykh09242-v2.6.0",
            "737602878ce5b5b20bb1c60cb4b4ad81eeef2bba",
            False,
            BuildDiagnostics.LEGACY,
        ),
        (
            "ykh09242-v1.2.1",
            "54e3f1464620e1300fe8b81aef45dc14e6678e33",
            True,
            BuildDiagnostics.UNAVAILABLE,
        ),
    ],
)
def test_known_historical_tags_choose_the_committed_build_capability(
    tag, pin, repository, expected
):
    try:
        read_git(ROOT, "show-ref", "--verify", f"refs/tags/{tag}")
        read_git(ROOT, "cat-file", "-t", pin)
    except EvidenceError:
        pytest.skip("Published Git tag and server object are unavailable in a shallow clone")

    choice = sources(ROOT, tag, repository_only=repository, check_identity=True)
    assert choice["server_commit"] == pin and choice["build_diagnostics"] == expected
    if not repository:
        with pytest.raises(EvidenceError, match="requires the tree-aware build parser"):
            sources(ROOT, tag, check_identity=True, require_tree_aware=True)


@pytest.mark.parametrize(
    ("diagnostics", "available", "tree", "observed", "expected"),
    [
        (BuildDiagnostics.TREE_AWARE, True, False, "a" * 40, "commit"),
        (BuildDiagnostics.TREE_AWARE, True, True, None, "tree_only"),
        (BuildDiagnostics.LEGACY, True, False, "a" * 40, "commit"),
        (BuildDiagnostics.LEGACY, True, True, "b" * 40, "legacy_tree_reported_as_commit"),
        (BuildDiagnostics.UNAVAILABLE, False, False, None, "archive_origin_only"),
        (BuildDiagnostics.TREE_AWARE, True, True, "b" * 40, "unexpected source commit"),
        (BuildDiagnostics.TREE_AWARE, True, False, None, "unexpected source commit"),
        (
            BuildDiagnostics.TREE_AWARE,
            False,
            True,
            None,
            "differ from the selected source capability",
        ),
        (
            BuildDiagnostics.UNAVAILABLE,
            True,
            False,
            None,
            "differ from the selected source capability",
        ),
    ],
)
def test_installed_identity_distinguishes_repository_tree_and_legacy(
    tmp_path, monkeypatch, diagnostics, available, tree, observed, expected
):
    base = "https://github.com/ykh09242/unity-mcp/archive"
    pin = "a" * 40
    selected = {
        "package_commit": "c" * 40,
        "server_commit": pin,
        "build_diagnostics": diagnostics,
        "repository_url": f"{base}/{pin}.zip#subdirectory=Server",
        "server_tree": "b" * 40,
        "tree_url": f"{base}/{'b' * 40}.zip",
    }
    source = selected["tree_url" if tree else "repository_url"]
    archive = {"archive_info": {}, "url": source.split("#")[0]}
    if not tree:
        archive["subdirectory"] = "Server"

    def installed(args, *, cwd, env, timeout):
        assert args[0:2] == ["uv", "run"]
        assert cwd == tmp_path and env == {"UV_CACHE_DIR": "fixture"}
        assert timeout == 90
        assert "--offline" in args
        assert "ykh09242-unity-mcp-server @ " + source in args
        return json.dumps(
            {
                "archive": archive,
                "has_build_diagnostics": available,
                "source_commit": observed,
                "version": "2.7.0",
            }
        )

    monkeypatch.setattr(subprocess, "check_output", installed)
    if expected in {"unexpected source commit", "differ from the selected source capability"}:
        with pytest.raises(EvidenceError, match=expected):
            installed_build(
                selected, source, "uv", tmp_path, {"UV_CACHE_DIR": "fixture"}, tree=tree
            )
        return
    assert installed_build(
        selected, source, "uv", tmp_path, {"UV_CACHE_DIR": "fixture"}, tree=tree
    ) == {"version": "2.7.0", "reported_source_commit": observed, "identity": expected}


def test_installed_identity_refuses_an_unrelated_archive(tmp_path, monkeypatch):
    monkeypatch.setattr(
        subprocess,
        "check_output",
        lambda *_args, **_kwargs: json.dumps(
            {"archive": {"archive_info": {}, "url": "https://example.invalid/wrong.zip"}}
        ),
    )
    with pytest.raises(EvidenceError, match="different source archive"):
        installed_build(
            {
                "package_commit": "c" * 40,
                "server_commit": "a" * 40,
                "repository_url": "https://example.invalid/expected.zip#subdirectory=Server",
            },
            "https://example.invalid/expected.zip#subdirectory=Server",
            "uv",
            tmp_path,
            {},
            tree=False,
        )


def test_comparison_counts_streamed_source_bytes_and_fails_on_limit():
    source = b"PK" + b"a" * 100
    assert transferred_archive(
        "https://example.test/archive.zip", open_url=lambda *_args, **kw: BytesIO(source)
    ) == {"source_bytes": len(source), "sha256": hashlib.sha256(source).hexdigest()}
    with pytest.raises(EvidenceError, match="size"):
        transferred_archive(
            "https://example.test/archive.zip",
            limit=10,
            open_url=lambda *_args, **kw: BytesIO(source),
        )
