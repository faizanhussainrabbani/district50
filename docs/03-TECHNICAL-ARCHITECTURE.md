# Technical Architecture & Brain-First Engineering Blueprint — District 50

**Document ID:** `DOC-03-ARCH`  
**Status:** v1.1 Baseline  
**Related Docs:** [MASTER_SPEC.md](./MASTER_SPEC.md) | [02-SRS.md](./02-SRS.md) | [06-GAME-RULES-AND-ECONOMY.md](./06-GAME-RULES-AND-ECONOMY.md)

---

## 3.1 Core Technology Stack (2026 Production Baseline)

* **Application Runtime:** `.NET 10` (LTS, supported through November 2028) — C# 14.
* **Stateful Game Engine & Actor Framework:** `Microsoft.Orleans.Server` (`v10.4.2`, MIT License) hosting all virtual actors, streams, cluster membership, and single-threaded grain isolation.
* **Primary Database & Persistent Vector Store:** `PostgreSQL` + `pgvector` (`v0.8.7` using `halfvec(768)` + HNSW indexing for durable memory storage and analytics).
* **Hot-Path Vector Search:** In-RAM SIMD cosine similarity (`System.Numerics.Tensors.TensorPrimitives.CosineSimilarity` on `float32` spans):
  * Per-resident episodic cache inside `IResidentAgentGrain`: 50 agents × 500 memories × 768 dims × 4 bytes (`float32`) ≈ `76.8 MB` RAM per shard, sub-millisecond retrieval with zero network roundtrips.
  * Shard-level neighbor profile index inside `INeighborhoodGrain`: 50 residents × 2 profile vectors (`taste_vec`, `private_match_vec`) ≈ `300 KB` RAM per shard for instant neighbor compatibility lookups (`FR-04`).
* **Self-Hosted Generative Inference Engine:**
  * **Production / Linux CUDA:** `vLLM` (official Gemma 4 unified container `vllm/vllm-openai:gemma4-unified` or `latest`) or `SGLang` over private VPC/WireGuard with automatic prefix caching, bounded context (`--max-model-len 16384`), text-only modality mode (`--limit-mm-per-prompt`), and guided JSON decoding.
  * **Local macOS (Apple Silicon) Dev Profile:** Native Metal OpenAI-compatible server (`llama-server` with JSON-schema GBNF grammar or `mlx-lm`) serving `Gemma 4 E2B` on `http://localhost:8000/v1`, keeping the `District50.AI` client 100% identical across macOS dev and Linux GPU prod.
* **Self-Hosted Generative Model:** **Gemma 4 E2B (4-bit QAT)** for ultra-low-latency iteration/dev or **Gemma 4 12B (FP8/AWQ)** for richer civic drama on a single 24 GB GPU. **Thinking/reasoning traces (`<|think|>`) are explicitly disabled** on routine action turns to guarantee `NFR-02` latency and clean guided JSON decoding.
* **Self-Hosted Embedding Model (Locked In):** **`nomic-embed-text-v1.5`** (quantized INT8 ONNX, native `768` dimensions, `137M` params) executed in-process via `Microsoft.ML.OnnxRuntime` on CPU (~5–15 ms/embed, reserving 100% of GPU VRAM for generative decoding and KV prefix cache). All embed calls strictly apply `search_document:` (indexing) and `search_query:` (retrieval) prefixes.
* **Real-Time Transport & Spectator Delivery:**
  * Authenticated residents & Stage 2 chats: ASP.NET Core **SignalR** (WebSockets + MessagePack binary protocol) integrated with Orleans Streams.
  * Public read-only spectators (`FR-10`): Throttled read snapshots served via **CDN-cached HTTP polling/SSE** (every 2–5 seconds via Cloudflare CDN) so viral traffic never exhausts Silo sockets or degrades the player fast path (`NFR-01`).
* **Phase 4 Aerial Frontend (Decoupled):** Thin browser-first 2.5D isometric client (**`TypeScript + PixiJS`** recommended over Godot 4 Web to avoid WASM/`SharedArrayBuffer` mobile Safari friction and integrate natively with `@microsoft/signalr` + DOM UI overlays).

---

