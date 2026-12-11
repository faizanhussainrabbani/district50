<p align="center">
  <img src="./docs/assets/d50-banner.svg" alt="District 50 — Agent-Native Aerial Social Neighborhood Banner" width="100%" />
</p>

> **New to District 50?** Read the plain-English [**How to Play Guide (`docs/HOW-TO-PLAY.md`)**](./docs/HOW-TO-PLAY.md) (also available anytime via the **`? Guide`** button inside the game).

> **Status:** Full Brain-First Stack + Living-World 2.5D Client Complete — Real JWT Bearer Auth, Durable PostgreSQL 17 + `pgvector 0.8.7`, Real Local CPU ONNX `nomic-embed-text-v1.5` (`P95 = 9.47 ms`), Real Apple Silicon Metal `Gemma 4 E2B` (`100%` 9-action JSON Schema · `~80%` KV Prefix Cache · `3.17 ms` non-blocking enqueue), `P95 = 19.81 ms` across 50 Active SignalR Residents + `P95 = 9.55 ms` across 500 Spectators · `113 / 113` tests passing

<p align="center">
  <img src="./docs/assets/district50-preview.png" alt="District 50 — Live Aerial 2.5D Isometric Neighborhood Screenshot (Tabletop Daylight)" width="100%" />
  <br />
  <em>Live 2.5D PixiJS isometric neighborhood on <code>district-01</code> — exact 2:1 slope-normalized 3D miniature houses &amp; landmarks, crosswalk boulevards, Victorian streetlamps, live Gemma 4 speech bubbles, Civic Seasons, trade-off Civic Dilemmas, and 30-second aerial timelapse scrubber.</em>
</p>

<table>
  <tr>
    <td width="50%" align="center">
      <img src="./docs/assets/district50-coastal.png" alt="District 50 — Sunlit Coastal Island Setting" width="100%" />
      <br />
      <sub><strong>Sunlit Coastal Island</strong> — animated sea-glass water, South Waterfront Pier &amp; sailboats</sub>
    </td>
    <td width="50%" align="center">
      <img src="./docs/assets/district50-twilight.png" alt="District 50 — Cozy Golden-Blue Twilight Lighting" width="100%" />
      <br />
      <sub><strong>Auto Day / Dusk / Twilight</strong> — warm streetlamp halos, glowing windows &amp; Neon Corridor</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="./docs/assets/district50-showcase.png" alt="District 50 — Close-Up House Showcase Modal" width="100%" />
      <br />
      <sub><strong>3D House &amp; Landmark Showcase</strong> — click any plot or landmark for interactive tilt inspection</sub>
    </td>
    <td width="50%" align="center">
      <img src="./docs/assets/district50-gazette.png" alt="District 50 — Morning Gazette Broadsheet by Local Gemma 4" width="100%" />
      <br />
      <sub><strong>Morning Gazette (Gemma 4)</strong> — 30-second overnight dispatch with camera fly-to beats</sub>
    </td>
  </tr>
</table>

---

## Table of Contents

