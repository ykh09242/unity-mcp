"""Protected execution validates both layers before it consumes a receipt."""

import json

import pytest
from click.testing import CliRunner

from cli.main import cli
from tests.test_cli_execution_receipts import LOOKUP, execute_args, invoke_start, receipt_peer  # noqa: F401


@pytest.mark.parametrize("explicit", [False, True])
@pytest.mark.parametrize(
    "conflict",
    [
        {"error": "untrusted rejection"},
        {"isError": True},
        {"_mcp_status": "pending"},
        {"status": "error"},
        {"success": True, "error": "untrusted rejection"},
    ],
)
@pytest.mark.parametrize("command", ["manage_scene", "run_tests"])
def test_failed_inner_envelope_never_confirms_protected_execution(
    receipt_peer, explicit, conflict, command
):
    requested = "e" * 32
    params = {}
    if command == "run_tests":
        params = {
            "source_token": "a" * 64,
            "mode": {"name": "EditMode", "job_session": "owned", "job_id": requested},
        }
    receipt_peer.wrapped = True
    receipt_peer.execution_envelope = {
        **({"success": True} if explicit else {}),
        "result": {"data": {"job_id": requested}, **conflict},
    }
    data = json.loads(invoke_start(receipt_peer, command, params, "json"))["data"]
    assert data["lookup"] == LOOKUP
    if command == "run_tests":
        assert data["job_id"] == data["next_read"]["job_id"] == requested


@pytest.mark.parametrize("explicit", [False, True])
def test_application_error_fields_are_not_protocol_errors(receipt_peer, explicit):
    receipt_peer.wrapped = True
    receipt_peer.execution_envelope = {
        **({"success": True} if explicit else {}),
        "result": {"data": {"status": "error", "error": "business", "isError": True}},
    }
    result = CliRunner().invoke(cli, execute_args())
    assert result.exit_code == 0, result.output
    assert "business" in result.stdout
    assert len(receipt_peer.requests) == 2
