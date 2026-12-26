"""Shader and code source keeps its bytes through the CLI.

A text-mode read folded CRLF and a lone CR to LF. `shader read` wrote a str, so a Windows
console stream expanded each LF and encoded with its code page. A shader read to a file and
sent back gained an empty line after every line.
"""

import json
import os
import subprocess
import sys
from pathlib import Path

import pytest
from click.testing import CliRunner

from cli.main import cli

SRC = Path(__file__).resolve().parents[1] / "src"
ENDINGS = {
    "lf": "// 한글\n// two\n",
    "crlf": "// 한글\r\n// two\r\n",
    "cr": "// 한글\r// two\r",
    "mixed": "// 한글\r\n// two\n// three\r// four",
}
COMMANDS = {
    "shader create": (["shader", "create", "Owned"], "contents"),
    "shader update": (["shader", "update", "Assets/Owned.shader"], "contents"),
    "code execute": (["code", "execute"], "code"),
    "blender run-python": (["blender", "run-python"], "code"),
}
SHADER = '// 한글 🙂\r\nShader "Custom/Owned" {}\r\n'

# Runs the CLI through its entry point with a reply in place of the HTTP request. The reply to
# `read` is the stored source; any other request is written down for the test to read.
DRIVER = """
import json, sys
from pathlib import Path
from cli.utils import connection

state = Path(sys.argv[1])

def reply(tool, params, *_arguments, **_options):
    if params["action"] == "read":
        source = json.loads((state / "source.json").read_text(encoding="utf-8"))
        return {"success": True, "data": {"contents": source}}
    (state / "sent.json").write_text(json.dumps(params), encoding="utf-8")
    return {"success": True, "data": {}}

connection.run_command = reply
from cli.main import main
sys.argv = ["unity-mcp", *sys.argv[2:]]
main()
"""


@pytest.fixture
def requests(monkeypatch):
    sent = []

    def record(tool, params, *_arguments, **_options):
        sent.append((tool, params))
        return {"success": True, "data": {}}

    for name in ("shader", "code", "blender"):
        monkeypatch.setattr(f"cli.commands.{name}.run_command", record)
    return sent


def invoke(arguments, **options):
    return CliRunner().invoke(
        cli, ["--no-project-context", "--format", "json", *arguments], **options
    )


@pytest.mark.parametrize("command", COMMANDS)
@pytest.mark.parametrize("ending", ENDINGS)
@pytest.mark.parametrize("bom", [False, True], ids=["plain", "bom"])
def test_source_file_is_sent_with_its_line_endings(requests, tmp_path, command, ending, bom):
    arguments, key = COMMANDS[command]
    path = tmp_path / "source.txt"
    path.write_bytes((b"\xef\xbb\xbf" if bom else b"") + ENDINGS[ending].encode("utf-8"))

    result = invoke([*arguments, "--file", str(path)])

    assert result.exit_code == 0, result.output
    assert requests[0][1][key] == ENDINGS[ending]


@pytest.mark.parametrize("command", ["shader create", "shader update"])
@pytest.mark.parametrize("ending", ENDINGS)
def test_shader_stdin_is_sent_with_its_line_endings(requests, command, ending):
    arguments, key = COMMANDS[command]

    result = invoke(arguments, input=ENDINGS[ending].encode("utf-8"))

    assert result.exit_code == 0, result.output
    assert requests[0][1][key] == ENDINGS[ending]


def run_cli(state, arguments, encoding, stdout):
    environment = {
        name: value for name, value in os.environ.items() if not name.startswith("UNITY_MCP_")
    }
    environment.update(PYTHONPATH=str(SRC), PYTHONIOENCODING=encoding)
    return subprocess.run(
        [sys.executable, "-c", DRIVER, str(state), "--no-project-context", *arguments],
        stdout=stdout,
        stderr=subprocess.PIPE,
        env=environment,
        cwd=state,
        timeout=120,
        check=False,
    )


@pytest.mark.parametrize("encoding", ["utf-8", "cp949", "cp1252"])
def test_redirected_shader_read_is_the_utf8_source_and_sends_back_unchanged(tmp_path, encoding):
    (tmp_path / "source.json").write_text(json.dumps(SHADER), encoding="utf-8")
    saved = tmp_path / "saved.shader"

    with saved.open("wb") as stream:
        read = run_cli(tmp_path, ["shader", "read", "Assets/Owned.shader"], encoding, stream)
    assert read.returncode == 0, read.stderr
    # One LF follows the source, as it does for `script read`.
    assert saved.read_bytes() == SHADER.encode("utf-8") + b"\n"

    update = run_cli(
        tmp_path,
        ["shader", "update", "Assets/Owned.shader", "--file", str(saved)],
        encoding,
        subprocess.PIPE,
    )
    assert update.returncode == 0, update.stderr
    sent = json.loads((tmp_path / "sent.json").read_text(encoding="utf-8"))
    assert sent["contents"] == SHADER + "\n"


@pytest.mark.parametrize("offset", [0, 8])
def test_shader_empty_text_page_has_only_the_documented_lf(monkeypatch, offset):
    page = {"contents": "", "readOffset": offset, "hasMore": False, "returnedBytes": 0}
    monkeypatch.setattr(
        "cli.commands.shader.run_command", lambda *a, **kw: {"success": True, "data": page}
    )
    args = ["shader", "read", "Assets/Owned.shader", "--offset", str(offset)]
    result = CliRunner().invoke(cli, ["--no-project-context", *args])
    assert result.exit_code == 0 and result.stdout_bytes == b"\n"
    assert json.loads(invoke(args).output)["data"] == page


def test_shader_read_json_output_still_carries_the_source(monkeypatch):
    monkeypatch.setattr(
        "cli.commands.shader.run_command",
        lambda *_arguments, **_options: {"success": True, "data": {"contents": SHADER}},
    )

    result = invoke(["shader", "read", "Assets/Owned.shader"])

    assert result.exit_code == 0, result.output
    assert json.loads(result.output)["data"]["contents"] == SHADER
