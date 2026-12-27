"""Bound and validate public local HTTP discovery before CLI presentation."""

import asyncio
import re
from collections.abc import Callable
from dataclasses import replace
from functools import partial

import httpx
from pydantic import BaseModel, ConfigDict, Field, field_validator

from cli.utils.config import CLIConfig
from cli.utils.project_context import exact_hash


class InstanceRow(BaseModel):
    # Healthy row metadata is part of the existing machine-readable listing.
    model_config = ConfigDict(strict=True, extra="allow")
    project: str = Field(min_length=1, max_length=256)
    hash: str = Field(min_length=1, max_length=256)
    session_id: str = Field(default="", max_length=256)
    unity_version: str = Field(default="", max_length=64)
    connected_at: str = Field(default="", max_length=64)

    @field_validator("*")
    @classmethod
    def printable(cls, value: str) -> str:
        if any(
            ord(c) < 32
            or 0x7F <= ord(c) <= 0x9F
            or 0xD800 <= ord(c) <= 0xDFFF
            or c in "\u2028\u2029"
            for c in value
        ):
            raise ValueError("Invalid display field")
        return value


class InstanceInventory(BaseModel):
    model_config = ConfigDict(strict=True)
    success: bool = True  # Older inventories omit the envelope flag.
    instances: list[InstanceRow] = Field(max_length=256)
    target_ready: bool = False
    selected_hash: str | None = Field(default=None, pattern=r"^[0-9a-fA-F]{16}$")
    selected_job_hash: str | None = Field(default=None, pattern=r"^(?:[0-9a-fA-F]{8}){1,2}$")

    @classmethod
    async def read(cls, response: httpx.Response) -> dict:
        # Enough for 256 registrations with fully escaped non-ASCII names and hashes.
        limit = 2 * 1024 * 1024
        if response.headers.get("Content-Encoding", "identity").lower() != "identity":
            raise ValueError("Unexpected inventory encoding")
        body = bytearray()
        async for chunk in response.aiter_bytes():
            if len(body) + len(chunk) > limit:
                raise ValueError("Inventory exceeds the response limit")
            body.extend(chunk)
        inventory = cls.model_validate_json(body)
        if not inventory.success or (inventory.target_ready and not inventory.instances):
            raise ValueError("Invalid inventory result")
        # Drop unrelated envelope fields rather than relaying server diagnostics.
        return inventory.model_dump(exclude_unset=True)


def editor_is_pinned(config: CLIConfig) -> bool:
    """Only guarded routes and full composites exclude literal-name fallback."""
    selector = config.unity_instance
    if not selector or not exact_hash(selector):
        return False
    return config.expected_project_root is not None or bool(selector.rpartition("@")[0])


def has_bound_selector(config: CLIConfig) -> bool:
    """The guarded route and complete Name@hash pairs never fall back to a name.

    A legacy peer may use a non-native hash. Its composite still matches both
    fields exactly. A bare hash can be a literal project name on that peer.
    """
    if config.expected_project_root is not None:
        return editor_is_pinned(config)
    name, _, digest = (config.unity_instance or "").rpartition("@")
    return bool(name.strip() and digest.strip())


def canonical_job_selector(config: CLIConfig) -> CLIConfig:
    """Keep composite job addresses usable by ordinary dependent commands."""
    name, _, digest = (config.unity_instance or "").rpartition("@")
    if (
        config.expected_project_root is None
        and name.strip()
        and digest != digest.lower()
        and re.fullmatch(r"(?:[0-9a-fA-F]{8}){1,2}", digest)
    ):
        return replace(config, unity_instance=f"{name}@{digest.lower()}")
    return config


def pin_wait_editor(config: CLIConfig, *, deadline: float, clock: Callable[[], float]) -> CLIConfig:
    """Resolve once, before the first dependent command, inside the caller's wait."""
    from cli.utils.connection import InventoryError, UnityCommandError, list_unity_instances

    if has_bound_selector(config):
        return canonical_job_selector(config)

    async def select():
        now = clock()
        end = min(deadline, now + config.timeout)
        inventory = partial(list_unity_instances, deadline=end, clock=clock)
        return await asyncio.wait_for(pin_editor(config, inventory, job_target=True), end - now)

    diagnostic = {}
    try:
        selected = asyncio.run(select())
        if clock() < deadline:
            return selected
    except (InventoryError, UnityCommandError) as error:
        if clock() < deadline:
            raise
        # A late inventory refusal is diagnostic evidence, not a timely answer.
        diagnostic["selection_error"] = (
            error.reason if isinstance(error, InventoryError) else error.response.get("code")
        )
    except TimeoutError:
        pass
    raise UnityCommandError(
        {
            "success": False,
            "code": "editor_selection_unavailable",
            "error": "Editor selection deadline expired before dispatch.",
            "data": {"dispatch": "not_dispatched"},
            **diagnostic,
        }
    )


async def pin_editor(config: CLIConfig, inventory, *, job_target: bool = False) -> CLIConfig:
    """Keep dependent commands on one Editor, including peers with literal-name fallback."""
    from cli.utils.connection import UnityCommandError

    def project_hash(value):
        if job_target and value and re.fullmatch("[0-9a-fA-F]{8}", value):
            return value.lower()
        return exact_hash(value)

    selector = config.unity_instance
    digest = project_hash(selector)

    def unavailable():
        return UnityCommandError(
            {
                "success": False,
                "code": "exact_editor_required",
                "error": "Select one exact Editor with --instance Name@hash before continuing.",
            }
        )

    if config.expected_project_root is not None:
        raise unavailable()
    if selector and "@" in selector:
        name, _, suffix = selector.rpartition("@")
        if job_target and name.strip() and (owner := project_hash(suffix)):
            # Keep the same exact pair on an import, which is not a job read.
            return replace(config, unity_instance=f"{name}@{owner}")
        raise unavailable()
    if not selector:
        # Only the server knows its configured default. A GET-only peer cannot
        # distinguish a sole visible Editor from a missing configured one.
        response = await inventory(config, target={})
        if job_target and "selected_job_hash" in response:
            # Explicit null is a refusal, never an invitation to try the name.
            digest = project_hash(response["selected_job_hash"])
            if not digest:
                raise unavailable()
        elif response.get("target_ready") is not True:
            raise unavailable()
        elif "selected_hash" in response:
            digest = exact_hash(response["selected_hash"])
            if not digest:
                raise unavailable()
    else:
        response = await inventory(config)
    rows = response["instances"]
    if digest:
        rows = [row for row in rows if row["hash"].lower() == digest]
    elif selector:
        rows = [row for row in rows if row["project"] == selector]
    if len(rows) != 1:
        raise unavailable()
    name, value = rows[0]["project"], rows[0]["hash"]
    if not name or project_hash(value) != value.lower():
        raise unavailable()
    if (
        job_target
        and not selector
        and "selected_job_hash" not in response
        and re.fullmatch(r"(?:[0-9a-fA-F]{8}){1,2}", name)
        and name.lower() != value.lower()
    ):
        # An older server may have selected this name for a missing hash.
        raise unavailable()
    if sum(row["hash"].lower() == value.lower() for row in response["instances"]) != 1:
        raise unavailable()
    return replace(config, unity_instance=f"{name}@{value}")
