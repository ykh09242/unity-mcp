"""No-install, conservative C# call/constant analysis.

This is a token/call analyzer, not a C# compiler. It never executes source or
claims absence of references. Overloads, dynamic expressions, cycles and absent
keys retain explicit uncertainty. Summaries propagate literal/parameter string
composition through wrappers without rereading their source at every call site.
"""

from __future__ import annotations

from bisect import bisect_left
from collections import Counter, OrderedDict, defaultdict, deque
from collections.abc import Callable, Iterable, Iterator
from contextlib import closing
from dataclasses import dataclass, field, replace
from functools import partial
from heapq import merge
from hashlib import sha256
import re
import threading
from itertools import chain
from typing import Literal, NamedTuple

import yaml
from yaml.events import (
    AliasEvent,
    MappingEndEvent,
    MappingStartEvent,
    ScalarEvent,
    SequenceEndEvent,
    SequenceStartEvent,
)

from services.reference_graph.compilation import source_for_build
from services.reference_graph.csharp_lexing import (
    CSHARP_NEWLINE,
    CSHARP_NEWLINE_CHARS,
    DELIMITER_RUN,
    STRING_PREFIX,
    scan_string,
)
from services.reference_graph.store import Edge, _hash

Expr = tuple[tuple[str, str], ...]
UNKNOWN: Expr = (("unknown", ""),)
ANALYSIS_VERSION = 41
# Limit both the semantic value and nonliteral representation before allocating
# expanded storage. Source size alone cannot bound repeated constant expansion.
MAX_EXPRESSION_CHARS = 65536
MAX_EXPRESSION_ATOMS = 4096


def _compose(expressions: Iterable[Expr]) -> Expr:
    output, literals = [], []
    size, invalid = 0, False
    for expression in expressions:
        for kind, value in expression:
            if invalid:
                continue
            size += len(value)
            if kind == "unknown" or size > MAX_EXPRESSION_CHARS:
                invalid = True
                output.clear()
                literals.clear()
            elif kind == "literal":
                if value:
                    literals.append(value)
            else:
                if len(output) + bool(literals) + 1 > MAX_EXPRESSION_ATOMS:
                    invalid = True
                    output.clear()
                    literals.clear()
                    continue
                if literals:
                    output.append(("literal", "".join(literals)))
                    literals.clear()
                output.append((kind, value))
    if invalid or len(output) + bool(literals) > MAX_EXPRESSION_ATOMS:
        return UNKNOWN
    if literals or not output:
        output.append(("literal", "".join(literals)))
    return tuple(output)


# Registry version follows the fact/analysis version. Values describe the string
# key overload; object/location/AssetReference expressions stay unresolved unless
# a later semantic provider can prove their identity.
LOADERS = {
    "UnityEngine.Resources.Load": ("resources", "single"),
    "UnityEngine.Resources.LoadAsync": ("resources", "single"),
    "UnityEngine.Resources.LoadAll": ("resources", "all"),
    "UnityEngine.AddressableAssets.Addressables.LoadAssetAsync": ("addressables", "single"),
    "UnityEngine.AddressableAssets.Addressables.LoadAssetsAsync": ("addressables", "all"),
    "UnityEngine.AddressableAssets.Addressables.InstantiateAsync": ("addressables", "single"),
    "UnityEngine.AddressableAssets.Addressables.LoadSceneAsync": ("addressables", "single"),
}
_LOADER_METHODS = frozenset(name.rpartition(".")[2] for name in LOADERS)
# Data members on the common Unity base classes can mask a project type or using alias.
_OBJECT_RECEIVERS = frozenset({"name", "hideFlags"})
_COMPONENT_RECEIVERS = _OBJECT_RECEIVERS | frozenset(
    "transform gameObject tag rigidbody rigidbody2D camera light animation constantForce renderer "
    "audio networkView collider collider2D hingeJoint particleSystem".split()
)
_BEHAVIOUR_RECEIVERS = _COMPONENT_RECEIVERS | {"enabled", "isActiveAndEnabled"}
_BUILTIN_BASE_RECEIVERS = {
    "object": frozenset(),
    "System.Object": frozenset(),
    "UnityEngine.Object": _OBJECT_RECEIVERS,
    "UnityEngine.ScriptableObject": _OBJECT_RECEIVERS,
    "UnityEngine.Component": _COMPONENT_RECEIVERS,
    "UnityEngine.Behaviour": _BEHAVIOUR_RECEIVERS,
    "UnityEngine.MonoBehaviour": _BEHAVIOUR_RECEIVERS
    | {"destroyCancellationToken", "useGUILayout", "didStart", "didAwake", "runInEditMode"},
}
_LOADER_SYMBOLS = frozenset(
    ".".join(parts[:length])
    for name in LOADERS
    for parts in [name.split(".")]
    for length in range(1, len(parts) + 1)
)
_IDENT = re.compile(r"@?[^\W\d]\w*", re.UNICODE)
_GUID = re.compile(r"^[0-9a-fA-F]{32}$")
_EXACT_ARGUMENT_TYPES = frozenset({"string", "int", "uint", "long", "ulong", "char", "bool"})
_BUILTIN_VALUE_TYPES = frozenset(
    {
        "bool",
        "byte",
        "sbyte",
        "short",
        "ushort",
        "int",
        "uint",
        "long",
        "ulong",
        "char",
        "float",
        "double",
        "decimal",
    }
)
_BUILTIN_TYPES = _BUILTIN_VALUE_TYPES | {"string", "object"}
_IMPLICIT_NUMERIC = {
    "sbyte": {"short", "int", "long", "float", "double", "decimal"},
    "byte": {"short", "ushort", "int", "uint", "long", "ulong", "float", "double", "decimal"},
    "short": {"int", "long", "float", "double", "decimal"},
    "ushort": {"int", "uint", "long", "ulong", "float", "double", "decimal"},
    "int": {"long", "float", "double", "decimal"},
    "uint": {"long", "ulong", "float", "double", "decimal"},
    "long": {"float", "double", "decimal"},
    "ulong": {"float", "double", "decimal"},
    "char": {"ushort", "int", "uint", "long", "ulong", "float", "double", "decimal"},
    "float": {"double"},
}
_TYPE_ALIASES = dict(
    zip(
        (
            "Object",
            "String",
            "Boolean",
            "Byte",
            "SByte",
            "Int16",
            "UInt16",
            "Int32",
            "UInt32",
            "Int64",
            "UInt64",
            "Char",
            "Single",
            "Double",
            "Decimal",
        ),
        (
            "object",
            "string",
            "bool",
            "byte",
            "sbyte",
            "short",
            "ushort",
            "int",
            "uint",
            "long",
            "ulong",
            "char",
            "float",
            "double",
            "decimal",
        ),
        strict=True,
    )
)


def _canonical_type(name: str) -> str:
    return _TYPE_ALIASES.get(name[15:], name) if name.startswith("global::System.") else name


_LAMBDA_PREFIXES = {"return", "async", "static", "=", "=>", "(", "[", "{", ",", "?", ":", "??"}
_TYPE_ARGUMENT_SUFFIXES = frozenset("()[]{}.,;:?>=!&|^") | {"?.", "::"}
_TYPE_PATTERN_PREFIXES = {"is", "as", "not", "case", "out", "ref", "in"}
_CONTROL = {
    "if",
    "while",
    "for",
    "foreach",
    "switch",
    "catch",
    "using",
    "lock",
    "typeof",
    "sizeof",
    "nameof",
    "default",
    "checked",
    "unchecked",
}


@dataclass(frozen=True, slots=True)
class Token:
    text: str
    line: int
    kind: str = "symbol"
    value: str | None = None
    lambda_parameter: bool = False
    static_lambda: bool = False


def _string_value(value: str, check: Callable[[], None] = lambda: None) -> str | None:
    escapes = {
        "0": "\0",
        "a": "\a",
        "b": "\b",
        "f": "\f",
        "n": "\n",
        "r": "\r",
        "t": "\t",
        "v": "\v",
        "\\": "\\",
        '"': '"',
        "'": "'",
    }
    output = []
    offset = 0
    while offset < len(value):
        check()
        char = value[offset]
        offset += 1
        if char != "\\":
            output.append(char)
            continue
        if offset == len(value):
            return None
        char = value[offset]
        offset += 1
        if char in escapes:
            output.append(escapes[char])
        elif char in ("u", "U", "x"):
            count = 4 if char == "u" else 8 if char == "U" else 0
            match = re.match(r"[0-9a-fA-F]{1,4}", value[offset:]) if not count else None
            count = count or (len(match[0]) if match else 0)
            digits = value[offset : offset + count]
            if not count or len(digits) != count or not re.fullmatch(r"[0-9a-fA-F]+", digits):
                return None
            try:
                output.append(chr(int(digits, 16)))
            except ValueError:
                return None
            offset += count
        else:
            return None
    try:
        # C# escapes denote UTF-16 code units; Python keys denote Unicode scalars.
        # Preserve supplementary characters without persisting lone surrogates.
        return "".join(output).encode("utf-16-le", "surrogatepass").decode("utf-16-le")
    except UnicodeError:
        return None


def _count_newlines(source: str, start: int, end: int, check: Callable[[], None]) -> int:
    count = 0
    for _ in CSHARP_NEWLINE.finditer(source, start, end):
        check()
        count += 1
    return count


def _read_string(
    source: str, prefix: re.Match, line: int, check: Callable[[], None]
) -> tuple[Token, int]:
    literal = scan_string(source, prefix, check)
    outer, hole, offset = literal.outer, literal.hole, literal.after
    value = None
    if literal.end is not None and not outer.dollars and outer.marker != "'":
        raw = source[literal.content : literal.end]
        if len(outer.marker) > 1:
            # Multiline raw strings have indentation semantics.
            value = raw if CSHARP_NEWLINE.search(raw) is None else None
        else:
            value = raw.replace('""', '"') if outer.verbatim else _string_value(raw, check)
    kind = "string" if hole is None else "unscanned_interpolation"
    if hole is not None:
        line += _count_newlines(source, prefix.start(), hole, check)
    return Token(source[prefix.start() : offset], line, kind, value), offset


def _tokens(source: str, check: Callable[[], None] = lambda: None) -> list[Token]:
    result = []
    offset, line = 0, 1
    while offset < len(source):
        check()
        start = offset
        char = source[offset]
        if char.isspace():
            if char in CSHARP_NEWLINE_CHARS:
                newline = CSHARP_NEWLINE.match(source, offset)
                offset = newline.end()
                line += 1
            else:
                offset += 1
            continue
        if source.startswith("//", offset) or char == "#":
            newline = CSHARP_NEWLINE.search(source, offset)
            offset = newline.start() if newline else len(source)
            continue
        if source.startswith("/*", offset):
            end = source.find("*/", offset + 2)
            offset = len(source) if end < 0 else end + 2
            line += _count_newlines(source, start, offset, check)
            continue
        prefix = STRING_PREFIX.match(source, offset) if char in "$@\"'" else None
        if prefix:
            token, offset = _read_string(source, prefix, line, check)
            result.append(token)
            line += _count_newlines(source, start, offset, check)
            continue
        if char == "$":
            # A run without a string delimiter is invalid. Consume it once.
            offset = DELIMITER_RUN.match(source, offset).end()
            result.append(Token("$", line))
            continue
        match = _IDENT.match(source, offset)
        if match:
            offset = match.end()
            spelling = match[0]
            name = spelling.lstrip("@")
            # Escaped type keywords name user types. Keep them distinct from CLR aliases.
            result.append(
                Token(
                    spelling
                    if spelling.startswith("@")
                    and name in (_BUILTIN_TYPES | {"this", "base", "switch"})
                    else name,
                    line,
                    "id",
                )
            )
            continue
        pair = source[offset : offset + 2]
        if pair in ("=>", "::", "?.", "??", "<=", ">=", "<<"):
            offset += 2
            result.append(Token(pair, line))
        else:
            offset += 1
            result.append(Token(char, line))
    return result


def _pairs(tokens: list[Token], check: Callable[[], None] = lambda: None) -> dict[int, int]:
    stack, result = [], {}
    closes = {")": "(", "}": "{", "]": "["}
    for i, token in enumerate(tokens):
        check()
        if token.text in ("(", "{", "["):
            stack.append((token.text, i))
        elif token.text in closes and stack and stack[-1][0] == closes[token.text]:
            _, start = stack.pop()
            result[start], result[i] = i, start
    return result


def _split(
    tokens: list[Token],
    separator: str,
    check: Callable[[], None] = lambda: None,
    *,
    expression: bool = False,
) -> list[list[Token]]:
    result, start, depth = [], 0, 0
    for i, token in enumerate(tokens):
        check()
        if token.text in ("(", "[", "{"):
            depth += 1
        elif token.text in (")", "]", "}"):
            depth -= 1
        elif token.text in ("<", ">") and (not expression or token.kind == "type_delimiter"):
            depth += 1 if token.text == "<" else -1
        elif token.text == separator and depth == 0:
            result.append(tokens[start:i])
            start = i + 1
    return result + [tokens[start:]] if tokens else []


def _qualified_name(tokens: list[Token], check: Callable[[], None]) -> str:
    """Bind each constructed type in a qualified name by its declaration arity."""
    parts = []
    i = 0
    while i < len(tokens):
        check()
        if tokens[i].kind != "id":
            return ""
        parts.append(tokens[i].text)
        i += 1
        if i < len(tokens) and tokens[i].text == "<" and tokens[i].kind == "type_delimiter":
            depth, arity = 1, 1
            i += 1
            while i < len(tokens) and depth:
                check()
                text = tokens[i].text
                if text == "," and depth == 1:
                    arity += 1
                depth += (text in ("<", "(", "[")) - (text in (">", ")", "]"))
                i += 1
            if depth:
                return ""
            parts.append(f"`{arity}")
        if i == len(tokens):
            return "".join(parts)
        if tokens[i].text not in (".", "::"):
            return ""
        parts.append(tokens[i].text)
        i += 1
    return ""


