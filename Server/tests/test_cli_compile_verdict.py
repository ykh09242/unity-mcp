"""The displayed compile verdict and recovery must describe the same job."""

import json
from types import SimpleNamespace

import httpx
import pytest

from tests.test_cli_refresh_readiness import TARGET, ready_state, refresh_cli  # noqa: F401
from tests.test_cli_receipt_projections import COMPILE_ID, INSTANCE, compile_args, invoke  # noqa: F401
from tests.test_compile_job_contracts import native_job
from transport.local_http_target import select_local_session


@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize(
    "conflict",
    [
        {"status": "error"},
        {"error": "transport failure"},
        {"isError": True},
        {"_mcp_status": "pending"},
        {"success": False},
        {},
    ],
)
def test_refusal_precedes_an_unusable_wrapper(refresh_cli, wait, conflict):
    invoke_editor, requests, _ = refresh_cli

    def send(payload):
        return httpx.Response(
            200,
            json={
                "status": "success",
                **conflict,
                "dispatch": "not_dispatched",
                "reason": "refused_at_source",
                "result": {
                    "success": True,
                    "data": {"compilation": native_job(payload["params"]["compile_id"], "success")},
                },
            },
        )

    result = invoke_editor(send, ["--compile"] + ([] if wait else ["--no-wait"]))
    assert result.exit_code == 1 and len(requests) == 1
    detail = json.loads(result.stdout)["data"]
    assert detail["reason"] == "refused_at_source"
    assert detail["dispatch"] == "not_dispatched"
    assert not detail.get("compilation_goal_satisfied")
    assert not {"follow_up", "compilation"}.intersection(detail)


@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize("position", ["outer", "outer_data", "handler", "handler_data"])
@pytest.mark.parametrize("marker", [{"reason": "outcome_unknown"}, {"dispatch": "unknown"}])
def test_negative_handler_delivery_is_checked_in_each_layer(refresh_cli, wait, position, marker):
    invoke_editor, requests, _ = refresh_cli

    def send(payload):
        job = native_job(payload["params"]["compile_id"], "success")
        handler = {
            "success": False,
            "error": "rejected",
            "data": {"editor_target": TARGET, "compilation": job},
        }
        outer = {"status": "success", "result": handler}
        layer = outer if position.startswith("outer") else handler
        if position.endswith("_data"):
            layer = layer.setdefault("data", {})
        layer.update(marker)
        return httpx.Response(200, json=outer)

    result = invoke_editor(send, ["--compile"] + ([] if wait else ["--no-wait"]))
    assert result.exit_code == 1 and len(requests) == 1
    response = json.loads(result.stdout)
    assert response["error"] == "rejected"
    detail = response["data"]
    assert detail["compilation_goal_satisfied"] is False
    assert detail["compilation"]["outcome"] == "unknown"
    assert detail["follow_up"]["action"] == "poll_same_job"
    assert detail["follow_up"]["next_call"]["arguments"] == {
        "compile_id": requests[0][0]["params"]["compile_id"],
        "unity_instance": TARGET["instance"],
    }


@pytest.mark.parametrize("route", ["wait", "no_wait", "raw", "receipt"])
@pytest.mark.parametrize(
    "conflict",
    [
        {"status": "error"},
        {"error": "bad delivery"},
        {"_mcp_status": "pending"},
        {"isError": True},
        {},
    ],
)
def test_retained_cycle_requires_delivery_of_the_negative_handler(
    refresh_cli, invoke, route, conflict
):
    if route in ("wait", "no_wait"):
        invoke_editor, requests, _ = refresh_cli

        def send(payload):
            data = {"compilation": native_job(payload["params"]["compile_id"], "success")}
            return httpx.Response(
                200,
                json={
                    "status": "success",
                    **conflict,
                    "result": {"success": False, "error": "rejected", "data": data},
                },
            )

        result = invoke_editor(send, ["--compile"] + (["--no-wait"] if route == "no_wait" else []))
        assert result.exit_code == 1 and len(requests) == 1
        compile_id = requests[0][0]["params"]["compile_id"]
    else:
        peer, run = invoke
        peer.wrapped = peer.failed = True
        peer.execution_envelope.update(conflict)
        peer.result_updates["data"] = {"compilation": native_job(COMPILE_ID, "success")}
        result = run(compile_args(route == "receipt"), 1)
        assert len(peer.requests) == 1 + int(route == "receipt")
        compile_id = COMPILE_ID
    detail = json.loads(result.stdout)["data"]
    assert detail["compilation_goal_satisfied"] is (not conflict)
    assert detail["compilation"]["compile_id"] == compile_id
    assert detail["compilation"]["outcome"] == ("unknown" if conflict else "success")
    assert detail["follow_up"]["action"] == (
        "poll_same_job" if conflict else "verify_source_freshness"
    )


