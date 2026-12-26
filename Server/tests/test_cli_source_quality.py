"""Composition must reach server-owned handles instead of raw native commands."""

import json
from types import SimpleNamespace

from click.testing import CliRunner
import pytest

from tests.http.test_plugin_session_targeting_and_eviction import hub_environment


@pytest.mark.asyncio
@pytest.mark.parametrize("timeout", [5, 300, 600, 90000])
async def test_composition_respects_configured_command_deadline(monkeypatch, timeout):
    import cli.utils.composed_tools as composed
    from cli.utils.config import CLIConfig

    calls = []

    class Client:
        def __init__(self, config, mode, factory, headers):
            self.factory = factory

        async def __aenter__(self):
            return self

        async def __aexit__(self, *_):
            return False

        async def call_tool_mcp(self, name, arguments):
            calls.append(self.factory.remaining())
            return SimpleNamespace(is_error=False, structured_content={"success": True})

    monkeypatch.setattr(composed, "DiagnosticClient", Client)
    monkeypatch.setattr(composed, "_auth_headers", lambda *_: {})
    config = CLIConfig(unity_instance="Fixture@" + "a" * 16, timeout=timeout)
    await composed.send_composed_tool("manage_verification", "profiles", {}, config)
    assert calls == [pytest.approx(min(timeout, 86400), abs=2)]


@pytest.mark.asyncio
async def test_composition_uses_the_actual_sdk_wire_once(monkeypatch):
    import asyncio
    import anyio
    from fastmcp import Context, FastMCP
    from cli.main import cli
    from core.config import config
    from tests.test_cli_doctor import live_mcp
    from transport.plugin_hub import PluginHub
    from transport.plugin_registry import PluginRegistry
    from transport.unity_instance_middleware import UnityInstanceMiddleware

    monkeypatch.setenv("UNITY_MCP_LOCAL_AUTH_TOKEN", "disposable-composition-token")
    monkeypatch.delenv("UNITY_MCP_LOCAL_AUTH_TOKEN_FILE", raising=False)
    server, calls, trace = FastMCP("composition-wire"), [], []
    target = "Game@2026@aaaa111122223333"
    other = "Other@bbbb111122223333"
    registry = PluginRegistry()
    for instance in (target, other):
        project, _, suffix = instance.rpartition("@")
        await registry.register(suffix, project, suffix, "fixture")
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setattr(PluginHub, "_lock", asyncio.Lock())
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", other)
    server.add_middleware(UnityInstanceMiddleware())

    @server.tool()
    async def manage_verification(action: str, options: dict, ctx: Context) -> dict:
        calls.append((action, options, await ctx.get_state("unity_instance")))
        return {"success": True, "data": {"run_id": "a" * 32}}

    async with live_mcp(server, trace) as port:

        def invoke(selected):
            return CliRunner().invoke(
                cli,
                [
                    "--port",
                    str(port),
                    "--timeout",
                    "5",
                    "--instance",
                    selected,
                    "--no-project-context",
                    "--format",
                    "json",
                    "verification",
                    "run",
                    "--options",
                    json.dumps({"preparation_id": "b" * 32}),
                ],
            )

        result = await anyio.to_thread.run_sync(invoke, target)
        offline = await anyio.to_thread.run_sync(invoke, "Offline@cccc111122223333")
    assert result.exit_code == 0, result.output
    assert offline.exit_code == 1
    assert json.loads(offline.stdout)["code"] == "explicit_unity_target_unavailable"
    assert other not in offline.stdout
    assert json.loads(result.stdout)["data"]["run_id"] == "a" * 32
    assert calls == [("run", {"preparation_id": "b" * 32, "wait_seconds": 0}, target)]
    assert trace.count("tools/call") == 2