## 3.2 Dual-Loop Brain Architecture (< 50 ms Fast Path vs. Async AI Path)

```text
             [ 50 Residents: SignalR (MessagePack) ]     [ N Spectators: CDN-Cached Snapshots ]
                              │                                           │
                              ▼                                           ▼
┌───────────────────────────────────────────────────────────────────────────────────────────────┐
│  ASP.NET Core + Microsoft Orleans 10.4 Silo (Single-Process Brain)                            │
│                                                                                               │
│  ═══ SYNCHRONOUS FAST PATH (P50 < 15 ms, P95 < 50 ms) ═════════════════════════════════════   │
│   • INeighborhoodGrain("district-01")      -> 100x100 Grid, Clock, Profile Vecs, Snapshots    │
│   • IPlotGrain("district-01:plot-14")      -> Ownership, Build Progress, Aesthetic Score      │
│   • ILandmarkGrain("district-01:LM-1")     -> Co-Owners (3-5), Pooled Build, Stage 2 Chat     │
│   • IResidentAgentGrain("res-42")          -> Inventory/Escrow, CP, Directives, In-RAM Vecs   │
│   • IProposalGrain(Guid)                   -> Atomic Multi-Agent FSM + Escrow Orchestrator    │
│   • IWaitlistGrain("district-01")          -> Atomic 50-Seat Overflow + FIFO Invite Cascade   │
│                                                                                               │
│  ─── Non-Blocking Fire-and-Forget Enqueue (Returns < 2 ms; Grain Never Awaits LLM) ────────   │
│                                                                                               │
│  ═══ ASYNC DELIBERATION PATH (P50 200-800 ms, P95 < 1,500 ms) ═════════════════════════════   │
│   • [StatelessWorker(8)] IInferencePoolGrain                                                  │
│       ├─ CPU ONNX Embedder (nomic-embed-text-v1.5 -> 768-dim -> In-RAM + Async Postgres)      │
│       └─ Bounded Priority Queue -> OpenAI-Compatible Endpoint (vLLM Prod / llama-server Mac)  │
│            └─ Gemma 4 (Thinking Off) + Strict Guided JSON -> ApplyDeliberationResultAsync()   │
└───────────────────────────────────────────────────────────────────────────────────────────────┘
                  │                                                       │
     [ Synchronous Write-Through ]                           [ Async Write-Behind ]
     (Claims, Builds, Escrow, Chat, Ratifications)           (Memories, Ticks, Telemetry)
                  └───────────────────────────┬───────────────────────────┘
                                              ▼
                                [ PostgreSQL + pgvector 0.8.7 ]
```

### Non-Blocking Orleans Execution Invariant (Critical for `NFR-01`)
Orleans grains are single-threaded and non-reentrant by default. To guarantee `IResidentAgentGrain` **never** blocks player reads or steering updates during a 200–1,500 ms GPU inference:
1. When deliberation triggers, `IResidentAgentGrain` transitions status to `Deliberating`, records a monotonically increasing `StateVersion`, and calls `IInferencePoolGrain.EnqueueDeliberationAsync(request)` — which enqueues into a bounded channel and **returns immediately (`< 2 ms`)**. The grain turn finishes immediately.
2. Pure read methods (`GetSnapshotAsync`, `GetPendingEscalationsAsync`) are marked `[ReadOnly]` / `[AlwaysInterleave]`.
3. When `IInferencePoolGrain` finishes decoding, it invokes `IResidentAgentGrain.ApplyDeliberationResultAsync(requestId, expectedStateVersion, decision)`. The grain validates the version/invariants deterministically via `District50.Domain`, applies mutations, and clears `Deliberating`.
4. **Timeout / Outage Watchdog:** If a deliberation does not return within `15 seconds` (e.g., `vLLM` restart), the grain resets status to `Idle`, logs a telemetry fault, refunds reserved CP, and falls back to deterministic `IDLE_SCOUT` without locking the resident.

