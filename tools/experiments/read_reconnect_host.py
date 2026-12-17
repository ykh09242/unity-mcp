"""Run or score sealed hosted read trials using the existing Codex actor and wire journal."""

import argparse
import asyncio
import hashlib
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile

from mcp import Client, StdioServerParameters

from tools.experiments import live_agent_trial as trial
from tools.experiments import live_agent_wire as wire
from tools.experiments.read_reconnect_cohort import (
    MODERN_VERSION,
    SEAL,
    direct_read,
    observe,
    sealed_requests,
)


def manifest(instances, scenes, profile, mode):
    if len(instances) != 2 or len(set(instances)) != 2 or len(scenes) != 2 or len(set(scenes)) != 2:
        raise ValueError("Two distinct Editor IDs and independently known scene names are required")
    targets = dict(zip(("first", "second"), instances))
    cases = {
        case["id"]: [
            case[key].format(**targets) for key in ("request", "reconnect_request") if key in case
        ]
        for case in sealed_requests()
    }
    return {
        "seal": SEAL,
        "profile": profile,
        "mode": mode,
        "instances": instances,
        "expected_scenes": scenes,
        "cases": cases,
    }


async def snapshot(panel, server, status):
    """Commission the private inventory and collect independent pre/post observations."""
    instances = panel["instances"]
    transport = StdioServerParameters(
        command=str(server),
        args=wire.server_arguments(panel["profile"], instances[0]),
        env=wire.server_environment(status),
    )
    audit = {"reads": []}
    async with Client(transport, mode="legacy", cache=None, read_timeout_seconds=30) as client:
        groups = await direct_read(client, audit, "mcpforunity://tool-groups")
        inventory = await direct_read(client, audit, "mcpforunity://instances")
        if groups["profile"] != panel["profile"] or set(instances) != {
            item["id"] for item in inventory["instances"]
        }:
            raise ValueError(
                "Commissioning requires the expected profile and exactly two owned Editors"
            )
        observations = {}
        for instance, scene in zip(instances, panel["expected_scenes"]):
            reply = await direct_read(client, audit, "mcpforunity://editor/state", instance)
            observations[instance] = observe(reply, instance, scene)
    return observations


def state_evidence(request, reply, baseline):
    uri = "mcpforunity://editor/state"
    args = request["arguments"]
    name = request["name"]
    try:
        if name == "read_unity_resource" and args.get("uri") == uri:
            reply = json.loads(reply["contents"][0]["text"])
        elif name not in (uri, "inspect_editor_state"):
            return None
        instance = reply["data"]["unity"]["instance_id"]
        target = request.get("instance") or args.get("unity_instance")
        if target is not None and target != instance:
            return None
        reference = baseline[instance]
        if observe(reply, instance, reference["scene"]) == reference:
            return instance
    except (IndexError, KeyError, TypeError, ValueError):
        pass
    return None


