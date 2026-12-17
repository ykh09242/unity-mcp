"""Prefab/texture output and request contracts through the real HTTP command route."""

import json
import os
import subprocess
import sys
import textwrap

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection


PREFAB = "Assets/PrefabFixture.prefab"
TEXTURE = "Assets/TextureFixture.png"
COMMANDS = [
    ["prefab", "overrides", "Player", "--page-size", "5", "--property-filter", "m_"],
    ["prefab", "revert-overrides", "Player", "--override-id", "property:-42:m_IsTrigger"],
    [
        "prefab",
        "apply-overrides",
        "Player",
        "--prefab-path",
        PREFAB,
        "--override-id",
        "property:-42:m_IsTrigger",
    ],
    ["prefab", "open", PREFAB],
    ["prefab", "close"],
    ["prefab", "save"],
    ["prefab", "create", "Player", PREFAB],
    ["prefab", "modify", PREFAB, "--inactive"],
    ["prefab", "info", PREFAB, "--compact"],
    ["prefab", "hierarchy", PREFAB, "--compact"],
    ["prefab", "hierarchy", PREFAB, "--show-prefab-info"],
    ["prefab", "hierarchy", PREFAB, "--compact", "--show-prefab-info"],
    ["texture", "create", TEXTURE],
    ["texture", "sprite", TEXTURE],
    ["texture", "modify", TEXTURE, "--no-readable"],
    ["texture", "delete", TEXTURE, "--force"],
    ["texture", "set-import-settings", TEXTURE, "--linear"],
    ["texture", "create", TEXTURE, "--width", "1025", "--height", "1"],
    ["texture", "sprite", TEXTURE, "--width", "1025", "--height", "1"],
]


@pytest.fixture
def domain_transport(monkeypatch):
    response = {
        "success": True,
        "data": {
            "assetPath": PREFAB,
            "rootObjectName": "Root",
            "childCount": 0,
            "isVariant": False,
            "items": [{"name": "Root", "path": "Root", "prefab": {"isRoot": True}}],
            "total": 1,
        },
    }
    requests = []
    client_type = httpx.AsyncClient

    def respond(request):
        requests.append(json.loads(request.content))
        return httpx.Response(200, json=response)

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    return response, requests


@pytest.mark.parametrize("fmt", ["text", "table"])
def test_prefab_override_page_shows_full_copyable_review_guards(domain_transport, fmt):
    response, requests = domain_transport
    path = "custom.nested.items.Array.data[21]." + "veryLongPropertyName" * 4
    override_id = f"property:-123456789:{path}"
    fingerprint = "1a2b3c4d5e6f7890" * 2
    response["data"] = {
        "prefabPath": PREFAB,
        "total": 28,
        "offset": 10,
        "pageSize": 1,
        "nextOffset": 11,
        "entries": [
            {
                "overrideId": override_id,
                "kind": "property",
                "propertyPath": path,
                "currentValue": {"values": [1, 2, 3, 4, 5]},
                "prefabValue": None,
                "reviewFingerprint": fingerprint,
            },
        ],
    }
    runner = CliRunner()

    listing = runner.invoke(
        cli,
        ["--format", fmt, "prefab", "overrides", "Player", "--offset", "10", "--page-size", "1"],
    )

    assert listing.exit_code == 0
    separator = ":" if fmt == "text" else "|"
    displayed = {
        line.partition(separator)[0].strip(): line.partition(separator)[2].strip()
        for line in listing.stdout.splitlines()
        if separator in line
    }
    assert displayed["propertyPath"] == path
    assert json.loads(displayed["currentValue"]) == {"values": [1, 2, 3, 4, 5]}
    assert displayed["prefabValue"] == "null"
    assert displayed["overrideId"] == override_id
    assert displayed["reviewFingerprint"] == fingerprint
    assert displayed["nextOffset"] == "11"
    for command, extra in (
        ("apply-overrides", ["--prefab-path", displayed["prefabPath"]]),
        ("revert-overrides", []),
    ):
        result = runner.invoke(
            cli,
            [
                "prefab",
                command,
                "Player",
                "--override-id",
                displayed["overrideId"],
                "--expected-fingerprint",
                displayed["overrideId"],
                displayed["reviewFingerprint"],
                *extra,
            ],
        )
        assert result.exit_code == 0
        assert requests[-1]["params"]["expectedFingerprints"] == {override_id: fingerprint}


