"""Tool bindings for resources published on the calling MCP connection."""

import inspect
import json
import re
from collections.abc import Iterable
from types import FunctionType
from typing import NamedTuple
from urllib.parse import parse_qs, urlsplit
from uuid import UUID, uuid4
from weakref import WeakKeyDictionary

from fastmcp import Context, FastMCP
from fastmcp.exceptions import AuthorizationError, ToolError
from fastmcp.resources import FunctionResource, Resource, ResourceResult, ResourceTemplate
from fastmcp.resources.template import (
    FunctionResourceTemplate,
    extract_exploded_query_params,
    extract_query_params,
    template_param_key,
)
from fastmcp.resources.types import TextResource
from fastmcp.server.providers.fastmcp_provider import (
    FastMCPProviderResource,
    FastMCPProviderResourceTemplate,
)
from fastmcp.server.middleware import MiddlewareContext
from mcp_types import ReadResourceRequestParams
from pydantic import Field, PrivateAttr

from services.tools import get_unity_instance_from_context
from transport.protocol import internal_resource_catalog, internal_resource_read


class PublishedSnapshotResource(Resource):
    """An application-owned snapshot whose listing projections retain their source identity."""

    _publication_id: UUID = PrivateAttr(default_factory=uuid4)
    content: str | bytes = Field(exclude=True, repr=False)

    async def read(self) -> str | bytes:
        return self.content


_observation_callbacks = WeakKeyDictionary()


class _ObservationOwner(NamedTuple):
    binding: Resource | ResourceTemplate
    scope: str | None


_observation_owners = WeakKeyDictionary()
CATALOG_READ = "manage_tools.read_resource"
_EDITOR_READ = "selected_editor_observation"
_PACKAGED_GUIDE = "packaged_guide"
_packaged_guides = WeakKeyDictionary()
_OBSERVATION_URI_VALUES = {"evaluate_getters": "false"}


def observation_template_domain(template: FunctionResourceTemplate) -> dict | None:
    """Describe the serving callback's read-only URI expansions, or keep it native-only."""
    uri = template.uri_template
    literals = re.sub(r"\{[^{}]*\}", "", uri)
    if "?" in literals or "#" in literals:
        # The adapter accepts only options explicitly declared as query variables.
        return None
    path = set(re.findall(r"\{([\w-]+)(?:\*)?\}", uri))
    query = extract_query_params(uri)
    variables = {template_param_key(raw): raw for raw in path | query}
    repeated = extract_exploded_query_params(uri) | template._list_query_params
    parameters = inspect.signature(template.fn).parameters
    fixed, required, omitted = {}, [], []
    for name, expected in _OBSERVATION_URI_VALUES.items():
        raw = variables.get(name)
        parameter = parameters.get(name)
        default = parameter.default if parameter is not None else expected
        safe_default = (str(default).lower() if type(default) is bool else default) == expected
        if raw is None or raw in repeated or name in repeated:
            if not safe_default or raw in path:
                return None
            if raw is not None:
                omitted.append(raw)
            continue
        fixed[raw] = expected
        if raw in path or not safe_default:
            required.append(raw)
    return {
        **({"fixed_uri_variables": fixed} if fixed else {}),
        **({"required_uri_variables": required} if required else {}),
        **({"omit_uri_variables": omitted} if omitted else {}),
    }


def register_packaged_guide(server: FastMCP, guide: PublishedSnapshotResource) -> None:
    """Pin the guide published by this connection's verified Skills bundle."""
    _packaged_guides[server] = guide.model_copy()


def register_catalog_observation(
    server: FastMCP,
    uri: str,
    callback,
    *,
    readers=(CATALOG_READ,),
    inventory_reader=None,
    read_scope: str | None = None,
    **options,
) -> None:
    """Record the SDK's exact serving callback at trusted application registration."""
    if "{" in uri:
        descriptor = FunctionResourceTemplate.from_function(callback, uri, **options)
        server.add_template(descriptor)
    else:
        descriptor = FunctionResource.from_function(callback, uri, **options)
        server.add_resource(descriptor)
    callbacks = _observation_callbacks.setdefault(server, WeakKeyDictionary())
    if read_scope is not None or inventory_reader:
        versions = _observation_owners.setdefault(server, {}).setdefault(uri, {})
        versions[descriptor.key] = _ObservationOwner(descriptor.model_copy(), read_scope)
    if inventory_reader:
        readers = {*readers, inventory_reader}
    if read_scope == "editor":
        readers = {*readers, _EDITOR_READ}
    callbacks.setdefault(descriptor.fn, set()).update(
        (descriptor.key, reader) for reader in readers
    )


