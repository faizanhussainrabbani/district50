---
description: Core engineering norms, architectural invariants, and specification index for District 50.
---

# District 50 — Project Agent Guidelines

## Project Identity & Canonical Specifications

**District 50** is an agent-native aerial social neighborhood micro-game built **brain-first** on `.NET 10 LTS` (C# 14), `Microsoft Orleans 10.4.2`, `PostgreSQL` + `pgvector 0.8.7`, and 100% self-hosted open-weight AI (`Gemma 4` + local CPU ONNX `nomic-embed-text-v1.5`).

Before modifying domain contracts, grains, database schemas, or AI inference code, consult the canonical v1.1 specifications in `docs/`:
- `docs/MASTER_SPEC.md` — Master index & architectural invariants
- `docs/01-PRD.md` — Product vision, gameplay loop, civic guardrails
- `docs/02-SRS.md` — `FR-01`..`FR-12` and `NFR-01`..`NFR-08`
- `docs/03-TECHNICAL-ARCHITECTURE.md` — 7-grain topology, dual-loop brain, JSON action grammar, 18-table SQL schema
- `docs/04-BUSINESS-MODEL.md` — Unit economics, monetization, risk register
- `docs/05-ROADMAP-AND-HANDOFF.md` — Phase 0–4 milestones & exit gates
- `docs/06-GAME-RULES-AND-ECONOMY.md` — Deterministic 100x100 grid, 5-material economy, blueprints, formulas, CP/reclamation rules
- `docs/adr/001`–`004` — Ratified Architecture Decision Records

## Four Non-Negotiable Invariants

1. **Strict Fast-Path Budget (`NFR-01`):** Synchronous player reads, plot inspections, directive submissions, and human ratifications MUST complete at `P95 < 50 ms` end-to-end (`P95 < 15 ms` in-process Orleans engine). Generative LLM calls are strictly forbidden on synchronous request paths and MUST NEVER block an Orleans grain turn.
2. **Zero External LLM APIs (`NFR-03`):** Never add SDKs, HTTP calls, or API keys for OpenAI, Anthropic, Gemini cloud APIs, or any external inference service. All generative and embedding inference runs locally/privately (Linux `vLLM` or macOS Metal OpenAI-compatible server + CPU ONNX `nomic-embed-text-v1.5`).
3. **Deterministic Authority (`FR-03`, `NFR-06`):** `District50.Domain` is the sole authority for grid occupancy, ownership, inventory/escrow accounting, blueprint costs, scoring, and zoning covenants. AI outputs are untrusted proposals validated against strict JSON schemas and deterministic C# invariants.
4. **Hard Cost Firewall (`NFR-07`):** Enforce `10 CP / 24h` (zero rollover), `<= 3` human directives/day, and `<= 1` overnight recap/day (`<= 14` inferences/resident/day; `<= 700/day` per shard) through `IInferencePoolGrain`'s bounded queue.

## Module Boundaries & Ownership

- `src/District50.Contracts` — Grain interfaces, immutable DTOs, action envelope types, schema constants. Zero Orleans/Npgsql implementation dependencies.
- `src/District50.Domain` — Pure deterministic C# domain engine (zero I/O, zero Orleans, zero LLM dependencies). Target 100% unit test coverage.
- `src/District50.Grains` — Orleans 10.4 grain implementations, in-RAM SIMD (`float32`) vector indexes, relational repositories.
- `src/District50.AI` — CPU ONNX `nomic-embed-text-v1.5` embedder, OpenAI-compatible HTTP client, prefix-cached prompt builder, directive sanitizer, safety filter.
- `src/District50.Silo` — ASP.NET Core host, Orleans Silo, SignalR MessagePack hubs, CDN-friendly spectator read endpoints, OpenTelemetry instrumentation.
- `src/District50.HeadlessSim` — Virtual-clock accelerated 50-agent CLI simulator and emergent-behavior report generator.

## Engineering Discipline & Verification

- **Privacy Isolation:** `private_match_vec` MUST remain server-only. Never add it to external DTOs, SignalR payloads, LLM prompts, or OpenTelemetry tags.
- **No Unapproved Scope Creep:** Build brain-first. Do not scaffold frontend assets or client frameworks prior to Phase 4 unless explicitly instructed.
- **Verification Before Completion:** Every PR/milestone must pass `dotnet build`, `dotnet test` (domain invariants + `Orleans.TestingHost` concurrency/escrow/latency tests), and any applicable ADR exit gates.