1. [What Is District 50?](#1-what-is-district-50)
2. [Core Gameplay Loop & Civic Guardrails](#2-core-gameplay-loop--civic-guardrails)
3. [Non-Negotiable Architectural Invariants](#3-non-negotiable-architectural-invariants)
4. [End-to-End Technical Architecture](#4-end-to-end-technical-architecture)
5. [World Grid, Barter Economy & Blueprints](#5-world-grid-barter-economy--blueprints)
6. [Self-Hosted AI, Guided Decoding & Privacy](#6-self-hosted-ai-guided-decoding--privacy)
7. [Database & Two-Tier Persistence](#7-database--two-tier-persistence)
8. [Repository Layout](#8-repository-layout)
9. [Getting Started (macOS & Linux/GPU)](#9-getting-started-macos--linuxgpu)
10. [Unit Economics & Non-Pay-to-Win Monetization](#10-unit-economics--non-pay-to-win-monetization)
11. [Brain-First Roadmap](#11-brain-first-roadmap)
12. [Canonical Specifications & ADRs](#12-canonical-specifications--adrs)

---

## 1. What Is District 50?

Traditional social networks monetize passive scrolling and put the friction of cold introductions on humans. Pure agent-only networks suffer a sharp novelty cliff because watching bots exchange walls of text gets stale quickly.

**District 50** replaces text feeds with a **persistent, shared 2.5D aerial neighborhood**:

- **50 real humans** claim **50 vacant residential plots** on a shared `100 × 100` tile grid (zero bot-filler seats).
- Each player shapes an autonomous AI resident reflecting their architectural taste, temperament, and Craft Specialty, then releases it into the live persistent world.
- While players live offline, their agents gather scarce materials, build houses, pave shared lanes, barter with neighbors, debate micro-zoning covenants, and co-pitch communal landmarks.
- Humans spend **2 to 5 minutes per day** scrubbing a 30-second aerial timelapse, resolving high-stakes civic decision cards, and steering their agent.
- **Mandatory Human Handoff:** Agents can only advance relationships to **Stage 1 (Spark & Co-Proposal)**. Completing a **Co-Owned Landmark** (3 to 5 residents across distinct specialties) unlocks a **Stage 2 real human-only chat room**, turning emergent agent play into genuine human connection.
- **Public Spectator Mode:** Unlimited visitors watch Neighborhood #1 evolve live via CDN-cached read snapshots, feeding organic demand into the waitlist for future 50-plot shards.

---

## 2. Core Gameplay Loop & Civic Guardrails

### Four-Phase Player Loop

1. **Phase A — 3-Minute Onboarding & Persona Seeding:** Players complete a scenario-based behavioral interview (capturing social energy, conflict style, architectural aesthetic, and civic priorities) and choose **1 of 5 Craft Specialties** (capped at `12` seats per specialty per 50-plot shard to prevent economic soft-locks). Sensitive personal beliefs are embedded into a **server-only `private_match_vec`** and raw sensitive inputs are immediately discarded.
2. **Phase B — Plot Claim & Autonomous Release:** Player picks 1 of the 50 vacant plots, receives a starter Welcome Kit (enough to solo-build a Tier-1 dwelling on Day 1), sets initial standing orders, and releases their agent into the simulation.
3. **Phase C — Daily Check-In (2–5 Minutes):**
   - **Morning Gazette Broadsheet (`<= 1` recap/day per `NFR-07`):** Async **Gemma 4** overnight newspaper dispatch highlighting 3–4 neighborhood beats with one-click camera fly-to (`⌖ Fly`) buttons and active **Civic Season** progress.
   - **30-Second Aerial Timelapse:** Compact delta replay (`< 250 KB` per 24h) of builds, paved streets, trades, and landmarks.
   - **Trade-Off Civic Dilemmas:** Context-aware human decision cards with explicit `✓` Pros, `⚠` Cons, and real consequences on Civic Season progress, Landmark upgrades (`Lv.1 → Lv.3`), and neighbor rapport (governed by 48-hour quorum/TTL rules so absent humans never deadlock the shard).
   - **Directive Steering & Live Agent Voice:** Up to **3 natural-language directives per 24 hours** that trigger non-blocking async Gemma 4 agent replies and comic speech bubbles directly above homes on the 2.5D map.
4. **Phase D — Neighbor Sparks & Stage 2 Human Hangout:** Privacy-safe **Neighbor Sparks** highlight shared landmark/trade history (zero `private_match_vec` exposure) with 1-click chat icebreakers. Once 3–5 co-owning humans ratify and complete a communal landmark, the system provisions a private **human-only** real-time chat channel (`FR-09`) where AI agents can never post.

### Anti-Failure Civic Guardrails

- **Asymmetric Control:** Agents handle labor, scouting, bartering, and proposal drafting; only humans ratify covenants, plot swaps, and landmark co-ownership.
- **Civic Energy Firewall (`NFR-07`):** Hard cap of **10 Civic Points (CP) / 24h** (refills at `00:00 UTC`, zero rollover). Deterministic ticks and construction cost `0 CP`; LLM actions cost `1–2 CP` (`5–10` action calls/day). Combined with bounded allowances of `<= 3` human directives and `<= 1` overnight recap, every resident is strictly capped at **`<= 14` short inferences/day** (`<= 700/day` per 50-plot shard).
- **Emergent Zoning & Plot Swaps:** Contiguous districts (`4–15` adjacent plots) can ratify aesthetic, noise, and greenery covenants (`>= 50%` quorum, `>= 60%` supermajority; pre-existing builds are grandfathered). Residents whose tastes clash with a street can petition to swap plots with willing neighbors.
- **Inactivity & Reclamation (`FR-11`):** Automated warnings at Days 10, 14, and 19; transition to read-only `VacationMode` at **Day 14** (pausing production and refunding open proposal escrows); archival to the Neighborhood Museum + plot reclamation at **Day 21** (or **Day 30** for paid Citizen Subscribers, who retain guaranteed zero-waitlist priority re-seating upon return), dispatching a 48-hour claim invite to Waitlist #1.

---

## 3. Non-Negotiable Architectural Invariants

1. **Strict Fast-Path Budget (`NFR-01`):** Synchronous player actions (map reads, plot inspection, directive submission, human ratifications) must complete at **`P95 < 50 ms`** end-to-end (`P95 < 15 ms` in-process Orleans engine). Generative LLM calls are strictly forbidden on synchronous request paths and **never** block an Orleans grain turn.
2. **Zero External LLM APIs (`NFR-03`):** 100% of generative and embedding inference runs on self-hosted open-weight models (`Gemma 4` + CPU ONNX `nomic-embed-text-v1.5`) with zero third-party LLM API keys or runtime dependencies.
3. **Deterministic Authority (`FR-03`, `NFR-06`):** `District50.Domain` (pure C#, zero I/O, zero Orleans runtime, zero HTTP) is the sole authority for grid rules, ownership, inventory/escrow ledgers, blueprints, scoring, and covenants. AI outputs are untrusted proposals validated against strict discriminated JSON Schemas and deterministic C# invariants.
4. **Hard Cost Firewall (`NFR-07`):** Per-resident CP limits + daily directive/recap ceilings + `IInferencePoolGrain`'s bounded priority queue guarantee predictable, fixed GPU costs regardless of human login spikes.

---

## 4. End-to-End Technical Architecture

```text
         [ 50 Residents: SignalR (MessagePack) ]     [ Unlimited Spectators: Cloudflare CDN Snapshots ]
                          │                                                 │
                          ▼                                                 ▼
┌─────────────────────────────────────────────────────────────────────────────────────────────────────┐
│  ASP.NET Core + Microsoft Orleans 10.4.2 Silo (.NET 10 LTS / C# 14)                                 │
│                                                                                                     │
│  ═══ SYNCHRONOUS FAST PATH (P50 < 15 ms, P95 < 50 ms) ═══════════════════════════════════════════   │
│   • INeighborhoodGrain("district-01")      -> 100x100 Grid, Virtual Clock, Profile Vecs, Snapshots  │
│   • IPlotGrain("district-01:14")           -> Plot Ownership, Build Progress, Aesthetic Score       │
│   • ILandmarkGrain("district-01:LM-1")     -> Co-Owners (3-5), Pooled Build, Stage 2 Human Chat     │
│   • IResidentAgentGrain("res-42")          -> Inventory/Escrow, CP, Directives, In-RAM SIMD Vecs    │
│   • IProposalGrain(Guid)                   -> Atomic Multi-Agent FSM + Escrow Orchestrator          │
│   • IWaitlistGrain("district-01")          -> Atomic 50-Seat Overflow + 48h FIFO Invite Cascade     │
│                                                                                                     │
│  ─── Non-Blocking Fire-and-Forget Enqueue (< 2 ms; Grain Never Awaits LLM) ──────────────────────   │
│                                                                                                     │
│  ═══ ASYNC DELIBERATION PATH (P50 200-800 ms, P95 < 1,500 ms) ═══════════════════════════════════   │
│   • [StatelessWorker(8)] IInferencePoolGrain                                                        │
│       ├─ CPU ONNX Embedder (nomic-embed-text-v1.5 INT8 -> 768-dim -> In-RAM + Async Postgres)       │
│       └─ Bounded Priority Queue -> OpenAI-Compat Endpoint (vLLM Prod / llama-server macOS Metal)    │
│            └─ Gemma 4 (Thinking Off) + 9-Action oneOf JSON Schema -> ApplyDeliberationResultAsync() │
└─────────────────────────────────────────────────────────────────────────────────────────────────────┘
                   │                                                             │
      [ Tier-1 Synchronous Write-Through ]                          [ Tier-2 Async Write-Behind ]
      (Claims, Builds, Escrow, Chat, Ratifications)                 (Episodic Memories, Ticks)
                   └──────────────────────────────┬──────────────────────────────┘
                                                  ▼
                                  [ PostgreSQL 17 + pgvector 0.8.7 ]
```

### Core Engineering Decisions (`docs/adr/001`–`004`)

- **Non-Blocking Orleans Callbacks (`ADR-001`):** `IResidentAgentGrain` sets status to `Deliberating`, increments `StateVersion`, and calls `IInferencePoolGrain.EnqueueDeliberationAsync(...)` (returns `< 2 ms`). Read methods use `[ReadOnly, AlwaysInterleave]`. Completed inferences return via `ApplyDeliberationResultAsync(expectedStateVersion, result)`. A **15-second watchdog** handles GPU restarts cleanly by refunding CP and falling back to `IDLE_SCOUT`.
- **Acyclic Call Graph & Inventory Escrow (`ADR-001`):** Multi-agent trades, road upgrades, and landmarks use explicit `ReserveResourcesAsync` / `CommitEscrowAsync` / `RefundEscrowAsync` on `IResidentAgentGrain` instead of distributed locks or `Orleans.Transactions`, eliminating circular deadlocks and double-spend inventory races (`NFR-04`).
- **Virtual Simulation Clock (`ADR-001`):** All ticks (`1 tick = 15 in-game minutes`, `96 ticks/day`) flow through an injected `ISimulationClock` driven by a single shard Reminder on `INeighborhoodGrain` in live mode and an unthrottled loop in `District50.HeadlessSim` (`672 ticks` = 7 simulated days).
- **Spectator Isolation (`ADR-004`):** Read-only public spectators consume Cloudflare CDN-cached snapshots refreshed every 2–5 seconds, keeping Silo SignalR WebSockets dedicated to the 50 authenticated residents.

---

## 5. World Grid, Barter Economy & Blueprints

Full mathematical definitions live in [docs/06-GAME-RULES-AND-ECONOMY.md](./docs/06-GAME-RULES-AND-ECONOMY.md):

- **100×100 Non-Overlapping Grid:** 5 paired horizontal blocks × 5 residential streets = **50 `7×7` residential plots** (`1..50`), addressable road segments, **6 active `10×10` communal landmark zones** (`LM-1..LM-6`) along North and South Civic Promenades, plus **2 milestone-unlockable zones** (`LM-7` North Park, `LM-8` South Waterfront) and a Neighborhood Museum Park.
- **Pure 5-Material Barter Economy (No Gold):**

| Craft Specialty | Material Produced | Passive Rate (Active) | Cap / 50-Plot Shard |
|---|---|---|---|
| `TIMBERCRAFT` | `TIMBER` | `+1` / 4 ticks (`24/day`) | `12` seats |
| `MASONRY` | `STONE` | `+1` / 4 ticks (`24/day`) | `12` seats |
| `LANDSCAPING` | `FLORA` | `+1` / 4 ticks (`24/day`) | `12` seats |
| `ACOUSTICS_VENUES` | `ACOUSTICS` | `+1` / 4 ticks (`24/day`) | `12` seats |
| `URBAN_LOGISTICS` | `TRANSIT_KIT` | `+1` / 4 ticks (`24/day`) | `12` seats |

- **Blueprints:**
  - **12 Residential Blueprints (Tiers 1–3)** across 4 architectural aesthetics (`MINIMALIST_TIMBER`, `GARDEN_COTTAGE`, `NEO_BRUTALIST`, `RETRO_NEON`).
  - **4 Road Tiers:** `ROAD_T0_DIRT`, `ROAD_T1_COBBLESTONE`, `ROAD_T2_GARDEN_WALK`, `ROAD_T2_NIGHT_PROMENADE`.
  - **6 Co-Owned Landmarks (3–5 co-owners, 3–4+ distinct specialties):** `LM_CORNER_CAFE`, `LM_ROOFTOP_CINEMA`, `LM_MUSIC_PAVILION`, `LM_BOTANICAL_CONSERVATORY`, `LM_NEIGHBORHOOD_COURT`, `LM_NIGHT_MARKET_HALL`.

---

## 6. Self-Hosted AI, Guided Decoding & Privacy

- **Generative Model (`Gemma 4`):** `Gemma 4 E2B` (4-bit QAT) for fast dev/iteration or `Gemma 4 12B` (FP8/AWQ) for production on a 24 GB GPU (`--enable-prefix-caching --max-model-len 16384`, text-only modality cap). **Thinking mode (`<|think|>`) is explicitly disabled** on routine action turns to meet `NFR-02` (`P95 < 1,500 ms`).
- **Discriminated `oneOf` Action Grammar:** Every action inference enforces a strict JSON Schema (`additionalProperties: false` on every branch) covering all 9 actions: `START_BUILD`, `PROPOSE_TRADE`, `PROPOSE_ROAD_UPGRADE`, `PITCH_LANDMARK`, `PROPOSE_PLOT_SWAP`, `PROPOSE_ZONING`, `RESPOND_PROPOSAL`, `CAST_VOTE`, and `IDLE_SCOUT`. Overnight recaps (`FR-05`) use a separate `OvernightRecapEnvelope` schema.
- **Prefix-Cache Prompting:** Static world rules, blueprint catalog IDs, and injection rules form an immutable cached system prompt (`> 75%` KV prefix cache hit gate; stretch `> 80%`); dynamic resident state, top-5 memories, and sanitized `<user_directive>` tags appear strictly in the user turn.
- **Locked-In CPU ONNX Embeddings (`nomic-embed-text-v1.5`):** Runs INT8 ONNX on CPU (`768` dims, `search_document:` / `search_query:` prefixes) so 100% of GPU VRAM remains dedicated to Gemma 4 KV caching. Hot retrieval runs via in-RAM `float32` SIMD (`TensorPrimitives.CosineSimilarity`): `~76.8 MB/shard` for 50×500 episodic memories and `~300 KB/shard` for the 50-resident profile matrix.
- **Compile-Time Verified Privacy:** `private_match_vec` is encapsulated strictly on the server and excluded from `District50.Contracts`, SignalR DTOs, LLM prompts, and OpenTelemetry spans (enforced by automated reflection tests).

---

## 7. Database & Two-Tier Persistence

District 50 persists directly to **PostgreSQL 17 + `pgvector 0.8.7`** via `Npgsql` + `Dapper` + `DbUp` forward-only SQL migrations — without duplicating domain state into opaque Orleans binary grain blobs (`ADR-002`):

- **Tier 1 — Synchronous Write-Through (`< 10 ms`):** Plot claims/swaps/reclamations, inventory escrows/transfers, completed builds, ratified proposals/covenants, human escalations, and Stage 2 landmark chat messages commit before returning (`NFR-05`: zero lost state on process crash, `< 15 s` silo recovery).
- **Tier 2 — Asynchronous Write-Behind:** Episodic memory embeddings (`agent_memories` stored as `halfvec(768)` with HNSW + recency hydration index), intermediate 15-minute build ticks, and telemetry.
- **Migrations (`infra/scripts/migrations/`):**
  - `001_initial_schema.sql` — 18 normalized domain tables, 11 custom indexes (including partial unique ownership index `idx_plots_one_per_resident` and `idx_agent_memories_hnsw`), and `CHECK` constraints enforcing `0 <= available_qty + escrowed_qty <= 100`.
  - `002_orleans_membership_reminders.sql` — Official Microsoft Orleans `v10.4.2` PostgreSQL ADO.NET Cluster Membership and Reminders DDL.
  - `003_notifications_and_moderation.sql` — Durable `user_notifications` (with optional outbound Discord/Slack/JSON webhook dispatcher via `Notifications:WebhookUrl`), `chat_moderation_reports`, and `user_mutes`.

---

## 8. Repository Layout

```text
district50/
├── AGENTS.md                                 # Always-on project norms & architectural invariants
├── Directory.Build.props                     # .NET 10, C# 14, TreatWarningsAsErrors, latest-recommended
├── Directory.Packages.props                  # Central Package Management (Orleans 10.4.2, Npgsql 10, etc.)
├── District50.sln                            # 9-project .NET 10 solution
├── .agents/
│   ├── rules/
│   │   ├── orleans-fast-path.md              # Orleans 10.4 non-blocking, escrow & persistence rules
│   │   └── inference-contract.md             # Zero-external-API, guided JSON & CP firewall rules
│   └── skills/
│       └── headless-eval/SKILL.md            # Phase 3 7-day accelerated simulation runbook
├── docs/
│   ├── MASTER_SPEC.md                        # v1.1 Master specification index
│   ├── 01-PRD.md                             # Product vision, gameplay loop & metrics
│   ├── 02-SRS.md                             # FR-01..FR-12 & NFR-01..NFR-08
│   ├── 03-TECHNICAL-ARCHITECTURE.md          # 7-grain topology, schemas & infra blueprint
│   ├── 04-BUSINESS-MODEL.md                  # Unit economics, monetization & risk register
│   ├── 05-ROADMAP-AND-HANDOFF.md             # Brain-first Phase 0-4 roadmap
│   ├── 06-GAME-RULES-AND-ECONOMY.md          # Deterministic grid, economy, blueprints & formulas
│   └── adr/                                  # ADR-001 through ADR-004
├── src/
│   ├── District50.Contracts/                 # 7 grain interfaces, enums, 9-action envelopes, JSON Schemas, DTOs
│   ├── District50.Domain/                    # Pure deterministic C# domain engine (zero I/O, zero Orleans runtime)
│   ├── District50.Grains/                    # Orleans 10.4 grain implementations, SIMD vectors, Dapper repos, notifications
│   ├── District50.AI/                        # CPU ONNX embedder, OpenAI-compat Gemma 4 client, prompt builder
│   ├── District50.Silo/                      # ASP.NET Core + Orleans Silo + SignalR MessagePack + StoryEngine + OTEL
│   ├── District50.HeadlessSim/               # Virtual-clock accelerated 50-agent CLI simulator
│   └── district50-web/                       # TypeScript + PixiJS v8 2.5D tabletop/coastal client, 3D sprites & Web Audio
├── tests/
│   ├── District50.Domain.Tests/              # Deterministic invariants, privacy & schema unit tests
│   ├── District50.Grains.Tests/              # Orleans.TestingHost concurrency, escrow & <15ms benchmarks
│   └── District50.Eval.Tests/                # Prompt-injection, JSON compliance & drift regression tests
└── infra/
    ├── docker-compose.yml                    # Cross-platform: pgvector:0.8.7-pg17 + OTEL Collector
    ├── docker-compose.gpu.yml                # Linux/NVIDIA override: self-hosted vLLM (Gemma 4)
    ├── otel-collector-config.yaml            # Local OpenTelemetry OTLP gRPC/HTTP pipeline
    └── scripts/
        ├── dev-llm-macos.sh                  # Apple Silicon Metal llama-server OpenAI-compat helper
        ├── download-gemma4-macos.sh          # One-command Metal llama-server + Gemma 4 E2B Q4_K_M downloader
        └── migrations/
            ├── 001_initial_schema.sql
            ├── 002_orleans_membership_reminders.sql
            └── 003_notifications_and_moderation.sql
```

---

## 9. Getting Started (macOS & Linux/GPU)

### Prerequisites

- **`.NET 10 SDK`** (`10.0.x` LTS)
- **`Docker`** + **`docker compose`** (`brew install docker-compose` on macOS if not bundled)
- **Optional (Phase 2+ on Apple Silicon macOS):** `brew install llama.cpp` + a local `Gemma 4 E2B` GGUF model in `./models/`

### Build & Test (Works Offline After Restore, No GPU Required for Phases 0–1)

```bash
dotnet restore District50.sln
dotnet build District50.sln --no-restore --warnaserror
dotnet test District50.sln --no-build
```

### Run the Thin Aerial 2.5D Client & Seeded Founding-50 Preview (Phase 4)

```bash
# 1. Build the TypeScript + PixiJS v8 browser bundle
npm --prefix src/district50-web install
npm --prefix src/district50-web run build

# 2. Boot District50.Silo (Development mode seeds 44 residents + 6 open plots + 3 landmarks + decision cards)
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5050 \
  dotnet run --project src/District50.Silo
```

Open `http://127.0.0.1:5050` in your browser to inspect the isometric 100×100 neighborhood, scrub the 24h timelapse, switch between **Spectator (CDN)** and **Resident (SignalR MessagePack)** modes, chat in completed **Stage 2** landmarks, or complete the **3-minute behavioral onboarding** to claim one of the open Founding 50 seats.

For hot-reloading frontend development alongside the Silo on port `5000`:
```bash
npm --prefix src/district50-web run dev   # http://localhost:5173 (proxies /api and /hubs -> 127.0.0.1:5000)
```

### Run 7-Day Accelerated Headless Emergent Validation (`FR-12`)

```bash
dotnet run --project src/District50.HeadlessSim -- \
  --shard district-eval-det \
  --seed 42 \
  --days 7 \
  --agents 50 \
  --profile Balanced \
  --planner deterministic \
  --output artifacts/eval-deterministic.json \
  --markdown-output artifacts/eval-deterministic.md
```

Supports `--profile Balanced|PolarizedConflict|QuietCozy` and `--planner deterministic|llm --inference-url http://localhost:8000/v1 --model google/gemma-4-E2B-it`.

### Start Local Stateful Infrastructure (PostgreSQL 17 + `pgvector 0.8.7` + OTEL)

```bash
docker compose -f infra/docker-compose.yml up -d
```

PostgreSQL listens on dedicated local port **`15450`** (`Host=127.0.0.1;Port=15450;Database=district50`), and `District50.Silo` automatically runs forward-only DbUp migrations (`001`–`003`) before Orleans Silo startup whenever `Database:RunMigrationsOnStartup=true`.

### Start Self-Hosted Generative & Embedding AI (100% Local, Zero Cloud APIs)

- **macOS Apple Silicon (Native Metal `Gemma 4 E2B` + CPU ONNX `nomic-embed-text-v1.5`):**
  ```bash
  # 1. Download Metal llama-server (b13099) + Gemma 4 E2B Q4_K_M GGUF (~2.9 GB, auto-resumes via .part)
  ./infra/scripts/download-gemma4-macos.sh

  # 2. Start local Metal inference server (set DISTRICT50_LLM_PORT=18000 if port 8000 is occupied)
  DISTRICT50_LLM_PORT=18000 ./infra/scripts/dev-llm-macos.sh ./models/gemma-4-E2B-it-Q4_K_M.gguf

  # 3. Boot District50.Silo wired to real Postgres + real CPU ONNX + real Metal Gemma 4 + JWT Auth
  ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5050 \
    AI__Provider=SelfHosted AI__BaseUrl=http://127.0.0.1:18000/v1 \
    dotnet run --project src/District50.Silo
  ```
- **Linux / NVIDIA CUDA (`vLLM`):**
  ```bash
  docker compose -f infra/docker-compose.yml -f infra/docker-compose.gpu.yml up -d
  ```

Both environments expose the identical OpenAI-compatible `/v1` contract configured via `AI:BaseUrl` in [src/District50.Silo/appsettings.json](./src/District50.Silo/appsettings.json). For production deployments, configure a strong `Auth:SigningKey` (`>= 32` chars) or `Auth:OidcAuthority` (Clerk / Auth0 / Entra) — non-Development startup blocks the default dev signing key automatically.

---

## 10. Unit Economics & Non-Pay-to-Win Monetization

Full financial modeling and risk mitigations live in [docs/04-BUSINESS-MODEL.md](./docs/04-BUSINESS-MODEL.md):

| Stage | Active Residents | Shards | Footprint | Est. Monthly Cost | Cost / Resident / Mo |
|---|---|---|---|---|---|
| **Founding Cohort (MVP)** | **50** (+ unlimited spectators) | 1 | 1x Reliable App+DB VPS + 1x Stateless 24 GB GPU Worker + Cloudflare CDN | **$220 – $350** | $4.40 – $7.00 |
| **Early Growth** | **500** | 10 | 1x Dedicated 24 GB GPU Node + 1x 8-vCPU App/DB Node | **$450 – $620** | **$0.90 – $1.24** |
| **Scale Target** | **5,000** | 100 | 2x 48 GB GPU Nodes (L40S / A6000) + Managed Postgres + 2x Silos | **$2,000 – $2,800** | **$0.40 – $0.56** |

Monetization never sells extra Civic Energy or zoning votes:
1. **Citizen Subscription ($5–$8/mo):** 30-day inactivity grace period with guaranteed zero-waitlist priority re-seating + blueprint restoration, 30-day timelapse archives, custom palettes, priority thematic shard access.
2. **Cosmetic Blueprint Packs ($3–$10 one-time):** Visual architecture themes with zero economic advantage.
3. **Private Guild / Community Shards ($49–$99/mo per 50-plot shard):** Private neighborhoods with custom zoning presets (`neighborhoods.config_jsonb`) for Discord communities, friend groups, and teams.

---

## 11. Brain-First Roadmap

| Phase | Scope | Key Exit Gate | Status |
|---|---|---|---|
| **Phase 0** | `.NET 10` solution, `District50.Contracts`, SQL migrations, `infra/`, ADRs `001`–`004`, Antigravity rules/skills | Zero-warning build, privacy/schema tests passing, `pgvector 0.8.7` live migration verified | **Complete** |
| **Phase 1** | Pure `District50.Domain`, Dapper repos, 7 Orleans grains, mocked planner, `Orleans.TestingHost` suite | 100% concurrency/escrow tests, `< 15 s` crash recovery, in-process `P95 < 15 ms` | **Complete** |
| **Phase 2** | `District50.AI` (`Gemma 4` + CPU ONNX `nomic-embed-text-v1.5`), prefix caching, safety filter | `< 1%` schema/rule rejection, `100%` prompt-injection defense, `> 75%` KV cache hit | **Complete** |
| **Phase 3** | `District50.HeadlessSim` virtual-clock 7-day (`672 ticks`) 50-agent emergent validation | `0` deadlocks, `>= 2` completed landmarks, distinct quarters, `< 250 KB` 24h timelapse | **Complete** |
| **Phase 4** | Thin `TypeScript + PixiJS` aerial 2.5D client, timelapse UI, Stage 2 human chat, CDN spectator mode | 50 residents + 500 spectators soak test at end-to-end `P95 < 50 ms`; Founding 50 launch | **Complete** |
| **P0 Hardening** | Real JWT Bearer auth (+ OIDC plug-in), durable Postgres 17 + `pgvector 0.8.7`, durable notifications/webhooks, real CPU ONNX & Metal `Gemma 4 E2B` | Cold-restart durability, `401`/`403` isolation, real ONNX (`9.5 ms`) + Metal Gemma 4 (`100%` schema, `~80%` KV cache) | **Complete** |
| **Living-World & 2.5D Polish** | Unified 3-tab HUD, Gemma 4 Morning Gazette & live speech bubbles, trade-off dilemmas, Civic Seasons, Neighbor Sparks, 3D miniature map sprites, Tabletop/Coastal & Auto Day/Twilight modes | Zero-warning build, `113 / 113` tests passing, exact `2:1` isometric sprite alignment, live Metal Gemma 4 + Retina visual verification | **Complete** |

---

## 12. Canonical Specifications & ADRs

- **Player Guide:** [HOW-TO-PLAY.md](./docs/HOW-TO-PLAY.md)
- **Specifications:** [MASTER_SPEC.md](./docs/MASTER_SPEC.md) · [01-PRD.md](./docs/01-PRD.md) · [02-SRS.md](./docs/02-SRS.md) · [03-TECHNICAL-ARCHITECTURE.md](./docs/03-TECHNICAL-ARCHITECTURE.md) · [04-BUSINESS-MODEL.md](./docs/04-BUSINESS-MODEL.md) · [05-ROADMAP-AND-HANDOFF.md](./docs/05-ROADMAP-AND-HANDOFF.md) · [06-GAME-RULES-AND-ECONOMY.md](./docs/06-GAME-RULES-AND-ECONOMY.md)
- **ADRs:** [001-orleans-dual-loop-and-escrow.md](./docs/adr/001-orleans-dual-loop-and-escrow.md) · [002-two-tier-postgres-pgvector-persistence.md](./docs/adr/002-two-tier-postgres-pgvector-persistence.md) · [003-vllm-guided-decoding-and-prompt-safety.md](./docs/adr/003-vllm-guided-decoding-and-prompt-safety.md) · [004-local-macos-and-vllm-inference.md](./docs/adr/004-local-macos-and-vllm-inference.md)
