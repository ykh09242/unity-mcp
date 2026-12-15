"""Budgets for caller-controlled patterns used by script search and editing."""

import asyncio
from contextvars import Context
from itertools import islice
import re
from threading import BoundedSemaphore, Event
from time import monotonic
from typing import Callable, TypeVar

import regex

MAX_PATTERN_CHARS = 2048
MAX_TEXT_CHARS = 4_194_304
MAX_MATCHES = 100_000
TIMEOUT_SECONDS = 0.5
TOTAL_TIMEOUT_SECONDS = 10.0
MAX_WORK_CHARS = 128_000_000

_REGEX_WORKERS = BoundedSemaphore(2)
_RegexResult = TypeVar("_RegexResult")


class WorkBudget:
    """Mutable per-request accounting shared by matching and postprocessing."""

    def __init__(self) -> None:
        self.deadline = monotonic() + TOTAL_TIMEOUT_SECONDS
        self.remaining = MAX_WORK_CHARS
        self.cancelled = Event()

    def check(self) -> None:
        if self.cancelled.is_set():
            raise TimeoutError("Regex work cancelled")
        if monotonic() >= self.deadline:
            raise TimeoutError("Regex total work timed out")

    def consume(self, amount: int) -> None:
        self.check()
        self.remaining -= amount
        if self.remaining < 0:
            raise ValueError("Regex total work exceeds the character budget")

    def timeout(self) -> float:
        self.check()
        return min(TIMEOUT_SECONDS, max(0.000001, self.deadline - monotonic()))


_CR_LINE_START = r"(?:^|(?<=\r)(?!\n))"
# Before any CR, or at a native end that is not the LF of a CRLF.
_CR_LINE_END = r"(?:(?=\r)|(?!(?<=\r)\n)$)"


_INLINE_FLAGS = re.compile(r"\(\?([a-zA-Z0-9]*)(?:-([a-zA-Z0-9]+))?([:)])")


def _verbose_inline_flags(pattern: str, start: int):
    if not pattern.startswith("(?", start):
        return None
    flags = []
    index = start + 2
    while index < len(pattern):
        char = pattern[index]
        if char.isspace():
            index += 1
        elif char == "#":
            newline = pattern.find("\n", index)
            index = len(pattern) if newline == -1 else newline + 1
        elif char.isascii() and (char.isalnum() or char == "-"):
            flags.append(char)
            index += 1
        else:
            match = _INLINE_FLAGS.fullmatch("(?" + "".join(flags) + char)
            return (match, index + 1) if match else None
    return None


def cr_line_anchors(pattern: str, *, multiline: bool = True, verbose: bool = False) -> str:
    """Let multiline ``^`` and ``$`` meet CR, LF and CRLF line endings alike."""
    out = []
    i = 0
    in_class = False
    scopes = []
    while i < len(pattern):
        char = pattern[i]
        if char == "\\":
            out.append(pattern[i : i + 2])
            i += 2
            continue
        if in_class:
            if pattern.startswith("[:", i):
                posix_class = re.match(r"\[:\^?[A-Za-z0-9_]+:\]", pattern[i:])
                if posix_class:
                    out.append(posix_class[0])
                    i += len(posix_class[0])
                    continue
            in_class = char != "]"
        elif pattern.startswith("(?#", i):
            # A comment ends at the first ')' and its anchors are text.
            end = i + 3
            while end < len(pattern) and pattern[end] != ")":
                end += 2 if pattern[end] == "\\" else 1
            end = min(len(pattern), end + 1)
            out.append(pattern[i:end])
            i = end
            continue
        elif verbose and char == "#":
            end = pattern.find("\n", i)
            end = len(pattern) if end < 0 else end
            out.append(pattern[i:end])
            i = end
            continue
        elif char == "(":
            parsed = _verbose_inline_flags(pattern, i) if verbose else None
            options = parsed[0] if parsed else _INLINE_FLAGS.match(pattern, i)
            if options and (options[1] or options[2]):
                if options[3] == ":":
                    scopes.append((multiline, verbose))
                enabled, disabled = options[1], options[2] or ""
                multiline = (multiline or "m" in enabled) and "m" not in disabled
                verbose = (verbose or "x" in enabled) and "x" not in disabled
                end = parsed[1] if parsed else options.end()
                out.append(pattern[i:end])
                i = end
                continue
            scopes.append((multiline, verbose))
        elif char == ")" and scopes:
            multiline, verbose = scopes.pop()
        elif char == "[":
            in_class = True
            # A leading ']' (after an optional '^') is a literal member of the class.
            end = i + 1 + (pattern[i + 1 : i + 2] == "^")
            if pattern[end : end + 1] == "]":
                out.append(pattern[i : end + 1])
                i = end + 1
                continue
        elif multiline and char == "^":
            char = _CR_LINE_START
        elif multiline and char == "$":
            char = _CR_LINE_END
        out.append(char)
        i += 1
    return "".join(out)


