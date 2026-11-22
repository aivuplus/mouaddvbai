-- MouadDVB license server (Cloudflare D1 / SQLite)
CREATE TABLE IF NOT EXISTS machines (
  machine_id   TEXT PRIMARY KEY,          -- SHA-256 of the PC's identifiers, never the raw values
  first_seen   INTEGER NOT NULL,          -- Unix seconds, server clock
  trial_start  INTEGER NOT NULL,
  trial_days   INTEGER NOT NULL,
  last_seen    INTEGER NOT NULL,
  app_version  TEXT NOT NULL DEFAULT '',
  blocked      INTEGER NOT NULL DEFAULT 0,
  note         TEXT NOT NULL DEFAULT ''
);
CREATE TABLE IF NOT EXISTS licenses (
  license_key  TEXT PRIMARY KEY,          -- MDVB-XXXXX-XXXXX-XXXXX-XXXXX
  days         INTEGER NOT NULL,          -- 0 = no end date
  created      INTEGER NOT NULL,
  activated_at INTEGER,
  expires_at   INTEGER,                   -- set at activation
  machine_id   TEXT,                      -- bound PC
  revoked      INTEGER NOT NULL DEFAULT 0,
  note         TEXT NOT NULL DEFAULT ''
);
CREATE INDEX IF NOT EXISTS licenses_machine ON licenses(machine_id);
CREATE TABLE IF NOT EXISTS device_requests (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  license_key  TEXT NOT NULL,
  old_machine  TEXT,
  new_machine  TEXT NOT NULL,
  created      INTEGER NOT NULL,
  status       TEXT NOT NULL DEFAULT 'pending'   -- pending, approved, denied
);
CREATE UNIQUE INDEX IF NOT EXISTS device_requests_open ON device_requests(license_key, new_machine, status);
