"""Click waits keep one Editor through replacement, loss and cleanup."""

import ast
import hashlib
import json
from pathlib import Path
from types import SimpleNamespace

import httpx
import pytest
from click.testing import CliRunner

from cli.commands import editor, play_scenario
from cli.main import cli
from cli.utils import connection, play_scenario_suite, source_freshness
from tests.test_cli_wait_gaps import receipt
from transport.local_http_target import addresses_job, select_local_session
from transport.models import SessionDetails, SessionList

A, B = "a" * 16, "b" * 16
JOB = "d" * 32
COMMANDS = {
    "play": ["editor", "play", "--wait-until", "first_frame", "--timeout-seconds", "5"],
    "tests": ["editor", "poll-test", JOB, "--wait", "5"],
    "suite": [
        "play-scenario",
        "suite-run",
        "smoke",
        "--suite-id",
        JOB,
        "--timeout-seconds",
        "5",
        "--cleanup-wait-seconds",
        "2",
        "--output-dir",
        "out",
    ],
    "export": ["editor", "export-test", JOB, "--output", "job.json"],
}


@pytest.fixture
def route(monkeypatch, tmp_path):
    monkeypatch.chdir(tmp_path)
    monkeypatch.delenv("UNITY_MCP_INSTANCE", raising=False)
    state = SimpleNamespace(
        now=0,
        selected=A,
        primary="Same",
        replacement="Same",
        return_after=1,
        delay=0,
        event=None,
        pending_cancel=False,
        rows=[{"project": "Same", "hash": A}],
        selection={"target_ready": True, "selected_hash": A},
        inventory=[],
        inventory_timeouts=[],
        attempts=[],
        dispatched=[],
        output=tmp_path / "job.json",
    )

    def sleep(seconds):
        if state.event == "interrupt":
            state.event = None
            raise KeyboardInterrupt
        state.now += 5 if state.event == "timeout" else seconds
        state.event = None

    def respond(request):
        if request.url.path == "/api/instances":
            state.inventory.append(request.method)
            state.inventory_timeouts.append(request.extensions["timeout"]["read"])
            state.now += state.delay
            if state.event == "replace_before_send":
                state.selected = B
            if state.event == "legacy" and request.method == "POST":
                return httpx.Response(405)
            return httpx.Response(
                200,
                json={
                    **state.selection,
                    "instances": state.rows,
                },
            )
        body = json.loads(request.content)
        command, params = body["type"], body["params"]
        action = params.get("action", command)
        owner = state.selected
        name = state.primary if owner == A else state.replacement
        inventory = SessionList(
            sessions={
                owner: SessionDetails(project=name, hash=owner, unity_version="6", connected_at="")
            }
        )
        selected, _ = select_local_session(
            inventory, body.get("unity_instance"), job_target=addresses_job(command, params)
        )
        state.attempts.append(
            (action, body.get("unity_instance"), request.extensions["timeout"]["read"])
        )
        if selected is None:
            if len(state.attempts) > state.return_after:
                state.selected = A
            return httpx.Response(
                404,
                json={
                    "success": False,
                    "error": "missing",
                    "data": {"dispatch": "not_dispatched"},
                },
            )
        state.dispatched.append((selected, action))
        first = len(state.dispatched) == 1
        if first:
            state.selected = B if state.return_after else owner
            if state.event == "lost":
                raise httpx.ReadError("acknowledgement lost")
        if command == "manage_play_scenario":
            status = (
                "running" if first else ("cancelled" if action == "suite_cancel" else "succeeded")
            )
            if state.pending_cancel and action == "suite_cancel":
                status = "running"
            return httpx.Response(200, json=receipt(status, timeout_seconds=5)(body))
        if command == "export_test_job":
            data = {
                "generation": "same",
                "sha256": hashlib.sha256(b"{}").hexdigest(),
                "total_bytes": 2,
                "content": "{" if first else "}",
                "has_more": first,
                "next_cursor": "next" if first else None,
            }
        else:
            data = {"job_id": params["job_id"], "status": "running" if first else "succeeded"}
        return httpx.Response(200, json={"success": True, "data": data})

    clock = SimpleNamespace(monotonic=lambda: state.now, sleep=sleep)
    monkeypatch.setattr(editor, "time", clock)
    monkeypatch.setattr(source_freshness, "monotonic", clock.monotonic)
    monkeypatch.setattr(play_scenario_suite, "monotonic", clock.monotonic)
    monkeypatch.setattr(play_scenario_suite, "sleep", sleep)
    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda _: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    return state


