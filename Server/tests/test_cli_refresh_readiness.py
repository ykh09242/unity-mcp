"""Refresh CLI contracts through Click and the actual HTTP command boundary."""

import importlib
import json
import os
from pathlib import Path
import subprocess
import sys
from unittest.mock import Mock

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from models.connection_diagnosis import no_unity_instances_response


@pytest.fixture
def refresh_cli(monkeypatch):
    editor = importlib.import_module("cli.commands.editor")
    state = importlib.import_module("services.resources.editor_state")
    now = [0.0]
    monkeypatch.setattr(
        editor,
        "time",
        Mock(
            monotonic=lambda: now[0],
            sleep=lambda delay: now.__setitem__(0, now[0] + delay),
        ),
    )
    monkeypatch.setattr(state, "_now_unix_ms", lambda: 100000 + int(now[0] * 1000))
    monkeypatch.setattr("cli.utils.source_freshness.monotonic", lambda: now[0])
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    client_type = httpx.AsyncClient
    requests = []

    def invoke(
        handler, args=(), timeout=30, output_format="json", selector="Fixture@0123456789abcdef"
    ):
        def respond(request):
            payload = json.loads(request.content)
            assert request.url.path == (
                "/api/context-command" if "expected_project" in payload else "/api/command"
            )
            if payload["type"] == "refresh_unity":
                assert payload.get("unity_instance") == selector
            else:
                assert payload["unity_instance"] == TARGET["instance"]
                if payload["type"] == "get_editor_state":
                    assert payload["params"]["expected_editor_generation"] == TARGET["generation"]
            requests.append((payload, request.extensions["timeout"]["read"]))
            return handler(payload)

        monkeypatch.setattr(
            connection.httpx,
            "AsyncClient",
            lambda **_options: client_type(
                transport=httpx.MockTransport(respond),
            ),
        )
        return CliRunner().invoke(
            cli,
            [
                *(["--instance", selector] if selector is not None else []),
                "--format",
                output_format,
                "--timeout",
                str(timeout),
                "editor",
                "refresh",
                *args,
            ],
        )

    return invoke, requests, now


TARGET = {"instance": "Fixture@0123456789abcdef", "generation": "ab" * 16}


def ready_state(*, playing=False, compiling=False, reloading=False, importing=False):
    return {
        "success": True,
        "data": {
            "schema_version": "unity-mcp/editor_state@2",
            "editor_target": TARGET,
            "observed_at_unix_ms": 100000,
            "sequence": 1,
            "editor": {"play_mode": {"is_playing": playing}},
            "compilation": {"is_compiling": compiling, "is_domain_reload_pending": reloading},
            "tests": {"is_running": False},
            "assets": {"refresh": {"is_refresh_in_progress": importing}},
        },
    }


ACKNOWLEDGED = {
    "success": True,
    "message": "Refresh requested.",
    "data": {
        "editor_target": TARGET,
        "refresh_triggered": True,
        "compile_requested": False,
        "resulting_state": "idle",
    },
}


@pytest.mark.parametrize("selector", [None, "Fixture", TARGET["instance"]])
@pytest.mark.parametrize(
    "replacement",
    [
        None,
        {**TARGET, "instance": "Fixture@0123456789abcdee"},
        {**TARGET, "generation": "cd" * 16},
    ],
)
def test_replacement_or_unwitnessed_ready_state_cannot_finish_refresh(
    refresh_cli, selector, replacement
):
    invoke, requests, _ = refresh_cli
    state = ready_state()
    state["data"]["editor_target"] = replacement
    result = invoke(
        lambda payload: httpx.Response(
            200, json=ACKNOWLEDGED if payload["type"] == "refresh_unity" else state
        ),
        selector=selector,
    )
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout)["error"] == "refresh_editor_identity_unverified"
    assert [payload["type"] for payload, _ in requests] == ["refresh_unity", "get_editor_state"]


def test_legacy_refresh_ack_is_retained_without_polling_an_unbound_target(refresh_cli):
    invoke, requests, _ = refresh_cli
    ack = {"success": True, "data": {"refresh_triggered": True}}
    result = invoke(lambda _: httpx.Response(200, json=ack), selector=None)
    assert result.exit_code == 1 and len(requests) == 1
    document = json.loads(result.stdout)
    assert document["error"] == "refresh_editor_identity_unverified"
    assert document["data"]["refresh_response"] == ack


