"""Serve the canonical packaged skill through the final read-only Skills extension."""

import base64
import hashlib
from importlib import metadata, resources
from inspect import signature
import json
import logging
import re
from typing import TYPE_CHECKING

from pydantic import JsonValue

from core.sdk_compatibility import is_reviewed_sdk
from core.skill_files import skill_file_mime_type
from models.response_limits import MAX_RESPONSE_BYTES, response_size

if TYPE_CHECKING:
    from fastmcp import FastMCP
    from fastmcp.server.extensions import ServerExtension
    from services.registry.action_catalog import CatalogResource

logger = logging.getLogger(__name__)
IDENTIFIER = "io.modelcontextprotocol/skills"
NAME = "unity-mcp-orchestrator"
PREFIX = "skill://" + NAME + "/"
SKILL_URI = PREFIX + "SKILL.md"
REPOSITORY = "https://github.com/ykh09242/unity-mcp"
SOURCE_REPOSITORY = "io.modelcontextprotocol.skills/sourceRepository"
SOURCE_REVISION = "io.modelcontextprotocol.skills/sourceRevision"
MAX_BUNDLE_BYTES = 24 * 1024 * 1024
MAX_SKILL_BYTES = 16 * 1024 * 1024


def _unique_object(pairs: list[tuple[str, JsonValue]]) -> dict[str, JsonValue]:
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate bundle key")
        result[key] = value
    return result


def _snapshot(
    raw: bytes,
) -> tuple[dict[str, tuple[str, str | bytes]], dict[str, JsonValue], dict[str, JsonValue]]:
    """Validate accidental corruption and metadata before any SDK publication.

    The checksum is not a signature against an actor able to rewrite the package.
    YAML/source consistency is established by the verified build-time generator.
    """
    if len(raw) > MAX_BUNDLE_BYTES:
        raise ValueError("Excessive skill bundle")
    record = json.loads(raw, object_pairs_hook=_unique_object)
    if not isinstance(record, dict) or set(record) != {"payload", "sha256"}:
        raise ValueError("Invalid bundle envelope")
    payload = record["payload"]
    if response_size(payload, max_bytes=MAX_BUNDLE_BYTES) is None:
        raise ValueError("Excessive skill metadata")
    canonical = json.dumps(
        payload, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False
    ).encode("utf-8")
    if hashlib.sha256(canonical).hexdigest() != record["sha256"]:
        raise ValueError("Skill bundle checksum mismatch")
    if (
        not isinstance(payload, dict)
        or set(payload) != {"format", "repository", "revision", "frontmatter", "files"}
        or payload["format"] != 1
        or payload["repository"] != REPOSITORY
        or not isinstance(payload["revision"], str)
        or re.fullmatch(r"[0-9a-f]{40}", payload["revision"]) is None
        or int(payload["revision"], 16) == 0
    ):
        raise ValueError("Invalid bundle provenance/format")
    frontmatter = payload["frontmatter"]
    if (
        not isinstance(frontmatter, dict)
        or frontmatter.get("name") != NAME
        or not isinstance(frontmatter.get("description"), str)
        or not 1 <= len(frontmatter["description"]) <= 1024
    ):
        raise ValueError("Invalid canonical skill frontmatter")
    files = payload["files"]
    if not isinstance(files, list) or not 1 <= len(files) <= 512:
        raise ValueError("Invalid skill file count")
    contents: dict[str, tuple[str, str | bytes]] = {}
    manifest = []
    paths: set[str] = set()
    total = 0
    for item in files:
        if not isinstance(item, dict) or set(item) != {"path", "data", "digest", "size"}:
            raise ValueError("Invalid skill file record")
        path = item["path"]
        mime_type = skill_file_mime_type(path) if isinstance(path, str) else None
        if mime_type is None or path.casefold() in paths:
            raise ValueError("Unsafe or duplicate skill path")
        paths.add(path.casefold())
        if not isinstance(item["data"], str) or type(item["size"]) is not int:
            raise ValueError("Invalid skill bytes/size")
        data = base64.b64decode(item["data"], validate=True)
        total += len(data)
        if total > MAX_SKILL_BYTES or item["size"] != len(data):
            raise ValueError("Excessive or mismatched skill size")
        if item["digest"] != "sha256:" + hashlib.sha256(data).hexdigest():
            raise ValueError("Skill digest mismatch")
        uri = PREFIX + path
        text = data.decode("utf-8", errors="strict")
        contents[uri] = (mime_type, data if mime_type == "image/svg+xml" else text)
        manifest.append({"uri": uri, "digest": item["digest"], "size": len(data)})
    if SKILL_URI not in contents:
        raise ValueError("Missing skill entry point")
    entry = {
        "uri": SKILL_URI,
        "frontmatter": frontmatter,
        "resources": sorted(manifest, key=lambda item: item["uri"]),
        "_meta": {
            SOURCE_REPOSITORY: REPOSITORY,
            SOURCE_REVISION: payload["revision"],
        },
    }
    hints = {"resultType": "complete", "ttlMs": 0, "cacheScope": "private"}
    listed = {**hints, "skills": [entry]}
    fetched = {**hints, "skill": entry}
    # Generic extension methods do not traverse the resource response-size hook.
    # Admit each full immutable projection, leaving the ordinary envelope reserve.
    if any(
        response_size(value, max_bytes=MAX_RESPONSE_BYTES - 32_768) is None
        for value in (listed, fetched)
    ):
        raise ValueError("Skill result exceeds shared response limits")
    return contents, listed, fetched


