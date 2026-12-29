"""A materialized pair project holds the committed blob bytes, whatever Git would convert.

Admission compares each working file with its committed blob. A project attribute, the
user's attributes file or a Windows path limit must therefore not change or lose a file.
"""

from hashlib import sha256
from pathlib import Path
import shutil
import sys

import pytest

from services.verification.checkout_diagnostics import CheckoutDivergence, CheckoutInputs
from services.verification.git_draft import _Git, _blob_ids
from services.verification.input_chunks import SourceSample
from services.verification.pair_project import bundle_digest, materialize
from .test_verification_checkout_paths import git

FILES = {
    "Assets/Lf.cs": b"class Lf {}\n// $Id$\n",
    "Assets/Crlf.cs": b"class Crlf {}\r\n// second\r\n",
    "Assets/Mixed.txt": b"one\r\ntwo\nthree\r\n",
    "Assets/Lf.cs.meta": b"fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n",
    "Assets/Blob.bin": b"\x00\x01\r\n\x02\n",
}
ATTRIBUTES = {
    "none": None,
    "text_auto": b"* text=auto\n",
    "text": b"*.cs text\n*.meta text\n*.txt text\n",
    "eol_lf": b"* text eol=lf\n",
    "eol_crlf": b"*.cs text eol=crlf\n*.meta text eol=crlf\n*.txt text eol=crlf\n",
    "no_text": b"* -text\n",
    "ident_and_encoding": b"*.cs ident\n*.meta working-tree-encoding=UTF-16LE-BOM\n",
}


def _stage(source, path, data):
    # Blobs enter the index directly, so no attribute or path limit touches the fixture.
    blob = git(source, "hash-object", "-w", "--stdin", stdin=data).strip().decode("ascii")
    git(source, "update-index", "--add", "--cacheinfo", f"100644,{blob},{path}")


def _transfer(tmp_path, files, *, object_format="sha1"):
    source = tmp_path / "source"
    source.mkdir()
    git(source, "init", "--quiet", "--initial-branch=fixture", f"--object-format={object_format}")
    _stage(source, "Assets/Base.txt", b"base\n")
    git(source, "commit", "--quiet", "-m", "baseline")
    baseline = git(source, "rev-parse", "HEAD").strip().decode("ascii")
    for path, data in files.items():
        _stage(source, path, data)
    git(source, "commit", "--quiet", "-m", "candidate")
    candidate = git(source, "rev-parse", "HEAD").strip().decode("ascii")
    git(source, "branch", "baseline", baseline)
    git(source, "branch", "candidate", candidate)
    transfer = tmp_path / "transfer"
    transfer.mkdir()
    archive = transfer / "project.bundle"
    git(source, "bundle", "create", str(archive), "refs/heads/baseline", "refs/heads/candidate")
    return transfer, baseline, candidate, bundle_digest(archive, baseline, candidate)


def _admit(checkout, commit, paths):
    """Run the product's own admission of working files against their committed blobs."""
    reader = _Git(checkout)
    with reader.blobs(_blob_ids(reader, commit, sorted(paths))) as results:
        committed = dict(results)
    sample = SourceSample()
    comparison = CheckoutInputs(
        checkout, {path: sha256(data).hexdigest() for path, data in committed.items()}, sample
    )
    assert dict(comparison.compare(committed.items())) == committed
    try:
        comparison.check()
    finally:
        sample.finish()
    return committed


@pytest.mark.parametrize("object_format", ["sha1", "sha256"])
def test_bundle_pins_detached_checkout_object_format_and_both_commits(tmp_path, object_format):
    transfer, baseline, candidate, digest = _transfer(tmp_path, FILES, object_format=object_format)

    checkout = materialize(transfer, baseline, candidate, digest, tmp_path / "project")

    assert git(checkout, "rev-parse", "--show-object-format").strip().decode() == object_format
    assert git(checkout, "rev-parse", "HEAD").strip().decode() == candidate
    assert git(checkout, "rev-parse", "baseline").strip().decode() == baseline
    assert _admit(checkout, candidate, FILES) == FILES


@pytest.mark.parametrize("variant", ATTRIBUTES)
def test_materialized_files_equal_their_blobs_for_every_attribute_variant(tmp_path, variant):
    files = dict(FILES)
    if ATTRIBUTES[variant] is not None:
        files[".gitattributes"] = ATTRIBUTES[variant]
    transfer, baseline, candidate, digest = _transfer(tmp_path, files)

    checkout = materialize(transfer, baseline, candidate, digest, tmp_path / "project")

    assert {path: (checkout / path).read_bytes() for path in files} == files
    assert _admit(checkout, candidate, FILES) == FILES
    assert git(checkout, "status", "--porcelain") == b""


