"""Reference inputs must select both regeneration and authored example checks."""

import ast
import fnmatch
import json
from pathlib import Path
import re
import runpy
import shlex

import pytest
import yaml

from tools.cli_reference import EXAMPLE_PAGES
from tools.tests import test_fork_documentation as onboarding
from tools.tests import test_setup_labels
from tools.tests import test_tool_reference_examples as examples
from tools.tests.test_ci_trigger_policy import selected
from tools.tests.test_skill_documentation import SKILLS


ROOT = Path(__file__).resolve().parents[2]
SERVER_SRC = ROOT / "Server/src"
BATCH_TOOL = SERVER_SRC / "services/tools/batch_execute.py"
TEXTURE_TOOL = SERVER_SRC / "services/tools/manage_texture.py"
TEXTURE_CLI = SERVER_SRC / "cli/commands/texture.py"
PAGES_WORKFLOW = "docs-deploy.yml"
ONBOARDING_WORKFLOW = "onboarding-contracts.yml"
PAGES_LAUNCH_GUIDES = (
    "website/docs/getting-started/clients.md",
    "website/docs/guides/cli.md",
)
INSTALL_GUIDE = "website/docs/getting-started/install.md"
PAGES_CONTRACTS = (
    "tools/tests/test_fork_documentation.py::test_pinned_client_and_launch_examples_match_package_source",
    "tools/tests/test_fork_documentation.py::test_upm_install_examples_select_the_fork_subdirectory_and_release",
    "tools/tests/test_cli_reference.py::test_cli_guide_matches_the_timeout_option_default",
    "tools/tests/test_setup_labels.py::test_current_setup_guides_use_editor_labels",
    "tools/tests/test_tool_reference_examples.py::test_examples_survive_regeneration",
)
PAGES_EVENTS = [("push", "beta"), ("pull_request", "main"), ("pull_request", "beta")]


def test_pages_publication_requires_authored_contracts_from_its_checkout():
    config = yaml.safe_load(
        (ROOT / ".github/workflows" / PAGES_WORKFLOW).read_text(encoding="utf-8")
    )
    assert config.get("on", config.get(True))["workflow_dispatch"] == {}
    build = config["jobs"]["build"]
    deploy = config["jobs"]["deploy"]
    assert deploy["needs"] == "build"
    assert not build.get("continue-on-error")
    steps = build["steps"]
    gate_index = next(
        i for i, step in enumerate(steps) if PAGES_CONTRACTS[0] in step.get("run", "")
    )
    check = steps[gate_index]
    command = shlex.split(check["run"])
    prefix = "uv run --project Server --locked --extra dev --python 3.14 python -m pytest"
    assert command[:12] == shlex.split(prefix)
    assert all(reader in command for reader in PAGES_CONTRACTS)
    assert "if" not in check and not check.get("continue-on-error")
    assert "working-directory" not in check
    checkouts = [
        i for i, step in enumerate(steps) if step.get("uses", "").startswith("actions/checkout@")
    ]
    assert len(checkouts) == 1
    assert "ref" not in steps[checkouts[0]].get("with", {})
    assert checkouts[0] < gate_index
    build_index = next(i for i, step in enumerate(steps) if step["name"] == "Build")
    upload_index = next(
        i for i, step in enumerate(steps) if step["name"] == "Upload Pages artifact"
    )
    assert gate_index < build_index < upload_index
    assert "if" not in steps[build_index]
    assert not steps[build_index].get("continue-on-error")
    assert steps[upload_index]["if"] == deploy["if"]
    assert not re.search(r"\b(?:always|failure|cancelled)\s*\(", deploy["if"])