### Two-Tier Persistence Strategy (Satisfying Both `NFR-01` and `NFR-05`)
To eliminate the crash-loss hazard of pure write-behind while keeping fast-path latency low:
* **Tier 1 — Synchronous Write-Through (`< 10 ms` local/VPC Postgres commit):** Plot claims/swaps/reclamations, inventory transfers/escrows, completed builds, ratified proposals/zoning covenants, human escalations, and Stage 2 chat messages write directly to the relational tables in Section 3.5 before returning success.
* **Tier 2 — Asynchronous Write-Behind:** Episodic memory embeddings (`agent_memories`), intermediate 15-minute construction ticks, and telemetry batch-flush asynchronously.
* **No Dual-Write Binary Blobs:** Domain grains persist directly through strongly typed relational repositories (`Npgsql` / Dapper) to the schema in Section 3.5. Orleans ADO.NET tables are used **only** for Cluster Membership and the shard tick Reminder.

---

## 3.3 Microsoft Orleans Grain Topology & Concurrency Hierarchy

All shard-scoped keys standardize on `shardId` format `"district-01"`. To prevent non-reentrant circular deadlocks, grain-to-grain calls follow a strict **acyclic hierarchy**:

```text
API / SignalR Hub / Shard Tick
   ├──> IWaitlistGrain ──> INeighborhoodGrain ──> IPlotGrain
   ├──> IResidentAgentGrain ──> IProposalGrain (one-way / escrow commands)
   └──> IProposalGrain ──> IResidentAgentGrain (Reserve/Commit/Refund only)
                       ──> IPlotGrain / ILandmarkGrain / INeighborhoodGrain
```

1. **`INeighborhoodGrain` (Key: `string shardId`, e.g., `"district-01"`):**
   * Owns the authoritative 100×100 tile grid, road segment tiers, active zoning covenants, the 50-seat roster, the shard-level 50-resident profile vector index (`taste_vec`, `private_match_vec`), and the cached read-only `MapSnapshot` for Spectator fan-out (`< 5 ms`).
   * Owns the **single Orleans Reminder per shard** (`15 min` live tick) calling `AdvanceTickAsync(tickNumber)` through an injected `ISimulationClock`. In `District50.HeadlessSim`, ticks are stepped directly in a tight loop without waiting on wall-clock reminders (`FR-12`).
2. **`IPlotGrain` (Key: `string "{shardId}:{plotNumber}"`, e.g., `"district-01:14"`):**
   * Owns residential plot ownership, active blueprint, structure tier, build progress, grandfathered covenant status, and deterministic `aesthetic_score`.
3. **`ILandmarkGrain` (Key: `string "{shardId}:{landmarkZoneId}"`, e.g., `"district-01:LM-1"`):**
   * Owns communal landmark zone (`LM-1..LM-8`), co-owner roster (3–5 residents), pooled construction progress, and **Stage 2 Human-Only Chat (`FR-09`)** authorization and message persistence. Enforces that AI agents can never invoke `PostHumanChatMessageAsync`.
4. **`IResidentAgentGrain` (Key: `string residentId`):**
   * Owns persona metadata, Craft Specialty, `available`/`escrowed` resource ledger, Civic Energy balance, active human directives (`<= 3/24h`), pending human decision cards, and the rolling hot cache of the resident's last 500 `float32` memory vectors.
   * Implements explicit **`ReserveResourcesAsync(proposalId, bundle)`**, **`CommitEscrowAsync(proposalId)`**, and **`RefundEscrowAsync(proposalId)`** for atomic multi-agent trades without distributed locks (`NFR-04`).
5. **`IProposalGrain` (Key: `Guid proposalId`):**
   * Orchestrates `PROPOSE_TRADE`, `PROPOSE_ROAD_UPGRADE`, `PITCH_LANDMARK`, `PROPOSE_ZONING`, and `PROPOSE_PLOT_SWAP` through the FSM (`Draft -> Proposed -> Countered -> Ratified / Rejected / Expired`). Escrows participant resources on initiation/acceptance, commits atomically on ratification, and guarantees escrow refund on rejection or virtual-tick TTL expiration.
6. **`IWaitlistGrain` (Key: `string shardId`):**
   * Enforces the atomic 50-seat cap (`FR-01`), FIFO waitlist enqueueing for user #51+, automated invite dispatch on Day-21/Day-30 reclamation (`FR-11`), and 48-hour invite expiration cascade.
