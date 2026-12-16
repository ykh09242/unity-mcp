import asyncio
from concurrent.futures import ThreadPoolExecutor
from contextvars import ContextVar
import functools
import inspect
import logging
import re
import threading

import time
from html.parser import HTMLParser
from typing import Annotated, Any, Optional, Literal
from urllib.error import HTTPError, URLError
from urllib.parse import unquote, urlsplit
from urllib.request import Request, urlopen

from fastmcp import Context
from mcp.types import ToolAnnotations
from pydantic import Field

from core.config import config
from services.tools import get_unity_instance_from_context
from services.tools.response_work import response_work
from services.registry import mcp_for_unity_tool
from services.declared_action_contracts import ASSET_SEARCH_WIRE
from transport.legacy.unity_connection import get_unity_connection_pool, run_discovery
from transport.plugin_hub import PluginHub

logger = logging.getLogger("mcp-for-unity-server")

ALL_ACTIONS = ["get_doc", "get_manual", "get_package_doc", "lookup"]
MAX_QUERIES = 8
MAX_QUERY_LENGTH = 256
MAX_INPUT_LENGTH = 2048
MAX_RESPONSE_BYTES = 2 * 1024 * 1024
REQUEST_TIMEOUT_SECONDS = 30
MAX_CONCURRENT_REQUESTS = 4
MAX_CONCURRENT_FETCHES = 8
_request_slots = threading.BoundedSemaphore(MAX_CONCURRENT_REQUESTS)
_fetch_slots = threading.BoundedSemaphore(MAX_CONCURRENT_FETCHES)
_fetch_executor = ThreadPoolExecutor(
    max_workers=MAX_CONCURRENT_FETCHES, thread_name_prefix="unity-docs"
)
_request_budget: ContextVar[tuple[asyncio.Semaphore, float] | None] = ContextVar(
    "docs_budget", default=None
)


def _bounded_request(func):
    signature = inspect.signature(func)

    @functools.wraps(func)
    async def bounded(*args, **kwargs):
        values = signature.bind(*args, **kwargs).arguments
        strings = [v for key, v in values.items() if key != "ctx" and isinstance(v, str)]
        if sum(map(len, strings)) > MAX_INPUT_LENGTH or any(
            len(v) > MAX_QUERY_LENGTH
            for key, v in values.items()
            if key not in ("ctx", "queries") and isinstance(v, str)
        ):
            return {"success": False, "message": "Documentation input exceeds the request limit."}
        if not _request_slots.acquire(blocking=False):
            return {"success": False, "message": "Documentation service is busy; retry later."}
        token = _request_budget.set(
            (asyncio.Semaphore(2), time.monotonic() + REQUEST_TIMEOUT_SECONDS)
        )
        try:
            return await asyncio.wait_for(func(*args, **kwargs), REQUEST_TIMEOUT_SECONDS)
        except (asyncio.TimeoutError, TimeoutError, ConnectionError) as exc:
            return {
                "success": False,
                "message": "Documentation request exceeded its time or resource budget.",
                "error_type": type(exc).__name__,
            }
        finally:
            _request_budget.reset(token)
            _request_slots.release()

    return bounded


# ---------------------------------------------------------------------------
# Version extraction
# ---------------------------------------------------------------------------


def _extract_version(version_str: str | None) -> str | None:
    """Extract major.minor from a full Unity version string.

    Examples:
        "6000.0.38f1" -> "6000.0"
        "2022.3.45f1" -> "2022.3"
        "6000.1.0b2"  -> "6000.1"
        None           -> None
        ""             -> None
    """
    if not version_str:
        return None
    parts = version_str.split(".")
    if len(parts) < 2:
        return version_str
    second = re.sub(r"[a-zA-Z].*$", "", parts[1])
    return f"{parts[0]}.{second}"


def _valid_version(value: str) -> bool:
    return re.fullmatch(r"\d+\.\d+(?:\.\d+(?:[abfp]\d+)?(?:c\d+)?)?", value) is not None


def _version_info(version: str | None, strict: bool = False) -> dict[str, Any]:
    return {
        "requested_version": version,
        "version_source": "explicit" if version else "default",
        "selected_instance": None,
        "editor_version": None,
        "target_version": _extract_version(version),
        "resolved_version": None,
        "strict_version": strict,
        "resolution_reason": "explicit_version" if version else "no_selected_instance",
        "fallback_attempted": False,
        "fallback_used": False,
        "fallback_reason": None,
        "fallback_blocked": False,
    }


