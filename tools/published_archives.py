"""Bind staged or published stable release assets to immutable Git objects."""

import argparse
import base64
import configparser
import csv
from datetime import datetime, timezone
from email.parser import BytesParser
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tarfile
from tempfile import TemporaryDirectory
import tomllib
from urllib.request import urlopen
import zipfile
import zlib

from check_release_evidence import BASE, EvidenceError, committed, git, load_json, require
from check_source_pin_drift import source_pin
from fork_release_tag import STABLE_TAG

PACKAGE = "com.ykh09242.unity-mcp"
SERVER = "ykh09242-unity-mcp-server"
UNPACK_LIMIT = 128 * 1024**2
MEMBER_LIMIT = 8192
STAGED_MARKER = "Staged SHA256SUMS.txt digest: "
# GitHub's published_at for the last existing stable release, ykh09242-v2.7.0.
LAST_PRE_STAGING_PUBLICATION = datetime(2026, 11, 30, 1, 34, 7, tzinfo=timezone.utc)


def download_bytes(url, limit):
    with urlopen(url, timeout=45) as response:
        return response.read(limit + 1)


def asset_bytes(release, name, limit, *, download=download_bytes):
    tag = release["tag_name"]
    require(STABLE_TAG.fullmatch(tag) is not None, "Expected a stable release tag")
    matches = [row for row in release["assets"] if row["name"] == name]
    require(len(matches) == 1, f"Expected one uploaded {name}")
    row = matches[0]
    url = f"{BASE}/releases/download/{tag}/{name}"
    size = row["size"]
    require(
        row["state"] == "uploaded"
        and row["browser_download_url"] == url
        and type(size) is int
        and 0 < size <= limit,
        f"Invalid published asset inventory for {name}",
    )
    data = download(url, size)
    require(
        len(data) == size and row["digest"] == "sha256:" + hashlib.sha256(data).hexdigest(),
        f"Published asset size or digest differs: {name}",
    )
    return data


def checksums(data):
    result = {}
    for line in data.decode("ascii").splitlines():
        parsed = re.fullmatch(r"([a-f0-9]{64})  ([a-zA-Z0-9][a-zA-Z0-9_.-]*)", line)
        require(
            parsed is not None and parsed[2] not in result, "Invalid/duplicate SHA256SUMS entry"
        )
        result[parsed[2]] = parsed[1]
    return result


def git_blobs(repo, revision, folder):
    rows = {}
    for record in git(repo, "ls-tree", "-rz", f"{revision}:{folder}").split(b"\0"):
        if record:
            header, name = record.decode().split("\t", 1)
            mode, kind, oid = header.split()
            require(kind == "blob" and mode in ("100644", "100755"), "Expected regular Git files")
            rows[name] = oid
    return rows


def git_blob(data):
    return hashlib.sha1(f"blob {len(data)}\0".encode() + data, usedforsecurity=False).hexdigest()


def check_upm_tarball(data, expected):
    """Check all archive members before the native package manager sees the tarball."""
    with gzip.GzipFile(fileobj=io.BytesIO(data)) as source:
        raw = source.read(UNPACK_LIMIT + 1)
    require(len(raw) <= UNPACK_LIMIT, "UPM archive exceeds expanded size limit")
    seen = set()
    directories = {parent.as_posix() for name in expected for parent in Path(name).parents}
    with tarfile.open(mode="r:", fileobj=io.BytesIO(raw)) as archive:
        for count, member in enumerate(archive, 1):
            require(count <= MEMBER_LIMIT, "Too many UPM members")
            path = member.name.removeprefix("package/")
            if member.isdir():
                require(
                    member.name == "package"
                    or member.name == f"package/{path}"
                    and path in directories,
                    "Unexpected UPM directory",
                )
                continue
            require(
                member.isfile()
                and not member.issparse()
                and member.name == f"package/{path}"
                and path in expected
                and path not in seen
                and member.size <= UNPACK_LIMIT,
                "Unexpected UPM member",
            )
            content = archive.extractfile(member).read()
            require(git_blob(content) == expected[path], f"UPM payload differs from Git: {path}")
            seen.add(path)
    require(seen == expected.keys(), "UPM archive is missing committed files")