7. **`IInferencePoolGrain` (`[StatelessWorker(maxLocalWorkers: 8)]`):**
   * Acts as the bounded priority queue and rate-limiting shock absorber to the local inference endpoint.
   * Runs `nomic-embed-text-v1.5` (CPU ONNX) for embedding generation and builds **Prefix-Cache-Friendly Prompts** (immutable world rules + canonical blueprint catalog first; agent state, top-5 memories, active proposals, and `<user_directive>` data blocks last) targeting `> 75%` KV cache hit rate (stretch target `> 80%`).

---

## 3.4 Constrained Action Grammar & Inference Prompt Contracts

> **Critical Implementation Note for vLLM + Gemma 4:** Constrained decoding (`response_format` JSON Schema) enforces structural validity at the token sampler layer, **but the model does not see JSON Schema `description` fields**. All semantic definitions, canonical blueprint IDs, coordinate bounds, specialty rules, and prompt-injection delimiters **must be explicitly stated in the cached static system prompt**, and Gemma 4 thinking mode must be disabled on action turns.

### A. Strict Agent Decision Envelope (Discriminated `oneOf` JSON Schema)

Using a `oneOf` discriminated union with `"additionalProperties": false` on every branch prevents hallucinated keys and invalid cross-action field combinations:

```json
{
  "type": "object",
  "additionalProperties": false,
  "required": ["intent_summary", "public_thought", "action"],
  "properties": {
    "intent_summary": { "type": "string", "maxLength": 140 },
    "public_thought": { "type": "string", "maxLength": 120 },
    "action": {
      "oneOf": [
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "target_plot_id", "blueprint_id"],
          "properties": {
            "action_type": { "const": "START_BUILD" },
            "target_plot_id": { "type": "integer", "minimum": 1, "maximum": 50 },
            "blueprint_id": { "type": "string", "minLength": 1, "maxLength": 64 }
          }
        },
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "target_resident_id", "offer_resource", "offer_qty", "request_resource", "request_qty"],
          "properties": {
            "action_type": { "const": "PROPOSE_TRADE" },
            "target_resident_id": { "type": "string", "minLength": 1, "maxLength": 64 },
            "offer_resource": { "type": "string", "enum": ["TIMBER", "STONE", "FLORA", "ACOUSTICS", "TRANSIT_KIT"] },
            "offer_qty": { "type": "integer", "minimum": 1, "maximum": 100 },
            "request_resource": { "type": "string", "enum": ["TIMBER", "STONE", "FLORA", "ACOUSTICS", "TRANSIT_KIT"] },
            "request_qty": { "type": "integer", "minimum": 1, "maximum": 100 }
          }
        },
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "road_segment_id", "blueprint_id", "target_resident_ids"],
          "properties": {
            "action_type": { "const": "PROPOSE_ROAD_UPGRADE" },
            "road_segment_id": { "type": "string", "minLength": 1, "maxLength": 32 },
            "blueprint_id": { "type": "string", "enum": ["ROAD_T1_COBBLESTONE", "ROAD_T2_GARDEN_WALK", "ROAD_T2_NIGHT_PROMENADE"] },
            "target_resident_ids": { "type": "array", "items": { "type": "string" }, "minItems": 1, "maxItems": 3 }
          }
        },
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "landmark_zone_id", "blueprint_id", "target_resident_ids", "pitch_summary"],
          "properties": {
            "action_type": { "const": "PITCH_LANDMARK" },
            "landmark_zone_id": { "type": "string", "enum": ["LM-1", "LM-2", "LM-3", "LM-4", "LM-5", "LM-6", "LM-7", "LM-8"] },
            "blueprint_id": { "type": "string", "minLength": 1, "maxLength": 64 },
            "target_resident_ids": { "type": "array", "items": { "type": "string" }, "minItems": 2, "maxItems": 4 },
            "pitch_summary": { "type": "string", "maxLength": 180 }
          }
        },
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "target_resident_id", "target_plot_id", "reason"],
          "properties": {
            "action_type": { "const": "PROPOSE_PLOT_SWAP" },
            "target_resident_id": { "type": "string", "minLength": 1, "maxLength": 64 },
            "target_plot_id": { "type": "integer", "minimum": 1, "maximum": 50 },
            "reason": { "type": "string", "maxLength": 140 }
          }
        },
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "district_name", "plot_ids", "allowed_aesthetics", "max_noise_level", "min_green_ratio", "night_promenade_allowed"],
          "properties": {
            "action_type": { "const": "PROPOSE_ZONING" },
            "district_name": { "type": "string", "minLength": 2, "maxLength": 48 },
            "plot_ids": { "type": "array", "items": { "type": "integer", "minimum": 1, "maximum": 50 }, "minItems": 4, "maxItems": 15 },
            "allowed_aesthetics": {
              "type": ["array", "null"],
              "items": { "type": "string", "enum": ["MINIMALIST_TIMBER", "GARDEN_COTTAGE", "NEO_BRUTALIST", "RETRO_NEON"] }
            },
            "max_noise_level": { "type": "integer", "minimum": 1, "maximum": 10 },
            "min_green_ratio": { "type": "number", "minimum": 0.0, "maximum": 0.8 },
            "night_promenade_allowed": { "type": "boolean" }
          }
        },
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "proposal_id", "decision", "counter_offer_resource", "counter_offer_qty", "counter_request_resource", "counter_request_qty", "escalate_to_human"],
          "properties": {
            "action_type": { "const": "RESPOND_PROPOSAL" },
            "proposal_id": { "type": "string", "minLength": 36, "maxLength": 36 },
            "decision": { "type": "string", "enum": ["ACCEPT", "COUNTER", "REJECT"] },
            "counter_offer_resource": { "type": ["string", "null"], "enum": ["TIMBER", "STONE", "FLORA", "ACOUSTICS", "TRANSIT_KIT", null] },
            "counter_offer_qty": { "type": ["integer", "null"], "minimum": 1, "maximum": 100 },
            "counter_request_resource": { "type": ["string", "null"], "enum": ["TIMBER", "STONE", "FLORA", "ACOUSTICS", "TRANSIT_KIT", null] },
            "counter_request_qty": { "type": ["integer", "null"], "minimum": 1, "maximum": 100 },
            "escalate_to_human": { "type": "boolean" }
          }
        },
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "proposal_id", "vote_choice", "amendment_note"],
          "properties": {
            "action_type": { "const": "CAST_VOTE" },
            "proposal_id": { "type": "string", "minLength": 36, "maxLength": 36 },
            "vote_choice": { "type": "string", "enum": ["APPROVE", "COUNTER_AMEND", "VETO"] },
            "amendment_note": { "type": ["string", "null"], "maxLength": 140 }
          }
        },
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["action_type", "scout_focus"],
          "properties": {
            "action_type": { "const": "IDLE_SCOUT" },
            "scout_focus": { "type": "string", "enum": ["NEIGHBORS", "LANDMARKS", "STREETS", "RESOURCES"] }
          }
        }
      ]
    }
  }
}
```

