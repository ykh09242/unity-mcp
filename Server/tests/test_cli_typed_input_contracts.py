"""Exercise typed CLI value admission and the payloads sent to the public tools."""

import importlib
import json
from codecs import BOM_UTF8
from pathlib import Path
import re
from typing import Literal, get_args, get_origin, get_type_hints

import click
from click.testing import CliRunner
import pytest

from cli.main import cli
from .test_manage_play_scenario import DEFINITION


def invoke(arguments, *, output="json"):
    return CliRunner().invoke(cli, ["--no-project-context", "--format", output, *arguments])


def recorder(monkeypatch, group, *, response=None):
    sent = []

    def run(tool, args, *_):
        sent.append((tool, args))
        return response if response is not None else {"success": True}

    monkeypatch.setattr(importlib.import_module("cli.commands." + group), "run_command", run)
    return sent


def choices(command, name):
    parameter = next(parameter for parameter in command.params if parameter.name == name)
    assert isinstance(parameter.type, click.Choice)
    return set(parameter.type.choices)


def literal_values(tool, parameter):
    annotation = get_type_hints(tool, include_extras=True)[parameter]
    while get_origin(annotation) is not Literal:
        annotation = get_args(annotation)[0]
    return set(get_args(annotation))


def walk(group):
    for command in group.commands.values():
        if isinstance(command, click.Group):
            yield from walk(command)
        else:
            yield command


def test_animation_and_gameobject_choices_match_the_public_search_methods():
    from cli.commands.animation import animation
    from cli.commands.gameobject import gameobject
    from services.tools.manage_animation import manage_animation
    from services.tools.manage_gameobject import manage_gameobject

    methods = literal_values(manage_animation, "search_method")
    animation_choices = [
        choices(command, "search_method")
        for command in walk(animation)
        if any(parameter.name == "search_method" for parameter in command.params)
    ]
    assert len(animation_choices) == 10
    assert all(values == methods for values in animation_choices)

    methods = literal_values(manage_gameobject, "search_method")
    assert choices(gameobject.commands["find"], "method") == methods
    for name in ("modify", "duplicate", "move"):
        assert choices(gameobject.commands[name], "search_method") == methods
    # Delete's separate action resolves all matches. Keep its documented selectors.
    assert choices(gameobject.commands["delete"], "search_method") == methods - {"by_component"}


def test_clip_presets_and_texture_choices_match_the_receivers():
    from cli.commands.animation import clip
    from cli.commands.texture import texture
    from services.tools.manage_texture import manage_texture

    path = Path(__file__).resolve().parents[2] / "MCPForUnity/Editor/Tools/Animation/ClipPresets.cs"
    source = path.read_text(encoding="utf-8")
    declaration = re.search(r"ValidPresets\s*=\s*\{([^}]+)\}", source)
    assert declaration is not None
    native = set(re.findall(r'"([a-z_]+)"', declaration[1]))
    assert choices(clip.commands["create-preset"], "preset") == native
    patterns = literal_values(manage_texture, "pattern")
    for name in ("create", "sprite"):
        assert choices(texture.commands[name], "pattern") == patterns


@pytest.mark.parametrize(
    "arguments,key,values",
    [
        (
            ["animation", "clip", "create-preset", "Assets/A.anim"],
            "preset",
            ["grow", "shrink", "bounce"],
        ),
        (
            ["animation", "animator", "play", "Enemy", "Run", "--search-method"],
            "searchMethod",
            ["by_tag", "by_layer", "by_name"],
        ),
        (
            ["gameobject", "modify", "Camera", "--name", "A", "--search-method"],
            "searchMethod",
            ["by_component", "by_name"],
        ),
        (
            ["gameobject", "duplicate", "Camera", "--search-method"],
            "searchMethod",
            ["by_component", "by_name"],
        ),
        (
            [
                "gameobject",
                "move",
                "Camera",
                "--reference",
                "A",
                "--direction",
                "left",
                "--search-method",
            ],
            "searchMethod",
            ["by_component", "by_name"],
        ),
        (
            ["texture", "sprite", "Assets/A.png", "--pattern"],
            "pattern",
            ["brick", "stripes_h", "stripes_v", "stripes_diag", "dots"],
        ),
    ],
)
def test_typed_cli_sends_supported_choices_and_refuses_an_unknown_value(
    monkeypatch, arguments, key, values
):
    sent = recorder(monkeypatch, arguments[0])
    for value in values:
        result = invoke([*arguments, value])
        assert result.exit_code == 0, result.output
        args = sent[-1][1]
        assert args.get(key, args.get("properties", {}).get(key)) == value
    unsupported = invoke([*arguments, "outside-contract"])
    assert unsupported.exit_code == 2, unsupported.output
    assert len(sent) == len(values)


