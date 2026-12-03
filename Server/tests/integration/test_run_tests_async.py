from unittest.mock import AsyncMock

import pytest

from models.models import MCPResponse

from .test_helpers import DummyContext


@pytest.fixture(autouse=True)
def current_source_admission(monkeypatch):
    # These cases isolate test-job forwarding; source admission has separate
    # transport and refusal tests in test_source_freshness_preflight.
    from models.source_freshness import parse_freshness
    from services import source_freshness
    from tests.test_source_freshness_contracts import current

    monkeypatch.setattr(
        source_freshness,
        "ensure_source_freshness",
        AsyncMock(return_value=parse_freshness(current())),
    )


@pytest.mark.asyncio
async def test_run_tests_async_forwards_params(monkeypatch):
    from services.tools.run_tests import run_tests

    captured = {}

    async def fake_send_with_unity_instance(
        send_fn, unity_instance, command_type, params, **kwargs
    ):
        captured["command_type"] = command_type
        captured["params"] = params
        return {
            "success": True,
            "data": {"job_id": "abc123", "status": "running", "mode": "EditMode"},
        }

    import services.tools.run_tests as mod

    monkeypatch.setattr(
        mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance
    )

    resp = await run_tests(
        DummyContext(),
        mode="EditMode",
        test_names="MyNamespace.MyTests.TestA",
        include_details=True,
    )
    assert captured["command_type"] == "run_tests"
    assert captured["params"]["mode"] == "EditMode"
    assert captured["params"]["testNames"] == ["MyNamespace.MyTests.TestA"]
    assert captured["params"]["includeDetails"] is True
    assert resp.success is True
    assert resp.data is not None
    assert resp.data.job_id == "abc123"


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "selector", ["test_names", "group_names", "category_names", "assembly_names"]
)
@pytest.mark.parametrize(
    "empty",
    [
        [],
        "  ",
        ["", " "],
        "[]",
        ['["", " "]'],
        ["", "[]"],
        "['', ' ']",
        "['', /* empty */ ]",
        r"['\u0020', '\t',]",
        "[// no names\n]",
    ],
)
async def test_explicit_empty_selector_never_starts_or_refreshes_tests(
    monkeypatch, selector, empty
):
    import services.tools.run_tests as mod

    gate = AsyncMock(return_value=None)
    sender = AsyncMock(
        return_value={"success": True, "data": {"job_id": "unexpected", "status": "running"}}
    )
    monkeypatch.setattr(mod, "preflight", gate)
    monkeypatch.setattr(mod.unity_transport, "send_with_unity_instance", sender)
    select_target = AsyncMock(side_effect=AssertionError("empty filters do not select an Editor"))
    monkeypatch.setattr(mod, "get_unity_instance_from_context", select_target)

    response = await mod.run_tests(DummyContext(), **{selector: empty})

    assert response.success is False
    assert selector in response.error
    assert response.data["test_job_created"] is False
    gate.assert_not_awaited()
    sender.assert_not_awaited()
    select_target.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("supplied", "expected"),
    [
        (["", "MyTests.One", " "], ["MyTests.One"]),
        ('["One", "Two"]', ['["One", "Two"]']),
        ('["[]"]', ['["[]"]']),
        ("[ABC]", ["[ABC]"]),
        ("['One', /* note */ 'Two',]", ["['One', /* note */ 'Two',]"]),
        ("['//literal']", ["['//literal']"]),
        ("['an\\'escaped quote']", ["['an\\'escaped quote']"]),
    ],
)
async def test_test_selectors_keep_nonblank_members_and_omit_unspecified_filters(
    monkeypatch, supplied, expected
):
    import services.tools.run_tests as mod

    sender = AsyncMock(
        return_value={"success": True, "data": {"job_id": "filtered", "status": "running"}}
    )
    monkeypatch.setattr(mod, "preflight", AsyncMock(return_value=None))
    monkeypatch.setattr(mod.unity_transport, "send_with_unity_instance", sender)

    result = await mod.run_tests(DummyContext(), group_names=supplied)

    assert result.success
    params = sender.await_args.args[3]
    assert params["groupNames"] == expected
    assert not {"testNames", "categoryNames", "assemblyNames"} & params.keys()


