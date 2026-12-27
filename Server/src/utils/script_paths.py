"""Shared filename parsing for Unity script locators."""

from pathlib import PurePosixPath, PureWindowsPath
from posixpath import splitext
import re


def validate_script_locator(value: str) -> None:
    if re.search(r"[\x00-\x1f\x7f-\x9f]", value):
        raise ValueError("Script locators must not contain control characters.")


def script_name_from_filename(filename: str) -> str:
    """Return the script name, refusing extensions that would change its identity."""
    validate_script_locator(filename)
    name, extension = splitext(filename)
    if extension and extension.lower() != ".cs":
        raise ValueError("Script paths must use a .cs suffix or be extensionless.")
    return name


def script_directory_parameter(directory: str) -> str:
    """Distinguish an explicit directory from the Editor's legacy full-file form."""
    validate_script_locator(directory)
    if any(part != part.strip() for part in directory.replace("\\", "/").split("/")):
        raise ValueError("Script directory segments cannot begin or end with whitespace.")
    return directory + "/" if directory.lower().endswith(".cs") else directory


def legacy_script_filename(filename: str, name: str) -> bool:
    """Editor script names are ASCII. Unicode expansion must never select a parent."""
    return filename.isascii() and name.isascii() and filename.lower() == name.lower() + ".cs"


def script_source_candidates(name: str, directory: str) -> tuple[str, ...]:
    """Preserve the historical full-file spelling until the Editor resolves it."""
    validate_script_locator(directory)
    validate_script_locator(name)
    base = directory.replace("\\", "/")
    if not base:
        base = "Assets/Scripts"
    elif not PureWindowsPath(base).drive and not base.startswith("/"):
        root, separator, tail = base.partition("/")
        base = "Assets" + separator + tail if root.lower() == "assets" else "Assets/" + base
    filename = f"{name}.cs"
    child = f"{base.rstrip('/')}/{filename}"
    parent, separator, last = base.rpartition("/")
    if legacy_script_filename(last, name):
        # Unity rebuilds a file from name, but preserves the spelling of a real directory.
        return (parent + separator + filename, child)
    return (child,)


def observed_script_path(name: str, directory: str, response) -> str | None:
    candidates = script_source_candidates(name, directory)
    data = response.get("data") if isinstance(response, dict) else None
    path = data.get("path") if isinstance(data, dict) else None
    if not isinstance(path, str) or not path.startswith("Assets/") or ".." in path.split("/"):
        return None
    observed = PurePosixPath(path).parts
    for candidate in candidates:
        windows = PureWindowsPath(candidate)
        expected = windows if windows.drive else PurePosixPath(candidate)
        if expected.parts == observed:
            return path
        if expected.is_absolute():
            # Containment on a Windows peer accepts a case alias of its Assets root.
            # Its reported child components keep their original spelling.
            suffix = expected.parts[-len(observed) :]
            if suffix == observed or (
                windows.drive and suffix[0].lower() == "assets" and suffix[1:] == observed[1:]
            ):
                return path
    return None


def confirmed_script_path(name: str, directory: str, response) -> str | None:
    data = response.get("data") if isinstance(response, dict) else None
    if isinstance(data, dict) and "path" in data:
        return observed_script_path(name, directory, response)
    candidates = script_source_candidates(name, directory)
    return candidates[0] if len(candidates) == 1 else None


def missing_script_path(response: dict) -> str | None:
    """ReadScript and get_sha report absence with this exact file-specific error."""
    error = response.get("error")
    if (
        response.get("success") is False
        and isinstance(error, str)
        and error.startswith("Script not found at '")
        and error.endswith("'.")
    ):
        return error.removeprefix("Script not found at '").removesuffix("'.")
    return None


def mark_script_member(member):
    params = member.get("params")
    if str(member.get("tool")).lower() == "manage_script" and isinstance(params, dict):
        return {**member, "params": mark_script_directory(params)}
    return member


def mark_script_directory(params):
    name, path = params.get("name"), params.get("path")
    if (name is not None and not isinstance(name, str)) or (
        path is not None and not isinstance(path, str)
    ):
        raise ValueError("Script name and path must be strings.")
    if (
        isinstance(name, str)
        and isinstance(path, str)
        and len(script_source_candidates(name, path)) == 1
    ):
        return {**params, "path": script_directory_parameter(path)}
    return params


def split_script_path(path: str) -> tuple[str, str]:
    """Retain POSIX, Windows drive and UNC roots until Editor containment checks."""
    normalized = path.replace("\\", "/")
    directory, separator, filename = normalized.rpartition("/")
    if not separator:
        directory = "Assets"
    elif not directory or re.fullmatch(r"/?[A-Za-z]:", directory):
        directory += "/"
    if ".." in directory.split("/"):
        raise ValueError("Script paths must not contain '..' segments.")
    return script_name_from_filename(filename), script_directory_parameter(directory)