def _expression(
    tokens: list[Token],
    scope: str,
    parameters: tuple[str, ...],
    locals_: frozenset[str] = frozenset(),
    import_scope: str = "",
    check: Callable[[], None] = lambda: None,
    depth: int = 0,
    binding: Callable[[str], Expr | None] | None = None,
) -> Expr:
    check()
    if depth >= 128:
        return UNKNOWN
    while tokens and tokens[0].text == "(" and _pairs(tokens, check).get(0) == len(tokens) - 1:
        tokens = tokens[1:-1]
        depth += 1
        if depth >= 128:
            return UNKNOWN
    parts = _split(tokens, "+", check, expression=True)
    if len(parts) > 1:
        return _compose(
            _expression(part, scope, parameters, locals_, import_scope, check, depth + 1, binding)
            for part in parts
        )
    if len(tokens) == 1 and tokens[0].kind == "string":
        return (("literal", tokens[0].value),) if tokens[0].value is not None else UNKNOWN
    if name := _qualified_name(tokens, check):
        if tokens[0].lambda_parameter or name.partition(".")[0] in locals_:
            return UNKNOWN
        if len(tokens) == 1 or tokens[1].text != "::":
            if tokens[0].text in parameters:
                return (("parameter", name),) if len(tokens) == 1 else UNKNOWN
            if binding is not None and (value := binding(tokens[0].text)) is not None:
                return value if len(tokens) == 1 else UNKNOWN
        return (("symbol", scope + "|" + name + "|" + import_scope),)
    return UNKNOWN


@dataclass(frozen=True, slots=True)
class Call:
    name: str
    arguments: tuple[Expr, ...]
    line: int
    scope: str
    method: str
    shadowed_receiver: bool = False
    import_scope: str = ""
    argument_names: tuple[str, ...] = ()
    argument_types: tuple[str, ...] = ()
    target_type: str = ""
    receiver_fields: tuple[str, ...] = ()
    local_function: str = ""
    receiver_types: tuple[tuple[str, str], ...] = ()
    type_arguments: tuple[str, ...] = ()
    has_instance: bool = False


@dataclass(frozen=True, slots=True)
class Method:
    identity: str
    name: str
    parameters: tuple[str, ...]
    calls: tuple[int, ...]
    parameter_types: tuple[str, ...] = ()
    defaults: tuple[Expr | None, ...] = ()
    type_parameters: tuple[str, ...] = ()
    static_access: str = ""
    constraints: tuple[tuple[str, str], ...] = ()
    import_scope: str = ""
    instance_member: bool = False
    inherited_access: str = ""


@dataclass(frozen=True, slots=True)
class ClassDeclaration:
    name: str
    identity: str
    scope: str
    import_scope: str
    base: str
    base_arity: int
    members: dict[str, str] = field(default_factory=dict)
    partial: bool = False


@dataclass(frozen=True, slots=True)
class Facts:
    owner: str
    path: str
    usings: tuple[str, ...]
    aliases: dict[str, str]
    types: tuple[str, ...]
    constants: dict[str, Expr]
    methods: tuple[Method, ...]
    calls: tuple[Call, ...]
    imports: dict[str, dict] = field(default_factory=dict)
    version: int = ANALYSIS_VERSION
    build: dict = field(default_factory=dict)
    diagnostics: tuple[dict, ...] = ()
    partial_fields: tuple[str, ...] = ()
    local_constants: dict[str, Expr] = field(default_factory=dict)
    classes: tuple[ClassDeclaration, ...] = ()

    def field_symbol(self, name: str) -> str:
        # Referenced assemblies can expose identically named types, but cannot share members.
        return f"field:{self.build.get('assembly', '')}|{name}"

    @classmethod
    def from_dict(cls, data: dict) -> Facts:
        return cls(
            data["owner"],
            data["path"],
            tuple(data["usings"]),
            data["aliases"],
            tuple(data["types"]),
            {key: tuple(tuple(atom) for atom in expr) for key, expr in data["constants"].items()},
            tuple(
                Method(
                    item["identity"],
                    item["name"],
                    tuple(item["parameters"]),
                    tuple(item["calls"]),
                    tuple(item.get("parameter_types", ())),
                    tuple(
                        None if expr is None else tuple(tuple(atom) for atom in expr)
                        for expr in item.get("defaults", ())
                    ),
                    tuple(item.get("type_parameters", ())),
                    item.get("static_access", ""),
                    tuple(tuple(pair) for pair in item.get("constraints", ())),
                    item.get("import_scope", ""),
                    item.get("instance_member", False),
                    item.get("inherited_access", ""),
                )
                for item in data["methods"]
            ),
            tuple(
                Call(
                    item["name"],
                    tuple(tuple(tuple(atom) for atom in expr) for expr in item["arguments"]),
                    item["line"],
                    item["scope"],
                    item["method"],
                    item.get("shadowed_receiver", False),
                    item.get("import_scope", ""),
                    tuple(item.get("argument_names", ())),
                    tuple(item.get("argument_types", ())),
                    item.get("target_type", ""),
                    tuple(item.get("receiver_fields", ())),
                    item.get("local_function", ""),
                    tuple(tuple(scope) for scope in item.get("receiver_types", ())),
                    tuple(item.get("type_arguments", ())),
                    item.get("has_instance", False),
                )
                for item in data["calls"]
            ),
            data.get("imports", {}),
            data.get("version", 1),
            data.get("build", {}),
            tuple(data.get("diagnostics", ())),
            tuple(data.get("partial_fields", ())),
            {key: tuple(map(tuple, expr)) for key, expr in data.get("local_constants", {}).items()},
            tuple(ClassDeclaration(**part) for part in data.get("classes", ())),
        )


@dataclass(frozen=True, slots=True)
class _Scope:
    stop: int
    name: str
    kind: str
    type_id: str
    partial_types: tuple[str, ...]
    inherited_types: tuple[tuple[str, str], ...] = ()


def _type_identity(parent, name, tokens, declaration, end, pairs, owner, check):
    separator = "." if parent.kind == "namespace" else "+"
    identity = (parent.type_id + separator if parent.type_id else "") + name
    # An enclosing generic or file-local type also distinguishes its nested partial types.
    if end < len(tokens) and tokens[end].text == "<":
        position, arity = end + 1, 1
        while position < len(tokens) and tokens[position].text not in (">", "{", ";"):
            check()
            if tokens[position].text == "[":
                position = pairs.get(position, position)
            elif tokens[position].text == ",":
                arity += 1
            position += 1
        identity += f"`{arity}"
    modifier = declaration - 1
    while modifier >= 0 and tokens[modifier].kind == "id":
        check()
        if tokens[modifier].text == "file":
            return owner + "|" + identity
        modifier -= 1
    return identity


def _base_class(tokens, start, end, pairs, check):
    # Only the first type in a class base list may be its base class. Skip
    # primary-constructor parameters and ignore constraints on type parameters.
    while start < end:
        check()
        if tokens[start].text == "where":
            break
        if tokens[start].text == ":":
            start += 1
            name = []
            while start < end and tokens[start].kind == "id" and tokens[start].text != "where":
                check()
                name.append(tokens[start].text)
                start += 1
                if start == end or tokens[start].text not in (".", "::"):
                    break
                name.append(tokens[start].text)
                start += 1
            arity = 0
            if start < end and tokens[start].text == "<":
                depth, arity = 1, 1
                start += 1
                while start < end and depth:
                    check()
                    token = tokens[start].text
                    if token == "," and depth == 1:
                        arity += 1
                    depth += (token == "<") - (token == ">")
                    start = pairs.get(start, start) + 1 if token in ("(", "[") else start + 1
            if start < end and tokens[start].text not in (",", "where", "("):
                return "?", 0
            return "".join(name) or "?", arity
        start = pairs.get(start, start) + 1 if tokens[start].text in ("(", "[") else start + 1
    return "", 0


def _variable_declarators(tokens, name, pairs, generic_ends, check):
    """Yield names and initializer ends, skipping commas inside nested expressions."""
    while name + 1 < len(tokens) and tokens[name].kind == "id":
        end = name + 1
        if tokens[end].text not in ("=", ",", ";"):
            return
        while end < len(tokens):
            check()
            text = tokens[end].text
            if text == ";":
                yield name, end
                return
            if text == "}":
                return
            if (
                text == ","
                and end + 2 < len(tokens)
                and tokens[end + 1].kind == "id"
                and tokens[end + 2].text in ("=", ",", ";")
            ):
                yield name, end
                break
            end = max(end, pairs.get(end, end), generic_ends.get(end, end)) + 1
        name = end + 1


def _body_end(tokens, start, pairs, check):
    if tokens[start].text == "{":
        return pairs.get(start, start)
    end = start + 1
    while end < len(tokens) and tokens[end].text != ";":
        check()
        end = max(end, pairs.get(end, end)) + 1
    return end


def _embedded_statement_end(tokens, start, pairs, ends, check):
    """Find the inclusive end without recursing through nested control statements."""
    parents = []
    while start < len(tokens):
        check()
        word = tokens[start].text
        if start not in ends:
            child = start + 1
            following = tokens[child].text if child < len(tokens) else ""
            if (
                word in ("for", "foreach", "if", "while", "switch", "lock", "fixed", "using")
                and following == "("
            ):
                if child not in pairs:
                    return None
                parents.append((start, word))
                start = pairs[child] + 1
                continue
            if (
                word in ("do", "try")
                or word in ("unsafe", "checked", "unchecked")
                and following == "{"
                or word == "await"
                and following in ("foreach", "using")
            ):
                parents.append((start, word))
                start = child
                continue
            end = pairs.get(start) if word == "{" else _body_end(tokens, start - 1, pairs, check)
            if end is None or end >= len(tokens):
                return None
            ends[start] = end
        end = ends[start]
        while parents:
            check()
            parent, kind = parents.pop()
            after = end + 1
            tail = tokens[after].text if after < len(tokens) else ""
            if kind == "if" and tail == "else":
                parents.append((parent, "else"))
                start = after + 1
                break
            if kind == "do":
                closing = pairs.get(after + 1)
                if (
                    tail != "while"
                    or closing is None
                    or closing + 1 >= len(tokens)
                    or tokens[closing + 1].text != ";"
                ):
                    return None
                end = closing + 1
            if kind == "try" and tail in ("catch", "finally"):
                handler = after + 1
                if handler < len(tokens) and tokens[handler].text == "(":
                    handler = pairs.get(handler, len(tokens)) + 1
                if handler < len(tokens) and tokens[handler].text == "when":
                    handler = pairs.get(handler + 1, len(tokens)) + 1
                if handler >= len(tokens) or tokens[handler].text != "{":
                    return None
                parents.append((parent, "try" if tail == "catch" else "finally"))
                start = handler
                break
            ends[parent] = end
        else:
            return end
    return None


def _loop_variables(tokens, start, pairs, generic_ends, statement_ends, check):
    """Identify loop declarations and their enclosing statement intervals."""
    opening = start + 1
    closing = pairs.get(opening)
    if closing is None or tokens[opening].text != "(" or closing + 1 >= len(tokens):
        return
    body = closing + 1
    end = _embedded_statement_end(tokens, body, pairs, statement_ends, check)
    if end is None:
        return
    position = opening + 1
    if tokens[start].text == "foreach":
        while position < closing and tokens[position].text != "in":
            check()
            position = max(position, pairs.get(position, position)) + 1
        variable = position - 1
        if position < closing and variable > opening + 1 and tokens[variable].kind == "id":
            yield variable, body, end
    else:
        while position < closing and tokens[position].text not in ("=", ";"):
            check()
            if (
                position > opening + 1
                and tokens[position].kind == "id"
                and (
                    tokens[position - 1].kind == "id"
                    or tokens[position - 1].text in (">", "?", "]", "*")
                )
                and tokens[position + 1].text in ("=", ",", ";")
            ):
                for variable, _ in _variable_declarators(
                    tokens, position, pairs, generic_ends, check
                ):
                    yield variable, opening + 1, end
                return
            position = max(position, pairs.get(position, position)) + 1


