"""CLI waiters keep observing one job while the Editor cannot answer.

A domain reload leaves a gap in which a status read is refused before dispatch or loses its
reply. The suite waiter cancelled a healthy suite on such a read, and the play and test waiters
reported a failure. A start whose reply was lost was reported as rejected.
"""

import json
import time
from types import SimpleNamespace

import httpx
import pytest
from click.testing import CliRunner

from cli.commands import editor
from cli.main import cli
from cli.utils import connection, play_scenario_suite
from models.connection_diagnosis import no_unity_instances_response
from transport.command_budget import command_outcome_unknown
from transport.local_project_context import LocalProjectContext
from transport.plugin_hub import PluginHub

SUITE_ID = "a" * 32
INSTANCE = "Selected@owned"


def lost(command):
    return command_outcome_unknown(command, "Plugin disconnected", cause="disconnected")


def refusal(error, **data):
    return {"success": False, "error": error, "data": {"dispatch": "not_dispatched", **data}}


# Replies that say nothing about the job: the request never reached the Editor.
NOT_DISPATCHED = {
    "no Editor connected": (503, no_unity_instances_response()),
    "disconnected before dispatch": (
        503,
        {
            **refusal("Plugin disconnected before dispatch", reason="command_not_dispatched"),
            "hint": "retry",
        },
    ),
    "selected Editor absent": (
        404,
        refusal(f"Unity instance '{INSTANCE}' not found", available_instances=["Other@peer"]),
    ),
    "two sessions during reconnect": (
        409,
        refusal("Multiple Unity instances match", available_instances=[INSTANCE, INSTANCE]),
    ),
    "project target absent": LocalProjectContext().refuse("project_context_target_unavailable"),
}
# The server asks for the request again without saying whether it was dispatched.
ASKED_AGAIN = dict(PluginHub._command_capacity_response())
# Replies that are an answer: another project, another Editor process, or the job itself.
FINAL = {
    "native failure": {"success": False, "error": "Job state is unavailable"},
    "another project": LocalProjectContext().refuse("project_context_mismatch"),
    "another Editor process": {"success": False, "error": "editor_generation_mismatch"},
}


def gaps(command, **more):
    return named({**NOT_DISPATCHED, "reply lost": lost(command), **more})


def named(replies):
    return [pytest.param(reply, id=name) for name, reply in replies.items()]


# The suite and play waiters also read on after a retry hint and a client timeout.
MORE_GAPS = {"asked again": ASKED_AGAIN, "client timeout": httpx.ReadTimeout("gap")}


@pytest.fixture
def wire(monkeypatch):
    calls, replies = [], []
    client_type = httpx.AsyncClient

    def respond(request):
        call = json.loads(request.content)
        calls.append(call)
        if not replies:
            pytest.fail(f"Unexpected request after {actions(calls[:-1])}: {actions(calls[-1:])}")
        reply = replies.pop(0)
        if callable(reply):
            reply = reply(call)
        if isinstance(reply, BaseException):
            raise reply
        status, body = reply if isinstance(reply, tuple) else (200, reply)
        return httpx.Response(status, json=body)

    monkeypatch.setattr(connection, "read_local_auth_token", lambda host, port: "fixture")
    monkeypatch.setattr(
        connection.httpx,
        "AsyncClient",
        lambda **_options: client_type(transport=httpx.MockTransport(respond), trust_env=False),
    )
    monkeypatch.setattr(play_scenario_suite, "sleep", lambda seconds: None)
    monkeypatch.setattr(
        editor, "time", SimpleNamespace(monotonic=time.monotonic, sleep=lambda seconds: None)
    )
    monkeypatch.setattr("cli.utils.source_freshness.monotonic", lambda: editor.time.monotonic())
    return calls, replies


def invoke(*arguments):
    return CliRunner().invoke(
        cli, ["--no-project-context", "--format", "json", "--instance", INSTANCE, *arguments]
    )


def actions(calls):
    return [call["params"].get("action", call["type"]) for call in calls]


IDENTITY = {
    "suite": {"name": "smoke"},
    "repeat_count": 1,
    "timeout_seconds": 300,
    "source_revision": None,
}


