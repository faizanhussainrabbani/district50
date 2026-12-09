using District50.Contracts;
using District50.Domain.Clock;
using Xunit;

namespace District50.Domain.Tests;

public sealed class SimulationClockTests
{
    [Fact]
    public void VirtualClock_TracksTicksDaysRolloversAndProductionCycles()
    {
        var clock = new VirtualSimulationClock();
        Assert.Equal(0, clock.CurrentTick);
        Assert.Equal(0, clock.CurrentDay);
        Assert.False(clock.IsDayRollover);
        Assert.False(clock.IsProductionTick);
        Assert.Equal(SimulationTimeConstants.DefaultEpochUtc, clock.CurrentUtc);

        clock.AdvanceTicks(4);
        Assert.Equal(4, clock.CurrentTick);
        Assert.True(clock.IsProductionTick);
        Assert.False(clock.IsDayRollover);
        Assert.Equal(SimulationTimeConstants.DefaultEpochUtc.AddHours(1), clock.CurrentUtc);

        clock.SetTick(96);
        Assert.Equal(1, clock.CurrentDay);
        Assert.True(clock.IsDayRollover);
        Assert.True(clock.IsProductionTick);
        Assert.Equal(SimulationTimeConstants.DefaultEpochUtc.AddDays(1), clock.CurrentUtc);

        clock.AdvanceTicks(SimulationTimeConstants.HeadlessEvalSevenDayTicks - 96);
        Assert.Equal(672, clock.CurrentTick);
        Assert.Equal(7, clock.CurrentDay);
        Assert.True(clock.IsDayRollover);
    }

    [Fact]
    public void VirtualClock_ComputesProposalAndWaitlistExpiries()
    {
        var clock = new VirtualSimulationClock(initialTick: 10);

        Assert.Equal(106, clock.GetProposalExpiryTick(ProposalType.Trade));
        Assert.Equal(202, clock.GetProposalExpiryTick(ProposalType.RoadUpgrade));
        Assert.Equal(202, clock.GetProposalExpiryTick(ProposalType.Landmark));
        Assert.Equal(202, clock.GetProposalExpiryTick(ProposalType.Zoning));
        Assert.Equal(202, clock.GetProposalExpiryTick(ProposalType.PlotSwap));
        Assert.Equal(202, clock.GetWaitlistInviteExpiryTick());
    }

    [Fact]
    public void VirtualClock_RejectsInvalidArgumentsAndBackwardTime()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VirtualSimulationClock(initialTick: -1));
        var clock = new VirtualSimulationClock(initialTick: 10);

        Assert.Throws<ArgumentOutOfRangeException>(() => clock.AdvanceTicks(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.AdvanceTicks(-5));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.SetTick(9));
        Assert.Throws<ArgumentOutOfRangeException>(() => clock.GetUtcAtTick(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => SimulationTimeConstants.GetProposalTtlTicks((ProposalType)999));
    }

    [Fact]
    public void LiveSimulationClock_UsesInjectedTimeProviderDeterministically()
    {
        var epoch = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(epoch.AddMinutes(45));
        var clock = new LiveSimulationClock(fakeTime, epoch);

        Assert.Equal(3, clock.CurrentTick);
        Assert.Equal(0, clock.CurrentDay);
        Assert.False(clock.IsProductionTick);
        Assert.Equal(epoch.AddMinutes(45), clock.CurrentUtc);

        fakeTime.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(4, clock.CurrentTick);
        Assert.True(clock.IsProductionTick);
        Assert.Equal(100, clock.GetProposalExpiryTick(ProposalType.Trade));
        Assert.Equal(196, clock.GetWaitlistInviteExpiryTick());

        // Time before epoch clamps cleanly to tick 0
        var beforeEpochClock = new LiveSimulationClock(new FakeTimeProvider(epoch.AddMinutes(-30)), epoch);
        Assert.Equal(0, beforeEpochClock.CurrentTick);
        Assert.Throws<ArgumentOutOfRangeException>(() => beforeEpochClock.GetUtcAtTick(-1));
    }

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _now = utcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