def resolve_tarball(tarball, expected, manifest, work, resources, unity_version, env):
    packages = work / "project" / "Packages"
    packages.mkdir(parents=True)
    (packages.parent / "Assets").mkdir()
    reference = f"file:../../{tarball.name}"
    (packages / "manifest.json").write_text(
        json.dumps({"dependencies": {PACKAGE: reference}}), encoding="utf-8"
    )
    upm = (
        resources
        / "Server"
        / ("UnityPackageManager.exe" if os.name == "nt" else "UnityPackageManager")
    )
    subprocess.run(
        [
            upm,
            "--cache-path",
            work / "upm-cache",
            "--disable-service-config",
            "--log-file",
            work / "upm.log",
            "resolve",
            "--resources-path",
            resources,
            "--project-path",
            packages,
            "--unity-version",
            unity_version,
        ],
        env=env,
        cwd=work,
        check=True,
        timeout=300,
    )
    lock = load_json((packages / "packages-lock.json").read_bytes())["dependencies"][PACKAGE]
    require(
        lock["depth"] == 0 and lock["source"] == "local-tarball" and lock["version"] == reference,
        "UPM did not lock the exact direct tarball dependency",
    )
    [installed] = (packages.parent / "Library" / "PackageCache").glob(f"{PACKAGE}@*")
    # UPM rewrites its cached manifest with a content fingerprint. The archive's
    # original manifest already passed an exact blob comparison before resolution.
    cached = load_json((installed / "package.json").read_bytes())
    fingerprint = cached.pop("_fingerprint", "")
    require(
        cached == manifest
        and re.fullmatch(r"[0-9a-f]{32}", fingerprint)
        and installed.name == f"{PACKAGE}@{fingerprint[:12]}",
        "Unexpected UPM cached manifest",
    )
    observed = {
        path.relative_to(installed).as_posix(): git_blob(path.read_bytes())
        for path in installed.rglob("*")
        if path.is_file() and path != installed / "package.json"
    }
    other_files = {name: oid for name, oid in expected.items() if name != "package.json"}
    if observed != other_files:
        changed = sorted(
            path
            for path in other_files.keys() | observed.keys()
            if other_files.get(path) != observed.get(path)
        )
        raise ValueError(f"UPM installed files differ from Git ({len(changed)}): {changed[:5]}")
    return {
        "source": lock["source"],
        "depth": lock["depth"],
        "files": len(expected),
        "unity_version": unity_version,
    }