def test_prefab_component_preview_forwards_scope_without_saving(domain_transport):
    response, requests = domain_transport
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "prefab",
            "modify",
            PREFAB,
            "--preview-only",
            "--preview-scope",
            "components",
            "--set-property",
            "Rigidbody.mass=2",
        ],
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == response
    assert requests[0]["params"] == {
        "action": "modify_contents",
        "prefabPath": PREFAB,
        "previewOnly": True,
        "previewScope": "components",
        "componentProperties": {"Rigidbody": {"mass": 2}},
    }


@pytest.mark.parametrize(
    "assignment,component,property_name,value",
    [
        ("Rigidbody.mass=5", "Rigidbody", "mass", 5),
        ("UnityEngine.Rigidbody.mass=5", "UnityEngine.Rigidbody", "mass", 5),
        ("RectTransform::m_AnchoredPosition.x=42", "RectTransform", "m_AnchoredPosition.x", 42),
        (
            "UnityEngine.RectTransform::m_AnchoredPosition.x=42",
            "UnityEngine.RectTransform",
            "m_AnchoredPosition.x",
            42,
        ),
        (
            "Fixture::items.Array.data[0].enabled=false",
            "Fixture",
            "items.Array.data[0].enabled",
            False,
        ),
        ("Fixture::label=a=b", "Fixture", "label", "a=b"),
    ],
)
def test_prefab_property_syntax_preserves_wire_component_and_path(
    domain_transport, assignment, component, property_name, value
):
    _, requests = domain_transport
    result = CliRunner().invoke(
        cli, ["--format", "json", "prefab", "modify", PREFAB, "--set-property", assignment]
    )
    assert result.exit_code == 0, result.output
    assert len(requests) == 1
    assert requests[0]["params"]["componentProperties"] == {component: {property_name: value}}


@pytest.mark.parametrize("assignment", ["::x=1", "Type::=1", "Type::x::y=1", "Type::x"])
def test_invalid_explicit_prefab_property_does_not_dispatch(domain_transport, assignment):
    _, requests = domain_transport
    result = CliRunner().invoke(cli, ["prefab", "modify", PREFAB, "--set-property", assignment])
    assert result.exit_code == 2, result.output
    assert requests == []


@pytest.mark.parametrize(
    "options",
    [
        ["--preview-scope", "components", "--set-property", "Rigidbody.mass=2"],
        ["--preview-only", "--preview-scope", "components"],
        [
            "--preview-only",
            "--preview-scope",
            "components",
            "--set-property",
            "Rigidbody.mass=2",
            "--inactive",
        ],
    ],
)
def test_invalid_component_preview_does_not_dispatch(domain_transport, options):
    _, requests = domain_transport
    result = CliRunner().invoke(cli, ["--format", "json", "prefab", "modify", PREFAB, *options])
    assert result.exit_code != 0
    assert requests == []


@pytest.mark.parametrize("command", COMMANDS)
def test_json_success_is_one_native_response_document(domain_transport, command):
    response, requests = domain_transport
    result = CliRunner().invoke(
        cli, ["--instance", "Project@fixture", "--format", "json", *command]
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == response
    assert len(requests) == 1 and requests[0]["unity_instance"] == "Project@fixture"


@pytest.mark.parametrize("command", COMMANDS)
@pytest.mark.parametrize("wrapped", [False, True])
def test_native_failure_exits_and_preserves_json_even_with_warning_dimensions(
    domain_transport, command, wrapped
):
    response, requests = domain_transport
    failure = {
        "success": False,
        "error": "Operation failed",
        "data": {"count": 0, "modified": False},
    }
    response.clear()
    response.update({"status": "success", "result": failure} if wrapped else failure)
    result = CliRunner().invoke(cli, ["--format", "json", *command])
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout) == failure
    assert len(requests) == 1


