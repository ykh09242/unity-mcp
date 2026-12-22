"""Runner ownership/exit regressions; fake process handles, never a real Editor."""

from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from tools import unity_editor_transport_qa as qa


class OwnedFakeProcess:
    pid = 987654321

    def __init__(self, outcomes):
        self.outcomes = iter(outcomes)
        self.returncode = None
        self.terminated = 0
        self.killed = 0

    def wait(self, timeout):
        result = next(self.outcomes)
        if isinstance(result, BaseException):
            raise result
        self.returncode = result
        return result

    def poll(self):
        return self.returncode

    def terminate(self):
        self.terminated += 1

    def kill(self):
        self.killed += 1


class UnityEditorTransportRunnerTests(unittest.TestCase):
    def setUp(self):
        parent = (
            qa.ROOT / "reports/CS-20261006-mcp-usability/phase7/editor-qa/runner-unit"
        ).resolve()
        self.assertTrue(parent.is_relative_to(qa.ROOT.resolve()))
        parent.mkdir(parents=True, exist_ok=True)
        self.temporary = tempfile.TemporaryDirectory(prefix="held-process-", dir=parent)
        self.output = Path(self.temporary.name).resolve()
        self.project = self.output / "snapshot/isolated/project"
        self.project.mkdir(parents=True)
        self.xml = None
        self.source = self.output / "snapshot/input.cs"
        self.source.write_text("class Input {}")
        self.editor = self.output / "fake-editor.exe"
        self.editor.write_bytes(b"")
        (self.output / "source.json").write_text(json.dumps({"ref": "a" * 40}))
        self.prep = {"projectAbsolute": str(self.project), "unityVersion": "6000.0.69f1"}
        self.prep["inputs"] = qa.capture_inputs(self.output, self.prep, self.editor)
        (self.output / "preparation.json").write_text(json.dumps(self.prep))
        self.groups = self.output / "selection.json"
        self.groups.write_text(
            json.dumps(
                {
                    "schema_version": 1,
                    "groups": {
                        "owned": {
                            "methods": ["OwnedFixture.Criterion"],
                            "disruptive": False,
                            "platform_exclusions": {},
                        }
                    },
                }
            )
        )
        self.args = SimpleNamespace(
            output=str(self.output),
            editor=self.editor,
            isolation_verified=True,
            label="fake",
            filter=None,
            groups_manifest=self.groups,
            group=["owned"],
            timeout=1,
            stdio_command_timeout_ms=None,
        )

    def tearDown(self):
        self.temporary.cleanup()

    def passed_xml(self):
        self.xml = (
            '<test-run result="Passed" total="1" passed="1" failed="0" skipped="0" inconclusive="0">'
            '<test-case fullname="OwnedFixture.Criterion" result="Passed"/></test-run>'
        )

    def spawn(self, process):
        if self.xml is not None:
            (self.output / "fake-results.xml").write_text(self.xml)
        return process

    def record(self):
        return json.loads((self.output / "fake-launch.json").read_text())

    def run_fake(self, process):
        with (
            patch.object(
                qa.subprocess, "Popen", side_effect=lambda *a, **k: self.spawn(process)
            ) as popen,
            redirect_stdout(io.StringIO()),
        ):
            result = qa.launch(self.args)
        self.assertEqual(1, popen.call_count)
        return result

    def test_pass_requires_clean_exit_and_positive_passed_xml(self):
        self.passed_xml()
        process = OwnedFakeProcess([0])
        self.assertEqual(0, self.run_fake(process))
        self.assertEqual("PASS", self.record()["status"])
        self.assertEqual(0, process.terminated)
        self.assertEqual(0, process.killed)

    def test_working_snapshot_carries_registry_integrity_pins(self):
        repository = self.output / "repository"
        for relative in (
            "MCPForUnity",
            "TestProjects/UnityMCPTests/Assets/Tests",
            "TestProjects/UnityMCPTests/Assets/Scripts",
            "TestProjects/UnityMCPTests/ProjectSettings",
            "tools",
        ):
            (repository / relative).mkdir(parents=True)
        for name in ("unity_ci_packages.py", "unity-ci-packages.json"):
            (repository / "tools" / name).write_text("{}")
        pins = b'{"schema_version":1,"packages":{}}\n'
        (repository / "tools/unity-registry-pins.json").write_bytes(pins)
        exported = self.output / "exported"
        with (
            patch.object(qa, "ROOT", repository),
            patch.object(qa.subprocess, "check_output", return_value="a" * 40),
        ):
            qa.snapshot_source(SimpleNamespace(ref="HEAD", working_tree=True), exported)
        pin_path = exported / "snapshot/tools/unity-registry-pins.json"
        self.assertTrue(
            pin_path.is_file(), "Package resolution needs its integrity pins in the snapshot"
        )
        self.assertEqual(pins, pin_path.read_bytes())
        receipt = json.loads((exported / "source.json").read_text())
        self.assertIn("tools/unity-registry-pins.json", receipt["fileSha256"])

    def test_graphics_group_launch_omits_null_device_and_records_requirement(self):
        self.args.groups_manifest = qa.ROOT / "tools/unity-native-groups.json"
        self.args.group = ["validation-capabilities"]
        selection = qa.load_selection(self.args.groups_manifest, self.args.group, "win32")
        cases = "".join(
            f'<test-case fullname="{method}" result="Passed"/>' for method in selection["required"]
        )
        self.xml = (
            f'<test-run result="Passed" total="{len(selection["required"])}" '
            f'passed="{len(selection["required"])}" failed="0" skipped="0" inconclusive="0">{cases}</test-run>'
        )
        self.assertEqual(0, self.run_fake(OwnedFakeProcess([0])))
        record = self.record()
        self.assertNotIn("-nographics", record["command"])
        self.assertTrue(record["selection"]["requiresGraphics"])

    def test_ordinary_group_retains_headless_launch(self):
        self.passed_xml()
        self.assertEqual(0, self.run_fake(OwnedFakeProcess([0])))
        self.assertIn("-nographics", self.record()["command"])

    def test_host_source_inventory_excludes_only_its_build_output(self):
        package = self.output / "host-input"
        host = package / "Editor/ScriptDiagnosticsHost~"
        (host / "bin").mkdir(parents=True)
        (host / "Program.cs").write_text("class Host {}")
        (host / "packages.lock.json").write_text("{}")
        (host / "THIRD-PARTY-NOTICES.md").write_text("Pinned dependency notices")
        (host / "bin/ScriptDiagnosticsHost.dll").write_bytes(b"generated")
        (package / "bin").mkdir()
        (package / "bin/authored.txt").write_text("preserve unrelated inventory")
        files = qa.tree_files(package)
        self.assertIn("Editor/ScriptDiagnosticsHost~/Program.cs", files)
        self.assertIn("Editor/ScriptDiagnosticsHost~/packages.lock.json", files)
        self.assertIn("Editor/ScriptDiagnosticsHost~/THIRD-PARTY-NOTICES.md", files)
        self.assertIn("bin/authored.txt", files)
        self.assertNotIn("Editor/ScriptDiagnosticsHost~/bin/ScriptDiagnosticsHost.dll", files)

    def test_launch_uses_execution_filter_and_accepts_original_inventory_assertion(self):
        self.passed_xml()
        self.args.filter = "OwnedFixture.Criterion"
        with (
            patch.object(
                qa.subprocess,
                "Popen",
                side_effect=lambda *a, **k: self.spawn(OwnedFakeProcess([0])),
            ) as popen,
            redirect_stdout(io.StringIO()),
        ):
            self.assertEqual(0, qa.launch(self.args))
        record = self.record()
        selection = record["selection"]
        self.assertEqual(["OwnedFixture.Criterion"], selection["required"])
        self.assertEqual(self.args.filter, selection["filter"])
        self.assertEqual(
            r"\AOwnedFixture\.Criterion(?:\([\s\S]*\))?\z", selection["executionFilter"]
        )
        command = record["command"]
        self.assertEqual(selection["executionFilter"], command[command.index("-testFilter") + 1])
        self.assertEqual(command, popen.call_args.args[0])

    def prepare_multi(self, include_runner):
        if include_runner:
            runner = self.project / "Assets/Tests/EditMode/Services/OwnedEditModeRun.cs"
            runner.parent.mkdir(parents=True)
            runner.write_text("class OwnedEditModeRun {}")
            self.prep["inputs"] = qa.capture_inputs(self.output, self.prep, self.editor)
            (self.output / "preparation.json").write_text(json.dumps(self.prep))
        data = json.loads(self.groups.read_text())
        data["groups"]["owned"]["methods"] = ["OwnedFixture.First", "OwnedFixture.FirstLong"]
        self.groups.write_text(json.dumps(data))
        self.xml = (
            '<test-run result="Passed" total="2" passed="2" failed="0" skipped="0" inconclusive="0">'
            '<test-case fullname="OwnedFixture.First(3)" result="Passed"/>'
            '<test-case fullname="OwnedFixture.FirstLong" result="Passed"/></test-run>'
        )

    def test_bulk_selection_uses_test_api_only_when_prepared_and_checks_membership(self):
        self.prepare_multi(True)
        self.assertEqual(0, self.run_fake(OwnedFakeProcess([0])))
        command = self.record()["command"]
        self.assertNotIn("-runTests", command)
        self.assertNotIn("-testFilter", command)
        self.assertIn("-executeMethod", command)
        path = Path(command[command.index("-mcpMethods") + 1])
        self.assertEqual(self.record()["selection"]["required"], path.read_text().splitlines())
        self.assertEqual(qa.digest(path), command[command.index("-mcpMethodsSha256") + 1])

    def test_bulk_inventory_uses_nunit_method_for_named_cases_without_accepting_aliases(self):
        self.prepare_multi(True)
        self.xml = self.xml.replace(
            'fullname="OwnedFixture.First(3)"',
            'fullname="OwnedFixture.Shown" classname="OwnedFixture" methodname="First"',
        )
        self.assertEqual(0, self.run_fake(OwnedFakeProcess([0])))

    def test_invalid_timeout_does_not_claim_the_method_inventory(self):
        self.prepare_multi(True)
        self.args.stdio_command_timeout_ms = 0
        with self.assertRaisesRegex(ValueError, "timeout must be positive"):
            qa._launch(self.args)
        self.assertFalse((self.output / "fake-methods.txt").exists())
        self.args.stdio_command_timeout_ms = 1000
        self.assertEqual(0, self.run_fake(OwnedFakeProcess([0])))

    def test_misleading_display_name_cannot_claim_selected_method(self):
        self.prepare_multi(True)
        self.xml = self.xml.replace(
            'fullname="OwnedFixture.First(3)"',
            'fullname="OwnedFixture.First(3)" classname="OwnedFixture" methodname="Unrelated"',
        )
        self.assertEqual(2, self.run_fake(OwnedFakeProcess([0])))

    def test_historical_snapshots_keep_exact_legacy_filter(self):
        self.prepare_multi(False)
        self.assertEqual(0, self.run_fake(OwnedFakeProcess([0])))
        command = self.record()["command"]
        self.assertIn("-runTests", command)
        self.assertEqual(
            self.record()["selection"]["executionFilter"], command[command.index("-testFilter") + 1]
        )

    def test_unselected_child_cannot_pass_even_with_every_requested_method(self):
        self.prepare_multi(True)
        self.xml = self.xml.replace('total="2" passed="2"', 'total="3" passed="3"').replace(
            "</test-run>",
            '<test-case fullname="OwnedFixture.FirstLonger" result="Passed"/></test-run>',
        )
        self.assertEqual(2, self.run_fake(OwnedFakeProcess([0])))

    def test_nonzero_exit_cannot_pass_even_with_passed_xml(self):
        self.passed_xml()
        process = OwnedFakeProcess([2])
        self.assertEqual(2, self.run_fake(process))
        self.assertEqual("FAIL", self.record()["status"])

    def test_timeout_remains_blocked_even_if_passed_xml_exists(self):
        self.passed_xml()
        process = OwnedFakeProcess([subprocess.TimeoutExpired("owned", 1), 0])
        self.assertEqual(3, self.run_fake(process))
        record = self.record()
        self.assertEqual("BLOCKED", record["status"])
        self.assertIn("timeout", record["reason"])
        self.assertEqual("Passed", record["nunit"]["result"])
        self.assertEqual(1, process.terminated)
        self.assertEqual(0, process.killed)

    def test_timeout_kills_only_held_process_when_terminate_wait_times_out(self):
        process = OwnedFakeProcess(
            [subprocess.TimeoutExpired("owned", 1), subprocess.TimeoutExpired("owned", 10), -1]
        )
        self.assertEqual(3, self.run_fake(process))
        self.assertEqual(1, process.terminated)
        self.assertEqual(1, process.killed)
        self.assertEqual("kill-after-terminate-timeout", self.record()["ownedProcessCleanup"])

    def test_keyboard_interrupt_cleans_held_process_and_records_blocker(self):
        process = OwnedFakeProcess([KeyboardInterrupt(), 0])
        with self.assertRaises(KeyboardInterrupt):
            self.run_fake(process)
        self.assertEqual(1, process.terminated)
        self.assertEqual("BLOCKED", self.record()["status"])
        self.assertEqual("KeyboardInterrupt", self.record()["exceptionType"])

    def test_unexpected_wait_failure_cleans_held_process_and_records_blocker(self):
        process = OwnedFakeProcess([RuntimeError("fake wait failure"), 0])
        with self.assertRaises(RuntimeError):
            self.run_fake(process)
        self.assertEqual(1, process.terminated)
        self.assertEqual("BLOCKED", self.record()["status"])
        self.assertEqual("RuntimeError", self.record()["exceptionType"])

    def test_invalid_xml_is_blocked_and_does_not_pass_from_exit_alone(self):
        self.xml = "<partial"
        process = OwnedFakeProcess([0])
        self.assertEqual(3, self.run_fake(process))
        self.assertEqual("BLOCKED", self.record()["status"])

    def test_owned_deadline_configuration_changes_child_environment_only(self):
        self.passed_xml()
        self.args.stdio_command_timeout_ms = 1000
        process = OwnedFakeProcess([0])
        with patch.object(
            qa.os,
            "environ",
            {
                **qa.os.environ,
                "UNITY_MCP_ALLOW_BATCH": "do-not-forward",
                "UNITY_MCP_STDIO_COMMAND_TIMEOUT_MS": "9000",
            },
        ):
            with (
                patch.object(
                    qa.subprocess, "Popen", side_effect=lambda *a, **k: self.spawn(process)
                ) as popen,
                redirect_stdout(io.StringIO()),
            ):
                self.assertEqual(0, qa.launch(self.args))
            child = popen.call_args.kwargs["env"]
            self.assertNotIn("UNITY_MCP_ALLOW_BATCH", child)
            self.assertEqual("1000", child["UNITY_MCP_STDIO_COMMAND_TIMEOUT_MS"])
            self.assertEqual("9000", qa.os.environ["UNITY_MCP_STDIO_COMMAND_TIMEOUT_MS"])
            self.assertEqual("do-not-forward", qa.os.environ["UNITY_MCP_ALLOW_BATCH"])
            self.assertEqual(1000, self.record()["stdioCommandTimeoutMs"])

    def test_settings_capture_failure_does_not_launch_editor(self):
        (self.project / "ProjectSettings").mkdir()
        with (
            patch.object(qa, "tree_files", side_effect=OSError("settings unavailable")),
            patch.object(qa.subprocess, "Popen", return_value=OwnedFakeProcess([0])) as popen,
        ):
            with self.assertRaises(OSError):
                qa.launch(self.args)
        self.assertEqual(0, popen.call_count)

    def test_partial_method_selection_cannot_pass(self):
        self.passed_xml()
        data = json.loads(self.groups.read_text())
        data["groups"]["owned"]["methods"].append("OwnedFixture.Missing")
        self.groups.write_text(json.dumps(data))
        self.assertEqual(2, self.run_fake(OwnedFakeProcess([0])))
        self.assertEqual("FAIL", self.record()["status"])

    def test_stale_xml_is_rejected_before_starting_editor(self):
        (self.output / "fake-results.xml").write_text("old evidence")
        with patch.object(qa.subprocess, "Popen") as popen:
            with self.assertRaises(ValueError):
                qa.launch(self.args)
        popen.assert_not_called()

    def test_changed_source_is_rejected_before_starting_editor(self):
        self.source.write_text("class Changed {}")
        with patch.object(qa.subprocess, "Popen") as popen:
            with self.assertRaises(ValueError):
                qa.launch(self.args)
        popen.assert_not_called()

    def test_source_changed_during_run_cannot_be_pass(self):
        self.passed_xml()
        process = OwnedFakeProcess([0])
        original = process.wait

        def mutate(timeout):
            self.source.write_text("class ChangedDuringRun {}")
            return original(timeout)

        process.wait = mutate
        self.assertEqual(3, self.run_fake(process))
        self.assertEqual("BLOCKED", self.record()["status"])

    def test_partial_filter_is_rejected_before_starting_editor(self):
        self.args.filter = "OwnedFixture"
        with patch.object(qa.subprocess, "Popen") as popen:
            with self.assertRaises(ValueError):
                qa.launch(self.args)
        popen.assert_not_called()

    def test_owned_integration_opt_in_changes_child_environment_only(self):
        self.passed_xml()
        process = OwnedFakeProcess([0])
        with patch.object(
            qa.os, "environ", {**qa.os.environ, "UNITY_MCP_OWNED_TRANSPORT_TESTS": "disabled"}
        ):
            with (
                patch.object(
                    qa.subprocess, "Popen", side_effect=lambda *a, **k: self.spawn(process)
                ) as popen,
                redirect_stdout(io.StringIO()),
            ):
                self.assertEqual(0, qa.launch(self.args))
            self.assertEqual("1", popen.call_args.kwargs["env"]["UNITY_MCP_OWNED_TRANSPORT_TESTS"])
            self.assertEqual("disabled", qa.os.environ["UNITY_MCP_OWNED_TRANSPORT_TESTS"])
            self.assertTrue(self.record()["ownedTransportTests"])


if __name__ == "__main__":
    unittest.main()