def _read_bundle() -> bytes:
    with resources.files("services").joinpath("skills_bundle.json").open("rb") as stream:
        return stream.read(MAX_BUNDLE_BYTES + 1)


def read_packaged_skill(uri: str) -> str | bytes:
    """Read an exact URI from the validated package manifest without an MCP connection."""
    contents, _, _ = _snapshot(_read_bundle())
    return contents[uri][1]


def _file_labels(uri: str, name: str, description: str) -> tuple[str, str | None]:
    return (name, description) if uri == SKILL_URI else (uri.removeprefix(PREFIX), None)


def packaged_skill_catalog() -> list["CatalogResource"]:
    """Project the validated local package manifest without advertising live resources."""
    try:
        from fastmcp.skills import GetSkillResult

        contents, _, fetched = _snapshot(_read_bundle())
        skill = GetSkillResult.model_validate(fetched).skill
    except (ImportError, OSError, ValueError, TypeError, KeyError, RecursionError):
        # A missing or invalid optional bundle leaves other offline declarations usable.
        return []
    source = skill.meta or {}
    repository, revision = str(source[SOURCE_REPOSITORY]), str(source[SOURCE_REVISION])
    files: list[CatalogResource] = []
    for uri in sorted(contents):
        name, description = _file_labels(uri, skill.frontmatter.name, skill.frontmatter.description)
        files.append(
            {
                "uri": uri,
                "name": name,
                "description": description,
                "source_repository": repository,
                "source_revision": revision,
            }
        )
    return files


def install_skills(
    server: "FastMCP", *, bundle_bytes: bytes | None = None
) -> "ServerExtension | None":
    """Install only the reviewed SDK shape and a fully admitted snapshot.

    Invalid/missing optional support leaves ordinary MCP and file installation usable.
    No request-driven paths, package downloads or live guidance sources are consulted.
    """
    try:
        if not is_reviewed_sdk(metadata.version):
            return None
        # The version-gated SDK read policy is shared with native Skills discovery.
        from fastmcp.resources import Resource
        from fastmcp.server.context import Context
        from fastmcp.server.extensions import MethodBinding, ServerExtension
        from fastmcp.skills import GetSkillResult, ListSkillsResult
        from fastmcp.skills._routing import _may_read
        from fastmcp.skills.models import GetSkillParams, ListSkillsParams
        from mcp.shared.exceptions import MCPError
        from mcp_types import INVALID_PARAMS
        from services.resource_inventory import (
            PublishedSnapshotResource,
            register_packaged_guide,
            same_resource_binding,
        )

        if not all(
            callable(value)
            for value in (
                MethodBinding,
                ServerExtension,
                Resource,
                server.get_resource,
                server._check_resource_access,
                _may_read,
                server.add_extension,
                server.add_resource,
            )
        ):
            return None
        if (
            not {"method", "params_type", "handler", "protocol_versions"}
            <= signature(MethodBinding).parameters.keys()
            or "extension" not in signature(server.add_extension).parameters
            or "resource" not in signature(server.add_resource).parameters
        ):
            return None
        if bundle_bytes is None:
            bundle_bytes = _read_bundle()
        contents, listed, fetched = _snapshot(bundle_bytes)
        # Validate the protocol projections once, before publishing any resources.
        list_result = ListSkillsResult.model_validate(listed)
        get_result = GetSkillResult.model_validate(fetched)

        async def can_discover() -> bool:
            # Mirror FastMCP's manifest visibility without reading the files. The
            # packaged skill owns concrete resources, never a template fallback.
            async with Context(fastmcp=server):
                for original in files:
                    uri = str(original.uri)
                    served = await server.get_resource(uri)
                    if not (
                        same_resource_binding(served, original)
                        and served.mime_type == original.mime_type
                        and await _may_read(server, uri)
                    ):
                        return False
            return True

        class SkillsExtension(ServerExtension):
            identifier = IDENTIFIER

            async def list_skills(self, _context, params):
                if params.cursor is not None:
                    raise MCPError(INVALID_PARAMS, "Unknown skill cursor")
                if not await can_discover():
                    return ListSkillsResult(skills=[], ttl_ms=0, cache_scope="private")
                return list_result.model_copy(deep=True)

            async def get_skill(self, _context, params):
                if params.uri != SKILL_URI or not await can_discover():
                    raise MCPError(INVALID_PARAMS, "Unknown skill URI")
                return get_result.model_copy(deep=True)

            def methods(self):
                versions = frozenset({"2026-07-28"})
                return (
                    MethodBinding("skills/list", ListSkillsParams, self.list_skills, versions),
                    MethodBinding("skills/get", GetSkillParams, self.get_skill, versions),
                )

        extension = SkillsExtension()
        files = []
        for uri, (mime_type, content) in sorted(contents.items()):
            name, description = _file_labels(
                uri, get_result.skill.frontmatter.name, get_result.skill.frontmatter.description
            )
            files.append(
                PublishedSnapshotResource(
                    uri=uri,
                    name=name,
                    description=description,
                    mime_type=mime_type,
                    content=content,
                )
            )
        # Construct/validate all public bindings and resources before publication.
        extension.methods()
    except (
        ImportError,
        AttributeError,
        metadata.PackageNotFoundError,
        OSError,
        ValueError,
        TypeError,
        KeyError,
        RecursionError,
    ):
        logger.warning(
            "Packaged Skills support unavailable; existing file-install fallback remains usable"
        )
        return None
    server.add_extension(extension)
    for resource in files:
        server.add_resource(resource)
        if str(resource.uri) == SKILL_URI:
            register_packaged_guide(server, resource)
    return extension
