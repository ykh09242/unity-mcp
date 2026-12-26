"""Launch one explicitly selected standalone Player and verify its actual final report."""

from models.play_scenario_limits import DEFINITION_BYTES, REPORT_BYTES

from collections.abc import Callable
from dataclasses import dataclass, field
import errno
from hashlib import sha256
import json
import math
import os
from pathlib import Path
import subprocess
from threading import Thread
import time
from typing import Annotated, Final, Literal
from uuid import uuid4

from unity_mcp_evidence.play_scenario_report_json import (
    native_step_conflict,
    parse_bounded_object,
    publication_errors,
)
from core import verification_timing
from models.play_scenarios import (
    JobId,
    PlayScenario,
    PlayScenarioCommand,
    RepeatCount,
    RunTimeout,
    ScenarioName,
    normalize_native_definition,
)
from pydantic import (
    BaseModel,
    ConfigDict,
    Field,
    JsonValue,
    ValidationError,
    field_validator,
    model_validator,
)
from cli.utils.play_scenario_analysis_io import safe_local_path
from cli.utils.play_scenario_clock import scenario_unix_ms
from cli.utils.play_scenario_player_payload import (
    PAYLOAD_FILE_LIMIT,
    PAYLOAD_INVENTORY_LIMIT,
    PAYLOAD_MANIFEST_LIMIT,
    PayloadFile,
    PlayerPayload,
    PlayerPayloadError,
    check_deadline,
    verify_player_payload,
)
from cli.utils.play_scenario_player_progress import ProgressIdentity, ProgressObserver
from cli.utils.play_scenario_iterations import validate_iteration_results
from cli.utils.play_scenario_player_platform import (
    Backend,
    BuildTarget,
    EXECUTABLES,
    PlayerPlatformError,
    executable_path,
    host_attribution,
    require_native_host,
    validate_runtime_environment,
)
from cli.utils.play_scenario_soak import SoakIdentity, SoakJournal, SoakRequest

MANIFEST_LIMIT: Final = PAYLOAD_MANIFEST_LIMIT
REPORT_LIMIT: Final = REPORT_BYTES
PROCESS_LOG_LIMIT: Final = 1048576
VERIFICATION_SAVE_ENV: Final = "UNITY_MCP_VERIFICATION_SAVE_DIRECTORY"
# Version-two Players publish progress before entering scenario execution.
LAUNCHER_EVIDENCE_LIMIT: Final = 65536
STARTUP_SECONDS: Final = 60
NO_PROGRESS_SECONDS: Final = 60
STOP_GRACE_SECONDS: Final = 5


class PlayerLaunchError(RuntimeError):
    """A bundle, process or final report could not establish a truthful Player outcome."""

    def __init__(
        self,
        message: str,
        directory: Path | None = None,
        *,
        caller_deadline_reached: bool = False,
        interrupted: bool = False,
    ) -> None:
        super().__init__(message)
        self.directory = directory
        self.caller_deadline_reached = caller_deadline_reached
        self.interrupted = interrupted


