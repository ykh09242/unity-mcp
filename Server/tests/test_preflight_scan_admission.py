"""Test admission distinguishes active, limited and unknown filesystem coverage."""

import asyncio
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from core.config import config
from services.resources import editor_state
from services.state import external_changes_scanner as scanner_module
from services.tools import preflight


@pytest.fixture
def admission_records(monkeypatch):
    from core import phase_diagnostics

    records = []
    monkeypatch.setattr(config, "phase_diagnostics", True)
    monkeypatch.setattr(phase_diagnostics, "offer", records.append)
    return records


@pytest.fixture
def local_scanner(tmp_path, monkeypatch):
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(scanner_module, "_in_pytest", lambda: False)
    monkeypatch.setattr(scanner_module, "_now_unix_ms", lambda: 1000)
    scanner = scanner_module.ExternalChangesScanner(max_scan_seconds=10, max_manifest_bytes=8)
    scanner.set_project_root("owned", str(tmp_path))
    (tmp_path / "Assets").mkdir()
    (tmp_path / "Packages").mkdir()
    yield scanner, tmp_path
    scanner.close()


@pytest.fixture
def admission(monkeypatch):
    clock = SimpleNamespace(now=0.0, observations=0, compiling=False, states=[])

    async def sleep(delay):
        clock.now += delay
        await asyncio.sleep(0)

    async def read(_ctx):
        clock.observations += 1
        assets = clock.states[0]()
        if len(clock.states) > 1:
            clock.states.pop(0)
        return {
            "success": True,
            "data": editor_state._enrich_advice_and_staleness(
                {
                    "observed_at_unix_ms": editor_state._now_unix_ms(),
                    "compilation": {
                        "is_compiling": clock.compiling,
                        "is_domain_reload_pending": False,
                    },
                    "assets": assets,
                }
            ),
        }

    monkeypatch.setattr(preflight, "_in_pytest", lambda: False)
    monkeypatch.setattr(preflight, "time", SimpleNamespace(monotonic=lambda: clock.now))
    monkeypatch.setattr(preflight, "asyncio", SimpleNamespace(sleep=sleep))
    monkeypatch.setattr(editor_state, "get_editor_state_authoritative", read)
    return clock


async def admit():
    return await preflight.preflight(
        None, requires_no_tests=True, wait_for_no_compile=True, max_wait_s=3
    )


def pending_scan(entries, size, started=1000):
    return {
        "external_changes_scan_complete": False,
        "external_changes_scan_in_progress": True,
        "external_changes_scan_started_unix_ms": started,
        "external_changes_scan_processed_entries": entries,
        "external_changes_scan_processed_bytes": size,
    }


