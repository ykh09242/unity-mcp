"""Published archives must match both the public inventory and committed source."""

import gzip
import hashlib
import io
import json
import tarfile
import zipfile

import pytest
from check_release_evidence import EvidenceError
from published_archives import asset_bytes, checksums, git_blob, check_upm_tarball, wheel_payload


def test_asset_inventory_requires_one_uploaded_file_and_checks_its_digest():
    data = b"content"
    url = "https://github.com/ykh09242/unity-mcp/releases/download/ykh09242-v1.0.0/example.txt"
    asset = {
        "name": "example.txt",
        "browser_download_url": url,
        "state": "uploaded",
        "size": len(data),
        "digest": "sha256:" + hashlib.sha256(data).hexdigest(),
    }

    def get(rows, body=data):
        return asset_bytes(
            {"tag_name": "ykh09242-v1.0.0", "assets": rows},
            "example.txt",
            10,
            download=lambda *_: body,
        )

    assert get([asset]) == data
    for rows in (
        [],
        [asset, asset],
        [dict(asset, size=11)],
        [dict(asset, browser_download_url="https://elsewhere.test")],
    ):
        with pytest.raises(EvidenceError):
            get(rows)
    with pytest.raises(EvidenceError):
        get([asset], b"invalid")


def test_duplicate_or_ambiguous_checksum_entries_are_rejected():
    line = b"a" * 64 + b"  thing.whl\n"
    assert checksums(line) == {"thing.whl": "a" * 64}
    for document in [line * 2, line.replace(b"thing", b"../thing"), line[1:]]:
        with pytest.raises(EvidenceError):
            checksums(document)


def tarball(rows):
    stream = io.BytesIO()
    with tarfile.open(mode="w:gz", fileobj=stream) as archive:
        for name, content in rows:
            entry = tarfile.TarInfo(name)
            entry.size = len(content)
            archive.addfile(entry, io.BytesIO(content))
    return stream.getvalue()


def test_upm_preflight_hashes_every_file_and_requires_complete_git_inventory():
    manifest = json.dumps({"name": "com.ykh09242.unity-mcp", "version": "1.0.0"}).encode()
    expected = {"package.json": git_blob(manifest), "Editor/A.cs": git_blob(b"net")}
    rows = [("package/package.json", manifest), ("package/Editor/A.cs", b"net")]
    check_upm_tarball(tarball(rows), expected)
    for entries in [
        rows[:1],
        rows + [rows[0]],
        [rows[0], (rows[1][0], b"bad")],
        rows + [("package/../escape", b"bad")],
    ]:
        with pytest.raises(EvidenceError):
            check_upm_tarball(tarball(entries), expected)


def test_tgz_inflation_is_bounded_before_tar_parsing(monkeypatch):
    monkeypatch.setattr("published_archives.UNPACK_LIMIT", 512)
    with pytest.raises(EvidenceError, match="expanded"):
        check_upm_tarball(gzip.compress(bytes(513)), {})


def test_wheel_extra_installable_files_are_rejected():
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w") as wheel:
        wheel.writestr("surprise.pth", "content")
    with pytest.raises(EvidenceError, match="unexpected wheel"):
        wheel_payload(stream.getvalue(), {}, {"version": "1.0.0"})
