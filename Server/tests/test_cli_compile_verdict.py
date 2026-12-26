"""The displayed compile verdict and recovery must describe the same job."""

import json

import httpx
import pytest

from tests.test_cli_refresh_readiness import TARGET, ready_state, refresh_cli  # noqa: F401
from tests.test_compile_job_contracts import native_job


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
