"""Exercise the receipt and compilation evidence actually displayed by Click."""

import ast
import json
from itertools import product
from pathlib import Path

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from tests.test_cli_execution_receipts import (
    FORMATS,
    LOOKUP,
    PROJECT,
    RECEIPT,
    STORE,
    ReceiptPeer,
    execute_args,
    lookup_args,
)
from tests.test_compile_job_contracts import native_job


COMPILE_ID = "e" * 32
OTHER_ID = "f" * 32
INSTANCE = f"Fixture@{PROJECT}"
META = "io.github.ykh09242.unity-mcp/execution"
FOREIGN = {"receipt_id": OTHER_ID, "result": "foreign payload"}


@pytest.fixture(params=["/api/command", "/api/context-command"])
def invoke(request, tmp_path, monkeypatch):
    peer = ReceiptPeer()
    client = httpx.AsyncClient
    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_: client(transport=httpx.MockTransport(peer.respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    guarded = request.param == "/api/context-command"
    if guarded:
        (tmp_path / "Assets").mkdir()
        (tmp_path / "ProjectSettings").mkdir()
        (tmp_path / "ProjectSettings" / "ProjectVersion.txt").write_text(
            "m_EditorVersion: 6000.0.69f1\n"
        )

    def run(args, expected):
        if guarded:
            args = list(args)
            index = args.index("--no-project-context")
            args[index : index + 1] = ["--expect-project", str(tmp_path)]
        result = CliRunner().invoke(cli, args)
        assert result.exit_code == expected, (result.output, result.exception)
        assert peer.requests and all(path == request.param for path, _ in peer.requests)
        return result

    return peer, run


def control_args(peer, route, output):
    if route == "discovery":
        args = execute_args()
        args[args.index("json")] = output
        return args
    if route == "get":
        return lookup_args(output)
    base = ["--verbose", "--no-project-context", "--format", output]
    if route == "describe":
        return [*base, "receipt", "describe"]
    params = {"action": route.removeprefix("raw_")}
    if route == "raw_get":
        params.update(store_id=STORE, project_hash=PROJECT, receipt_id=RECEIPT)
    elif route == "raw_prepare":
        params.update(store_id=STORE, project_hash=PROJECT)
        key = {**LOOKUP, "idempotency_key": "1" * 32}
        peer.control_envelope["structuredContent"] = {
            "version": 1,
            "request_meta": {META: {"version": 1, **key, "retain_result": False}},
            "lookup": {
                "method": "tools/call",
                "params": {"name": "get_execution_receipt", "arguments": {"action": "get", **key}},
            },
        }
    return [*base, "raw", "get_execution_receipt", json.dumps(params)]


@pytest.mark.parametrize("output", FORMATS)
@pytest.mark.parametrize(
    "route", ["describe", "get", "raw_describe", "raw_get", "raw_prepare", "discovery"]
)
@pytest.mark.parametrize(
    "outer",
    [
        {"_meta": {META: FOREIGN}},
        {"content": [{"type": "text", "text": json.dumps(FOREIGN)}]},
        {"data": FOREIGN},
    ],
)
def test_control_rejects_another_owner_before_display_or_dispatch(invoke, output, route, outer):
    peer, run = invoke
    peer.control_envelope.update(outer)
    result = run(control_args(peer, route, output), 1)
    assert OTHER_ID not in result.output and "foreign" not in result.output
    assert [body["type"] for _, body in peer.requests] == ["get_execution_receipt"]


def set_control_mirror(peer, record):
    from fastmcp.tools.base import ToolResult

    # FastMCP generates this mirror when a server returns structured content alone.
    peer.control_envelope["content"] = [
        block.model_dump(mode="json", by_alias=True, exclude_none=True)
        for block in ToolResult(structured_content=record).content
    ]


@pytest.mark.parametrize("route", ["describe", "raw_prepare", "discovery"])
def test_control_accepts_current_server_text_mirror(invoke, route):
    peer, run = invoke
    args = control_args(peer, route, "json")
    record = peer.control_envelope.get(
        "structuredContent", {"version": 1, "available": True, "store_id": STORE}
    )
    set_control_mirror(peer, record)
    result = run(args, 0)
    assert len(peer.requests) == (2 if route == "discovery" else 1)
    if route != "discovery":
        assert json.loads(result.stdout)["structuredContent"] == record


@pytest.mark.parametrize("output", FORMATS)
@pytest.mark.parametrize("mirror", [False, True])
@pytest.mark.parametrize(
    ("section", "updates"),
    [
        ("arguments", {"receipt_id": OTHER_ID}),
        ("arguments", {"include_result": None}),
        ("arguments", {"include_result": "yes"}),
        ("arguments", {"unknown_argument": "unverified"}),
        ("arguments", {"idempotency_key": None}),
        ("arguments", {"store_id": "c" * 32}),
        ("arguments", {"project_hash": "a" * 16}),
        ("call_params", {"lookup_override": {"receipt_id": OTHER_ID}}),
        ("call_params", {"_meta": {META: {"receipt_id": OTHER_ID}}}),
        ("options", {"receipt_id": OTHER_ID}),
        ("options", {"retain_result": "yes"}),
        ("options", {"retain_result": None}),
        ("options", {"version": True}),
        ("options", {"idempotency_key": OTHER_ID}),
        ("request_meta", {"fastmcp": {"version": False}}),
    ],
)
def test_prepare_refuses_unusable_lookup_or_execution_options(
    invoke, output, mirror, section, updates
):
    peer, run = invoke
    args = control_args(peer, "raw_prepare", output)
    handle = peer.control_envelope["structuredContent"]
    call_params = handle["lookup"]["params"]
    sections = {
        "arguments": call_params["arguments"],
        "call_params": call_params,
        "options": handle["request_meta"][META],
        "request_meta": handle["request_meta"],
    }
    sections[section].update(updates)
    if mirror:
        set_control_mirror(peer, handle)
    result = run(args, 1)
    assert "request_meta" not in result.output and ("1" * 32) not in result.output
    assert "unverified" not in result.output and OTHER_ID not in result.output
    assert [body["params"]["action"] for _, body in peer.requests] == ["prepare"]
    if output == "json":
        assert json.loads(result.stdout)["code"] == "invalid_receipt_response"


@pytest.mark.parametrize("output", FORMATS)
@pytest.mark.parametrize("mirror", [False, True])
@pytest.mark.parametrize("variant", ["current", "null_selector", "legacy_defaults", "retention"])
def test_prepared_handles_are_immediately_reusable(invoke, output, mirror, variant):
    from services.execution_receipt_identity import ReceiptOptions

    peer, run = invoke
    args = control_args(peer, "raw_prepare", output)
    handle = peer.control_envelope["structuredContent"]
    arguments = handle["lookup"]["params"]["arguments"]
    options = handle["request_meta"][META]
    if variant == "null_selector":
        arguments["receipt_id"] = None
        handle["lookup"]["params"]["_meta"] = None
        peer.control_envelope["_meta"] = None
    elif variant == "legacy_defaults":
        del options["retain_result"]
        peer.control_envelope["_meta"] = {}
    elif variant == "retention":
        arguments["include_result"] = True
        options["retain_result"] = True
    if mirror:
        set_control_mirror(peer, handle)
    result = run(args, 0)
    if output == "json":
        printed = json.loads(result.stdout)["structuredContent"]
        assert printed == handle
    else:
        printed = {}
        for line in result.stdout.splitlines():
            name, _, value = line.partition(": ")
            if name in {"request_meta", "lookup"}:
                printed[name] = json.loads(value)
        assert printed == {name: handle[name] for name in ("request_meta", "lookup")}
    assert len(peer.requests) == 1

    peer.control_envelope = {}
    lookup = printed["lookup"]["params"]
    run([*args[:-2], lookup["name"], json.dumps(lookup["arguments"])], 0)
    assert peer.requests[1][1]["params"] == arguments

    parsed = ReceiptOptions.parse(printed["request_meta"][META])
    execute = execute_args(
        target=parsed.project_hash, store=parsed.store_id, key=parsed.idempotency_key
    )
    if parsed.retain_result:
        execute.insert(execute.index("manage_scene"), "--retain-result")
    run(execute, 0)
    requests = [body for _, body in peer.requests]
    assert [body["type"] for body in requests] == [
        "get_execution_receipt",
        "get_execution_receipt",
        "get_execution_receipt",
        "manage_scene",
    ]
    assert requests[2]["params"] == {"action": "describe"}
    assert requests[3]["execution"] == {"retain_result": False, **options}


def test_pending_control_cannot_authorize_a_command(invoke):
    peer, run = invoke
    peer.control_envelope["resultType"] = "pending"
    run(execute_args(), 1)
    assert [body["type"] for _, body in peer.requests] == ["get_execution_receipt"]


def compile_args(protected, spelling="ReQuEsT"):
    params = json.dumps({"compile": spelling, "compile_id": COMPILE_ID})
    if protected:
        return execute_args(target=INSTANCE, command="refresh_unity", params=params)
    return [
        "--no-project-context",
        "--format",
        "json",
        "--instance",
        INSTANCE,
        "raw",
        "refresh_unity",
        params,
    ]


def test_compile_request_classification_respects_every_ascii_case_without_coercion():
    from cli.utils.compile_projection import is_compile_request

    for letters in product(*[(letter, letter.upper()) for letter in "request"]):
        assert is_compile_request("REFRESH_UNITY", {"compile": "".join(letters)})
    for value in ("none", " request", "request ", None, True, ["request"]):
        assert not is_compile_request("refresh_unity", {"compile": value})
    assert not is_compile_request("other", {"compile": "request"})


def test_only_shared_classifier_reads_the_native_compile_option_in_cli():
    root = Path(__file__).resolve().parents[1] / "src" / "cli"
    readers = []
    for path in root.rglob("*.py"):
        source = path.read_text(encoding="utf-8")
        if "compile" not in source:
            continue
        for node in ast.walk(ast.parse(source)):
            if isinstance(node, ast.Subscript) and isinstance(node.ctx, ast.Load):
                key = node.slice
            elif (
                isinstance(node, ast.Call)
                and isinstance(node.func, ast.Attribute)
                and node.func.attr == "get"
                and node.args
            ):
                key = node.args[0]
            else:
                continue
            if isinstance(key, ast.Constant) and key.value == "compile":
                readers.append(path.relative_to(root).as_posix())
    assert readers == ["utils/compile_projection.py"]


@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("spelling", ["request", "REQUEST", "Request"])
@pytest.mark.parametrize("failure", ["gateway", "malformed", "timeout", "ConnectError"])
def test_compile_uncertainty_preserves_wire_and_addresses(invoke, protected, spelling, failure):
    peer, run = invoke
    peer.timeout = failure == "timeout"
    peer.transport_failure = failure
    data = json.loads(run(compile_args(protected, spelling), 1).stdout)["data"]
    assert len(peer.requests) == (2 if protected else 1)
    assert peer.requests[-1][1]["params"] == {"compile": spelling, "compile_id": COMPILE_ID}
    if failure == "ConnectError":
        assert data["dispatch"] == "not_dispatched"
        assert "lookup" not in data and "follow_up" not in data and "compilation" not in data
        return
    assert data.get("lookup") == (LOOKUP if protected else None)
    assert data["compilation_goal_satisfied"] is False
    assert data["follow_up"]["next_call"] == {
        "tool": "get_compile_job",
        "arguments": {"compile_id": COMPILE_ID, "unity_instance": INSTANCE},
    }


@pytest.mark.parametrize("spelling", ["none", " request "])
def test_no_compile_address_inferred_from_non_request(invoke, spelling):
    peer, run = invoke
    peer.timeout = True
    assert json.loads(run(compile_args(True, spelling), 1).stdout)["data"] == {"lookup": LOOKUP}
    assert len(peer.requests) == 2


@pytest.mark.parametrize("case", ["empty", "invalid_success", "failed_outer"])
def test_raw_compile_malformed_acknowledgement_is_uncertain(invoke, monkeypatch, case):
    peer, run = invoke
    reply = {}
    if case == "invalid_success":
        reply = {"success": "yes"}
    elif case == "failed_outer":
        reply = {
            "status": "error",
            "result": {"success": True, "data": {"compilation": native_job(COMPILE_ID, "success")}},
        }

    def respond(request):
        peer.requests.append((request.url.path, json.loads(request.content)))
        return httpx.Response(200, json=reply)

    monkeypatch.setattr(peer, "respond", respond)
    data = json.loads(run(compile_args(False), 1).stdout)["data"]
    assert data["compilation_goal_satisfied"] is False
    assert data["compilation"]["outcome"] == "unknown"
    assert data["follow_up"]["next_call"]["arguments"] == {
        "compile_id": COMPILE_ID,
        "unity_instance": INSTANCE,
    }
    assert len(peer.requests) == 1


@pytest.mark.parametrize("protected", [False, True])
def test_explicit_outer_success_cannot_leave_an_unchecked_inner_compile(invoke, protected):
    peer, run = invoke
    peer.wrapped = True
    peer.execution_envelope = {"success": True}
    peer.result_updates["data"] = {
        "compilation": native_job(OTHER_ID, "success"),
        "compilation_goal_satisfied": True,
    }
    result = run(compile_args(protected), 0)
    data = json.loads(result.stdout)["data"]
    assert OTHER_ID not in result.stdout
    assert data["compilation_goal_satisfied"] is False
    assert data["compilation"]["compile_id"] == COMPILE_ID


def test_refused_compile_receipt_cannot_infer_a_job(invoke):
    peer, run = invoke
    peer.failed = True
    peer.receipt_updates["status"] = "not_dispatched"
    peer.result_updates["data"] = {
        "compilation": native_job(OTHER_ID, "success"),
        "compilation_goal_satisfied": True,
    }
    result = run(compile_args(True), 1)
    data = json.loads(result.stdout)["data"]
    assert OTHER_ID not in result.stdout
    assert data["compilation_goal_satisfied"] is False
    assert not {"lookup", "follow_up", "compilation"}.intersection(data)


@pytest.mark.parametrize("route", ["raw", "completed", "unknown"])
@pytest.mark.parametrize(
    "placement", ["native", "wrapper", "wrapper_data", "generation", "matching"]
)
def test_compile_cycle_requires_same_editor_across_wrapper_and_handler(invoke, route, placement):
    peer, run = invoke
    peer.wrapped = True
    if route == "unknown":
        peer.failed = True
        peer.receipt_updates["status"] = "unknown"
    foreign = "Other@" + "d" * 16
    target = {"instance": foreign if placement == "native" else INSTANCE, "generation": "7" * 32}
    peer.result_updates["data"] = {
        "editor_target": target,
        "compilation": native_job(COMPILE_ID, "success"),
        "compilation_goal_satisfied": True,
    }
    if placement == "wrapper":
        peer.execution_envelope["unity_instance"] = foreign
    elif placement == "wrapper_data":
        peer.execution_envelope["data"] = {"unity_instance": foreign}
    else:
        generation = "8" * 32 if placement == "generation" else target["generation"]
        peer.execution_envelope["editor_target"] = {"instance": INSTANCE, "generation": generation}
    result = run(compile_args(route != "raw"), int(peer.failed))
    data = json.loads(result.stdout)["data"]
    assert data["compilation_goal_satisfied"] is (placement == "matching")
    assert data["compilation"]["outcome"] == ("success" if placement == "matching" else "unknown")
    assert foreign not in result.stdout
    if peer.failed:
        assert data["lookup"] == LOOKUP
        assert data["follow_up"]["next_call"]["arguments"]["unity_instance"] == INSTANCE
    assert len(peer.requests) == (1 if route == "raw" else 2)


@pytest.mark.parametrize("route", ["raw", "unknown", "completed", "replay"])
@pytest.mark.parametrize(
    "case", ["success", "failed", "other", "missing_id", "missing", "unsupported", "wrong_target"]
)
def test_only_the_requested_cycle_can_satisfy_the_goal(invoke, route, case):
    peer, run = invoke
    matches = case in ("success", "failed")
    peer.failed = route == "unknown"
    if peer.failed:
        peer.receipt_updates["status"] = "unknown"
    if route == "replay":
        peer.receipt_updates["replayed"] = True
    job = native_job(
        OTHER_ID if case == "other" else COMPILE_ID, "failed" if case == "failed" else "success"
    )
    if case == "missing_id":
        job.pop("compile_id")
    if case == "unsupported":
        job["schema_version"] = "unity-mcp/compile_job@2"
    data = {
        "compilation_goal_satisfied": not matches,
        "source_revision_confirmed": True,
        "readiness": "ready",
        "follow_up": {"next_call": {"arguments": {"compile_id": OTHER_ID}}},
    }
    if case != "missing":
        data["compilation"] = job
    if case == "wrong_target":
        data["unity_instance"] = "Other@" + "d" * 16
    peer.result_updates["data"] = data
    result = run(compile_args(route != "raw"), int(peer.failed))
    assert len(peer.requests) == (1 if route == "raw" else 2)
    actual = json.loads(result.stdout)["data"]
    assert actual["compilation_goal_satisfied"] is matches
    assert actual["readiness"] == "ready" and actual["source_revision_confirmed"] is False
    assert actual["compilation"]["compile_id"] == COMPILE_ID
    assert actual["compilation"]["outcome"] == (case if matches else "unknown")
    assert OTHER_ID not in result.stdout
    if peer.failed:
        assert actual["lookup"] == LOOKUP
        if not matches:
            assert actual["follow_up"]["next_call"]["arguments"]["compile_id"] == COMPILE_ID
