using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Economy;
using Xunit;

namespace District50.Domain.Tests;

public sealed class LandmarkCostAllocatorTests
{
    private static ResidentSnapshotDto MakeResident(
        string id,
        string userId,
        CraftSpecialty specialty,
        int timber,
        int stone,
        int flora,
        int acoustics,
        int transitKit) =>
        new(
            id,
            userId,
            ShardKeys.DefaultShardId,
            OwnedPlotId: 1,
            DisplayName: id,
            specialty,
            AestheticTag.MinimalistTimber,
            CivicEnergy: 10,
            DirectivesUsedToday: 0,
            ResidentStatus.Active,
            AgentActivityStatus.Idle,
            StateVersion: 1,
            LastHumanCheckinAt: DateTimeOffset.UtcNow,
            Inventory:
            [
                new InventoryBalanceDto(ResourceType.Timber, timber, 0),
                new InventoryBalanceDto(ResourceType.Stone, stone, 0),
                new InventoryBalanceDto(ResourceType.Flora, flora, 0),
                new InventoryBalanceDto(ResourceType.Acoustics, acoustics, 0),
                new InventoryBalanceDto(ResourceType.TransitKit, transitKit, 0)
            ],
            ActiveDirectives: []);

    [Fact]
    public void TryAllocatePooledCost_Wave1TriadCornerCafe_ConservesExactCostAndPrefersCraftProducers()
    {
        Assert.True(BlueprintCatalog.TryGetLandmark("LM_CORNER_CAFE", out var cafe));
        Assert.NotNull(cafe);

        // Wave 1 Triad after Day 1 builds: Timbercraft + Masonry + AcousticsVenues (24 Timber, 20 Stone, 20 Acoustics, 12 Flora)
        var p1 = MakeResident("res-1", "u-1", CraftSpecialty.Timbercraft, timber: 26, stone: 2, flora: 6, acoustics: 6, transitKit: 6);
        var p2 = MakeResident("res-2", "u-2", CraftSpecialty.Masonry, timber: 6, stone: 26, flora: 6, acoustics: 6, transitKit: 2);
        var p3 = MakeResident("res-3", "u-3", CraftSpecialty.AcousticsVenues, timber: 6, stone: 6, flora: 6, acoustics: 26, transitKit: 2);

        var result = LandmarkCostAllocator.TryAllocatePooledCost(cafe!, [p1, p2, p3]);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(3, result.Contributions.Count);

        // Exact cost conservation across all co-owners
        foreach (var (resource, requiredQty) in cafe!.Costs)
        {
            var pooled = result.Contributions
                .SelectMany(c => c.Escrow)
                .Where(a => a.Resource == resource)
                .Sum(a => a.Quantity);
            Assert.Equal(requiredQty, pooled);
        }

        // Craft specialists cover their own resource; non-produced Flora splits evenly 4/4/4
        var c1 = result.Contributions.Single(c => c.ResidentId == "res-1").Escrow.ToDictionary(e => e.Resource, e => e.Quantity);
        var c2 = result.Contributions.Single(c => c.ResidentId == "res-2").Escrow.ToDictionary(e => e.Resource, e => e.Quantity);
        var c3 = result.Contributions.Single(c => c.ResidentId == "res-3").Escrow.ToDictionary(e => e.Resource, e => e.Quantity);

        Assert.Equal(24, c1[ResourceType.Timber]);
        Assert.Equal(20, c2[ResourceType.Stone]);
        Assert.Equal(20, c3[ResourceType.Acoustics]);
        Assert.Equal(4, c1[ResourceType.Flora]);
        Assert.Equal(4, c2[ResourceType.Flora]);
        Assert.Equal(4, c3[ResourceType.Flora]);
    }

