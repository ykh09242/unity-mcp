import importlib
import json
from unittest.mock import Mock

import httpx
from click.testing import CliRunner
import pytest

from cli.utils.config import CLIConfig


@pytest.fixture
def editor_module(monkeypatch):
    module = importlib.import_module("cli.commands.editor")
    monkeypatch.setattr(
        module,
        "get_config",
        lambda: CLIConfig(format="json", unity_instance="Fixture@aaaaaaaaaaaaaaaa"),
    )
    monkeypatch.setattr("cli.utils.connection.get_config", lambda: CLIConfig(format="json"))
    return module


@pytest.mark.parametrize("command", [["tests"], ["poll-test", "job-1"]])
def test_cli_test_job_details_use_unity_parameter_names(editor_module, monkeypatch, command):
    send = Mock(return_value={"success": True, "data": {"job_id": "job-1", "status": "succeeded"}})
    monkeypatch.setattr(editor_module, "run_command", send)

    result = CliRunner().invoke(editor_module.editor, command + ["--details", "--failed-only"])

    assert result.exit_code == 0, result.output
    assert send.call_args.args[1]["includeDetails"] is True
    assert send.call_args.args[1]["includeFailedTests"] is True


def test_cli_test_job_explicit_scene_policy_requires_support(editor_module, monkeypatch):
    send = Mock(return_value={"success": True, "data": {"job_id": "job-1"}})
    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["tests", "--scene-save-policy", "preserve"])
    assert result.exit_code == 0, result.output
    assert send.call_args.args[1]["mode"] == {"name": "EditMode", "scene_save_policy": "preserve"}


def test_cli_single_case_requires_snapshot_before_submission(editor_module, monkeypatch):
    send = Mock(return_value={"success": True, "data": {"job_id": "job-1"}})
    monkeypatch.setattr(editor_module, "run_command", send)
    arguments = ["tests", "--case-id", "id:a"]
    result = CliRunner().invoke(editor_module.editor, arguments)
    assert result.exit_code != 0
    send.assert_not_called()
    result = CliRunner().invoke(editor_module.editor, arguments + ["--snapshot", "b" * 32])
    assert result.exit_code == 0, result.output
    assert send.call_args.args[1]["mode"] == {
        "name": "EditMode",
        "case_id": "id:a",
        "snapshot": "b" * 32,
    }


@pytest.mark.parametrize(
    "field", ["case_id", "caseId", "scene_save_policy", "sceneSavePolicy", "snapshot"]
)
def test_raw_cli_rejects_unguarded_top_level_test_options(field):
    from cli.utils.connection import require_valid_test_selectors
    from cli.utils.input_errors import CLIInputError

    with pytest.raises(CLIInputError, match="fields of mode"):
        require_valid_test_selectors({"mode": "EditMode", field: "value"})


@pytest.mark.parametrize("command", [["tests"], ["poll-test", "job-1"]])
def test_cli_wait_polls_until_job_finishes(editor_module, monkeypatch, command):
    now = [0.0]
    monkeypatch.setattr(
        editor_module,
        "time",
        Mock(
            monotonic=lambda: now[0],
            sleep=lambda delay: now.__setitem__(0, now[0] + delay),
        ),
        raising=False,
    )
    statuses = (
        ["running", "running", "succeeded"] if command == ["tests"] else ["running", "succeeded"]
    )
    send = Mock(
        side_effect=[{"success": True, "data": {"job_id": "job-1", "status": s}} for s in statuses]
    )
    monkeypatch.setattr(editor_module, "run_command", send)

    result = CliRunner().invoke(editor_module.editor, command + ["--wait", "5"])

    assert result.exit_code == 0, result.output
    assert '"status": "succeeded"' in result.output
    assert send.call_count == len(statuses)
    assert all("wait_timeout" not in call.args[1] for call in send.call_args_list)


