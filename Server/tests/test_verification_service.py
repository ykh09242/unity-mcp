import asyncio
from time import monotonic
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.verification.service import VerificationService
from tests.test_compile_target_transport import FAILED_OBSERVATIONS


@pytest.fixture
def service(monkeypatch):
    import services.verification.service as module

    target = SimpleNamespace(
        scope=SimpleNamespace(key=("u", "p"), generation="generation"),
        resume_generation="process",
        is_current=lambda: True,
        authorize_public=None,
        public_available=None,
    )
    monkeypatch.setattr(
        module, "get_unity_instance_from_context", AsyncMock(return_value="Editor@project")
    )
    monkeypatch.setattr(module, "capture_target", AsyncMock(return_value=target))
    native = AsyncMock(
        return_value={
            "success": True,
            "data": {"byte_hash": "missing", "document": {"schema_version": 1, "profiles": {}}},
        }
    )
    monkeypatch.setattr(module, "send_with_unity_instance", native)
    ctx = SimpleNamespace(fastmcp=SimpleNamespace())
    return VerificationService(), ctx, target, native


@pytest.fixture
def analysis_service(service, monkeypatch):
    from services.script_quality import service as quality_module
    from services.verification.service import VerificationIO

    subject, ctx, target, _ = service
    quality = ctx.fastmcp._script_quality_service = quality_module.ScriptQualityService()
    monkeypatch.setattr(
        quality_module, "get_unity_instance_from_context", AsyncMock(return_value="Editor@project")
    )
    monkeypatch.setattr(quality_module, "capture_target", AsyncMock(return_value=target))
    send = AsyncMock()
    monkeypatch.setattr(quality_module, "send_with_unity_instance", send)
    monkeypatch.setattr(
        VerificationIO, "freshness", AsyncMock(return_value={"status": "observed_current"})
    )
    return subject, ctx, quality, send


@pytest.mark.asyncio
@pytest.mark.parametrize("policy", [None, "preserve", "save"])
async def test_project_test_profile_scene_policy_survives_write_and_run(
    service, monkeypatch, policy
):
    from tests.test_verification_console import WindowIO
    from tests.test_verification_runner import freshness

    subject, ctx, _, native = service
    window = WindowIO()
    document = {"schema_version": 1, "profiles": {}}
    scenes = [
        {
            "name": "First",
            "path": "Assets/First.unity",
            "outcome": "saved" if policy == "save" else "untouched",
        }
    ]
    window.tests["scene_preparation"] = {"policy": policy or "legacy", "scenes": scenes}
    window.tests["error"] = "Test preparation failed on a later scene."
    window.tests["status"] = "failed"

    async def dispatch(_send, _instance, command, params, **kwargs):
        if command == "manage_verification":
            if params["action"] == "set_profile":
                document["profiles"][params["profile_id"]] = params["profile"]
            return {"success": True, "data": {"byte_hash": "a" * 64, "document": document}}
        if command == "get_project_info":
            return {"success": True, "data": {}}
        return await window.native(command, params, 0)

    native.side_effect = dispatch
    monkeypatch.setattr(
        "services.verification.service.VerificationIO.freshness",
        AsyncMock(return_value=freshness()),
    )
    profile = {
        "test_mode": "EditMode",
        "analysis_required": False,
        "impact": "off",
        "refresh_policy": "never",
    }
    if policy:
        profile["scene_save_policy"] = policy
        saved = await subject.execute(
            ctx,
            "set_profile",
            {"profile_id": "local", "profile": profile, "expected_hash": "missing"},
        )
        assert saved["success"] and document["profiles"]["local"]["scene_save_policy"] == policy
    else:
        document["profiles"]["local"] = profile
    report = (
        await subject.execute(
            ctx, "run", {"profile_id": "local", "paths": ["Assets/X.cs"], "wait_seconds": 5}
        )
    )["data"]
    assert report["state"] == "failed"
    start = next(params for command, params in window.calls if command == "run_tests")
    assert start["mode"] == (
        {"name": "EditMode", "scene_save_policy": policy} if policy else "EditMode"
    )
    if not policy:
        assert "scene_save_policy" not in report["profile"]
    evidence = next(stage["evidence"] for stage in report["stages"] if stage["name"] == "tests")
    assert evidence["scene_preparation"] == window.tests["scene_preparation"]
    assert evidence["error"] == window.tests["error"]


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["run", "prepare"])
async def test_bound_stdio_queue_refusal_releases_verification_capacity(
    analysis_service, monkeypatch, action
):
    from tests.integration.test_command_resume_stdio import configure, resume_peer
    from services.script_quality import service as quality_module
    from transport.unity_transport import send_with_unity_instance

    subject, ctx, quality, send = analysis_service
    monkeypatch.setattr(quality_module, "send_with_unity_instance", send_with_unity_instance)
    monkeypatch.setattr(
        quality_module, "get_unity_instance_from_context", AsyncMock(return_value="Owned@deadbeef")
    )
    options = {"paths": ["Assets/A.cs"]}
    options.update({"wait_seconds": 2} if action == "run" else {"capture_baseline": True})
    for _ in range(2):
        with resume_peer("queue_capacity", reloads=0) as (port, commands, _, _):
            connection = configure(monkeypatch, port)
            try:
                response = await subject.execute(ctx, action, options)
                assert connection.send_command("ping", {}) == {"message": "pong"}
                assert [c["type"] for c in commands] == ["manage_script_quality", "ping"]
            finally:
                connection.disconnect()
        if action == "run":
            (child,) = response["data"]["children"]
            assert response["data"]["native_settled"] and child["dispatch"] == "refused"
        else:
            assert response["success"] is False and not subject.preparations
        assert not quality.results.active

    monkeypatch.setattr(quality_module, "send_with_unity_instance", send)
    send.return_value = {"success": True, "data": {"state": "failed", "terminal": True}}
    admitted = await subject.execute(ctx, action, options)
    assert admitted["success"]
    assert send.call_args_list[0].args[3]["action"] == (
        "analyze" if action == "run" else "capture_baseline"
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["run", "prepare"])
@pytest.mark.parametrize("revocation", ["target", "permission"])
async def test_refused_analysis_releases_original_owner_when_access_changes(
    analysis_service, service, action, revocation
):
    from transport.native_arbitration import VerifiedQueueRefusal

    subject, ctx, quality, send = analysis_service
    _, _, target, _ = service
    revoked = False
    target.is_current = lambda: not (revoked and revocation == "target")

    async def authorize(_command, _params):
        def check():
            if revoked and revocation == "permission":
                raise PermissionError("permission revoked")

        return check

    target.authorize_public = authorize

    async def refuse(*_args, **kwargs):
        nonlocal revoked
        assert kwargs["_preserve_queue_refusal"]
        revoked = True
        return VerifiedQueueRefusal(success=False, error="private queue receipt")

    send.side_effect = refuse
    for _ in range(3):
        revoked = False
        options = {"paths": ["Assets/A.cs"]}
        if action == "prepare":
            error = ConnectionError if revocation == "target" else PermissionError
            with pytest.raises(error, match="analysis_target_changed|permission revoked"):
                await subject.execute(ctx, action, {**options, "capture_baseline": True})
            assert not subject.preparations
        else:
            started = await subject.execute(ctx, action, {**options, "wait_seconds": 0})
            run_id = started["data"]["run_id"]
            await subject.tasks[run_id]
            report = subject.store.read(run_id, target.scope.key)
            (child,) = report["children"]
            assert child["settled"] and child["dispatch"] == "refused" and report["native_settled"]
            assert "private queue receipt" not in str(report)
            if revocation == "target":
                hidden = await subject.execute(ctx, "status", {"run_id": run_id})
                assert hidden["code"] == "verification_target_unavailable"
            else:
                with pytest.raises(PermissionError, match="permission revoked"):
                    await subject.execute(ctx, "status", {"run_id": run_id})
        assert not quality.results.active
    assert send.await_count == 3


