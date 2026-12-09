using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using District50.AI;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Grains;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;

var shardId = GetArg(args, "--shard", ShardKeys.DefaultShardId);
var seed = int.Parse(GetArg(args, "--seed", "42"), CultureInfo.InvariantCulture);
var days = int.Parse(GetArg(args, "--days", "7"), CultureInfo.InvariantCulture);
var agentCount = Math.Clamp(int.Parse(GetArg(args, "--agents", "50"), CultureInfo.InvariantCulture), 1, ShardKeys.MaxSeatsPerShard);
var planner = GetArg(args, "--planner", "deterministic");
var inferenceUrl = GetArg(args, "--inference-url", "http://localhost:8000/v1");
var modelId = GetArg(args, "--model", "google/gemma-4-E2B-it");
var outputPath = GetArg(args, "--output", string.Empty);

var virtualClock = new VirtualSimulationClock();
var rng = new Random(seed);

using var host = Host.CreateDefaultBuilder()
    .ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning))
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

        if (string.Equals(planner, "llm", StringComparison.OrdinalIgnoreCase))
        {
            services.AddDistrict50SelfHostedAi(o =>
            {
                o.BaseUrl = inferenceUrl;
                o.ModelId = modelId;
            });
        }
    })
    .Build();

await host.StartAsync();

var sw = Stopwatch.StartNew();
var grains = host.Services.GetRequiredService<IGrainFactory>();
var waitlist = grains.GetGrain<IWaitlistGrain>(shardId);
var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);

var specialties = Enum.GetValues<CraftSpecialty>();
var aesthetics = Enum.GetValues<AestheticTag>();
var residentIds = new List<string>(agentCount);
var userIdsByResident = new Dictionary<string, string>(StringComparer.Ordinal);
var specialtyByResident = new Dictionary<string, CraftSpecialty>(StringComparer.Ordinal);

for (var i = 0; i < agentCount; i++)
{
    var userId = $"sim-user-{i + 1:D2}";
    var spec = specialties[i % specialties.Length];
    var aesthetic = aesthetics[i % aesthetics.Length];

    var admission = await waitlist.TryClaimOrEnqueueAsync(
        userId,
        $"Citizen {i + 1:D2}",
        spec,
        aesthetic,
        preferredPlotId: i + 1);

    if (admission.SeatGranted && admission.AssignedResidentId is not null)
    {
        residentIds.Add(admission.AssignedResidentId);
        userIdsByResident[admission.AssignedResidentId] = userId;
        specialtyByResident[admission.AssignedResidentId] = spec;
    }
}

var ratifiedTrades = 0;
var rejectedOrExpiredTrades = 0;
var upgradedRoads = 0;
var ratifiedCovenants = 0;
var stage2ChatMessages = 0;