class PlayerBundle(BaseModel):
    """Versioned local build manifest, including the exact canonical hash input."""

    model_config = ConfigDict(frozen=True, extra="forbid")
    schema_version: Annotated[int, Field(strict=True, ge=1, le=2)]
    scenario_name: ScenarioName
    definition_hash: Annotated[str, Field(strict=True, pattern=r"^[0-9a-f]{64}$")]
    executable: Literal[
        "MCPScenarioPlayer.exe",
        "MCPScenarioPlayer.x86_64",
        "MCPScenarioPlayer.app/Contents/MacOS/MCPScenarioPlayer",
    ]
    build_target: BuildTarget = "windows64"
    scripting_backend: Backend = "mono"
    scene_paths: Annotated[
        list[Annotated[str, Field(strict=True, max_length=4096)]],
        Field(min_length=1, max_length=256),
    ]
    definition: PlayScenario
    definition_json: Annotated[str, Field(strict=True, max_length=DEFINITION_BYTES)]
    unity_version: Annotated[str, Field(strict=True, max_length=128)]
    package_version: Annotated[str, Field(strict=True, max_length=128)]

    build_id: JobId | None = None
    build_source_revision: Annotated[str, Field(strict=True, max_length=128)] | None = None
    payload_inventory: (
        Annotated[list[PayloadFile], Field(min_length=1, max_length=PAYLOAD_FILE_LIMIT)] | None
    ) = None
    payload_inventory_json: (
        Annotated[str, Field(strict=True, max_length=PAYLOAD_INVENTORY_LIMIT)] | None
    ) = None
    payload_hash: Annotated[str, Field(strict=True, pattern=r"^[0-9a-f]{64}$")] | None = None

    @property
    def payload(self) -> PlayerPayload | None:
        if self.schema_version == 1:
            return None
        return PlayerPayload.model_validate(
            {
                name: getattr(self, name)
                for name in (
                    "build_id",
                    "build_source_revision",
                    "payload_inventory",
                    "payload_inventory_json",
                    "payload_hash",
                )
            }
        )

    @field_validator("definition", mode="before")
    @classmethod
    def parse_native_definition(cls, value: JsonValue) -> JsonValue:
        return normalize_native_definition(value)

    @model_validator(mode="before")
    @classmethod
    def check_manifest_definition(cls, value: JsonValue) -> JsonValue:
        """Require the convenience object to equal the exact hashed canonical JSON."""
        if isinstance(value, dict) and isinstance(value.get("definition_json"), str):
            if json.loads(value["definition_json"]) != value.get("definition"):
                raise PlayerLaunchError("Player bundle canonical definition mismatch")
        return value

    @model_validator(mode="after")
    def check_integrity(self) -> "PlayerBundle":
        """Verify canonical bytes and supported capabilities before a process is started."""
        v2_fields = {
            "build_id",
            "build_source_revision",
            "payload_inventory",
            "payload_inventory_json",
            "payload_hash",
        }
        if self.schema_version == 1 and self.model_fields_set & v2_fields:
            raise PlayerLaunchError("Legacy Player manifest cannot claim verified payload metadata")
        if self.schema_version == 2 and not v2_fields <= self.model_fields_set:
            raise PlayerLaunchError("Player v2 manifest requires all payload identity fields")
        if self.schema_version == 2:
            self.payload
        if self.executable != EXECUTABLES[self.build_target]:
            raise PlayerLaunchError("Player executable does not match its declared build target")
        if sha256(self.definition_json.encode("utf-8")).hexdigest() != self.definition_hash:
            raise PlayerLaunchError("Player bundle definition hash mismatch")
        canonical = PlayScenario.model_validate(
            normalize_native_definition(json.loads(self.definition_json))
        )
        if canonical != self.definition or self.scenario_name != self.definition.name:
            raise PlayerLaunchError("Player bundle definition identity mismatch")
        if len(set(self.scene_paths)) != len(self.scene_paths):
            raise PlayerLaunchError("Player bundle contains duplicate scenes")
        steps = self.definition.setup_steps + self.definition.steps + self.definition.cleanup_steps
        required = {step.scene for step in steps if step.scene is not None}
        if set(self.scene_paths) != required:
            raise PlayerLaunchError("Player bundle scenes do not match the frozen definition")
        if self.definition.diagnostics.screenshot_on_failure or any(
            step.property is not None for step in steps
        ):
            raise PlayerLaunchError("Player bundle requires unsupported runtime capabilities")
        return self


class PlayerFinalReport(BaseModel):
    """Required native identity, terminal state and process exit proof."""

    model_config = ConfigDict(frozen=True, extra="ignore")
    job_id: JobId
    scenario: PlayScenario
    status: Literal["succeeded", "failed", "timed_out", "cancelled"]
    execution_environment: Literal["player"]
    finalization_state: Literal["completed"]
    exit_code: Annotated[int, Field(strict=True, ge=0, le=2)]
    repeat_count: RepeatCount
    timeout_seconds: RunTimeout
    reproduction: dict[str, JsonValue]
    runner_resources_released: Annotated[bool, Field(strict=True)]
    player_schema_version: Annotated[int, Field(strict=True, ge=1, le=2)] = 1
    progress_error: Annotated[str, Field(strict=True, max_length=2048)] | None = None
    report_error: str | None = None
    persistence_error: dict[str, JsonValue] | str | None = None
    started_unix_ms: Annotated[int, Field(strict=True, ge=0)]
    finished_unix_ms: Annotated[int, Field(strict=True, ge=0)]

    @model_validator(mode="before")
    @classmethod
    def require_iteration_contract(cls, value: JsonValue) -> JsonValue:
        """Admit legacy reports or a complete terminal native repetition ledger."""
        if isinstance(value, dict) and type(value.get("repeat_count")) is int:
            validate_iteration_results(value, value["repeat_count"], terminal=True)
        return value

    @model_validator(mode="after")
    def require_release_proof(self) -> "PlayerFinalReport":
        if not self.runner_resources_released:
            raise ValueError("Player final report lacks native resource release proof")
        return self

    @field_validator("scenario", mode="before")
    @classmethod
    def parse_native_definition(cls, value: JsonValue) -> JsonValue:
        return normalize_native_definition(value)


