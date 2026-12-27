"""Create timestamped request tokens for bounded Editor mutation receipts."""

from time import time_ns
from uuid import uuid4


def new_mutation_token() -> str:
    """Return a 32-hex UUIDv7 with the Unix millisecond timestamp and random suffix."""
    return f"{time_ns() // 1_000_000:012x}7{uuid4().hex[13:]}"


def job_status_action(tool: str, job_id: str, unity_instance: str | None) -> dict:
    """A caller can replay just the tool and arguments, without the enclosing receipt."""
    arguments = {"action": "status", "job_id": job_id}
    if unity_instance:
        arguments["unity_instance"] = unity_instance
    return {"tool": tool, "arguments": arguments}
