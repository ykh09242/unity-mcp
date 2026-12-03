"""The compact offline inventory has the same order and scope as paginated browsing."""

import json

from click.testing import CliRunner
import pytest

from cli.main import cli


@pytest.mark.parametrize("surfaces", ["both", "tools", "resources"])
def test_compact_directory_matches_every_paginated_family(surfaces: str) -> None:
    runner = CliRunner()
    root = ["--no-project-context", "tool"]
    scope = ["--route-surfaces", surfaces]
    directory = []
    offset = 0
    while offset is not None:
        page = runner.invoke(
            cli,
            [
                *root,
                "search",
                "--selection",
                "agent",
                "--limit",
                "20",
                "--offset",
                str(offset),
                *scope,
            ],
        )
        assert page.exit_code == 0, (page.output, page.exception)
        data = json.loads(page.stdout)
        directory.extend(data["families"])
        offset = data["next_offset"]

    complete = runner.invoke(cli, [*root, "families", *scope])

    assert complete.exit_code == 0, (complete.output, complete.exception)
    data = json.loads(complete.stdout)
    assert data["total"] == len(directory)
    assert data["scope"] == "local_catalog"
    assert data["families"] == [
        {key: row[key] for key in ("family", "kind", "purpose", "count")} for row in directory
    ]