@pytest.mark.asyncio
@pytest.mark.parametrize("kind", ["tests", "import", "compile"])
@pytest.mark.parametrize("retire", [False, True])
async def test_bound_queue_refusal_settles_only_the_current_native_child(
    service, monkeypatch, kind, retire
):
    from models.verification import VerificationProfile
    from services import source_freshness
    from services.verification.runner import VerificationRunner
    from services.verification.service import VerificationIO, BoundContext
    from tests.integration.test_command_resume_stdio import configure, resume_peer
    from transport.unity_transport import send_with_unity_instance

    _, ctx, target, _ = service

    async def route(send_fn, instance, command, params, **kwargs):
        if command == "get_compile_job":
            return {
                "success": True,
                "source_freshness": {
                    "schema": "unity-mcp/source_freshness@1",
                    "status": "changed",
                    "reason": "inputs_changed",
                    "project_id": "p",
                    "session_id": "s",
                    "coverage": {"complete": True},
                },
            }
        if kind == "compile" and command == "refresh_unity" and params["compile"] == "none":
            return {"success": True}
        receipt = await send_with_unity_instance(send_fn, instance, command, params, **kwargs)
        if retire:
            target.is_current = lambda: False
        return receipt

    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", route)
    monkeypatch.setattr(source_freshness, "remote_operation_allowed", AsyncMock(return_value=True))
    monkeypatch.setattr("services.verification.service.send_with_unity_instance", route)
    with resume_peer("queue_capacity", reloads=0) as (port, commands, _, _):
        connection = configure(monkeypatch, port)
        io = VerificationIO(BoundContext(ctx.fastmcp, connection.instance_id, None), target)
        runner = VerificationRunner(io, VerificationProfile(test_mode="EditMode"), {})
        try:
            if kind == "tests":
                await runner.run_test_job("a" * 64, SimpleNamespace(window_id=None))
                if retire:
                    with pytest.raises(ConnectionError, match="verification_target_unavailable"):
                        await io.check()
            elif retire:
                with pytest.raises(ConnectionError, match="verification_target_unavailable"):
                    await io.freshness("if_needed", monotonic() + 5)
            else:
                evidence = await io.freshness("if_needed", monotonic() + 5)
                assert evidence["reason"] == "refresh_not_dispatched"
                assert evidence.get("compile_id") is None
                assert evidence.get("requested_compile_id") is None
            assert connection.send_command("ping", {}) == {"message": "pong"}
        finally:
            connection.disconnect()
    *previous, child = runner.report["children"]
    assert child["kind"] == kind and child["settled"] and child["dispatch"] == "refused"
    if kind == "compile":
        assert len(previous) == 1 and previous[0]["kind"] == "import" and not previous[0]["settled"]


@pytest.mark.asyncio
async def test_queue_shaped_business_error_does_not_settle_native_work(analysis_service):
    subject, ctx, quality, send = analysis_service
    send.return_value = {
        "success": False,
        "error": "Command queue capacity reached",
        "code": "command_queue_capacity",
        "data": {
            "reason": "command_queue_capacity",
            "execution": "not_started",
            "dispatch": "not_dispatched",
        },
    }
    response = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"], "wait_seconds": 2})
    (child,) = response["data"]["children"]
    assert not child["settled"] and child["job_id"] in quality.results.active


@pytest.mark.asyncio
async def test_refused_analysis_releases_slots_but_lost_acknowledgment_keeps_job(analysis_service):
    subject, ctx, quality, send = analysis_service
    options = {"paths": ["Assets/A.cs"], "wait_seconds": 2}
    quality.results.scope_bytes = 0
    for _ in range(2):
        response = await subject.execute(ctx, "run", options)
        (child,) = response["data"]["children"]
        assert child == {"kind": "analysis", "job_id": None, "settled": True, "dispatch": "refused"}
        assert response["data"]["native_settled"]
    assert not quality.jobs and not quality.results.active
    send.assert_not_awaited()

    quality.results.scope_bytes = quality.results.reservation_bytes
    send.side_effect = ConnectionError("acknowledgment lost")
    response = await subject.execute(ctx, "run", options)
    (child,) = response["data"]["children"]
    assert not response["data"]["native_settled"] and not child["settled"]
    assert child["job_id"] in quality.results.active
    send.assert_awaited_once()
    send.side_effect = None
    send.return_value = {
        "success": True,
        "data": {"job_id": child["job_id"], "terminal": True, "state": "failed"},
    }
    polled = await subject.execute(ctx, "status", {"run_id": response["data"]["run_id"]})
    assert polled["data"]["native_settled"]
    assert [call.args[3]["action"] for call in send.await_args_list] == ["analyze", "status"]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "refusal",
    ["verification_access", "quality_target", "rebound_owner", "rebound_generation", "final_fence"],
)
async def test_late_analysis_refusal_settles_before_native_send(
    analysis_service, service, monkeypatch, refusal
):
    subject, ctx, quality, send = analysis_service
    _, _, target, _ = service

    async def authorize(name, params):
        if name == "manage_script_quality" and params["action"] == "analyze":
            if refusal == "verification_access" and "options" in params:
                raise PermissionError("analysis permission revoked")
            if refusal == "final_fence" and "job_id" in params:
                raise PermissionError("analysis permission revoked before send")
        return lambda: None

    target.authorize_public = authorize
    if refusal == "quality_target":
        monkeypatch.setattr(
            "services.script_quality.service.capture_target",
            AsyncMock(side_effect=ConnectionError("target retired")),
        )
    elif refusal in {"rebound_owner", "rebound_generation"}:
        replacement = SimpleNamespace(**vars(target))
        replacement.scope = SimpleNamespace(
            key=("other", "p") if refusal == "rebound_owner" else target.scope.key,
            generation="changed" if refusal == "rebound_generation" else target.scope.generation,
        )
        monkeypatch.setattr(
            "services.script_quality.service.capture_target", AsyncMock(return_value=replacement)
        )
    for _ in range(3):
        response = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"], "wait_seconds": 2})
        (child,) = response["data"]["children"]
        assert child == {"kind": "analysis", "job_id": None, "settled": True, "dispatch": "refused"}
        assert response["data"]["native_settled"] and response["data"]["state"] == "incomplete"
    send.assert_not_awaited()
    assert not quality.jobs and not quality.results.active


@pytest.mark.asyncio
async def test_interrupted_analysis_send_retains_original_job_for_settlement(analysis_service):
    subject, ctx, quality, send = analysis_service
    sent = asyncio.Event()

    async def await_ack(*args, **kwargs):
        sent.set()
        await asyncio.Event().wait()

    send.side_effect = await_ack
    started = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"]})
    run_id = started["data"]["run_id"]
    await asyncio.wait_for(sent.wait(), 2)
    subject.tasks[run_id].cancel()
    await subject.tasks[run_id]
    (job_id,) = quality.results.active
    (child,) = subject.runners[run_id].report["children"]
    assert not child["settled"] and child["job_id"] == job_id
    send.side_effect = None
    send.return_value = {
        "success": True,
        "data": {"job_id": job_id, "terminal": True, "state": "failed"},
    }
    polled = await subject.execute(ctx, "status", {"run_id": run_id})
    assert polled["data"]["native_settled"]
    assert [call.args[3]["action"] for call in send.await_args_list] == ["analyze", "status"]


@pytest.mark.asyncio
async def test_abandoned_baselines_release_capacity_and_preserve_live_jobs(
    analysis_service, service, monkeypatch
):
    from .test_script_quality_service import native_completion

    subject, ctx, quality, send = analysis_service
    _, _, target, _ = service
    quality.results.reservation_bytes = 16384
    now = monotonic()
    monkeypatch.setattr("services.verification.service.monotonic", lambda: now)
    quality.results.clock = lambda: now
    states = {}

    async def native(*args, **kwargs):
        request = args[3]
        identity = request["job_id"]
        if request["action"] == "capture_baseline":
            states[identity] = "running"
        if states[identity] == "completed":
            return native_completion(identity)
        return {
            "success": True,
            "data": {
                "job_id": identity,
                "state": states[identity],
                "terminal": states[identity] == "failed",
            },
        }

    send.side_effect = native
    options = {"paths": ["Assets/A.cs"], "capture_baseline": True}
    abandoned = [(await subject.execute(ctx, "prepare", options))["data"] for _ in range(16)]
    assert (await subject.execute(ctx, "prepare", options))[
        "code"
    ] == "verification_preparation_capacity"
    first, *rest = abandoned
    for record in rest:
        states[record["baseline_id"]] = "failed"
    retained = rest[0]["baseline_id"]
    states[retained] = "completed"
    assert (await quality.execute(ctx, "status", {"job_id": retained}))["data"][
        "baseline_id"
    ] == retained
    now += 1801
    assert (await quality.execute(ctx, "status", {"job_id": retained}))[
        "code"
    ] == "analysis_expired_or_evicted"
    send.reset_mock()

    # A different principal or Editor process cannot poll the abandoned captures.
    target.scope.key = ("other", "p")
    assert (await subject.execute(ctx, "prepare", {"paths": ["Assets/B.cs"]}))["success"]
    target.scope.key = ("u", "p")
    target.resume_generation = None  # Absence is not evidence of a different process.
    await subject.execute(ctx, "prepare", {"paths": ["Assets/B.cs"]})
    send.assert_not_awaited()
    target.resume_generation = "process"

    admitted = await subject.execute(ctx, "prepare", options)
    assert admitted["success"], admitted
    assert not {r["preparation_id"] for r in rest} & subject.preparations.keys()
    assert first["preparation_id"] in subject.preparations
    pending = await subject.execute(ctx, "status", {"preparation_id": first["preparation_id"]})
    assert pending["success"] and not pending["data"]["ready"]
    states[first["baseline_id"]] = "completed"
    complete = await subject.execute(ctx, "status", {"preparation_id": first["preparation_id"]})
    assert complete["data"]["ready"]