def receipt(status, **fields):
    def reply(call):
        return {
            "success": True,
            "data": {
                **IDENTITY,
                **fields,
                "suite_id": call["params"]["suite_id"],
                "status": status,
                "scenarios": [
                    {"name": "menu-start", "status": status, "report": {"status": status}}
                ],
            },
        }

    return reply


def suite_run(output, *extra):
    return invoke("play-scenario", "suite-run", "smoke", "--output-dir", str(output), *extra)


def saved(output):
    return json.loads((output / "suite.json").read_text(encoding="utf-8"))


@pytest.mark.parametrize("gap", gaps("manage_play_scenario", **MORE_GAPS))
def test_suite_run_observes_one_suite_through_unanswered_status_reads(wire, tmp_path, gap):
    calls, replies = wire
    replies.extend([receipt("running"), gap, gap, receipt("succeeded")])

    result = suite_run(tmp_path, "--suite-id", SUITE_ID)

    assert result.exit_code == 0, result.output
    assert actions(calls) == ["suite_run", "suite_status", "suite_status", "suite_status"]
    assert {call["params"]["suite_id"] for call in calls} == {SUITE_ID}
    assert saved(tmp_path)["status"] == "succeeded"
    assert "client_error" not in saved(tmp_path)


@pytest.mark.parametrize("answer", named(FINAL))
def test_suite_run_cancels_once_when_a_status_read_is_answered_with_a_failure(
    wire, tmp_path, answer
):
    calls, replies = wire
    replies.extend([receipt("running"), answer, receipt("cancelled")])

    result = suite_run(tmp_path, "--suite-id", SUITE_ID)

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run", "suite_status", "suite_cancel"]
    assert saved(tmp_path)["status"] == "cancelled"
    assert saved(tmp_path)["client_error"]


@pytest.mark.parametrize(
    "start",
    [
        pytest.param(lost("manage_play_scenario"), id="reply lost"),
        pytest.param(httpx.ReadTimeout("gap"), id="client timeout"),
        httpx.ReadError("gap"),
        httpx.RemoteProtocolError("gap"),
        httpx.WriteTimeout("gap"),
        httpx.WriteError("gap"),
        httpx.DecodingError("gap"),
        (502, {"error": "MOCK_MARKER"}),
    ],
)
def test_suite_run_follows_up_a_start_whose_outcome_is_unknown(wire, tmp_path, start):
    calls, replies = wire
    replies.extend([start, receipt("running"), receipt("succeeded")])

    result = suite_run(tmp_path)

    assert result.exit_code == 0, result.output
    assert actions(calls) == ["suite_run", "suite_status", "suite_status"]
    generated = calls[0]["params"]["suite_id"]
    assert {call["params"]["suite_id"] for call in calls} == {generated}
    assert generated in result.stderr
    assert json.loads(result.stdout)["data"]["status"] == "succeeded"
    assert saved(tmp_path)["suite_id"] == generated


UNSENT = {
    **NOT_DISPATCHED,
    "connect": httpx.ConnectError("gap"),
    "connect timeout": httpx.ConnectTimeout("gap"),
    "pool": httpx.PoolTimeout("gap"),
}


@pytest.mark.parametrize(
    "answer",
    named({**UNSENT, "native refusal": {"success": False, "error": "Suite is not saved"}}),
)
def test_suite_run_sends_no_cancel_when_the_start_did_not_happen(wire, tmp_path, answer):
    calls, replies = wire
    replies.append(answer)

    result = suite_run(tmp_path, "--suite-id", SUITE_ID)

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run"]
    assert not (tmp_path / "suite.json").exists()


@pytest.mark.parametrize("gap", named({**UNSENT, "asked again": ASKED_AGAIN}))
def test_suite_cancel_is_sent_again_when_it_was_not_dispatched(wire, tmp_path, gap):
    calls, replies = wire
    replies.extend([receipt("running"), KeyboardInterrupt(), gap, gap, receipt("cancelled")])

    result = suite_run(tmp_path, "--suite-id", SUITE_ID)

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run", "suite_status", *["suite_cancel"] * 3]
    assert saved(tmp_path)["status"] == "cancelled"
    assert saved(tmp_path)["client_error"] == "Interrupted"