@pytest.mark.parametrize("command,path", [("create", "A"), ("update", "Assets/A.shader")])
@pytest.mark.parametrize("inline", ["", "inline"])
def test_shader_refuses_two_explicit_sources_without_reading_either(
    monkeypatch, tmp_path, command, path, inline
):
    sent = recorder(monkeypatch, "shader")
    source = tmp_path / "source.shader"
    base = ["shader", command, path]
    both = invoke([*base, "--file", str(source), "--contents", inline])
    assert both.exit_code == 2 and "only one" in both.output
    assert not sent

    source.write_bytes(b"from file\r\n")
    assert invoke([*base, "--file", str(source)]).exit_code == 0
    assert invoke([*base, "--contents", inline]).exit_code == 0
    assert [args["contents"] for _, args in sent] == ["from file\r\n", inline]


@pytest.mark.parametrize(
    "command,definition",
    [("save", DEFINITION), ("suite-save", {"name": "smoke", "scenarios": ["menu-start"]})],
)
@pytest.mark.parametrize("source", ["file", "stdin"])
def test_definition_admission_accepts_only_utf8_json_with_at_most_one_bom(
    monkeypatch, tmp_path, command, definition, source
):
    sent = recorder(monkeypatch, "play_scenario")
    path = tmp_path / "definition.json"
    raw = json.dumps(definition).encode("utf-8")

    def submit(encoded):
        if source == "file":
            path.write_bytes(encoded)
        return CliRunner().invoke(
            cli,
            [
                "--no-project-context",
                "--format",
                "json",
                "play-scenario",
                command,
                str(path) if source == "file" else "-",
            ],
            input=encoded if source == "stdin" else None,
        )

    for encoded in (raw, BOM_UTF8 + raw):
        result = submit(encoded)
        assert result.exit_code == 0, result.output
    assert len(sent) == 2 and sent[0] == sent[1]
    for invalid in (BOM_UTF8 * 2 + raw, raw.decode().encode("utf-16"), BOM_UTF8 + b"{"):
        result = submit(invalid)
        assert result.exit_code == 2, result.output
    assert len(sent) == 2


@pytest.mark.parametrize(
    "modified,preview,expected",
    [
        (False, False, "Prefab already up to date"),
        (True, False, "Modified prefab"),
        (False, True, "Previewed prefab"),
    ],
)
def test_prefab_modify_prints_what_the_editor_applied(monkeypatch, modified, preview, expected):
    response = {"success": True, "data": {"modified": modified}}
    recorder(monkeypatch, "prefab", response=response)
    args = ["prefab", "modify", "Assets/P.prefab", "--name", "P"]
    if preview:
        args.append("--preview-only")
    result = invoke(args, output="text")
    assert result.exit_code == 0 and expected + ": Assets/P.prefab" in result.output
    assert ("Modified prefab" in result.output) is (modified and not preview)
    assert json.loads(invoke(args).output) == response


KEYED_OPTIONS = [
    (
        ["prefab", "modify", "Assets/P.prefab"],
        ["--set-property", "Rigidbody.mass=5"],
        ["--set-property", "Rigidbody::mass=7"],
        ["--set-property", "Rigidbody.drag=1"],
        "componentProperties",
        {"Rigidbody": {"mass": 5, "drag": 1}},
    ),
    (
        ["prefab", "modify", "Assets/P.prefab"],
        ["--set-property", "Rigidbody.mass=5"],
        ["--set-text-property", " Rigidbody :: mass =007"],
        ["--set-text-property", "Other.mass=007"],
        "componentProperties",
        {"Rigidbody": {"mass": 5}, "Other": {"mass": "007"}},
    ),
    (
        ["profiler", "set-areas"],
        ["--area", "CPU=true"],
        ["--area", " cpu =false"],
        ["--area", "Audio=false"],
        "areas",
        {"CPU": True, "Audio": False},
    ),
    (
        ["graphics", "volume-set-effect", "--target", "Volume", "--effect", "Bloom"],
        ["--param", "intensity", "1"],
        ["--param", "intensity", "2"],
        ["--param", "active", "true"],
        "parameters",
        {"intensity": 1, "active": True},
    ),
    (
        ["graphics", "bake-set-settings"],
        ["--setting", "samples", "1"],
        ["--setting", "samples", "2"],
        ["--setting", "resolution", "3"],
        "settings",
        {"samples": 1, "resolution": 3},
    ),
    (
        ["graphics", "pipeline-set-settings"],
        ["--setting", "renderScale", "1"],
        ["--text-setting", "renderScale", "002"],
        ["--text-setting", "label", "007"],
        "settings",
        {"renderScale": 1, "label": "007"},
    ),
    (
        ["graphics", "feature-configure", "--index", "0"],
        ["--prop", "samples", "1"],
        ["--text-prop", "samples", "002"],
        ["--text-prop", "label", "007"],
        "properties",
        {"samples": 1, "label": "007"},
    ),
    (
        ["graphics", "skybox-set-properties"],
        ["--prop", "_Exposure", "1"],
        ["--prop", "_Exposure", "2"],
        ["--prop", "_Rotation", "3"],
        "properties",
        {"_Exposure": 1, "_Rotation": 3},
    ),
    *[
        (
            ["physics", command, option, target],
            ["mass=5"],
            ["mass=7"],
            ["drag=1"],
            "properties",
            {"mass": 5, "drag": 1},
        )
        for command, option, target in [
            ("configure-material", "--path", "Assets/P.mat"),
            ("configure-joint", "--target", "A"),
            ("configure-rigidbody", "--target", "A"),
        ]
    ],
]


