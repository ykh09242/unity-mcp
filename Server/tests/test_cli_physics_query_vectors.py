"""Physics query vectors reject bad CLI input before command dispatch."""

import copy
import importlib
import socket

import httpx
import pytest
from click.testing import CliRunner


QUERIES = (("raycast", "origin", "direction"), ("linecast", "start", "end"))


@pytest.fixture
def dispatch(monkeypatch):
    """Capture registered Click requests synchronously with network/token access denied."""

    def denied(*_args, **_kwargs):
        raise AssertionError("Application network and token access prohibited")

    for name in ("connect", "connect_ex", "bind", "listen"):
        monkeypatch.setattr(socket.socket, name, denied)
    for name in ("socketpair", "create_connection", "create_server"):
        monkeypatch.setattr(socket, name, denied)
    monkeypatch.setattr(httpx.Client, "request", denied)
    monkeypatch.setattr(httpx.AsyncClient, "request", denied)
    monkeypatch.setenv("UNITY_MCP_DISABLE_TELEMETRY", "true")
    connection = importlib.import_module("cli.utils.connection")
    monkeypatch.setattr(connection, "read_local_auth_token", denied)
    calls = []

    def capture(tool, params, _config):
        calls.append((tool, copy.deepcopy(params)))
        return {"success": True}

    monkeypatch.setattr(importlib.import_module("cli.commands.physics"), "run_command", capture)
    return importlib.import_module("cli.main").cli, calls


@pytest.mark.parametrize("query,first,second", QUERIES)
@pytest.mark.parametrize("which", [0, 1])
@pytest.mark.parametrize(
    "value", ["", "x,0,0", "0,,0", "nan,0,0", "inf,0,0", "1e100,0,0", "-inf,0,0"]
)
@pytest.mark.parametrize("output_format", ["json", "text", "table"])
def test_bad_vector_has_named_diagnostic_and_no_dispatch(
    dispatch, query, first, second, which, value, output_format
):
    cli, calls = dispatch
    vectors = ["0,0,0", "1,0,0"]
    vectors[which] = value
    field = (first, second)[which]
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            output_format,
            "physics",
            query,
            f"--{first}",
            vectors[0],
            f"--{second}",
            vectors[1],
        ],
    )
    assert result.exit_code == 2, (result.exception, result.stdout, result.stderr, calls)
    assert result.stdout == ""
    assert f"--{field}" in result.stderr and "Invalid value" in result.stderr
    assert calls == []


@pytest.mark.parametrize("query,first,second", QUERIES)
@pytest.mark.parametrize("which", [0, 1])
@pytest.mark.parametrize("dimension,value", [("3d", "0,0"), ("3d", "0"), ("2d", "0")])
def test_short_vector_respects_receiver_dimension_minimum(
    dispatch, query, first, second, which, dimension, value
):
    cli, calls = dispatch
    vectors = ["0,0,0", "1,0,0"]
    vectors[which] = value
    field = (first, second)[which]
    result = CliRunner().invoke(
        cli,
        [
            "--format",
            "json",
            "physics",
            query,
            f"--{first}",
            vectors[0],
            f"--{second}",
            vectors[1],
            "--dimension",
            dimension,
        ],
    )
    assert result.exit_code == 2, (result.stdout, result.stderr, calls)
    assert result.stdout == "" and f"--{field}" in result.stderr
    assert calls == []


@pytest.mark.parametrize("query,first,second", QUERIES)
@pytest.mark.parametrize(
    "dimension,vector,expected",
    [
        (None, "0, 1e-2,-2", [0.0, 0.01, -2.0]),
        ("2d", "0,1", [0.0, 1.0]),
        ("2D", "0,1,2,3", [0.0, 1.0, 2.0, 3.0]),
        ("3d", "0,1,2,1e100", [0.0, 1.0, 2.0, 1e100]),
        ("3d", "3.4028235e38,0,0", [3.4028235e38, 0.0, 0.0]),
        ("3d", "1e-100,0,0", [1e-100, 0.0, 0.0]),
        ("2d", "0,1,1e100", [0.0, 1.0, 1e100]),
    ],
)
def test_valid_vectors_preserve_two_d_defaults_and_extra_coordinates(
    dispatch, query, first, second, dimension, vector, expected
):
    cli, calls = dispatch
    args = ["--format", "json", "physics", query, f"--{first}", vector, f"--{second}", vector]
    if dimension is not None:
        args += ["--dimension", dimension]
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 0, (result.exception, result.output)
    assert result.stderr == "" and len(calls) == 1
    tool, params = calls[0]
    assert tool == "manage_physics"
    assert params[first] == expected and params[second] == expected
    assert params["dimension"] == (dimension or "3d")


@pytest.mark.parametrize(
    "command,dimension",
    [("overlap", "2d"), ("overlap", "3d"), ("shapecast", "2d"), ("shapecast", "3d")],
)
def test_capsule_size_preserves_receiver_shape(dispatch, command, dimension):
    import json

    cli, calls = dispatch
    size = {"height": 2, "width" if dimension == "2d" else "radius": 1}
    if command == "shapecast" and dimension == "3d":
        size = 1
    args = [
        "physics",
        command,
        "--shape",
        "capsule",
        "--size",
        json.dumps(size),
        "--dimension",
        dimension,
    ]
    args += (
        ["--position", "0,0,0"]
        if command == "overlap"
        else ["--origin", "0,0,0", "--direction", "1,0,0"]
    )
    result = CliRunner().invoke(cli, args)
    assert result.exit_code == 0, result.output
    assert calls[0][1]["size"] == size


@pytest.mark.parametrize(
    "args,extra",
    [
        (["--height", "4.5", "--capsule-direction", "0"], {"height": 4.5, "capsule_direction": 0}),
        (["--point1", "0,0,0", "--point2", "0,1,2"], {"point1": [0, 0, 0], "point2": [0, 1, 2]}),
        (["--point1", "0,0,0"], None),
        (["--height", "nan"], None),
        (["--capsule-direction", "3"], None),
        (["--point1", "0,0,0", "--point2", "0,1,2", "--height", "4"], None),
    ],
)
def test_capsule_cast_geometry(dispatch, args, extra):
    cli, calls = dispatch
    result = CliRunner().invoke(
        cli,
        [
            "physics",
            "shapecast",
            "--shape",
            "capsule",
            "--size",
            "0.5",
            "--origin",
            "0,0,0",
            "--direction",
            "1,0,0",
            *args,
        ],
    )
    if extra is None:
        assert result.exit_code == 2 and not calls
    else:
        assert result.exit_code == 0, result.output
        assert all(calls[0][1][k] == v for k, v in extra.items())


@pytest.mark.parametrize("shape,size", [("box", "1,2"), ("capsule", '{"width":1,"height":2}')])
def test_two_dimensional_cast_angle(dispatch, shape, size):
    cli, calls = dispatch
    result = CliRunner().invoke(
        cli,
        [
            "physics",
            "shapecast",
            "--shape",
            shape,
            "--size",
            size,
            "--dimension",
            "2d",
            "--origin",
            "0,0",
            "--direction",
            "1,0",
            "--angle",
            "-10",
        ],
    )
    assert result.exit_code == 0, result.output
    assert calls[0][1]["angle"] == -10
