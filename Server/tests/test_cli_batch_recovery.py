"""Delivery failure must reach the final CLI consumer without resending work."""

import json

import pytest
from click.testing import CliRunner

from cli.main import cli
from models.mutation_id import job_status_action
from tests.test_batch_settlement import click_compile_batch, send_mcp_batch, start
from tests.test_cli_batch_file_contracts import batch_transport  # noqa: F401
from tests.test_cli_execution_receipts import (
    LOOKUP,
    PROJECT,
    execute_args,
    receipt_peer,  # noqa: F401
)
from tests.test_stdio_json_codec import reply_connection  # noqa: F401
from transport.execution_receipts import _checked_rest_replay

JOB = "d" * 32
FOREIGN = "f" * 32


def failed_summary(level, results, alias):
    data = {} if results == "absent" else {"results": None}
    if results == "lost":
        data["reason"] = "outcome_unknown"
    reply = {"success": False, "error": "One or more commands failed.", "data": data}
    (reply if level == "handler" else data).update(alias)
    return reply


SUMMARY_ALIASES = [
    {
        "next_command": f"unity-mcp --no-project-context --instance {PROJECT} build status build-{FOREIGN}"
    },
    {"next_action": job_status_action("manage_build", "build-" + FOREIGN, PROJECT)},
    {"lookup": {**LOOKUP, "idempotency_key": FOREIGN}},
]


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("alias", SUMMARY_ALIASES)
def test_dispatcher_status_only_failure_has_no_batch_recovery_address(operation, alias):
    raw = {"status": "error", "error": "refused", **alias, "data": dict(alias)}
    for _ in range(2):
        raw = _checked_rest_replay(
            operation, {"commands": [start(JOB)]}, PROJECT, json.loads(json.dumps(raw))
        )
        assert FOREIGN not in json.dumps(raw)
        assert raw["success"] is False and raw["error"] == "refused"


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("level", ["handler", "data"])
@pytest.mark.parametrize("results", ["absent", "null", "lost"])
@pytest.mark.parametrize("alias", SUMMARY_ALIASES)
def test_failed_summary_without_rows_never_rebinds_click(
    receipt_peer, operation, protected, level, results, alias
):
    from services.batch_member_checks import check_raw_batch

    commands = [start(JOB)]
    raw = failed_summary(level, results, alias)
    result = click_compile_batch(receipt_peer, operation, protected, commands, raw)
    assert result.exit_code == 1, result.output
    assert FOREIGN not in result.stdout
    reply = json.loads(result.stdout)
    if results == "lost":
        assert reply["data"]["possible_reads"] == [
            {"index": 0, "tool": "get_test_job", "job_id": JOB}
        ]
        if protected:
            assert reply["data"]["lookup"] == LOOKUP
        presented = check_raw_batch(json.loads(result.stdout), {"commands": commands}, PROJECT)
        assert presented["data"] == reply["data"]
        presented["data"]["possible_reads"][0]["job_id"] = FOREIGN
        rechecked = check_raw_batch(presented, {"commands": commands}, PROJECT)
        assert FOREIGN not in json.dumps(rechecked)
    replay = _checked_rest_replay(operation, {"commands": commands}, PROJECT, reply)
    assert FOREIGN not in json.dumps(replay)


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("route", ["stdio", "http"])
@pytest.mark.parametrize("level", ["handler", "data"])
@pytest.mark.parametrize("results", ["absent", "null", "lost"])
@pytest.mark.parametrize("alias", SUMMARY_ALIASES)
async def test_failed_summary_without_rows_never_rebinds_mcp_or_rest(
    monkeypatch, reply_connection, operation, route, level, results, alias
):
    commands = [start(JOB)]
    raw = {"status": "success", "result": failed_summary(level, results, alias)}
    reply = await send_mcp_batch(
        monkeypatch,
        reply_connection,
        operation,
        route,
        PROJECT,
        commands,
        json.loads(json.dumps(raw)),
    )
    assert reply["success"] is False and FOREIGN not in json.dumps(reply)
    for document in (raw, reply):
        for _ in range(2):
            document = _checked_rest_replay(
                operation, {"commands": commands}, PROJECT, json.loads(json.dumps(document))
            )
            assert FOREIGN not in json.dumps(document)


