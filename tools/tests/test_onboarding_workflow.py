"""Docs-only edits must select semantic onboarding checks, including failure controls."""

import shlex
from fnmatch import fnmatchcase
from pathlib import Path
from urllib.parse import unquote, urlsplit

import pytest
import yaml

from tools.tests import test_fork_documentation as contracts

ROOT = Path(__file__).resolve().parents[2]


@pytest.fixture
def workflow():
    return yaml.safe_load(
        (ROOT / ".github/workflows/onboarding-contracts.yml").read_text(encoding="utf-8")
    )


@pytest.mark.parametrize("event", ["pull_request", "push"])
def test_all_authored_contract_inputs_select_the_focused_gate(workflow, event):
    trigger = workflow.get("on", workflow.get(True))[event]
    assert trigger["branches"] == (["main", "beta"] if event == "pull_request" else ["beta"])
    inputs = [
        *contracts.PAGES,
        "website/docs/another-route.md",
        "website/current-stable-release.json",
        "MCPForUnity/package.json",
        "Server/src/cli/main.py",
        "Server/src/services/resources/project_info.py",
        "Server/pyproject.toml",
        "Server/uv.lock",
        "tools/cli_reference.py",
        "tools/cli_example_validation.py",
        "tools/check_stable_install.py",
        "tools/fork_release_tag.py",
        "tools/tests/test_check_stable_install.py",
        "tools/tests/test_fork_documentation.py",
    ]
    for path in inputs:
        assert any(fnmatchcase(path, pattern) for pattern in trigger["paths"]), path
    assert not any(fnmatchcase("MCPForUnity/Editor/Tool.cs", p) for p in trigger["paths"])


def test_focused_gate_executes_existing_contracts_without_site_or_unity_setup(workflow):
    assert workflow.get("on", workflow.get(True))["workflow_dispatch"] == {}
    job = workflow["jobs"]["contracts"]
    assert "needs" not in job and "if" not in job and not job.get("continue-on-error")
    commands = [shlex.split(step["run"]) for step in job["steps"] if "run" in step]
    assert commands[0] == ["uv", "sync", "--directory", "Server", "--locked", "--extra", "dev"]
    assert commands[1] == ["python3", "tools/check_stable_install.py"]
    check = commands[2]
    assert check[:8] == ["uv", "run", "--project", "Server", "--locked", "--extra", "dev", "python"]
    assert check[8:11] == ["-m", "pytest", "tools/tests/test_fork_documentation.py"]
    assert "-W" in check and check[check.index("-W") + 1] == "error"
    assert "tools/tests/test_check_stable_install.py" in check
    assert len(commands) == 3


@pytest.mark.parametrize("development_version", ["2.8.0-beta.1", "2.8.0"])
def test_stable_install_contract_survives_beta_and_release_prep(monkeypatch, development_version):
    read = contracts._read

    def beta_package(path):
        if path == ROOT / "MCPForUnity/package.json":
            return contracts.json.dumps({"version": development_version})
        return read(path)

    monkeypatch.setattr(contracts, "_read", beta_package)
    contracts.test_upm_install_examples_select_the_fork_subdirectory_and_release()


@pytest.mark.parametrize("event", ["pull_request", "push"])
def test_local_link_target_changes_select_the_contract_even_without_page_changes(workflow, event):
    """Derive the same local target closure as the maintained-page link assertions."""
    patterns = workflow.get("on", workflow.get(True))[event]["paths"]
    targets = set()
    for relative in contracts.PAGES:
        page = ROOT / relative
        text = contracts.FENCES.sub("", contracts._read(page))
        for raw in contracts.LINKS.findall(text):
            address = urlsplit(raw)
            if address.scheme or not address.path or address.path.startswith("/"):
                continue
            target = (page.parent / unquote(address.path)).resolve()
            if not target.suffix and not target.exists():
                target = target.with_suffix(".md")
            # Git reports directory removal through its deleted child paths.
            if target.is_dir():
                targets.update(path for path in target.iterdir() if path.is_file())
            else:
                targets.add(target)
    assert targets
    for target in targets:
        relative = target.relative_to(ROOT).as_posix()
        assert any(fnmatchcase(relative, pattern) for pattern in patterns), relative


@pytest.mark.parametrize("event", ["pull_request", "push"])
@pytest.mark.parametrize("operation", ["delete", "rename"])
def test_removed_linked_target_selects_and_fails_existing_link_contract(
    workflow, tmp_path, monkeypatch, event, operation
):
    """Keep the referring page unchanged while breaking only its local target."""
    page = tmp_path / "SECURITY.md"
    page.write_bytes(b"[Resource limits](docs/development/resource-limits.md)\n")
    target = tmp_path / "docs/development/resource-limits.md"
    target.parent.mkdir(parents=True)
    target.write_bytes(b"# Resource limits\n")
    monkeypatch.setattr(contracts, "ROOT", tmp_path)
    contracts.test_onboarding_links_have_local_targets("SECURITY.md", frozenset())
    if operation == "rename":
        target.rename(target.with_name("renamed-limits.md"))
    else:
        target.unlink()
    patterns = workflow.get("on", workflow.get(True))[event]["paths"]
    assert any(fnmatchcase(target.relative_to(tmp_path).as_posix(), p) for p in patterns)
    with pytest.raises(AssertionError, match="resource-limits"):
        contracts.test_onboarding_links_have_local_targets("SECURITY.md", frozenset())


@pytest.mark.parametrize("fault", ["source", "header", "upm", "release_notes", "migrate_tag"])
def test_actual_onboarding_contracts_reject_malformed_documentation(monkeypatch, fault):
    """Exercise the existing assertions against altered authored input, without writing docs."""
    read = contracts._read
    clients = contracts.SITE / "getting-started/clients.md"
    install = contracts.SITE / "getting-started/install.md"
    overview = contracts.SITE / "getting-started/index.md"
    migrate = contracts.SITE / "getting-started/migrate.md"
    selection = contracts.read_selection(ROOT)

    def malformed(path):
        text = read(path)
        if path == clients:
            if fault == "source":
                package = contracts.json.loads(read(ROOT / "MCPForUnity/package.json"))
                assert package["mcpServerSource"] in text
                return text.replace(package["mcpServerSource"], "git+https://example.invalid/wrong")
            if fault == "header":
                assert "X-Unity-MCP-Token" in text
                return text.replace("X-Unity-MCP-Token", "Wrong-Authentication-Header")
        if path == install and fault == "upm":
            assert "path=/MCPForUnity" in text
            return text.replace("path=/MCPForUnity", "path=/WrongPackage")
        if (path == overview and fault == "release_notes") or (
            path == migrate and fault == "migrate_tag"
        ):
            return text.replace(selection.tag, "ykh09242-v0.0.0")
        return text

    monkeypatch.setattr(contracts, "_read", malformed)
    with pytest.raises(AssertionError):
        if fault in {"upm", "release_notes", "migrate_tag"}:
            contracts.test_upm_install_examples_select_the_fork_subdirectory_and_release()
        else:
            contracts.test_pinned_client_and_launch_examples_match_package_source()