def test_fork_pages_artifact_requires_public_release_verification():
    config = yaml.safe_load(
        (ROOT / ".github/workflows" / PAGES_WORKFLOW).read_text(encoding="utf-8")
    )
    steps = config["jobs"]["build"]["steps"]
    checkouts = [
        i for i, step in enumerate(steps) if step.get("uses", "").startswith("actions/checkout@")
    ]
    publish_event = (
        "(github.event_name == 'push' || github.event_name == 'workflow_dispatch') && "
        "github.ref == 'refs/heads/beta'"
    )
    gates = [
        (i, step)
        for i, step in enumerate(steps)
        if shlex.split(step.get("run", "")) == ["python3", "tools/check_stable_install.py"]
    ]
    assert len(gates) == 1, "The artifact build must verify the public fork release"
    ((gate_index, gate),) = gates
    assert gate["if"] == f"github.repository == 'ykh09242/unity-mcp' && {publish_event}"
    assert gate["env"]["GH_TOKEN"] == "${{ github.token }}"
    assert "working-directory" not in gate and not gate.get("continue-on-error")
    assert len(checkouts) == 1
    assert "ref" not in steps[checkouts[0]].get("with", {})
    build_index = next(i for i, step in enumerate(steps) if step["name"] == "Build")
    upload_index = next(
        i for i, step in enumerate(steps) if step["name"] == "Upload Pages artifact"
    )
    assert checkouts[0] < gate_index < build_index < upload_index
    deploy = config["jobs"]["deploy"]
    assert deploy["needs"] == "build"
    assert not config["jobs"]["build"].get("continue-on-error")
    assert not steps[upload_index].get("continue-on-error")
    # Both publication conditions retain GitHub Actions' implicit success() check.
    publish_condition = (
        "(github.repository == 'CoplayDev/unity-mcp' || "
        f"github.repository == 'ykh09242/unity-mcp') && {publish_event}"
    )
    assert steps[upload_index]["if"] == deploy["if"] == publish_condition
    record = "website/current-stable-release.json"
    assert selected(PAGES_WORKFLOW, "push", "beta", record)
    assert selected(PAGES_WORKFLOW, "workflow_dispatch", "beta", record)
    assert not selected(PAGES_WORKFLOW, "push", "main", record)


@pytest.mark.parametrize(("event", "branch"), PAGES_EVENTS)
def test_pages_authored_contract_inputs_select_current_checkout_validation(event, branch):
    inputs = (
        *PAGES_LAUNCH_GUIDES,
        "MCPForUnity/Editor/Services/TestJobManager.cs",
        "tools/generate_docs_reference.py",
        "Server/src/models/play_scenario_limits.py",
        "Server/src/core/telemetry.py",
        INSTALL_GUIDE,
        "website/current-stable-release.json",
        "MCPForUnity/package.json",
        "Server/pyproject.toml",
        "Server/uv.lock",
        "tools/cli_reference.py",
        "tools/cli_example_validation.py",
        "tools/check_stable_install.py",
        "tools/check_release_evidence.py",
        "tools/fork_release_tag.py",
        "tools/release_association.py",
        "tools/tests/conftest.py",
        *(reader.partition("::")[0] for reader in PAGES_CONTRACTS),
        *(path for path in test_setup_labels.SETUP_GUIDES if path.startswith("website/docs/")),
    )
    for path in inputs:
        assert selected(PAGES_WORKFLOW, event, branch, path, "synchronize"), path
    for path in ("README.md", "Server/README.md"):
        assert not selected(PAGES_WORKFLOW, event, branch, path, "synchronize"), path


@pytest.mark.parametrize("workflow", [PAGES_WORKFLOW, ONBOARDING_WORKFLOW])
@pytest.mark.parametrize(
    ("relative", "fault", "reader"),
    [
        (PAGES_LAUNCH_GUIDES[0], "archive", PAGES_CONTRACTS[0]),
        (PAGES_LAUNCH_GUIDES[1], "archive", PAGES_CONTRACTS[0]),
        (PAGES_LAUNCH_GUIDES[0], "executable", PAGES_CONTRACTS[0]),
        (PAGES_LAUNCH_GUIDES[1], "entry_point", PAGES_CONTRACTS[0]),
        (PAGES_LAUNCH_GUIDES[1], "unknown_entry_point", PAGES_CONTRACTS[0]),
        (PAGES_LAUNCH_GUIDES[1], "argument", PAGES_CONTRACTS[0]),
        (INSTALL_GUIDE, "subdirectory", PAGES_CONTRACTS[1]),
    ],
)
def test_either_docs_workflow_rejects_a_single_authored_launch_fault(
    monkeypatch, workflow, relative, fault, reader
):
    for event, branch in PAGES_EVENTS:
        assert selected(workflow, event, branch, relative, "synchronize"), relative
    config = yaml.safe_load((ROOT / ".github/workflows" / workflow).read_text(encoding="utf-8"))
    job = config["jobs"]["build" if workflow == PAGES_WORKFLOW else "contracts"]
    selector = reader if workflow == PAGES_WORKFLOW else reader.partition("::")[0]
    matching_steps = [step for step in job["steps"] if selector in shlex.split(step.get("run", ""))]
    assert len(matching_steps) == 1, (workflow, selector)
    (step,) = matching_steps
    assert "if" not in step and not step.get("continue-on-error")
    check = getattr(onboarding, reader.partition("::")[2])
    check()

    original = onboarding._read
    target = ROOT / relative
    if fault == "archive":
        source = json.loads(original(ROOT / "MCPForUnity/package.json"))["mcpServerSource"]
        before = re.search(r"/archive/([0-9a-f]{40})\.zip", source)[1]
        after = "cd17354e7baf138c0a20532c5e1c05cbee872762"
        message = after
    elif fault == "executable":
        before, after = '"command": "uvx"', '"command": "uv"'
        message = "uvx"
    elif fault == "entry_point":
        before, after = "unity-mcp --help", "mcp-for-unity --help"
        message = "mcp-for-unity"
    elif fault == "unknown_entry_point":
        before, after = "unity-mcp --help", "unity-mcp-server --help"
        message = "unity-mcp-server"
    elif fault == "argument":
        before, after = "unity-mcp --help", "unity-mcp --unsupported-bootstrap-option"
        message = "unsupported-bootstrap-option"
    else:
        before, after = "path=/MCPForUnity", "path=/MCPForUnyti"
        message = "install.md"
    assert before != after and before in original(target)

    def read(path):
        content = original(path)
        return content.replace(before, after, 1) if path == target else content

    monkeypatch.setattr(onboarding, "_read", read)
    with pytest.raises(AssertionError, match=message):
        check()


