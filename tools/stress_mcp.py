#!/usr/bin/env python3
import asyncio
import argparse
import inspect
import json
import math
import os
import struct
import re
import socket
from dataclasses import dataclass
import time
from pathlib import Path
import random
import sys


sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Server" / "src"))


def positive_seconds(value: str) -> float:
    seconds = float(value)
    if not math.isfinite(seconds) or seconds <= 0:
        raise ValueError("time budget must be finite and positive")
    return seconds


TIMEOUT = positive_seconds(os.environ.get("MCP_STRESS_TIMEOUT", "2.0"))
CLEANUP_TIMEOUT = positive_seconds(os.environ.get("MCP_STRESS_CLEANUP_TIMEOUT", "2.0"))
DEBUG = os.environ.get("MCP_STRESS_DEBUG", "").lower() in ("1", "true", "yes")


def dlog(*args):
    if DEBUG:
        print(*args, file=sys.stderr)


DEFAULT_PROJECT = Path(__file__).resolve().parents[1] / "TestProjects" / "UnityMCPTests"


@dataclass(frozen=True)
class Target:
    project: str
    port: int
    generation: str


def discover_target(project_path: str) -> Target:
    if not project_path:
        raise ValueError("An exact project root is required")
    project = Path(project_path.replace("\\", "/")).resolve()
    matches = []
    status_dir = Path(os.environ.get("UNITY_MCP_STATUS_DIR", Path.home() / ".unity-mcp"))
    for path in status_dir.glob("unity-mcp-status-*.json"):
        try:
            data = json.loads(path.read_text(encoding="utf-8-sig"))
        except (ValueError, OSError):
            continue
        raw = data.get("project_path") if isinstance(data, dict) else None
        if not isinstance(raw, str) or not raw:
            continue
        root = Path(raw.replace("\\", "/"))
        if not root.is_absolute():
            continue
        if root.name.lower() == "assets":
            root = root.parent
        if root.resolve() == project:
            matches.append(data)
    if len(matches) != 1:
        raise ValueError(f"Expected exactly one Editor status for {project}, found {len(matches)}")
    port = matches[0].get("unity_port")
    generation = matches[0].get("listener_generation")
    if (
        type(port) is not int
        or not 0 < port < 65536
        or not isinstance(generation, str)
        or not re.fullmatch("[0-9a-f]{32}", generation)
    ):
        raise ValueError("Selected Editor has no authenticated listener")
    return Target(str(project), port, generation)


def authenticate(sock, host, port, generation):
    from transport.legacy.stdio_auth import StdioAuthentication, authenticate_stdio_session
    from transport.legacy.stdio_credentials import read_stdio_token

    deadline = time.monotonic() + TIMEOUT
    sock.settimeout(TIMEOUT)
    sock.connect((host, port))
    banner = bytearray()
    while len(banner) < 512:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError("Greeting deadline expired")
        sock.settimeout(remaining)
        chunk = sock.recv(1)
        if not chunk:
            raise ConnectionError("Missing Unity greeting")
        if chunk == b"\n":
            break
        banner.extend(chunk)
    else:
        raise ConnectionError("Oversized Unity greeting")
    authenticate_stdio_session(
        sock,
        banner.decode("ascii").rstrip("\r"),
        StdioAuthentication(read_stdio_token, deadline, expected_generation=generation),
    )


async def connect(host: str, target: Target):
    if host not in ("127.0.0.1", "localhost"):
        raise ValueError("Stdio stress requires a local listener")
    # A script edit may trigger a domain reload. Re-read the exact project's
    # generation on each connection, then verify it before sending any command.
    current = discover_target(target.project) if target.project else target
    sock = socket.socket()
    try:
        await asyncio.to_thread(
            authenticate, sock, "127.0.0.1", current.port, current.generation or None
        )
        sock.setblocking(False)
        return await asyncio.open_connection(sock=sock)
    except BaseException:
        sock.close()
        raise


def successful_reply(response: bytes) -> dict:
    reply = json.loads(response)
    if not isinstance(reply, dict) or reply.get("status") != "success":
        raise ConnectionError("Unity rejected the request")
    result = reply.get("result")
    if not isinstance(result, dict) or result.get("success") is False:
        raise ConnectionError("Unity command failed")
    return result


async def read_exact(reader: asyncio.StreamReader, n: int) -> bytes:
    buf = b""
    while len(buf) < n:
        chunk = await reader.read(n - len(buf))
        if not chunk:
            raise ConnectionError("Connection closed while reading")
        buf += chunk
    return buf


async def read_frame(reader: asyncio.StreamReader) -> bytes:
    header = await read_exact(reader, 8)
    (length,) = struct.unpack(">Q", header)
    if length <= 0 or length > (64 * 1024 * 1024):
        raise ValueError(f"Invalid frame length: {length}")
    return await read_exact(reader, length)


async def write_frame(writer: asyncio.StreamWriter, payload: bytes) -> None:
    header = struct.pack(">Q", len(payload))
    writer.write(header)
    writer.write(payload)
    await asyncio.wait_for(writer.drain(), timeout=TIMEOUT)


