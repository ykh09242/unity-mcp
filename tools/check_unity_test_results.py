"""Gate Unity CI on both the runner outcome and its NUnit result file."""

from __future__ import annotations

import argparse
from collections.abc import Sequence
from pathlib import Path
import xml.etree.ElementTree as ET


def escape_data(value: str) -> str:
    return value.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")


def escape_property(value: str) -> str:
    return escape_data(value).replace(":", "%3A").replace(",", "%2C")


def check_results(
    path: Path,
    runner_outcome: str,
    required_tests: Sequence[str] | None = None,
    *,
    exact_inventory: bool = False,
) -> int:
    runner_failed = runner_outcome != "success"
    if runner_failed:
        print(f"::error::Unity test runner did not succeed: {escape_data(runner_outcome)}")
    for required in required_tests or ():
        if (
            not isinstance(required, str)
            or "." not in required
            or not all(part.isidentifier() for part in required.split("."))
        ):
            print(f"::error::Invalid required test method: {escape_data(str(required))}")
            return 1
    try:
        root = ET.parse(path).getroot()
        if root.tag != "test-run":
            raise ValueError("Expected an NUnit test-run result")
        total = int(root.attrib["total"])
        passed = int(root.attrib["passed"])
        failed = int(root.attrib["failed"])
        inconclusive = int(root.attrib["inconclusive"])
        skipped = int(root.attrib["skipped"])
        # Unity writes total as exactly the sum of these four buckets (NUnit 3.5 has no Warning).
        counts = (total, passed, failed, inconclusive, skipped)
        if min(counts) < 0 or passed + failed + inconclusive + skipped != total:
            raise ValueError("Invalid NUnit result counts")
    except (OSError, ET.ParseError, ValueError, KeyError) as exc:
        print(f"::error::Cannot validate Unity test results: {escape_data(str(exc))}")
        return 1

    print(
        f"Results: {passed} passed, {failed} failed, {inconclusive} inconclusive, {skipped} skipped (total: {total})"
    )
    requirements_failed = False
    # Index once. Ordinary gates assert a subset of the run. Owned method
    # launches also reject extras, including aliases with a different method.
    recorded = {}
    for case in root.iter("test-case"):
        fullname = case.get("fullname", "")
        name, suffix, _ = fullname.partition("(")
        if exact_inventory and case.get("classname") and case.get("methodname"):
            name = case.get("classname") + "." + case.get("methodname")
        elif exact_inventory and suffix and not fullname.endswith(")"):
            name = ""
        recorded.setdefault(name, []).append(case)
        if not exact_inventory and suffix:
            recorded.setdefault(fullname, []).append(case)
    if exact_inventory:
        for extra in recorded.keys() - set(required_tests or ()):
            print(f"::error::Unexpected test method: {escape_data(extra)}")
            requirements_failed = True
    for required in required_tests or ():
        matching = recorded.get(required, ())
        if not matching:
            print(f"::error::Required test was not recorded: {escape_data(required)}")
            requirements_failed = True
        for case in matching:
            if case.get("result") != "Passed":
                name = escape_property(case.get("fullname", ""))
                result = escape_data(case.get("result", "<missing>"))
                print(f"::error title=Required test did not pass: {name}::{result}")
                requirements_failed = True
    # Unity's command-line runner exits 2 (failed) for any Inconclusive test (Assert.Inconclusive,
    # Assume.That), so the runner outcome already fails such a run. Name each one so the log says why.
    inconclusive_cases = [
        case for case in root.iter("test-case") if case.get("result") == "Inconclusive"
    ]
    for case in inconclusive_cases:
        name = case.get("fullname") or case.get("name") or "<unknown>"
        reason = (case.findtext("reason/message") or "").strip()
        first_line = reason.splitlines()[0] if reason else "(no message)"
        print(f"::error title=Inconclusive: {escape_property(name)}::{escape_data(first_line)}")
    failures = [case for case in root.iter("test-case") if case.get("result") == "Failed"]
    for case in failures:
        name = case.get("fullname") or case.get("name") or "<unknown>"
        failure = case.find("failure")
        message = (failure.findtext("message") or "").strip() if failure is not None else ""
        stack = (failure.findtext("stack-trace") or "").strip() if failure is not None else ""
        first_line = message.splitlines()[0] if message else "(no message)"
        print(f"::error title=Failed: {escape_property(name)}::{escape_data(first_line)}")
        print(f"::group::Failure details — {escape_data(name)}")
        # Escape test-controlled newlines so they cannot inject workflow commands.
        if message:
            print(f"Message: {escape_data(message)}")
        if stack:
            print(f"Stack trace: {escape_data(stack)}")
        print("::endgroup::")

    # result is NUnit's ResultState string: "Passed", "Failed(Child)", "Failed:Cancelled", ... A clean
    # run that contains any [Ignore]d test reports "Skipped:Ignored", so accept Skipped as well.
    status = root.get("result", "").split(":")[0].split("(")[0]
    if failures or failed or status not in ("Passed", "Skipped"):
        print("::error::Unity reported an unsuccessful test run")
        return 1
    if total == 0 or passed == 0:
        print("::error::Unity did not execute any passing tests")
        return 1
    if inconclusive or inconclusive_cases:
        print(
            "::error::Unity fails a run with inconclusive tests; use Assert.Ignore for environment guards"
        )
        return 1
    recorded_passes = sum(case.get("result") == "Passed" for case in root.iter("test-case"))
    if recorded_passes != passed:
        print(
            f"::error::NUnit declares {passed} passing tests but contains {recorded_passes} passing test-case records"
        )
        return 1
    return 1 if runner_failed or requirements_failed else 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("results", type=Path)
    parser.add_argument("--runner-outcome", required=True)
    parser.add_argument(
        "--require-test",
        action="append",
        default=[],
        metavar="FULLY_QUALIFIED_METHOD",
        help="Require this exact method and every recorded parameterized case to pass (repeatable).",
    )
    args = parser.parse_args()
    return check_results(args.results, args.runner_outcome, args.require_test)


if __name__ == "__main__":
    raise SystemExit(main())
