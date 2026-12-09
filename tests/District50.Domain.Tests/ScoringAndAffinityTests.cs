using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Grid;
using District50.Domain.Rules;
using Xunit;

namespace District50.Domain.Tests;

public sealed class ScoringAndAffinityTests
{
    [Fact]
    public void AestheticScore_ComputesExactWeightedComponentsAndGrandfathering()
    {
        var plot11Footprint = NeighborhoodGrid.GetPlot(11);
        var covenantId = Guid.NewGuid();

        var plot11 = new PlotSnapshotDto(
            "district-01", 11, "res-11", plot11Footprint.X, plot11Footprint.Y, 7, 7,
            "RES_T2_ARCADE_TOWNHOUSE", AestheticTag.RetroNeon, Tier: 2, BuildProgress: 1.0,
            AestheticScore: 0, GrandfatheredCovenantId: null);

        // Two matching adjacent plots (plot 1 & plot 12) => +10 harmony
        var plots = new Dictionary<int, PlotSnapshotDto>
        {
            [11] = plot11,
            [1] = plot11 with { PlotId = 1, OwnerResidentId = "res-1" },
            [12] = plot11 with { PlotId = 12, OwnerResidentId = "res-12" }
        };

        // Bordering Tier-2 completed road => +10 street bonus
        var roads = new Dictionary<string, RoadSegmentDto>
        {
            ["road-s1-b1"] = new("district-01", "road-s1-b1", "ROAD_T2_GARDEN_WALK", Tier: 2, BuildProgress: 1.0, [1, 2, 11, 12])
        };

        // Completed LM-1 within Manhattan distance 18 <= 25 => +10 landmark bonus
        var landmarks = new List<LandmarkSnapshotDto>
        {
            new("district-01", "LM-1", 12, 32, "LM_CORNER_CAFE", LandmarkStatus.Completed, 1.0, [], DateTimeOffset.UtcNow)
        };

        // Strict garden covenant violated by RES_T2_ARCADE_TOWNHOUSE (not grandfathered) => -15 penalty
        var strictCovenant = new ZoningCovenantDto(
            covenantId, "district-01", "Quiet Gardens", [1, 2, 11, 12],
            new ZoningCovenantRulesDto([AestheticTag.GardenCottage], MaxNoiseLevel: 2, MinGreenRatio: 0.5, NightPromenadeAllowed: false),
            DateTimeOffset.UtcNow);

        // Expected: 45 (T2) + 10 (2 matching neighbors) + 10 (T2 road) + 10 (LM-1) - 15 (penalty) = 60
        var penalizedScore = AestheticScoreCalculator.Calculate(plot11, plots, roads, landmarks, strictCovenant);
        Assert.Equal(60, penalizedScore);

        // When grandfathered under the same covenant => no penalty => 75
        var grandfatheredPlot = plot11 with { GrandfatheredCovenantId = covenantId };
        var grandfatheredScore = AestheticScoreCalculator.Calculate(grandfatheredPlot, plots, roads, landmarks, strictCovenant);
        Assert.Equal(75, grandfatheredScore);

        // Tier 3 + 3 matching neighbors (cap +15) + T2 road (+10) + Landmark (+10) => 65+15+10+10 = 100
        var plot12Footprint = NeighborhoodGrid.GetPlot(12);
        var tier3Plot = new PlotSnapshotDto(
            "district-01", 12, "res-12", plot12Footprint.X, plot12Footprint.Y, 7, 7,
            "RES_T3_BOTANICAL_MANOR", AestheticTag.GardenCottage, Tier: 3, BuildProgress: 1.0, 0, null);

        var maxPlots = new Dictionary<int, PlotSnapshotDto>
        {
            [12] = tier3Plot,
            [2] = tier3Plot with { PlotId = 2 },
            [11] = tier3Plot with { PlotId = 11 },
            [13] = tier3Plot with { PlotId = 13 }
        };

        Assert.Equal(100, AestheticScoreCalculator.Calculate(tier3Plot, maxPlots, roads, landmarks, null));
    }

    [Fact]
    public void AffinityCalculator_ComputesSimdCosineBlindWeightsAndStages()
    {
        var vecA = new float[768];
        var vecB = new float[768];
        var vecOpp = new float[768];
        for (var i = 0; i < 768; i++)
        {
            vecA[i] = 1.0f;
            vecB[i] = 1.0f;
            vecOpp[i] = -1.0f;
        }

        Assert.Equal(1.0, AffinityCalculator.CosineSimilarity(vecA, vecB), precision: 5);
        Assert.Equal(-1.0, AffinityCalculator.CosineSimilarity(vecA, vecOpp), precision: 5);
        Assert.Equal(0.0, AffinityCalculator.CosineSimilarity(new float[768], vecA));
        Assert.Equal(0.0, AffinityCalculator.CosineSimilarity([], []));
        Assert.Throws<ArgumentException>(() => AffinityCalculator.CosineSimilarity(new float[3], new float[4]));

        var norm = AffinityCalculator.NormalizeL2([3f, 4f]);
        Assert.Equal(0.6f, norm[0], precision: 5);
        Assert.Equal(0.8f, norm[1], precision: 5);

        // Blind affinity: 0.40 * 1.0 + 0.30 * (-1.0) + 0.30 * 0.5 = 0.25
        var score = AffinityCalculator.ComputeAffinity(vecA, vecB, vecA, vecOpp, interactionScore: 0.5);
        Assert.Equal(0.25, score, precision: 5);

        // Stage transitions
        Assert.Equal(SocialStage.Acquaintance, AffinityCalculator.DetermineSocialStage(0.44, completedTradesOrRoadsCount: 5, shareCompletedLandmark: false));
        Assert.Equal(SocialStage.Acquaintance, AffinityCalculator.DetermineSocialStage(0.80, completedTradesOrRoadsCount: 0, shareCompletedLandmark: false));
        Assert.Equal(SocialStage.SparkAndCoProposal, AffinityCalculator.DetermineSocialStage(0.45, completedTradesOrRoadsCount: 1, shareCompletedLandmark: false));
        Assert.Equal(SocialStage.HumanCoOwners, AffinityCalculator.DetermineSocialStage(0.10, completedTradesOrRoadsCount: 0, shareCompletedLandmark: true));

        // Interaction clamping
        Assert.Equal(1.0, AffinityCalculator.ApplyInteractionDelta(0.95, AffinityCalculator.CovenantCoRatifiedDelta));
        Assert.Equal(-1.0, AffinityCalculator.ApplyInteractionDelta(-0.95, AffinityCalculator.ProposalRejectedOrVetoedDelta));
    }
}
