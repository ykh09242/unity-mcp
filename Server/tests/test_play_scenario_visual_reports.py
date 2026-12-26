"""Offline analysis preserves failures and rejects ambiguous or unsafe visual evidence."""

import json
from hashlib import sha256
from pathlib import Path
import socket
import subprocess

import click
from click.testing import CliRunner
from PIL import Image
import pytest

from cli.commands.play_scenario_analysis import register_analysis_commands


@pytest.fixture(autouse=True)
def offline_only(monkeypatch):
    def forbidden(*_args, **_kwargs):
        pytest.fail("Offline analysis attempted network or subprocess access")

    monkeypatch.setattr(socket.socket, "connect", forbidden)
    monkeypatch.setattr(subprocess, "Popen", forbidden)
    monkeypatch.setattr(
        "cli.commands.play_scenario_analysis.get_config",
        lambda: type("Config", (), {"format": "json"})(),
    )


@pytest.fixture
def command_group():
    group = click.Group()
    register_analysis_commands(group)
    return group


def write_json(path, content):
    path.write_text(json.dumps(content), encoding="utf-8")
    return path


def report(job_id="run-a", states=("passed",), **changes):
    value = {
        "job_id": job_id,
        "status": "succeeded" if all(state == "passed" for state in states) else "failed",
        "repeat_count": len(states),
        "execution_environment": "editor",
        "reproduction": {
            "definition_hash": "a" * 64,
            "unity_version": "6000.0",
            "package_version": "1.0",
            "environment": {
                "schema_version": 1,
                "operating_system": "Windows 11",
                "platform": "WindowsEditor",
                "architecture": "x64",
                "scripting_backend": "mono",
                "build_mode": "editor",
                "runtime_version": "6.0",
            },
        },
        "iteration_results_version": 1,
        "iteration_results": [
            {
                "iteration": index,
                "status": state,
                "started_unix_ms": None if state == "skipped" else index * 100,
                "finished_unix_ms": index * 100 + 20,
            }
            for index, state in enumerate(states, 1)
        ],
        "steps": [],
    }
    value.update(changes)
    return value


def policy(**changes):
    value = {
        "schema_version": 1,
        "width": 2,
        "height": 2,
        "channel_threshold": {"red": 0, "green": 0, "blue": 0, "alpha": 0},
        "max_changed_pixel_ratio": 0.0,
        "ignored_rectangles": [],
    }
    value.update(changes)
    return value


def png(path, color=(0, 0, 0, 255), size=(2, 2)):
    Image.new("RGBA", size, color).save(path)
    return path


@pytest.mark.parametrize("mode", ["L", "RGB", "P"])
def test_compare_visual_preserves_one_step_in_eight_bit_png(tmp_path, command_group, mode):
    left, right = tmp_path / "left.png", tmp_path / "right.png"
    with Image.new(mode, (2, 2), (16, 16, 16) if mode == "RGB" else 16) as image:
        if mode == "P":
            image.putpalette([value for value in range(256) for _ in range(3)])
        image.save(left)
        image.putpixel((1, 1), (17, 16, 16) if mode == "RGB" else 17)
        image.save(right)
    assert left.read_bytes()[24] == right.read_bytes()[24] == 8
    config = write_json(tmp_path / "policy.json", policy())
    for candidate, changed in ((left, 0), (right, 1)):
        result = CliRunner().invoke(
            command_group, ["compare-visual", str(left), str(candidate), "--policy", str(config)]
        )
        assert result.exit_code == changed, result.output
        comparison = json.loads(result.output)
        assert comparison["status"] == ("exceeded" if changed else "within_budget")
        assert comparison["changed_pixels"] == changed


@pytest.mark.parametrize("color_type,channels", [(0, 1), (2, 3), (4, 2), (6, 4)])
def test_compare_visual_refuses_silent_16_bit_loss(tmp_path, command_group, color_type, channels):
    import struct
    import zlib

    def chunk(kind, data):
        return (
            struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
        )

    def write(name, value):
        path = tmp_path / name
        header = struct.pack(">IIBBBBB", 2, 2, 16, color_type, 0, 0, 0)
        rows = (b"\0" + struct.pack(">H", value) * channels * 2) * 2
        path.write_bytes(
            b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", header)
            + chunk(b"IDAT", zlib.compress(rows))
            + chunk(b"IEND", b"")
        )
        return path

    a, b = write("a.png", 0x1000), write("b.png", 0x10FF)
    config = write_json(tmp_path / "policy.json", policy())
    result = CliRunner().invoke(
        command_group, ["compare-visual", str(a), str(b), "--policy", str(config)]
    )
    assert result.exit_code == 2
    assert json.loads(result.output)["status"] == "not_comparable"
    assert "16-bit" in result.output


