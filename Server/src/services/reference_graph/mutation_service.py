"""Async receipt coordination using existing scope authorization and workers."""

from __future__ import annotations

import asyncio
import math
import time

from services.reference_graph.collection_protocol import boolean, change_page
from services.reference_graph.mutations import MutationReceipts
from services.reference_graph.reconcile import cancellable_thread, drained_thread
from services.reference_graph.store import InvalidGraphRequest, RevisionConflict
from services.registry.operation_context import active_operation


def checkpoint(editor):
    return {"epoch": editor["epoch"], "revision": editor["revision"]}


def _admit(entry, paths):
    MutationReceipts.paths(paths)
    token, admitted = entry.workspace.admission(with_token=True)
    if not all(admitted(path) for path in paths):
        raise InvalidGraphRequest("Mutation target is excluded by this scope's collection policy")
    return token


async def probe(entry, paths):
    token = await drained_thread(_admit, entry, paths)
    result = await entry.collect("probe", paths=paths, probe_admission=token)
    rows = result.get("targets")
    if not isinstance(rows, list) or [row.get("path") for row in rows] != paths:
        raise RevisionConflict("Native probe did not return the requested target page")
    return rows, checkpoint(result), token


async def step(entry, receipts, identity):
    receipt, repairing = await drained_thread(receipts.for_validation, identity)
    if repairing:
        entry.wake.set()
        return receipt, "awaiting_collection"
    if receipt["state"] != "pending":
        return receipt, "finish_required" if receipt["state"] == "open" else None
    editor = await entry.collect("status")
    if any(
        editor.get(key)
        for key in ("compiling", "importing", "compilation_failed", "addressables_event_error")
    ):
        return receipt, "editor_not_ready"
    workspace = entry.workspace
    progress = await drained_thread(workspace.progress)
    status = await drained_thread(workspace.store.status)
    providers = await drained_thread(workspace.provider_status)
    if (
        not progress.get("initialized")
        or progress.get("phase") != "idle"
        or progress.get("epoch") != editor["epoch"]
        or progress.get("after") != editor["revision"]
        or progress.get("editor", {}).get("compilation_context")
        != editor.get("compilation_context")
        or not status["queue_idle"]
        or providers["addressables"]["errors"]
    ):
        return receipt, "awaiting_collection"
    position = receipt["checkpoint"]
    replacement = editor["epoch"] != receipt["baseline"]["epoch"]
    if not replacement:
        if position["after"] < editor["revision"]:
            page = await entry.collect(
                "changes", epoch=position["epoch"], after=position["after"], page_size=1000
            )
            if boolean(page.get("requires_census"), "requires_census"):
                return receipt, "journal_changed"
            changes, following, _ = change_page(
                page, position["after"], maximum=1000, epoch=position["epoch"]
            )
            if following <= position["after"]:
                raise RevisionConflict("Import journal did not advance")
            await drained_thread(
                receipts.events, identity, changes, page["epoch"], following, expected=position
            )
            position = {"epoch": page["epoch"], "after": following}
            await entry.check()
            if position["after"] < editor["revision"]:
                return await drained_thread(receipts.read, identity), "reading_imports"
    after, token = await drained_thread(
        receipts.validation, identity, checkpoint(editor), status["revision"], with_token=True
    )
    targets = await drained_thread(receipts.targets, identity, after)
    if targets:
        rows, observed, observed_token = await probe(entry, [row["path"] for row in targets])
        if observed_token != token:
            raise RevisionConflict("Collection policy changed during target verification")
        if observed != checkpoint(editor):
            return receipt, "journal_changed"
        reason = await drained_thread(
            receipts.check_targets, identity, rows, replacement_epoch=replacement, token=token
        )
        if reason:
            if reason == "awaiting_collection":
                await drained_thread(receipts.request_collection, identity, rows, token=token)
                entry.wake.set()
            return receipt, reason
        await drained_thread(
            receipts.validation,
            identity,
            checkpoint(editor),
            status["revision"],
            targets[-1]["path"],
            token=token,
        )
        if len(targets) == 128:
            return await drained_thread(receipts.read, identity), "verifying_targets"
    final = await entry.collect("status")
    if (
        checkpoint(final) != checkpoint(editor)
        or any(
            final.get(key)
            for key in ("compiling", "importing", "compilation_failed", "addressables_event_error")
        )
        or final.get("compilation_context") != editor.get("compilation_context")
    ):
        return receipt, "journal_changed"
    await entry.check()
    await cancellable_thread(
        receipts.complete, identity, checkpoint(editor), status["revision"], token=token
    )
    return await drained_thread(receipts.read, identity), None


