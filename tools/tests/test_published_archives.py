"""Published archives must match both the public inventory and committed source."""

import base64
import gzip
import hashlib
import io
import json
import tarfile
import zipfile

import pytest
import published_archives as archives
from check_release_evidence import EvidenceError
from published_archives import asset_bytes, checksums, git_blob, check_upm_tarball, wheel_payload
from tests.test_check_source_pin_drift import commit, set_pin
from tests.test_update_source_pins import git, put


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


def staged_fixture(tmp_path, *, wheel_version=b"Wheel-Version: 1.0\n", extra_headers=b""):
    repo = tmp_path / "repo"
    repo.mkdir()
    git(repo, "init", "-q")
    put(repo, "Server/src/main.py", "# fixture")
    put(repo, "Server/LICENSE", "fixture license")
    put(
        repo,
        "Server/pyproject.toml",
        """[project]
name = "ykh09242-unity-mcp-server"
version = "2.0.0"
requires-python = ">=3.11"
dependencies = []
[project.scripts]
probe = "main:run"
[tool.setuptools.package-data]
""",
    )
    pin = commit(repo)
    set_pin(repo, pin)
    revision = commit(repo)
    stage = tmp_path / "stage"
    stage.mkdir()
    upm = stage / "com.ykh09242.unity-mcp-1.0.0.tgz"
    package_bytes = (repo / "MCPForUnity/package.json").read_bytes()
    upm.write_bytes(tarball([("package/package.json", package_bytes)]))
    dist = "ykh09242_unity_mcp_server-2.0.0"
    wheel = stage / (dist + "-py3-none-any.whl")
    prefix = dist + ".dist-info/"
    payload = {
        "main.py": b"# fixture",
        prefix
        + "METADATA": b"Metadata-Version: 2.4\nName: ykh09242-unity-mcp-server\nVersion: 2.0.0\nRequires-Python: >=3.11\n"
        + extra_headers,
        prefix + "WHEEL": wheel_version + b"Tag: py3-none-any\nRoot-Is-Purelib: true\n",
        prefix + "entry_points.txt": b"[console_scripts]\nprobe = main:run\n",
        prefix + "top_level.txt": b"main\n",
        prefix + "licenses/LICENSE": b"fixture license",
    }
    record = []
    for path, content in payload.items():
        digest = base64.urlsafe_b64encode(hashlib.sha256(content).digest()).rstrip(b"=").decode()
        record.append(f"{path},sha256={digest},{len(content)}\n")
    record.append(f"{prefix}RECORD,,\n")
    payload[prefix + "RECORD"] = "".join(record).encode()
    with zipfile.ZipFile(wheel, "w") as archive:
        for name, content in payload.items():
            archive.writestr(name, content)
    manifest = {
        "release_version": "1.0.0",
        "component_versions": {"unity": "1.0.0", "server": "2.0.0"},
        "source_commits": {"package_P_and_tag_target": revision, "server_S": pin},
        "artifacts": [
            {
                "file": path.name,
                "size": path.stat().st_size,
                "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
            }
            for path in (upm, wheel)
        ],
    }
    return stage, repo, revision, manifest


@pytest.mark.parametrize(
    "version", [b"", b"Wheel-Version: 2.0\n", b"Wheel-Version: 1.x\n", b"Wheel-Version: 1.0\n" * 2]
)
def test_wheel_preflight_rejects_an_unusable_format_version(tmp_path, version):
    stage, _, _, _ = staged_fixture(tmp_path, wheel_version=version)
    project = {
        "name": archives.SERVER,
        "version": "2.0.0",
        "requires-python": ">=3.11",
        "dependencies": [],
        "scripts": {"probe": "main:run"},
    }
    expected = {"main.py": git_blob(b"# fixture")}
    with pytest.raises(EvidenceError, match="Wheel-Version"):
        wheel_payload(next(stage.glob("*.whl")).read_bytes(), expected, project)


