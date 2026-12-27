"""Owned subprocess execution with bounded logs and fresh main-loop observations."""

from dataclasses import dataclass
from hashlib import sha256
import os
from pathlib import Path
import subprocess
from threading import Event, Thread
import time
from collections.abc import Callable

from owned_process_tree import ProcessTree
from player_e2e_artifacts import read_artifact_bytes, read_json, write_json, decode_artifact

LOG_LIMIT = 4 * 1024 * 1024


@dataclass(frozen=True)
class Invocation:
    """An owned command and its independent process lifetime policy."""

    command: list[str]
    directory: Path
    timeout: float = 75
    cancel_on_progress: bool = False
    cancel_iteration: int | None = None
    deadline_after_progress: float | None = None
    environment: dict[str, str] | None = None
    observe_cli: bool = False
    stop_requested: Event | None = None
    stop_at_boundary: Callable[[int], bool] | None = None
    profile_deadline: float | None = None


def stop_owned_tree(process: ProcessTree) -> None:
    process.stop()


def execute(invocation: Invocation) -> dict:
    """Drain even truncated output, kill only the owned child, and always reap it."""
    directory = invocation.directory
    directory.mkdir(parents=True, exist_ok=True)
    # Direct native cases own this request. For CLI cases the launcher binds its own child.
    request_path = directory / "request.json"
    original = read_artifact_bytes(request_path, 16384) if request_path.exists() else None
    request = decode_artifact(original) if original is not None else None
    if original is not None and not isinstance(request, dict):
        raise ValueError("Player request must be an object")
    started = int(time.time() * 1000)
    startup = None
    if os.name == "nt":
        startup = subprocess.STARTUPINFO()
        startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        startup.wShowWindow = subprocess.SW_HIDE
    environment = os.environ.copy()
    if invocation.environment:
        environment.update(invocation.environment)
    now = time.monotonic()
    deadline = now + invocation.timeout
    if invocation.profile_deadline is not None:
        deadline = min(deadline, invocation.profile_deadline)
        if deadline <= now:
            raise RuntimeError("Profile execution deadline expired before launch")
    process = ProcessTree(
        invocation.command,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        shell=False,
        startupinfo=startup,
        env=environment,
        start_new_session=os.name != "nt",
    )
    overflow = []
    errors = []

    def drain() -> None:
        retained = 0
        try:
            with process.stdout as output, (directory / "process.log").open("xb") as log:
                while chunk := output.read(8192):
                    log.write(chunk[: max(0, LOG_LIMIT - retained)])
                    retained += len(chunk)
                    if retained > LOG_LIMIT and not overflow:
                        overflow.append(True)
        except OSError as exc:
            errors.append(str(exc))

    thread = Thread(target=drain, daemon=True)
    thread.start()
    observations = []
    progress_errors = []
    cancelled = False
    forced = False
    live_deadline_armed = False
    try:
        while process.poll() is None:
            if (invocation.stop_requested is not None and invocation.stop_requested.is_set()) or (
                invocation.stop_at_boundary is not None and invocation.stop_at_boundary(process.pid)
            ):
                forced = True
                stop_owned_tree(process)
                break
            progress_path = directory / "progress.json"
            native_pid = process.pid
            if invocation.cancel_iteration is not None or invocation.observe_cli:
                candidates = list(directory.glob("cli-output/*/progress.json"))
                if len(candidates) > 1:
                    raise ValueError("Cancellation requires one owned CLI child")
                if candidates:
                    progress_path = candidates[0]
                    request = read_json(progress_path.with_name("request.json"), 16384)
                    native_pid = None
            if progress_path.exists():
                try:
                    from cli.utils.play_scenario_player_progress import read_progress_bytes

                    progress = decode_artifact(read_progress_bytes(progress_path))
                    if not isinstance(progress, dict):
                        raise ValueError("Progress snapshot must be an object")
                    heartbeat = progress.get("heartbeat_unix_ms")
                    if type(heartbeat) is not int or (heartbeat != 0 and heartbeat < started):
                        raise ValueError("Progress heartbeat predates the owned invocation")
                    distinct = not observations or progress != observations[-1]
                    if invocation.observe_cli and observations:
                        distinct = progress.get("iteration") != observations[-1].get("iteration")
                    if distinct:
                        if len(observations) >= (1024 if invocation.observe_cli else 256):
                            raise ValueError("Progress snapshot count exceeds bound")
                        observations.append(progress)
                    matching_live = (
                        request is not None
                        and type(progress.get("main_loop_sequence")) is int
                        and progress["main_loop_sequence"] > 0
                        and type(progress.get("heartbeat_unix_ms")) is int
                        and progress["heartbeat_unix_ms"] > 0
                        and type(progress.get("process_id")) is int
                        and progress["process_id"] > 0
                        and (native_pid is None or progress["process_id"] == native_pid)
                        and all(
                            progress.get(key) == request.get(key)
                            for key in (
                                "job_id",
                                "definition_hash",
                                "build_id",
                                "payload_hash",
                                "build_source_revision",
                            )
                        )
                    )
                    if (
                        matching_live
                        and invocation.deadline_after_progress is not None
                        and not live_deadline_armed
                    ):
                        deadline = min(
                            deadline, time.monotonic() + invocation.deadline_after_progress
                        )
                        live_deadline_armed = True
                    iteration_matches = invocation.cancel_iteration is None or (
                        progress.get("iteration") == invocation.cancel_iteration
                        and progress.get("stage") == "main"
                        and progress.get("step_index") == 2
                    )
                    if (
                        matching_live
                        and iteration_matches
                        and invocation.cancel_on_progress
                        and not cancelled
                    ):
                        from cli.utils.play_scenario_player import _publish_cancellation

                        _publish_cancellation(progress_path.parent, request["job_id"])
                        cancelled = True
                        deadline = min(deadline, time.monotonic() + 20)
                except FileNotFoundError:
                    pass
                except (OSError, ValueError) as exc:
                    if len(progress_errors) < 16:
                        progress_errors.append(str(exc))
            if time.monotonic() >= deadline:
                forced = True
                stop_owned_tree(process)
                break
            time.sleep(0.1)
        actual_exit = process.wait(timeout=10)
    finally:
        stop_owned_tree(process)
        thread.join(timeout=10)
    capture_failed = thread.is_alive() or bool(errors)
    result = {
        "command": invocation.command,
        "process_id": process.pid,
        "started_unix_ms": started,
        "finished_unix_ms": int(time.time() * 1000),
        "actual_exit_code": actual_exit,
        "process_ended": True,
        "output_capture_failed": capture_failed,
        "forced_termination": forced,
        "live_deadline_armed": live_deadline_armed,
        "cancel_requested": cancelled,
        "log_truncated": bool(overflow),
        "progress_observations": observations,
        "progress_read_errors": progress_errors,
    }
    if original is not None:
        result["request_sha256"] = sha256(original).hexdigest()
    write_json(directory / "launch.json", result)
    if original is not None and read_artifact_bytes(request_path, 16384) != original:
        raise ValueError("Player request changed during execution")
    if capture_failed:
        raise RuntimeError("Owned process output capture failed")
    return result
