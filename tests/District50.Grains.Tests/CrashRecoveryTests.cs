using System.Diagnostics;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Grains;
using Orleans.Hosting;
using Orleans.TestingHost;
using Xunit;
using Xunit.Abstractions;

namespace District50.Grains.Tests;

/// <summary>
/// Full Silo crash-recovery test against live PostgreSQL 17 + pgvector 0.8.7 (NFR-05, ADR-002).
/// Executes automatically when DISTRICT50_TEST_POSTGRES_CONN is set in the environment.
/// </summary>
[Trait("Category", "CrashRecovery")]
public sealed class CrashRecoveryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SiloCrashAndRestart_PreservesAllTier1StateAndRecovers50ResidentsUnder15Seconds()
    {
        var connStr = Environment.GetEnvironmentVariable("DISTRICT50_TEST_POSTGRES_CONN");
        if (string.IsNullOrWhiteSpace(connStr))
        {
            return; // Skipped offline; run explicitly against Docker pgvector:0.8.7-pg17
        }

        var shardId = $"crash-{Guid.NewGuid():N}"[..16];
        var specialties = Enum.GetValues<CraftSpecialty>();
        var residentIds = new List<string>(50);
        var openTradeId = Guid.NewGuid();
        var covenantId = Guid.NewGuid();
        string firstResidentId;
        string secondResidentId;
        string thirdResidentId;
        string firstUserId = $"cr-user-{shardId}-00";
        string secondUserId = $"cr-user-{shardId}-01";
        string thirdUserId = $"cr-user-{shardId}-02";

        // === SILO #1 (PRE-CRASH) ===
        {
            var builder1 = new TestClusterBuilder();
            builder1.AddSiloBuilderConfigurator<PostgresSiloConfigurator>();
            await using var cluster1 = builder1.Build();
            await cluster1.DeployAsync();

            var waitlist1 = cluster1.GrainFactory.GetGrain<IWaitlistGrain>(shardId);
            var neighborhood1 = cluster1.GrainFactory.GetGrain<INeighborhoodGrain>(shardId);

            // 1. Seat all 50 residents + enqueue 51st user on waitlist
            for (var i = 0; i < 50; i++)
            {
                var adm = await waitlist1.TryClaimOrEnqueueAsync(
                    $"cr-user-{shardId}-{i:D2}",
                    $"Founder {i + 1:D2}",
                    specialties[i % specialties.Length],
                    AestheticTag.MinimalistTimber,
                    preferredPlotId: i + 1);
                Assert.True(adm.SeatGranted, $"Seat {i + 1} failed: {adm.Message}");
                residentIds.Add(adm.AssignedResidentId!);
            }

            var user51 = await waitlist1.TryClaimOrEnqueueAsync(
                $"cr-user-{shardId}-51", "Waitlist One", CraftSpecialty.Timbercraft, AestheticTag.GardenCottage, 1);
            Assert.False(user51.SeatGranted);
            Assert.Equal(1, user51.WaitlistPosition);

            firstResidentId = residentIds[0];
            secondResidentId = residentIds[1];
            thirdResidentId = residentIds[2];

            // 2. Start & complete a Tier-1 residential build on Plot 1 (Tier-1 durable commit)
            var plot1 = cluster1.GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, 1));
            Assert.True((await plot1.StartBuildAsync(firstResidentId, "RES_T1_TIMBER_CABIN", AestheticTag.MinimalistTimber, 1)).Succeeded);
            Assert.True(await plot1.AdvanceBuildTickAsync(1.0, currentTick: 16));

            // 3. Initiate an open Trade proposal with active escrowed resources (4 Timber)
            var proposal1 = cluster1.GrainFactory.GetGrain<IProposalGrain>(openTradeId);
            Assert.True((await proposal1.InitiateAsync(
                shardId,
                firstResidentId,
                ProposalType.Trade,
                "{\"offer\":\"TIMBER\",\"qty\":4}",
                [secondResidentId],
                [new ResourceAmount(ResourceType.Timber, 4)],
                expiresAtTick: 200)).Succeeded);

            // 4. Complete Co-Owned Landmark LM-1 and post a Stage-2 human-only chat message
            var landmark1 = cluster1.GrainFactory.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-1"));
            Assert.True((await landmark1.BeginConstructionAsync("LM_CORNER_CAFE",
            [
                new LandmarkCoOwnerDto(firstResidentId, firstUserId, LandmarkRole.CoOwner, DateTimeOffset.UtcNow),
                new LandmarkCoOwnerDto(secondResidentId, secondUserId, LandmarkRole.CoOwner, DateTimeOffset.UtcNow),
                new LandmarkCoOwnerDto(thirdResidentId, thirdUserId, LandmarkRole.CoOwner, DateTimeOffset.UtcNow)
            ])).Succeeded);
            Assert.True(await landmark1.AdvanceBuildTickAsync(1.0, currentTick: 64));
            Assert.True((await landmark1.PostHumanChatMessageAsync(firstUserId, "Coffee meetup at LM-1!")).Succeeded);

            // 5. Ratify a Zoning Covenant and submit a human steering directive
            Assert.True((await neighborhood1.ApplyZoningCovenantAsync(new ZoningCovenantDto(
                covenantId, shardId, "Maple Quiet Quarter", [1, 2, 11, 12],
                new ZoningCovenantRulesDto([AestheticTag.MinimalistTimber, AestheticTag.GardenCottage], 3, 0.4, false),
                DateTimeOffset.UtcNow))).Succeeded);

            var res1Grain = cluster1.GrainFactory.GetGrain<IResidentAgentGrain>(firstResidentId);
            Assert.True((await res1Grain.SubmitHumanDirectiveAsync("Focus on friendly timber trades.", DirectiveKind.DailySteering)).Succeeded);

            // Hard stop Silo #1 to simulate process crash
            await cluster1.StopAllSilosAsync();
        }

        // === SILO #2 (POST-CRASH COLD RECOVERY) ===
        var recoverySw = Stopwatch.StartNew();
        {
            var builder2 = new TestClusterBuilder();
            builder2.AddSiloBuilderConfigurator<PostgresSiloConfigurator>();
            await using var cluster2 = builder2.Build();
            await cluster2.DeployAsync();

            try
            {
                // Hydrate full 50-resident shard from PostgreSQL
                var neighborhood2 = cluster2.GrainFactory.GetGrain<INeighborhoodGrain>(shardId);
                var map = await neighborhood2.GetMapSnapshotAsync();

                var residentSnapshots = new List<ResidentSnapshotDto>(50);
                foreach (var resId in residentIds)
                {
                    residentSnapshots.Add(await cluster2.GrainFactory.GetGrain<IResidentAgentGrain>(resId).GetSnapshotAsync());
                }

                var plot1After = await cluster2.GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, 1)).GetSnapshotAsync();
                var lm1After = await cluster2.GrainFactory.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-1")).GetSnapshotAsync();
                var lm1Msgs = await cluster2.GrainFactory.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, "LM-1")).GetRecentChatMessagesAsync(secondUserId);
                var propAfter = await cluster2.GrainFactory.GetGrain<IProposalGrain>(openTradeId).GetSnapshotAsync();
                var waitlistLen = await cluster2.GrainFactory.GetGrain<IWaitlistGrain>(shardId).GetQueueLengthAsync();

                recoverySw.Stop();
                output.WriteLine($"Full 50-resident PostgreSQL Silo cold recovery completed in {recoverySw.ElapsedMilliseconds} ms (SLA < 15,000 ms).");

                // NFR-05 Recovery SLA: < 15 seconds
                Assert.True(recoverySw.Elapsed < TimeSpan.FromSeconds(15), $"Recovery took {recoverySw.Elapsed.TotalSeconds:F2}s (SLA < 15s).");

                // Zero lost plot ownership or completed builds
                Assert.Equal(50, map.OccupiedSeats);
                Assert.Equal(firstResidentId, plot1After.OwnerResidentId);
                Assert.Equal(1, plot1After.Tier);
                Assert.Equal(1.0, plot1After.BuildProgress);
                Assert.Equal("RES_T1_TIMBER_CABIN", plot1After.BlueprintId);

                // Zero lost escrows & post-crash refund works cleanly
                var firstSnap = residentSnapshots[0];
                Assert.Equal(8, firstSnap.Inventory.Single(i => i.Resource == ResourceType.Timber).AvailableQty);
                Assert.Equal(4, firstSnap.Inventory.Single(i => i.Resource == ResourceType.Timber).EscrowedQty);
                Assert.Equal(ProposalStatus.Proposed, propAfter.Status);
                Assert.True(await cluster2.GrainFactory.GetGrain<IProposalGrain>(openTradeId).ExpireIfElapsedAsync(200));

                var firstAfterRefund = await cluster2.GrainFactory.GetGrain<IResidentAgentGrain>(firstResidentId).GetSnapshotAsync();
                Assert.Equal(12, firstAfterRefund.Inventory.Single(i => i.Resource == ResourceType.Timber).AvailableQty);
                Assert.Equal(0, firstAfterRefund.Inventory.Single(i => i.Resource == ResourceType.Timber).EscrowedQty);

                // Zero lost landmarks, Stage-2 human chats, covenants, directives, or waitlist entries
                Assert.Equal(LandmarkStatus.Completed, lm1After.Status);
                Assert.Single(lm1Msgs);
                Assert.Equal("Coffee meetup at LM-1!", lm1Msgs[0].Body);
                Assert.Single(map.ActiveCovenants, c => c.CovenantId == covenantId);
                Assert.Contains(firstSnap.ActiveDirectives, d => d.SanitizedText.Contains("friendly timber trades", StringComparison.Ordinal));
                Assert.Equal(1, waitlistLen);
            }
            finally
            {
                await cluster2.StopAllSilosAsync();
            }
        }
    }

    private sealed class PostgresSiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            var connStr = Environment.GetEnvironmentVariable("DISTRICT50_TEST_POSTGRES_CONN")!;
            siloBuilder.UseInMemoryReminderService();
            siloBuilder.ConfigureServices(services =>
            {
                services.AddDistrict50PostgresGrains(
                    connStr,
                    configureNeighborhood: o => o.EnableLiveTickReminder = false,
                    configureInference: o => o.MockPlannerDelayMs = 0);
            });
        }
    }
}