def make_ping_frame() -> bytes:
    return b"ping"


def make_execute_menu_item(menu_path: str) -> bytes:
    # Retained for manual debugging; not used in normal stress runs
    payload = {"type": "execute_menu_item", "params": {"action": "execute", "menu_path": menu_path}}
    return json.dumps(payload).encode("utf-8")


async def close_writer(writer: asyncio.StreamWriter, stats: dict) -> None:
    """Close one owned stream, aborting its transport if the peer stalls."""
    closed = None
    try:
        writer.close()
        # StreamWriter.wait_closed only awaits this protocol Future on supported
        # CPython versions. Observe it directly so timeout/cancellation never
        # leaves a background wait_closed coroutine behind.
        protocol = getattr(writer, "_protocol", None)
        get_waiter = getattr(protocol, "_get_close_waiter", None)
        if not callable(get_waiter):
            raise RuntimeError("Unsupported StreamWriter close protocol")
        candidate = get_waiter(writer)
        if inspect.iscoroutine(candidate):
            candidate.close()
        if (
            not isinstance(candidate, asyncio.Future)
            or isinstance(candidate, asyncio.Task)
            or candidate.get_loop() is not asyncio.get_running_loop()
        ):
            raise RuntimeError("Unsupported StreamWriter close Future")
        closed = candidate
        done, pending = await asyncio.wait({closed}, timeout=CLEANUP_TIMEOUT / 2)
        if pending:
            stats["cleanup_timeouts"] = stats.get("cleanup_timeouts", 0) + 1
            writer.transport.abort()
            done, pending = await asyncio.wait({closed}, timeout=CLEANUP_TIMEOUT / 2)
            if pending:
                closed.cancel()
                stats["cleanup_errors"] = stats.get("cleanup_errors", 0) + 1
        for completed in done:
            if not completed.cancelled():
                completed.result()
    except asyncio.CancelledError:
        writer.transport.abort()
        if closed is not None:
            closed.cancel()
        raise
    except Exception:  # cleanup boundary must preserve the original operation exception
        stats["cleanup_errors"] = stats.get("cleanup_errors", 0) + 1
        writer.transport.abort()
        if closed is not None and not closed.done():
            closed.cancel()


async def client_loop(idx: int, host: str, target: Target, stop_time: float, stats: dict):
    reconnect_delay = 0.2
    while time.time() < stop_time:
        writer = None
        try:
            # slight stagger to prevent burst synchronization across clients
            await asyncio.sleep(0.003 * (idx % 11))
            reader, writer = await connect(host, target)
            # Main activity loop (keep-alive + light load). Edit spam handled by reload_churn_task.
            while time.time() < stop_time:
                # Ping-only; edits are sent via reload_churn_task to avoid console spam
                await write_frame(writer, make_ping_frame())
                reply = await asyncio.wait_for(read_frame(reader), timeout=TIMEOUT)
                if successful_reply(reply).get("message") != "pong":
                    raise ConnectionError("Expected pong")
                stats["pings"] += 1
                await asyncio.sleep(0.02 + random.uniform(-0.003, 0.003))

        except (ConnectionError, OSError, asyncio.IncompleteReadError, asyncio.TimeoutError):
            stats["disconnects"] += 1
            dlog(f"[client {idx}] disconnect/backoff {reconnect_delay}s")
            await asyncio.sleep(reconnect_delay)
            reconnect_delay = min(reconnect_delay * 1.5, 2.0)
            continue
        except Exception:
            stats["errors"] += 1
            dlog(f"[client {idx}] unexpected error")
            await asyncio.sleep(0.2)
            continue
        finally:
            if writer is not None:
                await close_writer(writer, stats)


