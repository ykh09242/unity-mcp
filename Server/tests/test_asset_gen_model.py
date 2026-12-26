"""Tests for the generate_model asset-gen tool and CLI command.

These are pass-through tools: they carry NO API keys and NO file bytes. The Unity
transport is fully mocked, mirroring test_manage_packages.py.
"""

import asyncio
import pytest
from unittest.mock import patch, MagicMock, AsyncMock
from click.testing import CliRunner

from cli.commands.asset_gen import asset_gen
from cli.utils.config import CLIConfig
from services.registry import get_registered_tools

# Importing the module registers the tool in the global registry.
from services.tools import generate_model as generate_model_module
from services.tools.generate_model import generate_model


COMMAND = "generate_model"
# Every camelCase key the tool is allowed to send. Crucially, no key/secret param.
ALLOWED_KEYS = {
    "action",
    "provider",
    "mode",
    "prompt",
    "imagePath",
    "imageUrl",
    "allowImageUpload",
    "format",
    "targetSize",
    "texture",
    "tier",
    "model",
    "name",
    "outputFolder",
    "jobId",
}


# =============================================================================
# Helpers / fixtures
# =============================================================================


def _call_tool(**kwargs):
    """Invoke generate_model with the Unity transport mocked; return (result, sent_args)."""
    ctx = MagicMock()
    with patch.object(
        generate_model_module,
        "get_unity_instance_from_context",
        new=AsyncMock(return_value="unity-1"),
    ):
        with patch.object(
            generate_model_module,
            "send_with_unity_instance",
            new=AsyncMock(return_value={"success": True, "data": {}}),
        ) as mock_send:
            result = asyncio.run(generate_model(ctx, **kwargs))
    return result, mock_send.call_args.args


def _sent_command(sent_args):
    return sent_args[2]


def _sent_params(sent_args):
    return sent_args[3]


@pytest.fixture
def runner():
    return CliRunner()


@pytest.fixture
def mock_config():
    return CLIConfig(host="127.0.0.1", port=8080, timeout=30, format="text", unity_instance=None)


@pytest.fixture
def cli_runner(runner, mock_config):
    def _invoke(args):
        with patch("cli.commands.asset_gen.get_config", return_value=mock_config):
            with patch(
                "cli.commands.asset_gen.run_command",
                return_value={"success": True, "message": "OK", "data": {}},
            ) as mock_run:
                result = runner.invoke(asset_gen, args)
                return result, mock_run

    return _invoke


# =============================================================================
# Registration
# =============================================================================


class TestGenerateModelRegistration:
    def test_tool_registered_under_asset_gen_group(self):
        tools = get_registered_tools()
        tool = next((t for t in tools if t["name"] == "generate_model"), None)
        assert tool is not None
        assert tool["group"] == "asset_gen"


# =============================================================================
# Action routing + param mapping
# =============================================================================


