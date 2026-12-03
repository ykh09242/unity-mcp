"""Identify a build start across all transport attempts for one invocation."""

from models.mutation_id import new_mutation_token


def new_build_id(action: str) -> str:
    return ("batch-" if action == "batch" else "build-") + new_mutation_token()


def recover_build_response(response: dict, build_id: str) -> dict:
    detail = response.get("data")
    if (
        response.get("success") is not False
        or not isinstance(detail, dict)
        or not (
            detail.get("reason") == "outcome_unknown"
            or detail.get("dispatch") == "dispatched"
            and detail.get("phase") == "result_delivery"
        )
    ):
        return response
    hint = (
        f"Poll build status with job_id {build_id} on the same Editor. "
        "Older Editors may have assigned their own ID. A missing status does not establish safe retry."
    )
    return {
        **response,
        "message": f"{response['message']} {hint}" if response.get("message") else hint,
        "data": {
            **detail,
            "job_id": build_id,
            "next_action": {
                "tool": "manage_build",
                "arguments": {"action": "status", "job_id": build_id},
            },
        },
    }
