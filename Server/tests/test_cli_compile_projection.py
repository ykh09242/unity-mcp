"""Legacy refresh acknowledgements expose only one validated compile observation."""

import json

import pytest

from tests.test_cli_receipt_projections import (
    COMPILE_ID,
    OTHER_ID,
    compile_args,
    invoke,  # noqa: F401
)
from tests.test_compile_job_contracts import native_job


@pytest.mark.parametrize("protected", [False, True])
@pytest.mark.parametrize("output", ["json", "text"])
@pytest.mark.parametrize("case", ["bare", "both", "primary", "matching", "legacy"])
def test_legacy_result_never_publishes_a_second_compile(invoke, protected, output, case):
    peer, run = invoke
    peer.wrapped = True
    nested = {"acknowledgement": "preserved"}
    if case != "legacy":
        nested.update(
            compilation=native_job(COMPILE_ID if case == "matching" else OTHER_ID, "success"),
            compilation_goal_satisfied=True,
        )
    if case == "both":
        nested["data"] = {"compilation": native_job(OTHER_ID, "success")}
    peer.execution_envelope = {"success": True, "result": nested}
    if case == "primary":
        peer.execution_envelope["data"] = {"compilation": native_job(COMPILE_ID, "failed")}
    args = compile_args(protected)
    args[args.index("json")] = output
    result = run(args, 0)
    assert len(peer.requests) == 1 + int(protected)
    assert OTHER_ID not in result.output
    assert "preserved" in result.output
    if output == "json":
        document = json.loads(result.stdout)
        if case == "legacy":
            assert document["result"] == {"acknowledgement": "preserved"}
        else:
            assert "result" not in document
            data = document["data"]
            assert data["acknowledgement"] == "preserved"
            assert data["compilation"]["compile_id"] == COMPILE_ID
            assert data["compilation_goal_satisfied"] is (case in {"matching", "primary"})
            if case == "primary":
                assert data["compilation"]["outcome"] == "failed"
