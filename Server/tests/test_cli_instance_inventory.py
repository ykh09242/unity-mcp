"""Public CLI discovery distinguishes a valid empty inventory from malformed input."""

import json

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection


def inventory_wire(monkeypatch, reply, status=200):
    def handle(request):
        if request.url.path == "/health":
            return httpx.Response(200, json={"status": "healthy"})
        assert request.url.path == "/api/instances"
        assert request.headers["Accept-Encoding"] == "identity"
        return httpx.Response(status, content=reply)

    client_type = httpx.AsyncClient
    monkeypatch.setattr(
        connection, "_http_client", lambda _: client_type(transport=httpx.MockTransport(handle))
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})


@pytest.mark.parametrize(
    "command", [["status"], ["status", "--ready"], ["instance", "list"], ["instances"]]
)
@pytest.mark.parametrize(
    "reply",
    [
        b"PRIVATE malformed",
        b'{"error":"PRIVATE"}',
        b'{"success":false,"error":"PRIVATE","instances":[]}',
        b'{"success":1,"instances":[]}',
        b'{"instances":{}}',
        b'{"instances":["PRIVATE"]}',
        b'{"instances":[{"hash":"hash"}],"target_ready":true}',
        b'{"instances":[{"project":"PRIVATE","hash":""}]}',
        b'{"instances":[{"project":"PRIVATE","hash":"abc","session_id":9}]}',
        b'{"instances":[],"target_ready":true}',
    ],
)
def test_malformed_inventory_has_fixed_public_diagnosis(monkeypatch, command, reply):
    inventory_wire(monkeypatch, reply)
    for output_format in ("text", "json"):
        result = CliRunner().invoke(
            cli, ["--no-project-context", "--format", output_format, *command]
        )
        assert result.exit_code == (0 if command == ["status"] else 1), result.output
        assert "PRIVATE" not in result.output
        assert "No Unity instances currently connected" not in result.output
        assert "invalid inventory" in result.output
        if output_format == "json":
            report = json.loads(result.stdout)
            assert report.get("warning_code", report.get("code")) == "invalid_instance_inventory"
            if command[0] == "status":
                assert report["instance_discovery"] is False


@pytest.mark.parametrize("success", [{}, {"success": True}])
def test_empty_legacy_and_current_inventory_remain_healthy(monkeypatch, success):
    inventory_wire(monkeypatch, json.dumps({**success, "instances": []}).encode())
    for command in (["status"], ["instance", "list"]):
        result = CliRunner().invoke(cli, ["--no-project-context", *command])
        assert result.exit_code == 0
        assert "No Unity instances currently connected" in result.output


def test_inventory_preserves_row_metadata_filters_envelope_and_bounds_response(monkeypatch):
    args = ["--no-project-context", "--format", "json", "instance", "list"]
    row = {"project": "Team\u00a0Game", "hash": "abc", "extra": {"active": False}}
    inventory_wire(monkeypatch, json.dumps({"instances": [row], "private": "PRIVATE"}).encode())
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 0
    assert json.loads(result.stdout) == {"instances": [row]}
    for reply in (
        json.dumps({"instances": [row] * 257}).encode(),
        b" " * (2 * 1024 * 1024) + b'{"instances":[]}',
    ):
        inventory_wire(monkeypatch, reply)
        result = CliRunner().invoke(cli, args)
        assert result.exit_code == 1
        assert json.loads(result.stdout)["code"] == "invalid_instance_inventory"


@pytest.mark.parametrize("status", [401, 403, 500, 503])
def test_inventory_http_error_body_is_private_in_text_and_json(monkeypatch, status):
    inventory_wire(monkeypatch, b"PRIVATE", status)
    for output_format in ("text", "json"):
        result = CliRunner().invoke(
            cli, ["--no-project-context", "--format", output_format, "instance", "list"]
        )
        assert result.exit_code == 1
        assert "PRIVATE" not in result.output
        if output_format == "json":
            assert json.loads(result.stdout) == {
                "success": False,
                "code": "connection_error",
                "error": connection.PUBLIC_CONNECTION_ERROR,
            }
