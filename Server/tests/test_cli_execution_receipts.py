"""Exercise optional execution receipts through the actual CLI and HTTP helper."""

import json
from dataclasses import dataclass, field

import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection, source_freshness
from models.mutation_id import new_mutation_token


STORE = "a" * 32
PROJECT = "b" * 16
RECEIPT = "c" * 32
KEY = "owned-command-0001"
LOOKUP = {"store_id": STORE, "project_hash": PROJECT, "idempotency_key": KEY}
FORMATS = ["json", "text", "table"]


@dataclass
class ReceiptPeer:
    """Mutable controlled peer used to observe dispatch without a live server."""

    requests: list = field(default_factory=list)
    timeouts: list = field(default_factory=list)
    available: bool = True
    timeout: bool = False
    missing_receipt: bool = False
    wrapped: bool = False
    failed: bool = False
    lookup_error: bool = False
    invalid_control: bool = False
    control_updates: dict = field(default_factory=dict)
    control_envelope: dict = field(default_factory=dict)
    execution_envelope: dict = field(default_factory=dict)
    receipt_updates: dict = field(default_factory=dict)
    result_updates: dict = field(default_factory=dict)
    transport_failure: str | None = None

    def respond(self, request):
        body = json.loads(request.content)
        self.requests.append((request.url.path, body))
        self.timeouts.append(request.extensions["timeout"]["read"])
        if body["type"] == "get_execution_receipt":
            if self.invalid_control:
                return httpx.Response(200, json={"success": True, "data": "unrecognized command"})
            if self.transport_failure == "control_error":
                return httpx.Response(409, json={"success": False, "error": "untrusted control"})
            data = (
                {"version": 1, "available": self.available, "store_id": STORE}
                if body["params"]["action"] == "describe"
                else {"receipt_id": RECEIPT, "status": "unknown", "result_available": False}
            )
            data.update(self.control_updates)
            return httpx.Response(
                200,
                json={
                    "content": [],
                    "structuredContent": data,
                    "isError": self.lookup_error,
                    **self.control_envelope,
                },
            )
        if self.timeout:
            raise httpx.ReadTimeout("untrusted transport diagnostic", request=request)
        if self.transport_failure in ("ConnectError", "ConnectTimeout", "PoolTimeout"):
            raise getattr(httpx, self.transport_failure)("untrusted refusal", request=request)
        if self.transport_failure in ("refused", "ambiguous"):
            return httpx.Response(
                self.result_updates.get("http_status", 504),
                json={
                    "success": False,
                    "error": "untrusted refusal",
                    "data": {"dispatch": "not_dispatched"}
                    if self.transport_failure == "refused"
                    else {},
                    "execution_receipt": self.receipt_updates,
                },
            )
        if self.transport_failure in ("gateway", "malformed"):
            return httpx.Response(
                504 if self.transport_failure == "gateway" else 200, text="untrusted body"
            )
        result = {"success": not self.failed, "data": {"changed": False}}
        if self.failed:
            result["error"] = "Controlled operation failure"
        result.update(self.result_updates)
        if self.wrapped:
            result = {"status": "success", "result": result, **self.execution_envelope}
        if not self.missing_receipt:
            result["execution_receipt"] = {
                "version": 1,
                "receipt_id": RECEIPT,
                "store_id": STORE,
                "project_hash": PROJECT,
                "status": "completed",
                **self.receipt_updates,
            }
            if result["execution_receipt"]["status"] is None:
                del result["execution_receipt"]["status"]
        return httpx.Response(200, json=result)


@pytest.fixture
def receipt_peer(monkeypatch):
    peer = ReceiptPeer()
    client_type = httpx.AsyncClient
    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(peer.respond)),
    )
    monkeypatch.setattr(connection, "_auth_headers", lambda _config: {})
    return peer


def execute_args(*, target=PROJECT, store=STORE, key=KEY, command="manage_scene", params="{}"):
    return [
        "--no-project-context",
        "--format",
        "json",
        "--instance",
        target,
        "receipt",
        "execute",
        "--store-id",
        store,
        "--idempotency-key",
        key,
        command,
        params,
    ]


