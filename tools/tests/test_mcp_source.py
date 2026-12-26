"""Offline regressions for the package source switcher's Git metadata handling."""

import json
import os
from pathlib import Path
import subprocess
import sys

import pytest

_REPO_ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(_REPO_ROOT))
import mcp_source  # noqa: E402


@pytest.fixture
def git_env(tmp_path, monkeypatch):
    # Test repositories must not inherit user remotes, hooks or signing settings.
    monkeypatch.setenv("GIT_CONFIG_NOSYSTEM", "1")
    monkeypatch.setenv("GIT_CONFIG_GLOBAL", str(tmp_path / "gitconfig"))
    monkeypatch.setenv("GIT_ALLOW_PROTOCOL", "file")
    monkeypatch.setenv("PYTHONUTF8", "1")
    upstream = tmp_path / "upstream"
    upstream.mkdir()
    git(upstream, "init", "--initial-branch=main")
    declare_package(upstream, mcp_source.UPSTREAM_PKG_NAME)
    git(upstream, "add", "MCPForUnity/package.json")
    git(upstream, "commit", "-m", "published upstream package")
    git(upstream, "branch", "beta")
    git(upstream, "branch", "topic")
    map_remote(upstream, "https://github.com/CoplayDev/unity-mcp.git")
    return dict(os.environ)


def git(repo, *args):
    result = subprocess.run(
        [
            "git",
            "-c",
            "core.hooksPath=" + os.devnull,
            "-c",
            "commit.gpgsign=false",
            "-c",
            "user.name=Test",
            "-c",
            "user.email=test@example.invalid",
            "-C",
            str(repo),
            *args,
        ],
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=True,
    )
    return result.stdout.strip()


def declare_package(repo, name):
    package = repo / "MCPForUnity" / "package.json"
    package.parent.mkdir(exist_ok=True)
    package.write_text(json.dumps({"name": name}), encoding="utf-8")


def map_remote(path, *urls):
    for url in urls:
        git(path, "config", "--global", "--add", f"url.{path.as_uri()}.insteadOf", url)


@pytest.fixture
def repo(tmp_path, git_env):
    path = tmp_path / "checkout"
    path.mkdir()
    git(path, "init", "--initial-branch=topic")
    declare_package(path, mcp_source.PKG_NAME)
    git(path, "add", "MCPForUnity/package.json")
    git(path, "commit", "-m", "first")
    map_remote(
        path,
        "https://example.invalid/repo.git",
        "https://github.com/example/repo.git",
        "https://github.com/ykh09242/unity-mcp.git",
        "git@mirror.example:team/repo.git",
        "ssh://git@mirror.example/team/repo.git",
    )
    return path


@pytest.fixture
def manifest(tmp_path):
    path = tmp_path / "manifest.json"
    path.write_text(
        json.dumps(
            {
                "dependencies": {mcp_source.PKG_NAME: "old", "com.example.other": "1.2.3"},
                "testables": ["com.example.other"],
            }
        ),
        encoding="utf-8",
    )
    return path


@pytest.mark.parametrize("object_format", ["sha1", "sha256"])
def test_remote_package_without_checkout_uses_advertised_object_format(
    tmp_path, git_env, object_format
):
    remote = tmp_path / "remote"
    remote.mkdir()
    git(remote, "init", "--initial-branch=main", f"--object-format={object_format}")
    declare_package(remote, mcp_source.PKG_NAME)
    git(remote, "add", "MCPForUnity/package.json")
    git(remote, "commit", "-m", "published package")
    project = tmp_path / "no-git"
    project.mkdir()

    map_remote(remote, "https://example.invalid/remote.git")
    source = "https://example.invalid/remote.git?path=/MCPForUnity#main"
    assert mcp_source.selected_package_name(project, source, False) == mcp_source.PKG_NAME
    assert not (project / ".git").exists()