def _compile(pattern: str, text: str, flags: int):
    if len(pattern) > MAX_PATTERN_CHARS:
        raise ValueError(f"Regex pattern exceeds {MAX_PATTERN_CHARS} characters")
    if len(text) > MAX_TEXT_CHARS:
        raise ValueError(f"Regex input exceeds {MAX_TEXT_CHARS} characters")
    repetitions = re.findall(r"\{(\d*)(?:,(\d*))?\}", pattern)
    if any(int(value) > MAX_TEXT_CHARS for bounds in repetitions for value in bounds if value):
        raise ValueError("Regex repetition exceeds the input size limit")
    pattern = cr_line_anchors(
        pattern, multiline=bool(flags & regex.MULTILINE), verbose=bool(flags & regex.VERBOSE)
    )
    return regex.compile(pattern, flags | regex.VERSION0)


def find_matches(
    pattern: str,
    text: str,
    flags: int = 0,
    limit: int = MAX_MATCHES,
    *,
    budget: WorkBudget | None = None,
    truncate: bool = False,
    window: tuple[int, int] | None = None,
):
    """Return bounded matches or a selected window and the exact full count."""
    budget = budget or WorkBudget()
    budget.consume(len(text) + len(pattern))
    compiled = _compile(pattern, text, flags)
    iterator = islice(compiled.finditer(text, timeout=budget.timeout()), limit + 1)
    if window is None:
        matches = list(iterator)
        total = len(matches)
    else:
        start, size = window
        total = 0
        matches = []
        for total, match in enumerate(iterator, 1):
            if start < total <= start + size:
                matches.append(match)
            if total % 1024 == 0:
                budget.check()
    budget.consume(total)
    if total > limit and not truncate:
        raise ValueError(f"Regex exceeds the {limit} match limit; use a narrower pattern")
    return matches if window is None else (matches, total)


def search(pattern: str, text: str, flags: int = 0, *, budget: WorkBudget | None = None):
    budget = budget or WorkBudget()
    budget.consume(len(text) + len(pattern))
    match = _compile(pattern, text, flags).search(text, timeout=budget.timeout())
    budget.check()
    return match


def substitute(
    pattern: str,
    replacement: str,
    text: str,
    count: int,
    flags: int = 0,
    *,
    budget: WorkBudget | None = None,
):
    budget = budget or WorkBudget()
    budget.consume(len(text) + len(pattern) + len(replacement))
    if count < 0:
        raise ValueError("Regex replacement count must be nonnegative")
    if len(replacement) + replacement.count("\\") * len(text) > MAX_TEXT_CHARS:
        raise ValueError("Regex replacement expansion exceeds the output size limit")
    compiled = _compile(pattern, text, flags)
    # Bound replacement expansion before allocating a potentially enormous result.
    pieces = []
    cursor = 0
    length = 0
    for i, match in enumerate(compiled.finditer(text, timeout=budget.timeout())):
        budget.check()
        if count and i >= count:
            break
        if i >= MAX_MATCHES:
            raise ValueError("Regex replacement exceeds the match limit")
        part = text[cursor : match.start()] + match.expand(replacement)
        length += len(part)
        budget.consume(len(part))
        if length > MAX_TEXT_CHARS:
            raise ValueError("Regex replacement exceeds the output size limit")
        pieces.append(part)
        cursor = match.end()
    length += len(text) - cursor
    if length > MAX_TEXT_CHARS:
        raise ValueError("Regex replacement exceeds the output size limit")
    pieces.append(text[cursor:])
    budget.consume(len(text) - cursor + length)
    result = "".join(pieces)
    budget.check()
    return result


async def run_work(
    budget: WorkBudget,
    work: Callable[[], _RegexResult],
    *,
    workers: BoundedSemaphore | None = None,
) -> _RegexResult:
    """Keep queued/running script regex work bounded until the worker exits."""
    budget.check()
    workers = _REGEX_WORKERS if workers is None else workers
    if not workers.acquire(blocking=False):
        raise ValueError("Script regex workers are busy; retry later")

    def run() -> _RegexResult:
        try:
            budget.check()
            return work()
        finally:
            workers.release()

    # Submit before awaiting so even a queued cancelled request eventually
    # releases admission in the worker.
    try:
        from services.execution_receipt_context import submit_owned_executor

        future = submit_owned_executor(asyncio.get_running_loop(), None, run)
    except BaseException:
        workers.release()
        raise
    try:
        # Waiting must not cancel the admitted worker. Unlike shield on Python
        # 3.14, wait leaves late exception reporting to our cancellation observer.
        await asyncio.wait({future})
        return future.result()
    except asyncio.CancelledError:
        budget.cancelled.set()
        future.add_done_callback(
            lambda finished: finished.exception() if not finished.cancelled() else None,
            context=Context(),
        )
        raise
