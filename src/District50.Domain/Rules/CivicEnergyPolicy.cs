using District50.Contracts;

namespace District50.Domain.Rules;

public enum IncomingProposalPreFilterOutcome
{
    InvokeLlm,
    DeferUntilCpRefill,
    AutoRejectDeterministic
}

public sealed record IncomingProposalPreFilterResult(
    IncomingProposalPreFilterOutcome Outcome,
    string? ReasonCode = null);

/// <summary>
/// Deterministic Civic Energy (CP) and Hard Cost Firewall rules (NFR-07, docs/06-GAME-RULES-AND-ECONOMY.md §6.7).
/// Enforces &lt;= 10 action calls + &lt;= 3 human directives + &lt;= 1 overnight recap = &lt;= 14 inferences/resident/day.
/// </summary>
public static class CivicEnergyPolicy
{
    public const int DailyRefillAmount = 10;
    public const int MaxOutgoingProposalsPerDay = 3;
    public const int MaxValidationRetries = 1;
    public const int SecondFailureFallbackCpCost = 1;
    public const int HighValueTradeEscalationThreshold = 30;
    public const int MaxDirectiveLengthChars = 280;

    /// <summary>
    /// Daily 00:00 UTC refill capped at 10 CP with zero rollover hoarding.
    /// </summary>
    public static int RefillDaily(int currentCivicEnergy) =>
        Math.Min(Math.Max(currentCivicEnergy, 0) + DailyRefillAmount, ShardKeys.MaxCivicEnergy);

    public static int GetActionCost(ActionType actionType) => actionType switch
    {
        ActionType.StartBuild => 1,
        ActionType.ProposeTrade => 1,
        ActionType.ProposeRoadUpgrade => 1,
        ActionType.RespondProposal => 1,
        ActionType.CastVote => 1,
        ActionType.IdleScout => 1,
        ActionType.PitchLandmark => 2,
        ActionType.ProposeZoning => 2,
        ActionType.ProposePlotSwap => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(actionType), actionType, "Unknown action type.")
    };

    public static bool CanAffordAction(int currentCivicEnergy, ActionType actionType) =>
        currentCivicEnergy >= GetActionCost(actionType);

    public static int DeductActionCost(int currentCivicEnergy, ActionType actionType)
    {
        var cost = GetActionCost(actionType);
        if (currentCivicEnergy < cost)
        {
            throw new InvalidOperationException($"Insufficient Civic Energy: need {cost}, have {currentCivicEnergy}.");
        }

        return currentCivicEnergy - cost;
    }

    public static bool CanSubmitHumanDirective(int directivesUsedToday) =>
        directivesUsedToday is >= 0 and < ShardKeys.MaxDailyDirectives;

    public static bool CanRunOvernightRecap(int recapsRunToday, ResidentStatus status) =>
        status == ResidentStatus.Active && recapsRunToday is >= 0 and < ShardKeys.MaxDailyRecaps;

    public static bool CanSendOutgoingProposal(int outgoingProposalsToday, bool hasActiveProposalWithTarget) =>
        outgoingProposalsToday is >= 0 and < MaxOutgoingProposalsPerDay && !hasActiveProposalWithTarget;

    /// <summary>
    /// 0-CP deterministic pre-filter protecting target residents from proposal-spam CP griefing (§6.7).
    /// </summary>
    public static IncomingProposalPreFilterResult EvaluateIncomingProposalPreFilter(
        ResidentStatus targetStatus,
        double affinityWithInitiator,
        bool targetHasRequestedResources,
        int targetCurrentCivicEnergy)
    {
        if (targetStatus != ResidentStatus.Active)
        {
            return new IncomingProposalPreFilterResult(
                IncomingProposalPreFilterOutcome.AutoRejectDeterministic,
                "TARGET_NOT_ACTIVE");
        }

        if (affinityWithInitiator <= AffinityCalculator.IncomingProposalMinAffinityThreshold)
        {
            return new IncomingProposalPreFilterResult(
                IncomingProposalPreFilterOutcome.AutoRejectDeterministic,
                "AFFINITY_BELOW_THRESHOLD");
        }

        if (!targetHasRequestedResources)
        {
            return new IncomingProposalPreFilterResult(
                IncomingProposalPreFilterOutcome.AutoRejectDeterministic,
                "TARGET_INSUFFICIENT_RESOURCES");
        }

        if (targetCurrentCivicEnergy < GetActionCost(ActionType.RespondProposal))
        {
            return new IncomingProposalPreFilterResult(
                IncomingProposalPreFilterOutcome.DeferUntilCpRefill,
                "TARGET_ZERO_CP_DEFER");
        }

        return new IncomingProposalPreFilterResult(IncomingProposalPreFilterOutcome.InvokeLlm);
    }
}
