"""Explicit CLI receipt protection with no automatic mutation replay."""

from functools import partial

import anyio

from cli.utils import source_freshness
from cli.utils.config import CLIConfig
from cli.utils.connection import (
    UnityCommandError,
    UnityConnectionError,
    require_valid_test_selectors,
    send_command,
)
from cli.utils.input_errors import CLIInputError
from cli.utils.project_context import exact_hash
from models.unity_response import result_delivery_uncertain, start_was_refused
from services import test_start_timing as timing
from services.execution_receipt_identity import HEX_ID, JsonValue, ReceiptInvalid, ReceiptOptions
from services.test_selectors import is_test_cleanup, test_start_recovery


def execution_options(
    config: CLIConfig, store_id: str, key: str, retain_result: bool
) -> ReceiptOptions:
    """Bind protection to the user's complete explicit target and request key."""
    project = exact_hash(config.unity_instance)
    if project is None:
        raise CLIInputError(
            "invalid_execution_options",
            "Receipt execution requires --instance with a full project hash.",
        )
    options = ReceiptOptions(store_id, project, key, retain_result)
    try:
        options.validate()
    except ReceiptInvalid:
        raise CLIInputError(
            "invalid_execution_options",
            "Use a 32-character lowercase hexadecimal store ID and a 16..128 character ASCII request key (letters, digits, _ . : -).",
        ) from None
    return options


def lookup_parameters(
    store_id: str,
    project_hash: str,
    receipt_id: str | None,
    key: str | None,
    include_result: bool,
) -> dict[str, JsonValue]:
    """Validate historical lookup without requiring a connected Editor."""
    try:
        ReceiptOptions(store_id, project_hash, key).validate()
    except ReceiptInvalid:
        raise CLIInputError(
            "invalid_receipt_lookup", "Invalid receipt store, project hash or request key."
        ) from None
    if (receipt_id is None) == (key is None) or (
        receipt_id is not None and HEX_ID.fullmatch(receipt_id) is None
    ):
        raise CLIInputError(
            "invalid_receipt_lookup", "Supply exactly one valid --receipt-id or --idempotency-key."
        )
    params: dict[str, JsonValue] = {
        "action": "get",
        "store_id": store_id,
        "project_hash": project_hash,
        "include_result": include_result,
    }
    if receipt_id is not None:
        params["receipt_id"] = receipt_id
    else:
        params["idempotency_key"] = key
    return params


def _version_one(value: JsonValue) -> bool:
    return type(value) is int and value == 1


def _matches_receipt(metadata: dict[str, JsonValue], expected: dict[str, JsonValue]) -> bool:
    receipt_id = metadata.get("receipt_id")
    return (
        type(receipt_id) is str
        and HEX_ID.fullmatch(receipt_id) is not None
        and all(
            metadata[name] == expected[name]
            for name in ("receipt_id", "store_id", "project_hash", "idempotency_key")
            if name in metadata and name in expected
        )
    )


def valid_control_response(result: object, params: dict[str, JsonValue]) -> bool:
    """Older lookup replies may omit scope and version, but never contradict them."""
    if (
        not isinstance(result, dict)
        or type(result.get("isError", False)) is not bool
        or result.get("success", True) is not True
        or result.get("status", "success") != "success"
        or result.get("_mcp_status", "complete") != "complete"
        or result.get("error")
    ):
        return False
    metadata = result.get("structuredContent")
    if not isinstance(metadata, dict):
        return False
    # This endpoint returns an MCP envelope. Only structuredContent owns the
    # record. A second result/identity outside it cannot be authenticated.
    if result.keys() & {
        "receipt_id",
        "store_id",
        "project_hash",
        "idempotency_key",
        "version",
        "result",
        "execution_receipt",
    }:
        return False
    action = params.get("action", "describe")
    if action == "describe":
        return _version_one(metadata.get("version"))
    if action == "prepare":
        return _valid_preparation(metadata, params)
    return (
        action == "get"
        and _version_one(metadata.get("version", 1))
        and _matches_receipt(metadata, params)
    )


