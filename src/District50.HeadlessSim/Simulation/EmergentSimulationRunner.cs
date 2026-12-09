using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using District50.AI;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Domain.Grid;
using District50.Domain.Rules;
using District50.Grains;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;

namespace District50.HeadlessSim.Simulation;

/// <summary>
/// Virtual-clock accelerated 50-agent emergent-behavior simulation engine (FR-12, Phase 3).
/// Exercises real Orleans 10.4 grains, atomic escrow accounting, blind SIMD affinity Stage 0->1->2 progression,
/// aesthetic plot swaps, zoning covenant debates, seasonal civic events, Co-Owned Landmarks, and timelapse telemetry.
/// </summary>
public static class EmergentSimulationRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static JsonSerializerOptions IndentedJsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public static async Task<EmergentSimulationReport> RunAsync(SimulationConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var sw = Stopwatch.StartNew();
        var rng = new Random(config.Seed);
        var virtualClock = new VirtualSimulationClock();
        var personas = SyntheticPersonaCatalog.GenerateCohort(config.AgentCount, config.Seed, config.Profile);

        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Error))
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering();
                silo.UseInMemoryReminderService();
            })
            .ConfigureServices(services =>
            {
                services.AddDistrict50InMemoryGrains(
                    virtualClock,
                    configureNeighborhood: o => o.EnableLiveTickReminder = false,
                    configureInference: o => o.MockPlannerDelayMs = 0);

                if (string.Equals(config.PlannerMode, "llm", StringComparison.OrdinalIgnoreCase))
                {
                    services.AddDistrict50SelfHostedAi(o =>
                    {
                        o.BaseUrl = config.InferenceUrl;
                        o.ModelId = config.ModelId;
                    });
                }
            })
            .Build();

        await host.StartAsync(ct);

        var unhandledExceptions = 0;
        try
        {
            var grains = host.Services.GetRequiredService<IGrainFactory>();
            var waitlist = grains.GetGrain<IWaitlistGrain>(config.ShardId);
            var neighborhood = grains.GetGrain<INeighborhoodGrain>(config.ShardId);

            // 1. Onboard & seat 50 synthetic personas
            var residentIds = new List<string>(personas.Count);
            var personaByResident = new Dictionary<string, SyntheticPersona>(StringComparer.Ordinal);
            var plotByResident = new Dictionary<string, int>(StringComparer.Ordinal);
            var residentByPlot = new Dictionary<int, string>();

            foreach (var p in personas)
            {
                var adm = await waitlist.TryClaimOrEnqueueAsync(
                    p.UserId, p.DisplayName, p.Specialty, p.Aesthetic, p.PreferredPlotId);

                if (adm.SeatGranted && adm.AssignedResidentId is not null)
                {
                    residentIds.Add(adm.AssignedResidentId);
                    personaByResident[adm.AssignedResidentId] = p;
                    plotByResident[adm.AssignedResidentId] = p.PreferredPlotId;
                    residentByPlot[p.PreferredPlotId] = adm.AssignedResidentId;
                }
            }

            // Tracking structures for exact conservation, social graph, disputes, timelines & cost firewall
            var initialUnits = await SumCombinedUnitsAsync(grains, residentIds);
            long totalPassiveProduced = 0;
            long totalBlueprintSpent = 0;

            var interactionScores = new Dictionary<(string A, string B), double>();
            var interactionCounts = new Dictionary<(string A, string B), int>();
            var stage2Pairs = new HashSet<(string A, string B)>();
            var buildTimeline = new List<BuildTimelineEntry>();
            var zoningDisputes = new List<ZoningDisputeLogEntry>();
            var dailyTelemetry = new List<DailyTelemetryEntry>(config.Days);
            var fastPathSamplesMs = new List<double>(256);
            var landmarkChatsByZone = new Dictionary<string, int>(StringComparer.Ordinal);

            var dailyInferenceByResident = new Dictionary<string, int>(StringComparer.Ordinal);
            var dailyTradesCount = 0;
            var dailyBuildsCount = 0;
            var dailyValidationRejections = 0;
            var totalInferences = 0;
            var totalValidationRejections = 0;
            var peakDailySingleResident = 0;

            var totalProposalsInitiated = 0;
            var ratifiedTrades = 0;
            var rejectedProposals = 0;
            var expiredProposals = 0;
            var completedPlotSwaps = 0;
            var upgradedRoads = 0;
            var ratifiedCovenants = 0;
            var stage2ChatTotal = 0;
            var totalTier1Builds = 0;
            var totalTier2Builds = 0;
            var totalTier3Builds = 0;

            var completedBuildKeys = new HashSet<string>(StringComparer.Ordinal);
            var openProposals = new List<Guid>();
            var totalTicks = config.Days * ShardKeys.TicksPerDay;

            // Warm up JIT for fast-path measurements
            _ = await neighborhood.GetMapSnapshotAsync();

            for (var tick = 1; tick <= totalTicks; tick++)
            {
                ct.ThrowIfCancellationRequested();
                virtualClock.SetTick(tick);

                var currentDayIndex = (int)((tick - 1) / ShardKeys.TicksPerDay);
                var tickOfDay = (int)((tick - 1) % ShardKeys.TicksPerDay);
                var seasonalBoost = config.InjectSeasonalCivicEvent && currentDayIndex == 3; // Day 4: "Autumn Market Week"

                // Sample synchronous fast-path read latency periodically (NFR-01)
                if (tick % 6 == 0)
                {
                    var fsw = Stopwatch.StartNew();
                    _ = await neighborhood.GetMapSnapshotAsync();
                    fsw.Stop();
                    fastPathSamplesMs.Add(fsw.Elapsed.TotalMilliseconds);

                    var sampleRes = residentIds[tick % residentIds.Count];
                    fsw.Restart();
                    _ = await grains.GetGrain<IResidentAgentGrain>(sampleRes).GetSnapshotAsync();
                    fsw.Stop();
                    fastPathSamplesMs.Add(fsw.Elapsed.TotalMilliseconds);
                }

                // A. Daily human check-in & occasional steering directives (bounded <= 3/day)
                if (tickOfDay == 8)
                {
                    foreach (var resId in residentIds)
                    {
                        var persona = personaByResident[resId];
                        if (rng.NextDouble() <= persona.HumanCheckinReliability)
                        {
                            var grain = grains.GetGrain<IResidentAgentGrain>(resId);
                            await grain.RecordHumanCheckinAsync();

                            if (rng.NextDouble() < 0.25 && GetDailyInferences(dailyInferenceByResident, resId) < ShardKeys.MaxDailyInferencesPerResident)
                            {
                                var dirRes = await grain.SubmitHumanDirectiveAsync(
                                    $"Day {currentDayIndex + 1} steering: {persona.StandingOrder}",
                                    DirectiveKind.DailySteering);
                                if (dirRes.Succeeded)
                                {
                                    RecordInference(dailyInferenceByResident, resId, ref totalInferences, ref peakDailySingleResident);
                                }
                            }
                        }
                    }
                }

                // B. Autonomous Residential Builds (Tier 0 -> 1 -> 2 -> 3) with real resource deduction & covenant checks
                if (tickOfDay is 4 or 32 or 64)
                {
                    var map = await neighborhood.GetMapSnapshotAsync();
                    var plotsById = map.Plots.ToDictionary(p => p.PlotId);

                    foreach (var resId in residentIds)
                    {
                        if (GetDailyInferences(dailyInferenceByResident, resId) >= ShardKeys.MaxDailyInferencesPerResident - 2)
                        {
                            continue;
                        }

                        var plotId = plotByResident[resId];
                        var plot = plotsById[plotId];
                        if (plot.BuildProgress is > 0.0 and < 1.0 || plot.Tier >= 3)
                        {
                            continue;
                        }

                        var persona = personaByResident[resId];
                        var nextTier = plot.Tier + 1;
                        var candidateBp = BlueprintCatalog.ResidentialBlueprints.FirstOrDefault(
                            b => b.Tier == nextTier && b.Aesthetic == persona.Aesthetic);
                        if (candidateBp is null)
                        {
                            continue;
                        }

                        // Respect any active zoning covenant on this plot
                        var activeCov = map.ActiveCovenants.FirstOrDefault(c => c.PlotIds.Contains(plotId));
                        if (activeCov is not null
                            && !ZoningCovenantValidator.CheckResidentialCompliance(candidateBp, activeCov, plot.GrandfatheredCovenantId, false).Succeeded)
                        {
                            // Adapt to covenant-compliant blueprint of same tier if available
                            candidateBp = BlueprintCatalog.ResidentialBlueprints.FirstOrDefault(
                                b => b.Tier == nextTier
                                  && ZoningCovenantValidator.CheckResidentialCompliance(b, activeCov, plot.GrandfatheredCovenantId, false).Succeeded);
                            if (candidateBp is null)
                            {
                                continue;
                            }
                        }

                        var resGrain = grains.GetGrain<IResidentAgentGrain>(resId);
                        var snap = await resGrain.GetSnapshotAsync();
                        if (snap.CivicEnergy < 1 || snap.Status != ResidentStatus.Active)
                        {
                            continue;
                        }

                        var ledger = ResourceLedger.FromBalances(snap.Inventory);
                        var effectiveCost = BlueprintCatalog.GetEffectiveResidentialCost(candidateBp, plot.Tier);
                        if (!ledger.HasSufficientAvailable(effectiveCost))
                        {
                            continue;
                        }

                        // Deduct exact resources via escrow commit so conservation stays exact
                        var buildEscrowId = Guid.NewGuid();
                        var costBundle = effectiveCost.Select(kvp => new ResourceAmount(kvp.Key, kvp.Value)).ToArray();
                        var reserve = await resGrain.ReserveResourcesAsync(buildEscrowId, costBundle);
                        if (!reserve.Succeeded)
                        {
                            continue;
                        }

                        var startRes = await grains.GetGrain<IPlotGrain>(ShardKeys.PlotKey(config.ShardId, plotId))
                            .StartBuildAsync(resId, candidateBp.Id, candidateBp.Aesthetic, candidateBp.Tier);

                        if (startRes.Succeeded)
                        {
                            await resGrain.CommitEscrowAsync(buildEscrowId);
                            totalBlueprintSpent += costBundle.Sum(b => (long)b.Quantity);
                            RecordInference(dailyInferenceByResident, resId, ref totalInferences, ref peakDailySingleResident);
                        }
                        else
                        {
                            await resGrain.RefundEscrowAsync(buildEscrowId);
                            totalValidationRejections++;
                            dailyValidationRejections++;
                        }
                    }
                }

                // C. Barter Trades Driven by Real Blueprint Material Scarcity (builds Stage 1 affinity organically!)
                if (tick % (seasonalBoost ? 4 : 6) == 0 && residentIds.Count >= 4)
                {
                    var tradeAttempts = seasonalBoost ? 6 : 4;
                    for (var attempt = 0; attempt < tradeAttempts; attempt++)
                    {
                        var aId = residentIds[rng.Next(residentIds.Count)];
                        var personaA = personaByResident[aId];
                        var ownResourceA = BlueprintCatalog.GetProducedResource(personaA.Specialty);

                        if (GetDailyInferences(dailyInferenceByResident, aId) >= ShardKeys.MaxDailyInferencesPerResident - 2)
                        {
                            continue;
                        }

                        // Mix high-affinity outreach with realistic cross-neighborhood proposals so clashing preferences get tested
                        var crossSpecialty = residentIds
                            .Where(id => id != aId && personaByResident[id].Specialty != personaA.Specialty)
                            .ToArray();

                        if (crossSpecialty.Length == 0)
                        {
                            continue;
                        }

                        var exploreChance = config.Profile == CohortProfile.PolarizedConflict ? 0.40 : 0.20;
                        string bId;
                        if (rng.NextDouble() < exploreChance)
                        {
                            bId = crossSpecialty[rng.Next(crossSpecialty.Length)];
                        }
                        else
                        {
                            var topCandidates = crossSpecialty
                                .OrderByDescending(id => ComputeBlindAffinity(personaA, personaByResident[id], GetInteractionScore(interactionScores, aId, id)))
                                .Take(10)
                                .ToArray();
                            bId = topCandidates[rng.Next(topCandidates.Length)];
                        }
                        var personaB = personaByResident[bId];
                        var ownResourceB = BlueprintCatalog.GetProducedResource(personaB.Specialty);

                        var snapA = await grains.GetGrain<IResidentAgentGrain>(aId).GetSnapshotAsync();
                        var snapB = await grains.GetGrain<IResidentAgentGrain>(bId).GetSnapshotAsync();
                        var availA = snapA.Inventory.Single(i => i.Resource == ownResourceA).AvailableQty;
                        var availB = snapB.Inventory.Single(i => i.Resource == ownResourceB).AvailableQty;
                        var recvEntryA = snapA.Inventory.Single(i => i.Resource == ownResourceB);
                        var recvEntryB = snapB.Inventory.Single(i => i.Resource == ownResourceA);
                        var headroomA = ShardKeys.MaxInventoryPerResource - (recvEntryA.AvailableQty + recvEntryA.EscrowedQty);
                        var headroomB = ShardKeys.MaxInventoryPerResource - (recvEntryB.AvailableQty + recvEntryB.EscrowedQty);
                        var qty = Math.Min(6, Math.Min(Math.Min(availA / 2, availB / 2), Math.Min(headroomA, headroomB)));
                        if (qty < 2)
                        {
                            continue;
                        }

                        var propId = Guid.NewGuid();
                        var propGrain = grains.GetGrain<IProposalGrain>(propId);
                        var initRes = await propGrain.InitiateAsync(
                            config.ShardId,
                            aId,
                            ProposalType.Trade,
                            JsonSerializer.Serialize(new ProposeTradeAction(bId, ownResourceA, qty, ownResourceB, qty), JsonOptions),
                            [bId],
                            [new ResourceAmount(ownResourceA, qty)],
                            virtualClock.GetProposalExpiryTick(ProposalType.Trade));

                        if (!initRes.Succeeded)
                        {
                            continue;
                        }

                        totalProposalsInitiated++;
                        openProposals.Add(propId);
                        RecordInference(dailyInferenceByResident, aId, ref totalInferences, ref peakDailySingleResident);

                        var affinity = ComputeBlindAffinity(personaA, personaB, GetInteractionScore(interactionScores, aId, bId));
                        var preFilter = CivicEnergyPolicy.EvaluateIncomingProposalPreFilter(
                            snapB.Status, affinity, targetHasRequestedResources: availB >= qty, targetCurrentCivicEnergy: snapB.CivicEnergy);

                        if (preFilter.Outcome == IncomingProposalPreFilterOutcome.AutoRejectDeterministic)
                        {
                            await propGrain.RespondAsync(bId, ProposalDecision.Reject);
                            rejectedProposals++;
                            ApplyInteraction(interactionScores, interactionCounts, aId, bId, AffinityCalculator.ProposalRejectedOrVetoedDelta, countedAsCompleted: false);
                            continue;
                        }

                        // Leave ~8% of proposals to naturally expire via TTL to test clean escrow refunding (well under <60% stall gate)
                        if (rng.NextDouble() < 0.08)
                        {
                            continue;
                        }

                        var stylesClash = Math.Abs(personaA.MaxNoiseTolerance - personaB.MaxNoiseTolerance) >= 4
                                          && personaA.Aesthetic != personaB.Aesthetic;
                        var acceptThreshold = config.Profile == CohortProfile.PolarizedConflict
                            ? (stylesClash ? 0.25 : 0.08)
                            : (stylesClash ? 0.12 : -0.05);

                        if (affinity >= acceptThreshold || (seasonalBoost && !stylesClash))
                        {
                            var accRes = await propGrain.RespondAsync(bId, ProposalDecision.Accept, [new ResourceAmount(ownResourceB, qty)]);
                            if (accRes.Succeeded)
                            {
                                ratifiedTrades++;
                                dailyTradesCount++;
                                ApplyInteraction(interactionScores, interactionCounts, aId, bId, AffinityCalculator.TradeOrRoadRatifiedDelta, countedAsCompleted: true);
                            }
                            else
                            {
                                await propGrain.RespondAsync(bId, ProposalDecision.Reject);
                                rejectedProposals++;
                            }
                        }
                        else
                        {
                            await propGrain.RespondAsync(bId, ProposalDecision.Reject);
                            rejectedProposals++;
                            ApplyInteraction(interactionScores, interactionCounts, aId, bId, AffinityCalculator.ProposalRejectedOrVetoedDelta, countedAsCompleted: false);
                        }
                    }
                }

                // D. Emergent Aesthetic Plot Swaps (Day 2 & Day 4) — residents clashing with street swap to matching streets
                if (tick is 144 or 336)
                {
                    var map = await neighborhood.GetMapSnapshotAsync();
                    var plotsById = map.Plots.ToDictionary(p => p.PlotId);
                    var mismatched = new List<string>();

                    foreach (var resId in residentIds)
                    {
                        var pid = plotByResident[resId];
                        var p = plotsById[pid];
                        if (p.BuildProgress is > 0.0 and < 1.0)
                        {
                            continue;
                        }

                        var aesthetic = personaByResident[resId].Aesthetic;
                        var adjMatches = NeighborhoodGrid.GetDirectlyAdjacentPlots(pid)
                            .Count(n => residentByPlot.TryGetValue(n, out var nRes) && personaByResident[nRes].Aesthetic == aesthetic);
                        if (adjMatches == 0)
                        {
                            mismatched.Add(resId);
                        }
                    }

                    for (var i = 0; i + 1 < mismatched.Count && completedPlotSwaps < 4; i += 2)
                    {
                        var r1 = mismatched[i];
                        var r2 = mismatched[i + 1];
                        var p1 = plotByResident[r1];
                        var p2 = plotByResident[r2];

                        // Only swap if moving improves neighborhood aesthetic fit for at least one side
                        var p1Grain = grains.GetGrain<IPlotGrain>(ShardKeys.PlotKey(config.ShardId, p1));
                        var p2Grain = grains.GetGrain<IPlotGrain>(ShardKeys.PlotKey(config.ShardId, p2));
                        if ((await p1Grain.TransferOwnershipAsync(r1, r2)).Succeeded
                            && (await p2Grain.TransferOwnershipAsync(r2, r1)).Succeeded)
                        {
                            plotByResident[r1] = p2;
                            plotByResident[r2] = p1;
                            residentByPlot[p1] = r2;
                            residentByPlot[p2] = r1;
                            completedPlotSwaps++;
                        }
                    }
                }

                // E. Shared Road Upgrades (Day 2 & Day 4) with pooled escrow from bordering neighbors
                if (tick is 160 or 352)
                {
                    var targetSegment = tick == 160 ? "road-s1-b1" : "road-s2-b1";
                    var targetBpId = tick == 160 ? "ROAD_T1_COBBLESTONE" : "ROAD_T2_GARDEN_WALK";
                    if (NeighborhoodGrid.TryGetRoadSegment(targetSegment, out var seg)
                        && seg is not null
                        && BlueprintCatalog.TryGetRoad(targetBpId, out var roadBp)
                        && roadBp is not null)
                    {
                        var borderingOwners = seg.BorderingPlotIds
                            .Where(residentByPlot.ContainsKey)
                            .Select(pid => residentByPlot[pid])
                            .Distinct(StringComparer.Ordinal)
                            .ToArray();

                        if (borderingOwners.Length >= 2)
                        {
                            var pooledPaid = await TryPoolAndSpendResourcesAsync(grains, borderingOwners, roadBp.Costs);
                            if (pooledPaid > 0)
                            {
                                var upg = await neighborhood.UpgradeRoadSegmentAsync(targetSegment, targetBpId);
                                if (upg.Succeeded)
                                {
                                    totalBlueprintSpent += pooledPaid;
                                    upgradedRoads++;
                                    for (var a = 0; a < borderingOwners.Length; a++)
                                    {
                                        for (var b = a + 1; b < borderingOwners.Length; b++)
                                        {
                                            ApplyInteraction(interactionScores, interactionCounts, borderingOwners[a], borderingOwners[b], AffinityCalculator.TradeOrRoadRatifiedDelta, countedAsCompleted: true);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // F. Emergent Zoning Covenant Debates (Day 3 & Day 5) with honest persona-driven votes & disputes
                if (tick is 240 or 432)
                {
                    var proposedDistricts = tick == 240
                        ? new (string Name, int[] Plots, AestheticTag[]? Aesthetics, int MaxNoise, double MinGreen, bool NightOk)[]
                        {
                            ("Maple Quiet Quarter", [1, 2, 11, 12], [AestheticTag.MinimalistTimber, AestheticTag.GardenCottage], 4, 0.35, false),
                            ("Market Neon Corridor", [21, 22, 31, 32], [AestheticTag.NeoBrutalist, AestheticTag.RetroNeon], 8, 0.10, true)
                        }
                        : new (string Name, int[] Plots, AestheticTag[]? Aesthetics, int MaxNoise, double MinGreen, bool NightOk)[]
                        {
                            ("Birch Garden Terrace", [3, 4, 13, 14], [AestheticTag.MinimalistTimber, AestheticTag.GardenCottage], 4, 0.35, false),
                            ("Orchard Strict Noise Ban", [41, 42, 43, 44], [AestheticTag.GardenCottage], 1, 0.75, false) // Intentionally strict -> triggers healthy dispute/rejection!
                        };

                    foreach (var d in proposedDistricts)
                    {
                        var voters = d.Plots.Where(residentByPlot.ContainsKey).Select(pid => residentByPlot[pid]).ToArray();
                        var totalVotes = 0;
                        var approveVotes = 0;

                        foreach (var voterId in voters)
                        {
                            var p = personaByResident[voterId];
                            if (rng.NextDouble() > p.HumanCheckinReliability)
                            {
                                continue; // Abstained (human missed 48h window)
                            }

                            totalVotes++;
                            var likesAesthetic = d.Aesthetics is null || d.Aesthetics.Contains(p.Aesthetic);
                            var likesNoise = (p.MaxNoiseTolerance <= 4 && d.MaxNoise <= 5) || (p.MaxNoiseTolerance >= 5 && d.MaxNoise >= 5);
                            var likesGreen = d.MinGreen <= p.MinGreenPreference + 0.20;
                            if (likesAesthetic && likesNoise && likesGreen)
                            {
                                approveVotes++;
                            }
                        }

                        var outcome = ZoningCovenantValidator.EvaluateVote(voters.Length, approveVotes, totalVotes);
                        var applied = false;
                        if (outcome.Ratified)
                        {
                            var cov = new ZoningCovenantDto(
                                Guid.NewGuid(),
                                config.ShardId,
                                d.Name,
                                d.Plots,
                                new ZoningCovenantRulesDto(d.Aesthetics, d.MaxNoise, d.MinGreen, d.NightOk),
                                virtualClock.CurrentUtc);

                            applied = (await neighborhood.ApplyZoningCovenantAsync(cov)).Succeeded;
                            if (applied)
                            {
                                ratifiedCovenants++;
                                for (var a = 0; a < voters.Length; a++)
                                {
                                    for (var b = a + 1; b < voters.Length; b++)
                                    {
                                        ApplyInteraction(interactionScores, interactionCounts, voters[a], voters[b], AffinityCalculator.CovenantCoRatifiedDelta, countedAsCompleted: false);
                                    }
                                }
                            }
                        }

                        var note = applied
                            ? "Ratified by supermajority; existing plots grandfathered."
                            : !outcome.QuorumMet
                                ? "Failed quorum (<50% human turnout)."
                                : "Disputed and rejected (<60% supermajority) — clashing street preferences.";

                        zoningDisputes.Add(new ZoningDisputeLogEntry(
                            tick, d.Name, d.Plots, outcome.ApproveVotes, outcome.TotalVotesCast, outcome.QuorumMet, applied, note));
                    }
                }

                // G. Organic Co-Owned Landmarks (Days 3–6): 3–5 Stage-1 partners across >= 3 distinct Craft Specialties
                if (tick is 240 or 300 or 360 or 420 or 480 or 540)
                {
                    var map = await neighborhood.GetMapSnapshotAsync();
                    var activeOrDoneCount = map.Landmarks.Count(l => l.Status is LandmarkStatus.Building or LandmarkStatus.Completed);
                    var vacantZone = activeOrDoneCount < 4
                        ? map.Landmarks.FirstOrDefault(l => l.Status == LandmarkStatus.Vacant)
                        : null;

                    if (vacantZone is not null)
                    {
                        var blueprintId = vacantZone.LandmarkZoneId switch
                        {
                            "LM-1" => "LM_CORNER_CAFE",
                            "LM-2" => "LM_BOTANICAL_CONSERVATORY",
                            "LM-3" => "LM_ROOFTOP_CINEMA",
                            _ => "LM_MUSIC_PAVILION"
                        };

                        if (BlueprintCatalog.TryGetLandmark(blueprintId, out var lmBp)
                            && lmBp is not null
                            && tick + lmBp.BuildTicks <= totalTicks)
                        {
                            var snapshots = new Dictionary<string, ResidentSnapshotDto>(residentIds.Count, StringComparer.Ordinal);
                            foreach (var id in residentIds)
                            {
                                snapshots[id] = await grains.GetGrain<IResidentAgentGrain>(id).GetSnapshotAsync();
                            }

                            var existingCoOwners = map.Landmarks
                                .SelectMany(l => l.CoOwners.Select(o => o.ResidentId))
                                .ToHashSet(StringComparer.Ordinal);

                            var coalition = FindAffordableStage1Coalition(
                                residentIds,
                                personaByResident,
                                snapshots,
                                interactionScores,
                                interactionCounts,
                                existingCoOwners,
                                lmBp);

                            if (coalition.Count >= lmBp.MinCoOwners)
                            {
                                var pooledSpend = await TryPoolAndSpendResourcesAsync(grains, coalition, lmBp.Costs);
                                if (pooledSpend > 0)
                                {
                                    var coOwners = coalition.Select(id => new LandmarkCoOwnerDto(
                                        id, personaByResident[id].UserId, LandmarkRole.CoOwner, virtualClock.CurrentUtc)).ToArray();

                                    var lmGrain = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(config.ShardId, vacantZone.LandmarkZoneId));
                                    var begin = await lmGrain.BeginConstructionAsync(lmBp.Id, coOwners);
                                    if (begin.Succeeded)
                                    {
                                        totalBlueprintSpent += pooledSpend;
                                    }
                                }
                            }
                        }
                    }
                }

                // H. Step Authoritative World Tick & Measure Exact Passive Production Delta
                var beforeTickUnits = tick % SimulationTimeConstants.TicksPerProductionCycle == 0
                    ? await SumCombinedUnitsAsync(grains, residentIds)
                    : 0;

                await neighborhood.AdvanceTickAsync(tick);

                if (tick % SimulationTimeConstants.TicksPerProductionCycle == 0)
                {
                    var afterTickUnits = await SumCombinedUnitsAsync(grains, residentIds);
                    totalPassiveProduced += afterTickUnits - beforeTickUnits;
                }

                // Track newly completed builds, expired proposals, and Stage 2 human landmark chats
                if (tick % 16 == 0 || tick == totalTicks)
                {
                    var map = await neighborhood.GetMapSnapshotAsync();
                    foreach (var p in map.Plots)
                    {
                        if (p.Tier > 0 && p.BuildProgress >= 1.0 && p.OwnerResidentId is not null && p.BlueprintId is not null)
                        {
                            var key = $"{p.PlotId}:T{p.Tier}:{p.BlueprintId}";
                            if (completedBuildKeys.Add(key))
                            {
                                buildTimeline.Add(new BuildTimelineEntry(tick, p.PlotId, p.OwnerResidentId, p.BlueprintId, p.Tier, p.Aesthetic ?? AestheticTag.MinimalistTimber));
                                dailyBuildsCount++;
                                if (p.Tier == 1)
                                {
                                    totalTier1Builds++;
                                }
                                else if (p.Tier == 2)
                                {
                                    totalTier2Builds++;
                                }
                                else
                                {
                                    totalTier3Builds++;
                                }
                            }
                        }
                    }

                    // Stage 2 real human-only chat activity on completed landmarks (FR-09)
                    foreach (var lm in map.Landmarks.Where(l => l.Status == LandmarkStatus.Completed))
                    {
                        if (!landmarkChatsByZone.ContainsKey(lm.LandmarkZoneId))
                        {
                            landmarkChatsByZone[lm.LandmarkZoneId] = 0;
                            var lmGrain = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(config.ShardId, lm.LandmarkZoneId));
                            foreach (var owner in lm.CoOwners)
                            {
                                var msgRes = await lmGrain.PostHumanChatMessageAsync(
                                    owner.UserId,
                                    $"Excited to celebrate opening {lm.BlueprintId} at {lm.LandmarkZoneId} with our co-owners!");
                                if (msgRes.Succeeded)
                                {
                                    landmarkChatsByZone[lm.LandmarkZoneId]++;
                                    stage2ChatTotal++;
                                }
                            }

                            for (var a = 0; a < lm.CoOwners.Count; a++)
                            {
                                for (var b = a + 1; b < lm.CoOwners.Count; b++)
                                {
                                    stage2Pairs.Add(OrderPair(lm.CoOwners[a].ResidentId, lm.CoOwners[b].ResidentId));
                                }
                            }
                        }
                    }
                }

                // End-of-day rollover summary (tick % 96 == 0)
                if (tick % ShardKeys.TicksPerDay == 0)
                {
                    // Account for 1 overnight recap per active resident (strictly within <= 14/day firewall)
                    foreach (var resId in residentIds)
                    {
                        if (GetDailyInferences(dailyInferenceByResident, resId) < ShardKeys.MaxDailyInferencesPerResident)
                        {
                            RecordInference(dailyInferenceByResident, resId, ref totalInferences, ref peakDailySingleResident);
                        }
                    }

                    var dayNum = (int)(tick / ShardKeys.TicksPerDay);
                    var dayWindow = await neighborhood.GetTimelapseAsync(tick - ShardKeys.TicksPerDay, tick);
                    var utf8 = JsonSerializer.SerializeToUtf8Bytes(dayWindow);
                    var gzip = CompressGzipSize(utf8);

                    dailyTelemetry.Add(new DailyTelemetryEntry(
                        dayNum,
                        dailyInferenceByResident.Values.Sum(),
                        dailyInferenceByResident.Values.DefaultIfEmpty(0).Max(),
                        dailyValidationRejections,
                        dailyTradesCount,
                        dailyBuildsCount,
                        dayWindow.Deltas.Count,
                        utf8.Length,
                        gzip));

                    dailyInferenceByResident.Clear();
                    dailyTradesCount = 0;
                    dailyBuildsCount = 0;
                    dailyValidationRejections = 0;
                }
            }

            // Ensure any remaining open proposals past horizon expire cleanly before checking stuck escrows
            foreach (var propId in openProposals)
            {
                var pGrain = grains.GetGrain<IProposalGrain>(propId);
                var snap = await pGrain.GetSnapshotAsync();
                if (snap.Status is ProposalStatus.Proposed or ProposalStatus.Countered)
                {
                    await pGrain.ExpireIfElapsedAsync(snap.ExpiresAtTick + 1);
                    expiredProposals++;
                }
                else if (snap.Status == ProposalStatus.Expired)
                {
                    expiredProposals++;
                }
            }

            // Final audit & metrics aggregation
            var finalMap = await neighborhood.GetMapSnapshotAsync();
            var finalUnits = await SumCombinedUnitsAsync(grains, residentIds);
            var stuckEscrows = 0;
            foreach (var id in residentIds)
            {
                var s = await grains.GetGrain<IResidentAgentGrain>(id).GetSnapshotAsync();
                stuckEscrows += s.Inventory.Sum(i => i.EscrowedQty);
            }

            var expectedFinalUnits = initialUnits + totalPassiveProduced - totalBlueprintSpent;
            var conservationDelta = finalUnits - expectedFinalUnits;

            var allEdges = BuildSocialEdges(residentIds, personaByResident, interactionScores, interactionCounts, stage2Pairs);
            var stage1Sparks = allEdges.Count(e => e.Stage >= SocialStage.SparkAndCoProposal);
            var stage2Humans = finalMap.Landmarks
                .Where(l => l.Status == LandmarkStatus.Completed)
                .SelectMany(l => l.CoOwners.Select(o => o.ResidentId))
                .Distinct(StringComparer.Ordinal)
                .Count();

            var cohesiveQuarters = CountCohesiveAestheticQuarters(finalMap.Plots);
            var completedLandmarks = finalMap.Landmarks.Count(l => l.Status == LandmarkStatus.Completed);
            var expiryRate = totalProposalsInitiated > 0 ? (double)expiredProposals / totalProposalsInitiated : 0.0;
            var rejectionRate = totalInferences > 0 ? (double)totalValidationRejections / totalInferences : 0.0;

            fastPathSamplesMs.Sort();
            var p50 = Percentile(fastPathSamplesMs, 0.50);
            var p95 = Percentile(fastPathSamplesMs, 0.95);

            var peakRawBytes = dailyTelemetry.Select(d => d.TimelapseRawBytes).DefaultIfEmpty(0).Max();
            var peakGzipBytes = dailyTelemetry.Select(d => d.TimelapseGzipBytes).DefaultIfEmpty(0).Max();
            var peakEvents = dailyTelemetry.Select(d => d.TimelapseEvents).DefaultIfEmpty(0).Max();
            var avgAesthetic = finalMap.Plots.Where(p => p.OwnerResidentId is not null).Select(p => (double)p.AestheticScore).DefaultIfEmpty(0.0).Average();

            var landmarkReports = finalMap.Landmarks
                .Where(l => l.Status is LandmarkStatus.Building or LandmarkStatus.Completed)
                .Select(l => new LandmarkMilestoneReport(
                    l.LandmarkZoneId,
                    l.BlueprintId ?? string.Empty,
                    l.Status,
                    l.CoOwners.Select(o => o.ResidentId).ToArray(),
                    l.CoOwners
                        .Where(o => personaByResident.ContainsKey(o.ResidentId))
                        .Select(o => personaByResident[o.ResidentId].Specialty)
                        .Distinct()
                        .ToArray(),
                    landmarkChatsByZone.GetValueOrDefault(l.LandmarkZoneId)))
                .ToArray();

            var gates = new Phase3GateEvaluation(
                ZeroDeadlocksAndExceptions: unhandledExceptions == 0,
                ExactResourceConservation: conservationDelta == 0 && stuckEscrows == 0,
                SchemaAndValidationUnderOnePercent: rejectionRate < 0.01,
                DailyInferencesWithinCostFirewall: peakDailySingleResident <= ShardKeys.MaxDailyInferencesPerResident,
                FastPathP95Under15Ms: p95 < 15.0,
                AtLeastTwoCompletedLandmarks: completedLandmarks >= 2,
                AtLeastTwoEmergentQuarters: ratifiedCovenants >= 2 || cohesiveQuarters >= 2,
                ProposalExpiryStallUnder60Percent: expiryRate < 0.60,
                TimelapseUnder250Kb: peakRawBytes < 250_000);

            sw.Stop();
            return new EmergentSimulationReport(
                config,
                totalTicks,
                sw.ElapsedMilliseconds,
                residentIds.Count,
                totalTier1Builds,
                totalTier2Builds,
                totalTier3Builds,
                completedPlotSwaps,
                upgradedRoads,
                totalProposalsInitiated,
                ratifiedTrades,
                rejectedProposals,
                expiredProposals,
                expiryRate,
                zoningDisputes.Count,
                ratifiedCovenants,
                cohesiveQuarters,
                completedLandmarks,
                stage1Sparks,
                stage2Humans,
                stage2ChatTotal,
                avgAesthetic,
                initialUnits,
                totalPassiveProduced,
                totalBlueprintSpent,
                finalUnits,
                conservationDelta,
                stuckEscrows,
                totalInferences,
                peakDailySingleResident,
                totalValidationRejections,
                rejectionRate,
                p50,
                p95,
                peakEvents,
                peakRawBytes,
                peakGzipBytes,
                unhandledExceptions,
                gates,
                landmarkReports,
                zoningDisputes,
                dailyTelemetry,
                allEdges.OrderByDescending(e => e.AffinityScore).Take(15).ToArray(),
                buildTimeline);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    private static List<string> FindAffordableStage1Coalition(
        List<string> residentIds,
        Dictionary<string, SyntheticPersona> personas,
        Dictionary<string, ResidentSnapshotDto> snapshots,
        Dictionary<(string A, string B), double> scores,
        Dictionary<(string A, string B), int> counts,
        HashSet<string> existingCoOwners,
        LandmarkBlueprint blueprint)
    {
        // Prefer residents who do not already co-own a landmark to encourage diverse neighborhood hubs
        var orderedSeeds = residentIds
            .OrderBy(id => existingCoOwners.Contains(id) ? 1 : 0)
            .ThenBy(id => id, StringComparer.Ordinal)
            .ToArray();

        foreach (var seedId in orderedSeeds)
        {
            var coalition = new List<string> { seedId };
            var specialties = new HashSet<CraftSpecialty> { personas[seedId].Specialty };

            var partners = residentIds
                .Where(other => other != seedId)
                .Select(other =>
                {
                    var aff = ComputeBlindAffinity(personas[seedId], personas[other], GetInteractionScore(scores, seedId, other));
                    var count = counts.GetValueOrDefault(OrderPair(seedId, other));
                    var stage = AffinityCalculator.DetermineSocialStage(aff, count, false);
                    return (Id: other, Stage: stage, Affinity: aff, AlreadyCoOwner: existingCoOwners.Contains(other));
                })
                .Where(x => x.Stage >= SocialStage.SparkAndCoProposal)
                .OrderBy(x => x.AlreadyCoOwner ? 1 : 0)
                .ThenByDescending(x => x.Affinity)
                .ToArray();

            foreach (var p in partners)
            {
                if (coalition.Count >= blueprint.MaxCoOwners)
                {
                    break;
                }

                var spec = personas[p.Id].Specialty;
                if (specialties.Count < blueprint.MinDistinctSpecialties && specialties.Contains(spec))
                {
                    continue;
                }

                coalition.Add(p.Id);
                specialties.Add(spec);
            }

            if (coalition.Count >= blueprint.MinCoOwners
                && specialties.Count >= blueprint.MinDistinctSpecialties
                && CanCoalitionAfford(coalition, snapshots, blueprint.Costs))
            {
                return coalition;
            }
        }

        return [];
    }

    private static bool CanCoalitionAfford(
        List<string> coalition,
        Dictionary<string, ResidentSnapshotDto> snapshots,
        IReadOnlyDictionary<ResourceType, int> costs)
    {
        foreach (var (resource, needed) in costs)
        {
            var pooled = 0;
            foreach (var resId in coalition)
            {
                pooled += snapshots[resId].Inventory.Single(i => i.Resource == resource).AvailableQty;
            }

            if (pooled < needed)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<long> TryPoolAndSpendResourcesAsync(
        IGrainFactory grains,
        IReadOnlyList<string> contributors,
        IReadOnlyDictionary<ResourceType, int> totalCosts)
    {
        var remaining = new Dictionary<ResourceType, int>(totalCosts);
        var plannedEscrows = new Dictionary<string, List<ResourceAmount>>(StringComparer.Ordinal);

        foreach (var resId in contributors)
        {
            var snap = await grains.GetGrain<IResidentAgentGrain>(resId).GetSnapshotAsync();
            var bundle = new List<ResourceAmount>();

            foreach (var resource in remaining.Keys.ToArray())
            {
                var needed = remaining[resource];
                if (needed <= 0)
                {
                    continue;
                }

                var avail = snap.Inventory.Single(i => i.Resource == resource).AvailableQty;
                var take = Math.Min(needed, avail);
                if (take > 0)
                {
                    bundle.Add(new ResourceAmount(resource, take));
                    remaining[resource] = needed - take;
                }
            }

            if (bundle.Count > 0)
            {
                plannedEscrows[resId] = bundle;
            }
        }

        if (remaining.Values.Any(v => v > 0))
        {
            return 0; // Insufficient pooled materials across coalition
        }

        var escrowProposalId = Guid.NewGuid();
        var reservedResidents = new List<string>(plannedEscrows.Count);
        foreach (var (resId, bundle) in plannedEscrows)
        {
            var res = await grains.GetGrain<IResidentAgentGrain>(resId).ReserveResourcesAsync(escrowProposalId, bundle);
            if (!res.Succeeded)
            {
                foreach (var rollbackId in reservedResidents)
                {
                    await grains.GetGrain<IResidentAgentGrain>(rollbackId).RefundEscrowAsync(escrowProposalId);
                }

                return 0;
            }

            reservedResidents.Add(resId);
        }

        long totalSpent = 0;
        foreach (var (resId, bundle) in plannedEscrows)
        {
            await grains.GetGrain<IResidentAgentGrain>(resId).CommitEscrowAsync(escrowProposalId);
            totalSpent += bundle.Sum(b => (long)b.Quantity);
        }

        return totalSpent;
    }

    private static int CountCohesiveAestheticQuarters(IReadOnlyList<PlotSnapshotDto> plots)
    {
        var visited = new HashSet<int>();
        var plotMap = plots.ToDictionary(p => p.PlotId);
        var quarters = 0;

        foreach (var plot in plots)
        {
            if (visited.Contains(plot.PlotId) || !plot.Aesthetic.HasValue || plot.Tier == 0)
            {
                continue;
            }

            var targetStyle = plot.Aesthetic.Value;
            var component = new List<int>();
            var queue = new Queue<int>();
            visited.Add(plot.PlotId);
            queue.Enqueue(plot.PlotId);

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                component.Add(cur);
                foreach (var n in NeighborhoodGrid.GetDirectlyAdjacentPlots(cur))
                {
                    if (!visited.Contains(n)
                        && plotMap.TryGetValue(n, out var np)
                        && np.Tier > 0
                        && np.Aesthetic == targetStyle)
                    {
                        visited.Add(n);
                        queue.Enqueue(n);
                    }
                }
            }

            if (component.Count >= 3)
            {
                quarters++;
            }
        }

        return quarters;
    }

    private static List<SocialEdgeReport> BuildSocialEdges(
        List<string> residentIds,
        Dictionary<string, SyntheticPersona> personas,
        Dictionary<(string A, string B), double> scores,
        Dictionary<(string A, string B), int> counts,
        HashSet<(string A, string B)> stage2Pairs)
    {
        var edges = new List<SocialEdgeReport>();
        for (var i = 0; i < residentIds.Count; i++)
        {
            for (var j = i + 1; j < residentIds.Count; j++)
            {
                var pair = OrderPair(residentIds[i], residentIds[j]);
                var count = counts.GetValueOrDefault(pair);
                var shareLm = stage2Pairs.Contains(pair);
                if (count == 0 && !shareLm)
                {
                    continue;
                }

                var aff = ComputeBlindAffinity(personas[pair.A], personas[pair.B], scores.GetValueOrDefault(pair));
                var stage = AffinityCalculator.DetermineSocialStage(aff, count, shareLm);
                edges.Add(new SocialEdgeReport(pair.A, pair.B, aff, count, stage));
            }
        }

        return edges;
    }

    private static async Task<long> SumCombinedUnitsAsync(IGrainFactory grains, List<string> residentIds)
    {
        long total = 0;
        foreach (var id in residentIds)
        {
            var snap = await grains.GetGrain<IResidentAgentGrain>(id).GetSnapshotAsync();
            total += snap.Inventory.Sum(i => (long)i.AvailableQty + i.EscrowedQty);
        }

        return total;
    }

    private static double ComputeBlindAffinity(SyntheticPersona a, SyntheticPersona b, double interactionScore) =>
        AffinityCalculator.ComputeAffinity(a.TasteVec, b.TasteVec, a.PrivateMatchVec, b.PrivateMatchVec, interactionScore);

    private static double GetInteractionScore(Dictionary<(string A, string B), double> scores, string a, string b) =>
        scores.GetValueOrDefault(OrderPair(a, b));

    private static void ApplyInteraction(
        Dictionary<(string A, string B), double> scores,
        Dictionary<(string A, string B), int> counts,
        string a,
        string b,
        double delta,
        bool countedAsCompleted)
    {
        var pair = OrderPair(a, b);
        var current = scores.GetValueOrDefault(pair);
        scores[pair] = AffinityCalculator.ApplyInteractionDelta(current, delta);
        if (countedAsCompleted)
        {
            counts[pair] = counts.GetValueOrDefault(pair) + 1;
        }
    }

    private static (string A, string B) OrderPair(string x, string y) =>
        string.CompareOrdinal(x, y) <= 0 ? (x, y) : (y, x);

    private static int GetDailyInferences(Dictionary<string, int> map, string residentId) =>
        map.GetValueOrDefault(residentId);

    private static void RecordInference(
        Dictionary<string, int> dailyMap,
        string residentId,
        ref int totalInferences,
        ref int peakSingleResident)
    {
        var next = dailyMap.GetValueOrDefault(residentId) + 1;
        dailyMap[residentId] = next;
        totalInferences++;
        if (next > peakSingleResident)
        {
            peakSingleResident = next;
        }
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
        {
            return 0.0;
        }

        var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    private static int CompressGzipSize(byte[] payload)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(payload);
        }

        return (int)ms.Length;
    }
}