async def _resolve_version(ctx: Any, version: str | None, strict: bool) -> dict[str, Any]:
    info = _version_info(version, strict)
    if version:
        return info
    selected = await get_unity_instance_from_context(ctx)
    if not selected:
        return info
    info["selected_instance"] = selected
    info["resolution_reason"] = "instance_metadata_unavailable"
    try:
        if (config.transport_mode or "stdio").lower() == "http":
            user_id = None
            if config.http_remote_hosted:
                user_id = await get_unity_instance_from_context(ctx, "user_id")
                if not isinstance(user_id, str) or not user_id:
                    return info
            catalog = await PluginHub.get_sessions(user_id=user_id)
            target_hash = selected.rsplit("@", 1)[-1]
            matches = [s for s in catalog.sessions.values() if s.hash == target_hash]
            editor_version = matches[0].unity_version if len(matches) == 1 else None
        else:
            instance = await run_discovery(
                get_unity_connection_pool().resolve_instance, selected, force_refresh=False
            )
            editor_version = instance.unity_version
    except (ConnectionError, RuntimeError, ValueError, KeyError, AttributeError, OSError):
        return info
    if editor_version is None or editor_version == "":
        return info
    info["editor_version"] = editor_version
    if not isinstance(editor_version, str) or not _valid_version(editor_version):
        info["resolution_reason"] = "instance_version_invalid"
        return info
    info.update(
        version_source="selected_instance",
        target_version=_extract_version(editor_version),
        resolution_reason="selected_instance_metadata",
    )
    return info


def _url_version(url: str) -> str | None:
    """Establish a version only from a recognized official documentation URL."""
    try:
        # urllib may retain the raw selector while a server normalizes its path.
        # An apparent version prefix is not proof when later segments can escape
        # it. Refuse ambiguous encodings instead of guessing provider semantics.
        if re.search(r"[\x00-\x20\x7f\\]", url):
            return None
        parsed = urlsplit(url)
        decoded_path = unquote(parsed.path, errors="strict")
        if (
            re.search(r"%(?:2f|5c)", parsed.path, re.IGNORECASE)
            or "%" in decoded_path
            or "\\" in decoded_path
            or "//" in decoded_path
            or re.search(r"[\x00-\x1f\x7f]", decoded_path)
            or any(segment in (".", "..") for segment in decoded_path.split("/"))
        ):
            return None
        official = (
            parsed.scheme == "https"
            and parsed.hostname == "docs.unity3d.com"
            and parsed.username is None
            and parsed.password is None
            and parsed.port in (None, 443)
        )
    except ValueError:
        return None
    match = re.match(r"^/(\d+\.\d+)/Documentation/(?:ScriptReference|Manual)/", parsed.path)
    return match.group(1) if official and match else None


async def _fetch_editor_page(paths: list[str], info: dict[str, Any], source: str) -> dict[str, Any]:
    """Try finite page spellings and optional unversioned fallback under one budget."""
    evidence = dict(info)
    target = evidence["target_version"]
    strict = evidence["strict_version"]
    attempts = []
    final_url = None
    for route_version in [target, None] if target else [None]:
        if target and route_version is None:
            evidence["fallback_reason"] = "version_not_found"
            if strict:
                evidence["fallback_blocked"] = True
                break
            evidence["fallback_attempted"] = True
        for path in paths:
            prefix = f"{route_version}/Documentation/" if route_version else ""
            url = f"https://docs.unity3d.com/{prefix}{path}"
            try:
                status, body, final_url = await _fetch_url_full(url)
            except ConnectionError as exc:
                attempts.append({"url": url, "final_url": None, "status": None, "source": source})
                return {
                    "success": False,
                    "message": f"Could not reach docs.unity3d.com: {exc}",
                    "data": {
                        "found": False,
                        "url": None,
                        "version": evidence,
                        "attempts": attempts,
                    },
                }
            attempts.append(
                {"url": url, "final_url": final_url, "status": status, "source": source}
            )
            data = {"found": False, "url": final_url, "version": evidence, "attempts": attempts}
            if status == 404:
                continue
            if status != 200:
                return {
                    "success": False,
                    "message": f"docs.unity3d.com returned HTTP {status}.",
                    "data": data,
                }
            resolved = _url_version(final_url)
            mismatch = target is not None and resolved != target
            if mismatch and not evidence["fallback_attempted"]:
                evidence["fallback_reason"] = "redirect_version_mismatch"
            if strict and mismatch:
                evidence["fallback_blocked"] = True
                return {"success": True, "data": data}
            evidence["resolved_version"] = resolved
            evidence["fallback_used"] = mismatch
            data["found"] = True
            return {"success": True, "data": data, "body": body}
    return {
        "success": True,
        "data": {"found": False, "url": final_url, "version": evidence, "attempts": attempts},
    }


# ---------------------------------------------------------------------------
# URL construction
# ---------------------------------------------------------------------------


