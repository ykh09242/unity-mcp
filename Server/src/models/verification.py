"""Declarative verification profiles and closed action inputs."""

from typing import Annotated, Literal

from pydantic import Field, model_validator

from models.play_scenarios import ScenarioName
from models.script_quality import QualityId, QualityOptions, ScriptSelection

ProfileId = Annotated[str, Field(pattern=r"^[a-z][a-z0-9-]{0,63}$")]
SceneSavePolicy = Literal["preserve", "save"]
Selectors = Annotated[
    list[Annotated[str, Field(min_length=1, max_length=512)]], Field(max_length=128)
]


class StageDeadlines(QualityOptions):
    freshness: Annotated[int, Field(ge=1, le=300)] = 120
    analysis: Annotated[int, Field(ge=1, le=300)] = 120
    impact: Annotated[int, Field(ge=1, le=120)] = 30
    tests: Annotated[int, Field(ge=1, le=600)] = 300
    console: Annotated[int, Field(ge=1, le=60)] = 30
    final: Annotated[int, Field(ge=1, le=120)] = 30


class VerificationProfile(QualityOptions):
    schema_version: Literal[1] = 1
    refresh_policy: Literal["never", "if_needed"] = "if_needed"
    analysis_required: bool = True
    diagnostic_scope: Literal["all", "introduced"] = "all"
    fail_on: Annotated[list[Literal["error", "warning", "info"]], Field(max_length=3)] = Field(
        default_factory=lambda: ["error"]
    )
    impact: Literal["off", "if_baseline", "required"] = "if_baseline"
    test_mode: Literal["EditMode", "PlayMode"] | None = None
    scene_save_policy: SceneSavePolicy | None = Field(
        default=None, exclude_if=lambda value: value is None
    )
    test_names: Selectors = Field(default_factory=list)
    assembly_names: Selectors = Field(default_factory=list)
    category_names: Selectors = Field(default_factory=list)
    deadlines: StageDeadlines = Field(default_factory=StageDeadlines)

    @model_validator(mode="after")
    def consistent(self):
        if self.scene_save_policy and self.test_mode is None:
            raise ValueError("A scene save policy requires an explicit test mode")
        if self.test_mode is None and (
            self.test_names or self.assembly_names or self.category_names
        ):
            raise ValueError("Test selectors require an explicit mode")
        if len(set(self.fail_on)) != len(self.fail_on):
            raise ValueError("Duplicate severity policy")
        if not self.analysis_required and (
            self.impact == "required" or self.diagnostic_scope == "introduced"
        ):
            raise ValueError("Required impact and diagnostic deltas require analysis")
        return self


class ProfileWrite(QualityOptions):
    profile_id: ProfileId
    profile: VerificationProfile
    expected_hash: Annotated[str, Field(pattern=r"^(missing|[a-f0-9]{64})$")]


class VerificationPrepare(ScriptSelection):
    profile_id: ProfileId = "script-check"
    capture_baseline: bool = False
    baseline_id: QualityId | None = None

    @model_validator(mode="after")
    def baseline_choice(self):
        if self.capture_baseline and self.baseline_id is not None:
            raise ValueError("Choose capture_baseline or baseline_id")
        return self


class VerificationStart(QualityOptions):
    preparation_id: QualityId
    wait_seconds: Annotated[float, Field(ge=0, le=5, allow_inf_nan=False)] = 0


class VerificationDirectRun(VerificationPrepare):
    capture_baseline: Literal[False] = False
    wait_seconds: Annotated[float, Field(ge=0, le=5, allow_inf_nan=False)] = 0


class CandidateSelection(QualityOptions):
    candidate_id: ScenarioName
    baseline_candidate_id: ScenarioName | None = None
    source_mode: Literal["current", "frozen"] = "current"
    execute_selected_checks: bool = False
    selected_test_mode: Literal["EditMode", "PlayMode"] = "EditMode"
    selected_test_scene_save_policy: SceneSavePolicy | None = Field(
        default=None, exclude_if=lambda value: value is None
    )


class CandidateDirectRun(CandidateSelection):
    wait_seconds: Annotated[float, Field(ge=0, le=5, allow_inf_nan=False)] = 0


class VerificationRunOptions(QualityOptions):
    run_id: QualityId


class VerificationStatus(QualityOptions):
    run_id: QualityId | None = None
    preparation_id: QualityId | None = None

    @model_validator(mode="after")
    def exactly_one(self):
        if (self.run_id is None) == (self.preparation_id is None):
            raise ValueError("Choose run_id or preparation_id")
        return self


class AssemblyObservation(QualityOptions):
    path: Annotated[str, Field(min_length=1, max_length=512)]
    source: Annotated[str, Field(min_length=1, max_length=512)]


class TextureObservation(QualityOptions):
    path: Annotated[str, Field(min_length=1, max_length=512)]
    search_folder: Annotated[str, Field(min_length=1, max_length=512)]
    platform: Annotated[str, Field(min_length=1, max_length=64)]


VerificationAction = Literal[
    "profiles",
    "set_profile",
    "prepare",
    "run",
    "status",
    "cancel",
    "report",
    "observe_assembly",
    "observe_texture",
]


def parse_verification_options(action, options):
    if action in {"prepare", "run"} and isinstance(options, dict) and "candidate_id" in options:
        return (CandidateDirectRun if action == "run" else CandidateSelection).model_validate(
            options
        )
    if action == "run" and isinstance(options, dict) and "preparation_id" not in options:
        return VerificationDirectRun.model_validate(options)
    models = {
        "profiles": QualityOptions,
        "observe_assembly": AssemblyObservation,
        "observe_texture": TextureObservation,
        "set_profile": ProfileWrite,
        "prepare": VerificationPrepare,
        "run": VerificationStart,
        "status": VerificationStatus,
        "cancel": VerificationRunOptions,
        "report": VerificationRunOptions,
    }
    if action not in models:
        raise ValueError("unsupported_verification_action")
    return models[action].model_validate({} if options is None else options)
