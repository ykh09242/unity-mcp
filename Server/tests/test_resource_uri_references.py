"""Agent-facing prose must address resources by URI, never by bare name.

A resource's name and its URI are deliberately different (`editor_state` vs
`mcpforunity://editor/state`), and the URI scheme is not derivable from the
name. Any instruction, description or tool-result hint that mentions a resource
by name alone sends the reader to build `mcpforunity://<name>`, which 404s.
"""

import re
import sys
import typing
from contextlib import nullcontext
from pathlib import Path

import pytest
import services.resources as resources_pkg
import services.tools as tools_pkg
from services.registry import TOOL_GROUPS, get_registered_resources, get_registered_tools
from utils.module_discovery import discover_modules

REPO_ROOT = Path(__file__).resolve().parents[2]
UNITY_EDITOR_DIR = REPO_ROOT / "MCPForUnity" / "Editor"

# C# string literal, honouring backslash escapes.
CSHARP_STRING = re.compile(r'"((?:[^"\\]|\\.)*)"')


@pytest.fixture(scope="module")
def build_instructions():
    """Import `main` without leaking the env vars it sets at import time."""
    from tests.environment import scoped_environment

    with scoped_environment():
        from main import _build_instructions

    return _build_instructions


@pytest.fixture(scope="module")
def resource_uris_by_name() -> dict[str, str]:
    """Registered resources whose name is an unambiguous snake_case identifier.

    Single-word names (`tests`, `cameras`, `volumes`) are ordinary English and
    would match prose that is not referring to the resource at all.
    """
    list(discover_modules(Path(resources_pkg.__file__).parent, resources_pkg.__package__))
    list(discover_modules(Path(tools_pkg.__file__).parent, tools_pkg.__package__))
    registered = get_registered_resources()
    assert registered, "no resources registered — discovery failed"
    return {r["name"]: r["uri"] for r in registered if "_" in r["name"]}


def _offenders(
    text: str | None,
    where: str,
    uris_by_name: dict[str, str],
    *,
    tool_names: set[str] | None = None,
    tool_document: str | None = None,
) -> list[str]:
    """Require resource URIs while retaining explicit references to same-name tools."""
    if not text:
        return []
    if tool_names is None:
        tool_names = {tool["name"] for tool in get_registered_tools()}
    groups = "|".join(re.escape(group) for group in TOOL_GROUPS)
    found = []
    for line in str(text).splitlines():
        # Parameter types in generated tool tables list wire values literally.
        # Keep checking the prose cells, even when they repeat the same token.
        typed_row = (
            re.match(r"^\|\s*`\w+`\s*\|\s*`(?P<annotation>[^`]+)`\s*\|", line)
            if tool_document in tool_names
            else None
        )
        enum_positions = set()
        if typed_row:
            for literal in re.finditer(r"\bLiteral\[([^\]]+)\]", typed_row["annotation"]):
                base = typed_row.start("annotation") + literal.start(1)
                for value in re.finditer(r"""(['"])(\w+)\1""", literal[1]):
                    enum_positions.add((base + value.start(2), base + value.end(2)))
        for name, uri in uris_by_name.items():
            # A valid URI can only justify the name occurrences inside that URI.
            allowed_spans = (
                [
                    match.span()
                    for match in re.finditer(rf"(?<![\w:/]){re.escape(uri)}(?![\w/%-])", line)
                ]
                if uri in line
                else []
            )
            if name in tool_names:
                # Tool catalogs link the actual registered tool page; the rest of
                # the line is still checked for an ambiguous resource instruction.
                allowed_spans += [
                    match.span()
                    for match in re.finditer(
                        rf"\[`?{re.escape(name)}`?\]\(\./(?:(?:{groups})/)?{re.escape(name)}\.md\)",
                        line,
                    )
                ]
                if tool_document == name:
                    if line.strip() in {f"title: {name}", f"sidebar_label: {name}", f"# `{name}`"}:
                        continue
                    allowed_spans += [
                        match.span()
                        for match in re.finditer(rf"`services\.tools\.{re.escape(name)}`", line)
                    ]
            for match in re.finditer(rf"\b{re.escape(name)}\b", line):
                if match.span() in enum_positions:
                    continue
                if any(
                    start <= match.start() and match.end() <= end for start, end in allowed_spans
                ):
                    continue
                if name in tool_names and (
                    re.search(r"\btool\s+`?$", line[: match.start()])
                    or re.match(r"`?\s+tool\b", line[match.end() :])
                ):
                    continue
                found.append(f"{where}: '{name}' without '{uri}' in: {line.strip()}")
                break
    return found


