"""Copy the real DB and migrate the COPY from schema v3 to v4 (DB_테이블_정리_v4_VISIONCELL.pdf).

    python -I migrate_v3_to_v4.py <source.db> <target.db>

- The source is only read (SQLite online backup from a read-only connection). It is never modified.
- The target must not exist yet.
- v4 changes (PDF section 7):
    * new table fingerprints (UNIQUE(sensor_id, sensor_slot_id)); existing links in
      users.fingerprint_device_id / fingerprint_registration_id are moved into it first
    * users loses the two fingerprint columns (table rebuild, same constraints otherwise)
    * devices.device_type: FINGERPRINT_SENSOR needs no schema change (the column is free text, no CHECK)
    * PRAGMA user_version = 4
- device_credentials (added 2026-11-20, not in the PDF) is kept as it is.
"""
import os
import sqlite3
import sys

FINGERPRINTS = """
CREATE TABLE fingerprints (
    fingerprint_id INTEGER PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(user_id),
    sensor_id TEXT NOT NULL REFERENCES devices(device_id),
    sensor_slot_id INTEGER NOT NULL CHECK (sensor_slot_id BETWEEN 1 AND 1000),
    status TEXT NOT NULL DEFAULT 'ACTIVE' CHECK (status IN ('ACTIVE','REVOKED')),
    registered_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    revoked_at TEXT,
    UNIQUE (sensor_id, sensor_slot_id),
    CHECK ((status = 'ACTIVE' AND revoked_at IS NULL) OR (status = 'REVOKED' AND revoked_at IS NOT NULL))
)
"""

USERS_V4 = """
CREATE TABLE users_v4 (
    user_id TEXT PRIMARY KEY NOT NULL,
    username TEXT NOT NULL UNIQUE,
    password_hash TEXT NOT NULL,
    role TEXT NOT NULL CHECK (role IN ('ADMIN','OPERATOR')),
    is_active INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0,1)),
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
)
"""


def migrate(source: str, target: str) -> dict:
    if not os.path.exists(source):
        raise SystemExit(f"source not found: {source}")
    if os.path.exists(target):
        raise SystemExit(f"target already exists, not overwriting: {target}")

    # 1. consistent copy; the source connection is read-only
    src = sqlite3.connect("file:" + source.replace("\\", "/") + "?mode=ro", uri=True)
    dst = sqlite3.connect(target)
    src.backup(dst)
    src.close()
    dst.close()

    con = sqlite3.connect(target, isolation_level=None)
    con.execute("PRAGMA foreign_keys=OFF")
    version = con.execute("PRAGMA user_version").fetchone()[0]
    if version != 3:
        con.close(); os.remove(target)
        raise SystemExit(f"expected schema v3, found v{version}")

    report = {"moved_links": 0}
    con.execute("BEGIN IMMEDIATE")
    try:
        # 2. new table, then move the existing links (slot stored as TEXT in v3 -> INTEGER)
        con.execute(FINGERPRINTS)
        # the v4 server needs device_credentials (the real DB has it since 2026-11-20; older v3 files do not)
        con.execute("CREATE TABLE IF NOT EXISTS device_credentials("
                    "device_id TEXT PRIMARY KEY NOT NULL REFERENCES devices(device_id),"
                    "secret_hash TEXT NOT NULL,created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP)")
        rows = con.execute(
            "SELECT user_id, fingerprint_device_id, fingerprint_registration_id FROM users "
            "WHERE fingerprint_device_id IS NOT NULL").fetchall()
        for user_id, sensor, slot in rows:
            if con.execute("SELECT 1 FROM devices WHERE device_id=?", (sensor,)).fetchone() is None:
                raise RuntimeError(f"user {user_id} is linked to unknown device {sensor}")
            con.execute("INSERT INTO fingerprints(user_id, sensor_id, sensor_slot_id) VALUES (?,?,?)",
                        (user_id, sensor, int(slot)))
        report["moved_links"] = len(rows)

        # 3. rebuild users without the two fingerprint columns
        con.execute(USERS_V4)
        con.execute("INSERT INTO users_v4(user_id,username,password_hash,role,is_active,created_at) "
                    "SELECT user_id,username,password_hash,role,is_active,created_at FROM users")
        con.execute("DROP TABLE users")
        con.execute("ALTER TABLE users_v4 RENAME TO users")
        con.execute("PRAGMA user_version=4")
        con.execute("COMMIT")
    except Exception:
        con.execute("ROLLBACK")
        con.close()
        os.remove(target)
        raise

    # 4. checks
    con.execute("PRAGMA foreign_keys=ON")
    report["integrity"] = con.execute("PRAGMA integrity_check").fetchone()[0]
    report["fk_violations"] = con.execute("PRAGMA foreign_key_check").fetchall()
    report["user_version"] = con.execute("PRAGMA user_version").fetchone()[0]
    report["tables"] = con.execute(
        "SELECT count(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'").fetchone()[0]
    con.close()
    return report


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit(__doc__)
    print(migrate(sys.argv[1], sys.argv[2]))
