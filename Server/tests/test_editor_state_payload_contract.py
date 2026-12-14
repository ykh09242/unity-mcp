"""Exercise readiness payload validation through the actual SDK in a fresh process."""

import os
from pathlib import Path
import subprocess
import sys
import textwrap

import pytest


def _run_sdk_regression(source):
    result = subprocess.run(
        [sys.executable, "-c", textwrap.dedent(source)],
        cwd=Path(__file__).resolve().parents[1],
        env={**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "1"},
        capture_output=True,
        text=True,
        timeout=30,
    )
    assert result.returncode == 0, result.stdout + result.stderr


@pytest.mark.asyncio
async def test_unstamped_editor_reply_and_cached_copy_have_distinct_readiness(monkeypatch):
    from unittest.mock import AsyncMock

    from services.registry.action_catalog import EDITOR_STATE_OBSERVATION
    from services.registry.observation_predicates import evaluate_observation
    from services.resources import editor_state as state

    snapshot = {"compilation": {"is_compiling": False}}
    monkeypatch.setattr(state.config, "transport_mode", "http")
    monkeypatch.setattr(state.config, "http_remote_hosted", False)
    monkeypatch.setattr(state, "get_unity_instance_from_context", AsyncMock(return_value="Editor"))
    monkeypatch.setattr(state, "_local_project_root", AsyncMock(return_value=None))
    monkeypatch.setattr(
        state.external_changes_scanner, "update_and_get_async", AsyncMock(return_value={})
    )
    monkeypatch.setattr(state.PluginHub, "is_configured", lambda: True)
    cache = AsyncMock(return_value=snapshot)
    send = AsyncMock(return_value={"success": True, "data": snapshot})
    monkeypatch.setattr(state.PluginHub, "get_cached_editor_state", cache)
    monkeypatch.setattr(state.unity_transport, "send_with_unity_instance", send)

    ctx = AsyncMock()
    live = await state.get_editor_state_authoritative(ctx)
    cached = await state.get_editor_state(ctx)
    send.assert_awaited_once()
    cache.assert_awaited_once()
    assert "observed_at_unix_ms" not in snapshot
    assert live.data["advice"]["ready_for_tools"] is True
    assert cached.data["advice"]["ready_for_tools"] is False
    assert cached.data["diagnostics"]["status"] == "stale"
    for response in (live, cached):
        assert response.data["observed_at_unix_ms"] == 0
        assert response.data["staleness"] == {"age_ms": None, "is_stale": True}
        value = "compilation.is_compiling"
        assert evaluate_observation(EDITOR_STATE_OBSERVATION, response.model_dump(), [value]) == {
            value: False
        }
    repeated = state._enrich_advice_and_staleness(dict(live.data), direct_reply=False)
    assert repeated["staleness"] == {"age_ms": None, "is_stale": True}
    assert repeated["advice"]["ready_for_tools"] is False
    assert repeated["diagnostics"]["status"] == "stale"


