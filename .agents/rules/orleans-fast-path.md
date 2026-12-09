---
description: Always-on Microsoft Orleans 10.4 grain architecture, non-blocking fast-path (<50ms), escrow concurrency, and two-tier persistence constraints.
---

# Orleans Fast-Path, Concurrency & Persistence Rules

These rules apply unconditionally to all code in `src/District50.Contracts`, `src/District50.Domain`, `src/District50.Grains`, `src/District50.Silo`, and `tests/District50.Grains.Tests`.

## 1. Non-Blocking Fast-Path Invariant (`NFR-01`)

- **Never `await` generative inference inside a non-reentrant grain turn.** Calling an LLM inline locks the grain's single-threaded scheduler for 200–1,500 ms and breaks `P95 < 50 ms` for human reads and steering.
- **Mandatory Dispatch Pattern:**
  1. `IResidentAgentGrain` validates CP/preconditions, flips status to `Deliberating`, increments `StateVersion`, and calls `IInferencePoolGrain.EnqueueDeliberationAsync(request)` — which MUST return immediately (`< 2 ms`) after enqueuing into a bounded channel.
  2. When decoding completes, `IInferencePoolGrain` invokes `IResidentAgentGrain.ApplyDeliberationResultAsync(requestId, expectedStateVersion, decision)`.
  3. `ApplyDeliberationResultAsync` verifies `expectedStateVersion` and validates all domain invariants via `District50.Domain` before mutating state.
  4. A 15-second watchdog MUST clear stuck `Deliberating` status, refund reserved CP, log an OpenTelemetry fault, and fall back to deterministic `IDLE_SCOUT`.
- Mark pure read-only grain query methods (e.g., `GetSnapshotAsync`, `GetPendingEscalationsAsync`, `GetMapSnapshotAsync`) with `[ReadOnly]` and `[AlwaysInterleave]`.

## 2. Acyclic Grain Call Hierarchy & Key Standardization (`NFR-04`)

Use consistent shard keys (`"district-01"`, `"district-01:14"`, `"district-01:LM-1"`). Never introduce circular `await` chains between non-reentrant grains:

```text
API / SignalR / Shard Tick
  ├──> IWaitlistGrain ──> INeighborhoodGrain ──> IPlotGrain
  ├──> IResidentAgentGrain ──> IProposalGrain (initiation / response commands)
  └──> IProposalGrain ──> IResidentAgentGrain (Reserve/Commit/Refund escrow ONLY)
                      ──> IPlotGrain / ILandmarkGrain / INeighborhoodGrain
```

- **No `Orleans.Transactions` or distributed locks** on the hot path. Use explicit **Reserve / Commit / Refund escrow** methods on `IResidentAgentGrain` (`ReserveResourcesAsync`, `CommitEscrowAsync`, `RefundEscrowAsync`), enforcing `available_qty >= 0`, `escrowed_qty >= 0`, and `available_qty + escrowed_qty <= 100`.
- Reject concurrent double-claims transactionally in `IPlotGrain` and enforce `UNIQUE (shard_id, owner_resident_id)` in PostgreSQL.

## 3. Virtual Clock Over Raw Wall-Clock Timers (`FR-03`, `FR-12`)

- Never call `DateTime.UtcNow` or `DateTimeOffset.UtcNow` inside `District50.Domain` or grain simulation logic; inject `ISimulationClock` / `TimeProvider`.
- Do **not** scatter per-resident Orleans Reminders for simulation ticks or daily rollovers. `INeighborhoodGrain` owns the **single shard tick Reminder** (`15 min` live mode = `96 ticks/day`) driving `AdvanceTickAsync(tickNumber)` so `District50.HeadlessSim` can step 672 ticks deterministically without waiting on wall-clock time.

## 4. Two-Tier PostgreSQL Persistence (`NFR-05`)

- **Tier 1 (Synchronous Write-Through, `< 10 ms`):** Plot claims/swaps/reclamations, inventory transfers/escrows, completed builds, ratified proposals/zoning covenants, human escalations, and Stage 2 landmark chat messages MUST commit to PostgreSQL before returning success.
- **Tier 2 (Async Write-Behind):** Episodic memory embeddings (`agent_memories`), intermediate 15-minute build ticks, and telemetry batch-flush asynchronously.
- Persist directly to the 18 relational tables in `docs/03-TECHNICAL-ARCHITECTURE.md` via typed repositories (`Npgsql`/Dapper). Do **not** store duplicate domain state in opaque Orleans binary grain storage blobs.

## 5. In-RAM SIMD Vector & Privacy Boundaries (`FR-04`)

- Store hot in-RAM vectors as `float[]` / `ReadOnlySpan<float>` for `System.Numerics.Tensors.TensorPrimitives.CosineSimilarity` (500 episodic memories per `IResidentAgentGrain`; 50 resident profile pairs inside `INeighborhoodGrain`).
- `private_match_vec` is **server-only** and MUST be encapsulated in an internal server type excluded from all `District50.Contracts` public DTOs, SignalR hubs, LLM prompts, and OpenTelemetry spans.
- `ILandmarkGrain.PostHumanChatMessageAsync` MUST verify authenticated human co-owner membership (`landmark_co_owners`) and MUST be uncallable by agent deliberation flows (`FR-09`).
