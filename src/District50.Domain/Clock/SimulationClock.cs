using District50.Contracts;

namespace District50.Domain.Clock;

/// <summary>
/// Deterministic simulation clock abstraction (ADR-001).
/// Never call DateTime.UtcNow directly inside District50.Domain or grain simulation rules.
/// </summary>
public interface ISimulationClock
{
    long CurrentTick { get; }
    DateTimeOffset EpochUtc { get; }
    DateTimeOffset CurrentUtc { get; }
    long CurrentDay { get; }
    bool IsDayRollover { get; }
    bool IsProductionTick { get; }

    DateTimeOffset GetUtcAtTick(long tick);
    long GetProposalExpiryTick(ProposalType proposalType);
    long GetWaitlistInviteExpiryTick();
}

public static class SimulationTimeConstants
{
    public const int TicksPerProductionCycle = 4;        // 1 in-game hour (24 units/day)
    public const int TradeProposalTtlTicks = 96;         // 24 in-game hours
    public const int CivicProposalTtlTicks = 192;        // 48 in-game hours (roads, landmarks, zoning, plot swaps)
    public const int WaitlistInviteTtlTicks = 192;       // 48 in-game hours
    public const int HeadlessEvalSevenDayTicks = 672;    // 7 * 96 ticks

    public static readonly DateTimeOffset DefaultEpochUtc = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static long GetProposalTtlTicks(ProposalType proposalType) => proposalType switch
    {
        ProposalType.Trade => TradeProposalTtlTicks,
        ProposalType.RoadUpgrade => CivicProposalTtlTicks,
        ProposalType.Landmark => CivicProposalTtlTicks,
        ProposalType.Zoning => CivicProposalTtlTicks,
        ProposalType.PlotSwap => CivicProposalTtlTicks,
        _ => throw new ArgumentOutOfRangeException(nameof(proposalType), proposalType, "Unknown proposal type.")
    };
}

/// <summary>
/// Mutable deterministic clock for unit tests and virtual-clock accelerated headless evaluation (FR-12).
/// </summary>
public sealed class VirtualSimulationClock : ISimulationClock
{
    public VirtualSimulationClock(long initialTick = 0, DateTimeOffset? epochUtc = null)
    {
        if (initialTick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialTick), initialTick, "Initial tick cannot be negative.");
        }

        EpochUtc = epochUtc ?? SimulationTimeConstants.DefaultEpochUtc;
        CurrentTick = initialTick;
    }

    public long CurrentTick { get; private set; }
    public DateTimeOffset EpochUtc { get; }
    public DateTimeOffset CurrentUtc => GetUtcAtTick(CurrentTick);
    public long CurrentDay => CurrentTick / ShardKeys.TicksPerDay;
    public bool IsDayRollover => CurrentTick > 0 && CurrentTick % ShardKeys.TicksPerDay == 0;
    public bool IsProductionTick => CurrentTick > 0 && CurrentTick % SimulationTimeConstants.TicksPerProductionCycle == 0;

    public long AdvanceTick() => AdvanceTicks(1);

    public long AdvanceTicks(long deltaTicks)
    {
        if (deltaTicks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaTicks), deltaTicks, "Tick advancement must be positive.");
        }

        CurrentTick = checked(CurrentTick + deltaTicks);
        return CurrentTick;
    }

    public void SetTick(long tick)
    {
        if (tick < CurrentTick)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), tick, $"Tick must not move backward from {CurrentTick}.");
        }

        CurrentTick = tick;
    }

    public DateTimeOffset GetUtcAtTick(long tick)
    {
        if (tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), tick, "Tick cannot be negative.");
        }

        return EpochUtc.AddMinutes(checked(tick * ShardKeys.TickDurationMinutes));
    }

    public long GetProposalExpiryTick(ProposalType proposalType) =>
        checked(CurrentTick + SimulationTimeConstants.GetProposalTtlTicks(proposalType));

    public long GetWaitlistInviteExpiryTick() =>
        checked(CurrentTick + SimulationTimeConstants.WaitlistInviteTtlTicks);
}

/// <summary>
/// Live simulation clock backed by .NET TimeProvider for real-time Orleans Silo operation.
/// </summary>
public sealed class LiveSimulationClock : ISimulationClock
{
    private readonly TimeProvider _timeProvider;

    public LiveSimulationClock(TimeProvider? timeProvider = null, DateTimeOffset? epochUtc = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        EpochUtc = epochUtc ?? SimulationTimeConstants.DefaultEpochUtc;
    }

    public DateTimeOffset EpochUtc { get; }

    public long CurrentTick
    {
        get
        {
            var elapsedMinutes = (_timeProvider.GetUtcNow() - EpochUtc).TotalMinutes;
            return elapsedMinutes <= 0 ? 0 : (long)(elapsedMinutes / ShardKeys.TickDurationMinutes);
        }
    }

    public DateTimeOffset CurrentUtc => GetUtcAtTick(CurrentTick);
    public long CurrentDay => CurrentTick / ShardKeys.TicksPerDay;
    public bool IsDayRollover => CurrentTick > 0 && CurrentTick % ShardKeys.TicksPerDay == 0;
    public bool IsProductionTick => CurrentTick > 0 && CurrentTick % SimulationTimeConstants.TicksPerProductionCycle == 0;

    public DateTimeOffset GetUtcAtTick(long tick)
    {
        if (tick < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tick), tick, "Tick cannot be negative.");
        }

        return EpochUtc.AddMinutes(checked(tick * ShardKeys.TickDurationMinutes));
    }

    public long GetProposalExpiryTick(ProposalType proposalType) =>
        checked(CurrentTick + SimulationTimeConstants.GetProposalTtlTicks(proposalType));

    public long GetWaitlistInviteExpiryTick() =>
        checked(CurrentTick + SimulationTimeConstants.WaitlistInviteTtlTicks);
}
