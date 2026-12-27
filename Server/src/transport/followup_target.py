"""Local REST operations whose replies can lead to a copied CLI command."""

_FOLLOWUP_ACTIONS = {
    "manage_build": ("build", "build_from_plan", "batch"),
    "manage_packages": (
        "add_package",
        "remove_package",
        "embed_package",
        "resolve_packages",
        "list_packages",
        "search_packages",
    ),
    "generate_audio": ("generate",),
    "generate_image": ("generate",),
    "generate_model": ("generate",),
    "import_model": ("import",),
    "manage_scene": ("validate",),
}


def needs_followup_target(command: str, params: dict) -> bool:
    command = command.lower()
    return command == "get_test_job" or params.get("action") in _FOLLOWUP_ACTIONS.get(command, ())