@pytest.mark.parametrize("format_type", ["json", "text"])
@pytest.mark.parametrize(
    "command", [("verification", "profiles"), ("script", "quality", "capabilities")]
)
@pytest.mark.parametrize(
    "outcome,code,reason,attempts",
    [
        (
            "target",
            "explicit_unity_target_unavailable",
            "selected Unity instance is unavailable",
            1,
        ),
        ("missing", "mcp_tool_unavailable", "MCP tool is unavailable", 1),
        ("validation", "mcp_invalid_arguments", "Invalid tool arguments", 1),
        ("disabled", "mcp_tool_unavailable", "Tool is disabled or unavailable", 1),
        ("tool_error", "mcp_tool_error", "Requested profile is retired", 1),
        ("handler", "mcp_tool_error", "MCP tool failed while handling the request", 1),
        ("structured", "known_tool_failure", "Run has no eligible tests", 1),
        ("timeout", "mcp_outcome_unknown", "outcome is unknown", 1),
        ("closed", "mcp_outcome_unknown", "outcome is unknown", 1),
        ("internal", "mcp_outcome_unknown", "outcome is unknown", 1),
        ("malformed", "mcp_outcome_unknown", "outcome is unknown", 1),
        ("malformed_object", "mcp_outcome_unknown", "outcome is unknown", 1),
        ("setup", "mcp_request_not_sent", "No tool request was sent", 0),
    ],
)
def test_composed_cli_preserves_refusals_and_distinguishes_transport_phase(
    monkeypatch, command, format_type, outcome, code, reason, attempts
):
    from mcp.shared.exceptions import MCPError
    from mcp_types import INTERNAL_ERROR, INVALID_PARAMS

    from cli.main import cli
    import cli.utils.composed_tools as composed

    calls = []
    hidden = "OtherEditor@cccc111122223333"
    errors = {
        "target": f"Instance 'Fixture@aaaa1111' not found. Available: {hidden}.",
        "missing": "Unknown tool: 'manage_verification'",
        "validation": "Invalid tool arguments: arguments: missing",
        "handler": f"Error calling tool 'manage_verification': {hidden}",
        "tool_error": "Requested profile is retired",
    }

    class Client:
        async def __aenter__(self):
            if outcome == "setup":
                raise OSError(hidden)
            return self

        async def __aexit__(self, *_):
            return False

        async def call_tool_mcp(self, name, arguments):
            calls.append((name, arguments))
            if outcome == "timeout":
                raise TimeoutError(hidden)
            if outcome == "closed":
                raise ConnectionError(hidden)
            if outcome == "internal":
                raise MCPError(INTERNAL_ERROR, hidden)
            if outcome == "disabled":
                raise MCPError(
                    INVALID_PARAMS, "Tool is disabled or unavailable for this Unity instance"
                )
            if outcome == "structured":
                return SimpleNamespace(
                    is_error=True,
                    structured_content=None,
                    content=[
                        SimpleNamespace(
                            type="text",
                            text=json.dumps(
                                {
                                    "success": False,
                                    "code": code,
                                    "error": reason,
                                    "data": {"id": "owned"},
                                }
                            ),
                        )
                    ],
                )
            return SimpleNamespace(
                is_error=outcome not in ("malformed", "malformed_object"),
                structured_content={} if outcome == "malformed_object" else None,
                content=[SimpleNamespace(type="text", text=errors.get(outcome, hidden))],
            )

    monkeypatch.setattr(composed, "DiagnosticClient", lambda *_: Client())
    monkeypatch.setattr(composed, "_auth_headers", lambda *_: {})
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--instance",
            "Fixture@aaaa1111",
            "--format",
            format_type,
            *command,
        ],
    )
    assert result.exit_code == 1, result.output
    assert reason in result.output and hidden not in result.output
    assert len(calls) == attempts
    if format_type == "json":
        body = json.loads(result.stdout)
        assert body["code"] == code
        if outcome == "structured":
            assert body["data"] == {"id": "owned"}


@pytest.mark.parametrize(
    "command,action,options",
    [
        (["script", "quality"], "analyze", {"paths": ["Assets/Example.cs"]}),
        (["script", "quality"], "status", {"job_id": "a" * 32}),
        (["script", "quality"], "impact", {"analysis_id": "b" * 32}),
        (
            ["verification"],
            "prepare",
            {"paths": ["Assets/Example.cs"], "profile_id": "editmode-check"},
        ),
        (["verification"], "run", {"preparation_id": "c" * 32}),
        (
            ["verification"],
            "prepare",
            {"candidate_id": "wind-v2", "baseline_candidate_id": "wind-v1"},
        ),
        (["verification"], "run", {"candidate_id": "lighting-r2", "source_mode": "frozen"}),
        (["verification"], "report", {"run_id": "d" * 32}),
    ],
)
def test_cli_uses_public_composition_schema(monkeypatch, command, action, options):
    from cli.main import cli
    import cli.utils.composed_tools as composed

    sent = []
    monkeypatch.setattr(
        composed,
        "run_composed_tool",
        lambda *args: sent.append(args) or {"success": True, "data": {"id": "owned"}},
    )
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--format",
            "json",
            *command,
            action,
            "--options",
            json.dumps(options),
        ],
    )
    assert result.exit_code == 0, result.output
    assert len(sent) == 1
    assert sent[0][0] == (
        "manage_script_quality" if command[0] == "script" else "manage_verification"
    )
    assert sent[0][1] == action
    assert all(sent[0][2][key] == value for key, value in options.items())
    assert json.loads(result.output)["data"]["id"] == "owned"


