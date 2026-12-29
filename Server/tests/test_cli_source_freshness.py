"""Existing native CLI test starts must carry current-source admission evidence."""

import json
from types import SimpleNamespace
from unittest.mock import AsyncMock
import time

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from cli.utils.config import CLIConfig
from cli.utils.connection import UnityCommandError
from tests.test_source_freshness_contracts import current
from tests.timing import watchdog_timeout


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize("failure", ["socket", "queue", "disconnect", "other_command"])
async def test_cli_timeout_keeps_only_the_last_observed_compile(monkeypatch, guarded, failure):
    pending = {**current(), "status": "pending", "reason": "compilation_pending"}
    commands = []

    def respond(request):
        commands.append(json.loads(request.content)["type"])
        if len(commands) == 1:
            return httpx.Response(200, json={"success": True, "source_freshness": pending})
        if failure == "socket":
            raise httpx.ReadTimeout("expired", request=request)
        if failure == "disconnect":
            raise httpx.ReadError("disconnected", request=request)
        detail = {"reason": "command_deadline_exceeded", "dispatch": "not_dispatched"}
        if failure == "other_command":
            detail["command"] = "another_command"
        return httpx.Response(200, json={"success": False, "data": detail})

    monkeypatch.setattr(connection, "_auth_headers", lambda _cfg: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _cfg: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    config = CLIConfig(
        unity_instance="Fixture@" + "a" * 16, expected_project_root="/Owned" if guarded else None
    )
    with pytest.raises(UnityCommandError) as error:
        await connection.send_command("run_tests", {"mode": "EditMode"}, config)
    observed = error.value.response["data"]["source_freshness"]
    assert commands == ["get_compile_job"] * 2
    assert observed.get("requested_compile_id") is None and observed.get("source_token") is None
    if failure in {"socket", "queue"}:
        assert observed["reason"] == "observation_deadline"
        assert observed["last_observed_reason"] == pending["reason"]
        assert observed["compile_id"] == pending["compile_id"]
    else:
        assert observed["reason"] == "observation_unavailable"
        assert observed.get("compile_id") is None


@pytest.fixture
def admission_clock(monkeypatch):
    from cli.utils import source_freshness
    from services import source_freshness as observer

    # Use an exact origin for both readers of the same absolute deadline.
    clock = SimpleNamespace(now=1.0)
    clock.monotonic = lambda: clock.now
    monkeypatch.setattr(source_freshness, "monotonic", clock.monotonic)
    monkeypatch.setattr(observer, "time", clock)
    return clock


@pytest.mark.asyncio
@pytest.mark.parametrize("timeout", [300, 600, 90000])
async def test_start_shares_the_configured_deadline_with_source_admission(
    monkeypatch, admission_clock, timeout
):
    from cli.utils import source_freshness

    reads = []
    prepare = source_freshness.prepare_test_start

    async def delayed_handoff(*args, **kwargs):
        result = await prepare(*args, **kwargs)
        # Expire the short budget after valid evidence, before the start request.
        admission_clock.now += 301
        return result

    monkeypatch.setattr(source_freshness, "prepare_test_start", delayed_handoff)

    def respond(request):
        command = json.loads(request.content)["type"]
        reads.append((command, request.extensions["timeout"]["read"]))
        if command == "get_compile_job":
            return httpx.Response(200, json={"success": True, "source_freshness": current()})
        return httpx.Response(200, json={"success": True, "data": {"job_id": "test"}})

    monkeypatch.setattr(connection, "_auth_headers", lambda _cfg: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _cfg: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    config = CLIConfig(unity_instance="Fixture@" + "a" * 16, timeout=timeout)
    if timeout == 300:
        with pytest.raises(connection.UnityCommandError, match="No tests were started") as error:
            await connection.send_command("run_tests", {"mode": "EditMode"}, config)
        assert error.value.response["code"] == "test_admission_deadline"
        assert [name for name, _ in reads] == ["get_compile_job"]
    else:
        result = await connection.send_command("run_tests", {"mode": "EditMode"}, config)
        assert result["success"]
        assert [name for name, _ in reads] == ["get_compile_job", "run_tests"]
        assert reads[1][1] == min(timeout, 86400) - 301
    assert reads[0][1] == min(timeout, 86400)


@pytest.mark.asyncio
async def test_cli_start_imports_compiles_and_keeps_exact_target_and_project_guard():
    from cli.utils.source_freshness import prepare_test_start

    config = CLIConfig(unity_instance="Fixture@" + "a" * 16, expected_project_root="/Owned")
    stale = {"success": True, "source_freshness": {**current(), "status": "changed"}}
    send = AsyncMock(
        side_effect=[
            stale,
            {"success": True},
            stale,
            {"success": True},
            {"success": True, "source_freshness": current()},
        ]
    )
    inventory = AsyncMock()
    params, selected = await prepare_test_start(
        {"mode": "EditMode"},
        config,
        deadline=time.monotonic() + watchdog_timeout(),
        send=send,
        inventory=inventory,
    )
    assert params["source_token"] == current()["source_token"]
    assert params["require_source_freshness"] is True
    assert selected is config
    inventory.assert_not_awaited()
    assert [c.args[0] for c in send.await_args_list] == [
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
    ]
    assert all(c.args[2].expected_project_root == "/Owned" for c in send.await_args_list)
    assert all(c.args[2].unity_instance == config.unity_instance for c in send.await_args_list)


@pytest.mark.asyncio
@pytest.mark.parametrize("case", ["current", "changed", "namesake", "deadline", "unavailable"])
async def test_bare_hash_import_binding_is_lazy_and_shares_the_deadline(admission_clock, case):
    from cli.utils import source_freshness

    digest = "a" * 16
    config = CLIConfig(unity_instance=digest)
    changed = {"success": True, "source_freshness": {**current(), "status": "changed"}}
    proof = {"success": True, "source_freshness": current()}
    send = AsyncMock(
        side_effect=[proof] if case == "current" else [changed, {"success": True}, proof]
    )

    async def discover(_):
        assert send.await_count == 1
        if case == "unavailable":
            raise connection.InventoryError("instance_discovery_failed")
        admission_clock.now += 11 if case == "deadline" else 2
        rows = [{"project": digest, "hash": "b" * 16}]
        if case != "namesake":
            rows.append({"project": "Game", "hash": digest})
        return {"instances": rows}

    inventory = AsyncMock(side_effect=discover)
    start = source_freshness.prepare_test_start(
        {}, config, deadline=admission_clock.now + 10, send=send, inventory=inventory
    )
    if case in {"current", "changed"}:
        _, selected = await start
        if case == "current":
            inventory.assert_not_awaited()
            assert selected is config and send.await_count == 1
        else:
            assert selected.unity_instance == "Game@" + digest
            assert send.await_count == 3
            for call in send.await_args_list[1:]:
                assert call.args[2] is selected and call.kwargs["timeout"] == 8.0
    else:
        with pytest.raises(UnityCommandError) as caught:
            await start
        assert (
            caught.value.response["data"]["source_freshness"]["reason"] == "refresh_not_dispatched"
        )
        assert send.await_count == 1
    assert send.await_args_list[0].kwargs["timeout"] == 10.0
    assert config.unity_instance == digest


@pytest.mark.asyncio
async def test_cli_auto_target_is_frozen_before_source_observation():
    from cli.utils.source_freshness import prepare_test_start

    inventory = AsyncMock(
        return_value={"target_ready": True, "instances": [{"project": "Fixture", "hash": "a" * 16}]}
    )
    send = AsyncMock(return_value={"success": True, "source_freshness": current()})
    _, selected = await prepare_test_start(
        {},
        CLIConfig(),
        deadline=time.monotonic() + watchdog_timeout(),
        send=send,
        inventory=inventory,
    )
    assert selected.unity_instance == "Fixture@" + "a" * 16
    assert send.await_args.args[2] is selected


@pytest.mark.asyncio
async def test_cli_target_deadline_is_a_structured_refusal_before_dispatch():
    from cli.utils.source_freshness import prepare_test_start

    send = AsyncMock()
    with pytest.raises(UnityCommandError) as error:
        await prepare_test_start(
            {},
            CLIConfig(),
            deadline=time.monotonic() + watchdog_timeout(),
            send=send,
            inventory=AsyncMock(side_effect=TimeoutError()),
        )
    assert error.value.response["code"] == "editor_selection_unavailable"
    send.assert_not_awaited()


@pytest.mark.asyncio
async def test_cli_ambiguous_target_and_uncertain_refresh_never_start_tests():
    from cli.utils.source_freshness import prepare_test_start

    inventory = AsyncMock(
        return_value={
            "instances": [{"project": "A", "hash": "a" * 16}, {"project": "B", "hash": "b" * 16}]
        }
    )
    send = AsyncMock()
    with pytest.raises(UnityCommandError):
        await prepare_test_start(
            {},
            CLIConfig(),
            deadline=time.monotonic() + watchdog_timeout(),
            send=send,
            inventory=inventory,
        )
    send.assert_not_awaited()
    send.side_effect = [
        {"success": True, "source_freshness": {**current(), "status": "changed"}},
        TimeoutError(),
    ]
    with pytest.raises(UnityCommandError) as error:
        await prepare_test_start(
            {},
            CLIConfig(unity_instance="A@" + "a" * 16),
            deadline=time.monotonic() + watchdog_timeout(),
            send=send,
            inventory=inventory,
        )
    assert error.value.response["data"]["source_freshness"]["reason"] == "refresh_outcome_unknown"
    assert send.await_count == 2


@pytest.mark.parametrize(
    "params,command",
    [
        ({"testNames": []}, ["raw", "RUN_TESTS"]),
        (
            {"group_names": "[]", "source_token": "b" * 64, "clear_stuck": "false"},
            ["raw", "run_tests"],
        ),
        (
            {"categoryNames": [], "source_token": "b" * 64},
            [
                "receipt",
                "execute",
                "--store-id",
                "c" * 32,
                "--idempotency-key",
                "fixture-test-selector",
                "run_tests",
            ],
        ),
    ],
)
def test_invalid_cli_test_selectors_stop_before_any_server_request(monkeypatch, params, command):
    requests = []

    def handler(request):
        requests.append(request)
        return httpx.Response(200, json={"success": True, "source_freshness": current()})

    monkeypatch.setattr(connection, "_auth_headers", lambda _cfg: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _cfg: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )

    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "--no-project-context",
            "--instance",
            "a" * 16,
            *command,
            json.dumps(params),
        ],
    )

    assert requests == []
    assert result.exit_code == 1, result.output
    result_body = json.loads(result.output)
    assert result_body["success"] is False
    assert result_body["code"] == "invalid_test_selector"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "selectors,starts_job",
    [
        ({}, True),
        ({"testNames": ["Suite.Test"], "group_names": None}, True),
        ({"clear_stuck": "TrUe", "testNames": []}, False),
    ],
)
async def test_native_cli_observes_source_only_for_test_start(monkeypatch, selectors, starts_job):

    commands = []

    def handler(request):
        payload = json.loads(request.content)
        commands.append(payload)
        assert request.url.path == "/api/context-command"
        assert payload["expected_project"] == {"root": "/Owned"}
        if payload["type"] == "get_compile_job":
            return httpx.Response(200, json={"success": True, "source_freshness": current()})
        assert payload["type"] == "run_tests"
        if starts_job:
            assert payload["params"]["source_token"] == current()["source_token"]
        else:
            assert "source_token" not in payload["params"]
        assert all(
            key in payload["params"] and payload["params"][key] == value
            for key, value in selectors.items()
        )
        return httpx.Response(200, json={"success": True, "data": {"job_id": "test"}})

    monkeypatch.setattr(connection, "_auth_headers", lambda _cfg: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _cfg: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )
    result = await connection.send_command(
        "run_tests",
        {"mode": "EditMode", **selectors},
        CLIConfig(unity_instance="Fixture@" + "a" * 16, expected_project_root="/Owned"),
    )
    assert result["success"]
    expected = ["get_compile_job", "run_tests"] if starts_job else ["run_tests"]
    assert [command["type"] for command in commands] == expected


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "probe",
    [
        {"status": "error", "result": {"success": True, "data": {}}},
        {"status": "success", "result": {"error": "probe refused", "data": {}}},
        {"status": "success", "result": {"success": False, "status": "success", "data": {}}},
    ],
)
async def test_http_client_refuses_contradictory_native_probe_before_start(monkeypatch, probe):
    commands = []

    def handler(request):
        commands.append(json.loads(request.content)["type"])
        return httpx.Response(200, json=probe)

    monkeypatch.setattr(connection, "_auth_headers", lambda _cfg: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )
    with pytest.raises(UnityCommandError) as error:
        await connection.send_command(
            "run_tests", {"source_token": "b" * 64}, CLIConfig(unity_instance="a" * 16)
        )
    assert error.value.response["data"]["test_job_created"] is False
    assert commands == ["get_compile_job"]


