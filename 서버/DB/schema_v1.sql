-- Gear inspection database v1. All timestamps are UTC.
-- Run PRAGMA foreign_keys = ON on EVERY application connection.
PRAGMA foreign_keys = ON;
PRAGMA busy_timeout = 5000;
BEGIN IMMEDIATE;

CREATE TABLE IF NOT EXISTS users (
    user_id TEXT PRIMARY KEY NOT NULL,
    username TEXT NOT NULL UNIQUE,
    password_hash TEXT NOT NULL,
    role TEXT NOT NULL CHECK (role IN ('ADMIN','OPERATOR')),
    fingerprint_device_id TEXT,
    fingerprint_registration_id TEXT,
    is_active INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0,1)),
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    CHECK ((fingerprint_device_id IS NULL) = (fingerprint_registration_id IS NULL)),
    UNIQUE (fingerprint_device_id, fingerprint_registration_id)
);

CREATE TABLE IF NOT EXISTS devices (
    device_id TEXT PRIMARY KEY NOT NULL,
    name TEXT NOT NULL,
    device_type TEXT NOT NULL,
    connection_status TEXT NOT NULL DEFAULT 'UNKNOWN'
        CHECK (connection_status IN ('UNKNOWN','ONLINE','OFFLINE')),
    operating_status TEXT NOT NULL DEFAULT 'UNKNOWN',
    last_seen_at TEXT,
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

-- Matches the existing products table; no existing rows are replaced.
CREATE TABLE IF NOT EXISTS products (
    product_id TEXT PRIMARY KEY NOT NULL,
    qr_number INTEGER NOT NULL CHECK (qr_number BETWEEN 1 AND 6),
    process_status TEXT NOT NULL DEFAULT 'INPUT',
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

-- QR identifies a pallet slot, NOT a part number or unique product.
-- part_no must be supplied separately if multiple gear specifications are used.
CREATE TABLE IF NOT EXISTS inspection_rules (
    rule_id TEXT PRIMARY KEY NOT NULL,
    part_no TEXT NOT NULL,
    version INTEGER NOT NULL CHECK (version > 0),
    hole_required INTEGER NOT NULL CHECK (hole_required IN (0,1)),
    hole_min_mm REAL CHECK (hole_min_mm >= 0),
    hole_max_mm REAL CHECK (hole_max_mm >= 0),
    expected_tooth_count INTEGER NOT NULL CHECK (expected_tooth_count > 0),
    thickness_min_mm REAL NOT NULL CHECK (thickness_min_mm >= 0),
    thickness_max_mm REAL NOT NULL,
    foreign_object_rule_json TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(foreign_object_rule_json)),
    is_active INTEGER NOT NULL DEFAULT 0 CHECK (is_active IN (0,1)),
    created_by TEXT REFERENCES users(user_id),
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (part_no, version),
    CHECK (hole_min_mm IS NULL OR hole_max_mm IS NULL OR hole_max_mm >= hole_min_mm),
    CHECK (thickness_max_mm >= thickness_min_mm)
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_active_rule_part ON inspection_rules(part_no) WHERE is_active = 1;

CREATE TABLE IF NOT EXISTS inspections (
    inspection_id TEXT PRIMARY KEY NOT NULL,
    product_id TEXT NOT NULL REFERENCES products(product_id),
    rule_id TEXT NOT NULL REFERENCES inspection_rules(rule_id),
    started_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    finished_at TEXT,
    final_result TEXT NOT NULL DEFAULT 'PENDING'
        CHECK (final_result IN ('PENDING','OK','NG','FAILED')),
    failure_reason TEXT,
    operator_id TEXT REFERENCES users(user_id),
    CHECK (final_result = 'PENDING' OR finished_at IS NOT NULL),
    CHECK (final_result <> 'FAILED' OR length(trim(coalesce(failure_reason,''))) > 0)
);

CREATE TABLE IF NOT EXISTS inspection_results (
    result_id INTEGER PRIMARY KEY,
    inspection_id TEXT NOT NULL REFERENCES inspections(inspection_id),
    item_code TEXT NOT NULL CHECK (item_code IN ('HOLE_PRESENT','HOLE_SIZE','TOOTH_COUNT','FOREIGN_OBJECT','THICKNESS')),
    measured_value REAL,
    unit TEXT,
    result TEXT NOT NULL CHECK (result IN ('OK','NG','FAILED','NOT_APPLICABLE')),
    failure_reason TEXT,
    measured_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (inspection_id, item_code),
    CHECK (result NOT IN ('OK','NG') OR measured_value IS NOT NULL),
    CHECK (result <> 'FAILED' OR length(trim(coalesce(failure_reason,''))) > 0)
);

CREATE TABLE IF NOT EXISTS inspection_images (
    image_id TEXT PRIMARY KEY NOT NULL,
    inspection_id TEXT NOT NULL REFERENCES inspections(inspection_id),
    image_type TEXT NOT NULL CHECK (image_type IN ('ORIGINAL','ANNOTATED','ALIGNED')),
    file_path TEXT NOT NULL CHECK (length(trim(file_path)) > 0),
    storage_status TEXT NOT NULL DEFAULT 'PENDING'
        CHECK (storage_status IN ('PENDING','READY','MISSING','FAILED')),
    camera_id TEXT REFERENCES devices(device_id),
    width_px INTEGER NOT NULL CHECK (width_px > 0),
    height_px INTEGER NOT NULL CHECK (height_px > 0),
    capture_settings_json TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(capture_settings_json)),
    captured_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE (image_id, inspection_id)
);

CREATE TABLE IF NOT EXISTS defects (
    defect_id INTEGER PRIMARY KEY,
    inspection_id TEXT NOT NULL REFERENCES inspections(inspection_id),
    image_id TEXT,
    defect_code TEXT NOT NULL,
    confidence REAL CHECK (confidence BETWEEN 0 AND 1),
    coordinate_system TEXT CHECK (coordinate_system IN ('IMAGE_PIXELS','ALIGNED_PIXELS','NORMALIZED')),
    x REAL,
    y REAL,
    width REAL,
    height REAL,
    description TEXT,
    FOREIGN KEY (image_id, inspection_id) REFERENCES inspection_images(image_id, inspection_id),
    CHECK ((x IS NULL AND y IS NULL AND width IS NULL AND height IS NULL)
        OR (image_id IS NOT NULL AND coordinate_system IS NOT NULL
            AND x IS NOT NULL AND y IS NOT NULL AND width IS NOT NULL AND height IS NOT NULL
            AND x >= 0 AND y >= 0 AND width > 0 AND height > 0)),
    CHECK (coordinate_system <> 'NORMALIZED' OR
        (x + width <= 1 AND y + height <= 1))
);

CREATE TABLE IF NOT EXISTS pallets (
    pallet_id TEXT PRIMARY KEY NOT NULL,
    name TEXT NOT NULL,
    slot_count INTEGER NOT NULL DEFAULT 6 CHECK (slot_count = 6),
    created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
);

CREATE TABLE IF NOT EXISTS pallet_cycles (
    cycle_id TEXT PRIMARY KEY NOT NULL,
    pallet_id TEXT NOT NULL REFERENCES pallets(pallet_id),
    status TEXT NOT NULL DEFAULT 'LOADING'
        CHECK (status IN ('LOADING','READY','TRANSPORTING','UNLOADING','RETURNING','COMPLETED','CANCELLED','ERROR')),
    started_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    finished_at TEXT
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_active_cycle_pallet ON pallet_cycles(pallet_id)
    WHERE status NOT IN ('COMPLETED','CANCELLED');

CREATE TABLE IF NOT EXISTS loading_records (
    loading_id TEXT PRIMARY KEY NOT NULL,
    cycle_id TEXT NOT NULL REFERENCES pallet_cycles(cycle_id),
    slot_number INTEGER NOT NULL CHECK (slot_number BETWEEN 1 AND 6),
    product_id TEXT NOT NULL REFERENCES products(product_id),
    status TEXT NOT NULL DEFAULT 'RESERVED'
        CHECK (status IN ('RESERVED','LOADED','UNLOADED','CANCELLED')),
    reserved_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    loaded_at TEXT,
    unloaded_at TEXT,
    CHECK (status NOT IN ('LOADED','UNLOADED') OR loaded_at IS NOT NULL),
    CHECK (status <> 'UNLOADED' OR unloaded_at IS NOT NULL)
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_occupied_slot ON loading_records(cycle_id, slot_number)
    WHERE status IN ('RESERVED','LOADED');
CREATE UNIQUE INDEX IF NOT EXISTS ux_product_active_load ON loading_records(product_id)
    WHERE status IN ('RESERVED','LOADED');
CREATE TRIGGER IF NOT EXISTS validate_loading_insert BEFORE INSERT ON loading_records
BEGIN
    SELECT CASE WHEN NEW.slot_number <> (SELECT qr_number FROM products WHERE product_id = NEW.product_id)
        THEN RAISE(ABORT, 'QR and pallet slot mismatch') END;
    SELECT CASE WHEN NEW.status IN ('RESERVED','LOADED') AND
        (SELECT status FROM pallet_cycles WHERE cycle_id = NEW.cycle_id) <> 'LOADING'
        THEN RAISE(ABORT, 'Pallet is not accepting loads') END;
END;
CREATE TRIGGER IF NOT EXISTS validate_loading_update BEFORE UPDATE ON loading_records
BEGIN
    SELECT CASE WHEN NEW.slot_number <> (SELECT qr_number FROM products WHERE product_id = NEW.product_id)
        THEN RAISE(ABORT, 'QR and pallet slot mismatch') END;
    SELECT CASE WHEN NEW.status IN ('RESERVED','LOADED') AND
        (SELECT status FROM pallet_cycles WHERE cycle_id = NEW.cycle_id) <> 'LOADING'
        THEN RAISE(ABORT, 'Pallet is not accepting loads') END;
END;

CREATE TABLE IF NOT EXISTS transport_jobs (
    job_id TEXT PRIMARY KEY NOT NULL,
    agv_id TEXT NOT NULL REFERENCES devices(device_id),
    job_type TEXT NOT NULL CHECK (job_type IN ('NORMAL_PALLET','REJECT_COLLECTION')),
    cycle_id TEXT REFERENCES pallet_cycles(cycle_id),
    status TEXT NOT NULL DEFAULT 'REQUESTED'
        CHECK (status IN ('REQUESTED','DEPARTED','ARRIVED','UNLOADED','RETURNING','COMPLETED','FAILED','CANCELLED')),
    requested_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    departed_at TEXT,
    arrived_at TEXT,
    unloaded_at TEXT,
    returning_at TEXT,
    completed_at TEXT,
    failure_reason TEXT,
    CHECK ((job_type = 'NORMAL_PALLET' AND cycle_id IS NOT NULL)
        OR (job_type = 'REJECT_COLLECTION' AND cycle_id IS NULL))
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_agv_active_job ON transport_jobs(agv_id)
    WHERE status NOT IN ('COMPLETED','FAILED','CANCELLED');

CREATE TABLE IF NOT EXISTS reject_records (
    reject_id TEXT PRIMARY KEY NOT NULL,
    product_id TEXT NOT NULL REFERENCES products(product_id),
    inspection_id TEXT NOT NULL REFERENCES inspections(inspection_id),
    collection_job_id TEXT REFERENCES transport_jobs(job_id),
    status TEXT NOT NULL DEFAULT 'PENDING' CHECK (status IN ('PENDING','EJECTED','COLLECTED','FAILED')),
    ejected_at TEXT,
    collected_at TEXT,
    UNIQUE (inspection_id)
);
CREATE TRIGGER IF NOT EXISTS validate_reject_insert BEFORE INSERT ON reject_records
BEGIN
    SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM inspections WHERE inspection_id = NEW.inspection_id
        AND product_id = NEW.product_id AND final_result = 'NG')
        THEN RAISE(ABORT, 'Reject must reference an NG inspection of the same product') END;
    SELECT CASE WHEN NEW.collection_job_id IS NOT NULL AND NOT EXISTS
        (SELECT 1 FROM transport_jobs WHERE job_id = NEW.collection_job_id AND job_type = 'REJECT_COLLECTION')
        THEN RAISE(ABORT, 'Reject collection job required') END;
END;
CREATE TRIGGER IF NOT EXISTS validate_reject_update BEFORE UPDATE ON reject_records
BEGIN
    SELECT CASE WHEN NOT EXISTS (SELECT 1 FROM inspections WHERE inspection_id = NEW.inspection_id
        AND product_id = NEW.product_id AND final_result = 'NG')
        THEN RAISE(ABORT, 'Reject must reference an NG inspection of the same product') END;
    SELECT CASE WHEN NEW.collection_job_id IS NOT NULL AND NOT EXISTS
        (SELECT 1 FROM transport_jobs WHERE job_id = NEW.collection_job_id AND job_type = 'REJECT_COLLECTION')
        THEN RAISE(ABORT, 'Reject collection job required') END;
END;

CREATE TABLE IF NOT EXISTS command_logs (
    command_id TEXT PRIMARY KEY NOT NULL,
    device_id TEXT NOT NULL REFERENCES devices(device_id),
    product_id TEXT REFERENCES products(product_id),
    command_type TEXT NOT NULL,
    payload_json TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(payload_json)),
    status TEXT NOT NULL DEFAULT 'SENT'
        CHECK (status IN ('SENT','RECEIVED','RUNNING','COMPLETED','FAILED','TIMED_OUT','CANCELLED')),
    requested_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    received_at TEXT,
    completed_at TEXT,
    timeout_ms INTEGER CHECK (timeout_ms > 0),
    failure_reason TEXT,
    requested_by TEXT REFERENCES users(user_id)
);

CREATE TABLE IF NOT EXISTS error_logs (
    error_id TEXT PRIMARY KEY NOT NULL,
    device_id TEXT REFERENCES devices(device_id),
    product_id TEXT REFERENCES products(product_id),
    command_id TEXT REFERENCES command_logs(command_id),
    error_code TEXT NOT NULL,
    severity TEXT NOT NULL DEFAULT 'ERROR' CHECK (severity IN ('INFO','WARNING','ERROR','CRITICAL')),
    description TEXT NOT NULL,
    occurred_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
    resolved_at TEXT,
    resolution TEXT,
    resolved_by TEXT REFERENCES users(user_id),
    restarted_at TEXT,
    restarted_by TEXT REFERENCES users(user_id)
);

CREATE INDEX IF NOT EXISTS ix_products_qr_created ON products(qr_number, created_at);
CREATE INDEX IF NOT EXISTS ix_inspections_product ON inspections(product_id, started_at);
CREATE INDEX IF NOT EXISTS ix_inspections_result_time ON inspections(final_result, started_at);
CREATE INDEX IF NOT EXISTS ix_inspections_rule ON inspections(rule_id);
CREATE INDEX IF NOT EXISTS ix_images_inspection ON inspection_images(inspection_id);
CREATE INDEX IF NOT EXISTS ix_defects_inspection_code ON defects(inspection_id, defect_code);
CREATE INDEX IF NOT EXISTS ix_loading_cycle ON loading_records(cycle_id);
CREATE INDEX IF NOT EXISTS ix_loading_product ON loading_records(product_id);
CREATE INDEX IF NOT EXISTS ix_transport_cycle ON transport_jobs(cycle_id);
CREATE INDEX IF NOT EXISTS ix_reject_job ON reject_records(collection_job_id);
CREATE INDEX IF NOT EXISTS ix_commands_device_time ON command_logs(device_id, requested_at);
CREATE INDEX IF NOT EXISTS ix_errors_device_time ON error_logs(device_id, occurred_at);

PRAGMA user_version = 1;
COMMIT;