@pytest.mark.parametrize("wrapped", [False, True])
def test_execute_keeps_receipt_outside_native_params_and_preserves_metadata(receipt_peer, wrapped):
    receipt_peer.wrapped = wrapped
    args = execute_args(target=f"Fixture@{PROJECT}", params='{"action":"get_active","flag":false}')
    args.insert(args.index("manage_scene"), "--retain-result")
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 0, result.output
    document = json.loads(result.stdout)
    assert document["execution_receipt"]["receipt_id"] == RECEIPT
    assert document["data"] == {"changed": False}
    assert len(receipt_peer.requests) == 2
    preflight, dispatch = [body for _, body in receipt_peer.requests]
    assert preflight["type"] == "get_execution_receipt" and "execution" not in preflight
    assert dispatch["params"] == {"action": "get_active", "flag": False}
    assert dispatch["unity_instance"] == f"Fixture@{PROJECT}"
    assert dispatch["execution"] == {
        "version": 1,
        "store_id": STORE,
        "project_hash": PROJECT,
        "idempotency_key": KEY,
        "retain_result": True,
    }


@pytest.mark.parametrize(
    "overrides",
    [
        {"target": "short"},
        {"target": ""},
        {"store": "bad"},
        {"key": "short"},
        {"key": "private value with spaces"},
        {"command": "get_execution_receipt"},
        {"command": "run_tests"},
        {"params": "[]"},
        {"params": '{"bad":NaN}'},
    ],
)
def test_invalid_protected_request_has_no_http_effect(receipt_peer, overrides):
    result = CliRunner().invoke(cli, execute_args(**overrides))
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout)["success"] is False
    assert receipt_peer.requests == []


def test_unavailable_store_refuses_before_mutation(receipt_peer):
    receipt_peer.available = False
    result = CliRunner().invoke(cli, execute_args())
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout)["code"] == "execution_receipts_unavailable"
    assert len(receipt_peer.requests) == 1
    assert receipt_peer.requests[0][1]["type"] == "get_execution_receipt"


@pytest.mark.parametrize("failure", ["timeout", "missing_receipt"])
def test_lost_or_unreceipted_response_never_replays_and_retains_lookup(receipt_peer, failure):
    setattr(receipt_peer, failure, True)
    result = CliRunner().invoke(cli, execute_args())
    assert result.exit_code == 1, result.output
    document = json.loads(result.stdout)
    assert document["code"] == "execution_receipt_outcome_unknown"
    assert document["data"]["lookup"] == {
        "store_id": STORE,
        "project_hash": PROJECT,
        "idempotency_key": KEY,
    }
    assert "untrusted transport diagnostic" not in result.output
    assert len(receipt_peer.requests) == 2


def test_failed_operation_preserves_receipt_and_nonzero_exit(receipt_peer):
    receipt_peer.failed = True
    result = CliRunner().invoke(cli, execute_args())
    assert result.exit_code == 1, result.output
    document = json.loads(result.stdout)
    assert document["error"] == "Controlled operation failure"
    assert document["execution_receipt"]["receipt_id"] == RECEIPT
    assert len(receipt_peer.requests) == 2


def test_describe_needs_no_editor_and_preserves_mcp_envelope(receipt_peer):
    result = CliRunner().invoke(
        cli, ["--no-project-context", "--format", "json", "receipt", "describe"]
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout)["structuredContent"]["store_id"] == STORE
    assert receipt_peer.requests == [
        ("/api/command", {"type": "get_execution_receipt", "params": {"action": "describe"}})
    ]


@pytest.mark.parametrize("selector,value", [("--receipt-id", RECEIPT), ("--idempotency-key", KEY)])
def test_lookup_without_editor_preserves_unknown_status(receipt_peer, selector, value):
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--format",
            "json",
            "receipt",
            "get",
            "--store-id",
            STORE,
            "--project-hash",
            PROJECT,
            selector,
            value,
            "--include-result",
        ],
    )
    assert result.exit_code == 0, result.output
    assert json.loads(result.stdout)["structuredContent"]["status"] == "unknown"
    assert len(receipt_peer.requests) == 1
    params = receipt_peer.requests[0][1]["params"]
    assert params["action"] == "get" and params["include_result"] is True
    assert params[selector[2:].replace("-", "_")] == value
    assert "unity_instance" not in receipt_peer.requests[0][1]


