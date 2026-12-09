using District50.Contracts;

namespace District50.Domain.Rules;

public enum InactivityAction
{
    None,
    SendWarningDay10,
    TransitionToVacationModeDay14,
    SendFinalWarningDay19,
    ArchiveAndReclaim
}

public sealed record InactivityEvaluation(
    InactivityAction Action,
    int InactiveDays,
    int ReclamationThresholdDays,
    int PriorityTierOnReturn);

/// <summary>
/// Deterministic inactivity lifecycle &amp; plot reclamation policy (FR-11, docs/06-GAME-RULES-AND-ECONOMY.md §6.7).
/// Standard seats reclaim at Day 21; Paid Citizen/Guild Subscribers receive a Day-30 grace period + priority re-seating.
/// </summary>
public static class InactivityLifecyclePolicy
{
    public const int Warning1DayThreshold = 10;
    public const int VacationModeDayThreshold = 14;
    public const int FinalWarningDayThreshold = 19;
    public const int StandardReclamationDayThreshold = 21;
    public const int SubscriberReclamationDayThreshold = 30;
    public const int StandardWaitlistPriority = 0;
    public const int ReturningSubscriberWaitlistPriority = 1;

    public static int GetReclamationThresholdDays(SubscriptionTier tier) => tier switch
    {
        SubscriptionTier.Free => StandardReclamationDayThreshold,
        SubscriptionTier.Citizen => SubscriberReclamationDayThreshold,
        SubscriptionTier.GuildOwner => SubscriberReclamationDayThreshold,
        _ => throw new ArgumentOutOfRangeException(nameof(tier), tier, "Unknown subscription tier.")
    };

    public static int GetWaitlistPriorityForReturningUser(SubscriptionTier tier) =>
        tier == SubscriptionTier.Free
            ? StandardWaitlistPriority
            : ReturningSubscriberWaitlistPriority;

    public static InactivityEvaluation Evaluate(
        ResidentStatus currentStatus,
        SubscriptionTier subscriptionTier,
        DateTimeOffset lastHumanCheckinUtc,
        DateTimeOffset currentUtc,
        int highestWarningDaySent = 0)
    {
        var reclamationDays = GetReclamationThresholdDays(subscriptionTier);
        var returnPriority = GetWaitlistPriorityForReturningUser(subscriptionTier);

        if (currentStatus == ResidentStatus.Archived)
        {
            return new InactivityEvaluation(InactivityAction.None, 0, reclamationDays, returnPriority);
        }

        var elapsed = currentUtc - lastHumanCheckinUtc;
        var inactiveDays = elapsed <= TimeSpan.Zero ? 0 : (int)Math.Floor(elapsed.TotalDays);

        if (inactiveDays >= reclamationDays)
        {
            return new InactivityEvaluation(
                InactivityAction.ArchiveAndReclaim,
                inactiveDays,
                reclamationDays,
                returnPriority);
        }

        var finalWarningDay = reclamationDays - 2; // Day 19 for standard (21), Day 28 for subscriber (30)
        if (inactiveDays >= finalWarningDay && highestWarningDaySent < finalWarningDay)
        {
            return new InactivityEvaluation(
                InactivityAction.SendFinalWarningDay19,
                inactiveDays,
                reclamationDays,
                returnPriority);
        }

        if (inactiveDays >= VacationModeDayThreshold && currentStatus == ResidentStatus.Active)
        {
            return new InactivityEvaluation(
                InactivityAction.TransitionToVacationModeDay14,
                inactiveDays,
                reclamationDays,
                returnPriority);
        }

        if (inactiveDays >= Warning1DayThreshold && highestWarningDaySent < Warning1DayThreshold)
        {
            return new InactivityEvaluation(
                InactivityAction.SendWarningDay10,
                inactiveDays,
                reclamationDays,
                returnPriority);
        }

        return new InactivityEvaluation(
            InactivityAction.None,
            inactiveDays,
            reclamationDays,
            returnPriority);
    }
}