@pytest.mark.parametrize(
    "headers,valid",
    [
        (["dev-tools", "empty"], True),
        ([], False),
        (["dev-tools"], False),
        (["dev-tools", "DEV_tools"], False),
        (["dev-tools", "empty", "extra"], False),
    ],
)
def test_wheel_requires_each_declared_extra_once(tmp_path, headers, valid):
    extra_metadata = "".join(f"Provides-Extra: {name}\n" for name in headers)
    extra_metadata += 'Requires-Dist: pytest; extra == "dev-tools"\n'
    stage, _, _, _ = staged_fixture(tmp_path, extra_headers=extra_metadata.encode())
    project = {
        "version": "2.0.0",
        "requires-python": ">=3.11",
        "dependencies": [],
        "optional-dependencies": {"Dev_Tools": ["pytest"], "empty": []},
        "scripts": {"probe": "main:run"},
    }
    data = next(stage.glob("*.whl")).read_bytes()
    expected = {"main.py": git_blob(b"# fixture")}
    if valid:
        wheel_payload(data, expected, project)
    else:
        with pytest.raises(EvidenceError, match="Provides-Extra"):
            wheel_payload(data, expected, project)


def test_staged_and_published_assets_bind_the_same_sources_and_bytes(tmp_path, monkeypatch):
    stage, repo, revision, manifest = staged_fixture(tmp_path)
    tag = "ykh09242-v1.0.0"
    sums = stage / "SHA256SUMS.txt"
    (stage / "notes.txt").write_bytes(b"supplement")

    def stage_manifest():
        (stage / "release-manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
        sums.write_bytes(
            "".join(
                f"{hashlib.sha256(path.read_bytes()).hexdigest()}  {path.name}\n"
                for path in sorted(stage.iterdir())
                if path != sums
            ).encode()
        )

    stage_manifest()

    def preflight():
        return archives.verify_staged_archives(stage, tag, repo, revision)

    proof = preflight()
    digest = hashlib.sha256(sums.read_bytes()).hexdigest()
    assert proof["sha256sums_digest"] == digest and "upm_install" not in proof
    rows = [
        {
            "name": p.name,
            "state": "uploaded",
            "digest": "sha256:" + hashlib.sha256(p.read_bytes()).hexdigest(),
        }
        for p in stage.iterdir()
    ]
    release = {
        "tag_name": tag,
        "published_at": "2026-11-30T01:34:08Z",
        "assets": rows,
        "body": f"{archives.STAGED_MARKER}`{digest}`",
    }
    monkeypatch.setattr(archives, "asset_bytes", lambda _, name, limit: (stage / name).read_bytes())
    monkeypatch.setattr(archives, "resolve_tarball", lambda *args: "stubbed in this test")
    wheel_probes = []
    monkeypatch.setattr(archives, "probe_wheel", lambda wheel, *_: wheel_probes.append(wheel.name))
    current = archives.verify_archives(release, repo, revision, None, None)
    assert current["sha256sums_digest"] == digest
    assert current["staging_verification"] == "matched prepared digest"
    # The previous post-publication contract permitted supplemental uploads outside the checksum file.
    historical = dict(
        release,
        body="Original release notes",
        published_at="2026-11-30T01:34:07Z",
        assets=[*rows, {"name": "supplement.txt"}],
    )
    legacy = archives.verify_archives(historical, repo, revision, None, None)
    assert legacy["staging_verification"] == "not recorded before staging requirement"
    assert legacy["sha256sums_digest"] == digest and legacy["upm_install"] == "stubbed in this test"
    inspection = archives.verify_archives(historical, repo, revision, None, None, inspect_only=True)
    assert inspection["assets"] == legacy["assets"] and "upm_install" not in inspection
    assert wheel_probes == [next(stage.glob("*.whl")).name] * 2
    with pytest.raises(EvidenceError, match="one staged digest"):
        archives.verify_archives(
            dict(release, body="Original release notes"), repo, revision, None, None
        )

    (stage / "notes.txt").write_bytes(b"changed")
    with pytest.raises(EvidenceError, match="SHA256SUMS mismatch"):
        preflight()
    stage_manifest()
    with pytest.raises(EvidenceError, match="differs from staged digest"):
        archives.verify_archives(release, repo, revision, None, None)
    manifest["source_commits"]["server_S"] = revision
    stage_manifest()
    with pytest.raises(EvidenceError, match="manifest differs from Git"):
        preflight()
    with pytest.raises(EvidenceError, match="manifest differs from Git"):
        archives.verify_archives(historical, repo, revision, None, None)
    next(stage.glob("*.whl")).unlink()
    with pytest.raises(EvidenceError, match="inventory differs"):
        preflight()


@pytest.mark.parametrize("stamp", [None, "", "2026-11-30", "2026-11-30T01:34:07+09:00"])
def test_publication_cutoff_requires_github_timestamp(stamp):
    with pytest.raises(EvidenceError, match="UTC publication time"):
        archives.staged_digest_for_publication({"published_at": stamp, "body": ""})