def test_lookup_error_is_not_success(receipt_peer):
    receipt_peer.lookup_error = True
    result = CliRunner().invoke(
        cli, ["--no-project-context", "--format", "json", "receipt", "describe"]
    )
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout)["isError"] is True


def test_invalid_control_response_is_not_reported_as_success(receipt_peer):
    receipt_peer.invalid_control = True
    result = CliRunner().invoke(
        cli, ["--no-project-context", "--format", "json", "receipt", "describe"]
    )
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout)["code"] == "invalid_receipt_response"


def test_default_text_keeps_receipt_id_visible(receipt_peer):
    args = execute_args()
    args[args.index("json")] = "text"
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 0, result.output
    assert RECEIPT in result.stdout and "completed" in result.stdout


@pytest.mark.parametrize("selectors", [[], ["--receipt-id", RECEIPT, "--idempotency-key", KEY]])
def test_lookup_requires_exactly_one_identifier_before_network(receipt_peer, selectors):
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--format",
            "json",
            "receipt",
            "get",
            "--store-id",
            STORE,
            "--project-hash",
            PROJECT,
            *selectors,
        ],
    )
    assert result.exit_code == 1
    assert json.loads(result.stdout)["code"] == "invalid_receipt_lookup"
    assert receipt_peer.requests == []


def test_execute_accepts_owned_json_file_without_nested_source_expansion(receipt_peer, tmp_path):
    source = tmp_path / "params.json"
    source.write_text('{"action":"create","name":"@literal"}', encoding="utf-8")
    result = CliRunner().invoke(cli, execute_args(params=f"@{source}"))
    assert result.exit_code == 0, result.output
    assert receipt_peer.requests[-1][1]["params"]["name"] == "@literal"


def test_protected_dispatch_and_lookup_preserve_project_guard(receipt_peer, tmp_path):
    (tmp_path / "Assets").mkdir()
    (tmp_path / "ProjectSettings").mkdir()
    (tmp_path / "ProjectSettings" / "ProjectVersion.txt").write_text(
        "m_EditorVersion: 6000.0.69f1\n"
    )
    args = execute_args()
    args[:1] = ["--expect-project", str(tmp_path)]
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 0, result.output
    assert all(path == "/api/context-command" for path, _ in receipt_peer.requests)
    assert all(body["expected_project"]["root"] for _, body in receipt_peer.requests)
    receipt_peer.requests.clear()
    result = CliRunner().invoke(
        cli, ["--expect-project", str(tmp_path), "--format", "json", "receipt", "describe"]
    )
    assert result.exit_code == 0, result.output
    assert receipt_peer.requests[0][0] == "/api/context-command"


def test_ordinary_command_never_enables_receipts(receipt_peer):
    result = CliRunner().invoke(
        cli, ["--no-project-context", "--format", "json", "raw", "manage_scene"]
    )
    assert result.exit_code == 0, result.output
    assert len(receipt_peer.requests) == 1
    assert "execution" not in receipt_peer.requests[0][1]


def test_receipted_test_start_without_native_job_id_keeps_receipt_lookup(receipt_peer):
    args = execute_args(
        command="run_tests", params=json.dumps({"mode": "EditMode", "source_token": "a" * 64})
    )
    result = CliRunner().invoke(cli, args)
    assert result.exit_code != 0, result.output
    assert "get_execution_receipt" in result.output and KEY in result.output
    assert [body["type"] for _, body in receipt_peer.requests] == [
        "get_execution_receipt",
        "run_tests",
    ]


def invoke_start(peer, command, params, output):
    args = execute_args(target=f"Fixture@{PROJECT}", command=command, params=json.dumps(params))
    args[args.index("json")] = output
    result = CliRunner().invoke(cli, ["--verbose", *args])
    assert result.exit_code == 1, result.output
    assert "untrusted" not in result.output
    assert [body["type"] for _, body in peer.requests] == ["get_execution_receipt", command]
    return result.stdout