def _valid_preparation(metadata: dict[str, JsonValue], params: dict[str, JsonValue]) -> bool:
    """The raw preparation result binds the same key to both returned handles."""
    match metadata:
        case {
            "request_meta": {"io.github.ykh09242.unity-mcp/execution": dict() as options},
            "lookup": {
                "method": "tools/call",
                "params": {"name": "get_execution_receipt", "arguments": dict() as arguments},
            },
        }:
            key = arguments.get("idempotency_key")
            return (
                _version_one(metadata.get("version"))
                and _version_one(options.get("version"))
                and arguments.get("action") == "get"
                and isinstance(key, str)
                and HEX_ID.fullmatch(key) is not None
                and options.get("idempotency_key") == key
                and all(
                    name in params and options.get(name) == arguments.get(name) == params[name]
                    for name in ("store_id", "project_hash")
                )
            )
    return False


def _unavailable() -> UnityCommandError:
    return UnityCommandError(
        {
            "success": False,
            "code": "execution_receipts_unavailable",
            "error": "The selected server did not confirm this execution receipt store. No command was dispatched.",
            "data": {"dispatch": "not_dispatched"},
        }
    )


def _lookup(options: ReceiptOptions) -> dict[str, JsonValue]:
    return {
        "store_id": options.store_id,
        "project_hash": options.project_hash,
        "idempotency_key": options.idempotency_key,
    }


def _recover_test(data, params, instance, options):
    mode = params.get("mode")
    job_id = mode.get("job_id") if isinstance(mode, dict) else None
    # Without a client ID the server can own the start. Accept its observation
    # only when the requested job and the read address agree.
    observed = data.get("job_id")
    if (
        not job_id
        and isinstance(observed, str)
        and observed.strip()
        and data.get("ownership") == "requested"
        and data.get("next_read") == {"tool": "get_test_job", "job_id": observed}
        and isinstance(target := data.get("unity_instance", instance), str)
        and exact_hash(target) == options.project_hash
    ):
        job_id = observed
    recovery = test_start_recovery(job_id, instance)["data"]
    if not job_id:
        recovery["next_read"] = {
            "tool": "get_execution_receipt",
            "params": lookup_parameters(
                options.store_id, options.project_hash, None, options.idempotency_key, True
            ),
        }
    return recovery


def _recover_compile(data, params, instance):
    compile_id = params.get("compile_id")
    observed = data.get("compilation")
    target = data.get("unity_instance", instance)
    if not isinstance(target, str) or exact_hash(target) != exact_hash(instance):
        observed = None
    if compile_id is None and isinstance(observed, dict):
        compile_id = observed.get("compile_id")
    if not isinstance(compile_id, str) or not HEX_ID.fullmatch(compile_id):
        return {}
    from services.tools.get_compile_job import (
        compile_follow_up,
        parse_compile_job,
        unknown_compile_job,
    )

    job = unknown_compile_job(compile_id, "observation_unavailable")
    job_evidence = job
    if isinstance(observed, dict) and observed.get("compile_id") == compile_id:
        parsed = parse_compile_job(
            {"schema_version": "unity-mcp/compile_job@1", **observed}, compile_id
        )
        if "evidence_diagnostics" not in parsed:
            job, job_evidence = parsed, observed
    return {"compilation": job_evidence, "follow_up": compile_follow_up(job, instance)}


def _unknown(
    options: ReceiptOptions,
    command: str,
    params: dict[str, JsonValue],
    instance: str | None,
    failure: dict[str, JsonValue] | None = None,
) -> UnityCommandError:
    """Keep the receipt address alongside any existing observation or requested job."""
    response = failure or {
        "success": False,
        "code": "execution_receipt_outcome_unknown",
        "error": "The protected command outcome is unknown. Inspect its receipt before retrying; no command was resent.",
    }
    detail = response.get("data")
    data = dict(detail) if isinstance(detail, dict) else {}
    if detail is not None and not isinstance(detail, dict):
        data["detail"] = detail
    recovery = None
    if command.lower() == "run_tests" and not is_test_cleanup(params):
        recovery = _recover_test(data, params, instance, options)
    elif command.lower() == "refresh_unity" and params.get("compile") == "request":
        recovery = _recover_compile(data, params, instance)
    if recovery is not None:
        # Rebuild actionable fields together. A failed reply cannot rebind
        # ownership, direct a different read or replace the original target.
        fields = {
            "job_id",
            "jobId",
            "compile_id",
            "compileId",
            "compilation",
            "ownership",
            "next_read",
            "next_call",
            "follow_up",
            "unity_instance",
            "lookup",
        }
        response = {key: value for key, value in response.items() if key not in fields}
        data = {**recovery, **{key: value for key, value in data.items() if key not in fields}}
    data.pop("lookup", None)
    return UnityCommandError({**response, "data": {"lookup": _lookup(options), **data}})


