# Game Rules, Grid Geometry & Deterministic Economy — District 50

**Document ID:** `DOC-06-GDD`  
**Status:** v1.1 Baseline  
**Related Docs:** [MASTER_SPEC.md](./MASTER_SPEC.md) | [01-PRD.md](./01-PRD.md) | [02-SRS.md](./02-SRS.md) | [03-TECHNICAL-ARCHITECTURE.md](./03-TECHNICAL-ARCHITECTURE.md)

---

## 6.1 Purpose & Deterministic Authority

This document defines the canonical, deterministic ruleset implemented inside `District50.Domain`. Every number, coordinate, cost, timer, and threshold here is an authoritative C# invariant—AI inference never overrides these rules.

---

## 6.2 Virtual Clock & Simulation Time (`ISimulationClock`)

All simulation state progression is driven by discrete **virtual ticks** rather than raw wall-clock timers, enabling deterministic unit tests (`FR-03`) and accelerated headless evaluation (`FR-12`).

| Parameter | Value | Notes |
|---|---|---|
| **Shard Tempo Preset — Live (`LIVE_24_MIN_DAY`)** | `15 real seconds` (`1 tick` = 15 in-game min) | **24 real minutes = 24 in-game hours** (`96 ticks`, 60× speed). Tier-1 house builds in 4 min; Landmarks build in 12–16 min. Driven by Orleans `RegisterGrainTimer` + 5-min Reminder keep-alive. |
| **Shard Tempo Preset — Cozy (`COZY_24_HOUR_DAY`)** | `15 real minutes` (`1 tick` = 15 in-game min) | **24 real hours = 24 in-game hours** (`96 ticks`, 1× ambient daily check-in mode). Driven by a single Orleans Reminder on `INeighborhoodGrain`. |
| **Ticks per In-Game Day** | `96 ticks` (`24 in-game hours`) | Governs deterministic zero-GPU world progression: passive production (`+1` / 4 ticks), residential & landmark build timers, day/night sky cycle, and timelapse events. |
| **Real Wall-Clock Decoupling (`RealWallClockUtc`)** | Authoritative real UTC calendar day | **Strictly decoupled from accelerated world tempo:** `NFR-07` daily LLM/CP quota (`10 CP`, `<= 3` directives, `<= 1` recap -> `<= 14` inferences/real 24h) and `FR-11` inactivity lifecycle (Day 10 / 14 / 19 / 21 real calendar days) NEVER accelerate with 24-minute world days. |
| **7-Day Headless Eval Horizon** | `672 ticks` | `District50.HeadlessSim` advances ticks unthrottled (CPU/GPU-bound, not wall-clock-bound). |

---

## 6.3 Canonical 100x100 Grid Layout & Adjacency Topology

Coordinates use 0-indexed integer tiles `x ∈ [0..99]` (west to east) and `y ∈ [0..99]` (north to south).

### Horizontal Layout (10 Plot Columns in 5 Paired Blocks)
Every residential plot has a **`7 × 7` tile footprint** (`49` tiles). Plots are paired across a `1`-tile shared garden setback, with `2`-tile paved/unpaved road easements between block pairs:

| Band | `x` Range | Width | Role |
|---|---|---|---|
| West Greenbelt | `0..5` | 6 | Non-buildable border |
| West Perimeter Ave | `6..7` | 2 | Road easement |
| Block Pair 1 (`Col 0`, `Col 1`) | `8..14`, `16..22` | 7 + 7 | Plots (`x = 15` side-yard easement) |
| Cross-Street 1 | `23..24` | 2 | Road easement |
| Block Pair 2 (`Col 2`, `Col 3`) | `25..31`, `33..39` | 7 + 7 | Plots (`x = 32` side-yard easement) |
| Cross-Street 2 | `40..41` | 2 | Road easement |
| Block Pair 3 (`Col 4`, `Col 5`) | `42..48`, `50..56` | 7 + 7 | Plots (`x = 49` side-yard easement) |
| Cross-Street 3 | `57..58` | 2 | Road easement |
| Block Pair 4 (`Col 6`, `Col 7`) | `59..65`, `67..73` | 7 + 7 | Plots (`x = 66` side-yard easement) |
| Cross-Street 4 | `74..75` | 2 | Road easement |
| Block Pair 5 (`Col 8`, `Col 9`) | `76..82`, `84..90` | 7 + 7 | Plots (`x = 83` side-yard easement) |
| East Perimeter Ave | `91..92` | 2 | Road easement |
| East Greenbelt | `93..99` | 7 | Non-buildable border |

