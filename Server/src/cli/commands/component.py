"""Component CLI commands."""

import sys
import json
import click
from cli.utils.parsers import admit_json_inputs
from typing import Optional, Any

from cli.utils.config import get_config
from cli.utils.output import format_output, print_error, print_success
from cli.utils.connection import run_command, handle_unity_errors
from cli.utils.parsers import parse_value_safe, parse_json_dict_or_exit
from cli.utils.constants import SEARCH_METHOD_CHOICE_BASIC
from cli.utils.confirmation import confirm_destructive_action


def _component_command(
    component_index: int | None, strict_selection: bool, component_instance_id: int | None
) -> str:
    """Validate component selectors before prompting or sending a mutation."""
    if component_instance_id == 0:
        raise click.BadParameter(
            "must be a nonzero Int32 integer", param_hint="--component-instance-id"
        )
    if component_index is not None and component_instance_id is not None:
        raise click.UsageError("Use either --component-index or --component-instance-id, not both.")
    if strict_selection or component_instance_id is not None:
        if component_index is not None and not 0 <= component_index <= 2147483647:
            raise click.BadParameter(
                "must be a nonnegative Int32 integer", param_hint="--component-index"
            )
        return "manage_components_selected"
    return "manage_components"


@click.group()
def component():
    """Component operations - add, remove, modify components on GameObjects."""
    pass