def _validate_replay_settings(
    report: PlayerFinalReport, raw: dict[str, JsonValue], seed: int, delay: int
) -> None:
    reproduction = report.reproduction
    requested = {"requested_replay_seed": seed, "requested_start_delay_frames": delay}
    if "replay_seed_applied" in reproduction or requested.keys() & reproduction.keys():
        if (
            any(
                type(reproduction.get(key)) is not int or reproduction[key] != value
                for key, value in requested.items()
            )
            or type(reproduction.get("replay_seed_applied")) is not bool
        ):
            raise PlayerLaunchError("Player replay request identity mismatch")
        if reproduction["replay_seed_applied"] is False:
            observed_delay = reproduction.get("start_delay_frames")
            steps = raw.get("steps")
            planned_steps = (
                len(report.scenario.setup_steps)
                + len(report.scenario.steps)
                + len(report.scenario.cleanup_steps)
            ) * report.repeat_count
            ledger = raw.get("iteration_results")
            if (
                report.status == "cancelled"
                and report.exit_code == 1
                and "replay_seed" not in reproduction
                and type(observed_delay) is int
                and 0 <= observed_delay <= delay
                and isinstance(ledger, list)
                and all(isinstance(row, dict) and row.get("status") == "skipped" for row in ledger)
                and isinstance(steps, list)
                and len(steps) == planned_steps
                and all(
                    isinstance(step, dict)
                    and step.get("status") == "skipped"
                    and step.get("started_unix_ms") is None
                    for step in steps
                )
            ):
                return
            raise PlayerLaunchError("Player report lacks evidence of cancellation before replay")
    # Older Players record only the applied values.
    if any(
        type(reproduction.get(key)) is not int or reproduction[key] != value
        for key, value in (("replay_seed", seed), ("start_delay_frames", delay))
    ):
        raise PlayerLaunchError("Player did not apply the requested replay seed and frame delay")


@dataclass(slots=True)
class PlayerDispatch:
    """One caller's observation of the local worker and the OS process boundary."""

    state: Literal["preparing", "dispatching", "started", "refused"] = "preparing"
    worker_finished: bool = False

    @property
    def confirmed_not_started(self) -> bool:
        return self.worker_finished and self.state in {"preparing", "refused"}


@dataclass(frozen=True, slots=True)
class AdmittedSuiteChild:
    """A validated child bound to the exact suite manifest bytes admitted by the caller."""

    manifest_hash: str
    bundle: PlayerBundle
    identity: dict[str, JsonValue]


@dataclass(frozen=True, slots=True)
class PlayerRunOptions:
    """Caller-selected launch and bounded cancellation policy."""

    build_directory: Path
    output_directory: Path
    repeat_count: int = 1
    timeout_seconds: int = 300
    source_revision: str | None = None
    cleanup_wait_seconds: float = 1860
    poll_interval_seconds: float = 0.1
    deadline_monotonic: float | None = None
    expected_build_revision: str | None = None
    expected_build_id: str | None = None
    require_verified_payload: bool = False
    player_job_id: str | None = None
    soak: SoakRequest | None = None
    graphical: bool = False
    suite_child: AdmittedSuiteChild | None = None
    expected_payload_hash: str | None = None
    expected_scenario: str | None = None
    cancel_requested: Callable[[], bool] | None = None
    dispatch: PlayerDispatch | None = field(default=None, compare=False, repr=False)
    replay_seed: int | None = None
    start_delay_frames: int = 0
    verification_save_directory: Path | None = None

    def __post_init__(self) -> None:
        if type(self.start_delay_frames) is not int or not 0 <= self.start_delay_frames <= 120:
            raise PlayerLaunchError("Replay start delay must be between 0 and 120 frames")
        if self.replay_seed is None and self.start_delay_frames:
            raise PlayerLaunchError("A replay start delay requires an explicit seed")
        if self.replay_seed is not None and (
            type(self.replay_seed) is not int
            or not -(2**31) <= self.replay_seed < 2**31
            or self.repeat_count != 1
            or self.soak is not None
        ):
            raise PlayerLaunchError("Controlled replay requires one run and a signed 32-bit seed")
        if type(self.graphical) is not bool:
            raise PlayerLaunchError("Player graphical option must be a boolean")
        if self.soak is not None and self.repeat_count != 1:
            raise PlayerLaunchError("Player soak requires repeat_count 1")
        if (
            not math.isfinite(self.cleanup_wait_seconds)
            or not 0.05 <= self.cleanup_wait_seconds <= 3600
        ):
            raise PlayerLaunchError(
                "Player cleanup wait must be bounded between 0.05 and 3600 seconds"
            )
        if (
            not math.isfinite(self.poll_interval_seconds)
            or not 0.05 <= self.poll_interval_seconds <= 10
        ):
            raise PlayerLaunchError(
                "Player polling interval must be bounded between 0.05 and 10 seconds"
            )