@pytest.mark.parametrize(
    "command,action,options",
    [
        (["script", "quality"], "analyze", {}),
        (["script", "quality"], "analyze", {"paths": ["../private.cs"]}),
        (["verification"], "run", {"candidate_id": "../unregistered"}),
        (["verification"], "run", {"candidate_id": "wind-v2", "executable": "other"}),
        (
            ["verification"],
            "set_profile",
            {"profile_id": "x", "expected_hash": "missing", "profile": {"command": "anything"}},
        ),
    ],
)
def test_invalid_composition_options_refused_before_connection(
    monkeypatch, command, action, options
):
    from cli.main import cli
    import cli.utils.composed_tools as composed

    monkeypatch.setattr(
        composed, "run_composed_tool", lambda *_: pytest.fail("invalid input dispatched")
    )
    result = CliRunner().invoke(
        cli,
        [
            "--no-project-context",
            "--format",
            "json",
            *command,
            action,
            "--options",
            json.dumps(options),
        ],
    )
    assert result.exit_code == 1
    assert json.loads(result.output)["code"] == "invalid_composition_options"


@pytest.mark.asyncio
async def test_public_dispatch_has_exact_target_and_never_replays_timeout(monkeypatch):
    from cli.utils.config import CLIConfig
    from cli.utils.connection import UnityConnectionError
    import cli.utils.composed_tools as composed

    sent = []

    class Client:
        async def __aenter__(self):
            return self

        async def __aexit__(self, *_):
            return False

        async def call_tool_mcp(self, name, params, **kwargs):
            sent.append((name, params, kwargs))
            raise TimeoutError("secret")

    monkeypatch.setattr(composed, "DiagnosticClient", lambda *_: Client())
    monkeypatch.setattr(composed, "_auth_headers", lambda *_: {})
    with pytest.raises(UnityConnectionError, match="outcome is unknown") as error:
        await composed.send_composed_tool(
            "manage_verification",
            "run",
            {"preparation_id": "a" * 32},
            CLIConfig(unity_instance="Fixture@aaaa1111"),
        )
    assert "secret" not in str(error.value)
    assert len(sent) == 1
    assert sent[0][1]["unity_instance"] == "Fixture@aaaa1111"


@pytest.mark.asyncio
async def test_public_dispatch_preserves_structured_child_handle(monkeypatch):
    from cli.utils.config import CLIConfig
    import cli.utils.composed_tools as composed

    class Client:
        async def __aenter__(self):
            return self

        async def __aexit__(self, *_):
            return False

        async def call_tool_mcp(self, *_args, **_kwargs):
            return SimpleNamespace(
                is_error=False,
                structured_content={"success": True, "data": {"run_id": "a" * 32}},
                content=[],
            )

    monkeypatch.setattr(composed, "DiagnosticClient", lambda *_: Client())
    monkeypatch.setattr(composed, "_auth_headers", lambda *_: {})
    result = await composed.send_composed_tool(
        "manage_verification",
        "run",
        {"preparation_id": "b" * 32},
        CLIConfig(unity_instance="Fixture@aaaa1111"),
    )
    assert result["data"]["run_id"] == "a" * 32


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "host,target", [("127.0.0.1", "Fixture@aaaa1111"), ("remote.example", "a" * 16)]
)
async def test_public_dispatch_never_downgrades_project_guard(monkeypatch, host, target, tmp_path):
    from cli.utils.config import CLIConfig
    from cli.utils.input_errors import CLIInputError
    import cli.utils.composed_tools as composed

    monkeypatch.setattr(composed, "_auth_headers", lambda *_: pytest.fail("guard was bypassed"))
    with pytest.raises(CLIInputError, match="Project context"):
        await composed.send_composed_tool(
            "manage_verification",
            "profiles",
            {},
            CLIConfig(host=host, unity_instance=target, expected_project_root=str(tmp_path)),
        )