def parse_csharp(
    owner: str,
    path: str,
    source: str,
    *,
    context: dict | None = None,
    check: Callable[[], None] = lambda: None,
) -> Facts:
    check()
    source, build, build_issues = source_for_build(source, context, check=check)
    diagnostics = list(build_issues)
    tokens = _tokens(source, check)
    pairs = _pairs(tokens, check)
    type_arguments = _type_argument_openings(tokens, pairs, check) if "<" in source else {}
    generic_ends = {opening: close for close, opening in type_arguments.items()}
    for close, opening in type_arguments.items():
        check()
        for position in (opening, close):
            tokens[position] = Token(tokens[position].text, tokens[position].line, "type_delimiter")
    root_scope = _Scope(len(tokens), "", "namespace", "", ())
    scopes = [root_scope] * len(tokens)
    import_scopes = [""] * len(tokens)
    imports = {"": {"namespace": "", "usings": [], "statics": [], "aliases": {}}}
    active_imports = []
    types, usings, aliases, constants = [], [], {}, {}
    active = [root_scope]
    partial_bodies = {}
    class_bodies = {}
    classes = []
    for i, token in enumerate(tokens):
        check()
        if token.kind == "unscanned_interpolation":
            diagnostics.append(
                {
                    "reason": "interpolation_expression_not_analyzed",
                    "line": token.line,
                    "hint": "Inspect this interpolated string for asset loader calls.",
                }
            )
        while active[-1].stop <= i:
            active.pop()
        while active_imports and active_imports[-1][0] <= i:
            active_imports.pop()
        import_scope = active_imports[-1][1] if active_imports else ""
        import_scopes[i] = import_scope
        parent = scopes[i] = active[-1]
        scope = parent.name
        if token.text in ("namespace", "class", "struct", "record") and i + 1 < len(tokens):
            if i and tokens[i - 1].text == "record" and token.text in ("class", "struct"):
                continue
            start = i + 1
            if token.text == "record" and tokens[start].text in ("class", "struct"):
                start += 1
            if (
                start >= len(tokens)
                or tokens[start].kind != "id"
                or (i and tokens[i - 1].text in (":", ","))
            ):
                continue
            end = start
            while end < len(tokens) and tokens[end].text not in ("{", ";", "(", ":", "<"):
                check()
                end += 1
            name = "".join(t.text for t in tokens[start:end])
            if not name:
                continue
            if token.text == "namespace":
                full = type_id = (scope + "." if scope else "") + name
            else:
                type_id = _type_identity(parent, name, tokens, i, end, pairs, owner, check)
                full = type_id.rpartition("|")[2].replace("+", ".")
            header = end
            while end < len(tokens) and tokens[end].text not in ("{", ";"):
                check()
                end += 1
            if end < len(tokens):
                stop = pairs.get(end, len(tokens)) if tokens[end].text == "{" else len(tokens)
                partial_types = parent.partial_types
                if token.text != "namespace" and i and tokens[i - 1].text == "partial":
                    partial_types = (type_id, *partial_types)
                    if tokens[end].text == "{":
                        partial_bodies[end] = type_id
                inherited_types = parent.inherited_types
                if token.text != "namespace":
                    types.append(full)
                    base, arity = _base_class(tokens, header, end, pairs, check)
                    part = ClassDeclaration(
                        full,
                        type_id,
                        scope,
                        import_scope,
                        base,
                        arity,
                        partial=end in partial_bodies,
                    )
                    classes.append(part)
                    if tokens[end].text == "{":
                        class_bodies[end] = part
                    if base or type_id in partial_types:
                        inherited_types = ((full, type_id), *inherited_types)
                else:
                    identity = str(i)
                    imports[identity] = {
                        "usings": [],
                        "statics": [],
                        "aliases": {},
                        "namespace": full,
                        "parent": import_scope,
                    }
                    active_imports.append((stop, identity))
                active.append(
                    _Scope(stop, full, token.text, type_id, partial_types, inherited_types)
                )
        elif token.text == "using" and parent.kind == "namespace":
            end = i + 1
            while end < len(tokens) and tokens[end].text not in (";", "(", "{"):
                check()
                end += 1
            parts = tokens[i + 1 : end]
            if end < len(tokens) and tokens[end].text == ";" and parts:
                value = "".join(t.text for t in parts)
                if "=" in value:
                    name, target = value.split("=", 1)
                    imports[import_scope]["aliases"][name] = (
                        _qualified_name(parts[2:], check) or target
                    )
                elif parts[0].text == "static":
                    imports[import_scope]["statics"].append(
                        _qualified_name(parts[1:], check) or "".join(t.text for t in parts[1:])
                    )
                else:
                    imports[import_scope]["usings"].append(value)
                if i and tokens[i - 1].text == "global":
                    diagnostics.append(
                        {"reason": "global_using_not_propagated", "line": token.line}
                    )
    usings, aliases = imports[""]["usings"], imports[""]["aliases"]
    candidates = []
    bare_arguments = set()
    declarations = {}
    block = -1
    block_parents = {}
    blocks = []
    constant_ends = {}
    member_constants = set()
    bindings = defaultdict(dict)
    loop_ranges = defaultdict(list)
    statement_ends = {}
    scoped_declarations = set()
    indexer_parameters, accessor_bodies = {}, []
    instance_bodies = {}

    def has_static_modifier(position):
        while position > 0:
            check()
            position -= 1
            text = tokens[position].text
            if text == "static":
                return True
            if text in {"{", "}", ";", "=>"}:
                break
            position = min(position, pairs.get(position, position))
        return False

    parameter_positions = set()
    local_functions = defaultdict(dict)
    arm_arrows = (
        _switch_arm_arrows(tokens, pairs, generic_ends, check) if "switch" in source else set()
    )
    lambda_headers = (
        _mark_lambda_parameters(tokens, pairs, type_arguments, arm_arrows, check)
        if "=>" in source
        else set()
    )
    for i, token in enumerate(tokens):
        check()
        if token.text == "{":
            block_parents[i] = block
            block = i
        elif token.text == "}" and block != -1:
            block = block_parents[block]
        blocks.append(block)
        if token.text in ("for", "foreach"):
            for variable, first, last in _loop_variables(
                tokens, i, pairs, generic_ends, statement_ends, check
            ):
                scoped_declarations.add(variable)
                ranges = loop_ranges[tokens[variable].text]
                # A nested interval with the same spelling is covered by its outer interval.
                if not ranges or first > ranges[-1][1]:
                    ranges.append((first, last))
        if (
            token.text == "this"
            and i + 1 in pairs
            and tokens[i + 1].text == "["
            and scopes[i].kind != "namespace"
            and pairs.get(block) == scopes[i].stop
        ):
            after = pairs[i + 1] + 1
            if after < len(tokens) and tokens[after].text in ("{", "=>"):
                parameters = tuple(_parameter_names(tokens[i + 1 : after], check))
                parameter_positions.update(range(i + 1, after))
                if tokens[after].text == "{":
                    indexer_parameters[after] = parameters
                else:
                    instance_bodies[after] = True
                    accessor_bodies.append(
                        (after, _body_end(tokens, after, pairs, check), parameters, None)
                    )
        elif (
            token.text in ("get", "set", "init", "add", "remove")
            and i + 1 < len(tokens)
            and tokens[i + 1].text in ("{", "=>")
            and scopes[i].kind != "namespace"
            and pairs.get(block_parents.get(block)) == scopes[i].stop
            and (block in indexer_parameters or block > 0 and tokens[block - 1].kind == "id")
            and tokens[i - 1].text
            in ("{", "}", ";", "]", "public", "protected", "internal", "private", "readonly")
        ):
            parameters = indexer_parameters.get(block, ())
            if token.text != "get":
                parameters = (*parameters, "value")
            instance_bodies[i + 1] = not has_static_modifier(block)
            accessor_bodies.append(
                (i + 1, _body_end(tokens, i + 1, pairs, check), parameters, None)
            )
        elif (
            token.text == "=>"
            and i
            and tokens[i - 1].kind == "id"
            and i - 1 not in lambda_headers
            and pairs.get(block) == scopes[i].stop
            and scopes[i].kind != "namespace"
        ):
            instance_bodies[i] = not has_static_modifier(i)
            accessor_bodies.append((i, _body_end(tokens, i, pairs, check), (), None))
        if token.text == "const" and i + 1 < len(tokens) and tokens[i + 1].text == "string":
            member = scopes[i].kind != "namespace" and pairs.get(block) == scopes[i].stop
            for position, end in _variable_declarators(tokens, i + 2, pairs, generic_ends, check):
                constant_ends[position] = end
                if member:
                    member_constants.add(position)
                else:
                    names = bindings[tokens[position].text]
                    names[block] = position if block not in names else -1
        if token.text != "(" or i not in pairs or i in lambda_headers or i in parameter_positions:
            continue
        name_end = i - 1
        if name_end >= 0 and tokens[name_end].text == ">":
            name_end = type_arguments.get(i - 1, 0) - 1
        if name_end < 0 or tokens[name_end].kind != "id" or tokens[name_end].text in _CONTROL:
            continue
        start = name_end
        while (
            start >= 2
            and tokens[start - 1].text in (".", "::", "?.")
            and tokens[start - 2].kind == "id"
        ):
            check()
            start -= 2
        name = "".join(t.text for t in tokens[start : name_end + 1])
        end = pairs[i]
        after = end + 1
        constraints = []
        while after < len(tokens) and tokens[after].text == "where":
            if after + 2 >= len(tokens) or tokens[after + 2].text != ":":
                break
            variable = tokens[after + 1].text
            start_constraint = after + 3
            after = start_constraint
            while after < len(tokens) and tokens[after].text not in ("where", "{", "=>", ";"):
                check()
                parameter_positions.add(after)
                after += 1
            for part in _split(tokens[start_constraint:after], ",", check):
                constraints.append((variable, "".join(token.text for token in part)))
        is_definition = (
            after < len(tokens)
            and tokens[after].text in ("{", "=>")
            and after not in arm_arrows
            and "." not in name
            and name not in {"new", "this", "base"}
            and not (start > 0 and tokens[start - 1].text in {"new", ".", "::", "?."})
            and not (
                name == "when"
                and (
                    start > 0
                    and tokens[start - 1].text in {"catch", ")"}
                    or block > 0
                    and tokens[block - 1].text == "switch"
                )
            )
        )
        if is_definition:
            for position in range(i, end + 1):
                check()
                parameter_positions.add(position)
            parameters, parameter_types, defaults = [], [], []
            for part in _split(tokens[i + 1 : end], ",", check):
                check()
                pieces = _split(part, "=", check)
                before_default = pieces[0]
                names = [t.text for t in before_default if t.kind == "id"]
                parameters.append(names[-1] if names else "?")
                parameter_types.append("".join(t.text for t in before_default[:-1]))
                defaults.append(
                    _expression(
                        pieces[1], scopes[i].name, (), import_scope=import_scopes[i], check=check
                    )
                    if len(pieces) == 2
                    else None
                )
            stop = _body_end(tokens, after, pairs, check)
            identity = owner + ":" + str(i)
            method_name = (scopes[i].name + "." if scopes[i].name else "") + name
            if scopes[i].kind == "namespace" or pairs.get(block) != scopes[i].stop:
                # The same block owns calls before and after this declaration.
                # Its symbol cannot collide with type members or other documents.
                method_name = f"local:{owner}:{block}:{name}"
                local_functions[name][block] = method_name
            declarations[i] = (
                identity,
                method_name,
                tuple(parameters),
                after,
                stop,
                tuple(parameter_types),
                tuple(defaults),
                _method_type_arguments(tokens, i, type_arguments, check),
                tuple(constraints),
            )
        else:
            candidates.append((i, name, start, end, block))
            # A bare argument after a comma uses a name; it does not declare a
            # comma-separated local/field. Inspect only this call's top level.
            position = i + 1
            while position < end:
                check()
                if (
                    tokens[position].kind == "id"
                    and tokens[position - 1].text == ","
                    and tokens[position + 1].text in (",", ")")
                ):
                    bare_arguments.add(position)
                position = max(position, pairs.get(position, position)) + 1
    method_ranges = sorted(declarations.values(), key=lambda item: item[3])
    local_names = {}
    inside_body = [None] * len(tokens)
    bodies = [(method[3], method[4], method[2], method) for method in method_ranges]
    # Claim each token for its innermost callable body. Names introduced in
    # a local function cannot shadow an import in the enclosing method.
    for body in sorted([*bodies, *accessor_bodies], key=lambda item: item[0], reverse=True):
        check()
        start, stop, parameters, method = body
        # Accessors have no callable wrapper signature. Their parameters can
        # shadow fields and receivers, but cannot supply a known key.
        names = set() if method else set(parameters)
        if tokens[start].text == "{":
            for parameter in parameters:
                # A nested function can capture this value. It cannot turn it
                # into a constant with the same spelling from the class.
                bindings[parameter][start] = -1
        for i in range(start + 1, min(stop, len(tokens))):
            check()
            if inside_body[i] is not None:
                continue
            inside_body[i] = body
            if (
                i in constant_ends
                or i in parameter_positions
                or i in scoped_declarations
                or i in bare_arguments
                or i in lambda_headers
                or tokens[i].lambda_parameter
            ):
                continue
            if (
                i + 1 < len(tokens)
                and tokens[i].kind == "id"
                and (
                    tokens[i - 1].kind == "id"
                    or tokens[i - 1].text in (">", "]", "}", "?", "*", ",", ")")
                )
                and tokens[i - 1].text not in ("return", "throw", "await", "new")
                and tokens[i + 1].text
                in (
                    "=",
                    ";",
                    ",",
                    ")",
                    "=>",
                    "in",
                    "&",
                    "|",
                    "?",
                    "when",
                    ":",
                    "}",
                    "]",
                    "and",
                    "or",
                )
            ):
                type_end = i - 2 if tokens[i - 1].text == "?" else i - 1
                if (
                    type_end >= 1
                    and (
                        tokens[type_end].kind == "id"
                        and tokens[type_end - 1].text in ("{", ";", "}", ".", "::")
                        or tokens[type_end].text == ">"
                    )
                    and tokens[i + 1].text in ("=", ",", ";")
                ):
                    # A plain variable masks a field or constant only in its block.
                    bindings[tokens[i].text][blocks[i]] = -1
                    for variable, _ in _variable_declarators(tokens, i, pairs, generic_ends, check):
                        scoped_declarations.add(variable)
                        bindings[tokens[variable].text][blocks[i]] = -1
                else:
                    names.add(tokens[i].text)
            if tokens[i].text == "var" and i + 1 in pairs and tokens[i + 1].text == "(":
                # Tuple designations and nested patterns are not type names.
                # Keep their names uncertain for this method, just like other
                # local bindings; do not guess a constant or static receiver.
                for position in range(i + 2, pairs[i + 1]):
                    check()
                    if tokens[position].kind == "id":
                        names.add(tokens[position].text)
        tainted = set()
        for i in range(start + 1, min(stop, len(tokens) - 2)):
            check()
            if tokens[i].text in parameters and (
                tokens[i - 1].text in ("ref", "out")
                or tokens[i + 1].text == "="
                and tokens[i + 2].text != "="
                or tokens[i + 1].text in ("+", "-", "?", "??")
                and tokens[i + 2].text == "="
            ):
                tainted.add(tokens[i].text)
        for i in range(start + 1, min(stop, len(tokens) - 1)):
            check()
            if tokens[i].text == "=" and tokens[i - 1].text == ")" and tokens[i + 1].text != "=":
                opening = pairs.get(i - 1, i)
                tainted.update(
                    token.text for token in tokens[opening + 1 : i - 1] if token.text in parameters
                )
        local_names[start] = frozenset(names | tainted)
    fields = defaultdict(set)
    partial_fields = set()
    delimiters = []
    initializer_bodies = set()
    modifiers = set()
    static_access = {}
    instance_members = set()
    inherited_access = {}
    for i in range(1, len(tokens) - 1):
        check()
        if class_bodies:
            previous = i - 1
            if previous in pairs:
                if pairs[previous] > previous:
                    delimiters.append(previous)
                elif delimiters:
                    delimiters.pop()
        body = delimiters[-1] if delimiters and delimiters[-1] in class_bodies else None
        inherited_member = False
        if body is not None:
            if tokens[i - 1].text in ("{", "}", ";"):
                modifiers.clear()
            if tokens[i].text in ("private", "protected", "internal", "public", "static"):
                modifiers.add(tokens[i].text)
            if tokens[i].text in ("=", "=>"):
                initializer_bodies.add(body)
            elif tokens[i].text in (";", ","):
                initializer_bodies.discard(body)
            parameter_list = generic_ends.get(i + 1, i) + 1
            if (
                parameter_list in declarations
                and "static" not in modifiers
                and tokens[i].kind == "id"
            ):
                instance_members.add(declarations[parameter_list][0])
            if parameter_list in declarations:
                inherited_access[declarations[parameter_list][0]] = (
                    "inherited"
                    if "public" in modifiers
                    or "protected" in modifiers
                    and "private" not in modifiers
                    else "assembly"
                    if "internal" in modifiers or "protected" in modifiers
                    else ""
                )
            if parameter_list in declarations and "static" in modifiers:
                identity = declarations[parameter_list][0]
                static_access[identity] = (
                    "public"
                    if "public" in modifiers
                    else "internal"
                    if "internal" in modifiers and "private" not in modifiers
                    else "type"
                )
            inherited_member = tokens[i].kind == "id" and (
                tokens[i - 1].text in ("class", "struct", "record", "interface", "enum")
                or parameter_list < len(tokens)
                and tokens[parameter_list].text == "("
            )
        if (
            not inside_body[i]
            and i not in bare_arguments
            and i not in scoped_declarations
            and i not in parameter_positions
            and i not in lambda_headers
            and not tokens[i].lambda_parameter
            and tokens[i].kind == "id"
            and (tokens[i - 1].kind == "id" or tokens[i - 1].text in (">", "]", "?", "*", ",", ")"))
            and tokens[i - 1].text
            not in (
                "return",
                "throw",
                "await",
                "new",
                "using",
                "namespace",
                "class",
                "struct",
                "record",
            )
            and tokens[i + 1].text in ("=", ";", "{", "=>", ",")
        ):
            # String constants remain resolvable as key expressions, while every
            # member constant can be the receiver of a user-defined extension method.
            if i not in constant_ends:
                fields[scopes[i].type_id].add(tokens[i].text)
            if body is not None and body not in initializer_bodies:
                if body in partial_bodies:
                    partial_fields.add(partial_bodies[body] + "." + tokens[i].text)
                inherited_member = True
        if inherited_member and body not in initializer_bodies:
            if "public" in modifiers or "protected" in modifiers and "private" not in modifiers:
                access = "inherited"
            elif "internal" in modifiers or "protected" in modifiers:
                access = "assembly"
            else:
                access = "private"
            members = class_bodies[body].members
            name = tokens[i].text
            members[name] = access if members.get(name, access) == access else "mixed"

    def lexical_binding(position, name):
        if ranges := loop_ranges.get(name):
            index = bisect_left(ranges, (position + 1,)) - 1
            if index >= 0 and position <= ranges[index][1]:
                return UNKNOWN
        if name in bindings:
            visible = bindings[name]
            block = blocks[position]
            # Top-level statements cannot introduce locals into an enclosed type.
            while pairs.get(block) != scopes[position].stop:
                check()
                if block in visible:
                    declaration = visible[block]
                    if 0 <= declaration < position:
                        return (("local", str(declaration)),)
                    return UNKNOWN
                if block == -1:
                    break
                block = block_parents[block]
        if name in fields[scopes[position].type_id]:
            return UNKNOWN
        return None

    local_constants = {}
    for position, end in constant_ends.items():
        check()
        scope = scopes[position].name
        body = inside_body[position]
        # A constant initializer cannot read a method parameter.
        blocked = local_names[body[0]] | set(body[2]) if body else frozenset()
        expression = _expression(
            tokens[position + 2 : end],
            scope,
            (),
            blocked,
            import_scopes[position],
            check,
            binding=partial(lexical_binding, position),
        )
        if position in member_constants:
            constants[(scope + "." if scope else "") + tokens[position].text] = expression
        else:
            # Outside a recognized body an untracked binding could hide a member or type.
            if body is None and any(kind == "symbol" for kind, _ in expression):
                expression = UNKNOWN
            local_constants[str(position)] = expression
    # A local function can capture the enclosing receiver until a static boundary.
    for header, declaration in declarations.items():
        start, identity = declaration[3], declaration[0]
        if declaration[1].startswith("local:"):
            enclosing = inside_body[header]
            instance_bodies[start] = bool(
                enclosing
                and instance_bodies.get(enclosing[0])
                and not tokens[header].static_lambda
                and not has_static_modifier(header)
            )
        else:
            instance_bodies[start] = identity in instance_members and identity not in static_access

    calls, method_calls = [], defaultdict(list)
    for i, name, start, end, block in candidates:
        check()
        body = inside_body[i]
        method = body[3] if body else None
        parameters = method[2] if method else ()
        identity = method[0] if method else ""
        scope = scopes[i]
        locals_ = local_names[body[0]] if body else frozenset()
        binding = partial(lexical_binding, i)
        receiver = name.partition(".")[0]
        argument_parts, argument_names = [], []
        for part in _split(tokens[i + 1 : end], ",", check, expression=True):
            named = len(part) >= 2 and part[0].kind == "id" and part[1].text == ":"
            argument_names.append(part[0].text if named else "")
            argument_parts.append(part[2:] if named else part)
        parameter_types = dict(zip(parameters, method[5])) if method else {}
        local_function = ""
        if name in local_functions:
            visible = local_functions[name]
            while block not in visible and block != -1:
                check()
                block = block_parents[block]
            local_function = visible.get(block, "")
        method_types = _method_type_arguments(tokens, i, type_arguments, check)
        call = Call(
            name,
            tuple(
                _expression(
                    part,
                    scope.name,
                    parameters,
                    locals_,
                    import_scopes[i],
                    check,
                    binding=binding,
                )
                for part in argument_parts
            ),
            tokens[start].line,
            scope.name,
            identity,
            # A member chain can start at a call/index/parenthesized expression.
            # Keep that receiver uncertainty when only its trailing identifiers
            # fit the name grammar; Resources.Load must not become a static call.
            tokens[start].lambda_parameter
            or start > 0
            and tokens[start - 1].text in (".", "?.")
            or (receiver in locals_ or receiver in parameters or binding(receiver) is not None)
            and tokens[start].text != "global",
            import_scopes[i],
            tuple(argument_names),
            tuple(_argument_type(part, parameter_types) for part in argument_parts),
            method_types[0] if len(method_types) == 1 else "",
            tuple(type_id + "." + receiver for type_id in scope.partial_types)
            if scope.partial_types and "." in name and "::" not in receiver
            else (),
            local_function,
            scope.inherited_types if "." in name and _IDENT.fullmatch(receiver) else (),
            method_types,
            bool(body and instance_bodies.get(body[0]) and not tokens[i].static_lambda),
        )
        method_calls[identity].append(len(calls))
        calls.append(call)
    methods = tuple(
        Method(
            m[0],
            m[1],
            m[2],
            tuple(method_calls[m[0]]),
            m[5],
            m[6],
            m[7],
            static_access.get(m[0], ""),
            m[8],
            import_scopes[m[3]],
            m[0] in instance_members and m[0] not in static_access,
            inherited_access.get(m[0], ""),
        )
        for m in method_ranges
    )
    check()
    return Facts(
        owner,
        path,
        tuple(usings),
        aliases,
        tuple(types),
        constants,
        methods,
        tuple(calls),
        imports,
        build=build,
        diagnostics=tuple(diagnostics),
        partial_fields=tuple(sorted(partial_fields)),
        local_constants=local_constants,
        classes=tuple(classes),
    )


