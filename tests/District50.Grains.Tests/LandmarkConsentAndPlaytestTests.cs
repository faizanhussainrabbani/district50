using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Grains;
using District50.Grains.Grains;
using District50.Grains.Notifications;
using District50.Grains.Persistence;
using District50.Silo.Auth;
using District50.Silo.Hubs;
using District50.Silo.Infrastructure;
using District50.Silo.Moderation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Xunit;

namespace District50.Grains.Tests;

/// <summary>
/// Verification suite for Playtest Plan B1–B5, N2, N4 and Wave 0 solo dry-run invariants:
/// - Unanimous landmark consent (no premature build, no unconsented co-owner padding)
/// - Atomic multi-co-owner escrow commit on unanimous approval &amp; full refund on veto or 48h TTL expiry
/// - Craft Specialty diversity enforcement at ILandmarkGrain authority boundary
/// - Configurable MaxSeatsPerSpecialty, AllowedPlotIds, CpRefillUtcHour, DevRefillCpPerInGameDay, ScriptedDilemmas=false
/// - Notifications for DecisionCardPending, LandmarkRatified, LandmarkCompleted, and hourly rate-limited ChatMessage
/// </summary>
public sealed class LandmarkConsentAndPlaytestTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ExpectedTriadUserIds = ["u-alice", "u-bob", "u-carol"];
    private static int _portOffset;

    [Fact]
    public async Task UnanimousLandmarkProposal_NeverStartsUntilAllCoOwnersApprove_CommitsEscrowsAndNotifies()
    {
        var clock = new VirtualSimulationClock();
        await using var app = BuildPlaytestSilo(clock, new PlaytestOptions
        {
            WaveId = "W1-TEST",
            ScriptedDilemmas = false,
            MaxSeatsPerSpecialty = 1,
            AllowedPlotIds = [1, 2, 11],
            ChatNotificationCooldownMinutes = 60
        });
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var notifications = app.Services.GetRequiredService<IUserNotificationSink>();
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId);
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);

        var aliceAdm = await waitlist.TryClaimOrEnqueueAsync("u-alice", "Alice", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1);
        var bobAdm = await waitlist.TryClaimOrEnqueueAsync("u-bob", "Bob", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 2);
        var carolAdm = await waitlist.TryClaimOrEnqueueAsync("u-carol", "Carol", CraftSpecialty.AcousticsVenues, AestheticTag.RetroNeon, 11);
        Assert.True(aliceAdm.SeatGranted && bobAdm.SeatGranted && carolAdm.SeatGranted);

        var aliceId = aliceAdm.AssignedResidentId!;
        var bobId = bobAdm.AssignedResidentId!;
        var carolId = carolAdm.AssignedResidentId!;

        // Advance 48 ticks (+12 own resource each -> 24 Timber / 24 Stone / 24 Acoustics + 6 Flora each = 18 Flora)
        for (var t = 1; t <= 48; t++)
        {
            clock.SetTick(t);
            await neighborhood.AdvanceTickAsync(t);
        }

        Assert.True(BlueprintCatalog.TryGetLandmark("LM_CORNER_CAFE", out var cafe));
        var snaps = new[]
        {
            await grains.GetGrain<IResidentAgentGrain>(aliceId).GetSnapshotAsync(),
            await grains.GetGrain<IResidentAgentGrain>(bobId).GetSnapshotAsync(),
            await grains.GetGrain<IResidentAgentGrain>(carolId).GetSnapshotAsync()
        };

        var allocation = LandmarkCostAllocator.TryAllocatePooledCost(cafe!, snaps);
        Assert.True(allocation.Succeeded, allocation.Message);

        var proposalId = Guid.NewGuid();
        var proposal = grains.GetGrain<IProposalGrain>(proposalId);
        var payload = JsonSerializer.Serialize(
            new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", [bobId, carolId], "Let's open Corner Cafe together!"),
            JsonOptions);

        var initRes = await proposal.InitiatePooledAsync(
            ShardKeys.DefaultShardId,
            aliceId,
            ProposalType.Landmark,
            payload,
            allocation.Contributions,
            expiresAtTick: clock.CurrentTick + SimulationTimeConstants.CivicProposalTtlTicks);
        Assert.True(initRes.Succeeded, initRes.Message);

        // Verify ALL 3 participants start Pending (initiator's human must ratify too!) and resources are escrowed
        var propStart = await proposal.GetSnapshotAsync();
        Assert.Equal(ProposalStatus.Proposed, propStart.Status);
        Assert.All(propStart.Participants, p => Assert.Equal(ProposalResponseStatus.Pending, p.ResponseStatus));

        var aliceMid = await grains.GetGrain<IResidentAgentGrain>(aliceId).GetSnapshotAsync();
        Assert.True(aliceMid.Inventory.Sum(i => i.EscrowedQty) > 0);

        var lm1 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(ShardKeys.DefaultShardId, "LM-1"));
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);

        // 1st co-owner (Alice) approves -> MUST NOT start construction yet!
        Assert.True((await proposal.RecordHumanRatificationAsync(aliceId, VoteChoice.Approve)).Succeeded);
        Assert.Equal(ProposalStatus.Proposed, (await proposal.GetSnapshotAsync()).Status);
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);

        // 2nd co-owner (Bob) approves -> STILL MUST NOT start construction yet!
        Assert.True((await proposal.RecordHumanRatificationAsync(bobId, VoteChoice.Approve)).Succeeded);
        Assert.Equal(ProposalStatus.Proposed, (await proposal.GetSnapshotAsync()).Status);
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);

        // 3rd co-owner (Carol) approves -> Unanimous! Construction begins with EXACTLY 3 co-owners (no padding to 4!)
        Assert.True((await proposal.RecordHumanRatificationAsync(carolId, VoteChoice.Approve)).Succeeded);
        Assert.Equal(ProposalStatus.Ratified, (await proposal.GetSnapshotAsync()).Status);

        var lmBuilding = await lm1.GetSnapshotAsync();
        Assert.Equal(LandmarkStatus.Building, lmBuilding.Status);
        Assert.Equal("LM_CORNER_CAFE", lmBuilding.BlueprintId);
        Assert.Equal(3, lmBuilding.CoOwners.Count);
        Assert.Equal(
            ExpectedTriadUserIds,
            lmBuilding.CoOwners.Select(o => o.UserId).OrderBy(x => x, StringComparer.Ordinal).ToArray());

        // All escrows committed (0 remaining escrowed across all 3 residents)
        foreach (var rid in new[] { aliceId, bobId, carolId })
        {
            var post = await grains.GetGrain<IResidentAgentGrain>(rid).GetSnapshotAsync();
            Assert.Equal(0, post.Inventory.Sum(i => i.EscrowedQty));
        }

        // B4: LandmarkRatified notifications emitted to ALL 3 humans with friendly landmark display names
        var aliceRatified = Assert.Single(notifications.GetNotificationsForUser("u-alice"), n => n.Kind == NotificationKind.LandmarkRatified);
        Assert.Contains("Corner Café", aliceRatified.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("LM_CORNER_CAFE", aliceRatified.Title, StringComparison.Ordinal);
        Assert.Contains(notifications.GetNotificationsForUser("u-bob"), n => n.Kind == NotificationKind.LandmarkRatified);
        Assert.Contains(notifications.GetNotificationsForUser("u-carol"), n => n.Kind == NotificationKind.LandmarkRatified);

        // Complete construction -> LandmarkCompleted notifications emitted + Stage 2 chat unlocks
        Assert.True(await lm1.AdvanceBuildTickAsync(1.0, clock.CurrentTick + 48));
        var aliceCompleted = Assert.Single(notifications.GetNotificationsForUser("u-alice"), n => n.Kind == NotificationKind.LandmarkCompleted);
        Assert.Contains("Corner Café", aliceCompleted.Title, StringComparison.Ordinal);
        Assert.Contains(notifications.GetNotificationsForUser("u-bob"), n => n.Kind == NotificationKind.LandmarkCompleted);
        Assert.Contains(notifications.GetNotificationsForUser("u-carol"), n => n.Kind == NotificationKind.LandmarkCompleted);

        // B4: Stage 2 chat notifications emitted to OTHER co-owners with friendly display name, rate-limited to max 1/hour per room
        Assert.True((await lm1.PostHumanChatMessageAsync("u-alice", "First message in Corner Cafe!")).Succeeded);
        Assert.True((await lm1.PostHumanChatMessageAsync("u-alice", "Second message 1 minute later!")).Succeeded);

        Assert.DoesNotContain(notifications.GetNotificationsForUser("u-alice"), n => n.Kind == NotificationKind.ChatMessage);
        var bobChatNotif = Assert.Single(notifications.GetNotificationsForUser("u-bob"), n => n.Kind == NotificationKind.ChatMessage);
        Assert.Contains("Corner Café", bobChatNotif.Title, StringComparison.Ordinal);
        Assert.StartsWith("Alice:", bobChatNotif.Body, StringComparison.Ordinal);
        Assert.Single(notifications.GetNotificationsForUser("u-carol"), n => n.Kind == NotificationKind.ChatMessage);

        // Advance > 1 hour (5 ticks = 75 min) -> next chat message notifies again!
        clock.AdvanceTicks(5);
        Assert.True((await lm1.PostHumanChatMessageAsync("u-alice", "Anyone around this afternoon?")).Succeeded);
        Assert.Equal(2, notifications.GetNotificationsForUser("u-bob").Count(n => n.Kind == NotificationKind.ChatMessage));
    }

    [Fact]
    public async Task UnanimousLandmarkProposal_VetoOr48hExpiry_RefundsEveryCoOwnersEscrowAndBlocksBuild()
    {
        var clock = new VirtualSimulationClock();
        await using var app = BuildPlaytestSilo(clock, new PlaytestOptions { ScriptedDilemmas = false, MaxSeatsPerSpecialty = 1 });
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId);
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);

        var aliceId = (await waitlist.TryClaimOrEnqueueAsync("u-v1", "Alice", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1)).AssignedResidentId!;
        var bobId = (await waitlist.TryClaimOrEnqueueAsync("u-v2", "Bob", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 2)).AssignedResidentId!;
        var carolId = (await waitlist.TryClaimOrEnqueueAsync("u-v3", "Carol", CraftSpecialty.AcousticsVenues, AestheticTag.RetroNeon, 11)).AssignedResidentId!;

        for (var t = 1; t <= 48; t++)
        {
            clock.SetTick(t);
            await neighborhood.AdvanceTickAsync(t);
        }

        Assert.True(BlueprintCatalog.TryGetLandmark("LM_CORNER_CAFE", out var cafe));
        var beforeSnaps = new[]
        {
            await grains.GetGrain<IResidentAgentGrain>(aliceId).GetSnapshotAsync(),
            await grains.GetGrain<IResidentAgentGrain>(bobId).GetSnapshotAsync(),
            await grains.GetGrain<IResidentAgentGrain>(carolId).GetSnapshotAsync()
        };
        var beforeTotals = beforeSnaps.ToDictionary(
            s => s.ResidentId,
            s => s.Inventory.ToDictionary(i => i.Resource, i => i.AvailableQty),
            StringComparer.Ordinal);

        var allocation = LandmarkCostAllocator.TryAllocatePooledCost(cafe!, beforeSnaps);
        Assert.True(allocation.Succeeded);

        // ── Case 1: Veto refunds ALL escrows immediately ──
        var vetoPropId = Guid.NewGuid();
        var vetoProp = grains.GetGrain<IProposalGrain>(vetoPropId);
        var payload = JsonSerializer.Serialize(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", [bobId, carolId], "Corner Cafe"), JsonOptions);
        Assert.True((await vetoProp.InitiatePooledAsync(ShardKeys.DefaultShardId, aliceId, ProposalType.Landmark, payload, allocation.Contributions, clock.CurrentTick + 192)).Succeeded);

        Assert.True((await vetoProp.RecordHumanRatificationAsync(aliceId, VoteChoice.Approve)).Succeeded);
        Assert.True((await vetoProp.RecordHumanRatificationAsync(bobId, VoteChoice.Veto)).Succeeded);
        Assert.Equal(ProposalStatus.Rejected, (await vetoProp.GetSnapshotAsync()).Status);

        // Carol cannot ratify a rejected proposal
        var lateApprove = await vetoProp.RecordHumanRatificationAsync(carolId, VoteChoice.Approve);
        Assert.False(lateApprove.Succeeded);
        Assert.Equal("PROPOSAL_CLOSED", lateApprove.ErrorCode);

        var lm1 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(ShardKeys.DefaultShardId, "LM-1"));
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);

        // Exact 100% escrow refund verified for every participant
        foreach (var rid in new[] { aliceId, bobId, carolId })
        {
            var after = await grains.GetGrain<IResidentAgentGrain>(rid).GetSnapshotAsync();
            Assert.Equal(0, after.Inventory.Sum(i => i.EscrowedQty));
            foreach (var bal in after.Inventory)
            {
                Assert.Equal(beforeTotals[rid][bal.Resource], bal.AvailableQty);
            }
        }

        // ── Case 2: 48h (192-tick) TTL expiry refunds ALL escrows & dismisses stale escalations ──
        var expPropId = Guid.NewGuid();
        var expProp = grains.GetGrain<IProposalGrain>(expPropId);
        var expiryTick = clock.CurrentTick + SimulationTimeConstants.CivicProposalTtlTicks;
        Assert.True((await expProp.InitiatePooledAsync(ShardKeys.DefaultShardId, aliceId, ProposalType.Landmark, payload, allocation.Contributions, expiryTick)).Succeeded);

        foreach (var rid in new[] { aliceId, bobId, carolId })
        {
            await grains.GetGrain<IResidentAgentGrain>(rid).EnqueueEscalationAsync(new HumanEscalationDto(
                Guid.NewGuid(),
                ShardKeys.DefaultShardId,
                rid,
                expPropId,
                EscalationCardType.LandmarkRatify,
                "{\"title\":\"Co-Own LM-1\"}",
                EscalationStatus.Pending,
                clock.GetUtcAtTick(expiryTick),
                clock.CurrentUtc));
        }

        // Only Alice approves; Bob and Carol never answer within 48h
        Assert.True((await expProp.RecordHumanRatificationAsync(aliceId, VoteChoice.Approve)).Succeeded);

        clock.SetTick(expiryTick);
        await neighborhood.AdvanceTickAsync(expiryTick);

        Assert.Equal(ProposalStatus.Expired, (await expProp.GetSnapshotAsync()).Status);
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);
        foreach (var rid in new[] { aliceId, bobId, carolId })
        {
            var resGrain = grains.GetGrain<IResidentAgentGrain>(rid);
            var afterExp = await resGrain.GetSnapshotAsync();
            Assert.Equal(0, afterExp.Inventory.Sum(i => i.EscrowedQty));
            Assert.Empty(await resGrain.GetPendingEscalationsAsync());
        }
    }

    [Fact]
    public async Task LandmarkGrain_RejectsInsufficientSpecialtyDiversityAndRefundsProposalEscrows()
    {
        var clock = new VirtualSimulationClock();
        await using var app = BuildPlaytestSilo(clock, new PlaytestOptions { ScriptedDilemmas = false, MaxSeatsPerSpecialty = 12 });
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);

        // Only 2 distinct specialties across 3 co-owners (2 Timbercraft + 1 Masonry)
        var r1 = (await waitlist.TryClaimOrEnqueueAsync("u-s1", "S1", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1)).AssignedResidentId!;
        var r2 = (await waitlist.TryClaimOrEnqueueAsync("u-s2", "S2", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 2)).AssignedResidentId!;
        var r3 = (await waitlist.TryClaimOrEnqueueAsync("u-s3", "S3", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 11)).AssignedResidentId!;

        var propId = Guid.NewGuid();
        var prop = grains.GetGrain<IProposalGrain>(propId);
        var payload = JsonSerializer.Serialize(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", [r2, r3], "Missing 3rd specialty"), JsonOptions);
        Assert.True((await prop.InitiatePooledAsync(
            ShardKeys.DefaultShardId,
            r1,
            ProposalType.Landmark,
            payload,
            [
                new ProposalContributionDto(r1, [new ResourceAmount(ResourceType.Timber, 4)]),
                new ProposalContributionDto(r2, [new ResourceAmount(ResourceType.Timber, 4)]),
                new ProposalContributionDto(r3, [new ResourceAmount(ResourceType.Stone, 4)])
            ],
            expiresAtTick: 192)).Succeeded);

        Assert.True((await prop.RecordHumanRatificationAsync(r1, VoteChoice.Approve)).Succeeded);
        Assert.True((await prop.RecordHumanRatificationAsync(r2, VoteChoice.Approve)).Succeeded);

        // Final vote triggers ILandmarkGrain.BeginConstructionAsync -> rejected for insufficient specialty diversity & escrows refunded!
        var finalRes = await prop.RecordHumanRatificationAsync(r3, VoteChoice.Approve);
        Assert.False(finalRes.Succeeded);
        Assert.Equal("INSUFFICIENT_SPECIALTY_DIVERSITY", finalRes.ErrorCode);
        Assert.Equal(ProposalStatus.Rejected, (await prop.GetSnapshotAsync()).Status);

        var r1After = await grains.GetGrain<IResidentAgentGrain>(r1).GetSnapshotAsync();
        Assert.Equal(0, r1After.Inventory.Sum(i => i.EscrowedQty));
        Assert.Equal(12, r1After.Inventory.Single(i => i.Resource == ResourceType.Timber).AvailableQty);
    }

    [Fact]
    public async Task PlaytestFlags_EnforceSpecialtyCapAllowedPlotsRefillHourAndNoScriptedDilemmas()
    {
        var fakeTime = new ControllableTimeProvider(new DateTimeOffset(2026, 12, 12, 0, 30, 0, TimeSpan.Zero));
        var liveClock = new LiveSimulationClock(fakeTime, tempo: ShardTempoPreset.Live24MinDay);
        var ptOptions = new PlaytestOptions
        {
            WaveId = "W1-FLAGS",
            ScriptedDilemmas = false,
            MaxSeatsPerSpecialty = 1,
            AllowedPlotIds = [1, 2, 11],
            CpRefillUtcHour = 2,
            DevRefillCpPerInGameDay = false
        };

        await using var app = BuildPlaytestSilo(liveClock, ptOptions);
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var story = app.Services.GetRequiredService<NeighborhoodStoryEngine>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId);

        // N2: MaxSeatsPerSpecialty = 1 allows first Timbercraft, rejects second Timbercraft
        var seat1 = await waitlist.TryClaimOrEnqueueAsync("u-f1", "First", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, preferredPlotId: 25);
        Assert.True(seat1.SeatGranted);
        var snap1 = await grains.GetGrain<IResidentAgentGrain>(seat1.AssignedResidentId!).GetSnapshotAsync();
        // AllowedPlotIds = [1, 2, 11] redirected preferred plot 25 to open wave plot 1!
        Assert.Equal(1, snap1.OwnedPlotId);

        var dupSpec = await waitlist.TryClaimOrEnqueueAsync("u-f2", "Second", CraftSpecialty.Timbercraft, AestheticTag.GardenCottage, preferredPlotId: 2);
        Assert.False(dupSpec.SeatGranted);
        Assert.Contains("1/1", dupSpec.Message, StringComparison.Ordinal);

        // B2: ScriptedDilemmas = false never creates canned rotating cards
        var scripted = await story.EnsureFreshDilemmaAsync(ShardKeys.DefaultShardId, snap1, forceNew: true);
        Assert.Null(scripted);

        // B5: CpRefillUtcHour = 2 -> spending CP at 00:30 UTC does NOT refill at 01:30 UTC, DOES refill at 02:05 UTC!
        var resGrain = grains.GetGrain<IResidentAgentGrain>(seat1.AssignedResidentId!);
        Assert.True((await resGrain.SpendCivicEnergyAsync(6, "Morning work")).Succeeded);
        Assert.Equal(4, (await resGrain.GetSnapshotAsync()).CivicEnergy);

        fakeTime.Advance(TimeSpan.FromHours(1)); // 01:30 UTC (still before 02:00 UTC quota rollover)
        await neighborhood.AdvanceTickAsync(ShardKeys.TicksPerDay);
        Assert.Equal(4, (await resGrain.GetSnapshotAsync()).CivicEnergy);

        fakeTime.Advance(TimeSpan.FromMinutes(35)); // 02:05 UTC (crosses CpRefillUtcHour = 2!)
        await neighborhood.AdvanceTickAsync(ShardKeys.TicksPerDay + 1);
        Assert.Equal(ShardKeys.MaxCivicEnergy, (await resGrain.GetSnapshotAsync()).CivicEnergy);
    }

    [Fact]
    public async Task DevRefillCpPerInGameDay_RefillsCpOnAcceleratedDayWithoutAcceleratingInactivity()
    {
        var fakeTime = new ControllableTimeProvider(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
        var liveClock = new LiveSimulationClock(fakeTime, tempo: ShardTempoPreset.Live24MinDay);
        await using var app = BuildPlaytestSilo(liveClock, new PlaytestOptions
        {
            WaveId = "W0-DEV-REFILL",
            ScriptedDilemmas = false,
            DevRefillCpPerInGameDay = true
        });
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId);

        var adm = await waitlist.TryClaimOrEnqueueAsync("u-dev-cp", "DevTester", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1);
        Assert.True(adm.SeatGranted);
        var resGrain = grains.GetGrain<IResidentAgentGrain>(adm.AssignedResidentId!);

        // Spend 5 CP, then advance 15 accelerated in-game days (all within the same real UTC day!)
        Assert.True((await resGrain.SpendCivicEnergyAsync(5, "Test spend")).Succeeded);
        Assert.Equal(5, (await resGrain.GetSnapshotAsync()).CivicEnergy);

        for (var day = 1; day <= 15; day++)
        {
            fakeTime.Advance(TimeSpan.FromMinutes(24)); // still same real day (6 real hours total)
            await neighborhood.AdvanceTickAsync(day * ShardKeys.TicksPerDay);
        }

        var after = await resGrain.GetSnapshotAsync();
        Assert.Equal(ShardKeys.MaxCivicEnergy, after.CivicEnergy); // Refilled by DevRefillCpPerInGameDay!
        Assert.Equal(ResidentStatus.Active, after.Status);         // Real-calendar-day VacationMode NOT triggered!
    }

    [Fact]
    public async Task Wave0SoloDryRun_ThreeRealPlayersNoBots_FullLoopWithVetoRePitchUnanimousApprovalAndChat()
    {
        var clock = new VirtualSimulationClock();
        await using var app = BuildPlaytestSilo(clock, new PlaytestOptions
        {
            WaveId = "W0-DRYRUN",
            ScriptedDilemmas = false,
            MaxSeatsPerSpecialty = 1,
            AllowedPlotIds = [1, 2, 11],
            DevRefillCpPerInGameDay = true
        });
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var coordinator = app.Services.GetRequiredService<LiveNeighborhoodCoordinator>();
        var notifications = app.Services.GetRequiredService<IUserNotificationSink>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);

        // 1. Onboard 3 real players (zero seeded/fake residents!)
        var aAdm = await waitlist.TryClaimOrEnqueueAsync("human-alice", "Alice", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1);
        var bAdm = await waitlist.TryClaimOrEnqueueAsync("human-bob", "Bob", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 2);
        var cAdm = await waitlist.TryClaimOrEnqueueAsync("human-carol", "Carol", CraftSpecialty.AcousticsVenues, AestheticTag.RetroNeon, 11);
        Assert.True(aAdm.SeatGranted && bAdm.SeatGranted && cAdm.SeatGranted);

        var aliceId = aAdm.AssignedResidentId!;
        var bobId = bAdm.AssignedResidentId!;
        var carolId = cAdm.AssignedResidentId!;

        // 2. All 3 build Tier-1 homes and complete them (16 ticks)
        Assert.Equal("START_BUILD", (await coordinator.ExecuteAutonomousAgentTurnAsync(ShardKeys.DefaultShardId, aliceId)).ActionTaken);
        Assert.Equal("START_BUILD", (await coordinator.ExecuteAutonomousAgentTurnAsync(ShardKeys.DefaultShardId, bobId)).ActionTaken);
        Assert.Equal("START_BUILD", (await coordinator.ExecuteAutonomousAgentTurnAsync(ShardKeys.DefaultShardId, carolId)).ActionTaken);
        await coordinator.AdvanceWorldTicksAsync(ShardKeys.DefaultShardId, 16);

        // Advance 2 in-game days (8 × 24 = 192 ticks) so passive production stocks enough materials to pool a landmark (zero bots!)
        for (var step = 0; step < 8; step++)
        {
            await coordinator.AdvanceWorldTicksAsync(ShardKeys.DefaultShardId, 24);
        }

        // 3. Alice's agent pitches a unanimous landmark -> ALL 3 co-owners receive linked LandmarkRatify cards!
        var pitch1 = await coordinator.ExecuteAutonomousAgentTurnAsync(ShardKeys.DefaultShardId, aliceId);
        Assert.True(pitch1.Succeeded, pitch1.Summary);
        Assert.Equal("PITCH_LANDMARK", pitch1.ActionTaken);

        var aliceCard1 = Assert.Single(await grains.GetGrain<IResidentAgentGrain>(aliceId).GetPendingEscalationsAsync(), c => c.CardType == EscalationCardType.LandmarkRatify);
        var bobCard1 = Assert.Single(await grains.GetGrain<IResidentAgentGrain>(bobId).GetPendingEscalationsAsync(), c => c.CardType == EscalationCardType.LandmarkRatify);
        var carolCard1 = Assert.Single(await grains.GetGrain<IResidentAgentGrain>(carolId).GetPendingEscalationsAsync(), c => c.CardType == EscalationCardType.LandmarkRatify);
        Assert.NotNull(aliceCard1.ProposalId);
        Assert.Equal(aliceCard1.ProposalId, bobCard1.ProposalId);
        Assert.Equal(aliceCard1.ProposalId, carolCard1.ProposalId);

        // DecisionCardPending notifications dispatched to all 3 players
        Assert.Contains(notifications.GetNotificationsForUser("human-alice"), n => n.Kind == NotificationKind.DecisionCardPending);
        Assert.Contains(notifications.GetNotificationsForUser("human-bob"), n => n.Kind == NotificationKind.DecisionCardPending);
        Assert.Contains(notifications.GetNotificationsForUser("human-carol"), n => n.Kind == NotificationKind.DecisionCardPending);

        // 4. Alice approves (1/3) -> LM-1 stays Vacant; Bob vetoes -> all escrows refunded & Carol's card dismissed!
        var aVote1 = await coordinator.ResolveEscalationAsync(ShardKeys.DefaultShardId, aliceId, aliceCard1.EscalationId, EscalationStatus.Approved);
        Assert.True(aVote1.Succeeded);
        Assert.Contains("1/3", aVote1.Message, StringComparison.Ordinal);

        var lm1 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(ShardKeys.DefaultShardId, "LM-1"));
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);

        var bVeto = await coordinator.ResolveEscalationAsync(ShardKeys.DefaultShardId, bobId, bobCard1.EscalationId, EscalationStatus.Rejected);
        Assert.True(bVeto.Succeeded);
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);
        Assert.Empty(await grains.GetGrain<IResidentAgentGrain>(carolId).GetPendingEscalationsAsync());

        // 5. Re-pitch -> ALL 3 approve -> LM-1 starts building with exact 3 co-owners!
        var prePitchAlice = await grains.GetGrain<IResidentAgentGrain>(aliceId).GetSnapshotAsync();
        var prePitchBob = await grains.GetGrain<IResidentAgentGrain>(bobId).GetSnapshotAsync();
        var prePitchCarol = await grains.GetGrain<IResidentAgentGrain>(carolId).GetSnapshotAsync();
        var prePitchActiveProps = await grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId).GetActiveProposalsAsync();
        var prePitchAlicePending = await grains.GetGrain<IResidentAgentGrain>(aliceId).GetPendingEscalationsAsync();
        var prePitchMap = await grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId).GetMapSnapshotAsync();

        var pitch2 = await coordinator.ExecuteAutonomousAgentTurnAsync(ShardKeys.DefaultShardId, aliceId);
        Assert.True(pitch2.Succeeded, pitch2.Summary);
        Assert.True(
            string.Equals("PITCH_LANDMARK", pitch2.ActionTaken, StringComparison.Ordinal),
            $"Expected PITCH_LANDMARK on re-pitch, got '{pitch2.ActionTaken}': {pitch2.Summary} | " +
            $"AliceCP={prePitchAlice.CivicEnergy} AlicePending={prePitchAlicePending.Count} ActiveProps={prePitchActiveProps.Count} " +
            $"Plot1Tier={prePitchMap.Plots.Single(p => p.PlotId == 1).Tier} LM1={prePitchMap.Landmarks.Single(l => l.LandmarkZoneId == "LM-1").Status} " +
            $"AliceInv={string.Join(",", prePitchAlice.Inventory.Select(i => $"{i.Resource}:{i.AvailableQty}/{i.EscrowedQty}"))} " +
            $"BobInv={string.Join(",", prePitchBob.Inventory.Select(i => $"{i.Resource}:{i.AvailableQty}/{i.EscrowedQty}"))} " +
            $"CarolInv={string.Join(",", prePitchCarol.Inventory.Select(i => $"{i.Resource}:{i.AvailableQty}/{i.EscrowedQty}"))}");

        var aliceCard2 = Assert.Single(await grains.GetGrain<IResidentAgentGrain>(aliceId).GetPendingEscalationsAsync());
        var bobCard2 = Assert.Single(await grains.GetGrain<IResidentAgentGrain>(bobId).GetPendingEscalationsAsync());
        var carolCard2 = Assert.Single(await grains.GetGrain<IResidentAgentGrain>(carolId).GetPendingEscalationsAsync());

        Assert.True((await coordinator.ResolveEscalationAsync(ShardKeys.DefaultShardId, aliceId, aliceCard2.EscalationId, EscalationStatus.Approved)).Succeeded);
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);

        Assert.True((await coordinator.ResolveEscalationAsync(ShardKeys.DefaultShardId, bobId, bobCard2.EscalationId, EscalationStatus.Approved)).Succeeded);
        Assert.Equal(LandmarkStatus.Vacant, (await lm1.GetSnapshotAsync()).Status);

        Assert.True((await coordinator.ResolveEscalationAsync(ShardKeys.DefaultShardId, carolId, carolCard2.EscalationId, EscalationStatus.Approved)).Succeeded);
        var lm1Building = await lm1.GetSnapshotAsync();
        Assert.Equal(LandmarkStatus.Building, lm1Building.Status);
        Assert.Equal(3, lm1Building.CoOwners.Count);

        // 6. Advance build ticks (3 × 24 = 72 >= 48 build ticks) -> LM-1 completes & Stage 2 humans-only chat opens for all 3 players!
        for (var step = 0; step < 3; step++)
        {
            await coordinator.AdvanceWorldTicksAsync(ShardKeys.DefaultShardId, 24);
        }
        Assert.Equal(LandmarkStatus.Completed, (await lm1.GetSnapshotAsync()).Status);
        Assert.True((await lm1.PostHumanChatMessageAsync("human-alice", "We built Corner Cafe with zero bots!")).Succeeded);
        Assert.True((await lm1.PostHumanChatMessageAsync("human-bob", "Love how the masonry terrace came out.")).Succeeded);
        Assert.Equal(2, (await lm1.GetRecentChatMessagesAsync("human-carol")).Count);
    }

    [Fact]
    public async Task Cozy24HourDayReminder_AdvancesExactlyOneTickWithoutJumpingToEpochTickOrExpiringProposals()
    {
        // Real clock is ~345 days after 2026-01-01 default epoch (~33,120 Cozy ticks), while fresh shard starts at tick 0.
        var fakeTime = new ControllableTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var liveClock = new LiveSimulationClock(fakeTime, tempo: ShardTempoPreset.Cozy24HourDay);
        Assert.True(liveClock.CurrentTick > 30_000);

        await using var app = BuildPlaytestSilo(liveClock, new PlaytestOptions { WaveId = "W1-COZY", ScriptedDilemmas = false });
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId);

        var r1 = (await waitlist.TryClaimOrEnqueueAsync("u-c1", "C1", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1)).AssignedResidentId!;
        var r2 = (await waitlist.TryClaimOrEnqueueAsync("u-c2", "C2", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 2)).AssignedResidentId!;
        var r3 = (await waitlist.TryClaimOrEnqueueAsync("u-c3", "C3", CraftSpecialty.AcousticsVenues, AestheticTag.RetroNeon, 11)).AssignedResidentId!;

        // Open a landmark proposal created at tick 0 with 48h (192-tick) expiry
        var propId = Guid.NewGuid();
        var prop = grains.GetGrain<IProposalGrain>(propId);
        var payload = JsonSerializer.Serialize(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", [r2, r3], "Wave 1 Cafe"), JsonOptions);
        Assert.True((await prop.InitiatePooledAsync(
            ShardKeys.DefaultShardId,
            r1,
            ProposalType.Landmark,
            payload,
            [
                new ProposalContributionDto(r1, [new ResourceAmount(ResourceType.Timber, 4)]),
                new ProposalContributionDto(r2, [new ResourceAmount(ResourceType.Stone, 4)]),
                new ProposalContributionDto(r3, [new ResourceAmount(ResourceType.Acoustics, 4)])
            ],
            expiresAtTick: 192)).Succeeded);

        // Fire the 15-minute Orleans reminder directly -> MUST step 0 -> 1 (never jump to 33,120 and expire proposal!)
        var remindable = neighborhood.AsReference<IRemindable>();
        await remindable.ReceiveReminder("district50-shard-tick", new TickStatus(fakeTime.GetUtcNow().UtcDateTime, TimeSpan.FromMinutes(15), fakeTime.GetUtcNow().UtcDateTime));

        var map = await neighborhood.GetMapSnapshotAsync();
        Assert.Equal(1, map.CurrentTick);
        Assert.Equal(ProposalStatus.Proposed, (await prop.GetSnapshotAsync()).Status);
    }

    [Fact]
    public async Task ProposalLinkedEscalation_DoesNotExpireOnWallClockBeforeProposalTickExpiry()
    {
        var fakeTime = new ControllableTimeProvider(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
        var liveClock = new LiveSimulationClock(fakeTime, tempo: ShardTempoPreset.Cozy24HourDay);
        await using var app = BuildPlaytestSilo(liveClock, new PlaytestOptions { ScriptedDilemmas = false });
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId);

        var r1 = (await waitlist.TryClaimOrEnqueueAsync("u-e1", "E1", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1)).AssignedResidentId!;
        var r2 = (await waitlist.TryClaimOrEnqueueAsync("u-e2", "E2", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 2)).AssignedResidentId!;
        var r3 = (await waitlist.TryClaimOrEnqueueAsync("u-e3", "E3", CraftSpecialty.AcousticsVenues, AestheticTag.RetroNeon, 11)).AssignedResidentId!;

        var propId = Guid.NewGuid();
        var prop = grains.GetGrain<IProposalGrain>(propId);
        var payload = JsonSerializer.Serialize(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", [r2, r3], "Cafe"), JsonOptions);
        Assert.True((await prop.InitiatePooledAsync(
            ShardKeys.DefaultShardId,
            r1,
            ProposalType.Landmark,
            payload,
            [
                new ProposalContributionDto(r1, [new ResourceAmount(ResourceType.Timber, 4)]),
                new ProposalContributionDto(r2, [new ResourceAmount(ResourceType.Stone, 4)]),
                new ProposalContributionDto(r3, [new ResourceAmount(ResourceType.Acoustics, 4)])
            ],
            expiresAtTick: 192)).Succeeded);

        var r1Grain = grains.GetGrain<IResidentAgentGrain>(r1);
        var wallExpiry = fakeTime.GetUtcNow().AddHours(48);

        // Enqueue both a proposal-linked LandmarkRatify card AND a standalone non-proposal card with the same wall-clock expiry
        await r1Grain.EnqueueEscalationAsync(new HumanEscalationDto(
            Guid.NewGuid(), ShardKeys.DefaultShardId, r1, propId, EscalationCardType.LandmarkRatify,
            "{\"title\":\"Co-Own LM-1\"}", EscalationStatus.Pending, wallExpiry, fakeTime.GetUtcNow()));
        await r1Grain.EnqueueEscalationAsync(new HumanEscalationDto(
            Guid.NewGuid(), ShardKeys.DefaultShardId, r1, ProposalId: null, EscalationCardType.HighValueTrade,
            "{\"title\":\"Standalone Card\"}", EscalationStatus.Pending, wallExpiry, fakeTime.GetUtcNow()));

        // Advance wall-clock past 48h while world tick is still at tick 1 (< 192) ->
        // Standalone card expires, while Proposal-linked card MUST remain visible until tick 192 refunds escrows!
        fakeTime.Advance(TimeSpan.FromHours(49));
        await neighborhood.AdvanceTickAsync(1);

        var stillPending = await r1Grain.GetPendingEscalationsAsync();
        var surviving = Assert.Single(stillPending);
        Assert.Equal(propId, surviving.ProposalId);
        Assert.Equal(ProposalStatus.Proposed, (await prop.GetSnapshotAsync()).Status);

        // Once world tick reaches 192, NeighborhoodGrain atomically expires proposal, refunds escrows, and dismisses the card.
        await neighborhood.AdvanceTickAsync(192);
        Assert.Equal(ProposalStatus.Expired, (await prop.GetSnapshotAsync()).Status);
        Assert.Empty(await r1Grain.GetPendingEscalationsAsync());
        Assert.Equal(0, (await r1Grain.GetSnapshotAsync()).Inventory.Sum(i => i.EscrowedQty));
    }

    [Fact]
    public async Task ResolveEscalation_FailedRatificationDismissesSiblingCardsAndRefundsEscrows()
    {
        var clock = new VirtualSimulationClock();
        await using var app = BuildPlaytestSilo(clock, new PlaytestOptions { ScriptedDilemmas = false, MaxSeatsPerSpecialty = 12 });
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var coordinator = app.Services.GetRequiredService<LiveNeighborhoodCoordinator>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);

        // Only 2 distinct specialties so ILandmarkGrain will reject upon unanimous vote!
        var r1 = (await waitlist.TryClaimOrEnqueueAsync("u-f1", "F1", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1)).AssignedResidentId!;
        var r2 = (await waitlist.TryClaimOrEnqueueAsync("u-f2", "F2", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 2)).AssignedResidentId!;
        var r3 = (await waitlist.TryClaimOrEnqueueAsync("u-f3", "F3", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 11)).AssignedResidentId!;

        var propId = Guid.NewGuid();
        var prop = grains.GetGrain<IProposalGrain>(propId);
        var payload = JsonSerializer.Serialize(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", [r2, r3], "Fail test"), JsonOptions);
        Assert.True((await prop.InitiatePooledAsync(
            ShardKeys.DefaultShardId,
            r1,
            ProposalType.Landmark,
            payload,
            [
                new ProposalContributionDto(r1, [new ResourceAmount(ResourceType.Timber, 4)]),
                new ProposalContributionDto(r2, [new ResourceAmount(ResourceType.Timber, 4)]),
                new ProposalContributionDto(r3, [new ResourceAmount(ResourceType.Stone, 4)])
            ],
            expiresAtTick: 192)).Succeeded);

        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var c3 = Guid.NewGuid();
        await grains.GetGrain<IResidentAgentGrain>(r1).EnqueueEscalationAsync(new HumanEscalationDto(c1, ShardKeys.DefaultShardId, r1, propId, EscalationCardType.LandmarkRatify, "{}", EscalationStatus.Pending, clock.CurrentUtc.AddHours(48), clock.CurrentUtc));
        await grains.GetGrain<IResidentAgentGrain>(r2).EnqueueEscalationAsync(new HumanEscalationDto(c2, ShardKeys.DefaultShardId, r2, propId, EscalationCardType.LandmarkRatify, "{}", EscalationStatus.Pending, clock.CurrentUtc.AddHours(48), clock.CurrentUtc));
        await grains.GetGrain<IResidentAgentGrain>(r3).EnqueueEscalationAsync(new HumanEscalationDto(c3, ShardKeys.DefaultShardId, r3, propId, EscalationCardType.LandmarkRatify, "{}", EscalationStatus.Pending, clock.CurrentUtc.AddHours(48), clock.CurrentUtc));

        // Simulate r1 and r2 approving directly at ProposalGrain while r2's UI card is still pending; r3 resolves via coordinator ->
        // BeginConstructionAsync fails (INSUFFICIENT_SPECIALTY_DIVERSITY), refunds all escrows, and MUST dismiss r2's sibling card too!
        Assert.True((await prop.RecordHumanRatificationAsync(r1, VoteChoice.Approve)).Succeeded);
        Assert.True((await prop.RecordHumanRatificationAsync(r2, VoteChoice.Approve)).Succeeded);

        var r3Outcome = await coordinator.ResolveEscalationAsync(ShardKeys.DefaultShardId, r3, c3, EscalationStatus.Approved);
        Assert.False(r3Outcome.Succeeded);
        Assert.Equal("INSUFFICIENT_SPECIALTY_DIVERSITY", r3Outcome.ErrorCode);

        Assert.Equal(ProposalStatus.Rejected, (await prop.GetSnapshotAsync()).Status);
        Assert.Empty(await grains.GetGrain<IResidentAgentGrain>(r1).GetPendingEscalationsAsync());
        Assert.Empty(await grains.GetGrain<IResidentAgentGrain>(r2).GetPendingEscalationsAsync());
        Assert.Empty(await grains.GetGrain<IResidentAgentGrain>(r3).GetPendingEscalationsAsync());
        Assert.Equal(0, (await grains.GetGrain<IResidentAgentGrain>(r1).GetSnapshotAsync()).Inventory.Sum(i => i.EscrowedQty));
    }

    [Fact]
    public async Task DailyCpRefill_PersistsQuotaResetDayAcrossColdSiloRestart()
    {
        var sharedRepo = new InMemoryDistrict50Repository();
        var fakeTime = new ControllableTimeProvider(new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.Zero));
        var ptOptions = new PlaytestOptions { WaveId = "W1-RESTART", ScriptedDilemmas = false, CpRefillUtcHour = 2 };
        string residentId;

        // Silo #1 (Day 1 at 03:00 UTC): resident spends 6 CP -> 4 CP remaining, quota reset day persisted as 2026-12-12
        {
            var liveClock1 = new LiveSimulationClock(fakeTime, tempo: ShardTempoPreset.Cozy24HourDay);
            await using var app1 = BuildPlaytestSilo(liveClock1, ptOptions, sharedRepo);
            await app1.StartAsync();

            var grains1 = app1.Services.GetRequiredService<IGrainFactory>();
            var waitlist1 = grains1.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);
            residentId = (await waitlist1.TryClaimOrEnqueueAsync("u-restart", "Restarter", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1)).AssignedResidentId!;

            var res1 = grains1.GetGrain<IResidentAgentGrain>(residentId);
            Assert.True((await res1.SpendCivicEnergyAsync(6, "Day 1 work")).Succeeded);
            Assert.Equal(4, (await res1.GetSnapshotAsync()).CivicEnergy);

            var persisted = await sharedRepo.GetResidentAsync(residentId);
            Assert.NotNull(persisted);
            Assert.Equal(new DateOnly(2026, 12, 12), persisted!.LastQuotaResetRealDayUtc);
        }

        // Advance real clock overnight across CpRefillUtcHour=2 into Day 2 (2026-12-13 03:00 UTC) BEFORE booting Silo #2
        fakeTime.Advance(TimeSpan.FromHours(24));

        // Silo #2 (cold restart on Day 2): resident grain activates with stored LastQuotaResetRealDayUtc=2026-12-12 ->
        // first tick MUST detect real-day rollover and refill CP to 10!
        {
            var liveClock2 = new LiveSimulationClock(fakeTime, tempo: ShardTempoPreset.Cozy24HourDay);
            await using var app2 = BuildPlaytestSilo(liveClock2, ptOptions, sharedRepo);
            await app2.StartAsync();

            var grains2 = app2.Services.GetRequiredService<IGrainFactory>();
            var neighborhood2 = grains2.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId);
            await neighborhood2.AdvanceTickAsync(1);

            var res2 = await grains2.GetGrain<IResidentAgentGrain>(residentId).GetSnapshotAsync();
            Assert.Equal(ShardKeys.MaxCivicEnergy, res2.CivicEnergy);
        }
    }

    [Fact]
    public async Task PlaytestHardening_OperatorKeySessionIsolationAndAtomicTier2Guard()
    {
        // 1. Operator secret constant-time verification
        var pt = new PlaytestOptions { WaveId = "W1", OperatorSessionSecret = "super-secret-wave1-operator-key-32chars" };
        Assert.True(pt.IsValidOperatorKey("super-secret-wave1-operator-key-32chars"));
        Assert.False(pt.IsValidOperatorKey("wrong-key"));
        Assert.False(pt.IsValidOperatorKey(""));
        Assert.False(new PlaytestOptions { OperatorSessionSecret = "" }.IsValidOperatorKey("anything"));

        // 2. Heartbeat tracker isolates session IDs per resident (no cross-resident collision/hijack)
        var tracker = new PlaytestSessionTracker(pt);
        var sharedSessionId = Guid.NewGuid();
        var sAlice1 = await tracker.RecordHeartbeatAsync(sharedSessionId, ShardKeys.DefaultShardId, "res-alice", "u-alice");
        var sBob1 = await tracker.RecordHeartbeatAsync(sharedSessionId, ShardKeys.DefaultShardId, "res-bob", "u-bob");

        Assert.Equal(sharedSessionId, sAlice1.SessionId);
        Assert.NotEqual(sharedSessionId, sBob1.SessionId);
        Assert.Equal(1, Assert.Single(tracker.GetRecentSessions("res-alice")).HeartbeatCount);
        Assert.Equal(1, Assert.Single(tracker.GetRecentSessions("res-bob")).HeartbeatCount);

        // 3. Atomic Tier-2 intermediate plot progress update rejects stale/completed/tier-changed clobbers
        var repo = new InMemoryDistrict50Repository();
        await repo.EnsureNeighborhoodInitializedAsync(ShardKeys.DefaultShardId, "Test");
        var basePlot = (await repo.GetPlotAsync(ShardKeys.DefaultShardId, 1))! with
        {
            OwnerResidentId = "res-alice",
            BlueprintId = "RES_T1_TIMBER_CABIN",
            Aesthetic = AestheticTag.MinimalistTimber,
            Tier = 0,
            BuildProgress = 0.50
        };
        await repo.SavePlotAsync(basePlot);

        // Strictly newer progress on same build succeeds
        Assert.True(await repo.TrySaveIntermediatePlotProgressAsync(basePlot with { BuildProgress = 0.75 }));
        Assert.Equal(0.75, (await repo.GetPlotAsync(ShardKeys.DefaultShardId, 1))!.BuildProgress);

        // Stale older progress rejected
        Assert.False(await repo.TrySaveIntermediatePlotProgressAsync(basePlot with { BuildProgress = 0.60 }));
        Assert.Equal(0.75, (await repo.GetPlotAsync(ShardKeys.DefaultShardId, 1))!.BuildProgress);

        // Once Tier-1 completes build (Tier=1, BuildProgress=1.0), delayed Tier-2 tick cannot clobber it
        await repo.SavePlotAsync(basePlot with { Tier = 1, BuildProgress = 1.0 });
        Assert.False(await repo.TrySaveIntermediatePlotProgressAsync(basePlot with { Tier = 0, BuildProgress = 0.90 }));
        var finalPlot = (await repo.GetPlotAsync(ShardKeys.DefaultShardId, 1))!;
        Assert.Equal(1, finalPlot.Tier);
        Assert.Equal(1.0, finalPlot.BuildProgress);
    }

    [Fact]
    public void Wave1PlaytestConfig_DisablesPublicDevControlsAndScriptedDilemmas()
    {
        var configPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "District50.Silo", "appsettings.Playtest.json"));
        Assert.True(File.Exists(configPath), $"Expected Wave 1 config at {configPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
        var root = doc.RootElement;
        Assert.False(root.GetProperty("Simulation").GetProperty("EnableDevPlaytestControls").GetBoolean());
        Assert.False(root.GetProperty("Simulation").GetProperty("SeedDemoNeighborhood").GetBoolean());
        Assert.Equal("Cozy24HourDay", root.GetProperty("Simulation").GetProperty("TempoPreset").GetString());
        Assert.False(root.GetProperty("Playtest").GetProperty("ScriptedDilemmas").GetBoolean());
        Assert.True(root.GetProperty("Playtest").GetProperty("HideDevControlsInUi").GetBoolean());
        Assert.False(root.GetProperty("Playtest").GetProperty("DevRefillCpPerInGameDay").GetBoolean());
    }

    private static WebApplication BuildPlaytestSilo(
        ISimulationClock clock,
        PlaytestOptions playtestOptions,
        IDistrict50Repository? sharedRepository = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        void ConfigureNeighborhood(NeighborhoodOptions o)
        {
            o.EnableLiveTickReminder = false;
            o.TempoPreset = clock.Tempo;
            o.MaxSeatsPerSpecialty = playtestOptions.MaxSeatsPerSpecialty;
            o.CpRefillUtcHour = playtestOptions.CpRefillUtcHour;
            o.DevRefillCpPerInGameDay = playtestOptions.DevRefillCpPerInGameDay;
            o.ChatNotificationCooldownMinutes = playtestOptions.ChatNotificationCooldownMinutes;
            o.AllowedPlotIds = playtestOptions.AllowedPlotIds;
        }

        if (clock is VirtualSimulationClock vClock)
        {
            builder.Services.AddDistrict50InMemoryGrains(
                vClock,
                configureNeighborhood: ConfigureNeighborhood,
                configureInference: o => o.MockPlannerDelayMs = 0);
        }
        else
        {
            builder.Services.AddDistrict50InMemoryGrains(
                configureNeighborhood: ConfigureNeighborhood,
                configureInference: o => o.MockPlannerDelayMs = 0);
            builder.Services.AddSingleton(clock);
        }

        if (sharedRepository is not null)
        {
            builder.Services.AddSingleton(sharedRepository);
        }

        var authOptions = new AuthOptions();
        var authService = new District50AuthService(authOptions);
        builder.Services.AddSingleton(authOptions);
        builder.Services.AddSingleton(authService);
        builder.Services.AddSingleton(playtestOptions);
        builder.Services.AddSingleton<PlaytestSessionTracker>();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o => o.TokenValidationParameters = authService.CreateValidationParameters());
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ChatModerationService>();
        builder.Services.AddSingleton<NeighborhoodStoryEngine>();
        builder.Services.AddSingleton<LiveNeighborhoodCoordinator>();
        builder.Services.AddOutputCache();
        builder.Services.AddSignalR().AddMessagePackProtocol();
        var portOffset = Interlocked.Increment(ref _portOffset);
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(siloPort: 11300 + portOffset, gatewayPort: 30300 + portOffset);
            silo.UseInMemoryReminderService();
        });

        var app = builder.Build();
        app.MapHub<NeighborhoodHub>("/hubs/neighborhood");
        return app;
    }

    private sealed class ControllableTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _nowUtc = startUtc;
        public override DateTimeOffset GetUtcNow() => _nowUtc;
        public void Advance(TimeSpan delta) => _nowUtc = _nowUtc.Add(delta);
    }
}