@pytest.mark.parametrize("project_scoped_tools", [True, False])
def test_server_instructions_reference_resources_by_uri(
    project_scoped_tools: bool, build_instructions, resource_uris_by_name: dict[str, str]
):
    offenders = _offenders(
        build_instructions(project_scoped_tools),
        f"instructions(project_scoped_tools={project_scoped_tools})",
        resource_uris_by_name,
    )
    assert not offenders, "\n".join(offenders)


def test_resource_descriptions_reference_resources_by_uri(resource_uris_by_name: dict[str, str]):
    offenders = []
    for resource in get_registered_resources():
        offenders += _offenders(
            resource.get("description"),
            f"resource '{resource['name']}' description",
            resource_uris_by_name,
        )
    assert not offenders, "\n".join(offenders)


def test_tool_descriptions_reference_resources_by_uri(resource_uris_by_name: dict[str, str]):
    list(discover_modules(Path(tools_pkg.__file__).parent, tools_pkg.__package__))
    registered = get_registered_tools()
    assert registered, "no tools registered — discovery failed"

    offenders = []
    for tool in registered:
        name = tool["name"]
        func = tool["func"]
        offenders += _offenders(
            tool.get("description"),
            f"tool '{name}' description",
            resource_uris_by_name,
        )
        offenders += _offenders(func.__doc__, f"tool '{name}' docstring", resource_uris_by_name)

        hints = typing.get_type_hints(func, include_extras=True)
        for param, hint in hints.items():
            for meta in getattr(hint, "__metadata__", ()):
                if isinstance(meta, str):
                    offenders += _offenders(
                        meta, f"tool '{name}' parameter '{param}'", resource_uris_by_name
                    )

    assert not offenders, "\n".join(offenders)


def test_unity_tool_result_strings_reference_resources_by_uri(
    resource_uris_by_name: dict[str, str],
):
    """Hints Unity returns in tool payloads are read by the same agents.

    Only multi-word literals are checked: a bare token such as "get_tests" is a
    command name, not prose telling the reader to go read a resource.
    """
    assert UNITY_EDITOR_DIR.is_dir(), f"{UNITY_EDITOR_DIR} not found"

    offenders = []
    for source in sorted(UNITY_EDITOR_DIR.rglob("*.cs")):
        text = source.read_text(encoding="utf-8", errors="replace")
        for line_no, line in enumerate(text.splitlines(), 1):
            for match in CSHARP_STRING.finditer(line):
                literal = match.group(1)
                if " " not in literal.strip():
                    continue
                offenders += _offenders(
                    literal,
                    f"{source.relative_to(REPO_ROOT).as_posix()}:{line_no}",
                    resource_uris_by_name,
                )
    assert not offenders, "\n".join(offenders)


def test_agent_facing_markdown_references_resources_by_uri(resource_uris_by_name: dict[str, str]):
    """Docs that tell a reader to go read a resource must give its URI.

    Scoped to the surfaces that issue that instruction: the skill agents load,
    and the per-tool reference pages. Excluded deliberately —
    `website/docs/reference/resources/` is a generated catalog that puts each
    name in a heading and its URI on the following line, and the guides and
    getting-started pages name resources as subjects of a sentence rather than
    telling anyone to construct a URI.
    """
    targets = [REPO_ROOT / "unity-mcp-skill" / "SKILL.md"]
    targets += sorted((REPO_ROOT / "website" / "docs" / "reference" / "tools").rglob("*.md"))
    assert len(targets) > 1, "expected the skill and the tool reference pages"

    offenders = []
    for doc in targets:
        assert doc.is_file(), f"{doc} not found"
        text = doc.read_text(encoding="utf-8", errors="replace")
        for line_no, line in enumerate(text.splitlines(), 1):
            offenders += _offenders(
                line,
                f"{doc.relative_to(REPO_ROOT).as_posix()}:{line_no}",
                resource_uris_by_name,
                tool_document=doc.stem,
            )
    assert not offenders, "\n".join(offenders)


@pytest.mark.parametrize(
    "text", ["Use the get_tests tool for further pages.", "Call tool `get_tests`."]
)
def test_same_name_registered_tool_mentions_do_not_require_resource_uri(text):
    assert not _offenders(
        text, "test", {"get_tests": "mcpforunity://tests"}, tool_names={"get_tests"}
    )


@pytest.mark.parametrize(
    "text",
    [
        "Read the get_tests resource.",
        "Read the [get_tests](./resources/get_tests.md) resource.",
        "Use the get_tests tool, then read the get_tests resource.",
        "- **[`get_tests`](./testing/get_tests.md)** — Read the get_tests resource.",
    ],
)
def test_same_name_tool_does_not_hide_bad_resource_references(text):
    assert _offenders(text, "test", {"get_tests": "mcpforunity://tests"}, tool_names={"get_tests"})


