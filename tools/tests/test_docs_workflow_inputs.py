"""Reference inputs must select both regeneration and authored example checks."""

import ast
import fnmatch
from pathlib import Path
import re
import runpy
import shlex

import pytest
import yaml

from tools.cli_reference import EXAMPLE_PAGES
from tools.tests import test_tool_reference_examples as examples
from tools.tests.test_ci_trigger_policy import selected
from tools.tests.test_skill_documentation import SKILLS


ROOT = Path(__file__).resolve().parents[2]
SERVER_SRC = ROOT / "Server/src"
BATCH_TOOL = SERVER_SRC / "services/tools/batch_execute.py"
TEXTURE_TOOL = SERVER_SRC / "services/tools/manage_texture.py"
TEXTURE_CLI = SERVER_SRC / "cli/commands/texture.py"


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
