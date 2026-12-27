"""
Port discovery utility for MCP for Unity Server.

What changed and why:
- Unity now writes a per-project port file named like
  `~/.unity-mcp/unity-mcp-port-<hash>.json` to avoid projects overwriting
  each other's saved port. The legacy file `unity-mcp-port.json` may still
  exist.
- This module now scans for both patterns, prefers the most recently
  modified file, and verifies that the port is actually a MCP for Unity listener
  (quick socket connect + ping) before choosing it.
"""

from concurrent.futures import ThreadPoolExecutor
from contextvars import copy_context
from collections.abc import Callable
from contextlib import contextmanager
from contextvars import ContextVar
from importlib import import_module
import hashlib
import hmac
import json
import logging
import os
import re
import secrets
from datetime import datetime, timezone
from pathlib import Path
import socket
import struct
import time
from typing import TextIO

from models.models import UnityInstanceInfo
from transport.legacy import stdio_credentials
from transport.legacy.stdio_auth import authentication_proof

logger = logging.getLogger("mcp-for-unity-server")
_discovery_check: ContextVar[Callable[[], float | None] | None] = ContextVar(
    "discovery_check", default=None
)


def open_status_snapshot(path: Path) -> TextIO:
    """Keep reading one heartbeat version while the Editor replaces its directory entry."""
    if os.name != "nt":
        return path.open("r", encoding="utf-8")

    winapi = import_module("_winapi")
    msvcrt = import_module("msvcrt")

    def open_shared(name: str, flags: int) -> int:
        # FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE. No delete
        # access is requested for the reader itself.
        handle = winapi.CreateFile(name, winapi.GENERIC_READ, 7, 0, winapi.OPEN_EXISTING, 0, 0)
        try:
            return msvcrt.open_osfhandle(handle, flags)
        except BaseException:
            winapi.CloseHandle(handle)
            raise

    return open(path, "r", encoding="utf-8", opener=open_shared)


def native_project_hash(assets: object) -> str | None:
    if not isinstance(assets, str) or not assets:
        return None
    # Unity hashes the exact UTF-8 Application.dataPath, including its original case and separators.
    try:
        return hashlib.sha1(assets.encode("utf-8"), usedforsecurity=False).hexdigest()[:16]
    except UnicodeEncodeError:
        return None


def heartbeat_hash(path: Path, data: dict) -> tuple[str, str | None]:
    """Recover a native short filename alias only for a generation-bound matching Assets path."""
    filename_hash = path.name.replace("unity-mcp-status-", "").replace(".json", "")
    if re.fullmatch(r"[0-9a-f]{32}", str(data.get("listener_generation"))) is None:
        return filename_hash, None
    full = native_project_hash(data.get("project_path"))
    if full and filename_hash in (full[:8], full):
        return full, full[:8]
    return filename_hash, None


def heartbeat_time(data: dict) -> datetime | None:
    try:
        return datetime.fromisoformat(data["last_heartbeat"].replace("Z", "+00:00")).astimezone(
            timezone.utc
        )
    except (AttributeError, KeyError, ValueError, OverflowError, OSError):
        return None


def stale_reload_is_ready(data: dict, project: str) -> bool:
    stamp = heartbeat_time(data)
    generation = data.get("listener_generation")
    if (
        data.get("reloading") is not True
        or data.get("reason") not in (None, "reloading")
        or stamp is None
        or (datetime.now(timezone.utc) - stamp).total_seconds() < 60
        or type(data.get("unity_port")) is not int
        or not isinstance(generation, str)
        or not re.fullmatch(r"[0-9a-f]{32}", generation)
        or native_project_hash(data.get("project_path")) != project
    ):
        return False
    return (
        PortDiscovery._try_probe_unity_mcp(data["unity_port"], readiness=(generation, project))
        is True
    )


def selector_port(value: str, instances: list) -> int | None:
    """Keep full 16-digit identities and observed legacy 8-digit hashes out of port lookup."""
    if not value.isascii() or not value.isdigit() or len(value) == 16:
        return None
    if len(value) == 8 and any(
        getattr(row, "hash", None) == value or getattr(row, "legacy_hash", None) == value
        for row in instances
    ):
        return None
    digits = value.lstrip("0") or "0"
    return int(digits) if len(digits) <= 5 else None


