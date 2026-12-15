"""Identify explicit Unity object-reference fields in bounded committed text assets."""

import json
import re

import yaml
from yaml.nodes import MappingNode, ScalarNode, SequenceNode

_HEADER = re.compile(rb"(?m)^--- !u!(\d+) &(-?\d+)(?: stripped)?\r?$")
_GUID = re.compile(r"[0-9a-fA-F]{32}")
_INLINE_REFERENCE = re.compile(
    r"[A-Za-z_][A-Za-z0-9_]{0,127}: \{fileID: -?[1-9][0-9]{0,18}, guid: [0-9a-f]{32}, type: [0-3]\}\r?$",
    re.MULTILINE,
)


def serialized_slots(data, *, required_fields=None):
    """Return field paths scoped to Unity class/local file ID. Ambiguity yields no claim."""
    # Pair admission already bounds each Git blob. Keep the smaller default for
    # broad change analysis; a pair extracts only the explicitly named fields.
    limit = 512 * 1024 if required_fields is None else 4 * 1024 * 1024
    matched = set()
    if len(data) > limit or b"guid:" not in data or not data.startswith(b"%YAML "):
        return []
    headers = list(_HEADER.finditer(data))
    seen_objects = set()
    slots = []
    for index, header in enumerate(headers):
        obj = tuple(group.decode("ascii") for group in header.groups())
        if obj in seen_objects:
            return []
        seen_objects.add(obj)
        end = headers[index + 1].start() if index + 1 < len(headers) else len(data)
        # Strip only the Unity tag/header. Compose scalar data without constructing
        # tagged objects. Reject aliases and duplicate keys instead of expanding them.
        try:
            document = data[header.end() : end]
            if required_fields is not None:
                document = document.decode("utf-8")
            tree = yaml.compose(document, Loader=getattr(yaml, "CBaseLoader", yaml.BaseLoader))
        except (yaml.YAMLError, UnicodeError, RecursionError):
            return []
        if required_fields is not None and (
            not isinstance(tree, MappingNode) or len(tree.value) != 1
        ):
            return []
        pending = [(tree, obj)]
        seen = set()
        while pending:
            node, path = pending.pop()
            if id(node) in seen or len(path) > 64:
                return []
            seen.add(id(node))
            if isinstance(node, MappingNode):
                fields = {k.value: v for k, v in node.value if isinstance(k, ScalarNode)}
                if len(fields) != len(node.value) or any(len(k) > 256 for k in fields):
                    return []
                if required_fields is not None and len(path) == 3:
                    for key, value in node.value:
                        if key.value not in required_fields:
                            continue
                        # A reproduction claim addresses exactly one plain top-level
                        # field, even across multiple objects in a scene.
                        if (
                            key.value in matched
                            or key.style
                            or key.start_mark.column != 2
                            # Match exactly this node, never similar text from
                            # another object or a YAML block scalar.
                            or not _INLINE_REFERENCE.match(document, key.start_mark.index)
                            or not isinstance(value, MappingNode)
                            or not value.flow_style
                            or value.end_mark.line != key.start_mark.line
                        ):
                            return []
                        matched.add(key.value)
                guid, file_id, kind = fields.get("guid"), fields.get("fileID"), fields.get("type")
                if (
                    (required_fields is None or (len(path) == 4 and path[-1] in matched))
                    and set(fields) == {"fileID", "guid", "type"}
                    and isinstance(kind, ScalarNode)
                    and kind.value in {"0", "1", "2", "3"}
                    and isinstance(guid, ScalarNode)
                    and _GUID.fullmatch(guid.value)
                    and isinstance(file_id, ScalarNode)
                    and re.fullmatch(r"-?[1-9][0-9]{0,18}", file_id.value)
                    and -(2**63) <= int(file_id.value) < 2**63
                ):
                    slots.append(
                        (
                            json.dumps(path, separators=(",", ":")),
                            "asset:" + guid.value.lower(),
                            file_id.value,
                        )
                    )
                pending.extend((v, (*path, k)) for k, v in fields.items())
            elif isinstance(node, SequenceNode):
                pending.extend((v, (*path, i)) for i, v in enumerate(node.value))
    return slots