class TestGenerateModelRouting:
    def test_generate_routes_to_command(self):
        _, sent = _call_tool(action="generate", provider="tripo", mode="text", prompt="a chair")
        assert _sent_command(sent) == COMMAND
        assert _sent_params(sent)["action"] == "generate"

    def test_status_routes_with_job_id(self):
        _, sent = _call_tool(action="status", job_id="abc123")
        assert _sent_command(sent) == COMMAND
        params = _sent_params(sent)
        assert params["action"] == "status"
        assert params["jobId"] == "abc123"

    def test_cancel_routes_with_job_id(self):
        _, sent = _call_tool(action="cancel", job_id="zzz")
        assert _sent_params(sent) == {"action": "cancel", "jobId": "zzz"}

    def test_list_providers_routes(self):
        _, sent = _call_tool(action="list_providers")
        assert _sent_params(sent) == {"action": "list_providers"}

    def test_action_is_lowercased(self):
        _, sent = _call_tool(action="STATUS", job_id="abc")
        assert _sent_params(sent)["action"] == "status"

    def test_param_camelcase_mapping(self):
        _, sent = _call_tool(
            action="generate",
            image_path="Assets/ref.png",
            image_url="http://x/y.png",
            target_size=1.5,
            output_folder="Assets/Generated/Models",
            job_id="j1",
        )
        params = _sent_params(sent)
        assert params["imagePath"] == "Assets/ref.png"
        assert params["imageUrl"] == "http://x/y.png"
        assert params["targetSize"] == 1.5
        assert params["outputFolder"] == "Assets/Generated/Models"
        assert params["jobId"] == "j1"
        # snake_case keys must never reach Unity
        for snake in ("image_path", "image_url", "target_size", "output_folder", "job_id"):
            assert snake not in params

    def test_meshy_tier_rejected_before_dispatch(self):
        with patch.object(generate_model_module, "get_unity_instance_from_context") as resolve:
            result = asyncio.run(
                generate_model(
                    MagicMock(), action="generate", provider="Meshy", prompt="cat", tier="standard"
                )
            )
        assert not result["success"]
        assert "tier" in result["error"]
        resolve.assert_not_called()
        _, sent = _call_tool(action="generate", provider="meshy", prompt="cat")
        assert "tier" not in _sent_params(sent)

    def test_model_param_passthrough(self):
        _, sent = _call_tool(action="generate", provider="tripo", prompt="x", model="v3.1-20260211")
        params = _sent_params(sent)
        assert params["model"] == "v3.1-20260211"

    def test_model_omitted_is_dropped(self):
        _, sent = _call_tool(action="generate", provider="tripo", prompt="x")
        assert "model" not in _sent_params(sent)

    def test_none_values_stripped(self):
        _, sent = _call_tool(action="generate", provider="tripo", prompt="x")
        params = _sent_params(sent)
        assert params == {"action": "generate", "provider": "tripo", "prompt": "x"}
        assert all(v is not None for v in params.values())

    def test_no_secret_keys_in_payload(self):
        """The payload must never carry a key/secret; keys are a subset of the allowed set."""
        _, sent = _call_tool(
            action="generate",
            provider="tripo",
            mode="image",
            prompt="p",
            image_path="a.png",
            image_url="b",
            format="fbx",
            target_size=2.0,
            texture=True,
            tier="standard",
            name="Chair",
            output_folder="Assets/Generated/Models",
            job_id="j",
        )
        params = _sent_params(sent)
        assert set(params.keys()).issubset(ALLOWED_KEYS)
        joined = " ".join(params.keys()).lower()
        for forbidden in ("key", "secret", "token", "apikey", "password"):
            assert forbidden not in joined

    def test_non_dict_response_guarded(self):
        ctx = MagicMock()
        with patch.object(
            generate_model_module,
            "get_unity_instance_from_context",
            new=AsyncMock(return_value="u"),
        ):
            with patch.object(
                generate_model_module,
                "send_with_unity_instance",
                new=AsyncMock(return_value="oops"),
            ):
                result = asyncio.run(generate_model(ctx, action="status", job_id="j"))
        assert result["success"] is False
        assert "oops" in result["message"]


# =============================================================================
# CLI smoke
# =============================================================================


class TestGenerateModelCLI:
    def test_invalid_mode_preserves_unity_failure(self, runner, mock_config):
        failure = {"success": False, "error": "'mode' must be 'text' or 'image'."}
        with (
            patch("cli.commands.asset_gen.get_config", return_value=mock_config),
            patch("cli.commands.asset_gen.run_command", return_value=failure) as send,
        ):
            result = runner.invoke(
                asset_gen, ["generate-model", "--mode", "garbage", "--prompt", "fixture"]
            )
        assert result.exit_code == 0
        assert send.call_args.args[1]["mode"] == "garbage"
        assert "mode" in result.output and "text" in result.output
        assert "started" not in result.output and "Poll with" not in result.output

    def test_generate_model_cli(self, cli_runner):
        result, mock_run = cli_runner(
            [
                "generate-model",
                "--provider",
                "tripo",
                "--mode",
                "text",
                "--prompt",
                "a chair",
                "--target-size",
                "1.5",
            ]
        )
        assert result.exit_code == 0
        command = mock_run.call_args.args[0]
        params = mock_run.call_args.args[1]
        assert command == COMMAND
        assert params["action"] == "generate"
        assert params["provider"] == "tripo"
        assert params["targetSize"] == 1.5
        assert set(params.keys()).issubset(ALLOWED_KEYS)

    def test_status_cli(self, cli_runner):
        result, mock_run = cli_runner(["status", "--job-id", "abc123"])
        assert result.exit_code == 0
        command = mock_run.call_args.args[0]
        params = mock_run.call_args.args[1]
        assert command == COMMAND
        assert params == {"action": "status", "jobId": "abc123"}