def _build_doc_url(
    class_name: str,
    member_name: str | None,
    version: str | None,
) -> str:
    """Build the ScriptReference URL using dot separator for members."""
    if member_name:
        page = f"{class_name}.{member_name}.html"
    else:
        page = f"{class_name}.html"

    if version:
        return f"https://docs.unity3d.com/{version}/Documentation/ScriptReference/{page}"
    return f"https://docs.unity3d.com/ScriptReference/{page}"


def _build_property_url(
    class_name: str,
    member_name: str,
    version: str | None,
) -> str:
    """Build the ScriptReference URL using dash separator (property style)."""
    page = f"{class_name}-{member_name}.html"
    if version:
        return f"https://docs.unity3d.com/{version}/Documentation/ScriptReference/{page}"
    return f"https://docs.unity3d.com/ScriptReference/{page}"


# ---------------------------------------------------------------------------
# HTTP fetch
# ---------------------------------------------------------------------------


async def _fetch_url(url: str) -> tuple[int, str]:
    """Fetch a URL and return (status_code, body_text).

    Runs urllib in an executor to avoid blocking the event loop.
    """
    status, body, _final = await _fetch_url_full(url)
    return (status, body)


async def _fetch_url_full(url: str) -> tuple[int, str, str]:
    """Fetch a URL and return (status_code, body_text, final_url).

    Like _fetch_url but also returns the final URL after any redirects.
    """
    budget = _request_budget.get()
    semaphore, deadline = budget or (
        asyncio.Semaphore(2),
        time.monotonic() + REQUEST_TIMEOUT_SECONDS,
    )

    def _do_fetch() -> tuple[int, str, str]:
        req = Request(url, headers={"User-Agent": "MCPForUnity/1.0", "Accept-Encoding": "identity"})
        try:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError("Documentation deadline exceeded")
            with urlopen(req, timeout=min(10, remaining)) as resp:
                declared = resp.headers.get("Content-Length")
                if declared and int(declared) > MAX_RESPONSE_BYTES:
                    raise ConnectionError("Documentation response exceeds size limit")
                body_bytes = bytearray()
                read = getattr(resp, "read1", resp.read)
                while True:
                    if time.monotonic() >= deadline:
                        raise TimeoutError("Documentation deadline exceeded")
                    chunk = read(min(65536, MAX_RESPONSE_BYTES + 1 - len(body_bytes)))
                    if not chunk:
                        break
                    body_bytes.extend(chunk)
                    if len(body_bytes) > MAX_RESPONSE_BYTES:
                        raise ConnectionError("Documentation response exceeds size limit")
                body = body_bytes.decode("utf-8", errors="replace")
                return (resp.status, body, resp.url)
        except HTTPError as e:
            return (e.code, "", e.geturl() or url)
        except URLError as e:
            raise ConnectionError(f"Cannot reach {url}: {e}") from e

    async with semaphore:
        if not _fetch_slots.acquire(blocking=False):
            raise ConnectionError("Documentation fetch capacity exhausted")
        try:
            future = _fetch_executor.submit(_do_fetch)
        except BaseException:
            _fetch_slots.release()
            raise
        # Keep the slot until the real worker finishes, even if the caller cancels.
        future.add_done_callback(lambda _: _fetch_slots.release())
        return await asyncio.wrap_future(future)


# ---------------------------------------------------------------------------
# HTML parser
# ---------------------------------------------------------------------------


