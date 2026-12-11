using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Domain.Rules;
using District50.Grains.Grains;
using District50.Silo.Hubs;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Orleans;

namespace District50.Silo.Infrastructure;

public sealed record AgentTurnOutcomeDto(
    bool Succeeded,
    string ActionTaken,
    string Summary,
    int RemainingCivicEnergy,
    long CurrentTick,
    IReadOnlyDictionary<ResourceType, int>? ResourceDeltas = null);

public sealed record TempoInfoDto(
    string ShardId,
    ShardTempoPreset TempoPreset,
    int TickIntervalSeconds,
    double InGameDayRealMinutes,
    bool DevPlaytestEnabled);

/// <summary>
/// Live tempo broadcast &amp; autonomous agent step coordinator for District 50.
/// - Broadcasts live MapUpdated pushes over SignalR MessagePack as the 15-second world clock ticks (24 min = 24 in-game hours).
/// - Executes deterministic atomic-escrow barter trades, residential builds (Tier 1-&gt;2-&gt;3), and Landmark Decision Card pitches.
/// - Strictly obeys NFR-07 (real 24h UTC CP limits) and FR-11 (real calendar-day inactivity).
/// </summary>
public sealed partial class LiveNeighborhoodCoordinator(
    IGrainFactory grains,
    IHubContext<NeighborhoodHub> hubContext,
    IOutputCacheStore cacheStore,
    NeighborhoodOptions neighborhoodOptions,
    ILogger<LiveNeighborhoodCoordinator> logger,
    NeighborhoodStoryEngine? storyEngine = null) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private long _lastObservedTick;
    private int _autoTurnCursor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Poll the shard snapshot on the live tempo cadence (every 5s for 15s ticks) so SignalR residents
        // receive automatic MapUpdated pushes + newly onboarded plots progress organically without manual clicks.
        var pollDelay = neighborhoodOptions.TickIntervalSeconds < 60
            ? TimeSpan.FromSeconds(Math.Max(3, neighborhoodOptions.TickIntervalSeconds / 2))
            : TimeSpan.FromSeconds(15);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(pollDelay, stoppingToken);

                try
                {
                    const string shardId = ShardKeys.DefaultShardId;
                    var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
                    var map = await neighborhood.GetMapSnapshotAsync();

                    if (map.CurrentTick > _lastObservedTick)
                    {
                        _lastObservedTick = map.CurrentTick;

                        // Every 4 ticks (1 in-game hour = 1 real minute at 24m/day), run authentic autonomous turns
                        // across active residents (strictly obeying NFR-07 real-24h CP limits!):
                        //   1) Newly claimed Tier-0 plots break ground right away
                        //   2) Residents with surplus specialty stock (e.g. near 100 cap) or upgrade needs
                        //      organically barter with complementary neighbors and upgrade Tier 1 -> 2 -> 3!
                        if (map.CurrentTick % SimulationTimeConstants.TicksPerProductionCycle == 0)
                        {
                            var ran = 0;
                            const int maxTurnsPerCycle = 3;

                            var tier0Plots = map.Plots
                                .Where(p => p.OwnerResidentId is not null && p.Tier == 0 && p.BuildProgress <= 0.0)
                                .Take(2)
                                .ToArray();

                            foreach (var p in tier0Plots)
                            {
                                await ExecuteAutonomousAgentTurnAsync(shardId, p.OwnerResidentId!, consumeCp: true, stoppingToken);
                                ran++;
                            }

                            if (ran < maxTurnsPerCycle)
                            {
                                var candidates = new List<(string ResidentId, int Priority)>();
                                var occupied = map.Plots
                                    .Where(p => p.OwnerResidentId is not null && p.Tier >= 1 && p.BuildProgress is <= 0.0 or >= 1.0)
                                    .OrderBy(p => p.PlotId)
                                    .ToArray();

                                if (occupied.Length > 0)
                                {
                                    var startIdx = _autoTurnCursor % occupied.Length;
                                    _autoTurnCursor = (startIdx + 6) % occupied.Length;

                                    // Inspect a rolling window of residents (always including anyone sitting near the 100 cap!)
                                    for (var offset = 0; offset < occupied.Length; offset++)
                                    {
                                        var p = occupied[(startIdx + offset) % occupied.Length];
                                        var rid = p.OwnerResidentId!;
                                        var rSnap = await grains.GetGrain<IResidentAgentGrain>(rid).GetSnapshotAsync();
                                        if (rSnap.Status != ResidentStatus.Active || rSnap.CivicEnergy < 1)
                                        {
                                            continue;
                                        }

                                        var ownRes = BlueprintCatalog.GetProducedResource(rSnap.Specialty);
                                        var ownQty = rSnap.Inventory.Single(i => i.Resource == ownRes).AvailableQty;
                                        var minOther = rSnap.Inventory.Where(i => i.Resource != ownRes).Min(i => i.AvailableQty);

                                        // Prioritize residents overflowing their specialty cap (>= 80) or sitting on surplus with scarce goods
                                        var priority = ownQty >= 80 && minOther <= 40
                                            ? 100 + ownQty - minOther
                                            : ownQty >= 20 && (minOther <= 16 || p.Tier < 3)
                                                ? 40 + ownQty - minOther
                                                : 0;

                                        if (priority > 0)
                                        {
                                            candidates.Add((rid, priority));
                                        }
                                    }

                                    foreach (var candidate in candidates.OrderByDescending(c => c.Priority).Take(maxTurnsPerCycle - ran))
                                    {
                                        await ExecuteAutonomousAgentTurnAsync(shardId, candidate.ResidentId, consumeCp: true, stoppingToken);
                                        ran++;
                                    }
                                }
                            }

                            map = await neighborhood.GetMapSnapshotAsync();
                        }

                        await BroadcastMapUpdateAsync(shardId, map, stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogLiveLoopError(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Clean shutdown
        }
    }

    /// <summary>
    /// Executes one authentic autonomous turn for a resident (barter trade via atomic escrow -> build Tier 1/2/3 ->
    /// pitch Co-Owned Landmark Decision Card), deducting 1 CP strictly under NFR-07.
    /// </summary>
    public async Task<AgentTurnOutcomeDto> ExecuteAutonomousAgentTurnAsync(
        string shardId,
        string residentId,
        bool consumeCp = true,
        CancellationToken ct = default)
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var map = await neighborhood.GetMapSnapshotAsync();
        var resGrain = grains.GetGrain<IResidentAgentGrain>(residentId);
        var resident = await resGrain.GetSnapshotAsync();

        if (resident.Status != ResidentStatus.Active)
        {
            return new AgentTurnOutcomeDto(false, "SKIPPED", $"Resident is currently {resident.Status}.", resident.CivicEnergy, map.CurrentTick);
        }

        if (consumeCp && resident.CivicEnergy < 1)
        {
            return new AgentTurnOutcomeDto(
                false,
                "OUT_OF_CP",
                "0 / 10 Civic Energy remaining today (NFR-07 firewall: refills on real UTC day rollover).",
                resident.CivicEnergy,
                map.CurrentTick);
        }

        var ownedPlot = resident.OwnedPlotId.HasValue
            ? map.Plots.FirstOrDefault(p => p.PlotId == resident.OwnedPlotId.Value)
            : null;

        // 1. Once a resident has a Tier 1+ home and doesn't yet co-own a landmark, prioritize pitching a
        //    Co-Owned Landmark Decision Card so humans experience the Stage 2 handoff early!
        var alreadyCoOwnsLandmark = map.Landmarks.Any(l => l.CoOwners.Any(o => string.Equals(o.UserId, resident.UserId, StringComparison.Ordinal)));
        var pendingCards = await resGrain.GetPendingEscalationsAsync();
        var hasLandmarkCard = pendingCards.Any(c => c.CardType == EscalationCardType.LandmarkRatify);
        var vacantLandmark = map.Landmarks.FirstOrDefault(l => l.Status == LandmarkStatus.Vacant);

        if (ownedPlot is { Tier: >= 1 } && !alreadyCoOwnsLandmark && !hasLandmarkCard && vacantLandmark is not null)
        {
            if (consumeCp)
            {
                var cpRes = await resGrain.SpendCivicEnergyAsync(1, $"Pitched co-owned landmark at {vacantLandmark.LandmarkZoneId}.");
                if (!cpRes.Succeeded)
                {
                    return new AgentTurnOutcomeDto(false, "OUT_OF_CP", cpRes.Message ?? "Out of CP.", resident.CivicEnergy, map.CurrentTick);
                }
            }

            var bpId = SelectDistinctLandmarkBlueprint(vacantLandmark.LandmarkZoneId, map.Landmarks);
            var partnerPlots = map.Plots
                .Where(p => p.OwnerResidentId is not null && !string.Equals(p.OwnerResidentId, residentId, StringComparison.Ordinal))
                .Take(3)
                .Select(p => p.OwnerResidentId!)
                .ToArray();

            var now = DateTimeOffset.UtcNow;
            var landmarkTitle = FormatLandmarkName(vacantLandmark.LandmarkZoneId, bpId);
            var card = new HumanEscalationDto(
                Guid.NewGuid(),
                shardId,
                residentId,
                ProposalId: null,
                EscalationCardType.LandmarkRatify,
                JsonSerializer.Serialize(new
                {
                    title = $"Co-Own {vacantLandmark.LandmarkZoneId} · {landmarkTitle}",
                    summary = $"{ShortName(resident.DisplayName)} teamed up with 3 neighbors across distinct crafts to build {landmarkTitle}. Approve to break ground and unlock private human chat once finished.",
                    landmarkZoneId = vacantLandmark.LandmarkZoneId,
                    blueprintId = bpId,
                    partnerResidentIds = partnerPlots,
                    quorumHoursRemaining = 48
                }, JsonOptions),
                EscalationStatus.Pending,
                now.AddHours(48),
                now);

            await resGrain.EnqueueEscalationAsync(card);
            var updatedRes = await resGrain.GetSnapshotAsync();
            return new AgentTurnOutcomeDto(
                true,
                "PITCH_LANDMARK",
                $"{ShortName(resident.DisplayName)} pitched {landmarkTitle} ({vacantLandmark.LandmarkZoneId}) — review your Decision Cards to approve.",
                updatedRes.CivicEnergy,
                map.CurrentTick);
        }

        // 2. If owned plot is idle and below Tier 3, try to build OR barter for the missing material first
        if (ownedPlot is not null && ownedPlot.Tier < 3 && ownedPlot.BuildProgress is <= 0.0 or >= 1.0)
        {
            var nextTier = ownedPlot.Tier + 1;
            var targetBp = SelectCompliantBlueprint(ownedPlot, resident.Aesthetic, nextTier, map.ActiveCovenants);
            if (targetBp is not null)
            {
                var ledger = ResourceLedger.FromBalances(resident.Inventory);
                var effectiveCost = BlueprintCatalog.GetEffectiveResidentialCost(targetBp, ownedPlot.Tier);

                if (ledger.HasSufficientAvailable(effectiveCost))
                {
                    if (consumeCp)
                    {
                        var cpRes = await resGrain.SpendCivicEnergyAsync(1, $"Started {targetBp.Id} on Plot #{ownedPlot.PlotId}.");
                        if (!cpRes.Succeeded)
                        {
                            return new AgentTurnOutcomeDto(false, "OUT_OF_CP", cpRes.Message ?? "Out of CP.", resident.CivicEnergy, map.CurrentTick);
                        }
                    }

                    var buildEscrowId = Guid.NewGuid();
                    var bundle = effectiveCost.Select(kvp => new ResourceAmount(kvp.Key, kvp.Value)).ToArray();
                    var reserve = await resGrain.ReserveResourcesAsync(buildEscrowId, bundle);
                    if (reserve.Succeeded)
                    {
                        var startRes = await grains.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, ownedPlot.PlotId))
                            .StartBuildAsync(residentId, targetBp.Id, targetBp.Aesthetic, targetBp.Tier);
                        if (startRes.Succeeded)
                        {
                            await resGrain.CommitEscrowAsync(buildEscrowId);
                            var updatedMap = await RefreshMapAfterMutationAsync(shardId, ct);
                            var updatedRes = await resGrain.GetSnapshotAsync();
                            var etaMin = (targetBp.BuildTicks * neighborhoodOptions.TickIntervalSeconds) / 60.0;
                            var spentDeltas = effectiveCost.ToDictionary(kvp => kvp.Key, kvp => -kvp.Value);
                            return new AgentTurnOutcomeDto(
                                true,
                                "START_BUILD",
                                $"{ShortName(resident.DisplayName)} broke ground on {FormatBlueprintLabel(targetBp.Id)} (Tier {targetBp.Tier}) at Plot #{ownedPlot.PlotId} (~{etaMin:0.#} min).",
                                updatedRes.CivicEnergy,
                                updatedMap.CurrentTick,
                                spentDeltas);
                        }

                        await resGrain.RefundEscrowAsync(buildEscrowId);
                    }
                }
                else
                {
                    // Find exact scarce material needed and barter via real atomic escrow IProposalGrain!
                    var tradeOutcome = await TryExecuteNeededBarterTradeAsync(shardId, map, resident, effectiveCost, consumeCp, ct);
                    if (tradeOutcome is not null)
                    {
                        return tradeOutcome;
                    }
                }
            }
        }

        // 3. Otherwise execute a friendly surplus barter trade to stockpile diverse resources
        var fallbackTrade = await TryExecuteSurplusTradeAsync(shardId, map, resident, consumeCp, ct);
        if (fallbackTrade is not null)
        {
            return fallbackTrade;
        }

        return new AgentTurnOutcomeDto(
            true,
            "IDLE_SCOUT",
            ownedPlot is { BuildProgress: > 0.0 and < 1.0 }
                ? $"Plot #{ownedPlot.PlotId} construction is at {Math.Round(ownedPlot.BuildProgress * 100)}% — finishing shortly."
                : $"{ShortName(resident.DisplayName)} strolled the avenues checking neighbor inventories.",
            resident.CivicEnergy,
            map.CurrentTick);
    }

    /// <summary>
    /// Executes a direct player-ordered barter swap of the resident's surplus specialty material
    /// for a requested scarce material via atomic IProposalGrain escrow (-1 CP per NFR-07).
    /// </summary>
    public async Task<AgentTurnOutcomeDto> ExecuteTargetedBarterAsync(
        string shardId,
        string residentId,
        ResourceType requestResource,
        int quantity = 6,
        bool consumeCp = true,
        CancellationToken ct = default)
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var map = await neighborhood.GetMapSnapshotAsync();
        var resGrain = grains.GetGrain<IResidentAgentGrain>(residentId);
        var resident = await resGrain.GetSnapshotAsync();

        if (resident.Status != ResidentStatus.Active)
        {
            return new AgentTurnOutcomeDto(false, "SKIPPED", $"Resident is currently {resident.Status}.", resident.CivicEnergy, map.CurrentTick);
        }

        if (consumeCp && resident.CivicEnergy < 1)
        {
            return new AgentTurnOutcomeDto(
                false,
                "OUT_OF_CP",
                "0 / 10 Civic Energy remaining today (refills at 00:00 UTC).",
                resident.CivicEnergy,
                map.CurrentTick);
        }

        var offerResource = BlueprintCatalog.GetProducedResource(resident.Specialty);
        if (offerResource == requestResource)
        {
            return new AgentTurnOutcomeDto(
                false,
                "INVALID_TRADE",
                $"You already craft {FormatResourceName(offerResource)} — pick one of the other 4 materials to trade for.",
                resident.CivicEnergy,
                map.CurrentTick);
        }

        var offerAvail = resident.Inventory.Single(i => i.Resource == offerResource).AvailableQty;
        var clampedQty = Math.Clamp(quantity, 2, Math.Min(12, offerAvail));
        if (offerAvail < 2)
        {
            return new AgentTurnOutcomeDto(
                false,
                "INSUFFICIENT_SURPLUS",
                $"You need at least 2 {FormatResourceName(offerResource)} available to offer a barter swap.",
                resident.CivicEnergy,
                map.CurrentTick);
        }

        var outcome = await ExecuteDirectEscrowBarterAsync(shardId, map, resident, offerResource, requestResource, clampedQty, consumeCp, ct);
        if (outcome is not null)
        {
            return outcome;
        }

        return new AgentTurnOutcomeDto(
            false,
            "NO_PARTNER",
            $"No neighbor currently has spare {FormatResourceName(requestResource)} and headroom for {FormatResourceName(offerResource)}.",
            resident.CivicEnergy,
            map.CurrentTick);
    }

    /// <summary>
    /// Non-blocking async follow-through when a player sends a steering note mentioning bartering or upgrading
    /// (strictly obeys NFR-01 fast path and NFR-07 daily CP limits).
    /// </summary>
    public void QueueDirectiveBarterFollowUp(ResidentSnapshotDto resident, string rawDirectiveText)
    {
        if (resident.Status != ResidentStatus.Active || resident.CivicEnergy < 1 || string.IsNullOrWhiteSpace(rawDirectiveText))
        {
            return;
        }

        var text = rawDirectiveText.ToLowerInvariant();
        var mentionsTrade = text.Contains("trade", StringComparison.Ordinal)
            || text.Contains("barter", StringComparison.Ordinal)
            || text.Contains("swap", StringComparison.Ordinal)
            || text.Contains("exchange", StringComparison.Ordinal);
        var mentionsBuild = text.Contains("build", StringComparison.Ordinal)
            || text.Contains("upgrade", StringComparison.Ordinal);

        if (!mentionsTrade && !mentionsBuild)
        {
            return;
        }

        var ownResource = BlueprintCatalog.GetProducedResource(resident.Specialty);
        ResourceType? requested = null;
        if (text.Contains("flora", StringComparison.Ordinal) && ownResource != ResourceType.Flora) requested = ResourceType.Flora;
        else if (text.Contains("stone", StringComparison.Ordinal) && ownResource != ResourceType.Stone) requested = ResourceType.Stone;
        else if (text.Contains("acoustic", StringComparison.Ordinal) && ownResource != ResourceType.Acoustics) requested = ResourceType.Acoustics;
        else if (text.Contains("transit", StringComparison.Ordinal) && ownResource != ResourceType.TransitKit) requested = ResourceType.TransitKit;
        else if (text.Contains("timber", StringComparison.Ordinal) && ownResource != ResourceType.Timber) requested = ResourceType.Timber;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(650, CancellationToken.None);
                if (mentionsTrade && requested.HasValue)
                {
                    await ExecuteTargetedBarterAsync(resident.ShardId, resident.ResidentId, requested.Value, 6, consumeCp: true, CancellationToken.None);
                }
                else
                {
                    await ExecuteAutonomousAgentTurnAsync(resident.ShardId, resident.ResidentId, consumeCp: true, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                LogLiveLoopError(logger, ex);
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Fast-forwards N world ticks (clamped 1..24) for interactive dev playtesting without bypassing real-day NFR-07/FR-11 clocks.
    /// </summary>
    public async Task<MapSnapshotDto> AdvanceWorldTicksAsync(string shardId, int tickCount, CancellationToken ct = default)
    {
        var steps = Math.Clamp(tickCount, 1, 24);
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var map = await neighborhood.GetMapSnapshotAsync();
        var nextTick = map.CurrentTick;

        for (var i = 0; i < steps; i++)
        {
            nextTick++;
            await neighborhood.AdvanceTickAsync(nextTick);
        }

        _lastObservedTick = nextTick;
        var updated = await neighborhood.GetMapSnapshotAsync();
        await BroadcastMapUpdateAsync(shardId, updated, ct);
        return updated;
    }

    /// <summary>
    /// When a human clicks Approve on a LandmarkRatify Decision Card, starts real construction on ILandmarkGrain
    /// with the human as a verified CoOwner so Stage 2 human-only chat unlocks upon completion!
    /// </summary>
    public async Task<bool> TryLaunchLandmarkFromDecisionCardAsync(
        string shardId,
        string residentId,
        HumanEscalationDto approvedCard,
        CancellationToken ct = default)
    {
        if (approvedCard.CardType != EscalationCardType.LandmarkRatify)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(approvedCard.SummaryJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("landmarkZoneId", out var zoneProp)
                || !root.TryGetProperty("blueprintId", out var bpProp))
            {
                return false;
            }

            var zoneId = zoneProp.GetString();
            var blueprintId = bpProp.GetString();
            if (string.IsNullOrWhiteSpace(zoneId) || string.IsNullOrWhiteSpace(blueprintId))
            {
                return false;
            }

            var lmGrain = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, zoneId));
            var lmSnap = await lmGrain.GetSnapshotAsync();
            if (lmSnap.Status != LandmarkStatus.Vacant)
            {
                return false;
            }

            var resident = await grains.GetGrain<IResidentAgentGrain>(residentId).GetSnapshotAsync();
            var now = DateTimeOffset.UtcNow;
            var coOwners = new List<LandmarkCoOwnerDto>
            {
                new(resident.ResidentId, resident.UserId, LandmarkRole.CoOwner, now)
            };

            if (root.TryGetProperty("partnerResidentIds", out var partnersEl) && partnersEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in partnersEl.EnumerateArray())
                {
                    var pid = p.GetString();
                    if (!string.IsNullOrWhiteSpace(pid) && !string.Equals(pid, residentId, StringComparison.Ordinal))
                    {
                        var partnerSnap = await grains.GetGrain<IResidentAgentGrain>(pid).GetSnapshotAsync();
                        coOwners.Add(new LandmarkCoOwnerDto(partnerSnap.ResidentId, partnerSnap.UserId, LandmarkRole.CoOwner, now));
                    }
                }
            }

            // Fill to minimum 4 co-owners from active shard plots if needed
            if (coOwners.Count < 4)
            {
                var map = await grains.GetGrain<INeighborhoodGrain>(shardId).GetMapSnapshotAsync();
                foreach (var plot in map.Plots.Where(p => p.OwnerResidentId is not null))
                {
                    if (coOwners.Count >= 4)
                    {
                        break;
                    }

                    var pid = plot.OwnerResidentId!;
                    if (coOwners.Any(o => string.Equals(o.ResidentId, pid, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    var partnerSnap = await grains.GetGrain<IResidentAgentGrain>(pid).GetSnapshotAsync();
                    coOwners.Add(new LandmarkCoOwnerDto(partnerSnap.ResidentId, partnerSnap.UserId, LandmarkRole.CoOwner, now));
                }
            }

            var begin = await lmGrain.BeginConstructionAsync(blueprintId, coOwners);
            if (!begin.Succeeded)
            {
                return false;
            }

            // Refresh neighborhood snapshot & push live to all connected players
            var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
            var currentMap = await neighborhood.GetMapSnapshotAsync();
            await neighborhood.AdvanceTickAsync(currentMap.CurrentTick + 1);
            var updatedMap = await neighborhood.GetMapSnapshotAsync();
            _lastObservedTick = updatedMap.CurrentTick;
            await BroadcastMapUpdateAsync(shardId, updatedMap, ct);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<AgentTurnOutcomeDto?> TryExecuteNeededBarterTradeAsync(
        string shardId,
        MapSnapshotDto map,
        ResidentSnapshotDto resident,
        IReadOnlyDictionary<ResourceType, int> requiredCosts,
        bool consumeCp,
        CancellationToken ct)
    {
        var ownResource = BlueprintCatalog.GetProducedResource(resident.Specialty);
        var ownAvail = resident.Inventory.Single(i => i.Resource == ownResource).AvailableQty;
        if (ownAvail < 2)
        {
            return null;
        }

        // Find the first missing resource needed for the blueprint
        ResourceType? neededResource = null;
        var deficit = 0;
        foreach (var (res, reqQty) in requiredCosts)
        {
            var have = resident.Inventory.Single(i => i.Resource == res).AvailableQty;
            if (have < reqQty && res != ownResource)
            {
                neededResource = res;
                deficit = reqQty - have;
                break;
            }
        }

        if (!neededResource.HasValue)
        {
            return null;
        }

        var tradeQty = Math.Min(Math.Max(2, deficit), Math.Min(8, ownAvail));
        return await ExecuteDirectEscrowBarterAsync(shardId, map, resident, ownResource, neededResource.Value, tradeQty, consumeCp, ct);
    }

    private async Task<AgentTurnOutcomeDto?> TryExecuteSurplusTradeAsync(
        string shardId,
        MapSnapshotDto map,
        ResidentSnapshotDto resident,
        bool consumeCp,
        CancellationToken ct)
    {
        var ownResource = BlueprintCatalog.GetProducedResource(resident.Specialty);
        var ownAvail = resident.Inventory.Single(i => i.Resource == ownResource).AvailableQty;
        if (ownAvail < 6)
        {
            return null;
        }

        var lowest = resident.Inventory
            .Where(i => i.Resource != ownResource && i.AvailableQty + i.EscrowedQty < 90)
            .OrderBy(i => i.AvailableQty)
            .FirstOrDefault();

        if (lowest is null)
        {
            return null;
        }

        var desiredQty = ownAvail >= 60 ? 8 : 6;
        return await ExecuteDirectEscrowBarterAsync(shardId, map, resident, ownResource, lowest.Resource, desiredQty, consumeCp, ct);
    }

    private async Task<AgentTurnOutcomeDto?> ExecuteDirectEscrowBarterAsync(
        string shardId,
        MapSnapshotDto map,
        ResidentSnapshotDto resident,
        ResourceType offerResource,
        ResourceType requestResource,
        int quantity,
        bool consumeCp,
        CancellationToken ct)
    {
        var resGrain = grains.GetGrain<IResidentAgentGrain>(resident.ResidentId);
        var myRecvEntry = resident.Inventory.Single(i => i.Resource == requestResource);
        var myHeadroom = ShardKeys.MaxInventoryPerResource - (myRecvEntry.AvailableQty + myRecvEntry.EscrowedQty);
        var maxQty = Math.Min(quantity, myHeadroom);
        if (maxQty < 1)
        {
            return null;
        }

        // Rank neighbors by best complementary supply (highest available requestResource + highest headroom for offerResource)
        var rankedPartners = new List<(PlotSnapshotDto Plot, ResidentSnapshotDto Snap, int TradeQty, int Score)>();
        foreach (var plot in map.Plots.Where(p => p.OwnerResidentId is not null && !string.Equals(p.OwnerResidentId, resident.ResidentId, StringComparison.Ordinal)))
        {
            var partnerId = plot.OwnerResidentId!;
            var partnerSnap = await grains.GetGrain<IResidentAgentGrain>(partnerId).GetSnapshotAsync();
            if (partnerSnap.Status != ResidentStatus.Active)
            {
                continue;
            }

            var partnerAvail = partnerSnap.Inventory.Single(i => i.Resource == requestResource).AvailableQty;
            var partnerRecv = partnerSnap.Inventory.Single(i => i.Resource == offerResource);
            var partnerHeadroom = ShardKeys.MaxInventoryPerResource - (partnerRecv.AvailableQty + partnerRecv.EscrowedQty);
            var feasibleQty = Math.Min(maxQty, Math.Min(partnerAvail, partnerHeadroom));
            if (feasibleQty < 2)
            {
                continue;
            }

            var producesRequested = BlueprintCatalog.GetProducedResource(partnerSnap.Specialty) == requestResource;
            var score = (producesRequested ? 100 : 0) + partnerAvail + partnerHeadroom;
            rankedPartners.Add((plot, partnerSnap, feasibleQty, score));
        }

        foreach (var (plot, partnerSnap, qty, _) in rankedPartners.OrderByDescending(p => p.Score))
        {
            var partnerId = partnerSnap.ResidentId;
            if (consumeCp)
            {
                var cpRes = await resGrain.SpendCivicEnergyAsync(1, $"Bartered {qty} {offerResource} for {qty} {requestResource} with {partnerSnap.DisplayName}.");
                if (!cpRes.Succeeded)
                {
                    return new AgentTurnOutcomeDto(false, "OUT_OF_CP", cpRes.Message ?? "Out of CP.", resident.CivicEnergy, map.CurrentTick);
                }
            }

            var proposalId = Guid.NewGuid();
            var propGrain = grains.GetGrain<IProposalGrain>(proposalId);
            var init = await propGrain.InitiateAsync(
                shardId,
                resident.ResidentId,
                ProposalType.Trade,
                JsonSerializer.Serialize(new ProposeTradeAction(partnerId, offerResource, qty, requestResource, qty), JsonOptions),
                [partnerId],
                [new ResourceAmount(offerResource, qty)],
                map.CurrentTick + SimulationTimeConstants.TradeProposalTtlTicks);

            if (!init.Succeeded)
            {
                continue;
            }

            var acc = await propGrain.RespondAsync(partnerId, ProposalDecision.Accept, [new ResourceAmount(requestResource, qty)]);
            if (acc.Succeeded)
            {
                var updatedRes = await resGrain.GetSnapshotAsync();
                await cacheStore.EvictByTagAsync("spectator-snapshots", ct);
                await cacheStore.EvictByTagAsync("spectator-timelapse", ct);
                var deltas = new Dictionary<ResourceType, int>
                {
                    [offerResource] = -qty,
                    [requestResource] = qty
                };
                var summaryText = $"{ShortName(resident.DisplayName)} traded {qty} {FormatResourceName(offerResource)} to {ShortName(partnerSnap.DisplayName)} for {qty} {FormatResourceName(requestResource)}.";

                if (storyEngine is not null && resident.OwnedPlotId.HasValue)
                {
                    await storyEngine.BroadcastTradeArcAsync(
                        shardId,
                        new TradeArcEventDto(
                            resident.OwnedPlotId.Value,
                            plot.PlotId,
                            ShortName(resident.DisplayName),
                            ShortName(partnerSnap.DisplayName),
                            $"{qty} {FormatResourceName(offerResource)}",
                            $"{qty} {FormatResourceName(requestResource)}"),
                        ct);

                    await storyEngine.BroadcastSpeechAsync(
                        new AgentSpeechEventDto(
                            Guid.NewGuid(),
                            shardId,
                            resident.ResidentId,
                            ShortName(resident.DisplayName),
                            resident.OwnedPlotId.Value,
                            $"Traded {qty} {FormatResourceName(offerResource)} with {ShortName(partnerSnap.DisplayName)} for {qty} {FormatResourceName(requestResource)}!",
                            "FRIENDLY",
                            "BARTER_TRADE",
                            plot.PlotId,
                            DateTimeOffset.UtcNow),
                        ct);
                }

                return new AgentTurnOutcomeDto(
                    true,
                    "BARTER_TRADE",
                    summaryText,
                    updatedRes.CivicEnergy,
                    map.CurrentTick,
                    deltas);
            }
        }

        return null;
    }

    private async Task<MapSnapshotDto> RefreshMapAfterMutationAsync(string shardId, CancellationToken ct)
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var current = await neighborhood.GetMapSnapshotAsync();
        await neighborhood.AdvanceTickAsync(current.CurrentTick + 1);
        var updated = await neighborhood.GetMapSnapshotAsync();
        _lastObservedTick = updated.CurrentTick;
        await BroadcastMapUpdateAsync(shardId, updated, ct);
        return updated;
    }

    private async Task BroadcastMapUpdateAsync(string shardId, MapSnapshotDto map, CancellationToken ct)
    {
        await cacheStore.EvictByTagAsync("spectator-snapshots", ct);
        await cacheStore.EvictByTagAsync("spectator-timelapse", ct);
        await hubContext.Clients.Group($"shard:{shardId}").SendAsync("MapUpdated", map, ct);
    }

    private static ResidentialBlueprint? SelectCompliantBlueprint(
        PlotSnapshotDto plot,
        AestheticTag preferredAesthetic,
        int targetTier,
        IReadOnlyList<ZoningCovenantDto> covenants)
    {
        var activeCov = covenants.FirstOrDefault(c => c.PlotIds.Contains(plot.PlotId));
        var preferred = BlueprintCatalog.ResidentialBlueprints.FirstOrDefault(
            b => b.Tier == targetTier && b.Aesthetic == preferredAesthetic);

        if (preferred is not null
            && (activeCov is null || ZoningCovenantValidator.CheckResidentialCompliance(preferred, activeCov, plot.GrandfatheredCovenantId, false).Succeeded))
        {
            return preferred;
        }

        return BlueprintCatalog.ResidentialBlueprints.FirstOrDefault(
            b => b.Tier == targetTier
              && (activeCov is null || ZoningCovenantValidator.CheckResidentialCompliance(b, activeCov, plot.GrandfatheredCovenantId, false).Succeeded));
    }

    private static string SelectDistinctLandmarkBlueprint(string zoneId, IReadOnlyList<LandmarkSnapshotDto> landmarks)
    {
        var preferredByZone = zoneId switch
        {
            "LM-1" => "LM_CORNER_CAFE",
            "LM-2" => "LM_BOTANICAL_CONSERVATORY",
            "LM-3" => "LM_ROOFTOP_CINEMA",
            "LM-4" => "LM_MUSIC_PAVILION",
            "LM-5" => "LM_NEIGHBORHOOD_COURT",
            "LM-6" => "LM_NIGHT_MARKET_HALL",
            "LM-7" => "LM_BOTANICAL_CONSERVATORY",
            "LM-8" => "LM_CORNER_CAFE",
            _ => "LM_NIGHT_MARKET_HALL"
        };

        var used = landmarks
            .Where(l => !string.IsNullOrWhiteSpace(l.BlueprintId))
            .Select(l => l.BlueprintId!)
            .ToHashSet(StringComparer.Ordinal);

        if (!used.Contains(preferredByZone))
        {
            return preferredByZone;
        }

        var unused = BlueprintCatalog.LandmarkBlueprints.FirstOrDefault(b => !used.Contains(b.Id));
        return unused?.Id ?? preferredByZone;
    }

    private static string ShortName(string displayName)
    {
        var hashIdx = displayName.IndexOf('#', StringComparison.Ordinal);
        return hashIdx > 1 ? displayName[..hashIdx].Trim() : displayName.Trim();
    }

    private static string FormatResourceName(ResourceType res) => res switch
    {
        ResourceType.Timber => "Timber",
        ResourceType.Stone => "Stone",
        ResourceType.Flora => "Flora",
        ResourceType.Acoustics => "Acoustics",
        ResourceType.TransitKit => "Transit",
        _ => res.ToString()
    };

    private static string FormatBlueprintLabel(string blueprintId) =>
        string.Join(' ', blueprintId
            .Replace("RES_T1_", string.Empty, StringComparison.Ordinal)
            .Replace("RES_T2_", string.Empty, StringComparison.Ordinal)
            .Replace("RES_T3_", string.Empty, StringComparison.Ordinal)
            .Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant()));

    private static string FormatLandmarkName(string zoneId, string blueprintId) => zoneId switch
    {
        "LM-7" => "North Park Pavilion",
        "LM-8" => "South Waterfront Pier",
        _ => blueprintId switch
        {
            "LM_CORNER_CAFE" => "Corner Café",
            "LM_BOTANICAL_CONSERVATORY" => "Botanical Conservatory",
            "LM_ROOFTOP_CINEMA" => "Rooftop Cinema",
            "LM_MUSIC_PAVILION" => "Music Pavilion",
            "LM_NEIGHBORHOOD_COURT" => "Neighborhood Court",
            "LM_NIGHT_MARKET_HALL" => "Night Market Hall",
            _ => blueprintId
        }
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Live tempo broadcast cycle encountered a transient error; retrying next tick.")]
    private static partial void LogLiveLoopError(ILogger logger, Exception ex);
}