@pytest.mark.parametrize("protocol", ["2026-07-28", "legacy"])
@pytest.mark.parametrize("state", ["running", "failed", "canceled", "done"])
def test_recovery_status_evidence_through_registered_sdk(protocol, state):
    from fastmcp import Client, FastMCP
    from core.logging_decorator import log_execution
    from core.telemetry_decorator import telemetry_tool

    async def exercise():
        entry = next(tool for tool in get_registered_tools() if tool["name"] == COMMAND)
        server = FastMCP("generation-recovery-contract")
        wrapped = log_execution(COMMAND, "Tool")(entry["func"])
        server.tool(name=entry["name"], description=entry["description"], **entry["kwargs"])(
            telemetry_tool(COMMAND)(wrapped)
        )
        response = {
            "success": state != "failed",
            "data": {
                "state": state,
                "job_id": "owned-local-job",
                "recovery_state": "resuming"
                if state == "running"
                else "outcome_unknown"
                if state == "failed"
                else "terminal",
                "recovery_code": "resumed"
                if state == "running"
                else "import_outcome_unknown"
                if state == "failed"
                else state,
                "provider_task_id": "owned-provider-task",
                "provider_phase": "poll" if state == "running" else "import",
                "asset_path": "Assets/Owned/output.obj" if state != "running" else None,
                "asset_guid": "a" * 32 if state != "running" else None,
                "model_import_stage": "registered"
                if state == "failed"
                else "usable"
                if state == "done"
                else None,
                "archive_selection": {
                    "requested_path": "main/model.obj",
                    "selected_path": "main/model.obj",
                    "candidates": ["main/model.obj", "preview/model.obj"],
                    "extraction": "complete",
                },
            },
        }
        if state == "failed":
            response["error"] = (
                "Prior import outcome is unknown; retained output requires inspection."
            )
        with patch.object(
            generate_model_module,
            "get_unity_instance_from_context",
            new=AsyncMock(return_value="owned"),
        ):
            with patch.object(
                generate_model_module,
                "send_with_unity_instance",
                new=AsyncMock(return_value=response),
            ) as send:
                async with Client(server, mode=protocol) as client:
                    result = await client.call_tool(
                        COMMAND, {"action": "status", "job_id": "owned-local-job"}
                    )
                assert result.structured_content == response
                send.assert_awaited_once()
                assert send.call_args.args[2:] == (
                    COMMAND,
                    {"action": "status", "jobId": "owned-local-job"},
                )

    asyncio.run(exercise())


@pytest.mark.parametrize("provider", ["tripo", "meshy", "fal"])
@pytest.mark.parametrize("consent", [False, None, "true"])
def test_local_image_upload_requires_literal_true_mapping(provider, consent):
    _, sent = _call_tool(
        action="generate",
        provider=provider,
        mode="image",
        image_path="Assets/reference.png",
        allow_image_upload=consent,
    )
    assert "allowImageUpload" not in _sent_params(sent)