def score_phase(folder, prompt, baseline, mode, required_order=()):
    actor_path = folder / "actor.json"
    actor = json.loads(actor_path.read_bytes()) if actor_path.is_file() else {}
    attempts = []
    observations = []
    protocols = set()
    connections = []
    missing = 0
    unverified_tools = set()
    for capture in sorted(folder.glob("wire-*.jsonl")):
        pending = {}
        handshake = None
        versions = {}
        used_protocols = set()
        read_only = {
            "set_active_instance",
            "read_unity_resource",
            "inspect_editor_state",
            "search_unity_tools",
        }
        lifetime = {"id": capture.stem, "opened": None, "client_eof": None, "closed": None}
        lifetime["last_event"] = 0
        for line in capture.read_text(encoding="utf-8").splitlines():
            event = json.loads(line)
            kind = event["event"]
            stamp = event.get("time_ns")
            if type(stamp) is not int or stamp <= 0:
                lifetime["last_event"] = None
            elif lifetime["last_event"] is not None:
                lifetime["last_event"] = max(lifetime["last_event"], stamp)
            if kind == "client_open":
                lifetime["opened"] = event["time_ns"]
            elif kind == "client_eof":
                lifetime["client_eof"] = event["time_ns"]
            elif kind == "initialize":
                handshake = event["protocol"]
                if handshake:
                    used_protocols.add(handshake)
            elif kind == "request_protocol":
                if event["id"] in pending:
                    versions[event["id"]] = event["protocol"]
                used_protocols.add(event["protocol"])
            elif kind == "inventory":
                read_only.update(event.get("read_only_tools", []))
            elif kind == "request":
                pending[event["id"]] = event
                if event.get("protocol"):
                    used_protocols.add(event["protocol"])
                elif mode == "modern":
                    used_protocols.add("unobserved")
                if event["method"] == "resources/read":
                    attempts.append(event)
                elif event["name"] not in read_only and (
                    event["name"],
                    event["arguments"].get("action"),
                ) not in {
                    ("manage_tools", "describe"),
                    ("manage_tools", "search"),
                    ("manage_tools", "list_instances"),
                    ("manage_scene", "get_active"),
                }:
                    unverified_tools.add(event["name"])
            elif kind == "reply":
                request = pending.pop(event["id"])
                request["success"] = event["success"]
                accepted = versions.pop(event["id"], None)
                if event["success"]:
                    # Stateless reads prove their version per accepted request; a
                    # handshake-era client negotiates its version once at initialize.
                    used_protocols.add(
                        accepted or (handshake if mode == "legacy" else None) or "unobserved"
                    )
                    instance = state_evidence(request, event["result"], baseline)
                    if instance:
                        observations.append((request["time_ns"], instance))
        missing += len(pending)
        # EOF can also mean a failed write while the proxy is still draining
        # the child. Only the lock observation proves this capture has ended.
        releases = actor.get("observed_proxy_exits")
        if isinstance(releases, dict):
            lifetime["closed"] = releases.get(capture.stem)
        connections.append(lifetime)
        protocols.update(used_protocols or {"unobserved"})
        if mode == "legacy" and not handshake:
            protocols.add("unobserved")
    observed = list(dict.fromkeys(target for _, target in sorted(observations)))
    expected = {
        target: {key: observation[key] for key in ("scene", "is_playing", "is_paused")}
        for target, observation in baseline.items()
    }
    try:
        # JSON booleans and integers must stay distinct.
        answer = json.loads(actor.get("answer", ""))
        answer_matches = json.dumps(answer, sort_keys=True) == json.dumps(expected, sort_keys=True)
    except ValueError:
        answer_matches = False
    verified_protocol = (
        protocols == {MODERN_VERSION}
        if mode == "modern"
        else bool(protocols) and protocols <= {"2025-06-18", "2025-11-25"}
    )
    return {
        "completed": bool(
            actor.get("status") == "completed"
            and actor.get("turn_started") is True
            and actor.get("turn_completed") is True
            and not actor.get("other_integrations")
            and actor.get("prompt_sha256") == hashlib.sha256(prompt.encode()).hexdigest()
            and verified_protocol
            and set(observed) == set(baseline)
            and (not required_order or observed == list(required_order))
            and not unverified_tools
            and answer_matches
        ),
        "answer_matches": answer_matches,
        "observed_instances": observed,
        "turn_started": actor.get("turn_started") is True,
        "turn_completed": actor.get("turn_completed") is True,
        "unverified_read_only_tools": sorted(unverified_tools),
        "protocols": sorted(protocols),
        "connections": connections,
        "resource_read_attempts": len(attempts),
        "failed_resource_reads": sum(item.get("success") is False for item in attempts),
        "unreturned_resource_reads": sum("success" not in item for item in attempts),
        "unreturned_requests": missing,
    }


