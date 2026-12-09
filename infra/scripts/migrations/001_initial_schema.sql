-- District 50 — Canonical v1.1 PostgreSQL + pgvector 0.8.7 Schema
-- Forward-only idempotent migration (ADR-002)

CREATE EXTENSION IF NOT EXISTS vector;

-- 1. Authenticated human users (identity & subscription standing)
CREATE TABLE IF NOT EXISTS users (
    user_id TEXT PRIMARY KEY,
    auth_provider TEXT NOT NULL,
    email TEXT UNIQUE,
    subscription_tier TEXT NOT NULL DEFAULT 'FREE', -- FREE | CITIZEN | GUILD_OWNER
    notification_channel TEXT NOT NULL DEFAULT 'EMAIL',
    is_banned BOOLEAN NOT NULL DEFAULT FALSE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 2. Core shard registry (supports public shards & Private Guild Shards)
CREATE TABLE IF NOT EXISTS neighborhoods (
    shard_id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    visibility TEXT NOT NULL DEFAULT 'PUBLIC',      -- PUBLIC | PRIVATE_GUILD
    grid_width INT NOT NULL DEFAULT 100,
    grid_height INT NOT NULL DEFAULT 100,
    max_seats INT NOT NULL DEFAULT 50,
    current_tick BIGINT NOT NULL DEFAULT 0,
    embedding_model_version TEXT NOT NULL DEFAULT 'nomic-embed-text-v1.5-int8',
    config_jsonb JSONB NOT NULL DEFAULT '{}'::jsonb,
    status TEXT NOT NULL DEFAULT 'ACTIVE',
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 3. Resident personas & private/public embedding vectors
-- Plot ownership lives strictly on `plots.owner_resident_id` (single source of truth).
CREATE TABLE IF NOT EXISTS residents (
    resident_id TEXT PRIMARY KEY,
    user_id TEXT NOT NULL REFERENCES users(user_id),
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    display_name TEXT NOT NULL,
    specialty TEXT NOT NULL,                        -- TIMBERCRAFT | MASONRY | LANDSCAPING | ACOUSTICS_VENUES | URBAN_LOGISTICS
    aesthetic_tag TEXT NOT NULL,
    civic_energy INT NOT NULL DEFAULT 10 CHECK (civic_energy >= 0 AND civic_energy <= 10),
    directives_used_today INT NOT NULL DEFAULT 0 CHECK (directives_used_today >= 0 AND directives_used_today <= 3),
    last_human_checkin_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    status TEXT NOT NULL DEFAULT 'ACTIVE',          -- ACTIVE | VACATION_MODE | ARCHIVED
    private_match_vec halfvec(768),                 -- SERVER-ONLY: never serialized to DTOs, prompts, or telemetry
    taste_vec halfvec(768),
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    UNIQUE (user_id, shard_id)
);

-- 4. Per-resident material balances with atomic escrow accounting (NFR-04)
CREATE TABLE IF NOT EXISTS resident_inventories (
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    resource_type TEXT NOT NULL,                    -- TIMBER | STONE | FLORA | ACOUSTICS | TRANSIT_KIT
    available_qty INT NOT NULL DEFAULT 0 CHECK (available_qty >= 0),
    escrowed_qty INT NOT NULL DEFAULT 0 CHECK (escrowed_qty >= 0),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (resident_id, resource_type),
    CHECK (available_qty + escrowed_qty <= 100)
);

-- 5. Ratified emergent zoning covenants
CREATE TABLE IF NOT EXISTS zoning_covenants (
    covenant_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    district_name TEXT NOT NULL,
    plot_ids INT[] NOT NULL,
    rules_jsonb JSONB NOT NULL,
    status TEXT NOT NULL DEFAULT 'ACTIVE',          -- ACTIVE | SUPERSEDED | DISSOLVED
    ratified_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 6. Authoritative plot ledger (1..50 per shard)
CREATE TABLE IF NOT EXISTS plots (
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    plot_id INT NOT NULL CHECK (plot_id >= 1 AND plot_id <= 50),
    owner_resident_id TEXT REFERENCES residents(resident_id),
    x INT NOT NULL,
    y INT NOT NULL,
    width INT NOT NULL DEFAULT 7,
    height INT NOT NULL DEFAULT 7,
    blueprint_id TEXT,
    aesthetic_tag TEXT,
    tier INT NOT NULL DEFAULT 0,
    build_progress DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    aesthetic_score INT NOT NULL DEFAULT 0,
    grandfathered_covenant_id UUID REFERENCES zoning_covenants(covenant_id),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (shard_id, plot_id)
);

CREATE UNIQUE INDEX IF NOT EXISTS idx_plots_one_per_resident
    ON plots (shard_id, owner_resident_id)
    WHERE owner_resident_id IS NOT NULL;

-- 7. Shared road segments & upgrades
CREATE TABLE IF NOT EXISTS shard_roads (
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    road_segment_id TEXT NOT NULL,
    blueprint_id TEXT NOT NULL DEFAULT 'ROAD_T0_DIRT',
    tier INT NOT NULL DEFAULT 0,
    build_progress DOUBLE PRECISION NOT NULL DEFAULT 1.0,
    bordering_plot_ids INT[] NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (shard_id, road_segment_id)
);

-- 8. Communal landmark zones (LM-1..LM-8 per shard)
CREATE TABLE IF NOT EXISTS landmarks (
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    landmark_zone_id TEXT NOT NULL,                 -- LM-1..LM-8
    x INT NOT NULL,
    y INT NOT NULL,
    blueprint_id TEXT,
    status TEXT NOT NULL DEFAULT 'VACANT',          -- LOCKED | VACANT | BUILDING | COMPLETED
    build_progress DOUBLE PRECISION NOT NULL DEFAULT 0.0,
    completed_at TIMESTAMPTZ,
    PRIMARY KEY (shard_id, landmark_zone_id)
);

-- 9. 3 to 5 co-owning residents per landmark (gates Stage 2 human chat)
CREATE TABLE IF NOT EXISTS landmark_co_owners (
    shard_id TEXT NOT NULL,
    landmark_zone_id TEXT NOT NULL,
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    role TEXT NOT NULL DEFAULT 'CO_OWNER',          -- CO_OWNER | EMERITUS
    ratified_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (shard_id, landmark_zone_id, resident_id),
    FOREIGN KEY (shard_id, landmark_zone_id) REFERENCES landmarks(shard_id, landmark_zone_id)
);

-- 10. Stage 2 human-only landmark chat rooms (FR-09)
CREATE TABLE IF NOT EXISTS landmark_chat_messages (
    message_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL,
    landmark_zone_id TEXT NOT NULL,
    sender_user_id TEXT NOT NULL REFERENCES users(user_id),
    body TEXT NOT NULL,
    is_moderated BOOLEAN NOT NULL DEFAULT FALSE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    FOREIGN KEY (shard_id, landmark_zone_id) REFERENCES landmarks(shard_id, landmark_zone_id)
);

CREATE INDEX IF NOT EXISTS idx_landmark_chat_recent
    ON landmark_chat_messages (shard_id, landmark_zone_id, created_at DESC);

-- 11. Multi-agent negotiations & civic proposals (FR-06)
CREATE TABLE IF NOT EXISTS proposals (
    proposal_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    initiator_id TEXT NOT NULL REFERENCES residents(resident_id),
    proposal_type TEXT NOT NULL,                    -- TRADE | ROAD_UPGRADE | LANDMARK | ZONING | PLOT_SWAP
    payload_jsonb JSONB NOT NULL,
    status TEXT NOT NULL,                           -- DRAFT | PROPOSED | COUNTERED | RATIFIED | REJECTED | EXPIRED
    expires_at_tick BIGINT NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_proposals_active
    ON proposals (shard_id, status, expires_at);

-- 12. Normalized proposal participants & escrow tracking
CREATE TABLE IF NOT EXISTS proposal_participants (
    proposal_id UUID NOT NULL REFERENCES proposals(proposal_id) ON DELETE CASCADE,
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    response_status TEXT NOT NULL DEFAULT 'PENDING', -- PENDING | ACCEPTED | COUNTERED | REJECTED | ABSTAINED
    escrow_jsonb JSONB NOT NULL DEFAULT '{}'::jsonb,
    responded_at TIMESTAMPTZ,
    PRIMARY KEY (proposal_id, resident_id)
);

CREATE INDEX IF NOT EXISTS idx_proposal_participants_resident
    ON proposal_participants (resident_id, response_status);

-- 13. Human standing orders & daily steering directives (FR-07)
CREATE TABLE IF NOT EXISTS human_directives (
    directive_id UUID PRIMARY KEY,
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    directive_kind TEXT NOT NULL,                   -- STANDING_ORDER | DAILY_STEERING
    sanitized_text TEXT NOT NULL,
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_human_directives_active
    ON human_directives (resident_id, created_at DESC)
    WHERE is_active = TRUE;

-- 14. High-stakes decisions queued for human ratification (FR-07)
CREATE TABLE IF NOT EXISTS human_escalations (
    escalation_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    proposal_id UUID REFERENCES proposals(proposal_id),
    card_type TEXT NOT NULL,                        -- LANDMARK_RATIFY | ZONING_VOTE | PLOT_SWAP | HIGH_VALUE_TRADE
    summary_jsonb JSONB NOT NULL,
    status TEXT NOT NULL DEFAULT 'PENDING',         -- PENDING | APPROVED | REJECTED | COUNTERED | EXPIRED
    resolution_jsonb JSONB,
    expires_at TIMESTAMPTZ NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    resolved_at TIMESTAMPTZ
);

CREATE INDEX IF NOT EXISTS idx_human_escalations_pending
    ON human_escalations (resident_id, status, expires_at);

-- 15. Durable agent memory store (recency index for grain hydration + HNSW for cold analytics)
CREATE TABLE IF NOT EXISTS agent_memories (
    memory_id UUID PRIMARY KEY,
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    event_type TEXT NOT NULL,
    summary_text TEXT NOT NULL,
    importance_score REAL NOT NULL,
    embedding halfvec(768) NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_agent_memories_hydrate
    ON agent_memories (resident_id, created_at DESC);

CREATE INDEX IF NOT EXISTS idx_agent_memories_hnsw
    ON agent_memories USING hnsw (embedding halfvec_cosine_ops)
    WITH (m = 16, ef_construction = 64);

-- 16. Immutable delta log for 30-second aerial timelapses (FR-08) & audit
CREATE TABLE IF NOT EXISTS world_events_log (
    event_seq BIGSERIAL PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    tick_number BIGINT NOT NULL,
    event_type TEXT NOT NULL,
    actor_id TEXT,
    delta_jsonb JSONB NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_world_events_timelapse
    ON world_events_log (shard_id, created_at DESC);

CREATE INDEX IF NOT EXISTS idx_world_events_replay
    ON world_events_log (shard_id, event_seq ASC);

-- 17. Archived plots from Day-21 / Day-30 reclamation (FR-11)
CREATE TABLE IF NOT EXISTS neighborhood_museum_archives (
    archive_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    plot_id INT NOT NULL,
    former_resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    former_user_id TEXT NOT NULL REFERENCES users(user_id),
    snapshot_jsonb JSONB NOT NULL,
    archived_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- 18. Spectator waitlist queue with FIFO ordering & 48h invite expiry (FR-01, FR-11)
CREATE TABLE IF NOT EXISTS waitlist_entries (
    entry_id UUID PRIMARY KEY,
    user_id TEXT UNIQUE NOT NULL REFERENCES users(user_id),
    priority_tier INT NOT NULL DEFAULT 0,           -- 1 = Returning Paid Citizen Subscriber, 0 = Standard
    invited_shard_id TEXT REFERENCES neighborhoods(shard_id),
    status TEXT NOT NULL DEFAULT 'QUEUED',          -- QUEUED | INVITED | CLAIMED | EXPIRED
    invited_at TIMESTAMPTZ,
    invite_expires_at TIMESTAMPTZ,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_waitlist_fifo
    ON waitlist_entries (status, priority_tier DESC, created_at ASC);