@pytest.mark.asyncio
async def test_disconnected_baseline_request_is_reconciled_after_its_child_finishes(
    analysis_service, monkeypatch
):
    subject, ctx, quality, send = analysis_service
    sent = asyncio.Event()

    async def await_ack(*args, **kwargs):
        sent.set()
        await asyncio.Event().wait()

    send.side_effect = await_ack
    request = asyncio.create_task(
        subject.execute(ctx, "prepare", {"paths": ["Assets/A.cs"], "capture_baseline": True})
    )
    await asyncio.wait_for(sent.wait(), 2)
    request.cancel()
    with pytest.raises(asyncio.CancelledError):
        await request
    (job_id,) = quality.results.active
    (preparation,) = subject.preparations.values()
    assert preparation["baseline_id"] == job_id

    monkeypatch.setattr(
        "services.verification.service.monotonic", lambda: preparation["expires"] + 1
    )
    send.side_effect = None
    send.return_value = {
        "success": True,
        "data": {"job_id": job_id, "terminal": True, "state": "failed"},
    }
    assert (await subject.execute(ctx, "prepare", {"paths": ["Assets/B.cs"]}))["success"]
    assert preparation["preparation_id"] not in subject.preparations
    assert job_id not in quality.results.active
    assert [call.args[3]["action"] for call in send.await_args_list] == [
        "capture_baseline",
        "status",
    ]


@pytest.mark.asyncio
async def test_definitively_refused_baseline_releases_preparation(analysis_service):
    subject, ctx, quality, send = analysis_service
    send.return_value = {
        "success": False,
        "error": "script_quality_unavailable",
        "data": {"reason": "analysis_consent_required"},
    }
    response = await subject.execute(
        ctx, "prepare", {"paths": ["Assets/A.cs"], "capture_baseline": True}
    )
    assert response["success"] is False and response["settled"]
    assert not subject.preparations and not quality.results.active


@pytest.mark.asyncio
async def test_pending_baseline_reserves_capacity_while_native_capture_is_awaited(analysis_service):
    subject, ctx, _, send = analysis_service
    for _ in range(15):
        assert (await subject.execute(ctx, "prepare", {"paths": ["Assets/A.cs"]}))["success"]
    entered = asyncio.Event()
    release = asyncio.Event()

    async def native(*args, **kwargs):
        entered.set()
        await release.wait()
        return {"success": True, "data": {"job_id": args[3]["job_id"], "state": "queued"}}

    send.side_effect = native
    capture = asyncio.create_task(
        subject.execute(ctx, "prepare", {"paths": ["Assets/A.cs"], "capture_baseline": True})
    )
    try:
        await asyncio.wait_for(entered.wait(), 2)
        competing = await subject.execute(ctx, "prepare", {"paths": ["Assets/B.cs"]})
        assert competing.get("code") == "verification_preparation_capacity"
    finally:
        release.set()
        assert (await capture)["success"]


@pytest.mark.asyncio
async def test_prepare_freezes_profile_and_selection_without_running_stages(service):
    subject, ctx, target, native = service
    response = await subject.execute(
        ctx, "prepare", {"paths": ["Assets/A.cs"], "profile_id": "editmode-check"}
    )
    assert response["success"]
    data = response["data"]
    assert data["state"] == "pending" and data["ready"]
    assert data["profile"]["test_mode"] == "EditMode"
    assert [call.args[2] for call in native.await_args_list] == [
        "manage_verification",
        "get_project_info",
    ]
    target.scope.key = ("other", "p")
    hidden = await subject.execute(ctx, "status", {"preparation_id": data["preparation_id"]})
    assert hidden["code"] == "verification_not_found"


@pytest.mark.asyncio
async def test_report_identifies_actual_installed_components_and_target(service, monkeypatch):
    from core.server_build import ServerBuild

    subject, ctx, target, native = service
    monkeypatch.setattr(
        "services.verification.service.RUNNING_SERVER", ServerBuild("1.2", None, "server-process")
    )
    native.return_value["data"]["unityVersion"] = "2022.3.62f3"
    native.return_value["data"]["mcpPackage"] = {
        "name": "com.ykh09242.unity-mcp",
        "version": "9.0.0",
        "effectiveServerCommit": "b" * 40,
    }
    prepared = await subject.execute(ctx, "prepare", {"paths": ["Assets/A.cs"]})
    identity = prepared["data"]["installation"]
    assert identity["server"] == {
        "version": "1.2",
        "source_commit": None,
        "server_id": "server-process",
    }
    assert identity["project_scope"] == "p"
    assert identity["editor_generation"] == "process"
    assert identity["package"] == native.return_value["data"]["mcpPackage"]
    assert identity["unity_version"] == "2022.3.62f3"

    async def work(self):
        self.report.update(state="passed", source_token="starting-source")
        return self.report

    monkeypatch.setattr("services.verification.runner.VerificationRunner.run", work)
    report = await subject.execute(
        ctx, "run", {"preparation_id": prepared["data"]["preparation_id"], "wait_seconds": 1}
    )
    assert report["data"]["installation"] == identity
    assert report["data"]["source_token"] == "starting-source"
    target.scope.key = ("u", "second-project")
    refused = await subject.execute(ctx, "report", {"run_id": report["data"]["run_id"]})
    assert refused["code"] == "verification_not_found"


@pytest.mark.asyncio
async def test_repeated_run_uses_one_handle_and_server_restart_does_not_replay(
    service, monkeypatch
):
    subject, ctx, _, native = service
    prepared = await subject.execute(ctx, "prepare", {"paths": ["Assets/A.cs"]})
    identity = prepared["data"]["preparation_id"]
    release = asyncio.Event()

    async def work(self):
        await release.wait()
        return {"state": "incomplete", "native_settled": True, "stages": [], "children": []}

    monkeypatch.setattr("services.verification.runner.VerificationRunner.run", work)
    monkeypatch.setattr(
        "services.verification.service.VerificationIO.authorize_profile", AsyncMock()
    )
    first = await subject.execute(ctx, "run", {"preparation_id": identity})
    again = await subject.execute(ctx, "run", {"preparation_id": identity})
    assert first["data"]["run_id"] == again["data"]["run_id"]
    fresh = await VerificationService().execute(ctx, "run", {"preparation_id": identity})
    assert fresh["code"] == "verification_not_found"
    release.set()
    await asyncio.gather(*subject.tasks.values())


@pytest.mark.asyncio
async def test_direct_run_prepares_selection_and_wait_expiry_keeps_original_job(
    service, monkeypatch
):
    subject, ctx, _, native = service
    release = asyncio.Event()

    async def work(self):
        await release.wait()
        self.report.update(state="passed", native_settled=True)
        return self.report

    monkeypatch.setattr("services.verification.runner.VerificationRunner.run", work)
    monkeypatch.setattr(
        "services.verification.service.VerificationIO.authorize_profile", AsyncMock()
    )
    first = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"], "wait_seconds": 0.01})
    assert first["success"]
    report = first["data"]
    assert report["selection"] == {"paths": ["Assets/A.cs"]}
    assert report["state"] == "running"
    assert len(subject.tasks) == 1 and not next(iter(subject.tasks.values())).cancelled()
    again = await subject.execute(ctx, "run", {"preparation_id": report["preparation_id"]})
    assert again["data"]["run_id"] == report["run_id"]
    assert native.await_count == 2
    release.set()
    await asyncio.gather(*subject.tasks.values())
    terminal = await subject.execute(ctx, "status", {"run_id": report["run_id"]})
    assert terminal["data"]["state"] == "passed"


@pytest.mark.asyncio
@pytest.mark.parametrize("prepared", [False, True])
@pytest.mark.parametrize("oversized_field", ["selection", "installation"])
async def test_initial_report_limit_leaves_capacity_for_a_healthy_run(
    service, monkeypatch, prepared, oversized_field
):
    subject, ctx, _, native = service
    work = AsyncMock(return_value={"state": "passed", "native_settled": True})
    monkeypatch.setattr("services.verification.runner.VerificationRunner.run", work)
    subject.store.max_active_per_scope = 1
    paths = [
        f"Assets/{index:03d}_{'a' * 4082}.cs"
        for index in range(129 if oversized_field == "selection" else 126)
    ]
    if oversized_field == "installation":
        native.return_value["data"]["mcpPackage"] = {"description": "p" * 16_384}

    options = {"paths": paths}
    if prepared:
        result = await subject.execute(ctx, "prepare", options)
        options = {"preparation_id": result["data"]["preparation_id"]}

    refused = await subject.execute(ctx, "run", options)

    assert refused["code"] == "verification_report_limit"
    assert not subject.store.records and not subject.tasks and not subject.runners
    work.assert_not_awaited()
    if prepared:
        status = await subject.execute(ctx, "status", options)
        assert status["data"]["run_id"] is None
    else:
        assert not subject.preparations

    native.return_value["data"].pop("mcpPackage", None)
    healthy = await subject.execute(ctx, "run", {"paths": ["Assets/Healthy.cs"], "wait_seconds": 1})
    assert healthy["data"]["state"] == "passed"