@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("level", ["wrapper", "data"])
@pytest.mark.parametrize(
    "alias",
    [
        {"jobId": FOREIGN},
        {
            "next_command": f"unity-mcp --no-project-context --instance {PROJECT} build status build-{FOREIGN}"
        },
        {"next_action": job_status_action("manage_build", "build-" + FOREIGN, PROJECT)},
        {"compileId": FOREIGN},
        {"compilation": {"compile_id": FOREIGN}},
        {"lookup": {**LOOKUP, "idempotency_key": FOREIGN}},
        {"job_id": FOREIGN, "jobId": FOREIGN},
        {"jobId": FOREIGN, "job_id": JOB},
        {"compile_id": JOB, "compileId": FOREIGN},
        {"compileId": FOREIGN, "compile_id": JOB},
    ],
)
def test_partial_batch_removes_unverified_aliases(receipt_peer, operation, protected, level, alias):
    from services.batch_member_checks import check_raw_batch
    from tests.test_batch_target_preview import receipt

    commands = [start(JOB)]
    params = {"commands": commands}
    if operation == "batch_apply_preview":
        params["preview"] = receipt(commands)["data"]["preview"]
    receipt_peer.missing_receipt = not protected
    receipt_peer.failed = True
    response = receipt_peer.result_updates
    response["data"] = {
        "reason": "outcome_unknown",
        "results": [
            {
                "tool": "run_tests",
                "callSucceeded": False,
                "result": {"success": False, "error": "Failed to start test job: lost"},
            }
        ],
    }
    (response if level == "wrapper" else response["data"]).update(alias)
    options = ["--no-project-context", "--instance", PROJECT, "--format", "json"]
    args = (
        execute_args(command=operation, params=json.dumps(params))
        if protected
        else [*options, "raw", operation, json.dumps(params)]
    )
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 1, result.output
    assert [body["type"] for _, body in receipt_peer.requests] == (
        ["get_execution_receipt", operation] if protected else [operation]
    )
    doc = json.loads(result.stdout)
    data = doc["data"]
    assert FOREIGN not in result.stdout
    assert not alias.keys() & doc.keys()
    assert not (alias.keys() - {"lookup"}) & data.keys()
    assert data.get("lookup") == (LOOKUP if protected else None)
    assert check_raw_batch(json.loads(result.stdout), params, PROJECT) == doc
    member = data["results"][0]["result"]["data"]
    assert member["unity_instance"] == PROJECT
    assert member["next_read"] == {"tool": "get_test_job", "job_id": JOB}
    receipt_peer.failed = False
    receipt_peer.result_updates = {"data": {"job_id": JOB, "status": "running"}}
    read = dict(member["next_read"])
    replay = CliRunner().invoke(cli, [*options, "raw", read.pop("tool"), json.dumps(read)])
    assert replay.exit_code == 0, replay.output
    assert len(receipt_peer.requests) == 2 + int(protected)
    sent = receipt_peer.requests[-1][1]
    assert sent["type"] == "get_test_job" and sent["params"] == {"job_id": JOB}
    if protected:
        lookup = {"action": "get", **data["lookup"]}
        replay = CliRunner().invoke(
            cli, [*options, "raw", "get_execution_receipt", json.dumps(lookup)]
        )
        assert replay.exit_code == 0, replay.output
        assert len(receipt_peer.requests) == 4
        sent = receipt_peer.requests[-1][1]
        assert sent["type"] == "get_execution_receipt"
        assert all(sent["params"][key] == value for key, value in LOOKUP.items())


@pytest.mark.parametrize("marker", ["receipt", "handler", "partial"])
def test_partial_batch_uses_only_its_own_receipt_without_delivery_detail(receipt_peer, marker):
    from tests.test_batch_settlement import failed_start_batch

    commands = [start(JOB), {"tool": "read_console"}, start("c" * 32)]
    response = failed_start_batch(commands, "exception")
    response.update(lookup={**LOOKUP, "idempotency_key": FOREIGN})
    response["data"]["jobId"] = FOREIGN
    if marker == "handler":
        response["reason"] = "outcome_unknown"
    if marker == "receipt":
        receipt_peer.receipt_updates["status"] = "unknown"
    receipt_peer.result_updates = response
    args = execute_args(command="batch_execute", params=json.dumps({"commands": commands}))
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 1 and len(receipt_peer.requests) == 2, result.output
    assert FOREIGN not in result.stdout
    data = json.loads(result.stdout)["data"]
    if marker == "receipt":
        assert data["lookup"] == LOOKUP
    assert data["results"][0]["result"]["data"]["job_id"] == JOB