def run_switch(repo, manifest, choice=None, *, input=None):
    command = [
        sys.executable,
        "-B",
        "-W",
        "error",
        str(_REPO_ROOT / "mcp_source.py"),
        "--repo",
        str(repo),
        "--manifest",
        str(manifest),
    ]
    if choice is not None:
        command.extend(["--choice", choice])
    return subprocess.run(command, input=input, capture_output=True, text=True, encoding="utf-8")


def assert_source(manifest, source, package="com.ykh09242.unity-mcp"):
    data = json.loads(manifest.read_text(encoding="utf-8-sig"))
    assert data["dependencies"][package] == source
    other = (
        "com.coplaydev.unity-mcp"
        if package == "com.ykh09242.unity-mcp"
        else "com.ykh09242.unity-mcp"
    )
    assert other not in data["dependencies"]
    assert data["dependencies"]["com.example.other"] == "1.2.3"
    assert data["testables"] == ["com.example.other"]


@pytest.mark.parametrize(
    "origin",
    [
        "file:/local/upstream.git",
        "/local/upstream.git",
        "mirror.git",
        "../mirrors/upstream.git",
        r"E:\mirrors\upstream.git",
        r"\\mirror\share\upstream.git",
    ],
)
def test_local_origin_fallback_migrates_manifest_and_testables(repo, manifest, origin):
    git(repo, "remote", "add", "origin", origin)
    data = json.loads(manifest.read_text(encoding="utf-8"))
    data["testables"].append(mcp_source.PKG_NAME)
    manifest.write_text(json.dumps(data), encoding="utf-8")

    result = run_switch(repo, manifest, "3")

    assert result.returncode == 0, result.stderr
    data = json.loads(manifest.read_text(encoding="utf-8"))
    assert data["dependencies"] == {
        "com.example.other": "1.2.3",
        mcp_source.UPSTREAM_PKG_NAME: "https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#main",
    }
    assert data["testables"] == ["com.example.other", mcp_source.UPSTREAM_PKG_NAME]


def test_remote_branch_and_local_path_options_remain_distinct(tmp_path):
    options = mcp_source.build_options(tmp_path, "feature/test", "https://example.invalid/repo.git")
    assert options[2][1] == "https://example.invalid/repo.git?path=/MCPForUnity#feature/test"
    assert options[3][1] == f"file:{(tmp_path / 'MCPForUnity').as_posix()}"
    assert options[0][1].endswith("#main")
    assert options[1][1].endswith("#beta")


@pytest.mark.parametrize("choice", ["1", "2", "4"])
@pytest.mark.parametrize("git_state", ["remote", "committed", "unborn", "absent"])
def test_nonremote_choices_work_without_git_metadata(repo, manifest, choice, git_state):
    if git_state == "remote":
        git(repo, "remote", "add", "origin", "https://example.invalid/repo.git")
    elif git_state == "unborn":
        repo = repo.parent / "unborn"
        repo.mkdir()
        git(repo, "init", "--initial-branch=topic")
    elif git_state == "absent":
        repo = repo.parent / "plain"
        repo.mkdir()
    if git_state in {"unborn", "absent"} and choice == "4":
        declare_package(repo, mcp_source.PKG_NAME)
    result = run_switch(repo, manifest, choice)
    assert result.returncode == 0, result.stderr
    expected = {
        "1": "https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#main",
        "2": "https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#beta",
        "4": f"file:{(repo / 'MCPForUnity').as_posix()}",
    }[choice]
    package = "com.ykh09242.unity-mcp" if choice == "4" else "com.coplaydev.unity-mcp"
    assert_source(manifest, expected, package)


def test_interactive_local_choice_works_without_origin(repo, manifest):
    result = run_switch(repo, manifest, input="4\n")
    assert result.returncode == 0, result.stderr
    assert_source(manifest, f"file:{(repo / 'MCPForUnity').as_posix()}")