@pytest.mark.asyncio
async def test_ordinary_compile_read_preserves_native_pending(monkeypatch):
    pending = {"success": True, "_mcp_status": "pending", "data": {"state": "running"}}

    def handler(_request):
        return httpx.Response(200, json={"status": "success", "result": pending})

    monkeypatch.setattr(connection, "_auth_headers", lambda _cfg: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )
    assert (
        await connection.send_command(
            "get_compile_job", {"observe_source": True}, CLIConfig(unity_instance="a" * 16)
        )
        == pending
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize(
    "failure", ["read", "write", "encoding", "body", "nesting", "digits", "nested_error", "array"]
)
async def test_explicit_source_token_survives_lost_http_response(monkeypatch, guarded, failure):
    sent = []

    def handler(request):
        payload = json.loads(request.content)
        assert request.url.path == ("/api/context-command" if guarded else "/api/command")
        if payload["type"] == "get_compile_job":
            assert payload["params"]["observe_source"] is False
            return httpx.Response(
                200,
                json={
                    "success": True,
                    "source_freshness": {"test_job_identity": True, "session_id": "owned"},
                },
            )
        assert payload["type"] == "run_tests" and payload["params"]["source_token"] == "b" * 64
        mode = payload["params"]["mode"]
        assert mode["job_session"] == "owned"
        sent.append(mode["job_id"])
        if failure == "array":
            return httpx.Response(200, json=[])
        if failure in ("nesting", "nested_error"):
            return httpx.Response(
                200 if failure == "nesting" else 503, content=b"[" * 1800 + b"]" * 1800
            )
        if failure == "digits":
            return httpx.Response(200, content=b"9" * 5000)
        if failure == "encoding":
            return httpx.Response(200, content=b"\xff")
        if failure == "body":
            return httpx.Response(200, headers={"Content-Encoding": "gzip"}, content=b"invalid")
        if failure == "write":
            raise httpx.WriteError("outcome unknown")
        raise httpx.ReadError("reply lost")

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )
    with pytest.raises(UnityCommandError) as error:
        await connection.send_command(
            "run_tests",
            {"source_token": "b" * 64},
            CLIConfig(unity_instance="a" * 16, expected_project_root="/Owned" if guarded else None),
        )
    assert len(sent) == 1 and error.value.response["data"]["next_read"]["job_id"] == sent[0]


