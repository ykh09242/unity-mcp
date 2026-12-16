"""Response reservations through the SDK's actual stdio write and flush."""

from __future__ import annotations

import inspect
import asyncio
import sys
from contextlib import asynccontextmanager
from contextvars import ContextVar
from dataclasses import dataclass
from collections.abc import Callable
from typing import Any, BinaryIO, Final
from traceback import clear_frames

import anyio
from mcp.server import stdio as sdk_stdio
from mcp.shared.message import SessionMessage
from mcp.types import ErrorData, JSONRPCError, JSONRPCResponse, jsonrpc_message_adapter

from models.response_limits import ResponseOwner
from transport.response_delivery import MAX_MCP_RESPONSE_BYTES
from transport.stdio_input_decode import RefusedRequest, stdio_input_admission
from transport.stdio_input_read import StdioInputRead
from transport.stdio_output_write import StdioOutputWrite


MAX_STDIO_INPUT_BYTES: Final = 64 * 1024 * 1024
_INPUT_SLAB_BYTES: Final = 65_536
STDIO_WRITE_TIMEOUT: Final = 30.0


class _StdioInputTooLarge(ValueError):
    def __init__(self) -> None:
        super().__init__("MCP stdio request exceeds the size limit")


@dataclass
class _InputLineOperation:
    read: Callable[[], str]
    line: str = ""

    def run(self) -> None:
        # Do not return the large line: an idle AnyIO worker retains its last
        # result. The caller clears this holder once the worker has settled.
        self.line = self.read()


class _BoundedStdioInput:
    """Bound raw line bytes before decoding; preserve SDK universal newlines."""

    def __init__(self, source, max_bytes: int = MAX_STDIO_INPUT_BYTES):
        self.source, self.max_bytes = StdioInputRead(source), max_bytes
        self.read_slot = anyio.CapacityLimiter(1)
        self.pending = b""
        self.skip_lf = False

    def __aiter__(self):
        return self

    async def __anext__(self) -> str:
        operation = _InputLineOperation(self._readline)
        try:
            worker = asyncio.create_task(
                anyio.to_thread.run_sync(self.source.run, operation.run, limiter=self.read_slot)
            )
            try:
                await asyncio.shield(worker)
            except asyncio.CancelledError:
                with anyio.CancelScope(shield=True):
                    try:
                        while not worker.done():
                            # Cancellation can arrive between two native reads, or
                            # before the worker starts. Retry until it acknowledges.
                            self.source.interrupt()
                            try:
                                await asyncio.wait((worker,), timeout=0.05)
                            except asyncio.CancelledError:
                                continue
                    finally:
                        # Even an OS wakeup error must not restore a live descriptor.
                        await _settled_stdio_worker(worker)
                raise
            line = operation.line
        finally:
            operation.line = ""
        if not line:
            raise StopAsyncIteration
        return line

    def _readline(self) -> str:
        data = bytearray()
        while True:
            if not self.pending:
                # At the ceiling read only one byte to distinguish a legal
                # delimiter/EOF from an oversized unfinished request.
                self.pending = self.source.read1(
                    min(_INPUT_SLAB_BYTES, self.max_bytes - len(data) + 1)
                )
                if not self.pending:
                    return data.decode("utf-8", errors="replace")
            if self.skip_lf:
                self.skip_lf = False
                if self.pending.startswith(b"\n"):
                    self.pending = self.pending[1:]
                    continue
            cr, lf = self.pending.find(b"\r"), self.pending.find(b"\n")
            boundary = (
                min(position for position in (cr, lf) if position >= 0)
                if cr >= 0 or lf >= 0
                else -1
            )
            size = boundary if boundary >= 0 else len(self.pending)
            if size > self.max_bytes - len(data):
                raise _StdioInputTooLarge()
            data.extend(self.pending[:size])
            if boundary >= 0:
                self.skip_lf = self.pending[boundary] == 13
                self.pending = self.pending[boundary + 1 :]
                data.append(10)
                return data.decode("utf-8", errors="replace")
            self.pending = b""


