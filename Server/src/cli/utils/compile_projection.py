"""Recognize native compile requests and expose shared refresh projection to the CLI."""

from services.compile_projection import (
    bind_compile_envelope as bind_compile_target,
    project_compile_response as project_compile_response,
)


def is_compile_request(command: str, params: dict) -> bool:
    """Match RefreshUnity.ReadOption without trimming or coercing invalid values."""
    mode = params.get("compile")
    return (
        command.lower() == "refresh_unity" and isinstance(mode, str) and mode.lower() == "request"
    )