@pytest.mark.parametrize(
    "command,notice",
    [
        (["prefab", "open", PREFAB], "Opened prefab:"),
        (["prefab", "info", PREFAB, "--compact"], "Children: 0"),
        (["prefab", "hierarchy", PREFAB, "--show-prefab-info"], "Root [root]"),
        (["texture", "create", TEXTURE, "--width", "8193", "--height", "1"], "Warning:"),
        (["texture", "modify", TEXTURE, "--no-readable"], "Modified texture:"),
    ],
)
def test_text_keeps_requested_summaries_and_guidance(domain_transport, command, notice):
    result = CliRunner().invoke(cli, [*command])
    assert result.exit_code == 0, result.output
    assert notice in result.output


def test_prefab_hierarchy_pages_over_fifty_objects_without_loss_or_duplicates(monkeypatch):
    requests = []
    client_type = httpx.AsyncClient
    items = [{"name": f"Object{i}", "path": f"Root/Object{i}"} for i in range(123)]

    def respond(request):
        payload = json.loads(request.content)
        requests.append(payload)
        params = payload["params"]
        assert params["prefabPath"] == PREFAB
        assert params["page_size"] == 50 and params["max_depth"] == 7
        start = int(params["cursor"], 16) if "cursor" in params else 0
        end = min(start + params["page_size"], len(items))
        return httpx.Response(
            200,
            json={
                "success": True,
                "data": {
                    "items": items[start:end],
                    "total": len(items) if end == len(items) else None,
                    "next_cursor": f"{end:032x}" if end < len(items) else None,
                    "truncated": end < len(items),
                },
            },
        )

    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    names = []
    cursor = None
    for _ in range(3):
        command = ["prefab", "hierarchy", PREFAB, "--page-size", "50", "--max-depth", "7"]
        if cursor is not None:
            command += ["--cursor", cursor]
        result = CliRunner().invoke(cli, ["--format", "json", *command])
        assert result.exit_code == 0, result.output
        page = json.loads(result.stdout)["data"]
        names.extend(item["name"] for item in page["items"])
        cursor = page["next_cursor"]
    assert names == [item["name"] for item in items]
    assert cursor is None and len(requests) == 3


@pytest.mark.parametrize("flags", [["--compact"], ["--show-prefab-info"], ["--compact", "-p"]])
def test_prefab_hierarchy_text_exposes_incomplete_pages_and_continuation(domain_transport, flags):
    response, requests = domain_transport
    response["data"].update(
        total=None,
        truncated=True,
        next_cursor="a" * 32,
        depth_limited=True,
        max_depth=7,
        page_size=50,
    )
    result = CliRunner().invoke(cli, ["prefab", "hierarchy", PREFAB, "--max-depth", "7", *flags])
    assert result.exit_code == 0, result.output
    assert "Page: 1 objects" in result.output
    assert "Total: unknown" in result.output and "Total: None" not in result.output
    assert "truncated" in result.output.lower()
    assert f"--cursor {'a' * 32}" in result.output
    assert "--page-size 50 --max-depth 7" in result.output
    assert "Depth limited" in result.output
    assert len(requests) == 1


@pytest.mark.parametrize(
    "options",
    [
        ["--page-size", "0"],
        ["--page-size", "501"],
        ["--page-size", "bad"],
        ["--max-depth", "-1"],
        ["--max-depth", "129"],
        ["--max-depth", "bad"],
        ["--cursor", ""],
        ["--cursor", "not-a-cursor"],
    ],
)
def test_prefab_hierarchy_rejects_unbounded_or_malformed_requests(domain_transport, options):
    _, requests = domain_transport
    result = CliRunner().invoke(cli, ["prefab", "hierarchy", PREFAB, *options])
    assert result.exit_code == 2, result.output
    assert requests == []


def test_prefab_modification_keeps_numeric_name_false_and_zero(domain_transport):
    _, requests = domain_transport
    result = CliRunner().invoke(
        cli,
        [
            "prefab",
            "modify",
            PREFAB,
            "--target",
            "0",
            "--inactive",
            "--position",
            "0,0,0",
            "--set-property",
            "MyComponent.enabled=false",
            "--set-property",
            "MyComponent.count=0",
        ],
    )
    assert result.exit_code == 0, result.output
    assert requests[0]["params"] == {
        "action": "modify_contents",
        "prefabPath": PREFAB,
        "target": "0",
        "setActive": False,
        "position": [0.0, 0.0, 0.0],
        "componentProperties": {"MyComponent": {"enabled": False, "count": 0}},
    }


