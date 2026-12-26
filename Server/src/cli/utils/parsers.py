"""JSON and value parsing utilities for CLI commands."""

import json
import math
import re
from typing import Any, BinaryIO, Final, NoReturn

import click

from services.animator_actions import (
    GUARDED_COMMANDS,
    _batch_json_object,
    validate_batch_animation_json,
    validate_animation_envelope,
)
from cli.utils.input_errors import CLIInputError


_JSON_COMPAT_TOKENS = re.compile(r""""(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|\b(?:True|False)\b""")
MAX_JSON_INPUT_BYTES: Final = 4 * 1024 * 1024
_STDIN_CLAIM: Final = "unity_mcp.json_stdin_claim"


class _ExternalJsonText(str):
    """Validated external JSON text, retained only to redact downstream value diagnostics."""


def _json_input_error(message: str) -> NoReturn:
    raise CLIInputError("invalid_json_input", message)


def _source_marker(value: str | None) -> bool:
    return value is not None and (value == "-" or value.startswith("@"))


def _read_bounded_json(stream: BinaryIO) -> bytes:
    """Handle short reads without allocating beyond the byte limit plus one sentinel."""
    content = bytearray()
    while len(content) <= MAX_JSON_INPUT_BYTES:
        remaining = MAX_JSON_INPUT_BYTES + 1 - len(content)
        chunk = stream.read(min(65536, remaining))
        if not chunk:
            break
        if len(chunk) > remaining:
            _json_input_error("JSON input exceeds the 4 MiB byte limit.")
        content.extend(chunk)
    if len(content) > MAX_JSON_INPUT_BYTES:
        _json_input_error("JSON input exceeds the 4 MiB byte limit.")
    return bytes(content)


class NonFiniteJsonError(ValueError):
    """A JSON number cannot be encoded for dispatch, optionally with its field path."""

    def __init__(self, path: str = "$"):
        super().__init__(f"Non-finite JSON number at {path}")


def _reject_json_constant(_value: str) -> None:
    raise NonFiniteJsonError()


def _finite_json_float(value: str) -> float:
    number = float(value)
    if not math.isfinite(number):
        raise NonFiniteJsonError()
    return number


def load_finite_json(value: str, *, object_pairs_hook=None) -> Any:
    """Parse JSON while rejecting non-finite numbers at every nesting level."""
    try:
        return json.loads(
            value,
            parse_constant=_reject_json_constant,
            parse_float=_finite_json_float,
            object_pairs_hook=object_pairs_hook,
        )
    except NonFiniteJsonError as error:
        # Only failed input needs a second pass to locate the field for domain diagnostics.
        # The strict first pass also rejects non-finite values hidden by duplicate keys.
        try:
            pending = [("$", json.loads(value))]
        except (ValueError, RecursionError):
            raise error
        while pending:
            path, item = pending.pop()
            if isinstance(item, float) and not math.isfinite(item):
                raise NonFiniteJsonError(path) from error
            if isinstance(item, dict):
                pending.extend((f"{path}.{key}", child) for key, child in item.items())
            elif isinstance(item, list):
                pending.extend((f"{path}[{index}]", child) for index, child in enumerate(item))
        raise