@pytest.mark.asyncio
@pytest.mark.parametrize("policy", ["preserve", "save"])
async def test_run_tests_policy_requires_an_option_aware_editor(monkeypatch, policy):
    import services.tools.run_tests as mod

    sender = AsyncMock(
        return_value={
            "success": True,
            "data": {"job_id": "j", "status": "running", "scene_save_policy": policy},
        }
    )
    monkeypatch.setattr(mod, "preflight", AsyncMock(return_value=None))
    monkeypatch.setattr(mod.unity_transport, "send_with_unity_instance", sender)
    response = await mod.run_tests(DummyContext(), scene_save_policy=policy)
    assert sender.await_args.args[3]["mode"] == {"name": "EditMode", "scene_save_policy": policy}
    assert response.data.scene_save_policy == policy


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "arguments",
    [
        {"case_id": "id:7"},
        {"snapshot": "a" * 32},
        {"case_id": "id:7", "snapshot": "expired"},
        {"case_id": "id:7", "snapshot": "a" * 32, "test_names": "Fixture.Same"},
    ],
)
async def test_incomplete_or_mixed_case_selector_is_refused_before_editor(monkeypatch, arguments):
    import services.tools.run_tests as mod

    gate = AsyncMock(side_effect=AssertionError("Invalid selection reached preflight."))
    monkeypatch.setattr(mod, "preflight", gate)
    result = await mod.run_tests(DummyContext(), **arguments)
    assert not result.success and result.data["test_job_created"] is False
    gate.assert_not_awaited()


@pytest.mark.asyncio
async def test_case_selector_uses_version_guarded_mode(monkeypatch):
    import services.tools.run_tests as mod

    sender = AsyncMock(return_value={"success": True, "data": {"job_id": "j", "status": "running"}})
    monkeypatch.setattr(mod, "preflight", AsyncMock(return_value=None))
    monkeypatch.setattr(mod.unity_transport, "send_with_unity_instance", sender)
    result = await mod.run_tests(DummyContext(), mode="PlayMode", case_id="id:4", snapshot="b" * 32)
    assert result.success
    assert sender.await_args.args[3]["mode"] == {
        "name": "PlayMode",
        "snapshot": "b" * 32,
        "case_id": "id:4",
    }


@pytest.mark.asyncio
async def test_run_tests_forwards_init_timeout(monkeypatch):
    from services.tools.run_tests import run_tests

    captured = {}

    async def fake_send_with_unity_instance(
        send_fn, unity_instance, command_type, params, **kwargs
    ):
        captured["params"] = params
        return {
            "success": True,
            "data": {"job_id": "abc123", "status": "running", "mode": "PlayMode"},
        }

    import services.tools.run_tests as mod

    monkeypatch.setattr(
        mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance
    )

    resp = await run_tests(
        DummyContext(),
        mode="PlayMode",
        init_timeout=120000,
    )
    assert captured["params"]["initTimeout"] == 120000
    assert resp.success is True


@pytest.mark.asyncio
async def test_run_tests_omits_init_timeout_when_none(monkeypatch):
    from services.tools.run_tests import run_tests

    captured = {}

    async def fake_send_with_unity_instance(
        send_fn, unity_instance, command_type, params, **kwargs
    ):
        captured["params"] = params
        return {
            "success": True,
            "data": {"job_id": "abc123", "status": "running", "mode": "EditMode"},
        }

    import services.tools.run_tests as mod

    monkeypatch.setattr(
        mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance
    )

    resp = await run_tests(DummyContext(), mode="EditMode")
    assert "initTimeout" not in captured["params"]
    assert resp.success is True


@pytest.mark.asyncio
async def test_run_tests_rejects_negative_init_timeout():
    from services.tools.run_tests import run_tests

    resp = await run_tests(DummyContext(), mode="EditMode", init_timeout=-1)
    assert resp.success is False
    assert "init_timeout" in resp.error


@pytest.mark.asyncio
async def test_run_tests_rejects_zero_init_timeout():
    from services.tools.run_tests import run_tests

    resp = await run_tests(DummyContext(), mode="EditMode", init_timeout=0)
    assert resp.success is False
    assert "init_timeout" in resp.error


@pytest.mark.asyncio
async def test_run_tests_clear_stuck_forwards_only_the_flag(monkeypatch):
    from services.tools.run_tests import run_tests

    captured = {}

    async def fake_send_with_unity_instance(
        send_fn, unity_instance, command_type, params, **kwargs
    ):
        captured["command_type"] = command_type
        captured["params"] = params
        return {"success": True, "message": "Stuck job cleared.", "data": {"cleared": True}}

    import services.tools.run_tests as mod

    monkeypatch.setattr(
        mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance
    )

    resp = await run_tests(DummyContext(), clear_stuck=True)

    # C# reads @params["clear_stuck"] verbatim (RunTests.cs:23), so the key must stay snake_case.
    assert captured["command_type"] == "run_tests"
    assert captured["params"] == {"clear_stuck": True}
    assert resp.success is True
    assert resp.data == {"cleared": True}