@pytest.mark.parametrize("output", FORMATS)
@pytest.mark.parametrize("failure", ["timeout", "gateway", "malformed"])
@pytest.mark.parametrize("command", ["refresh_unity", "run_tests"])
@pytest.mark.parametrize("bound", [True, False])
def test_unconfirmed_start_keeps_both_lookups(receipt_peer, command, failure, output, bound):
    receipt_peer.timeout = failure == "timeout"
    receipt_peer.transport_failure = failure
    requested = new_mutation_token()
    if command == "run_tests":
        mode = {"name": "EditMode", "job_session": "owned", "job_id": requested}
        params = {"mode": mode if bound else "EditMode", "source_token": "a" * 64}
    else:
        params = {"compile": "request"}
        if bound:
            params["compile_id"] = requested

    stdout = invoke_start(receipt_peer, command, params, output)
    assert all(value in stdout for value in LOOKUP.values())
    if bound:
        assert requested in stdout and f"Fixture@{PROJECT}" in stdout
    if output != "json":
        return
    data = json.loads(stdout)["data"]
    assert data["lookup"] == LOOKUP
    if command == "run_tests":
        assert data["unity_instance"] == f"Fixture@{PROJECT}"
        if bound:
            assert data["next_read"] == {"tool": "get_test_job", "job_id": requested}
        else:
            assert data["next_read"]["tool"] == "get_execution_receipt"
            assert data["next_read"]["params"]["idempotency_key"] == KEY
    else:
        assert data["reason"] == "outcome_unknown"
        if bound:
            assert data["follow_up"]["next_call"] == {
                "tool": "get_compile_job",
                "arguments": {"compile_id": requested, "unity_instance": f"Fixture@{PROJECT}"},
            }
        else:
            assert "follow_up" not in data


@pytest.mark.parametrize("failure", ["ConnectError", "ConnectTimeout", "PoolTimeout"])
@pytest.mark.parametrize(
    "command,params",
    [
        ("run_tests", {"mode": "EditMode", "source_token": "a" * 64}),
        ("refresh_unity", {"compile": "request"}),
        ("manage_scene", {}),
        ("manage_play_scenario", {"action": "suite_run"}),
    ],
)
def test_protected_connect_refusal_is_not_uncertain(receipt_peer, command, params, failure):
    receipt_peer.transport_failure = failure
    data = json.loads(invoke_start(receipt_peer, command, params, "json"))["data"]
    assert data["dispatch"] == "not_dispatched"
    assert "lookup" not in data


@pytest.mark.parametrize("output", FORMATS)
def test_explicit_test_start_refusal_omits_untrusted_body(receipt_peer, output):
    receipt_peer.transport_failure = "refused"
    params = {"mode": "EditMode", "source_token": "a" * 64}
    stdout = invoke_start(receipt_peer, "run_tests", params, output)
    assert "not_dispatched" in stdout and KEY not in stdout


@pytest.mark.parametrize("status_code", [404, 409])
@pytest.mark.parametrize("failure", ["refused", "ambiguous"])
@pytest.mark.parametrize("command", ["manage_scene", "manage_play_scenario"])
def test_protected_target_error_never_renders_server_body(
    receipt_peer, status_code, failure, command
):
    receipt_peer.transport_failure = failure
    receipt_peer.result_updates["http_status"] = status_code
    params = {"action": "suite_run"} if command == "manage_play_scenario" else {}
    data = json.loads(invoke_start(receipt_peer, command, params, "json"))["data"]
    if failure == "refused":
        assert data["dispatch"] == "not_dispatched" and "lookup" not in data
    else:
        assert data["lookup"] == LOOKUP


@pytest.mark.parametrize("status", ["completed", "pending", "unknown", "not_dispatched", None])
def test_gateway_failure_never_confirms_embedded_receipt(receipt_peer, status):
    receipt_peer.transport_failure = "ambiguous"
    receipt_peer.receipt_updates = {
        "version": 1,
        "store_id": STORE,
        "project_hash": PROJECT,
        "receipt_id": RECEIPT,
        "status": status,
    }
    stdout = invoke_start(receipt_peer, "refresh_unity", {"compile": "request"}, "json")
    assert json.loads(stdout)["data"]["lookup"] == LOOKUP and RECEIPT not in stdout


@pytest.mark.parametrize(
    "command,params", [("refresh_unity", {"compile": "none"}), ("manage_scene", {})]
)
@pytest.mark.parametrize("failure", ["timeout", "gateway", "malformed"])
def test_ordinary_protected_delivery_failure_preserves_lookup(
    receipt_peer, command, params, failure
):
    receipt_peer.timeout = failure == "timeout"
    receipt_peer.transport_failure = failure
    data = json.loads(invoke_start(receipt_peer, command, params, "json"))["data"]
    assert data == {"lookup": LOOKUP}