class _CheckedTextInput:
    """Explicit text producers own allocation; reject size before JSON parsing."""

    def __init__(self, source, max_bytes: int):
        self.source, self.max_bytes = source, max_bytes

    async def __aiter__(self):
        async for line in self.source:
            end = len(line)
            if end and line[end - 1] == "\n":
                end -= 1
            if end and line[end - 1] == "\r":
                end -= 1
            total = 0
            for start in range(0, end, _INPUT_SLAB_BYTES):
                # Bound each temporary encoding rather than copying the line.
                total += len(
                    line[start : min(start + _INPUT_SLAB_BYTES, end)].encode(
                        "utf-8", errors="surrogatepass"
                    )
                )
                if total > self.max_bytes:
                    raise _StdioInputTooLarge()
            yield line


@dataclass
class _PendingDelivery:
    owner: ResponseOwner
    handed_off: bool = False
    ambiguous: bool = False


stdio_delivery: ContextVar[StdioResponseDelivery | None] = ContextVar(
    "unity_stdio_delivery", default=None
)


class StdioResponseDelivery:
    """One stdio generation; typed request IDs never cross-release copies."""

    def __init__(self, max_pending: int = 256):
        self.pending: dict[tuple[type, str | int], _PendingDelivery] = {}
        self.max_pending = max_pending
        self.closed = False

    def register(self, request_id: str | int, owner: ResponseOwner) -> _PendingDelivery:
        if type(request_id) not in (str, int) or len(str(request_id)) > 4096:
            raise ValueError("MCP response identity exceeds supported limits")
        key = (type(request_id), request_id)
        if key in self.pending:
            # The SDK emits a duplicate's error with the original ID. Neither
            # response identifies its producer, so retain through stream exit.
            self.pending[key].ambiguous = True
            raise ValueError("MCP stdio response identity is already active")
        if self.closed or len(self.pending) >= self.max_pending:
            raise ValueError("MCP stdio response delivery capacity unavailable")
        entry = _PendingDelivery(owner)
        self.pending[key] = entry

        def forget() -> None:
            if self.pending.get(key) is entry:
                self.pending.pop(key, None)

        owner.on_release.append(forget)
        return entry

    def handoff(self, session_message) -> None:
        message = session_message.message
        if isinstance(message, (JSONRPCResponse, JSONRPCError)):
            entry = self.pending.get((type(message.id), message.id))
            if entry is not None:
                # A cancelled stream send can already have delivered a message.
                # Retain conservatively from send start through flush/teardown.
                entry.handed_off = True

    def producer_done(self, entry: _PendingDelivery, failed: bool) -> None:
        if failed and not entry.handed_off and not entry.ambiguous:
            entry.owner.release()

    def close(self) -> None:
        self.closed = True
        for entry in tuple(self.pending.values()):
            entry.owner.release()


class DeliverySendStream:
    """Public SDK memory stream interface with an ownership handoff marker."""

    def __init__(self, stream, delivery: StdioResponseDelivery):
        self.stream, self.delivery = stream, delivery

    async def send(self, message) -> None:
        self.delivery.handoff(message)
        await self.stream.send(message)

    def send_nowait(self, message) -> None:
        self.delivery.handoff(message)
        self.stream.send_nowait(message)

    def clone(self):
        return DeliverySendStream(self.stream.clone(), self.delivery)

    async def aclose(self) -> None:
        await self.stream.aclose()

    async def __aenter__(self):
        await self.stream.__aenter__()
        return self

    async def __aexit__(self, *args):
        return await self.stream.__aexit__(*args)


class DeliveryWriter:
    """The SDK calls write then flush serially; acknowledge only after both."""

    def __init__(self, stdout, delivery: StdioResponseDelivery):
        self.stdout, self.delivery = stdout, delivery
        self.current: _PendingDelivery | None = None

    async def write(self, text: str):
        from transport.response_limit_middleware import _frame_id

        request_id = _frame_id(text[:65_536].encode("utf-8"))
        self.current = self.delivery.pending.get((type(request_id), request_id))
        try:
            return await self.stdout.write(text)
        except BaseException:
            self._release_current()
            raise

    async def flush(self) -> None:
        try:
            await self.stdout.flush()
        finally:
            self._release_current()

    def _release_current(self) -> None:
        if self.current is not None:
            if not self.current.ambiguous:
                self.current.owner.release()
            self.current = None