class _UnityDocParser(HTMLParser):
    """Extracts structured data from Unity ScriptReference HTML pages."""

    def __init__(self) -> None:
        super().__init__()
        # Tracking state
        self._in_subsection = False
        self._subsection_depth = 0
        self._subsection_title: str | None = None
        self._in_signature = False
        self._in_pre = False
        self._signature_from_pre = False
        self._in_code_example = False
        self._in_param_table = False
        self._in_td = False
        self._td_class: str | None = None
        self._in_h2 = False
        self._in_p = False
        self._current_param: dict[str, str] = {}
        self._current_text: list[str] = []

        # Collected results
        self.description = ""
        self.signatures: list[str] = []
        self.parameters: list[dict[str, str]] = []
        self.returns = ""
        self.examples: list[str] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]) -> None:
        attr_dict = dict(attrs)
        classes = (attr_dict.get("class") or "").split()

        if tag == "div" and "subsection" in classes:
            self._in_subsection = True
            self._subsection_depth = 1
            self._subsection_title = None
        elif tag == "div" and self._in_subsection:
            self._subsection_depth += 1

        if tag == "div" and ("signature" in classes or "signature-CS" in classes):
            self._in_signature = True

        # Unity docs use h3 (not h2) for subsection titles
        if tag in ("h2", "h3") and self._in_subsection:
            self._in_h2 = True
            self._current_text = []

        # Signatures: capture text inside signature-CS div (no <pre> in modern docs)
        if tag == "div" and "signature-CS" in classes:
            self._in_signature = True
            self._current_text = []

        if tag == "pre":
            if "codeExampleCS" in classes:
                self._in_code_example = True
                self._current_text = []
            elif self._in_signature:
                self._in_pre = True
                self._current_text = []

        if tag == "p" and self._in_subsection:
            self._in_p = True
            self._current_text = []

        if tag == "table" and self._in_subsection:
            self._in_param_table = True

        if tag == "td" and self._in_param_table:
            self._in_td = True
            self._td_class = attr_dict.get("class", "")
            self._current_text = []

        if tag == "tr" and self._in_param_table:
            self._current_param = {}

    def handle_endtag(self, tag: str) -> None:
        if tag in ("h2", "h3") and self._in_h2:
            self._in_h2 = False
            self._subsection_title = "".join(self._current_text).strip()

        if tag == "pre":
            if self._in_code_example:
                self._in_code_example = False
                self.examples.append("".join(self._current_text).strip())
            elif self._in_pre:
                self._in_pre = False
                self.signatures.append("".join(self._current_text).strip())
                self._signature_from_pre = True  # Mark that pre already captured this

        if tag == "div" and self._in_signature:
            if not self._signature_from_pre:
                # Capture inline signature text (modern Unity docs don't use <pre>)
                text = " ".join("".join(self._current_text).split()).strip()
                # Remove "Declaration" prefix that appears inside the sig block
                if text.startswith("Declaration"):
                    text = text[len("Declaration") :].strip()
                if text:
                    self.signatures.append(text)
            self._in_signature = False
            self._signature_from_pre = False

        if tag == "p" and self._in_p:
            self._in_p = False
            text = "".join(self._current_text).strip()
            if text and self._subsection_title == "Description" and not self.description:
                self.description = text
            elif text and self._subsection_title == "Returns" and not self.returns:
                self.returns = text

        if tag == "td" and self._in_td:
            self._in_td = False
            text = "".join(self._current_text).strip()
            # Support both old ("name-collumn"/"desc-collumn") and new ("name lbl"/"desc") class names
            if self._td_class and (
                "name-collumn" in self._td_class or "name" in self._td_class.split()
            ):
                self._current_param["name"] = text
            elif self._td_class and (
                "desc-collumn" in self._td_class or "desc" in self._td_class.split()
            ):
                self._current_param["description"] = text

        if tag == "tr" and self._in_param_table:
            if self._current_param.get("name"):
                self.parameters.append(dict(self._current_param))
            self._current_param = {}

        if tag == "table" and self._in_param_table:
            self._in_param_table = False

        if tag == "div" and self._in_subsection:
            self._subsection_depth -= 1
            if self._subsection_depth <= 0:
                self._in_subsection = False

    def handle_data(self, data: str) -> None:
        if (
            self._in_h2
            or self._in_pre
            or self._in_code_example
            or self._in_p
            or self._in_td
            or self._in_signature
        ):
            self._current_text.append(data)


def _parse_unity_doc_html(html: str) -> dict[str, Any]:
    """Parse Unity ScriptReference HTML into structured data."""
    parser = _UnityDocParser()
    parser.feed(html)
    return {
        "description": parser.description,
        "signatures": parser.signatures,
        "parameters": parser.parameters,
        "returns": parser.returns,
        "examples": parser.examples,
        "see_also": [],
    }


# ---------------------------------------------------------------------------
# Manual / package doc HTML parser
# ---------------------------------------------------------------------------


class _ManualPageParser(HTMLParser):
    """Extracts content from Unity Manual / package doc HTML pages.

    These are article-style pages with h1 title, h2/h3 section headings,
    p paragraphs, and pre code blocks — simpler than ScriptReference.
    """

    def __init__(self) -> None:
        super().__init__()
        self._in_h1 = False
        self._in_heading = False
        self._in_p = False
        self._in_pre = False
        self._current_text: list[str] = []
        self._current_heading: str | None = None
        self._content_parts: list[str] = []

        # Collected results
        self.title = ""
        self.sections: list[dict[str, str]] = []
        self.code_examples: list[str] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]) -> None:
        if tag == "h1" and not self.title:
            self._in_h1 = True
            self._current_text = []
        elif tag in ("h2", "h3"):
            # Flush previous section before starting a new heading
            self._flush_section()
            self._in_heading = True
            self._current_text = []
        elif tag == "p":
            self._in_p = True
            self._current_text = []
        elif tag == "pre":
            self._in_pre = True
            self._current_text = []

    def handle_endtag(self, tag: str) -> None:
        if tag == "h1" and self._in_h1:
            self._in_h1 = False
            self.title = "".join(self._current_text).strip()

        elif tag in ("h2", "h3") and self._in_heading:
            self._in_heading = False
            self._current_heading = "".join(self._current_text).strip()
            self._content_parts = []

        elif tag == "p" and self._in_p:
            self._in_p = False
            text = "".join(self._current_text).strip()
            if text:
                self._content_parts.append(text)

        elif tag == "pre" and self._in_pre:
            self._in_pre = False
            code = "".join(self._current_text).strip()
            if code:
                self.code_examples.append(code)

    def handle_data(self, data: str) -> None:
        if self._in_h1 or self._in_heading or self._in_p or self._in_pre:
            self._current_text.append(data)

    def _flush_section(self) -> None:
        """Flush the current heading + accumulated content as a section."""
        if not self._content_parts and self._current_heading is None:
            return
        heading = self._current_heading or "Introduction"
        content = "\n".join(self._content_parts)
        self.sections.append({"heading": heading, "content": content})
        self._current_heading = None
        self._content_parts = []

    def close(self) -> None:
        self._flush_section()
        super().close()


