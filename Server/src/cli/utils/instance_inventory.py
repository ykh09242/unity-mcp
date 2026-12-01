"""Bound and validate public local HTTP discovery before CLI presentation."""

import httpx
from pydantic import BaseModel, ConfigDict, Field, field_validator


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
