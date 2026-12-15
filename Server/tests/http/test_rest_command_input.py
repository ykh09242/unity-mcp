"""Exercise JSON admission on both public REST routes with inert registered peers."""

import asyncio
import json
from threading import Event, get_ident

import pytest
from starlette.requests import Request
from starlette.responses import JSONResponse

from tests.http.test_local_project_context import environment, hub_environment, payload  # noqa: F401
from tests.http.test_request_body_limit import invoke, scope_for
from tests.test_execution_receipt_integration import options
from tests.timing import await_signal, watchdog_timeout
from transport import rest_command_input as inputs
from transport.execution_receipts import ExecutionReceipts
from transport.request_body_limit_middleware import RequestBodyLimitMiddleware

JSON_HEADERS = {"content-type": "application/json"}


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize(
    "tool", ["manage_script", "manage_vfx", "batch_execute", "duplicate_target"]
)
async def test_repeated_command_fields_are_not_dispatched(environment, route, tool):
    _, _, a, b, client = environment
    params = {"action": "apply_text_edits", "edits": [{"newText": ""}]}
    if tool == "batch_execute":
        params = {"commands": [{"tool": "manage_script", "params": params}]}
    body = payload(a.root, command=tool, params=params)
    if route == "/api/command":
        body.pop("expected_project")
    raw = json.dumps(body)
    if tool == "duplicate_target":
        raw = (
            '{"unity_instance":"other","unity_instance":"selected",'
            + raw.replace("duplicate_target", "manage_vfx")[1:]
        )
    elif tool == "manage_vfx":
        raw = raw.replace('"params":', '"params":{"componentIndex":99},"params":')
    else:
        raw = raw.replace('"newText": ""', '"newText":"x","newText":""')
    response = await client.post(route, content=raw, headers=JSON_HEADERS)
    assert response.status_code == 400
    assert not a.executes and not b.executes


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize(
    "selectors,receipt",
    [
        ({"testNames": []}, False),
        ({"category_names": [" ", "\t"], "source_token": "b" * 64, "clear_stuck": "false"}, False),
        ({"assembly_names": [], "source_token": "b" * 64}, True),
    ],
)
async def test_rest_rejects_empty_test_selectors_before_legacy_native_dispatch(
    environment, route, selectors, receipt
):
    hub, _, a, b, client = environment
    body = payload(a.root, command="run_tests", params=selectors)
    if route == "/api/command":
        body.pop("expected_project")
    if receipt:
        body["execution"] = {
            "version": 1,
            "store_id": "c" * 32,
            "project_hash": a.project_hash,
            "idempotency_key": "fixture-test-selector",
        }

    response = await client.post(route, json=body)

    assert a.executes == b.executes == [] and hub._pending == {}
    assert response.status_code == 400, response.text
    result = response.json()
    assert result["success"] is False
    assert result["code"] == "invalid_test_selector"
    assert result["data"] == {"dispatch": "not_dispatched", "test_job_created": False}


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize(
    "selectors",
    [
        {},
        {"testNames": None, "test_names": [], "assembly_names": [["Assembly.Name"]]},
        {"clear_stuck": "TrUe", "testNames": []},
    ],
)
async def test_rest_preserves_valid_native_test_commands(environment, route, selectors):
    _, _, a, b, client = environment
    body = payload(a.root, command="run_tests", params=selectors)
    if route == "/api/command":
        body.pop("expected_project")

    async def reply():
        if a.executes[-1]["name"] == "get_compile_job":
            a.reply = {"success": True, "data": {}}
        else:
            a.reply = {"success": True, "data": {"job_id": "legacy-job"}}

    a.before_reply = reply
    response = await client.post(route, json=body)

    assert response.status_code == 200 and response.json()["success"] is True, response.text
    cleanup = selectors.get("clear_stuck") == "TrUe"
    assert [frame["name"] for frame in a.executes] == (
        ["run_tests"] if cleanup else ["get_compile_job", "run_tests"]
    )
    assert b.executes == [] and a.executes[-1]["params"] == selectors


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("explicit_source", [False, True])
@pytest.mark.parametrize(
    "probe",
    [
        {"success": False, "data": {"reason": "result_capacity"}},
        {"success": True, "data": {"status": "pending"}},
        {"status": "error", "result": {"success": True, "data": {}}},
        {"status": "success", "result": {"error": "probe refused", "data": {}}},
        {"status": "success", "result": {"success": False, "status": "success", "data": {}}},
        {"success": True, "_mcp_status": [], "data": {}},
        {"success": True, "source_freshness": {"status": ["bad"]}},
        {
            "success": True,
            "data": {
                "schema_version": "unity-mcp/compile_job@1",
                "compile_id": "other",
                "state": "running",
            },
        },
    ],
)
async def test_unknown_test_capability_cannot_submit_a_start(
    environment, route, explicit_source, probe
):
    _, _, a, b, client = environment
    params = {"source_token": "c" * 64} if explicit_source else {}
    body = payload(a.root, command="run_tests", params=params)
    if route == "/api/command":
        body.pop("expected_project")
    a.reply = probe
    response = await client.post(route, json=body)
    result = response.json()
    assert not result["success"] and result["data"]["dispatch"] == "not_dispatched"
    assert [command["name"] for command in a.executes] == ["get_compile_job"]
    assert not b.executes


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("loss", ["raised", "before_probe_frame", "after_probe_frame"])
async def test_test_capability_disconnect_refuses_before_native_start(
    environment, monkeypatch, route, loss
):
    from transport.command_dispatch import CommandNotDispatchedError

    hub, _, a, b, client = environment
    body = payload(a.root, command="run_tests", params={})
    if route == "/api/command":
        body.pop("expected_project")
    original = hub.send_command

    async def disconnect(target, command, params, **options):
        assert command == "get_compile_job"
        if loss == "raised":
            raise CommandNotDispatchedError("session disconnected before dispatch")
        if loss == "before_probe_frame":
            await a.endpoint.on_disconnect(a.websocket, 1001)
        else:

            async def after_frame():
                await a.endpoint.on_disconnect(a.websocket, 1001)

            a.before_reply = after_frame
        return await original(target, command, params, **options)

    monkeypatch.setattr(hub, "send_command", disconnect)
    response = await client.post(route, json=body)
    result = response.json()
    assert not result["success"] and result["data"]["dispatch"] == "not_dispatched"
    assert result["data"]["test_job_created"] is False
    if route == "/api/context-command" and loss != "raised":
        assert response.status_code == 200 and result["data"]["reason"] == "project_context_changed"
    else:
        assert response.status_code == 503
    assert [frame["name"] for frame in a.executes] == (
        ["get_compile_job"] if loss == "after_probe_frame" else []
    )
    assert not b.executes


