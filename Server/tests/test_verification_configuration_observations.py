"""Offline controls for native compiler and rendered texture observation comparisons."""

from copy import deepcopy
import hashlib
import json

import pytest
from click.testing import CliRunner

from cli.commands.verification_configuration import (
    compare,
    configuration_diff,
    fingerprint,
    load_observation,
)
from models.verification import parse_verification_options
from .test_play_scenario_player import bundle, child
from .test_play_scenario_player_assurance import verified_bundle


def seal(value):
    raw = fingerprint({k: v for k, v in value.items() if k != "observation_revision"})
    value["observation_revision"] = hashlib.sha256(raw.encode("ascii")).hexdigest()
    return value


def common(kind):
    return {
        "schema_version": 1,
        "kind": kind,
        "project_identity": "1" * 64,
        "guid": "1" * 32,
        "source_sha256": "b" * 64,
        "target": "StandaloneWindows64",
        "unity_version": "2021.3.45f2",
    }


def assembly():
    return {
        **common("assembly"),
        "path": "Assets/Optional.asmdef",
        "source": "Assets/Type.cs",
        "assembly": "Optional",
        "asmdef_sha256": "3" * 64,
        "resource_versions": {"com.example.module": "1.0.0"},
        "editor_version_symbols": {"WITH_MODULE": True},
        "target_platforms": ["WindowsStandalone64"],
        "conditions": {
            "includePlatforms": [],
            "excludePlatforms": [],
            "defineConstraints": ["UNITY_EDITOR || WITH_MODULE"],
            "versionDefines": [
                {"name": "com.example.module", "expression": "1.0.0", "define": "WITH_MODULE"}
            ],
        },
        "editor": {
            "assemblies_type": "Editor",
            "included": True,
            "source_included": True,
            "defines": ["UNITY_EDITOR", "WITH_MODULE"],
        },
        "player": {
            "assemblies_type": "PlayerWithoutTestAssemblies",
            "included": True,
            "source_included": True,
            "defines": ["WITH_MODULE"],
        },
    }


def test_actual_compiler_membership_and_matching_version_condition():
    before = assembly()
    after = deepcopy(before)
    after["conditions"]["versionDefines"][0]["expression"] = "2.0.0"
    after["editor_version_symbols"]["WITH_MODULE"] = False
    after["editor"]["defines"] = ["UNITY_EDITOR"]
    after["player"].update(included=False, source_included=False, defines=None)
    diff = compare(load_observation(seal(before)), load_observation(seal(after)))
    assert diff["target_assembly_removed"]
    assert diff["compiler_inputs"]["editor"][1]["source_included"]
    assert [r["value"] for r in diff["target_exclusions"]] == ["UNITY_EDITOR || WITH_MODULE"]
    after["conditions"]["defineConstraints"] = ["UNKNOWN || WITH_MODULE"]
    assert (
        compare(load_observation(before), load_observation(seal(after)))["exclusion_evidence"]
        == "unresolved"
    )
    after["conditions"]["includePlatforms"] = ["Editor"]
    assert (
        compare(load_observation(before), load_observation(seal(after)))["target_exclusions"][0][
            "condition"
        ]
        == "includePlatforms"
    )


def texture():
    return {
        **common("texture"),
        "path": "Assets/T.png.meta",
        "meta_sha256": "3" * 64,
        "search_folder": "Assets",
        "platform": "Standalone",
        "importer": {
            "sRGBTexture": True,
            "textureCompression": "Uncompressed",
            "overridden": False,
            "platformFormat": "Automatic",
            "platformTextureCompression": "Uncompressed",
            "platformMaxSize": 2048,
            "platformCompressionQuality": 50,
        },
        "references": [
            {"owner": "Assets/M.mat", "target": "Assets/T.png"},
            {"owner": "Assets/S.unity", "target": "Assets/M.mat"},
        ],
        "dependency_hashes": {"Assets/M.mat": "6" * 32, "Assets/S.unity": "7" * 32},
        "owner_inputs": {
            p + s: "8" * 64 for p in ("Assets/M.mat", "Assets/S.unity") for s in ("", ".meta")
        },
        "coverage": "direct_material_and_saved_scene_dependencies_in_selected_folder",
    }