def test_guarded_refresh_keeps_the_root_and_exact_hash_across_reload(monkeypatch):
    editor = importlib.import_module("cli.commands.editor")
    selector = TARGET["instance"].split("@")[1].upper()
    config = connection.CLIConfig(
        unity_instance=selector, expected_project_root="C:/Fixture", format="json"
    )
    calls = []

    def respond(request):
        assert request.url.path == "/api/context-command"
        payload = json.loads(request.content)
        assert payload["expected_project"] == {"root": "C:/Fixture"}
        assert payload["unity_instance"] == selector
        calls.append(payload["type"])
        if payload["type"] == "refresh_unity":
            return httpx.Response(200, json=ACKNOWLEDGED)
        assert payload["params"]["expected_editor_generation"] == TARGET["generation"]
        if len(calls) == 2:
            return httpx.Response(
                200,
                json={
                    "success": False,
                    "hint": "select_instance",
                    "data": {
                        "dispatch": "not_dispatched",
                        "reason": "project_context_target_unavailable",
                    },
                },
            )
        return httpx.Response(200, json=ready_state())

    monkeypatch.setattr(editor, "get_config", lambda: config)
    monkeypatch.setattr(connection, "_auth_headers", lambda cfg: {})
    client = httpx.AsyncClient
    monkeypatch.setattr(
        connection, "_http_client", lambda cfg: client(transport=httpx.MockTransport(respond))
    )
    monkeypatch.setattr("services.resources.editor_state._now_unix_ms", lambda: 100000)
    result = CliRunner().invoke(cli, ["--format", "json", "editor", "refresh"])
    assert result.exit_code == 0, result.output
    assert calls == ["refresh_unity", "get_editor_state", "get_editor_state"]


@pytest.mark.parametrize("restart_required", [False, True])
def test_refresh_native_recovery_is_reported_without_waiting_to_deadline(
    refresh_cli, restart_required
):
    invoke, requests, now = refresh_cli
    blocked = ready_state()
    blocked["data"]["native_coordination"] = {
        "blocked": True,
        "reason": "recovery_required",
        "retryable": False,
    }
    if restart_required:
        blocked["data"]["native_coordination"]["recovery"] = {
            "source": "compile",
            "phase": "started",
            "reason": "pipeline_identity_missing",
            "mode": "restart_required",
            "message": "Native pipeline identity was lost.",
        }

    def handler(payload):
        return httpx.Response(
            200, json=ACKNOWLEDGED if payload["type"] == "refresh_unity" else blocked
        )

    result = invoke(handler)
    assert result.exit_code == 1, result.output
    response = json.loads(result.stdout)
    assert response["error"] == "recovery_required"
    assert response["data"]["timeout"] is False
    assert response["data"]["retryable"] is False
    assert response["data"]["refresh_response"] == ACKNOWLEDGED
    assert response["data"]["recovery_action"] == (
        "inspect_native_work_then_restart_editor" if restart_required else "inspect_native_work"
    )
    native = response["data"]["native_coordination"]
    assert native["reason"] == "recovery_required"
    if restart_required:
        assert native["recovery"] == blocked["data"]["native_coordination"]["recovery"]
    assert len(requests) == 2
    assert now[0] == 0


def test_refresh_stable_play_polls_canonical_state_without_native_wait(refresh_cli):
    invoke, requests, _ = refresh_cli

    def handler(payload):
        if payload["type"] == "refresh_unity":
            assert payload["params"]["wait_for_ready"] is False
            assert payload["params"]["compile"] == "none"
            return httpx.Response(200, json=ACKNOWLEDGED)
        assert payload["type"] == "get_editor_state"
        return httpx.Response(200, json=ready_state(playing=True))

    result = invoke(handler)
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == ACKNOWLEDGED
    assert [payload["type"] for payload, _ in requests] == ["refresh_unity", "get_editor_state"]


def test_refresh_compile_preserves_native_start_barrier_and_waits_afterward(refresh_cli):
    invoke, requests, _ = refresh_cli
    states = iter([ready_state(compiling=True), ready_state(reloading=True), ready_state()])

    def handler(payload):
        if payload["type"] == "refresh_unity":
            assert payload["params"]["compile"] == "request"
            assert payload["params"]["wait_for_ready"] is True
            return httpx.Response(200, json=ACKNOWLEDGED)
        return httpx.Response(200, json=next(states))

    result = invoke(handler, ["--compile"])
    assert result.exit_code == 0, result.output
    assert sum(payload["type"] == "refresh_unity" for payload, _ in requests) == 1
    assert len(requests) == 4