def wheel_payload(data, expected, project):
    version = project["version"]
    dist = f"{SERVER.replace('-', '_')}-{version}.dist-info/"
    metadata_files = {
        dist + name
        for name in (
            "METADATA",
            "WHEEL",
            "entry_points.txt",
            "top_level.txt",
            "RECORD",
            "licenses/LICENSE",
        )
    }
    seen = {}
    meta = {}
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        entries = archive.infolist()
        require(
            len(entries) <= MEMBER_LIMIT and sum(row.file_size for row in entries) <= UNPACK_LIMIT,
            "Wheel exceeds expansion limit",
        )
        for row in entries:
            path = row.filename
            require(
                (path in expected or path in metadata_files)
                and path not in seen
                and stat.S_IFMT(row.external_attr >> 16) in (0, stat.S_IFREG),
                f"Duplicate or unexpected wheel member: {path}",
            )
            content = archive.read(row)
            if path in expected:
                require(
                    git_blob(content) == expected[path], f"Wheel payload differs from Git: {path}"
                )
            if path in metadata_files:
                meta[path.removeprefix(dist)] = content
            checksum = (
                base64.urlsafe_b64encode(hashlib.sha256(content).digest()).rstrip(b"=").decode()
            )
            seen[path] = ("sha256=" + checksum, str(len(content)))
    require(seen.keys() == expected.keys() | metadata_files, "Wheel is missing expected files")
    manifest = BytesParser().parsebytes(meta["METADATA"])
    require(
        manifest.get_all("Name") == [SERVER] and manifest.get_all("Version") == [version],
        "Wheel identity differs from pinned project",
    )
    from packaging.requirements import Requirement
    from packaging.utils import canonicalize_name

    groups = project.get("optional-dependencies", {})
    expected_extras = {canonicalize_name(group) for group in groups}
    provided_extras = [canonicalize_name(group) for group in manifest.get_all("Provides-Extra", [])]
    require(
        len(expected_extras) == len(groups) == len(provided_extras)
        and expected_extras == set(provided_extras),
        "Wheel Provides-Extra declarations differ from Git",
    )
    requirements = {Requirement(item) for item in project["dependencies"]}
    for group, declarations in groups.items():
        requirements.update(Requirement(f'{item}; extra == "{group}"') for item in declarations)
    require(
        manifest.get_all("Requires-Python") == [project["requires-python"]]
        and {Requirement(item) for item in manifest.get_all("Requires-Dist", [])} == requirements,
        "Wheel dependencies differ from Git",
    )
    tags = BytesParser().parsebytes(meta["WHEEL"])
    versions = tags.get_all("Wheel-Version", [])
    require(
        len(versions) == 1 and re.fullmatch(r"1\.[0-9]+", versions[0]) is not None,
        "Expected one supported Wheel-Version in WHEEL metadata",
    )
    require(
        tags.get_all("Tag") == ["py3-none-any"] and tags.get_all("Root-Is-Purelib") == ["true"],
        "Expected a platform-independent pure Python wheel",
    )
    points = configparser.ConfigParser(interpolation=None)
    points.read_string(meta["entry_points.txt"].decode())
    require(
        points.sections() == ["console_scripts"]
        and dict(points["console_scripts"]) == project["scripts"],
        "Wheel entry points differ from Git",
    )
    seen[dist + "RECORD"] = ("", "")
    for path, digest, size in csv.reader(io.StringIO(meta["RECORD"].decode())):
        require(seen.pop(path, None) == (digest, size), "Invalid wheel RECORD member")
    require(not seen, "Incomplete wheel RECORD")


def isolated_env(work):
    env = {
        key: os.environ[key]
        for key in ("PATH", "SYSTEMROOT", "WINDIR", "COMSPEC", "PATHEXT", "LANG", "LC_ALL")
        if key in os.environ
    }
    env.update(
        HOME=str(work),
        USERPROFILE=str(work),
        TEMP=str(work),
        TMP=str(work),
        TMPDIR=str(work),
        UV_CACHE_DIR=str(work / "uv-cache"),
        UV_PYTHON_DOWNLOADS="never",
        PYTHONNOUSERSITE="1",
        PYTHONUTF8="1",
    )
    if os.name == "nt":
        for name in ("LOCALAPPDATA", "APPDATA", "ALLUSERSPROFILE", "PROGRAMDATA"):
            directory = work / name
            directory.mkdir()
            env[name] = str(directory)
    return env


def probe_wheel(wheel, project, work, env):
    """Install dependencies from the trusted project, then the verified wheel, without credentials."""
    uv = shutil.which("uv")
    require(bool(uv), "uv is required to install and probe the wheel")
    venv = work / "venv"
    binaries = venv / ("Scripts" if os.name == "nt" else "bin")
    suffix = ".exe" if os.name == "nt" else ""
    interpreter = binaries / ("python" + suffix)

    def run(args):
        return subprocess.run(
            args, env=env, cwd=work, timeout=240, check=True, stdout=subprocess.PIPE
        )

    run([uv, "venv", "--no-config", "--python", sys.executable, venv])
    installer = [uv, "pip", "install", "--no-config", "--python", interpreter]
    if project["dependencies"]:
        run([*installer, "--only-binary", ":all:", *project["dependencies"]])
    run([*installer, "--no-index", "--no-deps", wheel])
    for command in project["scripts"]:
        require(
            bool(run([binaries / (command + suffix), "--help"]).stdout.strip()),
            f"Empty {command} help",
        )