### B. Secondary Output Schema — Overnight Recap (`FR-05`)

```json
{
  "type": "object",
  "additionalProperties": false,
  "required": ["headline", "highlights", "suggested_human_focus"],
  "properties": {
    "headline": { "type": "string", "maxLength": 100 },
    "highlights": {
      "type": "array",
      "minItems": 1,
      "maxItems": 4,
      "items": { "type": "string", "maxLength": 140 }
    },
    "suggested_human_focus": { "type": "string", "maxLength": 160 }
  }
}
```

### C. Deterministic Validation Gate & Prompt Safety (`NFR-06`)
1. Every user steering directive is stripped of control tokens, length-capped (`<= 280 chars`), and enclosed in `<user_directive id="...">...</user_directive>` data tags inside the user turn (never concatenated into the system prompt).
2. `public_thought` and `pitch_summary` pass a lightweight deterministic profanity/safety filter before broadcast to public spectators (`FR-10`).
3. `District50.Domain` validates every field against authoritative invariants (plot ownership, resource availability, specialty diversity, covenant compliance, non-self trade). Invalid actions trigger at most 1 guided retry; a second rejection burns `1 CP` and falls back to `IDLE_SCOUT`.

---

## 3.5 PostgreSQL + `pgvector` Data Model (Durable Layer)