def _claim_sdk_stdout():
    """Verified MCP 2.3 compatibility seam; preserve its protected FD claim."""
    claim = getattr(sdk_stdio, "_claim_fd", None)
    diversion = getattr(sdk_stdio, "_open_stdout_diversion", None)
    wrapper = getattr(sdk_stdio, "_UnownedTextWrapper", None)
    if (
        not callable(claim)
        or not callable(diversion)
        or not callable(wrapper)
        or tuple(inspect.signature(claim).parameters) != ("fd", "stream", "mode", "open_diversion")
    ):
        raise RuntimeError("Installed MCP stdio ownership API is unsupported")
    return claim(1, sys.stdout, "wb", diversion)


def _claim_sdk_stdin(max_bytes: int = MAX_STDIO_INPUT_BYTES):
    """Preserve the pinned SDK's protected input descriptor and text parser."""
    claim = getattr(sdk_stdio, "_claim_fd", None)
    diversion = getattr(sdk_stdio, "_open_stdin_diversion", None)
    wrapper = getattr(sdk_stdio, "_UnownedTextWrapper", None)
    if (
        not callable(claim)
        or not callable(diversion)
        or not callable(wrapper)
        or tuple(inspect.signature(claim).parameters) != ("fd", "stream", "mode", "open_diversion")
    ):
        raise RuntimeError("Installed MCP stdio ownership API is unsupported")
    buffer, restore = claim(0, sys.stdin, "rb", diversion)
    try:
        if not callable(getattr(buffer, "read1", None)):
            raise RuntimeError("Installed MCP stdio binary input API is unsupported")
        return _BoundedStdioInput(buffer, max_bytes), restore
    except BaseException:
        if restore is not None:
            restore()
        raise


def _write_binary_frame(stdout: BinaryIO, payload: bytes) -> None:
    """Write exact UTF-8 bytes and LF, including partial writes, then flush."""
    for part in (payload, b"\n"):
        with memoryview(part) as view:
            offset = 0
            while offset < len(view):
                written = stdout.write(view[offset:])
                if written is None or written <= 0:
                    raise BrokenPipeError("MCP stdio writer made no progress")
                offset += written
    stdout.flush()


@dataclass
class _BinaryWriteOperation:
    stdout: BinaryIO
    payload: bytes

    def run(self) -> None:
        # AnyIO's idle worker can retain its last job arguments. Pass this
        # holder rather than the large bytes and clear it after actual flush.
        try:
            _write_binary_frame(self.stdout, self.payload)
        finally:
            self.payload = b""


async def _settled_stdio_operation(operation: Callable[[], None]) -> None:
    """Keep protected descriptor work owned until its worker actually settles."""
    with anyio.CancelScope(shield=True):
        worker = asyncio.create_task(anyio.to_thread.run_sync(operation))
        await _settled_stdio_worker(worker)


async def _settled_stdio_worker(worker: asyncio.Task) -> None:
    cancelled = False
    while True:
        try:
            await asyncio.shield(worker)
            break
        except asyncio.CancelledError:
            cancelled = True
            if worker.cancelled():
                raise
    if cancelled:
        raise asyncio.CancelledError


