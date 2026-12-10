using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Grains.Notifications;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;

namespace District50.Silo.Infrastructure;

public sealed record DemoResidentInfo(
    string ShardId,
    string ResidentId,
    string UserId,
    string DisplayName,
    int PlotId,
    IReadOnlyList<string> CoOwnedLandmarkIds);

/// <summary>
/// Optional dev-only Founding-50 preview seeder (Simulation:SeedDemoNeighborhood=true).
/// Populates district-01 with 44 founding residents (leaving 6 vacant plots ready for live onboarding),
/// Tier 1-3 homes across all 4 aesthetics, upgraded roads, 2 ratified zoning covenants,
/// 3 completed Co-Owned Landmarks with Stage 2 human chat, 1 landmark under construction,
/// 24-hour timelapse history, and pending human decision cards.
/// </summary>
public sealed partial class FoundingNeighborhoodSeeder(
    IGrainFactory grains,
    IUserNotificationSink notifications,
    ILogger<FoundingNeighborhoodSeeder> logger) : IStartupTask
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly int[] ReservedVacantPlots = [5, 16, 25, 34, 43, 50];

    private static readonly string[] Names =
    [
        "Ada", "Bram", "Cora", "Dax", "Elin", "Finn", "Gale", "Hana", "Ivan", "Juno",
        "Kael", "Lina", "Milo", "Nora", "Omar", "Pia", "Quin", "Rhea", "Sora", "Theo",
        "Uma", "Vance", "Wren", "Xena", "Yuki", "Zane", "Aria", "Bryn", "Cyrus", "Dara",
        "Ezra", "Freya", "Gabe", "Hope", "Iris", "Joel", "Kira", "Liam", "Maya", "Nico",
        "Opal", "Paul", "Rory", "Sage", "Tess", "Uri", "Vera", "Wade", "Yara", "Zara"
    ];

    public DemoResidentInfo? DemoResident { get; private set; }

    public async Task Execute(CancellationToken cancellationToken)
    {
        const string shardId = ShardKeys.DefaultShardId;
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var current = await neighborhood.GetMapSnapshotAsync();
        if (current.OccupiedSeats > 0)
        {
            // Shard already persisted (e.g. PostgreSQL restart): hydrate DemoResident from Plot #1 cleanly!
            var plot1 = current.Plots.FirstOrDefault(p => p.PlotId == 1 && p.OwnerResidentId is not null)
                        ?? current.Plots.FirstOrDefault(p => p.OwnerResidentId is not null);
            if (plot1?.OwnerResidentId is not null)
            {
                var snap = await grains.GetGrain<IResidentAgentGrain>(plot1.OwnerResidentId).GetSnapshotAsync();
                var coOwned = current.Landmarks
                    .Where(l => l.CoOwners.Any(o => string.Equals(o.UserId, snap.UserId, StringComparison.Ordinal)))
                    .Select(l => l.LandmarkZoneId)
                    .ToArray();
                DemoResident = new DemoResidentInfo(shardId, snap.ResidentId, snap.UserId, snap.DisplayName, plot1.PlotId, coOwned);
            }

            return;
        }

        LogSeedingStarted(logger, shardId);

        var waitlist = grains.GetGrain<IWaitlistGrain>(shardId);
        var specialties = Enum.GetValues<CraftSpecialty>();
        var vacantSet = ReservedVacantPlots.ToHashSet();
        var seated = new List<(string ResidentId, string UserId, string Name, int PlotId, CraftSpecialty Specialty, AestheticTag Aesthetic)>();

        for (var plotId = 1; plotId <= ShardKeys.MaxSeatsPerShard; plotId++)
        {
            if (vacantSet.Contains(plotId))
            {
                continue;
            }

            var row = (plotId - 1) / 10;
            var aesthetic = row switch
            {
                0 or 1 => plotId % 2 == 0 ? AestheticTag.GardenCottage : AestheticTag.MinimalistTimber,
                2 or 3 => plotId % 2 == 0 ? AestheticTag.RetroNeon : AestheticTag.NeoBrutalist,
                _ => (AestheticTag)(plotId % 4)
            };

            var specialty = specialties[(plotId - 1) % specialties.Length];
            var userId = $"founding-{plotId:D2}";
            var displayName = $"{Names[(plotId - 1) % Names.Length]} #{plotId:D2}";

            var adm = await waitlist.TryClaimOrEnqueueAsync(userId, displayName, specialty, aesthetic, plotId);
            if (adm.SeatGranted && adm.AssignedResidentId is not null)
            {
                seated.Add((adm.AssignedResidentId, userId, displayName, plotId, specialty, aesthetic));
            }
        }

        // Kick off Tier 1 builds across almost all seated plots
        foreach (var r in seated)
        {
            var bp = BlueprintCatalog.ResidentialBlueprints.First(b => b.Tier == 1 && b.Aesthetic == r.Aesthetic);
            await grains.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, r.PlotId))
                .StartBuildAsync(r.ResidentId, bp.Id, bp.Aesthetic, bp.Tier);
        }

        // Advance 20 ticks so Tier-1 builds complete and generate rich timelapse history
        for (var t = 1; t <= 20; t++)
        {
            await neighborhood.AdvanceTickAsync(t);
        }

        // Upgrade 18 plots to Tier 2 and 4 showcase plots to Tier 3 (leaving a few actively building for scaffolding animations!)
        for (var i = 0; i < seated.Count; i++)
        {
            var r = seated[i];
            if (i % 2 == 0 && i < 36)
            {
                var bp2 = BlueprintCatalog.ResidentialBlueprints.First(b => b.Tier == 2 && b.Aesthetic == r.Aesthetic);
                await grains.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, r.PlotId))
                    .StartBuildAsync(r.ResidentId, bp2.Id, bp2.Aesthetic, bp2.Tier);
            }
        }

        for (var t = 21; t <= 56; t++)
        {
            await neighborhood.AdvanceTickAsync(t);
        }

        // Start a few Tier-3 builds and leave 3 plots visibly under construction
        for (var i = 0; i < 6 && i < seated.Count; i++)
        {
            var r = seated[i * 2];
            var bp3 = BlueprintCatalog.ResidentialBlueprints.First(b => b.Tier == 3 && b.Aesthetic == r.Aesthetic);
            await grains.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, r.PlotId))
                .StartBuildAsync(r.ResidentId, bp3.Id, bp3.Aesthetic, bp3.Tier);
        }

        // Upgrade 3 streets to show Cobblestone, Garden Walk, and Night Promenade
        await neighborhood.UpgradeRoadSegmentAsync("road-s1-b1", "ROAD_T2_GARDEN_WALK");
        await neighborhood.UpgradeRoadSegmentAsync("road-s2-b1", "ROAD_T1_COBBLESTONE");
        await neighborhood.UpgradeRoadSegmentAsync("road-s3-b1", "ROAD_T2_NIGHT_PROMENADE");

        // Ratify 2 distinct emergent zoning covenants
        await neighborhood.ApplyZoningCovenantAsync(new ZoningCovenantDto(
            Guid.NewGuid(),
            shardId,
            "Maple Quiet Quarter",
            [1, 2, 3, 4, 11, 12, 13, 14],
            new ZoningCovenantRulesDto([AestheticTag.MinimalistTimber, AestheticTag.GardenCottage], 4, 0.35, false),
            DateTimeOffset.UtcNow));

        await neighborhood.ApplyZoningCovenantAsync(new ZoningCovenantDto(
            Guid.NewGuid(),
            shardId,
            "Market Neon Corridor",
            [21, 22, 23, 24, 31, 32, 33],
            new ZoningCovenantRulesDto([AestheticTag.NeoBrutalist, AestheticTag.RetroNeon], 8, 0.10, true),
            DateTimeOffset.UtcNow));

        // Build 3 completed Co-Owned Landmarks (with primary demo resident co-owning LM-1 & LM-2) + 1 building landmark
        var now = DateTimeOffset.UtcNow;
        var lm1Owners = BuildCoOwners(seated, [0, 1, 2, 3], now);
        var lm2Owners = BuildCoOwners(seated, [0, 4, 5, 6, 7], now);
        var lm3Owners = BuildCoOwners(seated, [8, 9, 10, 11], now);
        var lm4Owners = BuildCoOwners(seated, [12, 13, 14, 15], now);

        await grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-1")).BeginConstructionAsync("LM_CORNER_CAFE", lm1Owners);
        await grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-2")).BeginConstructionAsync("LM_BOTANICAL_CONSERVATORY", lm2Owners);
        await grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-3")).BeginConstructionAsync("LM_ROOFTOP_CINEMA", lm3Owners);

        // Advance 66 ticks so LM-1..LM-3 complete and early Tier-3 builds finish
        for (var t = 57; t <= 122; t++)
        {
            await neighborhood.AdvanceTickAsync(t);
        }

        // Start LM-4 and advance partway so spectators see active communal landmark construction
        await grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-4")).BeginConstructionAsync("LM_MUSIC_PAVILION", lm4Owners);
        for (var t = 123; t <= 156; t++)
        {
            await neighborhood.AdvanceTickAsync(t);
        }

        // Seed warm human-only Stage 2 chat history on LM-1 and LM-2
        var lm1 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-1"));
        await lm1.PostHumanChatMessageAsync(lm1Owners[0].UserId, "Morning neighbors! Corner Cafe terrace officially opened today — love how the timber + flora palette came together.");
        await lm1.PostHumanChatMessageAsync(lm1Owners[1].UserId, "Just walked past on the new Garden Walk! Anyone up for pooling Stone for the South Promenade next?");
        await lm1.PostHumanChatMessageAsync(lm1Owners[2].UserId, "Count me in! My Masonry agent has +14 Stone stockpiled after overnight trades.");

        var lm2 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-2"));
        await lm2.PostHumanChatMessageAsync(lm2Owners[0].UserId, "The Botanical Conservatory glass roof looks gorgeous from the aerial view.");
        await lm2.PostHumanChatMessageAsync(lm2Owners[1].UserId, "Best Stage 2 hangout spot in District 01!");

        // Queue 3 realistic pending human decision cards for Demo Resident #1 (FR-07)
        if (seated.Count > 0)
        {
            var primary = seated[0];
            var primaryGrain = grains.GetGrain<IResidentAgentGrain>(primary.ResidentId);

            await primaryGrain.EnqueueEscalationAsync(new HumanEscalationDto(
                Guid.NewGuid(),
                shardId,
                primary.ResidentId,
                ProposalId: null,
                EscalationCardType.LandmarkRatify,
                JsonSerializer.Serialize(new
                {
                    title = "Co-Own LM-5 Neighborhood Court",
                    summary = "Neighbors Bram #02, Cora #03, and Dax #04 pitched a 4-specialty Neighborhood Court. Approve to start building LM-5 immediately!",
                    landmarkZoneId = "LM-5",
                    blueprintId = "LM_NEIGHBORHOOD_COURT",
                    partnerResidentIds = seated.Skip(1).Take(3).Select(s => s.ResidentId).ToArray(),
                    partnerCount = 4,
                    quorumHoursRemaining = 42
                }, JsonOptions),
                EscalationStatus.Pending,
                now.AddHours(42),
                now));

            await primaryGrain.EnqueueEscalationAsync(new HumanEscalationDto(
                Guid.NewGuid(),
                shardId,
                primary.ResidentId,
                ProposalId: null,
                EscalationCardType.ZoningVote,
                JsonSerializer.Serialize(new
                {
                    title = "Amendment: Maple Quiet Quarter Canopy Rule",
                    summary = "Raise minimum green ratio from 35% to 45% along Street 1. Existing Tier 1–3 homes remain grandfathered. 60% supermajority required.",
                    votesSoFar = "5 / 8",
                    quorumHoursRemaining = 36
                }, JsonOptions),
                EscalationStatus.Pending,
                now.AddHours(36),
                now));

            await primaryGrain.EnqueueEscalationAsync(new HumanEscalationDto(
                Guid.NewGuid(),
                shardId,
                primary.ResidentId,
                ProposalId: null,
                EscalationCardType.PlotSwap,
                JsonSerializer.Serialize(new
                {
                    title = "Voluntary Plot Swap Offer: Plot #01 <-> Plot #12",
                    summary = "Lina #12 loves the cedar avenue on Row 1 and offered a mutual swap with full structure preservation.",
                    quorumHoursRemaining = 24
                }, JsonOptions),
                EscalationStatus.Pending,
                now.AddHours(24),
                now));

            await notifications.EmitAsync(new UserNotificationDto(
                Guid.NewGuid(),
                primary.UserId,
                shardId,
                NotificationKind.InactivityWarningDay10,
                "Welcome to Founding Cohort #1",
                "Your agent built a Tier-3 Cedar Pavilion, ratified Maple Quiet Quarter, and co-owns LM-1 & LM-2. 3 decision cards await your review.",
                IsRead: false,
                now), cancellationToken);

            DemoResident = new DemoResidentInfo(shardId, primary.ResidentId, primary.UserId, primary.Name, primary.PlotId, ["LM-1", "LM-2"]);
        }

        LogSeedingCompleted(logger, shardId, seated.Count, ReservedVacantPlots.Length);
    }

    private static LandmarkCoOwnerDto[] BuildCoOwners(
        List<(string ResidentId, string UserId, string Name, int PlotId, CraftSpecialty Specialty, AestheticTag Aesthetic)> seated,
        int[] indices,
        DateTimeOffset now)
    {
        var owners = new List<LandmarkCoOwnerDto>(indices.Length);
        foreach (var idx in indices)
        {
            if (idx < seated.Count)
            {
                owners.Add(new LandmarkCoOwnerDto(seated[idx].ResidentId, seated[idx].UserId, LandmarkRole.CoOwner, now));
            }
        }

        return owners.ToArray();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Seeding Founding-50 preview neighborhood for shard {ShardId}...")]
    private static partial void LogSeedingStarted(ILogger logger, string shardId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Seeded shard {ShardId}: {SeatedCount} active residents, {VacantCount} vacant plots ready for live onboarding.")]
    private static partial void LogSeedingCompleted(ILogger logger, string shardId, int seatedCount, int vacantCount);
}
