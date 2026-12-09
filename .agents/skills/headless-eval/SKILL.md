---
name: headless-eval
description: >-
  Run and evaluate District 50's virtual-clock accelerated 50-agent headless
  simulation (FR-12) across 7 simulated days (672 ticks). Use this skill when
  executing Phase 3 emergent-behavior validation, checking for behavioral drift
  or deadlocks, benchmarking inference schema/KV-cache metrics, or verifying
  timelapse payload sizes.
---

# District 50 — Accelerated Headless Simulation & Eval Runbook

Use this procedure to validate deterministic domain health, LLM action compliance, cost-firewall enforcement, and emergent neighborhood dynamics across 50 synthetic residents without running a frontend client.

## Prerequisites

1. Verify `PostgreSQL + pgvector` and the OpenTelemetry collector are running:
   ```bash
   docker compose -f infra/docker-compose.yml up -d
   ```
2. Verify the self-hosted OpenAI-compatible inference endpoint is healthy at `AI:BaseUrl` (`http://localhost:8000/v1/models`):
   - On **macOS Apple Silicon**: start local Metal inference via `./infra/scripts/dev-llm-macos.sh` (or run with `--planner deterministic` for Phase 1 engine-only stress runs).
   - On **Linux NVIDIA GPU**: start `vLLM` via `docker compose -f infra/docker-compose.yml -f infra/docker-compose.gpu.yml up -d`.
3. Ensure `dotnet build` succeeds with zero warnings-as-errors.

## Execution Steps

### 1. Run Deterministic Engine Soak Test (0 GPU Calls)
Verify zero deadlocks, escrow conservation, and virtual-clock determinism first:
```bash
dotnet run --project src/District50.HeadlessSim -- \
  --shard district-eval-det \
  --seed 42 \
  --days 7 \
  --agents 50 \
  --planner deterministic \
  --output artifacts/eval-deterministic.json
```

### 2. Run Full Self-Hosted AI 7-Day Simulation (`672 ticks`)
Run across a balanced 50-persona synthetic cohort (10 per Craft Specialty; mixed introverts/extroverts; all 4 architectural aesthetics; varied noise/greenery preferences):
```bash
dotnet run --project src/District50.HeadlessSim -- \
  --shard district-eval-ai \
  --seed 2026 \
  --days 7 \
  --agents 50 \
  --planner llm \
  --inference-url http://localhost:8000/v1 \
  --output artifacts/eval-ai-7day.json
```

### 3. Run Prompt-Injection & Schema Compliance Suite
```bash
dotnet test tests/District50.Eval.Tests --logger "console;verbosity=detailed"
```

## Mandatory Pass / Fail Exit Gates

Inspect the generated JSON telemetry report and verify **every** gate passes:

| Metric | Gate Threshold | Spec Reference |
|---|---|---|
| Unhandled exceptions / grain deadlocks | `0` | `FR-12`, `NFR-04` |
| Resource / escrow conservation delta | `0` (exact balance across all ticks) | `NFR-04` |
| JSON schema + domain validation rejection rate | `< 1.0%` | Phase 2 Gate |
| Prompt-injection test suite pass rate | `100%` | `NFR-06`, Phase 2 Gate |
| KV prefix cache hit rate (vLLM metrics) | `> 75%` (stretch `> 80%`) | Phase 2 Gate |
| Max daily inferences per resident | `<= 14` (`<= 700` shard/day) | `NFR-07` |
| In-process fast-path read/steering latency | `P95 < 15 ms` | Phase 1 Gate, `NFR-01` |
| Completed Co-Owned Landmarks (3–5 co-owners) | `>= 2` within 7 simulated days | Phase 3 Gate |
| Emergent distinct street quarters (zoning covenants or aesthetic clusters) | `>= 2` ratified covenants or cohesive quarters | Phase 3 Gate |
| Proposal deadlock / expiry-only stall rate | `< 60%` of valid proposals expiring unhandled | Risk Register §4.3 |
| Compressed 24-hour timelapse delta payload | `< 250 KB` | `FR-08`, Phase 3 Gate |

## Diagnosing Failures

- **Rejection rate `>= 1%`:** Inspect invalid-action telemetry events in the report. Add missing explicit rules/blueprint IDs to the static system prompt (never rely on JSON Schema `description` fields).
- **KV cache hit rate `<= 75%`:** Check `District50.AI` prompt assembly for dynamic timestamps, GUIDs, or agent-specific text leaking into the static system prompt prefix.
- **Zero completed landmarks / excessive politeness or gridlock:** Review affinity progression thresholds (`0.45`), synthetic persona distribution, and 48h proposal TTLs in `docs/06-GAME-RULES-AND-ECONOMY.md` before tuning prompt temperature.
- **Timelapse payload `>= 250 KB`:** Confirm intermediate 15-minute build ticks are NOT written to `world_events_log` (log only discrete state transitions: build start/complete, trade ratified, road upgraded, covenant ratified, landmark completed).
