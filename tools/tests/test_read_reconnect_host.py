"""Replay isolated host-turn receipts and actual JSON-RPC request/reply journal records."""

import hashlib
import time
from functools import partial
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys

import anyio
import pytest

from tools import check_codex_interop as interop
from tools.experiments import live_agent_trial as trial
from tools.experiments.live_agent_wire import Journal, observe_closed_connections
from tools.experiments.read_reconnect_cohort import MODERN_VERSION
from tools.experiments.read_reconnect_host import manifest, score


def write(path, value):
    path.write_text(json.dumps(value), encoding="utf-8")


def record(journal, msg, outbound):
    journal.observe(json.dumps({"jsonrpc": "2.0", **msg}), from_client=outbound)


@pytest.mark.parametrize(
    ("variation", "expected", "reads", "failed", "missing"),
    [
        ("modern", 2, 6, 0, 0),
        ("legacy", 2, 6, 0, 0),
        ("tools", 2, 0, 0, 0),
        ("downgrade", 0, 6, 0, 0),
        ("conflicting_handshake", 0, 6, 0, 0),
        ("unmarked_after_modern_initialize", 0, 6, 0, 0),
        ("one_unmarked_read", 0, 6, 0, 0),
        ("wrong_answer", 0, 6, 0, 0),
        ("no_reply", 0, 6, 0, 3),
        ("rejected", 0, 6, 3, 0),
        ("no_close", 1, 6, 0, 0),
        ("lock_only", 2, 6, 0, 0),
        ("before_reply", 1, 6, 0, 0),
        ("eof_only", 1, 6, 0, 0),
        ("late_release", 1, 6, 0, 0),
        ("before_open", 1, 6, 0, 0),
        ("one_of_two", 1, 6, 0, 0),
        ("mutated", 0, 6, 0, 0),
        ("wrong_target", 0, 6, 0, 0),
    ],
)
def test_host_score_binds_turns_and_real_wire_methods(
    tmp_path, variation, expected, reads, failed, missing
):
    targets = ["First@aa", "Second@bb"]
    scenes = ["Entry", "Vault"]
    mode = "legacy" if variation == "legacy" else "modern"
    panel = manifest(targets, scenes, "core", mode)
    write(tmp_path / "manifest.json", panel)
    baseline = {
        key: {
            "instance": key,
            "scene": scene,
            "scene_path": f"Assets/{scene}.unity",
            "is_playing": False,
            "is_paused": False,
        }
        for key, scene in zip(targets, scenes)
    }
    expected_answer = {
        key: {k: row[k] for k in ("scene", "is_playing", "is_paused")}
        for key, row in baseline.items()
    }
    for case, prompts in panel["cases"].items():
        folder = tmp_path / case
        folder.mkdir()
        write(folder / "before.json", baseline)
        write(folder / "after.json", {} if variation == "mutated" else baseline)
        for phase_number, prompt in enumerate(prompts):
            phase = folder / str(phase_number)
            phase.mkdir()
            write(
                phase / "actor.json",
                {
                    "status": "completed",
                    "turn_started": True,
                    "turn_completed": True,
                    "prompt_sha256": hashlib.sha256(prompt.encode()).hexdigest(),
                    "answer": json.dumps({} if variation == "wrong_answer" else expected_answer),
                },
            )
            with (phase / f"wire-{phase_number}.jsonl").open("w", encoding="utf-8") as stream:
                journal = Journal(stream, cohort=True)
                journal.write(event="client_open")

                exchange = partial(record, journal)

                if variation in (
                    "legacy",
                    "downgrade",
                    "conflicting_handshake",
                    "unmarked_after_modern_initialize",
                ):
                    exchange({"id": 0, "method": "initialize", "params": {}}, True)
                    version = (
                        MODERN_VERSION
                        if variation == "unmarked_after_modern_initialize"
                        else "2025-06-18"
                    )
                    exchange({"id": 0, "result": {"protocolVersion": version}}, False)
                for index, key in enumerate(reversed(targets), 1):
                    native = variation != "tools"
                    meta = {"unity_instance": targets[0] if variation == "wrong_target" else key}
                    if variation not in (
                        "legacy",
                        "downgrade",
                        "unmarked_after_modern_initialize",
                    ) and not (variation == "one_unmarked_read" and index == 1):
                        meta["io.modelcontextprotocol/protocolVersion"] = MODERN_VERSION
                    params = (
                        {"uri": "mcpforunity://editor/state"}
                        if native
                        else {"name": "inspect_editor_state", "arguments": {"unity_instance": key}}
                    )
                    exchange(
                        {
                            "id": index,
                            "method": "resources/read" if native else "tools/call",
                            "params": {**params, "_meta": meta},
                        },
                        True,
                    )
                    if index == 1 and variation == "no_reply":
                        continue
                    if index == 1 and variation == "rejected":
                        exchange(
                            {"id": index, "error": {"code": -32000, "message": "refused"}}, False
                        )
                        continue
                    row = baseline[key]
                    payload = {
                        "success": True,
                        "data": {
                            "unity": {"instance_id": key},
                            "staleness": {"is_stale": False},
                            "editor": {
                                "active_scene": {"name": row["scene"], "path": row["scene_path"]},
                                "play_mode": {
                                    "is_changing": False,
                                    "is_playing": False,
                                    "is_paused": False,
                                },
                            },
                        },
                    }
                    result = (
                        {"contents": [{"text": json.dumps(payload)}]}
                        if native
                        else {"structuredContent": payload}
                    )
                    exchange({"id": index, "result": result}, False)
                if variation not in ("no_close", "lock_only", "before_reply"):
                    journal.write(event="client_eof")
            if variation not in ("no_close", "eof_only"):
                actor_path = phase / "actor.json"
                actor = json.loads(actor_path.read_bytes())
                release = time.time_ns()
                if variation == "late_release":
                    release += 10**12
                elif variation == "before_open":
                    release = 1
                elif variation == "before_reply":
                    events = (phase / f"wire-{phase_number}.jsonl").read_text(encoding="utf-8")
                    release = json.loads(events.splitlines()[0])["time_ns"]
                actor["observed_proxy_exits"] = {f"wire-{phase_number}": release}
                write(actor_path, actor)
            if variation == "one_of_two" and phase_number == 0:
                path = phase / "wire-extra.jsonl"
                with path.open("w", encoding="utf-8") as stream:
                    second = Journal(stream, cohort=True)
                    second.write(event="client_open")
                    second.write(event="initialize", protocol=MODERN_VERSION)
                    second.write(event="client_eof")
    receipt = score(tmp_path)
    assert receipt["cases_completed"] == expected
    assert receipt["turns_started"] == receipt["turns_completed"] == 3
    assert receipt["resource_read_attempts"] == reads
    assert receipt["failed_resource_reads"] == failed
    assert receipt["unreturned_resource_reads"] == missing


