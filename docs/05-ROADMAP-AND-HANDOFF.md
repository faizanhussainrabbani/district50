# Phased Development Roadmap & Antigravity Handoff — District 50

**Document ID:** `DOC-05-ROADMAP`  
**Status:** v1.1 Baseline  
**Related Docs:** [MASTER_SPEC.md](./MASTER_SPEC.md) | [03-TECHNICAL-ARCHITECTURE.md](./03-TECHNICAL-ARCHITECTURE.md) | [06-GAME-RULES-AND-ECONOMY.md](./06-GAME-RULES-AND-ECONOMY.md)

---

## 5.1 Brain-First Build Milestones

### Phase 0 — Workspace & Contracts (Days 1 to 3)
* **Deliverables:** Initialize `.NET 10` solution structure, Antigravity rules (`AGENTS.md`, `.agents/rules/orleans-fast-path.md`, `.agents/rules/inference-contract.md`), skills (`.agents/skills/headless-eval/SKILL.md`), `District50.Contracts` interfaces, SQL migrations for the Section 3.5 schema, cross-platform `infra/docker-compose.yml` (`PostgreSQL + pgvector 0.8.7`, `OpenTelemetry`), Linux `infra/docker-compose.gpu.yml` (`vLLM`), macOS Metal helper `infra/scripts/dev-llm-macos.sh`, and initial ADRs (`001` through `004`).
* **Exit Gate:** Solution builds cleanly (`dotnet build`), local infra stack boots cleanly on macOS (Postgres + OTEL in Docker + native Metal OpenAI-compat LLM endpoint) and Linux/GPU, and all architectural contracts are ratified by human review.

### Phase 1 — Deterministic Headless Engine (Weeks 1 to 2)
* **Deliverables:** Implement `District50.Domain` (100x100 grid geometry, 5-material economy, blueprint catalog, aesthetic/affinity scoring, zoning covenant rules, virtual clock) and the 7 Orleans Grains (`Neighborhood`, `Plot`, `Landmark`, `ResidentAgent`, `Proposal`, `Waitlist`, `InferencePool`) with two-tier PostgreSQL persistence, escrow accounting, and a mocked deterministic AI planner.
* **Exit Gate:** 100% passing concurrency and escrow tests in `Orleans.TestingHost` (zero double-claims, zero inventory races, zero circular deadlocks), verified crash-recovery under `< 15 s`, and verified in-process Orleans fast-path latency **$P95 < 15\text{ ms}$** under 50-agent load benchmark (leaving ample margin for the end-to-end $P95 < 50\text{ ms}$ SignalR SLA).

### Phase 2 — Self-Hosted AI Integration (Weeks 3 to 4)
* **Deliverables:** Wire `District50.AI` to local Metal dev inference (`Gemma 4 E2B`) and Linux `vLLM` (`Gemma 4 E2B` / `12B`, thinking disabled on action turns) + in-process CPU ONNX `nomic-embed-text-v1.5` embedder + `IInferencePoolGrain` with non-blocking callback dispatch, prefix-cache-optimized prompts, discriminated `oneOf` JSON Schema decoding, and in-RAM `float32` SIMD memory search with async `pgvector` persistence.
* **Exit Gate:** Schema + deterministic validation rejection rate `< 1%`, 100% pass rate on prompt-injection test suite, verified KV prefix cache hit rate `> 75%` (stretch target `> 80%`), verified 15-second GPU outage watchdog fallback, and verified Civic Energy (`<= 14` inferences/resident/day) cost firewall enforcement.

### Phase 3 — Accelerated Headless Emergent Validation (Week 5)
* **Deliverables:** Build and run `District50.HeadlessSim` using the virtual-clock tick loop across 50 synthetic resident personas for 7 simulated in-game days (`672 ticks`), exporting telemetry, social affinity graphs, build timelines, and zoning dispute logs.
* **Exit Gate:** Zero simulation deadlocks, distinct neighborhood quarters emerge organically, multiple 3-to-5-agent Co-Owned Landmarks reach completion, and 24-hour timelapse payloads stay under `250 KB`.

### Phase 4 — Thin Aerial 2.5D Client & Founding 50 Launch (Weeks 6 to 9)
* **Deliverables:** Connect SignalR MessagePack hub to a thin isometric browser canvas (`TypeScript + PixiJS`), implement 3-minute onboarding interview UX, 30-second aerial timelapse scrubbing, daily human decision cards, Stage 2 Landmark human chat rooms with basic moderation, notification delivery (Day 10/14/19/21 alerts), and Cloudflare CDN-cached read-only Spectator Mode.
* **Exit Gate:** End-to-end soak test with 50 active residents + 500 simulated concurrent spectators maintains end-to-end $P95 < 50\text{ ms}$ fast-path responsiveness. Open Founding 50 seats.

---

## 5.2 Antigravity Planning Kickoff Prompt

Once `docs/` is ready inside your Antigravity workspace, initiate Phase 0 with the following prompt:

```text
Read docs/MASTER_SPEC.md and all linked specification files (docs/01-PRD.md through docs/06-GAME-RULES-AND-ECONOMY.md) completely. Do not write application code yet.

1. Generate AGENTS.md, always-on rules under .agents/rules/ (orleans-fast-path.md, inference-contract.md), and the on-demand skill .agents/skills/headless-eval/SKILL.md enforcing our <50 ms non-blocking fast-path, two-tier persistence, and zero-external-API constraints.
2. Author Architectural Decision Records docs/adr/001-orleans-dual-loop-and-escrow.md through 004-local-macos-and-vllm-inference.md.
3. Output a concrete sprint task breakdown for Phase 0 and Phase 1 with automated verification gates, then halt for my approval.
```