def test_editor_state_rejects_missing_payload_without_fabricating_readiness():
    source = """
        import asyncio, copy, json, sys
        from unittest.mock import AsyncMock
        sys.path.insert(0, "src")
        from fastmcp import FastMCP, Client
        import services.resources as resources
        import services.resources.editor_state as state
        from services.registry import get_registered_resources

        async def scenario():
            state.get_unity_instance_from_context = AsyncMock(return_value=None)
            state.infer_single_instance_id = AsyncMock(return_value=None)
            state._now_unix_ms = lambda: 5000
            metadata = [r for r in get_registered_resources() if r["name"] == "editor_state"]
            resources.discover_modules = lambda *args: []
            resources.get_registered_resources = lambda: metadata
            mcp = FastMCP("editor-state-payload-contract")
            resources.register_all_resources(mcp)
            for mode in ("2026-07-28", "legacy"):
                async with Client(mcp, mode=mode) as client:
                    for raw in (None, "invalid", {"success": True}, {"success": True, "data": None},
                                {"success": True, "data": []}, {"success": True, "data": "invalid"}):
                        state.unity_transport.send_with_unity_instance = AsyncMock(return_value=copy.deepcopy(raw))
                        response = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                        assert response["success"] is False, (mode, raw, response)
                        assert response["error"] == "invalid_editor_state", response
                        assert response.get("data") is None or not response["data"].get("advice"), response

                    for data in ({}, {"observed_at_unix_ms": 5000, "sequence": 0},
                                 {"observed_at_unix_ms": 5000, "compilation": {"is_compiling": False},
                                  "tests": {"is_running": False}}):
                        state.unity_transport.send_with_unity_instance = AsyncMock(return_value={"success": True, "data": copy.deepcopy(data)})
                        response = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                        assert response["success"] is True, response
                        assert response["data"]["advice"]["ready_for_tools"] is True, response
                        assert response["data"]["staleness"]["is_stale"] is ("observed_at_unix_ms" not in data), response
                        if "observed_at_unix_ms" not in data:
                            assert response["data"]["staleness"]["age_ms"] is None, response
                        assert response["data"]["sequence"] == 0, response

                    state.unity_transport.send_with_unity_instance = AsyncMock(return_value={"success": True, "data": {"observed_at_unix_ms": 0}})
                    response = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                    assert response["success"] is True and response["data"]["staleness"]["is_stale"] is True, response
                    assert response["data"]["advice"]["ready_for_tools"] is False, response
                    state.unity_transport.send_with_unity_instance = AsyncMock(return_value={"success": False, "error": "busy", "data": {"retry_after_ms": 25}})
                    response = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                    assert response["success"] is False and response["error"] == "busy", response
                    assert response["data"]["retry_after_ms"] == 25, response
                    for reason in ([], {}, "permission_denied"):
                        raw = {"success": False, "error": "native failure", "data": {"reason": reason}}
                        state.unity_transport.send_with_unity_instance = AsyncMock(return_value=copy.deepcopy(raw))
                        response = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                        assert response["success"] is False and response["error"] == "native failure", response
                        assert response["data"] == raw["data"], response

                    for reason, retryable in (("recovery_required", False), ("native_job_active", True)):
                        data = {
                            "observed_at_unix_ms": 5000, "sequence": 1,
                            "activity": {"phase": "idle"},
                            "compilation": {"is_compiling": False, "is_domain_reload_pending": False},
                            "tests": {"is_running": False}, "assets": {"is_updating": False},
                            "native_coordination": {"blocked": True, "reason": reason, "retryable": retryable},
                        }
                        state.unity_transport.send_with_unity_instance = AsyncMock(return_value={"success": True, "data": data})
                        response = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                        advice = response["data"]["advice"]
                        assert advice["ready_for_tools"] is False, response
                        assert reason in advice["blocking_reasons"], response
                        assert response["data"]["native_coordination"]["retryable"] is retryable, response
                        if not retryable:
                            assert advice["recommended_next_action"] == "inspect_native_work", response
                            assert advice["recommended_retry_after_ms"] is None, response

                    for native in ([], "invalid", {"blocked": "false"}, {"blocked": True, "reason": []},
                                   {"blocked": True, "reason": "untrusted"}, {"blocked": False, "reason": "recovery_required"}):
                        data = {"observed_at_unix_ms": 5000, "native_coordination": native}
                        state.unity_transport.send_with_unity_instance = AsyncMock(return_value={"success": True, "data": data})
                        response = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                        assert response["success"] is True, response
                        assert response["data"]["advice"]["ready_for_tools"] is False, response
                        assert "native_coordination_unknown" in response["data"]["advice"]["blocking_reasons"], response
                    data = {"observed_at_unix_ms": 5000, "native_coordination": {"blocked": False}}
                    state.unity_transport.send_with_unity_instance = AsyncMock(return_value={"success": True, "data": data})
                    response = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                    assert response["data"]["advice"]["ready_for_tools"] is True, response

        asyncio.run(scenario())
    """
    _run_sdk_regression(source)


def test_editor_state_preserves_typed_transport_success_and_retry_metadata():
    _run_sdk_regression("""
        import json, sys
        import anyio
        from unittest.mock import AsyncMock
        sys.path.insert(0, "src")
        from fastmcp import FastMCP, Client
        from models import MCPResponse
        import services.resources as resources
        import services.resources.editor_state as state
        from services.registry import get_registered_resources

        async def scenario():
            # Given the actual resource registration and a legacy typed response.
            state.get_unity_instance_from_context = AsyncMock(return_value=None)
            state.infer_single_instance_id = AsyncMock(return_value=None)
            state._now_unix_ms = lambda: 5000
            metadata = [r for r in get_registered_resources() if r["name"] == "editor_state"]
            resources.discover_modules = lambda *args: []
            resources.get_registered_resources = lambda: metadata
            server = FastMCP("editor-state-typed-contract")
            resources.register_all_resources(server)
            replies = (
                MCPResponse(success=False, error="busy", hint="retry", data={"reason": "reloading", "retry_after_ms": 25}),
                MCPResponse(success=False, error="State deadline expired", hint="retry", data={"reason": "command_deadline_exceeded", "phase": "readiness"}),
                MCPResponse(success=True, data={"observed_at_unix_ms": 5000, "sequence": 3}),
            )
            for mode in ("2026-07-28", "legacy"):
                async with Client(server, mode=mode) as client:
                    for reply in replies:
                        state.unity_transport.send_with_unity_instance = AsyncMock(return_value=reply.model_copy(deep=True))
                        # When a client reads editor readiness.
                        result = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                        # Then typed failures keep retry metadata and success gets readiness.
                        assert result["success"] is reply.success, result
                        if reply.success:
                            assert result["data"]["sequence"] == 3, result
                            assert result["data"]["advice"]["ready_for_tools"] is True, result
                        else:
                            assert result["error"] == reply.error, result
                            assert result["hint"] == reply.hint, result
                            assert all(result["data"][k] == v for k, v in reply.data.items()), result
                            assert result["data"]["observation"]["status"] == "unavailable", result
                            assert result["data"]["observation"]["editor_health"] == "unknown", result
                            assert result["data"]["observation"]["next_action"] == "retry_editor_state", result
                            assert "advice" not in result["data"], result
        anyio.run(scenario)
    """)


