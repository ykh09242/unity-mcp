from types import SimpleNamespace
from unittest.mock import AsyncMock, Mock

import pytest

import services.job_completion as module
from services.tools.run_tests import RunTestsStartResponse


@pytest.mark.asyncio
async def test_initial_wait_preserves_start_and_failed_job_outcomes(monkeypatch):
    response = RunTestsStartResponse(success=True, data={"job_id": "a" * 32, "status": "running"})
    target = object()

    async def observe(ctx, kind, job_id, wait_timeout):
        assert module.operation_wait_target.get() is target
        assert kind == "test" and job_id == "a" * 32 and wait_timeout == 5
        return {
            "success": True,
            "data": {
                "job_status": "failed",
                "terminal": True,
                "phase": "terminal",
                "wait_status": "observed",
                "summary": {"error": "assertion failed"},
            },
        }

    monkeypatch.setattr(module, "wait_for_operation", observe)
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    result = await module.complete_job(None, target, "test", response, 5)
    assert result.success is True
    assert result.data.status == "running"
    assert result.data.completion["status"] == "failed"
    assert result.data.completion["complete"] is True
    assert module.operation_wait_target.get() is None


@pytest.mark.asyncio
@pytest.mark.parametrize("target", [None, object()])
async def test_unavailable_observation_preserves_known_start(monkeypatch, target):
    response = {"success": True, "data": {"job_id": "a" * 32}}
    observe = AsyncMock(side_effect=RuntimeError("unavailable"))
    monkeypatch.setattr(module, "wait_for_operation", observe)
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    result = await module.complete_job(None, target, "build", response, 5)
    assert result["success"] is True
    assert result["data"]["job_id"] == "a" * 32
    assert result["data"]["completion"]["complete"] is False
    if target is None:
        observe.assert_not_awaited()


@pytest.mark.asyncio
async def test_default_does_not_capture_or_poll(monkeypatch):
    capture = AsyncMock()
    observe = AsyncMock()
    monkeypatch.setattr(module, "capture_target", capture)
    monkeypatch.setattr(module, "wait_for_operation", observe)
    assert await module.prepare_wait(None, 0) is None
    response = {"success": True, "data": {"job_id": "job"}}
    assert await module.complete_job(None, None, "build", response, 0) is response
    capture.assert_not_awaited()
    observe.assert_not_awaited()


@pytest.mark.asyncio
async def test_package_completion_returns_bounded_observed_source_flags(monkeypatch):
    target = object()
    clock = Mock()
    clock.time.return_value = 10.0
    from contextlib import nullcontext

    monkeypatch.setattr(
        module,
        "asyncio",
        SimpleNamespace(get_running_loop=lambda: clock, timeout_at=lambda _: nullcontext()),
    )

    def authorize(*args, **kwargs):
        clock.time.return_value = 12.0

    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock(side_effect=authorize))
    monkeypatch.setattr(
        module,
        "wait_for_operation",
        AsyncMock(
            return_value={
                "success": True,
                "data": {
                    "job_status": "succeeded",
                    "terminal": True,
                    "phase": "terminal",
                    "wait_status": "observed",
                    "summary": {"result_version": "1.2.3"},
                },
            }
        ),
    )
    fetch = AsyncMock(
        return_value={
            "success": True,
            "data": {
                "compilation": {"is_compiling": True, "unknown": "large" * 1000},
                "assets": {"external_changes_dirty": False},
                "unrelated": [1] * 1000,
            },
        }
    )
    monkeypatch.setattr(module, "fetch_observation", fetch)
    result = await module.complete_job(
        None, target, "package", {"success": True, "data": {"job_id": "job"}}, 5
    )
    assert result["data"]["completion"]["complete"] is True
    assert result["data"]["completion"]["source_state"] == {
        "status": "observed",
        "scope": "editor_flags",
        "compilation": {"is_compiling": True},
        "assets": {"external_changes_dirty": False},
    }
    fetch.assert_awaited_once_with(target, "get_editor_state", {}, deadline=15.0)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "native,phase,complete,action",
    [
        ({"native_owner_retained": True}, "finalizing", False, "inspect_native_work"),
        (
            {"reason": "domain_reload_observer_lost"},
            "recovery_required",
            False,
            "inspect_native_work_then_restart_editor",
        ),
        (
            {
                "reason": "audit_invocation_failed",
                "results_unavailable_reason": "audit_completion_unobserved",
            },
            "recovery_required",
            False,
            "inspect_native_work_then_restart_editor",
        ),
        (
            {
                "reason": "domain_reload_before_start",
                "native_invoked": False,
                "recovery_required": False,
            },
            "terminal",
            True,
            None,
        ),
        ({"state": "completed", "reason": None}, "terminal", True, "inspect_native_work"),
    ],
)
async def test_compact_auditor_recovery_preserves_ownership(
    monkeypatch, native, phase, complete, action
):
    from services.tools import wait_for_operation as waiting

    audit_id = "a" * 32
    target = waiting.ObservationTarget("Project@audit", None, "generation", None)
    data = {
        "audit_id": audit_id,
        "state": "interrupted",
        "reason": "play_mode_transition",
        "native_invoked": True,
        "native_owner_retained": False,
        "recovery_required": True,
        **native,
    }
    monkeypatch.setattr(waiting, "capture_target", AsyncMock(return_value=target))
    poll = AsyncMock(return_value={"success": True, "data": data})
    monkeypatch.setattr(waiting, "fetch_status", poll)
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    result = await module.complete_job(
        None, target, "auditor", {"success": True, "data": {"audit_id": audit_id}}, 1
    )
    poll.assert_awaited_once_with(target, "auditor", audit_id)
    completion = result["data"]["completion"]
    assert completion["complete"] is complete
    assert completion["phase"] == phase
    assert completion["summary"].get("recovery_required", False) is bool(action)
    assert completion["summary"].get("recovery_action") == action


