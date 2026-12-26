"""Platform base directories are hints, never paths relative to the launch directory."""

from collections.abc import Mapping
from pathlib import Path, PurePosixPath, PureWindowsPath


def os_base_dir(env: Mapping[str, str], platform: str, *, data: bool = False) -> Path:
    """Resolve roaming data or local state, ignoring empty and relative OS settings."""
    if platform == "darwin":
        return Path.home() / "Library/Application Support"
    if platform == "win32":
        value = env.get("APPDATA" if data else "LOCALAPPDATA", "")
        if PureWindowsPath(value).is_absolute():
            return Path(value)
        fallback = "AppData/Roaming" if data else "AppData/Local"
    else:
        value = env.get("XDG_DATA_HOME" if data else "XDG_STATE_HOME", "")
        if PurePosixPath(value).is_absolute():
            return Path(value)
        fallback = ".local/share" if data else ".local/state"
    home = Path.home()
    if not home.is_absolute():
        raise ValueError("OS home directory must be absolute")
    return home / fallback
