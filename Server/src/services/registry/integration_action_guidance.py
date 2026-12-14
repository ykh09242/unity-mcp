"""Purposes and evidence of reviewed package, job and menu operations."""

from typing import Final

from services.registry.action_guidance_types import ActionGuidance, Observation
from services.registry.capability_catalog import READ_ONLY_EFFECTS, CapabilityEffects


def _observe(
    purpose: str,
    *required: str,
    effects: CapabilityEffects | None = None,
    observation: Observation | None = None,
) -> ActionGuidance:
    # Asset loads, provider requests and job bookkeeping keep the enclosing tool's effect hints.
    return ActionGuidance(purpose, required, effects, intent="observe", observation=observation)


def _edit(purpose: str, *required: str) -> ActionGuidance:
    return ActionGuidance(purpose, required, intent="edit")


def _interact(purpose: str, *required: str) -> ActionGuidance:
    return ActionGuidance(purpose, required, intent="interact")


NAVIGATION_AVAILABILITY: Final[Observation] = {
    "source": "editor_live",
    "values": ["navigation.module_available", "navigation.package_available"],
    "wire_paths": {
        "navigation.module_available": "module_available",
        "navigation.package_available": "package_available",
    },
    "unavailable": [],
    "predicates": {
        "all": [],
        "by_value": {
            "navigation.module_available": [
                {"op": "type", "path": "module_available", "type": "boolean"}
            ],
            "navigation.package_available": [
                {"op": "type", "path": "package_available", "type": "boolean"}
            ],
        },
    },
}
AUDITOR_AVAILABILITY: Final[Observation] = {
    "source": "editor_live",
    "values": ["project_auditor.api_supported", "project_auditor.rules_available"],
    "wire_paths": {
        "project_auditor.api_supported": "api_supported",
        "project_auditor.rules_available": "rules_available",
    },
    "unavailable": [],
    "predicates": {
        "all": [],
        "by_value": {
            "project_auditor.api_supported": [
                {"op": "type", "path": "api_supported", "type": "boolean"}
            ],
            "project_auditor.rules_available": [
                {"op": "type", "path": "rules_available", "type": "boolean"}
            ],
        },
    },
}

_ATLAS_ID = ("path", "guid", "file_id", "expected_revision")
_TIMELINE_ID = ("path", "guid", "file_id", "expected_revision")
_DIRECTOR_ID = ("scene_handle", "target", "expected_director_revision")

MENU_DECLARATIONS_READ = (
    "To discover an unknown path, mcpforunity://menu-items lists managed MenuItem declarations. "
    "A match confirms that declaration. Some native menu entries may be absent."
)

MENU_INVENTORY_OBSERVATION: Final[Observation] = {
    "source": "editor_live",
    "values": ["menu.declared_paths"],
    "unavailable": [],
    "conditions": "A matching managed declaration supplies its exact path. Enabled state and native-only entries are outside this inventory.",
    "predicates": {
        "all": [],
        "by_value": {"menu.declared_paths": [{"op": "type", "path": "$", "type": "array"}]},
    },
}

SCENARIO_JOB_OBSERVATION: Final[Observation] = {
    "source": "scenario_job",
    "values": ["scenario_job.outcome"],
    "wire_paths": {"scenario_job.outcome": "status"},
    "unavailable": [],
    "conditions": (
        "Require the returned job_id to match the request. A terminal Editor Play Mode "
        "outcome reports that run only. To establish a gameplay effect, check the matching "
        "runtime step and expected state in the receipt. Player runs have separate reports."
    ),
    "predicates": {
        "all": [
            {"op": "type", "path": "job_id", "type": "hex32"},
            {"op": "equals", "path": "execution_environment", "value": "editor"},
            {"op": "type", "path": "started_unix_ms", "type": "positive_integer"},
            {"op": "type", "path": "finished_unix_ms", "type": "positive_integer"},
            {"op": "timestamp_lte", "path": "started_unix_ms", "other_path": "finished_unix_ms"},
        ],
        "by_value": {
            "scenario_job.outcome": [
                {
                    "op": "one_of",
                    "path": "status",
                    "values": ["succeeded", "failed", "timed_out", "cancelled"],
                }
            ]
        },
    },
}