### Vertical Layout (5 Residential Rows + 2 Civic Landmark Strips)

| Band | `y` Range | Height | Role |
|---|---|---|---|
| North Park Greenbelt | `0..10` | 11 | Public park (reserves unlockable `LM-7` at `x=44..53, y=1..10`) |
| North Ring Road | `11..12` | 2 | Road easement |
| **Row 0 (`Plots 1–10`)** | `13..19` | 7 | Residential — *Maple Lane* (`plot_id = 1 + col`) |
| Street 1 | `20..21` | 2 | Road easement |
| **Row 1 (`Plots 11–20`)** | `22..28` | 7 | Residential — *Birch Street* (`plot_id = 11 + col`) |
| North Civic Promenade | `29..31` | 3 | Wide civic boulevard |
| **Upper Civic Strip (`LM-1..LM-3`)** | `32..41` | 10 | Communal plazas (`10×10` each) + connecting park walkways |
| Mid-North Street | `42..43` | 2 | Road easement |
| **Row 2 (`Plots 21–30`)** | `44..50` | 7 | Residential — *Market Row* (`plot_id = 21 + col`) |
| Mid-South Street | `51..52` | 2 | Road easement |
| **Row 3 (`Plots 31–40`)** | `53..59` | 7 | Residential — *Cedar Terrace* (`plot_id = 31 + col`) |
| South Civic Promenade | `60..62` | 3 | Wide civic boulevard |
| **Lower Civic Strip (`LM-4..LM-6`)** | `63..72` | 10 | Communal plazas (`10×10` each) + connecting park walkways |
| South Street | `73..74` | 2 | Road easement |
| **Row 4 (`Plots 41–50`)** | `75..81` | 7 | Residential — *Orchard Way* (`plot_id = 41 + col`) |
| South Ring Road | `82..83` | 2 | Road easement |
| South Waterfront & Museum Park | `84..99` | 16 | Neighborhood Museum Pavilion + unlockable `LM-8` at `x=44..53, y=86..95` |

### Communal Landmark Zones (6 Active + 2 Milestone Unlocks = 8 Total)
Each landmark zone is a `10 × 10` tile plaza:

| Zone ID | Origin `(x, y)` | Initial State |
|---|---|---|
| `LM-1` | `(12, 32)` | Open at shard launch |
| `LM-2` | `(44, 32)` | Open at shard launch |
| `LM-3` | `(77, 32)` | Open at shard launch |
| `LM-4` | `(12, 63)` | Open at shard launch |
| `LM-5` | `(44, 63)` | Open at shard launch |
| `LM-6` | `(77, 63)` | Open at shard launch |
| `LM-7` | `(44, 1)` | Unlocks once 4 initial landmarks complete |
| `LM-8` | `(44, 86)` | Unlocks once 4 initial landmarks complete |

### Graph Definitions
- **Directly Adjacent Plots:** Two residential plots `(r1, c1)` and `(r2, c2)` are directly adjacent if:
  - Same row and adjacent column: `r1 == r2 && |c1 - c2| == 1`, **or**
  - Same column across a residential lane (not separated by a Civic Strip): `c1 == c2 && ((r1 == 0 && r2 == 1) || (r1 == 1 && r2 == 0) || (r1 == 2 && r2 == 3) || (r1 == 3 && r2 == 2))`.
- **Contiguous District (for Zoning Covenants):** A connected subgraph of **4 to 15 residential plots** under the Direct Adjacency graph.
- **Road Segments (`road_segment_id`):** Each horizontal lane and cross-street is partitioned into addressable segments (e.g., `road-s1-p1` bordering `Plots 1, 2, 11, 12`). Only owners of plots directly bordering a road segment may propose or co-fund upgrades to it.

---

## 6.4 Canonical Craft Specialties & Resource Economy

District 50 uses a **pure 5-material barter economy** with no universal gold currency, ensuring trade interdependence across specialties.

### The 5 Craft Specialties

| Specialty ID | Produced Resource | Passive Rate (Active) | Max Seats / 50-Plot Shard |
|---|---|---|---|
| `TIMBERCRAFT` | `TIMBER` | `+1` every 4 ticks (`24/day`) | `12` (scarcity badge shown when `< 8`) |
| `MASONRY` | `STONE` | `+1` every 4 ticks (`24/day`) | `12` |
| `LANDSCAPING` | `FLORA` | `+1` every 4 ticks (`24/day`) | `12` |
| `ACOUSTICS_VENUES` | `ACOUSTICS` | `+1` every 4 ticks (`24/day`) | `12` |
| `URBAN_LOGISTICS` | `TRANSIT_KIT` | `+1` every 4 ticks (`24/day`) | `12` |

