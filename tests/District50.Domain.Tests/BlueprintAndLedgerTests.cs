using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Economy;
using Xunit;

namespace District50.Domain.Tests;

public sealed class BlueprintAndLedgerTests
{
    [Fact]
    public void BlueprintCatalog_ContainsAllCanonicalBlueprintsAndSpecialtyMappings()
    {
        Assert.Equal(12, BlueprintCatalog.ResidentialBlueprints.Count);
        Assert.Equal(4, BlueprintCatalog.RoadBlueprints.Count);
        Assert.Equal(6, BlueprintCatalog.LandmarkBlueprints.Count);

        Assert.Equal(ResourceType.Timber, BlueprintCatalog.GetProducedResource(CraftSpecialty.Timbercraft));
        Assert.Equal(ResourceType.Stone, BlueprintCatalog.GetProducedResource(CraftSpecialty.Masonry));
        Assert.Equal(ResourceType.Flora, BlueprintCatalog.GetProducedResource(CraftSpecialty.Landscaping));
        Assert.Equal(ResourceType.Acoustics, BlueprintCatalog.GetProducedResource(CraftSpecialty.AcousticsVenues));
        Assert.Equal(ResourceType.TransitKit, BlueprintCatalog.GetProducedResource(CraftSpecialty.UrbanLogistics));

        Assert.True(BlueprintCatalog.IsSpecialtySeatAvailable(11));
        Assert.False(BlueprintCatalog.IsSpecialtySeatAvailable(12));
        Assert.True(BlueprintCatalog.ShouldShowSpecialtyScarcityBadge(7));
        Assert.False(BlueprintCatalog.ShouldShowSpecialtyScarcityBadge(8));

        Assert.True(BlueprintCatalog.TryGetResidential("RES_T1_TIMBER_CABIN", out var t1));
        Assert.Equal(10, t1!.Costs[ResourceType.Timber]);
        Assert.Equal(4, t1.Costs[ResourceType.Stone]);

        // Same-tier rebuild costs 50% rounded up (e.g. 10 -> 5, 4 -> 2)
        var rebuild = BlueprintCatalog.GetEffectiveResidentialCost(t1, currentPlotTier: 1);
        Assert.Equal(5, rebuild[ResourceType.Timber]);
        Assert.Equal(2, rebuild[ResourceType.Stone]);

        // Next-tier upgrade costs 100%
        var upgrade = BlueprintCatalog.GetEffectiveResidentialCost(t1, currentPlotTier: 0);
        Assert.Equal(10, upgrade[ResourceType.Timber]);
    }

    [Fact]
    public void ResourceLedger_WelcomeKitAllowsSoloTier1BuildAndEnforcesCapAndVacation()
    {
        var ledger = ResourceLedger.CreateWithWelcomeKit(CraftSpecialty.Timbercraft);
        Assert.Equal(12, ledger.GetAvailable(ResourceType.Timber));
        Assert.Equal(6, ledger.GetAvailable(ResourceType.Stone));
        Assert.Equal(36, ledger.GetGrandTotalUnits());

        // Welcome kit immediately covers RES_T1_TIMBER_CABIN (10 TIMBER + 4 STONE)
        Assert.True(BlueprintCatalog.TryGetResidential("RES_T1_TIMBER_CABIN", out var cabin));
        var spendResult = ledger.TrySpendAvailable(cabin!.Costs);
        Assert.True(spendResult.Succeeded);
        Assert.Equal(2, ledger.GetAvailable(ResourceType.Timber));
        Assert.Equal(2, ledger.GetAvailable(ResourceType.Stone));

        // Passive production pauses in VacationMode and Archived
        Assert.Equal(0, ledger.ApplyPassiveProduction(CraftSpecialty.Timbercraft, ResidentStatus.VacationMode));
        Assert.Equal(0, ledger.ApplyPassiveProduction(CraftSpecialty.Timbercraft, ResidentStatus.Archived));

        // Active production adds +1 up to strict cap of 100
        for (var i = 0; i < 120; i++)
        {
            ledger.ApplyPassiveProduction(CraftSpecialty.Timbercraft, ResidentStatus.Active);
        }

        Assert.Equal(100, ledger.GetAvailable(ResourceType.Timber));
        Assert.Equal(0, ledger.ApplyPassiveProduction(CraftSpecialty.Timbercraft, ResidentStatus.Active));
    }