def test_suite_cancel_is_not_sent_again_when_its_reply_was_lost(wire, tmp_path):
    calls, replies = wire
    replies.extend(
        [
            receipt("running"),
            KeyboardInterrupt(),
            lost("manage_play_scenario"),
            receipt("cancelled"),
        ]
    )

    result = suite_run(tmp_path, "--suite-id", SUITE_ID)

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run", "suite_status", "suite_cancel", "suite_status"]
    assert saved(tmp_path)["status"] == "cancelled"
    assert "cancellation receipt unavailable" in saved(tmp_path)["client_error"]


@pytest.mark.parametrize("gap", gaps("manage_play_scenario", **MORE_GAPS))
def test_suite_finalization_is_observed_through_unanswered_status_reads(wire, tmp_path, gap):
    calls, replies = wire
    replies.extend(
        [receipt("running"), KeyboardInterrupt(), receipt("running"), gap, receipt("cancelled")]
    )

    result = suite_run(tmp_path, "--suite-id", SUITE_ID)

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run", "suite_status", "suite_cancel", *["suite_status"] * 2]
    assert saved(tmp_path) | {"scenarios": None} == {
        **IDENTITY,
        "suite_id": SUITE_ID,
        "status": "cancelled",
        "scenarios": None,
        "client_error": "Interrupted",
    }


@pytest.mark.parametrize("gaps", [[], [NOT_DISPATCHED["no Editor connected"]]])
def test_suite_cancel_resend_ends_on_a_second_interruption(wire, tmp_path, gaps):
    calls, replies = wire
    replies.extend([receipt("running"), KeyboardInterrupt(), *gaps, KeyboardInterrupt()])

    result = suite_run(tmp_path, "--suite-id", SUITE_ID)

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run", "suite_status", *["suite_cancel"] * (1 + len(gaps))]
    assert saved(tmp_path)["status"] == "running"
    assert saved(tmp_path)["client_error"] == (
        "Interrupted; cancellation receipt unavailable: Interrupted"
    )


@pytest.fixture
def suite_clock(monkeypatch):
    now = [0.0]
    monkeypatch.setattr("cli.utils.source_freshness.monotonic", lambda: now[0])
    monkeypatch.setattr(play_scenario_suite, "monotonic", lambda: now[0])
    monkeypatch.setattr(
        play_scenario_suite, "sleep", lambda seconds: now.__setitem__(0, now[0] + seconds)
    )


def timed_suite_run(output):
    return suite_run(
        output,
        "--suite-id",
        SUITE_ID,
        "--timeout-seconds",
        "2",
        "--cleanup-wait-seconds",
        "1",
        "--poll-interval-seconds",
        "0.5",
    )


@pytest.mark.parametrize("status", ["running", "succeeded"])
@pytest.mark.parametrize(
    "field,bad",
    [
        ("suite", {"name": "other"}),
        ("repeat_count", 2),
        ("repeat_count", True),
        ("timeout_seconds", 301),
        ("source_revision", "old"),
        ("source_revision", None),
        ("timeout_seconds", None),
    ],
)
def test_suite_recovery_requires_entire_request(wire, tmp_path, status, field, bad):
    from xml.etree import ElementTree

    calls, replies = wire

    def stale(call):
        reply = receipt(status, source_revision="new")(call)
        if bad is None:
            reply["data"].pop(field)
        else:
            reply["data"][field] = bad
        return reply

    replies.extend([httpx.ReadError("MOCK_MARKER"), stale])
    result = suite_run(tmp_path, "--suite-id", SUITE_ID, "--source-revision", "new")
    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run", "suite_status"]
    assert saved(tmp_path)["scenarios"] == []
    assert "identity" in saved(tmp_path)["client_error"]
    assert int(ElementTree.parse(tmp_path / "junit.xml").getroot().attrib["errors"]) > 0


