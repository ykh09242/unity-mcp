"""Addressables bulk snapshots use their own caller-bound, read-only wire protocol."""

import asyncio
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.addressable_snapshot import rest_snapshot_parameters, snapshot_owner
from services.execution_receipt_context import execution_owner
from services.tools import manage_addressables as tool

SETTINGS = "Assets/Owned/Settings.asset"
INSTANCE = "Owned@0123456789abcdef"
REVISION = "addr1:" + "a" * 64
HANDLE = {"expected_revision": REVISION, "snapshot_id": "c" * 32}


class Server:
    pass


def context(server, session="viewer"):
    return SimpleNamespace(fastmcp=server, request_context=None, session_id=session)


@pytest.fixture
def wire(monkeypatch):
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(tool, "send_with_unity_instance", send)
    monkeypatch.setattr(tool, "get_unity_instance_from_context", AsyncMock(return_value=INSTANCE))
    return send


def test_snapshot_scope_and_wire(wire):
    server = Server()
    ctx = context(server)
    for action, extra in (
        ("open_snapshot", {"group_guid": "b" * 32, "section": "entries"}),
        ("read_snapshot", {**HANDLE, "snapshot_offset": 0}),
        ("close_snapshot", HANDLE),
    ):
        args = {"action": action, "settings_path": SETTINGS, **extra}
        assert asyncio.run(tool.manage_addressables(ctx, **args))["success"]
        sent = wire.await_args.args
        assert sent[1:3] == (INSTANCE, "manage_addressables")
        assert sent[3] == {
            **args,
            "snapshot_owner": sent[3]["snapshot_owner"],
            "page_number": 1,
            "page_size": 50,
        }
    owners = {call.args[3]["snapshot_owner"] for call in wire.await_args_list}
    assert len(owners) == 1
    owner = owners.pop()
    assert len(owner) == 64 and int(owner, 16)
    assert owner != asyncio.run(snapshot_owner(context(server, "other"), INSTANCE))
    assert owner != asyncio.run(snapshot_owner(ctx, "Other@abcdef0123456789"))
    assert owner != asyncio.run(snapshot_owner(context(Server()), INSTANCE))
    assert asyncio.run(snapshot_owner(ctx, "unresolved")) is None


@pytest.mark.parametrize(
    "action,extra",
    [
        ("open_snapshot", {"page_number": 2}),
        ("open_snapshot", {"snapshot_id": "c" * 32}),
        ("open_snapshot", {"section": "groups", "group_guid": "c" * 32}),
        ("read_snapshot", HANDLE),
        ("read_snapshot", {**HANDLE, "snapshot_offset": -1}),
        ("read_snapshot", {**HANDLE, "snapshot_offset": False}),
        ("read_snapshot", {**HANDLE, "snapshot_offset": 0, "section": "entries"}),
        ("read_snapshot", {**HANDLE, "snapshot_offset": 0, "snapshot_id": "C" * 32}),
        ("read_snapshot", {"snapshot_id": "c" * 32, "snapshot_offset": 0}),
        ("close_snapshot", {**HANDLE, "page_size": 99}),
        ("close_snapshot", {**HANDLE, "snapshot_offset": 0}),
        ("inspect", HANDLE),
        ("set_address", {**HANDLE, "address": "name", "entry_guid": "a" * 32}),
    ],
)
def test_invalid_snapshots_do_not_dispatch(wire, action, extra):
    result = asyncio.run(
        tool.manage_addressables(context(Server()), action, settings_path=SETTINGS, **extra)
    )
    assert result["success"] is False
    wire.assert_not_awaited()


def test_rest_never_accepts_a_caller_supplied_owner():
    args = {"action": "open_snapshot", "settings_path": SETTINGS}
    with pytest.raises(ValueError):
        rest_snapshot_parameters(args)
    token = execution_owner.set(SimpleNamespace(addressables_snapshot_owner=lambda: "d" * 64))
    try:
        with pytest.raises(ValueError):
            rest_snapshot_parameters({**args, "snapshot_owner": "c" * 64})
        assert rest_snapshot_parameters(args) == {**args, "snapshot_owner": "d" * 64}
    finally:
        execution_owner.reset(token)
