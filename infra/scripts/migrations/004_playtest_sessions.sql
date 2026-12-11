-- District 50 — Migration 004: Playtest Session Heartbeats (Wave 1–3 Check-in Telemetry)
-- Forward-only idempotent migration (ADR-002)

CREATE TABLE IF NOT EXISTS playtest_sessions (
    session_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL,
    wave_id TEXT NOT NULL,
    resident_id TEXT NOT NULL,
    user_id TEXT NOT NULL,
    started_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_heartbeat_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    heartbeat_count INT NOT NULL DEFAULT 1
);

CREATE INDEX IF NOT EXISTS idx_playtest_sessions_wave_resident
    ON playtest_sessions (wave_id, resident_id, started_at DESC);