var totalTicks = days * ShardKeys.TicksPerDay;
for (var tick = 1; tick <= totalTicks; tick++)
{
    virtualClock.SetTick(tick);

    // Day 1 Morning (tick 2): Residents start Tier-1 dwellings matching their aesthetic
    if (tick == 2)
    {
        for (var i = 0; i < residentIds.Count; i++)
        {
            var resId = residentIds[i];
            var plotId = i + 1;
            var bp = BlueprintCatalog.ResidentialBlueprints.First(b => b.Tier == 1 && b.Aesthetic == aesthetics[i % aesthetics.Length]);
            var plotGrain = grains.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, plotId));
            await plotGrain.StartBuildAsync(resId, bp.Id, bp.Aesthetic, bp.Tier);
        }
    }

    // Every 8 ticks (~2 hours): Deterministic cross-specialty escrow trades
    if (tick % 8 == 0 && residentIds.Count >= 4)
    {
        for (var pair = 0; pair < 3; pair++)
        {
            var aIdx = rng.Next(residentIds.Count);
            var bIdx = (aIdx + 1 + rng.Next(residentIds.Count - 1)) % residentIds.Count;
            var aId = residentIds[aIdx];
            var bId = residentIds[bIdx];
            var offerRes = BlueprintCatalog.GetProducedResource(specialtyByResident[aId]);
            var reqRes = BlueprintCatalog.GetProducedResource(specialtyByResident[bId]);
            if (offerRes == reqRes)
            {
                continue;
            }

            var propId = Guid.NewGuid();
            var propGrain = grains.GetGrain<IProposalGrain>(propId);
            var initRes = await propGrain.InitiateAsync(
                shardId,
                aId,
                ProposalType.Trade,
                JsonSerializer.Serialize(new ProposeTradeAction(bId, offerRes, 3, reqRes, 3)),
                [bId],
                [new ResourceAmount(offerRes, 3)],
                virtualClock.GetProposalExpiryTick(ProposalType.Trade));

            if (!initRes.Succeeded)
            {
                continue;
            }

            if ((tick + pair) % 5 == 0)
            {
                await propGrain.RespondAsync(bId, ProposalDecision.Reject);
                rejectedOrExpiredTrades++;
            }
            else
            {
                var accRes = await propGrain.RespondAsync(bId, ProposalDecision.Accept, [new ResourceAmount(reqRes, 3)]);
                if (accRes.Succeeded)
                {
                    ratifiedTrades++;
                }
                else
                {
                    await propGrain.RespondAsync(bId, ProposalDecision.Reject);
                    rejectedOrExpiredTrades++;
                }
            }
        }
    }

    // Day 2 (tick 120): Upgrade 2 shared streets & ratify 2 distinct neighborhood covenants
    if (tick == 120)
    {
        if ((await neighborhood.UpgradeRoadSegmentAsync("road-s1-b1", "ROAD_T1_COBBLESTONE")).Succeeded)
        {
            upgradedRoads++;
        }

        if ((await neighborhood.UpgradeRoadSegmentAsync("road-s2-b1", "ROAD_T2_GARDEN_WALK")).Succeeded)
        {
            upgradedRoads++;
        }

        var cov1 = new ZoningCovenantDto(
            Guid.NewGuid(), shardId, "Maple Quiet Quarter", [1, 2, 11, 12],
            new ZoningCovenantRulesDto([AestheticTag.MinimalistTimber, AestheticTag.GardenCottage], 3, 0.4, false),
            virtualClock.CurrentUtc);
        if ((await neighborhood.ApplyZoningCovenantAsync(cov1)).Succeeded)
        {
            ratifiedCovenants++;
        }

        var cov2 = new ZoningCovenantDto(
            Guid.NewGuid(), shardId, "Cedar Terrace Commons", [21, 22, 31, 32],
            new ZoningCovenantRulesDto([AestheticTag.NeoBrutalist, AestheticTag.RetroNeon], 6, 0.1, true),
            virtualClock.CurrentUtc);
        if ((await neighborhood.ApplyZoningCovenantAsync(cov2)).Succeeded)
        {
            ratifiedCovenants++;
        }
    }

    // Day 3 (tick 220): Launch 2 Co-Owned Landmarks across 3 distinct specialties
    if (tick == 220 && residentIds.Count >= 6)
    {
        var lm1 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-1"));
        await lm1.BeginConstructionAsync("LM_CORNER_CAFE",
        [
            new LandmarkCoOwnerDto(residentIds[0], userIdsByResident[residentIds[0]], LandmarkRole.CoOwner, virtualClock.CurrentUtc),
            new LandmarkCoOwnerDto(residentIds[1], userIdsByResident[residentIds[1]], LandmarkRole.CoOwner, virtualClock.CurrentUtc),
            new LandmarkCoOwnerDto(residentIds[2], userIdsByResident[residentIds[2]], LandmarkRole.CoOwner, virtualClock.CurrentUtc)
        ]);

        var lm2 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-2"));
        await lm2.BeginConstructionAsync("LM_BOTANICAL_CONSERVATORY",
        [
            new LandmarkCoOwnerDto(residentIds[3], userIdsByResident[residentIds[3]], LandmarkRole.CoOwner, virtualClock.CurrentUtc),
            new LandmarkCoOwnerDto(residentIds[4], userIdsByResident[residentIds[4]], LandmarkRole.CoOwner, virtualClock.CurrentUtc),
            new LandmarkCoOwnerDto(residentIds[5], userIdsByResident[residentIds[5]], LandmarkRole.CoOwner, virtualClock.CurrentUtc)
        ]);
    }

    // Day 5 (tick 400): Post verified Stage 2 human chat messages on completed landmarks
    if (tick == 400 && residentIds.Count >= 6)
    {
        var lm1 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-1"));
        if ((await lm1.PostHumanChatMessageAsync(userIdsByResident[residentIds[0]], "Corner Cafe is open! Let's grab coffee.")).Succeeded)
        {
            stage2ChatMessages++;
        }

        var lm2 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-2"));
        if ((await lm2.PostHumanChatMessageAsync(userIdsByResident[residentIds[3]], "Conservatory bloom week starts now.")).Succeeded)
        {
            stage2ChatMessages++;
        }
    }

    await neighborhood.AdvanceTickAsync(tick);
}

