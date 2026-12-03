"""Correlate a Package Manager job across its transport attempts."""

from uuid import uuid4


def attach_package_job_id(params: dict) -> str | None:
    action = params["action"]
    if action in {"list_packages", "search_packages"}:
        key, prefix = "query_id", "query"
    elif action in {"add_package", "remove_package", "embed_package", "resolve_packages"}:
        key, prefix = "mutation_id", "package"
    else:
        return None
    job_id = f"{prefix}-{uuid4().hex}"
    params[key] = job_id
    return job_id


def recover_package_response(response: dict, job_id: str) -> dict:
    detail = response.get("data")
    if (
        response.get("success") is False
        and isinstance(detail, dict)
        and (
            detail.get("reason") == "outcome_unknown"
            or detail.get("dispatch") == "dispatched"
            and detail.get("phase") == "result_delivery"
        )
    ):
        guidance = (
            f"Poll package status with job_id {job_id} on the same Editor. Older Editors "
            "assign their own ID and may not recognize it after a lost reply."
        )
        if message := response.get("message"):
            guidance = f"{message} {guidance}"
        return {
            **response,
            "message": guidance,
            "data": {
                **detail,
                "job_id": job_id,
                "next_action": {
                    "tool": "manage_packages",
                    "arguments": {"action": "status", "job_id": job_id},
                },
            },
        }
    return response
