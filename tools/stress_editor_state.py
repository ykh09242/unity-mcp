#!/usr/bin/env python3
"""
Stress test for EditorStateCache.GetSnapshot() to reproduce GC allocation spikes.

This script rapidly polls the editor state to simulate an MCP client that frequently
checks Unity's readiness state. Run this while profiling in Unity to see if it
causes the GC spikes reported in GitHub issue #577.

Usage:
    python tools/stress_editor_state.py --duration 30 --interval 0.05

While this runs, open Unity Profiler and look for:
- EditorStateCache.OnUpdate
- EditorStateCache.GetSnapshot
- GC.Alloc spikes
"""

import asyncio
import argparse
import json
import time

if __package__:
    from tools import stress_mcp as bridge
else:
    import stress_mcp as bridge


def make_get_editor_state_frame() -> bytes:
    payload = {"type": "get_editor_state", "params": {}}
    return json.dumps(payload).encode("utf-8")


async def stress_loop(
    host: str, target: bridge.Target, duration: float, interval: float, verbose: bool
):
    stop_time = time.time() + duration
    stats = {"requests": 0, "errors": 0, "reconnects": 0}

    print(f"Starting editor state stress test...")
    print(f"  Target: {host}:{target.port}")
    print(f"  Duration: {duration}s")
    print(f"  Interval: {interval}s ({1 / interval:.1f} requests/sec)")
    print(f"  Press Ctrl+C to stop early")
    print()

    writer = None
    reader = None

    try:
        while time.time() < stop_time:
            try:
                # Connect if needed
                if writer is None:
                    reader, writer = await bridge.connect(host, target)
                    if verbose:
                        print(f"[{time.time():.2f}] Connected")

                # Send get_editor_state request
                await bridge.write_frame(writer, make_get_editor_state_frame())
                response = await asyncio.wait_for(bridge.read_frame(reader), timeout=bridge.TIMEOUT)
                data = bridge.successful_reply(response)
                if data.get("success") is not True:
                    raise ConnectionError("Editor state unavailable")
                stats["requests"] += 1

                if verbose and stats["requests"] % 20 == 0:
                    try:
                        seq = data.get("data", {}).get("sequence", "?")
                        print(f"[{time.time():.2f}] Request #{stats['requests']}, sequence={seq}")
                    except Exception:
                        print(f"[{time.time():.2f}] Request #{stats['requests']}")

                await asyncio.sleep(interval)

            except (OSError, RuntimeError, ValueError) as e:
                stats["errors"] += 1
                stats["reconnects"] += 1
                if verbose:
                    print(f"[{time.time():.2f}] Connection error: {e}, reconnecting...")
                if writer:
                    await bridge.close_writer(writer, stats)
                writer = None
                reader = None
                await asyncio.sleep(0.5)
    finally:
        if writer:
            await bridge.close_writer(writer, stats)

    elapsed = duration - max(0, stop_time - time.time())
    print()
    print("=" * 50)
    print("Results:")
    print(f"  Total requests: {stats['requests']}")
    print(f"  Errors: {stats['errors']}")
    print(f"  Reconnects: {stats['reconnects']}")
    print(f"  Elapsed: {elapsed:.1f}s")
    print(f"  Rate: {stats['requests'] / elapsed:.1f} requests/sec")
    print("=" * 50)
    return 0 if stats["requests"] else 1


async def main():
    parser = argparse.ArgumentParser(
        description="Stress test EditorStateCache.GetSnapshot() to reproduce GC spikes"
    )
    parser.add_argument("--host", default="127.0.0.1", help="Unity bridge host")
    parser.add_argument("--port", type=int, default=0, help="Unity bridge port (0=auto-discover)")
    parser.add_argument("--project", default=str(bridge.DEFAULT_PROJECT))
    parser.add_argument(
        "--duration", type=bridge.positive_seconds, default=30.0, help="Test duration in seconds"
    )
    parser.add_argument(
        "--interval",
        type=bridge.positive_seconds,
        default=0.05,
        help="Interval between requests (0.05 = 20/sec)",
    )
    parser.add_argument("-v", "--verbose", action="store_true", help="Verbose output")
    args = parser.parse_args()

    if not 0 <= args.port <= 65535:
        parser.error("Invalid Unity bridge port")
    try:
        target = (
            bridge.Target("", args.port, "") if args.port else bridge.discover_target(args.project)
        )
    except ValueError as error:
        parser.error(str(error))
    return await stress_loop(args.host, target, args.duration, args.interval, args.verbose)


if __name__ == "__main__":
    try:
        raise SystemExit(asyncio.run(main()))
    except KeyboardInterrupt:
        raise SystemExit(130)