async def _parse_page(parser, html: str) -> dict[str, Any]:
    # Even small pages may contain enough tags to block command progress.
    return await response_work(lambda: parser(html), large=True)


def _parse_manual_html(html: str) -> dict[str, Any]:
    """Parse Unity Manual or package doc HTML into structured data."""
    parser = _ManualPageParser()
    parser.feed(html)
    parser.close()
    return {
        "title": parser.title,
        "sections": parser.sections,
        "code_examples": parser.code_examples,
    }


# ---------------------------------------------------------------------------
# get_manual / get_package_doc helpers
# ---------------------------------------------------------------------------


async def _get_manual(
    slug: str, version: str | None, version_info: dict[str, Any] | None = None
) -> dict[str, Any]:
    result = await _fetch_editor_page(
        [f"Manual/{slug}.html"], version_info or _version_info(version), "manual"
    )
    data = result["data"]
    if data["found"]:
        data.update(await _parse_page(_parse_manual_html, result.pop("body")))
    elif result["success"]:
        data.update(slug=slug, suggestion="Check the slug matches the Manual page URL path.")
    return result


async def _get_package_doc(
    package: str,
    page: str,
    pkg_version: str,
) -> dict[str, Any]:
    """Fetch a Unity package documentation page."""
    url = f"https://docs.unity3d.com/Packages/{package}@{pkg_version}/manual/{page}.html"

    try:
        status, body, final_url = await _fetch_url_full(url)

        if status == 404:
            return {
                "success": True,
                "data": {
                    "found": False,
                    "package": package,
                    "page": page,
                    "suggestion": (
                        "Check that the package name, version, and page slug are correct. "
                        "Common pages: 'index', 'installation', 'whats-new'."
                    ),
                },
            }

        if status != 200:
            return {"success": False, "message": f"docs.unity3d.com returned HTTP {status}."}

        parsed = await _parse_page(_parse_manual_html, body)
        return {
            "success": True,
            "data": {
                "found": True,
                "url": final_url,
                "package": package,
                "page": page,
                "title": parsed["title"],
                "sections": parsed["sections"],
                "code_examples": parsed["code_examples"],
            },
        }

    except ConnectionError as e:
        return {
            "success": False,
            "message": f"Could not reach docs.unity3d.com: {e}",
        }


# ---------------------------------------------------------------------------
# lookup — parallel search across all doc sources
# ---------------------------------------------------------------------------

# Asset-related keywords that trigger manage_asset search in lookup
_ASSET_KEYWORDS = {
    "shader",
    "shaders",
    "material",
    "materials",
    "mat",
    "texture",
    "textures",
    "tex",
    "sprite",
    "sprites",
    "prefab",
    "prefabs",
    "mesh",
    "model",
    "font",
    "fonts",
    "lit",
    "unlit",
    "urp",
    "hdrp",
    "2d",
    "3d",
}


# Words to skip when building asset search patterns
_ASSET_STOPWORDS = {
    "in",
    "the",
    "a",
    "an",
    "to",
    "for",
    "of",
    "on",
    "with",
    "how",
    "can",
    "do",
    "i",
    "my",
    "is",
    "it",
    "this",
    "that",
    "unity",
    "objects",
    "object",
    "using",
    "receive",
    "make",
    "apply",
    "get",
    "set",
    "use",
    "create",
}