def test_refresh_readiness_survives_reload_read_failures_without_replaying_refresh(refresh_cli):
    invoke, requests, _ = refresh_cli
    states = iter(
        [
            httpx.Response(503, json=no_unity_instances_response()),
            httpx.Response(
                404,
                json={
                    "success": False,
                    "error": "Unity instance not found",
                    "data": {
                        "dispatch": "not_dispatched",
                        "available_instances": ["Fixture@0123456789abcdee"],
                    },
                },
            ),
            httpx.Response(
                200,
                json={
                    "success": False,
                    "error": "Editor is reloading",
                    "hint": "retry",
                    "data": {"reason": "reloading"},
                },
            ),
            httpx.Response(200, json=ready_state()),
        ]
    )

    def handler(payload):
        return (
            httpx.Response(200, json=ACKNOWLEDGED)
            if payload["type"] == "refresh_unity"
            else next(states)
        )

    result = invoke(handler)
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == ACKNOWLEDGED
    assert [payload["type"] for payload, _ in requests].count("refresh_unity") == 1
    assert len(requests) == 5


@pytest.mark.parametrize("compile", [False, True])
def test_refresh_no_wait_dispatches_once_and_never_polls(refresh_cli, compile):
    invoke, requests, _ = refresh_cli

    def handler(payload):
        assert payload["type"] == "refresh_unity"
        assert payload["params"]["wait_for_ready"] is False
        return httpx.Response(200, json=ACKNOWLEDGED)

    result = invoke(handler, ["--no-wait", *(["--compile"] if compile else [])])
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout) == ACKNOWLEDGED
    assert len(requests) == 1


def test_refresh_definitive_rejection_is_preserved_without_polling(refresh_cli):
    invoke, requests, _ = refresh_cli
    rejected = {
        "success": False,
        "error": "Compilation is unavailable",
        "data": {"reason": "unsupported"},
    }
    result = invoke(lambda payload: httpx.Response(200, json=rejected), ["--compile"])
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout) == rejected
    assert len(requests) == 1


def test_refresh_lost_response_does_not_synthesize_success_or_replay(refresh_cli):
    invoke, requests, _ = refresh_cli
    lost = {"success": False, "error": "Unity plugin disconnected while awaiting command_result"}
    result = invoke(lambda payload: httpx.Response(200, json=lost))
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout) == lost
    assert len(requests) == 1


def test_refresh_deadline_covers_dispatch_and_polls_and_rejects_late_ready(refresh_cli):
    invoke, requests, now = refresh_cli

    def handler(payload):
        if payload["type"] == "refresh_unity":
            now[0] += 0.4
            return httpx.Response(200, json=ACKNOWLEDGED)
        now[0] += 0.3
        return httpx.Response(200, json=ready_state(compiling=len(requests) == 2))

    result = invoke(handler, timeout=1)
    assert result.exit_code == 1, result.output
    response = json.loads(result.stdout)
    assert response["success"] is False
    assert response["error"] == "refresh_timeout_waiting_for_ready"
    assert response["data"]["refresh_response"] == ACKNOWLEDGED
    assert requests[0][1] == 1
    assert requests[1][1] == pytest.approx(0.6)
    assert 0 < requests[2][1] < 0.1
    assert len(requests) == 3


def test_refresh_readiness_definitive_rejection_is_not_retried(refresh_cli):
    invoke, requests, _ = refresh_cli
    rejected = {
        "success": False,
        "error": "Invalid editor state query",
        "data": {"reason": "invalid_params"},
    }

    def handler(payload):
        return httpx.Response(
            200, json=ACKNOWLEDGED if payload["type"] == "refresh_unity" else rejected
        )

    result = invoke(handler)
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout) == rejected
    assert len(requests) == 2