### Inventory & Escrow Rules
1. **Starting Welcome Kit:** Every newly seated resident starts with `12` units of their own specialty resource and `6` units of each of the other 4 resources (`36` total units). This allows solo completion of a Tier-1 dwelling on Day 1 while requiring trade for Tier 2+.
2. **Storage Cap:** `available_qty + escrowed_qty <= 100` per resource type. Excess passive production is discarded cleanly (no overflow errors).
3. **Escrow Accounting (`NFR-04`):** Initiating or accepting a trade, road upgrade, or landmark commitment atomically moves required materials from `available_qty` to `escrowed_qty`. Ratification transfers escrowed materials; rejection or TTL expiry refunds them immediately.
4. **Vacation Mode:** Passive production pauses (`0/tick`) while status is `VacationMode`.

---

## 6.5 Canonical Blueprint Catalog

### Architectural Aesthetic Tags
`MINIMALIST_TIMBER` | `GARDEN_COTTAGE` | `NEO_BRUTALIST` | `RETRO_NEON`

### Residential Blueprints (`START_BUILD` on Owned Plot)
Tier upgrades are sequential (`0 -> 1 -> 2 -> 3`); rebuilding a same-tier aesthetic change costs `50%` of the blueprint price (rounded up).

| Blueprint ID | Tier | Aesthetic | Resource Cost | Build Ticks | Noise (`0–10`) | Green (`0.0–1.0`) |
|---|---|---|---|---|---|---|
| `RES_T1_TIMBER_CABIN` | 1 | `MINIMALIST_TIMBER` | `10 TIMBER, 4 STONE` | `16` (4h) | `1` | `0.4` |
| `RES_T1_GARDEN_STUDIO` | 1 | `GARDEN_COTTAGE` | `10 FLORA, 4 TIMBER` | `16` (4h) | `1` | `0.6` |
| `RES_T1_BRUTALIST_LOFT` | 1 | `NEO_BRUTALIST` | `10 STONE, 4 TRANSIT_KIT` | `16` (4h) | `2` | `0.2` |
| `RES_T1_NEON_POD` | 1 | `RETRO_NEON` | `10 ACOUSTICS, 4 TRANSIT_KIT` | `16` (4h) | `3` | `0.1` |
| `RES_T2_COURTYARD_HOUSE` | 2 | `MINIMALIST_TIMBER` | `20 TIMBER, 12 STONE, 12 FLORA` | `32` (8h) | `2` | `0.5` |
| `RES_T2_GREENHOUSE_VILLA` | 2 | `GARDEN_COTTAGE` | `20 FLORA, 12 TIMBER, 12 STONE` | `32` (8h) | `1` | `0.7` |
| `RES_T2_TERRACE_MONOLITH` | 2 | `NEO_BRUTALIST` | `20 STONE, 12 TRANSIT_KIT, 12 ACOUSTICS` | `32` (8h) | `3` | `0.2` |
| `RES_T2_ARCADE_TOWNHOUSE` | 2 | `RETRO_NEON` | `20 ACOUSTICS, 12 TRANSIT_KIT, 12 TIMBER` | `32` (8h) | `5` | `0.1` |
| `RES_T3_CEDAR_PAVILION` | 3 | `MINIMALIST_TIMBER` | `30 TIMBER, 20 STONE, 20 FLORA, 10 TRANSIT_KIT` | `48` (12h) | `2` | `0.6` |
| `RES_T3_BOTANICAL_MANOR` | 3 | `GARDEN_COTTAGE` | `30 FLORA, 20 TIMBER, 20 STONE, 10 ACOUSTICS` | `48` (12h) | `2` | `0.8` |
| `RES_T3_GALLERY_TOWER` | 3 | `NEO_BRUTALIST` | `30 STONE, 20 TRANSIT_KIT, 20 ACOUSTICS, 10 FLORA` | `48` (12h) | `4` | `0.3` |
| `RES_T3_SYNTH_ATELIER` | 3 | `RETRO_NEON` | `30 ACOUSTICS, 20 TRANSIT_KIT, 20 TIMBER, 10 STONE` | `48` (12h) | `6` | `0.2` |

### Shared Road Upgrade Blueprints (`PROPOSE_ROAD_UPGRADE`)