var finalSnapshot = await neighborhood.GetMapSnapshotAsync();

// Check max 24-hour timelapse window payload size across all simulated days (FR-08: < 250 KB)
var max24hRawBytes = 0;
var max24hGzipBytes = 0;
var max24hEvents = 0;
for (var d = 0; d < days; d++)
{
    var fromTick = d * ShardKeys.TicksPerDay;
    var toTick = (d + 1) * ShardKeys.TicksPerDay;
    var window = await neighborhood.GetTimelapseAsync(fromTick, toTick);
    var utf8 = JsonSerializer.SerializeToUtf8Bytes(window);
    var gzipSize = CompressGzipSize(utf8);
    max24hRawBytes = Math.Max(max24hRawBytes, utf8.Length);
    max24hGzipBytes = Math.Max(max24hGzipBytes, gzipSize);
    max24hEvents = Math.Max(max24hEvents, window.Deltas.Count);
}

// Verify zero stuck escrows across all residents
var totalStuckEscrows = 0;
foreach (var resId in residentIds)
{
    var snap = await grains.GetGrain<IResidentAgentGrain>(resId).GetSnapshotAsync();
    totalStuckEscrows += snap.Inventory.Sum(i => i.EscrowedQty);
}

var completedBuilds = finalSnapshot.Plots.Count(p => p.Tier >= 1 && p.BuildProgress >= 1.0);
var completedLandmarks = finalSnapshot.Landmarks.Count(l => l.Status == LandmarkStatus.Completed);
sw.Stop();

var report = new
{
    ShardId = shardId,
    Planner = planner,
    Seed = seed,
    SimulatedDays = days,
    TotalTicks = totalTicks,
    SeatedResidents = residentIds.Count,
    OccupiedSeats = finalSnapshot.OccupiedSeats,
    CompletedBuilds = completedBuilds,
    RatifiedTrades = ratifiedTrades,
    RejectedOrExpiredTrades = rejectedOrExpiredTrades,
    UpgradedRoads = upgradedRoads,
    RatifiedCovenants = ratifiedCovenants,
    CompletedLandmarks = completedLandmarks,
    Stage2HumanChatMessages = stage2ChatMessages,
    StuckEscrowUnits = totalStuckEscrows,
    Peak24hTimelapseEventCount = max24hEvents,
    Peak24hTimelapseRawBytes = max24hRawBytes,
    Peak24hTimelapseGzipBytes = max24hGzipBytes,
    TimelapseUnder250KbGate = max24hRawBytes < 250_000,
    ElapsedWallMs = sw.ElapsedMilliseconds
};

var reportJson = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine(reportJson);

if (!string.IsNullOrWhiteSpace(outputPath))
{
    var dir = Path.GetDirectoryName(outputPath);
    if (!string.IsNullOrWhiteSpace(dir))
    {
        Directory.CreateDirectory(dir);
    }

    await File.WriteAllTextAsync(outputPath, reportJson);
}

await host.StopAsync();

if (totalStuckEscrows != 0 || max24hRawBytes >= 250_000 || completedBuilds == 0 || completedLandmarks < 2)
{
    return 1;
}

return 0;

static int CompressGzipSize(byte[] payload)
{
    using var ms = new MemoryStream();
    using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
    {
        gz.Write(payload);
    }

    return (int)ms.Length;
}

static string GetArg(string[] arguments, string flag, string defaultValue)
{
    for (var i = 0; i < arguments.Length - 1; i++)
    {
        if (string.Equals(arguments[i], flag, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[i + 1];
        }
    }

    return defaultValue;
}