def lookup_args(output, *, by_key=False):
    selector = ["--idempotency-key", KEY] if by_key else ["--receipt-id", RECEIPT]
    return [
        "--verbose",
        "--no-project-context",
        "--format",
        output,
        "receipt",
        "get",
        "--store-id",
        STORE,
        "--project-hash",
        PROJECT,
        *selector,
        "--include-result",
    ]


@pytest.mark.parametrize("output", FORMATS)
@pytest.mark.parametrize(
    "conflict",
    [
        {"store_id": "d" * 32},
        {"project_hash": "d" * 16},
        {"receipt_id": "d" * 32},
        {"receipt_id": None},
        {"idempotency_key": KEY.upper()},
        {"version": True},
        {"version": 1.0},
        {"version": 2},
        {"version": None},
    ],
)
def test_mismatched_lookup_never_renders_result(receipt_peer, conflict, output):
    receipt_peer.control_updates = {
        "version": 1,
        "store_id": STORE,
        "project_hash": PROJECT,
        "result": {"private": "untrusted retained result"},
        **conflict,
    }
    args = lookup_args(output, by_key="idempotency_key" in conflict)
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 1, result.output
    assert "untrusted" not in result.output
    assert len(receipt_peer.requests) == 1
    if output == "json":
        assert json.loads(result.stdout)["code"] == "invalid_receipt_response"


@pytest.mark.parametrize("by_key", [False, True])
def test_matching_lookup_renders_retained_result_without_key_echo(receipt_peer, by_key):
    receipt_peer.control_updates = {
        "version": 1,
        "store_id": STORE,
        "project_hash": PROJECT,
        "status": "completed",
        "result_available": True,
        "result": {"content": ["verified fixture"]},
    }
    result = CliRunner().invoke(cli, lookup_args("json", by_key=by_key))
    assert result.exit_code == 0, result.output
    assert "verified fixture" in result.stdout and "verified fixture" not in result.stderr
    assert len(receipt_peer.requests) == 1


@pytest.mark.parametrize("output", FORMATS)
def test_error_flag_does_not_bypass_receipt_identity_check(receipt_peer, output):
    receipt_peer.lookup_error = True
    receipt_peer.control_updates = {"receipt_id": "d" * 32, "result": "untrusted retained result"}
    result = CliRunner().invoke(cli, lookup_args(output))
    assert result.exit_code == 1 and "untrusted" not in result.output
    assert len(receipt_peer.requests) == 1


@pytest.mark.parametrize("output", FORMATS)
def test_control_transport_error_hides_raw_body(receipt_peer, output):
    receipt_peer.transport_failure = "control_error"
    result = CliRunner().invoke(cli, lookup_args(output))
    assert result.exit_code == 1 and "untrusted" not in result.output
    assert len(receipt_peer.requests) == 1


@pytest.mark.parametrize("output", FORMATS)
def test_unstructured_lookup_error_does_not_echo_unverified_content(receipt_peer, output):
    receipt_peer.control_envelope = {
        "isError": True,
        "structuredContent": None,
        "receipt_id": "d" * 32,
        "result": "untrusted result",
        "content": [{"type": "text", "text": "untrusted body"}],
    }
    result = CliRunner().invoke(cli, lookup_args(output))
    assert result.exit_code == 1 and "untrusted" not in result.output
    assert len(receipt_peer.requests) == 1


@pytest.mark.parametrize("output", FORMATS)
@pytest.mark.parametrize(
    "outer",
    [
        {"receipt_id": "d" * 32, "result": "untrusted result"},
        {"project_hash": "d" * 16},
        {"store_id": "e" * 32},
        {"version": True},
        {"execution_receipt": {"receipt_id": "d" * 32}},
    ],
)
def test_outer_identity_cannot_override_matching_record(receipt_peer, output, outer):
    receipt_peer.control_envelope = outer
    receipt_peer.control_updates = {
        "store_id": STORE,
        "project_hash": PROJECT,
        "status": "completed",
        "result": "untrusted retained result",
    }
    result = CliRunner().invoke(cli, lookup_args(output))
    assert result.exit_code == 1 and "untrusted" not in result.output
    assert len(receipt_peer.requests) == 1