@pytest.mark.parametrize("phase", ["start", "cancel", "resend", "final"])
@pytest.mark.parametrize("transport", ["http", "command"])
def test_suite_reports_do_not_retain_transport_body(wire, tmp_path, suite_clock, phase, transport):
    calls, replies = wire
    bad = (502, {"error": "MOCK_MARKER"})
    if transport == "command":
        bad = command_outcome_unknown("manage_play_scenario", "MOCK_MARKER", cause="disconnected")
    if phase == "start":
        replies.extend([bad] * 4)
    elif phase == "final":
        replies.extend(
            [
                receipt("running", timeout_seconds=2),
                KeyboardInterrupt(),
                receipt("running", timeout_seconds=2),
                bad,
            ]
        )
    else:
        replies.extend([receipt("running", timeout_seconds=2), KeyboardInterrupt()])
        if phase == "resend":
            replies.append(httpx.ConnectTimeout("MOCK_MARKER"))
        replies.extend([bad, receipt("cancelled", timeout_seconds=2)])
    result = timed_suite_run(tmp_path)
    assert result.exit_code == 1, result.output
    assert (
        actions(calls).count("suite_cancel")
        == {"start": 0, "cancel": 1, "resend": 2, "final": 1}[phase]
    )
    assert ("502" if transport == "http" else "outcome unknown") in saved(tmp_path)["client_error"]
    assert saved(tmp_path)["suite_id"] == SUITE_ID
    assert "MOCK_MARKER" not in result.output
    for name in ("suite.json", "junit.xml"):
        assert b"MOCK_MARKER" not in (tmp_path / name).read_bytes()


@pytest.mark.parametrize("lost_start", [False, True])
@pytest.mark.parametrize("follow_up", ["matches", "mismatch", "interrupt"])
def test_first_interrupt_without_receipt_checks_identity_within_cleanup(
    wire, tmp_path, suite_clock, lost_start, follow_up
):
    calls, replies = wire
    if lost_start:
        replies.append(httpx.ReadError("gap"))
    replies.append(KeyboardInterrupt())
    if follow_up == "matches":
        replies.extend(
            [receipt("running", timeout_seconds=2), receipt("cancelled", timeout_seconds=2)]
        )
    elif follow_up == "mismatch":
        replies.append(receipt("running", timeout_seconds=1))
    else:
        replies.append(KeyboardInterrupt())
    result = timed_suite_run(tmp_path)
    assert result.exit_code == 1
    expected = ["suite_run"] + ["suite_status"] * (1 + int(lost_start))
    if follow_up == "matches":
        expected.append("suite_cancel")
    assert actions(calls) == expected
    assert saved(tmp_path)["status"] == ("cancelled" if follow_up == "matches" else "unknown")


def test_suite_status_uses_fractional_time_left_before_both_deadlines(
    monkeypatch, tmp_path, suite_clock
):
    from cli.commands import play_scenario

    requests = []

    def send(command, params, config, *, deadline):
        assert command == "manage_play_scenario" and params["suite_id"] == SUITE_ID
        requests.append((params["action"], deadline - play_scenario_suite.monotonic()))
        return receipt("running", timeout_seconds=2)({"params": params})

    monkeypatch.setattr(play_scenario, "run_command", send)
    result = timed_suite_run(tmp_path)
    assert result.exit_code == 1, result.output
    assert requests == [
        ("suite_run", 2),
        ("suite_status", 1.5),
        ("suite_status", 1),
        ("suite_status", 0.5),
        ("suite_cancel", 1),
        ("suite_status", 0.5),
    ]
    assert saved(tmp_path)["suite_id"] == SUITE_ID
    assert "finalization was not observed" in saved(tmp_path)["client_error"]


def test_suite_run_cancels_once_at_its_deadline_when_no_read_was_answered(
    wire, tmp_path, suite_clock
):
    calls, replies = wire
    gap = NOT_DISPATCHED["no Editor connected"]
    replies.extend(
        [
            receipt("running", timeout_seconds=2),
            gap,
            gap,
            gap,
            receipt("cancelled", timeout_seconds=2),
        ]
    )

    result = timed_suite_run(tmp_path)

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run", *["suite_status"] * 3, "suite_cancel"]
    assert saved(tmp_path)["client_error"] == "Client suite execution deadline exceeded"