def verify_archive_set(tag, repo, revision, names, read_asset, extra_digest, *, install=None):
    require(STABLE_TAG.fullmatch(tag) is not None, "Expected a stable release tag")
    require(re.fullmatch(r"[a-f0-9]{40}", revision) is not None, "Expected full package commit")
    package = load_json(committed(repo, revision, "MCPForUnity/package.json"))
    pin = source_pin(repo, revision)
    # The tools checkout is a trusted beta revision, independent of the release event.
    git(repo, "merge-base", "--is-ancestor", revision, "HEAD")
    git(repo, "merge-base", "--is-ancestor", pin, revision)
    config = tomllib.loads(committed(repo, pin, "Server/pyproject.toml").decode())
    project = config["project"]
    version = project["version"]
    require(
        tag == "ykh09242-v" + package["version"]
        and project["name"] == SERVER
        and re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version) is not None,
        "Published version differs from committed package or server",
    )
    sum_bytes = read_asset("SHA256SUMS.txt", 16 * 1024)
    sums = checksums(sum_bytes)
    if extra_digest is not None:
        require(
            len(names) == len(set(names))
            and "SHA256SUMS.txt" not in sums
            and set(names) == sums.keys() | {"SHA256SUMS.txt"},
            "Asset inventory differs from SHA256SUMS",
        )
    upm = f"{PACKAGE}-{package['version']}.tgz"
    wheel = f"{SERVER.replace('-', '_')}-{version}-py3-none-any.whl"
    archives = sorted(name for name in names if name.endswith((".tgz", ".whl")))
    require(archives == sorted([upm, wheel]), "Expected exactly the named UPM and wheel")
    assets = {}
    for name, limit in [
        ("release-manifest.json", 8 * 1024**2),
        (upm, 32 * 1024**2),
        (wheel, 32 * 1024**2),
    ]:
        raw = read_asset(name, limit)
        require(sums.get(name) == hashlib.sha256(raw).hexdigest(), f"SHA256SUMS mismatch: {name}")
        assets[name] = raw
    if extra_digest is not None:
        for name in sums.keys() - assets.keys():
            require(extra_digest(name) == sums[name], f"SHA256SUMS mismatch: {name}")
    manifest = load_json(assets["release-manifest.json"])
    require(
        manifest["release_version"] == package["version"]
        and manifest["component_versions"] == {"unity": package["version"], "server": version}
        and manifest["source_commits"]["package_P_and_tag_target"] == revision
        and manifest["source_commits"]["server_S"] == pin,
        "Release manifest differs from Git",
    )
    for name in (upm, wheel):
        rows = [row for row in manifest["artifacts"] if row["file"] == name]
        require(
            len(rows) == 1
            and rows[0]["size"] == len(assets[name])
            and rows[0]["sha256"] == sums[name],
            f"Release manifest asset mismatch: {name}",
        )
    src = git_blobs(repo, pin, "Server/src")
    expected = {
        path: oid for path, oid in src.items() if path.endswith(".py") and path != "__init__.py"
    }
    for module, files in config["tool"]["setuptools"]["package-data"].items():
        for filename in files:
            path = module.replace(".", "/") + "/" + filename
            expected[path] = src[path]
    dist = wheel.removesuffix("-py3-none-any.whl") + ".dist-info"
    expected[dist + "/licenses/LICENSE"] = git_blob(committed(repo, pin, "Server/LICENSE"))
    wheel_payload(assets[wheel], expected, project)
    unity_files = git_blobs(repo, revision, "MCPForUnity")
    check_upm_tarball(assets[upm], unity_files)
    proof = {
        "tag": tag,
        "package_commit": revision,
        "server_commit": pin,
        "sha256sums_digest": hashlib.sha256(sum_bytes).hexdigest(),
        "assets": {
            name: {"bytes": len(assets[name]), "sha256": sums[name]} for name in (upm, wheel)
        },
    }
    if install is None:
        return proof
    resources, unity_version = install
    with TemporaryDirectory() as temporary:
        work = Path(temporary).resolve()
        env = isolated_env(work)
        tarball = work / upm
        tarball.write_bytes(assets[upm])
        native_install = resolve_tarball(
            tarball, unity_files, package, work, resources, unity_version, env
        )
        local_wheel = work / wheel
        local_wheel.write_bytes(assets[wheel])
        probe_wheel(local_wheel, project, work, env)
    proof["upm_install"] = native_install
    proof["wheel_install"] = {
        "from": "exact uploaded wheel",
        "help_probes": sorted(project["scripts"]),
    }
    return proof