async def reload_churn_task(
    project_path: str,
    stop_time: float,
    unity_file: str | None,
    host: str,
    target: Target,
    stats: dict,
    storm_count: int = 1,
):
    # Use script edit tool to touch a C# file, which triggers compilation reliably
    path = Path(unity_file) if unity_file else None
    seq = 0
    proj_root = Path(project_path).resolve() if project_path else None
    # Build candidate list for storm mode
    candidates: list[Path] = []
    if proj_root:
        try:
            for p in (proj_root / "Assets").rglob("*.cs"):
                candidates.append(p.resolve())
        except Exception:
            candidates = []
    if path and path.exists():
        rp = path.resolve()
        if rp not in candidates:
            candidates.append(rp)
    while time.time() < stop_time:
        try:
            if path and path.exists():
                # Determine files to touch this cycle
                targets: list[Path]
                if storm_count and storm_count > 1 and candidates:
                    k = min(max(1, storm_count), len(candidates))
                    targets = random.sample(candidates, k)
                else:
                    targets = [path]

                for tpath in targets:
                    # Build a tiny ApplyTextEdits request that toggles a trailing comment
                    resolved = tpath.resolve()
                    if not resolved.is_relative_to(proj_root / "Assets"):
                        stats["apply_errors"] = stats.get("apply_errors", 0) + 1
                        continue
                    relative = resolved.relative_to(proj_root).as_posix()
                    if relative:
                        # Derive name and directory for ManageScript and compute precondition SHA + EOF position
                        name_base = Path(relative).stem
                        dir_path = str(Path(relative).parent).replace("\\", "/")

                        # 1) Read current contents via manage_script.read to compute SHA and true EOF location
                        contents = None
                        read_success = False
                        for attempt in range(3):
                            writer = None
                            try:
                                reader, writer = await connect(host, target)
                                read_payload = {
                                    "type": "manage_script",
                                    "params": {
                                        "action": "read",
                                        "name": name_base,
                                        "path": dir_path,
                                    },
                                }
                                await write_frame(writer, json.dumps(read_payload).encode("utf-8"))
                                resp = await asyncio.wait_for(read_frame(reader), timeout=TIMEOUT)

                                result = successful_reply(resp)
                                if result.get("success") is True:
                                    data_obj = result.get("data", {})
                                    contents = data_obj.get("contents") or ""
                                    read_success = True
                                    break
                            except Exception:
                                # retry with backoff
                                await asyncio.sleep(0.2 * (2**attempt) + random.uniform(0.0, 0.1))
                            finally:
                                if "writer" in locals() and writer is not None:
                                    await close_writer(writer, stats)

                        if not read_success or contents is None:
                            stats["apply_errors"] = stats.get("apply_errors", 0) + 1
                            await asyncio.sleep(0.5)
                            continue

                        # Compute SHA and EOF insertion point
                        import hashlib

                        sha = hashlib.sha256(contents.encode("utf-8")).hexdigest()
                        lines = contents.splitlines(keepends=True)
                        # Insert at true EOF (safe against header guards)
                        end_line = len(lines) + 1  # 1-based exclusive end
                        end_col = 1

                        # Build a unique marker append; ensure it begins with a newline if needed
                        marker = f"// MCP_STRESS seq={seq} time={int(time.time())}"
                        seq += 1
                        insert_text = ("\n" if not contents.endswith("\n") else "") + marker + "\n"

                        # 2) Apply text edits with immediate refresh and precondition
                        apply_payload = {
                            "type": "manage_script",
                            "params": {
                                "action": "apply_text_edits",
                                "name": name_base,
                                "path": dir_path,
                                "edits": [
                                    {
                                        "startLine": end_line,
                                        "startCol": end_col,
                                        "endLine": end_line,
                                        "endCol": end_col,
                                        "newText": insert_text,
                                    }
                                ],
                                "precondition_sha256": sha,
                                "options": {"refresh": "immediate", "validate": "standard"},
                            },
                        }

                        apply_success = False
                        for attempt in range(3):
                            writer = None
                            try:
                                reader, writer = await connect(host, target)
                                await write_frame(writer, json.dumps(apply_payload).encode("utf-8"))
                                resp = await asyncio.wait_for(read_frame(reader), timeout=TIMEOUT)
                                try:
                                    result = successful_reply(resp)
                                    if result.get("success") is True:
                                        stats["applies"] = stats.get("applies", 0) + 1
                                        apply_success = True
                                        break
                                except Exception:
                                    # fall through to retry
                                    pass
                            except Exception:
                                # retry with backoff
                                await asyncio.sleep(0.2 * (2**attempt) + random.uniform(0.0, 0.1))
                            finally:
                                if "writer" in locals() and writer is not None:
                                    await close_writer(writer, stats)
                        if not apply_success:
                            stats["apply_errors"] = stats.get("apply_errors", 0) + 1

        except Exception:
            pass
        await asyncio.sleep(1.0)


async def main():
    ap = argparse.ArgumentParser(
        description="Stress test MCP for Unity with concurrent clients and reload churn"
    )
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--project", default=str(DEFAULT_PROJECT))
    ap.add_argument("--unity-file")
    ap.add_argument("--clients", type=int, default=10)
    ap.add_argument("--duration", type=positive_seconds, default=60)
    ap.add_argument(
        "--storm-count", type=int, default=1, help="Number of scripts to touch each cycle"
    )
    args = ap.parse_args()

    try:
        target = discover_target(args.project)
    except ValueError as error:
        ap.error(str(error))
    if args.unity_file is None:
        args.unity_file = str(Path(target.project) / "Assets/Scripts/LongUnityScriptClaudeTest.cs")
    stop_time = time.time() + args.duration

    stats = {"pings": 0, "menus": 0, "mods": 0, "disconnects": 0, "errors": 0}
    tasks = []

    # Spawn clients
    for i in range(max(1, args.clients)):
        tasks.append(asyncio.create_task(client_loop(i, args.host, target, stop_time, stats)))

    # Spawn reload churn task
    tasks.append(
        asyncio.create_task(
            reload_churn_task(
                args.project,
                stop_time,
                args.unity_file,
                args.host,
                target,
                stats,
                storm_count=args.storm_count,
            )
        )
    )

    await asyncio.gather(*tasks)
    print(json.dumps({"port": target.port, "stats": stats}, indent=2))
    return 0 if stats["pings"] or stats.get("applies") else 1


if __name__ == "__main__":
    try:
        raise SystemExit(asyncio.run(main()))
    except KeyboardInterrupt:
        raise SystemExit(130)