def test_suite_run_names_the_refusal_when_its_cancel_was_never_dispatched(
    wire, tmp_path, suite_clock
):
    calls, replies = wire
    status, refusal_body = NOT_DISPATCHED["no Editor connected"]
    replies.extend([receipt("running", timeout_seconds=2), *[(status, refusal_body)] * 5])

    result = timed_suite_run(tmp_path)

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["suite_run", *["suite_status"] * 3, *["suite_cancel"] * 2]
    assert saved(tmp_path)["status"] == "running"
    assert saved(tmp_path)["client_error"] == (
        "Client suite execution deadline exceeded; cancellation was not dispatched within "
        "cleanup grace: " + refusal_body["error"]
    )


@pytest.mark.parametrize("value", ["5", "300"])
def test_explicit_play_timeout_requires_wait_before_dispatch(wire, value):
    calls, _ = wire
    result = invoke("editor", "play", "--timeout-seconds", value)
    assert result.exit_code == 2, result.output
    assert "--wait-until" in result.output
    assert not calls


def play_wait():
    return invoke("editor", "play", "--wait-until", "first_frame")


def play_job(status):
    def reply(call):
        return {"success": True, "data": {"job_id": call["params"]["job_id"], "status": status}}

    return reply


@pytest.mark.parametrize("gap", gaps("manage_editor", **MORE_GAPS))
def test_play_wait_reads_its_job_again_after_unanswered_reads(wire, gap):
    calls, replies = wire
    replies.extend([play_job("running"), gap, gap, play_job("succeeded")])

    result = play_wait()

    assert result.exit_code == 0, result.output
    assert actions(calls) == ["play", *["get_play_mode_job"] * 3]
    assert len({call["params"]["job_id"] for call in calls}) == 1


def test_play_wait_recovers_by_id_when_the_start_reply_was_lost(wire):
    calls, replies = wire
    replies.extend([lost("manage_editor"), play_job("succeeded")])

    result = play_wait()

    assert result.exit_code == 0, result.output
    assert actions(calls) == ["play", "get_play_mode_job"]
    assert calls[1]["params"]["job_id"] == calls[0]["params"]["job_id"]


@pytest.mark.parametrize("answer", named({**NOT_DISPATCHED, "asked again": ASKED_AGAIN}))
def test_play_wait_ends_when_its_start_was_not_dispatched(wire, answer):
    calls, replies = wire
    replies.append(answer)

    result = play_wait()

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["play"]


@pytest.mark.parametrize("answer", named(FINAL))
def test_play_wait_ends_at_once_when_a_read_is_answered_with_a_failure(wire, answer):
    calls, replies = wire
    replies.extend([play_job("running"), answer])

    result = play_wait()

    assert result.exit_code == 1, result.output
    assert actions(calls) == ["play", "get_play_mode_job"]


def test_play_wait_reports_the_refusal_when_no_read_was_answered(wire, monkeypatch):
    calls, replies = wire
    now = [0.0]
    monkeypatch.setattr(
        editor,
        "time",
        SimpleNamespace(
            monotonic=lambda: now[0], sleep=lambda seconds: now.__setitem__(0, now[0] + 1.0)
        ),
    )
    status, refusal_body = NOT_DISPATCHED["no Editor connected"]
    replies.extend([play_job("running"), *[(status, refusal_body)] * 2])

    result = invoke("editor", "play", "--wait-until", "first_frame", "--timeout-seconds", "3")

    assert result.exit_code == 1, result.output
    document = json.loads(result.stdout)
    assert document["error"] == "play_readiness_timeout"
    assert document["data"]["last_response"] == refusal_body
    assert actions(calls) == ["play", *["get_play_mode_job"] * 2]


def job_status(status):
    return {"success": True, "data": {"job_id": "job-1", "status": status}}


def started_test_job(monkeypatch):
    send = editor.run_command

    def run(command, params, config, **options):
        if command == "run_tests":
            return job_status("running")
        return send(command, params, config, **options)

    monkeypatch.setattr(editor, "run_command", run)


TEST_WAITS = [
    pytest.param(("editor", "poll-test", "job-1", "--wait", "30"), id="poll-test"),
    pytest.param(("editor", "tests", "--wait", "30"), id="tests"),
]