def test_user_attributes_file_does_not_change_materialized_bytes(tmp_path, monkeypatch):
    # Git reads $XDG_CONFIG_HOME/git/attributes unless core.attributesFile names another file.
    configuration = tmp_path / "user-config"
    (configuration / "git").mkdir(parents=True)
    (configuration / "git" / "attributes").write_bytes(b"* text eol=crlf\n")
    monkeypatch.setenv("XDG_CONFIG_HOME", str(configuration))
    transfer, baseline, candidate, digest = _transfer(tmp_path, FILES)

    checkout = materialize(transfer, baseline, candidate, digest, tmp_path / "project")

    assert _admit(checkout, candidate, FILES) == FILES


def test_materialized_path_beyond_the_windows_limit_checks_out(tmp_path):
    deep = "Assets/" + "/".join(["a" * 60] * 4) + "/Deep.cs"
    files = {**FILES, deep: b"class Deep {}\n"}
    transfer, baseline, candidate, digest = _transfer(tmp_path, files)
    destination = tmp_path / "project"
    assert len(str(destination / deep)) > 260

    checkout = materialize(transfer, baseline, candidate, digest, destination)

    # Python opens a long Windows path only in its extended form.
    extended = "\\\\?\\" if sys.platform == "win32" else ""
    try:
        assert Path(extended + str(checkout / deep)).read_bytes() == files[deep]
    finally:
        shutil.rmtree(extended + str(checkout / "Assets" / ("a" * 60)), ignore_errors=True)


def test_input_edited_after_materialization_is_still_rejected(tmp_path):
    transfer, baseline, candidate, digest = _transfer(
        tmp_path, {**FILES, ".gitattributes": ATTRIBUTES["text_auto"]}
    )
    checkout = materialize(transfer, baseline, candidate, digest, tmp_path / "project")
    edited = checkout / "Assets" / "Lf.cs"
    edited.write_bytes(edited.read_bytes().replace(b"\n", b"\r\n"))

    with pytest.raises(CheckoutDivergence) as refusal:
        _admit(checkout, candidate, FILES)

    assert [(row["path"], row["kind"]) for row in refusal.value.findings] == [
        ("Assets/Lf.cs", "line_endings")
    ]
    # The hint names the override that test_documented_override_restores_blob_bytes runs.
    assert "'* -text' to .git/info/attributes" in refusal.value.findings[0]["hint"]


def test_documented_override_restores_blob_bytes(tmp_path):
    # The steps in docs/verification-player-reproduction.md and in the line_endings hint.
    transfer, _, candidate, _ = _transfer(
        tmp_path, {**FILES, ".gitattributes": ATTRIBUTES["eol_crlf"]}
    )
    source = tmp_path / "source"
    plain = tmp_path / "plain"
    git(tmp_path, "clone", "--quiet", "--config", "core.autocrlf=false", str(source), str(plain))
    git(plain, "checkout", "--quiet", "--detach", candidate)
    assert (plain / "Assets" / "Lf.cs").read_bytes() != FILES["Assets/Lf.cs"]

    checkout = tmp_path / "override"
    git(
        tmp_path,
        "clone",
        "--quiet",
        "--no-checkout",
        "--config",
        "core.autocrlf=false",
        str(source),
        str(checkout),
    )
    (checkout / ".git" / "info" / "attributes").write_bytes(b"* -text\n")
    git(checkout, "checkout", "--quiet", "--detach", candidate)

    assert _admit(checkout, candidate, FILES) == FILES


def test_failed_git_call_names_its_subcommand(tmp_path):
    # An unborn HEAD fails predictably even when pytest's temp root is inside a checkout.
    git(tmp_path, "init", "--quiet", "--initial-branch=fixture")
    with pytest.raises(ValueError, match="^candidate_git_checkout_failed$"):
        _Git(tmp_path).read("-c", "core.hooksPath=.git/unused-hooks", "checkout", "--quiet", "HEAD")
    with pytest.raises(ValueError, match="^candidate_git_ls-tree_failed$"):
        _Git(tmp_path).read("--literal-pathspecs", "ls-tree", "-z", "HEAD", "--", "Assets")
    with pytest.raises(ValueError, match="^candidate_git_rev-parse_failed$"):
        _Git(tmp_path).read("rev-parse", "--verify", "HEAD")