def admit_json_inputs(**values: str | None) -> dict[str, str | None]:
    """Resolve declared CLI argument sources once, before the existing command action path.

    Call once at the callback boundary with every eligible JSON input. Nested
    parsers deliberately never call this function or expand source markers.
    """
    stdin_names = [name for name, value in values.items() if value in ("-", "@-")]
    ctx = click.get_current_context(silent=True)
    root = ctx.find_root() if ctx is not None else None
    if len(stdin_names) > 1 or stdin_names and root is not None and root.meta.get(_STDIN_CLAIM):
        _json_input_error("Only one JSON input may consume stdin per invocation.")
    # Validate every source before opening even the first file or stdin stream.
    if any(value == "@" for value in values.values()):
        _json_input_error("A JSON @file source requires a file path.")
    result = dict(values)
    for name, value in values.items():
        if not _source_marker(value):
            continue
        stdin = value in ("-", "@-")
        if stdin and root is not None:
            root.meta[_STDIN_CLAIM] = name
        try:
            with click.open_file("-" if stdin else value[1:], "rb") as stream:
                encoded = _read_bounded_json(stream)
        except CLIInputError:
            raise
        except (OSError, ValueError):
            _json_input_error(f"Cannot read JSON input for {name}.")
        try:
            text = encoded.decode("utf-8-sig")
        except UnicodeError:
            _json_input_error(f"JSON input for {name} must be UTF-8 (one leading BOM is allowed).")
        try:
            load_finite_json(text)
        except json.JSONDecodeError as error:
            _json_input_error(
                f"Invalid JSON input for {name} at line {error.lineno}, column {error.colno}."
            )
        except (ValueError, RecursionError):
            _json_input_error(f"Invalid JSON input for {name}.")
        result[name] = _ExternalJsonText(text)
    return result


def admit_raw_json_args(params: tuple[str, ...]) -> str:
    """Preserve inline Windows argument joining while excluding mixed external sources."""
    if len(params) > 1 and any(_source_marker(value) for value in params):
        _json_input_error("Use one JSON @file or stdin source, without additional params.")
    return admit_json_inputs(params=" ".join(params) if params else "{}")["params"]


def json_input_diagnostic(value: str | None, context: str, error: ValueError) -> str:
    """Keep existing inline errors but never echo values read from an external source."""
    return (
        f"Invalid JSON value for {context}." if isinstance(value, _ExternalJsonText) else str(error)
    )


def refuse_blank(_context, _parameter, value: str | None) -> str | None:
    """Option callback: Click passes "" for an explicit empty value and None for an omitted one."""
    if value is not None and not value.strip():
        raise click.BadParameter("Cannot be blank.")
    return value


def _repair_json_token(match: re.Match[str]) -> str:
    token = match.group()
    if token in ("True", "False"):
        return token.lower()
    if token.startswith('"'):
        return token

    # Convert single-quoted strings without changing their JSON escape sequences.
    contents = re.sub(
        r'\\.|"',
        lambda part: {r"\'": "'", '"': r"\""}.get(part.group(), part.group()),
        token[1:-1],
    )
    return f'"{contents}"'


def parse_value_safe(value: str, *, float_fallback: bool = True) -> Any:
    """Parse a value, trying JSON → float → string fallback.

    This is used for property values that could be JSON objects/arrays,
    numbers, or strings. Non-finite numbers exit with an input error.

    Args:
        value: The string value to parse
        float_fallback: Read text that is not JSON but that float() accepts, such as
            007, +5 or 1_000, as a number. Pass False when the target may be a string member.

    Returns:
        Parsed JSON object/array, float, or original string

    Examples:
        >>> parse_value_safe('{"x": 1}')
        {'x': 1}
        >>> parse_value_safe('3.14')
        3.14
        >>> parse_value_safe('hello')
        'hello'
        >>> parse_value_safe('007', float_fallback=False)
        '007'
    """
    try:
        return load_finite_json(value)
    except json.JSONDecodeError:
        # Try to parse as number
        try:
            number = float(value)
        except ValueError:
            # Keep as string
            return value
        if not math.isfinite(number):
            _json_input_error("Invalid value: non-finite number.")
        return number if float_fallback else value
    except (ValueError, RecursionError):
        _json_input_error("Invalid JSON value: non-finite number or excessive nesting.")


