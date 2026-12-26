"""Delivery failure must reach the final CLI consumer without resending work."""

import json

import pytest
from click.testing import CliRunner

from cli.main import cli
from tests.test_batch_settlement import start
from tests.test_cli_batch_file_contracts import batch_transport  # noqa: F401
from tests.test_cli_execution_receipts import (
    LOOKUP,
    PROJECT,
    execute_args,
    receipt_peer,  # noqa: F401
)

JOB = "d" * 32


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
