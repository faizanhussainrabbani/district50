# ADR-001: Microsoft Orleans Dual-Loop Brain, Escrow Concurrency & Virtual Clock

- **Status:** Proposed (Phase 0 Ratification)
- **Date:** 2026-12-09
- **Spec References:** [02-SRS.md](../02-SRS.md) (`FR-03`, `FR-06`, `FR-12`, `NFR-01`, `NFR-04`), [03-TECHNICAL-ARCHITECTURE.md](../03-TECHNICAL-ARCHITECTURE.md), [06-GAME-RULES-AND-ECONOMY.md](../06-GAME-RULES-AND-ECONOMY.md)

---

## Context

District 50 simulates 50 autonomous AI residents interacting over a persistent 100x100 neighborhood grid while serving synchronous human inspections, steering directives, and decision ratifications at `P95 < 50 ms` (`NFR-01`). At the same time:

1. Generative inference (`Gemma 4`) takes `200–1,500 ms` (`NFR-02`). Awaiting LLM calls directly inside a default non-reentrant Microsoft Orleans grain turn blocks all incoming human reads and incoming proposals to that grain, violating `NFR-01`.
2. Multi-agent trades, road upgrades, plot swaps, and 3-to-5-agent landmarks require atomic inventory transfers across multiple `IResidentAgentGrain` activations (`NFR-04`), where naive bidirectional grain-to-grain calls risk non-reentrant circular deadlocks and `Orleans.Transactions` adds lock/latency overhead on the hot path.
3. `District50.HeadlessSim` (`FR-12`) must execute 7 simulated days (`672 ticks`) rapidly and deterministically without colliding with Orleans Reminders' 1-minute wall-clock floor.

## Decision

### 1. Seven-Grain Topology & Canonical Key Formats
Every domain aggregate maps to a dedicated Orleans 10.4 grain with consistent shard-prefixed keys (`"district-01"`):

| Grain Interface | Key Format | Primary Authority |
|---|---|---|
| `INeighborhoodGrain` | `"district-01"` | 100x100 grid, road tiers, covenants, 50-seat roster, 50-resident profile vectors, spectator snapshot cache, single shard tick Reminder |
| `IPlotGrain` | `"district-01:14"` | Residential plot ownership (`1..50`), build progress, grandfathered covenant ID, deterministic `aesthetic_score` |
| `ILandmarkGrain` | `"district-01:LM-1"` | Communal landmark (`LM-1..LM-8`), 3–5 co-owners, pooled construction progress, Stage 2 human-only chat (`FR-09`) |
| `IResidentAgentGrain` | `"res-42"` | Persona metadata, Craft Specialty, `available`/`escrowed` inventory, CP balance, directives, escalations, 500-memory hot SIMD cache |
| `IProposalGrain` | `Guid` | Finite state machine (`Draft -> Proposed -> Countered -> Ratified / Rejected / Expired`) + escrow orchestration |
| `IWaitlistGrain` | `"district-01"` | Atomic 50-seat overflow queue, FIFO invite dispatch, 48-hour claim expiry cascade (`FR-01`, `FR-11`) |
| `IInferencePoolGrain` | `[StatelessWorker(8)]` | Bounded priority inference queue, CPU ONNX embedder, OpenAI-compatible HTTP client |

### 2. Non-Blocking Fire-and-Forget AI Dispatch
`IResidentAgentGrain` **never** awaits an LLM response inside a grain turn:
1. On deliberation trigger, the grain verifies CP and preconditions, transitions status to `Deliberating`, increments a monotonic `StateVersion`, reserves CP, and calls `IInferencePoolGrain.EnqueueDeliberationAsync(request)`, which enqueues into a bounded `Channel<T>` and returns in `< 2 ms`.
2. Pure read methods (`GetSnapshotAsync`, `GetPendingEscalationsAsync`, `GetMapSnapshotAsync`) carry `[ReadOnly]` and `[AlwaysInterleave]` so human reads never queue behind writes.
3. When decoding finishes, `IInferencePoolGrain` calls `IResidentAgentGrain.ApplyDeliberationResultAsync(requestId, expectedStateVersion, decision)`. `District50.Domain` validates invariants before mutating state.
4. A **15-second watchdog** resets stuck `Deliberating` agents (e.g., during GPU restarts), refunds reserved CP, logs an OpenTelemetry fault, and falls back to deterministic `IDLE_SCOUT`.

### 3. Acyclic Call Hierarchy & Inventory Escrow Saga (`NFR-04`)
Instead of `Orleans.Transactions` or distributed locks, multi-agent resource commitments follow a strict acyclic call graph and Reserve/Commit/Refund escrow:
- Call order: `API/Hub/Tick -> IWaitlistGrain -> INeighborhoodGrain -> IPlotGrain`; `IResidentAgentGrain -> IProposalGrain` (initiation/responses); `IProposalGrain -> IResidentAgentGrain` (escrow methods `ReserveResourcesAsync` / `CommitEscrowAsync` / `RefundEscrowAsync` only) and `IProposalGrain -> IPlotGrain / ILandmarkGrain / INeighborhoodGrain`.
- Escrowing moves resources atomically from `available_qty` to `escrowed_qty` (`available_qty + escrowed_qty <= 100`). Ratification transfers escrows; rejection, `VacationMode`, or TTL expiry guarantees refund.

### 4. Virtual Clock (`ISimulationClock`) & Single Shard Tick Driver
All domain math consumes an injected `ISimulationClock` (`1 tick = 15 in-game minutes`, `96 ticks/day`). Only `INeighborhoodGrain` registers an Orleans Reminder (15-minute live tick). `District50.HeadlessSim` injects a manual virtual clock and calls `AdvanceTickAsync(tick)` in an unthrottled loop to simulate 7 days (`672 ticks`) deterministically in minutes.

## Consequences

- **Positive:** Guarantees `< 15 ms` in-process Orleans fast-path latency even under GPU saturation; eliminates circular deadlocks and double-spend inventory races; enables 100% reproducible unit tests and fast Phase 3 eval runs.
- **Trade-offs:** State can advance between `EnqueueDeliberationAsync` and `ApplyDeliberationResultAsync`; `expectedStateVersion` + deterministic domain re-validation cleanly rejects stale AI proposals instead of applying outdated mutations.

## Verification Gate (Phase 1)

- `Orleans.TestingHost` stress test with 50 concurrent plot claims, concurrent opposing trades, and simulated slow inference (`500 ms` delay) passes with `0` double-claims, `0` inventory conservation drift, `0` deadlocks, and `P95 < 15 ms` on synchronous read/steering calls.