@pytest.mark.asyncio
@pytest.mark.parametrize("interrupted", [False, True])
async def test_oversized_admitted_report_keeps_native_settlement_recoverable(
    service, monkeypatch, interrupted
):
    subject, ctx, target, _ = service
    subject.store.max_active_per_scope = 1
    child_id = "b" * 32
    emitted, resume = asyncio.Event(), asyncio.Event()
    quality = AsyncMock(
        return_value={"success": True, "data": {"job_id": child_id, "terminal": False}}
    )

    async def work(runner):
        child = {
            "kind": "analysis",
            "job_id": child_id,
            "settled": False,
            "dispatch": "acknowledged",
        }
        runner.report["children"].append(child)
        runner.report["latest_input_inventory"] = {"description": "x" * (512 * 1024)}
        try:
            runner.publish()
        finally:
            emitted.set()
        await resume.wait()
        if interrupted:
            raise asyncio.CancelledError
        child["settled"] = True
        runner.report["state"] = "passed"
        runner.publish()
        return runner.report

    monkeypatch.setattr("services.verification.runner.VerificationRunner.run", work)
    monkeypatch.setattr("services.verification.service.VerificationIO.quality", quality)
    started = await subject.execute(ctx, "run", {"paths": ["Assets/One.cs"]})
    run_id = started["data"]["run_id"]
    options = {"run_id": run_id}
    try:
        await emitted.wait()
        running = (await subject.execute(ctx, "report", options))["data"]
        assert running["state"] == "running"
        assert running["interruption"] == "verification_report_limit"
        assert running["native_settled"] is False
        assert running["children"][0]["job_id"] == child_id
        assert "latest_input_inventory" not in running
    finally:
        resume.set()
        await asyncio.gather(subject.tasks[run_id], return_exceptions=True)

    assert subject.tasks[run_id].exception() is None
    terminal = (await subject.execute(ctx, "status", options))["data"]
    assert terminal["state"] == "incomplete"
    assert terminal["interruption"] == "verification_report_limit"
    assert terminal["native_settled"] is not interrupted
    assert "latest_input_inventory" not in subject.runners[run_id].report
    if interrupted:
        assert not subject.store.records[run_id]["settled"]
        refused = await subject.execute(ctx, "run", {"paths": ["Assets/StillOwned.cs"]})
        assert refused["code"] == "verification_capacity"
        assert len(subject.preparations) == 1
        quality.return_value["data"].update(terminal=True, state="completed")
        recovered = (await subject.execute(ctx, "status", options))["data"]
        assert recovered["native_settled"] is True
    assert subject.store.records[run_id]["settled"]
    another = subject.store.create(target.scope.key, {"state": "running"})
    assert subject.store.read(another, target.scope.key)["state"] == "running"


@pytest.mark.asyncio
async def test_live_permission_union_is_checked_before_starting_any_background_work(
    service, monkeypatch
):
    subject, ctx, target, native = service
    prepared = await subject.execute(
        ctx, "prepare", {"paths": ["Assets/A.cs"], "profile_id": "playmode-check"}
    )

    async def authorize(name, params):
        if name == "run_tests":
            raise PermissionError("test denied")
        return lambda: None

    target.authorize_public = authorize
    with pytest.raises(PermissionError):
        await subject.execute(ctx, "run", {"preparation_id": prepared["data"]["preparation_id"]})
    assert not subject.tasks
    assert native.await_count == 2


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "generation,resume,owner,allowed",
    [
        ("generation", "process", ("u", "p"), True),
        ("after-reload", "process", ("u", "p"), True),
        ("after-restart", "other-process", ("u", "p"), False),
        ("generation", "process", ("other-user", "p"), False),
        ("generation", "process", ("u", "other-project"), False),
        ("after-reload", None, ("u", "p"), False),
    ],
)
async def test_edit_keeps_original_process_and_principal_across_deferred_start(
    service, monkeypatch, generation, resume, owner, allowed
):
    from services.verification import service as module

    subject, ctx, original, _ = service
    fresh = SimpleNamespace(
        scope=SimpleNamespace(key=owner, generation=generation),
        resume_generation=resume,
        is_current=lambda: True,
        authorize_public=None,
        public_available=None,
    )
    monkeypatch.setattr(module, "capture_target", AsyncMock(return_value=fresh))
    start = AsyncMock(return_value="a" * 32)
    monkeypatch.setattr(subject, "start_runner", start)
    monkeypatch.setattr(subject, "read", lambda *_: {"success": True, "data": {"run_id": "a" * 32}})
    result = await subject.start_edit(
        ctx,
        "Editor@project",
        paths=["Assets/A.cs"],
        expected_sources={"Assets/A.cs": {"bytes_sha256": "b" * 64}},
        original_target=original,
    )
    assert result["success"] is allowed
    assert start.await_count == int(allowed)
    if not allowed:
        assert result["code"] == "verification_editor_process_changed"


@pytest.mark.asyncio
@pytest.mark.parametrize("kind", ["analysis", "tests"])
async def test_late_observation_of_a_different_job_never_settles_retained_ownership(kind):
    subject = VerificationService()
    child = {"kind": kind, "job_id": "a" * 32, "settled": False}
    response = {
        "success": True,
        "data": {
            "job_id": "b" * 32,
            "state": "completed",
            "terminal": True,
            "status": "completed",
            "native_cleanup_pending": False,
        },
    }
    runner = SimpleNamespace(
        report={"children": [child]},
        io=SimpleNamespace(
            quality=AsyncMock(return_value=response), native=AsyncMock(return_value=response)
        ),
        publish=lambda: None,
    )
    await subject.observe_settlement(runner, monotonic() + 5, cancel=False)
    assert child["settled"] is False


@pytest.mark.asyncio
@pytest.mark.parametrize("case", ["matching", "foreign", "generation", "conflict_marker", "absent"])
async def test_late_compile_settlement_requires_the_selected_editor(service, case):
    from services.verification.service import BoundContext, VerificationIO
    from tests.test_compile_coordination_contract import COMPILE_ID, NATIVE_IDLE, native_evidence

    subject, ctx, target, send = service
    instance = "Fixture@" + "a" * 16
    target.resume_generation = "3" * 32
    owner = {"instance": instance, "generation": target.resume_generation}
    if case == "foreign":
        owner["instance"] = "Other@" + "b" * 16
    if case == "generation":
        owner["generation"] = "7" * 32
    send.return_value = {
        "success": True,
        "data": native_evidence("success"),
        "native_coordination": NATIVE_IDLE,
    }
    if case != "absent":
        send.return_value["editor_target"] = None if case == "conflict_marker" else owner
    child = {"kind": "compile", "job_id": COMPILE_ID, "settled": False}
    runner = SimpleNamespace(
        report={"children": [child]},
        io=VerificationIO(BoundContext(ctx.fastmcp, instance, None), target),
        publish=lambda: None,
    )
    await subject.observe_settlement(runner, monotonic() + 5, cancel=False)
    assert child["settled"] is (case in {"matching", "absent"})
    send.assert_awaited_once()
    assert send.await_args.args[1:4] == (instance, "get_compile_job", {"compile_id": COMPILE_ID})


@pytest.mark.asyncio
async def test_compile_owner_waits_for_release_then_settles_from_the_same_job():
    from tests.test_compile_coordination_contract import NATIVE_IDLE, native_evidence

    child = {"kind": "compile", "job_id": "a" * 32, "settled": False}
    response = {
        "success": True,
        "data": native_evidence("success"),
        "native_coordination": {
            "scope": "owned_request_pipeline_events",
            "phase": "pending",
            "reason": "native_job_active",
            "retryable": True,
            "recovery_action": "wait_for_pipeline_finish",
            "completion_requires": "matching_pipeline_finish_and_editor_quiescence",
        },
    }
    runner = SimpleNamespace(
        report={"children": [child]},
        io=SimpleNamespace(native=AsyncMock(return_value=response)),
        publish=lambda: None,
    )
    subject = VerificationService()
    await subject.observe_settlement(runner, monotonic() + 5, cancel=False)
    assert not child["settled"]
    response["native_coordination"].update(
        phase="finished", recovery_action="wait_for_editor_quiescence"
    )
    await subject.observe_settlement(runner, monotonic() + 5, cancel=False)
    assert not child["settled"]
    response["native_coordination"] = NATIVE_IDLE
    await subject.observe_settlement(runner, monotonic() + 5, cancel=False)
    assert child["settled"]


