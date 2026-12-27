"""Build management — player builds, platform switching, settings, batch automation."""

import re
from typing import Annotated, Any, Optional, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations
from models.build_job import new_build_id, recover_build_response

from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.utils import coerce_bool, parse_json_payload
from services.tools.pagination import page_integer
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry

ALL_ACTIONS = [
    "build",
    "plan",
    "build_from_plan",
    "status",
    "platform",
    "settings",
    "scenes",
    "profiles",
    "batch",
    "cancel",
    "clean_output",
    "report_history",
    "report",
    "compare_reports",
]


BUILD_OPTION_NAMES = frozenset(
    {
        "clean_build",
        "auto_run",
        "deep_profiling",
        "compress_lz4",
        "strict_mode",
        "detailed_report",
        "allow_debugging",
        "connect_profiler",
        "scripts_only",
        "show_player",
        "include_tests",
    }
)


def _valid_build_options(value: object) -> bool:
    if isinstance(value, str):
        return value.lower() in BUILD_OPTION_NAMES
    if not isinstance(value, list):
        return False
    names = value
    if len(names) == 1:
        member = names[0]
        if isinstance(member, list):
            names = member
        elif isinstance(member, str):
            parsed = parse_json_payload(member)
            if isinstance(parsed, list):
                names = parsed
    return all(isinstance(name, str) and name.lower() in BUILD_OPTION_NAMES for name in names)


async def _send_build_command(
    unity_instance: str | None,
    params_dict: dict[str, Any],
) -> dict[str, Any]:
    result = await send_with_unity_instance(
        async_send_command_with_retry, unity_instance, "manage_build", params_dict
    )
    return result if isinstance(result, dict) else {"success": False, "message": str(result)}