@pytest.mark.asyncio
async def test_expired_optional_authorization_preserves_receipt_and_never_reads(monkeypatch):
    import asyncio

    target = module.PreparedObservation(object(), asyncio.get_running_loop().time() + 0.03)

    async def blocked(*args, **kwargs):
        await asyncio.Event().wait()

    observe = AsyncMock()
    monkeypatch.setattr(module, "authorize_remote_operation", blocked)
    monkeypatch.setattr(module, "wait_for_operation", observe)
    reply = await asyncio.wait_for(
        module.complete_job(
            None, target, "build", {"success": True, "data": {"job_id": "owned"}}, 1
        ),
        0.5,
    )
    assert reply["data"]["job_id"] == "owned" and reply["data"]["completion"]["complete"] is False
    observe.assert_not_awaited()


@pytest.mark.asyncio
async def test_optional_wait_preserves_original_status_recovery_diagnostics(monkeypatch):
    from services.tools import wait_for_operation as waiting

    target = waiting.ObservationTarget("Project@audit", None, "generation", None)
    lost = waiting._lost_status(
        "build",
        "original",
        True,
        "observation_status_response_timeout",
        last_observation={"job_status": "building"},
    )
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    monkeypatch.setattr(module, "wait_for_operation", AsyncMock(return_value=lost))
    reply = await module.complete_job(
        None, target, "build", {"success": True, "data": {"job_id": "original"}}, 1
    )
    completion = reply["data"]["completion"]
    assert completion["status_frame_dispatched"] and completion["last_observation"] == {
        "job_status": "building"
    }
    assert (
        completion["next_read"]["arguments"]["job_id"] == "original" and not completion["complete"]
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [0, 2])
@pytest.mark.parametrize("returned", ["foreign", None, "owned", "rejected", "conflicting"])
async def test_cancel_never_returns_or_observes_another_build(monkeypatch, wait, returned):
    from services.tools import manage_build as build

    receipt = {"success": returned != "rejected", "data": {"job_id": returned}}
    if returned == "conflicting":
        receipt["status"] = "error"
    if returned == "rejected":
        receipt["error"] = "busy"
    monkeypatch.setattr(build, "_send_build_command", AsyncMock(return_value=receipt))
    monkeypatch.setattr(module, "capture_target", AsyncMock(return_value=object()))
    monkeypatch.setattr(module, "authorize_remote_operation", AsyncMock())
    observe = AsyncMock(return_value={"success": False})
    monkeypatch.setattr(module, "wait_for_operation", observe)
    result = await build.manage_build(None, action="cancel", job_id="owned", wait_timeout=wait)
    assert result["success"] is (returned == "owned")
    if wait and returned == "owned":
        observe.assert_awaited_once_with(None, "build", "owned", wait)
    else:
        observe.assert_not_awaited()
    if returned in (None, "foreign"):
        assert result["code"] == "job_identity_unconfirmed"


