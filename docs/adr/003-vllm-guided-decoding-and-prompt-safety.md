# ADR-003: Guided JSON Decoding, Prefix-Cache Prompting, Safety & Civic Energy Firewall

- **Status:** Proposed (Phase 0 Ratification)
- **Date:** 2026-12-09
- **Spec References:** [02-SRS.md](../02-SRS.md) (`FR-05`, `FR-06`, `FR-07`, `NFR-02`, `NFR-06`, `NFR-07`), [03-TECHNICAL-ARCHITECTURE.md](../03-TECHNICAL-ARCHITECTURE.md), [06-GAME-RULES-AND-ECONOMY.md](../06-GAME-RULES-AND-ECONOMY.md)

---

## Context

Small/mid-sized self-hosted models (`Gemma 4 E2B` / `12B`) must produce valid, high-signal civic decisions under a strict `P95 < 1,500 ms` async latency budget (`NFR-02`), `< 1%` rejection rate (Phase 2 gate), and hard daily compute caps (`NFR-07`). Three pitfalls can break this pipeline:

1. **Flat optional schemas** allow semantically invalid combinations (e.g., `START_BUILD` with `blueprint_id: null`) and hallucinated extra keys inside `payload`, inflating validation failures.
2. **Gemma 4 native thinking mode (`<|think|>`)** generates lengthy reasoning traces before the JSON payload, blowing past the latency budget and risking sampler conflicts under strict `response_format` JSON Schema decoding.
3. **vLLM guided decoding does not show JSON Schema `description` fields to the model**, and interpolating dynamic agent state into the system prompt destroys GPU KV prefix cache reuse.

## Decision

### 1. Discriminated `oneOf` Action Schema & Secondary Recap Schema
- Replace flat nullable payloads with the **9-branch discriminated `oneOf` JSON Schema** defined in [03-TECHNICAL-ARCHITECTURE.md §3.4A](../03-TECHNICAL-ARCHITECTURE.md): `START_BUILD`, `PROPOSE_TRADE`, `PROPOSE_ROAD_UPGRADE`, `PITCH_LANDMARK`, `PROPOSE_PLOT_SWAP`, `PROPOSE_ZONING`, `RESPOND_PROPOSAL`, `CAST_VOTE`, and `IDLE_SCOUT`.
- Enforce `"additionalProperties": false` on the outer envelope and on every single branch.
- Use a dedicated `OvernightRecapEnvelope` schema for `00:00 UTC` recaps (`FR-05`) rather than overloading the action schema.

### 2. Thinking Mode Disabled & Static-First KV Prefix Caching
- Routine agent action turns **explicitly disable Gemma 4 thinking traces** (via chat-template parameter / no reasoning trace generation) and bound `max_tokens <= 256` to sustain `P50 200–800 ms` / `P95 < 1,500 ms`.
- Prompts strictly separate two segments:
  1. **Immutable Static System Prompt (Cached Prefix):** Exact world rules, 5 Craft Specialties, canonical blueprint catalog (`RES_T1_*`..`LM_*`), valid resource enums, coordinate/plot bounds, and prompt-injection defense rules. Zero dynamic values may ever be interpolated into this prefix, targeting `> 75%` KV cache hit rate (stretch `> 80%`).
  2. **Dynamic User Turn:** Resident persona summary (`taste_vec` tags — never `private_match_vec`), current inventory/CP/plot snapshot, top-5 retrieved memories, active proposals, and sanitized `<user_directive>` blocks.

### 3. Deterministic Validation Gate, Retry Cap & Prompt-Injection Defense (`NFR-06`)
- Human steering directives are stripped of model control tokens (`<|...|>`, `<start_of_turn>`, `<end_of_turn>`, system role markers), capped at `280` characters, and wrapped in `<user_directive id="...">...</user_directive>` tags inside the user turn.
- Every decoded JSON envelope is validated deterministically by `District50.Domain` (ownership, resources, specialty rules, zoning covenants, non-self trades).
- On domain validation failure, `IInferencePoolGrain` performs **at most 1 retry** appending the exact deterministic error code; a second failure burns `1 CP` and executes `IDLE_SCOUT`.
- `public_thought`, `pitch_summary`, and directives pass a deterministic content-safety/profanity filter before entering public spectator feeds (`FR-10`).

### 4. Civic Energy Cost Firewall (`NFR-07`)
- Daily refill at `00:00 UTC`: `cp = Math.Min(cp + 10, 10)` (zero rollover).
- Costs: `1 CP` for routine actions; `2 CP` for `PITCH_LANDMARK`, `PROPOSE_ZONING`, and `PROPOSE_PLOT_SWAP`; `0 CP` for deterministic ticks and incoming-proposal pre-filtering (sufficient resources, active status, `affinity > -0.3`).
- Separate bounded daily system quotas: `<= 3` human directives and `<= 1` overnight recap per resident (`<= 14` total inferences/resident/day; `<= 700/day` per 50-resident shard).

## Consequences

- **Positive:** Dramatically reduces malformed/nonsensical actions (`< 1%` rejection target), guarantees KV prefix cache reuse across all 50 residents, prevents prompt-injection state corruption, and mathematically bounds daily GPU cost.
- **Trade-offs:** Updating blueprint catalogs invalidates the KV prefix cache until the next turn warms it (acceptable because catalogs change only on code deploys).

## Verification Gate (Phase 2)

- `tests/District50.Eval.Tests` executes at least 200 live local inferences + adversarial prompt-injection cases verifying: `< 1%` schema/domain rejection rate, `100%` injection block rate, `> 75%` KV prefix cache hit rate on `vLLM`, and exact CP ceiling enforcement (`<= 14/day`).