@pytest.mark.parametrize("output_format", ["json", "text"])
def test_refresh_readiness_authentication_error_is_not_retried(refresh_cli, output_format):
    invoke, requests, _ = refresh_cli

    def handler(payload):
        if payload["type"] == "refresh_unity":
            return httpx.Response(200, json=ACKNOWLEDGED)
        return httpx.Response(401, json={"error": "Unauthorized"})

    result = invoke(handler, output_format=output_format)
    assert result.exit_code == 1
    if output_format == "json":
        document = json.loads(result.stdout)
        assert document["success"] is False
        assert document["code"] == "connection_error"
        assert document["error"]
        assert result.stderr == ""
    else:
        assert "HTTP error from server: 401" in result.stderr
    assert len(requests) == 2
    assert [payload["type"] for payload, _ in requests] == ["refresh_unity", "get_editor_state"]


def test_canonical_advice_import_does_not_start_threads_or_connect(tmp_path):
    script = """
import socket
import sys
import threading
sys.path.insert(0, "src")
def forbidden(*args, **kwargs):
    raise AssertionError("Canonical advice import must not start runtime services")
socket.socket.connect = forbidden
threading.Thread.start = forbidden
from services.resources.editor_state import _enrich_advice_and_staleness
from services.registry import get_registered_resources
from services.state.external_changes_scanner import external_changes_scanner
assert not external_changes_scanner._states
assert any(resource["name"] == "editor_state" for resource in get_registered_resources())
assert _enrich_advice_and_staleness({})["advice"]["ready_for_tools"] is True
"""
    env = {**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "true"}
    for key in ("APPDATA", "XDG_DATA_HOME", "UNITY_MCP_LOG_DIR"):
        directory = tmp_path / key
        directory.mkdir()
        env[key] = str(directory)
    result = subprocess.run(
        [sys.executable, "-c", script],
        cwd=Path(__file__).resolve().parents[1],
        env=env,
        capture_output=True,
        text=True,
        timeout=30,
        check=False,
    )
    assert result.returncode == 0, result.stdout + result.stderr


@pytest.mark.parametrize("switch", ["background", "focus", "reload"])
@pytest.mark.parametrize(
    "outcome", ["success", "failed", "other_session", "lost", "late", "wrong_ack"]
)
def test_cli_refresh_observes_only_the_acknowledged_cycle(refresh_cli, switch, outcome):
    from tests.test_compile_job_contracts import native_job

    invoke, requests, now = refresh_cli
    issued = []

    def send(payload):
        if payload["type"] == "refresh_unity":
            issued.append(payload["params"]["compile_id"])
            job = native_job(issued[0], "unknown")
            job.update(state="running", finished_at_unix_ms=None, collection_complete=False)
            if outcome == "wrong_ack":
                job = native_job("c" * 32, "success")
            return httpx.Response(
                200,
                json={
                    **ACKNOWLEDGED,
                    "data": {
                        **ACKNOWLEDGED["data"],
                        "compile_requested": True,
                        "resulting_state": "compiling",
                        "compilation": job,
                    },
                },
            )
        if payload["type"] == "get_compile_job":
            assert payload["params"] == {"compile_id": issued[0]}
            if outcome == "late":
                now[0] += 40
            if outcome == "lost":
                return httpx.Response(503)
            job = native_job(issued[0], "failed" if outcome == "failed" else "success")
            if outcome == "other_session":
                job["session_id"] = "d" * 32
            return httpx.Response(200, json={"success": True, "data": job})
        state = ready_state(
            compiling=len(requests) == 2, reloading=switch == "reload" and len(requests) == 3
        )
        state["data"]["editor"]["is_focused"] = switch != "background" and len(requests) > 2
        state["data"]["observed_at_unix_ms"] = 100000 + int(now[0] * 1000)
        return httpx.Response(200, json=state)

    result = invoke(send, ["--compile"])
    assert result.exit_code == 0, (result.stdout, result.exception)
    data = json.loads(result.stdout)["data"]
    verified = outcome in ("success", "failed")
    assert data["compilation"]["outcome"] == (outcome if verified else "unknown")
    assert data["compilation_observation"] == ("same_job" if verified else "acknowledgement")
    assert data["resulting_state"] == "idle"
    if verified:
        assert data["compilation_goal_satisfied"] is True
    assert len(issued) == 1