@pytest.mark.parametrize(
    "command,action,tool,left,right,other",
    [
        ("configure-rigidbody", "configure_rigidbody", "manage_rigidbody", "mass", "MASS", "drag"),
        (
            "configure-rigidbody",
            "configure_rigidbody",
            "manage_rigidbody",
            "drag",
            "linearDamping",
            "mass",
        ),
        (
            "configure-rigidbody",
            "configure_rigidbody",
            "manage_rigidbody",
            "angular_drag",
            "AngularDamping",
            "mass",
        ),
        (
            "configure-rigidbody",
            "configure_rigidbody",
            "manage_rigidbody",
            "linear_damping",
            "linearDamping",
            "angularDrag",
        ),
        (
            "configure-material",
            "configure_physics_material",
            "manage_physics_materials",
            "dynamic_friction",
            "dynamicFriction",
            "bounciness",
        ),
        (
            "configure-material",
            "configure_physics_material",
            "manage_physics_materials",
            "friction",
            "FRICTION",
            "bounciness",
        ),
        (
            "bake-set-settings",
            "bake_set_settings",
            "manage_light_baking",
            "maxBounces",
            "bounce_count",
            "directSampleCount",
        ),
        (
            "bake-set-settings",
            "bake_set_settings",
            "manage_light_baking",
            "lightmapResolution",
            "lightmap_resolution",
            "directSampleCount",
        ),
        (
            "bake-set-settings",
            "bake_set_settings",
            "manage_light_baking",
            "compressLightmaps",
            "lightmap_compression",
            "directSampleCount",
        ),
    ],
)
def test_duplicate_write_destinations_fail_before_transport(
    monkeypatch, command, action, tool, left, right, other
):
    from services.batch_member_checks import refused_member_input

    lighting = action == "bake_set_settings"
    group = "graphics" if lighting else "physics"
    field = "settings" if lighting else "properties"
    args = [group, command]
    if command == "configure-rigidbody":
        args.extend(["--target", "A"])
    elif command == "configure-material":
        args.extend(["--path", "Assets/P.mat"])
        if left == "friction":
            args.extend(["--dimension", "2d"])

    def pair(key, value):
        return ["--setting", key, str(value)] if lighting else [f"{key}={value}"]

    sent = recorder(monkeypatch, group)
    for first, second in [(left, right), (right, left)]:
        result = invoke([*args, *pair(first, 1), *pair(second, 2)])
        assert result.exit_code == 2 and first in result.output and second in result.output
        assert not sent
        for source in (tool, "manage_" + group):
            error = refused_member_input(source, {"action": action, field: {first: 1, second: 2}})
            assert first in error and second in error
    assert invoke([*args, *pair(left, 1), *pair(other, 2)]).exit_code == 0
    assert sent[0][1][field] == {left: 1, other: 2}


@pytest.mark.parametrize("command,first,repeated,distinct,key,payload", KEYED_OPTIONS)
def test_typed_cli_rejects_duplicate_keys_in_both_orders(
    monkeypatch, command, first, repeated, distinct, key, payload
):
    sent = recorder(monkeypatch, command[0])
    pairs = [(first, repeated), (repeated, first)]
    if first[0] != repeated[0]:
        # Check duplicates within each flag as well as duplicates across the flags.
        pairs.extend([(first, first), (repeated, repeated)])
    for left, right in pairs:
        result = invoke([*command, *left, *right])
        assert result.exit_code == 2 and "Repeated key" in result.output, result.output
        assert not sent
    assert invoke([*command, *first, *distinct]).exit_code == 0
    assert sent[0][1][key] == payload