@pytest.mark.parametrize("command", TEST_WAITS)
@pytest.mark.parametrize("gap", gaps("get_test_job", capacity=ASKED_AGAIN))
def test_test_wait_reads_its_job_again_after_unanswered_reads(wire, monkeypatch, command, gap):
    calls, replies = wire
    started_test_job(monkeypatch)
    replies.extend([job_status("running"), gap, gap, job_status("succeeded")])

    result = invoke(*command)

    assert result.exit_code == 0, result.output
    assert [(call["type"], call["params"]["job_id"]) for call in calls] == [
        ("get_test_job", "job-1")
    ] * 4
    assert json.loads(result.stdout)["data"]["status"] == "succeeded"


@pytest.mark.parametrize("command", TEST_WAITS)
@pytest.mark.parametrize(
    "answer",
    named(
        {
            **FINAL,
            "reply lost to an ended permission": command_outcome_unknown(
                "get_test_job", "Remote operation permission ended", cause="permission_ended"
            ),
        }
    ),
)
def test_test_wait_ends_at_once_when_a_read_is_answered_with_a_failure(
    wire, monkeypatch, command, answer
):
    calls, replies = wire
    started_test_job(monkeypatch)
    replies.extend([job_status("running"), answer])

    result = invoke(*command)

    assert result.exit_code == 1, result.output
    assert len(calls) == 2


def test_test_wait_reports_its_own_timeout_when_no_read_was_answered(wire, monkeypatch):
    calls, replies = wire
    now = [0.0]
    monkeypatch.setattr(
        editor,
        "time",
        SimpleNamespace(
            monotonic=lambda: now[0], sleep=lambda seconds: now.__setitem__(0, now[0] + seconds)
        ),
    )
    status, refusal_body = NOT_DISPATCHED["no Editor connected"]
    replies.extend([job_status("running"), *[(status, refusal_body)] * 2])

    result = invoke("editor", "poll-test", "job-1", "--wait", "5")

    assert result.exit_code == 124, result.output
    document = json.loads(result.stdout)
    assert document["code"] == "test_wait_timeout"
    assert document["data"] == {"job_id": "job-1", "status": "running"}
    assert document["last_read_error"] == refusal_body["error"]
    assert len(calls) == 3


def test_test_wait_timeout_names_no_refusal_after_an_answered_read(wire, monkeypatch):
    calls, replies = wire
    now = [0.0]
    monkeypatch.setattr(
        editor,
        "time",
        SimpleNamespace(
            monotonic=lambda: now[0], sleep=lambda seconds: now.__setitem__(0, now[0] + seconds)
        ),
    )
    gap = NOT_DISPATCHED["no Editor connected"]
    replies.extend([gap, job_status("running"), job_status("running")])

    result = invoke("editor", "poll-test", "job-1", "--wait", "5")

    assert result.exit_code == 124, result.output
    assert "last_read_error" not in json.loads(result.stdout)
    assert len(calls) == 3


@pytest.mark.parametrize("at", [4.99, 5, 5.1])
@pytest.mark.parametrize("initial", [True, False])
def test_late_terminal_suite_preserves_native_outcome_without_cancelling(
    wire, tmp_path, suite_clock, at, initial
):
    from xml.etree import ElementTree

    calls, replies = wire

    def terminal(call):
        play_scenario_suite.sleep(at - play_scenario_suite.monotonic())
        return receipt("succeeded", timeout_seconds=5)(call)

    if not initial:
        replies.append(receipt("running", timeout_seconds=5))
    replies.append(terminal)
    result = suite_run(tmp_path, "--suite-id", SUITE_ID, "--timeout-seconds", "5")
    assert actions(calls) == (["suite_run"] if initial else ["suite_run", "suite_status"])
    report = saved(tmp_path)
    assert report == json.loads(result.stdout)["data"]
    assert report["scenarios"][0]["status"] == "succeeded"
    junit = ElementTree.parse(tmp_path / "junit.xml")
    assert bool(junit.findall(".//error") or junit.findall(".//failure")) is (at >= 5)
    if at >= 5:
        assert result.exit_code == 1 and report["status"] == "failed"
        assert report["native_status"] == "succeeded" and "deadline" in report["client_error"]
    else:
        assert result.exit_code == 0 and report["status"] == "succeeded"
