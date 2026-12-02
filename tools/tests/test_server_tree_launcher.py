"""The smaller installation must select exactly the Server tree at the committed pin."""

import hashlib
from io import BytesIO

import pytest
from check_release_evidence import EvidenceError
from server_tree_launcher import sources, transferred_archive
from tests.test_check_source_pin_drift import history as history  # noqa: PLC0414 - pytest fixture
from tests.test_update_source_pins import git


def test_server_only_source_uses_pinned_server_tree_not_the_package_commit(history):
    repo, pin, package = history
    result = sources(repo, package)
    tree = git(repo, "rev-parse", f"{pin}:Server")
    assert result["server_commit"] == pin
    assert result["server_tree"] == tree
    assert result["tree_url"].endswith(f"/archive/{tree}.zip")
    assert result["repository_url"].endswith(f"/archive/{pin}.zip#subdirectory=Server")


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