@pytest.mark.parametrize("event", ["pull_request", "push"])
def test_cli_inputs_select_canonical_reference_and_example_check(event):
    workflow = yaml.safe_load((ROOT / ".github/workflows/docs-generate.yml").read_text())
    # YAML 1.1 readers recognize the GitHub Actions 'on' key as True.
    paths = workflow[True][event]["paths"]
    inputs = [
        "Server/src/cli/main.py",
        "Server/src/cli/commands/future_command.py",
        "Server/src/cli/utils/future_helper.py",
        "Server/src/models/play_scenario_limits.py",
        "Server/src/models/doctor.py",
        "Server/src/models/future_metadata.py",
        "Server/src/core/telemetry.py",
        "Server/pyproject.toml",
        "Server/uv.lock",
        "tools/cli_reference.py",
        "tools/cli_example_validation.py",
        "tools/generate_docs_reference.py",
        "tools/generate_tool_capabilities.py",
        "Server/src/services/registry/capability_catalog.py",
        *EXAMPLE_PAGES,
    ]
    assert all(any(fnmatch.fnmatchcase(path, pattern) for pattern in paths) for path in inputs)
    checks = "\n".join(step.get("run", "") for step in workflow["jobs"]["check"]["steps"])
    assert "generate_docs_reference.py --check" in checks


@pytest.mark.parametrize("event", ["pull_request", "push"])
def test_authored_example_inputs_select_the_semantic_check(event):
    config = yaml.safe_load((ROOT / ".github/workflows/docs-generate.yml").read_text())
    trigger = config[True][event]
    assert set(trigger["branches"]) == ({"main", "beta"} if event == "pull_request" else {"beta"})
    target = Path(examples.__file__)
    tools_root = examples.docs.TOOLS_OUT
    arguments = examples._arguments(tools_root / "testing/manage_verification.md")
    (script,) = arguments[0]["options"]["paths"]
    inputs = {
        target,
        target.with_name("conftest.py"),
        target.with_name("test_skill_documentation.py"),
        examples.TEST_JOB_MANAGER,
        examples.PLAY_SCENARIO_FIXTURE,
        examples.SHARED_REPORT_FIXTURE,
        examples.VERIFICATION_FIXTURE_ROOT / script,
        (tools_root / "core" / examples.EDITING_GUIDE_LINK).resolve(),
        *tools_root.glob("*/*.md"),
        *(page for skill in SKILLS for page in skill.rglob("*.md")),
    }
    paths = {source.relative_to(ROOT).as_posix() for source in inputs}
    missing = {
        path for path in paths if not any(fnmatch.fnmatchcase(path, p) for p in trigger["paths"])
    }
    assert not missing, sorted(missing)
    assert not any(fnmatch.fnmatchcase("MCPForUnity/Editor/Tool.cs", p) for p in trigger["paths"])

    job = config["jobs"]["check"]
    assert "if" not in job and "needs" not in job and not job.get("continue-on-error")
    reader = target.relative_to(ROOT).as_posix()
    step = next(step for step in job["steps"] if reader in step.get("run", ""))
    assert "working-directory" not in step
    assert "if" not in step and not step.get("continue-on-error")
    command = (
        f"uv run --project Server --locked --extra dev --python 3.14 python -m pytest {reader}"
    )
    assert shlex.split(step["run"])[:13] == shlex.split(command)


