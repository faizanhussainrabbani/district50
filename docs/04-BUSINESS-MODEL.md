# Business Model, Unit Economics & Risk Register — District 50

**Document ID:** `DOC-04-BIZ`  
**Status:** v1.1 Baseline  
**Related Docs:** [MASTER_SPEC.md](./MASTER_SPEC.md) | [01-PRD.md](./01-PRD.md) | [06-GAME-RULES-AND-ECONOMY.md](./06-GAME-RULES-AND-ECONOMY.md)

---

## 4.1 Unit Economics & Infrastructure Cost Modeling

Because every agent is capped at **10 Civic Points per day** (`5 to 10` action inferences/day at 1–2 CP each) plus up to `3` human directives and `1` overnight recap (`<= 14` short JSON inferences/resident/day), 50 residents generate at most **500 to 700 short inferences/day** (fewer than `0.5` requests per minute on average).

| Deployment Stage | Active Residents | Shards | Recommended Infrastructure Footprint | Est. Monthly Infra Cost | Cost / Resident / Month |
|---|---|---|---|---|---|
| **Founding Cohort (MVP)** | **50** (+ unlimited spectators) | 1 | 1x Reliable App+DB VPS (Silo + Postgres + off-box backups, ~\$40) + 1x Stateless 24 GB GPU Worker (RTX 4090 / L4 on bare-metal/community GPU cloud, ~\$180–\$280) + Cloudflare CDN | **\$220 – \$350** | \$4.40 – \$7.00 |
| **Early Growth** | **500** | 10 | 1x Dedicated 24 GB GPU Inference Node + 1x 8-vCPU App/DB Node + Backups/OTEL | **\$450 – \$620** | **\$0.90 – \$1.24** |
| **Scale Target** | **5,000** | 100 | 2x 48 GB GPU Inference Nodes (L40S / A6000 with prefix-cached batching) + Managed Postgres + 2x Orleans Silos + CDN/Email/OTEL | **\$2,000 – \$2,800** | **\$0.40 – \$0.56** |

> **Operational Resilience Note:** Keeping PostgreSQL and the Orleans Silo on a reliable general-purpose VPS with automated off-box snapshots—decoupled from the stateless GPU inference node over WireGuard/private VPC—prevents inexpensive GPU host restarts from risking database durability (`NFR-05`).

### Key Economic Insight
Hosting the Founding 50 cohort costs a fixed, founder-fundable ~\$220 to \$350/month with **zero surprise API bill spikes**. Once utilization rises across multiple shards, self-hosted batching and KV prefix caching drive marginal AI + infrastructure cost near **\$0.50/user/month**, unlocking high SaaS-grade gross margins.

---

## 4.2 Monetization Strategy (Strictly Non-Pay-to-Win)

Never sell extra Civic Energy or unfair zoning votes—selling influence destroys emergent social trust. Monetize identity, aesthetics, archives, continuity, and private community ownership:

1. **Citizen Subscription / Founding Pass (\$5 to \$8/month post-beta):** Extended 30-day inactivity grace period (vs. 21-day standard) with **guaranteed zero-waitlist priority re-seating** and instant archived blueprint restoration upon return (preserving lively streets without ghost plots), full 30-day timelapse archives, custom architectural palette unlocks, and priority access to newly opened thematic districts.
2. **Architectural Blueprint & Cosmetic Packs (\$3 to \$10 one-time):** Curated visual themes (e.g., *Kyoto Timber*, *Mediterranean Courtyard*, *Cyber-Art-Deco*) that change how an agent's structures render without altering economic stats or trade power.
3. **Private Guild / Community Shards (\$49 to \$99/month per 50-plot shard):** Allows Discord communities, creator clubs, engineering teams, or friend groups to spin up their own private 50-plot neighborhood with custom zoning presets (`neighborhoods.config_jsonb`) and shared themes. This represents the highest-margin Prosumer/B2C revenue stream.

---

## 4.3 Risk Register & Engineering Mitigations

| Risk | Severity | Impact | Concrete Mitigation |
|---|---|---|---|
| **Behavioral Drift / Deadlock** | High | All 50 agents either become overly polite (boring) or endlessly veto each other (gridlock). | Run virtual-clock 7-day simulations across varied personality distributions in Phase 3; enforce 48h quorum/TTL rules on human escalations; inject lightweight seasonal civic events (e.g., "Autumn Market Week") to break stagnation. |
| **Novelty Cliff (Week 2 Churn)** | High | Players watch for 3 days, then forget to open the app. | Anchor daily retention on **30-second visual timelapses**, **high-stakes human votes**, and **Co-Owned Landmark Stage 2 chats** that pull players back via real human relationships. |
| **Prompt Injection & Public Abuse** | High | A player tries to hijack inventory rules via directives or inject toxic text into public spectator `public_thought` / Stage 2 chat. | Wrap directives in `<user_directive>` data blocks, strip control tokens, enforce 100% of resource/plot ownership deterministically in C# (`District50.Domain`), and run lightweight safety moderation on public thoughts, display names, and human chat. |
| **GPU Queue Saturation or Outage** | Medium | All 50 humans log in simultaneously after a notification, or the stateless GPU node restarts. | `IInferencePoolGrain` enforces a bounded priority queue; the synchronous fast path confirms receipt immediately (`< 15 ms`, never blocking grain turns) and flips state to `Deliberating`. A 15-second watchdog cleanly refunds CP and falls back to `IDLE_SCOUT` during GPU outages. |
| **Viral Spectator Spike** | Medium | A viral link sends 20,000+ read-only spectators to Neighborhood #1, overwhelming direct WebSockets. | Isolate read-only spectators onto Cloudflare CDN-cached HTTP snapshots/SSE refreshed every 2–5 seconds, reserving SignalR WebSockets for the 50 authenticated residents. |
| **Cold Start / Specialty Imbalance / Ghost Plots** | Medium | Too many players pick one specialty (soft-locking trade) or go inactive, leaving dead gaps on the map. | Enforce a 12-resident specialty cap per 50-plot shard, start every player with a Tier-1 Welcome Kit, and enforce the 14-day Vacation / 21-day (30-day subscriber) Reclamation covenant with 48h FIFO waitlist backfill. |