class ConflictingProjectIdentity(ConnectionError):
    """Current listener observations bind one exact selector to different project roots."""


def matches_project_id(identifier: str, instance: UnityInstanceInfo) -> bool:
    return instance.id == identifier or (
        getattr(instance, "legacy_hash", None) is not None
        and identifier == f"{instance.name}@{instance.legacy_hash}"
    )


def exact_project_instance(
    identifier: str, instances: list[UnityInstanceInfo]
) -> UnityInstanceInfo | None:
    """Select the newest viable endpoint only when the exact ID names one project path."""
    selected = None
    for instance in instances:
        if not matches_project_id(identifier, instance):
            continue
        if selected is None:
            selected = instance
        elif instance.path != selected.path or instance.id != selected.id:
            raise ConflictingProjectIdentity(
                f"Multiple Unity project paths advertise the same instance ID '{identifier}'."
            )
    return selected


def match_bare_selector(value: str, instances: list, *, stdio: bool, exact_hash: bool = False):
    """Resolve against one inventory; ambiguity at a higher priority cannot select a name."""
    if not value:
        return None
    matches = []
    if not exact_hash and stdio and (port := selector_port(value, instances)) is not None:
        matches = [row for row in instances if getattr(row, "port", None) == port]
    if not matches:
        lookup = value.lower()
        matches = [
            row
            for row in instances
            if (getattr(row, "hash", None) or "").lower().startswith(lookup)
        ]
        if exact_hash or stdio or len(value) == 8 or re.fullmatch(r"[0-9a-f]{16}", lookup):
            exact = [
                row
                for row in matches
                if row.hash.lower() == lookup
                or (stdio and getattr(row, "legacy_hash", None) == lookup)
            ]
            if exact or exact_hash:
                matches = exact
    if not matches and stdio and not exact_hash:
        matches = [row for row in instances if getattr(row, "name", None) == value]
    if len(matches) > 1:
        raise ValueError(
            f"Selector '{value}' is ambiguous and matches multiple instances: "
            f"{', '.join(row.id for row in matches)}. Provide the full Name@hash from mcpforunity://instances."
        )
    return matches[0] if matches else None


@contextmanager
def discovery_checks(check: Callable[[], float | None]):
    """Carry the owning selection's live deadline and cancellation into each probe."""
    token = _discovery_check.set(check)
    try:
        yield
    finally:
        _discovery_check.reset(token)


def check_discovery() -> float | None:
    check = _discovery_check.get()
    return check() if check is not None else None


@contextmanager
def checked_lock(lock, check: Callable[[], float | None] | None = None):
    """Wait within the caller's budget and release only an acquired lock."""
    check = check or _discovery_check.get()
    if check is None:
        with lock:
            yield
        return
    while True:
        deadline = check()
        wait = 0.05 if deadline is None else min(0.05, max(0.0, deadline - time.monotonic()))
        if lock.acquire(timeout=wait):
            break
    try:
        check()
        yield
    finally:
        lock.release()


def _is_pong_reply(reply: object) -> bool:
    if not isinstance(reply, dict):
        return False
    if reply.get("status") == "success":
        reply = reply.get("result")
    elif "status" in reply:
        return False
    return isinstance(reply, dict) and reply.get("message") == "pong"


