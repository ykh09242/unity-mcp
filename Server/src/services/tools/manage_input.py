"""Bounded in-editor Play Mode input simulation; never sends OS input."""

from typing import Annotated, Literal, assert_never

from fastmcp import Context
from mcp.types import ToolAnnotations
from models.models import MCPResponse
from pydantic import BaseModel, ConfigDict, Field, JsonValue, ValidationError, model_validator
from services.registry import mcp_for_unity_tool
from services.registry.action_catalog import UI_CLICK_LIMIT, UI_CLICK_PURPOSE
from services.tools import get_unity_instance_from_context
from transport.legacy.unity_connection import async_send_command_with_retry
from transport.unity_transport import send_with_unity_instance
from typing_extensions import TypedDict

InputAction = Literal[
    "status",
    "player_status",
    "pair_player",
    "release_player",
    "ui_click",
    "key",
    "mouse",
    "touch",
    "gamepad",
    "wheel",
    "release_all",
]
GamepadControl = Literal[
    "leftStick",
    "rightStick",
    "leftTrigger",
    "rightTrigger",
    "buttonSouth",
    "buttonNorth",
    "buttonEast",
    "buttonWest",
    "leftShoulder",
    "rightShoulder",
    "leftStickPress",
    "rightStickPress",
    "start",
    "select",
    "dpadUp",
    "dpadDown",
    "dpadLeft",
    "dpadRight",
]
AnalogScalar = Annotated[float, Field(strict=True, ge=-1, le=1, allow_inf_nan=False)]
WheelCoordinate = Annotated[float, Field(strict=True, ge=-10000, le=10000, allow_inf_nan=False)]
InputState = Literal["press", "release", "move"]
InputButton = Literal["left", "right", "middle"]
FrameCount = Annotated[int, Field(strict=True, ge=1, le=36000)]
TouchId = Annotated[int, Field(strict=True, ge=1, le=10)]
InstanceId = Annotated[int, Field(strict=True, ge=-(2**31), le=2**31 - 1)]
HierarchyPath = Annotated[str, Field(strict=True, min_length=1, max_length=4096)]
ScreenCoordinate = Annotated[float, Field(strict=True, ge=0, le=1_000_000, allow_inf_nan=False)]


class InputResponse(TypedDict, total=False):
    """Unity transport response, including structured capability failures."""

    success: bool
    message: str
    error: str
    code: str
    hint: str
    data: JsonValue


_INPUT_FIELDS = {
    "status": (),
    "release_all": (),
    "ui_click": ("target",),
    "player_status": ("target",),
    "pair_player": ("target", "device"),
    "release_player": ("target",),
    "key": ("key", "state", "frames"),
    "mouse": ("button", "position", "state", "frames"),
    "touch": ("touch_id", "state", "position", "frames"),
    "gamepad": ("control", "value", "state", "frames"),
    "wheel": ("delta",),
}


class InputCommand(BaseModel):
    """Parse action-specific arguments before a command reaches Unity."""

    model_config = ConfigDict(frozen=True)
    action: InputAction
    target: InstanceId | HierarchyPath | None = None
    key: Annotated[str, Field(strict=True, min_length=1, max_length=64)] | None = None
    state: InputState = "press"
    frames: FrameCount = 1
    position: tuple[ScreenCoordinate, ScreenCoordinate] | None = None
    button: InputButton = "left"
    touch_id: TouchId = 1
    control: GamepadControl | None = None
    value: AnalogScalar | tuple[AnalogScalar, AnalogScalar] | None = None
    delta: tuple[WheelCoordinate, WheelCoordinate] | None = None
    device: Literal["gamepad"] | None = None

    @model_validator(mode="after")
    def check_action_arguments(self) -> "InputCommand":
        """Reject commands whose supplied state cannot be meaningfully applied."""
        ignored = self.model_fields_set.difference(_INPUT_FIELDS[self.action], {"action"})
        if ignored:
            raise ValueError(f"{self.action} does not apply {', '.join(sorted(ignored))}")
        match self.action:
            case "ui_click":
                if self.target is None:
                    raise ValueError(
                        "ui_click requires an integer scene instance ID or exact root hierarchy path"
                    )
            case "key":
                if self.key is None or not self.key.strip() or self.state == "move":
                    raise ValueError("key requires a Key enum name and state press or release")
            case "mouse":
                if self.state == "move" and self.position is None:
                    raise ValueError("mouse move requires position")
            case "touch":
                if self.state != "release" and self.position is None:
                    raise ValueError("touch press/move requires position")
            case "player_status" | "pair_player" | "release_player":
                if self.target is None:
                    raise ValueError("PlayerInput operations require an explicit target GameObject")
            case "gamepad":
                self.check_gamepad_arguments()
            case "wheel":
                if self.delta is None:
                    raise ValueError("wheel requires a finite delta [x,y]")
            case "status" | "release_all":
                pass
            case unreachable:
                assert_never(unreachable)
        return self

    def check_gamepad_arguments(self) -> None:
        """Require the value shape belonging to the selected bounded gamepad control."""
        if self.control is None or self.state == "move":
            raise ValueError("gamepad requires control and state press or release")
        if self.state == "release":
            if self.value is not None:
                raise ValueError("gamepad release must omit value")
            return
        if self.control in ("leftStick", "rightStick"):
            match self.value:
                case tuple():
                    return
                case float() | None:
                    raise ValueError("stick value requires a finite [x,y] vector in -1..1")
                case unreachable:
                    assert_never(unreachable)
        if self.control in ("leftTrigger", "rightTrigger"):
            match self.value:
                case float() if self.value >= 0:
                    return
                case float() | tuple() | None:
                    raise ValueError("trigger value requires a finite scalar in 0..1")
                case unreachable:
                    assert_never(unreachable)
        if self.value is not None:
            raise ValueError("gamepad buttons use press/release; omit value")