def test_remote_choice_without_origin_leaves_manifest_unchanged(repo, manifest):
    original = manifest.read_bytes()
    result = run_switch(repo, manifest, "3")
    assert result.returncode == 1
    assert "Error:" in result.stderr
    assert manifest.read_bytes() == original


def test_remote_choice_without_revision_leaves_manifest_unchanged(tmp_path, manifest, git_env):
    repo = tmp_path / "unborn"
    repo.mkdir()
    git(repo, "init", "--initial-branch=topic")
    git(repo, "remote", "add", "origin", "https://example.invalid/repo.git")
    original = manifest.read_bytes()
    result = run_switch(repo, manifest, "3")
    assert result.returncode == 1
    assert "Error:" in result.stderr
    assert manifest.read_bytes() == original


@pytest.mark.parametrize(
    "origin, expected",
    [
        ("git@github.com:example/repo.git", "https://github.com/example/repo.git"),
        ("git@mirror.example:team/repo.git", "git@mirror.example:team/repo.git"),
        ("ssh://git@mirror.example/team/repo.git", "ssh://git@mirror.example/team/repo.git"),
    ],
)
def test_remote_choice_uses_current_branch(repo, manifest, origin, expected):
    git(repo, "remote", "add", "origin", origin)
    result = run_switch(repo, manifest, "3")
    assert result.returncode == 0, result.stderr
    assert_source(manifest, f"{expected}?path=/MCPForUnity#topic")


def test_local_origin_remote_choice_uses_upstream_fallback(repo, manifest):
    git(repo, "remote", "add", "origin", "file:/local/upstream.git")
    result = run_switch(repo, manifest, "3")
    assert result.returncode == 0, result.stderr
    assert_source(
        manifest,
        "https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#main",
        "com.coplaydev.unity-mcp",
    )


def test_detached_head_remote_choice_pins_checked_out_commit(repo, manifest):
    first = git(repo, "rev-parse", "HEAD")
    git(repo, "commit", "--allow-empty", "-m", "second")
    git(repo, "checkout", "--detach", first)
    git(repo, "remote", "add", "origin", "https://example.invalid/repo.git")
    result = run_switch(repo, manifest, "3")
    assert result.returncode == 0, result.stderr
    assert_source(manifest, f"https://example.invalid/repo.git?path=/MCPForUnity#{first}")


def test_invalid_interactive_choice_leaves_manifest_unchanged(repo, manifest):
    git(repo, "remote", "add", "origin", "https://example.invalid/repo.git")
    original = manifest.read_bytes()
    result = run_switch(repo, manifest, input="5\n")
    assert result.returncode == 1
    assert "Invalid selection" in result.stderr
    assert manifest.read_bytes() == original


def test_missing_dependency_leaves_manifest_unchanged(repo, manifest):
    git(repo, "remote", "add", "origin", "https://example.invalid/repo.git")
    manifest.write_text('{"dependencies":{"com.example.other":"1.2.3"}}', encoding="utf-8")
    original = manifest.read_bytes()
    result = run_switch(repo, manifest, "2")
    assert result.returncode == 1
    assert "not found in manifest dependencies" in result.stderr
    assert manifest.read_bytes() == original