@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("protection", [None, "completed", "unknown"])
@pytest.mark.parametrize("marker", [{"started": False}, {"dispatch": "unknown"}])
@pytest.mark.parametrize("neighbor", [False, True])
def test_final_member_rejection_strips_unverified_summary_on_first_read(
    receipt_peer, operation, protection, marker, neighbor
):
    from copy import deepcopy
    from services.batch_member_checks import check_raw_batch
    from tests.test_batch_settlement import batch, rejected_compile_batch, unaddressed_batch
    from tests.test_batch_target_preview import receipt

    commands, raw = rejected_compile_batch(PROJECT, marker, "handler")
    if neighbor:
        other, accepted = unaddressed_batch("requested", PROJECT)
        other[0]["params"]["compile_id"] = JOB
        commands.extend(other)
        detail = accepted["data"]["results"][0]["result"]["data"]
        detail["compilation"]["compile_id"] = JOB
        rejected = raw["data"]["results"][0]
        raw = batch(commands, {}, detail)
        raw["data"]["results"][0] = rejected
        raw.update(compileId=FOREIGN, lookup={**LOOKUP, "idempotency_key": FOREIGN})
    raw["data"]["jobId"] = FOREIGN
    receipt_peer.result_updates = raw
    receipt_peer.missing_receipt = protection is None
    if protection:
        receipt_peer.receipt_updates["status"] = protection
    params = {"commands": commands}
    if operation == "batch_apply_preview":
        params["preview"] = receipt(commands)["data"]["preview"]
    options = ["--no-project-context", "--instance", PROJECT, "--format", "json"]
    args = (
        execute_args(command=operation, params=json.dumps(params))
        if protection
        else [*options, "raw", operation, json.dumps(params)]
    )
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 1, result.output
    assert [body["type"] for _, body in receipt_peer.requests] == (
        ["get_execution_receipt", operation] if protection else [operation]
    )
    reply = json.loads(result.stdout)
    data = reply["data"]
    assert (data["callSuccessCount"], data["callFailureCount"]) == (int(neighbor), 1)
    assert FOREIGN not in result.stdout
    assert data.get("lookup") == (LOOKUP if protection == "unknown" else None)
    if neighbor:
        read = data["results"][1]["result"]["data"]["follow_up"]["next_call"]
        assert read["arguments"] == {"compile_id": JOB, "unity_instance": PROJECT}
    assert check_raw_batch(deepcopy(reply), params, PROJECT) == reply


@pytest.mark.parametrize("wrapped", [False, True])
@pytest.mark.parametrize("state", ["failed", "partial", "unknown"])
def test_batch_member_recovery_is_the_only_address_on_first_read_and_replay(wrapped, state):
    from services.batch_member_checks import check_batch_members, check_raw_batch
    from transport.execution_receipts import _checked_rest_replay

    foreign = {
        "lookup": {**LOOKUP, "idempotency_key": FOREIGN},
        "next_action": job_status_action("manage_build", "build-" + FOREIGN, PROJECT),
        "next_command": f"unity-mcp --instance {PROJECT} build status build-{FOREIGN}",
    }
    commands = [start(JOB)]
    handler = {
        **foreign,
        "success": state != "failed",
        "data": {
            **foreign,
            "results": [
                {
                    "tool": "run_tests",
                    "callSucceeded": False,
                    "result": {"success": False, "error": "Failed to start test job: lost"},
                }
            ],
        },
    }
    if state == "partial":
        handler["data"]["executionStatus"] = "partial"
    elif state == "unknown":
        handler["data"]["reason"] = "outcome_unknown"
    reply = {"status": "success", **foreign, "result": handler} if wrapped else handler
    for _ in range(2):
        params = {"commands": commands}
        checked = check_raw_batch(reply, params, PROJECT, original_envelope=reply)
        assert FOREIGN not in json.dumps(checked)
        assert (
            _checked_rest_replay("batch_execute", params, PROJECT, json.loads(json.dumps(checked)))
            == checked
        )
        if wrapped and state != "unknown":
            assert checked["status"] == "success"
        reply = json.loads(json.dumps(checked))
        member = check_batch_members(json.loads(json.dumps(reply)), commands, PROJECT)
        assert FOREIGN not in json.dumps(member)
        assert member["data"]["results"][0]["result"]["data"]["next_read"] == {
            "tool": "get_test_job",
            "job_id": JOB,
        }


