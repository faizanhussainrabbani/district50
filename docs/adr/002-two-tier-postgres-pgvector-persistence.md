# ADR-002: Two-Tier PostgreSQL + pgvector Persistence & In-RAM SIMD Vector Topology

- **Status:** Proposed (Phase 0 Ratification)
- **Date:** 2026-12-09
- **Spec References:** [02-SRS.md](../02-SRS.md) (`FR-04`, `NFR-01`, `NFR-05`), [03-TECHNICAL-ARCHITECTURE.md](../03-TECHNICAL-ARCHITECTURE.md)

---

## Context

The v1.0 draft relied on "async write-behind" to PostgreSQL while simultaneously requiring *"Zero lost plot ownership or completed build state on process crash"* (`NFR-05`) and `< 15 seconds` full-shard recovery. Pure async write-behind violates `NFR-05` whenever a silo crashes before flushing dirty in-RAM state. Furthermore, pairing opaque Orleans binary grain blobs alongside custom relational tables creates dual-write drift, and storing plot ownership on both `residents.plot_id` and `plots.owner_resident_id` creates split-brain risks.

Finally, `FR-04` requires sub-2 ms memory retrieval and cross-resident neighbor compatibility matching without ever exposing `private_match_vec` outside the server.

## Decision

### 1. Two-Tier Persistence Boundary
Split durable persistence explicitly by criticality:

| Tier | Mode | Latency Budget | State Covered |
|---|---|---|---|
| **Tier 1 (Authoritative)** | **Synchronous Write-Through** (single local/VPC Postgres transaction) | `< 10 ms` P50 | Plot claims/swaps/reclamations, inventory escrow/transfers, completed builds, ratified proposals/zoning covenants, human directives/escalations, Stage 2 landmark chat messages, waitlist transitions |
| **Tier 2 (Reconstructible / High-Volume)** | **Asynchronous Write-Behind** (batched background channel) | Non-blocking | Episodic memory embeddings (`agent_memories`), intermediate 15-minute construction tick updates, OpenTelemetry audit metrics |

### 2. Direct Relational Repositories (No Duplicate Orleans Binary Blobs)
- Domain grains persist directly into the 18 normalized tables defined in [03-TECHNICAL-ARCHITECTURE.md §3.5](../03-TECHNICAL-ARCHITECTURE.md) via strongly typed `Npgsql`/Dapper repositories inside `District50.Grains`.
- Orleans ADO.NET storage tables are provisioned **exclusively** for Orleans Cluster Membership and the shard tick Reminder — never duplicating domain state in opaque binary blobs.
- Database schema changes are managed via versioned, forward-only SQL migrations under `infra/scripts/migrations/` executed at startup/CI (e.g., `DbUp`).
- Structural invariants enforced in PostgreSQL:
  - Single source of truth for plot ownership: `plots.owner_resident_id` with partial unique index `UNIQUE (shard_id, owner_resident_id) WHERE owner_resident_id IS NOT NULL` (no redundant `residents.plot_id`).
  - Multi-shard support: `residents` enforces `UNIQUE (user_id, shard_id)` so a player can join Neighborhood #1 and Private Guild Shards simultaneously.
  - Inventory safety: `CHECK (available_qty >= 0 AND escrowed_qty >= 0 AND available_qty + escrowed_qty <= 100)`.

### 3. Dual In-RAM SIMD Vector Indexes + `pgvector 0.8.7` Backing
- **PostgreSQL Storage:** Vectors persist as `halfvec(768)` (50% storage/index savings) with an HNSW index (`halfvec_cosine_ops`) for cold analytics and a B-tree recency index `(resident_id, created_at DESC)` for fast grain hydration on silo restart (`< 15 s` SLA).
- **In-RAM Hot Search (`float32`):** Because `.NET` SIMD (`System.Numerics.Tensors.TensorPrimitives.CosineSimilarity`) executes natively on `ReadOnlySpan<float>`:
  1. Each `IResidentAgentGrain` hydrates its last `500` episodic memories as `float[768]` (`~76.8 MB` RAM per 50-agent shard), serving top-5 retrieval in `< 0.5 ms`.
  2. `INeighborhoodGrain` maintains the shard's 50 resident profile vector pairs (`taste_vec`, `private_match_vec`, `~300 KB` RAM per shard) so cross-neighbor compatibility discovery (`FR-04`) executes locally without 49-way grain fan-out.
- **Type-Level Privacy Isolation:** `private_match_vec` is encapsulated in an internal `District50.Grains` record and excluded from all `District50.Contracts` DTOs, SignalR payloads, LLM prompts, and telemetry exporters.

## Consequences

- **Positive:** Eliminates crash-loss windows on ownership/inventory/ratifications (`NFR-05`), keeps fast-path P95 well below `50 ms`, guarantees `< 15 s` cold recovery from a single relational source of truth, and keeps neighbor vector matching sub-millisecond.
- **Trade-offs:** Requires disciplined repository SQL transactions for Tier-1 writes and a small `~77 MB` RAM footprint per active 50-agent shard (`~3.85 GB` per silo at 50 shards/silo — well within production server budgets).

## Verification Gate (Phase 1)

- Kill-and-restart silo recovery test against containerized PostgreSQL 17 + `pgvector 0.8.7` verifies `0` lost plot claims/escrows/completed builds and `< 15 s` full 50-resident shard hydration.
- Compile-time/reflection test verifies zero public DTOs in `District50.Contracts` contain `private_match_vec`.