@pytest.mark.parametrize("original", ["com.coplaydev.unity-mcp", "com.ykh09242.unity-mcp"])
@pytest.mark.parametrize(
    "choice,expected",
    [
        ("1", "com.coplaydev.unity-mcp"),
        ("2", "com.coplaydev.unity-mcp"),
        ("3", "com.ykh09242.unity-mcp"),
        ("4", "com.ykh09242.unity-mcp"),
    ],
)
def test_switch_migrates_identity_and_testables_without_changing_other_packages(
    repo, manifest, original, choice, expected
):
    # Given: an existing original or fork installation with unrelated dependencies.
    git(repo, "remote", "add", "origin", "https://github.com/ykh09242/unity-mcp.git")
    manifest.write_text(
        json.dumps(
            {
                "dependencies": {original: "old", "com.example.other": "1.2.3"},
                "testables": [original, "com.example.other"],
                "scopedRegistries": [
                    {"name": "example", "url": "https://example.invalid", "scopes": ["com.example"]}
                ],
            }
        ),
        encoding="utf-8",
    )
    # When: the real CLI switches between upstream, fork and local sources.
    result = run_switch(repo, manifest, choice)
    # Then: the selected identity replaces the old one without enabling duplicate installs.
    assert result.returncode == 0, result.stderr
    actual = json.loads(manifest.read_text(encoding="utf-8"))
    assert set(actual["dependencies"]) == {expected, "com.example.other"}
    assert actual["dependencies"]["com.example.other"] == "1.2.3"
    assert actual["testables"] == [expected, "com.example.other"]
    assert actual["scopedRegistries"] == [
        {"name": "example", "url": "https://example.invalid", "scopes": ["com.example"]}
    ]


def test_remote_upstream_branch_keeps_upstream_package_identity(repo, manifest):
    # Given: the remote option explicitly names the original repository.
    git(repo, "remote", "add", "origin", "https://github.com/CoplayDev/unity-mcp.git")
    declare_package(repo, mcp_source.UPSTREAM_PKG_NAME)
    git(repo, "commit", "-am", "upstream package")
    # When: selecting its current topic branch.
    result = run_switch(repo, manifest, "3")
    # Then: the upstream manifest name is used even outside main/beta.
    assert result.returncode == 0, result.stderr
    assert_source(
        manifest,
        "https://github.com/CoplayDev/unity-mcp.git?path=/MCPForUnity#topic",
        "com.coplaydev.unity-mcp",
    )


@pytest.mark.parametrize("choice", ["3", "4"])
def test_contributor_source_uses_the_selected_package_declaration(repo, manifest, choice):
    git(repo, "remote", "add", "origin", "https://example.invalid/contributor.git")
    declare_package(repo, mcp_source.UPSTREAM_PKG_NAME)
    git(repo, "commit", "-am", "contributor upstream identity")
    published = repo.parent / "contributor.git"
    git(repo, "clone", "--bare", str(repo), str(published))
    map_remote(published, "https://example.invalid/contributor.git")
    git(repo, "update-ref", "refs/remotes/origin/topic", "HEAD")
    if choice == "3":
        # Local work can be ahead of the branch Unity will resolve.
        declare_package(repo, mcp_source.PKG_NAME)
        git(repo, "commit", "-am", "unpublished rename")
    data = json.loads(manifest.read_text(encoding="utf-8"))
    data["testables"].append(mcp_source.PKG_NAME)
    manifest.write_text(json.dumps(data), encoding="utf-8")

    result = run_switch(repo, manifest, choice)

    assert result.returncode == 0, result.stderr
    actual = json.loads(manifest.read_text(encoding="utf-8"))
    selected_source = (
        "https://example.invalid/contributor.git?path=/MCPForUnity#topic"
        if choice == "3"
        else f"file:{(repo / 'MCPForUnity').as_posix()}"
    )
    assert actual["dependencies"] == {
        "com.example.other": "1.2.3",
        mcp_source.UPSTREAM_PKG_NAME: selected_source,
    }
    assert actual["testables"] == ["com.example.other", mcp_source.UPSTREAM_PKG_NAME]


@pytest.mark.parametrize("choice", ["3", "4"])
def test_unrecognized_source_package_preserves_project_manifest(repo, manifest, choice):
    git(repo, "remote", "add", "origin", "https://example.invalid/contributor.git")
    map_remote(repo, "https://example.invalid/contributor.git")
    declare_package(repo, "com.example.unrelated")
    git(repo, "commit", "-am", "different package")
    original = manifest.read_bytes()
    result = run_switch(repo, manifest, choice)
    assert result.returncode == 1
    assert manifest.read_bytes() == original


