-- District 50 — Migration 003: Durable User Notifications & Stage 2 Chat Moderation (P0)
-- Forward-only idempotent migration (ADR-002)

CREATE TABLE IF NOT EXISTS user_notifications (
    notification_id UUID PRIMARY KEY,
    user_id TEXT NOT NULL,
    shard_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    title TEXT NOT NULL,
    body TEXT NOT NULL,
    is_read BOOLEAN NOT NULL DEFAULT FALSE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_user_notifications_user_recent
    ON user_notifications (user_id, created_at DESC);

CREATE TABLE IF NOT EXISTS chat_moderation_reports (
    report_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL,
    landmark_zone_id TEXT NOT NULL,
    message_id UUID NOT NULL,
    reporter_user_id TEXT NOT NULL,
    target_user_id TEXT NOT NULL,
    reason TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_chat_moderation_reports_recent
    ON chat_moderation_reports (shard_id, created_at DESC);

CREATE TABLE IF NOT EXISTS user_mutes (
    user_id TEXT NOT NULL,
    target_user_id TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (user_id, target_user_id)
);