@pytest.mark.parametrize("cause", ["timeout", "resume_target_changed", "preflight"])
def test_first_refresh_loss_retains_only_possibly_issued_id(refresh_cli, cause):
    invoke, requests, _ = refresh_cli

    def send(payload):
        if cause == "timeout":
            raise httpx.ReadTimeout("response lost")
        reason = "command_not_dispatched" if cause == "preflight" else "outcome_unknown"
        return httpx.Response(
            200,
            json={
                "success": False,
                "error": "disconnected",
                "data": {"reason": reason, "cause": cause},
            },
        )

    result = invoke(send, ["--compile"])
    assert result.exit_code == 1
    assert len(requests) == 1
    data = json.loads(result.stdout)["data"]
    if cause == "preflight":
        assert "follow_up" not in data
    else:
        assert data["compilation"]["outcome"] == "unknown"
        assert (
            data["follow_up"]["next_call"]["arguments"]["compile_id"]
            == requests[0][0]["params"]["compile_id"]
        )


@pytest.mark.parametrize("guarded", [False, True])
@pytest.mark.parametrize(
    "failure", ["refused", "lost", "unavailable", "connect", "pool", "connect_error", "write"]
)
def test_refresh_first_http_failure_keeps_dispatch_classification(
    refresh_cli, monkeypatch, guarded, failure
):
    from dataclasses import replace

    editor = importlib.import_module("cli.commands.editor")
    if guarded:
        config = editor.get_config
        monkeypatch.setattr(
            editor, "get_config", lambda: replace(config(), expected_project_root=str(Path.cwd()))
        )
    invoke, requests, _ = refresh_cli

    def send(payload):
        assert ("expected_project" in payload) == guarded
        errors = {
            "connect": httpx.ConnectTimeout,
            "pool": httpx.PoolTimeout,
            "connect_error": httpx.ConnectError,
            "write": httpx.WriteError,
            "lost": httpx.ReadError,
        }
        if failure in errors:
            raise errors[failure]("sensitive response")
        if failure == "refused":
            return httpx.Response(
                503,
                json={
                    "success": False,
                    "error": "sensitive response",
                    "data": {"dispatch": "not_dispatched", "reason": "command_not_dispatched"},
                },
            )
        return httpx.Response(502, text="sensitive response")

    result = invoke(send, ["--compile"])
    assert len(requests) == 1 and result.exit_code == 1, (result.output, result.exception)
    assert "sensitive response" not in result.output
    data = json.loads(result.stdout)["data"]
    if failure in {"refused", "connect", "pool", "connect_error"}:
        assert data["dispatch"] == "not_dispatched"
        assert "follow_up" not in data
    else:
        assert (
            data["follow_up"]["next_call"]["arguments"]["compile_id"]
            == requests[0][0]["params"]["compile_id"]
        )


def test_no_wait_checks_identity_without_sending_a_second_command(refresh_cli):
    from tests.test_compile_job_contracts import native_job

    invoke, requests, _ = refresh_cli
    result = invoke(
        lambda _payload: httpx.Response(
            200, json={"success": True, "data": {"compilation": native_job("e" * 32, "success")}}
        ),
        ["--compile", "--no-wait"],
    )
    assert result.exit_code == 0 and len(requests) == 1
    data = json.loads(result.stdout)["data"]
    assert data["compilation"]["reason"] == "job_identity_mismatch"
    assert data["compilation_goal_satisfied"] is False


@pytest.mark.parametrize("completed", [True, False])
def test_cli_result_loss_keeps_job_and_delivery_classification(refresh_cli, completed):
    from transport.command_resume import completed_delivery_error

    invoke, requests, _ = refresh_cli
    response = (
        completed_delivery_error("refresh_unity", "result_capacity")
        if completed
        else {
            "success": False,
            "error": "Result capacity exceeded",
            "data": {"reason": "result_capacity", "dispatch": "dispatched", "outcome": "unknown"},
        }
    )
    result = invoke(lambda _: httpx.Response(200, json=response), ["--compile"])
    assert result.exit_code == 1 and len(requests) == 1
    data = json.loads(result.stdout)["data"]
    assert data["reason"] == "result_capacity"
    assert (
        data["follow_up"]["next_call"]["arguments"]["compile_id"]
        == requests[0][0]["params"]["compile_id"]
    )