@pytest.mark.parametrize(
    "envelope",
    [
        {"success": False},
        {"status": "error"},
        {"isError": True},
        {"_mcp_status": "pending"},
        {"_mcp_status": "error"},
        {"error": "untrusted error"},
    ],
)
def test_failed_describe_cannot_dispatch_even_when_metadata_matches(receipt_peer, envelope):
    receipt_peer.control_envelope = envelope
    result = CliRunner().invoke(cli, execute_args())
    assert result.exit_code == 1 and len(receipt_peer.requests) == 1
    assert "untrusted" not in result.output
    assert json.loads(result.stdout)["data"]["dispatch"] == "not_dispatched"


@pytest.mark.parametrize("output", FORMATS)
def test_failed_outer_envelope_cannot_confirm_nested_success(receipt_peer, output):
    receipt_peer.wrapped = True
    receipt_peer.execution_envelope = {"status": "error"}
    receipt_peer.result_updates["data"] = "untrusted nested success"
    stdout = invoke_start(receipt_peer, "manage_scene", {}, output)
    assert all(value in stdout for value in LOOKUP.values())


@pytest.mark.parametrize("outer", [True, False])
@pytest.mark.parametrize(
    "conflict",
    [
        {"isError": True},
        {"_mcp_status": "pending"},
        {"_mcp_status": "error"},
        {"error": "untrusted error"},
    ],
)
def test_protected_success_rejects_conflicting_error_flags(receipt_peer, outer, conflict):
    receipt_peer.wrapped = True
    receipt_peer.result_updates["data"] = "untrusted success"
    if outer:
        receipt_peer.execution_envelope = conflict
    else:
        receipt_peer.result_updates.update(conflict)
    stdout = invoke_start(receipt_peer, "manage_scene", {}, "json")
    assert json.loads(stdout)["data"]["lookup"] == LOOKUP


def test_unreceipted_project_context_refusal_is_terminal(receipt_peer):
    from transport.local_project_context import LocalProjectContext

    receipt_peer.missing_receipt = True
    receipt_peer.result_updates = LocalProjectContext().refuse("project_context_invalid")
    stdout = invoke_start(receipt_peer, "manage_scene", {}, "json")
    data = json.loads(stdout)["data"]
    assert data["dispatch"] == "not_dispatched" and "lookup" not in data


@pytest.mark.parametrize("version", [True, 1.0, "1", None, 2])
@pytest.mark.parametrize("stage", ["describe", "execution"])
def test_protected_version_is_strict_even_when_python_equality_matches(
    receipt_peer, version, stage
):
    if stage == "describe":
        receipt_peer.control_updates["version"] = version
    else:
        receipt_peer.receipt_updates["version"] = version
    result = CliRunner().invoke(cli, execute_args())
    assert result.exit_code == 1, result.output
    data = json.loads(result.stdout)["data"]
    if stage == "describe":
        assert data["dispatch"] == "not_dispatched"
        assert len(receipt_peer.requests) == 1
    else:
        assert data["lookup"] == LOOKUP
        assert len(receipt_peer.requests) == 2


@pytest.mark.parametrize("status", ["completed", "pending", "unknown", "not_dispatched", None])
@pytest.mark.parametrize("success", [True, False, 1, None])
def test_only_completed_protected_success_confirms_execution(receipt_peer, status, success):
    receipt_peer.receipt_updates["status"] = status
    receipt_peer.failed = success is False
    receipt_peer.result_updates["success"] = success
    result = CliRunner().invoke(cli, execute_args())
    assert len(receipt_peer.requests) == 2
    document = json.loads(result.stdout)
    if success is True and status == "completed":
        assert result.exit_code == 0 and document["execution_receipt"]["status"] == status
    elif success is False:
        assert result.exit_code == 1 and document["error"] == "Controlled operation failure"
        assert document["execution_receipt"]["receipt_id"] == RECEIPT
        if status not in ("completed", "not_dispatched"):
            assert document["data"]["lookup"] == LOOKUP
    else:
        assert result.exit_code == 1 and document["data"]["lookup"] == LOOKUP
        assert "changed" not in result.stdout