def connection_inventory(server: FastMCP, uri: object) -> bool:
    if not isinstance(server, FastMCP) or not isinstance(uri, str):
        return False
    versions = _observation_owners.get(server, {}).get(uri)
    return bool(versions) and all(owner.scope == "connection" for owner in versions.values())


def connection_inventory_call(server: FastMCP, name: str, params: dict) -> bool:
    """Select identity-only routing only for the registered connection inventory."""
    if name == "manage_tools" and params.get("action") == "list_instances":
        return True
    return (
        name == "read_unity_resource"
        or name == "manage_tools"
        and params.get("action") == "read_resource"
    ) and connection_inventory(server, params.get("uri"))


def editor_observation_parent(uri: str) -> str | None:
    """Return the native tool required by a projected Editor read."""
    route = uri.partition("?")[0]
    if route == "mcpforunity://editor/game-view-size":
        return "manage_editor"
    if route.startswith("mcpforunity://shader/graph/"):
        return "manage_shader"
    return None


async def unavailable_editor_observations(ctx: Context, uris: Iterable[str]) -> set[str]:
    """Find observations with known parent denials without loading an Editor catalog."""
    parents = {uri: parent for uri in uris if (parent := editor_observation_parent(uri))}
    if not parents:
        return set()
    from transport.unity_instance_middleware import UnityInstanceMiddleware

    router = next(
        (item for item in ctx.fastmcp.middleware if isinstance(item, UnityInstanceMiddleware)), None
    )
    if router is None:
        return set()
    names = set(parents.values())
    unavailable = await router.observed_unavailable_tools(ctx, names)
    discovery = getattr(ctx.fastmcp, "_tool_discovery", None)
    if discovery is not None:
        for parent in (names - unavailable).intersection(discovery.definitions):
            try:
                if await ctx.fastmcp.get_tool(parent) is None:
                    unavailable.add(parent)
            except AuthorizationError:
                unavailable.add(parent)
    return {uri for uri, parent in parents.items() if parent in unavailable}


def catalog_observation(
    server: FastMCP, binding: Resource | ResourceTemplate, reader: str = CATALOG_READ
) -> bool:
    if reader == _PACKAGED_GUIDE:
        return same_resource_binding(_packaged_guides.get(server), binding)
    # A safe static substitute or an unrelated observation cannot speak for a
    # registered inventory after readers have discovered that URI's authority.
    uri = str(binding.uri) if isinstance(binding, Resource) else binding.uri_template
    versions = _observation_owners.get(server, {}).get(uri)
    if versions is not None:
        owner = versions.get(binding.key)
        if owner is None or not same_resource_binding(owner.binding, binding):
            return False
    if reader == CATALOG_READ and type(binding) in (TextResource, PublishedSnapshotResource):
        return True
    if (
        type(binding) not in (FunctionResource, FunctionResourceTemplate)
        or type(binding.fn) is not FunctionType
    ):
        return False
    admitted = _observation_callbacks.get(server, {}).get(binding.fn, ())
    return (binding.key, reader) in admitted


def observation_uri_allowed(uri: str) -> bool:
    """Use the same expanded-URI permission floor as transport and receipt storage."""
    from services.operation_permissions import (
        OperationPermissionError,
        Permission,
        required_permissions,
    )

    if (
        not isinstance(uri, str)
        or not uri.startswith(("mcpforunity://", "skill://"))
        or "{" in uri
        or "}" in uri
    ):
        return False
    try:
        grants = required_permissions("read_unity_resource", {"uri": uri})
        return grants == {Permission.READ}
    except OperationPermissionError:
        return False