@pytest.mark.parametrize("matching", [True, False])
@pytest.mark.parametrize("wait", [True, False])
def test_cli_import_started_goal_and_same_session_history(refresh_cli, matching, wait):
    from tests.test_compile_job_contracts import native_job

    invoke, requests, _ = refresh_cli
    history = dict(
        session_id=("b" if matching else "c") * 32,
        generation=2,
        started_at_unix_ms=0,
        finished_at_unix_ms=1,
        assembly_count=1,
        warning_count=0,
    )

    def send(payload):
        if payload["type"] == "refresh_unity":
            job = native_job(payload["params"]["compile_id"], "unknown")
            job.update(
                state="running",
                attribution="unconfirmed",
                reason="compilation_in_progress",
                finished_at_unix_ms=None,
                collection_complete=False,
            )
            return httpx.Response(
                200,
                json={
                    **ACKNOWLEDGED,
                    "data": {
                        **ACKNOWLEDGED["data"],
                        "compilation": job,
                        "compile_requested": False,
                        "compile_started": True,
                        "compilation_trigger": "refresh",
                        "compilation_goal_satisfied": True,
                        "last_successful_compilation": history,
                    },
                },
            )
        if payload["type"] == "get_compile_job":
            return httpx.Response(
                200,
                json={
                    "success": True,
                    "data": native_job(payload["params"]["compile_id"], "failed"),
                },
            )
        return httpx.Response(200, json=ready_state())

    result = invoke(send, ["--compile"] if wait else ["--compile", "--no-wait"])
    assert result.exit_code == 0, (result.stdout, result.exception)
    data = json.loads(result.stdout)["data"]
    assert data["compilation_goal_satisfied"] is True
    assert data["compilation"]["state"] == ("finished" if wait else "running")
    assert (
        data["last_successful_compilation"]
        == data["compilation"]["last_successful_compilation"]
        == (history if matching else None)
    )
    if not wait:
        assert len(requests) == 1


@pytest.mark.parametrize(
    "elapsed, encoding",
    [(60, 0), (60, 1.25), (299.5, 0.5), (350, 0), (599.75, 0)],
)
def test_compile_follow_up_borrows_only_the_unused_refresh_time(
    refresh_cli, elapsed, encoding, monkeypatch
):
    from tests.test_compile_job_contracts import native_job

    invoke, requests, now = refresh_cli
    build = httpx.AsyncClient.build_request

    def encode(*args, **kwargs):
        request = build(*args, **kwargs)
        if (kwargs.get("json") or {}).get("type") == "get_compile_job":
            now[0] += encoding
        return request

    monkeypatch.setattr(httpx.AsyncClient, "build_request", encode)

    def send(payload):
        if payload["type"] == "refresh_unity":
            job = native_job(payload["params"]["compile_id"], "unknown")
            job.update(state="running", finished_at_unix_ms=None, collection_complete=False)
            return httpx.Response(
                200,
                json={"success": True, "data": {**ACKNOWLEDGED["data"], "compilation": job}},
            )
        if payload["type"] == "get_editor_state":
            now[0] = elapsed
            state = ready_state()
            state["data"]["observed_at_unix_ms"] += int(elapsed * 1000)
            return httpx.Response(200, json=state)
        job = native_job(payload["params"]["compile_id"], "success")
        return httpx.Response(200, json={"success": True, "data": job})

    result = invoke(send, ["--compile"], timeout=600)
    assert result.exit_code == 0, result.output
    payload, remaining = requests[-1]
    assert payload["type"] == "get_compile_job"
    assert remaining == 600 - elapsed - encoding
    assert payload["params"].get("timeout_seconds") == (remaining if remaining > 300 else None)