@pytest.mark.asyncio
@pytest.mark.parametrize("other_owner", [False, True])
@pytest.mark.parametrize(
    "reason,settled", [("interrupted_before_native_dispatch", True), ("result_unavailable", False)]
)
async def test_pre_dispatch_interruption_and_untracked_id_at_late_poll(
    other_owner, reason, settled
):
    from tests.test_compile_coordination_contract import COMPILE_ID, NATIVE_IDLE

    child = {"kind": "compile", "job_id": COMPILE_ID, "settled": False}
    coordination = dict(NATIVE_IDLE)
    if other_owner:
        coordination.update(
            phase="other_owned_reservation",
            reason="native_job_active",
            retryable=True,
            recovery_action="wait_for_source_preparation",
            recovery={
                "source": "owned_compilation",
                "phase": "preparing",
                "reason": "preparing_compilation",
                "mode": "recoverable",
                "message": "Preparing.",
                "job_id": "c" * 32,
            },
        )
    response = {
        "success": True,
        "data": {
            "schema_version": "unity-mcp/compile_job@1",
            "state": "finished",
            "compile_id": COMPILE_ID,
            "session_id": "b" * 32,
            "requested_at_unix_ms": 1 if settled else None,
            "attribution": "unconfirmed",
            "reason": reason,
        },
        "native_coordination": coordination,
    }
    runner = SimpleNamespace(
        report={"children": [child]},
        io=SimpleNamespace(native=AsyncMock(return_value=response)),
        publish=lambda: None,
    )
    subject = VerificationService()
    await subject.observe_settlement(runner, monotonic() + 5, cancel=False)
    assert child["settled"] is settled


@pytest.mark.asyncio
@pytest.mark.parametrize("current_evidence", [False, True])
async def test_verification_source_deadline_keeps_recovery_evidence_without_admitting_sources(
    service, monkeypatch, current_evidence
):
    from models.source_freshness import SourceFreshness, parse_freshness
    from models.verification import VerificationProfile
    from services.verification.runner import VerificationRunner
    from services.verification.service import BoundContext, VerificationIO
    from tests.test_source_freshness_contracts import current

    _, ctx, target, native = service
    io = VerificationIO(BoundContext(ctx.fastmcp, "Editor@project", None), target)
    runner = VerificationRunner(io, VerificationProfile(), {})
    compile_id, requested_id = "a" * 32, "b" * 32
    evidence = (
        parse_freshness(current())
        if current_evidence
        else SourceFreshness(
            reason="observation_deadline",
            compile_id=compile_id,
            requested_compile_id=requested_id,
            last_observed_reason="compilation_started",
        )
    )
    clock = [9.0]
    deadline = 10.0
    monkeypatch.setattr("services.verification.service.monotonic", lambda: clock[0])

    async def observe(*_args, **kwargs):
        assert kwargs["deadline"] == deadline
        clock[0] = deadline
        return evidence

    monkeypatch.setattr("services.verification.service.ensure_source_freshness", observe)

    if current_evidence:
        with pytest.raises(TimeoutError):
            await runner.observe("freshness", "if_needed", deadline)
    else:
        _, state = await runner.observe("freshness", "if_needed", deadline)
        assert state == "incomplete"
        stage = runner.report["stages"][0]
        assert stage["evidence"]["reason"] == "observation_deadline"
        assert stage["evidence"]["compile_id"] == compile_id
        assert stage["evidence"]["requested_compile_id"] == requested_id
        assert stage["evidence"]["last_observed_reason"] == "compilation_started"
    native.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("last_owner", ["other_source_only", "still_finishing", "released"])
async def test_source_preflight_accounts_for_each_child_using_its_own_response(
    service, monkeypatch, last_owner
):
    from models.verification import VerificationProfile
    from services.verification.runner import VerificationRunner
    from services.verification.service import BoundContext, VerificationIO
    from tests.test_compile_coordination_contract import NATIVE_IDLE, native_evidence
    from tests.test_source_freshness_contracts import current

    _, ctx, target, _ = service
    target.transport_generation = "selected"
    io = VerificationIO(BoundContext(ctx.fastmcp, "Editor@project", None), target)
    runner = VerificationRunner(io, VerificationProfile(), {})
    requests = []

    async def send(_fn, _instance, name, params, **_kwargs):
        assert _kwargs["_expected_generation"] == "selected"
        requests.append(name)
        if name == "refresh_unity":
            return {
                "success": True,
                "data": {
                    "refresh_triggered": params["compile"] == "none",
                    "compile_requested": params["compile"] == "request",
                },
            }
        if len(requests) < 5:
            return {"success": True, "source_freshness": {**current(), "status": "changed"}}
        reply = {"success": True, "source_freshness": current()}
        if last_owner != "other_source_only":
            proof = dict(NATIVE_IDLE)
            if last_owner == "still_finishing":
                proof.update(phase="finished", reason="native_job_active", retryable=True)
            reply.update(
                data={**native_evidence("success"), "compile_id": params["compile_id"]},
                native_coordination=proof,
            )
        return reply

    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", send)
    actual = await io.freshness("if_needed", monotonic() + 5)
    assert actual["status"] == "observed_current"
    children = runner.report["children"]
    assert len(children) == 2
    imported = children[0]
    compiled = children[1]
    assert imported["settled"] and imported["dispatch"] == "acknowledged"
    assert compiled["settled"] is (last_owner == "released")
    assert requests == [
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
        "refresh_unity",
        "get_compile_job",
    ]


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "case", ["matching", "legacy", "reconnect", "initial", "import", "compile", "finish"]
)
async def test_verification_binds_source_and_late_reads_to_the_negotiated_editor(
    service, monkeypatch, case
):
    from tests.test_compile_coordination_contract import NATIVE_IDLE, native_evidence
    from tests.test_source_freshness_contracts import current
    from transport import unity_transport

    subject, ctx, target, native = service
    instance = "Fixture@" + "a" * 16
    target.resume_generation = None if case == "legacy" else "3" * 32
    target.transport_generation = "socket-1"
    monkeypatch.setattr(
        "services.verification.service.get_unity_instance_from_context",
        AsyncMock(return_value=instance),
    )
    native.return_value["data"]["document"]["profiles"]["local"] = {
        "analysis_required": False,
        "impact": "off",
    }
    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: True)
    writes = []
    generations = []

    async def peer(selected, command, params, **options):
        assert selected == instance
        generations.append(options["_expected_generation"])
        envelope = {"status": "success"}
        if command == "refresh_unity":
            compiling = params["compile"] == "request"
            writes.append(params["compile"])
            data = {"refresh_triggered": not compiling, "compile_requested": compiling}
            if case != "legacy":
                # Both refresh replies can agree with each other and disagree with the owner.
                conflict = case == "import" or (case == "compile" and compiling)
                data["editor_target"] = {
                    "instance": instance,
                    "generation": "7" * 32 if conflict else target.resume_generation,
                }
            if case == "reconnect" and compiling:
                target.transport_generation = "socket-2"
                target.scope.generation = "socket-2:reloaded"
            return {**envelope, "result": {"success": True, "data": data}}
        assert command == "get_compile_job"
        reply = {"success": True, "source_freshness": current()}
        if len(writes) < 2:
            reply["source_freshness"]["status"] = "changed"
        else:
            reply.update(
                data={**native_evidence("success"), "compile_id": params["compile_id"]},
                native_coordination=NATIVE_IDLE,
            )
        if case == "initial" or case == "finish" and len(writes) == 2:
            envelope["editor_target"] = {"instance": instance, "generation": "7" * 32}
        return {**envelope, "result": reply}

    monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", peer)
    report = (
        await subject.execute(
            ctx, "run", {"profile_id": "local", "paths": ["Assets/X.cs"], "wait_seconds": 5}
        )
    )["data"]
    passed = case in {"matching", "legacy", "reconnect"}
    assert report["state"] == ("passed" if passed else "incomplete")
    assert report["native_settled"] is (passed or case == "initial")
    assert writes == {"initial": [], "import": ["none"]}.get(case, ["none", "request"])
    assert len(report["children"]) == len(writes)
    if case == "reconnect":
        assert generations == ["socket-1"] * 4 + ["socket-2"] * 2
    if not passed and writes:
        child = report["children"][-1]
        assert not child["settled"]
        assert child["dispatch"] == ("acknowledged" if case == "finish" else "unknown")
        if child["kind"] == "compile":
            # Reopen the retained report on a new socket to the same live process.
            target.transport_generation = "socket-3"
            target.scope.generation = "socket-3:reloaded"
            native.reset_mock()
            for generation in ("7" * 32, target.resume_generation):
                native.return_value = {
                    "success": True,
                    "editor_target": {"instance": instance, "generation": generation},
                    "data": {**native_evidence("success"), "compile_id": child["job_id"]},
                    "native_coordination": NATIVE_IDLE,
                }
                status = await subject.execute(ctx, "status", {"run_id": report["run_id"]})
                assert status["data"]["native_settled"] is (generation == target.resume_generation)
                assert status["data"]["state"] == "incomplete"
                assert native.await_args.args[2:] == (
                    "get_compile_job",
                    {"compile_id": child["job_id"]},
                )
                assert native.await_args.kwargs["_expected_generation"] == "socket-3"
            assert native.await_count == 2