def _type_argument_openings(
    tokens: list[Token], pairs: dict[int, int], check: Callable[[], None]
) -> dict[int, int]:
    """Recognize complete type lists before applying expression disambiguation."""
    # Parse suffixes right to left so nested and qualified types reuse their
    # already-known ends. Trying each '<' independently rescans deep generics.
    types, suffixes, argument_lists, candidates = {}, {}, {}, {}
    size = len(tokens)
    for i in range(size - 1, -1, -1):
        check()
        token = tokens[i]
        end = i + 1
        if token.text == "<":
            if end in argument_lists:
                candidates[i] = argument_lists[end]
            continue
        if token.text in ("?", "*", "["):
            if token.text == "[":
                while end < size and tokens[end].text == ",":
                    check()
                    end += 1
                if end == size or tokens[end].text != "]":
                    continue
                end += 1
            suffixes[i] = suffixes.get(end, end)
            continue
        if token.kind == "id":
            if end in candidates:
                end = candidates[end] + 1
            if end < size and tokens[end].text in (".", "::"):
                if end + 1 not in types:
                    continue
                end = types[end + 1]
        elif token.text == "(" and i in pairs:
            # A tuple type has at least two elements, each with an optional name.
            close = pairs[i]
            elements = 0
            while end in types and end < close:
                check()
                end = types[end]
                elements += 1
                if end < close and tokens[end].kind == "id":
                    end += 1
                if end >= close or tokens[end].text != ",":
                    break
                end += 1
                if end == close:
                    break
            if elements < 2 or end != close or tokens[close - 1].text == ",":
                continue
            end += 1
        else:
            continue
        end = types[i] = suffixes.get(end, end)
        if end < size and tokens[end].text == ">":
            argument_lists[i] = end
        elif end < size and tokens[end].text == "," and end + 1 in argument_lists:
            argument_lists[i] = argument_lists[end + 1]

    matches = {}
    for start in reversed(candidates):  # Outer lists first for consecutive '>' tokens.
        check()
        close = candidates[start]
        if start == 0 or tokens[start - 1].kind != "id" or close + 1 >= size:
            continue
        following = tokens[close + 1]
        if following.text == ">":
            accepted = close + 1 in matches
        elif following.kind == "id":
            # A generic type pattern can precede a designation. Ordinary
            # 'a < b, c > d' has a real argument boundary at the comma.
            head = start - 1
            while head >= 2 and tokens[head - 1].text in (".", "::"):
                check()
                head -= 2
            accepted = head > 0 and tokens[head - 1].text in _TYPE_PATTERN_PREFIXES
        else:
            accepted = following.text in _TYPE_ARGUMENT_SUFFIXES
        if accepted:
            matches[close] = start
    return matches


def _method_type_arguments(tokens, opening, type_arguments, check) -> tuple[str, ...]:
    if opening - 1 not in type_arguments:
        return ()
    parts = tokens[type_arguments[opening - 1] + 1 : opening - 1]
    return tuple("".join(token.text for token in part) for part in _split(parts, ",", check))


def _parameter_names(header: list[Token], check: Callable[[], None]) -> list[str]:
    if header[0].text not in ("(", "["):
        return [header[0].text]
    names = []
    for part in _split(header[1:-1], ",", check):
        # The final identifier before an optional default is the parameter.
        declaration = _split(part, "=", check)[0] if part else []
        if declaration and declaration[-1].kind == "id":
            names.append(declaration[-1].text)
    return names


def _switch_arm_arrows(tokens, pairs, generic_ends, check):
    """The first top-level arrow of an arm neither declares a method nor binds lambda parameters."""
    arrows = set()
    for i, token in enumerate(tokens):
        check()
        if token.text != "switch" or i + 1 not in pairs or tokens[i + 1].text != "{":
            continue
        cursor, stop, in_pattern = i + 2, pairs[i + 1], True
        while cursor < stop:
            check()
            if tokens[cursor].text == ",":
                in_pattern = True
            elif in_pattern and tokens[cursor].text == "=>":
                arrows.add(cursor)
                in_pattern = False
            cursor = max(cursor, pairs.get(cursor, cursor), generic_ends.get(cursor, cursor)) + 1
    return arrows


def _mark_lambda_parameters(
    tokens: list[Token],
    pairs: dict[int, int],
    type_arguments: dict[int, int],
    arm_arrows: set[int],
    check: Callable[[], None],
) -> set[int]:
    """Mark parameter uses within their own bodies and keep headers out of member/local discovery."""
    headers, events = set(), defaultdict(list)
    enclosing, after_colon = [], {}
    stop = len(tokens)
    # Walking backwards makes the next boundary at each nesting level available
    # even for chains of expression lambdas, without rescanning their bodies.
    for i in range(len(tokens) - 1, -1, -1):
        check()
        text = tokens[i].text
        opening = type_arguments.get(i, pairs.get(i, i))
        if opening < i:
            enclosing.append((opening, stop))
            stop = i
        elif enclosing and enclosing[-1][0] == i:
            _, stop = enclosing.pop()
        elif text in (",", ";"):
            stop = i
        elif text == ":":
            after_colon[i], stop = stop, i
        elif text == "?" and stop in after_colon:
            stop = after_colon[stop]
        elif text == "=>" and i and i not in arm_arrows:
            start = pairs.get(i - 1, i - 1) if tokens[i - 1].text == ")" else i - 1
            if not start or (tokens[start].text != "(" and tokens[start].kind != "id"):
                continue
            introducer = tokens[start - 1].text
            if introducer not in _LAMBDA_PREFIXES:
                continue
            headers.update(range(start, i))
            end = (
                pairs.get(i + 1, stop)
                if i + 1 < len(tokens) and tokens[i + 1].text == "{"
                else stop
            )
            if (
                introducer == "static"
                or introducer == "async"
                and start >= 2
                and tokens[start - 2].text == "static"
            ):
                events[i].append(("", 1))
                events[end].append(("", -1))
            for name in _parameter_names(tokens[start:i], check):
                events[i].append((name, 1))
                events[end].append((name, -1))

    if events:
        active = Counter()
        for i, token in enumerate(tokens):
            check()
            for name, change in events.get(i, ()):
                active[name] += change
                if not active[name]:
                    del active[name]
            if "" in active:
                token = tokens[i] = replace(token, static_lambda=True)
            if (
                token.kind == "id"
                and token.text in active
                and not (i + 1 < len(tokens) and tokens[i + 1].text == "::")
            ):
                tokens[i] = replace(token, lambda_parameter=True)
    return headers


def _argument_type(tokens: list[Token], parameters: dict[str, str]) -> str:
    if len(tokens) == 1:
        token = tokens[0]
        if token.kind in {"string", "unscanned_interpolation"}:
            return "char" if token.text.startswith("'") else "string"
        if token.text in {"true", "false"}:
            return "bool"
        if not token.lambda_parameter and token.text in parameters:
            return parameters[token.text]
    literal = re.fullmatch(
        r"([+-]?)(0[xX][0-9a-fA-F_]+|0[bB][01_]+|[0-9][0-9_]*)([uU][lL]?|[lL][uU]?)?",
        "".join(token.text for token in tokens),
    )
    if literal:
        sign, digits, suffix = literal.groups()
        suffix = (suffix or "").lower()
        digits = digits.replace("_", "")
        base = (
            16 if digits.lower().startswith("0x") else 2 if digits.lower().startswith("0b") else 10
        )
        digits = digits[2:] if base != 10 else digits
        # A C# integral literal has at most 64 significant binary digits.
        # Avoid parsing an arbitrarily long invalid token into a Python bigint.
        digits = digits.lstrip("0") or "0"
        if len(digits) > {16: 16, 2: 64, 10: 20}[base]:
            return "invalid_numeric_literal"
        number = int(digits, base)
        candidates = (
            (("ulong", 64),)
            if "u" in suffix and "l" in suffix
            else (("uint", 32), ("ulong", 64))
            if suffix == "u"
            else (("long", 63), ("ulong", 64))
            if suffix == "l"
            else (("int", 31), ("uint", 32), ("long", 63), ("ulong", 64))
        )
        result = next(
            (name for name, bits in candidates if number < 1 << bits), "invalid_numeric_literal"
        )
        if sign == "-":
            if not suffix and number == 1 << 31:
                return "int"
            if suffix in ("", "l") and number == 1 << 63:
                return "long"
            return (
                "long"
                if result == "uint"
                else "invalid_numeric_literal"
                if result == "ulong"
                else result
            )
        return result
    return ""


