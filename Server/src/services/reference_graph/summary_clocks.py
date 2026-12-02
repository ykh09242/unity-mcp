"""Transactional generations for the inputs to cached graph status aggregates."""


def installed(db):
    return (
        db.execute(
            "SELECT 1 FROM sqlite_master WHERE type='table' AND name='graph_summary_generations'"
        ).fetchone()
        is not None
    )


def _watch(db, table, counts, *, columns=(), update_counts=None):
    # All identifiers are constants below. INSERT also covers SQLite's REPLACE,
    # whose implicit deletion need not fire DELETE triggers.
    changes = [("INSERT", "", counts), ("DELETE", "", counts)]
    if columns:
        changed = " OR ".join(f"OLD.{column} IS NOT NEW.{column}" for column in columns)
        changes.append(
            ("UPDATE OF " + ",".join(columns), "WHEN " + changed, update_counts or counts)
        )
    for event, condition, affected in changes:
        names = ",".join(f"'{name}'" for name in affected)
        db.execute(f"""
            CREATE TRIGGER IF NOT EXISTS graph_summary_{table}_{event.split()[0]}
            AFTER {event} ON {table} {condition} BEGIN
                UPDATE graph_summary_generations SET generation=generation+1 WHERE name IN ({names});
            END
        """)


def initialize_store(db):
    db.execute(
        "CREATE TABLE IF NOT EXISTS graph_summary_generations(name TEXT PRIMARY KEY,generation INTEGER NOT NULL)"
    )
    db.execute("INSERT OR IGNORE INTO graph_summary_generations VALUES ('observations',0)")
    _watch(db, "observations", ("observations",), columns=("owner", "provider", "state"))
    # Provider enablement and owner exclusions govern both visibility joins.
    visibility = ("observations", "unresolved")
    _watch(db, "sources", visibility, columns=("provider", "enabled"))
    _watch(db, "graph_excluded_nodes", visibility, columns=("id",))


def initialize_workspace(db):
    # A workspace migration can recreate the failures or Addressables table.
    # Reinstall its triggers even if its generation already exists.
    db.executemany(
        "INSERT OR IGNORE INTO graph_summary_generations VALUES (?,0)",
        [
            (name,)
            for name in ("assets", "dirty_assets", "failed_assets", "unresolved", "addressables")
        ],
    )
    _watch(
        db,
        "graph_assets",
        ("assets", "dirty_assets"),
        columns=("dirty",),
        update_counts=("dirty_assets",),
    )
    _watch(db, "graph_asset_failures", ("failed_assets",))
    _watch(db, "graph_issues", ("unresolved",), columns=("owner", "provider"))
    _watch(db, "graph_addressables", ("addressables",), columns=("state", "version"))