@pytest.mark.asyncio
@pytest.mark.parametrize("fresh", [False, True])
@pytest.mark.parametrize("refresh", [False, True])
@pytest.mark.parametrize("pass_seconds", [21, 31.65, 35, 38.49])
async def test_large_project_test_start_keeps_progress_and_checks_sources(
    admission, admission_records, monkeypatch, fresh, refresh, pass_seconds
):
    from services import source_freshness
    from services.tools import run_tests as starts
    from tests.test_source_freshness_contracts import current

    # An older pass finishes first. Even a fractional scan past 30 s can make progress.
    finished = 10 + pass_seconds

    def observe():
        if admission.now < 10:
            return pending_scan(int(admission.now * 100), 0)
        if admission.now < finished:
            return pending_scan(0, int((admission.now - 10) * 1024), 11000)
        return {"external_changes_scan_complete": True}

    admission.states = [observe]
    monkeypatch.setattr(starts, "time", preflight.time)
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="Main"))
    monkeypatch.setattr(preflight, "remote_operation_allowed", AsyncMock(return_value=True))
    evidence = current()
    if not fresh:
        evidence.update(status="incomplete", reason="reload_requires_observation")
    check = AsyncMock(return_value=source_freshness.parse_freshness(evidence))
    monkeypatch.setattr(source_freshness, "ensure_source_freshness", check)
    dispatch = AsyncMock(
        return_value={"success": True, "data": {"job_id": "one", "status": "running"}}
    )
    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", dispatch)

    reply = await starts.run_tests(object(), refresh_if_dirty=refresh)

    assert finished + 0.75 <= admission.now < finished + 3
    assert admission.observations < 60
    (record,) = admission_records
    assert record["phases"]["scan"]["elapsed_ms"] == round(admission.now * 1000, 3)
    assert record["phases"]["scan"]["remaining_ms"] == round((300 - admission.now) * 1000, 3)
    assert record["phases"]["import"] is None and record["phases"]["wait"] is None
    assert record["limiting_phase"] == (None if fresh else "source")
    assert record["outcome"] == ("acknowledged" if fresh else "not_dispatched")
    assert check.await_args.kwargs["deadline"] == 300
    assert check.await_args.kwargs["refresh_policy"] == ("if_needed" if refresh else "never")
    if fresh:
        assert reply.data.job_id == "one"
        dispatch.assert_awaited_once()
        assert dispatch.await_args.args[3]["source_token"] == evidence["source_token"]
        assert dispatch.await_args.kwargs["retry_on_reload"] is False
    else:
        assert reply.error == "source_freshness_required"
        dispatch.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("progress", "expected"),
    [
        (lambda t: pending_scan(0, 0, int(t * 1000)), 30),
        (lambda t: pending_scan(0, True), 30),
        (lambda t: pending_scan(int(t * 100), 0), 50),
        (lambda t: pending_scan(0, int(t * 100)), 50),
    ],
)
async def test_pending_scan_wait_needs_real_progress_and_has_a_hard_limit(
    admission, progress, expected
):
    admission.states = [lambda: progress(admission.now)]
    result = await preflight.preflight(
        None, requires_no_tests=True, wait_for_no_compile=True, scan_deadline=50
    )
    assert admission.now == expected
    assert result.error == "busy"
    assert result.data["reason"] == "external_changes_scan_pending"
    assert result.data["test_job_created"] is False
    assert result.data["scan"]["external_changes_scan_in_progress"]
    assert result.hint == "inspect_editor_state"


@pytest.mark.asyncio
async def test_scan_progress_does_not_extend_compilation_or_other_callers(admission):
    admission.states = [lambda: pending_scan(int(admission.now * 100), 0)]
    assert (await admit()).error == "busy"
    assert admission.now == 3
    admission.compiling = True
    result = await preflight.preflight(
        None, requires_no_tests=True, wait_for_no_compile=True, max_wait_s=3, scan_deadline=50
    )
    assert result.data["reason"] == "compiling"
    assert admission.now == 6


@pytest.mark.asyncio
@pytest.mark.parametrize("owner_reason", ["recovery_required", "native_job_active"])
async def test_recovery_preflight_preserves_only_matching_owner(
    admission, monkeypatch, owner_reason
):
    owner = {
        "blocked": True,
        "reason": owner_reason,
        "retryable": False,
        "recovery": {
            "source": "build",
            "phase": "owner_lost",
            "reason": "build_completion_observer_lost",
            "mode": "restart_required",
            "message": "Inspect build ownership.",
            "job_id": "known-build",
        },
    }
    state = {"advice": {"blocking_reasons": ["recovery_required"]}, "native_coordination": owner}
    read = AsyncMock(return_value={"success": True, "data": state})
    monkeypatch.setattr(editor_state, "get_editor_state_authoritative", read)
    result = await admit()
    assert result.data["retryable"] is False
    if owner_reason == "recovery_required":
        assert result.data["native_coordination"]["recovery"]["job_id"] == "known-build"
    else:
        assert "native_coordination" not in result.data
    read.assert_awaited_once()