@dataclass(slots=True)
class CatalogLookups:
    """Bound a publication's reverse index even when wrapper expansion is streamed."""

    ANY = "catalog:*"
    ADDRESSABLES_STATUS = "catalog:addressables-status"
    MAX_PREFIX_DEPTH = 32

    dependencies: set[str] = field(default_factory=set)

    def add(self, dependency: str) -> None:
        if self.ANY in self.dependencies:
            return
        self.dependencies.add(dependency)
        if len(self.dependencies) > 256 or dependency == self.ANY:
            self.dependencies = {self.ANY}

    @staticmethod
    def key(scheme: str, value: str) -> str:
        # The private index need not retain a second copy of the key text.
        return "catalog:key:" + _hash((scheme, value))


class Catalog:
    @staticmethod
    def canonical_key(scheme: str, value: str) -> str:
        if scheme == "guid" and _GUID.fullmatch(value):
            return value.lower()
        if scheme == "resources":
            # Avoid full Unicode folding that conflates different-length names
            # such as sharp-s and SS. Paths/Addressables retain exact spelling.
            return "".join(folded if len(folded := char.upper()) == 1 else char for char in value)
        return value

    @classmethod
    def asset_keys(cls, asset: dict) -> set[tuple[str, str]]:
        return {
            ("guid", asset["guid"].lower()),
            ("path", asset["path"]),
            *(
                (key["scheme"], cls.canonical_key(key["scheme"], key["value"]))
                for key in asset.get("keys", ())
            ),
        }

    @staticmethod
    def unavailable(asset: dict) -> bool:
        return not asset.get("_excluded") and (
            bool(asset.get("addressables_error"))
            or asset.get("addressables")
            in {"not_installed", "not_configured", "unavailable", "unsupported", "failed"}
        )

    @classmethod
    def changed_lookups(cls, before: dict | None, after: dict | None) -> Iterator[str]:
        # Asset keys change at inventory time. C# binding changes are indexed
        # by declared symbol when the corresponding source facts are updated.
        old = cls.asset_keys(before) if before else set()
        new = cls.asset_keys(after) if after else set()
        # A key can cross admission without changing spelling.
        same_admission = bool((before or {}).get("_excluded")) == bool(
            (after or {}).get("_excluded")
        )
        for scheme, key in old ^ new if same_admission else old | new:
            yield CatalogLookups.key(scheme, key)
            if scheme == "resources":
                yield CatalogLookups.key("resources-prefix", "")
                for index, match in enumerate(re.finditer("/", key)):
                    if index == CatalogLookups.MAX_PREFIX_DEPTH:
                        break
                    yield CatalogLookups.key("resources-prefix", key[: match.end()])
        if cls.unavailable(before or {}) != cls.unavailable(after or {}):
            yield CatalogLookups.ADDRESSABLES_STATUS

    def __init__(self, assets: Iterable[dict]):
        self.keys: dict[tuple[str, str], set[str]] = defaultdict(set)
        self.guids: set[str] = set()
        self.blocked: set[tuple[str, str]] = set()
        self._blocked_counts = Counter()
        self._unavailable = set()
        self._members = {}
        self._lock = threading.RLock()
        self._changed_buckets = None
        for asset in assets:
            self._add(asset)
        self._ordered_targets = {
            key: sorted(targets)
            for key, targets in self.keys.items()
            if key[0] == "resources" or len(targets) > 1
        }
        self.resource_keys = sorted(value for scheme, value in self.keys if scheme == "resources")
        self._changed_buckets = defaultdict(set)

    @property
    def addressables_unavailable(self):
        return bool(self._unavailable)

    @classmethod
    def _member_keys(cls, asset):
        keys = cls.asset_keys(asset)
        # Keep each folder's GUID order at catalog-update time. Multiple aliases
        # share one membership. Incremental hashing bounds the space for deep
        # paths without retaining a copy of every progressively longer prefix.
        folders = set()
        for scheme, value in keys:
            if scheme == "resources":
                digest = sha256()
                folders.add(("resources-prefix", digest.hexdigest()))
                start = 0
                for separator in re.finditer("/", value):
                    digest.update(value[start : separator.end()].encode("utf-8", "surrogatepass"))
                    folders.add(("resources-prefix", digest.hexdigest()))
                    start = separator.end()
        return keys | folders

    def _add(self, asset: dict):
        guid = asset["guid"].lower()
        keys = self._member_keys(asset)
        excluded = bool(asset.get("_excluded"))
        self._members[guid] = (keys, excluded)
        if not excluded:
            self.guids.add(guid)
        if self.unavailable(asset):
            self._unavailable.add(guid)
        self._add_keys(guid, keys, excluded)

    def _add_keys(self, guid: str, keys: Iterable[tuple[str, str]], excluded: bool) -> None:
        if excluded:
            self._blocked_counts.update(keys)
            self.blocked.update(keys)
            return
        target = "asset:" + guid
        for key in keys:
            bucket = self.keys[key]
            bucket.add(target)
            if self._changed_buckets is not None and self._track_order(key, bucket):
                self._changed_buckets[key].add(target)

    def _track_order(self, key, bucket):
        # A single delta may empty and then repopulate an indexed collision bucket.
        # Keep recording edits until refresh, including the last removal and first add.
        return (
            key[0] == "resources"
            or len(bucket) > 1
            or key in self._ordered_targets
            or key in self._changed_buckets
        )

    def _remove(self, guid: str):
        guid = guid.lower()
        previous = self._members.pop(guid, None)
        if previous is None:
            return
        keys, excluded = previous
        self.guids.discard(guid)
        self._unavailable.discard(guid)
        self._remove_keys(guid, keys, excluded)

    def _remove_keys(self, guid: str, keys: Iterable[tuple[str, str]], excluded: bool) -> None:
        target = "asset:" + guid
        for key in keys:
            if excluded:
                self._blocked_counts[key] -= 1
                if not self._blocked_counts[key]:
                    del self._blocked_counts[key]
                    self.blocked.discard(key)
            else:
                bucket = self.keys[key]
                if self._track_order(key, bucket):
                    self._changed_buckets[key].add(target)
                bucket.discard(target)
                if not bucket:
                    del self.keys[key]

    def update(self, assets: Iterable[dict], *, removed: Iterable[str] = ()):
        # Runtime readers share the key catalog. Resolve sees either side of a
        # delta, never partially removed/reinserted memberships.
        with self._lock:
            try:
                for guid in removed:
                    self._remove(guid)
                for asset in assets:
                    guid = asset["guid"].lower()
                    keys, excluded = self._member_keys(asset), bool(asset.get("_excluded"))
                    previous, was_excluded = self._members.get(guid, (set(), excluded))
                    self._remove_keys(
                        guid,
                        previous - keys if was_excluded == excluded else previous,
                        was_excluded,
                    )
                    self._add_keys(
                        guid, keys - previous if was_excluded == excluded else keys, excluded
                    )
                    self._members[guid] = (keys, excluded)
                    if excluded:
                        self.guids.discard(guid)
                    else:
                        self.guids.add(guid)
                    if self.unavailable(asset):
                        self._unavailable.add(guid)
                    else:
                        self._unavailable.discard(guid)
            finally:
                # Preserve the applied prefix even if an input producer fails.
                self._refresh_buckets()

    @staticmethod
    def _update_order(values: list[str], changed: set[str], present: set[str]) -> list[str]:
        # Sparse changes use binary search. A larger batch merges once, so
        # repeated insertions near the front do not shift the list for each key.
        if len(changed) <= 8:
            for value in changed:
                index = bisect_left(values, value)
                exists = index < len(values) and values[index] == value
                if value in present:
                    if not exists:
                        values.insert(index, value)
                elif exists:
                    values.pop(index)
            return values
        return list(merge((value for value in values if value not in changed), sorted(present)))

    def _refresh_buckets(self) -> None:
        # Ordering changes only when a key bucket appears/disappears, once
        # per delta batch. Metadata and collision-only changes do no list work.
        added, deleted = set(), set()
        for key, changed in self._changed_buckets.items():
            targets = self.keys.get(key)
            if key[0] == "resources":
                if targets and key not in self._ordered_targets:
                    added.add(key[1])
                elif not targets and key in self._ordered_targets:
                    deleted.add(key[1])
            if targets and (key[0] == "resources" or len(targets) > 1):
                old = self._ordered_targets.get(key)
                self._ordered_targets[key] = (
                    sorted(targets)
                    if old is None
                    else self._update_order(old, changed, targets & changed)
                )
            else:
                self._ordered_targets.pop(key, None)
        if added or deleted:
            self.resource_keys = self._update_order(self.resource_keys, added | deleted, added)
        self._changed_buckets.clear()

    def _resource_descendants(self, key, prefix, visit):
        visit()
        start = bisect_left(self.resource_keys, prefix)
        for index in range(start, len(self.resource_keys)):
            value = self.resource_keys[index]
            if not value.startswith(prefix):
                break
            visit()
            if value != key:
                yield value

    def _resource_matches(self, key, prefix, visit):
        # C# LoadAll publishes the exact key first, then descendants in key order.
        seen = set()
        for value in chain((key,), self._resource_descendants(key, prefix, visit)):
            visit()
            for target in self._ordered_targets.get(("resources", value), ()):
                visit()
                if target not in seen:
                    seen.add(target)
                    yield target

    def _ordered_matches(self, keys, visit):
        # Every participating bucket is already ordered (or empty/singleton).
        # Merging a fixed number of schemes needs only one head per bucket.
        buckets = []
        for key in keys:
            targets = self._ordered_targets.get(key)
            if targets is None:
                targets = tuple(self.keys.get(key, ()))
            buckets.append(targets)
        previous = None
        for target in merge(*buckets):
            visit()
            if target != previous:
                yield target
                previous = target

    def iter_candidates(self, value, visit):
        schemes = ("resources", "addressables", "addressables_label", "path", "guid")
        keys = ((scheme, self.canonical_key(scheme, value)) for scheme in schemes)
        with self._lock:
            yield from self._ordered_matches(keys, visit)

    def _matches(self, scheme, key, mode, lookups, visit, target_order):
        key = self.canonical_key(scheme, key)
        keys = [(scheme, key)]
        if scheme == "addressables":
            keys.append(("addressables_label", key))
        for kind, value in keys:
            if lookups is not None:
                lookups.add(lookups.key(kind, value))
        if scheme == "resources" and mode == "all":
            prefix = key.rstrip("/") + "/" if key else ""
            if lookups is not None:
                lookups.add(
                    lookups.key("resources-prefix", prefix)
                    if prefix.count("/") <= lookups.MAX_PREFIX_DEPTH
                    else lookups.ANY
                )
            keys.append(
                ("resources-prefix", sha256(prefix.encode("utf-8", "surrogatepass")).hexdigest())
            )
            if target_order:
                # The folder index lookup replaces one descendant-prefix seek.
                visit()
                matches = self._ordered_matches(keys, visit)
            else:
                matches = self._resource_matches(key, prefix, visit)
        else:
            matches = self._ordered_matches(keys, visit)
        first = next(matches, None)
        if first is None:
            if any(candidate in self.blocked for candidate in keys):
                yield None, "excluded"
                return
            if scheme in {"addressables", "addressables_label"}:
                if lookups is not None:
                    lookups.add(lookups.ADDRESSABLES_STATUS)
                if self.addressables_unavailable:
                    yield None, "provider_unavailable"
                    return
            yield None, "key_not_found"
        elif mode == "single" and (
            any(candidate in self.blocked for candidate in keys) or next(matches, None) is not None
        ):
            yield None, "ambiguous_key"
        else:
            yield first, None
            for target in matches:
                yield target, None

    def resolve(
        self,
        scheme: str,
        key: str,
        mode: str = "single",
        *,
        lookups: CatalogLookups | None = None,
        visit: Callable[[], None] | None = None,
    ) -> tuple[set[str], str | None]:
        with self._lock:
            targets = set()
            for target, reason in self._matches(
                scheme, key, mode, lookups, visit or (lambda: None), True
            ):
                if reason:
                    return targets, reason
                targets.add(target)
            return targets, None

    def resolve_detail(
        self,
        scheme: str,
        key: str,
        mode: str = "single",
        *,
        lookups: CatalogLookups | None = None,
        visit: Callable[[], None] | None = None,
    ) -> tuple[set[str], str | None, str]:
        with closing(
            self.iter_resolved_detail(
                scheme, key, mode, lookups=lookups, visit=visit or (lambda: None), target_order=True
            )
        ) as matches:
            first, reason, subobject = next(matches)
            if reason:
                return set(), reason, subobject
            targets = {first}
            targets.update(target for target, _, _ in matches)
            return targets, None, subobject

    def iter_resolved_detail(
        self,
        scheme: str,
        key: str,
        mode: str,
        *,
        lookups=None,
        visit=lambda: None,
        target_order=False,
    ) -> Iterator[tuple[str | None, str | None, str]]:
        """Consume or close on this thread to release the catalog revision lock."""
        with self._lock:
            for target, reason in self._matches(scheme, key, mode, lookups, visit, target_order):
                if scheme == "addressables" and reason in {"key_not_found", "provider_unavailable"}:
                    match = re.fullmatch(r"([^\[\]]+)\[([^\[\]]+)\]", key)
                    if match:
                        for target, reason in self._matches(
                            scheme, match[1], mode, lookups, visit, target_order
                        ):
                            yield target, reason, match[2]
                        return
                yield target, reason, ""


@dataclass(frozen=True, slots=True)
class Effect:
    scheme: str
    mode: str
    expression: Expr
    evidence: str
    target_type: str = ""


@dataclass(slots=True)
class Analysis:
    edges: list[Edge] = field(default_factory=list)
    unresolved: list[dict] = field(default_factory=list)
    dependencies: set[str] = field(default_factory=set)
    coverage: str = "partial_static"
    catalog_lookups: CatalogLookups | None = None


def validate_rule(rule: dict) -> None:
    from services.reference_graph.configuration import require_fields

    require_fields("rule", rule)
    if isinstance(rule, dict) and type(rule.get("enabled", True)) is not bool:
        raise ValueError("Wrapper enabled must be boolean")
    if not isinstance(rule, dict) or not isinstance(rule.get("call"), str) or not rule["call"]:
        raise ValueError("Wrapper rules require a qualified call name")
    if rule.get("scheme") not in ("resources", "addressables", "guid", "path") or rule.get(
        "mode", "single"
    ) not in ("single", "all"):
        raise ValueError("Invalid wrapper rule scheme or mode")
    if type(rule.get("argument", 0)) is not int or rule.get("argument", 0) < 0:
        raise ValueError("Wrapper argument must be a nonnegative index")
    if not all(isinstance(rule.get(key, ""), str) for key in ("prefix", "suffix")):
        raise ValueError("Wrapper prefix and suffix must be strings")


