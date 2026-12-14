"""Bind private Addressables snapshot ownership to an authenticated server scope."""

import hmac
import json
import secrets
import threading
from weakref import WeakKeyDictionary

from services.execution_receipt_context import execution_owner

SNAPSHOT_ACTIONS = ("open_snapshot", "read_snapshot", "close_snapshot")
SNAPSHOT_BATCH_ERROR = "Addressables snapshots require individual owner-scoped requests."

_keys = WeakKeyDictionary()
_key_lock = threading.Lock()


async def snapshot_owner(ctx, instance: str | None) -> str | None:
    # Use the same project, principal and legacy-session rules as retained tool responses.
    # No raw principal or session material crosses the native boundary.
    from transport.response_delivery import capture_response_delivery

    if not instance:
        return None
    delivery = await capture_response_delivery(ctx, lookup_selector=instance)
    if delivery is None or not delivery.authority.scope.project:
        return None
    scope = delivery.authority.scope
    with _key_lock:
        key = _keys.get(delivery.store)
        if key is None:
            key = secrets.token_bytes(32)
            _keys[delivery.store] = key
    identity = json.dumps([scope.principal, scope.project, scope.session]).encode()
    return hmac.digest(key, identity, "sha256").hex()


def rest_snapshot_parameters(params: dict) -> dict:
    owner = execution_owner.get()
    if owner is None or "snapshot_owner" in params:
        raise ValueError("REST snapshot requests require a project-bound execution receipt.")
    return {**params, "snapshot_owner": owner.addressables_snapshot_owner()}