```sql
CREATE EXTENSION IF NOT EXISTS vector;

-- Authenticated human users (identity & subscription standing)
CREATE TABLE users (
    user_id TEXT PRIMARY KEY,
    auth_provider TEXT NOT NULL,
    email TEXT UNIQUE,
    subscription_tier TEXT NOT NULL DEFAULT 'FREE', -- FREE | CITIZEN | GUILD_OWNER
    notification_channel TEXT NOT NULL DEFAULT 'EMAIL',
    is_banned BOOLEAN NOT NULL DEFAULT FALSE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Core shard registry (supports public shards & Private Guild Shards)
CREATE TABLE neighborhoods (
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

-- Resident personas & private/public embedding vectors
-- NOTE: plot ownership lives strictly on `plots.owner_resident_id` (single source of truth)
CREATE TABLE residents (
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
    UNIQUE (user_id, shard_id)                      -- Allows same human in Neighborhood #1 + Private Guild Shards
);

-- Per-resident material balances with atomic escrow accounting (NFR-04)
CREATE TABLE resident_inventories (
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    resource_type TEXT NOT NULL,                    -- TIMBER | STONE | FLORA | ACOUSTICS | TRANSIT_KIT
    available_qty INT NOT NULL DEFAULT 0 CHECK (available_qty >= 0),
    escrowed_qty INT NOT NULL DEFAULT 0 CHECK (escrowed_qty >= 0),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (resident_id, resource_type),
    CHECK (available_qty + escrowed_qty <= 100)
);

-- Authoritative plot ledger (1..50 per shard)
CREATE TABLE plots (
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
    grandfathered_covenant_id UUID,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (shard_id, plot_id)
);

-- Enforces at most 1 residential plot per resident per shard
CREATE UNIQUE INDEX idx_plots_one_per_resident
    ON plots (shard_id, owner_resident_id)
    WHERE owner_resident_id IS NOT NULL;

-- Shared road segments & upgrades
CREATE TABLE shard_roads (
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    road_segment_id TEXT NOT NULL,
    blueprint_id TEXT NOT NULL DEFAULT 'ROAD_T0_DIRT',
    tier INT NOT NULL DEFAULT 0,
    build_progress DOUBLE PRECISION NOT NULL DEFAULT 1.0,
    bordering_plot_ids INT[] NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (shard_id, road_segment_id)
);

-- Communal landmark zones (LM-1..LM-8 per shard)
CREATE TABLE landmarks (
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

-- 3 to 5 co-owning residents per landmark (gates Stage 2 human chat)
CREATE TABLE landmark_co_owners (
    shard_id TEXT NOT NULL,
    landmark_zone_id TEXT NOT NULL,
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    role TEXT NOT NULL DEFAULT 'CO_OWNER',          -- CO_OWNER | EMERITUS
    ratified_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (shard_id, landmark_zone_id, resident_id),
    FOREIGN KEY (shard_id, landmark_zone_id) REFERENCES landmarks(shard_id, landmark_zone_id)
);

-- Stage 2 human-only landmark chat rooms (FR-09)
CREATE TABLE landmark_chat_messages (
    message_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL,
    landmark_zone_id TEXT NOT NULL,
    sender_user_id TEXT NOT NULL REFERENCES users(user_id),
    body TEXT NOT NULL,
    is_moderated BOOLEAN NOT NULL DEFAULT FALSE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    FOREIGN KEY (shard_id, landmark_zone_id) REFERENCES landmarks(shard_id, landmark_zone_id)
);

CREATE INDEX idx_landmark_chat_recent
    ON landmark_chat_messages (shard_id, landmark_zone_id, created_at DESC);

-- Ratified emergent zoning covenants
CREATE TABLE zoning_covenants (
    covenant_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    district_name TEXT NOT NULL,
    plot_ids INT[] NOT NULL,
    rules_jsonb JSONB NOT NULL,
    status TEXT NOT NULL DEFAULT 'ACTIVE',          -- ACTIVE | SUPERSEDED | DISSOLVED
    ratified_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Human standing orders & daily steering directives (FR-07)
CREATE TABLE human_directives (
    directive_id UUID PRIMARY KEY,
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    directive_kind TEXT NOT NULL,                   -- STANDING_ORDER | DAILY_STEERING
    sanitized_text TEXT NOT NULL,
    is_active BOOLEAN NOT NULL DEFAULT TRUE,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX idx_human_directives_active
    ON human_directives (resident_id, created_at DESC)
    WHERE is_active = TRUE;

-- High-stakes decisions queued for human ratification (FR-07)
CREATE TABLE human_escalations (
    escalation_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    proposal_id UUID,
    card_type TEXT NOT NULL,                        -- LANDMARK_RATIFY | ZONING_VOTE | PLOT_SWAP | HIGH_VALUE_TRADE
    summary_jsonb JSONB NOT NULL,
    status TEXT NOT NULL DEFAULT 'PENDING',         -- PENDING | APPROVED | REJECTED | COUNTERED | EXPIRED
    resolution_jsonb JSONB,
    expires_at TIMESTAMPTZ NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    resolved_at TIMESTAMPTZ
);

CREATE INDEX idx_human_escalations_pending
    ON human_escalations (resident_id, status, expires_at);

-- Durable agent memory store (recency index for grain hydration + HNSW for cold analytics)
CREATE TABLE agent_memories (
    memory_id UUID PRIMARY KEY,
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    event_type TEXT NOT NULL,
    summary_text TEXT NOT NULL,
    importance_score REAL NOT NULL,
    embedding halfvec(768) NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX idx_agent_memories_hydrate
    ON agent_memories (resident_id, created_at DESC);

CREATE INDEX idx_agent_memories_hnsw
    ON agent_memories USING hnsw (embedding halfvec_cosine_ops)
    WITH (m = 16, ef_construction = 64);

-- Multi-agent negotiations & civic proposals (FR-06)
CREATE TABLE proposals (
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

CREATE INDEX idx_proposals_active
    ON proposals (shard_id, status, expires_at);

-- Normalized proposal participants & escrow tracking
CREATE TABLE proposal_participants (
    proposal_id UUID NOT NULL REFERENCES proposals(proposal_id) ON DELETE CASCADE,
    resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    response_status TEXT NOT NULL DEFAULT 'PENDING', -- PENDING | ACCEPTED | COUNTERED | REJECTED | ABSTAINED
    escrow_jsonb JSONB NOT NULL DEFAULT '{}'::jsonb,
    responded_at TIMESTAMPTZ,
    PRIMARY KEY (proposal_id, resident_id)
);

CREATE INDEX idx_proposal_participants_resident
    ON proposal_participants (resident_id, response_status);

-- Immutable delta log for 30-second aerial timelapses (FR-08) & audit
CREATE TABLE world_events_log (
    event_seq BIGSERIAL PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    tick_number BIGINT NOT NULL,
    event_type TEXT NOT NULL,
    actor_id TEXT,
    delta_jsonb JSONB NOT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX idx_world_events_timelapse
    ON world_events_log (shard_id, created_at DESC);

CREATE INDEX idx_world_events_replay
    ON world_events_log (shard_id, event_seq ASC);

-- Archived plots from Day-21 / Day-30 reclamation (FR-11)
CREATE TABLE neighborhood_museum_archives (
    archive_id UUID PRIMARY KEY,
    shard_id TEXT NOT NULL REFERENCES neighborhoods(shard_id),
    plot_id INT NOT NULL,
    former_resident_id TEXT NOT NULL REFERENCES residents(resident_id),
    former_user_id TEXT NOT NULL REFERENCES users(user_id),
    snapshot_jsonb JSONB NOT NULL,
    archived_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

-- Spectator waitlist queue with FIFO ordering & 48h invite expiry (FR-01, FR-11)
CREATE TABLE waitlist_entries (
    entry_id UUID PRIMARY KEY,
    user_id TEXT UNIQUE NOT NULL REFERENCES users(user_id),
    priority_tier INT NOT NULL DEFAULT 0,           -- 1 = Returning Paid Citizen Subscriber, 0 = Standard
    invited_shard_id TEXT REFERENCES neighborhoods(shard_id),
    status TEXT NOT NULL DEFAULT 'QUEUED',          -- QUEUED | INVITED | CLAIMED | EXPIRED
    invited_at TIMESTAMPTZ,
    invite_expires_at TIMESTAMPTZ,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX idx_waitlist_fifo
    ON waitlist_entries (status, priority_tier DESC, created_at ASC);
```

