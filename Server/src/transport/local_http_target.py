"""Classify job addresses across transports and resolve local HTTP session snapshots."""

import os
import re

from core.config import config
from transport.local_project_context import full_hash
from transport.models import SessionDetails, SessionList


_JOB_ACTIONS = {
    "manage_editor": {"get_play_mode_job", "cancel_play_mode_job"},
    "manage_scenario_recording": {"status", "cancel", "stop", "checkpoint"},
    "manage_build": {"status", "cancel"},
    "manage_packages": {"status"},
    "manage_project_auditor": {"status", "issues"},
    "manage_recording": {"status", "stop"},
    "manage_play_scenario": {"status", "cancel", "suite_status", "suite_cancel"},
    "manage_navigation": {"bake_status", "cancel_bake"},
    "generate_image": {"status", "cancel"},
    "generate_audio": {"status", "cancel"},
    "generate_model": {"status", "cancel"},
    "import_model": {"status", "cancel"},
    "manage_scene": {"validate"},
    "scene_validate": {"validate"},
}


# The first use and replay of an ID have identical wire representations.
# Falling back to a literal name could create the job on a different Editor.
_START_IDENTITIES = {
    "manage_editor": {"play": ("jobid",)},
    "manage_recording": {"start": ("jobid",)},
    "manage_project_auditor": {"start": ("auditid",)},
    "manage_play_scenario": {"run": ("jobid",), "suite_run": ("suiteid",)},
    "manage_build": {action: ("buildid",) for action in ("build", "batch", "build_from_plan")},
    "manage_packages": {
        "list_packages": ("queryid",),
        "search_packages": ("queryid",),
        "add_package": ("mutationid",),
        "remove_package": ("mutationid",),
        "embed_package": ("mutationid",),
        "resolve_packages": ("mutationid",),
    },
}


def _addresses_job(command, params, *, sdk=False):
    if not isinstance(command, str):
        return False
    command = command.lower()
    if command in {
        "run_tests",
        "get_test_job",
        "cancel_test_job",
        "export_test_job",
        "view_test_results",
        "wait_for_operation",
    }:
        return True
    if not isinstance(params, dict):
        return False
    if command == "refresh_unity":
        return any(
            key.rstrip("_") == "compile" and isinstance(value, str) and value.lower() == "request"
            for key, value in params.items()
        )
    if command == "get_compile_job":
        # compile_follow_up can request source evidence for the same cycle.
        return "compile_id" in params
    if starts := _START_IDENTITIES.get(command):
        fields = {
            key.replace("_", "").lower() for key, value in params.items() if value is not None
        }
        if any(
            key.rstrip("_") == "action"
            and isinstance(value, str)
            and (required := starts.get(value.strip().lower()))
            # These direct SDK handlers assign their IDs after middleware selection.
            and (
                fields.issuperset(required)
                or sdk
                and command in ("manage_build", "manage_packages")
            )
            for key, value in params.items()
        ):
            return True
    actions = _JOB_ACTIONS.get(command)
    if not actions:
        return False
    identities = (
        {"continuation"}
        if command in {"manage_scene", "scene_validate"}
        else {"jobid", "recordingid", "suiteid", "auditid"}
    )
    # Legacy batch normalization accepts camelCase and empty underscore segments.
    return any(
        key.rstrip("_") == "action" and isinstance(value, str) and value.strip().lower() in actions
        for key, value in params.items()
    ) and any(
        key.replace("_", "").lower() in identities and value is not None
        for key, value in params.items()
    )


def addresses_job(command: str, params: dict, *, sdk: bool = False) -> bool:
    """An executing batch must select one project for all of its addressed jobs."""
    if command.lower() in {"batch_execute", "batch_apply_preview"}:
        commands = params.get("commands")
        return isinstance(commands, list) and any(
            isinstance(member, dict) and _addresses_job(member.get("tool"), member.get("params"))
            for member in commands
        )
    return _addresses_job(command, params, sdk=sdk)


def configured_default() -> str | None:
    if config.http_remote_hosted:
        return None
    return os.environ.get("UNITY_MCP_DEFAULT_INSTANCE", "").strip() or None


def job_project_hash(value: str) -> str | None:
    """A job address may carry a legacy eight-digit ID or a full native hash."""
    tail = value.rsplit("@", 1)[-1]
    return tail.lower() if re.fullmatch(r"[0-9a-fA-F]{8}", tail) else full_hash(value)


def normalize_instance_token(instance_token: str | None) -> tuple[str | None, str | None]:
    if not instance_token:
        return None, None
    if "@" in instance_token:
        name_part, _, hash_part = instance_token.rpartition("@")
        return (name_part or None), (hash_part or None)
    return None, instance_token


def project_name_fallback(instance_token: str | None, default: str | None) -> str | None:
    """A configured native hash still identifies its project while that Editor is offline."""
    if instance_token is None:
        if not default or full_hash(default) is not None:
            return None
        instance_token = default
    return instance_token if isinstance(instance_token, str) and "@" not in instance_token else None


def matching_sessions(
    sessions: SessionList, instance_token: str | None, *, default: str | None, job_target: bool
) -> list[tuple[str, SessionDetails]]:
    """Keep selection and its refusal in agreement when a project is offline."""
    fallback = project_name_fallback(instance_token, default)
    if instance_token is None:
        instance_token = default
    if instance_token is None:
        return list(sessions.sessions.items())
    if not isinstance(instance_token, str) or not instance_token:
        return []
    # A recovery hash cannot turn into the literal name of another project.
    if job_target and (target := job_project_hash(instance_token)):
        return [pair for pair in sessions.sessions.items() if pair[1].hash.lower() == target]
    _, instance_hash = normalize_instance_token(instance_token)
    matches = [pair for pair in sessions.sessions.items() if pair[1].hash == instance_hash]
    if not matches and fallback is not None:
        matches = [pair for pair in sessions.sessions.items() if pair[1].project == fallback]
    return matches


def select_local_session(
    sessions: SessionList,
    instance_token: str | None,
    *,
    default: str | None = None,
    job_target: bool = False,
) -> tuple[str | None, SessionDetails | None]:
    """Prefer an explicit selector, then the local default, then a sole session."""
    if instance_token is None and default is None:
        return (
            next(iter(sessions.sessions.items())) if len(sessions.sessions) == 1 else (None, None)
        )
    matches = matching_sessions(sessions, instance_token, default=default, job_target=job_target)
    if instance_token is None:
        instance_token = default
    if isinstance(instance_token, str) and "@" in instance_token:
        instance_name, _ = normalize_instance_token(instance_token)
        if not instance_name or any(pair[1].project != instance_name for pair in matches):
            return None, None
    return matches[0] if len(matches) == 1 else (None, None)
