"""Make a schema v5 database COPY (for ServerCs_v5) from a v4 database.

    python -I migrate_v4_to_v5.py <v4 db> <new v5 db> [--seed]

- The source is only read (SQLite backup API). The target file must not exist.
- user_version becomes 5.
- qr_events gets: station, job_id, job_seq, event_type, occurred_at, detail_json (+ 3 indexes). Old rows stay as they are.
- New table work_jobs: one row per work item (CAM1 gear supply record / CAM3 load job).
- devices gets: status_detail_json, link_info_json.
- --seed registers the test devices CAM1-SUPPLY, CAM3-ARM and the pallet PALLET-1 (6 slots). Real data is never invented.
- Time format follows the communication rules: UTC 'YYYY-MM-DD HH:MM:SS'.
"""
import os
import sqlite3
import sys

QR_COLUMNS = [
    ("station", "TEXT CHECK (station IS NULL OR station IN ('CAM1_SUPPLY','CAM3_LOAD'))"),
    ("job_id", "TEXT"),
    ("job_seq", "INTEGER CHECK (job_seq IS NULL OR job_seq >= 0)"),
    ("event_type", "TEXT"),
    ("occurred_at", "TEXT"),
    ("detail_json", "TEXT CHECK (detail_json IS NULL OR json_valid(detail_json))"),
]
DEVICE_COLUMNS = [
    ("status_detail_json", "TEXT CHECK (status_detail_json IS NULL OR json_valid(status_detail_json))"),
    ("link_info_json", "TEXT CHECK (link_info_json IS NULL OR json_valid(link_info_json))"),
]

DDL = """
CREATE TABLE IF NOT EXISTS work_jobs (
    job_id TEXT PRIMARY KEY NOT NULL,
    station TEXT NOT NULL CHECK (station IN ('CAM1_SUPPLY','CAM3_LOAD')),
    device_id TEXT NOT NULL REFERENCES devices(device_id),
    session_id TEXT,
    seq_no INTEGER CHECK (seq_no IS NULL OR seq_no >= 0),
    mode TEXT,
    status TEXT NOT NULL DEFAULT 'RUNNING' CHECK (status IN ('RUNNING','COMPLETED','FAILED','STOPPED','ERROR')),
    final_result TEXT,
    abort_cause TEXT,
    failure_reason TEXT,
    started_at TEXT,
    finished_at TEXT,
    duration_ms INTEGER CHECK (duration_ms IS NULL OR duration_ms >= 0),
    pallet_id TEXT REFERENCES pallets(pallet_id),
    slot_number INTEGER CHECK (slot_number IS NULL OR slot_number BETWEEN 1 AND 6),
    pick_attempts INTEGER CHECK (pick_attempts IS NULL OR pick_attempts >= 0),
    retry_count INTEGER CHECK (retry_count IS NULL OR retry_count >= 0),
    last_phase TEXT,
    place_confirmed INTEGER CHECK (place_confirmed IS NULL OR place_confirmed IN (0,1)),
    product_id TEXT REFERENCES products(product_id),
    error_id TEXT REFERENCES error_logs(error_id),
    event_count INTEGER NOT NULL DEFAULT 0,
    warning TEXT,
    source TEXT NOT NULL CHECK (source IN ('LIVE','TEST')),
    updated_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    CHECK (status = 'RUNNING' OR finished_at IS NOT NULL),
    CHECK (status NOT IN ('FAILED','ERROR') OR failure_reason IS NOT NULL)
);
CREATE INDEX IF NOT EXISTS ix_work_jobs_station ON work_jobs(station, updated_at);
CREATE INDEX IF NOT EXISTS ix_work_jobs_device ON work_jobs(device_id, updated_at);
CREATE INDEX IF NOT EXISTS ix_work_jobs_status ON work_jobs(status);
CREATE INDEX IF NOT EXISTS ix_qr_events_job ON qr_events(job_id, job_seq);
CREATE INDEX IF NOT EXISTS ix_qr_events_type ON qr_events(station, event_type, sequence);
CREATE INDEX IF NOT EXISTS ix_qr_events_occurred ON qr_events(occurred_at);
"""


def migrate(src: str, dst: str, seed: bool) -> dict:
    if not os.path.exists(src):
        raise SystemExit(f"not found: {src}")
    if os.path.exists(dst):
        raise SystemExit(f"target already exists, refusing to overwrite: {dst}")
    s = sqlite3.connect(f"file:{src}?mode=ro", uri=True)
    version = s.execute("PRAGMA user_version").fetchone()[0]
    if version != 4:
        s.close()
        raise SystemExit(f"expected schema v4, found v{version}")
    d = sqlite3.connect(dst)
    s.backup(d)
    s.close()
    d.close()

    con = sqlite3.connect(dst, isolation_level=None)
    con.execute("PRAGMA foreign_keys=ON")
    added = {"qr_events": [], "devices": []}
    con.execute("BEGIN IMMEDIATE")
    try:
        have = {r[1] for r in con.execute("PRAGMA table_info(qr_events)")}
        for name, ddl in QR_COLUMNS:
            if name not in have:
                con.execute(f"ALTER TABLE qr_events ADD COLUMN {name} {ddl}")
                added["qr_events"].append(name)
        have = {r[1] for r in con.execute("PRAGMA table_info(devices)")}
        for name, ddl in DEVICE_COLUMNS:
            if name not in have:
                con.execute(f"ALTER TABLE devices ADD COLUMN {name} {ddl}")
                added["devices"].append(name)
        for stmt in [x for x in DDL.split(";\n") if x.strip()]:
            con.execute(stmt)
        if seed:
            for did, name, typ in [("CAM1-SUPPLY", "CAM1 공급부", "SUPPLY_ARM"), ("CAM3-ARM", "CAM3 적재 로봇팔", "LOAD_ARM")]:
                con.execute("INSERT OR IGNORE INTO devices(device_id,name,device_type) VALUES (?,?,?)", (did, name, typ))
            con.execute("INSERT OR IGNORE INTO pallets(pallet_id,name,slot_count) VALUES ('PALLET-1','1번 팔레트',6)")
        con.execute("PRAGMA user_version=5")
        con.execute("COMMIT")
    except Exception:
        con.execute("ROLLBACK")
        con.close()
        os.remove(dst)
        raise
    report = {
        "target": dst,
        "added_columns": added,
        "tables": con.execute("SELECT count(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'").fetchone()[0],
        "integrity": con.execute("PRAGMA integrity_check").fetchone()[0],
        "fk_violations": con.execute("PRAGMA foreign_key_check").fetchall(),
        "user_version": con.execute("PRAGMA user_version").fetchone()[0],
    }
    con.close()
    return report


if __name__ == "__main__":
    args = [a for a in sys.argv[1:] if a != "--seed"]
    if len(args) != 2:
        raise SystemExit(__doc__)
    print(migrate(args[0], args[1], "--seed" in sys.argv))