async def _settled_binary_write(stdout: BinaryIO, payload: bytes) -> None:
    """Cancellation cannot release a response while its worker holds bytes."""
    operation = _BinaryWriteOperation(stdout, payload)
    if not isinstance(stdout, StdioOutputWrite):
        # Borrowed/opaque sinks retain their existing settle-before-release
        # contract. They cannot safely be interrupted by closing someone else's FD.
        await _settled_stdio_operation(operation.run)
        return
    worker = asyncio.create_task(
        anyio.to_thread.run_sync(stdout.run, operation.run, limiter=stdout.write_slot)
    )
    try:
        with anyio.fail_after(STDIO_WRITE_TIMEOUT):
            await asyncio.shield(worker)
    except BaseException as error:
        with anyio.CancelScope(shield=True):
            try:
                # Preserve a handed-off short frame on ordinary shutdown. A
                # blocked pipe gets only this bounded grace, never an unlimited
                # shielded flush. Repeated Task.cancel cannot restart the grace.
                grace = asyncio.get_running_loop().time() + (
                    0.1 if isinstance(error, asyncio.CancelledError) else 0.0
                )
                while not worker.done() and asyncio.get_running_loop().time() < grace:
                    try:
                        await asyncio.wait(
                            (worker,), timeout=max(0, grace - asyncio.get_running_loop().time())
                        )
                    except asyncio.CancelledError:
                        continue
                while not worker.done():
                    # Retry the Windows registration-to-kernel-call race. Do not
                    # release memory merely because cancellation was requested.
                    stdout.interrupt()
                    try:
                        await asyncio.wait((worker,), timeout=0.05)
                    except asyncio.CancelledError:
                        continue
            finally:
                # An OS cancellation error must not abandon a still-live writer.
                try:
                    await _settled_stdio_worker(worker)
                except (Exception, asyncio.CancelledError):
                    pass
        raise
    finally:
        operation.payload = b""


@dataclass
class _TextWriteOperation:
    stdout: Any
    payload: str

    async def run(self) -> None:
        try:
            await _settled_text_call(self.stdout.write, self.payload + "\n")
            await _settled_text_call(self.stdout.flush)
        finally:
            self.payload = ""


async def _settled_text_write(stdout, payload: str) -> None:
    operation = _TextWriteOperation(stdout, payload)
    payload = ""
    await operation.run()


async def _settled_text_call(method, *args) -> None:
    try:
        if getattr(method, "__func__", None) in (anyio.AsyncFile.write, anyio.AsyncFile.flush):
            # Native Task.cancel can bypass AsyncFile's internal CancelScope.
            # Protect each inherited file method, including mixed subclasses.
            with anyio.CancelScope(shield=True):
                worker = asyncio.create_task(method(*args))
                args = ()
                await _settled_stdio_worker(worker)
        else:
            # Opaque async sinks receive cancellation and settle their cleanup.
            await method(*args)
    finally:
        args = ()