def test_literal_wire_value_does_not_hide_bare_resource_in_the_description():
    mapping = {
        "shader_graph_structure": "mcpforunity://shader/graph/{encoded_path}{?page_size,page_number}"
    }
    row = "| `required_values` | `list[Literal['shader_graph_structure']] \\| None` | — | "
    options = {"tool_names": {"manage_tools"}, "tool_document": "manage_tools"}
    assert not _offenders(row + "Select fields. |", "tool doc", mapping, **options)
    assert _offenders(
        row + "Read the shader_graph_structure resource. |", "tool doc", mapping, **options
    )


def test_only_registered_tool_page_metadata_and_links_are_exempt():
    mapping = {"get_tests": "mcpforunity://tests"}
    for text in (
        "title: get_tests",
        "sidebar_label: get_tests",
        "# `get_tests`",
        "**Group:** `testing` &nbsp;·&nbsp; **Module:** `services.tools.get_tests`",
        "- **[`get_tests`](./testing/get_tests.md)** — Lists Unity tests.",
    ):
        assert not _offenders(
            text, "tool doc", mapping, tool_names={"get_tests"}, tool_document="get_tests"
        )
        assert _offenders(
            text, "unregistered doc", mapping, tool_names=set(), tool_document="get_tests"
        )
    assert _offenders("# `get_tests`", "resource prose", mapping, tool_names={"get_tests"})


@pytest.mark.parametrize(
    ("left", "right", "invalid"),
    [
        ("mcpforunity://editor/state", "mcpforunity://editor/state", False),
        ("mcpforunity://editor/state", "mcpforunity://editor_state", True),
        ("mcpforunity://editor_state", "mcpforunity://editor/state", True),
        ("mcpforunity://editor/state", "editor_state", True),
        ("editor_state", "mcpforunity://editor/state", True),
    ],
)
@pytest.mark.parametrize(
    "surface",
    [
        "instructions",
        "scoped instructions",
        "resource description",
        "tool description",
        "tool docstring",
        "parameter metadata",
        "native result",
        "skill",
        "tool page",
    ],
)
def test_each_resource_reference_is_checked(surface, left, right, invalid, tmp_path, monkeypatch):
    uri = "mcpforunity://editor/state"
    uris = {"editor_state": uri}
    text = f"Read `{left}`, then poll `{right}`."
    module = sys.modules[__name__]
    expected = (
        pytest.raises(AssertionError, match="'editor_state' without") if invalid else nullcontext()
    )
    with expected:
        if surface in {"instructions", "scoped instructions"}:
            test_server_instructions_reference_resources_by_uri(
                surface == "scoped instructions", lambda _scoped: text, uris
            )
        elif surface == "resource description":
            resource = {"name": "editor_state", "uri": uri, "description": text}
            monkeypatch.setattr(module, "get_registered_resources", lambda: [resource])
            test_resource_descriptions_reference_resources_by_uri(uris)
        elif surface in {"tool description", "tool docstring", "parameter metadata"}:

            def tool(param: str) -> None:
                pass

            if surface == "tool docstring":
                tool.__doc__ = text
            elif surface == "parameter metadata":
                tool.__annotations__["param"] = typing.Annotated[str, text]
            description = text if surface == "tool description" else None
            tools = [{"name": "sample_tool", "description": description, "func": tool}]
            monkeypatch.setattr(module, "get_registered_tools", lambda: tools)
            test_tool_descriptions_reference_resources_by_uri(uris)
        elif surface == "native result":
            monkeypatch.setattr(module, "REPO_ROOT", tmp_path)
            monkeypatch.setattr(module, "UNITY_EDITOR_DIR", tmp_path)
            (tmp_path / "Tool.cs").write_text(f'var hint = "{text}";\n', encoding="utf-8")
            test_unity_tool_result_strings_reference_resources_by_uri(uris)
        else:
            monkeypatch.setattr(module, "REPO_ROOT", tmp_path)
            skill = tmp_path / "unity-mcp-skill/SKILL.md"
            page = tmp_path / "website/docs/reference/tools/core/overview.md"
            for target, target_surface in ((skill, "skill"), (page, "tool page")):
                target.parent.mkdir(parents=True)
                target.write_text(
                    text if surface == target_surface else "# Overview", encoding="utf-8"
                )
            test_agent_facing_markdown_references_resources_by_uri(uris)


def test_only_the_registered_uri_span_exempts_a_resource_name():
    uri = "mcpforunity://custom/example_resource"
    options = {"tool_names": set()}
    uris = {"example_resource": uri}
    assert not _offenders(f"Read `{uri}` twice: `{uri}`.", "test", uris, **options)
    assert _offenders(f"Read `{uri}/invalid`.", "test", uris, **options)