def verify_staged_archives(directory, tag, repo, revision):
    paths = {path.name: path for path in directory.iterdir()}
    for path in paths.values():
        require(path.is_file() and not path.is_symlink(), f"Expected a staged file: {path.name}")

    def read_asset(name, limit):
        require(name in paths, f"Missing staged asset: {name}")
        with paths[name].open("rb") as stream:
            data = stream.read(limit + 1)
        require(0 < len(data) <= limit, f"Invalid staged asset size: {name}")
        return data

    def extra_digest(name):
        with paths[name].open("rb") as stream:
            return hashlib.file_digest(stream, "sha256").hexdigest()

    return verify_archive_set(tag, repo, revision, list(paths), read_asset, extra_digest)


def staged_digest_for_publication(release):
    published_at = release["published_at"]
    require(
        isinstance(published_at, str)
        and re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ", published_at) is not None,
        "Expected GitHub's UTC publication time",
    )
    if datetime.fromisoformat(published_at) <= LAST_PRE_STAGING_PUBLICATION:
        return None
    matches = re.findall(
        rf"^{re.escape(STAGED_MARKER)}`([0-9a-f]{{64}})`\r?$", release["body"], re.M
    )
    require(
        len(matches) == 1 and release["body"].count(STAGED_MARKER) == 1,
        "Expected one staged digest in release notes",
    )
    return matches[0]


def verify_archives(release, repo, revision, resources, unity_version, *, inspect_only=False):
    staged = staged_digest_for_publication(release)
    rows = {row["name"]: row for row in release["assets"]}

    def read_asset(name, limit):
        data = asset_bytes(release, name, limit)
        if name == "SHA256SUMS.txt" and staged is not None:
            require(
                hashlib.sha256(data).hexdigest() == staged,
                "Published SHA256SUMS differs from staged digest",
            )
        return data

    def extra_digest(name):
        row = rows[name]
        require(
            row["state"] == "uploaded" and row["digest"].startswith("sha256:"),
            f"Invalid published asset inventory for {name}",
        )
        return row["digest"].removeprefix("sha256:")

    proof = verify_archive_set(
        release["tag_name"],
        repo,
        revision,
        [row["name"] for row in release["assets"]],
        read_asset,
        extra_digest if staged is not None else None,
        install=None if inspect_only else (resources, unity_version),
    )
    proof["staging_verification"] = (
        "matched prepared digest"
        if staged is not None
        else "not recorded before staging requirement"
    )
    return proof


def main():
    parser = argparse.ArgumentParser(
        description="Verify the exact staged stable release assets before publication."
    )
    parser.add_argument("--repo", type=Path, default=Path.cwd())
    parser.add_argument(
        "--assets", required=True, type=Path, help="Directory of selected upload files"
    )
    parser.add_argument("--tag", required=True)
    parser.add_argument("--package-commit", required=True, help="Full prepared package commit")
    args = parser.parse_args()
    try:
        proof = verify_staged_archives(args.assets, args.tag, args.repo, args.package_commit)
    except (
        EvidenceError,
        OSError,
        ValueError,
        KeyError,
        TypeError,
        tarfile.TarError,
        zipfile.BadZipFile,
        zlib.error,
        EOFError,
        RuntimeError,
    ) as error:
        parser.exit(1, f"Staged release verification failed: {error}\n")
    print(
        f"Verified staged files for {proof['tag']} at {proof['package_commit']} (server {proof['server_commit']})."
    )
    print(f"{STAGED_MARKER}`{proof['sha256sums_digest']}`")


if __name__ == "__main__":
    main()
