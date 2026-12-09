using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Domain.Grid;

namespace District50.Domain.Rules;

public sealed record NeighborSummary(
    string ResidentId,
    ResidentStatus Status,
    CraftSpecialty Specialty,
    int? OwnedPlotId,
    SocialStage SocialStageWithActor,
    bool HasActiveProposalWithActor);

public sealed record ActionValidationContext(
    ResidentSnapshotDto Actor,
    ResourceLedger ActorLedger,
    int OutgoingProposalsToday,
    IReadOnlyDictionary<int, PlotSnapshotDto> PlotsById,
    IReadOnlyDictionary<string, RoadSegmentDto> RoadsBySegmentId,
    IReadOnlyDictionary<string, LandmarkSnapshotDto> LandmarksByZoneId,
    IReadOnlyList<ZoningCovenantDto> ActiveCovenants,
    IReadOnlyDictionary<string, NeighborSummary> NeighborsById,
    IReadOnlyDictionary<Guid, ProposalSnapshotDto> ActiveProposalsById);

public sealed record ActionValidationResult(
    bool IsValid,
    string? ErrorCode,
    string? Reason,
    int CivicEnergyCost,
    bool RequiresHumanEscalation)
{
    public static ActionValidationResult Valid(int cpCost, bool requiresHumanEscalation = false) =>
        new(true, null, null, cpCost, requiresHumanEscalation);

    public static ActionValidationResult Invalid(string errorCode, string reason) =>
        new(false, errorCode, reason, 0, false);
}

