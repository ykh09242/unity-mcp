"""Shader CLI commands for managing Unity shaders."""

import os
import re
import sys
from typing import Optional

import click

from cli.utils.config import get_config
from cli.utils.output import format_output, print_success
from cli.utils.connection import run_command, handle_unity_errors
from cli.utils.confirmation import confirm_destructive_action
from cli.utils.parsers import refuse_blank
from cli.utils.source_input import read_source_input
from cli.utils.input_errors import CLIInputError


def _shader_file_parts(path: str) -> tuple[str, str]:
    """Keep explicit non-shader paths from addressing a shader sibling."""
    name, suffix = os.path.splitext(os.path.basename(path))
    if suffix and suffix.lower() != ".shader":
        raise click.BadParameter(
            "Shader path must have a .shader extension or no extension.", param_hint="path"
        )
    return name, os.path.dirname(path) or "Assets/"


@click.group()
def shader():
    """Shader operations - create, read, update, delete shaders."""
    pass


@shader.command("read")
@click.argument("path")
@click.option(
    "--offset",
    type=click.IntRange(min=0, max=9_223_372_036_854_775_807),
    default=0,
    help="Source byte offset after the BOM.",
)
@click.option(
    "--limit",
    type=click.IntRange(min=4, max=1048576),
    default=65536,
    help="Maximum source bytes per page.",
)
@click.option(
    "--encoding",
    type=click.Choice(["text", "base64"]),
    default="text",
    help="Returned page encoding.",
)
@handle_unity_errors
def read_shader(path: str, offset: int, limit: int, encoding: str):
    """Read a shader file.

    \b
    Examples:
        unity-mcp shader read "Assets/Shaders/MyShader.shader"
    """
    config = get_config()

    # Extract name from path
    name, directory = _shader_file_parts(path)

    result = run_command(
        "manage_shader",
        {
            "action": "read",
            "name": name,
            "path": directory or "Assets/",
            "readOffset": offset,
            "readLimit": limit,
            "readEncoding": encoding,
        },
        config,
    )

    # If successful, display the contents nicely
    data = result.get("data")
    if (
        config.format != "json"
        and result.get("success")
        and isinstance(data, dict)
        and isinstance(data.get("contents"), str)
    ):
        # UTF-8 bytes: a Windows text stream would expand each LF and use its own code page.
        click.echo(result["data"]["contents"].encode("utf-8"))
    else:
        click.echo(format_output(result, config.format))
    if (
        config.format != "json"
        and result.get("success")
        and isinstance(data, dict)
        and data.get("hasMore")
    ):
        click.echo(f"More source remains; continue with --offset {data['nextOffset']}.", err=True)


@shader.command("create")
@click.argument("name")
@click.option("--path", "-p", default="Assets/Shaders", help="Directory to create shader in.")
@click.option(
    "--contents", "-c", default=None, help="Shader code (reads from stdin if not provided)."
)
@click.option(
    "--file",
    "-f",
    "file_path",
    default=None,
    type=click.Path(dir_okay=False, readable=False),
    callback=refuse_blank,
    help="Read shader code from file. Mutually exclusive with --contents.",
)
@handle_unity_errors
def create_shader(name: str, path: str, contents: Optional[str], file_path: Optional[str]):
    """Create a new shader.

    \b
    Examples:
        unity-mcp shader create "MyShader" --path "Assets/Shaders"
        unity-mcp shader create "MyShader" --file local_shader.shader
        echo "Shader code..." | unity-mcp shader create "MyShader"
    """
    config = get_config()

    # Get contents from file, option, or stdin
    if file_path is not None and contents is not None:
        raise click.UsageError("Use only one of --contents and --file.")
    if file_path is not None:
        shader_contents = read_source_input(file_path)
    elif contents is not None:
        shader_contents = contents
    else:
        # Read from stdin if available
        import sys

        if not sys.stdin.isatty():
            shader_contents = read_source_input("-")
        else:
            # Provide default shader template
            shader_contents = f"""Shader "Custom/{name}"
{{
    Properties
    {{
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo (RGB)", 2D) = "white" {{}}
    }}
    SubShader
    {{
        Tags {{ "RenderType"="Opaque" }}
        LOD 200
        
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows
        #pragma target 3.0
        
        sampler2D _MainTex;
        fixed4 _Color;
        
        struct Input
        {{
            float2 uv_MainTex;
        }};
        
        void surf (Input IN, inout SurfaceOutputStandard o)
        {{
            fixed4 c = tex2D(_MainTex, IN.uv_MainTex) * _Color;
            o.Albedo = c.rgb;
            o.Alpha = c.a;
        }}
        ENDCG
    }}
    FallBack "Diffuse"
}}
"""

    result = run_command(
        "manage_shader",
        {
            "action": "create",
            "name": name,
            "path": path,
            "contents": shader_contents,
        },
        config,
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Created shader: {path}/{name}.shader")


@shader.command("update")
@click.argument("path")
@click.option("--contents", "-c", default=None, help="New shader code.")
@click.option(
    "--file",
    "-f",
    "file_path",
    default=None,
    type=click.Path(dir_okay=False, readable=False),
    callback=refuse_blank,
    help="Read shader code from file. Mutually exclusive with --contents.",
)
@click.option(
    "--expected-sha256",
    "expected_sha256",
    default=None,
    help="SHA-256 of the file bytes you read; the update is refused if the file changed since.",
)
@handle_unity_errors
def update_shader(
    path: str, contents: Optional[str], file_path: Optional[str], expected_sha256: Optional[str]
):
    """Update an existing shader.

    \b
    Examples:
        unity-mcp shader update "Assets/Shaders/MyShader.shader" --file updated.shader
        echo "New shader code" | unity-mcp shader update "Assets/Shaders/MyShader.shader"
    """
    config = get_config()

    name, directory = _shader_file_parts(path)

    # Get contents from file, option, or stdin
    if file_path is not None and contents is not None:
        raise click.UsageError("Use only one of --contents and --file.")
    if file_path is not None:
        shader_contents = read_source_input(file_path)
    elif contents is not None:
        shader_contents = contents
    else:
        import sys

        if not sys.stdin.isatty():
            shader_contents = read_source_input("-")
        else:
            raise CLIInputError(
                "invalid_source_input",
                "No shader contents provided. Use --contents, --file, or pipe via stdin.",
            )

    if expected_sha256 is not None and not re.fullmatch(r"[0-9a-fA-F]{64}", expected_sha256):
        raise CLIInputError("invalid_expected_sha256", "--expected-sha256 must be a 64-hex digest.")
    params = {
        "action": "update",
        "name": name,
        "path": directory or "Assets/",
        "contents": shader_contents,
    }
    if expected_sha256 is not None:
        params["expectedBytesSha256"] = expected_sha256
    result = run_command("manage_shader", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Updated shader: {path}")


@shader.command("delete")
@click.argument("path")
@click.option("--force", "-f", is_flag=True, help="Skip confirmation prompt.")
@handle_unity_errors
def delete_shader(path: str, force: bool):
    """Delete a shader.

    \b
    Examples:
        unity-mcp shader delete "Assets/Shaders/OldShader.shader"
        unity-mcp shader delete "Assets/Shaders/OldShader.shader" --force
    """
    config = get_config()

    name, directory = _shader_file_parts(path)

    confirm_destructive_action("Delete", "shader", path, force)

    result = run_command(
        "manage_shader",
        {
            "action": "delete",
            "name": name,
            "path": directory or "Assets/",
        },
        config,
    )
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Deleted shader: {path}")
