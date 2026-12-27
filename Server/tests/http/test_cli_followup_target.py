"""Replay Click job hints through the real REST selector and replacement peers."""

import json
import shlex

import anyio
import httpx
import pytest
from click.testing import CliRunner

from cli.main import cli
from cli.utils import connection
from tests.http.test_local_project_context import (
    A_HASH,
    B_HASH,
    Peer,
    environment,  # noqa: F401
    hub_environment,  # noqa: F401
)

HEADER = "X-Unity-MCP-Accepting-Instance"
JOB = "c" * 32
TOKEN = "d" * 32
COMMANDS = [
    ["build", "run"],
    ["build", "run", "--expected-plan", "e" * 64],
    ["build", "batch", "--targets", "windows64"],
    ["packages", "add", "com.fixture"],
    ["packages", "remove", "com.fixture"],
    ["packages", "embed", "com.fixture"],
    ["packages", "resolve"],
    ["packages", "list"],
    ["packages", "search", "fixture"],
    ["asset-gen", "generate-image", "--prompt", "fixture"],
    ["asset-gen", "generate-audio", "--prompt", "fixture"],
    ["asset-gen", "generate-model", "--prompt", "fixture"],
    ["asset-gen", "import-model", "--uid", JOB],
    ["scene", "validate"],
    ["scene", "validate", "--continuation", "e" * 32],
    ["editor", "poll-test", JOB, "--wait", "0"],
]


def reply(body, first):
    params = body["params"]
    job = (
        params.get("build_id")
        or params.get("mutation_id")
        or params.get("query_id")
        or params.get("job_id")
        or params.get("jobId")
        or JOB
    )
    result = {"success": True, "data": {"job_id": job}}
    if body["type"] == "manage_scene":
        result["data"] = {"scanComplete": not first, "continuation": TOKEN if first else None}
    elif body["type"] == "get_test_job":
        result["data"].update(status="succeeded", native_control={"released": not first})
    elif first:
        result["_mcp_status"] = "pending"
    return result


def hint(result, output_format):
    assert result.exit_code == 0, (result.output, result.exception)
    if output_format == "json":
        output = json.loads(result.stdout)
        assert output["unity_instance"] == A_HASH
        return output["next_command"]
    return next(
        line[line.index("unity-mcp --no-project-context") :]
        for line in result.stdout.splitlines()
        if "unity-mcp --no-project-context" in line
    )


@pytest.mark.asyncio
@pytest.mark.parametrize("selector,output_format", [(None, "json"), ("Same", "text")])
@pytest.mark.parametrize("command", COMMANDS, ids=lambda args: "-".join(args[:2]))
async def test_replay_selects_only_the_original_project(
    environment, monkeypatch, selector, output_format, command
):
    hub, _, a, b, server = environment
    await b.endpoint.on_disconnect(b.websocket, 1000)
    monkeypatch.delenv("UNITY_MCP_INSTANCE", raising=False)
    monkeypatch.delenv("UNITY_MCP_DEFAULT_INSTANCE", raising=False)
    messages = []
    current = a

    async def forward(request):
        body = json.loads(request.content)
        current.reply = reply(body, not messages)
        response = await server.post(request.url.path, json=body)
        messages.append((body, response.headers.get(HEADER)))
        return response

    def wire(request):
        return anyio.from_thread.run(forward, request)

    monkeypatch.setattr(connection, "_auth_headers", lambda _: {})
    monkeypatch.setattr(
        connection, "_http_client", lambda _: httpx.AsyncClient(transport=httpx.MockTransport(wire))
    )
    runner = CliRunner()

    async def invoke(args):
        return await anyio.to_thread.run_sync(runner.invoke, cli, args)

    args = ["--no-project-context", "--format", output_format]
    if selector:
        args.extend(["--instance", selector])
    first = await invoke(args + command)
    copied = shlex.split(hint(first, output_format))[1:]
    assert len(a.executes) == len(messages) == 1 and messages[0][1] == A_HASH
    assert copied[copied.index("--instance") + 1] == A_HASH
    await a.endpoint.on_disconnect(a.websocket, 1000)
    for name in ("Same", A_HASH):
        current = await Peer(hub, b.root, B_HASH).register(project_name=name)
        refused = await invoke(copied)
        assert refused.exit_code == 1 and not current.executes
        await current.endpoint.on_disconnect(current.websocket, 1000)
    current = await Peer(hub, a.root, A_HASH).register()
    restored = await invoke(copied)
    assert restored.exit_code == 0, (restored.output, restored.exception)
    assert len(current.executes) == 1
    params = current.executes[0]["params"]
    issued = reply(messages[0][0], True)["data"]
    assert params.get("job_id", params.get("jobId", params.get("continuation"))) == issued.get(
        "job_id", issued.get("continuation")
    )
    assert len(messages) == 4