def test_cli_wait_stops_without_polling_after_deadline(editor_module, monkeypatch):
    now = [0.0]
    sleeps = []

    def sleep(delay):
        sleeps.append(delay)
        now[0] += delay

    monkeypatch.setattr(
        editor_module, "time", Mock(monotonic=lambda: now[0], sleep=sleep), raising=False
    )
    send = Mock(return_value={"success": True, "data": {"job_id": "job-1", "status": "running"}})
    monkeypatch.setattr(editor_module, "run_command", send)

    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "1"])

    assert result.exit_code == 124, result.output
    payload = json.loads(result.output)
    assert payload["success"] is False
    assert payload["code"] == "test_wait_timeout"
    assert payload["data"]["status"] == "running"
    assert sleeps == [1]
    send.assert_called_once()


@pytest.mark.parametrize("prior_observation", [False, True])
@pytest.mark.parametrize("at_deadline", [False, True])
def test_http_read_timeout_uses_cli_deadline(
    editor_module, monkeypatch, prior_observation, at_deadline
):
    from cli.utils import connection

    now = [0.0]
    requests = []
    last_data = {"job_id": "job-1", "status": "running", "progress": {"completed": 2, "total": 3}}

    def respond(request):
        requests.append(json.loads(request.content))
        if prior_observation and len(requests) == 1:
            return httpx.Response(200, json={"success": True, "data": last_data})
        now[0] = 3.0 if at_deadline else 2.5
        raise httpx.ReadTimeout("Synthetic timeout", request=request)

    monkeypatch.setattr(
        editor_module,
        "time",
        Mock(monotonic=lambda: now[0], sleep=lambda delay: now.__setitem__(0, now[0] + delay)),
    )
    monkeypatch.setattr("cli.utils.source_freshness.monotonic", lambda: now[0])
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda config: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "3"])

    assert result.exit_code == (124 if at_deadline else 1), result.output
    payload = json.loads(result.stdout)
    assert payload["code"] == ("test_wait_timeout" if at_deadline else "test_job_transport_error")
    assert payload["data"]["job_id"] == "job-1"
    if at_deadline and prior_observation:
        assert payload["data"] == {"job_id": "job-1", **last_data}
    assert result.stderr == ""
    assert [request["type"] for request in requests] == ["get_test_job"] * (1 + prior_observation)


@pytest.mark.parametrize("command", [["tests"], ["poll-test", "job-1"]])
@pytest.mark.parametrize("finished", [False, True])
def test_cli_wait_outlives_a_shorter_http_read_timeout(
    editor_module, monkeypatch, command, finished
):
    from cli.utils import connection

    now = [0.0]
    reads = []
    running = {"success": True, "data": {"job_id": "job-1", "status": "running"}}
    send = editor_module.run_command
    starts = []

    def run(name, params, config, **kwargs):
        if name == "run_tests":
            starts.append(params)
            return running
        return send(name, params, config, **kwargs)

    def respond(request):
        payload = json.loads(request.content)
        assert payload["type"] == "get_test_job" and payload["params"]["job_id"] == "job-1"
        reads.append(request.extensions["timeout"]["read"])
        if len(reads) == 1:
            return httpx.Response(200, json=running)
        if len(reads) == 3 and finished:
            return httpx.Response(
                200, json={"success": True, "data": {"job_id": "job-1", "status": "succeeded"}}
            )
        now[0] += reads[-1]
        raise httpx.ReadTimeout("Synthetic timeout", request=request)

    monkeypatch.setattr(editor_module, "run_command", run)
    monkeypatch.setattr(
        editor_module,
        "time",
        Mock(monotonic=lambda: now[0], sleep=lambda delay: now.__setitem__(0, now[0] + delay)),
    )
    monkeypatch.setattr("cli.utils.source_freshness.monotonic", lambda: now[0])
    monkeypatch.setattr(connection, "_auth_headers", lambda config: {})
    monkeypatch.setattr(
        connection,
        "_http_client",
        lambda config: httpx.AsyncClient(transport=httpx.MockTransport(respond)),
    )
    result = CliRunner().invoke(editor_module.editor, command + ["--wait", "303"])

    assert result.exit_code == (0 if finished else 124), result.output
    assert len(starts) == int(command == ["tests"])
    assert reads == [300, 300, 1]
    assert now[0] == (302 if finished else 303)
    payload = json.loads(result.stdout)
    assert payload["data"]["job_id"] == "job-1"
    assert payload["data"]["status"] == ("succeeded" if finished else "running")
    if not finished:
        assert payload["code"] == "test_wait_timeout"