class PortDiscovery:
    """Handles port discovery from Unity Bridge registry"""

    REGISTRY_FILE = "unity-mcp-port.json"  # legacy single-project file
    DEFAULT_PORT = 6400
    CONNECT_TIMEOUT = 0.3  # seconds, keep this snappy during discovery

    @staticmethod
    def get_registry_path() -> Path:
        """PortManager persists both port files in the user profile, independent of heartbeats."""
        return Path.home() / ".unity-mcp" / PortDiscovery.REGISTRY_FILE

    @staticmethod
    def get_registry_dir() -> Path:
        """Locate the Editor's status snapshots, which can use a separate directory."""
        env_dir = os.environ.get("UNITY_MCP_STATUS_DIR")
        if env_dir and env_dir.strip():
            return Path(env_dir)
        return PortDiscovery.get_registry_path().parent

    @staticmethod
    def list_candidate_files() -> list[Path]:
        """Return candidate registry files, newest first.
        Includes hashed per-project files and the legacy file (if present).
        """
        legacy = PortDiscovery.get_registry_path()
        base = legacy.parent
        candidates: list[tuple[Path, float]] = []
        for path in base.glob("unity-mcp-port-*.json"):
            try:
                candidates.append((path, path.stat().st_mtime))
            except FileNotFoundError:
                # Unity can remove a registry file between enumeration and stat.
                continue
        hashed = [path for path, _ in sorted(candidates, key=lambda entry: entry[1], reverse=True)]
        if legacy.exists():
            # Put legacy at the end so hashed, per-project files win
            hashed.append(legacy)
        return hashed

    @staticmethod
    def _try_probe_unity_mcp(port: int, *, readiness: tuple[str, str] | None = None) -> str | bool:
        """Return the advertised v2 launch, True for a legacy pong, or False on failure.
        Current greetings identify candidates without authenticating a disposable peer.
        Only recognized legacy peers receive a ping.
        """
        original = check_discovery()
        deadline = time.monotonic() + PortDiscovery.CONNECT_TIMEOUT
        if original is not None:
            deadline = min(deadline, original)
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return False
        guarded = _discovery_check.get() is not None
        try:
            with socket.create_connection(("127.0.0.1", port), remaining) as s:

                def remaining_time() -> float:
                    check_discovery()
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        raise TimeoutError("Discovery probe deadline expired")
                    return remaining

                def receive(count: int) -> bytes:
                    while True:
                        remaining = remaining_time()
                        s.settimeout(min(0.05, remaining) if guarded else remaining)
                        try:
                            chunk = s.recv(count)
                        except socket.timeout:
                            if guarded:
                                continue
                            raise
                        remaining_time()
                        return chunk

                def receive_exact(count: int) -> bytes:
                    result = bytearray()
                    while len(result) < count:
                        chunk = receive(count - len(result))
                        if not chunk:
                            raise EOFError("Discovery peer closed the frame")
                        result.extend(chunk)
                    return bytes(result)

                try:
                    # Read one bounded complete line, including fragmented TCP greetings.
                    handshake = bytearray()
                    while len(handshake) < 512:
                        chunk = receive(1)
                        if not chunk:
                            return False
                        handshake.extend(chunk)
                        if chunk == b"\n":
                            break
                    if not handshake.endswith(b"\n"):
                        return False
                    banner = bytes(handshake).decode("ascii").rstrip("\r\n")
                    current = re.fullmatch(
                        r"WELCOME UNITY-MCP 2 FRAMING=1 AUTH=HMAC-SHA256 "
                        r"SERVER=([0-9a-f]{32}) CHALLENGE=([0-9a-f]{64})",
                        banner,
                    )
                    if readiness is not None:
                        expected, project = readiness
                        if not current or current[1] != expected:
                            return False
                        token = stdio_credentials.read_stdio_token(expected)
                        if not token:
                            return False
                        nonce = secrets.token_hex(32)
                        fields = [expected, current[2], nonce, project]
                        payload = json.dumps(
                            {
                                "type": "observe_readiness",
                                "version": 2,
                                "project_hash": project,
                                "client_nonce": nonce,
                                "proof": authentication_proof(token, ["observe", *fields]),
                            }
                        ).encode("ascii")
                        s.settimeout(remaining_time())
                        s.sendall(struct.pack(">Q", len(payload)) + payload)
                        header = receive_exact(8)
                        length = struct.unpack(">Q", header)[0]
                        if not 1 <= length <= 1024:
                            return False
                        proof = json.loads(receive_exact(length)).get("ready_proof")
                        return isinstance(proof, str) and hmac.compare_digest(
                            proof, authentication_proof(token, ["ready", *fields])
                        )
                    if current:
                        # Authentication would replace the active authenticated client.
                        return current[1]
                    if banner in ("WELCOME UNITY-MCP 1", "MCP/0.1"):
                        s.settimeout(remaining_time())
                        s.sendall(b"ping")
                        response = bytearray()
                        while len(response) < 512:
                            chunk = receive(512 - len(response))
                            if not chunk:
                                return False
                            response.extend(chunk)
                            try:
                                reply = json.loads(response)
                            except (json.JSONDecodeError, UnicodeDecodeError):
                                # TCP may split a JSON value or a UTF-8 character.
                                continue
                            return _is_pong_reply(reply)
                        return False
                    if banner not in ("WELCOME UNITY-MCP 1 FRAMING=1", "MCP/0.1 FRAMING=1"):
                        return False

                    # 2. Send framed ping command
                    # Frame format: 8-byte length header (big-endian uint64) + payload
                    payload = b"ping"
                    header = struct.pack(">Q", len(payload))
                    s.settimeout(remaining_time())
                    s.sendall(header + payload)

                    # 3. Receive framed response
                    response_header = receive_exact(8)

                    response_length = struct.unpack(">Q", response_header)[0]
                    if response_length > 10000:  # Sanity check
                        return False

                    response = receive_exact(response_length)
                    return _is_pong_reply(json.loads(response))
                except Exception as e:
                    logger.debug(f"Port probe failed for {port}: {e}")
                    return False
        except Exception as e:
            logger.debug(f"Connection failed for port {port}: {e}")
            return False

    @staticmethod
    def _read_latest_status() -> dict | None:
        try:
            base = PortDiscovery.get_registry_dir()
            status_files = sorted(
                base.glob("unity-mcp-status-*.json"),
                key=lambda p: p.stat().st_mtime,
                reverse=True,
            )
            if not status_files:
                return None
            with open_status_snapshot(status_files[0]) as f:
                return json.load(f)
        except Exception:
            return None

    @staticmethod
    def discover_unity_port() -> int:
        """
        Discover Unity port by scanning per-project and legacy registry files.
        Prefer the newest file whose port responds; fall back to first parsed
        value; finally default to 6400.

        Returns:
            Port number to connect to
        """
        # Prefer the latest heartbeat status if it points to a responsive port
        status = PortDiscovery._read_latest_status()
        if status:
            port = status.get("unity_port")
            if isinstance(port, int) and PortDiscovery._try_probe_unity_mcp(port):
                logger.info(f"Using Unity port from status: {port}")
                return port

        candidates = PortDiscovery.list_candidate_files()

        first_seen_port: int | None = None

        for path in candidates:
            check_discovery()
            try:
                with open(path, "r") as f:
                    cfg = json.load(f)
                unity_port = cfg.get("unity_port")
                if isinstance(unity_port, int):
                    if first_seen_port is None:
                        first_seen_port = unity_port
                    if PortDiscovery._try_probe_unity_mcp(unity_port):
                        logger.info(f"Using Unity port from {path.name}: {unity_port}")
                        return unity_port
            except Exception as e:
                logger.warning(f"Could not read port registry {path}: {e}")

        if first_seen_port is not None:
            logger.info(f"No responsive port found; using first seen value {first_seen_port}")
            return first_seen_port

        # Fallback to default port
        logger.info(f"No port registry found; using default port {PortDiscovery.DEFAULT_PORT}")
        return PortDiscovery.DEFAULT_PORT

    @staticmethod
    def get_port_config() -> dict | None:
        """
        Get the most relevant port configuration from registry.
        Returns the most recent hashed file's config if present,
        otherwise the legacy file's config. Returns None if nothing exists.

        Returns:
            Port configuration dict or None if not found
        """
        candidates = PortDiscovery.list_candidate_files()
        if not candidates:
            return None
        for path in candidates:
            try:
                with open(path, "r") as f:
                    return json.load(f)
            except Exception as e:
                logger.warning(f"Could not read port configuration {path}: {e}")
        return None

    @staticmethod
    def _extract_project_name(project_path: str) -> str:
        """Extract project name from Assets path.

        Examples:
            /Users/sakura/Projects/MyGame/Assets -> MyGame
            C:\\Projects\\TestProject\\Assets -> TestProject
        """
        if not project_path:
            return "Unknown"

        try:
            # Remove trailing /Assets or \Assets
            path = project_path.rstrip("/\\")
            if path.endswith("Assets"):
                path = path[:-6].rstrip("/\\")

            # Get the last directory name
            name = os.path.basename(path)
            return name if name else "Unknown"
        except Exception:
            return "Unknown"

    @staticmethod
    def discover_all_unity_instances() -> list[UnityInstanceInfo]:
        """
        Discover all running Unity Editor instances by scanning status files.

        Returns:
            List of UnityInstanceInfo objects for all discovered instances
        """
        return PortDiscovery._discover_status_entries(PortDiscovery._read_status_entries())

    @staticmethod
    def _read_status_entries() -> list[tuple[Path, dict, datetime]]:
        """Read the metadata snapshot before deciding which ports to probe."""
        entries = []
        base = PortDiscovery.get_registry_dir()
        for path in base.glob("unity-mcp-status-*.json"):
            check_discovery()
            try:
                with open_status_snapshot(path) as stream:
                    modified = datetime.fromtimestamp(
                        os.fstat(stream.fileno()).st_mtime, timezone.utc
                    )
                    data = json.load(stream)
                if isinstance(data, dict):
                    entries.append((path, data, modified))
            except Exception as exc:
                logger.debug(f"Failed to parse status file {path}: {exc}")
        return entries

    @staticmethod
    def discover_unity_instance(instance_id: str) -> UnityInstanceInfo | None:
        """Probe an exact target and all identities competing for its ports.

        Check competing heartbeats against the same listener greeting as a full scan.
        Missing or displaced targets let the caller fall back to a full scan.
        """
        return exact_project_instance(
            instance_id, PortDiscovery.discover_target_candidates(instance_id)
        )

    @staticmethod
    def discover_target_candidates(
        instance_id: str, previous_port: int | None = None
    ) -> list[UnityInstanceInfo]:
        """Probe only ports advertised for the ID or previously owned by that target."""
        entries = PortDiscovery._read_status_entries()
        target_ports = {previous_port} if previous_port is not None else set()
        for path, data, _ in entries:
            hash_value, legacy_hash = heartbeat_hash(path, data)
            name = PortDiscovery._extract_project_name(data.get("project_path", ""))
            port = data.get("unity_port")
            if isinstance(port, int) and (
                f"{name}@{hash_value}" == instance_id
                or legacy_hash
                and f"{name}@{legacy_hash}" == instance_id
            ):
                target_ports.add(port)
        competing_entries = [
            entry
            for entry in entries
            if isinstance(entry[1].get("unity_port"), int)
            and entry[1]["unity_port"] in target_ports
        ]
        return PortDiscovery._discover_status_entries(competing_entries)

    @staticmethod
    def _discover_status_entries(
        entries: list[tuple[Path, dict, datetime]],
    ) -> list[UnityInstanceInfo]:
        """Apply the same liveness, reload and metadata precedence to any scan."""
        instances_by_port: dict[int, tuple[UnityInstanceInfo, datetime]] = {}
        # A scan is one liveness snapshot: legacy/duplicate status files for a
        # port do not need additional handshakes. Metadata still competes below.
        candidates = []
        ports: dict[int, None] = {}
        conflicting_ports: set[int] = set()
        for status_path, data, file_mtime in entries:
            check_discovery()
            try:
                hash_value, legacy_hash = heartbeat_hash(status_path, data)

                # Extract information
                project_path = data.get("project_path", "")
                project_name = PortDiscovery._extract_project_name(project_path)
                port = data.get("unity_port")
                reload_heartbeat = bool(data.get("reloading") or data.get("reason") == "reloading")
                is_reloading = reload_heartbeat
                generation = data.get("listener_generation")
                if data.get("reason") in ("starting", "start_failed", "stopped", "port_busy"):
                    continue
                if generation is not None and (
                    not isinstance(generation, str) or not re.fullmatch(r"[0-9a-f]{32}", generation)
                ):
                    continue
                if "listener_generation" in data and generation is None and not is_reloading:
                    continue  # This Editor has not published a bound launch.

                # Parse last_heartbeat
                last_heartbeat = heartbeat_time(data)

                candidates.append(
                    (
                        status_path,
                        data,
                        file_mtime,
                        hash_value,
                        legacy_hash,
                        project_path,
                        project_name,
                        port,
                        reload_heartbeat,
                        generation,
                        last_heartbeat,
                    )
                )
                if type(port) is int and 0 < port <= 65535:
                    ports[port] = None
            except Exception as e:
                logger.debug(f"Failed to parse status file {status_path}: {e}")

        def probe_status(port):
            try:
                return PortDiscovery._try_probe_unity_mcp(port)
            except Exception:
                check_discovery()
                return False

        if len(ports) < 2:
            probes_by_port = {port: probe_status(port) for port in ports}
        else:
            # Only the local Editor registrations in this snapshot are eligible.
            # Preserve discovery deadlines and bound outstanding work per scan.
            probes_by_port = {}
            ordered = list(ports)
            with ThreadPoolExecutor(max_workers=8, thread_name_prefix="editor-status") as pool:
                for start in range(0, len(ordered), 8):
                    check_discovery()
                    futures = {
                        port: pool.submit(copy_context().run, probe_status, port)
                        for port in ordered[start : start + 8]
                    }
                    for port, future in futures.items():
                        probes_by_port[port] = future.result()
        for (
            status_path,
            data,
            file_mtime,
            hash_value,
            legacy_hash,
            project_path,
            project_name,
            port,
            reload_heartbeat,
            generation,
            last_heartbeat,
        ) in candidates:
            check_discovery()
            try:
                is_reloading = reload_heartbeat
                probe = probes_by_port.get(port, False) if isinstance(port, int) else False
                if isinstance(probe, str) and generation != probe:
                    continue
                if probe is True and "listener_generation" in data:
                    continue
                if (
                    is_reloading
                    and isinstance(probe, str)
                    and stale_reload_is_ready(data, hash_value)
                ):
                    is_reloading = False

                if not probe:
                    # If Unity says it's reloading and the status is fresh, don't drop the instance.
                    freshness = last_heartbeat or file_mtime
                    now = datetime.now(timezone.utc)

                    age_s = (now - freshness).total_seconds()

                    if is_reloading and age_s < 60:
                        pass  # keep it, status="reloading"
                    else:
                        logger.debug(
                            f"Instance {project_name}@{hash_value} has heartbeat but port {port} not responding"
                        )
                        continue

                freshness = last_heartbeat or file_mtime

                existing = instances_by_port.get(port)
                if existing:
                    existing_instance, existing_time = existing
                    if (
                        existing_instance.hash != hash_value
                        or existing_instance.path != project_path
                    ):
                        conflicting_ports.add(port)
                        continue
                    if existing_time >= freshness:
                        logger.debug(
                            f"Skipping stale status entry {status_path.name} in favor of more recent data for port {port}"
                        )
                        continue

                # Create instance info
                instance = UnityInstanceInfo(
                    id=f"{project_name}@{hash_value}",
                    name=project_name,
                    path=project_path,
                    hash=hash_value,
                    port=port,
                    status="reloading" if is_reloading else "running",
                    last_heartbeat=last_heartbeat,
                    # May not be available in current version
                    unity_version=data.get("unity_version"),
                    project_scoped_tools=data.get("project_scoped_tools", False),
                    listener_generation=generation,
                    legacy_hash=legacy_hash,
                    reload_heartbeat=reload_heartbeat,
                )

                instances_by_port[port] = (instance, freshness)
                logger.debug(f"Discovered Unity instance: {instance.id} on port {instance.port}")

            except Exception as e:
                logger.debug(f"Failed to parse status file {status_path}: {e}")
                continue

        deduped_instances = [
            entry[0]
            for entry in sorted(instances_by_port.values(), key=lambda item: item[1], reverse=True)
            if entry[0].port not in conflicting_ports
        ]

        logger.info(
            f"Discovered {len(deduped_instances)} Unity instances (after de-duplication by port)"
        )
        return deduped_instances
