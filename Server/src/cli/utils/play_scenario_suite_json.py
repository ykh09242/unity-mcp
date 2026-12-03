"""Frame a standard suite JSON object for bounded, single-child offline reads."""

from collections.abc import Iterator
import json
from typing import BinaryIO

from pydantic import JsonValue
from models.play_scenario_limits import MAX_SUITE_SCENARIOS, REPORT_BYTES
from cli.utils.play_scenario_soak import parse_soak_json

# ASCII JSON escaping can expand a UTF-8 native report by up to three times
# (a supplementary character becomes two escapes). Reserve its case envelope.
CASE_BYTES = 3 * REPORT_BYTES + 64 * 1024
SUITE_BYTES = REPORT_BYTES + MAX_SUITE_SCENARIOS * CASE_BYTES + 3


def encode_suite(raw: dict[str, JsonValue]) -> bytes:
    """Keep the public JSON shape, placing the header and each child on separate lines."""
    cases = raw["scenarios"]
    header = {key: value for key, value in raw.items() if key != "scenarios"}
    header["scenarios"] = []
    line = json.dumps(header, separators=(",", ":")).encode("ascii")[:-2] + b"\n"
    if len(line) > REPORT_BYTES or not isinstance(cases, list) or len(cases) > MAX_SUITE_SCENARIOS:
        raise ValueError("Suite header exceeds its report bound")
    chunks = [line]
    for index, case in enumerate(cases):
        end = b",\n" if index + 1 < len(cases) else b"\n"
        line = json.dumps(case, separators=(",", ":")).encode("ascii") + end
        if len(line) > CASE_BYTES:
            raise ValueError("Suite child exceeds its report bound")
        chunks.append(line)
    chunks.append(b"]}\n")
    return b"".join(chunks)


def read_suite(stream: BinaryIO) -> tuple[dict[str, JsonValue], Iterator[dict[str, JsonValue]]]:
    """Admit the large-file path only for an explicitly framed suite."""
    line = stream.readline(REPORT_BYTES + 1)
    if line == b"{\n":
        return _read_pretty_suite(stream)
    if len(line) > REPORT_BYTES or not line.endswith(b'"scenarios":[\n'):
        raise ValueError("Large input requires a suite exported with bounded child records")
    return parse_soak_json(line + b"]}"), _read_suite_cases(stream)


def _read_suite_cases(stream: BinaryIO) -> Iterator[dict[str, JsonValue]]:
    """Check record lengths, JSON separators, case count and an exact file ending."""
    line = stream.readline(CASE_BYTES + 1)
    count = 0
    while line != b"]}\n":
        count += 1
        if count > MAX_SUITE_SCENARIOS or len(line) > CASE_BYTES or not line.endswith(b"\n"):
            raise ValueError("Incomplete or oversized suite child record")
        more = line.endswith(b",\n")
        yield parse_soak_json(line[:-2] if more else line[:-1])
        line = stream.readline(CASE_BYTES + 1)
        if more == (line == b"]}\n"):
            raise ValueError("Invalid suite child separator")
    if stream.read(1):
        raise ValueError("Unexpected data after suite")


def _read_pretty_suite(
    stream: BinaryIO,
) -> tuple[dict[str, JsonValue], Iterator[dict[str, JsonValue]]]:
    """Index child byte ranges in older indent=2 exports, including fields after scenarios."""
    header = bytearray(b"{\n")
    while True:
        line = stream.readline(REPORT_BYTES - len(header) + 1)
        if not line or len(header) + len(line) > REPORT_BYTES:
            raise ValueError("Large input requires a bounded suite header")
        header.extend(line)
        if line == b'  "scenarios": [\n':
            break
    records = []
    while True:
        start = stream.tell()
        if stream.readline(7) != b"    {\n" or len(records) >= MAX_SUITE_SCENARIOS:
            raise ValueError("Invalid or excessive suite child records")
        while True:
            used = stream.tell() - start
            line = stream.readline(CASE_BYTES - used + 1)
            if not line or used + len(line) > CASE_BYTES:
                raise ValueError("Incomplete or oversized suite child record")
            if line in (b"    },\n", b"    }\n"):
                break
        records.append((start, stream.tell() - start - (2 if line.endswith(b",\n") else 1)))
        if line == b"    }\n":
            break
    end = stream.readline(6)
    if end not in (b"  ],\n", b"  ]\n"):
        raise ValueError("Invalid suite child array ending")
    header.extend(end)
    header.extend(stream.read(max(0, REPORT_BYTES + 1 - len(header))))
    if len(header) > REPORT_BYTES:
        raise ValueError("Suite metadata exceeds its report bound")

    def cases() -> Iterator[dict[str, JsonValue]]:
        for offset, length in records:
            stream.seek(offset)
            yield parse_soak_json(stream.read(length))

    return parse_soak_json(bytes(header)), cases()
