"""Classify explicit response envelopes without inspecting text or business data."""

from pydantic import JsonValue


def _sdk_envelope(structured: object, meta: object) -> dict | None:
    if type(structured) is not dict:
        return None
    if type(meta) is dict and len(structured) == 1 and "result" in structured:
        sdk = meta.get("fastmcp")
        if type(sdk) is dict and sdk.get("wrap_result") is True:
            envelope = structured["result"]
            return envelope if type(envelope) is dict else None
    return structured


def is_execution_failure(
    structured: dict[str, JsonValue] | None, meta: dict[str, JsonValue] | None
) -> bool:
    """Recognize only a boolean failure or the SDK's declared result envelope."""
    envelope = _sdk_envelope(structured, meta)
    return envelope is not None and envelope.get("success") is False


def is_outcome_unknown(structured: object, meta: object = None) -> bool:
    """Read only explicit uncertainty fields, even on a rejected result graph."""
    envelope = _sdk_envelope(structured, meta)
    if envelope is None:
        return False
    if len(envelope) == 2 and "http_status" in envelope and type(envelope.get("body")) is dict:
        envelope = envelope["body"]
    error = envelope.get("error")
    if type(error) is str and error == "outcome_unknown":
        return True
    data = envelope.get("data")
    if type(data) is not dict:
        return False
    reason, outcome = data.get("reason"), data.get("outcome")
    return (type(reason) is str and reason == "outcome_unknown") or (
        type(outcome) is str and outcome == "unknown"
    )
