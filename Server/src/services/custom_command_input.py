"""The local custom-command wrapper is distinct from the project's own arguments."""

from services.animator_actions import _RepeatedBatchObject


def custom_call(params: dict) -> tuple[str, dict]:
    """Resolve exactly one spelling per field without rewriting receipt identity."""
    if (
        not isinstance(params, dict)
        or isinstance(params, _RepeatedBatchObject)
        or len(params) > 2
        or params.keys() - {"tool_name", "name", "parameters", "params"}
        or ("tool_name" in params) == ("name" in params)
        or ("parameters" in params and "params" in params)
    ):
        raise ValueError("Use one tool_name or name and at most one parameters or params.")
    name = params.get("tool_name", params.get("name"))
    arguments = params.get("parameters", params.get("params", {}))
    if not isinstance(name, str) or not name.strip() or not isinstance(arguments, dict):
        raise ValueError("Custom tools require a nonempty name and an argument object.")
    return name, arguments