@pytest.mark.asyncio
async def test_finished_limited_scan_fails_closed_without_pending_retry(local_scanner, admission):
    # Given a completed filesystem pass with an unreadable-by-policy package manifest.
    scanner, root = local_scanner
    (root / "Packages/manifest.json").write_text('{"dependencies": {}}', encoding="utf-8")
    admission.states = [lambda: scanner.update_and_get("owned")]
    # When test admission observes the real scanner result.
    result = await admit()
    # Then waiting is not proposed as a remedy for finite coverage limitations.
    assert result.data["reason"] == "external_changes_scan_limited"
    assert result.data["retryable"] is False
    assert result.data["next_action"] == "inspect_scan_scope"
    assert result.data["scan"]["external_changes_scan_limited_reason"] == "manifest_byte_limit"
    assert result.data.get("retry_after_ms") is None
    assert admission.observations == 1
    assert admission.now == 0


@pytest.mark.asyncio
@pytest.mark.parametrize("complete", [False, None])
async def test_idle_unknown_coverage_is_actionable_not_pending(admission, complete):
    # Given no verified coverage and no scan currently making progress.
    admission.states = [
        lambda: {
            "external_changes_scan_complete": complete,
            "external_changes_scan_in_progress": False,
        }
    ]
    # When admission checks the snapshot.
    result = await admit()
    # Then the caller must restore local scan availability before running tests.
    assert result.data["reason"] == "external_changes_scan_unknown"
    assert result.data["next_action"] == "inspect_scan_scope"
    assert result.data["retryable"] is False
    assert admission.observations == 1


@pytest.mark.asyncio
async def test_active_scan_progresses_to_stable_admission(local_scanner, admission):
    # Given a resumable filesystem scan with a deliberately small byte budget.
    scanner, root = local_scanner
    (root / "Assets/payload.bin").write_bytes(b"x" * 128)
    scanner._max_scan_bytes = 32
    admission.states = [lambda: scanner.update_and_get("owned")]
    # When subsequent readiness observations finish its bounded passes.
    result = await admit()
    # Then test admission succeeds only after verified coverage and stabilization.
    assert result is None
    assert admission.observations >= 5
    assert scanner.update_and_get("owned")["external_changes_scan_complete"] is True


@pytest.mark.asyncio
async def test_native_blocker_has_priority_over_limited_scan(local_scanner, admission):
    # Given a limited pass while Unity is compiling.
    scanner, root = local_scanner
    (root / "Packages/manifest.json").write_text('{"dependencies": {}}', encoding="utf-8")
    admission.states = [lambda: scanner.update_and_get("owned")]
    admission.compiling = True
    # When native readiness remains blocked throughout the bounded wait.
    result = await admit()
    # Then the active native blocker remains the immediate diagnostic.
    assert result.data["reason"] == "compiling"


@pytest.mark.asyncio
async def test_remote_unknown_coverage_keeps_existing_native_admission_policy(
    admission, monkeypatch
):
    # Given hosted mode deliberately disables local filesystem traversal.
    monkeypatch.setattr(config, "http_remote_hosted", True)
    monkeypatch.setattr(preflight, "remote_operation_allowed", AsyncMock(return_value=True))
    admission.states = [
        lambda: {"external_changes_scan_complete": None, "external_changes_scan_in_progress": None}
    ]
    # When native readiness is stable.
    result = await admit()
    # Then unavailable remote local-disk coverage does not invent a local scan requirement.
    assert result is None


@pytest.mark.parametrize(
    "progress,limited,expected",
    [
        (True, False, "wait_for_external_changes_scan"),
        (False, True, "inspect_scan_scope"),
        (False, False, "inspect_scan_scope"),
    ],
)
@pytest.mark.parametrize("compiling", [False, True])
def test_resource_scan_guidance_distinguishes_progress_and_native_priority(
    progress, limited, expected, compiling
):
    # Given independent native readiness and local coverage state.
    state = {
        "compilation": {"is_compiling": compiling},
        "assets": {
            "external_changes_scan_complete": False,
            "external_changes_scan_limited": limited,
            "external_changes_scan_in_progress": progress,
        },
    }
    # When canonical resource advice is derived.
    result = editor_state._enrich_advice_and_staleness(state)["advice"]
    # Then only active progress suggests polling; native blockers retain priority.
    assert result["recommended_next_action"] == ("retry_later" if compiling else expected)
    if not compiling and not progress:
        assert result["recommended_retry_after_ms"] is None


