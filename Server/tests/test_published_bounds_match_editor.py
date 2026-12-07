"""Published MCP schema bounds match the Editor limits they front."""

import importlib
import inspect

from fastmcp.tools import Tool


def _schema(module_name, function_name):
    module = importlib.import_module(module_name)
    return Tool.from_function(getattr(module, function_name)).parameters["properties"]


def test_profiler_targets_schema_admits_the_editor_limit_of_256():
    targets = _schema("services.tools.manage_profiler", "manage_profiler")["targets"]
    branches = targets.get("anyOf", [targets])
    array = next(branch for branch in branches if branch.get("type") == "array")
    assert array["minItems"] == 1
    assert array["maxItems"] == 256


def test_ui_expected_source_hash_describes_the_8_mib_patch_limit():
    module = importlib.import_module("services.tools.manage_ui")
    annotation = inspect.signature(module.manage_ui).parameters["expected_source_hash"].annotation
    description = " ".join(
        str(item) for item in getattr(annotation.__args__[0], "__metadata__", ())
    )
    assert "<=8 MiB" in description