def parse_json_or_exit(
    value: str, context: str = "parameter", *, raise_nonfinite: bool = False, object_pairs_hook=None
) -> Any:
    """Parse JSON string, trying to fix common issues, or exit with error.

    Attempts to parse JSON with automatic fixes for:
    - Single quotes instead of double quotes
    - Python-style True/False instead of true/false

    Args:
        value: The JSON string to parse
        context: Description of what's being parsed (for error messages)
        raise_nonfinite: Let domain validators adapt non-finite errors to their parameter contract

    Returns:
        Parsed JSON object

    Raises:
        CLIInputError: JSON is invalid after attempting fixes.
    """
    try:
        return load_finite_json(value, object_pairs_hook=object_pairs_hook)
    except json.JSONDecodeError:
        # Try to fix common shell quoting issues (single quotes, Python bools)
        try:
            fixed = _JSON_COMPAT_TOKENS.sub(_repair_json_token, value)
            return load_finite_json(fixed, object_pairs_hook=object_pairs_hook)
        except json.JSONDecodeError as e:
            raise CLIInputError(
                "invalid_json_input",
                f"Invalid JSON for {context} at line {e.lineno}, column {e.colno}.",
                hints=(
                    'Example: --params \'{"key":"value"}\'',
                    "Tip: wrap JSON in single quotes to avoid shell escaping issues.",
                ),
            ) from None
        except (ValueError, RecursionError) as error:
            if raise_nonfinite and isinstance(error, NonFiniteJsonError):
                raise
            _json_input_error(
                f"Invalid JSON for {context}: non-finite number or excessive nesting."
            )
    except (ValueError, RecursionError) as error:
        if raise_nonfinite and isinstance(error, NonFiniteJsonError):
            raise
        _json_input_error(f"Invalid JSON for {context}: non-finite number or excessive nesting.")


def native_json_params(command, source):
    """Check guarded native fields before a JSON decoder can collapse duplicate keys."""
    from services.animator_actions import unique_animation_fields

    if command == "execute_custom_tool":
        from services.custom_command_input import custom_call

        value = load_finite_json(source, object_pairs_hook=_batch_json_object)
        custom_call(value)
        return value
    if command.lower() == "manage_animation":
        return load_finite_json(source, object_pairs_hook=unique_animation_fields)
    if command.lower() in GUARDED_COMMANDS | {
        "batch_execute",
        "batch_validate",
        "batch_apply_preview",
    }:
        value = load_finite_json(source, object_pairs_hook=_batch_json_object)
        if isinstance(value, dict):
            try:
                validate_animation_envelope(command, value)
            except ValueError as error:
                _json_input_error(str(error))
        return value
    return load_finite_json(source)


def parse_batch_commands(value):
    commands = parse_json_list_or_exit(value, "commands", object_pairs_hook=_batch_json_object)
    try:
        validate_batch_animation_json(commands)
    except ValueError as error:
        _json_input_error(str(error))
    return commands


def parse_json_dict_or_exit(
    value: str, context: str = "parameter", *, object_pairs_hook=None
) -> dict[str, Any]:
    """Parse JSON object (dict), or exit with error.

    Like parse_json_or_exit, but ensures result is a dictionary.

    Args:
        value: The JSON string to parse
        context: Description of what's being parsed (for error messages)

    Returns:
        Parsed JSON object as dictionary

    Raises:
        CLIInputError: JSON is invalid or not an object.
    """
    result = parse_json_or_exit(value, context, object_pairs_hook=object_pairs_hook)
    if not isinstance(result, dict):
        _json_input_error(
            f"Invalid JSON for {context}: expected an object, got {type(result).__name__}"
        )
    return result


def parse_json_list_or_exit(
    value: str, context: str = "parameter", *, object_pairs_hook=None
) -> list[Any]:
    """Parse JSON array (list), or exit with error.

    Like parse_json_or_exit, but ensures result is a list.

    Args:
        value: The JSON string to parse
        context: Description of what's being parsed (for error messages)

    Returns:
        Parsed JSON array as list

    Raises:
        CLIInputError: JSON is invalid or not an array.
    """
    result = parse_json_or_exit(value, context, object_pairs_hook=object_pairs_hook)
    if not isinstance(result, list):
        _json_input_error(
            f"Invalid JSON for {context}: expected an array, got {type(result).__name__}"
        )
    return result
