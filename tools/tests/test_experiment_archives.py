"""Check independent export and reuse through the experiment entry points."""

import io
import os
import re
import subprocess
from zipfile import ZipFile

import pytest

from tools.experiments import agent_outcome_wire as wire
from tools.experiments import tool_outcome_trial as trial
from tools.experiments import verify_heartbeat_edit_confirmation as heartbeat
from tools.experiments.live_editor_fixture import lane
from tools.tests.git_hook_environment import hook_environment


def test_experiment_git_archives_share_one_attribute_policy():
    paths = subprocess.check_output(
        ["git", "ls-files", "-z", "--", "tools/experiments/*.py"], cwd=lane.ROOT
    )
    producer = "tools/experiments/product_archive.py"
    callers = []
    for name in set(paths.decode().rstrip("\0").split("\0")) | {producer}:
        source = (lane.ROOT / name).read_text(encoding="utf-8")
        callers.extend([name] * len(re.findall(r"""["']archive["']\s*,""", source)))
    assert callers == [producer]


def override(monkeypatch, key, value):
    index = int(os.environ.get("GIT_CONFIG_COUNT", 0))
    monkeypatch.setenv(f"GIT_CONFIG_KEY_{index}", key)
    monkeypatch.setenv(f"GIT_CONFIG_VALUE_{index}", value)
    monkeypatch.setenv("GIT_CONFIG_COUNT", str(index + 1))


@pytest.fixture
def project(tmp_path, monkeypatch):
    # A disposable bare object store needs neither an index nor a checkout.
    root = tmp_path / "source repo"
    root.mkdir()

    def git(*args, data=None):
        return subprocess.check_output(
            ["git", *args], cwd=root, input=data, env=hook_environment()
        ).strip()

    git("init", "--quiet", "--bare", "--template=", "--object-format=sha1")

    def tree(entries):
        records = []
        for name, value in entries.items():
            if isinstance(value, dict):
                entry = b"040000 tree " + tree(value)
            else:
                entry = b"100644 blob " + git("hash-object", "-w", "--stdin", data=value)
            records.append(entry + b"\t" + name.encode() + b"\n")
        return git("mktree", data=b"".join(records))

    files = {
        ".gitattributes": b"*.cmd text eol=lf\n*.txt text\n*.py text eol=lf\nskip export-ignore\n",
        "MCPForUnity": {
            "package.json": b"{}\n",
            "file.meta": b"A\nB\n",
            "line.txt": b"line\n",
            "build.cmd": b"command\n",
            "skip": b"omitted",
        },
        "Server": {"src": {"main.py": b"pass\n"}},
    }
    revision = git(
        "-c",
        "user.name=Fixture",
        "-c",
        "user.email=test@example.invalid",
        "commit-tree",
        tree(files).decode(),
        "-m",
        "fixture",
    ).decode()
    (root / "info").mkdir(exist_ok=True)
    (root / "info/attributes").write_bytes(b"*.meta export-ignore\n*.cmd text eol=crlf\n")
    git("config", "core.eol", "lf")
    external = tmp_path / "external"
    external.write_bytes(b"*.py export-ignore\n")
    override(monkeypatch, "core.attributesFile", str(external))
    override(monkeypatch, "core.autocrlf", "true")
    monkeypatch.setattr(lane, "ROOT", root)
    monkeypatch.setattr(lane, "WORK", tmp_path)
    monkeypatch.setattr(lane, "REVISION", revision)
    monkeypatch.setattr(wire, "HERE", root / "tools/experiments")
    monkeypatch.setattr(heartbeat, "DIRECTORY", root / "tools/experiments")
    (tmp_path / "dependencies").mkdir()
    return revision


def test_export_and_rebuild_use_only_committed_attributes(project, tmp_path, monkeypatch):
    package = lane.product_archive(tmp_path / "dependencies")
    assert (package / "file.meta").read_bytes() == b"A\r\nB\r\n"
    assert (package / "line.txt").read_bytes() == b"line\r\n"
    assert (package / "build.cmd").read_bytes() == b"command\n"
    assert not (package / "skip").exists()
    wrapper = trial.pin_server()
    assert (wrapper.parent / "Server/src/main.py").read_bytes() == b"pass\n"
    pins = {"package": project, "runtime": project}
    files = {
        "MCPForUnity/" + item.name: wire.sha256(item.read_bytes()) for item in package.iterdir()
    }
    manifest = {
        "base_git_revision": project,
        "files": files,
        "tree_content_sha256": wire.digest(files),
    }
    for autocrlf in ("false", "true"):
        override(monkeypatch, "core.autocrlf", autocrlf)
        assert lane.product_archive(package.parent) == package
        assert trial.verified_server() == wrapper
        wire.verify_source(manifest, "MCPForUnity")
        assert heartbeat.verified_archives(tmp_path, pins)["package"]["files"] == 4
    files["MCPForUnity/file.meta"] = wire.sha256(b"edited")
    manifest["tree_content_sha256"] = wire.digest(files)
    with pytest.raises(ValueError, match="source differs"):
        wire.verify_source(manifest, "MCPForUnity")


@pytest.mark.parametrize("scope", ["MCPForUnity", "Server"])
def test_reuse_rejects_edited_extraction_and_matching_forged_zip(project, tmp_path, scope):
    if scope == "MCPForUnity":
        directory = tmp_path / "dependencies"
        lane.product_archive(directory)
        path, member = directory / "mcp.zip", "MCPForUnity/package.json"

        def reuse():
            lane.product_archive(directory)

    else:
        directory = trial.pin_server().parent
        path, member = directory / "source.zip", "Server/src/main.py"
        reuse = trial.verified_server
    extracted = directory / member
    extracted.write_bytes(b"edited")
    with pytest.raises(ValueError):
        reuse()
    with ZipFile(path) as source:
        original = {item: source.read(item) for item in source.infolist()}
    with ZipFile(path, "w") as forged:
        forged.comment = project.encode()
        for item, content in original.items():
            forged.writestr(item, b"edited" if item.filename == member else content)
    with pytest.raises(ValueError):
        reuse()
    assert extracted.read_bytes() == b"edited"


@pytest.mark.parametrize("key", ["wire", "package", "runtime"])
def test_historical_tar_and_zip_match_published_receipts(key, monkeypatch):
    from tools.experiments.product_archive import committed_archive

    scope = "Server" if key == "runtime" else "MCPForUnity"
    if key == "wire":
        data = wire.read(wire.REPORT)
        revision = data["candidate_package_git_revision"]
        expected = next(
            row["fixture_plugin_tree_sha256"]
            for row in data["native_controls"]
            if row["fixture_plugin_git_revision"] == revision
        )
    else:
        data = wire.read(heartbeat.DIRECTORY / "heartbeat_edit_confirmation_results.json")
        run = data["runs"]["followup"]
        revision = run["product_pins"][key]
        expected = run["verified_product_archives"][key]["sha256"]
    if subprocess.run(["git", "cat-file", "-e", revision], cwd=lane.ROOT).returncode:
        pytest.skip("Historical experiment object unavailable in shallow clone")
    for autocrlf in ("true", "false"):
        override(monkeypatch, "core.autocrlf", autocrlf)
        with ZipFile(io.BytesIO(committed_archive(lane.ROOT, revision, scope, "zip"))) as archive:
            files = {
                item.filename: wire.sha256(archive.read(item))
                for item in archive.infolist()
                if not item.is_dir()
            }
        assert wire.digest(files) == expected
        wire.verify_source(
            {"base_git_revision": revision, "files": files, "tree_content_sha256": expected},
            scope,
        )