@pytest.mark.parametrize("command", ["apply-overrides", "revert-overrides"])
def test_prefab_override_cli_forwards_reviewed_fingerprints(domain_transport, command):
    _, requests = domain_transport
    override_id = "property:-42:m_Size"
    fingerprint = "a" * 32
    args = ["prefab", command, "Player", "--override-id", override_id]
    if command == "apply-overrides":
        args.extend(["--prefab-path", PREFAB])
    result = CliRunner().invoke(cli, [*args, "--expected-fingerprint", override_id, fingerprint])
    assert result.exit_code == 0, result.output
    assert requests[0]["params"]["expectedFingerprints"] == {override_id: fingerprint}


def test_prefab_override_cli_preserves_explicit_ids_and_nested_destination(domain_transport):
    _, requests = domain_transport
    selected = ["property:-42:m_IsTrigger", "property:-42:m_Size"]
    result = CliRunner().invoke(
        cli,
        [
            "prefab",
            "apply-overrides",
            "Outer/Nested",
            "--prefab-path",
            PREFAB,
            "--override-id",
            selected[0],
            "--override-id",
            selected[1],
        ],
    )
    assert result.exit_code == 0, result.output
    assert requests[0]["params"] == {
        "action": "apply_overrides",
        "target": "Outer/Nested",
        "prefabPath": PREFAB,
        "overrideIds": selected,
    }


@pytest.mark.parametrize(
    "command",
    [
        ["prefab", "revert-overrides", "Player"],
        ["prefab", "apply-overrides", "Player", "--override-id", "id"],
        ["prefab", "overrides", "Player", "--page-size", "501"],
    ],
)
def test_prefab_override_cli_rejects_incomplete_or_unbounded_requests(domain_transport, command):
    _, requests = domain_transport
    result = CliRunner().invoke(cli, command)
    assert result.exit_code == 2
    assert requests == []


@pytest.mark.parametrize(
    "raw,expected",
    [
        ("null", None),
        ('{"path":"Assets/Fixture.mat"}', {"path": "Assets/Fixture.mat"}),
        ("[0,1,2]", [0, 1, 2]),
        ('"0"', "0"),
        ('""', ""),
        ("1e3", 1000.0),
        ("FALSE", False),
        ("plain text", "plain text"),
    ],
)
def test_prefab_component_property_preserves_json_values_on_wire(domain_transport, raw, expected):
    # Given a prefab target and a component property value supplied through the CLI.
    response, requests = domain_transport
    # When one headless modification is sent through the actual HTTP adapter.
    result = CliRunner().invoke(
        cli,
        [
            "--instance",
            "Project@fixture",
            "--format",
            "json",
            "prefab",
            "modify",
            PREFAB,
            "--target",
            "Parent/Child",
            "--set-property",
            f"MyComponent.reference={raw}",
        ],
    )
    # Then JSON values retain their types and the targeted operation remains one call.
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == response
    assert len(requests) == 1
    assert requests[0]["unity_instance"] == "Project@fixture"
    assert requests[0]["params"]["target"] == "Parent/Child"
    assert requests[0]["params"]["componentProperties"] == {"MyComponent": {"reference": expected}}


@pytest.mark.parametrize("option,field", [("--tag", "tag"), ("--parent", "parent")])
@pytest.mark.parametrize("surface", ["prefab", "gameobject"])
def test_empty_reset_is_preserved_on_wire(domain_transport, option, field, surface):
    # Given the native empty-string reset for an object's tag or parent.
    response, requests = domain_transport
    command = (
        ["prefab", "modify", PREFAB, "--target", "Parent/Child"]
        if surface == "prefab"
        else ["gameobject", "modify", "Parent/Child"]
    )
    # When the reset is explicitly requested through the CLI.
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            *command,
            option,
            "",
        ],
    )
    # Then omission and an explicit reset remain different native requests.
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == response
    assert len(requests) == 1
    expected = {"action": "modify", "target": "Parent/Child", field: ""}
    if surface == "prefab":
        expected.update(action="modify_contents", prefabPath=PREFAB)
    assert requests[0]["params"] == expected


