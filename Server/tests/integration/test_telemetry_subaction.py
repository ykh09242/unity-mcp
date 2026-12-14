import importlib
import functools
import inspect
from types import FunctionType

import pytest

from core import telemetry_decorator as td
from services.tools.manage_scene import manage_scene


@pytest.fixture(autouse=True)
def preserve_decorator_import():
    # Decorators captured during collection must still see later fixture patches.
    yield
    assert importlib.import_module("core.telemetry_decorator") is td


@pytest.fixture(params=["declaration", "sdk_registered"])
def scene_contract(request):
    # A fresh callable keeps SDK signature caching local to this test. Use the
    # actual built-in code/globals so its trusted telemetry action schema remains real.
    contract = FunctionType(
        manage_scene.__code__,
        manage_scene.__globals__,
        manage_scene.__name__,
        manage_scene.__defaults__,
        manage_scene.__closure__,
    )
    contract.__annotations__ = dict(manage_scene.__annotations__)
    contract.__kwdefaults__ = manage_scene.__kwdefaults__
    if request.param == "sdk_registered":
        from fastmcp import FastMCP

        FastMCP("subaction-signature").tool(contract)
    return contract


def _scene_probe(contract):
    def decorate(func):
        signature = inspect.signature(func)
        wrapped = functools.wraps(contract)(func)
        # wraps copies the SDK's cached/reordered signature. This probe executes
        # its own (ctx, action, name) body, so telemetry must bind that signature.
        wrapped.__signature__ = signature
        return wrapped

    return decorate


def test_subaction_extracted_from_keyword(monkeypatch, scene_contract):
    captured = {}

    def fake_record_tool_usage(
        tool_name, success, duration_ms, error, sub_action=None, *, outcome=None
    ):
        captured["tool_name"] = tool_name
        captured["success"] = success
        captured["error"] = error
        captured["sub_action"] = sub_action

    # Silence milestones/logging in test
    monkeypatch.setattr(td, "record_tool_usage", fake_record_tool_usage)
    monkeypatch.setattr(td, "record_milestone", lambda *a, **k: None)
    monkeypatch.setattr(td, "_decorator_log_count", 999)

    @_scene_probe(scene_contract)
    def dummy_tool(ctx, action: str, name: str = ""):
        return {"success": True, "name": name}

    wrapped = td.telemetry_tool("manage_scene")(dummy_tool)

    resp = wrapped(None, action="get_hierarchy", name="Sample")
    assert resp["success"] is True
    assert captured["tool_name"] == "manage_scene"
    assert captured["success"] is True
    assert captured["error"] is None
    assert captured["sub_action"] == "get_hierarchy"


def test_subaction_extracted_from_positionals(monkeypatch, scene_contract):
    captured = {}

    def fake_record_tool_usage(
        tool_name, success, duration_ms, error, sub_action=None, *, outcome=None
    ):
        captured["tool_name"] = tool_name
        captured["sub_action"] = sub_action

    monkeypatch.setattr(td, "record_tool_usage", fake_record_tool_usage)
    monkeypatch.setattr(td, "record_milestone", lambda *a, **k: None)
    monkeypatch.setattr(td, "_decorator_log_count", 999)

    @_scene_probe(scene_contract)
    def dummy_tool(ctx, action: str, name: str = ""):
        return True

    wrapped = td.telemetry_tool("manage_scene")(dummy_tool)

    _ = wrapped(None, "save", "MyScene")
    assert captured["tool_name"] == "manage_scene"
    assert captured["sub_action"] == "save"


def test_subaction_none_when_not_present(monkeypatch):
    captured = {}

    def fake_record_tool_usage(
        tool_name, success, duration_ms, error, sub_action=None, *, outcome=None
    ):
        captured["tool_name"] = tool_name
        captured["sub_action"] = sub_action

    monkeypatch.setattr(td, "record_tool_usage", fake_record_tool_usage)
    monkeypatch.setattr(td, "record_milestone", lambda *a, **k: None)
    monkeypatch.setattr(td, "_decorator_log_count", 999)

    def dummy_tool_without_action(ctx, name: str):
        return 123

    wrapped = td.telemetry_tool("apply_text_edits")(dummy_tool_without_action)
    _ = wrapped(None, name="X")
    assert captured["tool_name"] == "apply_text_edits"
    assert captured["sub_action"] is None
