"""The smaller installation must select exactly the Server tree at the committed pin."""

import hashlib
import json
import subprocess
from io import BytesIO

import pytest
from check_release_evidence import EvidenceError
from server_tree_launcher import LEGACY_2_7_0_SERVER, installed_build, sources, transferred_archive

from tests.test_check_source_pin_drift import commit
from tests.test_check_source_pin_drift import history as history  # noqa: PLC0414 - pytest fixture
from tests.test_update_source_pins import git, put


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


def test_repository_fallback_does_not_accept_inconsistent_generated_inputs(history):
    repo, _, _ = history
    put(repo, "release-source-inputs.json", "{}")
    with pytest.raises(EvidenceError, match="Generated source inputs differ"):
        sources(repo, commit(repo), repository_only=True)


@pytest.mark.parametrize(
    ("pin", "tree", "observed", "expected"),
    [
        ("a" * 40, False, "a" * 40, "commit"),
        ("a" * 40, True, None, "tree_only"),
        (LEGACY_2_7_0_SERVER, False, LEGACY_2_7_0_SERVER, "commit"),
        (LEGACY_2_7_0_SERVER, True, "b" * 40, "legacy_tree_reported_as_commit"),
        ("a" * 40, True, "b" * 40, "unexpected source commit"),
        ("a" * 40, False, None, "unexpected source commit"),
    ],
)
def test_installed_identity_distinguishes_repository_tree_and_legacy(
    tmp_path, monkeypatch, pin, tree, observed, expected
):
    base = "https://github.com/ykh09242/unity-mcp/archive"
    selected = {
        "package_commit": "c" * 40,
        "server_commit": pin,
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
        return json.dumps({"archive": archive, "source_commit": observed, "version": "2.7.0"})

    monkeypatch.setattr(subprocess, "check_output", installed)
    if expected == "unexpected source commit":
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