def test_uncertain_compile_preserves_observed_evidence(receipt_peer):
    receipt_peer.failed = True
    receipt_peer.receipt_updates["status"] = "unknown"
    observed = {"compile_id": "e" * 32, "state": "running"}
    receipt_peer.result_updates["data"] = {"reason": "outcome_unknown", "compilation": observed}
    stdout = invoke_start(
        receipt_peer, "refresh_unity", {"compile": "request", "compile_id": "e" * 32}, "json"
    )
    data = json.loads(stdout)["data"]
    assert data["lookup"] == LOOKUP and data["compilation"] == observed


@pytest.mark.parametrize("command", ["refresh_unity", "run_tests"])
@pytest.mark.parametrize("status", ["unknown", "completed"])
@pytest.mark.parametrize("matching", [True, False])
def test_bound_recovery_keeps_original_identity(receipt_peer, command, status, matching):
    requested = "e" * 32
    other = "f" * 32
    reported = requested if matching else other
    receipt_peer.failed = True
    receipt_peer.receipt_updates["status"] = status
    data = {
        "unity_instance": "other@" + "d" * 16,
        "next_read": {"tool": "get_test_job", "job_id": other},
        "follow_up": {"next_call": {"tool": "get_compile_job", "arguments": {"compile_id": other}}},
        "lookup": {"idempotency_key": other},
        "reason": "outcome_unknown",
        "command_id": "preserve",
    }
    if command == "run_tests":
        params = {
            "mode": {"name": "EditMode", "job_session": "owned", "job_id": requested},
            "source_token": "a" * 64,
        }
        data.update(job_id=reported, ownership="unavailable")
        receipt_peer.result_updates["error"] = "test_start_not_confirmed"
    else:
        params = {"compile": "request", "compile_id": requested}
        data.update(compile_id=reported, compilation={"compile_id": reported, "state": "running"})
    receipt_peer.result_updates["data"] = data
    stdout = invoke_start(receipt_peer, command, params, "json")
    assert other not in stdout and "other@" not in stdout
    recovered = json.loads(stdout)["data"]
    assert recovered["lookup"] == LOOKUP and recovered["command_id"] == "preserve"
    if command == "run_tests":
        assert recovered["job_id"] == requested and recovered["ownership"] == "requested"
        assert recovered["unity_instance"] == f"Fixture@{PROJECT}"
        assert recovered["next_read"] == {"tool": "get_test_job", "job_id": requested}
    else:
        assert recovered["compilation"]["compile_id"] == requested
        assert recovered["follow_up"]["next_call"] == {
            "tool": "get_compile_job",
            "arguments": {"compile_id": requested, "unity_instance": f"Fixture@{PROJECT}"},
        }


def test_unbound_recovery_keeps_consistent_server_owned_job(receipt_peer):
    requested = "f" * 32
    receipt_peer.failed = True
    receipt_peer.receipt_updates["status"] = "unknown"
    receipt_peer.result_updates["data"] = {
        "job_id": requested,
        "ownership": "requested",
        "next_read": {"tool": "get_test_job", "job_id": requested},
    }
    params = {"mode": "EditMode", "source_token": "a" * 64}
    recovered = json.loads(invoke_start(receipt_peer, "run_tests", params, "json"))["data"]
    assert recovered["lookup"] == LOOKUP
    assert recovered["job_id"] == recovered["next_read"]["job_id"] == requested


def test_unbound_recovery_keeps_matching_compilation_and_rebuilds_follow_up(receipt_peer):
    observed = {"compile_id": "e" * 32, "state": "running"}
    receipt_peer.failed = True
    receipt_peer.receipt_updates["status"] = "unknown"
    receipt_peer.result_updates["data"] = {
        "compilation": observed,
        "follow_up": {"action": "untrusted mutation"},
    }
    stdout = invoke_start(receipt_peer, "refresh_unity", {"compile": "request"}, "json")
    recovered = json.loads(stdout)["data"]
    assert recovered["compilation"] == observed and recovered["lookup"] == LOOKUP
    assert recovered["follow_up"]["next_call"]["arguments"]["compile_id"] == observed["compile_id"]