@pytest.mark.asyncio
@pytest.mark.parametrize("changed", [True, False])
async def test_test_start_waits_for_the_pass_started_by_automatic_refresh(
    local_scanner, admission, monkeypatch, changed
):
    from services import source_freshness
    from services.tools import run_tests as starts
    from tests.test_source_freshness_contracts import current

    scanner, root = local_scanner
    path = root / "Assets" / "payload.bin"
    path.write_bytes(b"a" * 512)
    assert scanner.update_and_get("owned")["external_changes_scan_complete"]
    path.write_bytes(b"b" * 512)
    scanner._max_scan_bytes = 32
    admission.states = [lambda: scanner.update_and_get("owned")]

    async def refresh(*_args, **_kwargs):
        before = scanner.capture_dirty_state("owned")
        if changed:
            path.write_bytes(b"c" * 512)
        # Native readiness can return immediately while the new pass is incomplete.
        with scanner_module.force_external_scan():
            assert scanner.update_and_get("owned")["external_changes_scan_in_progress"]
        scanner.clear_dirty("owned", expected=before)
        return {"success": True}

    refreshed = AsyncMock(side_effect=refresh)
    monkeypatch.setattr("services.tools.refresh_unity.refresh_unity", refreshed)
    monkeypatch.setattr(starts, "time", preflight.time)
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="owned"))
    monkeypatch.setattr(preflight, "remote_operation_allowed", AsyncMock(return_value=True))
    check = AsyncMock(return_value=source_freshness.parse_freshness(current()))
    monkeypatch.setattr(source_freshness, "ensure_source_freshness", check)
    dispatch = AsyncMock(
        return_value={"success": True, "data": {"job_id": "one", "status": "running"}}
    )
    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", dispatch)
    reply = await starts.run_tests(object())
    refreshed.assert_awaited_once()
    assert scanner._states["owned"].cursor is None
    if changed:
        assert reply.data["reason"] == "external_changes_after_refresh"
        check.assert_not_awaited()
        dispatch.assert_not_awaited()
    else:
        assert reply.data.job_id == "one"
        dispatch.assert_awaited_once()


@pytest.fixture
def slow_import(local_scanner, admission, monkeypatch):
    """Run the real refresh, scan and source gates with a simulated compiling Editor."""
    from services import source_freshness
    from services.tools import refresh_unity as refresh, run_tests as starts
    from tests.test_source_freshness_contracts import current

    scanner, root = local_scanner
    path = root / "Assets" / "Changed.cs"
    path.write_text("class A {}", encoding="utf-8")
    assert scanner.update_and_get("owned")["external_changes_scan_complete"]
    path.write_text("class B {}", encoding="utf-8")
    editor = SimpleNamespace(duration=35, until=0, calls=[], path=path, scanner=scanner)

    def observe():
        admission.compiling = admission.now < editor.until
        return scanner.update_and_get("owned")

    admission.states = [lambda: pending_scan(0, 0), observe]
    read = editor_state.get_editor_state_authoritative

    async def state(ctx):
        result = await read(ctx)
        result["data"]["source_freshness"] = current()
        return result

    async def send(_, target, command, params, **kwargs):
        editor.calls.append(
            SimpleNamespace(
                command=command, at=admission.now, target=target, params=params, options=kwargs
            )
        )
        if command == "refresh_unity":
            editor.until = admission.now + editor.duration
            return {
                "success": True,
                "data": {"refresh_triggered": True, "source_freshness": current()},
            }
        if command == "get_compile_job":
            return {"success": True, "source_freshness": current()}
        return {"success": True, "data": {"job_id": "one", "status": "running"}}

    for module in (starts, refresh, source_freshness):
        monkeypatch.setattr(module, "time", preflight.time)
    for module in (starts, refresh):
        monkeypatch.setattr(
            module, "get_unity_instance_from_context", AsyncMock(return_value="owned")
        )
    for module in (preflight, source_freshness):
        monkeypatch.setattr(module, "remote_operation_allowed", AsyncMock(return_value=True))
    monkeypatch.setattr(refresh, "external_changes_scanner", scanner)
    monkeypatch.setattr(refresh, "_in_pytest", lambda: False)
    monkeypatch.setattr(
        refresh,
        "asyncio",
        SimpleNamespace(sleep=preflight.asyncio.sleep, wait_for=asyncio.wait_for),
    )
    monkeypatch.setattr(editor_state, "get_editor_state_authoritative", state)
    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", send)
    return editor


