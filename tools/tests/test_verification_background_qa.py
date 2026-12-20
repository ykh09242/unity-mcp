"""A report cannot certify native profile acceptance with skipped or invented work."""

import copy
import json
from pathlib import Path
from types import SimpleNamespace

import pytest

from tools.verification_background_qa import validate_profiles


def witness():
    profiles = {}
    for name in ("script-check", "editmode-check", "playmode-check"):
        stages = [
            {"name": "freshness", "state": "passed"},
            {"name": "analysis", "state": "passed"},
            {"name": "final_freshness", "state": "passed"},
        ]
        if name != "script-check":
            stages.append(
                {"name": "tests", "state": "passed", "evidence": {"total": 1, "passed": 1}}
            )
        profiles[name] = {"native_settled": True, "stages": stages}
    return {
        "pid": 123,
        "focus_samples": [4, 4],
        "profiles": profiles,
        "host_reload": {"old_process_exited": True, "occupied": 0, "domain_changed": True},
    }


def test_complete_native_profile_witness():
    assert validate_profiles(witness()) == []


def test_missing_test_stage_or_failed_analysis_never_passes():
    value = witness()
    value["profiles"]["playmode-check"]["stages"] = []
    assert validate_profiles(value)
    value = witness()
    value["profiles"]["script-check"]["stages"][1]["state"] = "incomplete"
    assert validate_profiles(value)


def test_live_host_or_unsettled_native_job_prevents_acceptance():
    value = witness()
    value["host_reload"]["old_process_exited"] = False
    assert validate_profiles(value)
    value = witness()
    value["profiles"]["editmode-check"]["native_settled"] = False
    assert validate_profiles(value)


def test_wrong_profile_set_or_foreground_editor_prevents_acceptance():
    value = witness()
    del value["profiles"]["playmode-check"]
    assert validate_profiles(value)
    value = copy.deepcopy(witness())
    value["focus_samples"] = [123]
    assert validate_profiles(value)


def test_pinned_diagnostics_with_explicit_project_generator_gap_stays_incomplete():
    value = witness()
    report = value["profiles"]["script-check"]
    report["state"] = "incomplete"
    report["stages"][1].update(
        state="incomplete",
        evidence={
            "coverage_gaps": ["project_analyzers_and_generators_not_executed"],
            "providers": {
                "compiler": "5.13.0",
                "Microsoft.CodeAnalysis.CSharp.CodeStyle": "5.13.0",
                "Microsoft.Unity.Analyzers": "1.28.0",
            },
            "source_token": "a" * 64,
            "analysis_id": "b" * 32,
            "active_severity_counts": {"error": 0, "warning": 0, "info": 0},
        },
    )
    assert validate_profiles(value) == []
    report["state"] = "passed"
    assert validate_profiles(value)
    report["state"] = "incomplete"
    report["stages"][1]["evidence"]["coverage_gaps"].append("missing_source")
    assert validate_profiles(value)


@pytest.mark.asyncio
async def test_bridge_retries_only_atomic_publication_with_the_same_request(tmp_path, monkeypatch):
    from tools.verification_background_qa import Bridge
    import tools.source_freshness_background_qa as focus

    original = Path.replace
    attempts = []

    def replace(path, target):
        attempts.append(json.loads(path.read_text(encoding="utf-8")))
        if len(attempts) == 1:
            raise PermissionError("owned reader holds a non-delete-sharing handle")
        result = original(path, target)
        (tmp_path / (attempts[-1]["id"] + ".json")).write_text('{"success":true}', encoding="utf-8")
        return result

    monkeypatch.setattr(Path, "replace", replace)
    monkeypatch.setattr(focus, "foreground_pid", lambda: 42)
    process = SimpleNamespace(poll=lambda: None, decline_script_update=lambda: False)
    record = {"commands": [], "focus_samples": []}
    result = await Bridge(process, tmp_path, record).call("profiles", timeout=1)
    assert result["success"] is True
    assert len(attempts) == 2 and attempts[0] == attempts[1]
    assert len(record["commands"]) == 1


@pytest.mark.asyncio
async def test_bridge_observes_same_reply_after_a_transient_read_lock(tmp_path, monkeypatch):
    from tools.verification_background_qa import Bridge
    import tools.source_freshness_background_qa as focus

    replace_original, read_original = Path.replace, Path.read_text
    reads = []

    def replace(path, target):
        payload = json.loads(read_original(path, encoding="utf-8"))
        result = replace_original(path, target)
        (tmp_path / (payload["id"] + ".json")).write_text('{"success":true}', encoding="utf-8")
        return result

    def read(path, *args, **kwargs):
        reads.append(path)
        if len(reads) == 1:
            raise PermissionError("temporary owned reply handle")
        return read_original(path, *args, **kwargs)

    monkeypatch.setattr(Path, "replace", replace)
    monkeypatch.setattr(Path, "read_text", read)
    monkeypatch.setattr(focus, "foreground_pid", lambda: 42)
    record = {"commands": [], "focus_samples": []}
    process = SimpleNamespace(poll=lambda: None, decline_script_update=lambda: False)
    assert (await Bridge(process, tmp_path, record).call("profiles", timeout=1))["success"]
    assert len(record["commands"]) == 1 and len(reads) == 2 and reads[0] == reads[1]