def invoke(kind, selector="Same", *, output_format="json", timeout=300):
    args = ["--no-project-context", "--format", output_format, "--timeout", str(timeout)]
    if selector:
        args.extend(["--instance", selector])
    return CliRunner().invoke(cli, [*args, *COMMANDS[kind]])


@pytest.mark.parametrize("delay", [0, 4.5, 5, 5.1])
@pytest.mark.parametrize("kind", ["play", "tests", "suite"])
def test_wait_preserves_deadline_on_entry_to_run_command(route, monkeypatch, kind, delay):
    route.return_after = 0

    def paused(*args, **kwargs):
        if not route.attempts:
            route.now += delay
        return connection.run_command(*args, **kwargs)

    monkeypatch.setattr(play_scenario if kind == "suite" else editor, "run_command", paused)
    result = invoke(kind, "Same@" + A)
    if delay < 5:
        assert route.attempts[0][2] == 5 - delay
        assert route.dispatched[0][0] == A
    else:
        assert result.exit_code == (124 if kind == "tests" else 1), result.output
        assert not route.attempts and not route.dispatched
        failure = json.loads(result.stdout)
        if kind == "tests":
            assert failure["code"] == "test_wait_timeout" and failure["data"]["job_id"] == JOB
        else:
            assert failure["data"]["dispatch"] == "not_dispatched"


@pytest.mark.parametrize("kind", ["play", "tests", "suite"])
@pytest.mark.parametrize("at", [4.5, 5, 5.1])
def test_dependent_read_keeps_execution_deadline(route, monkeypatch, kind, at):
    route.return_after = 0

    def paused(*args, **kwargs):
        if len(route.attempts) == 1:
            route.now = at
        return connection.run_command(*args, **kwargs)

    monkeypatch.setattr(play_scenario if kind == "suite" else editor, "run_command", paused)
    result = invoke(kind, "Same@" + A)
    if at < 5:
        assert result.exit_code == 0 and route.attempts[1][2] == 5 - at
    elif kind == "suite":
        assert result.exit_code == 1
        assert route.dispatched == [(A, "suite_run"), (A, "suite_cancel")]
        assert route.attempts[1][2] == 2
    else:
        assert result.exit_code == (124 if kind == "tests" else 1)
        assert len(route.attempts) == 1


@pytest.mark.parametrize("kind", ["play", "tests", "suite"])
@pytest.mark.parametrize("delay", [0.5, 1])
def test_wait_request_cap_starts_before_run_command(route, monkeypatch, kind, delay):
    route.return_after = 0

    def paused(*args, **kwargs):
        if route.now == 0:
            route.now += delay
        return connection.run_command(*args, **kwargs)

    monkeypatch.setattr(play_scenario if kind == "suite" else editor, "run_command", paused)
    result = invoke(kind, "Same@" + A, timeout=1)
    if delay < 1:
        assert route.attempts[0][2] == 1 - delay
    elif kind == "tests":
        # An unsent read can be retried within the longer poll wait.
        assert route.attempts[0][2] == 1 and route.now == 5
        assert result.exit_code == 124
    else:
        assert result.exit_code == 1 and not route.attempts


@pytest.mark.parametrize("action", ["suite_cancel", "suite_status"])
@pytest.mark.parametrize("at", [6.5, 7, 7.1])
def test_suite_cleanup_preserves_its_own_deadline(route, monkeypatch, action, at):
    route.return_after = 0
    route.event = "timeout"
    route.pending_cancel = action == "suite_status"

    def paused(command, params, *args, **kwargs):
        if params["action"] == action:
            route.now = at
        return connection.run_command(command, params, *args, **kwargs)

    monkeypatch.setattr(play_scenario, "run_command", paused)
    result = invoke("suite", "Same@" + A)
    assert result.exit_code == 1, result.output
    expected = [("suite_run", 5)]
    if action == "suite_status":
        expected.append(("suite_cancel", 2))
    if at < 7:
        expected.append((action, 7 - at))
    assert [(name, timeout) for name, _, timeout in route.attempts] == expected
    saved = json.loads(Path("out/suite.json").read_bytes())
    assert saved == json.loads(result.stdout)["data"]
    if at >= 7:
        message = (
            "finalization was not observed"
            if route.pending_cancel
            else "cancellation was not dispatched"
        )
        assert message in saved["client_error"]