@pytest.mark.parametrize(
    "tool,action,key",
    [
        ("manage_packages", "status", "job_id"),
        ("manage_packages", "add_package", "mutation_id"),
        ("manage_packages", "search_packages", "query_id"),
        ("manage_build", "build", "build_id"),
        ("manage_build", "status", "job_id"),
        ("manage_recording", "start", "job_id"),
        ("manage_recording", "stop", "job_id"),
        ("manage_project_auditor", "issues", "audit_id"),
        ("manage_project_auditor", "start", "audit_id"),
        ("manage_project_auditor", "status", "audit_id"),
        ("manage_navigation", "bake_status", "job_id"),
        ("manage_navigation", "cancel_bake", "job_id"),
        ("manage_play_scenario", "run", "job_id"),
        ("manage_play_scenario", "status", "job_id"),
        ("manage_play_scenario", "cancel", "job_id"),
        ("manage_play_scenario", "suite_run", "suite_id"),
        ("manage_play_scenario", "suite_status", "suite_id"),
        ("manage_play_scenario", "suite_cancel", "suite_id"),
        ("manage_build", "cancel", "jobId"),
        ("manage_recording", "stop", "jobId"),
        ("manage_packages", "search_packages", "queryId"),
        ("manage_packages", "resolve_packages", "mutationId"),
    ],
)
def test_job_identity_is_checked_including_indexed_batch_and_envelope(tool, action, key):
    from models.unity_response import checked_job_receipt
    from services.batch_member_checks import check_raw_batch

    field = key if key in {"audit_id", "suite_id"} else "job_id"
    params = {"action": action, key: "A"}
    good = {"success": True, "data": {field: "A"}}
    error = {"status": "error", "error": "operation canceled"}
    assert checked_job_receipt(tool, params, error) is error
    assert checked_job_receipt(tool, params, good) is good
    for detail in ({field: "B"}, {}):
        bad = {"success": True, "data": detail}
        assert not checked_job_receipt(tool, params, {"status": "success", "result": bad})[
            "success"
        ]
        item = {"tool": tool, "callSucceeded": True, "result": bad}
        result = check_raw_batch(
            {"success": True, "data": {"results": [item]}},
            {"commands": [{"tool": tool, "params": params}]},
        )
        assert not result["success"] and not item["callSucceeded"]
        assert item["result"]["data"][field] == "A"


def test_registry_publication_and_latest_queries_are_not_job_starts():
    from models.unity_response import checked_job_receipt

    result = {"success": True, "data": {"manifest_saved": True, "job_id": "other"}}
    for action in ("add_registry", "remove_registry", "status"):
        assert (
            checked_job_receipt("manage_packages", {"action": action, "mutation_id": "A"}, result)
            is result
        )
    assert checked_job_receipt("manage_build", {"action": "status"}, result) is result


def test_suite_child_requires_the_submitted_child_identity():
    from models.unity_response import checked_job_receipt

    params = {"action": "suite_status", "suite_id": "parent", "job_id": "child"}
    for returned in ({"job_id": "child"}, {"job_id": "other"}, {"suite_id": "parent"}, {}):
        result = checked_job_receipt(
            "manage_play_scenario", params, {"success": True, "data": returned}
        )
        assert result["success"] is (returned.get("job_id") == "child")
    refusal = {"success": False, "error": "missing"}
    assert checked_job_receipt("manage_play_scenario", params, refusal) is refusal


def test_unconfirmed_suite_start_still_cleans_up_only_the_submitted_id():
    from cli.utils.connection import UnityCommandError
    from cli.utils.play_scenario_suite import wait_for_suite
    from models.unity_response import checked_job_receipt

    actions = []

    def request(params, timeout):
        actions.append((params["action"], params["suite_id"]))
        if params["action"] == "suite_run":
            foreign = {"success": True, "data": {"suite_id": "other"}}
            raise UnityCommandError(checked_job_receipt("manage_play_scenario", params, foreign))
        return {
            "success": True,
            "data": {
                "suite_id": "mine",
                "suite": {"name": "smoke"},
                "repeat_count": 1,
                "timeout_seconds": 30,
                "source_revision": None,
                "status": "running" if params["action"] == "suite_status" else "cancelled",
            },
        }

    report = wait_for_suite(
        request,
        {
            "action": "suite_run",
            "suite_id": "mine",
            "name": "smoke",
            "repeat_count": 1,
            "timeout_seconds": 30,
        },
        timeout_seconds=30,
        cleanup_wait_seconds=5,
        poll_interval_seconds=0.1,
        request_timeout=3,
    )
    assert actions == [("suite_run", "mine"), ("suite_status", "mine"), ("suite_cancel", "mine")]
    assert report["client_error"] and report["status"] == "cancelled"