@pytest.mark.parametrize("provider", ["tripo", "meshy", "fal"])
def test_local_image_upload_acknowledgement_maps_without_image_bytes(provider):
    _, sent = _call_tool(
        action="generate",
        provider=provider,
        mode="image",
        image_path="Assets/reference.png",
        allow_image_upload=True,
    )
    assert _sent_params(sent) == {
        "action": "generate",
        "provider": provider,
        "mode": "image",
        "imagePath": "Assets/reference.png",
        "allowImageUpload": True,
    }


def test_tripo_upload_consent_at_actual_modern_and_legacy_sdk_boundary():
    import os
    import subprocess
    import sys
    import textwrap

    code = textwrap.dedent("""
        import asyncio, importlib
        from fastmcp import FastMCP, Client
        module = importlib.import_module("services.tools.generate_model")
        sent = []
        async def instance(ctx): return None
        async def send(fn, unity, command, params):
            sent.append((command, params))
            return {"success": True, "data": {"job_id": "owned-sdk-receipt"}}
        module.get_unity_instance_from_context = instance
        module.send_with_unity_instance = send
        server = FastMCP("gen09-upload-contract")
        server.tool(name="generate_model")(module.generate_model)
        async def main():
            for protocol in ("2026-07-28", "legacy"):
                async with Client(server, mode=protocol) as client:
                    for supplied in (None, False, True):
                        payload = {"action": "generate", "provider": "tripo", "mode": "image", "image_path": "Assets/owned-reference.png"}
                        if supplied is not None: payload["allow_image_upload"] = supplied
                        result = await client.call_tool("generate_model", payload)
                        assert result.structured_content["success"] is True
                        command, wire = sent[-1]
                        assert command == "generate_model"
                        assert ("allowImageUpload" in wire) == (supplied is True)
                        if supplied is True: assert wire["allowImageUpload"] is True
                        assert wire["imagePath"] == payload["image_path"]
                        assert "allow_image_upload" not in wire
                    await client.call_tool("generate_model", {"action": "generate", "mode": "image", "image_url": "https://fixture.invalid/reference.png"})
                    assert sent[-1][1]["imageUrl"] == "https://fixture.invalid/reference.png"
                    assert "allowImageUpload" not in sent[-1][1]
            assert len(sent) == 8
        asyncio.run(main())
    """)
    result = subprocess.run(
        [sys.executable, "-B", "-c", code],
        capture_output=True,
        text=True,
        timeout=30,
        env={**os.environ, "UNITY_MCP_DISABLE_TELEMETRY": "true"},
    )
    assert result.returncode == 0, result.stdout + result.stderr


@pytest.mark.parametrize("protocol", ["2026-07-28", "legacy"])
@pytest.mark.parametrize("consent", ["true", 1, None], ids=["string_true", "one", "null"])
def test_registered_sdk_rejects_nonboolean_upload_consent_before_dispatch(protocol, consent):
    from fastmcp import Client, FastMCP
    from core.logging_decorator import log_execution
    from core.telemetry_decorator import telemetry_tool

    async def exercise():
        entry = next(tool for tool in get_registered_tools() if tool["name"] == COMMAND)
        server = FastMCP("gen09-strict-upload-consent")
        wrapped = log_execution(COMMAND, "Tool")(entry["func"])
        server.tool(name=entry["name"], description=entry["description"], **entry["kwargs"])(
            telemetry_tool(COMMAND)(wrapped)
        )
        with patch.object(
            generate_model_module,
            "get_unity_instance_from_context",
            new=AsyncMock(return_value="owned"),
        ) as instance:
            with patch.object(
                generate_model_module,
                "send_with_unity_instance",
                new=AsyncMock(),
            ) as send:
                async with Client(server, mode=protocol) as client:
                    result = await client.call_tool(
                        COMMAND,
                        {
                            "action": "generate",
                            "provider": "tripo",
                            "mode": "image",
                            "image_path": "Assets/must-not-be-read.png",
                            "allow_image_upload": consent,
                        },
                        raise_on_error=False,
                    )
                assert result.is_error
                instance.assert_not_awaited()
                send.assert_not_awaited()

    asyncio.run(exercise())
