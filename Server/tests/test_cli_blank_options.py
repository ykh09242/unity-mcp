"""An explicit empty CLI option is refused. It is not read as an omitted option.

Click passes None for an omitted option and "" for `--option ""`, which is what a script sends
when its variable is unset. A truthiness guard merges the two, so the command ran with the
default: `scene save --path ""` saved over the open scene.
"""

import click
from click.testing import CliRunner
import pytest

from cli.main import cli

MODULES = (
    "scene",
    "graphics",
    "build",
    "camera",
    "ui",
    "shader",
    "gameobject",
    "prefab",
    "profiler",
    "code",
    "project_auditor",
)

# command, option, valid value, tool, payload key or path, payload value for the valid value
CASES = [
    (["scene", "save"], "--path", "Assets/A.unity", "manage_scene", "path", "Assets/A.unity"),
    (["scene", "hierarchy"], "--parent", "Canvas", "manage_scene", "parent", "Canvas"),
    (
        ["graphics", "feature-remove", "--index", "0"],
        "--name",
        "Outline",
        "manage_graphics",
        "name",
        "Outline",
    ),
    (
        ["graphics", "feature-configure", "--index", "0", "--prop", "k", "1"],
        "--name",
        "Outline",
        "manage_graphics",
        "name",
        "Outline",
    ),
    (
        ["graphics", "feature-toggle", "--index", "0"],
        "--name",
        "Outline",
        "manage_graphics",
        "name",
        "Outline",
    ),
    (["build", "run"], "--output", "Builds/Game", "manage_build", "output_path", "Builds/Game"),
    (["build", "plan"], "--output", "Builds/Game", "manage_build", "output_path", "Builds/Game"),
    (
        ["build", "batch", "--targets", "windows64"],
        "--output-dir",
        "Out",
        "manage_build",
        "output_dir",
        "Out",
    ),
    (["camera", "create"], "--follow", "Player", "manage_camera", "properties.follow", "Player"),
    (["camera", "create"], "--look-at", "Player", "manage_camera", "properties.lookAt", "Player"),
    (["camera", "screenshot"], "--view-target", "Player", "manage_camera", "viewTarget", "Player"),
    (
        ["camera", "screenshot-multiview"],
        "--view-target",
        "Player",
        "manage_camera",
        "viewTarget",
        "Player",
    ),
    (
        ["ui", "create-image", "Icon", "--parent", "MainUI"],
        "--sprite",
        "Assets/icon.png",
        "manage_ugui",
        "sprite",
        "Assets/icon.png",
    ),
    (
        ["gameobject", "create", "Item"],
        "--components",
        "Rigidbody,BoxCollider",
        "manage_gameobject",
        "componentsToAdd",
        ["Rigidbody", "BoxCollider"],
    ),
    (
        ["gameobject", "modify", "Cube"],
        "--add-components",
        "Rigidbody",
        "manage_gameobject",
        "componentsToAdd",
        ["Rigidbody"],
    ),
    (
        ["gameobject", "modify", "Cube"],
        "--remove-components",
        "Rigidbody",
        "manage_gameobject",
        "componentsToRemove",
        ["Rigidbody"],
    ),
    (
        ["prefab", "modify", "Assets/P.prefab"],
        "--position",
        "0,1,2",
        "manage_prefabs",
        "position",
        [0.0, 1.0, 2.0],
    ),
    (
        ["prefab", "modify", "Assets/P.prefab"],
        "--rotation",
        "0,90,0",
        "manage_prefabs",
        "rotation",
        [0.0, 90.0, 0.0],
    ),
    (
        ["prefab", "modify", "Assets/P.prefab"],
        "--scale",
        "2,2,2",
        "manage_prefabs",
        "scale",
        [2.0, 2.0, 2.0],
    ),
    # The Editor would refuse these blanks, or use them as an empty name, if it received them.
    (["camera", "screenshot"], "--camera-ref", "Main", "manage_camera", "camera", "Main"),
    (["camera", "screenshot"], "--file-name", "shot", "manage_camera", "fileName", "shot"),
    (["graphics", "volume-create"], "--name", "Fog", "manage_graphics", "name", "Fog"),
    (["graphics", "bake-create-probes"], "--name", "Probes", "manage_graphics", "name", "Probes"),
    (
        ["graphics", "bake-create-reflection"],
        "--name",
        "Probe",
        "manage_graphics",
        "name",
        "Probe",
    ),
    (
        ["graphics", "bake-create-reflection"],
        "--mode",
        "Realtime",
        "manage_graphics",
        "mode",
        "Realtime",
    ),
    (
        ["graphics", "feature-add", "--type", "RenderObjects"],
        "--name",
        "Outline",
        "manage_graphics",
        "name",
        "Outline",
    ),
    (
        ["profiler", "memory-list"],
        "--search-path",
        "Snapshots",
        "manage_profiler",
        "search_path",
        "Snapshots",
    ),
]
IDS = [" ".join(case[0][:2]) + " " + case[1] for case in CASES]