# Map keywords to Unity asset filter types
_KEYWORD_TO_FILTER_TYPE = {
    "shader": "Shader",
    "shaders": "Shader",
    "lit": "Shader",
    "unlit": "Shader",
    "material": "Material",
    "materials": "Material",
    "mat": "Material",
    "texture": "Texture2D",
    "textures": "Texture2D",
    "tex": "Texture2D",
    "sprite": "Sprite",
    "sprites": "Sprite",
    "prefab": "Prefab",
    "prefabs": "Prefab",
    "mesh": "Mesh",
    "model": "Mesh",
    "font": "Font",
    "fonts": "Font",
}


def _build_asset_search_terms(query: str) -> list[dict[str, str]]:
    """Extract meaningful search terms and infer asset filter types from query."""
    words = query.lower().replace("-", " ").replace("_", " ").split()
    terms = list(dict.fromkeys(w for w in words if w not in _ASSET_STOPWORDS and len(w) > 1))[
        :MAX_QUERIES
    ]

    types = [
        word for word in words if word in _KEYWORD_TO_FILTER_TYPE and word not in {"lit", "unlit"}
    ]
    filter_type = (
        _KEYWORD_TO_FILTER_TYPE[types[0]]
        if types
        else next(
            (_KEYWORD_TO_FILTER_TYPE[word] for word in words if word in _KEYWORD_TO_FILTER_TYPE),
            None,
        )
    )
    names = [word for word in terms if word not in _ASSET_KEYWORDS or word in {"lit", "unlit"}]
    params = {}
    if names:
        params[ASSET_SEARCH_WIRE["search_pattern"]] = " ".join(names)
    if filter_type:
        params[ASSET_SEARCH_WIRE["filter_type"]] = filter_type
    return [params] if params else []


async def _search_assets(ctx: Any, query: str) -> dict[str, Any] | None:
    """Search Unity assets if ctx has a Unity connection. Returns None if unavailable."""
    try:
        from services.tools import get_unity_instance_from_context
        from transport.unity_transport import send_with_unity_instance
        from transport.legacy.unity_connection import async_send_command_with_retry

        unity_instance = await get_unity_instance_from_context(ctx)

        search_terms = _build_asset_search_terms(query)
        if not search_terms:
            return None

        all_assets = []
        seen_paths: set[str] = set()

        async def _do_search(params: dict) -> list[dict]:
            search_params: dict[str, Any] = {"action": "search", "path": "Assets", "pageSize": 10}
            search_params.update(params)
            result = await send_with_unity_instance(
                async_send_command_with_retry,
                unity_instance,
                "manage_asset",
                search_params,
            )
            if isinstance(result, dict) and result.get("success"):
                assets = result.get("data", {}).get("assets", [])
                words = params.get(ASSET_SEARCH_WIRE["search_pattern"], "").casefold().split()
                return [
                    asset
                    for asset in assets
                    if isinstance(asset, dict)
                    and all(
                        word
                        in str(
                            asset.get("name") or asset.get("path", "").rsplit("/", 1)[-1]
                        ).casefold()
                        for word in words
                    )
                ]
            return []

        results = []
        for params in search_terms:
            results.append(await _do_search(params))

        for result in results:
            if isinstance(result, list):
                for a in result:
                    path = a.get("path", "")
                    if path and path not in seen_paths:
                        seen_paths.add(path)
                        all_assets.append(
                            {
                                "name": a.get("name", ""),
                                "path": path,
                                "type": a.get("assetType", ""),
                            }
                        )

        if all_assets:
            return {
                "source": "project_assets",
                "found": True,
                "assets": all_assets[:15],  # Cap to avoid huge payloads
            }
    except ImportError:
        pass  # Unity transport not available — skip asset search
    except Exception as e:
        logger.warning("Asset search failed (%s)", type(e).__name__)
    return None


def _should_search_assets(query: str) -> bool:
    """Check if the query likely refers to an asset (shader, material, texture, etc.)."""
    words = set(query.lower().replace("-", " ").replace("_", " ").split())
    return bool(words & _ASSET_KEYWORDS)