def test_each_optional_job_wait_has_an_identity_contract():
    """Require classification of new callers, including imported aliases."""
    import ast
    from pathlib import Path

    from models.unity_response import JOB_COMMANDS

    calls = {}
    root = Path(__file__).resolve().parents[1] / "src"
    for path in root.rglob("*.py"):
        source = path.read_text(encoding="utf-8-sig")
        if "complete_job" not in source and "checked_job_receipt" not in source:
            continue
        tree = ast.parse(source)
        aliases = {
            alias.asname or alias.name: alias.name
            for node in ast.walk(tree)
            if isinstance(node, ast.ImportFrom)
            for alias in node.names
        }
        symbols = set()
        for node in ast.walk(tree):
            if not isinstance(node, ast.Call):
                continue
            if isinstance(node.func, ast.Name):
                symbols.add(aliases.get(node.func.id, node.func.id))
            elif isinstance(node.func, ast.Attribute):
                symbols.add(node.func.attr)
        if "complete_job" in symbols or "checked_job_receipt" in symbols:
            calls[path.relative_to(root).as_posix()] = symbols

    tools = {f"services/tools/{tool}.py" for tool in JOB_COMMANDS}
    assert {name for name, keys in calls.items() if "checked_job_receipt" in keys} == tools | {
        "cli/utils/connection.py",
        "transport/http_routes.py",
        "services/batch_member_checks.py",
    }
    test_guards = {
        "services/tools/run_tests.py": "project_test_start",
        "services/tools/cancel_test_job.py": "normalize_requested_job",
    }
    for name, keys in calls.items():
        if "complete_job" in keys:
            assert test_guards.get(name, "checked_job_receipt") in keys, name


@pytest.mark.parametrize("group", ["build", "packages"])
@pytest.mark.parametrize("value", ["", " "])
def test_explicit_blank_status_id_never_queries_latest(group, value, monkeypatch):
    import importlib
    from click.testing import CliRunner
    from cli.utils.config import CLIConfig

    module = importlib.import_module("cli.commands." + group)
    monkeypatch.setattr(module, "get_config", lambda: CLIConfig(format="json"))
    calls = []
    monkeypatch.setattr(module, "run_command", lambda *args: calls.append(args))
    result = CliRunner().invoke(getattr(module, group), ["status", value])
    assert result.exit_code and not calls and "cannot be blank" in result.output


@pytest.mark.parametrize(
    "command,action,key",
    [
        *(
            ("manage_editor", action, "job_id")
            for action in ("get_play_mode_job", "cancel_play_mode_job")
        ),
        *(
            ("manage_scenario_recording", action, "recording_id")
            for action in ("status", "stop", "cancel", "checkpoint")
        ),
    ],
)
def test_independent_receipt_checks_also_apply_to_batches(command, action, key):
    from models.unity_response import checked_job_receipt
    from services.batch_member_checks import check_batch_members

    params = {"action": action, key: "A"}
    for returned in ("A", "B", None):
        reply = {"success": True, "data": {key: returned} if returned else {}}
        assert checked_job_receipt(command, params, reply)["success"] is (returned == "A")
        batch = {
            "success": True,
            "data": {"results": [{"tool": command, "callSucceeded": True, "result": reply}]},
        }
        result = check_batch_members(batch, [{"tool": command, "params": params}])
        assert result["success"] is (returned == "A")


@pytest.mark.parametrize("tool", ["manage_build", "manage_packages"])
def test_status_preflight_distinguishes_missing_and_ambiguous_ids(tool, monkeypatch):
    import asyncio, importlib
    from unittest.mock import AsyncMock
    from services.batch_member_checks import prepare_raw_command

    module = importlib.import_module("services.tools." + tool)
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "_send_" + tool.removeprefix("manage_") + "_command", send)
    for ids in [
        {"job_id": ""},
        {"jobId": " "},
        {"job_id": None, "jobId": "A"},
        {"job_id": "B", "jobId": "A"},
    ]:
        params = {"action": "status", **ids}
        with pytest.raises(ValueError):
            prepare_raw_command(tool, params)
        with pytest.raises(ValueError):
            prepare_raw_command("batch_execute", {"commands": [{"tool": tool, "params": params}]})
    result = asyncio.run(getattr(module, tool)(None, action="status", job_id=" "))
    assert result["success"] is False and send.await_count == 0
    asyncio.run(getattr(module, tool)(None, action="status"))
    assert send.await_count == 1


def test_readiness_and_build_starts_do_not_lose_identity():
    from services.batch_member_checks import prepare_raw_command
    from models.unity_response import checked_job_receipt

    for tool, params in [
        ("manage_editor", {"action": "play", "jobId": "A", "wait_until": "scene_loaded"}),
        ("manage_editor", {"action": "get_play_mode_job"}),
        ("manage_build", {"action": "build", "buildId": "A"}),
    ]:
        with pytest.raises(ValueError):
            prepare_raw_command(tool, params)
    p = {"action": "play", "wait_until": "scene_loaded", "job_id": "A"}
    for actual in ("A", "B"):
        receipt = {"success": True, "data": {"job_id": actual}}
        assert checked_job_receipt("manage_editor", p, receipt)["success"] is (actual == "A")
