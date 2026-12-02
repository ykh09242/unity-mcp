"""Identify the SQLite library linked to the current interpreter."""

from contextlib import closing
import json
import sqlite3


def wal_reset_fix(version: str) -> str:
    """Classify upstream releases; distributions can also backport the fix."""
    try:
        release = tuple(int(part) for part in version.split("."))
    except ValueError:
        return "verify_vendor_backport"
    if release >= (3, 51, 3) or (3, 50, 7) <= release < (3, 51) or (3, 44, 6) <= release < (3, 45):
        return "upstream_fixed"
    return "verify_vendor_backport"


def sqlite_runtime(connection: sqlite3.Connection) -> dict[str, str]:
    version, source = connection.execute("SELECT sqlite_version(), sqlite_source_id()").fetchone()
    return {"version": version, "source_id": source, "wal_reset_fix": wal_reset_fix(version)}


def main() -> None:
    with closing(sqlite3.connect(":memory:")) as db:
        print(json.dumps(sqlite_runtime(db)))


if __name__ == "__main__":
    main()