@pytest.mark.asyncio
@pytest.mark.parametrize("duration", [29, 35])
async def test_slow_automatic_import_is_acknowledged_once_across_test_starts(
    slow_import, admission, admission_records, duration
):
    from services.tools import run_tests as starts
    from tests.test_source_freshness_contracts import current

    slow_import.duration = duration
    replies = []
    for _ in range(2):
        replies.append(await starts.run_tests(object()))
        admission.now = max(admission.now, slow_import.until) + 1
    assert [call.command for call in slow_import.calls] == [
        "refresh_unity",
        "get_compile_job",
        "run_tests",
        "get_compile_job",
        "run_tests",
    ]
    assert all(reply.success and reply.data.job_id == "one" for reply in replies)
    first, second = admission_records
    assert first["phases"]["import"]["elapsed_ms"] == duration * 1000
    assert first["phases"]["scan"]["elapsed_ms"] == 1250
    assert second["phases"]["import"] is None
    assert not slow_import.scanner.update_and_get("owned")["external_changes_dirty"]
    assert all(call.target == "owned" for call in slow_import.calls)
    refresh, proof, start, *_ = slow_import.calls
    assert refresh.at == 0.5
    assert refresh.params["timeout_seconds"] == 299.5
    assert refresh.options["retry_on_reload"] is False
    assert refresh.options["_deadline"] == proof.options["_deadline"] == 300
    assert proof.at == start.at == slow_import.until + 0.75
    assert start.params["source_token"] == current()["source_token"]


@pytest.mark.asyncio
@pytest.mark.parametrize("duration", [299, 301])
async def test_slow_import_and_stabilization_share_the_original_deadline(
    slow_import, admission, admission_records, duration
):
    from services.tools import run_tests as starts

    slow_import.duration = duration
    reply = await starts.run_tests(object())
    assert not reply.success and admission.now == 300
    (record,) = admission_records
    assert record["limiting_phase"] == ("import" if duration == 301 else "scan")
    assert record["phases"]["handoff"] is None
    assert [call.command for call in slow_import.calls] == ["refresh_unity"]
    dirty = slow_import.scanner.update_and_get("owned")["external_changes_dirty"]
    if duration == 301:
        assert reply.data["timeout"] is True and dirty
    else:
        assert reply.data["reason"] == "editor_stabilizing" and not dirty


@pytest.mark.asyncio
async def test_slow_import_does_not_extend_a_stalled_post_import_scan(slow_import, admission):
    from services.tools import run_tests as starts

    observe = admission.states[-1]

    def stalled_after_import():
        if slow_import.calls and admission.now >= slow_import.until:
            admission.compiling = False
            return pending_scan(42, 10)
        return observe()

    admission.states[-1] = stalled_after_import
    reply = await starts.run_tests(object())
    assert reply.data["reason"] == "external_changes_scan_pending"
    assert admission.now == slow_import.until + 30
    assert [call.command for call in slow_import.calls] == ["refresh_unity"]


@pytest.mark.asyncio
async def test_new_edit_during_slow_import_is_neither_cleared_nor_replayed(slow_import, admission):
    from services.tools import run_tests as starts

    observe = admission.states[-1]

    def edit_once():
        if slow_import.calls:
            slow_import.path.write_text("class C {}", encoding="utf-8")
            admission.states[-1] = observe
        return observe()

    admission.states[-1] = edit_once
    reply = await starts.run_tests(object())
    assert reply.data["reason"] == "external_changes_after_refresh"
    assert [call.command for call in slow_import.calls] == ["refresh_unity"]
    assert slow_import.scanner.update_and_get("owned")["external_changes_dirty"]