def same_resource_binding(
    selected: Resource | ResourceTemplate | None, listed: Resource | ResourceTemplate
) -> bool:
    """Match the SDK's versioned identity and its serving function or mounted server."""
    if selected is listed:
        return True
    if (
        selected is None
        or type(selected) is not type(listed)
        or selected.key != listed.key
        or selected.auth is not listed.auth
    ):
        return False
    if isinstance(selected, PublishedSnapshotResource) and isinstance(
        listed, PublishedSnapshotResource
    ):
        return (
            selected._publication_id == listed._publication_id
            and selected.content == listed.content
        )
    if type(selected) is TextResource and isinstance(listed, TextResource):
        # The stock implementation reads only this immutable text, MIME type and item metadata.
        return (
            selected.text == listed.text
            and selected.mime_type == listed.mime_type
            and selected.meta == listed.meta
        )
    if type(selected) in (FunctionResource, FunctionResourceTemplate):
        return selected.fn is getattr(listed, "fn", None)
    if type(selected) in (FastMCPProviderResource, FastMCPProviderResourceTemplate):
        original = (
            "_original_uri"
            if type(selected) is FastMCPProviderResource
            else "_original_uri_template"
        )
        return (
            selected._server is not None
            and selected._server is getattr(listed, "_server", None)
            and getattr(selected, original) == getattr(listed, original)
        )
    # Static resources can share the same URI and version across providers.
    return False


async def unavailable_inventories(ctx: Context, bindings: dict[str, str]) -> set[str]:
    """List once per request and apply each URI's own read-access policy."""
    server = ctx.fastmcp
    try:
        with internal_resource_catalog(server):
            listed = await server.list_resources()
    except AuthorizationError:
        return set(bindings)
    unavailable = set()
    for tool, uri in bindings.items():
        try:
            selected = await server.get_resource(uri)
            if (
                selected is not None
                and catalog_observation(server, selected, tool)
                and any(same_resource_binding(selected, item) for item in listed)
            ):
                await server._check_resource_access(uri)
                continue
        except AuthorizationError:
            pass
        unavailable.add(tool)
    return unavailable


async def read_listed_resource(
    ctx: Context,
    uri: str,
    label: str,
    instance: str | None,
    *,
    allow_templates: bool = False,
    reader: str = CATALOG_READ,
) -> ResourceResult:
    """Apply the connection's listing and read policies inside the enclosing tool call."""
    from services.operation_permissions import authorize_remote_resource

    if not uri.startswith(("mcpforunity://", "skill://")) or "{" in uri or "}" in uri:
        raise AuthorizationError(f"{label.capitalize()} is unavailable")
    await authorize_remote_resource(uri)
    from transport.protocol import gameobject_read_scope

    server = ctx.fastmcp
    async with gameobject_read_scope(ctx, uri):
        with internal_resource_read(server, uri, instance):
            await server._check_resource_access(uri)
            return await _read_observation(server, uri, label, allow_templates, reader, instance)


async def read_published_document(
    ctx: Context, uri: str | None, *, concrete_skill: bool = False
) -> dict:
    """Serialize the selected observation with the native resource result contract."""
    from transport.skills_extension import SKILL_URI
    from transport.unity_instance_middleware import EXPLICIT_REQUEST_INSTANCE_STATE

    skill = uri is None or concrete_skill
    reader = _PACKAGED_GUIDE if uri is None else CATALOG_READ
    if uri is None:
        uri = SKILL_URI
    instance = await ctx.get_state(EXPLICIT_REQUEST_INSTANCE_STATE if skill else "unity_instance")
    result = await read_listed_resource(
        ctx,
        uri,
        "skill document" if skill else "resource",
        instance,
        allow_templates=not skill,
        reader=reader,
    )
    return result.to_mcp_result(uri).model_dump(mode="json", by_alias=True, exclude_none=True)


async def _listed_binding(
    server: FastMCP, uri: str, label: str, allow_templates: bool
) -> Resource | ResourceTemplate:
    # Use the same concrete-first resolution as resources/read. A hidden concrete
    # resource still owns its URI and cannot be served through a listed template.
    with internal_resource_catalog(server):
        selected, exists = await server._lookup_resource(uri)
        if exists:
            published = selected is not None and any(
                same_resource_binding(selected, listed) for listed in await server.list_resources()
            )
        elif allow_templates and uri not in _observation_owners.get(server, {}):
            selected = await server.get_resource_template(uri)
            published = selected is not None and any(
                same_resource_binding(selected, listed)
                for listed in await server.list_resource_templates()
            )
        else:
            published = False
    if selected is None or not published:
        raise AuthorizationError(f"{label.capitalize()} is unavailable")
    return selected


