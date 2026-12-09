using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Domain.Rules;
using Xunit;

namespace District50.Domain.Tests;

public sealed class ZoningAndInactivityTests
{
    [Fact]
    public void ZoningCovenant_ValidatesProposalsQuorumSupermajorityAndRoadConflicts()
    {
        var validRules = new ZoningCovenantRulesDto([AestheticTag.GardenCottage], MaxNoiseLevel: 3, MinGreenRatio: 0.4, NightPromenadeAllowed: false);

        Assert.True(ZoningCovenantValidator.ValidateProposal("Maple Gardens", [1, 2, 11, 12], validRules, []).Succeeded);
        Assert.False(ZoningCovenantValidator.ValidateProposal("A", [1, 2, 11, 12], validRules, []).Succeeded);
        Assert.False(ZoningCovenantValidator.ValidateProposal("Bad Gap", [1, 2, 8, 9], validRules, []).Succeeded);
        Assert.False(ZoningCovenantValidator.ValidateProposal("Overlap", [1, 2, 11, 12], validRules, [12]).Succeeded);
        Assert.False(ZoningCovenantValidator.ValidateProposal("Loud", [1, 2, 11, 12], validRules with { MaxNoiseLevel = 11 }, []).Succeeded);
        Assert.False(ZoningCovenantValidator.ValidateProposal("TooGreen", [1, 2, 11, 12], validRules with { MinGreenRatio = 0.9 }, []).Succeeded);
        Assert.False(ZoningCovenantValidator.ValidateProposal("EmptyTags", [1, 2, 11, 12], validRules with { AllowedAesthetics = [] }, []).Succeeded);

        // Quorum >= 50% and supermajority >= 60%
        var pass = ZoningCovenantValidator.EvaluateVote(occupiedPlots: 10, approveVotes: 3, totalVotesCast: 5);
        Assert.True(pass.QuorumMet);
        Assert.True(pass.Ratified); // 5/10 = 50%, 3/5 = 60%

        var failQuorum = ZoningCovenantValidator.EvaluateVote(occupiedPlots: 10, approveVotes: 4, totalVotesCast: 4);
        Assert.False(failQuorum.QuorumMet);
        Assert.False(failQuorum.Ratified);

        var failMajority = ZoningCovenantValidator.EvaluateVote(occupiedPlots: 10, approveVotes: 3, totalVotesCast: 6);
        Assert.True(failMajority.QuorumMet);
        Assert.False(failMajority.Ratified); // 3/6 = 50% < 60%

        // Night Promenade conflicts with quiet covenant (noise < 5 or night_promenade_allowed == false)
        var covenant = new ZoningCovenantDto(Guid.NewGuid(), "district-01", "Maple Gardens", [1, 2, 11, 12], validRules, DateTimeOffset.UtcNow);
        Assert.True(BlueprintCatalog.TryGetRoad("ROAD_T2_NIGHT_PROMENADE", out var nightRoad));
        Assert.True(BlueprintCatalog.TryGetRoad("ROAD_T2_GARDEN_WALK", out var gardenRoad));
        Assert.False(ZoningCovenantValidator.CheckRoadUpgradeCompliance(nightRoad!, [covenant]).Succeeded);
        Assert.True(ZoningCovenantValidator.CheckRoadUpgradeCompliance(gardenRoad!, [covenant]).Succeeded);
    }

    [Fact]
    public void InactivityLifecycle_EnforcesDay10Day14Day19Day21StandardAndDay30SubscriberRules()
    {
        var lastCheckin = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        // Day 9 -> None
        Assert.Equal(
            InactivityAction.None,
            InactivityLifecyclePolicy.Evaluate(ResidentStatus.Active, SubscriptionTier.Free, lastCheckin, lastCheckin.AddDays(9)).Action);

        // Day 10 -> Warning 1
        Assert.Equal(
            InactivityAction.SendWarningDay10,
            InactivityLifecyclePolicy.Evaluate(ResidentStatus.Active, SubscriptionTier.Free, lastCheckin, lastCheckin.AddDays(10)).Action);

        // Day 14 -> VacationMode
        Assert.Equal(
            InactivityAction.TransitionToVacationModeDay14,
            InactivityLifecyclePolicy.Evaluate(ResidentStatus.Active, SubscriptionTier.Free, lastCheckin, lastCheckin.AddDays(14)).Action);

        // Day 19 -> Final warning (standard)
        Assert.Equal(
            InactivityAction.SendFinalWarningDay19,
            InactivityLifecyclePolicy.Evaluate(ResidentStatus.VacationMode, SubscriptionTier.Free, lastCheckin, lastCheckin.AddDays(19), highestWarningDaySent: 14).Action);

        // Day 21 -> Standard seat reclaims with priority 0
        var standardReclaim = InactivityLifecyclePolicy.Evaluate(ResidentStatus.VacationMode, SubscriptionTier.Free, lastCheckin, lastCheckin.AddDays(21), highestWarningDaySent: 19);
        Assert.Equal(InactivityAction.ArchiveAndReclaim, standardReclaim.Action);
        Assert.Equal(0, standardReclaim.PriorityTierOnReturn);

        // Day 21 -> Paid Citizen Subscriber does NOT reclaim yet (extended Day 30 grace)
        var subscriberDay21 = InactivityLifecyclePolicy.Evaluate(ResidentStatus.VacationMode, SubscriptionTier.Citizen, lastCheckin, lastCheckin.AddDays(21), highestWarningDaySent: 14);
        Assert.Equal(InactivityAction.None, subscriberDay21.Action);

        // Day 28 -> Paid Subscriber final warning
        var subscriberDay28 = InactivityLifecyclePolicy.Evaluate(ResidentStatus.VacationMode, SubscriptionTier.Citizen, lastCheckin, lastCheckin.AddDays(28), highestWarningDaySent: 14);
        Assert.Equal(InactivityAction.SendFinalWarningDay19, subscriberDay28.Action);

        // Day 30 -> Paid Subscriber archives with guaranteed priority re-seating tier 1
        var subscriberReclaim = InactivityLifecyclePolicy.Evaluate(ResidentStatus.VacationMode, SubscriptionTier.Citizen, lastCheckin, lastCheckin.AddDays(30), highestWarningDaySent: 28);
        Assert.Equal(InactivityAction.ArchiveAndReclaim, subscriberReclaim.Action);
        Assert.Equal(1, subscriberReclaim.PriorityTierOnReturn);

        // Already archived -> None
        Assert.Equal(
            InactivityAction.None,
            InactivityLifecyclePolicy.Evaluate(ResidentStatus.Archived, SubscriptionTier.Free, lastCheckin, lastCheckin.AddDays(40)).Action);
    }
}