@pytest.mark.parametrize("valid", [True, False])
def test_cold_fetch_preserves_hasconfig_conditions(repo, manifest, valid):
    # The Unity HTTPS address is not the configured origin. A synthetic remote
    # would activate the longer rewrite only for the fetch or lazy blob read.
    prefix = "https://github.com/conditional/"
    url = prefix + "source.git"
    git(repo, "remote", "add", "origin", "git@github.com:conditional/source.git")
    published = repo.parent / "source.git"
    git(repo, "clone", str(repo), str(published))
    git(published, "config", "uploadpack.allowFilter", "true")
    declare_package(published, mcp_source.UPSTREAM_PKG_NAME if valid else "com.example.invalid")
    git(published, "commit", "-am", "cold published revision")
    git(repo, "config", f"url.{repo.parent.as_uri()}/.insteadOf", prefix)
    conditional = repo.parent / "conditional.config"
    git(repo, "config", "--file", str(conditional), f"url.{repo.as_uri()}.insteadOf", url)
    git(repo, "config", f"includeIf.hasconfig:remote.*.url:{url}.path", str(conditional))
    assert git(repo, "ls-remote", "--get-url", url) == published.as_uri()
    assert (
        git(repo, "-c", f"remote.synthetic.url={url}", "ls-remote", "--get-url", url)
        == repo.as_uri()
    )
    original_manifest = manifest.read_bytes()
    original_refs = git(repo, "show-ref")
    objects = repo / ".git/objects"
    original_objects = sorted(objects.rglob("*"))
    result = run_switch(repo, manifest, "3")
    if valid:
        assert result.returncode == 0, result.stderr
        assert_source(manifest, f"{url}?path=/MCPForUnity#topic", mcp_source.UPSTREAM_PKG_NAME)
    else:
        assert result.returncode == 1
        assert "does not declare a supported MCP package name" in result.stderr
        assert manifest.read_bytes() == original_manifest
    assert git(repo, "show-ref") == original_refs
    assert sorted(objects.rglob("*")) == original_objects


@pytest.mark.parametrize("linked", [False, True])
def test_switch_reads_remote_tip_after_an_independent_package_rename(
    repo, manifest, linked, monkeypatch
):
    url = "https://example.invalid/published.git"
    published = repo.parent / "published"
    git(repo, "clone", str(repo), str(published))
    git(published, "config", "uploadpack.allowFilter", "true")
    if linked:
        checkout = repo.parent / "linked"
        git(repo, "branch", "-m", "base")
        git(repo, "worktree", "add", "-b", "topic", str(checkout), "HEAD")
        git(repo, "config", "extensions.worktreeConfig", "true")
        repo = checkout
    git(repo, "remote", "add", "origin", url)
    # A conditional checkout-local rewrite must apply to both transport calls.
    included = repo.parent / "transport.config"
    git(repo, "config", "--file", str(included), f"url.{published.as_uri()}.insteadOf", url)
    git(
        repo,
        "config",
        "--worktree" if linked else "--local",
        "includeIf.onbranch:topic.path",
        str(included),
    )
    git(repo, "update-ref", "refs/remotes/origin/topic", "HEAD")
    declare_package(published, mcp_source.UPSTREAM_PKG_NAME)
    git(published, "commit", "-am", "rename the published package")
    original_refs = git(repo, "show-ref")
    git_dir = Path(git(repo, "rev-parse", "--path-format=absolute", "--git-common-dir"))
    fetch_head = Path(git(repo, "rev-parse", "--path-format=absolute", "--git-path", "FETCH_HEAD"))
    config_before = (git_dir / "config").read_bytes()
    fetch_head.write_bytes(b"previous fetch\n")
    original_objects = sorted((git_dir / "objects").rglob("*"))
    if linked:
        monkeypatch.setenv("GIT_DIR", git(repo, "rev-parse", "--absolute-git-dir"))
        monkeypatch.setenv("GIT_COMMON_DIR", str(git_dir))
    result = run_switch(repo, manifest, "3")
    assert result.returncode == 0, result.stderr
    assert_source(manifest, f"{url}?path=/MCPForUnity#topic", mcp_source.UPSTREAM_PKG_NAME)
    assert git(repo, "show-ref") == original_refs
    assert sorted((git_dir / "objects").rglob("*")) == original_objects
    assert fetch_head.read_bytes() == b"previous fetch\n"
    assert (git_dir / "config").read_bytes() == config_before
    assert not (git_dir / "shallow").exists()


