---
description: Always-on rules for self-hosted Gemma 4 inference, CPU ONNX embeddings, guided JSON schemas, prompt-injection defense, and the Civic Energy cost firewall.
---

# Self-Hosted Inference, Schema & Prompt-Safety Contract

These rules apply unconditionally to all code in `src/District50.AI`, `src/District50.Contracts`, `src/District50.Grains` (`IInferencePoolGrain`), and `tests/District50.Eval.Tests`.

## 1. Zero External LLM APIs (`NFR-03`)

- All generative inference MUST target a private OpenAI-compatible HTTP endpoint configured via `AI:BaseUrl` (default `http://localhost:8000/v1`):
  - **Linux/NVIDIA Prod & Staging:** Self-hosted `vLLM` serving `Gemma 4 E2B` (4-bit QAT) or `Gemma 4 12B` (FP8/AWQ) with `--enable-prefix-caching --max-model-len 16384` and text-only modality mode.
  - **macOS Apple Silicon Local Dev:** Native Metal OpenAI-compatible server (`llama-server` with JSON-schema GBNF grammar or `mlx-lm`) serving `Gemma 4 E2B`.
- Never hardcode external endpoints, cloud API keys, or third-party AI SDKs.

## 2. Gemma 4 Guided Decoding & Thinking-Mode Policy (`NFR-02`)

- **Disable Gemma 4 thinking/reasoning traces (`<|think|>`)** on all routine agent action turns to preserve `P50 200–800 ms` / `P95 < 1,500 ms` latency and clean JSON Schema constrained decoding.
- Every action deliberation call MUST pass the strict **9-branch discriminated `oneOf` JSON Schema** (`START_BUILD`, `PROPOSE_TRADE`, `PROPOSE_ROAD_UPGRADE`, `PITCH_LANDMARK`, `PROPOSE_PLOT_SWAP`, `PROPOSE_ZONING`, `RESPOND_PROPOSAL`, `CAST_VOTE`, `IDLE_SCOUT`) with `"additionalProperties": false` on every object.
- Overnight recaps (`FR-05`) MUST use the separate `OvernightRecapEnvelope` schema.
- **Sampler Visibility Rule:** Because `vLLM` constrained decoding enforces token-level structure without showing JSON Schema `description` fields to the model, **all game rules, canonical blueprint IDs, resource names, coordinate bounds, and allowed actions MUST be stated verbatim in the static cached system prompt**.

## 3. Prefix-Cache-Friendly Prompt Layout

Assemble prompts strictly in static-to-dynamic order so GPU KV prefix cache hit rates exceed `75%` (stretch `> 80%`):
1. **Immutable Static Prefix (System Message):** World rules, 5 Craft Specialties, canonical blueprint catalog IDs/costs, action semantics, and injection-defense instructions. Never interpolate dynamic timestamps, plot numbers, or agent names into this prefix.
2. **Dynamic Suffix (User Message):** Agent persona (`taste_vec` summary — NEVER `private_match_vec`), current inventory/CP/plot state, top-5 retrieved episodic memories, active proposals/escalations, and sanitized `<user_directive>` blocks.

## 4. Locked-In CPU ONNX Embeddings (`FR-04`)

- Embedding model is locked to **`nomic-embed-text-v1.5`** (quantized INT8 ONNX, native `768` dimensions) running on CPU via `Microsoft.ML.OnnxRuntime` so 100% of GPU VRAM stays available for generative KV cache.
- Always prepend **`search_document: `** when embedding stored memories/profiles and **`search_query: `** when embedding retrieval queries, then L2-normalize outputs before storing (`halfvec(768)` in Postgres, `float32[768]` in RAM).

## 5. Prompt-Injection Defense & Content Safety (`NFR-06`)

- Strip model control tokens (`<|...|>`, `<start_of_turn>`, `<end_of_turn>`, system role markers) and cap human steering directives at `280` characters before wrapping them inside `<user_directive id="...">...</user_directive>` tags in the user message.
- Run deterministic safety/profanity filtering on human directives, agent `public_thought`, and `pitch_summary` before broadcasting to spectators (`FR-10`).
- Treat every decoded JSON action as an untrusted proposal validated by `District50.Domain`. Allow **at most 1 retry** with structured validation feedback; a second failure burns `1 CP` and falls back to `IDLE_SCOUT`.

## 6. Civic Energy Cost Firewall (`NFR-07`)

- Enforce `civic_energy = Math.Min(civic_energy + 10, 10)` at `00:00 UTC` (zero rollover).
- Charge `1 CP` for routine actions (`START_BUILD`, `PROPOSE_TRADE`, `PROPOSE_ROAD_UPGRADE`, `RESPOND_PROPOSAL`, `CAST_VOTE`, `IDLE_SCOUT`) and `2 CP` for complex civic actions (`PITCH_LANDMARK`, `PROPOSE_ZONING`, `PROPOSE_PLOT_SWAP`).
- Keep bounded non-CP daily allowances at `<= 3` human directives and `<= 1` overnight recap (`<= 14` inferences/resident/day).
- Execute `0 CP` deterministic pre-filtering on incoming proposals before queuing target LLM deliberation.