@pytest.mark.parametrize("operation", ["get_editor_state", "get_compile_job"])
@pytest.mark.parametrize("delay", [0.5, 1.0, 1.1])
@pytest.mark.parametrize("phase", ["headers", "handoff"])
def test_refresh_observations_charge_headers_to_the_remaining_time(
    refresh_cli, monkeypatch, operation, delay, phase
):
    from tests.test_compile_job_contracts import native_job

    invoke, requests, now = refresh_cli

    def headers(_config):
        if len(requests) == (1 if operation == "get_editor_state" else 2):
            now[0] += delay
        return {}

    def send(payload):
        if payload["type"] == "refresh_unity":
            now[0] = 4
            job = native_job(payload["params"]["compile_id"], "unknown")
            job.update(state="running", finished_at_unix_ms=None, collection_complete=False)
            return httpx.Response(
                200, json={"success": True, "data": {**ACKNOWLEDGED["data"], "compilation": job}}
            )
        if payload["type"] == "get_editor_state":
            state = ready_state()
            state["data"]["observed_at_unix_ms"] += int(now[0] * 1000)
            return httpx.Response(200, json=state)
        job = native_job(payload["params"]["compile_id"], "success")
        return httpx.Response(200, json={"success": True, "data": job})

    def paused(name, *args, **kwargs):
        if name == operation:
            now[0] += delay
        return connection.run_command(name, *args, **kwargs)

    if phase == "headers":
        monkeypatch.setattr(connection, "_auth_headers", headers)
    else:
        monkeypatch.setattr("cli.commands.editor.run_command", paused)
    result = invoke(send, ["--compile"], timeout=5)
    response = json.loads(result.stdout)
    sent = [timeout for payload, timeout in requests if payload["type"] == operation]
    assert [payload["type"] for payload, _ in requests].count("refresh_unity") == 1
    if delay < 1:
        assert sent == [1 - delay]
        assert result.exit_code == 0 and response["data"]["compilation_observation"] == "same_job"
    elif operation == "get_editor_state":
        assert not sent and len(requests) == 1
        assert result.exit_code == 1 and response["error"] == "refresh_timeout_waiting_for_ready"
        assert response["data"]["refresh_response"]["data"]["compilation"]["state"] == "running"
    else:
        assert not sent and result.exit_code == 0
        assert response["data"]["compilation_observation"] == "acknowledgement"
        assert response["data"]["compilation_observation_error"] == "observation_deadline"


@pytest.mark.parametrize("delay", [1.5, 2, 2.1])
def test_refresh_readiness_preserves_two_second_request_cap(refresh_cli, monkeypatch, delay):
    invoke, requests, now = refresh_cli

    def paused(name, *args, **kwargs):
        if name == "get_editor_state" and now[0] == 0:
            now[0] += delay
        return connection.run_command(name, *args, **kwargs)

    def send(payload):
        if payload["type"] == "refresh_unity":
            return httpx.Response(200, json=ACKNOWLEDGED)
        state = ready_state()
        state["data"]["observed_at_unix_ms"] += int(now[0] * 1000)
        return httpx.Response(200, json=state)

    monkeypatch.setattr("cli.commands.editor.run_command", paused)
    result = invoke(send, timeout=5)
    assert result.exit_code == 0, result.output
    assert [(payload["type"], timeout) for payload, timeout in requests] == [
        ("refresh_unity", 5),
        ("get_editor_state", pytest.approx(2 - delay if delay < 2 else 2)),
    ]
    assert now[0] == (delay if delay < 2 else delay + 0.25)


def test_missing_compile_identity_cannot_confirm_cli_goal(refresh_cli):
    invoke, requests, _ = refresh_cli
    result = invoke(
        lambda payload: httpx.Response(
            200, json={"success": True, "data": {"compilation_goal_satisfied": True}}
        ),
        ["--compile", "--no-wait"],
    )
    assert result.exit_code == 0
    assert json.loads(result.stdout)["data"]["compilation_goal_satisfied"] is False
    assert len(requests) == 1


@pytest.mark.parametrize("compile", [True, False])
@pytest.mark.parametrize("delay", [0, 4.5, 5, 5.1])
@pytest.mark.parametrize("stage", ["headers", "first", "second"])
def test_first_refresh_spends_preparation_budget(refresh_cli, monkeypatch, compile, delay, stage):
    invoke, requests, now = refresh_cli
    calls = []
    build = httpx.AsyncClient.build_request

    def delayed(client, *args, **kwargs):
        calls.append(1)
        if (len(calls), stage) in ((1, "first"), (2, "second")):
            now[0] += delay
        return build(client, *args, **kwargs)

    def headers(_):
        if stage == "headers":
            now[0] += delay
        return {}

    monkeypatch.setattr(httpx.AsyncClient, "build_request", delayed)
    monkeypatch.setattr(connection, "_auth_headers", headers)
    result = invoke(
        lambda _: httpx.Response(200, json={"success": False, "error": "fixture rejection"}),
        ["--compile"] if compile else [],
        timeout=5,
    )
    assert result.exit_code == 1, result.output
    if delay >= 5:
        assert not requests
        assert json.loads(result.stdout)["data"]["dispatch"] == "not_dispatched"
    else:
        assert len(requests) == 1
        payload, allowance = requests[0]
        assert payload["type"] == "refresh_unity"
        assert payload["params"]["timeout_seconds"] == allowance == 5 - delay