@pytest.mark.parametrize("initial_selector", [None, "Fixture"])
@pytest.mark.parametrize("selected", ["Fixture@aaaaaaaaaaaaaaaa", "a" * 16])
def test_cli_wait_keeps_the_editor_that_started_the_job(
    editor_module, monkeypatch, initial_selector, selected
):
    async def unavailable(*args, **kwargs):
        pytest.fail("An acknowledged start must not select a second owner")

    monkeypatch.setattr("cli.utils.connection.list_unity_instances", unavailable)
    config = CLIConfig(format="json", unity_instance=initial_selector)
    monkeypatch.setattr(editor_module, "get_config", lambda: config)
    observed = []

    def send(name, params, config, **kwargs):
        observed.append(config.unity_instance)
        if name == "run_tests":
            return {"success": True, "unity_instance": selected, "data": {"job_id": "job-1"}}
        assert name == "get_test_job" and params["job_id"] == "job-1"
        if config.unity_instance != selected:
            return {"success": False, "error": "ambiguous_unity_instance"}
        return {"success": True, "data": {"job_id": "job-1", "status": "succeeded"}}

    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["tests", "--wait", "5"])

    assert result.exit_code == 0, result.output
    assert observed == [initial_selector, selected]
    assert json.loads(result.output)["data"]["status"] == "succeeded"


def test_cli_wait_returns_unity_errors_immediately(editor_module, monkeypatch):
    send = Mock(return_value={"success": False, "error": "Job not found"})
    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "missing", "--wait", "5"])
    assert "Job not found" in result.output
    send.assert_called_once()


def test_cli_wait_passes_remaining_budget_to_each_request(editor_module, monkeypatch):
    now = [0.0]
    monkeypatch.setattr(
        editor_module,
        "time",
        Mock(
            monotonic=lambda: now[0],
            sleep=lambda delay: now.__setitem__(0, now[0] + delay),
        ),
    )
    send = Mock(
        side_effect=[
            {"success": True, "data": {"job_id": "job-1", "status": "running"}},
            {"success": True, "data": {"job_id": "job-1", "status": "succeeded"}},
        ]
    )
    monkeypatch.setattr(editor_module, "run_command", send)

    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "3"])

    assert result.exit_code == 0, result.output
    assert [call.kwargs["deadline"] for call in send.call_args_list] == [3.0, 3.0]


def test_cli_wait_does_not_accept_a_terminal_result_after_deadline(editor_module, monkeypatch):
    now = [0.0]
    monkeypatch.setattr(
        editor_module,
        "time",
        Mock(
            monotonic=lambda: now[0],
            sleep=lambda delay: now.__setitem__(0, now[0] + delay),
        ),
    )
    responses = iter(["running", "succeeded"])

    def send(*args, **kwargs):
        status = next(responses)
        if status == "succeeded":
            now[0] += 2
        return {"success": True, "data": {"job_id": "job-1", "status": status}}

    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "3"])

    assert result.exit_code == 124, result.output
    payload = json.loads(result.output)
    assert payload["success"] is False
    assert payload["code"] == "test_wait_timeout"
    assert payload["data"]["status"] == "succeeded"