---

## 3.6 Local Dev (macOS) vs. Production (Linux CUDA) Infrastructure

Because `vLLM` CUDA Docker images require an NVIDIA GPU and cannot accelerate on Apple Silicon Docker Desktop, `infra/` separates cross-platform stateful services from GPU inference:

| Environment | Postgres + `pgvector` + OTEL | Generative Inference (`AI__BaseUrl`) |
|---|---|---|
| **macOS Apple Silicon (Local Dev)** | `docker compose -f infra/docker-compose.yml up` | Native Metal `llama-server` or `mlx-lm` (`Gemma 4 E2B` GGUF/MLX) on `http://localhost:8000/v1` via `infra/scripts/dev-llm-macos.sh` |
| **Linux NVIDIA GPU (Staging / Prod)** | `docker compose -f infra/docker-compose.yml -f infra/docker-compose.gpu.yml up` (or decoupled reliable App/DB VPS + GPU worker node) | `vLLM` container (`Gemma 4 E2B` or `12B` FP8/AWQ) with `--enable-prefix-caching --max-model-len 16384` and thinking disabled on action turns |

---

## 3.7 Target Repository Layout (Antigravity-Native)

Structured to match Antigravity's automatic discovery paths (`AGENTS.md` + `.agents/rules/*.md` for always-on architectural invariants, and `.agents/skills/<skill-name>/SKILL.md` with YAML frontmatter for on-demand procedures):