def run(root, observation, name, red):
    directory = root / name
    directory.mkdir()
    identity = {
        "job_id": name,
        "build_id": name,
        "build_source_revision": observation["observation_revision"],
        "payload_hash": "a" * 64,
        "definition_hash": "b" * 64,
    }
    (directory / "request.json").write_text(json.dumps(identity), encoding="utf-8")
    (directory / "run.json").write_text(
        json.dumps(
            {
                "job_id": name,
                "reproduction": {**identity, "environment": {"platform": "WindowsPlayer"}},
                "execution_environment": "player",
                "status": "succeeded",
                "finalization_state": "completed",
            }
        ),
        encoding="utf-8",
    )
    (directory / "process.json").write_text(
        json.dumps(
            {
                "job_id": name,
                "request_sha256": hashlib.sha256(
                    (directory / "request.json").read_bytes()
                ).hexdigest(),
                "process_ended": True,
                "forced_termination": False,
                "actual_exit_code": 0,
            }
        ),
        encoding="utf-8",
    )
    (directory / "diagnostics.json").write_text(
        json.dumps(
            {
                "job_id": name,
                "payload_verification": "launcher_admission",
                "cleanup_state": "native_finalized",
            }
        ),
        encoding="utf-8",
    )
    write_pixel(directory, red)
    return directory


def write_pixel(directory, red):
    pixel = {
        "job_id": directory.name,
        "method": "render_texture_read_pixels",
        "sample": "center",
        "color_space": "Linear",
        "device": "Direct3D11",
        "scene": "Assets/S.unity",
        "material": "Assets/M.mat",
        "rgba": [red] * 3 + [255],
    }
    (directory / "player.log").write_text(
        "MCP_CONFIGURATION_PIXEL " + json.dumps(pixel), encoding="utf-8"
    )


def test_pixel_comparison_reopens_launcher_receipts(verified_bundle, child, tmp_path):
    from cli.utils.play_scenario_player import PlayerRunOptions, run_player

    snapshot = seal(texture())
    observation = load_observation(snapshot)
    before = run(tmp_path, snapshot, "c" * 32, 55)
    build, output, manifest = verified_bundle
    manifest["build_source_revision"] = snapshot["observation_revision"]
    (build / "scenario-bundle.json").write_text(json.dumps(manifest))
    reproduction = {
        key: manifest[key]
        for key in (
            "definition_hash",
            "package_version",
            "unity_version",
            "payload_hash",
            "build_source_revision",
            "build_id",
        )
    }
    reproduction.update(
        payload_verification="launcher_admission", environment={"platform": "WindowsPlayer"}
    )
    child[0][0] = "clocked:diagnostic:" + json.dumps({"reproduction": reproduction})
    launched = run_player(PlayerRunOptions(build, output, require_verified_payload=True))
    assert launched.exit_code == 0 and launched.diagnostics["heartbeat_observed"]
    after = launched.directory
    write_pixel(after, 78)
    result = compare(observation, observation, before, after)
    assert result["player_observation"]["state"] == "changed"
    # Current unseeded Players explicitly report null and zero. Earlier
    # Players did not publish either key.
    native = after / "run.json"
    report = json.loads(native.read_bytes())
    report["reproduction"].update(replay_seed=None, start_delay_frames=0)
    native.write_text(json.dumps(report))
    assert compare(observation, observation, before, after) == result
    for unexpected in (
        {"replay_seed": 0},
        {"start_delay_frames": 1},
        {"replay_seed_applied": True},
    ):
        changed = {**report, "reproduction": {**report["reproduction"], **unexpected}}
        native.write_text(json.dumps(changed))
        with pytest.raises(ValueError, match="does_not_match"):
            compare(observation, observation, before, after)
    native.write_text(json.dumps(report))
    path = after / "diagnostics.json"
    diagnostics = json.loads(path.read_bytes())
    diagnostics["last_progress"]["process_id"] += 1
    path.write_text(json.dumps(diagnostics))
    with pytest.raises(ValueError, match="does_not_match"):
        compare(observation, observation, before, after)


def test_prediction_and_matched_player_measurement_are_independent(tmp_path):
    before = seal(texture())
    after = deepcopy(before)
    after["importer"]["sRGBTexture"] = False
    after["meta_sha256"] = "4" * 64
    after = seal(after)
    old, new = load_observation(before), load_observation(after)
    prediction = compare(old, new)
    assert prediction["player_observation"]["state"] == "unavailable"
    assert prediction["source_unchanged"] and prediction["meta_changed"]
    assert prediction["only_meta_changed_in_selected_inputs"]
    competing = deepcopy(after)
    competing["owner_inputs"]["Assets/M.mat"] = "9" * 64
    assert not compare(old, load_observation(seal(competing)))[
        "only_meta_changed_in_selected_inputs"
    ]
    first, second = run(tmp_path, before, "c" * 32, 55), run(tmp_path, after, "d" * 32, 55)
    assert compare(old, new, first, second)["player_observation"]["state"] == "unchanged"
    with pytest.raises(ValueError, match="does_not_match"):
        compare(old, new, second, first)
    path = second / "run.json"
    clean = path.read_bytes()
    path.write_text(json.dumps({**json.loads(clean), "persistence_error": "save failed"}))
    with pytest.raises(ValueError, match="does_not_match"):
        compare(old, new, first, second)
    path.write_bytes(clean)
    (second / "player.log").write_text("", encoding="utf-8")
    with pytest.raises(ValueError, match="pixel_missing"):
        compare(old, new, first, second)