async def _execute(
    command: str, params: dict[str, JsonValue], config: CLIConfig, options: ReceiptOptions
) -> dict[str, JsonValue]:
    started = source_freshness.monotonic()
    deadline = started + config.timeout
    if command.lower() != "run_tests" or is_test_cleanup(params):
        return await _send_once(command, params, config, options, deadline)
    # Only the receipt owner can settle a protected acknowledgement. The HTTP
    # layer has not yet verified the store, command outcome or receipt status.
    with source_freshness.start_diagnostics(config):
        timing.begin(started, deadline)
        try:
            result = await _send_once(command, params, config, options, deadline)
        except UnityCommandError as error:
            receipt = error.response.get("execution_receipt")
            status = receipt.get("status") if isinstance(receipt, dict) else None
            if start_was_refused(error.response) or status == "not_dispatched":
                timing.answer("not_dispatched")
            elif (
                status == "completed" and error.response.get("error") != "test_start_not_confirmed"
            ):
                timing.answer("refused")
            raise
        timing.answer("acknowledged")
        return result


async def _send_once(
    command: str,
    params: dict[str, JsonValue],
    config: CLIConfig,
    options: ReceiptOptions,
    deadline: float,
) -> dict[str, JsonValue]:
    dispatched = False
    unknown = partial(_unknown, options, command, params, config.unity_instance)
    try:
        # Discovery and the single protected invocation share one total deadline.
        with anyio.fail_after(max(0, deadline - source_freshness.monotonic())):
            describe: dict[str, JsonValue] = {"action": "describe"}
            description = await send_command(
                "get_execution_receipt", describe, config, _deadline=deadline
            )
            match description:
                case {"structuredContent": dict() as metadata} if (
                    valid_control_response(description, describe)
                    and description.get("isError", False) is False
                    and metadata.get("available") is True
                    and metadata.get("store_id") == options.store_id
                ):
                    pass
                case _:
                    raise _unavailable()
            dispatched = True
            result = await send_command(
                command, params, config, execution=options, _deadline=deadline
            )
    except UnityCommandError as error:
        if not dispatched:
            raise _unavailable() from None
        if start_was_refused(error.response):
            raise
        if (
            result_delivery_uncertain(error.response.get("data"))
            or error.response.get("error") == "test_start_not_confirmed"
        ):
            raise unknown(error.response) from None
        raise
    except (UnityConnectionError, TimeoutError):
        raise (unknown() if dispatched else _unavailable()) from None
    match result:
        case {"success": False, "data": {"dispatch": "not_dispatched"}} if (
            "execution_receipt" not in result
        ):
            # The REST route can refuse project selection before it creates a record.
            raise UnityCommandError(
                {
                    "success": False,
                    "error": "Protected request was not dispatched.",
                    "data": {"dispatch": "not_dispatched"},
                }
            )
        case {"execution_receipt": dict() as metadata} if (
            _version_one(metadata.get("version"))
            and metadata.get("store_id") == options.store_id
            and metadata.get("project_hash") == options.project_hash
            and _matches_receipt(metadata, _lookup(options))
        ):
            if result.get("success") is False:
                if metadata.get("status") != "not_dispatched" and (
                    metadata.get("status") != "completed"
                    or result.get("error") == "test_start_not_confirmed"
                    or result_delivery_uncertain(result.get("data"))
                ):
                    raise unknown(result)
                raise UnityCommandError(result)
            if result.get("success") is True and metadata.get("status") == "completed":
                return result
    raise unknown()


def run_receipted_command(
    command: str, params: dict[str, JsonValue], config: CLIConfig, options: ReceiptOptions
) -> dict[str, JsonValue]:
    """Check support, then send once; protection never silently falls back."""
    if not command.strip() or len(command) > 256 or command.lower() == "get_execution_receipt":
        raise CLIInputError(
            "invalid_execution_options", "Use a native command, not a receipt control."
        )
    if command.lower() == "run_tests" and not is_test_cleanup(params):
        require_valid_test_selectors(params)
        if "source_token" not in params:
            raise CLIInputError(
                "invalid_execution_options",
                "Protected run_tests requires an explicit source_token; prepare the source before using its request key.",
            )
    return anyio.run(partial(_execute, command, params, config, options))