@pytest.mark.asyncio
async def test_receipted_native_timeout_retains_server_owned_job_and_original_fingerprint(
    monkeypatch,
):
    from services.execution_receipt_identity import ReceiptOptions

    request_params = {"source_token": "b" * 64}
    recovery = {
        "reason": "outcome_unknown",
        "command": "run_tests",
        "job_id": "owned",
        "ownership": "requested",
        "next_read": {"tool": "get_test_job", "job_id": "owned"},
    }
    receipt = {"receipt_id": "f" * 32}

    def handler(request):
        payload = json.loads(request.content)
        assert (
            payload["params"] == request_params
            and payload["execution"]["idempotency_key"] == "owned-receipt-case"
        )
        return httpx.Response(
            200, json={"success": False, "data": recovery, "execution_receipt": receipt}
        )

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )
    result = await connection.send_command(
        "run_tests",
        request_params,
        CLIConfig(unity_instance="a" * 16),
        execution=ReceiptOptions("c" * 32, "a" * 16, "owned-receipt-case"),
    )
    assert result["data"] == recovery and result["execution_receipt"] == receipt


@pytest.mark.parametrize(
    "bad",
    [
        {},
        {"success": False},
        {"status": "error", "result": {"success": True, "data": {}}},
        {"success": True, "_mcp_status": [], "data": {}},
        {"success": True, "source_freshness": {"status": ["bad"]}},
        {"success": True, "source_freshness": {"test_job_identity": True, "session_id": ""}},
    ],
)
@pytest.mark.asyncio
async def test_explicit_source_needs_an_observed_identity_capability(bad):
    from unittest.mock import AsyncMock
    from services.test_selectors import TestCapabilityUnavailable, bind_supported_test_start

    dispatch = AsyncMock(return_value=bad)
    with pytest.raises(TestCapabilityUnavailable):
        await bind_supported_test_start({"mode": "EditMode", "source_token": "a" * 64}, dispatch)
    assert dispatch.await_count == 1