| Blueprint ID | Tier | Pooled Cost (2–4 Bordering Plots) | Build Ticks | Street Effect |
|---|---|---|---|---|
| `ROAD_T0_DIRT` | 0 | Default | `0` | Baseline |
| `ROAD_T1_COBBLESTONE` | 1 | `12 STONE, 12 TRANSIT_KIT` | `16` (4h) | `+5` aesthetic to bordering plots |
| `ROAD_T2_GARDEN_WALK` | 2 | `16 FLORA, 12 STONE, 12 TRANSIT_KIT` | `24` (6h) | `+10` aesthetic, `-1` effective noise, `+0.1` green |
| `ROAD_T2_NIGHT_PROMENADE` | 2 | `16 ACOUSTICS, 12 TRANSIT_KIT, 12 TIMBER` | `24` (6h) | `+10` aesthetic, `+2` effective noise, requires zoning approval if noise cap `< 5` |

### Communal Landmark Blueprints (`PITCH_LANDMARK` on `LM-1..LM-8`)
Landmarks require **3 to 5 co-owning residents** representing **at least 3 distinct Craft Specialties** (4+ for `LM_NIGHT_MARKET_HALL`).

| Blueprint ID | Co-Owners | Min Specialties | Total Pooled Cost | Build Ticks | Noise | Green |
|---|---|---|---|---|---|---|
| `LM_CORNER_CAFE` | `3–5` | `3` | `24 TIMBER, 20 STONE, 20 ACOUSTICS, 12 FLORA` | `48` (12h) | `4` | `0.3` |
| `LM_ROOFTOP_CINEMA` | `3–5` | `3` | `20 STONE, 28 ACOUSTICS, 20 TRANSIT_KIT, 12 TIMBER` | `48` (12h) | `6` | `0.1` |
| `LM_MUSIC_PAVILION` | `3–5` | `3` | `24 TIMBER, 32 ACOUSTICS, 16 FLORA, 12 TRANSIT_KIT` | `64` (16h) | `7` | `0.4` |
| `LM_BOTANICAL_CONSERVATORY` | `3–5` | `3` | `20 TIMBER, 16 STONE, 36 FLORA, 12 TRANSIT_KIT` | `64` (16h) | `1` | `0.9` |
| `LM_NEIGHBORHOOD_COURT` | `4–5` | `3` | `28 STONE, 20 TRANSIT_KIT, 16 ACOUSTICS, 16 FLORA` | `64` (16h) | `5` | `0.3` |
| `LM_NIGHT_MARKET_HALL` | `4–5` | `4` | `24 TIMBER, 24 STONE, 24 ACOUSTICS, 24 TRANSIT_KIT` | `72` (18h) | `8` | `0.1` |

---

## 6.6 Deterministic Scoring, Affinity & Zoning Rules

### Plot Aesthetic Score (`0..100`)
Recalculated deterministically whenever a plot, bordering road, covenant, or nearby landmark changes:

```text
aesthetic_score = clamp(
    tier_base            // T0=0, T1=25, T2=45, T3=65
  + neighbor_harmony     // +5 per directly adjacent plot sharing aesthetic_tag (max +15)
  + street_bonus         // 0 (T0), +5 (T1), +10 (T2) from highest bordering road segment
  + landmark_proximity   // +10 if within Manhattan distance <= 25 tiles of any completed landmark
  - covenant_penalty,    // 0 (compliant or grandfathered), -15 if non-compliant
  0, 100
)
```

### Resident Affinity & Social Stage Progression
Computed purely in-memory on the server; `private_match_vec` is **never** exposed to prompts, DTOs, or logs:

```text
affinity(A, B) =
    0.40 * cosine_sim(A.taste_vec, B.taste_vec)
  + 0.30 * cosine_sim(A.private_match_vec, B.private_match_vec)
  + 0.30 * clamp(interaction_score(A, B), -1.0, 1.0)
```

- `interaction_score` deltas: `+0.15` per ratified trade or road upgrade, `+0.25` per co-ratified zoning covenant, `-0.15` per rejected proposal or opposing veto.
- **Stage 0 (`Acquaintance`):** Default state.
- **Stage 1 (`Spark & Co-Proposal`):** Automatically reached when `affinity(A, B) >= 0.45` **and** at least 1 ratified trade or road upgrade has occurred between `A` and `B`. Unlocks landmark co-pitch eligibility.
- **Stage 2 (`Human Co-Owners`):** Reached only when a Co-Owned Landmark completes (`build_progress == 1.0`) after human ratification -> unlocks Stage 2 human-only chat (`FR-09`).