@pytest.mark.parametrize("data", [None, [], {"job_id": "job-1"}])
def test_cli_wait_does_not_poll_malformed_job_status(editor_module, monkeypatch, data):
    send = Mock(return_value={"success": True, "data": data})
    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "3"])
    assert result.exit_code == 1, result.output
    assert json.loads(result.output)["code"] == (
        "invalid_test_job_response"
        if isinstance(data, dict)
        else "job_observation_identity_mismatch"
    )
    send.assert_called_once()


def test_cli_no_wait_keeps_the_default_request_timeout(editor_module, monkeypatch):
    send = Mock(return_value={"success": True, "data": {"job_id": "job-1", "status": "running"}})
    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "0"])
    assert result.exit_code == 0, result.output
    assert send.call_args.kwargs == {}


def test_cli_async_tests_return_job_without_polling(editor_module, monkeypatch):
    send = Mock(return_value={"success": True, "data": {"job_id": "job-1", "status": "running"}})
    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["tests", "--async", "--wait", "3"])
    assert result.exit_code == 0, result.output
    assert json.loads(result.output) == send.return_value
    send.assert_called_once()


def test_cli_async_tests_keep_text_job_guidance(editor_module, monkeypatch):
    monkeypatch.setattr(
        editor_module,
        "get_config",
        lambda: CLIConfig(format="text", unity_instance="Fixture@aaaaaaaaaaaaaaaa"),
    )
    send = Mock(return_value={"success": True, "data": {"job_id": "job-1", "status": "running"}})
    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["tests", "--async", "--wait", "3"])
    assert result.exit_code == 0, result.output
    assert "Test job started: job-1" in result.output
    assert "poll-test job-1" in result.output
    send.assert_called_once()


@pytest.mark.parametrize("command", [["tests"], ["poll-test", "job-1"]])
@pytest.mark.parametrize(
    "status, expected", [("succeeded", 0), ("failed", 1), ("cancelled", 1), ("inconclusive", 1)]
)
@pytest.mark.parametrize("output_format", ["json", "text", "table"])
def test_wait_exit_matches_observed_completion(
    editor_module, monkeypatch, command, status, expected, output_format
):
    # Given an acknowledged job followed by its terminal observation.
    monkeypatch.setattr(
        editor_module,
        "get_config",
        lambda: CLIConfig(format=output_format, unity_instance="Fixture@aaaaaaaaaaaaaaaa"),
    )
    terminal = {"success": True, "data": {"job_id": "job-1", "status": status}}
    replies = ([{"success": True, "data": {"job_id": "job-1"}}] if command == ["tests"] else []) + [
        terminal
    ]
    dispatches = []

    def send(name, params, config, **kwargs):
        dispatches.append(name)
        return replies.pop(0)

    monkeypatch.setattr(editor_module, "run_command", send)
    # When the real CLI waits for completion.
    result = CliRunner().invoke(editor_module.editor, command + ["--wait", "5"])
    # Then the process outcome reflects the job, without restarting or cancelling it.
    assert result.exit_code == expected, result.output
    assert dispatches == (
        ["run_tests", "get_test_job"] if command == ["tests"] else ["get_test_job"]
    )
    if output_format == "json":
        assert json.loads(result.output) == terminal


@pytest.mark.parametrize("status", ["running", "failed", "cancelled"])
def test_status_only_query_keeps_successful_observation_exit(editor_module, monkeypatch, status):
    # Given a readable job, including an unsuccessful job outcome.
    payload = {"success": True, "data": {"job_id": "job-1", "status": status}}
    monkeypatch.setattr(editor_module, "run_command", lambda *args, **kwargs: payload)
    # When the caller requests one status observation.
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "0"])
    # Then observation success is independent of completion success.
    assert result.exit_code == 0
    assert json.loads(result.output) == payload