def test_partial_batch_keeps_member_evidence_without_a_second_address(batch_transport):
    _, requests, response = batch_transport
    response.update(
        success=False,
        next_read={"tool": "get_test_job", "job_id": "a" * 32},
        data={
            "reason": "outcome_unknown",
            "unity_instance": "a" * 16,
            "possible_reads": [{}],
            "results": [
                {
                    "tool": "run_tests",
                    "callSucceeded": False,
                    "result": {"success": False, "error": "Failed to start test job: lost"},
                }
            ],
        },
    )
    args = [
        "--no-project-context",
        "--instance",
        PROJECT,
        "--format",
        "json",
        "batch",
        "inline",
        json.dumps([start(JOB)]),
    ]
    result = CliRunner().invoke(cli, args)
    assert len(requests) == 1 and result.exit_code == 1, result.output
    doc = json.loads(result.stdout)
    assert "next_read" not in doc
    data = doc["data"]
    assert not {"unity_instance", "possible_reads", "attemptedCount"} & data.keys()
    member = data["results"][0]["result"]["data"]
    assert member["unity_instance"] == PROJECT and member["job_id"] == JOB


@pytest.mark.parametrize("command", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("wrapped", [False, True])
def test_protected_pre_send_refusal_has_no_possible_reads(receipt_peer, command, wrapped):
    receipt_peer.failed = True
    receipt_peer.wrapped = wrapped
    receipt_peer.receipt_updates = {"status": "not_dispatched"}
    receipt_peer.result_updates = {"data": {"reason": "outcome_unknown"}}
    args = execute_args(command=command, params=json.dumps({"commands": [start(JOB)]}))
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 1, result.output
    document = json.loads(result.stdout)
    assert document["execution_receipt"]["status"] == "not_dispatched"
    assert "possible_reads" not in document["data"]


@pytest.mark.parametrize("command", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize("loss", ["gateway", "malformed", "timeout", "missing_receipt"])
def test_protected_batch_keeps_receipt_and_possible_job(receipt_peer, command, loss):
    receipt_peer.timeout = loss == "timeout"
    receipt_peer.missing_receipt = loss == "missing_receipt"
    receipt_peer.transport_failure = loss
    args = execute_args(command=command, params=json.dumps({"commands": [start(JOB)]}))
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 1, result.output
    assert [b["type"] for _, b in receipt_peer.requests] == ["get_execution_receipt", command]
    data = json.loads(result.stdout)["data"]
    assert data["lookup"] == LOOKUP and data["unity_instance"] == PROJECT
    assert data["possible_reads"] == [{"index": 0, "tool": "get_test_job", "job_id": JOB}]
    assert "attemptedCount" not in data and "results" not in data


@pytest.mark.parametrize("route", ["inline", "run", "raw", "apply"])
@pytest.mark.parametrize(
    "loss",
    ["timeout", "empty", "bad_flag", "bad_rows", "empty_row", "wrong_count", "nested_bad_flag"],
)
def test_incomplete_batch_reaches_click_once(batch_transport, tmp_path, route, loss):
    from tests.test_batch_target_preview import receipt

    _, requests, response = batch_transport
    commands = [start(JOB)]
    params = {"commands": commands}
    args = ["--no-project-context", "--instance", PROJECT, "--format", "json"]
    if route == "raw":
        args += ["raw", "batch_execute", json.dumps(params)]
    elif route == "inline":
        args += ["batch", "inline", json.dumps(commands)]
    else:
        path = tmp_path / "input.json"
        path.write_text(json.dumps(commands), encoding="utf-8")
        args += ["batch", route, str(path)]
        if route == "apply":
            proof = tmp_path / "preview.json"
            proof.write_text(json.dumps(receipt(commands)), encoding="utf-8")
            args += ["--preview", str(proof)]
    response.clear()
    if loss in {"timeout", "bad_rows", "empty_row", "wrong_count"}:
        response.update(
            success=False,
            data={
                "reason": "outcome_unknown",
                "unity_instance": "a" * 16,
                "possible_reads": [{}],
                "attemptedCount": 5,
                "callSuccessCount": 5,
            },
        )
        if loss == "bad_rows":
            response["data"].update(results="missing", next_read={"tool": "get_test_job"})
        elif loss == "empty_row":
            response["data"].update(results=[{}], attemptedCount=1, callSuccessCount=1)
        elif loss == "wrong_count":
            response["data"].update(results=[{"tool": "run_tests", "callSucceeded": True}])
    elif loss == "nested_bad_flag":
        response.update(status="success", result={"success": 1})
    elif loss == "bad_flag":
        response.update(success="true")
    result = CliRunner().invoke(cli, args)
    assert len(requests) == 1, result.output
    assert result.exit_code == 1, result.output
    data = json.loads(result.stdout)["data"]
    assert data["unity_instance"] == PROJECT
    assert data["possible_reads"] == [{"index": 0, "tool": "get_test_job", "job_id": JOB}]
    assert not {"attemptedCount", "results", "next_read", "callSuccessCount"} & data.keys()
