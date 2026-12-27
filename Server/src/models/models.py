import json
import math
from typing import Annotated, Any
from datetime import datetime
from pydantic import (
    BaseModel,
    Field,
    StrictBool,
    StrictFloat,
    StrictInt,
    StrictStr,
    TypeAdapter,
    ValidationInfo,
    field_validator,
    model_validator,
    JsonValue,
)

from models.custom_tool_schema import prepare_descriptor


def _default_json(value: str) -> object:
    """Older publishers may include non-finite or ambiguous nested defaults."""

    def finite_number(raw: str) -> float:
        number = float(raw)
        if not math.isfinite(number):
            raise ValueError("JSON defaults require finite numbers")
        return number

    def unique_fields(pairs):
        fields = dict(pairs)
        if len(fields) != len(pairs):
            raise ValueError("JSON defaults require unique fields")
        return fields

    try:
        return json.loads(
            value,
            parse_constant=finite_number,
            parse_float=finite_number,
            object_pairs_hook=unique_fields,
        )
    except RecursionError:
        raise ValueError("JSON default exceeds the nesting limit") from None


def parse_tool_parameter_default(value: str | None, param_type: str | None) -> object:
    """Parse legacy descriptor strings without accepting malformed scalar defaults."""
    if value is None:
        return None
    value = TypeAdapter(StrictStr).validate_python(value)
    match (param_type or "string").lower():
        case "integer" | "int":
            return TypeAdapter(StrictInt).validate_python(int(value))
        case "number" | "float" | "double":
            return TypeAdapter(Annotated[StrictFloat, Field(allow_inf_nan=False)]).validate_python(
                float(value)
            )
        case "bool" | "boolean":
            if value.lower() not in ("true", "false"):
                raise ValueError("Boolean defaults must be 'true' or 'false'")
            return value.lower() == "true"
        case "array" | "list":
            return TypeAdapter(list).validate_python(_default_json(value), strict=True)
        case "object" | "dict":
            return TypeAdapter(dict).validate_python(_default_json(value), strict=True)
        case "json":
            return _default_json(value)
        case _:
            return value


class MCPResponse(BaseModel):
    success: bool
    # Preserve native/application machine codes without adding null fields to old responses.
    code: str | int | None = Field(default=None, exclude_if=lambda value: value is None)
    message: str | None = None
    error: str | None = None
    data: Any | None = None
    # Optional hint for clients about how to handle the response.
    # Supported values:
    #   - "retry": Unity is temporarily reloading; call should be retried politely.
    hint: str | None = None


class ToolParameterModel(BaseModel):
    name: str
    description: str | None = None
    type: str = Field(default="string")
    required: StrictBool = Field(default=True)
    default_value: str | None = None

    @field_validator("default_value")
    @classmethod
    def validate_default_value(cls, value: str | None, info: ValidationInfo) -> str | None:
        parse_tool_parameter_default(value, info.data.get("type", "string"))
        return value


class ToolDefinitionModel(BaseModel):
    name: str
    description: str | None = None
    structured_output: StrictBool | None = True
    requires_polling: StrictBool | None = False
    poll_action: str | None = "status"
    # Zero selects the server default; plugins cannot extend the server lifetime.
    max_poll_seconds: StrictInt = Field(default=0, ge=0, le=600)
    parameters: list[ToolParameterModel] = Field(default_factory=list)
    schema_version: StrictInt = Field(default=0, ge=0, le=1)
    input_schema: dict[str, JsonValue] | None = None
    output_data_schema: dict[str, JsonValue] | None = None

    def __eq__(self, other: object) -> bool:
        """Use the same JSON identity for registry revisions and SDK component reuse."""
        if self is other:
            return True
        if not isinstance(other, ToolDefinitionModel):
            return NotImplemented
        if not super().__eq__(other):
            return False
        # Only rich schema fields contain arbitrary JSON. Python considers True,
        # 1 and 1.0 equal even inside a nested enum or default. Object order is immaterial.
        for left, right in (
            (self.input_schema, other.input_schema),
            (self.output_data_schema, other.output_data_schema),
        ):
            if left is not right and json.dumps(left, sort_keys=True) != json.dumps(
                right, sort_keys=True
            ):
                return False
        return True

    @model_validator(mode="before")
    @classmethod
    def validate_versioned_schema(cls, value):
        """Reject the entire rich descriptor before Pydantic traverses its graph."""
        if not isinstance(value, dict):
            return value
        version = value.get("schema_version", 0)
        input_schema = value.get("input_schema")
        output_schema = value.get("output_data_schema")
        prepare_descriptor(
            version, input_schema, output_schema, value.get("structured_output", True)
        )
        return value


class UnityInstanceInfo(BaseModel):
    """Information about a Unity Editor instance"""

    id: str  # "ProjectName@hash" or fallback to hash
    name: str  # Project name extracted from path
    path: str  # Full project path (Assets folder)
    hash: str  # Native 16-character project hash, or a legacy heartbeat identifier
    port: int  # TCP port
    status: str  # "running", "reloading", "offline"
    last_heartbeat: datetime | None = None
    unity_version: str | None = None
    project_scoped_tools: bool = False
    listener_generation: str | None = Field(default=None, exclude=True)  # Local stdio routing
    legacy_hash: str | None = Field(default=None, exclude=True)  # Verified short stdio selector
    reload_heartbeat: bool = Field(
        default=False, exclude=True
    )  # A discovery proof is request-local

    def to_dict(self) -> dict[str, Any]:
        """Convert to dictionary for JSON serialization"""
        return {
            "id": self.id,
            "name": self.name,
            "path": self.path,
            "hash": self.hash,
            "port": self.port,
            "status": self.status,
            "last_heartbeat": self.last_heartbeat.isoformat() if self.last_heartbeat else None,
            "unity_version": self.unity_version,
            "project_scoped_tools": self.project_scoped_tools,
        }