def test_editor_state_reuses_inferred_instance_for_local_scanning():
    _run_sdk_regression("""
        import json, sys
        import anyio
        from unittest.mock import AsyncMock
        sys.path.insert(0, "src")
        from fastmcp import FastMCP, Client
        from core.config import config
        import services.resources as resources
        import services.resources.editor_state as state
        from services.registry import get_registered_resources

        async def scenario():
            # Given a local read with no explicitly selected instance.
            config.http_remote_hosted = False
            state.get_unity_instance_from_context = AsyncMock(return_value=None)
            state.infer_single_instance_id = AsyncMock(return_value="Selected@fixture")
            state._local_project_root = AsyncMock(return_value=None)
            state.external_changes_scanner.update_and_get_async = AsyncMock(return_value={})
            state.unity_transport.send_with_unity_instance = AsyncMock(side_effect=lambda *args: {"success": True, "data": {}})
            metadata = [r for r in get_registered_resources() if r["name"] == "editor_state"]
            resources.discover_modules = lambda *args: []
            resources.get_registered_resources = lambda: metadata
            server = FastMCP("editor-state-inference-contract")
            resources.register_all_resources(server)
            for mode in ("2026-07-28", "legacy"):
                async with Client(server, mode=mode) as client:
                    before = state.infer_single_instance_id.await_count
                    # When a client reads editor readiness.
                    result = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                    # Then discovery runs once and the same key describes and scans it.
                    assert state.infer_single_instance_id.await_count - before == 1
                    assert result["data"]["unity"]["instance_id"] == "Selected@fixture", result
                    state._local_project_root.assert_awaited_with("Selected@fixture")
                    state.external_changes_scanner.update_and_get_async.assert_awaited_with("Selected@fixture")
            assert state.unity_transport.send_with_unity_instance.await_count == 2
        anyio.run(scenario)
    """)


def test_editor_state_keeps_native_snapshot_when_optional_discovery_fails():
    _run_sdk_regression("""
        import json, sys
        import anyio
        from unittest.mock import AsyncMock
        sys.path.insert(0, "src")
        from fastmcp import FastMCP, Client, Context
        from core.config import config
        import services.resources as resources
        import services.resources.editor_state as state
        from services.registry import get_registered_resources

        async def scenario():
            # Given a valid native identity and unavailable optional discovery.
            config.http_remote_hosted = False
            state.get_unity_instance_from_context = AsyncMock(return_value=None)
            state.unity_transport.send_with_unity_instance = AsyncMock(side_effect=lambda *args: {
                "success": True, "data": {"unity": {"instance_id": "Native@fixture"}}})
            Context.info = AsyncMock(side_effect=RuntimeError("discovery logging unavailable"))
            state.infer_single_instance_id = AsyncMock(side_effect=RuntimeError("discovery unavailable"))
            state.external_changes_scanner.update_and_get_async = AsyncMock(return_value={})
            metadata = [r for r in get_registered_resources() if r["name"] == "editor_state"]
            resources.discover_modules = lambda *args: []
            resources.get_registered_resources = lambda: metadata
            server = FastMCP("editor-state-discovery-failure-contract")
            resources.register_all_resources(server)
            for mode in ("2026-07-28", "legacy"):
                async with Client(server, mode=mode) as client:
                    # When a client reads readiness and optional discovery raises.
                    result = json.loads((await client.read_resource("mcpforunity://editor/state"))[0].text)
                    # Then the native snapshot remains valid and no untrusted scan runs.
                    assert result["success"] is True, result
                    assert result["data"]["unity"]["instance_id"] == "Native@fixture", result
                    assert state.infer_single_instance_id.await_count == (1 if mode == "2026-07-28" else 2)
                    Context.info.assert_not_awaited()
                    state.external_changes_scanner.update_and_get_async.assert_not_awaited()

            # Cancellation remains control flow even during optional discovery.
            cancelled = anyio.get_cancelled_exc_class()
            state.infer_single_instance_id = AsyncMock(side_effect=cancelled)
            try:
                await state.get_editor_state(AsyncMock())
            except cancelled:
                pass
            else:
                raise AssertionError("Optional discovery must propagate cancellation")
        anyio.run(scenario)
    """)


@pytest.mark.parametrize(
    "section,key",
    [
        ("compilation", "is_compiling"),
        ("compilation", "is_domain_reload_pending"),
        ("tests", "is_running"),
        ("tests", "native_control_unreleased"),
        ("assets", "is_updating"),
        ("assets.refresh", "is_refresh_in_progress"),
        ("editor.play_mode", "is_changing"),
    ],
)
def test_noncanonical_blocker_cannot_grant_readiness(section, key):
    from services.resources.editor_state import _enrich_advice_and_staleness

    for value, ready in [
        (True, False),
        (False, True),
        ("true", False),
        ("false", False),
        (1, False),
    ]:
        data = {}
        container = data
        for part in section.split("."):
            container = container.setdefault(part, {})
        container[key] = value
        assert _enrich_advice_and_staleness(data)["advice"]["ready_for_tools"] is ready