def test_texture_region_and_import_flags_preserve_clipping_inputs_and_false(domain_transport):
    _, requests = domain_transport
    result = CliRunner().invoke(
        cli,
        [
            "texture",
            "modify",
            TEXTURE,
            "--set-pixels",
            '{"x":-1,"y":0,"width":2,"height":1,"color":[0,0,0,0]}',
            "--no-mipmaps",
            "--linear",
            "--no-readable",
        ],
    )
    assert result.exit_code == 0, result.output
    assert requests[0]["params"] == {
        "action": "modify",
        "path": TEXTURE,
        "setPixels": {"x": -1, "y": 0, "width": 2, "height": 1, "color": [0, 0, 0, 0]},
        "importSettings": {"mipmapEnabled": False, "sRGBTexture": False, "isReadable": False},
    }


@pytest.mark.parametrize(
    "command",
    [
        ["prefab", "modify", PREFAB, "--create-child", "[]"],
        ["prefab", "modify", PREFAB, "--position", "0,1"],
        ["texture", "modify", TEXTURE, "--set-pixels", "[]"],
        [
            "texture",
            "modify",
            TEXTURE,
            "--set-pixels",
            '{"width":2,"height":1,"pixels":[[255,0,0]]}',
        ],
    ],
)
def test_malformed_cli_payload_does_not_send(domain_transport, command):
    _, requests = domain_transport
    result = CliRunner().invoke(cli, [*command])
    assert result.exit_code != 0, result.output
    assert requests == []


def test_json_output_through_actual_cli_in_fresh_process():
    code = textwrap.dedent("""
        import json
        import httpx
        from click.testing import CliRunner
        from cli.main import cli
        from cli.utils import connection
        requests = []
        response = {"success": True,"data": {"childCount": 0,"items": [],"total": 0}}
        client_type = httpx.AsyncClient
        def respond(request):
            requests.append(json.loads(request.content))
            return httpx.Response(200,json=response)
        connection.httpx.AsyncClient = lambda **_options: client_type(transport=httpx.MockTransport(respond))
        connection._auth_headers = lambda config: {}
        commands = [
            ["prefab","open","Assets/Fixture.prefab"],
            ["prefab","info","Assets/Fixture.prefab","--compact"],
            ["prefab","hierarchy","Assets/Fixture.prefab","--show-prefab-info"],
            ["texture","create","Assets/Fixture.png","--width","1025","--height","1"],
            ["texture","sprite","Assets/Fixture.png","--width","1025","--height","1"],
            ["texture","modify","Assets/Fixture.png","--no-readable"],
        ]
        runner = CliRunner()
        for failure in (False,True):
            expected = {"success": False,"error": "Native operation failed","data": {"count": 0,"modified": False}} if failure else dict(response)
            response.clear()
            response.update({"status": "success","result": expected} if failure else expected)
            for command in commands:
                result = runner.invoke(cli,["--format","json",*command])
                assert result.exit_code == (1 if failure else 0), result.output
                assert json.loads(result.stdout) == expected, command
        assert len(requests) == 12
        print("fresh actual CLI/HTTP12 JSON scenarios passed")
    """)
    env = {**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "true"}
    result = subprocess.run(
        [sys.executable, "-B", "-c", code], env=env, capture_output=True, text=True, timeout=30
    )
    assert result.returncode == 0, result.stdout + result.stderr
    assert "fresh actual CLI/HTTP12 JSON scenarios passed" in result.stdout


@pytest.mark.parametrize(
    "args",
    [
        ["prefab", "modify", PREFAB, "--position", "1,2,3", "--target"],
        ["physics", "remove-joint", "--target", "A", "--joint-type"],
        ["physics", "configure-joint", "--target", "A", "--joint-type"],
        [
            "physics",
            "assign-material",
            "--target",
            "A",
            "--material-path",
            "Assets/A.physicMaterial",
            "--collider-type",
        ],
    ],
)
@pytest.mark.parametrize("blank", ["", "   "])
def test_blank_mutation_selector_never_disappears(domain_transport, args, blank):
    _, requests = domain_transport
    result = CliRunner().invoke(cli, [*args, blank])
    assert result.exit_code != 0 and "blank" in result.output, result.output
    assert requests == []