@pytest.mark.asyncio
@pytest.mark.parametrize("stage", ["preflight", "late"])
@pytest.mark.parametrize("case", FAILED_OBSERVATIONS)
async def test_unconfirmed_compile_read_cannot_authorize_work_or_release_capacity(
    service, monkeypatch, stage, case
):
    from tests.test_compile_coordination_contract import NATIVE_IDLE, native_evidence
    from tests.test_source_freshness_contracts import current
    from transport import unity_transport

    subject, ctx, target, native = service
    subject.store.max_active_per_scope = 1
    instance = "Fixture@" + "a" * 16
    target.resume_generation = "3" * 32
    target.transport_generation = "socket-1"
    monkeypatch.setattr(
        "services.verification.service.get_unity_instance_from_context",
        AsyncMock(return_value=instance),
    )
    native.return_value["data"]["document"]["profiles"]["local"] = {
        "analysis_required": False,
        "impact": "off",
    }
    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: True)
    writes = []
    reads = []
    late_reads = []

    async def peer(selected, command, params, **options):
        assert selected == instance
        assert options["_expected_generation"] == target.transport_generation
        envelope = {"status": "success"}
        if command == "refresh_unity":
            writes.append(params["compile"])
            compiling = params["compile"] == "request"
            data = {"refresh_triggered": not compiling, "compile_requested": compiling}
            return {**envelope, "result": {"success": True, "data": data}}
        assert command == "get_compile_job"
        reads.append(params["compile_id"])
        reply = {"success": True, "source_freshness": current()}
        if len(writes) < 2:
            reply["source_freshness"]["status"] = "changed"
            if stage == "preflight":
                envelope.update(FAILED_OBSERVATIONS[case])
        else:
            reply.update(
                data={**native_evidence("success"), "compile_id": params["compile_id"]},
                native_coordination=NATIVE_IDLE,
            )
            if params.get("observe_source"):
                envelope["editor_target"] = {"instance": instance, "generation": "7" * 32}
            else:
                late_reads.append(params["compile_id"])
                if len(late_reads) <= 2:
                    envelope.update(FAILED_OBSERVATIONS[case])
        return {**envelope, "result": reply}

    monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", peer)
    options = {"profile_id": "local", "paths": ["Assets/X.cs"], "wait_seconds": 5}
    report = (await subject.execute(ctx, "run", options))["data"]
    assert report["state"] == "incomplete"
    if stage == "preflight":
        # Verification also samples final freshness with refresh_policy="never".
        assert len(set(reads)) == len(reads) == 2 and not writes and not report["children"]
        assert report["native_settled"] is True
        return
    child = report["children"][-1]
    assert child["dispatch"] == "acknowledged" and not child["settled"]
    assert writes == ["none", "request"]
    target.transport_generation = "socket-2"
    target.scope.generation = "socket-2:reloaded"
    monkeypatch.setattr(
        "services.verification.service.send_with_unity_instance",
        unity_transport.send_with_unity_instance,
    )
    for count in (1, 2, 3):
        status = await subject.execute(ctx, "status", {"run_id": report["run_id"]})
        assert status["data"]["native_settled"] is (count == 3)
        retained = subject.store.read(report["run_id"], target.scope.key)
        assert retained["children"][-1]["settled"] is (count == 3)
        assert retained["state"] == "incomplete"
        assert late_reads == [child["job_id"]] * count
        if count < 3:
            with monkeypatch.context() as patch:
                patch.setattr("services.verification.service.send_with_unity_instance", native)
                blocked = await subject.execute(ctx, "run", options)
                assert blocked["code"] == "verification_capacity"
    assert writes == ["none", "request"]
    assert subject.store.create(target.scope.key, {"state": "running"})


@pytest.mark.asyncio
async def test_late_pending_poll_cannot_reopen_a_settled_verification_child():
    child = {"kind": "analysis", "job_id": "a" * 32, "settled": False}
    entered, resume = asyncio.Event(), asyncio.Event()

    async def poll(*_args):
        terminal = entered.is_set()
        if not terminal:
            entered.set()
            await resume.wait()
        return {
            "success": True,
            "data": {
                "job_id": child["job_id"],
                "state": "completed" if terminal else "running",
                "terminal": terminal,
            },
        }

    runner = SimpleNamespace(
        report={"children": [child]}, io=SimpleNamespace(quality=poll), publish=lambda: None
    )
    service = VerificationService()
    first = asyncio.create_task(service.observe_settlement(runner, monotonic() + 5, cancel=False))
    await entered.wait()
    try:
        await service.observe_settlement(runner, monotonic() + 5, cancel=False)
        assert child["settled"]
    finally:
        resume.set()
        await first
    assert child["settled"]


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["cancel", "no_session", "http_disconnect", "stdio_disconnect"])
async def test_test_dispatch_admission_survives_async_authorization(service, monkeypatch, mode):
    from tests.test_verification_console import WindowIO
    from tests.test_verification_runner import freshness
    from services.verification.service import VerificationIO
    from transport.plugin_hub import PluginHub, NoUnitySessionError
    from transport.unity_transport import send_with_unity_instance
    from core.config import config

    subject, ctx, _, native = service
    window = WindowIO()
    monkeypatch.setattr(VerificationIO, "freshness", AsyncMock(return_value=freshness()))
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(
        PluginHub, "_resolve_session", AsyncMock(side_effect=NoUnitySessionError("none"))
    )
    if mode == "http_disconnect":
        from transport.plugin_hub import CommandNotDispatchedError

        monkeypatch.setattr(
            PluginHub,
            "_send_command_for_instance",
            AsyncMock(side_effect=CommandNotDispatchedError("disconnected")),
        )
    if mode == "stdio_disconnect":
        from transport.legacy import unity_connection as local

        monkeypatch.setattr(config, "transport_mode", "stdio")
        monkeypatch.setattr(
            local,
            "_select_connection",
            AsyncMock(side_effect=local._StdioTargetUnavailable("disconnected")),
        )
    profile = {
        "test_mode": "EditMode",
        "scene_save_policy": "save",
        "analysis_required": False,
        "impact": "off",
        "refresh_policy": "never",
    }
    issued = []

    async def dispatch(fn, instance, command, params, **kwargs):
        if command == "manage_verification":
            return {
                "success": True,
                "data": {
                    "byte_hash": "a" * 64,
                    "document": {"schema_version": 1, "profiles": {"local": profile}},
                },
            }
        if command == "get_project_info":
            return {"success": True, "data": {}}
        if command == "run_tests":
            issued.append(command)
            if mode != "cancel" and len(issued) <= 3:
                return await send_with_unity_instance(fn, instance, command, params, **kwargs)
        return await window.native(command, params, 0)

    native.side_effect = dispatch
    entered, release = asyncio.Event(), asyncio.Event()
    authorize = VerificationIO.authorize

    async def paused(self, name, params, deadline=None):
        target = await authorize(self, name, params, deadline)
        if name == "run_tests" and deadline and mode == "cancel":
            entered.set()
            await release.wait()
        return target

    monkeypatch.setattr(VerificationIO, "authorize", paused)
    options = {"profile_id": "local", "paths": ["Assets/X.cs"]}
    if mode == "cancel":
        run = await subject.execute(ctx, "run", options)
        identity = run["data"]["run_id"]
        await asyncio.wait_for(entered.wait(), 5)
        try:
            canceled = await subject.execute(ctx, "cancel", {"run_id": identity})
            assert canceled["success"]
        finally:
            release.set()
        await subject.tasks[identity]
        report = (await subject.execute(ctx, "status", {"run_id": identity}))["data"]
        assert not issued
        assert (
            report["state"] == "canceled"
            and report["cancel_requested"]
            and report["native_settled"]
        )
    else:
        for _ in range(3):
            run = await subject.execute(ctx, "run", {**options, "wait_seconds": 5})
            assert run["data"]["native_settled"], run
            assert run["data"]["children"][0]["dispatch"] == "refused"
        fourth = await subject.execute(ctx, "run", {**options, "wait_seconds": 5})
        assert fourth["success"] and len(issued) == 4
        assert len([1 for cmd, _ in window.calls if cmd == "run_tests"]) == 1


