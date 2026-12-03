"""Create timestamped request tokens for bounded Editor mutation receipts."""

from time import time_ns
from uuid import uuid4


def new_mutation_token() -> str:
    """Return a 32-hex UUIDv7 with the Unix millisecond timestamp and random suffix."""
    return f"{time_ns() // 1_000_000:012x}7{uuid4().hex[13:]}"