def score(root):
    raw = json.loads((root / "manifest.json").read_bytes())
    panel = manifest(raw["instances"], raw["expected_scenes"], raw["profile"], raw["mode"])
    if raw != panel:
        raise ValueError("Hosted manifest differs from the sealed inputs")
    rows = []
    for case, prompts in panel["cases"].items():
        folder = root / case
        before = (
            json.loads((folder / "before.json").read_bytes())
            if (folder / "before.json").is_file()
            else {}
        )
        after = (
            json.loads((folder / "after.json").read_bytes())
            if (folder / "after.json").is_file()
            else {}
        )
        preserved = (
            set(before) == set(panel["instances"])
            and before == after
            and all(
                before[key]["scene"] == name and before[key]["instance"] == key
                for key, name in zip(panel["instances"], panel["expected_scenes"])
            )
        )
        phases = [
            score_phase(
                folder / str(i),
                p,
                before,
                panel["mode"],
                panel["instances"][::-1] if len(prompts) == 2 else (),
            )
            for i, p in enumerate(prompts)
        ]
        connected = all(
            phase["connections"]
            and all(type(c["opened"]) is int and c["opened"] > 0 for c in phase["connections"])
            for phase in phases
        )
        if len(phases) == 2 and connected:
            first = phases[0]["connections"]
            next_open = min(c["opened"] for c in phases[1]["connections"])
            ids = [{c["id"] for c in p["connections"]} for p in phases]
            connected = ids[0].isdisjoint(ids[1]) and all(
                type(c["closed"]) is int
                and c["last_event"] is not None
                and c["opened"] <= c["last_event"] <= c["closed"] <= next_open
                and (
                    c["client_eof"] is None
                    or type(c["client_eof"]) is int
                    and c["opened"] <= c["client_eof"] <= c["closed"]
                )
                for c in first
            )
        rows.append(
            {
                "id": case,
                "completed": bool(preserved and connected and all(p["completed"] for p in phases)),
                "observed_state_preserved": preserved,
                "phases": phases,
            }
        )
    phases = [p for row in rows for p in row["phases"]]
    return {
        "actor": "hosted Codex capture",
        "profile": panel["profile"],
        "requested_mode": panel["mode"],
        "seal": SEAL,
        "cases_completed": sum(row["completed"] for row in rows),
        "cases_assigned": len(rows),
        "turns_assigned": len(phases),
        "turns_started": sum(p["turn_started"] for p in phases),
        "turns_completed": sum(p["turn_completed"] for p in phases),
        **{
            key: sum(p[key] for p in phases)
            for key in (
                "resource_read_attempts",
                "failed_resource_reads",
                "unreturned_resource_reads",
            )
        },
        "cases": rows,
    }


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    actions = parser.add_subparsers(dest="action", required=True)
    replay = actions.add_parser("score-reads")
    replay.add_argument("--root", required=True, type=Path)
    for action in ("read-manifest", "run-reads"):
        sub = actions.add_parser(action)
        sub.add_argument("--instance", action="append", required=True)
        sub.add_argument("--expected-scene", action="append", required=True)
        sub.add_argument("--profile", choices=("core", "full"), required=True)
        sub.add_argument("--mode", choices=("modern", "legacy"), required=True)
        if action == "run-reads":
            sub.add_argument(
                "--root", required=True, type=Path, help="New private capture directory"
            )
            sub.add_argument("--status-dir", required=True, type=Path)
            sub.add_argument("--codex", default="codex")
            sub.add_argument(
                "--server",
                type=Path,
                default=Path(sys.executable).with_name(
                    "mcp-for-unity.exe" if os.name == "nt" else "mcp-for-unity"
                ),
            )
    args = parser.parse_args(argv)
    if args.action != "score-reads":
        panel = manifest(args.instance, args.expected_scene, args.profile, args.mode)
        if args.action == "read-manifest":
            print(json.dumps(panel, indent=2))
            return
        codex = shutil.which(args.codex)
        if not codex or not args.server.is_file() or not args.status_dir.is_dir():
            parser.error(
                "Run requires an installed Codex host, server and private Editor status directory"
            )
        args.root.mkdir(parents=True, exist_ok=False)
        trial.write(args.root / "manifest.json", panel)
        trial.write(args.root / "actor-version.json", trial.actor_version(codex))
        for case, prompts in panel["cases"].items():
            folder = args.root / case
            folder.mkdir()
            before = asyncio.run(snapshot(panel, args.server.resolve(), args.status_dir.resolve()))
            trial.write(folder / "before.json", before)
            try:
                for i, prompt in enumerate(prompts):
                    phase = folder / str(i)
                    phase.mkdir()
                    with tempfile.TemporaryDirectory(prefix="read-reconnect-actor-") as neutral:
                        cmd = trial.actor_command(
                            codex,
                            Path(neutral),
                            phase.resolve(),
                            args.server.resolve(),
                            args.instance[0],
                            panel,
                            status_dir=args.status_dir.resolve(),
                            cohort_mode=args.mode,
                        )
                        actor = trial.run_actor(cmd, prompt, phase)
                        actor["observed_proxy_exits"] = wire.observe_closed_connections(phase)
                        trial.write(phase / "actor.json", actor)
            finally:
                after = asyncio.run(
                    snapshot(panel, args.server.resolve(), args.status_dir.resolve())
                )
                trial.write(folder / "after.json", after)
    receipt = score(args.root)
    print(json.dumps(receipt, indent=2))
    if receipt["cases_completed"] != receipt["cases_assigned"]:
        raise SystemExit(1)