def wait_seconds(options):
    wait = options.get("wait_seconds", 0)
    if (
        isinstance(wait, bool)
        or not isinstance(wait, (int, float))
        or not math.isfinite(wait)
        or wait < 0
    ):
        raise InvalidGraphRequest(
            "wait_seconds must be a nonnegative finite request wait; it never expires the receipt"
        )

    return wait


async def execute(service, entry, editor, action, options, *, undelivered=None, automatic=False):
    receipts = await drained_thread(
        entry.workspace.mutations, defer_recovery=action in {"mutation_diff", "list_mutations"}
    )
    if action == "list_mutations":
        return await drained_thread(receipts.page, **options)
    identity = options.get("id")
    if action in {"begin_mutation", "add_mutation_targets"}:
        paths = (
            await drained_thread(receipts.resolve_guids, options["guids"])
            if "guids" in options
            else options["paths"]
        )
        # Imports can land between the routing status and this read-only probe.
        # Retry only the initial preparation, before any receipt or write exists.
        # Additional pages must retain their original native/graph checkpoint.
        for attempt in range(3):
            rows, observed, token = await probe(entry, paths)
            if observed == checkpoint(editor):
                break
            if action != "begin_mutation" or attempt == 2:
                raise RevisionConflict("Import state changed while preparing the mutation")
            await entry.check()
            editor = await entry.collect("status")
        if "guids" in options and [row.get("guid") for row in rows] != options["guids"]:
            raise RevisionConflict("GUID paths changed; synchronize and retry target preparation")
        if action == "begin_mutation":

            def create():
                result = receipts.begin(rows, observed, token=token, automatic=automatic)
                # Record ownership on the producer thread. Cancellation can
                # win the race between COMMIT and the caller resuming.
                if undelivered is not None:
                    undelivered.append((receipts.release, result["id"]))
                return result

            data = await cancellable_thread(create)
        else:
            data = await cancellable_thread(receipts.add, identity, rows, observed, token=token)
        return {"receipt": data}
    lock_key = "mutation:" + entry.workspace.store.scope.key + ":" + identity
    if action != "await_mutation":
        async with service._coordinate(lock_key):
            return await immediate(receipts, identity, action, options)
    wait = wait_seconds(options)
    service.start(entry, wake=True)
    deadline = time.monotonic() + wait
    owner = active_operation()
    while True:
        await entry.check()
        async with service._coordinate(lock_key):
            data, reason = await step(entry, receipts, identity)
        if (
            reason is None
            or data["state"] == "open"
            or time.monotonic() >= deadline
            # The collector needs the Editor operation currently held by this
            # request. Return its durable receipt so it can make progress.
            or reason == "awaiting_collection"
            and owner is not None
            and owner.request.mode != "control"
        ):
            return {"receipt": data, "pending_reason": reason}
        # Advancing pages yield cooperatively; waiting for an import backs off.
        await asyncio.sleep(
            0
            if reason in {"reading_imports", "verifying_targets"}
            else min(0.25, max(0, deadline - time.monotonic()))
        )


async def immediate(receipts, identity, action, options):
    if action == "finish_mutation":
        return {
            "receipt": await drained_thread(
                receipts.finish, identity, options.get("outcome", "unknown")
            )
        }
    if action == "release_mutation":
        return {"released": await drained_thread(receipts.release, identity)}
    if action == "mutation_diff":
        return await drained_thread(
            receipts.diff,
            identity,
            **{key: value for key, value in options.items() if key != "id"},
        )
