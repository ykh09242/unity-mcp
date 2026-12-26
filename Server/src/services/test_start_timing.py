"""One opt-in, request-local summary of test admission and the separate initial wait."""

from contextlib import contextmanager
from contextvars import ContextVar


_active = ContextVar("test_start_timing", default=None)
_PHASES = (
    "selection",
    "scan",
    "source",
    "import",
    "pre_send",
    "handoff",
    "acknowledgement",
    "wait",
)


class _Timing:
    def __init__(self, clock):
        self.clock = clock
        self.deadline = self.last = self.phase = self.limit = None
        self.elapsed = {}
        self.remaining = {}
        self.outcome = "not_dispatched"

    def step(self, phase, now=None):
        if self.phase == phase:
            return
        if now is None:
            now = self.clock()
        if self.phase is not None:
            previous = self.phase
            self.elapsed[previous] = self.elapsed.get(previous, 0) + max(0, now - self.last)
            if previous != "wait":
                self.remaining[previous] = max(0, self.deadline - now)
                if now >= self.deadline and not self.limit:
                    self.limit = previous
        self.phase, self.last = phase, now
        if phase == "handoff":
            # Transport ownership is uncertain until a validated answer or a proven refusal.
            self.outcome = "unknown"

    def summary(self):
        stopped = self.phase
        self.step(None)
        if self.outcome != "acknowledged":
            self.limit = self.limit or stopped
        phases = dict.fromkeys(_PHASES)
        for phase, seconds in self.elapsed.items():
            phases[phase] = {
                "elapsed_ms": round(1000 * seconds, 3),
                "remaining_ms": round(1000 * self.remaining[phase], 3)
                if phase in self.remaining
                else None,
            }
        return {
            "event": "test_start_timing",
            "outcome": self.outcome,
            "limiting_phase": self.limit,
            "phases": phases,
        }


@contextmanager
def capture(clock, emit):
    """Share a Click start and its wait across asyncio.run, without storing request data."""
    trace = _Timing(clock)
    token = _active.set(trace)
    try:
        yield
    finally:
        _active.reset(token)
        if trace.phase is not None:
            try:
                emit(trace.summary())
            except Exception:
                # An unavailable diagnostic sink must not replace the operation's result.
                pass


def active():
    return _active.get() is not None


def begin(started, deadline):
    trace = _active.get()
    if trace is not None:
        trace.deadline = deadline
        trace.step("selection", started)


def step(phase, now=None):
    trace = _active.get()
    if trace is not None:
        trace.step(phase, now)


def answer(outcome):
    trace = _active.get()
    if trace is not None:
        trace.outcome = outcome
        if outcome == "acknowledged":
            trace.step("acknowledgement")