@component.command("add")
@click.argument("target")
@click.argument("component_type")
@click.option(
    "--search-method",
    type=SEARCH_METHOD_CHOICE_BASIC,
    default=None,
    help="How to find the target GameObject.",
)
@click.option(
    "--properties",
    "-p",
    default=None,
    help="Initial properties as JSON (e.g., '{\"mass\": 5.0}'). Accepts @file or -/@- stdin.",
)
@handle_unity_errors
def add(target: str, component_type: str, search_method: Optional[str], properties: Optional[str]):
    """Add a component to a GameObject.

    \b
    Examples:
        unity-mcp component add "Player" Rigidbody
        unity-mcp component add --search-method by_id -- -81840 BoxCollider
        unity-mcp component add "Enemy" Rigidbody --properties '{"mass": 5.0, "useGravity": true}'
    """
    properties = admit_json_inputs(properties=properties)["properties"]

    config = get_config()

    params: dict[str, Any] = {
        "action": "add",
        "target": target,
        "componentType": component_type,
    }

    if search_method:
        params["searchMethod"] = search_method
    if properties is not None:
        params["properties"] = parse_json_dict_or_exit(properties, "properties")

    result = run_command("manage_components", params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Added {component_type} to '{target}'")


@component.command("remove")
@click.argument("target")
@click.argument("component_type")
@click.option(
    "--search-method",
    type=SEARCH_METHOD_CHOICE_BASIC,
    default=None,
    help="How to find the target GameObject.",
)
@click.option("--force", "-f", is_flag=True, help="Skip confirmation prompt.")
@click.option(
    "--component-index",
    "-i",
    type=int,
    default=None,
    help="Zero-based index when multiple components of the same type exist.",
)
@click.option(
    "--strict-selection",
    is_flag=True,
    help="Require a unique target and component unless an index or component ID selects it.",
)
@click.option(
    "--component-instance-id",
    type=click.IntRange(-2147483648, 2147483647),
    default=None,
    help="Nonzero live component instance ID; cannot be combined with --component-index.",
)
@handle_unity_errors
def remove(
    target: str,
    component_type: str,
    search_method: Optional[str],
    force: bool,
    component_index: Optional[int],
    strict_selection: bool,
    component_instance_id: int | None,
):
    """Remove a component from a GameObject.

    \b
    Examples:
        unity-mcp component remove "Player" Rigidbody
        unity-mcp component remove --search-method by_id --force -- -81840 BoxCollider
        unity-mcp component remove "Player" BoxCollider --component-index 1
    """
    command = _component_command(component_index, strict_selection, component_instance_id)
    config = get_config()

    confirm_destructive_action("Remove", component_type, target, force, "from")

    params: dict[str, Any] = {
        "action": "remove",
        "target": target,
        "componentType": component_type,
    }

    if search_method:
        params["searchMethod"] = search_method
    if component_index is not None:
        params["componentIndex"] = component_index

    if strict_selection:
        params["strictSelection"] = True
    if component_instance_id is not None:
        params["componentInstanceID"] = component_instance_id

    result = run_command(command, params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Removed {component_type} from '{target}'")


@component.command("set")
@click.argument("target")
@click.argument("component_type")
@click.argument("property_name")
@click.argument("value")
@click.option(
    "--search-method",
    type=SEARCH_METHOD_CHOICE_BASIC,
    default=None,
    help="How to find the target GameObject.",
)
@click.option(
    "--component-index",
    "-i",
    type=int,
    default=None,
    help="Zero-based index when multiple components of the same type exist.",
)
@click.option(
    "--strict-selection",
    is_flag=True,
    help="Require a unique target and component unless an index or component ID selects it.",
)
@click.option(
    "--component-instance-id",
    type=click.IntRange(-2147483648, 2147483647),
    default=None,
    help="Nonzero live component instance ID; cannot be combined with --component-index.",
)
@click.option(
    "--text",
    is_flag=True,
    help="Send VALUE as text, unchanged. Use it for a string member whose text is JSON, "
    "such as 1.10, true or null.",
)
@handle_unity_errors
def set_property(
    target: str,
    component_type: str,
    property_name: str,
    value: str,
    search_method: Optional[str],
    component_index: Optional[int],
    strict_selection: bool,
    component_instance_id: int | None,
    text: bool,
):
    """Set a single property on a component.

    VALUE is read as JSON when it is JSON (5.0, true, null, "[0, 5, 0]") and is sent as
    text otherwise (007, +5, hello). To send JSON-looking text to a string member, pass
    --text or quote it as a JSON string: '"1.10"'.

    \b
    Examples:
        unity-mcp component set "Player" Rigidbody mass 5.0
        unity-mcp component set "Enemy" Transform position "[0, 5, 0]"
        unity-mcp component set --search-method by_id -- -81840 Light intensity 2.5
        unity-mcp component set "Player" BoxCollider size "[2,2,2]" --component-index 1
        unity-mcp component set "Label" TMP_Text text 1.10 --text
    """
    command = _component_command(component_index, strict_selection, component_instance_id)
    config = get_config()

    # The member's type is unknown here, so text that is not JSON is left for the Editor to convert.
    parsed_value = value if text else parse_value_safe(value, float_fallback=False)

    params: dict[str, Any] = {
        "action": "set_property",
        "target": target,
        "componentType": component_type,
        "property": property_name,
        "value": parsed_value,
    }

    if search_method:
        params["searchMethod"] = search_method
    if component_index is not None:
        params["componentIndex"] = component_index

    if strict_selection:
        params["strictSelection"] = True
    if component_instance_id is not None:
        params["componentInstanceID"] = component_instance_id

    result = run_command(command, params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        sent = json.dumps(parsed_value, ensure_ascii=False)
        print_success(f"Set {component_type}.{property_name} = {sent}")


@component.command("modify")
@click.argument("target")
@click.argument("component_type")
@click.option(
    "--properties",
    "-p",
    required=True,
    help='Properties to set as JSON (e.g., \'{"mass": 5.0, "useGravity": false}\'). Accepts @file or -/@- stdin.',
)
@click.option(
    "--search-method",
    type=SEARCH_METHOD_CHOICE_BASIC,
    default=None,
    help="How to find the target GameObject.",
)
@click.option(
    "--component-index",
    "-i",
    type=int,
    default=None,
    help="Zero-based index when multiple components of the same type exist.",
)
@click.option(
    "--strict-selection",
    is_flag=True,
    help="Require a unique target and component unless an index or component ID selects it.",
)
@click.option(
    "--component-instance-id",
    type=click.IntRange(-2147483648, 2147483647),
    default=None,
    help="Nonzero live component instance ID; cannot be combined with --component-index.",
)
@handle_unity_errors
def modify(
    target: str,
    component_type: str,
    properties: str,
    search_method: Optional[str],
    component_index: Optional[int],
    strict_selection: bool,
    component_instance_id: int | None,
):
    """Set multiple properties on a component at once.

    \b
    Examples:
        unity-mcp component modify "Player" Rigidbody --properties '{"mass": 5.0, "useGravity": false}'
        unity-mcp component modify "Light" Light --properties '{"intensity": 2.0, "color": [1, 0, 0, 1]}'
        unity-mcp component modify "Player" BoxCollider --properties '{"size": [2,2,2]}' --component-index 1
    """
    command = _component_command(component_index, strict_selection, component_instance_id)
    properties = admit_json_inputs(properties=properties)["properties"]

    config = get_config()

    props_dict = parse_json_dict_or_exit(properties, "properties")

    params: dict[str, Any] = {
        "action": "set_property",
        "target": target,
        "componentType": component_type,
        "properties": props_dict,
    }

    if search_method:
        params["searchMethod"] = search_method
    if component_index is not None:
        params["componentIndex"] = component_index

    if strict_selection:
        params["strictSelection"] = True
    if component_instance_id is not None:
        params["componentInstanceID"] = component_instance_id

    result = run_command(command, params, config)
    click.echo(format_output(result, config.format))
    if result.get("success") and config.format != "json":
        print_success(f"Modified {component_type} on '{target}'")