class AnalysisIndex:
    def __init__(
        self,
        facts: Iterable[Facts],
        catalog: Catalog,
        rules: Iterable[dict] = (),
        *,
        check: Callable[[], None] = lambda: None,
    ):
        self.check = check
        self.facts: dict[str, Facts] = {}
        self._contexts = {}
        self._visibility = {}
        self.catalog = catalog
        self.rules = {}
        for rule in rules:
            validate_rule(rule)
            if rule.get("enabled") is False:
                continue
            if rule["call"] in self.rules:
                raise ValueError("Duplicate wrapper rule")
            self.rules[rule["call"]] = rule
        self.constants: dict[str, list[tuple[str, Expr]]] = defaultdict(list)
        self.methods: dict[str, list[tuple[str, Method]]] = defaultdict(list)
        self.method_ids = {}
        self.types = defaultdict(set)
        self.class_parts: dict[str, list[tuple[str, ClassDeclaration]]] = defaultdict(list)
        self.namespaces = defaultdict(set)
        self.partial_fields: dict[str, set[str]] = defaultdict(set)
        self.dependencies: dict[str, set[str]] = defaultdict(set)
        self.reverse: dict[str, set[str]] = defaultdict(set)
        self.lookups: dict[str, set[str]] = defaultdict(set)
        self.symbol_users: dict[str, set[str]] = defaultdict(set)
        self.constant_cache: dict[str, dict[tuple, Expr]] = defaultdict(dict)
        self.import_cache: dict[str, dict[tuple, str | None]] = defaultdict(dict)
        self.resolutions: dict[str, tuple] = {}
        self.unknown_summaries: dict[str, tuple | None] = {}
        for item in facts:
            self.check()
            self._add(item)
        self._prepare(set(self.facts))

    @staticmethod
    def _prefixes(item: Facts) -> set[str]:
        names = {group["namespace"] for group in item.imports.values() if group.get("namespace")}
        for name in (*item.types, *names):
            while name := name.rpartition(".")[0]:
                names.add(name)
        return names

    @staticmethod
    def _symbols(item: Facts) -> set[str]:
        return {
            *item.types,
            *item.constants,
            *(method.name for method in item.methods),
            *(item.field_symbol(name) for name in item.partial_fields),
            *(item.field_symbol(part.identity + ":base") for part in item.classes if part.base),
            *AnalysisIndex._prefixes(item),
        }

    def _add(self, item: Facts) -> None:
        context_key = self._context_key(item.build)
        if context_key not in self._contexts:
            self._contexts[context_key] = [
                item.build,
                0,
                frozenset(item.build.get("references", ())),
            ]
        context = self._contexts[context_key]
        context[1] += 1
        if item.build and item.build is not context[0]:
            item = replace(item, build=context[0])
        self._visibility[item.owner] = context[2]
        self.facts[item.owner] = item
        for name in item.types:
            self.types[name].add(item.owner)
        for part in item.classes:
            self.class_parts[part.name].append((item.owner, part))
        for name in item.partial_fields:
            self.partial_fields[item.field_symbol(name)].add(item.owner)
        for name in self._prefixes(item):
            self.namespaces[name].add(item.owner)
        for name, expr in item.constants.items():
            self.constants[name].append((item.owner, expr))
        for method in item.methods:
            self.methods[method.name].append((item.owner, method))
            self.method_ids[method.identity] = (item, method)

    def _remove(self, owner: str) -> None:
        item = self.facts.pop(owner, None)
        if item is None:
            return
        context_key = self._context_key(item.build)
        self._contexts[context_key][1] -= 1
        if not self._contexts[context_key][1]:
            del self._contexts[context_key]
        self._visibility.pop(owner, None)
        for name in item.partial_fields:
            symbol = item.field_symbol(name)
            self.partial_fields[symbol].discard(owner)
            if not self.partial_fields[symbol]:
                del self.partial_fields[symbol]
        for name in item.types:
            self.types[name].discard(owner)
            if not self.types[name]:
                del self.types[name]
        for name in self._prefixes(item):
            self.namespaces[name].discard(owner)
            if not self.namespaces[name]:
                del self.namespaces[name]
        for mapping, names in (
            (self.constants, item.constants),
            (self.methods, {m.name for m in item.methods}),
            (self.class_parts, {part.name for part in item.classes}),
        ):
            for name in names:
                mapping[name] = [row for row in mapping[name] if row[0] != owner]
                if not mapping[name]:
                    del mapping[name]
        for method in item.methods:
            self.method_ids.pop(method.identity, None)
            self.unknown_summaries.pop(method.identity, None)

    def _depend(self, owner: str, dependencies: Iterable[str]) -> None:
        for dependency in dependencies:
            self.dependencies[owner].add(dependency)
            self.reverse[dependency].add(owner)

    def _prepare(self, owners: set[str]) -> None:
        # Clear before rebinding any owner: constant resolution can populate a
        # different owner's dependencies while walking a cross-file expression.
        for owner in owners:
            self.check()
            for dependency in self.dependencies.pop(owner, ()):
                self.reverse[dependency].discard(owner)
                if not self.reverse[dependency]:
                    del self.reverse[dependency]
            for name in self.lookups.pop(owner, ()):
                self.symbol_users[name].discard(owner)
                if not self.symbol_users[name]:
                    del self.symbol_users[name]
            self.constant_cache.pop(owner, None)
            self.import_cache.pop(owner, None)
            self.resolutions.pop(owner, None)
        for owner in sorted(owners & self.facts.keys()):
            self.check()
            item = self.facts[owner]
            resolved = []
            inherited = {}
            for call in item.calls:
                self.check()
                resolved.append(self._resolve_call(item, call, inherited))
                for expression in call.arguments:
                    self._expand(item, expression, {})
            self.resolutions[owner] = tuple(resolved)
        self._prepare_unknown(owners)

    def _prepare_unknown(self, owners: set[str]) -> None:
        # Cache only tiny unknown-input outcomes. A large/concrete/recursive
        # branch stays lazy; no transitive expression or result list is expanded.
        identities = {
            method.identity
            for owner in owners & self.facts.keys()
            for method in self.facts[owner].methods
        }
        waiting, reverse = {}, defaultdict(set)
        for identity in identities:
            self.check()
            item, method = self.method_ids[identity]
            children = {self.resolutions[item.owner][i][1] for i in method.calls} & identities
            waiting[identity] = children
            self.unknown_summaries.pop(identity, None)
            for child in children:
                reverse[child].add(identity)
        ready = deque(identity for identity, children in waiting.items() if not children)
        while ready:
            self.check()
            identity = ready.popleft()
            item, method = self.method_ids[identity]
            arguments = dict.fromkeys(method.parameters, UNKNOWN)
            values, reusable = set(), True
            for index in method.calls:
                direct, child, issue, bindings = self.resolutions[item.owner][index]
                if issue:
                    values.add(issue)
                values.update(
                    Effect(
                        e.scheme,
                        e.mode,
                        self._bound(item, e.expression, arguments),
                        "",
                        e.target_type,
                    )
                    for e in direct
                )
                if child:
                    bound = [self._bound(item, expr, arguments) for expr in bindings]
                    summary = self.unknown_summaries.get(child)
                    if summary is None or any(value != UNKNOWN for value in bound):
                        reusable = False
                        break
                    values.update(summary)
                if len(values) > 4:
                    reusable = False
                    break
            self.unknown_summaries[identity] = tuple(sorted(values, key=repr)) if reusable else None
            for parent in reverse[identity]:
                waiting[parent].discard(identity)
                if not waiting[parent]:
                    ready.append(parent)
        for identity in identities - self.unknown_summaries.keys():
            self.unknown_summaries[identity] = None

    def update(self, facts: Iterable[Facts], *, removed: Iterable[str] = ()) -> set[str]:
        changes = {item.owner: item for item in facts}
        changed = set(changes) | set(removed)
        symbols = set()
        for owner in changed:
            self.check()
            for item in (self.facts.get(owner), changes.get(owner)):
                if item is not None:
                    symbols.update(self._symbols(item))
        # Missing and ambiguous lookups matter too: a newly added declaration
        # can change a caller that had no previously resolved dependency edge.
        affected = self.affected(
            changed | {owner for name in symbols for owner in self.symbol_users.get(name, ())}
        )
        for owner in changed:
            self._remove(owner)
        for item in changes.values():
            self._add(item)
        self._prepare(affected)
        return affected

    def _import_target(
        self, item: Facts, group: dict, target: str, lookup_owner: str, depth=0
    ) -> str | None:
        if target.startswith("global::"):
            return target[len("global::") :]
        scope = group.get("namespace", "")
        if not scope:
            return target
        if depth >= 128:
            return None
        cache = self.import_cache[lookup_owner]
        key = (item.owner, group.get("parent"), scope, target)
        if key not in cache:
            cache[key] = self._bind_import(item, group, target, lookup_owner, depth)
        return cache[key]

    def _bind_import(self, item, group, target, lookup_owner, depth):
        # A directive cannot use its peers, but enclosing namespace bodies'
        # aliases and imported types are in scope at its declaration site.
        first, _, rest = target.replace("::", ".", 1).partition(".")
        suffix = "." + rest if rest else ""
        scope = group["namespace"]
        parent = item.imports[group["parent"]]
        while True:
            self.check()
            local = scope == parent.get("namespace", "")
            if local and first in parent["aliases"]:
                reference = self._import_target(
                    item, parent, parent["aliases"][first], lookup_owner, depth + 1
                )
                return reference + suffix if reference is not None else None
            prefix = scope + "." if scope else ""
            candidate = prefix + first
            self._lookup_names(lookup_owner, [candidate])
            if self._declared(item, candidate):
                return candidate + suffix
            if local:
                matches = set()
                for directive in chain(parent["usings"], parent.get("statics", ())):
                    reference = self._import_target(
                        item, parent, directive, lookup_owner, depth + 1
                    )
                    if reference is None:
                        continue
                    imported = reference + "." + first
                    self._lookup_names(lookup_owner, [imported])
                    if any(self._visible(item, owner) for owner in self.types.get(imported, ())):
                        matches.add(imported + suffix)
                if matches:
                    return matches.pop() if len(matches) == 1 else None
                if scope:
                    parent = item.imports[parent["parent"]]
            if not scope:
                return target
            scope = scope.rpartition(".")[0]

    def _names(
        self,
        item: Facts,
        name: str,
        scope: str,
        import_scope: str = "",
        *,
        partial_receiver=False,
        framework_types=False,
        lookup_owner: str | None = None,
        inherited_members: dict | None = None,
    ) -> list[str]:
        lookup_owner = lookup_owner or item.owner
        if name.startswith("global::"):
            return self._lookup_names(lookup_owner, [name[len("global::") :]])
        first, _, rest = name.partition(".")
        group = item.imports.get(import_scope, {"aliases": item.aliases, "usings": item.usings})
        candidates = []
        while True:
            prefix = scope + "." if scope else ""
            full = prefix + name
            head = prefix + first
            candidates.append(full)
            self._lookup_names(lookup_owner, [full])
            local_group = scope == group.get("namespace", "")
            if local_group and first in group["aliases"]:
                target = self._import_target(item, group, group["aliases"][first], lookup_owner)
                if target is None:
                    return []
                return self._lookup_names(lookup_owner, [target + ("." + rest if rest else "")])
            # Cross-file fields of this type were checked by exact assembly and type identity.
            # Rechecking constants here by their dotted names would merge unrelated types.
            local_constants = partial_receiver and item.owner in self.types.get(scope, ())
            if self._declared(item, full, local_constants):
                return [full]
            if inherited_members is not None and first == name:
                for owner, part in self.class_parts.get(scope, ()):
                    if owner != item.owner:
                        continue
                    key = (part.identity, name)
                    if key not in inherited_members:
                        inherited_members[key] = self._inherited_member(
                            item, scope, part.identity, name
                        )
                    member = inherited_members[key]
                    if member is not None:
                        return [member] if member else []
            # A bound member already identifies the candidate. Track its head only
            # when that head can change where the unresolved lookup continues.
            self._lookup_names(lookup_owner, [head])
            if head != full and self._declared(item, head, local_constants):
                return [full]
            if local_group:
                matches = []
                for directive in chain(group["usings"], group.get("statics", ())):
                    target = self._import_target(item, group, directive, lookup_owner)
                    if target is None:
                        return []
                    imported = target + "."
                    member, candidate = imported + first, imported + name
                    self._lookup_names(lookup_owner, [member, candidate])
                    candidates.append(candidate)
                    if (
                        self._declared(item, member)
                        or framework_types
                        and member.startswith("System.")
                        and member[7:] in _TYPE_ALIASES
                        or member in _LOADER_SYMBOLS
                        or candidate in self.rules
                    ):
                        matches.append(candidate)
                if matches:
                    return list(dict.fromkeys(matches))
                if scope:
                    group = item.imports[group["parent"]]
            if not scope:
                break
            scope = scope.rpartition(".")[0]
        return list(dict.fromkeys(candidates))

    def _visible(self, item: Facts, owner: str) -> bool:
        build = item.build
        target = self.facts[owner].build
        return (
            build.get("state") != "available"
            or target.get("state") != "available"
            or target.get("assembly") == build.get("assembly")
            or target.get("assembly") in self._visibility[item.owner]
        )

    @staticmethod
    def _context_key(build: dict) -> tuple:
        return tuple(
            (key, tuple(value) if key == "references" else value)
            for key, value in sorted(build.items())
        )

    def _owner_visible(self, item: Facts, owner: str, declaring_type: str) -> bool:
        if not self._visible(item, owner):
            return False
        assembly = item.build.get("assembly")
        if not assembly or self.facts[owner].build.get("assembly") == assembly:
            return True
        # C# binds the local type before looking up its members, including inherited ones.
        return not any(
            self.facts[source].build.get("assembly") == assembly
            for source in self.types.get(declaring_type, ())
        )

    def _declared(self, item: Facts, name: str, local_constants: bool = False) -> bool:
        declaring_type = name.rpartition(".")[0]
        return (
            any(self._visible(item, owner) for owner in self.types.get(name, ()))
            or any(self._visible(item, owner) for owner in self.namespaces.get(name, ()))
            or any(
                self._owner_visible(item, owner, declaring_type)
                for owner, _ in self.methods.get(name, ())
            )
            or any(
                (not local_constants or owner == item.owner)
                and self._owner_visible(item, owner, declaring_type)
                for owner, _ in self.constants.get(name, ())
            )
        )

    def _lookup_names(self, owner: str, names: list[str]) -> list[str]:
        for name in names:
            self.lookups[owner].add(name)
            self.symbol_users[name].add(owner)
        return names

    def _constant(
        self, item: Facts, scope: str, name: str, active: set[str], import_scope: str = ""
    ) -> Expr:
        self.check()
        key = (scope, name, import_scope)
        if key in self.constant_cache[item.owner]:
            return self.constant_cache[item.owner][key]
        matches = [
            (full, row)
            for full in self._names(item, name, scope, import_scope, inherited_members={})
            for row in self.constants.get(full, ())
            if self._owner_visible(item, row[0], full.rpartition(".")[0])
        ]
        self._depend(item.owner, (row[0] for _, row in matches))
        if len(matches) != 1 or matches[0][0] in active:
            return UNKNOWN
        full, (owner, expr) = matches[0]
        self._depend(item.owner, (owner,))
        result = self._expand(self.facts[owner], expr, {}, active | {full})
        self.constant_cache[item.owner][key] = result
        return result

    def _expand(
        self, item: Facts, expr: Expr, arguments: dict[str, Expr], active: set[str] | None = None
    ) -> Expr:
        def pieces():
            for kind, value in expr:
                self.check()
                if kind == "symbol":
                    scope, name, *imports = value.split("|", 2)
                    try:
                        yield self._constant(
                            item, scope, name, active or set(), imports[0] if imports else ""
                        )
                    except RecursionError:
                        yield UNKNOWN
                elif kind == "local":
                    key = (kind, value)
                    cache = self.constant_cache[item.owner]
                    if key not in cache:
                        try:
                            cache[key] = self._expand(item, item.local_constants[value], {}, active)
                        except RecursionError:
                            cache[key] = UNKNOWN
                    yield cache[key]
                elif kind == "parameter":
                    yield arguments.get(value, ((kind, value),))
                else:
                    yield ((kind, value),)

        # Consume every piece even after a limit/unknown result, preserving the
        # symbol dependencies needed to invalidate cached uncertainty later.
        return _compose(pieces())

    def _bound_type(self, item, name, scope="", import_scope="", consumer=None):
        if "::" in name and not name.startswith("global::"):
            alias, _, suffix = name.partition("::")
            group = item.imports.get(import_scope, {"aliases": item.aliases})
            while (
                alias not in group["aliases"]
                and "parent" in group
                and group["parent"] in item.imports
            ):
                parent = item.imports[group["parent"]]
                if parent is group:
                    break
                group = parent
            if alias not in group["aliases"]:
                return name
            target = self._import_target(
                item, group, group["aliases"][alias], consumer or item.owner
            )
            if target is None:
                return name
            name = "global::" + target + "." + suffix
        if (
            not name
            or name in _BUILTIN_TYPES
            or not all(_IDENT.fullmatch(part) for part in name.removeprefix("global::").split("."))
        ):
            return name
        consumer = consumer or item.owner
        names = self._names(
            item, name, scope, import_scope, lookup_owner=consumer, framework_types=True
        )
        visible = [
            (candidate, owner)
            for candidate in names
            for owner in self.types.get(candidate, ())
            if self._visible(item, owner)
        ]
        if visible:
            self._depend(consumer, (owner for _, owner in visible))
            return (
                "global::" + visible[0][0]
                if len({candidate for candidate, _ in visible}) == 1
                else name
            )
        for candidate in names:
            if candidate.startswith("System.") and candidate[7:] in _TYPE_ALIASES:
                return _TYPE_ALIASES[candidate[7:]]
        return name

    def _bind(
        self, item: Facts, call: Call, owner: str, method: Method
    ) -> tuple[Expr, ...] | Literal[False] | None:
        """Return arguments for a match, False for uncertain inference, or None for a mismatch."""
        if len(call.arguments) > len(method.parameters):
            return None
        if call.type_arguments and len(call.type_arguments) != len(method.type_parameters):
            return None

        def caller_type(name):
            return self._bound_type(item, name, call.scope, call.import_scope)

        def declared_type(name):
            return self._bound_type(
                self.facts[owner],
                name,
                method.name.rpartition(".")[0],
                method.import_scope,
                item.owner,
            )

        type_bindings = {
            parameter: caller_type(name)
            for parameter, name in zip(method.type_parameters, call.type_arguments)
        }
        infer = set(method.type_parameters) - type_bindings.keys()
        uncertain = set()
        constructed_inference = False
        supplied = {}
        for index, expression in enumerate(call.arguments):
            name = call.argument_names[index] if call.argument_names else ""
            if name:
                if name not in method.parameters:
                    return None
                target = method.parameters.index(name)
            else:
                target = index
            if target in supplied:
                return None
            argument_type = call.argument_types[index] if call.argument_types else ""
            if not argument_type and self._bound(item, expression, {}) != UNKNOWN:
                argument_type = "string"
            argument_type = caller_type(argument_type)
            parameter_type = method.parameter_types[target] if method.parameter_types else ""
            if parameter_type in infer:
                if argument_type:
                    type_bindings.setdefault(parameter_type, argument_type)
                else:
                    uncertain.add(parameter_type)
            elif infer and (nested := infer.intersection(_IDENT.findall(parameter_type))):
                # Inferring e.g. T from List<T> also requires type/conversion information.
                uncertain.update(nested)
                constructed_inference = True
                parameter_type = ""
            parameter_type = (
                type_bindings[parameter_type]
                if parameter_type in type_bindings
                else declared_type(parameter_type)
            )
            if argument_type and parameter_type and argument_type != parameter_type:
                if parameter_type == "object" and argument_type in _BUILTIN_VALUE_TYPES | {
                    "string"
                }:
                    pass
                elif argument_type in _BUILTIN_TYPES and parameter_type in _BUILTIN_TYPES:
                    if parameter_type not in _IMPLICIT_NUMERIC.get(argument_type, ()):
                        # An integral constant can narrow implicitly. Its value may be unavailable here.
                        if not (
                            argument_type == "int"
                            and parameter_type
                            in {"sbyte", "byte", "short", "ushort", "uint", "ulong"}
                            or argument_type == "long"
                            and parameter_type == "ulong"
                        ):
                            return None
                    constructed_inference = True
                else:
                    # A user conversion or inheritance could make this overload applicable.
                    constructed_inference = True
            supplied[target] = expression
        missing = infer - type_bindings.keys()
        if missing - uncertain:
            # A type parameter absent from every supplied parameter is not inferable.
            return None
        for variable, constraint in method.constraints:
            actual = type_bindings.get(variable, "")
            if actual not in _BUILTIN_TYPES or constraint not in {"class", "struct"}:
                constructed_inference = True
            elif (constraint == "struct") != (actual in _BUILTIN_VALUE_TYPES):
                return None
        bound = []
        for index in range(len(method.parameters)):
            if index in supplied:
                bound.append(supplied[index])
            else:
                default = method.defaults[index] if method.defaults else None
                if default is None:
                    return None
                bound.append(self._expand(self.facts[owner], default, {}))
        return False if missing or constructed_inference else tuple(bound)

    def _non_generic_winner(self, item: Facts, call: Call, matches: list) -> list:
        argument_types = tuple(
            self._bound_type(item, name, call.scope, call.import_scope)
            for name in call.argument_types
        )

        def parameter_type(source, method, spelling):
            if spelling in method.type_parameters:
                return spelling
            return self._bound_type(
                self.facts[source],
                spelling,
                method.name.rpartition(".")[0],
                method.import_scope,
                item.owner,
            )

        def same_declaring_type(source, method):
            if call.scope != method.name.rpartition(".")[0]:
                return False
            if source == item.owner:
                return True
            if self.facts[source].build.get("assembly") != item.build.get("assembly"):
                return False
            parts = self.class_parts.get(call.scope, ())
            caller_parts = {
                part.identity for owner, part in parts if owner == item.owner and part.partial
            }
            return any(
                owner == source and part.partial and part.identity in caller_parts
                for owner, part in parts
            )

        def accessible_instance(source, method):
            if not method.instance_member or not call.has_instance:
                return False
            if same_declaring_type(source, method):
                return True
            return method.inherited_access == "inherited" or (
                method.inherited_access == "assembly"
                and self.facts[source].build.get("assembly") == item.build.get("assembly")
            )

        # Only rank proven identity conversions on fully supplied positional arguments.
        if (
            not any(call.argument_names)
            and argument_types
            and all(kind in _BUILTIN_TYPES for kind in argument_types)
            and all(
                not candidate.type_parameters
                and len(candidate.parameter_types) == len(call.arguments)
                for _, candidate, _ in matches
            )
        ):
            exact = [
                row
                for row in matches
                if tuple(parameter_type(row[0], row[1], name) for name in row[1].parameter_types)
                == argument_types
            ]
            if len(exact) == 1 and exact[0][2] is not False:
                source, candidate, _ = exact[0]
                if (
                    candidate.static_access == "public"
                    or same_declaring_type(source, candidate)
                    or accessible_instance(source, candidate)
                ):
                    return exact
        plain = [row for row in matches if not row[1].type_parameters]
        if (
            len(plain) != 1
            or any(call.argument_names)
            or len(call.argument_types) != len(call.arguments)
        ):
            return matches
        owner, method, _ = plain[0]
        assembly = self.facts[owner].build.get("assembly")
        same_type = same_declaring_type(owner, method)
        if not (
            method.static_access == "public"
            or method.static_access == "internal"
            and assembly
            and assembly == item.build.get("assembly")
            or same_type
            and method.static_access
            or accessible_instance(owner, method)
        ):
            return matches
        if any(
            candidate.name != method.name
            or self.facts[source].build.get("assembly") != assembly
            or bindings is False
            or len(candidate.parameter_types) != len(call.arguments)
            or not all(
                kind in candidate.type_parameters
                or parameter_type(source, candidate, kind) in _EXACT_ARGUMENT_TYPES
                for kind in candidate.parameter_types
            )
            for source, candidate, bindings in matches
        ):
            return matches
        for index, (argument, kind) in enumerate(zip(call.arguments, argument_types, strict=True)):
            if parameter_type(owner, method, method.parameter_types[index]) != (kind or "string"):
                return matches
            if kind in _EXACT_ARGUMENT_TYPES:
                continue
            if kind or self._bound(item, argument, {}) == UNKNOWN:
                return matches
        return plain

    def _inherited_member(self, item: Facts, scope: str, type_id: str, receiver: str) -> str | None:
        """Return a qualified member, None for absence, or an empty name for uncertainty."""
        assembly = item.build.get("assembly", "")
        self._lookup_names(item.owner, [item.field_symbol(type_id + ":base")])
        pending = [
            (owner, part)
            for owner, part in self.class_parts.get(scope, ())
            if part.base
            and part.identity == type_id
            and self.facts[owner].build.get("assembly", "") == assembly
        ]
        seen = set()
        while pending:
            self.check()
            owner, part = pending.pop()
            if id(part) in seen:
                return ""
            seen.add(id(part))
            self._depend(item.owner, (owner,))
            source = self.facts[owner]
            names = self._names(
                source,
                part.base + (f"`{part.base_arity}" if part.base_arity else ""),
                part.scope,
                part.import_scope,
                lookup_owner=item.owner,
            )
            parents = []
            for name in names:
                for base_owner, base in self.class_parts.get(name, ()):
                    self.check()
                    if self._owner_visible(source, base_owner, name) and (
                        "|" not in base.identity or base_owner == owner
                    ):
                        parents.append((base_owner, base))
            if not parents:
                known = [
                    _BUILTIN_BASE_RECEIVERS[name]
                    for name in names
                    if name in _BUILTIN_BASE_RECEIVERS
                ]
                if (
                    not part.base_arity
                    and known
                    and all(receiver not in members for members in known)
                ):
                    continue
                return ""
            # Distinct visible types of the same arity cannot establish a base binding.
            if (
                len({(self.facts[o].build.get("assembly", ""), b.identity) for o, b in parents})
                != 1
            ):
                return ""
            self._depend(item.owner, (base_owner for base_owner, _ in parents))
            access = {base.members[receiver] for _, base in parents if receiver in base.members}
            if "mixed" in access or len(access) > 1:
                # Overloads can differ in accessibility even across partial declarations.
                return ""
            base_owner, base = parents[0]
            if "inherited" in access or (
                "assembly" in access
                and self.facts[base_owner].build.get("assembly", "") == assembly
            ):
                return base.name + "." + receiver
            pending.extend((base_owner, base) for base_owner, base in parents if base.base)
        return None

    def _resolve_call(
        self, item: Facts, call: Call, inherited: dict[tuple[str, str], str | None]
    ) -> tuple[list[Effect], str | None, str | None, tuple[Expr, ...]]:
        if call.shadowed_receiver:
            return [], None, "unresolved_receiver", ()
        qualifier, _, method = call.name.rpartition(".")
        this_receiver = qualifier == "this"
        has_instance = call.has_instance
        if this_receiver and not has_instance:
            return [], None, "unresolved_receiver", ()
        receiver = qualifier.partition(".")[0]
        if (
            call.receiver_types
            and not this_receiver
            and _IDENT.fullmatch(receiver)
            and (
                method in _LOADER_METHODS
                or any(
                    name in self.methods or name in self.rules
                    for name in self._names(item, call.name, call.scope, call.import_scope)
                )
            )
        ):
            scope = call.scope
            for enclosing, type_id in call.receiver_types:
                # Members declared by a nearer type precede an enclosing type's base members.
                while scope and scope != enclosing:
                    member = scope + "." + receiver
                    self._lookup_names(item.owner, [member])
                    if self._declared(item, member):
                        break
                    scope = scope.rpartition(".")[0]
                if scope != enclosing:
                    break
                member = enclosing + "." + receiver
                self._lookup_names(item.owner, [member])
                if self._declared(item, member):
                    break
                key = (type_id, receiver)
                if key not in inherited:
                    inherited[key] = self._inherited_member(item, enclosing, type_id, receiver)
                if inherited[key] is not None:
                    return [], None, "unresolved_receiver", ()
        for field in call.receiver_fields:
            symbol = item.field_symbol(field)
            self._lookup_names(item.owner, [symbol])
            if owners := self.partial_fields.get(symbol):
                self._depend(item.owner, owners)
                return [], None, "unresolved_receiver", ()
        partial_receiver = bool(call.receiver_fields)
        names = (
            [call.local_function]
            if call.local_function
            else self._names(
                item,
                method if this_receiver else call.name,
                call.scope,
                call.import_scope,
                partial_receiver=partial_receiver,
                inherited_members=inherited if not qualifier or this_receiver else None,
            )
        )
        if not names:
            return [], None, "unresolved_receiver", ()
        rule_matches = [self.rules[name] for name in names if name in self.rules]
        if len(rule_matches) > 1:
            return [], None, "ambiguous_call", ()
        if rule_matches:
            rule = rule_matches[0]
            index = rule.get("argument", 0)
            expr = (
                call.arguments[index]
                if index < len(call.arguments) and not any(call.argument_names)
                else UNKNOWN
            )
            return (
                [
                    Effect(
                        rule["scheme"],
                        rule.get("mode", "single"),
                        (
                            ("literal", rule.get("prefix", "")),
                            *expr,
                            ("literal", rule.get("suffix", "")),
                        ),
                        "rule:" + rule["call"],
                    )
                ],
                None,
                None,
                (),
            )
        matches = [
            (owner, method, bindings)
            for name in names
            for owner, method in self.methods.get(name, ())
            if self._owner_visible(item, owner, name.rpartition(".")[0])
            and (not this_receiver or method.instance_member)
            and (not method.instance_member or has_instance and (not qualifier or this_receiver))
            and (bindings := self._bind(item, call, owner, method)) is not None
        ]
        if matches:
            self._depend(item.owner, (owner for owner, _, _ in matches))
            if len(matches) > 1:
                matches = self._non_generic_winner(item, call, matches)
            if len(matches) != 1:
                return [], None, "ambiguous_call", ()
            owner, method, bindings = matches[0]
            if bindings is False:
                return [], None, "unsupported_call_binding", ()
            self._depend(item.owner, (owner,))
            return [], method.identity, None, bindings
        if any(
            self._visible(item, owner) for name in names for owner, _ in self.methods.get(name, ())
        ):
            return [], None, "unsupported_call_binding", ()
        if method not in _LOADER_METHODS:
            return [], None, None, ()
        qualified = self._names(
            item, qualifier, call.scope, call.import_scope, partial_receiver=partial_receiver
        )
        # A project type with the same visible qualifier takes precedence.
        if any(
            self._visible(item, owner) for name in qualified for owner in self.types.get(name, ())
        ):
            self._depend(
                item.owner, (owner for name in qualified for owner in self.types.get(name, ()))
            )
            return [], None, "unresolved_loader", ()
        signatures = {LOADERS[name] for name in names if name in LOADERS}
        if len(signatures) != 1:
            return [], None, "unresolved_loader", ()
        scheme, mode = signatures.pop()
        expression = call.arguments[0] if call.arguments else UNKNOWN
        if any(call.argument_names):
            key_names = ("path",) if scheme == "resources" else ("key",)
            if method == "LoadAssetsAsync":
                key_names = ("key", "keys")
            expression = next(
                (
                    expr
                    for index, expr in enumerate(call.arguments)
                    if call.argument_names[index] in key_names
                    or index == 0
                    and not call.argument_names[index]
                ),
                UNKNOWN,
            )
        return (
            [
                Effect(
                    scheme,
                    mode,
                    expression,
                    "call:" + call.name,
                    call.target_type,
                )
            ],
            None,
            None,
            (),
        )

    def affected(self, changed: set[str]) -> set[str]:
        result, pending = set(changed), list(changed)
        while pending:
            self.check()
            for owner in self.reverse.get(pending.pop(), set()) - result:
                result.add(owner)
                pending.append(owner)
        return result

    def _bound(self, item: Facts, expression: Expr, arguments: dict[str, Expr]) -> Expr:
        expression = self._expand(item, expression, arguments)
        if any(kind != "literal" for kind, _ in expression):
            return UNKNOWN
        return (("literal", "".join(value for _, value in expression)),)

    def _effects(self, owner: str, call_index: int) -> Iterator[Effect | str]:
        # Shared local call plans are traversed only with a concrete binding (or
        # one canonical unknown). Frames, not Python recursion, support deep code.
        frames = [("", self.facts[owner], iter((call_index,)), {}, None)]
        active = set()
        seen = OrderedDict()
        unknown_seen = set()
        while frames:
            self.check()
            identity, item, calls, arguments, evidence = frames[-1]
            index = next(calls, None)
            if index is None:
                frames.pop()
                active.discard(identity)
                continue
            call = item.calls[index]
            direct, child, issue, bindings = self.resolutions[item.owner][index]
            if issue:
                yield issue
            for effect in direct:
                yield Effect(
                    effect.scheme,
                    effect.mode,
                    self._bound(item, effect.expression, arguments),
                    evidence or effect.evidence,
                    effect.target_type,
                )
            if not child:
                continue
            if child in active:
                yield "recursive_wrapper"
                continue
            child_item, method = self.method_ids[child]
            values = tuple(self._bound(item, expr, arguments) for expr in bindings)
            state = (child, values)
            symbolic = all(value == UNKNOWN for value in values)
            summary = self.unknown_summaries.get(child) if symbolic else None
            if summary is not None:
                for value in summary:
                    if isinstance(value, str):
                        yield value
                    else:
                        yield Effect(
                            value.scheme,
                            value.mode,
                            value.expression,
                            evidence or "wrapper:" + call.name,
                            value.target_type,
                        )
                continue
            if symbolic and child in unknown_seen:
                continue
            if not symbolic and state in seen:
                seen.move_to_end(state)
                continue
            if symbolic:
                # At most one unknown state per method, bounded by program size.
                unknown_seen.add(child)
            else:
                seen[state] = None
            # This is an evictable memo, not a depth/work/result limit. Eviction
            # permits recomputation; the publication sink deduplicates evidence.
            if len(seen) > 4096:
                seen.popitem(last=False)
            active.add(child)
            frames.append(
                (
                    child,
                    child_item,
                    iter(method.calls),
                    dict(zip(method.parameters, values)),
                    evidence or "wrapper:" + call.name,
                )
            )

    def events(self, owner: str, lookups: CatalogLookups | None = None) -> Iterator[Edge | dict]:
        """Stream concrete evidence without retaining a wrapper's entire fanout."""
        self.check()
        yield from self.facts[owner].diagnostics
        for call_index in range(len(self.facts[owner].calls)):
            yield from self._call_events(owner, call_index, lookups)

    def call_lookups(self, owner: str, call_index: int) -> Iterator[tuple[Effect, str] | str]:
        """Keep bound loader scheme and mode available before projecting into graph edges."""
        issues = set()
        for effect in self._effects(owner, call_index):
            if isinstance(effect, str):
                issues.add(effect)
                continue
            expr = effect.expression
            if any(kind != "literal" for kind, _ in expr):
                # No catalog entry can resolve a key the source did not reveal.
                issues.add("dynamic_key")
                continue
            yield effect, "".join(value for _, value in expr)
        yield from sorted(issues)

    def _call_events(
        self, owner: str, call_index: int, lookups: CatalogLookups | None
    ) -> Iterator[Edge | dict]:
        call = self.facts[owner].calls[call_index]
        for lookup in self.call_lookups(owner, call_index):
            if isinstance(lookup, str):
                yield {"line": call.line, "call": call.name, "reason": lookup}
                continue
            effect, key = lookup
            with closing(
                self.catalog.iter_resolved_detail(
                    effect.scheme, key, effect.mode, lookups=lookups, visit=self.check
                )
            ) as matches:
                for target, reason, subobject in matches:
                    if reason and reason != "excluded":
                        yield {"line": call.line, "call": call.name, "reason": reason, "key": key}
                    if target is not None:
                        yield Edge(
                            target,
                            effect.scheme + "_load",
                            key,
                            call.line,
                            "possible",
                            effect.evidence,
                            target_type=effect.target_type,
                            subobject=subobject,
                        )

    def direct_dependencies(self, owner: str) -> set[str]:
        """Store local relationships; the workspace walks them for invalidation."""
        self.check()
        return set(self.dependencies.get(owner, ()))

    def transitive_dependencies(self, owner: str) -> set[str]:
        # Transitive dependencies ensure a changed constant inside a wrapper also
        # invalidates callers, even when the wrapper's own source is unchanged.
        result = set()
        pending = list(self.dependencies[owner])
        while pending:
            self.check()
            dependency = pending.pop()
            if dependency in result:
                continue
            result.add(dependency)
            pending.extend(self.dependencies[dependency] - result)
        return result

    def analyze(self, owner: str) -> Analysis:
        # Convenience API for bounded component callers. The reconciler consumes
        # events into a disk-backed staging sink for potentially large owners.
        result = Analysis(catalog_lookups=CatalogLookups())
        result.unresolved.extend(self.facts[owner].diagnostics)
        for call_index in range(len(self.facts[owner].calls)):
            edges, issues = set(), set()
            for event in self._call_events(owner, call_index, result.catalog_lookups):
                if isinstance(event, Edge):
                    if event not in edges:
                        edges.add(event)
                        result.edges.append(event)
                else:
                    key = tuple(sorted(event.items()))
                    if key not in issues:
                        issues.add(key)
                        result.unresolved.append(event)
        result.dependencies = self.transitive_dependencies(owner)
        return result