@pytest.mark.asyncio
async def test_run_tests_clear_stuck_bypasses_preflight(monkeypatch):
    """#1272: preflight(requires_no_tests=True) would reject the call that clears the job blocking it."""
    from services.tools.run_tests import run_tests

    async def fake_send_with_unity_instance(
        send_fn, unity_instance, command_type, params, **kwargs
    ):
        return {"success": True, "message": "Stuck job cleared.", "data": {"cleared": True}}

    async def exploding_preflight(*args, **kwargs):
        raise AssertionError("clear_stuck must short-circuit before preflight")

    import services.tools.run_tests as mod

    monkeypatch.setattr(
        mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance
    )
    monkeypatch.setattr(mod, "preflight", exploding_preflight)

    resp = await run_tests(DummyContext(), clear_stuck=True)
    assert resp.success is True


@pytest.mark.asyncio
async def test_run_tests_clear_stuck_ignores_invalid_init_timeout(monkeypatch):
    """Recovery must be unconditional: an unrelated bad arg must not block clearing."""
    from services.tools.run_tests import run_tests

    async def fake_send_with_unity_instance(
        send_fn, unity_instance, command_type, params, **kwargs
    ):
        return {"success": True, "message": "Stuck job cleared.", "data": {"cleared": True}}

    import services.tools.run_tests as mod

    monkeypatch.setattr(
        mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance
    )

    resp = await run_tests(DummyContext(), clear_stuck=True, init_timeout=0)
    assert resp.success is True


@pytest.mark.asyncio
async def test_run_tests_without_clear_stuck_still_preflights(monkeypatch):
    from services.tools.run_tests import run_tests

    calls = []

    async def fake_send_with_unity_instance(
        send_fn, unity_instance, command_type, params, **kwargs
    ):
        return {
            "success": True,
            "data": {"job_id": "abc123", "status": "running", "mode": "EditMode"},
        }

    async def recording_preflight(*args, **kwargs):
        calls.append(kwargs)
        return None

    import services.tools.run_tests as mod

    monkeypatch.setattr(
        mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance
    )
    monkeypatch.setattr(mod, "preflight", recording_preflight)

    resp = await run_tests(DummyContext(), mode="EditMode")
    assert len(calls) == 1
    assert calls[0]["requires_no_tests"] is True
    assert resp.success is True


@pytest.mark.asyncio
async def test_get_test_job_forwards_job_id(monkeypatch):
    from services.tools.run_tests import get_test_job

    captured = {}

    async def fake_send_with_unity_instance(
        send_fn, unity_instance, command_type, params, **kwargs
    ):
        captured["command_type"] = command_type
        captured["params"] = params
        return {
            "success": True,
            "data": {"job_id": params["job_id"], "status": "running", "mode": "EditMode"},
        }

    import services.tools.run_tests as mod

    monkeypatch.setattr(
        mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance
    )

    resp = await get_test_job(DummyContext(), job_id="job-1")
    assert captured["command_type"] == "get_test_job"
    assert captured["params"]["job_id"] == "job-1"
    assert resp.success is True
    assert resp.data is not None
    assert resp.data.job_id == "job-1"


@pytest.mark.asyncio
@pytest.mark.parametrize("operation", ["start", "clear", "poll", "wait"])
async def test_test_tools_report_structured_stdio_reload_state(monkeypatch, operation):
    import services.tools.run_tests as mod
    from core.config import config

    # Given: the real stdio transport forwards a structured reload failure.
    monkeypatch.setattr(config, "transport_mode", "stdio")
    failure = MCPResponse(
        success=False,
        error="Unity is reloading; please retry",
        hint="retry",
        data={"reason": "reloading", "retry_after_ms": 250},
    )
    sender = AsyncMock(return_value=failure)
    monkeypatch.setattr(mod, "async_send_command_with_retry", sender)
    monkeypatch.setattr(mod, "preflight", AsyncMock(return_value=None))

    # When: a test tool receives the transport failure.
    if operation in ("start", "clear"):
        response = await mod.run_tests(DummyContext(), clear_stuck=operation == "clear")
    else:
        response = await mod.get_test_job(
            DummyContext(),
            "job-1",
            wait_timeout=1 if operation == "wait" else None,
        )

    # Then: one-shot calls preserve the native failure; a bounded wait reports
    # unavailable observation rather than treating a reload as a failed test run.
    if operation == "wait":
        assert not response.success and response.hint == "retry"
        assert response.data == {
            "reason": "reloading",
            "job_id": "job-1",
            "job_status": "unknown",
            "status": "unavailable",
            "last_known_status": False,
            "next_action": "poll_same_job",
            "retry_after_ms": 500,
        }
    else:
        assert response.model_dump() == failure.model_dump()
    sender.assert_awaited_once()
