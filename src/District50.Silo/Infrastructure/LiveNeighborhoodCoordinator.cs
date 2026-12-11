using System.Collections.Concurrent;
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
    bool DevPlaytestEnabled,
    bool HideDevControlsInUi = false,
    bool ScriptedDilemmasEnabled = true,
    string WaveId = "DEV",
    IReadOnlyList<int>? AllowedPlotIds = null,
    int MaxSeatsPerSpecialty = ShardKeys.MaxSeatsPerSpecialty,
    int CpRefillUtcHour = 0);

/// <summary>
/// Live tempo broadcast &amp; autonomous agent step coordinator for District 50.
/// - Broadcasts live MapUpdated pushes over SignalR MessagePack as the world clock ticks.
/// - Executes deterministic atomic-escrow barter trades, residential builds (Tier 1-&gt;2-&gt;3),
///   and unanimous ProposalGrain-backed Landmark pitches with pooled escrow.
/// - Strictly obeys NFR-07 (real 24h UTC CP limits + per-resident turn pacing) and FR-11 (real calendar-day inactivity).
/// </summary>
public sealed partial class LiveNeighborhoodCoordinator(
    IGrainFactory grains,
    IHubContext<NeighborhoodHub> hubContext,
    IOutputCacheStore cacheStore,
    NeighborhoodOptions neighborhoodOptions,
    ILogger<LiveNeighborhoodCoordinator> logger,
    NeighborhoodStoryEngine? storyEngine = null,
    PlaytestOptions? playtestOptions = null,
    ISimulationClock? simulationClock = null) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastAutoTurnUtc = new(StringComparer.Ordinal);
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

                        var ran = 0;
                        const int maxTurnsPerCycle = 3;

                        // Newly claimed Tier-0 plots break ground promptly on the next tick so onboarding feels responsive.
                        var tier0Plots = map.Plots
                            .Where(p => p.OwnerResidentId is not null && p.Tier == 0 && p.BuildProgress <= 0.0)
                            .Take(2)
                            .ToArray();

                        foreach (var p in tier0Plots)
                        {
                            await ExecuteAutonomousAgentTurnAsync(shardId, p.OwnerResidentId!, consumeCp: true, stoppingToken);
                            ran++;
                        }

                        // Every 4 ticks (1 in-game hour), run paced autonomous turns across active Tier-1+ residents
                        // (strictly obeying NFR-07 real-24h CP limits + optional AgentTurnPacingMinutes spread).
                        if (map.CurrentTick % SimulationTimeConstants.TicksPerProductionCycle == 0 && ran < maxTurnsPerCycle)
                        {
                            var pacingMinutes = playtestOptions?.AgentTurnPacingMinutes ?? 0;
                            var nowReal = simulationClock?.RealWallClockUtc ?? DateTimeOffset.UtcNow;
                            var hasVacantLandmark = map.Landmarks.Any(l => l.Status == LandmarkStatus.Vacant);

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

                                    if (pacingMinutes > 0
                                        && _lastAutoTurnUtc.TryGetValue(rid, out var lastTurn)
                                        && nowReal - lastTurn < TimeSpan.FromMinutes(pacingMinutes))
                                    {
                                        continue;
                                    }

                                    var rSnap = await grains.GetGrain<IResidentAgentGrain>(rid).GetSnapshotAsync();
                                    if (rSnap.Status != ResidentStatus.Active || rSnap.CivicEnergy < 1)
                                    {
                                        continue;
                                    }

                                    var ownRes = BlueprintCatalog.GetProducedResource(rSnap.Specialty);
                                    var ownQty = rSnap.Inventory.Single(i => i.Resource == ownRes).AvailableQty;
                                    var minOther = rSnap.Inventory.Where(i => i.Resource != ownRes).Min(i => i.AvailableQty);
                                    var alreadyCoOwns = map.Landmarks.Any(l => l.CoOwners.Any(o => string.Equals(o.UserId, rSnap.UserId, StringComparison.Ordinal)));

                                    // Prioritize residents overflowing their specialty cap (>= 80), eligible landmark pitchers,
                                    // or residents with surplus stock ready to barter/upgrade.
                                    var priority = ownQty >= 80 && minOther <= 40
                                        ? 100 + ownQty - minOther
                                        : hasVacantLandmark && !alreadyCoOwns && rSnap.CivicEnergy >= CivicEnergyPolicy.GetActionCost(ActionType.PitchLandmark)
                                            ? 60 + ownQty
                                            : ownQty >= 12 && (minOther <= 16 || p.Tier < 3)
                                                ? 40 + ownQty - minOther
                                                : 0;

                                    if (priority > 0)
                                    {
                                        candidates.Add((rid, priority));
                                    }
                                }

                                foreach (var candidate in candidates.OrderByDescending(c => c.Priority).Take(maxTurnsPerCycle - ran))
                                {
                                    var outcome = await ExecuteAutonomousAgentTurnAsync(shardId, candidate.ResidentId, consumeCp: true, stoppingToken);
                                    if (outcome.Succeeded && !string.Equals(outcome.ActionTaken, "IDLE_SCOUT", StringComparison.Ordinal))
                                    {
                                        _lastAutoTurnUtc[candidate.ResidentId] = nowReal;
                                    }

                                    ran++;
                                }
                            }
                        }

                        if (ran > 0)
                        {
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

        // 1. Once a resident has a Tier 1+ home and doesn't yet co-own a landmark, try pitching a real
        //    ProposalGrain-backed unanimous Co-Owned Landmark with pooled escrow & specialty diversity (B1, FR-06, §6.5).
        var alreadyCoOwnsLandmark = map.Landmarks.Any(l => l.CoOwners.Any(o => string.Equals(o.UserId, resident.UserId, StringComparison.Ordinal)));
        var pendingCards = await resGrain.GetPendingEscalationsAsync();
        var hasLandmarkCard = pendingCards.Any(c => c.CardType == EscalationCardType.LandmarkRatify);
        var pitchCostCp = CivicEnergyPolicy.GetActionCost(ActionType.PitchLandmark);

        if (ownedPlot is { Tier: >= 1 }
            && !alreadyCoOwnsLandmark
            && !hasLandmarkCard
            && (!consumeCp || resident.CivicEnergy >= pitchCostCp))
        {
            var pitchOutcome = await TryPitchUnanimousLandmarkAsync(shardId, map, resident, consumeCp, ct);
            if (pitchOutcome is not null)
            {
                return pitchOutcome;
            }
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
            var refillHour = Math.Clamp(neighborhoodOptions.CpRefillUtcHour, 0, 23);
            return new AgentTurnOutcomeDto(
                false,
                "OUT_OF_CP",
                $"0 / 10 Civic Energy remaining today (refills at {refillHour:D2}:00 UTC).",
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
            if (simulationClock is VirtualSimulationClock vClock && nextTick > vClock.CurrentTick)
            {
                vClock.SetTick(nextTick);
            }

            await neighborhood.AdvanceTickAsync(nextTick);
        }

        _lastObservedTick = nextTick;
        var updated = await neighborhood.GetMapSnapshotAsync();
        await BroadcastMapUpdateAsync(shardId, updated, ct);
        return updated;
    }

    /// <summary>
    /// Orchestrates human resolution of a Decision Card strictly top-down (IProposalGrain -> IResidentAgentGrain,
    /// ADR-001 acyclic call hierarchy). For unanimous ProposalType.Landmark cards, construction NEVER starts
    /// until ALL consenting co-owners approve; any Veto/Counter immediately refunds every co-owner's escrow
    /// and dismisses sibling pending cards.
    /// </summary>
    public async Task<CommandResult> ResolveEscalationAsync(
        string shardId,
        string residentId,
        Guid escalationId,
        EscalationStatus decision,
        string? resolutionJson = null,
        CancellationToken ct = default)
    {
        var resGrain = grains.GetGrain<IResidentAgentGrain>(residentId);
        var resident = await resGrain.GetSnapshotAsync();
        var pending = await resGrain.GetPendingEscalationsAsync();
        var matching = pending.FirstOrDefault(e => e.EscalationId == escalationId);
        if (matching is null)
        {
            return CommandResult.Fail("ESCALATION_NOT_FOUND", $"Pending escalation '{escalationId}' not found.");
        }

        if (matching.ProposalId.HasValue)
        {
            var proposalId = matching.ProposalId.Value;
            var voteChoice = decision switch
            {
                EscalationStatus.Approved => VoteChoice.Approve,
                EscalationStatus.Countered => VoteChoice.CounterAmend,
                _ => VoteChoice.Veto
            };

            var propGrain = grains.GetGrain<IProposalGrain>(proposalId);
            var ratRes = await propGrain.RecordHumanRatificationAsync(residentId, voteChoice, resolutionJson);

            ProposalSnapshotDto? propSnap = null;
            try
            {
                propSnap = await propGrain.GetSnapshotAsync();
            }
            catch (InvalidOperationException)
            {
                // Proposal no longer exists; treat card as expired below.
            }

            if (!ratRes.Succeeded)
            {
                if (propSnap is null || propSnap.Status is ProposalStatus.Rejected or ProposalStatus.Expired or ProposalStatus.Ratified)
                {
                    var terminalCardStatus = propSnap?.Status switch
                    {
                        ProposalStatus.Ratified => EscalationStatus.Approved,
                        ProposalStatus.Rejected => EscalationStatus.Rejected,
                        _ => EscalationStatus.Expired
                    };

                    await resGrain.ResolveEscalationAsync(escalationId, terminalCardStatus, resolutionJson);

                    if (propSnap is { Status: ProposalStatus.Rejected or ProposalStatus.Expired })
                    {
                        foreach (var p in propSnap.Participants)
                        {
                            if (!string.Equals(p.ResidentId, residentId, StringComparison.Ordinal))
                            {
                                await grains.GetGrain<IResidentAgentGrain>(p.ResidentId)
                                    .DismissProposalEscalationAsync(proposalId, terminalCardStatus);
                            }
                        }

                        var failedMap = await grains.GetGrain<INeighborhoodGrain>(shardId).SyncFromStorageAsync();
                        await BroadcastMapUpdateAsync(shardId, failedMap, ct);
                    }
                }

                return ratRes;
            }

            // Close this resident's local card now that ratification succeeded.
            await resGrain.ResolveEscalationAsync(escalationId, decision, resolutionJson);

            if (propSnap is null)
            {
                return ratRes;
            }
            if (propSnap.Status == ProposalStatus.Ratified)
            {
                var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
                var updatedMap = await neighborhood.SyncFromStorageAsync();
                await BroadcastMapUpdateAsync(shardId, updatedMap, ct);

                if (storyEngine is not null)
                {
                    foreach (var p in propSnap.Participants)
                    {
                        if (!string.Equals(p.ResidentId, residentId, StringComparison.Ordinal))
                        {
                            storyEngine.RecordProposalInteractionDelta(residentId, p.ResidentId, +15, "Unanimously ratified a shared landmark together");
                        }
                    }
                }

                return CommandResult.Ok(ratRes.Message ?? $"Unanimous approval! Construction has begun with {propSnap.Participants.Count} co-owners.");
            }

            if (propSnap.Status == ProposalStatus.Rejected)
            {
                // Dismiss every sibling co-owner's pending card for this proposal & apply -0.15 (-15%) rapport delta.
                foreach (var p in propSnap.Participants)
                {
                    if (!string.Equals(p.ResidentId, residentId, StringComparison.Ordinal))
                    {
                        await grains.GetGrain<IResidentAgentGrain>(p.ResidentId)
                            .DismissProposalEscalationAsync(proposalId, EscalationStatus.Rejected);
                        storyEngine?.RecordProposalInteractionDelta(residentId, p.ResidentId, -15, "Declined shared landmark proposal; escrows refunded");
                    }
                }

                var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
                var updatedMap = await neighborhood.SyncFromStorageAsync();
                await BroadcastMapUpdateAsync(shardId, updatedMap, ct);

                return CommandResult.Ok(ratRes.Message ?? "Proposal declined — all escrowed materials were refunded to every co-owner.");
            }

            var approvedCount = propSnap.Participants.Count(p => p.ResponseStatus == ProposalResponseStatus.Accepted);
            var remainingCount = propSnap.Participants.Count - approvedCount;
            return CommandResult.Ok(
                $"Approval recorded ({approvedCount}/{propSnap.Participants.Count} co-owners). Waiting on {remainingCount} more co-owner{(remainingCount == 1 ? string.Empty : "s")} before construction begins.");
        }

        // Non-proposal dilemma card (e.g. dev scripted dilemma when ScriptedDilemmas=true): never launches unconsented landmarks.
        var res = await resGrain.ResolveEscalationAsync(escalationId, decision, resolutionJson);
        if (res.Succeeded && storyEngine is not null)
        {
            var outcomeMsg = await storyEngine.ApplyDilemmaConsequenceAsync(matching.ShardId, resident, matching, decision, ct);
            return CommandResult.Ok(outcomeMsg);
        }

        return res;
    }

    /// <summary>
    /// Verifies whether a ProposalId-backed LandmarkRatify card has reached unanimous ProposalStatus.Ratified
    /// and refreshes the neighborhood map snapshot. Never starts construction without unanimous consent.
    /// </summary>
    public async Task<bool> TryLaunchLandmarkFromDecisionCardAsync(
        string shardId,
        string residentId,
        HumanEscalationDto approvedCard,
        CancellationToken ct = default)
    {
        _ = residentId;
        if (approvedCard.CardType != EscalationCardType.LandmarkRatify || !approvedCard.ProposalId.HasValue)
        {
            return false;
        }

        var propSnap = await grains.GetGrain<IProposalGrain>(approvedCard.ProposalId.Value).GetSnapshotAsync();
        if (propSnap.Status != ProposalStatus.Ratified)
        {
            return false;
        }

        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var updatedMap = await neighborhood.SyncFromStorageAsync();
        await BroadcastMapUpdateAsync(shardId, updatedMap, ct);
        return true;
    }

    private async Task<AgentTurnOutcomeDto?> TryPitchUnanimousLandmarkAsync(
        string shardId,
        MapSnapshotDto map,
        ResidentSnapshotDto resident,
        bool consumeCp,
        CancellationToken ct)
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var activeProposals = await neighborhood.GetActiveProposalsAsync();
        var activeLandmarkProposals = activeProposals
            .Where(p => p.Type == ProposalType.Landmark && p.Status is ProposalStatus.Proposed or ProposalStatus.Countered)
            .ToArray();

        // Do not double-pitch if this resident is already on an open landmark proposal.
        var residentsInOpenLandmarkProposal = activeLandmarkProposals
            .SelectMany(p => p.Participants.Select(x => x.ResidentId))
            .ToHashSet(StringComparer.Ordinal);

        if (residentsInOpenLandmarkProposal.Contains(resident.ResidentId))
        {
            return null;
        }

        var targetedZones = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in activeLandmarkProposals)
        {
            if (TryExtractLandmarkZoneFromJson(prop.PayloadJson, out var z))
            {
                targetedZones.Add(z);
            }
        }

        var openVacantZones = map.Landmarks
            .Where(l => l.Status == LandmarkStatus.Vacant && !targetedZones.Contains(l.LandmarkZoneId))
            .ToArray();

        if (openVacantZones.Length == 0)
        {
            return null;
        }

        // Load eligible active neighbors not currently committed to another open landmark proposal.
        var eligibleOthers = new List<ResidentSnapshotDto>();
        foreach (var plot in map.Plots.Where(p => p.OwnerResidentId is not null && !string.Equals(p.OwnerResidentId, resident.ResidentId, StringComparison.Ordinal)))
        {
            var pid = plot.OwnerResidentId!;
            if (residentsInOpenLandmarkProposal.Contains(pid))
            {
                continue;
            }

            var otherSnap = await grains.GetGrain<IResidentAgentGrain>(pid).GetSnapshotAsync();
            if (otherSnap.Status != ResidentStatus.Active)
            {
                continue;
            }

            eligibleOthers.Add(otherSnap);
        }

        if (1 + eligibleOthers.Count < 3)
        {
            return null;
        }

        // Prefer partners who do not yet co-own a landmark and have strong total inventories.
        var orderedOthers = eligibleOthers
            .OrderBy(o => map.Landmarks.Any(l => l.CoOwners.Any(c => string.Equals(c.UserId, o.UserId, StringComparison.Ordinal))) ? 1 : 0)
            .ThenByDescending(o => o.Inventory.Sum(i => i.AvailableQty))
            .ThenBy(o => o.ResidentId, StringComparer.Ordinal)
            .ToList();

        var targetZone = openVacantZones[0];
        var candidateBlueprints = GetCandidateLandmarkBlueprints(targetZone.LandmarkZoneId, map.Landmarks);

        foreach (var bp in candidateBlueprints)
        {
            if (1 + orderedOthers.Count < bp.MinCoOwners)
            {
                continue;
            }

            var team = SelectDiverseCoOwnerTeam(resident, orderedOthers, bp);
            if (team is null)
            {
                continue;
            }

            var allocation = LandmarkCostAllocator.TryAllocatePooledCost(bp, team);
            // If minimum team size cannot quite afford the pooled cost, try expanding up to bp.MaxCoOwners.
            if (!allocation.Succeeded && team.Count < bp.MaxCoOwners)
            {
                var expanded = new List<ResidentSnapshotDto>(team);
                foreach (var extra in orderedOthers)
                {
                    if (expanded.Count >= bp.MaxCoOwners)
                    {
                        break;
                    }

                    if (expanded.Any(e => string.Equals(e.ResidentId, extra.ResidentId, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    expanded.Add(extra);
                    var retryAlloc = LandmarkCostAllocator.TryAllocatePooledCost(bp, expanded);
                    if (retryAlloc.Succeeded)
                    {
                        team = expanded;
                        allocation = retryAlloc;
                        break;
                    }
                }
            }

            if (!allocation.Succeeded)
            {
                continue;
            }

            var proposalId = Guid.NewGuid();
            var landmarkTitle = FormatLandmarkName(targetZone.LandmarkZoneId, bp.Id);
            var partnerIds = team
                .Where(t => !string.Equals(t.ResidentId, resident.ResidentId, StringComparison.Ordinal))
                .Select(t => t.ResidentId)
                .ToArray();

            var pitchPayload = new PitchLandmarkAction(
                targetZone.LandmarkZoneId,
                bp.Id,
                partnerIds,
                $"{ShortName(resident.DisplayName)} pitched {landmarkTitle} with {partnerIds.Length} neighbors.");

            var payloadJson = JsonSerializer.Serialize(pitchPayload, JsonOptions);
            var expiresAtTick = map.CurrentTick + SimulationTimeConstants.CivicProposalTtlTicks;

            var propGrain = grains.GetGrain<IProposalGrain>(proposalId);
            var initRes = await propGrain.InitiatePooledAsync(
                shardId,
                resident.ResidentId,
                ProposalType.Landmark,
                payloadJson,
                allocation.Contributions,
                expiresAtTick);

            if (!initRes.Succeeded)
            {
                continue;
            }

            if (consumeCp)
            {
                var pitchCostCp = CivicEnergyPolicy.GetActionCost(ActionType.PitchLandmark);
                var cpRes = await grains.GetGrain<IResidentAgentGrain>(resident.ResidentId)
                    .SpendCivicEnergyAsync(pitchCostCp, $"Pitched unanimous co-owned landmark {landmarkTitle} at {targetZone.LandmarkZoneId}.");
                if (!cpRes.Succeeded)
                {
                    // Roll back the just-initiated proposal atomically so zero escrows leak and zero free pitches occur.
                    await propGrain.RecordHumanRatificationAsync(resident.ResidentId, VoteChoice.Veto);
                    var currentRes = await grains.GetGrain<IResidentAgentGrain>(resident.ResidentId).GetSnapshotAsync();
                    return new AgentTurnOutcomeDto(false, "OUT_OF_CP", cpRes.Message ?? "Insufficient Civic Energy.", currentRes.CivicEnergy, map.CurrentTick);
                }
            }

            var createdAt = simulationClock is VirtualSimulationClock vClock ? vClock.CurrentUtc : DateTimeOffset.UtcNow;
            var expiresAt = simulationClock is VirtualSimulationClock vClockExp
                ? vClockExp.GetUtcAtTick(expiresAtTick)
                : DateTimeOffset.UtcNow.AddHours(48);

            var contribByResident = allocation.Contributions.ToDictionary(c => c.ResidentId, c => c.Escrow, StringComparer.Ordinal);
            var coOwnerNames = team.Select(t => ShortName(t.DisplayName)).ToArray();

            // Enqueue a linked LandmarkRatify Decision Card for EVERY co-owner (initiator + every partner!).
            foreach (var member in team)
            {
                var memberEscrow = contribByResident.TryGetValue(member.ResidentId, out var esc) ? esc : [];
                var shareLabel = memberEscrow.Count > 0
                    ? string.Join(", ", memberEscrow.Select(e => $"{e.Quantity} {FormatResourceName(e.Resource)}"))
                    : "0 materials (pooled by co-owners)";

                var otherNames = team
                    .Where(t => !string.Equals(t.ResidentId, member.ResidentId, StringComparison.Ordinal))
                    .Select(t => ShortName(t.DisplayName))
                    .ToArray();

                var card = new HumanEscalationDto(
                    Guid.NewGuid(),
                    shardId,
                    member.ResidentId,
                    ProposalId: proposalId,
                    EscalationCardType.LandmarkRatify,
                    JsonSerializer.Serialize(new
                    {
                        title = $"Co-Own {targetZone.LandmarkZoneId} · {landmarkTitle}",
                        summary = $"{ShortName(resident.DisplayName)} pitched {landmarkTitle} with {string.Join(", ", otherNames)}. Your escrowed share: {shareLabel}. All {team.Count} co-owners must approve within 48h before construction begins.",
                        pros = new[]
                        {
                            "Unlocks Stage 2 humans-only chat",
                            "+10 aesthetic score for nearby plots",
                            $"Co-owned by {string.Join(", ", coOwnerNames)}"
                        },
                        cons = new[]
                        {
                            $"Escrows {shareLabel}",
                            $"Requires unanimous approval ({team.Count}/{team.Count}, 48h window)"
                        },
                        approveLabel = "Approve & Commit",
                        counterLabel = "Decline & Re-pitch",
                        vetoLabel = "Veto & Refund",
                        proposalId,
                        landmarkZoneId = targetZone.LandmarkZoneId,
                        blueprintId = bp.Id,
                        partnerResidentIds = team.Where(t => !string.Equals(t.ResidentId, member.ResidentId, StringComparison.Ordinal)).Select(t => t.ResidentId).ToArray(),
                        coOwnerNames,
                        focusLandmarkZoneId = targetZone.LandmarkZoneId,
                        quorumHoursRemaining = 48
                    }, JsonOptions),
                    EscalationStatus.Pending,
                    expiresAt,
                    createdAt);

                await grains.GetGrain<IResidentAgentGrain>(member.ResidentId).EnqueueEscalationAsync(card);
            }

            if (storyEngine is not null && resident.OwnedPlotId.HasValue)
            {
                await storyEngine.BroadcastSpeechAsync(
                    new AgentSpeechEventDto(
                        Guid.NewGuid(),
                        shardId,
                        resident.ResidentId,
                        ShortName(resident.DisplayName),
                        resident.OwnedPlotId.Value,
                        $"Pitched {landmarkTitle} at {targetZone.LandmarkZoneId} with {string.Join(" & ", team.Where(t => t.ResidentId != resident.ResidentId).Select(t => ShortName(t.DisplayName)))}!",
                        "EXCITED",
                        "PITCH_LANDMARK",
                        null,
                        DateTimeOffset.UtcNow),
                    ct);
            }

            await cacheStore.EvictByTagAsync("spectator-snapshots", ct);
            var updatedRes = await grains.GetGrain<IResidentAgentGrain>(resident.ResidentId).GetSnapshotAsync();
            return new AgentTurnOutcomeDto(
                true,
                "PITCH_LANDMARK",
                $"{ShortName(resident.DisplayName)} pitched {landmarkTitle} ({targetZone.LandmarkZoneId}) with {team.Count} co-owners — all {team.Count} humans received Decision Cards.",
                updatedRes.CivicEnergy,
                map.CurrentTick);
        }

        return null;
    }

    private static List<LandmarkBlueprint> GetCandidateLandmarkBlueprints(string zoneId, IReadOnlyList<LandmarkSnapshotDto> landmarks)
    {
        var preferredId = SelectDistinctLandmarkBlueprint(zoneId, landmarks);
        var used = landmarks
            .Where(l => !string.IsNullOrWhiteSpace(l.BlueprintId))
            .Select(l => l.BlueprintId!)
            .ToHashSet(StringComparer.Ordinal);

        return BlueprintCatalog.LandmarkBlueprints
            .OrderBy(b => string.Equals(b.Id, preferredId, StringComparison.Ordinal) ? 0 : !used.Contains(b.Id) ? 1 : 2)
            .ThenBy(b => b.MinCoOwners)
            .ThenBy(b => b.Costs.Values.Sum())
            .ToList();
    }

    private static List<ResidentSnapshotDto>? SelectDiverseCoOwnerTeam(
        ResidentSnapshotDto initiator,
        List<ResidentSnapshotDto> orderedOthers,
        LandmarkBlueprint blueprint)
    {
        var team = new List<ResidentSnapshotDto>(blueprint.MaxCoOwners) { initiator };
        var coveredSpecialties = new HashSet<CraftSpecialty> { initiator.Specialty };

        // Pass 1: maximize distinct Craft Specialties first (prioritizing materials needed by the blueprint).
        var neededResources = blueprint.Costs.Keys.ToHashSet();
        var specialtyRanked = orderedOthers
            .OrderByDescending(o => neededResources.Contains(BlueprintCatalog.GetProducedResource(o.Specialty)) ? 1 : 0)
            .ThenByDescending(o => o.Inventory.Sum(i => i.AvailableQty))
            .ThenBy(o => o.ResidentId, StringComparer.Ordinal)
            .ToList();

        foreach (var candidate in specialtyRanked)
        {
            if (team.Count >= blueprint.MinCoOwners && coveredSpecialties.Count >= blueprint.MinDistinctSpecialties)
            {
                break;
            }

            if (coveredSpecialties.Add(candidate.Specialty))
            {
                team.Add(candidate);
            }
        }

        if (coveredSpecialties.Count < blueprint.MinDistinctSpecialties)
        {
            return null;
        }

        // Pass 2: if still below MinCoOwners, fill remaining seats from orderedOthers.
        foreach (var candidate in specialtyRanked)
        {
            if (team.Count >= blueprint.MinCoOwners)
            {
                break;
            }

            if (!team.Any(t => string.Equals(t.ResidentId, candidate.ResidentId, StringComparison.Ordinal)))
            {
                team.Add(candidate);
            }
        }

        return team.Count >= blueprint.MinCoOwners && team.Count <= blueprint.MaxCoOwners ? team : null;
    }

    private static bool TryExtractLandmarkZoneFromJson(string payloadJson, out string zoneId)
    {
        zoneId = string.Empty;
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("landmark_zone_id", out var z) || doc.RootElement.TryGetProperty("landmarkZoneId", out z))
            {
                zoneId = z.GetString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(zoneId);
            }
        }
        catch (JsonException)
        {
        }

        return false;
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
        var updated = await neighborhood.SyncFromStorageAsync();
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
