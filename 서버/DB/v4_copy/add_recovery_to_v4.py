"""Add the connection-recovery support to a v4 database COPY (for ServerCs_v4).

    python -I add_recovery_to_v4.py <v4 copy.db>

- Only for a schema v4 file made by migrate_v3_to_v4.py. user_version stays 4 (the additions are optional extras).
- Makes a backup next to the file first: <name>.before_recovery.<timestamp>.db
- Safe to run twice (adds only what is missing).
- Adds: devices.recovery_state, retry_count, last_error, outage_started_at, heartbeat_enabled
        and the table device_recovery_events (history of state changes with cause, retries, verification and outage length).
"""
import datetime
import os
import shutil
import sqlite3
import sys

STATES = "'Connected','Disconnected','Reconnecting','Verifying','Ready','Faulted'"

COLUMNS = [
    ("recovery_state", f"TEXT CHECK (recovery_state IN ({STATES}))"),
    ("retry_count", "INTEGER NOT NULL DEFAULT 0 CHECK (retry_count >= 0)"),
    ("last_error", "TEXT"),
    ("outage_started_at", "TEXT"),
    ("heartbeat_enabled", "INTEGER NOT NULL DEFAULT 0 CHECK (heartbeat_enabled IN (0,1))"),
]

EVENTS = f"""
CREATE TABLE IF NOT EXISTS device_recovery_events (
    recovery_event_id INTEGER PRIMARY KEY AUTOINCREMENT,
    device_id TEXT NOT NULL REFERENCES devices(device_id),
    previous_state TEXT,
    state TEXT NOT NULL CHECK (state IN ({STATES})),
    cause TEXT,
    retry_count INTEGER NOT NULL DEFAULT 0,
    verification_result TEXT CHECK (verification_result IS NULL OR verification_result IN ('PASSED','FAILED')),
    message TEXT,
    duration_seconds INTEGER,
    occurred_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);
CREATE INDEX IF NOT EXISTS ix_recovery_device ON device_recovery_events(device_id, recovery_event_id);
"""


def apply(path: str) -> dict:
    if not os.path.exists(path):
        raise SystemExit(f"not found: {path}")
    con = sqlite3.connect(path)
    version = con.execute("PRAGMA user_version").fetchone()[0]
    if version != 4:
        con.close()
        raise SystemExit(f"expected schema v4, found v{version}")
    con.close()

    stamp = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
    backup = path[:-3] + f".before_recovery.{stamp}.db" if path.endswith(".db") else path + f".before_recovery.{stamp}"
    shutil.copy2(path, backup)

    con = sqlite3.connect(path, isolation_level=None)
    con.execute("PRAGMA foreign_keys=ON")
    have = {r[1] for r in con.execute("PRAGMA table_info(devices)")}
    added = []
    con.execute("BEGIN IMMEDIATE")
    try:
        for name, ddl in COLUMNS:
            if name not in have:
                con.execute(f"ALTER TABLE devices ADD COLUMN {name} {ddl}")
                added.append(name)
        for stmt in [s for s in EVENTS.split(";") if s.strip()]:
            con.execute(stmt)
        con.execute("COMMIT")
    except Exception:
        con.execute("ROLLBACK")
        con.close()
        raise
    report = {
        "backup": backup,
        "added_columns": added,
        "integrity": con.execute("PRAGMA integrity_check").fetchone()[0],
        "fk_violations": con.execute("PRAGMA foreign_key_check").fetchall(),
        "user_version": con.execute("PRAGMA user_version").fetchone()[0],
    }
    con.close()
    return report


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    print(apply(sys.argv[1]))