def checkpoint_report(image, step_index=0, iteration=1):
    value = report(states=("passed",) * iteration)
    value["steps"] = [
        {
            "stage": "main",
            "step_index": step_index,
            "iteration": iteration,
            "name": "Menu",
            "action": "wait_object",
            "screenshot": {
                "name": "menu",
                "status": "captured",
                "path": image.name,
                "sha256": sha256(image.read_bytes()).hexdigest(),
                "requested_width": 2,
                "requested_height": 2,
                "width": 2,
                "height": 2,
            },
        }
    ]
    return value


@pytest.mark.parametrize(
    "mutation",
    [
        None,
        "16-bit",
        "hash",
        "traversal",
        "unavailable",
        "duplicate",
        "identity",
        "environment",
        "unknown_environment",
        "missing_environment",
        "last_checkpoint",
        "step_past_end",
        "repeat_past_end",
    ],
)
def test_report_pairing_checks_identity_hash_and_containment(command_group, tmp_path, mutation):
    image = png(tmp_path / "capture.png")
    step_index, iteration = (127, 100) if mutation == "last_checkpoint" else (0, 1)
    left = write_json(tmp_path / "left.json", checkpoint_report(image, step_index, iteration))
    candidate = checkpoint_report(image, step_index, iteration)
    capture = candidate["steps"][0]["screenshot"]
    if mutation == "16-bit":
        deep = tmp_path / "candidate.png"
        Image.new("I;16", (2, 2), 4096).save(deep)
        candidate = checkpoint_report(deep)
    elif mutation == "hash":
        capture["sha256"] = "f" * 64
    elif mutation == "traversal":
        capture["path"] = "../capture.png"
    elif mutation == "unavailable":
        capture["status"] = "unavailable"
    elif mutation == "duplicate":
        candidate["steps"].append(candidate["steps"][0])
    elif mutation == "identity":
        candidate["steps"][0]["name"] = "Different"
    elif mutation == "environment":
        candidate["reproduction"]["environment"].update(
            platform="LinuxEditor", operating_system="Linux"
        )
    elif mutation == "unknown_environment":
        candidate["reproduction"]["environment"]["operating_system"] = None
    elif mutation == "missing_environment":
        candidate["reproduction"].pop("environment")
    right = write_json(tmp_path / "right.json", candidate)
    policy_file = write_json(tmp_path / "policy.json", policy())
    result = CliRunner().invoke(
        command_group,
        [
            "compare-visual-reports",
            str(left),
            str(right),
            "--policy",
            str(policy_file),
            "--checkpoint",
            "menu",
            "--stage",
            "main",
            "--step-index",
            "128" if mutation == "step_past_end" else str(step_index),
            "--iteration",
            "101" if mutation == "repeat_past_end" else str(iteration),
        ],
    )
    assert result.exit_code == (0 if mutation in (None, "last_checkpoint") else 2), result.output
    if mutation == "16-bit":
        refusal = json.loads(result.output)
        assert refusal["status"] == "not_comparable" and not refusal["compared"]
        assert "16-bit" in refusal["error"]
    if mutation in ("step_past_end", "repeat_past_end"):
        assert "Invalid value for" in result.output


@pytest.mark.parametrize("key", ["unity_version", "package_version"])
@pytest.mark.parametrize("value", ["unknown", " Unavailable ", "  ", "6000.1"])
def test_cli_requires_known_matching_versions(command_group, tmp_path, key, value):
    image = png(tmp_path / "capture.png")
    ref = checkpoint_report(image)
    ref["reproduction"][key] = value
    left = write_json(tmp_path / "base.json", ref)
    right = write_json(tmp_path / "other.json", ref)
    policy_file = write_json(tmp_path / "policy.json", policy())
    result = CliRunner().invoke(
        command_group,
        [
            "compare-visual-reports",
            str(left),
            str(right),
            "--policy",
            str(policy_file),
            "--checkpoint",
            "menu",
            "--stage",
            "main",
            "--step-index",
            "0",
            "--iteration",
            "1",
        ],
    )
    assert result.exit_code == (0 if value == "6000.1" else 2), result.output


def test_equal_path_spelling_cannot_substitute_the_candidate_report(
    command_group, tmp_path, monkeypatch
):
    from cli.utils import play_scenario_visual_reports as reports

    path = write_json(
        tmp_path / "capture.json", checkpoint_report(png(tmp_path / "capture.png"), 0, 1)
    )
    rules = write_json(tmp_path / "policy.json", policy())
    reads = []
    load = reports.read_json

    def read(source):
        reads.append(source)
        report = load(source)
        if len(reads) == 2:
            report["reproduction"]["definition_hash"] = "b" * 64
        return report

    monkeypatch.setattr(reports, "read_json", read)
    result = CliRunner().invoke(
        command_group,
        [
            "compare-visual-reports",
            str(path),
            str(path),
            "--policy",
            str(rules),
            "--checkpoint",
            "menu",
            "--stage",
            "main",
            "--step-index",
            "0",
            "--iteration",
            "1",
        ],
    )
    assert reads == [path, path]
    assert result.exit_code == 2, result.output