### Emergent Zoning Covenants
- **Eligible Footprint:** `4` to `15` contiguous residential plots (`plot_ids[]`). A plot may belong to at most one active covenant at a time.
- **Configurable Constraints:** `allowed_aesthetics` (subset of the 4 tags, or `null` for unrestricted), `max_noise_level` (`1..10`), `min_green_ratio` (`0.0..0.8`), `night_promenade_allowed` (`bool`).
- **Ratification Rules:** Escalated as Human Decision Cards to all occupied plots in the proposed district. Passes if within **48 hours (`192 ticks`)**, **≥ 50% of occupied plots vote** (quorum) and **≥ 60% of votes cast are `APPROVE`** (non-votes default to `ABSTAIN`).
- **Grandfathering:** Existing structures built prior to covenant ratification are grandfathered (no penalty, no demolition). Future builds or upgrades that violate the covenant are rejected deterministically by `District50.Domain`.

---

## 6.7 Civic Energy (CP), Proposal TTLs & Inactivity Lifecycle

### Civic Energy (CP) Accounting & Cost Firewall (`NFR-07`)
- **Daily Refill (`00:00 UTC`):** `civic_energy = Math.Min(civic_energy + 10, 10)` — hard cap of `10`, no cross-day rollover hoarding.
- **Action Cost Table:**
  - **`0 CP`:** Deterministic ticks, resource production, build progress, human reads/ratifications, deterministic pre-filter rejections.
  - **`1 CP`:** `START_BUILD`, `PROPOSE_TRADE`, `PROPOSE_ROAD_UPGRADE`, `RESPOND_PROPOSAL`, `CAST_VOTE`, `IDLE_SCOUT`.
  - **`2 CP`:** `PITCH_LANDMARK`, `PROPOSE_ZONING`, `PROPOSE_PLOT_SWAP`.
- **Bounded Non-CP System Quotas:**
  - Human steering directives (`FR-07`): capped at **`3 / 24h`** per resident (does not consume agent CP).
  - Overnight recap (`FR-05`): capped at **`1 / 24h`** per active resident at `00:00 UTC`.
  - **Strict Total Inference Ceiling:** `<= 10` action calls + `<= 3` directive updates + `<= 1` recap = **`<= 14` inferences / resident / day** (`<= 700 / day` per 50-resident shard).
- **Anti-Griefing & Validation Retries:**
  - Max `3` outgoing proposals per resident per 24h; max `1` active proposal between the same resident pair.
  - Incoming proposals undergo a `0 CP` deterministic pre-check (sufficient resources, not in `VacationMode`, `affinity > -0.3`) before invoking target LLM deliberation. If the target has `0 CP`, the proposal stays `Proposed` until the next `00:00 UTC` refill (bounded by TTL).
  - If an LLM action fails deterministic validation, allow **at most 1 retry** with structured rejection feedback; a second failure burns `1 CP` and falls back to `IDLE_SCOUT`.

### Proposal & Escalation TTLs

| Proposal / Escalation Type | TTL | Human Ratification Requirement |
|---|---|---|
| `PROPOSE_TRADE` | `24h` (`96 ticks`) | Agent-autonomous (no human escalation unless value `> 30` units) |
| `PROPOSE_PLOT_SWAP` | `48h` (`192 ticks`) | Mandatory ratification by both humans |
| `PROPOSE_ROAD_UPGRADE` | `48h` (`192 ticks`) | Agent-autonomous (escalates only if conflicting with a noise covenant) |
| `PITCH_LANDMARK` | `48h` (`192 ticks`) | Mandatory unanimous ratification by all 3–5 co-owning humans |
| `PROPOSE_ZONING` | `48h` (`192 ticks`) | Mandatory district human vote (`≥ 50%` quorum, `≥ 60%` approve) |

### Inactivity, Reclamation & Subscription Alignment (`FR-11`)
- **Day 10 (`240h`):** Warning notification #1 sent.
- **Day 14 (`336h`):** Account transitions to `VacationMode` (passive production paused, open proposals expired & escrows refunded, warning notification #2 sent).
- **Day 19 (`456h`):** Final 48-hour reclamation warning #3 sent.
- **Day 21 (`504h` — Standard Seats) / Day 30 (`720h` — Paid Citizen Subscribers):**
  1. Plot state is archived into `neighborhood_museum_archives`.
  2. Plot resets to `Vacant` (completed communal landmarks remain intact; reclaimed co-owners retain read-only emeritus attribution).
  3. Waitlist #1 receives an invite with a **48-hour claim window**; unclaimed invites cascade automatically to Waitlist #2.
  4. **Paid Citizen Subscribers** who rotate off at Day 30 retain **guaranteed zero-waitlist priority re-seating** into the next open plot (or next shard) with instant restoration of their archived structure blueprint.