@dataclass(frozen=True, slots=True)
class PlayerOutcome:
    """Actual native report and owned artifact directory with truthful CLI exit code."""

    report: dict[str, JsonValue]
    directory: Path
    exit_code: int
    client_error: str | None = None
    diagnostics: dict[str, JsonValue] = field(default_factory=dict)
    soak_journal: SoakJournal | None = None
    admitted_definition: PlayScenario | None = None


def _read_bytes(path: Path, limit: int) -> bytes:
    """Read a regular bounded UTF-8 JSON document without following file links."""
    if path.is_symlink() or not path.is_file() or path.stat().st_size > limit:
        raise PlayerLaunchError("Player artifact is missing, linked or exceeds its byte bound")
    with path.open("rb") as stream:
        size = os.fstat(stream.fileno()).st_size
        if size > limit:
            raise PlayerLaunchError("Player artifact exceeds its byte bound")
        # Allocate for this opened file, not the maximum large-build allowance.
        payload = stream.read(size + 1)
    if len(payload) != size:
        raise PlayerLaunchError("Player artifact changed while being read")
    return payload


def _read_json(path: Path, limit: int) -> dict[str, JsonValue]:
    return parse_bounded_object(_read_bytes(path, limit))


class _LogCapture:
    """Owned thread accumulator records bounded log bytes and propagates stream failures."""

    def __init__(self, process: subprocess.Popen, path: Path) -> None:
        self.process = process
        self.path = path
        self.error: OSError | None = None

    def drain(self) -> None:
        """Drain the child pipe even after the retained prefix reaches its byte limit."""
        written = 0
        if self.process.stdout is None:
            return
        try:
            with self.process.stdout, self.path.open("xb") as stream:
                while chunk := self.process.stdout.read(8192):
                    retained = chunk[: max(0, PROCESS_LOG_LIMIT - written)]
                    stream.write(retained)
                    written += len(retained)
        except OSError as exc:
            self.error = exc


def _stop_owned(process: subprocess.Popen, record_kill: Callable[[], None]) -> None:
    """Record an owned kill request before waiting for confirmed exit."""
    if process.poll() is None:
        record_kill()
        process.kill()
    try:
        process.wait(timeout=5)
    except subprocess.TimeoutExpired as exc:
        raise PlayerLaunchError("Owned Player did not exit after termination") from exc


def encode_launcher_evidence(document: dict[str, JsonValue], label: str, directory: Path) -> bytes:
    """Bound exactly the bytes accepted by the small Player evidence readers."""
    encoded = json.dumps(document, ensure_ascii=True, separators=(",", ":")).encode("utf-8") + b"\n"
    if len(encoded) > LAUNCHER_EVIDENCE_LIMIT:
        raise PlayerLaunchError(f"{label} exceeds its byte bound", directory)
    return encoded


def _write_diagnostics(directory: Path, diagnostics: dict[str, JsonValue]) -> None:
    """Write launcher evidence separately without changing or inventing native run.json."""
    encoded = encode_launcher_evidence(diagnostics, "Player launcher diagnostics", directory)
    (directory / "diagnostics.json").write_bytes(encoded)


def _publish_cancellation(directory: Path, job_id: str) -> None:
    """Publish a complete request-owned marker without replacing existing evidence."""
    temporary = directory / "cancel.tmp"
    with temporary.open("x", encoding="utf-8", newline="\n") as stream:
        stream.write(f"{job_id}\n")
    try:
        try:
            os.link(temporary, directory / "cancel")
        except OSError as error:
            if isinstance(error, FileExistsError) or (directory / "cancel").exists():
                raise
            if error.errno not in {
                errno.EPERM,
                errno.EACCES,
                errno.EINVAL,
                errno.ENOSYS,
                errno.EOPNOTSUPP,
                errno.EXDEV,
            } and getattr(error, "winerror", None) not in {1, 50}:
                raise
            # Exclusive creation publishes identity in the filename, so an empty file
            # is already complete when it becomes visible to the Player.
            with (directory / f"cancel.{job_id}").open("xb"):
                pass
    finally:
        temporary.unlink()


