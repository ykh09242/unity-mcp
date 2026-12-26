"""Receipt controls sent through raw must keep the same display safeguards."""

import json

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from tests.test_cli_execution_receipts import FORMATS, KEY, PROJECT, RECEIPT, STORE, ReceiptPeer


@pytest.mark.parametrize(
    "selectors",
    [
        {},
        {"receipt_id": RECEIPT, "idempotency_key": KEY},
        {"receipt_id": False},
        {"receipt_id": RECEIPT, "project_hash": None},
        {"idempotency_key": KEY, "include_result": 1},
    ],
)
def test_raw_get_requires_valid_lookup_before_sending(monkeypatch, selectors):
    def unexpected(*_args, **_kwargs):
        pytest.fail("Invalid raw lookup reached the HTTP client")

    monkeypatch.setattr(connection.httpx, "AsyncClient", unexpected)
    params = {"action": "get", "project_hash": PROJECT, "store_id": STORE, **selectors}
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--format",
            "json",
            "raw",
            "get_execution_receipt",
            json.dumps(params),
        ],
    )
    assert result.exit_code != 0
    assert "invalid_receipt_lookup" in result.output


@pytest.mark.parametrize("by_key", [True, False])
def test_raw_get_null_alternative_selector_is_absent_only_for_matching(monkeypatch, by_key):
    peer = ReceiptPeer()
    params = {
        "action": "get",
        "store_id": STORE,
        "project_hash": PROJECT,
        "receipt_id": None if by_key else RECEIPT,
        "idempotency_key": KEY if by_key else None,
    }
    peer.control_updates["idempotency_key"] = KEY
    client = httpx.AsyncClient
    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_: client(transport=httpx.MockTransport(peer.respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    args = [
        "--no-project-context",
        "--format",
        "json",
        "raw",
        "get_execution_receipt",
        json.dumps(params),
    ]
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout)["structuredContent"]["receipt_id"] == RECEIPT
    assert peer.requests[0][1]["params"] == params
    peer.control_updates["receipt_id"] = None
    result = CliRunner().invoke(cli, args)
    assert result.exit_code != 0
    assert "invalid_receipt_response" in result.output


@pytest.mark.parametrize("output", FORMATS)
@pytest.mark.parametrize(
    "case",
    [
        "known",
        "wrong_id",
        "wrong_store",
        "wrong_project",
        "invalid",
        "error",
        "describe",
        "prepare",
        "wrong_handle",
    ],
)
def test_raw_receipt_control_validates_before_display(monkeypatch, output, case):
    peer = ReceiptPeer()
    params = {
        "action": "get",
        "store_id": STORE,
        "project_hash": PROJECT,
        "receipt_id": RECEIPT,
        "include_result": True,
    }
    if case == "describe":
        params = {}
    elif case in {"prepare", "wrong_handle"}:
        params = {"action": "prepare", "store_id": STORE, "project_hash": PROJECT}
        lookup = {
            "store_id": STORE,
            "project_hash": PROJECT,
            "idempotency_key": "1" * 32,
        }
        options = {**lookup, "version": 1, "retain_result": False}
        if case == "wrong_handle":
            options["project_hash"] = "d" * 16
        peer.control_envelope["structuredContent"] = {
            "version": 1,
            "request_meta": {"io.github.ykh09242.unity-mcp/execution": options},
            "lookup": {
                "method": "tools/call",
                "params": {
                    "name": "get_execution_receipt",
                    "arguments": {"action": "get", **lookup},
                },
            },
        }
    elif case == "wrong_id":
        peer.control_updates["receipt_id"] = "d" * 32
    elif case == "wrong_store":
        peer.control_updates["store_id"] = "d" * 32
    elif case == "wrong_project":
        peer.control_updates["project_hash"] = "d" * 16
    elif case == "error":
        peer.control_envelope.update(
            structuredContent=None,
            isError=True,
            content=[{"type": "text", "text": "untrusted payload"}],
        )
    elif case == "invalid":
        peer.transport_failure = "control_error"
    if case.startswith("wrong_"):
        peer.control_updates.update(result_available=True, result="untrusted payload")

    def respond(request):
        body = json.loads(request.content)
        if case == "describe":
            assert body["params"] == {}
            peer.requests.append((request.url.path, body))
            return httpx.Response(
                200,
                json={"structuredContent": {"version": 1, "available": True, "store_id": STORE}},
            )
        return peer.respond(request)

    client = httpx.AsyncClient
    monkeypatch.setattr(
        connection.httpx, "AsyncClient", lambda **_: client(transport=httpx.MockTransport(respond))
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--verbose",
            "--format",
            output,
            "raw",
            "get_execution_receipt",
            json.dumps(params),
        ],
    )
    assert len(peer.requests) == 1
    assert peer.requests[0][1]["params"] == params
    if case in {"known", "describe", "prepare"}:
        assert result.exit_code == 0, result.output
        assert "structuredContent" in result.stdout
        if output == "json" and case == "known":
            assert json.loads(result.stdout)["structuredContent"]["status"] == "unknown"
    else:
        assert result.exit_code != 0, result.output
        assert "untrusted" not in result.output
        assert "d" * 16 not in result.output