@pytest.mark.parametrize("detached", [False, True])
def test_unpublished_local_revision_preserves_manifest(repo, manifest, detached):
    url = "https://example.invalid/published.git"
    published = repo.parent / "published.git"
    git(repo, "clone", "--bare", str(repo), str(published))
    map_remote(published, url)
    git(repo, "remote", "add", "origin", url)
    git(repo, "switch", "-c", "unpublished")
    git(repo, "commit", "--allow-empty", "-m", "local only")
    if detached:
        git(repo, "checkout", "--detach", "HEAD")
    else:
        git(repo, "update-ref", "refs/remotes/origin/unpublished", "HEAD")
    original = manifest.read_bytes()
    result = run_switch(repo, manifest, "3")
    assert result.returncode == 1
    assert "cannot determine the selected package identity" in result.stderr
    assert manifest.read_bytes() == original


def test_manifest_with_utf8_bom_is_switched_and_replaced_atomically(repo, manifest):
    manifest.write_bytes(b"\xef\xbb\xbf" + manifest.read_bytes().removeprefix(b"\xef\xbb\xbf"))

    result = run_switch(repo, manifest, "4")

    assert result.returncode == 0, result.stderr
    assert_source(manifest, f"file:{(repo / 'MCPForUnity').as_posix()}")
    assert manifest.read_bytes().startswith(b"\xef\xbb\xbf"), "The rewrite keeps the BOM."
    assert [
        path.name for path in manifest.parent.iterdir() if path.name.startswith(".manifest-")
    ] == []


@pytest.mark.skipif(os.name == "nt", reason="POSIX permission bits")
def test_manifest_switch_keeps_file_permissions(repo, manifest):
    manifest.chmod(0o644)

    result = run_switch(repo, manifest, "4")

    assert result.returncode == 0, result.stderr
    assert manifest.stat().st_mode & 0o777 == 0o644


@pytest.mark.parametrize("action", ["edit", "remove", "testables"])
def test_switch_never_replaces_an_invalid_or_changed_manifest(
    manifest, tmp_path, monkeypatch, action
):
    monkeypatch.setattr(
        sys,
        "argv",
        ["switch", "--repo", str(tmp_path), "--manifest", str(manifest), "--choice", "4"],
    )
    monkeypatch.setattr(mcp_source, "detect_revision", lambda _: ("topic", False))
    monkeypatch.setattr(mcp_source, "detect_origin", lambda _: "local")
    other = json.loads(manifest.read_bytes())
    other["testables"] = "com.example.other" if action == "testables" else ["com.example.new"]
    expected = json.dumps(other).encode()
    if action == "testables":
        manifest.write_bytes(expected)

    def selected(*_):
        if action == "remove":
            manifest.unlink()
        elif action == "edit":
            manifest.write_bytes(expected)
        return mcp_source.PKG_NAME

    monkeypatch.setattr(mcp_source, "selected_package_name", selected)
    with pytest.raises(SystemExit) as stopped:
        mcp_source.main()
    assert stopped.value.code == 1
    if action == "remove":
        assert not manifest.exists()
    else:
        assert manifest.read_bytes() == expected
    assert not list(tmp_path.glob(".manifest-*.json"))