async def _observation_binding(
    server: FastMCP, uri: str, label: str, allow_templates: bool, reader: str
):
    """Resolve metadata and validate the original URI without invoking the resource."""
    native = "Use native resources/read for this resource or its requested options."
    if not observation_uri_allowed(uri):
        raise AuthorizationError(native)
    selected = await _listed_binding(server, uri, label, allow_templates)
    if not catalog_observation(server, selected, reader):
        raise AuthorizationError(native)
    if isinstance(selected, Resource):
        return selected, None
    # The SDK can ignore undeclared options, fragments and repeated scalar values.
    parts = urlsplit(uri)
    query = parse_qs(parts.query, keep_blank_values=True)
    domain = observation_template_domain(selected)
    if (
        domain is None
        or parts.fragment
        or query.keys() - extract_query_params(selected.uri_template)
        or any(len(values) != 1 for values in query.values())
    ):
        raise AuthorizationError(native)
    params = selected.matches(uri)
    if (
        params is None
        or any(
            template_param_key(name) not in params
            for name in domain.get("required_uri_variables", ())
        )
        or any(template_param_key(name) in params for name in domain.get("omit_uri_variables", ()))
        or any(
            params.get(template_param_key(name), value) != value
            for name, value in domain.get("fixed_uri_variables", {}).items()
        )
    ):
        raise AuthorizationError(native)
    security = selected.resolve_security(server._resource_security)
    if security is not None and security.validate(params) is not None:
        raise AuthorizationError("Resource unavailable")
    return selected, params


async def can_prepare_observation(ctx: Context, uri: str, instance: str | None) -> bool:
    from services.operation_permissions import OperationPermissionError, authorize_remote_resource

    try:
        with internal_resource_read(ctx.fastmcp, uri, instance):
            await authorize_remote_resource(uri)
            await ctx.fastmcp._check_resource_access(uri)
            await _observation_binding(ctx.fastmcp, uri, "resource", True, CATALOG_READ)
    except (AuthorizationError, OperationPermissionError):
        return False
    return True


async def _read_observation(
    server: FastMCP, uri: str, label: str, allow_templates: bool, reader: str, instance: str | None
) -> ResourceResult:
    """Use native read middleware with the admitted descriptor pinned through dispatch."""
    if not observation_uri_allowed(uri):
        raise AuthorizationError(
            "Use native resources/read for this resource or its requested options."
        )

    async def read_selected(context):
        if str(context.message.uri) != uri:
            raise AuthorizationError("Resource unavailable")
        selected, params = await _observation_binding(server, uri, label, allow_templates, reader)
        if catalog_observation(server, selected, _EDITOR_READ):
            current = await context.fastmcp_context.get_state("unity_instance")
            if not instance or instance != current:
                raise AuthorizationError("Select a Unity instance to read this observation")
        if isinstance(selected, Resource):
            return await selected._read()
        return await selected._read(uri, params)

    async with Context(fastmcp=server) as read_ctx:
        context = MiddlewareContext(
            message=ReadResourceRequestParams(uri=uri),
            method="resources/read",
            fastmcp_context=read_ctx,
        )
        return await server._dispatch_component_middleware(context, read_selected)


async def read_inventory(
    ctx: Context, uri: str, label: str, *, reader: str, project_scoped: bool = True
) -> dict:
    instance = None
    if project_scoped:
        instance = await get_unity_instance_from_context(ctx)
        if not isinstance(instance, str) or not instance:
            raise ToolError(f"Select a Unity instance to read the {label}")
    result = await read_listed_resource(ctx, uri, label, instance, reader=reader)
    message = f"{label.capitalize()} did not return a single JSON object"
    if len(result.contents) != 1 or not isinstance(result.contents[0].content, str):
        raise ToolError(message)
    try:
        payload = json.loads(result.contents[0].content)
    except (ValueError, RecursionError) as error:
        raise ToolError(message) from error
    if not isinstance(payload, dict):
        raise ToolError(message)
    return payload