/// <summary>
/// Authoritative deterministic validation gate for all 9 discriminated AI action proposals
/// (FR-03, FR-05, NFR-06, ADR-003).
/// </summary>
public static class ActionValidationGate
{
    public static ActionValidationResult Validate(AgentDecisionEnvelope envelope, ActionValidationContext context)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(envelope.IntentSummary) || envelope.IntentSummary.Length > 140)
        {
            return ActionValidationResult.Invalid("INVALID_INTENT_SUMMARY", "intent_summary must be 1..140 characters.");
        }

        if (string.IsNullOrWhiteSpace(envelope.PublicThought) || envelope.PublicThought.Length > 120)
        {
            return ActionValidationResult.Invalid("INVALID_PUBLIC_THOUGHT", "public_thought must be 1..120 characters.");
        }

        if (context.Actor.Status != ResidentStatus.Active)
        {
            return ActionValidationResult.Invalid("ACTOR_NOT_ACTIVE", $"Resident status is {context.Actor.Status}.");
        }

        var cpCost = CivicEnergyPolicy.GetActionCost(envelope.Action.ActionKind);
        if (!CivicEnergyPolicy.CanAffordAction(context.Actor.CivicEnergy, envelope.Action.ActionKind))
        {
            return ActionValidationResult.Invalid(
                "INSUFFICIENT_CIVIC_ENERGY",
                $"Action {envelope.Action.ActionKind} requires {cpCost} CP, actor has {context.Actor.CivicEnergy} CP.");
        }

        return envelope.Action switch
        {
            StartBuildAction a => ValidateStartBuild(a, context, cpCost),
            ProposeTradeAction a => ValidateProposeTrade(a, context, cpCost),
            ProposeRoadUpgradeAction a => ValidateProposeRoadUpgrade(a, context, cpCost),
            PitchLandmarkAction a => ValidatePitchLandmark(a, context, cpCost),
            ProposePlotSwapAction a => ValidateProposePlotSwap(a, context, cpCost),
            ProposeZoningAction a => ValidateProposeZoning(a, context, cpCost),
            RespondProposalAction a => ValidateRespondProposal(a, context, cpCost),
            CastVoteAction a => ValidateCastVote(a, context, cpCost),
            IdleScoutAction => ActionValidationResult.Valid(cpCost),
            _ => ActionValidationResult.Invalid("UNKNOWN_ACTION", "Unsupported action payload.")
        };
    }

    private static ActionValidationResult ValidateStartBuild(
        StartBuildAction action,
        ActionValidationContext context,
        int cpCost)
    {
        if (!NeighborhoodGrid.IsValidPlotId(action.TargetPlotId))
        {
            return ActionValidationResult.Invalid("INVALID_PLOT_ID", $"Plot {action.TargetPlotId} is out of bounds.");
        }

        if (context.Actor.OwnedPlotId != action.TargetPlotId
            || !context.PlotsById.TryGetValue(action.TargetPlotId, out var plot)
            || !string.Equals(plot.OwnerResidentId, context.Actor.ResidentId, StringComparison.Ordinal))
        {
            return ActionValidationResult.Invalid("PLOT_NOT_OWNED", $"Resident does not own plot {action.TargetPlotId}.");
        }

        if (plot.BuildProgress > 0.0 && plot.BuildProgress < 1.0)
        {
            return ActionValidationResult.Invalid("BUILD_IN_PROGRESS", $"Plot {action.TargetPlotId} already has construction in progress.");
        }

        if (!BlueprintCatalog.TryGetResidential(action.BlueprintId, out var blueprint) || blueprint is null)
        {
            return ActionValidationResult.Invalid("UNKNOWN_BLUEPRINT", $"Unknown residential blueprint '{action.BlueprintId}'.");
        }

        var isNextTier = blueprint.Tier == plot.Tier + 1;
        var isSameTierRebuild = plot.Tier > 0
            && blueprint.Tier == plot.Tier
            && !string.Equals(plot.BlueprintId, blueprint.Id, StringComparison.Ordinal);

        if (!isNextTier && !isSameTierRebuild)
        {
            return ActionValidationResult.Invalid(
                "INVALID_TIER_PROGRESSION",
                $"Plot is Tier {plot.Tier}; blueprint '{blueprint.Id}' (Tier {blueprint.Tier}) is not a valid next upgrade or same-tier rebuild.");
        }

        var covenant = FindCovenantForPlot(context.ActiveCovenants, action.TargetPlotId);
        if (covenant is not null)
        {
            var compliance = ZoningCovenantValidator.CheckResidentialCompliance(
                blueprint,
                covenant,
                plot.GrandfatheredCovenantId,
                isExistingStructureEvaluation: false);

            if (!compliance.Succeeded)
            {
                return ActionValidationResult.Invalid(compliance.ErrorCode!, compliance.Message!);
            }
        }

        var effectiveCosts = BlueprintCatalog.GetEffectiveResidentialCost(blueprint, plot.Tier);
        if (!context.ActorLedger.HasSufficientAvailable(effectiveCosts))
        {
            return ActionValidationResult.Invalid("INSUFFICIENT_RESOURCES", $"Insufficient resources to start '{blueprint.Id}'.");
        }

        return ActionValidationResult.Valid(cpCost);
    }

    private static ActionValidationResult ValidateProposeTrade(
        ProposeTradeAction action,
        ActionValidationContext context,
        int cpCost)
    {
        if (string.Equals(action.TargetResidentId, context.Actor.ResidentId, StringComparison.Ordinal))
        {
            return ActionValidationResult.Invalid("SELF_TRADE_FORBIDDEN", "Resident cannot propose a trade with themselves.");
        }

        if (!context.NeighborsById.TryGetValue(action.TargetResidentId, out var target) || target.Status != ResidentStatus.Active)
        {
            return ActionValidationResult.Invalid("INVALID_TARGET_RESIDENT", $"Target resident '{action.TargetResidentId}' is not active.");
        }

        if (!CivicEnergyPolicy.CanSendOutgoingProposal(context.OutgoingProposalsToday, target.HasActiveProposalWithActor))
        {
            return ActionValidationResult.Invalid("PROPOSAL_LIMIT_REACHED", "Outgoing proposal limit reached or active proposal already exists with target.");
        }

        if (action.OfferResource == action.RequestResource)
        {
            return ActionValidationResult.Invalid("IDENTICAL_TRADE_RESOURCES", "Offer and request resource types must differ.");
        }

        if (action.OfferQty is < 1 or > ShardKeys.MaxInventoryPerResource
            || action.RequestQty is < 1 or > ShardKeys.MaxInventoryPerResource)
        {
            return ActionValidationResult.Invalid("INVALID_TRADE_QUANTITY", "Trade quantities must be between 1 and 100.");
        }

        if (context.ActorLedger.GetAvailable(action.OfferResource) < action.OfferQty)
        {
            return ActionValidationResult.Invalid("INSUFFICIENT_RESOURCES", $"Insufficient available {action.OfferResource} to offer {action.OfferQty}.");
        }

        var requiresHuman = action.OfferQty > CivicEnergyPolicy.HighValueTradeEscalationThreshold
                         || action.RequestQty > CivicEnergyPolicy.HighValueTradeEscalationThreshold;

        return ActionValidationResult.Valid(cpCost, requiresHuman);
    }

    private static ActionValidationResult ValidateProposeRoadUpgrade(
        ProposeRoadUpgradeAction action,
        ActionValidationContext context,
        int cpCost)
    {
        if (!NeighborhoodGrid.TryGetRoadSegment(action.RoadSegmentId, out var segment) || segment is null)
        {
            return ActionValidationResult.Invalid("UNKNOWN_ROAD_SEGMENT", $"Unknown road segment '{action.RoadSegmentId}'.");
        }

        if (!context.Actor.OwnedPlotId.HasValue || !segment.BorderingPlotIds.Contains(context.Actor.OwnedPlotId.Value))
        {
            return ActionValidationResult.Invalid("PLOT_DOES_NOT_BORDER_ROAD", $"Actor's plot does not border '{action.RoadSegmentId}'.");
        }

        if (!BlueprintCatalog.TryGetRoad(action.BlueprintId, out var roadBlueprint) || roadBlueprint is null || roadBlueprint.Tier == 0)
        {
            return ActionValidationResult.Invalid("UNKNOWN_ROAD_BLUEPRINT", $"Invalid road upgrade blueprint '{action.BlueprintId}'.");
        }

        if (context.RoadsBySegmentId.TryGetValue(action.RoadSegmentId, out var existingRoad))
        {
            if (existingRoad.BuildProgress < 1.0)
            {
                return ActionValidationResult.Invalid("ROAD_UPGRADE_IN_PROGRESS", $"Road '{action.RoadSegmentId}' already has an upgrade in progress.");
            }

            if (roadBlueprint.Tier <= existingRoad.Tier)
            {
                return ActionValidationResult.Invalid("ROAD_TIER_NOT_HIGHER", $"Road '{action.RoadSegmentId}' is already Tier {existingRoad.Tier}.");
            }
        }

        if (context.OutgoingProposalsToday >= CivicEnergyPolicy.MaxOutgoingProposalsPerDay)
        {
            return ActionValidationResult.Invalid("PROPOSAL_LIMIT_REACHED", "Daily outgoing proposal limit reached.");
        }

        if (action.TargetResidentIds.Count is < 1 or > 3)
        {
            return ActionValidationResult.Invalid("INVALID_TARGET_COUNT", "Road upgrade requires 1 to 3 bordering neighbor co-funders.");
        }

        var uniqueTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var targetId in action.TargetResidentIds)
        {
            if (string.Equals(targetId, context.Actor.ResidentId, StringComparison.Ordinal) || !uniqueTargets.Add(targetId))
            {
                return ActionValidationResult.Invalid("INVALID_TARGET_RESIDENT", "Road upgrade targets must be distinct non-self residents.");
            }

            if (!context.NeighborsById.TryGetValue(targetId, out var neighbor)
                || neighbor.Status != ResidentStatus.Active
                || !neighbor.OwnedPlotId.HasValue
                || !segment.BorderingPlotIds.Contains(neighbor.OwnedPlotId.Value))
            {
                return ActionValidationResult.Invalid("TARGET_DOES_NOT_BORDER_ROAD", $"Target '{targetId}' does not own an active plot bordering '{action.RoadSegmentId}'.");
            }
        }

        var borderingCovenants = context.ActiveCovenants
            .Where(c => c.PlotIds.Any(p => segment.BorderingPlotIds.Contains(p)))
            .ToArray();

        var covenantCheck = ZoningCovenantValidator.CheckRoadUpgradeCompliance(roadBlueprint, borderingCovenants);
        var requiresHumanEscalation = !covenantCheck.Succeeded; // §6.7: escalates only if conflicting with a noise covenant

        return ActionValidationResult.Valid(cpCost, requiresHumanEscalation);
    }

    private static ActionValidationResult ValidatePitchLandmark(
        PitchLandmarkAction action,
        ActionValidationContext context,
        int cpCost)
    {
        if (string.IsNullOrWhiteSpace(action.PitchSummary) || action.PitchSummary.Length > 180)
        {
            return ActionValidationResult.Invalid("INVALID_PITCH_SUMMARY", "pitch_summary must be 1..180 characters.");
        }

        if (!NeighborhoodGrid.TryGetLandmarkZone(action.LandmarkZoneId, out _))
        {
            return ActionValidationResult.Invalid("UNKNOWN_LANDMARK_ZONE", $"Unknown landmark zone '{action.LandmarkZoneId}'.");
        }

        var completedCount = context.LandmarksByZoneId.Values.Count(l => l.Status == LandmarkStatus.Completed);
        if (!NeighborhoodGrid.IsLandmarkZoneUnlocked(action.LandmarkZoneId, completedCount))
        {
            return ActionValidationResult.Invalid("LANDMARK_ZONE_LOCKED", $"Zone '{action.LandmarkZoneId}' is locked until {NeighborhoodGrid.CompletedLandmarksRequiredToUnlockBonusZones} landmarks complete.");
        }

        if (context.LandmarksByZoneId.TryGetValue(action.LandmarkZoneId, out var landmarkState)
            && landmarkState.Status != LandmarkStatus.Vacant)
        {
            return ActionValidationResult.Invalid("LANDMARK_ZONE_UNAVAILABLE", $"Zone '{action.LandmarkZoneId}' is currently {landmarkState.Status}.");
        }

        if (!BlueprintCatalog.TryGetLandmark(action.BlueprintId, out var blueprint) || blueprint is null)
        {
            return ActionValidationResult.Invalid("UNKNOWN_LANDMARK_BLUEPRINT", $"Unknown landmark blueprint '{action.BlueprintId}'.");
        }

        if (context.OutgoingProposalsToday >= CivicEnergyPolicy.MaxOutgoingProposalsPerDay)
        {
            return ActionValidationResult.Invalid("PROPOSAL_LIMIT_REACHED", "Daily outgoing proposal limit reached.");
        }

        var totalCoOwners = 1 + action.TargetResidentIds.Count;
        if (totalCoOwners < blueprint.MinCoOwners || totalCoOwners > blueprint.MaxCoOwners)
        {
            return ActionValidationResult.Invalid(
                "INVALID_CO_OWNER_COUNT",
                $"Landmark '{blueprint.Id}' requires {blueprint.MinCoOwners} to {blueprint.MaxCoOwners} co-owners, got {totalCoOwners}.");
        }

        var distinctSpecialties = new HashSet<CraftSpecialty> { context.Actor.Specialty };
        var uniqueTargets = new HashSet<string>(StringComparer.Ordinal);

        foreach (var targetId in action.TargetResidentIds)
        {
            if (string.Equals(targetId, context.Actor.ResidentId, StringComparison.Ordinal) || !uniqueTargets.Add(targetId))
            {
                return ActionValidationResult.Invalid("INVALID_TARGET_RESIDENT", "Landmark co-owners must be distinct non-self residents.");
            }

            if (!context.NeighborsById.TryGetValue(targetId, out var neighbor) || neighbor.Status != ResidentStatus.Active)
            {
                return ActionValidationResult.Invalid("INVALID_TARGET_RESIDENT", $"Co-owner target '{targetId}' is not active.");
            }

            if (neighbor.SocialStageWithActor < SocialStage.SparkAndCoProposal)
            {
                return ActionValidationResult.Invalid(
                    "STAGE_1_REQUIRED",
                    $"Resident '{targetId}' has not reached Stage 1 (Spark & Co-Proposal) with actor.");
            }

            distinctSpecialties.Add(neighbor.Specialty);
        }

        if (distinctSpecialties.Count < blueprint.MinDistinctSpecialties)
        {
            return ActionValidationResult.Invalid(
                "INSUFFICIENT_SPECIALTY_DIVERSITY",
                $"Landmark '{blueprint.Id}' requires at least {blueprint.MinDistinctSpecialties} distinct Craft Specialties, got {distinctSpecialties.Count}.");
        }

        return ActionValidationResult.Valid(cpCost, requiresHumanEscalation: true);
    }

    private static ActionValidationResult ValidateProposePlotSwap(
        ProposePlotSwapAction action,
        ActionValidationContext context,
        int cpCost)
    {
        if (!context.Actor.OwnedPlotId.HasValue)
        {
            return ActionValidationResult.Invalid("ACTOR_HAS_NO_PLOT", "Resident must own a plot to propose a plot swap.");
        }

        if (string.Equals(action.TargetResidentId, context.Actor.ResidentId, StringComparison.Ordinal))
        {
            return ActionValidationResult.Invalid("SELF_SWAP_FORBIDDEN", "Cannot swap plots with yourself.");
        }

        if (string.IsNullOrWhiteSpace(action.Reason) || action.Reason.Length > 140)
        {
            return ActionValidationResult.Invalid("INVALID_SWAP_REASON", "Swap reason must be 1..140 characters.");
        }

        if (!context.NeighborsById.TryGetValue(action.TargetResidentId, out var target) || target.Status != ResidentStatus.Active)
        {
            return ActionValidationResult.Invalid("INVALID_TARGET_RESIDENT", $"Target resident '{action.TargetResidentId}' is not active.");
        }

        if (!CivicEnergyPolicy.CanSendOutgoingProposal(context.OutgoingProposalsToday, target.HasActiveProposalWithActor))
        {
            return ActionValidationResult.Invalid("PROPOSAL_LIMIT_REACHED", "Outgoing proposal limit reached or active proposal already exists with target.");
        }

        if (!NeighborhoodGrid.IsValidPlotId(action.TargetPlotId)
            || target.OwnedPlotId != action.TargetPlotId
            || !context.PlotsById.TryGetValue(action.TargetPlotId, out var targetPlot)
            || !string.Equals(targetPlot.OwnerResidentId, action.TargetResidentId, StringComparison.Ordinal))
        {
            return ActionValidationResult.Invalid("TARGET_PLOT_MISMATCH", $"Target resident '{action.TargetResidentId}' does not own plot {action.TargetPlotId}.");
        }

        return ActionValidationResult.Valid(cpCost, requiresHumanEscalation: true);
    }

    private static ActionValidationResult ValidateProposeZoning(
        ProposeZoningAction action,
        ActionValidationContext context,
        int cpCost)
    {
        if (!context.Actor.OwnedPlotId.HasValue || !action.PlotIds.Contains(context.Actor.OwnedPlotId.Value))
        {
            return ActionValidationResult.Invalid("ACTOR_PLOT_NOT_IN_DISTRICT", "Initiator's own plot must be included in proposed zoning district.");
        }

        if (context.OutgoingProposalsToday >= CivicEnergyPolicy.MaxOutgoingProposalsPerDay)
        {
            return ActionValidationResult.Invalid("PROPOSAL_LIMIT_REACHED", "Daily outgoing proposal limit reached.");
        }

        var covenantedPlots = context.ActiveCovenants.SelectMany(c => c.PlotIds).ToHashSet();
        var rules = new ZoningCovenantRulesDto(
            action.AllowedAesthetics,
            action.MaxNoiseLevel,
            action.MinGreenRatio,
            action.NightPromenadeAllowed);

        var check = ZoningCovenantValidator.ValidateProposal(action.DistrictName, action.PlotIds, rules, covenantedPlots);
        if (!check.Succeeded)
        {
            return ActionValidationResult.Invalid(check.ErrorCode!, check.Message!);
        }

        return ActionValidationResult.Valid(cpCost, requiresHumanEscalation: true);
    }

    private static ActionValidationResult ValidateRespondProposal(
        RespondProposalAction action,
        ActionValidationContext context,
        int cpCost)
    {
        if (!Guid.TryParse(action.ProposalId, out var proposalId)
            || !context.ActiveProposalsById.TryGetValue(proposalId, out var proposal))
        {
            return ActionValidationResult.Invalid("PROPOSAL_NOT_FOUND", $"Active proposal '{action.ProposalId}' not found.");
        }

        if (proposal.Status is not (ProposalStatus.Proposed or ProposalStatus.Countered))
        {
            return ActionValidationResult.Invalid("PROPOSAL_NOT_OPEN", $"Proposal status is {proposal.Status}.");
        }

        var participant = proposal.Participants.FirstOrDefault(
            p => string.Equals(p.ResidentId, context.Actor.ResidentId, StringComparison.Ordinal));

        if (participant is null || participant.ResponseStatus != ProposalResponseStatus.Pending)
        {
            return ActionValidationResult.Invalid("NOT_PENDING_PARTICIPANT", "Actor is not a pending participant on this proposal.");
        }

        if (action.Decision == ProposalDecision.Counter)
        {
            if (proposal.Type == ProposalType.Trade)
            {
                if (!action.CounterOfferResource.HasValue
                    || !action.CounterOfferQty.HasValue
                    || !action.CounterRequestResource.HasValue
                    || !action.CounterRequestQty.HasValue)
                {
                    return ActionValidationResult.Invalid("INCOMPLETE_TRADE_COUNTER", "Trade counter-offer requires counter offer & request resource and quantity.");
                }

                if (action.CounterOfferResource == action.CounterRequestResource)
                {
                    return ActionValidationResult.Invalid("IDENTICAL_TRADE_RESOURCES", "Counter offer and request resource types must differ.");
                }

                if (action.CounterOfferQty is < 1 or > ShardKeys.MaxInventoryPerResource
                    || action.CounterRequestQty is < 1 or > ShardKeys.MaxInventoryPerResource)
                {
                    return ActionValidationResult.Invalid("INVALID_TRADE_QUANTITY", "Counter quantities must be between 1 and 100.");
                }

                if (context.ActorLedger.GetAvailable(action.CounterOfferResource.Value) < action.CounterOfferQty.Value)
                {
                    return ActionValidationResult.Invalid("INSUFFICIENT_RESOURCES", "Insufficient resources for counter-offer.");
                }
            }
        }

        return ActionValidationResult.Valid(cpCost, action.EscalateToHuman);
    }

    private static ActionValidationResult ValidateCastVote(
        CastVoteAction action,
        ActionValidationContext context,
        int cpCost)
    {
        if (!Guid.TryParse(action.ProposalId, out var proposalId)
            || !context.ActiveProposalsById.TryGetValue(proposalId, out var proposal))
        {
            return ActionValidationResult.Invalid("PROPOSAL_NOT_FOUND", $"Active proposal '{action.ProposalId}' not found.");
        }

        if (proposal.Status is not (ProposalStatus.Proposed or ProposalStatus.Countered))
        {
            return ActionValidationResult.Invalid("PROPOSAL_NOT_OPEN", $"Proposal status is {proposal.Status}.");
        }

        var participant = proposal.Participants.FirstOrDefault(
            p => string.Equals(p.ResidentId, context.Actor.ResidentId, StringComparison.Ordinal));

        if (participant is null || participant.ResponseStatus != ProposalResponseStatus.Pending)
        {
            return ActionValidationResult.Invalid("NOT_ELIGIBLE_VOTER", "Actor is not an eligible pending voter on this proposal.");
        }

        if (action.VoteChoice == VoteChoice.CounterAmend && string.IsNullOrWhiteSpace(action.AmendmentNote))
        {
            return ActionValidationResult.Invalid("AMENDMENT_NOTE_REQUIRED", "COUNTER_AMEND vote requires a non-empty amendment_note.");
        }

        return ActionValidationResult.Valid(cpCost);
    }

    private static ZoningCovenantDto? FindCovenantForPlot(IReadOnlyList<ZoningCovenantDto> covenants, int plotId)
    {
        foreach (var covenant in covenants)
        {
            if (covenant.PlotIds.Contains(plotId))
            {
                return covenant;
            }
        }

        return null;
    }
}
