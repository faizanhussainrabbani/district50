using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Domain.Grid;

namespace District50.Domain.Rules;

/// <summary>
/// Deterministic Plot Aesthetic Score calculator (0..100, docs/06-GAME-RULES-AND-ECONOMY.md §6.6).
/// </summary>
public static class AestheticScoreCalculator
{
    public const int MaxNeighborHarmonyBonus = 15;
    public const int PerMatchingNeighborBonus = 5;
    public const int LandmarkProximityBonus = 10;
    public const int CovenantViolationPenalty = 15;

    public static int Calculate(
        PlotSnapshotDto targetPlot,
        IReadOnlyDictionary<int, PlotSnapshotDto> allPlotsById,
        IReadOnlyDictionary<string, RoadSegmentDto> roadsBySegmentId,
        IReadOnlyList<LandmarkSnapshotDto> landmarks,
        ZoningCovenantDto? activeCovenantForPlot)
    {
        ArgumentNullException.ThrowIfNull(targetPlot);
        ArgumentNullException.ThrowIfNull(allPlotsById);
        ArgumentNullException.ThrowIfNull(roadsBySegmentId);
        ArgumentNullException.ThrowIfNull(landmarks);

        var tierBase = targetPlot.Tier switch
        {
            <= 0 => 0,
            1 => 25,
            2 => 45,
            _ => 65
        };

        var neighborHarmony = 0;
        if (targetPlot.Aesthetic.HasValue && targetPlot.Tier > 0)
        {
            var matchingNeighbors = 0;
            foreach (var neighborPlotId in NeighborhoodGrid.GetDirectlyAdjacentPlots(targetPlot.PlotId))
            {
                if (allPlotsById.TryGetValue(neighborPlotId, out var neighbor)
                    && neighbor.Tier > 0
                    && neighbor.Aesthetic == targetPlot.Aesthetic)
                {
                    matchingNeighbors++;
                }
            }

            neighborHarmony = Math.Min(matchingNeighbors * PerMatchingNeighborBonus, MaxNeighborHarmonyBonus);
        }

        var streetBonus = 0;
        foreach (var segment in NeighborhoodGrid.GetRoadSegmentsBorderingPlot(targetPlot.PlotId))
        {
            if (roadsBySegmentId.TryGetValue(segment.RoadSegmentId, out var roadState)
                && roadState.BuildProgress >= 1.0)
            {
                var bonus = roadState.Tier switch
                {
                    >= 2 => 10,
                    1 => 5,
                    _ => 0
                };

                if (bonus > streetBonus)
                {
                    streetBonus = bonus;
                }
            }
        }

        var landmarkBonus = 0;
        foreach (var landmark in landmarks)
        {
            if (landmark.Status == LandmarkStatus.Completed
                && NeighborhoodGrid.IsWithinLandmarkProximity(targetPlot.PlotId, landmark.LandmarkZoneId))
            {
                landmarkBonus = LandmarkProximityBonus;
                break;
            }
        }

        var penalty = 0;
        if (activeCovenantForPlot is not null
            && targetPlot.Tier > 0
            && targetPlot.GrandfatheredCovenantId != activeCovenantForPlot.CovenantId
            && !string.IsNullOrWhiteSpace(targetPlot.BlueprintId)
            && BlueprintCatalog.TryGetResidential(targetPlot.BlueprintId, out var blueprint)
            && blueprint is not null)
        {
            var compliance = ZoningCovenantValidator.CheckResidentialCompliance(
                blueprint,
                activeCovenantForPlot,
                targetPlot.GrandfatheredCovenantId,
                isExistingStructureEvaluation: true);

            if (!compliance.Succeeded)
            {
                penalty = CovenantViolationPenalty;
            }
        }

        var rawScore = tierBase + neighborHarmony + streetBonus + landmarkBonus - penalty;
        return Math.Clamp(rawScore, 0, 100);
    }
}
