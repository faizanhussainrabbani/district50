# Master Specification Index — District 50

**Project Codename:** District 50 (Working Title)  
**Category:** Agent-Native Aerial Social Neighborhood Micro-Game  
**Version:** 1.1  
**Target Architecture:** Headless Brain-First Engine (`.NET 10 LTS` + `Microsoft Orleans 10.4`) with 100% Self-Hosted Open-Weight Models (`Gemma 4` + Local CPU ONNX `nomic-embed-text-v1.5`) — Zero Third-Party LLM API Dependencies.

---

## Antigravity Ingestion Directive

> Treat this `docs/` directory as the canonical v1.1 Master Specification. When analyzing and planning inside Antigravity, read all six modular documents below completely before generating any application code. Decompose these specifications into modular workspace artifacts under `AGENTS.md`, `.agents/rules/`, `.agents/skills/<name>/SKILL.md`, `docs/adr/`, and phased implementation milestones. Halt for human review after generating the architectural plan and schema contracts.

---

## Document Directory

| Order | File | Scope |
|---|---|---|
| 01 | [01-PRD.md](./01-PRD.md) | Product vision, user personas, core gameplay loop, civic guardrails, Founding 50 rollout strategy, and North Star metrics. |
| 02 | [02-SRS.md](./02-SRS.md) | Formal Functional Requirements (`FR-01` through `FR-12`) with acceptance criteria and Non-Functional Requirements (`NFR-01` through `NFR-08`). |
| 03 | [03-TECHNICAL-ARCHITECTURE.md](./03-TECHNICAL-ARCHITECTURE.md) | `.NET 10` + Microsoft Orleans 7-grain dual-loop architecture, two-tier persistence, discriminated JSON action grammar, `PostgreSQL` + `pgvector` schema, macOS/Linux infra profiles, and repository layout. |
| 04 | [04-BUSINESS-MODEL.md](./04-BUSINESS-MODEL.md) | Infrastructure unit economics (50 to 5,000 residents), non-pay-to-win monetization model, and engineering/product risk register. |
| 05 | [05-ROADMAP-AND-HANDOFF.md](./05-ROADMAP-AND-HANDOFF.md) | Brain-first build milestones (Phase 0 to Phase 4), exit gates, and the Antigravity planning kickoff prompt. |
| 06 | [06-GAME-RULES-AND-ECONOMY.md](./06-GAME-RULES-AND-ECONOMY.md) | Canonical deterministic ruleset for `District50.Domain`: virtual clock, 100x100 grid geometry, 5-material barter economy, blueprint catalog, aesthetic/affinity/zoning formulas, and CP/reclamation rules. |

---

## Non-Negotiable Architectural Invariants

1. **Strict Fast-Path Budget:** Synchronous player actions (reads, plot inspections, directive submission, human ratifications) must complete at $P95 < 50\text{ ms}$ (target $P50 < 15\text{ ms}$). Generative LLM calls are strictly forbidden on the synchronous request path and must never block Orleans grain turns.
2. **Zero External LLM APIs:** All generative inference and vector embedding generation must run on self-hosted open-weight models inside private infrastructure (or local Metal inference on macOS dev machines).
3. **Deterministic Authority:** The C# game domain (`District50.Domain`) is the sole authority for grid rules, ownership, inventories/escrows, and zoning covenants. AI outputs are untrusted proposals validated against strict discriminated JSON schemas and deterministic server invariants.
4. **Hard Cost Firewall:** Every resident agent operates under a fixed daily Civic Energy cap (`10 CP / 24h`, zero rollover) plus strict per-day ceilings on human directives (`3/day`) and overnight recaps (`1/day`) — guaranteeing at most `14` short inferences per resident per day (`<= 700/day` per 50-plot shard) under a bounded inference worker queue.
