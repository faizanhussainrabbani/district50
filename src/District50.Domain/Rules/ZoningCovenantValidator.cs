using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Domain.Grid;

namespace District50.Domain.Rules;

public sealed record CovenantVoteOutcome(
    bool QuorumMet,
    bool Ratified,
    int OccupiedPlots,
    int TotalVotesCast,
    int ApproveVotes);

/// <summary>
/// Deterministic emergent zoning covenant validation, voting quorum/supermajority,
/// and grandfathering enforcement (docs/06-GAME-RULES-AND-ECONOMY.md §6.6).
/// </summary>
public static class ZoningCovenantValidator
{
    public const int MinNoiseLevel = 1;
    public const int MaxNoiseLevel = 10;
    public const double MinGreenRatioBound = 0.0;
    public const double MaxGreenRatioBound = 0.8;
    public const int MinDistrictNameLength = 2;
    public const int MaxDistrictNameLength = 48;

    public static CommandResult ValidateProposal(
        string districtName,
        IReadOnlyList<int> plotIds,
        ZoningCovenantRulesDto rules,
        IReadOnlyCollection<int> plotsAlreadyInActiveCovenants)
    {
        ArgumentNullException.ThrowIfNull(plotIds);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(plotsAlreadyInActiveCovenants);

        if (string.IsNullOrWhiteSpace(districtName)
            || districtName.Trim().Length is < MinDistrictNameLength or > MaxDistrictNameLength)
        {
            return CommandResult.Fail(
                "INVALID_DISTRICT_NAME",
                $"District name must be between {MinDistrictNameLength} and {MaxDistrictNameLength} characters.");
        }

        if (!NeighborhoodGrid.IsContiguousDistrict(plotIds))
        {
            return CommandResult.Fail(
                "NON_CONTIGUOUS_DISTRICT",
                $"Zoning district must contain {NeighborhoodGrid.MinDistrictPlots} to {NeighborhoodGrid.MaxDistrictPlots} unique contiguous plots.");
        }

        foreach (var plotId in plotIds)
        {
            if (plotsAlreadyInActiveCovenants.Contains(plotId))
            {
                return CommandResult.Fail(
                    "PLOT_ALREADY_COVENANTED",
                    $"Plot {plotId} already belongs to an active zoning covenant.");
            }
        }

        if (rules.MaxNoiseLevel is < MinNoiseLevel or > MaxNoiseLevel)
        {
            return CommandResult.Fail(
                "INVALID_NOISE_LEVEL",
                $"MaxNoiseLevel must be between {MinNoiseLevel} and {MaxNoiseLevel}.");
        }

        if (double.IsNaN(rules.MinGreenRatio)
            || rules.MinGreenRatio < MinGreenRatioBound
            || rules.MinGreenRatio > MaxGreenRatioBound)
        {
            return CommandResult.Fail(
                "INVALID_GREEN_RATIO",
                $"MinGreenRatio must be between {MinGreenRatioBound:0.0} and {MaxGreenRatioBound:0.0}.");
        }

        if (rules.AllowedAesthetics is { Count: 0 })
        {
            return CommandResult.Fail(
                "EMPTY_ALLOWED_AESTHETICS",
                "AllowedAesthetics must be null (unrestricted) or contain at least one aesthetic tag.");
        }

        return CommandResult.Ok();
    }

    /// <summary>
    /// Evaluates ratification: requires >= 50% occupied plot quorum and >= 60% APPROVE supermajority of votes cast.
    /// Uses exact integer cross-multiplication to avoid floating-point rounding drift.
    /// </summary>
    public static CovenantVoteOutcome EvaluateVote(int occupiedPlots, int approveVotes, int totalVotesCast)
    {
        if (occupiedPlots < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(occupiedPlots), occupiedPlots, "Occupied plots cannot be negative.");
        }

        if (totalVotesCast < 0 || totalVotesCast > occupiedPlots)
        {
            throw new ArgumentOutOfRangeException(nameof(totalVotesCast), totalVotesCast, "Total votes cast must be in [0, occupiedPlots].");
        }

