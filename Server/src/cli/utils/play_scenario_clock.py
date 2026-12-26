"""Shared process clock for ordered UTC timestamps in Player launch evidence."""

import time
from typing import Final

_UTC_OFFSET_NS: Final = time.time_ns() - time.monotonic_ns()


def scenario_unix_ms() -> int:
    """Keep receipt ordering independent of subsequent system clock corrections."""
    return (_UTC_OFFSET_NS + time.monotonic_ns()) // 1_000_000