@asynccontextmanager
async def _owned_stdio_server(
    stdin, stdout, delivery: StdioResponseDelivery, *, text_output: bool = False
):
    """Pinned SDK stream topology with an owned text or binary consumer."""
    streams = getattr(sdk_stdio, "create_context_streams", None)
    if not callable(streams) or tuple(inspect.signature(streams).parameters) != (
        "max_buffer_size",
    ):
        raise RuntimeError("Installed MCP stdio context stream API is unsupported")
    read_writer, read = streams(0)
    write, write_reader = streams(0)

    class RefusalMessage(SessionMessage):
        """A local refusal cannot acknowledge another response with a matching ID."""

    input_scope = anyio.CancelScope()

    async def input_reader():
        with input_scope:
            try:
                async with read_writer:
                    async for line in stdin:
                        try:
                            async with stdio_input_admission.parse(
                                line, jsonrpc_message_adapter.validate_json
                            ) as message:
                                line = None
                                if isinstance(message, RefusedRequest):
                                    await write.send(
                                        RefusalMessage(
                                            JSONRPCError(
                                                jsonrpc="2.0",
                                                id=message.request_id,
                                                error=ErrorData(code=-32600, message=str(message)),
                                            )
                                        )
                                    )
                                    continue
                                await read_writer.send(
                                    message
                                    if isinstance(message, Exception)
                                    else SessionMessage(message)
                                )
                        except BaseException as error:
                            # SDK/AnyIO send frames retain their item arguments.
                            # Keep the failure type while dropping those frames;
                            # cancellation may have handed the message off already,
                            # so mutating the envelope itself would be unsafe.
                            clear_frames(error.__traceback__)
                            if error.__context__ is not None:
                                # AnyIO waits inside an except WouldBlock block;
                                # that earlier send_nowait frame owns the item too.
                                clear_frames(error.__context__.__traceback__)
                            error.__context__ = None
                            error.__traceback__ = None
                            raise
                        finally:
                            line = message = None
            except anyio.ClosedResourceError:
                await anyio.lowlevel.checkpoint()

    async def output_writer():
        try:
            async with write_reader:
                async for envelope in write_reader:
                    message = envelope.message
                    entry = None
                    if not isinstance(envelope, RefusalMessage) and isinstance(
                        message, (JSONRPCResponse, JSONRPCError)
                    ):
                        entry = delivery.pending.get((type(message.id), message.id))
                    try:
                        payload = jsonrpc_message_adapter.dump_json(
                            message, by_alias=True, exclude_unset=True
                        )
                        # The ordinary middleware retains oversized operation
                        # results. This final exact-byte guard also covers SDK
                        # envelopes, extension methods and protocol errors.
                        if len(payload) + 1 >= MAX_MCP_RESPONSE_BYTES:
                            if not isinstance(message, (JSONRPCResponse, JSONRPCError)):
                                raise ValueError("MCP outgoing message exceeds the transport limit")
                            request_id = message.id
                            if type(request_id) is str and len(request_id) > 4096:
                                request_id = None
                            fallback = JSONRPCError(
                                jsonrpc="2.0",
                                id=request_id,
                                error=ErrorData(
                                    code=-32000,
                                    message="Response delivery exceeds the client byte limit; the "
                                    "operation may have completed. Do not retry mutations.",
                                    data={
                                        "reason": "response_transport_limit",
                                        "outcome": "unknown",
                                    },
                                ),
                            )
                            payload = jsonrpc_message_adapter.dump_json(fallback, by_alias=True)
                        if text_output:
                            await _settled_text_write(stdout, payload.decode("utf-8"))
                        else:
                            await _settled_binary_write(stdout, payload)
                    finally:
                        payload = message = envelope = None
                        if entry is not None and not entry.ambiguous:
                            entry.owner.release()
        except anyio.ClosedResourceError:
            await anyio.lowlevel.checkpoint()

    async with read_writer, read, write, write_reader, anyio.create_task_group() as group:
        group.start_soon(input_reader)
        group.start_soon(output_writer)
        yield read, write
        if isinstance(stdin, _BoundedStdioInput):
            # A successful server return also ends the owned read. Allow
            # outbound frames already received by the writer to finish.
            input_scope.cancel()
            write.close()


@asynccontextmanager
async def retained_stdio_server(
    stdin=None,
    stdout=None,
    *,
    binary_stdout: BinaryIO | None = None,
    max_input_bytes: int = MAX_STDIO_INPUT_BYTES,
):
    """Use public SDK streams, retaining its default wire diversion/restore."""
    delivery = StdioResponseDelivery()
    token = stdio_delivery.set(delivery)
    restore = None
    restore_stdin = None
    try:
        if type(max_input_bytes) is not int or max_input_bytes < 1:
            raise ValueError("MCP stdio input size limit must be a positive integer")
        if stdin is None:
            stdin, restore_stdin = _claim_sdk_stdin(max_input_bytes)
        else:
            stdin = _CheckedTextInput(stdin, max_input_bytes)
        if stdout is not None:
            if binary_stdout is not None:
                raise ValueError("Supply either text or binary MCP stdout")
            async with _owned_stdio_server(stdin, stdout, delivery, text_output=True) as (
                read,
                write,
            ):
                yield read, DeliverySendStream(write, delivery)
        else:
            if binary_stdout is None:
                binary_stdout, restore = _claim_sdk_stdout()
                binary_stdout = StdioOutputWrite.for_pipe(binary_stdout)
            async with _owned_stdio_server(stdin, binary_stdout, delivery) as (read, write):
                yield read, DeliverySendStream(write, delivery)
    finally:
        delivery.close()
        stdio_delivery.reset(token)
        try:
            if restore is not None:
                restore()
        finally:
            if restore_stdin is not None:
                restore_stdin()
