"""Encoding admission for bounded JSON supplied by a user."""

from codecs import BOM_UTF8


def authored_json_bytes(data: bytes) -> bytes:
    """Accept one UTF-8 BOM before parsing, with byte limits and digests applied to the original."""
    return data.removeprefix(BOM_UTF8)