@pytest.mark.asyncio
async def test_dirty_import_opt_out_still_observes_sources_and_preserves_edits(slow_import):
    from services.tools import run_tests as starts

    reply = await starts.run_tests(object(), refresh_if_dirty=False)
    assert reply.success
    assert [call.command for call in slow_import.calls] == ["get_compile_job", "run_tests"]
    assert slow_import.scanner.update_and_get("owned")["external_changes_dirty"]


@pytest.mark.asyncio
async def test_cancelled_import_keeps_dirty_and_restores_the_outer_deadline(
    slow_import, monkeypatch
):
    from services.tools import refresh_unity as refresh, run_tests as starts

    async def cancel(_delay):
        raise asyncio.CancelledError

    monkeypatch.setattr(refresh.asyncio, "sleep", cancel)
    token = refresh.refresh_request_deadline.set(60)
    try:
        with pytest.raises(asyncio.CancelledError):
            await starts.run_tests(object())
        assert refresh.refresh_request_deadline.get() == 60
    finally:
        refresh.refresh_request_deadline.reset(token)
    assert [call.command for call in slow_import.calls] == ["refresh_unity"]
    assert slow_import.calls[0].options["_deadline"] == 60
    assert slow_import.scanner.update_and_get("owned")["external_changes_dirty"]


@pytest.mark.asyncio
@pytest.mark.parametrize("outcome", ["imported", "no_op", "uncertain", "replaced", "unverified"])
async def test_public_run_tests_shares_only_a_confirmed_same_editor_import(
    admission, monkeypatch, outcome
):
    from services import source_freshness
    from services.tools import run_tests as starts
    from tests.test_source_freshness_contracts import current

    source = {**current(), "status": "incomplete", "reason": "compilation_evidence_required"}

    def observation():
        return {
            "external_changes_scan_complete": True,
            "external_changes_dirty": admission.observations == 1,
        }

    admission.states = [observation]
    read = editor_state.get_editor_state_authoritative

    async def state(ctx):
        result = await read(ctx)
        result["data"]["source_freshness"] = source
        return result

    refresh_data = {"refresh_triggered": outcome != "no_op", "source_freshness": source}
    if outcome == "uncertain":
        refresh_data = {"recovered_from_disconnect": True}
    if outcome == "unverified":
        refresh_data.pop("source_freshness")
    refresh = AsyncMock(return_value={"success": True, "data": refresh_data})
    commands = []
    compiled = False

    async def send(_, target, command, params, **kwargs):
        nonlocal compiled
        assert target == "owned"
        if command == "get_compile_job":
            evidence = current() if compiled else source
            if outcome == "replaced":
                evidence = {**evidence, "session_id": "9" * 32}
            return {"success": True, "source_freshness": evidence}
        commands.append((command, params.get("scope")))
        if command == "refresh_unity":
            compiled = params["compile"] == "request"
            return {"success": True}
        assert params["source_token"] == current()["source_token"]
        return {"success": True, "data": {"job_id": "one", "status": "running"}}

    monkeypatch.setattr(editor_state, "get_editor_state_authoritative", state)
    monkeypatch.setattr("services.tools.refresh_unity.refresh_unity", refresh)
    monkeypatch.setattr(starts, "get_unity_instance_from_context", AsyncMock(return_value="owned"))
    monkeypatch.setattr(preflight, "remote_operation_allowed", AsyncMock(return_value=True))
    monkeypatch.setattr(source_freshness, "remote_operation_allowed", AsyncMock(return_value=True))
    monkeypatch.setattr(starts.unity_transport, "send_with_unity_instance", send)
    reply = await starts.run_tests(object())
    refresh.assert_awaited_once()
    if outcome in ("replaced", "uncertain"):
        assert not reply.success
        assert not commands
    else:
        assert reply.success
        expected = [] if outcome == "imported" else [("refresh_unity", "all")]
        assert commands == expected + [("refresh_unity", "scripts"), ("run_tests", None)]


