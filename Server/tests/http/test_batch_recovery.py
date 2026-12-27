"""Protected batch execution and retained reads share one checked result."""

import pytest

from services import batch_member_checks
from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.test_batch_settlement import (
    assert_batch_addresses,
    assert_rejected_compile,
    check_wrapped_decision,
    failed_start_batch,
    rejected_compile_batch,
    start,
    unaddressed_batch,
    wrapped_batch,
)
from tests.test_execution_receipt_integration import options
from tests.test_start_identity import assert_recovery
from transport import http_routes
from transport.execution_receipts import (
    ExecutionReceipts,
    execute_receipted_rest,
    rest_receipt_control,
)


def test_batch_result_callers_forward_the_original_target():
    """Keep raw, direct and replay consumers in the recovery matrix, including aliases."""
    import ast
    from collections import Counter
    from pathlib import Path

    root = Path(__file__).resolve().parents[2] / "src"
    helpers = {"check_batch_members", "check_raw_batch"}
    callers = Counter()
    for path in root.rglob("*.py"):
        source = path.read_text(encoding="utf-8-sig")
        if not any(name in source for name in helpers):
            continue
        tree = ast.parse(source)
        aliases = {
            alias.asname: alias.name
            for node in ast.walk(tree)
            if isinstance(node, ast.ImportFrom)
            for alias in node.names
            if alias.asname and alias.name in helpers
        }
        for call in ast.walk(tree):
            if not isinstance(call, ast.Call):
                continue
            name = getattr(call.func, "id", None) or getattr(call.func, "attr", None)
            name = aliases.get(name, name)
            if name in helpers:
                callers[path.relative_to(root).as_posix(), name] += 1
                if name == "check_raw_batch":
                    # Wire and store consumers cannot trust a client-owned lookup.
                    assert any(
                        kw.arg == "original_envelope" and not isinstance(kw.value, ast.Constant)
                        for kw in call.keywords
                    ), (path, call.lineno)
                target = (
                    call.args[2]
                    if len(call.args) >= 3
                    else next((kw.value for kw in call.keywords if kw.arg == "instance"), None)
                )
                assert target is not None and not isinstance(target, ast.Constant), (
                    path,
                    call.lineno,
                )
    assert callers == {
        ("services/tools/batch_execute.py", "check_batch_members"): 1,
        ("services/batch_member_checks.py", "check_batch_members"): 1,
        ("cli/utils/connection.py", "check_raw_batch"): 1,
        ("transport/http_routes.py", "check_raw_batch"): 1,
        ("transport/execution_receipts.py", "check_raw_batch"): 1,
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("operation", ["batch_execute", "batch_apply_preview"])
@pytest.mark.parametrize(
    "case",
    [
        "exception",
        "projected",
        "conflict",
        "historical",
        "outer",
        "historical_outer",
        "implicit",
        "success",
        "requested",
        "compile_refused",
        "compile_uncertain",
        "historical_implicit",
        "historical_success",
        "historical_requested",
    ],
)
async def test_batch_recovery_survives_receipt_replay_and_lookup(
    environment, tmp_path, monkeypatch, route, operation, case
):
    import main

    _, _, a, b, client = environment
    runtime = ExecutionReceipts(tmp_path / "batch-recovery", private_root=True)
    await runtime.start()

    async def execute(_, *args, **kwargs):
        return await execute_receipted_rest(runtime, *args, **kwargs)

    async def lookup(_, *args, **kwargs):
        return await rest_receipt_control(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", execute)
    monkeypatch.setattr(http_routes, "rest_receipt_control", lookup)
    try:
        outer = case.endswith("outer")
        address_case = case.removeprefix("historical_")
        marker = {"_mcp_status": "pending"}
        if case in {"compile_refused", "compile_uncertain"}:
            refusal = case == "compile_refused"
            commands, a.reply = rejected_compile_batch(
                a.project_hash,
                {"started": False} if refusal else {"dispatch": "unknown"},
                "handler" if refusal else "data",
            )
        elif address_case in {"implicit", "success", "requested"}:
            commands, a.reply = unaddressed_batch(address_case, a.project_hash)
        elif outer:
            commands = [start("A")]
            a.reply = wrapped_batch(commands, marker)
        else:
            commands = [start("A"), {"tool": "read_console", "params": {}}, start("C")]
            variant = {"conflict": "foreign", "historical": "projected"}.get(case, case)
            a.reply = failed_start_batch(commands, variant)
        params = {"commands": commands}
        if operation == "batch_apply_preview":
            params["preview"] = {"token": "fixture"}
        request = payload(a.root, a.project_hash, operation, params)
        if route == "/api/command":
            request.pop("expected_project")
        request["execution"] = options(runtime, project=a.project_hash)
        if case == "conflict":
            a.reply["data"]["outcomes"][1]["state"] = "failed"
        with monkeypatch.context() as issued:
            if case.startswith("historical"):
                # Simulate a receipt already stored by a peer that trusted a projected failure.
                issued.setattr(
                    batch_member_checks,
                    "check_raw_batch",
                    lambda reply, *_, original_envelope: reply,
                )
            first = (await client.post(route, json=request)).json()
        receipt_id = first["execution_receipt"]["receipt_id"]
        original_bytes = runtime.store._files.read_result(receipt_id)
        if case in {"compile_refused", "compile_uncertain", "requested", "success"}:
            runtime.close()
            runtime = ExecutionReceipts(tmp_path / "batch-recovery", private_root=True)
            await runtime.start()
        second = (await client.post(route, json=request)).json()
        assert second["execution_receipt"]["replayed"] is True
        read = {
            "type": "get_execution_receipt",
            "params": {
                "action": "get",
                "store_id": runtime.store.store_id,
                "project_hash": a.project_hash,
                "receipt_id": receipt_id,
                "include_result": True,
            },
        }
        stored = (await client.post("/api/command", json=read)).json()["structuredContent"]
        retained = stored["result"]["structuredContent"]["body"]
        assert runtime.store._files.read_result(receipt_id) == original_bytes
        assert [frame["name"] for frame in a.executes] == [operation] and not b.executes
        if case in {"compile_refused", "compile_uncertain"}:
            for checked in (first, second, retained):
                assert_rejected_compile(checked, commands, a.project_hash)
            assert first["data"] == second["data"] == retained["data"]
            return
        if address_case in {"implicit", "success", "requested"}:
            assert_batch_addresses(second, commands, address_case, a.project_hash)
            if case.startswith("historical"):
                assert retained == a.reply
            else:
                assert_batch_addresses(first, commands, address_case, a.project_hash)
                assert first["data"] == second["data"] == retained["data"]
            return
        if outer:
            check_wrapped_decision(second, commands, marker, a.project_hash)
            if case == "historical_outer":
                assert retained == a.reply
            else:
                check_wrapped_decision(first, commands, marker, a.project_hash)
                assert first["data"] == second["data"] == retained["data"]
            return
        assert first["success"] is second["success"] is retained["success"] is False
        assert first["data"] == retained["data"]
        data = second["data"]
        if case == "historical":
            # A lookup has no original arguments for rebinding and is historical evidence.
            assert retained["data"]["results"][0]["result"]["data"]["job_id"] == "B"
        else:
            assert data == retained["data"]
        recovery = data["results"][0]["result"]
        assert_recovery(recovery, "A")
        assert recovery["data"]["unity_instance"] == a.project_hash
        assert data["attemptedCount"] == len(data["results"]) == 2
        assert data["outcomes"][2]["state"] == "not_run"
        if case == "conflict":
            assert "callSuccessCount" not in data and "callFailureCount" not in data
        else:
            assert (data["callSuccessCount"], data["callFailureCount"]) == (1, 1)
    finally:
        runtime.close()