@pytest.mark.parametrize("samples", [[0, 0], [4, False], [4], [4, 123]])
def test_unknown_or_incomplete_focus_is_not_unfocused(samples):
    record = witness()
    record["focus_samples"] = samples
    assert validate_profiles(record)


@pytest.mark.parametrize(
    "kind,case",
    [
        (kind, case)
        for kind, cases in (
            ("freshness", ("initial", "marker", "foreign")),
            (
                "verification",
                (
                    "initial",
                    "quit",
                    "focus",
                    "inputs",
                    "normal",
                    "late_focus",
                    "rejected",
                    "interrupted",
                    "final",
                ),
            ),
        )
        for case in cases
    ],
)
def test_owned_desktop_cleanup_survives_evidence_failures(tmp_path, monkeypatch, kind, case):
    from contextlib import nullcontext
    import tools.source_freshness_background_qa as focus
    import tools.verification_background_qa as verification
    from tools import native_test_inputs, unity_editor_transport_qa

    verifying = kind == "verification"
    project = tmp_path / "project"
    source = project / "Assets/Scripts/TestAsmdef/SourceFreshnessProbeValue.cs"
    source.parent.mkdir(parents=True)
    original = b"Read() => 1;"
    source.write_bytes(original)
    (tmp_path / "preparation.json").write_text(
        json.dumps({"projectAbsolute": str(project), "inputs": []})
    )
    checks = []

    class Owned:
        pid = 123
        name = "inactive"
        returncode = None
        closed = False

        def poll(self):
            return self.returncode

        def close(self):
            self.closed = True

        def terminate(self):
            self.returncode = 1

        def wait(self, timeout):
            return self.returncode

        def decline_script_update(self):
            return False

    process = Owned()

    def create(command, cwd, env):
        key = "VERIFICATION" if verifying else "FRESHNESS"
        directory = (
            project
            / "Library"
            / ("MCPVerificationQA" if verifying else "MCPFreshnessQA")
            / env["UNITY_MCP_" + key + "_QA_ID"]
        )
        directory.mkdir(parents=True)
        (directory / ("ready.json" if verifying else "state.json")).write_text(
            json.dumps({"pid": 123, "before": {}})
        )
        if case == "foreign":
            source.write_bytes(b"other writer")
        return process

    def verify(*args):
        checks.append(1)
        if len(checks) > 1 and case == "inputs":
            raise ValueError("drift")

    async def exercise(bridge, record, probe_id):
        record.update(witness())

    async def quit(bridge, *args, **kwargs):
        if case == "quit":
            raise OSError("lost quit")
        bridge.record["focus_samples"].append(123 if case == "focus" else 4)
        if case == "interrupted":
            raise RuntimeError("bridge lost")
        if case == "late_focus":

            def last_sample():
                process.returncode = 0
                return 123

            monkeypatch.setattr(focus, "foreground_pid", last_sample)
            process.wait = lambda timeout: last_sample()
        else:
            process.returncode = 0
        return {"success": case != "rejected"}

    monkeypatch.setattr(verification, "exercise", exercise)
    monkeypatch.setattr(verification.Bridge, "call", quit)
    monkeypatch.setattr(native_test_inputs, "operation_lock", lambda *a: nullcontext())
    monkeypatch.setattr(native_test_inputs, "verify_inputs", verify)
    monkeypatch.setattr(unity_editor_transport_qa, "owned_path", lambda p: p)
    monkeypatch.setattr(focus, "DesktopProcess", create)
    monkeypatch.setattr(focus, "foreground_pid", lambda: 4)
    for module in (verification, focus):
        monkeypatch.setattr(module, "sys", SimpleNamespace(platform="win32"))
    write = Path.write_text

    def blocked(path, *a, **kw):
        if case == "final" and path.name.startswith("probe-") and path.exists():
            raise OSError("final report unavailable")
        if (case == "initial" and path.name.startswith("probe-")) or (
            case == "marker" and path.name == "written"
        ):
            raise OSError("report unavailable")
        return write(path, *a, **kw)

    monkeypatch.setattr(Path, "write_text", blocked)
    try:
        status = (
            verification.run(tmp_path, Path("Editor"), "probe")
            if verifying
            else focus.run(tmp_path, Path("Editor"), "probe", 0.15)
        )
    except (OSError, ValueError, RuntimeError):
        assert case in ("initial", "marker", "foreign", "quit", "interrupted", "final")
        status = 1
    assert process.closed and process.returncode is not None
    assert source.read_bytes() == (b"other writer" if case == "foreign" else original)
    assert status == (0 if case == "normal" else 1)


@pytest.mark.asyncio
async def test_bridge_accepts_owned_final_reply_when_editor_already_exited(tmp_path, monkeypatch):
    from tools.verification_background_qa import Bridge

    publish = Path.replace

    def replace(path, target):
        request = json.loads(path.read_text())
        result = publish(path, target)
        (tmp_path / (request["id"] + ".json")).write_text('{"success":true}')
        return result

    monkeypatch.setattr(Path, "replace", replace)
    record = {"commands": [], "focus_samples": []}
    assert await Bridge(SimpleNamespace(poll=lambda: 0), tmp_path, record).call(
        "quit", timeout=1
    ) == {"success": True}
    assert len(record["commands"]) == 1