@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("case", ["preexisting_compile", "already_tracked", "conflict"])
def test_raw_refresh_cannot_adopt_a_prior_cycle_after_refusal(invoke, protected, case):
    from services.compile_projection import project_compile_response

    peer, run = invoke
    peer.wrapped = True
    peer.failed = case == "preexisting_compile"
    data = {
        "compile_requested": False,
        "refresh_triggered": False,
        "compilation": native_job(COMPILE_ID, "success"),
    }
    peer.result_updates["data"] = data
    if peer.failed:
        data["reason"] = case
    if case == "conflict":
        peer.execution_envelope.update(
            status="error", dispatch="not_dispatched", reason="refused_at_source"
        )
    tracked = case == "already_tracked"
    response = json.loads(run(compile_args(protected), int(not tracked)).stdout)
    assert len(peer.requests) == 1 + int(protected)
    for _ in range(2):
        result = response["data"]
        assert result.get("compilation_goal_satisfied", False) is tracked
        if tracked:
            assert result["follow_up"]["action"] == "verify_source_freshness"
        else:
            assert result["reason"] == ("refused_at_source" if case == "conflict" else case)
            assert not {"follow_up", "compilation", "lookup"}.intersection(result)
        response = project_compile_response(
            response, {"compile": "request", "compile_id": COMPILE_ID}, INSTANCE
        )


@pytest.mark.parametrize("position", ["outer", "outer_data", "handler", "handler_data"])
@pytest.mark.parametrize("refused", [False, True])
def test_refresh_cannot_confirm_a_contradicted_cycle(refresh_cli, position, refused):
    invoke, requests, _ = refresh_cli

    def send(payload):
        data = {
            "editor_target": TARGET,
            "compilation": native_job(payload["params"]["compile_id"], "success"),
        }
        handler = {"success": True, "data": data}
        outer = {"status": "success", "result": handler}
        layer = outer if position.startswith("outer") else handler
        if position.endswith("_data"):
            layer = layer.setdefault("data", {})
        layer.update({"dispatch": "not_dispatched"} if refused else {"reason": "outcome_unknown"})
        return httpx.Response(200, json=outer)

    result = invoke(send, ["--compile"])
    assert result.exit_code == 1 and len(requests) == 1
    detail = json.loads(result.stdout)["data"]
    assert detail.get("compilation_goal_satisfied") is not True
    if refused:
        assert detail["dispatch"] == "not_dispatched"
        assert "follow_up" not in detail and "compilation" not in detail
    else:
        read = detail["follow_up"]["next_call"]["arguments"]
        assert read["compile_id"] == requests[0][0]["params"]["compile_id"]
        assert read["unity_instance"] == TARGET["instance"]


@pytest.mark.parametrize("header", [None, "Fixture@0123456789abcdef", "01234567", "x" * 16])
def test_unconfirmed_compile_does_not_publish_a_movable_address(refresh_cli, header):
    invoke, requests, _ = refresh_cli

    def send(payload):
        return httpx.Response(
            200,
            headers={"X-Unity-MCP-Accepting-Instance": header} if header else {},
            json={"success": False, "data": {"editor_target": TARGET, "reason": "outcome_unknown"}},
        )

    result = invoke(send, ["--compile"], selector="Fixture")
    assert result.exit_code == 1 and len(requests) == 1
    data = json.loads(result.stdout)["data"]
    assert data["compilation"]["compile_id"] == requests[0][0]["params"]["compile_id"]
    assert data["follow_up"] == {"action": "inspect_original_editor"}