        if (approveVotes < 0 || approveVotes > totalVotesCast)
        {
            throw new ArgumentOutOfRangeException(nameof(approveVotes), approveVotes, "Approve votes must be in [0, totalVotesCast].");
        }

        if (occupiedPlots == 0 || totalVotesCast == 0)
        {
            return new CovenantVoteOutcome(false, false, occupiedPlots, totalVotesCast, approveVotes);
        }

        var quorumMet = totalVotesCast * 2 >= occupiedPlots;
        var supermajorityMet = approveVotes * 5 >= totalVotesCast * 3;
        return new CovenantVoteOutcome(quorumMet, quorumMet && supermajorityMet, occupiedPlots, totalVotesCast, approveVotes);
    }

    /// <summary>
    /// Validates whether a residential blueprint complies with an active zoning covenant.
    /// Existing structures grandfathered under the covenant avoid penalty; new builds/upgrades MUST comply.
    /// </summary>
    public static CommandResult CheckResidentialCompliance(
        ResidentialBlueprint blueprint,
        ZoningCovenantDto covenant,
        Guid? plotGrandfatheredCovenantId,
        bool isExistingStructureEvaluation = false)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        ArgumentNullException.ThrowIfNull(covenant);

        if (isExistingStructureEvaluation && plotGrandfatheredCovenantId == covenant.CovenantId)
        {
            return CommandResult.Ok("Grandfathered structure.");
        }

        var rules = covenant.Rules;
        if (rules.AllowedAesthetics is { Count: > 0 } && !rules.AllowedAesthetics.Contains(blueprint.Aesthetic))
        {
            return CommandResult.Fail(
                "COVENANT_AESTHETIC_VIOLATION",
                $"Aesthetic {blueprint.Aesthetic} is not permitted by covenant '{covenant.DistrictName}'.");
        }

        if (blueprint.NoiseLevel > rules.MaxNoiseLevel)
        {
            return CommandResult.Fail(
                "COVENANT_NOISE_VIOLATION",
                $"Blueprint noise {blueprint.NoiseLevel} exceeds covenant '{covenant.DistrictName}' cap of {rules.MaxNoiseLevel}.");
        }

        if (blueprint.GreenRatio + 1e-9 < rules.MinGreenRatio)
        {
            return CommandResult.Fail(
                "COVENANT_GREEN_VIOLATION",
                $"Blueprint green ratio {blueprint.GreenRatio:0.00} is below covenant '{covenant.DistrictName}' minimum {rules.MinGreenRatio:0.00}.");
        }

        return CommandResult.Ok();
    }

    /// <summary>
    /// Checks whether a road upgrade conflicts with bordering active zoning covenants
    /// (specifically ROAD_T2_NIGHT_PROMENADE against night_promenade_allowed and max_noise_level &lt; 5).
    /// </summary>
    public static CommandResult CheckRoadUpgradeCompliance(
        RoadBlueprint roadBlueprint,
        IReadOnlyList<ZoningCovenantDto> borderingCovenants)
    {
        ArgumentNullException.ThrowIfNull(roadBlueprint);
        ArgumentNullException.ThrowIfNull(borderingCovenants);

        if (!roadBlueprint.RequiresNoiseCovenantCheck)
        {
            return CommandResult.Ok();
        }

        foreach (var covenant in borderingCovenants)
        {
            if (!covenant.Rules.NightPromenadeAllowed
                || covenant.Rules.MaxNoiseLevel < BlueprintCatalog.NightPromenadeMinAllowedNoiseCap)
            {
                return CommandResult.Fail(
                    "COVENANT_NIGHT_PROMENADE_CONFLICT",
                    $"Road '{roadBlueprint.Id}' conflicts with noise/promenade rules of covenant '{covenant.DistrictName}'.");
            }
        }

        return CommandResult.Ok();
    }
}