    [Fact]
    public void TryAllocatePooledCost_SpillsOverCleanlyWhenSpecialtyProducerCannotCoverFullCostAlone()
    {
        Assert.True(BlueprintCatalog.TryGetLandmark("LM_CORNER_CAFE", out var cafe));

        // P1 only has 18 Timber, P2 and P3 each have 6 Timber -> 18 + 3 + 3 = 24 exact!
        var p1 = MakeResident("res-1", "u-1", CraftSpecialty.Timbercraft, timber: 18, stone: 6, flora: 6, acoustics: 6, transitKit: 6);
        var p2 = MakeResident("res-2", "u-2", CraftSpecialty.Masonry, timber: 6, stone: 20, flora: 6, acoustics: 6, transitKit: 6);
        var p3 = MakeResident("res-3", "u-3", CraftSpecialty.AcousticsVenues, timber: 6, stone: 6, flora: 6, acoustics: 20, transitKit: 6);

        var result = LandmarkCostAllocator.TryAllocatePooledCost(cafe!, [p1, p2, p3]);
        Assert.True(result.Succeeded, result.Message);

        var c1 = result.Contributions.Single(c => c.ResidentId == "res-1").Escrow.ToDictionary(e => e.Resource, e => e.Quantity);
        var c2 = result.Contributions.Single(c => c.ResidentId == "res-2").Escrow.ToDictionary(e => e.Resource, e => e.Quantity);
        var c3 = result.Contributions.Single(c => c.ResidentId == "res-3").Escrow.ToDictionary(e => e.Resource, e => e.Quantity);

        Assert.Equal(18, c1[ResourceType.Timber]);
        Assert.Equal(3, c2[ResourceType.Timber]);
        Assert.Equal(3, c3[ResourceType.Timber]);
    }

    [Fact]
    public void TryAllocatePooledCost_FailsWhenPooledStockIsShortOrSpecialtiesInsufficient()
    {
        Assert.True(BlueprintCatalog.TryGetLandmark("LM_CORNER_CAFE", out var cafe));

        // Missing Flora (only 8 total vs 12 needed)
        var p1 = MakeResident("res-1", "u-1", CraftSpecialty.Timbercraft, timber: 30, stone: 6, flora: 0, acoustics: 6, transitKit: 6);
        var p2 = MakeResident("res-2", "u-2", CraftSpecialty.Masonry, timber: 6, stone: 30, flora: 4, acoustics: 6, transitKit: 6);
        var p3 = MakeResident("res-3", "u-3", CraftSpecialty.AcousticsVenues, timber: 6, stone: 6, flora: 4, acoustics: 30, transitKit: 6);

        var shortRes = LandmarkCostAllocator.TryAllocatePooledCost(cafe!, [p1, p2, p3]);
        Assert.False(shortRes.Succeeded);
        Assert.Equal("INSUFFICIENT_POOLED_RESOURCES", shortRes.ErrorCode);

        // Only 2 distinct specialties (2 Timbercraft + 1 Masonry)
        var p3Dup = MakeResident("res-3", "u-3", CraftSpecialty.Timbercraft, timber: 30, stone: 30, flora: 30, acoustics: 30, transitKit: 30);
        var specRes = LandmarkCostAllocator.TryAllocatePooledCost(cafe!, [p1 with { Inventory = p3Dup.Inventory }, p2 with { Inventory = p3Dup.Inventory }, p3Dup]);
        Assert.False(specRes.Succeeded);
        Assert.Equal("INSUFFICIENT_SPECIALTY_DIVERSITY", specRes.ErrorCode);
    }

    [Fact]
    public void IsSpecialtySeatAvailable_RespectsConfigurablePlaytestCap()
    {
        Assert.True(BlueprintCatalog.IsSpecialtySeatAvailable(0, maxSeatsPerSpecialty: 1));
        Assert.False(BlueprintCatalog.IsSpecialtySeatAvailable(1, maxSeatsPerSpecialty: 1));
        Assert.True(BlueprintCatalog.IsSpecialtySeatAvailable(1, maxSeatsPerSpecialty: 2));
        Assert.False(BlueprintCatalog.IsSpecialtySeatAvailable(2, maxSeatsPerSpecialty: 2));
    }

    [Fact]
    public void GetLandmarkDisplayName_ReturnsFriendlyTitleForEveryCanonicalBlueprint()
    {
        foreach (var bp in BlueprintCatalog.LandmarkBlueprints)
        {
            var title = BlueprintCatalog.GetLandmarkDisplayName(bp.Id);
            Assert.False(string.IsNullOrWhiteSpace(title));
            Assert.NotEqual(bp.Id, title);
        }

        Assert.Equal("Communal Landmark", BlueprintCatalog.GetLandmarkDisplayName(null));
    }
}