@mcp_for_unity_tool(
    group="core",
    description=(
        "Manage Unity player builds — trigger builds, switch platforms, configure settings, "
        "manage build scenes and profiles, run batch builds across platforms. "
        "Actions: plan, build_from_plan, build, status, platform, settings, scenes, profiles, batch, cancel, clean_output, report_history, report, compare_reports.  "
        "plan observes one ordinary build without applying settings; build_from_plan requires its expected_plan_sha256 and rejects drift. "
        "These actions do not support build profiles or batch targets. "
        "clean_output previews an explicit Builds/ descendant by default; dry_run=false deletes it. "
        "Refuses links, active builds, project source paths, and scans over 250,000 entries, 64 directory levels or 120 seconds. "
        "Read-only report_history/report/compare_reports retain bounded completed build summaries, "
        "paged steps/packed_assets and semantic comparisons across domain reload. "
        "Detailed build report summaries include observed Editor and Player target, define inputs and assembly filter differences when callbacks were available. "
        "Active observations after reload are interrupted, not resumed. Absolute paths/messages are omitted. "
        "Reports expire after 30 days or bounded eviction; missing/corrupt/partial evidence is explicit."
    ),
    annotations=ToolAnnotations(
        title="Manage Build",
        destructiveHint=True,
        readOnlyHint=False,
    ),
)
async def manage_build(
    ctx: Context,
    action: Annotated[
        str,
        Literal[*ALL_ACTIONS],
        "Action: plan, build_from_plan, build, status, platform, settings, scenes, profiles, batch, cancel, clean_output, report_history, report, compare_reports",
    ],
    target: Annotated[
        Optional[str],
        "Build target: windows64, osx, linux64, android, ios, webgl, uwp, tvos, visionos",
    ] = None,
    output_path: Annotated[Optional[str], "Output path for the build"] = None,
    scenes: Annotated[Optional[str], "JSON array of scene paths, or comma-separated paths"] = None,
    development: Annotated[Optional[str], "Development build (true/false)"] = None,
    options: Annotated[
        Optional[str],
        "JSON array of BuildOptions: clean_build, auto_run, deep_profiling, compress_lz4, strict_mode, detailed_report",
    ] = None,
    subtarget: Annotated[Optional[str], "Build subtarget: player or server"] = None,
    scripting_backend: Annotated[
        Optional[str], "Scripting backend: mono or il2cpp (persistent change)"
    ] = None,
    profile: Annotated[
        Optional[str], "Build Profile asset path (requires the Editor's Build Profile API)"
    ] = None,
    property: Annotated[
        Optional[str],
        "Settings property: product_name, company_name, version, bundle_id, scripting_backend, defines, architecture",
    ] = None,
    value: Annotated[Optional[str], "Value to set for the property (omit to read)"] = None,
    activate: Annotated[Optional[str], "Activate a build profile (true/false)"] = None,
    targets: Annotated[Optional[str], "JSON array of targets for batch build"] = None,
    profiles: Annotated[
        Optional[str],
        "JSON array of profile paths for batch build (requires the Editor's profile build API)",
    ] = None,
    output_dir: Annotated[Optional[str], "Base output directory for batch builds"] = None,
    job_id: Annotated[Optional[str], "Job ID for status/cancel"] = None,
    expected_plan_sha256: Annotated[
        Optional[str], "build_from_plan only: 64-hex SHA256 from a fresh ordinary build plan"
    ] = None,
    dry_run: Annotated[
        bool | str | None,
        "clean_output only: preview by default; explicitly false deletes the selected Builds/ descendant. No links allowed.",
    ] = None,
    report_id: Annotated[
        str | None, "Opaque retained report ID from report_history/status."
    ] = None,
    baseline_report_id: Annotated[str | None, "compare_reports baseline report identity."] = None,
    candidate_report_id: Annotated[str | None, "compare_reports candidate report identity."] = None,
    report_section: Annotated[
        str | None, "report/compare_reports: summary (default), steps or packed_assets."
    ] = None,
    page_size: Annotated[
        int | str | None, "Report reads/comparisons: 1-100 rows; default 50."
    ] = None,
    page_number: Annotated[int | str | None, "Report reads/comparisons: 1-based page."] = None,
    report_revision: Annotated[
        str | None, "report: exact 64-hex observation revision for stable repeated pages."
    ] = None,
    baseline_revision: Annotated[
        str | None, "compare_reports: optional observed baseline revision."
    ] = None,
    candidate_revision: Annotated[
        str | None, "compare_reports: optional observed candidate revision."
    ] = None,
    history_revision: Annotated[
        str | None, "report_history: optional 64-hex inventory revision for repeated pages."
    ] = None,
    wait_timeout: Annotated[int, "Optional initial build job observation, 0..60 seconds."] = 0,
) -> dict[str, Any]:
    from services.job_completion import prepare_wait, complete_job

    observation_target = await prepare_wait(ctx, wait_timeout)
    action_lower = action.lower()
    report_actions = {"report_history", "report", "compare_reports"}
    report_values = (
        report_id,
        baseline_report_id,
        candidate_report_id,
        report_section,
        page_size,
        page_number,
        report_revision,
        baseline_revision,
        candidate_revision,
        history_revision,
    )
    if action_lower in report_actions:
        try:
            if any(
                item is not None
                for item in (
                    target,
                    output_path,
                    scenes,
                    development,
                    options,
                    subtarget,
                    scripting_backend,
                    profile,
                    property,
                    value,
                    activate,
                    targets,
                    profiles,
                    output_dir,
                    job_id,
                    expected_plan_sha256,
                    dry_run,
                )
            ):
                raise ValueError(
                    "Report actions accept only report identity/section/page/revision options."
                )
            report_params = {
                "action": action_lower,
                "page_size": page_integer(page_size, 50, 1, 100, "page_size"),
                "page_number": page_integer(page_number, 1, 1, 2147483647, "page_number"),
            }
            identities = {
                "report_id": report_id,
                "baseline_report_id": baseline_report_id,
                "candidate_report_id": candidate_report_id,
            }
            required = {
                "report": {"report_id"},
                "compare_reports": {"baseline_report_id", "candidate_report_id"},
                "report_history": set(),
            }[action_lower]
            for key, identity in identities.items():
                if key in required:
                    if (
                        type(identity) is not str
                        or re.fullmatch(r"br-[0-9a-f]{32}", identity) is None
                    ):
                        raise ValueError(f"{key} must be a retained report identity.")
                    report_params[key] = identity
                elif identity is not None:
                    raise ValueError(f"{key} is unsupported for {action_lower}.")
            if report_section is not None:
                if action_lower == "report_history" or report_section not in {
                    "summary",
                    "steps",
                    "packed_assets",
                }:
                    raise ValueError(
                        "report_section must select summary, steps or packed_assets for report/comparison."
                    )
                report_params["report_section"] = report_section
            for key, revision, owner in (
                ("report_revision", report_revision, "report"),
                ("baseline_revision", baseline_revision, "compare_reports"),
                ("candidate_revision", candidate_revision, "compare_reports"),
                ("history_revision", history_revision, "report_history"),
            ):
                if revision is not None:
                    if (
                        action_lower != owner
                        or type(revision) is not str
                        or re.fullmatch(r"[0-9a-f]{64}", revision) is None
                    ):
                        raise ValueError(f"Invalid {key} for this report action.")
                    report_params[key] = revision
        except (ValueError, TypeError) as exc:
            return {
                "success": False,
                "code": "invalid_build_report_request",
                "message": str(exc)[:512],
            }
        return await _send_build_command(await get_unity_instance_from_context(ctx), report_params)
    if any(item is not None for item in report_values):
        return {
            "success": False,
            "code": "invalid_build_report_request",
            "message": "Report options require a report action.",
        }
    if action_lower not in ALL_ACTIONS:
        return {
            "success": False,
            "message": f"Unknown action '{action}'. Valid actions: {', '.join(ALL_ACTIONS)}",
        }

    if action_lower == "build_from_plan":
        if (
            not isinstance(expected_plan_sha256, str)
            or re.fullmatch(r"[0-9a-fA-F]{64}", expected_plan_sha256) is None
        ):
            return {
                "success": False,
                "message": "expected_plan_sha256 must be exactly 64 hexadecimal characters from a fresh plan.",
            }
    elif expected_plan_sha256 is not None:
        return {
            "success": False,
            "message": "expected_plan_sha256 is supported only for build_from_plan; ordinary build is not guarded.",
        }
    if action_lower in {"plan", "build_from_plan"}:
        unrelated = {
            "property": property,
            "value": value,
            "activate": activate,
            "output_dir": output_dir,
            "job_id": job_id,
        }
        if (
            profile not in (None, "")
            or any(
                parse_json_payload(item) not in (None, "", [])
                for item in (profiles, targets)
                if item is not None
            )
            or any(value is not None for value in unrelated.values())
        ):
            return {
                "success": False,
                "message": "build_plan_scope_unsupported: plans support only one ordinary non-profile build.",
            }

    params_dict: dict[str, Any] = {"action": action_lower}
    if action_lower == "clean_output":
        if not output_path or not output_path.strip():
            return {
                "success": False,
                "message": "output_path is required for clean_output; choose an explicit descendant of Builds/.",
            }
        try:
            params_dict["dry_run"] = coerce_bool(dry_run, default=True)
        except ValueError as exc:
            return {"success": False, "message": f"Invalid dry_run: {exc}"}
    elif dry_run is not None:
        return {"success": False, "message": "dry_run is supported only for clean_output."}

    coerced_development = coerce_bool(development, default=None)
    coerced_activate = coerce_bool(activate, default=None)
    parsed_scenes = parse_json_payload(scenes)
    if isinstance(parsed_scenes, str):
        if parsed_scenes.lstrip().startswith(("[", "{")):
            return {"success": False, "message": "scenes must contain a valid JSON array."}
        parsed_scenes = [s.strip() for s in parsed_scenes.split(",") if s.strip()]
        if not parsed_scenes:
            return {"success": False, "message": "scenes must contain paths or an explicit []."}
    elif scenes is not None and not isinstance(parsed_scenes, list):
        return {
            "success": False,
            "message": "scenes must contain an array or comma-separated paths.",
        }
    parsed_options = parse_json_payload(options) if options is not None else None
    if action_lower in {"build", "batch", "plan", "build_from_plan"} and options is not None:
        if not _valid_build_options(parsed_options):
            return {
                "success": False,
                "message": "options must contain supported BuildOptions names.",
            }
    if (
        action_lower in {"build", "batch", "platform", "settings", "plan", "build_from_plan"}
        and subtarget is not None
    ):
        if not isinstance(subtarget, str) or subtarget.lower() not in {"player", "server"}:
            return {"success": False, "message": "subtarget must be player or server."}
    parsed_targets = parse_json_payload(targets) if targets else None
    parsed_profiles = parse_json_payload(profiles) if profiles else None

    param_map: dict[str, Any] = {
        "expected_plan_sha256": expected_plan_sha256,
        "target": target,
        "output_path": output_path,
        "scenes": parsed_scenes,
        "development": coerced_development,
        "options": parsed_options,
        "subtarget": subtarget,
        "scripting_backend": scripting_backend,
        "profile": profile,
        "property": property,
        "value": value,
        "activate": coerced_activate,
        "targets": parsed_targets,
        "profiles": parsed_profiles,
        "output_dir": output_dir,
        "job_id": job_id,
    }

    for key, val in param_map.items():
        if val is not None:
            params_dict[key] = val

    from models.unity_response import job_request_error

    if problem := job_request_error("manage_build", action_lower, params_dict):
        return {"success": False, "message": problem}
    is_start = action_lower in {"build", "build_from_plan", "batch"}
    if is_start:
        params_dict["build_id"] = new_build_id(action_lower)
    unity_instance = await get_unity_instance_from_context(ctx)
    response = await _send_build_command(unity_instance, params_dict)
    from models.unity_response import checked_job_receipt

    response = checked_job_receipt("manage_build", params_dict, response)
    if response.get("success") is not True:
        recovered = (
            recover_build_response(response, params_dict["build_id"], unity_instance)
            if is_start
            else response
        )
        if recovered is response:
            return response
        response = recovered
    return await complete_job(ctx, observation_target, "build", response, wait_timeout)