@pytest.mark.asyncio
async def test_guarded_composition_selects_a_registered_editor_on_sdk_wire(
    monkeypatch, tmp_path, hub_environment
):
    import anyio
    from fastmcp import FastMCP
    from cli.main import cli
    from core.config import config
    from services.tools.manage_script_quality import manage_script_quality
    from services.tools.manage_verification import manage_verification
    from tests.http.test_local_project_context import A_HASH, B_HASH, Peer
    from tests.test_cli_doctor import live_mcp
    from tests.test_cli_project_context import project
    from transport.unity_instance_middleware import UnityInstanceMiddleware

    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setenv("UNITY_MCP_LOCAL_AUTH_TOKEN", "disposable-composition-token")
    monkeypatch.delenv("UNITY_MCP_LOCAL_AUTH_TOKEN_FILE", raising=False)
    monkeypatch.setenv("UNITY_MCP_DEFAULT_INSTANCE", "Same@" + B_HASH)
    root = project(tmp_path / "first" / "Same", instance=A_HASH)
    other = project(tmp_path / "second" / "Same", instance=B_HASH)
    monkeypatch.chdir(root / "Assets")
    hub, registry = hub_environment
    hub.configure(registry)
    a = await Peer(hub, root, A_HASH).register()
    b = await Peer(
        hub,
        other,
        B_HASH,
        {"success": True, "data": {"document": {"schema_version": 1, "profiles": {}}}},
    ).register()
    server, trace = FastMCP("guarded-composition"), []
    server.add_middleware(UnityInstanceMiddleware())
    server.tool(manage_script_quality)
    server.tool(manage_verification)

    try:
        async with live_mcp(server, trace) as port:

            async def invoke(*args):
                return await anyio.to_thread.run_sync(
                    lambda: CliRunner().invoke(
                        cli, ["--port", str(port), "--format", "json", *args]
                    )
                )

            quality = await invoke("script", "quality", "capabilities")
            assert quality.exit_code == 0, quality.output
            refused = await invoke("--instance", "Same@" + B_HASH, "verification", "profiles")
            assert refused.exit_code == 1, refused.output
            assert json.loads(refused.stdout)["data"]["reason"] == "project_context_mismatch"
            profiles = await invoke(
                "--instance",
                "Same@" + B_HASH,
                "--expect-project",
                str(other),
                "verification",
                "profiles",
            )
            assert profiles.exit_code == 0, profiles.output
            assert "script-check" in json.loads(profiles.stdout)["data"]["profiles"]
        assert [(r["name"], r["params"]) for r in a.executes] == [
            ("manage_script_quality", {"action": "capabilities"})
        ]
        assert [(r["name"], r["params"]) for r in b.executes] == [
            ("manage_verification", {"action": "profiles"})
        ]
        assert trace.count("tools/call") == 3
    finally:
        await hub.shutdown()