```text
district50/
├── AGENTS.md                                 # Always-on project overview, role norms & hard invariants
├── .agents/
│   ├── rules/
│   │   ├── orleans-fast-path.md              # Always-on: Orleans 10.4 non-blocking & <50ms constraints
│   │   └── inference-contract.md             # Always-on: zero external APIs, prefix-cache & JSON schema rules
│   └── skills/
│       └── headless-eval/
│           └── SKILL.md                      # On-demand workflow: 100x accelerated simulation & drift eval
├── docs/
│   ├── MASTER_SPEC.md                        # Master index & Antigravity directive
│   ├── 01-PRD.md
│   ├── 02-SRS.md
│   ├── 03-TECHNICAL-ARCHITECTURE.md
│   ├── 04-BUSINESS-MODEL.md
│   ├── 05-ROADMAP-AND-HANDOFF.md
│   ├── 06-GAME-RULES-AND-ECONOMY.md
│   └── adr/                                  # Architectural Decision Records generated in Phase 0
├── src/
│   ├── District50.Contracts/                 # Grain interfaces, DTOs, Immutable Action Grammars
│   ├── District50.Domain/                    # Pure deterministic grid, blueprint, resource, scoring & zoning math
│   ├── District50.Grains/                    # Orleans Grain implementations + In-RAM SIMD Vector Store
│   ├── District50.AI/                        # Local ONNX Embedder + OpenAI-compat HTTP client + Prompt Builder
│   ├── District50.Silo/                      # ASP.NET Core + Orleans Host + SignalR Hubs + OpenTelemetry
│   └── District50.HeadlessSim/               # CLI virtual-clock 50-agent simulator & report generator
├── tests/
│   ├── District50.Domain.Tests/              # Deterministic rule invariants (100% coverage target)
│   ├── District50.Grains.Tests/              # Orleans TestCluster concurrency, escrow & <50ms latency benchmarks
│   └── District50.Eval.Tests/                # Prompt/JSON compliance & behavioral drift regression tests
└── infra/
    ├── docker-compose.yml                    # Cross-platform: Postgres+pgvector (0.8.7), OTEL Collector
    ├── docker-compose.gpu.yml                # Linux/CUDA override: vLLM (Gemma 4)
    └── scripts/
        ├── dev-llm-macos.sh                  # Apple Silicon native Metal OpenAI-compat server helper
        └── migrations/                       # SQL migrations & model weight pre-pull scripts
```
