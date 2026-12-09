# ADR-004: Self-Hosted Model Lock-In, macOS Dev Parity & Decoupled Production Topology

- **Status:** Proposed (Phase 0 Ratification)
- **Date:** 2026-12-09
- **Spec References:** [02-SRS.md](../02-SRS.md) (`FR-04`, `FR-10`, `NFR-03`, `NFR-05`), [03-TECHNICAL-ARCHITECTURE.md](../03-TECHNICAL-ARCHITECTURE.md), [04-BUSINESS-MODEL.md](../04-BUSINESS-MODEL.md)

---

## Context

Three operational constraints surfaced during specification review:

1. **Embedding Model Ambiguity:** The v1.0 draft listed both `nomic-embed-text-v1.5` (768-dim native, 137M params) and `Qwen3-Embedding-0.6B` (1024-dim native, 600M params) against a fixed `halfvec(768)` schema. Changing embedding models after storing vectors invalidates all similarity scores, and a 600M CPU model bottlenecks onboarding and 100x headless sims.
2. **macOS Local Dev Gap:** `vLLM` CUDA containers require NVIDIA GPUs and cannot run GPU-accelerated inside Docker Desktop on Apple Silicon macOS developer workstations.
3. **Production Blast Radius & Spectator Fan-Out:** Colocating PostgreSQL + Orleans Silo on a single budget GPU VM ties database durability (`NFR-05`) to GPU host uptime, and terminating thousands of public spectator SignalR WebSockets directly on the Silo risks degrading player fast-path latency (`NFR-01`).

## Decision

### 1. Lock In `nomic-embed-text-v1.5` (INT8 ONNX on CPU)
- Standardize on **`nomic-embed-text-v1.5`** quantized INT8 ONNX running in-process via `Microsoft.ML.OnnxRuntime` on CPU (~5–15 ms/embed, native `768` dimensions — zero Matryoshka truncation needed).
- Always apply `search_document: ` (storage) and `search_query: ` (query) prefixes and L2-normalize vectors.
- Record `embedding_model_version` (`'nomic-embed-text-v1.5-int8'`) on `neighborhoods` to guard against accidental mixed-space vector comparisons.

### 2. Cross-Platform OpenAI-Compatible Inference Parity
`District50.AI` communicates exclusively with a configured private OpenAI-compatible HTTP endpoint (`AI:BaseUrl`, default `http://localhost:8000/v1`, zero external APIs):
- **`infra/docker-compose.yml` (Cross-Platform):** Runs `PostgreSQL 17 + pgvector 0.8.7` and the `OpenTelemetry Collector` identically on macOS and Linux.
- **`infra/scripts/dev-llm-macos.sh` (Apple Silicon Dev):** Launches native Metal inference (`llama-server` with GBNF JSON-schema grammar or `mlx-lm`) serving `Gemma 4 E2B` on `localhost:8000/v1` with zero CUDA dependency.
- **`infra/docker-compose.gpu.yml` (Linux/NVIDIA Staging & Prod):** Launches `vLLM` (`vllm/vllm-openai:gemma4-unified` or pinned release tag) serving `Gemma 4 E2B` (4-bit QAT) or `Gemma 4 12B` (FP8/AWQ) with `--enable-prefix-caching --max-model-len 16384` and text-only modality flags (`--limit-mm-per-prompt`) to protect 24 GB VRAM KV-cache headroom.

### 3. Decoupled Production Nodes & CDN Spectator Isolation
- **Founding Cohort (50 Residents):** Deploy the stateful Orleans Silo + PostgreSQL (with automated off-box snapshots) on a reliable general-purpose VPS (~\$40/mo), communicating over WireGuard/private VPC with a replaceable, stateless 24 GB GPU inference worker (~\$180–\$280/mo).
- **Scale Target (5,000 Residents):** Scale horizontally to 2x 48 GB GPU nodes (`L40S` / `A6000`) + Managed PostgreSQL + 2x Orleans Silos (~\$2,000–\$2,800/mo).
- **Public Spectator Fan-Out (`FR-10`):** Serve read-only public spectators via **Cloudflare CDN-cached HTTP snapshots/SSE** refreshed every 2–5 seconds from `INeighborhoodGrain.GetMapSnapshotAsync()`, reserving SignalR WebSockets exclusively for the 50 authenticated residents and Stage 2 landmark chats.

## Consequences

- **Positive:** Smooth Phase 0–3 developer velocity on Apple Silicon macOS with exact HTTP/JSON-Schema contract parity to Linux `vLLM`; fast CPU embeddings preserving 100% GPU VRAM for Gemma 4; zero database loss risk during GPU restarts; viral spectator spikes absorbed at the CDN edge.
- **Trade-offs:** macOS local dev (`llama-server`) does not expose `vLLM`'s exact Prometheus KV prefix-cache hit metric, so the `> 75%` KV prefix-cache gate in Phase 2 must be verified on a Linux NVIDIA `vLLM` instance.

## Verification Gate (Phase 0 & Phase 2)

- **Phase 0:** `docker compose -f infra/docker-compose.yml up -d` succeeds cleanly on macOS, `pgvector 0.8.7` accepts `halfvec(768)` DDL, and `dev-llm-macos.sh` answers `/v1/chat/completions` with schema-valid JSON.
- **Phase 2:** CPU ONNX `nomic-embed-text-v1.5` benchmarks `< 20 ms` P95 per single embed and `vLLM` on Linux GPU verifies `> 75%` KV prefix cache hit rate.