def timing_summary(result):
    rows = [
        json.loads(line.removeprefix("test_start_timing "))
        for line in result.stderr.splitlines()
        if line.startswith("test_start_timing ")
    ]
    assert len(rows) == 1, result.stderr
    return rows[0]


@pytest.mark.parametrize(
    "command,params",
    [
        ("manage_scene", {}),
        ("manage_play_scenario", {"action": "suite_run"}),
        ("refresh_unity", {"compile": "request"}),
        ("run_tests", {"mode": "EditMode", "source_token": "a" * 64}),
    ],
)
@pytest.mark.parametrize("first,second", [(1, 0), (0.625, 0.375), (0.65, 0.55), (0.625, 0.25)])
def test_receipt_deadline_includes_both_auth_checks(
    receipt_peer, monkeypatch, command, params, first, second
):
    now = 1000.0
    delays = iter([first, second])

    def auth(_config):
        nonlocal now
        now += next(delays)
        return {}

    monkeypatch.setattr(source_freshness, "monotonic", lambda: now)
    monkeypatch.setattr(connection, "_auth_headers", auth)
    if command == "run_tests":
        receipt_peer.result_updates["data"] = {"job_id": new_mutation_token()}
    args = execute_args(command=command, params=json.dumps(params))
    result = CliRunner().invoke(cli, ["--timeout", "1", "--verbose", *args])
    sent = first + second < 1
    expected = ["get_execution_receipt"] if first < 1 else []
    if sent:
        expected.append(command)
    assert [body["type"] for _, body in receipt_peer.requests] == expected
    assert result.exit_code == (0 if sent else 1), result.output
    if sent:
        assert receipt_peer.timeouts == pytest.approx([1 - first, 1 - first - second])
        assert receipt_peer.requests[-1][1]["params"] == params
    else:
        data = json.loads(result.stdout)["data"]
        assert data["dispatch"] == "not_dispatched" and "lookup" not in data
    if command == "run_tests":
        summary = timing_summary(result)
        assert summary["outcome"] == ("acknowledged" if sent else "not_dispatched")
        if sent:
            assert summary["phases"]["pre_send"]["remaining_ms"] == 125
    else:
        assert "test_start_timing " not in result.stderr


@pytest.mark.parametrize(
    "status,failed,outcome",
    [
        ("completed", False, "acknowledged"),
        ("completed", True, "refused"),
        ("not_dispatched", True, "not_dispatched"),
        ("pending", False, "unknown"),
        ("unknown", False, "unknown"),
        ("not_dispatched", False, "unknown"),
        (None, False, "unknown"),
    ],
)
@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize("owned", [False, True])
def test_test_start_timing_waits_for_receipt_verdict(
    receipt_peer, status, failed, outcome, wrapped, owned
):
    job = new_mutation_token()
    params = {
        "mode": {"name": "EditMode", "job_id": job, "job_session": "owned"}
        if owned
        else "EditMode",
        "source_token": "a" * 64,
    }
    receipt_peer.result_updates["data"] = {"job_id": job}
    receipt_peer.failed = failed
    receipt_peer.wrapped = wrapped
    receipt_peer.receipt_updates["status"] = status
    args = execute_args(command="run_tests", params=json.dumps(params))
    result = CliRunner().invoke(cli, ["--verbose", *args])
    assert [body["type"] for _, body in receipt_peer.requests] == [
        "get_execution_receipt",
        "run_tests",
    ]
    assert result.exit_code == (0 if outcome == "acknowledged" else 1), result.output
    assert timing_summary(result)["outcome"] == outcome
    assert KEY not in result.stderr and job not in result.stderr
    document = json.loads(result.stdout)
    if outcome == "unknown":
        data = document["data"]
        assert data["lookup"] == LOOKUP
        assert not connection.not_dispatched(document)
        assert document.get("execution_receipt", {}).get("status") != "not_dispatched"
        if owned:
            assert data["next_read"] == {"tool": "get_test_job", "job_id": job}
        else:
            assert data["next_read"]["tool"] == "get_execution_receipt"
            assert job not in result.stdout
    elif outcome == "not_dispatched":
        assert document["execution_receipt"]["status"] == "not_dispatched"
        assert document["error"] == "Controlled operation failure"
        assert not {"lookup", "next_read"}.intersection(document["data"])
