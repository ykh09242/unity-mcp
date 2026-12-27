"""Actual Click command parsing and native-boundary dispatch contracts."""

import importlib
import json
from unittest.mock import Mock

from click.testing import CliRunner
import httpx
import pytest

from cli.utils.config import CLIConfig


@pytest.mark.parametrize("supported", [True, False])
def test_cancel_cli_preserves_accepted_or_unsupported_result(monkeypatch, supported):
    module = importlib.import_module("cli.commands.editor")
    monkeypatch.setattr(module, "get_config", lambda: CLIConfig(format="json"))
    response = (
        {
            "success": supported,
            "data": {
                "job_id": "job",
                "status": "running",
                "native_control": {"termination": "cleanup_pending"},
            },
        }
        if supported
        else {"success": False, "error": "unsupported_native_test_control"}
    )
    send = Mock(return_value=response)
    monkeypatch.setattr(module, "run_command", send)
    result = CliRunner().invoke(module.editor, ["cancel-test", "job"])
    assert result.exit_code == 0, result.output
    assert json.loads(result.output) == response
    assert send.call_args.args[0:2] == ("cancel_test_job", {"job_id": "job"})
    send.assert_called_once()


@pytest.mark.parametrize("actual", ["B", "", None])
def test_cancel_cli_refuses_wrong_job(monkeypatch, actual):
    module = importlib.import_module("cli.commands.editor")
    monkeypatch.setattr(module, "get_config", lambda: CLIConfig(format="json"))
    sender = Mock(return_value={"success": True, "data": {"job_id": actual, "status": "cancelled"}})
    monkeypatch.setattr(module, "run_command", sender)
    result = CliRunner().invoke(module.editor, ["cancel-test", "A"])
    assert result.exit_code != 0
    assert "job_observation_identity_mismatch" in result.output
    sender.assert_called_once()


@pytest.mark.parametrize("operation", ["poll-test", "cancel-test"])
@pytest.mark.parametrize(
    "outer,inner,valid",
    [
        ({}, {}, True),
        ({"job_id": "A"}, {}, True),
        ({"job_id": "B"}, {}, False),
        ({"execution": "not_started"}, {}, False),
        ({}, {"retry_safe": False}, False),
        ({}, {"native_control": {"released": True, "job_id": "B"}}, False),
        ({}, {"native_control": {"released": True, "job_id": "A"}}, True),
        ({}, {"native_control": {"released": True, "ambiguous": True}}, False),
    ],
)
def test_cli_checks_test_observation_before_http_unwrap(
    monkeypatch, operation, outer, inner, valid
):
    from cli.utils import connection

    module = importlib.import_module("cli.commands.editor")
    config = CLIConfig(format="json", unity_instance="Fixture@aaaaaaaaaaaaaaaa")
    monkeypatch.setattr(module, "get_config", lambda: config)
    monkeypatch.setattr(connection, "get_config", lambda: config)
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    calls = []

    def respond(request):
        calls.append(json.loads(request.content))
        reply = {"success": True, "data": {"job_id": "A", "status": "cancelled", **inner}}
        return httpx.Response(200, json={"status": "success", "data": outer, "result": reply})

    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda config: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    args = [operation, "A"] + (["--wait", "0"] if operation == "poll-test" else [])
    result = CliRunner().invoke(module.editor, args)
    assert result.exit_code == int(not valid), result.output
    assert json.loads(result.output)["success"] is valid
    assert len(calls) == 1 and calls[0]["params"]["job_id"] == "A"


def test_native_deadline_cli_forwards_opt_in_without_wait(monkeypatch):
    module = importlib.import_module("cli.commands.editor")
    monkeypatch.setattr(module, "get_config", lambda: CLIConfig(format="json"))
    send = Mock(return_value={"success": True, "data": {"job_id": "job", "status": "running"}})
    monkeypatch.setattr(module, "run_command", send)
    result = CliRunner().invoke(module.editor, ["tests", "--async", "--run-timeout-ms", "250"])
    assert result.exit_code == 0, result.output
    assert send.call_args.args[1] == {"mode": "EditMode", "runTimeoutMs": 250}
    send.assert_called_once()