@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize("selector", [None, "Fixture", TARGET["instance"]])
@pytest.mark.parametrize("case", ["legacy", "accepted", "lost", "invalid", "foreign"])
def test_replay_compile_follow_up_on_accepting_project_only(refresh_cli, wait, selector, case):
    invoke, requests, _ = refresh_cli
    owner = TARGET["instance"].split("@")[1]
    other = "b" * 16
    header = {"X-Unity-MCP-Accepting-Instance": owner} if case != "legacy" else {}

    def send(payload):
        if payload["type"] == "get_editor_state":
            return httpx.Response(200, json=ready_state())
        if case == "lost":
            return httpx.Response(502, json={"success": False}, headers=header)
        if case == "invalid":
            return httpx.Response(200, content=b"{", headers=header)
        data = {
            "editor_target": {**TARGET, "instance": "Fixture@" + other}
            if case == "foreign"
            else TARGET,
            "compilation": native_job(payload["params"]["compile_id"], "success"),
        }
        return httpx.Response(200, json={"success": True, "data": data}, headers=header)

    result = invoke(send, ["--compile"] + ([] if wait else ["--no-wait"]), selector=selector)
    assert result.exit_code == int(case in ("lost", "invalid") or (case == "foreign" and wait))
    data = json.loads(result.stdout)["data"]
    if case == "foreign" and wait:
        data = data["refresh_response"]["data"]
    assert data["compilation_goal_satisfied"] is (case in ("legacy", "accepted"))
    read = data["follow_up"]["next_call"]["arguments"]
    assert read["compile_id"] == requests[0][0]["params"]["compile_id"]
    assert len(requests) == 1 + int(wait and case in ("legacy", "accepted"))
    for digest in (other, owner):
        sessions = SimpleNamespace(
            sessions={"one": SimpleNamespace(project="Fixture", hash=digest)}
        )
        match, _ = select_local_session(sessions, read.get("unity_instance"), job_target=True)
        assert match == ("one" if digest == owner else None)


@pytest.mark.parametrize("wait", [False, True])
@pytest.mark.parametrize("output", ["json", "text", "table"])
@pytest.mark.parametrize("case", ["confirmed", "unknown", "refused"])
def test_final_displayed_cycle_decides_goal_and_follow_up(refresh_cli, wait, output, case):
    invoke_editor, requests, _ = refresh_cli

    def send(payload):
        if payload["type"] == "get_editor_state":
            return httpx.Response(200, json=ready_state())
        data = {
            "editor_target": TARGET,
            "compilation": native_job(payload["params"]["compile_id"], "success"),
            "compilation_goal_satisfied": True,
        }
        if case == "unknown":
            data["reason"] = "outcome_unknown"
        elif case == "refused":
            data["dispatch"] = "not_dispatched"
        return httpx.Response(200, json={"success": case == "confirmed", "data": data})

    args = ["--compile"] if wait else ["--compile", "--no-wait"]
    result = invoke_editor(send, args, output_format=output)
    assert result.exit_code == int(case != "confirmed"), (result.output, result.exception)
    assert [request["type"] for request, _ in requests] == ["refresh_unity"] + [
        "get_editor_state"
    ] * (wait and case == "confirmed")
    compile_id = requests[0][0]["params"]["compile_id"]
    if output == "json":
        data = json.loads(result.stdout)["data"]
        assert data["compilation_goal_satisfied"] is (case == "confirmed")
        if case == "refused":
            assert "compilation" not in data and "follow_up" not in data
        else:
            assert data["compilation"]["outcome"] == (
                "success" if case == "confirmed" else "unknown"
            )
            arguments = data["follow_up"]["next_call"]["arguments"]
            assert arguments["compile_id"] == compile_id
            assert arguments["unity_instance"] == TARGET["instance"]
    else:
        assert (compile_id in result.output) is (case != "refused")
        assert ("poll_same_job" in result.output) is (case == "unknown")
        assert ("compilation_goal_satisfied: True" in result.output) is (case == "confirmed")
        if output == "table" and case == "confirmed":
            assert "next_call" in result.output and TARGET["instance"] in result.output