@pytest.mark.asyncio
async def test_same_terminal_analysis_without_collectible_result_releases_parent(analysis_service):
    subject, ctx, quality, send = analysis_service

    async def analysis(*args, **kwargs):
        p = args[3]
        return {
            "success": True,
            "data": {
                "job_id": p["job_id"],
                "state": "running" if p["action"] == "analyze" else "completed",
                "terminal": p["action"] == "status",
            },
        }

    send.side_effect = analysis
    for _ in range(3):
        response = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"], "wait_seconds": 1})
        report = response["data"]
        assert report["native_settled"] and report["state"] == "incomplete", response
        assert not quality.results.active


@pytest.mark.asyncio
async def test_evicted_preparation_never_redispatches_or_indexes_missing_task(analysis_service):
    subject, ctx, _, send = analysis_service

    async def matching_failure(*args, **kwargs):
        return {
            "success": True,
            "data": {"job_id": args[3]["job_id"], "state": "failed", "terminal": True},
        }

    send.side_effect = matching_failure
    prep = (await subject.execute(ctx, "prepare", {"paths": ["Assets/A.cs"]}))["data"]
    options = {"preparation_id": prep["preparation_id"]}
    run = await subject.execute(ctx, "run", {**options, "wait_seconds": 3})
    owner = subject.store.records[run["data"]["run_id"]]["owner"]
    for _ in range(16):
        other = subject.store.create(owner, {})
        subject.store.finish(other, owner, {"state": "passed"})
    count = send.await_count
    for wait in (0, 1):
        response = await subject.execute(ctx, "run", {**options, "wait_seconds": wait})
        assert response["code"] == "verification_not_found"
    assert send.await_count == count


@pytest.mark.asyncio
async def test_cancel_while_analysis_ack_is_lost_follows_owned_job_once(analysis_service):
    subject, ctx, _, send = analysis_service
    entered, release = asyncio.Event(), asyncio.Event()

    async def reply(*args, **kwargs):
        params = args[3]
        if params["action"] == "analyze":
            entered.set()
            await release.wait()
            raise ConnectionError("lost")
        return {
            "success": True,
            "data": {"job_id": params["job_id"], "terminal": False, "state": "running"},
        }

    send.side_effect = reply
    run = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"]})
    identity = run["data"]["run_id"]
    await asyncio.wait_for(entered.wait(), 5)
    try:
        await subject.execute(ctx, "cancel", {"run_id": identity})
    finally:
        release.set()
    await subject.tasks[identity]
    for _ in range(2):
        status = await subject.execute(ctx, "status", {"run_id": identity})
        assert not status["data"]["native_settled"]
    calls = [call.args[3] for call in send.await_args_list]
    assert [p["action"] for p in calls] == ["analyze", "cancel", "status", "status"]
    assert len({p["job_id"] for p in calls}) == 1


@pytest.mark.asyncio
async def test_running_analysis_cannot_claim_local_failure_settlement():
    child = {"kind": "analysis", "job_id": "a" * 32, "settled": False}
    poll = AsyncMock(
        return_value={
            "success": True,
            "settled": True,
            "settled_job_id": child["job_id"],
            "data": {"state": "running", "terminal": False, "job_id": child["job_id"]},
        }
    )
    runner = SimpleNamespace(
        report={"children": [child]}, io=SimpleNamespace(quality=poll), publish=lambda: None
    )
    await VerificationService().observe_settlement(runner, monotonic() + 1, cancel=False)
    assert not child["settled"]


@pytest.mark.asyncio
async def test_waiting_status_returns_not_found_after_concurrent_settlement_eviction(
    analysis_service,
):
    subject, ctx, _, send = analysis_service
    send.side_effect = ConnectionError("lost")
    run = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"], "wait_seconds": 2})
    identity = run["data"]["run_id"]
    owner = subject.store.records[identity]["owner"]
    runner = subject.runners[identity]
    entered, resume = asyncio.Event(), asyncio.Event()

    async def poll(action, params, deadline):
        if not entered.is_set():
            entered.set()
            await resume.wait()
        return {
            "success": True,
            "data": {"job_id": params["job_id"], "terminal": True, "state": "failed"},
        }

    runner.io.quality = poll
    options = {"run_id": identity}
    first = asyncio.create_task(subject.execute(ctx, "status", options))
    await asyncio.wait_for(entered.wait(), 5)
    try:
        assert (await subject.execute(ctx, "status", options))["data"]["native_settled"]
        for _ in range(16):
            other = subject.store.create(owner, {})
            subject.store.finish(other, owner, {"state": "passed"})
    finally:
        resume.set()
    assert (await first)["code"] == "verification_not_found"
    send.assert_awaited_once()


@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["http", "stdio"])
@pytest.mark.parametrize("timeout", [True, False])
async def test_local_scheduler_admission_refusal_is_transport_owned(monkeypatch, mode, timeout):
    from transport.plugin_hub import PluginHub
    from transport.native_arbitration import VerifiedNotDispatched
    from services.registry.operation_scheduler import OperationScopeChanged
    from services.registry import operation_invocation
    from services.registry import operation_target
    from transport.legacy import unity_connection as local
    from core.config import config

    monkeypatch.setattr(config, "transport_mode", mode)

    def refuse(*args, **kwargs):
        if timeout:
            raise TimeoutError()
        raise OperationScopeChanged()

    if mode == "http":
        monkeypatch.setattr(PluginHub, "_send_command_response", refuse)
        result = await PluginHub.send_command("session", "run_tests", {})
    else:
        connection = SimpleNamespace(session_generation=None)
        monkeypatch.setattr(local, "_select_connection", AsyncMock(return_value=connection))
        monkeypatch.setattr(operation_target, "capture_stdio_target", lambda connection: object())
        monkeypatch.setattr(operation_invocation, "admission_for", refuse)
        result = await local.async_send_command_with_retry(
            "run_tests", {}, _preserve_queue_refusal=True
        )
    assert isinstance(result, VerifiedNotDispatched), result
    assert not result["success"]


@pytest.mark.asyncio
@pytest.mark.parametrize("kind", ["analysis", "tests", "editor_scenario"])
async def test_cancel_retries_after_preflight_failure_but_never_after_send(
    service, monkeypatch, kind
):
    from services.verification.runner import VerificationRunner
    from services.verification.service import VerificationIO
    from services.script_quality import service as quality_module
    from transport.native_arbitration import VerifiedNotDispatched

    _, ctx, target, send = service
    ctx.instance = "Editor@project"
    ctx.user_id = None
    io = VerificationIO(ctx, target)
    io.authorize = AsyncMock(side_effect=[ConnectionError("preflight"), target, target])
    from models.verification import VerificationProfile

    runner = VerificationRunner(io, VerificationProfile(), {})
    identity = "a" * 32
    child = {"kind": kind, "job_id": identity}
    if kind == "analysis":
        monkeypatch.setattr(
            quality_module, "get_unity_instance_from_context", AsyncMock(return_value=ctx.instance)
        )
        monkeypatch.setattr(quality_module, "capture_target", AsyncMock(return_value=target))
        quality = ctx.fastmcp._script_quality_service = quality_module.ScriptQualityService()
        quality.jobs[identity] = SimpleNamespace(
            owner=target.scope.key, retained=False, observation=None, terminal=False
        )
        monkeypatch.setattr(quality_module, "send_with_unity_instance", send)
    send.side_effect = [
        VerifiedNotDispatched(success=False, error="full"),
        ConnectionError("lost acknowledgment"),
    ]
    deadline = monotonic() + 5
    with pytest.raises(ConnectionError):
        await runner.cancel_child(child, deadline)
    send.assert_not_awaited()
    assert not child.get("cancel_sent")
    await runner.cancel_child(child, deadline)
    assert not child.get("cancel_sent")
    try:
        await runner.cancel_child(child, deadline)
    except ConnectionError:
        assert kind != "analysis"
    assert child["cancel_sent"]
    await runner.cancel_child(child, deadline)
    assert send.await_count == 2
    assert all(call.args[3]["job_id"] == identity for call in send.await_args_list)


@pytest.mark.asyncio
@pytest.mark.parametrize("dispatched", [False, True])
async def test_instance_timeout_does_not_erase_dispatch_evidence(monkeypatch, dispatched):
    from transport.plugin_hub import PluginHub
    from transport.native_arbitration import VerifiedNotDispatched

    async def timeout(*args, budget, **kwargs):
        budget.dispatched = dispatched
        raise TimeoutError()

    monkeypatch.setattr(PluginHub, "_send_command_for_instance", timeout)
    response = await PluginHub.send_command_for_instance("Editor@project", "run_tests", {})
    assert isinstance(response, VerifiedNotDispatched) is not dispatched
    assert not response["success"]