@pytest.mark.asyncio
@pytest.mark.parametrize("owned", [False, True])
async def test_changed_context_after_test_dispatch_retains_the_original_target(environment, owned):
    from transport.local_project_context import local_project_context

    _, _, a, b, client = environment

    async def reply():
        if a.executes[-1]["name"] == "get_compile_job":
            a.reply = (
                {
                    "success": True,
                    "source_freshness": {"session_id": "editor-a", "test_job_identity": True},
                }
                if owned
                else {"success": True, "data": {}}
            )
        else:
            local_project_context.get().refuse("project_context_changed")
            a.reply = {"success": True, "data": {}}

    a.before_reply = reply
    result = (
        await client.post("/api/context-command", json=payload(a.root, command="run_tests"))
    ).json()
    assert not result["success"] and [frame["name"] for frame in a.executes] == [
        "get_compile_job",
        "run_tests",
    ]
    assert not b.executes
    data = result["data"]
    assert data["command_id"] == a.executes[-1]["id"] and data["unity_instance"] == a.project_hash
    assert data["reason"] == "outcome_unknown" and data["cause"] == "project_context_changed"
    if owned:
        assert data["next_read"]["job_id"] == a.executes[-1]["params"]["mode"]["job_id"]
    else:
        assert data["ownership"] == "unavailable" and "next_read" not in data


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("phase", ["probe", "legacy_start", "bound_start", "cleanup"])
async def test_rest_test_deadline_reports_only_the_start_that_reached_the_editor(
    environment, route, phase
):
    from transport.command_budget import http_request_budget

    hub, _, a, b, client = environment
    body = payload(
        a.root, command="run_tests", params={"clear_stuck": True} if phase == "cleanup" else {}
    )
    if route == "/api/command":
        body.pop("expected_project")

    async def expire_after_wire_frame():
        if a.executes[-1]["name"] == "get_compile_job" and phase != "probe":
            a.reply = (
                {
                    "success": True,
                    "source_freshness": {"test_job_identity": True, "session_id": "editor-a"},
                }
                if phase == "bound_start"
                else {"success": True, "data": {}}
            )
            return
        http_request_budget.get().scope.reschedule(asyncio.get_running_loop().time())
        await asyncio.Event().wait()

    a.before_reply = expire_after_wire_frame
    response = await asyncio.wait_for(client.post(route, json=body), timeout=watchdog_timeout())
    assert response.status_code == 200 and not response.json()["success"], response.text
    data = response.json()["data"]
    frames = [frame["name"] for frame in a.executes]
    assert not b.executes and not hub._pending
    if phase == "probe":
        assert frames == ["get_compile_job"]
        assert data["dispatch"] == "not_dispatched" and data["test_job_created"] is False
    elif phase == "cleanup":
        assert frames == ["run_tests"] and "ownership" not in data
    else:
        assert frames == ["get_compile_job", "run_tests"]
        assert data["reason"] == "outcome_unknown" and data["unity_instance"] == a.project_hash
        assert data["command_id"] == a.executes[-1]["id"]
        if phase == "legacy_start":
            assert data["ownership"] == "unavailable" and "next_read" not in data
        else:
            job = a.executes[-1]["params"]["mode"]["job_id"]
            assert data["next_read"] == {"tool": "get_test_job", "job_id": job}


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("action", ["open_snapshot", "read_snapshot", "close_snapshot"])
async def test_rest_snapshot_member_rejects_whole_batch_before_dispatch(environment, route, action):
    _, _, target, _, client = environment
    for name in ("batch_execute", "batch_validate", "batch_apply_preview"):
        command = payload(
            target.root,
            target.project_hash,
            name,
            {
                "commands": [
                    {"tool": "manage_gameobject", "params": {"action": "create", "name": "never"}},
                    {"tool": "manage_addressables", "params": {"action": action}},
                ]
            },
        )
        if route == "/api/command":
            command.pop("expected_project")
        result = (await client.post(route, json=command)).json()
        assert result["success"] is False
        assert result["data"]["dispatch"] == "not_dispatched"
        assert not target.executes


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
async def test_snapshot_owner_is_private_and_stable_per_project(
    environment, tmp_path, monkeypatch, route
):
    import main

    _, _, a, b, client = environment
    runtime = ExecutionReceipts(tmp_path / "snapshot-ledger", private_root=True)
    await runtime.start()
    forward = main.execute_receipted_rest

    async def owned_runtime(_, *args, **kwargs):
        return await forward(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", owned_runtime)
    try:
        owners = []
        for target in (a, b):
            seen = []
            for action in ("open_snapshot", "read_snapshot", "close_snapshot"):
                args = {"action": action, "settings_path": "Assets/Test.asset"}
                if action != "open_snapshot":
                    args.update(snapshot_id="1" * 32, expected_revision="addr1:" + "a" * 64)
                if action == "read_snapshot":
                    args["snapshot_offset"] = 0
                command = payload(target.root, target.project_hash, "manage_addressables", args)
                if route == "/api/command":
                    command.pop("expected_project")
                before = len(target.executes)
                assert (await client.post(route, json=command)).status_code == 400
                assert len(target.executes) == before
                command["execution"] = options(
                    runtime, key="controlled-snapshot-key-" + action, project=target.project_hash
                )
                response = await client.post(route, json=command)
                assert response.status_code == 200, response.text
                assert response.json()["success"], response.text
                assert len(target.executes) == before + 1
                native = target.executes[-1]["params"]
                assert native == {**args, "snapshot_owner": native["snapshot_owner"]}
                seen.append(native["snapshot_owner"])
            assert len(set(seen)) == 1
            owners.append(seen[0])
        assert len(set(owners)) == 2
    finally:
        runtime.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
async def test_prefab_receipt_routes_bind_same_named_targets_before_dispatch(
    environment, tmp_path, monkeypatch, route
):
    import main

    _, _, a, b, client = environment
    runtime = ExecutionReceipts(tmp_path / "prefab-ledger", private_root=True)
    await runtime.start()
    forward = main.execute_receipted_rest

    async def owned_runtime(_, *args, **kwargs):
        return await forward(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", owned_runtime)
    operation_id = "a" * 32
    try:
        checkpoints = []
        for target in (a, b):
            command = payload(
                target.root,
                target.project_hash,
                "manage_addressables",
                {"action": "register_prefab", "operation_id": operation_id},
            )
            if route == "/api/command":
                command.pop("expected_project")
            assert (await client.post(route, json=command)).status_code == 400
            assert not target.executes
            command["execution"] = options(runtime, project=target.project_hash)
            response = await client.post(route, json=command)
            assert response.status_code == 200, response.text
            assert response.json()["success"], response.text
            assert len(target.executes) == 1
            native = target.executes[0]["params"]
            assert set(native) == {"action", "checkpoint"}
            checkpoints.append(native["checkpoint"])
        assert len(set(checkpoints)) == 2
        assert all(len(value) == 64 and value != operation_id for value in checkpoints)
    finally:
        runtime.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("suffix,tail", [(rb"\\upload", "\\upload"), (rb"\u0061", "a")])
async def test_default_rest_budget_preserves_large_ascii_escape(environment, suffix, tail):
    _, _, a, b, client = environment
    prefix = b'{"type":"ping","unity_instance":"' + a.project_hash.encode() + b'","params":{"v":"'
    size = 29 * 1024**2
    raw = prefix + b"a" * size + suffix + b'"}}'
    response = await client.post("/api/command", content=raw, headers=JSON_HEADERS)
    assert response.status_code == 200, response.text
    assert response.json()["success"] is True
    assert len(a.executes) == 1 and b.executes == []
    value = a.executes[0]["params"]["v"]
    assert len(value) == size + len(tail) and value.endswith(tail)


@pytest.mark.parametrize(
    "suffix,wide",
    [
        (rb"\\upload", False),
        (rb"\u0061", False),
        (rb"\u00Ff", False),
        (rb"\\uFFff", False),
        (rb"\\\u0100", True),
        (rb"\\\\u0100", False),
        (rb"\u0100", True),
        (rb"\ud83d\ude00", True),
        ("漢".encode() + rb"\n", True),
    ],
)
def test_string_widening_profile_uses_token_contents(suffix, wide):
    # A wide literal in a different field must not widen this field's escape.
    token = b"ascii-prefix" + suffix
    raw = b'{"tag":"' + "漢".encode() + b'","v":"' + token + b'"}'
    profile = inputs.bounded_json_profile(
        raw, max_bytes=1024, max_depth=8, max_nodes=16, profile_string_widening=True
    )
    assert profile.complete_strings
    assert bool(profile.max_widening_string) is wide


@pytest.mark.asyncio
async def test_rest_admits_decoder_widening_workspace_before_loads(monkeypatch):
    parser = inputs.RestCommandInput()
    calls = 0
    loads = inputs.loads

    def counted(*args, **kwargs):
        nonlocal calls
        calls += 1
        return loads(*args, **kwargs)

    monkeypatch.setattr(inputs, "loads", counted)

    async def route(scope, receive, send):
        async with parser.parse(Request(scope, receive), guarded=False) as body:
            if isinstance(body, inputs.InputFailure):
                response = body.response()
            else:
                response = JSONResponse({"last": ord(body["params"]["v"][-1])})
            await response(scope, receive, send)

    ingress = RequestBodyLimitMiddleware(route)
    prefix = b'{"type":"x","params":{"v":"' + b"a" * 4_000_000
    widening = rb"\uffff\ud83d\ude00"
    for cap, suffix, status, last in (
        (32, widening, 413, None),
        (32, b"", 200, ord("a")),
        (32, b'","other":"' + widening, 200, ord("a")),
        (128, widening, 200, 0x1F600),
    ):
        before = calls
        parser.max_request = cap * 1024**2
        sent, _ = await invoke(
            ingress, scope_for(), [{"type": "http.request", "body": prefix + suffix + b'"}}'}]
        )
        assert sent[0]["status"] == status
        assert calls == before + int(status == 200)
        if status == 200:
            assert json.loads(sent[1]["body"])["last"] == last
        assert parser.retained_bytes == ingress.retained_bytes == 0


@pytest.mark.asyncio
@pytest.mark.parametrize("path", ["/api/command", "/api/context-command"])
async def test_malformed_rest_envelopes_never_dispatch(environment, path):
    hub, _, a, b, client = environment
    for raw in (
        b"[]",
        b"null",
        b"{",
        b"\xff",
        b'{"type":false}',
        b'{"type":1}',
        b'{"type":""}',
        b'{"type":"x","params":null}',
        b'{"type":"x","params":[]}',
        b'{"type":"x","unity_instance":{}}',
        b'{"type":"x","params":{"v":NaN}}',
        b'{"type":"x","execution":{}}',
        b'{"type":"x","execution":null}',
    ):
        response = await client.post(path, content=raw, headers=JSON_HEADERS)
        assert response.status_code == 400, (raw, response.text)
        assert response.json()["data"]["dispatch"] == "not_dispatched"
    assert a.executes == b.executes == [] and hub._pending == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("path", ["/api/command", "/api/context-command"])
async def test_rest_prescans_wide_and_deep_json(environment, monkeypatch, path):
    hub, _, a, b, client = environment
    monkeypatch.setattr(hub, "MAX_COMMAND_PAYLOAD_NODES", 32)
    monkeypatch.setattr(
        inputs, "loads", lambda _: pytest.fail("over-limit input reached graph decoder")
    )
    for param in (b"[" + b"1," * 16000 + b"0]", b"[" * 80 + b"0" + b"]" * 80):
        raw = (
            json.dumps(payload(a.root))
            .encode()
            .replace(b'"params": {}', b'"params": {"v":' + param + b"}")
        )
        response = await client.post(path, content=raw, headers=JSON_HEADERS)
        assert response.status_code == 413, response.text
        assert response.json()["data"]["dispatch"] == "not_dispatched"
    assert a.executes == b.executes == [] and hub._pending == {}


@pytest.mark.asyncio
@pytest.mark.parametrize("path", ["/api/command", "/api/context-command"])
async def test_rest_admits_large_valid_strings(environment, path):
    _, _, a, b, client = environment
    value = 'text"\\한😀' * 10000
    body = payload(a.root, params={"value": value})
    if path == "/api/command":
        body.pop("expected_project")
    for ascii_only in (True, False):
        response = await client.post(
            path, content=json.dumps(body, ensure_ascii=ascii_only).encode(), headers=JSON_HEADERS
        )
        assert response.status_code == 200, response.text
        assert response.json()["success"] is True
        assert a.executes[-1]["params"]["value"] == value
    assert len(a.executes) == 2 and b.executes == []


@pytest.mark.asyncio
@pytest.mark.parametrize("encoding", ["utf-8", "utf-8-sig", "utf-16", "utf-32"])
async def test_unicode_input_chunks_preserve_split_codepoints(environment, encoding):
    _, _, a, b, client = environment
    # Offset the first non-BMP character across a UTF-8 or UTF-16 decoder boundary.
    prefix = '{"type":"ping","unity_instance":"' + a.project_hash + '","params":{"v":"'
    unit = {"utf-16": 2, "utf-32": 4}.get(encoding, 1)
    size = (65536 - len(prefix.encode(encoding)) - 2) // unit
    value = "x" * size + "😀" + "한" * 65536
    body = (prefix + value + '"}}').encode(encoding)
    response = await client.post("/api/command", content=body, headers=JSON_HEADERS)
    assert response.status_code == 200 and response.json()["success"] is True
    assert a.executes[-1]["params"]["v"] == value and not b.executes


@pytest.mark.asyncio
async def test_cancellation_owns_running_parser_and_drops_queued_parser(monkeypatch):
    parser = inputs.RestCommandInput()
    loop = asyncio.get_running_loop()
    loop_thread = get_ident()
    blocked, queued = [asyncio.Event(), asyncio.Event()], asyncio.Event()
    release = Event()
    decode = inputs._decode_envelope
    parsed = []

    def held(text, guarded):
        index = int(text[6])
        parsed.append(index)
        assert get_ident() != loop_thread and index in (0, 1)
        loop.call_soon_threadsafe(blocked[index].set)
        assert release.wait(watchdog_timeout())
        return decode(text, guarded)

    monkeypatch.setattr(inputs, "_decode_envelope", held)

    async def route(scope, receive, send):
        request = Request(scope, receive)
        if scope["path"] == "/2":
            queued.set()
        async with parser.parse(request, guarded=False) as body:
            await JSONResponse({"ok": body["type"]})(scope, receive, send)

    ingress = RequestBodyLimitMiddleware(route)
    raw_size = 0

    def post(index):
        nonlocal raw_size
        raw = json.dumps({"i": index, "type": "x", "params": {"text": "x" * 70000}}).encode()
        raw_size = len(raw)
        return asyncio.create_task(
            invoke(ingress, scope_for(path=f"/{index}"), [{"type": "http.request", "body": raw}])
        )

    tasks = []
    try:
        for index in (0, 1):
            tasks.append(post(index))
            await await_signal(
                blocked[index], "started REST graph decoder", producers=(tasks[index],)
            )
        initial = parser.retained_bytes
        tasks.append(post(2))
        await await_signal(queued, "queued REST parser", producers=(tasks[2],))
        assert ingress.retained_bytes == 3 * raw_size and parser.retained_bytes > initial
        tasks[2].cancel()
        with pytest.raises(asyncio.CancelledError):
            await tasks[2]
        tasks[0].cancel()
        await asyncio.sleep(0)
        tasks[0].cancel()
        await asyncio.sleep(0)
        assert not tasks[0].done()
        assert ingress.retained_bytes == 2 * raw_size and parser.retained_bytes == initial
        release.set()
        with pytest.raises(asyncio.CancelledError):
            await tasks[0]
        assert (await tasks[1])[0][0]["status"] == 200
        assert sorted(parsed) == [0, 1]
    finally:
        release.set()
        await asyncio.gather(*tasks, return_exceptions=True)
    assert ingress.retained_bytes == parser.retained_bytes == 0


@pytest.mark.asyncio
async def test_graph_capacity_lives_through_dispatch_and_refuses_before_decode(monkeypatch):
    parser = inputs.RestCommandInput()
    entered, release = asyncio.Event(), asyncio.Event()

    async def route(scope, receive, send):
        async with parser.parse(Request(scope, receive), guarded=False) as body:
            if isinstance(body, inputs.InputFailure):
                response = body.response()
            else:
                entered.set()
                await release.wait()
                response = JSONResponse({"ok": True})
            await response(scope, receive, send)

    ingress = RequestBodyLimitMiddleware(route)
    messages = [{"type": "http.request", "body": b'{"type":"x","params":{"v":[0,1,2,3]}}'}]
    task = asyncio.create_task(invoke(ingress, scope_for(), messages))
    try:
        await await_signal(entered, "REST command dispatch", producers=(task,))
        assert parser.retained_bytes > ingress.retained_bytes > 0
        parser.max_total = parser.retained_bytes + 1024
        with monkeypatch.context() as patch:
            patch.setattr(inputs, "loads", lambda _: pytest.fail("graph decoded without capacity"))
            sent, _ = await invoke(ingress, scope_for(), messages)
            assert sent[0]["status"] == 503
            parser.max_request = 1024
            sent, _ = await invoke(ingress, scope_for(), messages)
            assert sent[0]["status"] == 413
    finally:
        release.set()
        await task
    assert parser.retained_bytes == ingress.retained_bytes == 0


@pytest.mark.asyncio
@pytest.mark.parametrize("path", ["/api/command", "/api/context-command"])
async def test_receipt_forwarding_owns_a_fresh_envelope(environment, tmp_path, monkeypatch, path):
    import main

    _, _, a, b, client = environment
    runtime = ExecutionReceipts(tmp_path / "rest-ledger", private_root=True)
    await runtime.start()
    forward = main.execute_receipted_rest
    import transport.execution_receipts as receipt_module

    capture = receipt_module.capture_identity
    owner_thread = get_ident()

    def capture_large(*args, **kwargs):
        assert get_ident() != owner_thread, "large receipt input validation occupied the owner loop"
        return capture(*args, **kwargs)

    monkeypatch.setattr(receipt_module, "capture_identity", capture_large)

    async def owned_runtime(_, *args, **kwargs):
        return await forward(runtime, *args, **kwargs)

    monkeypatch.setattr(main, "execute_receipted_rest", owned_runtime)
    command = payload(a.root, command="ping", params={"text": "a" * 70000})
    if path == "/api/command":
        command.pop("expected_project")
    command["execution"] = options(runtime, project=command["unity_instance"])
    try:
        for replayed in (False, True):
            response = await client.post(path, json=command)
            assert response.status_code == 200, response.text
            assert response.json()["success"] is True
            assert response.json()["execution_receipt"]["replayed"] is replayed
        assert len(a.executes) == 1 and b.executes == []
        assert a.executes[0]["params"] == command["params"]
        if path == "/api/context-command":
            # An idempotency conflict still uses the guarded route's refusal contract.
            command["params"]["changed"] = True
            refused = await client.post(path, json=command)
            assert (
                refused.status_code == 200
                and refused.json()["data"]["dispatch"] == "not_dispatched"
            )
            assert len(a.executes) == 1
    finally:
        runtime.close()


@pytest.mark.asyncio
@pytest.mark.parametrize("route", ["/api/command", "/api/context-command"])
@pytest.mark.parametrize("command", ["batch_execute", "batch_validate", "batch_apply_preview"])
async def test_duplicate_command_lists_do_not_select_last_batch(environment, route, command):
    _, _, a, b, client = environment
    params = {
        "commands": [{"tool": "manage_gameobject", "params": {"action": "get", "target": "B"}}]
    }
    body = payload(a.root, command=command, params=params)
    if route == "/api/command":
        body.pop("expected_project")
    for earlier in [
        [],
        [{"tool": "manage_gameobject", "params": {"action": "get", "target": "A"}}],
    ]:
        raw = json.dumps(body).replace(
            '"commands":', '"commands":' + json.dumps(earlier) + ',"commands":'
        )
        response = await client.post(route, content=raw, headers=JSON_HEADERS)
        assert response.status_code == 400
        assert not a.executes and not b.executes