@pytest.mark.asyncio
async def test_detached_verification_keeps_its_project_fence_through_socket_write(
    monkeypatch, tmp_path, hub_environment
):
    import asyncio
    from core.config import config
    from services.composed_project import execute_composed
    from services.verification.runner import VerificationRunner
    from services.verification.service import VerificationService
    from tests.http.test_local_project_context import A_HASH, Peer
    from tests.integration.test_helpers import DummyContext
    from transport.command_dispatch import CommandDispatch
    from transport.local_project_context import local_project_context, project_root_digest

    monkeypatch.setattr(config, "transport_mode", "http")
    hub, registry = hub_environment
    hub.configure(registry)
    peer = await Peer(
        hub,
        tmp_path,
        A_HASH,
        {"success": True, "data": {"document": {"schema_version": 1, "profiles": {}}}},
    ).register()
    ctx = DummyContext()
    ctx.fastmcp = SimpleNamespace()
    sid = peer.websocket.state.plugin_session_id
    await ctx.set_state("unity_instance", "Same@" + A_HASH)
    await ctx.set_state("unity_session_id", sid)
    guard = {
        "unity_instance": A_HASH,
        "expected_project_root_sha256": project_root_digest(str(tmp_path)),
    }
    service = VerificationService()
    release = asyncio.Event()
    observed = []

    async def detached_stage(runner):
        await release.wait()
        observed.append(local_project_context.get().selection.session_id)
        await runner.io.native("manage_verification", {"action": "profiles"}, runner.deadline)
        return runner.report

    monkeypatch.setattr(VerificationRunner, "run", detached_stage)
    try:
        result = await execute_composed(
            service, ctx, "run", {"expected_project": guard, "paths": ["Assets/File.cs"]}
        )
        assert result["success"] and local_project_context.get() is None
        identity = result["data"]["run_id"]
        assert [frame["name"] for frame in peer.executes] == [
            "manage_verification",
            "get_project_info",
        ]
        session = await registry.get_session(sid)
        authorize = CommandDispatch.authorize_write

        async def changed_at_write(dispatch):
            # Keep the socket, owner and generation stable. Only its registered root changes.
            session.project_path = str(tmp_path / "replacement")
            return await authorize(dispatch)

        monkeypatch.setattr(CommandDispatch, "authorize_write", changed_at_write)
        release.set()
        await asyncio.wait_for(service.tasks[identity], 5)
        assert observed == [sid]
        assert len(peer.executes) == 2
    finally:
        release.set()
        await hub.shutdown()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "operation", ["analysis", "verification_baseline", "verification_run", "dispatched"]
)
async def test_guarded_analysis_settles_only_a_proven_prewrite_refusal(
    monkeypatch, tmp_path, hub_environment, operation
):
    import asyncio
    from core.config import config
    from services.composed_project import execute_composed
    from services.script_quality.service import ScriptQualityService
    from services.verification.runner import VerificationRunner
    from services.verification.service import VerificationService
    from tests.http.test_local_project_context import A_HASH, Peer
    from tests.integration.test_helpers import DummyContext
    from transport.command_dispatch import CommandDispatch
    from transport.local_project_context import project_root_digest

    monkeypatch.setattr(config, "transport_mode", "http")
    hub, registry = hub_environment
    hub.configure(registry)
    reply = {"success": True, "data": {"document": {"schema_version": 1, "profiles": {}}}}
    peer = await Peer(hub, tmp_path, A_HASH, reply).register()
    sid = peer.websocket.state.plugin_session_id
    session = await registry.get_session(sid)
    quality = ScriptQualityService()
    verification = VerificationService()
    ctx = DummyContext()
    ctx.fastmcp = SimpleNamespace(_script_quality_service=quality)
    await ctx.set_state("unity_instance", "Same@" + A_HASH)
    await ctx.set_state("unity_session_id", sid)
    params = {
        "paths": ["Assets/File.cs"],
        "expected_project": {
            "unity_instance": A_HASH,
            "expected_project_root_sha256": project_root_digest(str(tmp_path)),
        },
    }
    authorize = CommandDispatch.authorize_write

    async def at_write(dispatch):
        if dispatch.payload["name"] == "manage_script_quality" and operation != "dispatched":
            session.project_path = str(tmp_path / "replacement")
        return await authorize(dispatch)

    async def after_write():
        session.project_path = str(tmp_path / "replacement")
        # Untrusted response fields alone cannot prove that the native job stayed unstarted.
        peer.reply = {"success": False, "data": {"dispatch": "not_dispatched"}}

    async def run_analysis(runner):
        await runner.analysis(None)
        runner.publish()
        return runner.report

    monkeypatch.setattr(CommandDispatch, "authorize_write", at_write)
    try:
        if operation == "verification_run":
            monkeypatch.setattr(VerificationRunner, "run", run_analysis)
            started = await execute_composed(verification, ctx, "run", params)
            run_id = started["data"]["run_id"]
            await asyncio.wait_for(verification.tasks[run_id], 5)
            report = verification.store.read(run_id, ("local", A_HASH))
            (child,) = report["children"]
            assert child["settled"] and child["dispatch"] == "refused" and report["native_settled"]
        elif operation == "verification_baseline":
            response = await execute_composed(
                verification, ctx, "prepare", {**params, "capture_baseline": True}
            )
            assert response["analysis_job_created"] is False
            assert not verification.preparations
        else:
            if operation == "dispatched":
                peer.before_reply = after_write
            response = await execute_composed(quality, ctx, "analyze", params)
            if operation == "dispatched":
                assert response["code"] == "analysis_transport_unknown"
                assert list(quality.results.active) == [response["job_id"]]
                assert not quality.jobs[response["job_id"]].terminal
            else:
                assert response["analysis_job_created"] is False
        frames = [frame for frame in peer.executes if frame["name"] == "manage_script_quality"]
        assert len(frames) == int(operation == "dispatched")
        if operation != "dispatched":
            assert len(quality.jobs) == 1
            assert all(job.terminal for job in quality.jobs.values()) and not quality.results.active
    finally:
        await hub.shutdown()