def test_host_launch_enables_modern_product_client_and_separate_journal():
    root = Path("/fixture")
    cmd = trial.actor_command(
        "codex",
        root,
        root,
        root / "server",
        "First@aa",
        {"profile": "full"},
        status_dir=root,
        cohort_mode="modern",
    )
    assert cmd[cmd.index("mcp_2026_07_28") - 1] == "--enable"
    assert 'mcp_servers.unityMCP.env.CODEX_MCP_PROTOCOL_VERSION="2026-07-28"' in cmd
    proxy_args = next(arg for arg in cmd if arg.startswith("mcp_servers.unityMCP.args="))
    assert "--cohort-wire" in json.loads(proxy_args.split("=", 1)[1])


@pytest.mark.skipif(
    os.getenv("UNITY_MCP_RUN_CODEX_INTEROP") != "1", reason="Opt-in installed Codex host"
)
@pytest.mark.asyncio
@pytest.mark.parametrize("mode", ["modern", "legacy"])
async def test_installed_offline_host_records_negotiation_and_direct_read(tmp_path, mode):
    """Exercise the capture proxy with the real host transport and an offline model provider."""
    codex = shutil.which("codex")
    binary = Path(sys.executable).with_name(
        "mcp-for-unity.exe" if os.name == "nt" else "mcp-for-unity"
    )
    assert codex and binary.is_file()
    home = tmp_path / "home"
    home.mkdir()
    command = trial.actor_command(
        codex,
        tmp_path,
        tmp_path,
        binary,
        "Probe@0",
        {"profile": "core"},
        status_dir=tmp_path / "status",
        cohort_mode=mode,
    )
    argv = next(
        part.split("=", 1)[1] for part in command if part.startswith("mcp_servers.unityMCP.args=")
    )
    environment = interop.fixture_environment(tmp_path)
    if mode == "modern":
        environment["CODEX_MCP_PROTOCOL_VERSION"] = MODERN_VERSION
    interop.write_config(
        home,
        {"unity": {"command": sys.executable, "args": json.loads(argv), "env": environment}},
        modern=mode == "modern",
    )
    with (tmp_path / "host.log").open("w", encoding="utf-8") as log:
        process = await anyio.open_process(
            [codex, "app-server"],
            cwd=tmp_path,
            env=interop.isolated_environment(home),
            stderr=log,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
        )
        async with anyio.create_task_group() as group:
            client = interop.AppServer(process)
            group.start_soon(client.read_messages)
            try:
                with anyio.fail_after(60):
                    await client.request(
                        "initialize",
                        {
                            "clientInfo": {"name": "read_cohort", "version": "1"},
                            "capabilities": {"experimentalApi": True},
                        },
                    )
                    await client.send({"method": "initialized"})
                    thread = await interop.start_thread(client, tmp_path)
                    result = await client.request(
                        "mcpServer/resource/read",
                        {
                            "threadId": thread,
                            "server": "unity",
                            "uri": "mcpforunity://doctor/runtime",
                        },
                    )
                    assert result["contents"]
                    await interop.unload_thread(client, thread)
            finally:
                with anyio.CancelScope(shield=True):
                    await interop.close_process(process)
    events = [
        json.loads(line)
        for p in tmp_path.glob("wire-*.jsonl")
        for line in p.read_text().splitlines()
    ]
    (request,) = [
        e for e in events if e.get("method") == "resources/read" and e["event"] == "request"
    ]
    assert any(e["event"] == "reply" and e["id"] == request["id"] and e["success"] for e in events)
    assert observe_closed_connections(tmp_path).keys() == {
        p.stem for p in tmp_path.glob("wire-*.jsonl")
    }
    if mode == "modern":
        assert any(
            e["event"] == "request_protocol"
            and e["id"] == request["id"]
            and e["protocol"] == MODERN_VERSION
            for e in events
        )
    else:
        assert any(e["event"] == "initialize" and e["protocol"] == "2025-06-18" for e in events)
