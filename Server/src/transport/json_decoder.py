"""Native JSON decoding with the existing strict UTF-8/stdlib compatibility path."""

import json
import re
import sys
from array import array
from json.decoder import WHITESPACE
from typing import Literal, Protocol, TypeAlias

from anyio.lowlevel import checkpoint
from pydantic_core import from_json

JSONInput: TypeAlias = str | bytes | bytearray
JSONValue: TypeAlias = str | int | float | bool | None | list["JSONValue"] | dict[str, "JSONValue"]


class NativeJSONDecoder(Protocol):
    """Complete-input native JSON call used by the compatibility decoder."""

    def __call__(
        self,
        data: JSONInput,
        *,
        allow_inf_nan: Literal[True],
        allow_partial: Literal[False],
        cache_strings: Literal["keys"],
    ) -> JSONValue: ...


def _decode_stdlib(data: JSONInput, fallback_text: str | None) -> JSONValue:
    text = (
        fallback_text
        if fallback_text is not None
        else (data if isinstance(data, str) else data.decode("utf-8"))
    )
    return json.loads(text)


def decode_json(
    data: JSONInput,
    *,
    fallback_text: str | None = None,
    native_decoder: NativeJSONDecoder | None = None,
) -> JSONValue:
    """Parse complete JSON; preserve configured digit limits and fallback errors.

    Callers own preparse limits. Hub passes its already bounded text so fallback
    never repeats UTF-8 decoding or invokes a custom decode hook a second time.
    """
    if sys.get_int_max_str_digits() != sys.int_info.default_max_str_digits:
        return _decode_stdlib(data, fallback_text)
    try:
        decoder = native_decoder if native_decoder is not None else from_json
        return decoder(data, allow_inf_nan=True, allow_partial=False, cache_strings="keys")
    except ValueError:
        # Native JSON rejects accepted lone surrogates; malformed input must
        # retain the stdlib's exceptions and protocol-level classification.
        return _decode_stdlib(data, fallback_text)


_NUMBER = re.compile(r"-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?")
_STRING_CHUNK = re.compile(r'[^"\\\x00-\x1f]{1,65536}|\\(?:["\\/bfnrt]|u[0-9a-fA-F]{4})')


async def select_json_paths(
    text: str, paths: frozenset[tuple[str, ...]], *, refusal: bool = False
) -> JSONValue:
    """Scan an envelope without retaining unselected values or expanding containers."""
    decoder = json.JSONDecoder()
    # Each unselected container costs one byte, even for deeply nested input.
    # Object states are first/next/after = 0/1/2; array states = 3/4/5.
    stack = array("B")
    selected_objects: dict[int, tuple[tuple[str, ...], dict[str, JSONValue]]] = {}
    index = 0

    async def string(*, keep: bool) -> str | None:
        nonlocal index
        if not refusal:
            key, index = decoder.raw_decode(text, index)
            return key
        # Never expand an unadmitted string to its widest code point. Walk
        # escapes without decoding the payload or slicing a large substring.
        begin = index
        index += 1
        checkpoint_at = index + 65536
        while index < len(text) and text[index] != '"':
            chunk = _STRING_CHUNK.match(text, index)
            if not chunk:
                raise ValueError("Invalid JSON string")
            index = chunk.end()
            if index >= checkpoint_at:
                await checkpoint()
                checkpoint_at = index + 65536
        if index >= len(text):
            raise ValueError("Incomplete JSON string")
        index += 1
        # Even a fully escaped 4096-character supplementary ID fits here.
        if not keep or index - begin > 4096 * 12 + 2:
            return None
        return decoder.raw_decode(text, begin)[0]

    async def value(path: tuple[str, ...] | None) -> JSONValue:
        nonlocal index
        index = WHITESPACE.match(text, index).end()
        opening = text[index : index + 1]
        if opening in ("{", "["):
            index += 1
            stack.append(0 if opening == "{" else 3)
            if path is not None:
                if opening == "{":
                    selected: dict[str, JSONValue] = {}
                    selected_objects[len(stack)] = (path, selected)
                    return selected
                return []
            return None
        if refusal:
            if opening == '"':
                if path == ("method",):
                    await string(keep=False)
                    return ""
                return await string(keep=path is not None)
            if path is None and (number := _NUMBER.match(text, index)):
                index = number.end()
                return None
        result, index = decoder.raw_decode(text, index)
        return result

    result = await value(())
    steps = 0
    while stack:
        if steps == 1024:
            await checkpoint()
            steps = 0
        steps += 1
        state = stack[-1]
        is_object = state < 3
        index = WHITESPACE.match(text, index).end()
        token = text[index : index + 1]
        if token == ("}" if is_object else "]") and state in (0, 2, 3, 5):
            index += 1
            selected_objects.pop(len(stack), None)
            stack.pop()
            continue
        if state in (2, 5):
            if token != ",":
                raise ValueError("Expected JSON container delimiter")
            index += 1
            stack[-1] = 1 if is_object else 4
            continue
        key = ""
        if is_object:
            if token != '"':
                raise ValueError("Expected JSON object key")
            key = await string(keep=len(stack) in selected_objects) or ""
            index = WHITESPACE.match(text, index).end()
            if text[index : index + 1] != ":":
                raise ValueError("Expected JSON key separator")
            index += 1
        selected_object = selected_objects.get(len(stack))
        path = (*selected_object[0], key) if selected_object is not None else None
        if path not in paths:
            path = None
        stack[-1] = 2 if is_object else 5
        item = await value(path)
        if path is not None and selected_object is not None:
            selected_object[1][key] = item
    if WHITESPACE.match(text, index).end() != len(text):
        raise ValueError("Extra data after JSON value")
    return result