async def _lookup_single(
    query: str,
    version: str | None,
    package: str | None,
    pkg_version: str | None,
    ctx: Any = None,
    version_info: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """Search all doc sources for a single query."""
    # Split "Physics.Raycast" into class_name + member_name
    class_name = query
    member_name = None
    if "." in query and not query.startswith("com."):
        parts = query.rsplit(".", 1)
        class_name, member_name = parts[0], parts[1]

    # Build tasks
    tasks: list[tuple[str, Any]] = []

    # ScriptReference
    tasks.append(("script_ref", _get_doc(class_name, member_name, version, version_info)))

    # Manual — try original case first (e.g., UIE-USS-Properties-Reference),
    # then lowercase fallback if different
    original_slug = query.replace(" ", "-").replace("_", "-")
    tasks.append(("manual", _get_manual(original_slug, version, version_info)))
    lowercase_slug = original_slug.lower()
    if lowercase_slug != original_slug:
        tasks.append(("manual_lc", _get_manual(lowercase_slug, version, version_info)))

    # Package docs (if package info provided)
    if package and pkg_version:
        tasks.append(("package", _get_package_doc(package, original_slug, pkg_version)))
        if lowercase_slug != original_slug:
            tasks.append(("package_lc", _get_package_doc(package, lowercase_slug, pkg_version)))

    # Run doc tasks in parallel
    labels = [t[0] for t in tasks]
    results = await asyncio.gather(*(t[1] for t in tasks), return_exceptions=True)

    # Collect successful hits and errors
    hits = []
    errors = []
    outcomes = []
    for label, result in zip(labels, results):
        if isinstance(result, Exception):
            errors.append({"source": label, "error": str(result)})
            outcomes.append({"source": label, "success": False, "error": str(result)})
            continue
        if not isinstance(result, dict):
            continue
        data = result.get("data", {})
        outcomes.append(
            {
                "source": label,
                "success": result.get("success", False),
                **{
                    key: data[key] for key in ("found", "url", "version", "attempts") if key in data
                },
                **({"message": result["message"]} if "message" in result else {}),
            }
        )
        if not result.get("success"):
            errors.append({"source": label, "error": result.get("message", "unknown error")})
            continue
        if result.get("data", {}).get("found"):
            hits.append({"source": label, **result["data"]})

    # Auto-search project assets for asset-related queries
    if ctx and _should_search_assets(query):
        asset_result = await _search_assets(ctx, query)
        if asset_result:
            hits.append(asset_result)
            labels.append("project_assets")
            outcomes.append({"source": "project_assets", "success": True, "found": True})

    result: dict[str, Any] = {
        "query": query,
        "hits": hits,
        "sources_checked": labels,
        "source_outcomes": outcomes,
    }
    if errors and not hits:
        result["errors"] = errors
    return result


async def _lookup(
    queries: list[str],
    version: str | None,
    package: str | None,
    pkg_version: str | None,
    ctx: Any = None,
    version_info: dict[str, Any] | None = None,
) -> dict[str, Any]:
    """Search ScriptReference, Manual, and package docs in parallel.

    Supports multiple queries — all run concurrently via asyncio.gather.
    For asset-related queries (shader, material, etc.), also searches project assets.
    """
    if len(queries) > MAX_QUERIES or any(len(q) > MAX_QUERY_LENGTH for q in queries):
        return {
            "success": False,
            "message": "Documentation query count or length exceeds the limit.",
        }
    queries = list(dict.fromkeys(queries))
    # Run the bounded query set; HTTP work shares the request and service limits.
    tasks = [_lookup_single(q, version, package, pkg_version, ctx, version_info) for q in queries]
    results = await asyncio.gather(*tasks, return_exceptions=True)

    query_results = []
    for result in results:
        if isinstance(result, Exception):
            continue
        if isinstance(result, dict):
            query_results.append(result)

    all_found = [r for r in query_results if r.get("hits")]
    all_missed = [r for r in query_results if not r.get("hits")]

    return {
        "success": True,
        "data": {
            "found": len(all_found) > 0,
            "queries": [q for q in queries],
            "results": query_results,
            "summary": {
                "total": len(queries),
                "found": len(all_found),
                "missed": len(all_missed),
            },
            "suggestion": (
                "For missed queries, try:\n"
                "- get_doc with exact class name\n"
                "- get_manual with the correct page slug\n"
                "- manage_asset(action='search') for shaders, materials, prefabs"
            )
            if all_missed
            else None,
        },
    }


# ---------------------------------------------------------------------------
# MCP tool
# ---------------------------------------------------------------------------


@mcp_for_unity_tool(
    unity_target="unity_reflect",
    group="docs",
    description=(
        "Fetch official Unity documentation from docs.unity3d.com. "
        "Returns descriptions, parameter details, code examples, and caveats. "
        "Use after unity_reflect confirms a type exists, to get usage patterns, "
        "gotchas, and code examples before writing implementation code.\n\n"
        "Actions:\n"
        "- get_doc: Fetch ScriptReference docs for a class or member. Requires class_name. "
        "Optional member_name, version.\n"
        "- get_manual: Fetch a Unity Manual page. Requires slug (e.g., 'execution-order', "
        "'urp/urp-introduction'). Optional version.\n"
        "- get_package_doc: Fetch package documentation. Requires package, page, pkg_version "
        "(e.g., package='com.unity.render-pipelines.universal', page='2d-index', pkg_version='17.0').\n"
        "- lookup: Search all doc sources in parallel (ScriptReference + Manual + package docs). "
        "Requires query or queries (comma-separated). Supports batch: queries='Physics.Raycast,NavMeshAgent,Light2D' "
        "searches all in one call. Optional package + pkg_version to also search package docs."
    ),
    annotations=ToolAnnotations(
        title="Unity Docs",
        readOnlyHint=True,
        destructiveHint=False,
    ),
)
@_bounded_request
async def unity_docs(
    ctx: Context,
    action: Annotated[str, Literal[*ALL_ACTIONS], "The documentation action to perform."],
    class_name: Annotated[Optional[str], "Unity class name (e.g. 'Physics', 'Transform')."] = None,
    member_name: Annotated[Optional[str], "Method or property name to look up."] = None,
    version: Annotated[
        Optional[str],
        Field(
            description="Unity version (e.g. '6000.0.38f1' or '2022.3'). Explicit value wins; omitted/empty uses selected instance metadata, otherwise unversioned docs."
        ),
    ] = None,
    slug: Annotated[Optional[str], "Manual page slug (e.g., 'execution-order')."] = None,
    package: Annotated[
        Optional[str], "Package name (e.g., 'com.unity.render-pipelines.universal')."
    ] = None,
    page: Annotated[Optional[str], "Package doc page (e.g., 'index', '2d-index')."] = None,
    pkg_version: Annotated[Optional[str], "Package version major.minor (e.g., '17.0')."] = None,
    query: Annotated[
        Optional[str], "Single search query for lookup (class name, topic, or slug)."
    ] = None,
    queries: Annotated[
        Optional[str],
        "Comma-separated search queries for batch lookup (e.g., 'Physics.Raycast,NavMeshAgent,Light2D').",
    ] = None,
    strict_version: Annotated[
        bool,
        Field(
            description="Require the selected/explicit major.minor documentation version. Refuse unknown versions and unverifiable/different-version final URLs; disable unversioned 404 fallback. Does not govern package pkg_version or project assets."
        ),
    ] = False,
) -> dict[str, Any]:
    action_lower = action.lower()
    if action_lower not in ALL_ACTIONS:
        return {
            "success": False,
            "message": f"Unknown action '{action}'. Valid actions: {', '.join(ALL_ACTIONS)}",
        }

    query_list = []
    if action_lower == "lookup":
        query_list = [
            item.strip()
            for item in (queries.split(",") if queries else [query or ""])
            if item.strip()
        ]
        if not query_list:
            return {"success": False, "message": "lookup requires query or queries."}
        if len(query_list) > MAX_QUERIES or any(
            len(item) > MAX_QUERY_LENGTH for item in query_list
        ):
            return {
                "success": False,
                "message": "Documentation query count or length exceeds the limit.",
            }
    version_info = None
    if action_lower != "get_package_doc":
        if version and not _valid_version(version):
            return {
                "success": False,
                "error_type": "invalid_version",
                "message": "version must be a Unity major.minor or full release version.",
            }
        version_info = await _resolve_version(ctx, version, strict_version)
        if strict_version and version_info["target_version"] is None:
            return {
                "success": False,
                "error_type": "version_unavailable",
                "message": "strict_version requires an explicit version or valid selected-instance version metadata.",
                "data": {"found": False, "version": version_info, "attempts": []},
            }

    if action_lower == "get_doc":
        if not class_name:
            return {
                "success": False,
                "message": "get_doc requires class_name.",
            }
        return await _get_doc(class_name, member_name, version, version_info)

    if action_lower == "get_manual":
        if not slug:
            return {"success": False, "message": "get_manual requires slug."}
        return await _get_manual(slug, version, version_info)

    if action_lower == "get_package_doc":
        if not package or not page or not pkg_version:
            return {
                "success": False,
                "message": "get_package_doc requires package, page, and pkg_version.",
            }
        return await _get_package_doc(package, page, pkg_version)

    if action_lower == "lookup":
        # Accept single query or comma-separated queries string
        return await _lookup(query_list, version, package, pkg_version, ctx, version_info)

    return {"success": False, "message": "Unreachable"}


async def _get_doc(
    class_name: str,
    member_name: str | None,
    version: str | None,
    version_info: dict[str, Any] | None = None,
) -> dict[str, Any]:
    page = f"{class_name}.{member_name}" if member_name else class_name
    paths = [f"ScriptReference/{page}.html"]
    if member_name:
        paths.append(f"ScriptReference/{class_name}-{member_name}.html")
    result = await _fetch_editor_page(paths, version_info or _version_info(version), "script_ref")
    data = result["data"]
    if data["found"]:
        data.update(await _parse_page(_parse_unity_doc_html, result.pop("body")))
        data.update({"class": class_name, "member": member_name})
    elif result["success"]:
        data["suggestion"] = (
            "Try unity_reflect search action to verify the type name, then retry with the correct class_name."
        )
    return result
