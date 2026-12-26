"""Docs-only edits must select semantic onboarding checks, including failure controls."""

import shlex
from fnmatch import fnmatchcase
from pathlib import Path
import re
from urllib.parse import unquote, urlsplit

import pytest
import yaml

from tools.tests import test_asset_search_guide
from tools.tests import test_documented_contracts as documented
from tools.tests import test_fork_documentation as contracts
from tools.tests import test_setup_labels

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


@pytest.mark.parametrize("event", ["pull_request", "push"])
def test_contract_only_changes_select_their_reader(workflow, event):
    readers = {
        test_asset_search_guide.GUIDE.relative_to(ROOT).as_posix(): (
            "tools/tests/test_asset_search_guide.py"
        ),
        test_asset_search_guide.SOURCE.relative_to(ROOT).as_posix(): (
            "tools/tests/test_asset_search_guide.py"
        ),
        "docs/execution-receipts-ledger.md": "tools/tests/test_execution_receipt_limits.py",
        "website/docs/guides/cli.md": (
            "tools/tests/test_cli_reference.py::test_cli_guide_matches_the_timeout_option_default"
        ),
        "website/docs/getting-started/install.md": (
            "tools/tests/test_editor_window_ui_contracts.py"
            "::test_setup_is_manual_and_documentation_preserves_windowless_operation"
        ),
        "MCPForUnity/Editor/Setup/SetupWindowService.cs": (
            "tools/tests/test_editor_window_ui_contracts.py"
            "::test_setup_is_manual_and_documentation_preserves_windowless_operation"
        ),
        ".gitattributes": "tools/tests/test_vendor_worktree_checkout.py",
        "LICENSE": (
            "Server/tests/test_fork_identity.py::test_distribution_includes_the_source_license"
        ),
    }
    readers["Server/LICENSE"] = readers["LICENSE"]
    paths = workflow.get("on", workflow.get(True))[event]["paths"]
    check = workflow["jobs"]["contracts"]["steps"][-1]
    assert "if" not in check and not check.get("continue-on-error")
    command = shlex.split(check["run"])
    for path, reader in readers.items():
        assert any(fnmatchcase(path, pattern) for pattern in paths), path
        assert reader in command, reader


@pytest.mark.parametrize("event", ["pull_request", "push"])
def test_each_setup_guide_selects_the_editor_label_assertion(workflow, event):
    paths = workflow.get("on", workflow.get(True))[event]["paths"]
    reader = "tools/tests/test_setup_labels.py"
    for path in (*test_setup_labels.SETUP_GUIDES, *test_setup_labels.SCENARIO_GUIDES, reader):
        assert any(fnmatchcase(path, pattern) for pattern in paths), path
    check = workflow["jobs"]["contracts"]["steps"][-1]
    assert "if" not in check and not check.get("continue-on-error")
    assert f"{reader}::test_current_setup_guides_use_editor_labels" in shlex.split(check["run"])


@pytest.mark.parametrize("event", ["pull_request", "push"])
def test_standalone_limits_and_upm_license_select_their_semantic_checks(workflow, event):
    paths = workflow.get("on", workflow.get(True))[event]["paths"]
    check = workflow["jobs"]["contracts"]["steps"][-1]
    assert "if" not in check and not check.get("continue-on-error")
    command = shlex.split(check["run"])
    upm_reader = (
        "tools/tests/test_fork_distribution.py"
        "::test_git_upm_subfolder_carries_the_original_mit_notice"
    )
    readers = {
        "tools/tests/test_documented_contracts.py": (
            documented.SCENARIO_GUIDE,
            "docs/play-scenario-workflows.md",
            "docs/development/resource-limits.md",
            "website/docs/architecture/remote-auth.md",
            "website/docs/guides/remote-server-auth.md",
            "unity-mcp-skill/references/scripts.md",
            ".claude/skills/unity-mcp-skill/references/scripts.md",
        ),
        upm_reader: ("LICENSE", "MCPForUnity/Documentation~/LICENSE.md"),
    }
    for reader, inputs in readers.items():
        for path in (*inputs, reader.partition("::")[0]):
            assert any(fnmatchcase(path, pattern) for pattern in paths), path
        assert reader in command, reader


def test_wrong_remote_result_limit_fails_the_selected_reader(monkeypatch):
    assert_limits = documented.test_remote_result_limits_are_documented_at_the_correct_boundaries
    assert_limits()
    read = documented.source

    def stale_limit(relative):
        text = read(relative)
        if relative == "website/docs/guides/remote-server-auth.md":
            text, edits = re.subn(
                r"responses have a separate [0-9]+ MiB", "responses are unlimited", text
            )
            assert edits == 1
        return text

    monkeypatch.setattr(documented, "source", stale_limit)
    with pytest.raises(AssertionError, match="separate"):
        assert_limits()


@pytest.mark.parametrize(
    ("relative", "obsolete_label"),
    [
        *((path, "**Dev Mode**") for path in test_setup_labels.SETUP_GUIDES),
        *((path, "Window > MCP for Unity") for path in test_setup_labels.SCENARIO_GUIDES),
    ],
)
def test_obsolete_editor_label_fails_the_selected_reader(monkeypatch, relative, obsolete_label):
    test_setup_labels.test_current_setup_guides_use_editor_labels()
    read_guide = test_setup_labels._read_guide

    def outdated(guide):
        text = read_guide(guide)
        if guide == relative:
            return f"{text}\nLast check: {obsolete_label}\n"
        return text

    monkeypatch.setattr(test_setup_labels, "_read_guide", outdated)
    with pytest.raises(AssertionError, match=re.escape(relative)):
        test_setup_labels.test_current_setup_guides_use_editor_labels()


def test_wrong_asset_search_limit_fails_the_selected_reader(tmp_path, monkeypatch):
    label = "Snapshots per Editor domain"
    args = ("MaximumSnapshots", label, "", 1)
    test_asset_search_guide.test_documented_limit_matches_native_search(*args)
    guide = tmp_path / "asset-search.md"
    original = test_asset_search_guide.GUIDE.read_text(encoding="utf-8")
    wrong, edits = re.subn(rf"(\| {label} \| )[\d,]+( \|)", r"\g<1>0\2", original)
    assert edits == 1
    guide.write_text(wrong, encoding="utf-8")
    monkeypatch.setattr(test_asset_search_guide, "GUIDE", guide)
    with pytest.raises(AssertionError, match=label):
        test_asset_search_guide.test_documented_limit_matches_native_search(*args)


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