@pytest.mark.parametrize("output_format", ["text", "json", "table"])
@pytest.mark.parametrize("delay", [4.99, 5, 5.1])
@pytest.mark.parametrize("reason", [None, "exact_editor_required", "invalid_instance_inventory"])
def test_poll_timeout_preserves_job_across_late_selection_errors(
    route, output_format, delay, reason
):
    route.delay = delay
    if reason == "exact_editor_required":
        route.rows[0]["project"] = "Other"
    elif reason == "invalid_instance_inventory":
        route.rows = []
    result = invoke("tests", output_format=output_format)
    assert route.inventory == ["GET"]
    if reason and delay < 5:
        assert result.exit_code == 1 and not route.attempts
        if output_format == "json":
            assert json.loads(result.stdout)["code"] == reason
        return
    assert result.exit_code == 124, result.output
    assert "test_wait_timeout" in result.stdout and JOB in result.stdout
    assert route.dispatched == ([(A, "get_test_job")] if delay < 5 else [])
    assert len(route.attempts) == len(route.dispatched)
    if reason:
        assert reason in result.stdout
    if output_format == "json":
        error = json.loads(result.stdout)
        assert error["code"] == "test_wait_timeout" and error["data"]["job_id"] == JOB
        assert error.get("selection_error") == reason


@pytest.mark.parametrize("kind", ["play", "suite", "tests"])
@pytest.mark.parametrize("selector", ["Same", "Same@" + A, "Same@" + A.upper(), A])
@pytest.mark.parametrize("return_after", [0, 1, 1000])
def test_wait_never_accepts_a_namesakes_job(route, kind, selector, return_after):
    route.return_after = return_after
    route.replacement = A if selector == A else "Same"
    result = invoke(kind, selector)
    assert all(owner == A for owner, _ in route.dispatched), route.dispatched
    assert len(route.dispatched) == (1 if return_after == 1000 else 2)
    assert (result.exit_code == 0) == (return_after != 1000), (result.output, result.exception)
    assert len(route.inventory) <= 1
    if return_after != 1000:
        assert json.loads(result.stdout)["data"]["status"] == "succeeded"


@pytest.mark.parametrize("event", ["interrupt", "timeout"])
def test_only_the_returning_owner_can_receive_cleanup(route, event):
    route.event = event
    result = invoke("suite")
    assert route.dispatched == [(A, "suite_run"), (A, "suite_cancel")]
    assert result.exit_code == 1, result.output
    assert json.loads(result.stdout)["data"]["status"] == "cancelled"
    assert route.inventory == ["GET"]


@pytest.mark.parametrize("kind", ["play", "suite"])
def test_lost_start_acknowledgement_never_reselects_or_restarts(route, kind):
    route.event = "lost"
    result = invoke(kind)
    assert result.exit_code == 0, (result.output, result.exception)
    assert [owner for owner, _ in route.dispatched] == [A, A]
    assert route.dispatched[0][1] != route.dispatched[1][1]


@pytest.mark.parametrize("kind", ["play", "tests", "suite"])
@pytest.mark.parametrize("delay", [1, 5])
def test_selection_spends_the_wait_budget(route, kind, delay):
    route.delay = delay
    route.return_after = 0
    result = invoke(kind, "Same" if kind == "suite" else None)
    assert route.inventory == (["GET"] if kind == "suite" else ["POST"])
    if delay == 5:
        assert not route.dispatched
        assert result.exit_code != 0 and json.loads(result.stdout)["success"] is False
    else:
        assert result.exit_code == 0, result.output
        assert route.attempts[0][2] == 4


