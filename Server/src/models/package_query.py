"""Correlate one Package Manager query across its transport attempts."""

from uuid import uuid4


def new_query_id() -> str:
    return "query-" + uuid4().hex


def recover_query_response(response: dict, query_id: str) -> dict:
    detail = response.get("data")
    if (
        response.get("success") is False
        and isinstance(detail, dict)
        and detail.get("reason") == "outcome_unknown"
    ):
        guidance = (
            f"Poll package status with job_id {query_id} on the same Editor. Older Editors "
            "assign their own query ID and may not recognize it after a lost reply."
        )
        return {**response, "message": guidance, "data": {**detail, "job_id": query_id}}
    return response