    [Fact]
    public void ResourceLedger_EscrowReserveCommitAndRefundConserveExactTotals()
    {
        var alice = ResourceLedger.CreateWithWelcomeKit(CraftSpecialty.Timbercraft);
        var bob = ResourceLedger.CreateWithWelcomeKit(CraftSpecialty.Masonry);
        var initialCombined = alice.GetGrandTotalUnits() + bob.GetGrandTotalUnits();

        var tradeId = Guid.NewGuid();
        var aliceOffer = new[] { new ResourceAmount(ResourceType.Timber, 6) };
        var bobOffer = new[] { new ResourceAmount(ResourceType.Stone, 6) };

        Assert.True(alice.ReserveForProposal(tradeId, aliceOffer).Succeeded);
        Assert.True(bob.ReserveForProposal(tradeId, bobOffer).Succeeded);

        // Duplicate reserve for same proposal fails cleanly
        Assert.False(alice.ReserveForProposal(tradeId, aliceOffer).Succeeded);

        // Available dropped, escrowed increased, grand total unchanged
        Assert.Equal(6, alice.GetAvailable(ResourceType.Timber));
        Assert.Equal(6, alice.GetEscrowed(ResourceType.Timber));
        Assert.Equal(initialCombined, alice.GetGrandTotalUnits() + bob.GetGrandTotalUnits());

        // Atomic commit exchanges escrowed bundles with exact conservation
        Assert.True(alice.CommitEscrow(tradeId, bobOffer).Succeeded);
        Assert.True(bob.CommitEscrow(tradeId, aliceOffer).Succeeded);

        Assert.Equal(12, alice.GetAvailable(ResourceType.Stone));
        Assert.Equal(12, bob.GetAvailable(ResourceType.Timber));
        Assert.Equal(0, alice.GetEscrowed(ResourceType.Timber));
        Assert.Equal(0, bob.GetEscrowed(ResourceType.Stone));
        Assert.Equal(initialCombined, alice.GetGrandTotalUnits() + bob.GetGrandTotalUnits());
    }

    [Fact]
    public void ResourceLedger_EscrowRefundAndHydrationValidation()
    {
        var ledger = ResourceLedger.CreateWithWelcomeKit(CraftSpecialty.Landscaping);
        var p1 = Guid.NewGuid();
        var p2 = Guid.NewGuid();

        // Invalid escrow inputs rejected without mutation
        Assert.False(ledger.ReserveForProposal(Guid.Empty, [new ResourceAmount(ResourceType.Flora, 1)]).Succeeded);
        Assert.False(ledger.ReserveForProposal(p1, []).Succeeded);
        Assert.False(ledger.ReserveForProposal(p1, [new ResourceAmount(ResourceType.Flora, 0)]).Succeeded);
        Assert.False(ledger.ReserveForProposal(p1, [new ResourceAmount(ResourceType.Flora, 50)]).Succeeded);

        Assert.True(ledger.ReserveForProposal(p1, [new ResourceAmount(ResourceType.Flora, 5)]).Succeeded);
        Assert.True(ledger.ReserveForProposal(p2, [new ResourceAmount(ResourceType.Flora, 4)]).Succeeded);
        Assert.Equal(3, ledger.GetAvailable(ResourceType.Flora));
        Assert.Equal(9, ledger.GetEscrowed(ResourceType.Flora));

        // Hydrate from persisted balances + active proposal escrows
        var hydrated = ResourceLedger.FromBalances(
            ledger.ToBalanceDtos(),
            new Dictionary<Guid, IReadOnlyList<ResourceAmount>>
            {
                [p1] = [new ResourceAmount(ResourceType.Flora, 5)],
                [p2] = [new ResourceAmount(ResourceType.Flora, 4)]
            });

        Assert.Equal(3, hydrated.GetAvailable(ResourceType.Flora));
        Assert.Equal(9, hydrated.GetEscrowed(ResourceType.Flora));

        // Single refund & idempotency
        Assert.True(hydrated.RefundEscrow(p1));
        Assert.False(hydrated.RefundEscrow(p1));
        Assert.Equal(8, hydrated.GetAvailable(ResourceType.Flora));
        Assert.Equal(4, hydrated.GetEscrowed(ResourceType.Flora));

        // Refund all on VacationMode
        var refunded = hydrated.RefundAllEscrows();
        Assert.Single(refunded, p2);
        Assert.Equal(12, hydrated.GetAvailable(ResourceType.Flora));
        Assert.Equal(0, hydrated.GetEscrowed(ResourceType.Flora));

        // Mismatched escrow hydration throws
        Assert.Throws<InvalidOperationException>(() =>
            ResourceLedger.FromBalances(
                [new InventoryBalanceDto(ResourceType.Flora, 10, 5)],
                new Dictionary<Guid, IReadOnlyList<ResourceAmount>>
                {
                    [p1] = [new ResourceAmount(ResourceType.Flora, 2)]
                }));

        // Out-of-bounds balance throws
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ResourceLedger.FromBalances([new InventoryBalanceDto(ResourceType.Flora, 80, 30)]));
    }
}