def run_player(options: PlayerRunOptions) -> PlayerOutcome:
    """Run foreground, request cancellation once, and require fresh native finalization evidence."""
    dispatch = options.dispatch or PlayerDispatch()
    try:
        return _run_player(options, dispatch)
    finally:
        dispatch.worker_finished = True


def _run_player(options: PlayerRunOptions, dispatch: PlayerDispatch) -> PlayerOutcome:
    check_deadline(options.deadline_monotonic)
    root = options.build_directory.resolve(strict=True)
    manifest = root / "scenario-bundle.json"
    if manifest.resolve(strict=True).parent != root:
        raise PlayerLaunchError("Player manifest leaves the selected build directory")
    manifest_bytes = _read_bytes(manifest, MANIFEST_LIMIT)
    suite_identity = None
    if options.suite_child is not None:
        selected = options.suite_child
        if options.soak is not None or sha256(manifest_bytes).hexdigest() != selected.manifest_hash:
            raise PlayerLaunchError("Player suite manifest changed after suite admission")
        bundle, suite_identity = selected.bundle, selected.identity
    else:
        manifest_value = parse_bounded_object(manifest_bytes)
        if isinstance(manifest_value, dict) and manifest_value.get("schema_version") == 3:
            raise PlayerLaunchError(
                "Frozen suite builds require player-suite-run with fresh-process children"
            )
        bundle = PlayerBundle.model_validate(manifest_value)
    del manifest_bytes
    check_deadline(options.deadline_monotonic)
    if options.expected_scenario is not None and bundle.scenario_name != options.expected_scenario:
        raise PlayerLaunchError("Player scenario does not match the selected candidate")
    payload = bundle.payload
    if options.replay_seed is not None and payload is None:
        raise PlayerLaunchError("Controlled replay requires a verified v2 Player payload")
    if options.soak is not None and payload is None:
        raise PlayerLaunchError("Player soak requires a verified v2 Player payload")
    if options.require_verified_payload and payload is None:
        raise PlayerLaunchError("This command requires a verified v2 Player payload")
    if options.expected_build_revision is not None:
        PlayScenarioCommand.check_revision(options.expected_build_revision)
        if payload is None or payload.build_source_revision != options.expected_build_revision:
            raise PlayerLaunchError(
                "Player embedded build revision does not match the expected label"
            )
    if options.expected_build_id is not None and (
        payload is None or payload.build_id != options.expected_build_id
    ):
        raise PlayerLaunchError("Player embedded build ID does not match the expected ID")
    if options.expected_payload_hash is not None and (
        payload is None or payload.payload_hash != options.expected_payload_hash
    ):
        raise PlayerLaunchError("Player payload hash does not match the expected fingerprint")
    if payload is not None:
        output_root = options.output_directory.resolve()
        if output_root.is_relative_to(root):
            raise PlayerLaunchError(
                "Verified Player request/output directories must be outside the build directory"
            )
        verify_player_payload(root, payload, options.deadline_monotonic)
    launch_options = {}
    if options.verification_save_directory is not None:
        save_dir = safe_local_path(options.verification_save_directory)
        output_dir = safe_local_path(options.output_directory)
        if (
            not options.require_verified_payload
            or not save_dir.is_dir()
            or save_dir.is_relative_to(root)
            or root.is_relative_to(save_dir)
            or save_dir.is_relative_to(output_dir)
            or output_dir.is_relative_to(save_dir)
        ):
            raise PlayerLaunchError("Player save slot must be an isolated local directory")
        launch_options["env"] = {**os.environ, VERIFICATION_SAVE_ENV: str(save_dir)}
    elif VERIFICATION_SAVE_ENV in os.environ:
        launch_options["env"] = os.environ.copy()
        del launch_options["env"][VERIFICATION_SAVE_ENV]
    try:
        if "build_target" in bundle.model_fields_set:
            require_native_host(bundle.build_target)
        executable = executable_path(root, bundle.build_target)
    except PlayerPlatformError as exc:
        raise PlayerLaunchError(str(exc)) from exc
    command = PlayScenarioCommand(
        action="run",
        name=bundle.scenario_name,
        job_id=options.player_job_id or uuid4().hex,
        repeat_count=options.repeat_count,
        timeout_seconds=options.timeout_seconds,
        source_revision=options.source_revision,
    )
    if options.cancel_requested is not None and options.cancel_requested():
        raise PlayerLaunchError("Player launch canceled before dispatch")
    options.output_directory.mkdir(parents=True, exist_ok=True)
    directory = options.output_directory.resolve() / str(command.job_id)
    directory.mkdir(exist_ok=False)
    request_path = directory / "request.json"
    request: dict[str, JsonValue] = {
        "schema_version": bundle.schema_version,
        "job_id": command.job_id,
        "scenario_name": bundle.scenario_name,
        "definition_hash": bundle.definition_hash,
        "repeat_count": command.repeat_count,
        "timeout_seconds": command.timeout_seconds,
    }
    if payload is not None:
        request.update(
            {
                "build_id": payload.build_id,
                "build_source_revision": payload.build_source_revision,
                "payload_hash": payload.payload_hash,
            }
        )
    if command.source_revision is not None:
        request["source_revision"] = command.source_revision
    if options.replay_seed is not None:
        request["replay_seed"] = options.replay_seed
        request["start_delay_frames"] = options.start_delay_frames
    if options.soak is not None:
        request["soak"] = options.soak.model_dump(mode="json")
    request_path.write_text(json.dumps(request, ensure_ascii=True) + "\n", encoding="utf-8")
    (directory / "definition.json").write_text(bundle.definition_json + "\n", encoding="utf-8")
    check_deadline(options.deadline_monotonic)
    process_started_unix_ms = scenario_unix_ms()
    timing = verification_timing.current()
    launch_clock = time.monotonic() if timing is not None else None
    dispatch.state = "dispatching"
    try:
        process = subprocess.Popen(
            [
                str(executable),
                "--mcp-scenario-request",
                str(request_path),
                *([] if options.graphical else ["-batchmode"]),
                "-logFile",
                "-",
            ],
            cwd=root,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            shell=False,
            **launch_options,
        )
    except OSError as error:
        # A missing/inaccessible/invalid executable cannot have started the Player.
        # Unclassified OS errors preserve the uncertain dispatch boundary.
        if isinstance(error, (FileNotFoundError, NotADirectoryError, PermissionError)) or (
            error.errno in {errno.ENOEXEC, errno.E2BIG}
            or getattr(error, "winerror", None) in {193, 216, 740}
        ):
            dispatch.state = "refused"
        raise
    dispatch.state = "started"
    if timing is not None:
        timing.record("process_spawn", (time.monotonic() - launch_clock) * 1000, command.job_id)
    log_capture = _LogCapture(process, directory / "player.log")
    capture = Thread(target=log_capture.drain, daemon=True)
    observer = (
        ProgressObserver(
            ProgressIdentity(
                str(command.job_id),
                bundle.definition_hash,
                bundle.build_id,
                bundle.payload_hash,
                bundle.build_source_revision,
                process.pid,
            ),
            max_iteration=options.soak.iterations
            if options.soak is not None
            else options.repeat_count,
        )
        if payload is not None
        else None
    )
    runtime = (
        options.soak.max_runtime_seconds if options.soak is not None else options.timeout_seconds
    )
    started = time.monotonic()
    startup_deadline = started + STARTUP_SECONDS
    # Preserve the existing outer soak contract, including its cleanup allowance.
    soak_deadline = (
        started + runtime + options.timeout_seconds + options.cleanup_wait_seconds
        if options.soak is not None
        else math.inf
    )
    deadline = min(startup_deadline, soak_deadline) if observer is not None else started + runtime
    native_clock_observed = False
    if options.deadline_monotonic is not None:
        deadline = min(deadline, options.deadline_monotonic)
    interrupted = False
    deadline_reached = False
    caller_deadline_reached = False
    cancellation_sent = False
    forced_termination = False

    def record_kill() -> None:
        nonlocal forced_termination
        forced_termination = True

    try:
        capture.start()
        while process.poll() is None:
            try:
                if observer is not None:
                    observer.observe(directory / "progress.json")
                    if (
                        timing is not None
                        and launch_clock is not None
                        and observer.last is not None
                    ):
                        timing.record(
                            "launch_to_first_observed_progress",
                            (time.monotonic() - launch_clock) * 1000,
                            command.job_id,
                        )
                        launch_clock = None
                    if (
                        not native_clock_observed
                        and not cancellation_sent
                        and observer.last is not None
                    ):
                        # Derive the remaining budget from the native clock. A slow
                        # launch does not consume it or extend a caller's deadline.
                        native_deadline = time.monotonic() + max(
                            0, runtime - observer.last.elapsed_ms / 1000
                        )
                        if options.soak is not None:
                            soak_deadline = min(
                                soak_deadline, native_deadline + options.cleanup_wait_seconds
                            )
                            native_deadline = soak_deadline
                        deadline = native_deadline
                        if options.deadline_monotonic is not None:
                            deadline = min(deadline, options.deadline_monotonic)
                        native_clock_observed = True
                    now = time.monotonic()
                    if (
                        observer.last is not None
                        and observer.seconds_without_progress() >= NO_PROGRESS_SECONDS
                    ):
                        observer.first_error = observer.first_error or "player_progress_stalled"
                        deadline = min(
                            deadline,
                            now
                            - observer.seconds_without_progress()
                            + NO_PROGRESS_SECONDS
                            + (STOP_GRACE_SECONDS if cancellation_sent else 0),
                        )
                    elif (
                        observer.last is None
                        and now >= deadline
                        and not cancellation_sent
                        and deadline != options.deadline_monotonic
                    ):
                        observer.first_error = observer.first_error or "player_startup_timeout"
                if cancellation_sent and observer is not None and observer.last is None:
                    deadline = min(deadline, startup_deadline + STOP_GRACE_SECONDS)
                expired = time.monotonic() >= deadline
                requested = options.cancel_requested is not None and options.cancel_requested()
                if (
                    expired or requested or log_capture.error is not None
                ) and not cancellation_sent:
                    deadline_reached = expired and not interrupted
                    caller_deadline_reached = expired and deadline == options.deadline_monotonic
                    # Progress and cancellation callbacks can outlive the first poll.
                    if process.poll() is not None:
                        break
                    _publish_cancellation(directory, str(command.job_id))
                    cancellation_sent = True
                    # The soak deadline already includes cleanup; cancellation cannot extend it.
                    deadline = min(time.monotonic() + options.cleanup_wait_seconds, soak_deadline)
                    if observer is not None and observer.first_error:
                        deadline = min(deadline, time.monotonic() + STOP_GRACE_SECONDS)
                if cancellation_sent and time.monotonic() >= deadline:
                    _stop_owned(process, record_kill)
                    break
                time.sleep(max(0.05, options.poll_interval_seconds))
            except KeyboardInterrupt:
                interrupted = True
                if cancellation_sent:
                    _stop_owned(process, record_kill)
                    break
                _publish_cancellation(directory, str(command.job_id))
                cancellation_sent = True
                deadline = min(time.monotonic() + options.cleanup_wait_seconds, soak_deadline)
        return_code = process.wait(timeout=5)
    finally:
        try:
            _stop_owned(process, record_kill)
            if observer is not None:
                observer.observe(directory / "progress.json")
            process_evidence = {
                "schema_version": 1,
                "launch_environment": host_attribution(
                    bundle.build_target, bundle.scripting_backend, options.graphical
                ),
                "job_id": command.job_id,
                "process_id": process.pid,
                "actual_exit_code": process.returncode,
                "process_ended": process.poll() is not None,
                "forced_termination": forced_termination,
                "started_unix_ms": process_started_unix_ms,
                "finished_unix_ms": scenario_unix_ms(),
                "request_sha256": sha256(request_path.read_bytes()).hexdigest(),
                "progress_observations": list(observer.observations)
                if observer is not None
                else [],
            }
            encoded_evidence = encode_launcher_evidence(
                process_evidence, "Owned process evidence", directory
            )
            with verification_timing.interval("process_evidence_write", command.job_id):
                (directory / "process.json").write_bytes(encoded_evidence)
        finally:
            if capture.ident is not None:
                capture.join(timeout=5)
    if capture.is_alive():
        raise PlayerLaunchError("Owned Player output stream did not close")
    if log_capture.error is not None:
        raise PlayerLaunchError("Owned Player log could not be retained") from log_capture.error
    diagnostics: dict[str, JsonValue] = {
        "schema_version": 1,
        "job_id": command.job_id,
        "process_id": process.pid,
        "process_exit_code": return_code,
        "cancellation_sent": cancellation_sent,
        "interrupted": interrupted,
        "deadline_reached": deadline_reached,
        "caller_deadline_reached": caller_deadline_reached,
        "cleanup_state": "process_exited",
        "payload_verification": "launcher_admission"
        if payload is not None
        else "unverified_legacy",
    }
    if observer is not None:
        observer.observe(directory / "progress.json")
        diagnostics.update(observer.diagnostics())
    try:
        with verification_timing.interval("final_report_read", command.job_id):
            if options.soak is not None:
                from cli.utils.play_scenario_soak import read_soak_json

                raw = read_soak_json(directory / "run.json", REPORT_LIMIT)
            else:
                raw = _read_json(directory / "run.json", REPORT_LIMIT)
        report = PlayerFinalReport.model_validate(raw)
        if suite_identity is not None and raw.get("player_suite") != suite_identity:
            raise PlayerLaunchError("Player final report frozen suite child identity mismatch")
        soak_summary = None
        soak_journal = None
        if options.soak is not None:
            from cli.utils.play_scenario_soak_reports import admit_soak_run

            if forced_termination:
                raise PlayerLaunchError("Player soak requires natural owned process exit")
            soak_summary, soak_journal = admit_soak_run(
                directory,
                raw,
                options.soak,
                SoakIdentity.model_validate(
                    {
                        "job_id": command.job_id,
                        "definition_hash": bundle.definition_hash,
                        "build_id": bundle.build_id,
                        "payload_hash": bundle.payload_hash,
                        "build_source_revision": bundle.build_source_revision,
                        "process_id": process.pid,
                    }
                ),
            )
        if (
            report.job_id != command.job_id
            or report.scenario != bundle.definition
            or report.reproduction.get("definition_hash") != bundle.definition_hash
            or report.reproduction.get("unity_version") != bundle.unity_version
            or report.reproduction.get("package_version") != bundle.package_version
            or report.repeat_count != command.repeat_count
            or report.timeout_seconds != command.timeout_seconds
            or report.reproduction.get("source_revision") != command.source_revision
            or report.finished_unix_ms < report.started_unix_ms
            or report.exit_code != return_code
            or ((soak_summary.status if soak_summary is not None else report.status) == "succeeded")
            != (return_code == 0)
        ):
            raise PlayerLaunchError(
                "Player final report does not match the owned request or process exit"
            )
        if options.replay_seed is not None:
            _validate_replay_settings(report, raw, options.replay_seed, options.start_delay_frames)
        if payload is not None and (
            report.player_schema_version != 2
            or report.reproduction.get("build_id") != payload.build_id
            or report.reproduction.get("build_source_revision") != payload.build_source_revision
            or report.reproduction.get("payload_hash") != payload.payload_hash
            or report.reproduction.get("payload_verification") != "launcher_admission"
        ):
            raise PlayerLaunchError("Player final report payload identity mismatch")
        if "build_target" in bundle.model_fields_set:
            validate_runtime_environment(
                report.reproduction, bundle.build_target, bundle.scripting_backend
            )
    except (PlayerLaunchError, PlayerPlatformError, OSError, ValueError, ValidationError) as exc:
        diagnostics["failure_code"] = (
            "player_report_missing"
            if not (directory / "run.json").exists()
            else "player_report_invalid"
        )
        _write_diagnostics(directory, diagnostics)
        raise PlayerLaunchError(
            str(diagnostics["failure_code"]),
            directory,
            caller_deadline_reached=caller_deadline_reached,
            interrupted=interrupted,
        ) from exc
    diagnostics["cleanup_state"] = "native_finalized"
    _write_diagnostics(directory, diagnostics)
    status = soak_summary.status if soak_summary is not None else report.status
    errors = publication_errors(
        report.report_error, report.persistence_error, report.progress_error
    )
    exit_code = 0 if status == "succeeded" and not errors else 1
    client_error = report.progress_error or (errors[0] if report.persistence_error else None)
    client_error = client_error or native_step_conflict(raw)
    if observer is not None and (
        observer.first_error or (report.status == "succeeded" and not observer.heartbeat_observed)
    ):
        client_error = client_error or observer.first_error or "player_heartbeat_missing"
    if client_error:
        exit_code = 1
    if interrupted:
        exit_code = 130
        client_error = "Player interrupted; native finalization confirmed"
    elif deadline_reached:
        exit_code = 1
        # An admitted native soak timeout already has a validated journal and
        # natural owned process exit. Keep that evidence even at the launcher limit.
        if soak_summary is None or status != "timed_out" or return_code != 1 or errors:
            client_error = client_error or "Player launcher deadline expired"
    return PlayerOutcome(
        raw, directory, exit_code, client_error, diagnostics, soak_journal, bundle.definition
    )