@pytest.mark.asyncio
@pytest.mark.parametrize("timeout", [0, 0.1])
async def test_transport_timeout_before_remote_lease_never_reserves_a_child(monkeypatch, timeout):
    from transport import unity_transport
    from transport.native_arbitration import VerifiedNotDispatched, wait_for_dispatch

    monkeypatch.setattr(unity_transport.config, "transport_mode", "http")
    monkeypatch.setattr(unity_transport.config, "http_remote_hosted", True)
    entered = asyncio.Event()

    async def blocked(_user_id):
        entered.set()
        await asyncio.Event().wait()

    monkeypatch.setattr(unity_transport, "require_credential_lease", blocked)
    sender = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(unity_transport.PluginHub, "send_command_for_instance", sender)
    for _ in range(3):
        reply = await wait_for_dispatch(
            unity_transport.send_with_unity_instance(None, "Editor@project", "run_tests", {}),
            timeout,
            command="run_tests",
            starting=True,
            on_refusal=None,
        )
        assert isinstance(reply, VerifiedNotDispatched)
    assert entered.is_set() == (timeout > 0)
    sender.assert_not_awaited()
    lease = SimpleNamespace(user_id="owner", check=AsyncMock())
    monkeypatch.setattr(unity_transport, "require_credential_lease", AsyncMock(return_value=lease))
    assert (
        await wait_for_dispatch(
            unity_transport.send_with_unity_instance(None, "Editor@project", "run_tests", {}),
            5,
            command="run_tests",
            starting=True,
            on_refusal=None,
        )
    )["success"]
    sender.assert_awaited_once()


@pytest.mark.asyncio
async def test_recovered_children_outlive_analysis_history(analysis_service):
    subject, ctx, quality, send = analysis_service
    send.side_effect = ConnectionError("response lost")
    interrupted = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"], "wait_seconds": 5})
    run = interrupted["data"]["run_id"]
    job = next(iter(quality.jobs))
    send.side_effect = None
    send.return_value = {
        "success": True,
        "data": {"state": "failed", "terminal": True, "job_id": job},
    }
    await quality.execute(ctx, "status", {"job_id": job})
    send.return_value = {
        "success": False,
        "error": "script_quality_unavailable",
        "data": {"reason": "analysis_host_update_required"},
    }
    for _ in range(512):
        await quality.execute(ctx, "analyze", {"paths": ["Assets/A.cs"]})
    assert job not in quality.jobs
    assert all(
        "paths" not in vars(j) and not getattr(j, "options", {}).get("paths")
        for j in quality.jobs.values()
    )
    result = await subject.execute(ctx, "status", {"run_id": run})
    assert result["data"]["native_settled"]


@pytest.mark.asyncio
async def test_implicit_preparation_released_when_reselection_fails(service, monkeypatch):
    subject, ctx, target, _ = service

    async def capture(*_args, **_kwargs):
        return None if subject.preparations else target

    monkeypatch.setattr("services.verification.service.capture_target", capture)
    for _ in range(17):
        assert (await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"]}))[
            "code"
        ] == "verification_target_unavailable"
        assert not subject.preparations and not subject.tasks
    explicit = await subject.execute(ctx, "prepare", {"paths": ["Assets/A.cs"]})
    key = explicit["data"]["preparation_id"]
    await subject.execute(ctx, "run", {"preparation_id": key})
    assert key in subject.preparations


@pytest.mark.asyncio
async def test_finished_runner_releases_project_context(analysis_service):
    import gc
    import weakref
    from transport.local_project_context import local_project_context

    subject, ctx, _, send = analysis_service
    send.return_value = {
        "success": False,
        "error": "script_quality_unavailable",
        "data": {"reason": "analysis_host_update_required"},
    }

    class Marker:
        pass

    ws = Marker()
    ref = weakref.ref(ws)
    token = local_project_context.set(SimpleNamespace(selection=SimpleNamespace(websocket=ws)))
    try:
        await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"], "wait_seconds": 5})
    finally:
        local_project_context.reset(token)
    del ws, token
    await asyncio.sleep(0)
    gc.collect()
    assert subject.tasks and ref() is None


@pytest.mark.asyncio
@pytest.mark.parametrize("baseline", [False, True])
@pytest.mark.parametrize("evicted", [False, True])
async def test_terminal_proof_survives_short_native_history(analysis_service, baseline, evicted):
    subject, ctx, quality, send = analysis_service
    send.side_effect = ConnectionError("lost")
    args = {"paths": ["Assets/A.cs"]}
    if baseline:
        args["capture_baseline"] = True
    else:
        args["wait_seconds"] = 5
    await subject.execute(ctx, "prepare" if baseline else "run", args)
    key = next(iter(quality.jobs))
    send.side_effect = None
    send.return_value = {
        "success": True,
        "data": {"job_id": key, "state": "failed", "terminal": True},
    }
    await quality.execute(ctx, "status", {"job_id": key})
    if evicted:
        del quality.jobs[key]
    send.return_value = {
        "success": True,
        "data": {"job_id": key, "state": "unavailable", "terminal": True},
    }
    if baseline:
        prep = next(iter(subject.preparations))
        await subject.execute(ctx, "status", {"preparation_id": prep})
        assert subject.preparations[prep].get("failed")
    else:
        report = await subject.execute(ctx, "status", {"run_id": next(iter(subject.runners))})
        assert report["data"]["native_settled"]


@pytest.mark.asyncio
async def test_new_editor_reclaims_abandoned_analyses_and_baseline_without_replay(
    analysis_service, service
):
    subject, ctx, quality, send = analysis_service
    _, _, target, _ = service
    send.side_effect = ConnectionError("lost")
    options = {"paths": ["Assets/A.cs"], "wait_seconds": 2}
    ids = [(await subject.execute(ctx, "run", options))["data"]["run_id"] for _ in range(2)]
    assert (await subject.execute(ctx, "run", options))["code"] == "verification_capacity"
    await subject.execute(ctx, "prepare", {"paths": ["Assets/A.cs"], "capture_baseline": True})
    assert len(quality.results.active) == 3
    target.resume_generation = None
    await subject.execute(ctx, "profiles", {})
    assert len(quality.results.active) == 3
    target.resume_generation = "next-process"
    await subject.execute(ctx, "profiles", {})
    assert not quality.results.active
    assert not subject.preparations
    for identity in ids:
        report = (await subject.execute(ctx, "status", {"run_id": identity}))["data"]
        assert (
            report["native_settled"]
            and report["children"][0]["settlement"] == "editor_process_ended"
        )
        assert report["state"] == "incomplete"
    assert send.await_count == 3
    assert (await subject.execute(ctx, "run", options))["success"]


@pytest.mark.asyncio
async def test_unknown_import_requires_a_later_successful_command_on_its_bound_process(
    service, monkeypatch
):
    from services.verification.service import VerificationIO

    subject, ctx, _, send = service

    async def lost(io, policy, deadline):
        io.on_refresh({})
        raise ConnectionError("lost import")

    monkeypatch.setattr(VerificationIO, "freshness", lost)
    result = await subject.execute(ctx, "run", {"paths": ["Assets/A.cs"], "wait_seconds": 2})
    assert not result["data"]["native_settled"]
    opts = {"run_id": result["data"]["run_id"]}
    send.reset_mock()
    send.return_value = {"success": False}
    assert not (await subject.execute(ctx, "status", opts))["data"]["native_settled"]
    send.return_value = {"success": True, "data": {"unityVersion": "6000"}}
    report = (await subject.execute(ctx, "status", opts))["data"]
    assert (
        report["native_settled"]
        and report["children"][0]["settlement"] == "subsequent_editor_command"
    )
    assert report["state"] == "incomplete"
    assert [call.args[2] for call in send.await_args_list] == ["get_project_info"] * 2


@pytest.mark.asyncio
async def test_late_test_job_settlement_waits_for_confirmed_delivery():
    from tests.test_verification_runner import IO
    from transport.command_resume import completed_delivery_error

    subject = VerificationService()
    data = IO().tests
    child = {"kind": "tests", "job_id": data["job_id"], "settled": False}
    reply = {"success": True, "data": data}
    delivery = completed_delivery_error("get_test_job", "result_payload_limit")["data"]
    invalid = [
        {"status": "success", "dispatch": "unknown", "result": reply},
        {"status": "success", "data": {"job_id": "other"}, "result": reply},
        {"status": "success", "data": {"execution": "not_started"}, "result": reply},
        {"status": "success", "data": delivery, "result": reply},
        {"success": True, "data": {**data, **delivery}},
        {
            "success": True,
            "data": {**data, "native_control": {**data["native_control"], "job_id": "other"}},
        },
    ]
    runner = SimpleNamespace(
        report={"children": [child]},
        io=SimpleNamespace(
            native=AsyncMock(
                side_effect=[
                    *invalid,
                    {"status": "success", "data": {"job_id": data["job_id"]}, "result": reply},
                ]
            )
        ),
        publish=lambda: None,
    )
    for settled in [False] * len(invalid) + [True, True]:
        await subject.observe_settlement(runner, monotonic() + 5, cancel=False)
        assert child["settled"] is settled
        assert runner.io.native.await_args.args[1] == {"job_id": data["job_id"]}
    assert runner.io.native.await_count == len(invalid) + 1