@pytest.mark.parametrize("status", ["running", "succeeded"])
def test_first_response_after_wait_deadline_preserves_observation(
    editor_module, monkeypatch, status
):
    # Given a first response arriving exactly at the requested deadline.
    now = [0.0]
    monkeypatch.setattr(editor_module, "time", Mock(monotonic=lambda: now[0]))

    def send(*args, **kwargs):
        now[0] = 1.0
        return {"success": True, "data": {"job_id": "job-1", "status": status}}

    monkeypatch.setattr(editor_module, "run_command", send)
    # When the wait expires during the first read.
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "1"])
    # Then expiry is nonzero, with the last observation and no implied cancellation.
    assert result.exit_code == 124
    payload = json.loads(result.output)
    assert payload["success"] is False
    assert payload["code"] == "test_wait_timeout"
    assert payload["data"]["status"] == status


def test_wait_start_without_job_identity_fails_once(editor_module, monkeypatch):
    # Given an invalid acknowledgement that cannot be observed.
    calls = []

    def send(name, *args, **kwargs):
        calls.append(name)
        return {"success": True, "data": {"status": "running"}}

    monkeypatch.setattr(editor_module, "run_command", send)
    # When tests are started with an explicit wait.
    result = CliRunner().invoke(editor_module.editor, ["tests", "--wait", "5"])
    # Then the CLI refuses to claim completion and never repeats the start.
    assert result.exit_code == 1
    assert json.loads(result.output)["code"] == "invalid_test_job_response"
    assert calls == ["run_tests"]


@pytest.mark.parametrize("command", [["tests"], ["poll-test", "job-1"]])
def test_wait_transport_error_is_one_json_document(editor_module, monkeypatch, command):
    # Given a failed HTTP read through the real CLI command boundary.
    from cli.utils import connection
    from unittest.mock import AsyncMock

    monkeypatch.setattr(
        connection,
        "send_command",
        AsyncMock(
            side_effect=connection.UnityConnectionError(
                "HTTP error from server: 500 - synthetic-private-credential"
            )
        ),
    )
    # When the real CLI starts or observes a job.
    result = CliRunner().invoke(editor_module.editor, command + ["--wait", "5"])
    # Then callers receive a parseable failure and cannot mistake it for success.
    assert result.exit_code == 1
    payload = json.loads(result.stdout)
    assert payload["success"] is False
    assert payload["code"] == "test_job_transport_error"
    assert "synthetic-private-credential" not in result.output
    assert payload["error"] == connection.PUBLIC_CONNECTION_ERROR
    assert "outcome is unknown" in payload["hint"]
    if command[0] == "poll-test":
        assert payload["data"]["job_id"] == "job-1"
    assert result.stderr == ""


@pytest.mark.parametrize("command", [["tests"], ["poll-test", "job-1"]])
@pytest.mark.parametrize("response", [None, [], "invalid", {"data": {}}, {"success": "true"}])
def test_wait_malformed_response_is_explicit_failure(editor_module, monkeypatch, command, response):
    # Given malformed input through real run_command (only the network read is replaced).
    from cli.utils import connection
    from unittest.mock import AsyncMock

    monkeypatch.setattr(connection, "send_command", AsyncMock(return_value=response))
    # When a waiting command receives that input.
    result = CliRunner().invoke(editor_module.editor, command + ["--wait", "5"])
    # Then it returns a machine-readable invalid-observation failure.
    assert result.exit_code == 1
    assert json.loads(result.stdout)["code"] == "invalid_test_job_response"


def test_wait_whitespace_status_is_invalid_without_sleep(editor_module, monkeypatch):
    # Given an observation without a meaningful status.
    monkeypatch.setattr(
        editor_module,
        "run_command",
        lambda *a, **kw: {"success": True, "data": {"job_id": "job-1", "status": " "}},
    )
    clock = Mock(monotonic=lambda: 0, sleep=Mock(side_effect=AssertionError("must not wait")))
    monkeypatch.setattr(editor_module, "time", clock)
    # When polling for completion.
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "5"])
    # Then malformed observation fails immediately instead of consuming the wait budget.
    assert result.exit_code == 1
    assert json.loads(result.stdout)["code"] == "invalid_test_job_response"