@pytest.mark.parametrize(
    "document,field,value",
    [
        ("run", "exit_code", 2),
        ("run", "exit_code", False),
        ("run", "runner_resources_released", False),
        ("run", "runner_resources_released", 1),
        (
            "run",
            "iteration_results",
            [{"iteration": 1, "status": "failed", "started_unix_ms": 1, "finished_unix_ms": 2}],
        ),
        ("run", "iteration_results_version", None),
        ("run", "repeat_count", 2),
        ("run", "scenario", {"name": "other"}),
        ("run", "timeout_seconds", 30.0),
        ("run", "player_schema_version", 1),
        ("reproduction", "source_revision", "revB"),
        ("run", "steps", [{"status": "skipped"}]),
        ("reproduction", "payload_verification", "unverified_legacy"),
        ("reproduction", "job_id", "e" * 32),
        ("process", "actual_exit_code", False),
        ("process", "schema_version", True),
        ("diagnostics", "schema_version", 1.0),
        ("process", "process_id", 12.0),
        ("process", "finished_unix_ms", 0),
        ("process", "finished_unix_ms", 2),
        ("process", "started_unix_ms", 2),
        ("process", "started_unix_ms", True),
        ("process", "finished_unix_ms", 2**63),
        ("run", "finished_unix_ms", 0),
        ("progress", "iteration", 2),
        ("progress", "iteration", True),
        ("progress", "schema_version", 2),
        ("progress", "main_loop_sequence", 0),
        ("progress", "heartbeat_unix_ms", 0),
        ("progress", "heartbeat_unix_ms", 4),
        ("progress", "heartbeat_unix_ms", 2**63),
        ("progress", "elapsed_ms", 2**63),
        ("progress", "sequence", 3),
        ("progress", "elapsed_ms", -1),
        ("progress", "sequence", 1.0),
        ("progress", "step_index", 128),
        ("progress", "phase", None),
        ("progress", "status", "x" * 65),
        ("progress", "last_observation", "x" * 513),
        ("progress", "unexpected", None),
        ("diagnostics", "last_progress", None),
        ("reproduction", "requested_replay_seed", 43),
        ("reproduction", "requested_start_delay_frames", 2),
        ("reproduction", "replay_seed_applied", False),
        ("reproduction", "replay_seed_applied", 1),
        ("reproduction", "replay_seed", 43),
        ("reproduction", "start_delay_frames", 4),
        ("request", "replay_seed", 42.0),
        ("request", "start_delay_frames", 3.0),
        ("request", "replay_seed", ...),
        ("request", "start_delay_frames", ...),
        ("reproduction", "replay_seed_applied", ...),
        ("reproduction", "requested_replay_seed", ...),
        ("reproduction", "requested_start_delay_frames", ...),
        ("reproduction", "replay_seed", ...),
        ("reproduction", "start_delay_frames", ...),
        ("process", "finished_unix_ms", ...),
        ("progress", "heartbeat_unix_ms", ...),
        ("diagnostics", "process_id", 13),
        ("diagnostics", "process_id", None),
        ("diagnostics", "process_exit_code", 2),
        ("diagnostics", "process_exit_code", 0.0),
        ("diagnostics", "interrupted", True),
        ("diagnostics", "deadline_reached", True),
        ("diagnostics", "heartbeat_observed", False),
        ("diagnostics", "progress_error", "progress unavailable"),
        ("diagnostics", "failure_code", "player_report_invalid"),
        ("diagnostics", "last_progress", {"job_id": "e" * 32}),
        ("diagnostics", "last_progress", {"process_id": 13}),
    ],
)
def test_configuration_diff_reconciles_saved_player_receipts(tmp_path, document, field, value):
    snapshot = seal(texture())
    source = tmp_path / "observation.json"
    source.write_text(json.dumps(snapshot), encoding="utf-8")
    before, after = run(tmp_path, snapshot, "c" * 32, 55), run(tmp_path, snapshot, "d" * 32, 78)
    for directory in (before, after):
        request_path = directory / "request.json"
        request = json.loads(request_path.read_bytes())
        request.update(
            schema_version=2,
            scenario_name="menu",
            source_revision="revA",
            repeat_count=1,
            timeout_seconds=30,
            replay_seed=42,
            start_delay_frames=3,
        )
        request_path.write_text(json.dumps(request))
        reproduction = json.loads((directory / "run.json").read_bytes())["reproduction"]
        for name, fields in (
            (
                "run",
                {
                    "exit_code": 0,
                    "player_schema_version": 2,
                    "scenario": {"name": "menu"},
                    "timeout_seconds": 30,
                    "reproduction": {
                        **reproduction,
                        "source_revision": "revA",
                        "requested_replay_seed": 42,
                        "requested_start_delay_frames": 3,
                        "replay_seed_applied": True,
                        "replay_seed": 42,
                        "start_delay_frames": 3,
                    },
                    "started_unix_ms": 1,
                    "finished_unix_ms": 3,
                    "runner_resources_released": True,
                    "repeat_count": 1,
                    "iteration_results_version": 1,
                    "iteration_results": [
                        {
                            "iteration": 1,
                            "status": "passed",
                            "started_unix_ms": 1,
                            "finished_unix_ms": 2,
                        }
                    ],
                },
            ),
            (
                "process",
                {
                    "schema_version": 1,
                    "process_id": 12,
                    "started_unix_ms": 1,
                    "finished_unix_ms": 3,
                    "request_sha256": hashlib.sha256(request_path.read_bytes()).hexdigest(),
                },
            ),
            (
                "diagnostics",
                {
                    "schema_version": 1,
                    "process_id": 12,
                    "process_exit_code": 0,
                    "deadline_reached": False,
                    "heartbeat_observed": True,
                    "last_progress": {
                        **{k: v for k, v in reproduction.items() if k != "environment"},
                        "schema_version": 1,
                        "process_id": 12,
                        "sequence": 2,
                        "main_loop_sequence": 2,
                        "heartbeat_unix_ms": 1,
                        "elapsed_ms": 10,
                        "phase": "running",
                        "iteration": 1,
                        "stage": "main",
                        "step_index": 0,
                        "status": "running",
                        "last_observation": None,
                    },
                },
            ),
        ):
            path = directory / f"{name}.json"
            path.write_text(json.dumps({**json.loads(path.read_bytes()), **fields}))
    args = [str(source), str(source), "--baseline-run", str(before), "--candidate-run", str(after)]
    runner = CliRunner()
    clean = runner.invoke(configuration_diff, args)
    assert clean.exit_code == 0, clean.output
    assert json.loads(clean.output)["player_observation"]["state"] == "changed"
    nested = {"reproduction": ("run", "reproduction"), "progress": ("diagnostics", "last_progress")}
    filename, key = nested.get(document, (document, None))
    path = after / f"{filename}.json"
    saved = json.loads(path.read_bytes())
    target = saved[key] if key else saved
    if value is ...:
        del target[field]
    else:
        target[field] = value
    path.write_text(json.dumps(saved))
    if document == "request":
        process = after / "process.json"
        receipt = json.loads(process.read_bytes())
        receipt["request_sha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
        process.write_text(json.dumps(receipt))
    assert runner.invoke(configuration_diff, args).exit_code == 1
    (after / "player.log").unlink()  # Reject the receipts before trying to read the pixel.
    rejected = runner.invoke(configuration_diff, args)
    assert rejected.exit_code == 1 and "does_not_match" in rejected.output
    assert "player_observation" not in rejected.output


def test_versioned_pixel_receipts_require_complete_lifecycle_evidence(tmp_path):
    snapshot = seal(texture())
    observation = load_observation(snapshot)
    before, after = run(tmp_path, snapshot, "c" * 32, 55), run(tmp_path, snapshot, "d" * 32, 78)
    path = after / "run.json"
    path.write_text(json.dumps({**json.loads(path.read_bytes()), "player_schema_version": 2}))
    with pytest.raises(ValueError, match="does_not_match"):
        compare(observation, observation, before, after)


def test_closed_selection_and_cli_rejects_changed_native_evidence(tmp_path):
    assert parse_verification_options(
        "observe_assembly", {"path": "Assets/A.asmdef", "source": "Assets/A.cs"}
    ).source.endswith(".cs")
    with pytest.raises(ValueError):
        parse_verification_options(
            "observe_texture", {"path": "Assets/T.png.meta", "platform": "Standalone"}
        )
    before = seal(texture())
    first, second = tmp_path / "first.json", tmp_path / "second.json"
    first.write_text(json.dumps({"success": True, "data": before}), encoding="utf-8")
    second.write_text(json.dumps(before), encoding="utf-8")
    runner = CliRunner()
    assert runner.invoke(configuration_diff, [str(first), str(second)]).exit_code == 0
    before["importer"]["sRGBTexture"] = False
    second.write_text(json.dumps(before), encoding="utf-8")
    rejected = runner.invoke(configuration_diff, [str(first), str(second)])
    assert rejected.exit_code != 0 and "digest_mismatch" in rejected.output