class SerializedScanError(ValueError):
    """Serialized source cannot be safely scanned."""


SERIALIZED_COVERAGE = "lexical_serialized_guid_fields_untyped"
_SERIALIZED_FIELDS = {"guid", "fileID", "m_AssetGUID", "m_SubObjectName", "m_SubObjectGUID"}


@dataclass(frozen=True, slots=True)
class SerializedEdge(Edge):
    source_file_id: str = ""
    source_field_path: str = ""


class SerializedReference(NamedTuple):
    guid: str
    line: int
    file_id: str | None
    subobject: str = ""
    subobject_guid: str = ""
    source_file_id: str = ""
    source_field_path: str = ""
    local: bool = False

    def edge(self) -> Edge:
        object_reference = self.file_id is not None
        if self.local:
            field, kind = "fileID", "serialized_local_reference"
        elif object_reference:
            field, kind = "guid", "serialized_object_reference"
        else:
            field, kind = "m_AssetGUID", "serialized_guid_field"
        identity = (
            {"source_file_id": self.source_file_id, "source_field_path": self.source_field_path}
            if self.source_file_id and self.source_field_path
            else {}
        )
        return (SerializedEdge if identity else Edge)(
            "asset:" + self.guid,
            kind,
            self.guid,
            self.line,
            "possible",
            field + "; type_unverified",
            source_pointer=field,
            target_file_id=self.file_id or "",
            subobject=self.subobject,
            subobject_guid=self.subobject_guid,
            **identity,
        )


