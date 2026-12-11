-- District 50 — Migration 005: Durable Resident Daily Quota Reset Day
-- Forward-only idempotent migration (ADR-002)
-- Persists the last real-UTC quota day (YYYY-MM-DD) when CP/directives rolled over so
-- multi-day playtests never miss a daily refill after silo restarts or grain deactivation.

ALTER TABLE residents
    ADD COLUMN IF NOT EXISTS last_quota_reset_day TEXT;