@mcp_for_unity_tool(
    group="testing",
    description=(
        "Simulate bounded input in Unity Play Mode. status reports capabilities and held controls. "
        f"{UI_CLICK_PURPOSE} {UI_CLICK_LIMIT} "
        "key/mouse/touch/gamepad/wheel require com.unity.inputsystem and Input System or Both handling. "
        "gamepad control is a named stick, trigger or button; sticks use value [x,y] in -1..1, "
        "triggers use scalar value 0..1 and buttons omit value. Release omits value and returns neutral. "
        "wheel delta [x,y] in -10000..10000 is dispatched once, preserving held mouse buttons. "
        "player_status(target) reads actual PlayerInput action/device resolution. pair_player(target) "
        "adds only a neutral MCP-owned gamepad to one selected player; existing paired devices and "
        "control scheme remain. release_player(target) ends that owned device lease. "
        "press holds for 1..36000 game input updates then releases; use release for an earlier release. "
        "touch_id 1..10 permits concurrent contacts across calls; move preserves the original release deadline. "
        "release_all removes only MCP virtual devices. Active input updates renew a 30-second inactivity lease "
        "up to 1 hour; play exit/reload cleans devices. Pause also cleans pairing; release_player/release_all remain callable while paused. "
        "PlayerInput eligibility does not guarantee gameplay handling. Old Input Handling supports uGUI ui_click "
        "and legacy observation through manage_scenario_recording. status exposes the active handling mode, "
        "observation backend and raw replay limits. UnityEngine.Input has no public raw-state injection API; "
        "Both-mode virtual devices only affect Input System consumers. No OS input is sent."
    ),
    annotations=ToolAnnotations(title="Manage Input", readOnlyHint=False, destructiveHint=True),
)
async def manage_input(
    ctx: Context,
    action: Annotated[
        InputAction,
        "Read status/player_status; explicitly pair/release a player or simulate bounded input",
    ],
    target: Annotated[
        InstanceId | HierarchyPath | None, "ui_click scene instance ID or exact root hierarchy path"
    ] = None,
    key: Annotated[
        str | None, "Input System Key enum name, for example A, Space or LeftShift"
    ] = None,
    state: Annotated[
        InputState | None, "press (default) or release; mouse/touch also support move"
    ] = None,
    frames: Annotated[
        FrameCount | None, "Hold for this many game Input System updates (default 1)"
    ] = None,
    position: Annotated[
        tuple[ScreenCoordinate, ScreenCoordinate] | None,
        "Screen pixel x,y; required for mouse move and touch press/move",
    ] = None,
    button: Annotated[InputButton | None, "Mouse button (default left)"] = None,
    touch_id: Annotated[TouchId | None, "Independent touch contact ID (1..10, default 1)"] = None,
    control: Annotated[GamepadControl | None, "Named gamepad stick, trigger or button"] = None,
    value: Annotated[
        AnalogScalar | tuple[AnalogScalar, AnalogScalar] | None,
        "Stick [x,y] or trigger scalar; omit for buttons and release",
    ] = None,
    delta: Annotated[
        tuple[WheelCoordinate, WheelCoordinate] | None, "One-shot wheel delta [x,y]"
    ] = None,
    device: Annotated[
        Literal["gamepad"] | None, "Explicit pairing device; defaults to owned gamepad"
    ] = None,
) -> InputResponse:
    """Validate bounded input parameters and forward using the selected Unity instance."""
    try:
        supplied = dict(
            action=action,
            target=target,
            key=key,
            state=state,
            frames=frames,
            position=position,
            button=button,
            touch_id=touch_id,
            control=control,
            value=value,
            delta=delta,
            device=device,
        )
        command = InputCommand.model_validate(
            {key: item for key, item in supplied.items() if item is not None}
        )
    except ValidationError as exc:
        return {"success": False, "error": f"Invalid input simulation parameters: {exc}"}
    unity_instance = await get_unity_instance_from_context(ctx)
    # Input events are effects; a reload retry must not replay a click or press.
    payload = command.model_dump(
        mode="json", exclude_none=True, include={"action", *_INPUT_FIELDS[command.action]}
    )
    response = await send_with_unity_instance(
        async_send_command_with_retry,
        unity_instance,
        "manage_input",
        payload,
        retry_on_reload=False,
    )
    # The legacy bridge returns a model for connection/preflight failures.
    if isinstance(response, MCPResponse):
        return response.model_dump(exclude_none=True)
    return response