@dataclass(slots=True)
class _YamlContainer:
    segment: str | None
    fields: dict | None
    index: int = 0
    expecting_key: bool = True
    key: str | None = None
    key_line: int = 0

    def child(self, event) -> str | None:
        if self.fields is None:
            self.index += 1
            return str(self.index - 1)
        if self.expecting_key:
            self.index += 1
            self.expecting_key = False
            self.key = event.value if isinstance(event, ScalarEvent) else None
            self.key_line = event.start_mark.line + 1
            return None
        self.expecting_key = True
        if self.key in _SERIALIZED_FIELDS and isinstance(event, ScalarEvent):
            if self.key in self.fields:
                raise SerializedScanError("Duplicate serialized identity field")
            self.fields[self.key] = (event.value, self.key_line)
        return self.key


def iter_serialized_references(
    source: str, *, owner_guid: str = "", check: Callable[[], None] = lambda: None
) -> Iterator[SerializedReference]:
    stack = []
    source_file_id = ""

    def field_path(name):
        if not source_file_id or any(frame.segment is None for frame in stack):
            return ""
        parts = [frame.segment for frame in stack[1:]] + [name]
        return "/" + "/".join(part.replace("~", "~0").replace("/", "~1") for part in parts)

    def finish(fields):
        if not fields:
            return
        if owner_guid and stack[-1].index == 1 and "fileID" in fields:
            value, line = fields["fileID"]
            if re.fullmatch(r"-?0*[1-9][0-9]*", value) and (path := field_path("fileID")):
                yield SerializedReference(
                    owner_guid,
                    line,
                    value,
                    source_file_id=source_file_id,
                    source_field_path=path,
                    local=True,
                )
            return
        for field_name in ("guid", "m_AssetGUID"):
            value = fields.get(field_name)
            if value is None or not _GUID.fullmatch(value[0]) or set(value[0]) == {"0"}:
                continue
            file_id = fields.get("fileID", ("", 0))[0]
            if field_name == "guid" and not re.fullmatch(r"-?[0-9]+", file_id):
                continue
            guid = value[0].lower()
            sub_guid = fields.get("m_SubObjectGUID", ("", 0))[0]
            path = field_path(field_name)
            yield SerializedReference(
                guid,
                value[1],
                file_id if field_name == "guid" else None,
                fields.get("m_SubObjectName", ("", 0))[0] if field_name == "m_AssetGUID" else "",
                sub_guid.lower()
                if field_name == "m_AssetGUID" and _GUID.fullmatch(sub_guid)
                else "",
                source_file_id if path else "",
                path,
            )

    # Unity reuses the first document's !u! directive across document boundaries
    # and may append a stripped marker. Expand only genuine object headers.
    source = re.sub(
        r"(?m)^---[ \t]+!u!(\d+)[ \t]+(&-?\d+)(?:[ \t]+stripped)?(?=[ \t]*(?:\r?$|#))",
        r"--- !<tag:unity3d.com,2011:\1> \2",
        source,
    )
    # Parser events preserve flow/block structure and sequence indices without
    # constructing tagged objects, following aliases, or retaining the YAML tree.
    try:
        for event in yaml.parse(source, Loader=getattr(yaml, "CSafeLoader", yaml.SafeLoader)):
            check()
            if isinstance(event, (MappingStartEvent, SequenceStartEvent)):
                if not stack:
                    source_file_id = event.anchor or ""
                    if not (event.tag or "").startswith(
                        "tag:unity3d.com,2011:"
                    ) or not re.fullmatch(r"-?\d+", source_file_id):
                        source_file_id = ""
                segment = stack[-1].child(event) if stack else ""
                stack.append(
                    _YamlContainer(segment, {} if isinstance(event, MappingStartEvent) else None)
                )
            elif isinstance(event, (ScalarEvent, AliasEvent)) and stack:
                stack[-1].child(event)
            elif isinstance(event, (MappingEndEvent, SequenceEndEvent)):
                yield from finish(stack[-1].fields)
                stack.pop()
    except yaml.YAMLError as error:
        raise SerializedScanError("Serialized YAML could not be scanned") from error


def serialized_references(
    source: str, catalog: Catalog, *, check: Callable[[], None] = lambda: None
) -> Analysis:
    return Analysis(
        edges=[ref.edge() for ref in iter_serialized_references(source, check=check)],
        coverage=SERIALIZED_COVERAGE,
    )