@pytest.fixture
def requests(monkeypatch):
    sent = []

    def record(tool, params, *_arguments, **_options):
        sent.append((tool, params))
        return {"success": True, "data": {"instanceID": 7}}

    for name in MODULES:
        monkeypatch.setattr(f"cli.commands.{name}.run_command", record)
    return sent


def invoke(arguments):
    return CliRunner().invoke(cli, ["--no-project-context", "--format", "json", *arguments])


def read(params, path):
    for key in path.split("."):
        params = params.get(key) if isinstance(params, dict) else None
    return params


@pytest.mark.parametrize("command,option,valid,tool,path,sent_value", CASES, ids=IDS)
@pytest.mark.parametrize("blank", ["", "  "], ids=["empty", "spaces"])
def test_blank_option_is_refused_before_any_request(
    requests, command, option, valid, tool, path, sent_value, blank
):
    result = invoke([*command, option, blank])

    assert result.exit_code == click.BadParameter.exit_code, result.output
    assert f"Invalid value for '{option}'" in result.output
    assert "Cannot be blank." in result.output
    assert requests == []


@pytest.mark.parametrize("command,option,valid,tool,path,sent_value", CASES, ids=IDS)
def test_omitted_and_valid_options_send_what_they_sent_before(
    requests, command, option, valid, tool, path, sent_value
):
    omitted = invoke(command)
    supplied = invoke([*command, option, valid])

    assert (omitted.exit_code, supplied.exit_code) == (0, 0), omitted.output + supplied.output
    assert [name for name, _ in requests] == [tool, tool]
    without, with_value = (params for _, params in requests)
    assert read(without, path) is None
    assert read(with_value, path) == sent_value
    # The option adds its own key and changes nothing else. Build IDs are new for each start.
    top = path.split(".")[0]
    rest = {key: value for key, value in with_value.items() if key not in (top, "build_id")}
    assert rest == {key: value for key, value in without.items() if key not in (top, "build_id")}


@pytest.mark.parametrize("command", ["create", "update"])
def test_blank_shader_source_file_is_refused(requests, command, tmp_path):
    source = tmp_path / "source.shader"
    source.write_bytes(b'Shader "Custom/A" {}\n')
    name = "MyShader" if command == "create" else "Assets/Shaders/MyShader.shader"

    blank = invoke(["shader", command, name, "--contents", "ignored", "--file", ""])
    assert blank.exit_code == click.BadParameter.exit_code, blank.output
    assert "Invalid value for '--file'" in blank.output and "Cannot be blank." in blank.output
    assert requests == []

    supplied = invoke(["shader", command, name, "--file", str(source)])
    assert supplied.exit_code == 0, supplied.output
    assert requests[0][1]["contents"] == 'Shader "Custom/A" {}\n'


def test_blank_code_file_does_not_fall_back_to_the_argument(requests, tmp_path):
    source = tmp_path / "probe.cs"
    source.write_text("return 2;", encoding="utf-8")

    blank = invoke(["code", "execute", "return 1;", "--file", ""])
    assert blank.exit_code == click.BadParameter.exit_code, blank.output
    assert "Invalid value for '--file'" in blank.output and "Cannot be blank." in blank.output
    assert requests == []

    assert invoke(["code", "execute", "return 1;"]).exit_code == 0
    assert invoke(["code", "execute", "--file", str(source)]).exit_code == 0
    assert [params["code"] for _, params in requests] == ["return 1;", "return 2;"]


def test_blank_audit_identity_does_not_start_a_new_audit(requests):
    blank = invoke(["project-auditor", "start", "--audit-id", ""])
    assert blank.exit_code == click.BadParameter.exit_code, blank.output
    assert requests == []

    assert invoke(["project-auditor", "start"]).exit_code == 0
    assert invoke(["project-auditor", "start", "--audit-id", "0123456789abcdef" * 2]).exit_code == 0
    generated, reused = (params["audit_id"] for _, params in requests)
    assert len(generated) == 32 and generated != reused == "0123456789abcdef" * 2


def test_blank_batch_template_output_does_not_print_to_stdout(tmp_path):
    blank = invoke(["batch", "template", "--output", ""])
    assert blank.exit_code == click.BadParameter.exit_code, blank.output
    assert "manage_scene" not in blank.output

    assert "manage_scene" in invoke(["batch", "template"]).output
    target = tmp_path / "template.json"
    assert invoke(["batch", "template", "--output", str(target)]).exit_code == 0
    assert "manage_scene" in target.read_text(encoding="utf-8")


def test_options_whose_blank_has_a_meaning_keep_it(requests):
    # An empty parent detaches and an empty scene list clears: both are documented.
    assert invoke(["gameobject", "modify", "Cube", "--parent", ""]).exit_code == 0
    assert invoke(["build", "scenes", "--set", ""]).exit_code == 0

    assert requests[0][1]["parent"] == ""
    assert requests[1][1]["scenes"] == []