@pytest.mark.parametrize(
    "reply",
    [
        {},
        {"success": True, "data": {}},
        {
            "success": False,
            "data": {
                "phase": "result_delivery",
                "dispatch": "dispatched",
                "outcome": "unknown",
                "command_id": "cmd",
            },
        },
    ],
)
def test_lost_test_start_keeps_its_exact_job_and_project(reply):
    from services.test_selectors import project_test_start

    data = project_test_start(reply, "1" * 32, "project")["data"]
    assert (
        data["job_id"] == data["next_read"]["job_id"] == "1" * 32
        and data["unity_instance"] == "project"
    )
    if reply.get("success") is False:
        assert data["command_id"] == "cmd" and data["dispatch"] == "dispatched"


def test_legacy_test_start_requires_native_job_evidence():
    from services.test_selectors import project_test_start

    refused = project_test_start({"success": True, "data": {}}, None, "original")
    assert refused["success"] is False and refused["data"] == {
        "ownership": "unavailable",
        "unity_instance": "original",
    }
    ack = {"success": True, "data": {"job_id": "native-id"}}
    assert project_test_start(ack, None, "original") is ack


@pytest.mark.asyncio
@pytest.mark.parametrize("matching", [True, False])
async def test_legacy_compile_ledger_is_bound_to_the_probe(matching):
    from services.test_selectors import bind_supported_test_start, TestCapabilityUnavailable

    async def dispatch(command, params):
        assert command == "get_compile_job"
        return {
            "success": True,
            "data": {
                "schema_version": "unity-mcp/compile_job@1",
                "compile_id": params["compile_id"] if matching else "other",
                "state": "finished",
                "outcome": "unknown",
                "reason": "result_unavailable",
            },
        }

    params = {"mode": "EditMode"}
    if matching:
        assert await bind_supported_test_start(params, dispatch) is params
    else:
        with pytest.raises(TestCapabilityUnavailable):
            await bind_supported_test_start(params, dispatch)


