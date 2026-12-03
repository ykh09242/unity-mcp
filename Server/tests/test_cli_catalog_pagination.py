"""Offline directory pages carry a scope fingerprint into the next CLI invocation."""

import json
import shlex

from click.testing import CliRunner

from cli.main import cli


def test_cli_catalog_continuation_pins_the_scope() -> None:
    runner = CliRunner()
    start = runner.invoke(
        cli,
        [
            "--no-project-context",
            "--instance",
            "Game@aaaaaaaaaaaaaaaa",
            "tool",
            "search",
            "--selection",
            "agent",
            "--limit",
            "1",
            "--route-surfaces",
            "resources",
        ],
    )
    assert start.exit_code == 0, (start.output, start.exception)
    first = json.loads(start.stdout)
    continuation = shlex.split(first["next_command"])[1:]
    assert continuation[continuation.index("--instance") + 1] == "Game@aaaaaaaaaaaaaaaa"
    assert (
        continuation[continuation.index("--catalog-fingerprint") + 1]
        == first["catalog_fingerprint"]
    )

    resumed = runner.invoke(cli, continuation)
    assert resumed.exit_code == 0, (resumed.output, resumed.exception)
    second = json.loads(resumed.stdout)
    assert second["offset"] == first["next_offset"]
    assert second["families"][0]["family"] != first["families"][0]["family"]

    continuation[continuation.index("--route-surfaces") + 1] = "tools"
    stale = runner.invoke(cli, continuation)
    assert stale.exit_code == 2, (stale.output, stale.exception)
    assert json.loads(stale.stdout)["error_code"] == "catalog_changed"