@pytest.mark.parametrize("kind", ["play", "tests", "suite"])
@pytest.mark.parametrize("preparation", [0.5, 1, 1.1])
@pytest.mark.parametrize("phase", ["headers", "encoding"])
def test_wait_handoff_spends_the_time_left_after_selection(
    route, monkeypatch, kind, preparation, phase
):
    route.delay = 4
    route.return_after = 0

    def delay():
        if route.inventory and not route.attempts:
            route.now += preparation

    if phase == "headers":

        def headers(_config):
            delay()
            return {}

        monkeypatch.setattr(connection, "_auth_headers", headers)
    else:
        build = httpx.AsyncClient.build_request

        def encode(*args, **kwargs):
            request = build(*args, **kwargs)
            delay()
            return request

        monkeypatch.setattr(httpx.AsyncClient, "build_request", encode)
    result = invoke(kind)
    if preparation < 1:
        assert route.attempts[0][2] == 1 - preparation
        assert route.dispatched[0][0] == A
    else:
        assert result.exit_code != 0 and not route.attempts, result.output
        assert not route.dispatched


@pytest.mark.parametrize("kind", ["play", "tests"])
def test_old_listing_cannot_prove_a_default(route, kind):
    route.event = "legacy"
    route.selection = {"target_ready": True, "selected_hash": A, "selected_job_hash": A}
    result = invoke(kind, None)
    assert not route.dispatched
    assert route.inventory == ["POST", "GET"]
    assert json.loads(result.stdout)["code"] == "exact_editor_required"


@pytest.mark.parametrize(
    "project,selection,accepted",
    [
        ("Same", {"target_ready": True, "selected_hash": A}, True),
        ("Same", {"target_ready": True}, False),
        ("deadbeef", {"target_ready": True, "selected_hash": A}, False),
        ("deadbeef", {"target_ready": True, "selected_job_hash": None}, False),
        ("deadbeef", {"target_ready": True, "selected_job_hash": A}, True),
        ("Same", {"target_ready": True, "selected_job_hash": "abcd"}, False),
    ],
)
def test_legacy_inventory_requires_unambiguous_selection(route, project, selection, accepted):
    route.rows = [{"project": project, "hash": A}, {"project": "Other", "hash": B}]
    route.selection = selection
    route.return_after = 0
    route.primary = project
    result = invoke("tests", None)
    assert bool(route.dispatched) is accepted, result.output
    assert (result.exit_code == 0) is accepted


@pytest.mark.parametrize("kind", COMMANDS)
@pytest.mark.parametrize("selector", ["Same", A])
def test_selecting_an_owner_does_not_authorize_a_replacement_before_send(route, kind, selector):
    route.event = "replace_before_send"
    route.replacement = A if selector == A else "Same"
    route.return_after = 1000
    result = invoke(kind, selector)
    assert result.exit_code != 0
    assert not route.dispatched
    assert route.inventory == ["GET"]
    assert {address for _, address, _ in route.attempts} == {"Same@" + A}


@pytest.mark.parametrize("kind", ["play", "tests"])
def test_wait_keeps_the_server_default_selected_before_the_first_send(route, kind):
    result = invoke(kind, None)
    assert result.exit_code == 0, result.output
    assert route.inventory == ["POST"]
    assert [owner for owner, _ in route.dispatched] == [A, A]


@pytest.mark.parametrize("kind", ["tests", "play", "suite"])
@pytest.mark.parametrize("present", [False, True])
def test_legacy_hash_never_selects_a_literal_namesake(route, kind, present):
    legacy = "abcdef12"
    route.rows = [{"project": legacy.upper(), "hash": B}]
    if present:
        route.rows.append({"project": "Same", "hash": legacy})
    route.selected = legacy if present else B
    route.replacement = "Same" if present else legacy.upper()
    route.return_after = 0
    result = invoke(kind, legacy.upper())
    if present:
        assert result.exit_code == 0, result.output
        assert route.attempts[0][1] == "Same@" + legacy
        assert [owner for owner, _ in route.dispatched] == [legacy, legacy]
    else:
        assert result.exit_code == 1
        assert not route.attempts


