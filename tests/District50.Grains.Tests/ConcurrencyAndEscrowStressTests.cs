using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Grains;
using Orleans.Hosting;
using Orleans.TestingHost;
using Xunit;

namespace District50.Grains.Tests;

[Trait("Category", "Concurrency")]
public sealed class ConcurrencyAndEscrowStressTests : IAsyncLifetime
{
    private TestCluster _cluster = null!;

    public async Task InitializeAsync()
    {
        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<FastInMemorySiloConfigurator>();
        _cluster = builder.Build();
        await _cluster.DeployAsync();
    }

    public async Task DisposeAsync()
    {
        await _cluster.StopAllSilosAsync();
        await _cluster.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentPlotClaims_50SimultaneousClaimsOnPlot1_ExactlyOneWinner()
    {
        var shardId = $"race-p1-{Guid.NewGuid():N}"[..18];
        var plotGrain = _cluster.GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, 1));

        var claimTasks = Enumerable.Range(1, 50)
            .Select(i => plotGrain.ClaimAsync($"res-race-{i:D2}"))
            .ToArray();

        var results = await Task.WhenAll(claimTasks);

        Assert.Equal(1, results.Count(r => r.Succeeded));
        Assert.Equal(49, results.Count(r => !r.Succeeded));

        var snapshot = await plotGrain.GetSnapshotAsync();
        Assert.NotNull(snapshot.OwnerResidentId);
    }

    [Fact]
    public async Task ConcurrentAdmissions_55SimultaneousUsers_50SeatedAnd5WaitlistedAtomically()
    {
        var shardId = $"race-adm-{Guid.NewGuid():N}"[..18];
        var waitlist = _cluster.GrainFactory.GetGrain<IWaitlistGrain>(shardId);
        var specialties = Enum.GetValues<CraftSpecialty>();

        var tasks = Enumerable.Range(0, 55)
            .Select(i => waitlist.TryClaimOrEnqueueAsync(
                $"u-adm-{i:D2}",
                $"Citizen {i:D2}",
                specialties[i % specialties.Length],
                AestheticTag.MinimalistTimber,
                preferredPlotId: (i % 50) + 1))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(50, results.Count(r => r.SeatGranted));
        Assert.Equal(5, results.Count(r => !r.SeatGranted && r.WaitlistPosition.HasValue));
        Assert.Equal(5, await waitlist.GetQueueLengthAsync());

        var neighborhood = _cluster.GrainFactory.GetGrain<INeighborhoodGrain>(shardId);
        var map = await neighborhood.GetMapSnapshotAsync();
        Assert.Equal(50, map.OccupiedSeats);

        // Zero double ownership: 50 distinct owners across 50 plots
        var uniqueOwners = map.Plots.Select(p => p.OwnerResidentId).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(50, uniqueOwners.Count);

        // Zero specialty cap breaches (<= 12 per specialty)
        var specCounts = await neighborhood.GetSpecialtyCountsAsync();
        Assert.All(specCounts.Values, count => Assert.InRange(count, 0, ShardKeys.MaxSeatsPerSpecialty));
    }

    [Fact]
    public async Task ConcurrentOpposingTrades_500RandomizedProposals_ZeroDeadlocksAndExactConservation()
    {
        var shardId = $"stress-trd-{Guid.NewGuid():N}"[..18];
        var waitlist = _cluster.GrainFactory.GetGrain<IWaitlistGrain>(shardId);
        var specialties = Enum.GetValues<CraftSpecialty>();
        var resources = Enum.GetValues<ResourceType>();

        // Seat 25 residents across all 5 specialties (5 per specialty)
        var residentIds = new List<string>(25);
        for (var i = 0; i < 25; i++)
        {
            var seat = await waitlist.TryClaimOrEnqueueAsync(
                $"u-stress-{i:D2}",
                $"Trader {i:D2}",
                specialties[i % specialties.Length],
                AestheticTag.GardenCottage,
                preferredPlotId: i + 1);
            Assert.True(seat.SeatGranted);
            residentIds.Add(seat.AssignedResidentId!);
        }

        // Snapshot exact initial combined inventory across all 25 residents (25 * 36 = 900 units)
        var initialTotal = await ComputeCombinedUnitsAsync(residentIds);
        Assert.Equal(25 * 36, initialTotal);

        var rng = new Random(2026);
        var tradeSpecs = new List<(Guid ProposalId, string Initiator, string Target, ResourceType Offer, int OfferQty, ResourceType Req, int ReqQty, int Mode)>(500);
        for (var t = 0; t < 500; t++)
        {
            var aIdx = rng.Next(residentIds.Count);
            var bIdx = (aIdx + 1 + rng.Next(residentIds.Count - 1)) % residentIds.Count;
            var offerRes = resources[rng.Next(resources.Length)];
            var reqRes = resources[(Array.IndexOf(resources, offerRes) + 1 + rng.Next(resources.Length - 1)) % resources.Length];
            var qty = rng.Next(1, 5);
            var mode = t % 3; // 0 = Accept, 1 = Reject, 2 = Expire
            tradeSpecs.Add((Guid.NewGuid(), residentIds[aIdx], residentIds[bIdx], offerRes, qty, reqRes, qty, mode));
        }

        // Execute 500 concurrent proposals (opposing pairs, oversubscribed balances, accepts, rejects, expiries)
        using var deadlockGuard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tasks = tradeSpecs.Select(async spec =>
        {
            var propGrain = _cluster.GrainFactory.GetGrain<IProposalGrain>(spec.ProposalId);
            var initRes = await propGrain.InitiateAsync(
                shardId,
                spec.Initiator,
                ProposalType.Trade,
                JsonSerializer.Serialize(new ProposeTradeAction(spec.Target, spec.Offer, spec.OfferQty, spec.Req, spec.ReqQty)),
                [spec.Target],
                [new ResourceAmount(spec.Offer, spec.OfferQty)],
                expiresAtTick: 50);

            if (!initRes.Succeeded)
            {
                return;
            }

            if (spec.Mode == 0)
            {
                var resp = await propGrain.RespondAsync(spec.Target, ProposalDecision.Accept, [new ResourceAmount(spec.Req, spec.ReqQty)]);
                if (!resp.Succeeded)
                {
                    // Target lacked funds; expire cleanly so initiator escrow refunds
                    await propGrain.ExpireIfElapsedAsync(50);
                }
            }
            else if (spec.Mode == 1)
            {
                await propGrain.RespondAsync(spec.Target, ProposalDecision.Reject);
            }
            else
            {
                await propGrain.ExpireIfElapsedAsync(50);
            }
        }).ToArray();

        await Task.WhenAll(tasks).WaitAsync(deadlockGuard.Token);

        // Verify zero stuck escrows, zero negative/overflow balances, and exact resource conservation!
        long finalTotal = 0;
        foreach (var residentId in residentIds)
        {
            var snap = await _cluster.GrainFactory.GetGrain<IResidentAgentGrain>(residentId).GetSnapshotAsync();
            foreach (var bal in snap.Inventory)
            {
                Assert.InRange(bal.AvailableQty, 0, ShardKeys.MaxInventoryPerResource);
                Assert.Equal(0, bal.EscrowedQty);
                finalTotal += bal.AvailableQty + bal.EscrowedQty;
            }
        }

        Assert.Equal(initialTotal, finalTotal);
    }

    [Fact]
    public async Task CircularMutualTrades_SimultaneousAtoBAndBtoA_ZeroDeadlocksAndConservedInventory()
    {
        var shardId = $"race-mut-{Guid.NewGuid():N}"[..18];
        var waitlist = _cluster.GrainFactory.GetGrain<IWaitlistGrain>(shardId);

        var aSeat = await waitlist.TryClaimOrEnqueueAsync("mut-a", "Alice", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1);
        var bSeat = await waitlist.TryClaimOrEnqueueAsync("mut-b", "Bob", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 2);
        var aId = aSeat.AssignedResidentId!;
        var bId = bSeat.AssignedResidentId!;
        var initial = await ComputeCombinedUnitsAsync([aId, bId]);

        var p1 = _cluster.GrainFactory.GetGrain<IProposalGrain>(Guid.NewGuid());
        var p2 = _cluster.GrainFactory.GetGrain<IProposalGrain>(Guid.NewGuid());

        // Simultaneously initiate A -> B and B -> A
        var initTasks = await Task.WhenAll(
            p1.InitiateAsync(shardId, aId, ProposalType.Trade, "{}", [bId], [new ResourceAmount(ResourceType.Timber, 5)], 96),
            p2.InitiateAsync(shardId, bId, ProposalType.Trade, "{}", [aId], [new ResourceAmount(ResourceType.Stone, 5)], 96));
        Assert.All(initTasks, r => Assert.True(r.Succeeded));

        // Simultaneously accept both opposing trades across A and B
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.WhenAll(
            p1.RespondAsync(bId, ProposalDecision.Accept, [new ResourceAmount(ResourceType.Stone, 4)]),
            p2.RespondAsync(aId, ProposalDecision.Accept, [new ResourceAmount(ResourceType.Timber, 4)]))
            .WaitAsync(cts.Token);

        // Expire any unratified proposal cleanly
        await p1.ExpireIfElapsedAsync(96);
        await p2.ExpireIfElapsedAsync(96);

        var finalTotal = await ComputeCombinedUnitsAsync([aId, bId]);
        Assert.Equal(initial, finalTotal);
    }

    private async Task<long> ComputeCombinedUnitsAsync(IReadOnlyList<string> residentIds)
    {
        long total = 0;
        foreach (var id in residentIds)
        {
            var snap = await _cluster.GrainFactory.GetGrain<IResidentAgentGrain>(id).GetSnapshotAsync();
            total += snap.Inventory.Sum(i => (long)i.AvailableQty + i.EscrowedQty);
        }

        return total;
    }

    private sealed class FastInMemorySiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder.UseInMemoryReminderService();
            siloBuilder.ConfigureServices(services =>
            {
                services.AddDistrict50InMemoryGrains(
                    new VirtualSimulationClock(),
                    configureNeighborhood: o => o.EnableLiveTickReminder = false,
                    configureInference: o => o.MockPlannerDelayMs = 0);
            });
        }
    }
}
