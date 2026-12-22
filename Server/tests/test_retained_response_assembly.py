"""Client assembly verifies identity, byte limits and digest before presentation."""

import base64
import json
from unittest.mock import AsyncMock

import pytest

from services.response_delivery import ResponseAuthority, ResponseScope, ResponseStore
from utils.retained_response import assemble_response


def fixture_payload(value=None):
    if value is None:
        value = {"summary": "saved", "details": "x" * 300_000}
    store = ResponseStore()
    authority = ResponseAuthority(ResponseScope("a", "p", "s"), frozenset())
    handle = store.put(json.dumps(value).encode(), authority)

    async def call(name, options):
        assert name == "read_response"
        return {
            "success": True,
            "data": store.read(options["response_id"], authority, offset=options["offset"]),
        }

    return value, handle, AsyncMock(side_effect=call)


@pytest.mark.asyncio
@pytest.mark.parametrize("transport", ["stdio", "websocket"])
async def test_execute_decimal_strings_survive_decoding_and_retained_pages(transport):
    from transport.large_result_assembler import CompletedLargeResult
    from transport.legacy.unity_connection import _decode_unity_response
    from transport.payload_processing import decode_large_result

    # The editor sends sensitive decimal digits as strings, including in batch results.
    values = ["9007199254740993", "0.1234567890123456789012345678", 0.125, 1e-80, 42]
    business = {"success": True, "data": {"result": values, "text": "x" * 300_000}}
    if transport == "stdio":
        decoded = _decode_unity_response(json.dumps(business).encode())
    else:
        frame = {"type": "command_result", "id": "test", "result": business}
        decoded = decode_large_result(
            CompletedLargeResult("test", bytearray(json.dumps(frame), "utf-8")),
            8_000_000,
            max_bytes=1_000_000,
            max_depth=64,
            max_nodes=1000,
            max_retained=8_000_000,
        ).result
    assert decoded == business
    _, handle, read = fixture_payload(decoded)
    assert await assemble_response(read, handle) == business
    assert read.await_count == 2


@pytest.mark.asyncio
@pytest.mark.parametrize("selector", [None, "Fixture@0123456789abcdef", "01234567", 6401])
async def test_assembly_checks_full_digest_before_field_selection(selector):
    _, handle, call = fixture_payload()
    routed = {"unity_instance": selector} if selector is not None else {}
    assert await assemble_response(call, handle, fields=["summary"], **routed) == {
        "summary": "saved"
    }
    assert call.await_count == 2
    assert [item.args[1] for item in call.await_args_list] == [
        {"response_id": handle["response_id"], "offset": offset, **routed}
        for offset in (0, 256 * 1024)
    ]


@pytest.mark.asyncio
async def test_immediately_ready_pages_yield_before_reading_the_next_page():
    import asyncio

    expected, handle, call = fixture_payload()
    observed = []

    async def immediate(name, options):
        response = await call(name, options)
        if not options["offset"]:
            asyncio.get_running_loop().call_soon(lambda: observed.append(call.await_count))
        return response

    assert await assemble_response(immediate, handle) == expected
    assert observed == [1]


@pytest.mark.asyncio
async def test_repeated_task_cancellation_cannot_recycle_an_active_decode_slot(monkeypatch):
    import asyncio
    import threading
    import utils.retained_response as retained

    expected, handle, call = fixture_payload()
    decode = retained._decode_payload
    started = [asyncio.Event() for _ in range(3)]
    loop = asyncio.get_running_loop()
    release = threading.Event()
    lock = threading.Lock()
    count = 0

    def blocked(payload, fields):
        nonlocal count
        if len(payload) < 64 * 1024:
            return decode(payload, fields)
        with lock:
            index = count
            count += 1
        loop.call_soon_threadsafe(started[index].set)
        assert release.wait(10)
        return decode(payload, fields)

    monkeypatch.setattr(retained, "_decode_payload", blocked)
    tasks = []
    try:
        for i in range(3):
            tasks.append(asyncio.create_task(assemble_response(call, handle)))
            if i < 2:
                await asyncio.wait_for(started[i].wait(), 5)
        assert call.await_count > 0
        reads = call.await_count
        waiting = AsyncMock()
        with pytest.raises(TimeoutError):
            await assemble_response(waiting, handle, timeout_seconds=0.03)
        waiting.assert_not_awaited()
        small, small_handle, small_read = fixture_payload({"summary": "ok"})
        assert await assemble_response(small_read, small_handle) == small
        for _ in range(3):
            tasks[0].cancel()
            await asyncio.sleep(0)
        with pytest.raises(TimeoutError):
            await asyncio.wait_for(started[2].wait(), 0.1)
        assert reads == call.await_count
        assert sum(call_.args[1]["offset"] == 0 for call_ in call.await_args_list) == 2
    finally:
        release.set()
        results = await asyncio.gather(*tasks, return_exceptions=True)
    assert isinstance(results[0], asyncio.CancelledError)
    assert results[1:] == [expected, expected]
    assert count == 3


@pytest.mark.asyncio
async def test_large_decode_runs_off_loop_and_cannot_report_late_success(monkeypatch):
    import threading
    import utils.retained_response as retained

    value, handle, call = fixture_payload()
    thread = threading.get_ident()
    decode = retained._decode_payload
    clock = retained.anyio.current_time
    finished = threading.Event()

    def worker(payload, fields):
        assert threading.get_ident() != thread
        result = decode(payload, fields)
        finished.set()
        return result

    monkeypatch.setattr(retained, "_decode_payload", worker)
    monkeypatch.setattr(
        retained.anyio, "current_time", lambda: clock() + (60 if finished.is_set() else 0)
    )
    with pytest.raises(TimeoutError):
        await assemble_response(call, handle)
    assert finished.is_set()
    assert call.await_count == 2
    monkeypatch.setattr(retained.anyio, "current_time", clock)
    assert await assemble_response(call, handle) == value


@pytest.mark.asyncio
@pytest.mark.parametrize("limits", [{"max_bytes": 100}, {"max_pages": 1}, {"max_bytes": True}])
async def test_assembly_admits_limits_before_any_read(limits):
    _, handle, call = fixture_payload()
    with pytest.raises(ValueError):
        await assemble_response(call, handle, **limits)
    call.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", ["digest", "identity", "offset", "oversized", "unavailable"])
async def test_assembly_rejects_corrupt_or_unavailable_pages_without_replay(failure):
    _, handle, call = fixture_payload()
    original = call.side_effect

    async def damaged(name, options):
        result = await original(name, options)
        page = result["data"]
        if failure == "digest":
            raw = bytearray(base64.b64decode(page["data_base64"]))
            raw[0] = ord(" ")
            page["data_base64"] = base64.b64encode(raw).decode()
        elif failure == "identity":
            page["sha256"] = "0" * 64
        elif failure == "offset":
            page["next_offset"] = 0
        elif failure == "oversized":
            page["data_base64"] += "AAAA"
        else:
            result = {"success": False, "error": "response_not_found"}
        return result

    call.side_effect = damaged
    with pytest.raises(ValueError):
        await assemble_response(call, handle)
    assert all(item.args[0] == "read_response" for item in call.await_args_list)