@pytest.mark.parametrize("replace", [False, True])
def test_export_cannot_mix_identical_chunks_from_two_editors(route, replace):
    route.return_after = int(replace)
    result = invoke("export")
    assert route.dispatched == [(A, "export_test_job")] * (1 if replace else 2)
    assert result.exit_code == int(replace), result.output
    if replace:
        assert not list(route.output.parent.iterdir())
    else:
        assert route.output.read_bytes() == b"{}"


def test_cli_wait_loops_and_dependent_callbacks_have_a_selection_contract():
    root = Path(__file__).resolve().parents[1] / "src" / "cli" / "commands"
    callers = set()
    timed = set()
    relative = set()
    for path in root.glob("*.py"):
        tree = ast.parse(path.read_text(encoding="utf-8"))
        for function in (node for node in tree.body if isinstance(node, ast.FunctionDef)):
            for node in ast.walk(function):
                if isinstance(node, ast.While):
                    callers.add((path.stem, function.name, "wait"))
                if isinstance(node, ast.Call):
                    name = getattr(node.func, "id", None) or getattr(node.func, "attr", None)
                    if name == "run_command" and (len(node.args) > 3 or node.keywords):
                        argument = node.args[0]
                        operation = (
                            argument.value
                            if isinstance(argument, ast.Constant)
                            else ast.unparse(argument)
                        )
                        site = (path.stem, function.name, operation)
                        if any(kw.arg == "deadline" for kw in node.keywords):
                            timed.add(site)
                        if len(node.args) > 3 or any(
                            kw.arg in ("timeout", None) for kw in node.keywords
                        ):
                            relative.add(site)
                    if name in ("write_export", "wait_for_suite", "pin_wait_editor"):
                        callers.add((path.stem, function.name, name))
    # Refresh checks the acknowledged Editor process before each readiness observation.
    assert callers == {
        ("editor", "refresh", "wait"),
        ("editor", "play", "wait"),
        ("editor", "play", "pin_wait_editor"),
        ("editor", "_poll_test_job", "wait"),
        ("editor", "_poll_test_job", "pin_wait_editor"),
        ("editor", "export_test", "write_export"),
        ("editor", "export_test", "pin_wait_editor"),
        ("play_scenario", "suite_run", "wait_for_suite"),
        ("play_scenario", "suite_run", "pin_wait_editor"),
    }
    # Blender adds a response grace period to one command. Each wait hands
    # off the original deadline, including the initial refresh.
    assert relative == {("blender", "_run", "blender_bridge")}
    assert timed == {
        ("editor", "refresh", "refresh_unity"),
        ("editor", "play", "manage_editor"),
        ("editor", "_run_test_job_command", "command"),
        ("editor", "_refresh_compilation", "get_compile_job"),
        ("editor", "refresh", "get_editor_state"),
        ("play_scenario", "suite_run", "manage_play_scenario"),
    }


@pytest.mark.parametrize("kind", ["play", "suite", "tests"])
@pytest.mark.parametrize("delay", [4.5, 5, 5.1])
def test_inventory_handoff_spends_headers(route, monkeypatch, kind, delay):
    def headers(_):
        if not route.inventory:
            route.now += delay
        return {}

    monkeypatch.setattr(connection, "_auth_headers", headers)
    route.return_after = 0
    result = invoke(kind)
    assert route.inventory_timeouts == ([5 - delay] if delay < 5 else [])
    if delay >= 5:
        assert not route.attempts and result.exit_code != 0
        if kind == "tests":
            assert result.exit_code == 124
            failure = json.loads(result.stdout)
            assert failure["code"] == "test_wait_timeout" and failure["data"]["job_id"] == JOB


@pytest.mark.parametrize("delay", [2, 5])
def test_legacy_inventory_recalculates_before_get(route, delay):
    route.event = "legacy"
    route.delay = delay
    result = invoke("tests", None)
    assert route.inventory_timeouts == ([5, 5 - delay] if delay < 5 else [5])
    if delay >= 5:
        assert result.exit_code == 124 and not route.attempts
        assert json.loads(result.stdout)["data"]["job_id"] == JOB