@pytest.mark.asyncio
@pytest.mark.parametrize("same_process", [True, False])
async def test_guarded_stage_after_editor_reload_requires_the_original_process(
    hub_environment, tmp_path, monkeypatch, same_process
):
    from time import monotonic
    from core.config import config
    from services.registry.operation_target import capture_target
    from services.verification.service import BoundContext, VerificationIO
    from tests.http.test_local_project_context import A_HASH, Peer
    from transport.command_resume import CAPABILITY
    from transport.local_project_context import (
        LocalProjectContext,
        local_project_context,
        project_root_digest,
    )

    monkeypatch.setattr(config, "transport_mode", "http")
    hub, registry = hub_environment
    hub.configure(registry)
    original = await Peer(hub, tmp_path, A_HASH).register()
    original.websocket.state.plugin_features = {CAPABILITY}
    original.websocket.state.plugin_resume_generation = "1" * 32
    guard = LocalProjectContext()
    await hub.capture_local_project_context(guard, A_HASH, project_root_digest(str(tmp_path)))
    token = local_project_context.set(guard)
    try:
        ctx = BoundContext(SimpleNamespace(), "Same@" + A_HASH, None)
        io = VerificationIO(ctx, await capture_target(ctx.instance))
        replacement = await Peer(hub, tmp_path, A_HASH).register()
        replacement.websocket.state.plugin_features = {CAPABILITY}
        replacement.websocket.state.plugin_resume_generation = ("1" if same_process else "2") * 32
        if same_process:
            await io.native("manage_verification", {"action": "profiles"}, monotonic() + 5)
            assert len(replacement.executes) == 1
        else:
            with pytest.raises(ConnectionError, match="verification_target_unavailable"):
                await io.native("manage_verification", {"action": "profiles"}, monotonic() + 5)
            assert replacement.executes == []
        assert original.executes == []
    finally:
        local_project_context.reset(token)
        await hub.shutdown()


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "name,action,params",
    [
        ("manage_script_quality", "analyze", {"paths": ["Assets/Example.cs"]}),
        ("manage_verification", "run", {"preparation_id": "b" * 32}),
    ],
)
async def test_legacy_composition_validators_reject_guard_before_dispatch(
    monkeypatch, tmp_path, name, action, params
):
    from cli.utils.config import CLIConfig
    from cli.utils.connection import UnityCommandError
    import cli.utils.composed_tools as composed
    from models.script_quality import parse_quality_options
    from models.verification import parse_verification_options

    calls = []

    class LegacyClient:
        async def __aenter__(self):
            return self

        async def __aexit__(self, *_):
            return False

        async def call_tool_mcp(self, tool, arguments):
            calls.append(tool)
            parser = (
                parse_quality_options
                if tool == "manage_script_quality"
                else parse_verification_options
            )
            with pytest.raises(ValueError, match="expected_project"):
                parser(arguments["action"], arguments["options"])
            return SimpleNamespace(
                is_error=False,
                structured_content={"success": False, "error": "invalid options"},
                content=[],
            )

    monkeypatch.setattr(composed, "DiagnosticClient", lambda *_: LegacyClient())
    monkeypatch.setattr(composed, "_auth_headers", lambda *_: {})
    with pytest.raises(UnityCommandError):
        await composed.send_composed_tool(
            name,
            action,
            params,
            CLIConfig(unity_instance="a" * 16, expected_project_root=str(tmp_path)),
        )
    assert calls == [name]