def test_stale_initialization_timeout_prose_fails_the_selected_reader(tmp_path, monkeypatch):
    examples.test_examples_survive_regeneration(tmp_path / "valid")
    page = examples.docs.TOOLS_OUT / "testing/run_tests.md"
    read_examples = examples.docs._read_existing_examples

    def stale_timeout(path):
        text = read_examples(path)
        if path == page:
            text, edits = re.subn(r"Editor default of \d+ ms", "Editor default of 15000 ms", text)
            assert edits == 1
        return text

    monkeypatch.setattr(examples.docs, "_read_existing_examples", stale_timeout)
    with pytest.raises(AssertionError, match="Editor default of"):
        examples.test_examples_survive_regeneration(tmp_path / "stale")


@pytest.mark.parametrize("event", ["pull_request", "push"])
@pytest.mark.parametrize("name", ["docs-generate.yml", "docs-deploy.yml"])
@pytest.mark.parametrize(
    ("consumer", "symbol"),
    [
        (BATCH_TOOL, "ABSOLUTE_MAX_COMMANDS_PER_BATCH"),
        (TEXTURE_TOOL, "TexturePattern"),
        (TEXTURE_CLI, "TexturePattern"),
        (SERVER_SRC / "cli/commands/gameobject.py", "SEARCH_METHOD_CHOICE_TAGGED"),
        (SERVER_SRC / "services/tools/read_response.py", "MAX_RESPONSE_BYTES"),
    ],
)
def test_imported_reference_input_selects_drift_check(name, event, consumer, symbol):
    producer = next(
        node.module
        for node in ast.parse(consumer.read_bytes()).body
        if isinstance(node, ast.ImportFrom) and any(alias.name == symbol for alias in node.names)
    )
    source = SERVER_SRC / f"{producer.replace('.', '/')}.py"
    assert source.is_file()
    assert selected(name, event, "beta", source.relative_to(ROOT).as_posix(), "synchronize")
    assert selected(name, event, "beta", consumer.relative_to(ROOT).as_posix(), "synchronize")
    config = yaml.safe_load((ROOT / ".github/workflows" / name).read_text(encoding="utf-8"))
    assert any(
        "generate_docs_reference.py --check" in step.get("run", "")
        and "if" not in step
        and not step.get("continue-on-error")
        for job in config["jobs"].values()
        for step in job.get("steps", [])
    )


def render_tool_source(path, monkeypatch):
    import services.registry
    from tools.generate_docs_reference import EXAMPLES_PLACEHOLDER, render_tool_page

    entry = {}

    def capture(**details):
        def decorate(func):
            entry.update(details, func=func)
            entry.setdefault("name", func.__name__)
            return func

        return decorate

    with monkeypatch.context() as override:
        override.setattr(services.registry, "mcp_for_unity_tool", capture)
        runpy.run_path(str(path))
    return render_tool_page(entry, EXAMPLES_PLACEHOLDER)


def test_reference_renderer_uses_the_batch_description_producer(monkeypatch):
    monkeypatch.syspath_prepend(str(SERVER_SRC))
    from core import batch_limits

    original = batch_limits.ABSOLUTE_MAX_COMMANDS_PER_BATCH
    assert f"hard max {original}" in render_tool_source(BATCH_TOOL, monkeypatch)
    monkeypatch.setattr(batch_limits, "ABSOLUTE_MAX_COMMANDS_PER_BATCH", original // 2)
    changed = render_tool_source(BATCH_TOOL, monkeypatch)
    assert f"hard max {original // 2}" in changed
    assert f"hard max {original}" not in changed


def test_texture_pattern_producer_changes_cli_and_mcp_reference(monkeypatch):
    from typing import Literal

    monkeypatch.syspath_prepend(str(SERVER_SRC))
    from services import texture_actions
    from tools.cli_reference import render_reference

    def render():
        cli = runpy.run_path(str(TEXTURE_CLI))["texture"]
        return render_reference(cli), render_tool_source(TEXTURE_TOOL, monkeypatch)

    assert all("checkerboard" in page for page in render())
    monkeypatch.setattr(texture_actions, "TexturePattern", Literal["ci-test-pattern"])
    pages = render()
    assert all("ci-test-pattern" in page for page in pages)