@pytest.mark.asyncio
@pytest.mark.parametrize("case", ["refused", "no_editor", "lost"])
async def test_clean_compile_refusal_does_not_publish_an_unissued_id(case):
    from cli.utils.source_freshness import prepare_test_start
    from models.connection_diagnosis import no_unity_instances_response

    refused = case != "lost"

    stale = {"success": True, "source_freshness": {**current(), "status": "changed"}}
    error = UnityCommandError(
        {
            "success": False,
            "data": {"reason": "command_not_dispatched" if refused else "outcome_unknown"},
        }
    )
    if case == "no_editor":
        error = UnityCommandError(no_unity_instances_response())
    send = AsyncMock(side_effect=[stale, {"success": True}, stale, error])
    with pytest.raises(UnityCommandError) as caught:
        await prepare_test_start(
            {"mode": "EditMode"},
            CLIConfig(unity_instance="Fixture@" + "a" * 16),
            deadline=time.monotonic() + watchdog_timeout(),
            send=send,
            inventory=AsyncMock(),
        )
    assert send.await_count == 4
    evidence = caught.value.response["data"]["source_freshness"]
    assert evidence["reason"] == (
        "refresh_not_dispatched" if refused else "refresh_outcome_unknown"
    )
    assert evidence.get("compile_id") == (
        None if refused else send.await_args.args[1]["compile_id"]
    )


@pytest.mark.asyncio
async def test_cli_source_gate_losing_credentials_before_compile_has_no_issued_id(monkeypatch):
    commands = []

    def handler(request):
        command = json.loads(request.content)["type"]
        commands.append(command)
        if command == "get_compile_job":
            return httpx.Response(
                200, json={"success": True, "source_freshness": {**current(), "status": "changed"}}
            )
        return httpx.Response(200, json={"success": True})

    monkeypatch.setattr(
        connection, "read_local_auth_token", lambda *_: "fixture" if len(commands) < 3 else None
    )
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )
    with pytest.raises(UnityCommandError) as caught:
        await connection.send_command(
            "run_tests",
            {"mode": "EditMode"},
            CLIConfig(unity_instance="Fixture@" + "a" * 16, expected_project_root="/Owned"),
        )
    assert commands == ["get_compile_job", "refresh_unity", "get_compile_job"]
    evidence = caught.value.response["data"]["source_freshness"]
    assert evidence["reason"] == "refresh_not_dispatched"
    assert evidence.get("compile_id") is None and evidence.get("requested_compile_id") is None