INTEGRATION_ACTIONS: Final = {
    "manage_addressables": {
        "capabilities": _observe(
            "Inspect per-action Addressables provider support without a settings asset.",
            effects=READ_ONLY_EFFECTS,
        ),
        "inspect": _observe(
            "Page existing Addressables groups, entries or raw profile values and their settings revision.",
            "settings_path",
        ),
        "open_snapshot": _observe(
            "Freeze one section for bulk traversal and return the first page. Select an explicit Unity project.",
            "settings_path",
        ),
        "read_snapshot": _observe(
            "Read captured rows using next_offset as snapshot_offset. Changes since capture are excluded.",
            "settings_path",
            "snapshot_id",
            "expected_revision",
            "snapshot_offset",
            effects=READ_ONLY_EFFECTS,
        ),
        "close_snapshot": _observe(
            "Release a retained Addressables snapshot for the same project and owner.",
            "settings_path",
            "snapshot_id",
            "expected_revision",
        ),
        "preflight": _observe(
            "Check the selected settings for duplicate addresses, missing references and profile issues.",
            "settings_path",
        ),
        "analyze_layout": _observe(
            "Analyze duplicated content in an existing native build-layout JSON report.",
            "layout_path",
        ),
        "set_address": _edit(
            "Change an existing entry's address at the observed settings revision.",
            "settings_path",
            "expected_revision",
            "entry_guid",
            "address",
        ),
        "preview_registration": _observe(
            "Check whether the existing asset can be registered and obtain the settings revision. The optional address defaults to asset_path.",
            "settings_path",
            "asset_path",
            "entry_guid",
            "group_guid",
            effects=READ_ONLY_EFFECTS,
        ),
        "register_existing": _edit(
            "Register the existing asset at its original GUID in the specified group using the preview revision.",
            "settings_path",
            "expected_revision",
            "asset_path",
            "entry_guid",
            "group_guid",
        ),
        "move_entry": _edit(
            "Move an existing entry to an existing group at the observed settings revision.",
            "settings_path",
            "expected_revision",
            "entry_guid",
            "group_guid",
        ),
        "set_profile_value": _edit(
            "Replace a raw variable value in an existing profile.",
            "settings_path",
            "expected_revision",
            "profile_id",
            "variable_name",
            "value",
        ),
    },
    "manage_project_auditor": {
        "availability": _observe(
            "Check this Editor's Project Auditor provider, native analysis API and rules. Reads capability state without starting an audit.",
            observation=AUDITOR_AVAILABILITY,
        ),
        "start": _interact(
            "Start an Editor-session audit for the current build target. It may compile Player assemblies and save Auditor settings."
        ),
        "status": _observe(
            "Read the state and outcome of the audit identified by audit_id.", "audit_id"
        ),
        "issues": _observe(
            "Page the captured diagnostics of a finished audit using its returned cursor.",
            "audit_id",
        ),
    },
    "manage_navigation": {
        "capabilities": _observe(
            "Check the built-in navigation module and AI Navigation authoring package in the selected Editor. When available, read agent types, named areas and supported component properties.",
            effects=READ_ONLY_EFFECTS,
            observation=NAVIGATION_AVAILABILITY,
        ),
        "list": _observe(
            "List components of the requested navigation kind in one loaded scene.",
            "scene_handle",
            "kind",
        ),
        "read": _observe(
            "Read navigation properties of the selected component in its scene.",
            "scene_handle",
            "kind",
            "target",
        ),
        "add": _edit(
            "Add one navigation component to the specified scene object with Undo.",
            "scene_handle",
            "kind",
            "target",
        ),
        "configure": _edit(
            "Change supported properties on an existing scene navigation component.",
            "scene_handle",
            "kind",
            "target",
            "properties",
        ),
        "bake": _edit(
            "Queue a native bake on one eligible active surface and return its job identity.",
            "scene_handle",
            "kind",
            "target",
        ),
        "bake_status": _observe(
            "Read a bake job's progress or list retained navigation jobs when job_id is omitted."
        ),
        "cancel_bake": _interact(
            "Cancel a queued navigation bake. A synchronous bake already running cannot be interrupted.",
            "job_id",
        ),
        "sample_position": _observe(
            "Sample baked NavMesh data near a world position using an agent type. Check the returned scene-attribution limits.",
            "scene_handle",
            "agent_type_id",
            "position",
        ),
        "calculate_path": _observe(
            "Calculate a path between two world positions on the current NavMesh for an agent type.",
            "scene_handle",
            "agent_type_id",
            "start",
            "end",
        ),
    },
    "manage_localization": {
        "capabilities": _observe(
            "Read installed locale, string-table, key identity and fallback capabilities."
        ),
        "list_locales": _observe(
            "List existing locale asset identities and identifiers in the provided paths or bounded discovery scope."
        ),
        "list_tables": _observe(
            "List existing localization table assets and locale identities in the discovery scope."
        ),
        "inspect": _observe(
            "Read shared keys, missing entries, asset references and static Smart String findings for the selected tables.",
            "table_paths",
        ),
        "set_string_entry": _edit(
            "Update an existing string entry using exactly one of key_id or key_name and the observed table revision.",
            "table_path",
            "value",
            "expected_revision",
        ),
        "set_fallbacks": _edit(
            "Replace a locale's ordered fallback references using its observed revision. An empty list clears all fallbacks.",
            "locale_path",
            "fallback_locale_paths",
            "expected_revision",
        ),
        "preview_asset_entry": _observe(
            "Preview the localized asset, shared type metadata and Addressables label or registration changes.",
            "table_path",
            "key_id",
            "asset_path",
            "settings_path",
            "group_guid",
            effects=READ_ONLY_EFFECTS,
        ),
        "set_asset_entry": _edit(
            "Persist the localized asset entry and its planned Addressables changes using the preview revision.",
            "table_path",
            "key_id",
            "asset_path",
            "settings_path",
            "group_guid",
            "expected_revision",
        ),
    },
    "manage_sprite_atlas": {
        "capabilities": _observe(
            "Read installed atlas provider operations and the active build target."
        ),
        "read": _observe(
            "Read atlas packing settings, packable identities and the revision required for editing.",
            "path",
        ),
        "create": _edit(
            "Create a new atlas at path with explicit include-in-build and initial settings.",
            "path",
            "properties",
        ),
        "configure": _edit(
            "Apply supported importer or atlas settings using the observed atlas identity and revision.",
            *_ATLAS_ID,
            "properties",
        ),
        "add_packables": _edit(
            "Add exact sprite references to an existing atlas.", *_ATLAS_ID, "properties"
        ),
        "remove_packables": _edit(
            "Remove exact sprite references from an existing atlas.", *_ATLAS_ID, "properties"
        ),
        "pack": _interact(
            "Run native packing for the observed atlas and active build target.",
            *_ATLAS_ID,
            "build_target",
        ),
    },
    "manage_timeline": {
        "capabilities": _observe("Read available Timeline asset, binding and preview APIs."),
        "read": _observe(
            "Read saved tracks, clips, persistent identities and the Timeline revision.", "path"
        ),
        "read_director": _observe(
            "Read the selected scene director's playable asset, bindings and director revision.",
            "scene_handle",
            "target",
        ),
        "create": _edit("Create a Timeline asset at a new .playable path.", "path"),
        "add_track": _edit(
            "Add a named animation or audio track to the saved Timeline.",
            *_TIMELINE_ID,
            "properties",
        ),
        "add_clip": _edit(
            "Add an identified clip source to a track with explicit timing properties.",
            *_TIMELINE_ID,
            "properties",
        ),
        "assign": _edit(
            "Assign the selected Timeline asset to an existing scene director.",
            *_TIMELINE_ID,
            *_DIRECTOR_ID,
        ),
        "bind": _edit(
            "Set the director's track binding to the specified compatible scene component.",
            *_TIMELINE_ID,
            *_DIRECTOR_ID,
            "properties",
        ),
        "preview_start": _interact(
            "Start an owned director preview and obtain its preview_id.",
            *_TIMELINE_ID,
            *_DIRECTOR_ID,
        ),
        "seek": _interact("Evaluate an owned preview at a specified time.", "preview_id", "time"),
        "preview_stop": _interact("Stop the preview identified by preview_id.", "preview_id"),
    },
    "manage_packages": {
        "ping": _observe("Check whether the Editor's Package Manager handler responds."),
        "list_packages": _observe(
            "Request a Package Manager dependency list with manage_packages consent. "
            "The offline registered inventory is mcpforunity://project/packages."
        ),
        "search_packages": _observe(
            "Query the package registry and inspect the returned matches or pending job.", "query"
        ),
        "get_package_info": _observe(
            "Read one installed package with manage_packages consent. Its offline registered "
            "metadata is also available at mcpforunity://project/packages/{package_name}.",
            "package",
        ),
        "list_registries": _observe("Read the project's configured scoped package registries."),
        "status": _observe(
            "Observe a Package Manager job. Use its job_id for list and search requests; an unresolved Resolve receipt does not establish completion."
        ),
        "add_package": _edit(
            "Install a package from its identifier or supported source.", "package"
        ),
        "remove_package": _edit(
            "Remove an installed package; force can override dependent-package checks.", "package"
        ),
        "embed_package": _edit(
            "Embed a registered package in the project's Packages directory.", "package"
        ),
        "resolve_packages": _interact(
            "Trigger native package resolution and retain the request identity; Unity may provide no completion signal."
        ),
        "add_registry": _edit(
            "Add a named scoped registry to the project manifest.", "name", "url", "scopes"
        ),
        "remove_registry": _edit(
            "Remove a scoped registry from the project manifest by name or URL."
        ),
    },
    "execute_menu_item": {
        "inspect": _observe(
            "Look up the registered declaration for an Editor menu command by its exact path. "
            "The lookup does not invoke its validation callback. " + MENU_DECLARATIONS_READ,
            "menu_path",
            effects=READ_ONLY_EFFECTS,
        ),
        "exists": _observe(
            "Check whether a menu item is registered at the supplied Editor menu path. "
            "Availability is not evaluated.",
            "menu_path",
            effects=READ_ONLY_EFFECTS,
        ),
        "evaluate_availability": _observe(
            "Evaluate whether the menu is enabled. Unity can run the project's menu validation callback.",
            "menu_path",
        ),
        "execute": _interact(
            "Invoke the exact Editor menu command. Its effects depend on the registered handler.",
            "menu_path",
        ),
    },
    "import_model": {
        "search": _observe(
            "Search the external model marketplace and return matching model identifiers.", "query"
        ),
        "preview": _observe(
            "Fetch external model metadata, license and thumbnail links for a marketplace UID.",
            "uid",
        ),
        "import": _edit(
            "Download and import the selected marketplace model, returning an import job.", "uid"
        ),
        "status": _observe("Read the import job's progress, destination or error.", "job_id"),
        "cancel": _interact("Request cancellation of the in-flight marketplace import.", "job_id"),
        "list_providers": _observe("List marketplace providers and their configuration status."),
    },
    "manage_recording": {
        "capabilities": _observe(
            "Check native recording availability and host encoding constraints."
        ),
        "start": _interact("Start recording rendered frames to a local output file."),
        "status": _observe(
            "Read the recording job state, captured frames and skipped sample slots.", "job_id"
        ),
        "stop": _interact("Stop the specified recording and finalize its output.", "job_id"),
    },
    "manage_play_scenario": {
        "save": _edit("Save a scenario definition and its steps.", "scenario"),
        "get": _observe("Read one saved scenario definition by name.", "name"),
        "list": _observe("List the saved scenarios available to this project."),
        "delete": _edit("Delete the named saved scenario.", "name"),
        "run": _interact("Run a saved scenario in Unity and obtain a job identity.", "name"),
        "status": _observe(
            "Read one existing Play Mode scenario job's terminal outcome and observed runtime "
            "steps, or its progress while running. Does not rerun the scenario.",
            "job_id",
            effects=READ_ONLY_EFFECTS,
            observation=SCENARIO_JOB_OBSERVATION,
        ),
        "cancel": _interact("Request cancellation of a running scenario job.", "job_id"),
        "reports": _observe("Read scenario report history, optionally filtered by name."),
        "suite_save": _edit("Save a suite definition and its scenario selection.", "suite"),
        "suite_get": _observe("Read one saved scenario suite.", "name"),
        "suite_list": _observe("List available saved scenario suites."),
        "suite_delete": _edit("Delete the named saved scenario suite.", "name"),
        "suite_run": _interact(
            "Run a saved scenario suite and obtain its suite job identity.", "name"
        ),
        "suite_status": _observe("Read suite job progress and child scenario results.", "suite_id"),
        "suite_cancel": _interact("Request cancellation of a running scenario suite.", "suite_id"),
        "suite_reports": _observe("Read stored scenario suite reports."),
    },
}