@pytest.mark.parametrize("output_format", ["json", "text", "table"])
@pytest.mark.parametrize("wait, expected_exit", [(0, 0), (5, 1)])
def test_partial_reload_completion_preserves_reason_and_counts(
    editor_module, monkeypatch, output_format, wait, expected_exit
):
    monkeypatch.setattr(
        editor_module,
        "get_config",
        lambda: CLIConfig(format=output_format, unity_instance="Fixture@aaaaaaaaaaaaaaaa"),
    )
    payload = {
        "success": True,
        "unity_instance": "Fixture@aaaaaaaaaaaaaaaa",
        "data": {
            "job_id": "job-1",
            "status": "failed",
            "completion_kind": "interrupted_by_reload",
            "error": "Reload ended before the remaining test finished",
            "progress": {"completed": 81, "total": 82},
            "result": {
                "summary": {"total": 81, "passed": 81, "failed": 0, "resultState": "Partial"}
            },
            "native_control": {"released": False},
        },
    }
    monkeypatch.setattr(editor_module, "run_command", lambda *a, **kw: payload)
    diagnostic = Mock()
    monkeypatch.setattr(editor_module, "print_error", diagnostic)
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", str(wait)])
    assert result.exit_code == expected_exit, result.output
    if output_format == "json":
        parsed = json.loads(result.output)
        assert "poll-test job-1 --wait 0" in parsed.pop("next_command")
        assert parsed == payload
        diagnostic.assert_not_called()
    else:
        diagnostic.assert_called_once()
        message = diagnostic.call_args.args[0]
        assert "interrupted_by_reload" in message and "81/82" in message
        assert payload["data"]["error"] in message
        assert "poll-test job-1 --wait 0" in result.output


def test_completed_assertion_failure_keeps_failure_count(editor_module, monkeypatch):
    monkeypatch.setattr(
        editor_module,
        "get_config",
        lambda: CLIConfig(format="text", unity_instance="Fixture@aaaaaaaaaaaaaaaa"),
    )
    payload = {
        "success": True,
        "data": {
            "job_id": "job-1",
            "status": "failed",
            "completion_kind": "completed",
            "result": {"summary": {"failed": 2, "total": 82, "resultState": "Failed"}},
        },
    }
    monkeypatch.setattr(editor_module, "run_command", lambda *a, **kw: payload)
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", "5"])
    assert result.exit_code == 1
    assert "2 failures" in result.output


@pytest.mark.parametrize("wait", ["0", "3"])
@pytest.mark.parametrize("observed", [None, "foreign"])
def test_cli_job_identity_mismatch_never_publishes_peer_results(
    editor_module, monkeypatch, wait, observed
):
    send = Mock(
        return_value={
            "success": True,
            "data": {"job_id": observed, "status": "succeeded", "result": "foreign data"},
        }
    )
    monkeypatch.setattr(editor_module, "run_command", send)
    result = CliRunner().invoke(editor_module.editor, ["poll-test", "job-1", "--wait", wait])
    assert result.exit_code == 1
    payload = json.loads(result.output)
    assert payload["code"] == "job_observation_identity_mismatch"
    assert payload["data"]["job_id"] == "job-1" and "foreign data" not in result.output
    send.assert_called_once()


@pytest.mark.parametrize(
    "outer",
    [
        {"status": "error"},
        {"status": "success", "_mcp_status": "pending"},
        {"status": "success", "error": "refused"},
    ],
)
def test_job_probe_requires_agreement_before_unwrapping(outer):
    from services.test_selectors import normalize_job_probe, checked_test_job_observation

    inner = {"success": True, "data": {"job_id": "owned", "status": "succeeded"}}
    assert not checked_test_job_observation(
        normalize_job_probe({**outer, "result": inner}), "owned"
    )["success"]
    assert checked_test_job_observation(
        normalize_job_probe({"status": "success", "result": inner}), "owned"
    )["success"]