@pytest.mark.asyncio
async def test_lost_observation_supersedes_last_scan_progress(admission, monkeypatch):
    original = editor_state.get_editor_state_authoritative
    admission.states = [lambda: pending_scan(0, 500)]

    async def disconnect(ctx):
        if admission.observations:
            return {"success": False, "error": "no_unity_session"}
        return await original(ctx)

    monkeypatch.setattr(editor_state, "get_editor_state_authoritative", disconnect)
    result = await preflight.preflight(
        None, requires_no_tests=True, wait_for_no_compile=True, max_wait_s=3, scan_deadline=50
    )
    assert result.data["reason"] == "editor_state_unavailable"
    assert "scan" not in result.data


@pytest.mark.asyncio
async def test_old_clean_pass_cannot_admit_while_a_new_one_is_incomplete(
    local_scanner, admission, monkeypatch
):
    refresh = AsyncMock(return_value={"success": False, "error": "refresh_observed"})
    monkeypatch.setattr("services.tools.refresh_unity.refresh_unity", refresh)
    monkeypatch.setattr(preflight, "remote_operation_allowed", AsyncMock(return_value=True))
    scanner, root = local_scanner
    path = root / "Assets" / "payload.bin"
    path.write_bytes(b"a" * 128)
    assert scanner.update_and_get("owned")["external_changes_scan_complete"]
    scanner._max_scan_bytes = 32
    path.write_bytes(b"b" * 128)
    admission.states = [lambda: scanner.update_and_get("owned")]
    with scanner_module.force_external_scan():
        result = await preflight.preflight(
            None,
            requires_no_tests=True,
            wait_for_no_compile=True,
            refresh_if_dirty=True,
            max_wait_s=8,
        )
    assert admission.observations >= 5
    refresh.assert_awaited_once()
    assert result.error == "refresh_observed"


@pytest.mark.asyncio
async def test_finishing_a_pass_started_before_request_is_not_new_evidence(
    local_scanner, monkeypatch
):
    scanner, root = local_scanner
    path = root / "Assets" / "file"
    path.write_bytes(b"x" * 128)
    scanner._scan_interval_ms = 0
    assert scanner.update_and_get("owned")["external_changes_scan_complete"]
    scanner._max_scan_bytes = 32
    assert scanner.update_and_get("owned")["external_changes_scan_in_progress"]
    monkeypatch.setattr(scanner, "_continue_pending_scan", lambda: None)
    scanner._max_scan_bytes = 1024
    with scanner_module.force_external_scan():
        older = await scanner.update_and_get_async("owned")
        assert (
            not older["external_changes_scan_complete"]
            and older["external_changes_scan_in_progress"]
        )
        assert scanner._states["owned"].scan_complete
        path.write_bytes(b"y" * 128)
        newer = await scanner.update_and_get_async("owned")
        assert newer["external_changes_scan_complete"] and newer["external_changes_dirty"]


@pytest.mark.asyncio
async def test_refresh_finishes_fresh_pass_without_another_poll(local_scanner):
    scanner, root = local_scanner
    path = root / "Assets" / "file"
    path.write_bytes(b"x" * 128)
    scanner._scan_interval_ms = 0
    assert scanner.update_and_get("owned")["external_changes_scan_complete"]
    scanner._max_scan_bytes = 32
    assert scanner.update_and_get("owned")["external_changes_scan_in_progress"]
    scanner._scan_interval_ms = 60_000
    scanner._max_scan_bytes = 1024
    request = scanner_module.ScanRequest()
    with scanner_module.force_external_scan(request):
        result = await scanner.update_and_get_async("owned")
        assert result["external_changes_scan_in_progress"]
    await scanner._progress_task
    state = scanner._states["owned"]
    assert state.verified_order > request.after and not state.follow_up
