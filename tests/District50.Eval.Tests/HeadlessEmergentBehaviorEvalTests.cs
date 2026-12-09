using District50.Contracts;
using District50.HeadlessSim.Simulation;
using Xunit;
using Xunit.Abstractions;

namespace District50.Eval.Tests;

[Trait("Category", "Phase3Emergent")]
public sealed class HeadlessEmergentBehaviorEvalTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(42)]
    [InlineData(1337)]
    [InlineData(2026)]
    public async Task SevenDay_Balanced50Agent_PassesAllPhase3ExitGates(int seed)
    {
        var config = new SimulationConfig(
            ShardId: $"district-eval-balanced-{seed}",
            Seed: seed,
            Days: 7,
            AgentCount: 50,
            PlannerMode: "deterministic",
            Profile: CohortProfile.Balanced);

        var report = await EmergentSimulationRunner.RunAsync(config);
        output.WriteLine(report.ToMarkdownReport());

        Assert.Equal(50, report.SeatedResidents);
        Assert.Equal(7 * ShardKeys.TicksPerDay, report.TotalTicks);

        // Mandatory Phase 3 Exit Gates (SKILL.md / FR-12)
        Assert.True(report.Gates.ZeroDeadlocksAndExceptions, $"Unhandled exceptions: {report.UnhandledExceptions}");
        Assert.True(report.Gates.ExactResourceConservation, $"Delta={report.ResourceConservationDelta}, Stuck={report.StuckEscrowUnits}");
        Assert.True(report.Gates.SchemaAndValidationUnderOnePercent, $"RejectionRate={report.ValidationRejectionRate:P2}");
        Assert.True(report.Gates.DailyInferencesWithinCostFirewall, $"PeakDailySingleResident={report.PeakDailyInferencesSingleResident}");
        Assert.True(report.Gates.FastPathP95Under15Ms, $"FastPathP95Ms={report.FastPathP95Ms:F2}");
        Assert.True(report.Gates.AtLeastTwoCompletedLandmarks, $"CompletedLandmarks={report.CompletedLandmarksCount}");
        Assert.True(report.Gates.AtLeastTwoEmergentQuarters, $"Covenants={report.RatifiedZoningCovenants}, Quarters={report.CohesiveAestheticQuarters}");
        Assert.True(report.Gates.ProposalExpiryStallUnder60Percent, $"ExpiryRate={report.ProposalExpiryStallRate:P1}");
        Assert.True(report.Gates.TimelapseUnder250Kb, $"Peak24hRawBytes={report.Peak24hTimelapseRawBytes}");
        Assert.True(report.Gates.AllGatesPassed);

        // Rich emergent neighborhood milestones
        Assert.True(report.CompletedTier1Builds >= 15, $"Expected >=15 Tier-1 builds, got {report.CompletedTier1Builds}");
        Assert.True(report.CompletedTier2Builds >= 5, $"Expected >=5 Tier-2 builds, got {report.CompletedTier2Builds}");
        Assert.True(report.UpgradedRoads >= 1, $"Expected >=1 upgraded road, got {report.UpgradedRoads}");
        Assert.True(report.RatifiedTrades >= 40, $"Expected >=40 ratified trades, got {report.RatifiedTrades}");
        Assert.True(report.TotalStage1Sparks >= 10, $"Expected >=10 Stage 1 sparks, got {report.TotalStage1Sparks}");
        Assert.True(report.Stage2HumanChatMessages >= 6, $"Expected >=6 Stage 2 landmark chats, got {report.Stage2HumanChatMessages}");

        // Every completed landmark must satisfy >=3 co-owners and >=3 distinct Craft Specialties
        foreach (var lm in report.Landmarks.Where(l => l.Status == LandmarkStatus.Completed))
        {
            Assert.True(lm.CoOwnerIds.Count >= 3, $"Landmark {lm.ZoneId} has only {lm.CoOwnerIds.Count} co-owners.");
            Assert.True(lm.DistinctSpecialties.Count >= 3, $"Landmark {lm.ZoneId} has only {lm.DistinctSpecialties.Count} distinct specialties.");
            Assert.True(lm.Stage2HumanChatMessages >= 3, $"Landmark {lm.ZoneId} missing Stage-2 human chat.");
        }
    }

    [Fact]
    public async Task SameSeed_ProducesExactDeterministicSimulationOutcome()
    {
        var configA = new SimulationConfig("district-det-a", Seed: 42, Days: 7, AgentCount: 50, Profile: CohortProfile.Balanced);
        var configB = new SimulationConfig("district-det-b", Seed: 42, Days: 7, AgentCount: 50, Profile: CohortProfile.Balanced);

        var runA = await EmergentSimulationRunner.RunAsync(configA);
        var runB = await EmergentSimulationRunner.RunAsync(configB);

        Assert.True(runA.Gates.AllGatesPassed);
        Assert.True(runB.Gates.AllGatesPassed);

        Assert.Equal(runA.CompletedTier1Builds, runB.CompletedTier1Builds);
        Assert.Equal(runA.CompletedTier2Builds, runB.CompletedTier2Builds);
        Assert.Equal(runA.CompletedTier3Builds, runB.CompletedTier3Builds);
        Assert.Equal(runA.CompletedPlotSwaps, runB.CompletedPlotSwaps);
        Assert.Equal(runA.UpgradedRoads, runB.UpgradedRoads);
        Assert.Equal(runA.TotalProposalsInitiated, runB.TotalProposalsInitiated);
        Assert.Equal(runA.RatifiedTrades, runB.RatifiedTrades);
        Assert.Equal(runA.RejectedProposals, runB.RejectedProposals);
        Assert.Equal(runA.ExpiredProposals, runB.ExpiredProposals);
        Assert.Equal(runA.RatifiedZoningCovenants, runB.RatifiedZoningCovenants);
        Assert.Equal(runA.CompletedLandmarksCount, runB.CompletedLandmarksCount);
        Assert.Equal(runA.TotalInferencesExecuted, runB.TotalInferencesExecuted);
        Assert.Equal(runA.FinalResourceUnits, runB.FinalResourceUnits);
        Assert.Equal(0, runA.ResourceConservationDelta);
        Assert.Equal(0, runB.ResourceConservationDelta);
    }

    [Fact]
    public async Task SevenDay_PolarizedConflictCohort_ExhibitsDisputesWithoutDeadlock()
    {
        var config = new SimulationConfig(
            ShardId: "district-eval-polarized",
            Seed: 777,
            Days: 7,
            AgentCount: 50,
            PlannerMode: "deterministic",
            Profile: CohortProfile.PolarizedConflict);

        var report = await EmergentSimulationRunner.RunAsync(config);
        output.WriteLine(report.ToMarkdownReport());

        Assert.True(report.Gates.AllGatesPassed, "Polarized cohort failed one or more Phase 3 gates.");
        Assert.Contains(report.ZoningDisputes, d => !d.Ratified);
        Assert.True(report.RejectedProposals > 0, "Expected non-zero rejected proposals under PolarizedConflict (anti-excessive-politeness check).");
        Assert.True(report.CompletedLandmarksCount >= 2);
        Assert.Equal(0, report.ResourceConservationDelta);
        Assert.Equal(0, report.StuckEscrowUnits);
    }

    [Fact]
    public async Task SevenDay_QuietCozyCohort_PassesAllGatesWithHighCohesion()
    {
        var config = new SimulationConfig(
            ShardId: "district-eval-cozy",
            Seed: 9001,
            Days: 7,
            AgentCount: 50,
            PlannerMode: "deterministic",
            Profile: CohortProfile.QuietCozy);

        var report = await EmergentSimulationRunner.RunAsync(config);
        output.WriteLine(report.ToMarkdownReport());

        Assert.True(report.Gates.AllGatesPassed, "QuietCozy cohort failed one or more Phase 3 gates.");
        Assert.True(report.CohesiveAestheticQuarters >= 2 || report.RatifiedZoningCovenants >= 2);
        Assert.True(report.CompletedLandmarksCount >= 2);
        Assert.Equal(0, report.ResourceConservationDelta);
        Assert.Equal(0, report.StuckEscrowUnits);
    }

    [Fact]
    public async Task MarkdownReport_ContainsAllRequiredScorecardAndTelemetrySections()
    {
        var config = new SimulationConfig("district-md-check", Seed: 42, Days: 7, AgentCount: 50);
        var report = await EmergentSimulationRunner.RunAsync(config);
        var md = report.ToMarkdownReport();

        Assert.Contains("Overall Phase 3 Gate Verdict:** **PASSED**", md, StringComparison.Ordinal);
        Assert.Contains("## Exit Gate Scorecard", md, StringComparison.Ordinal);
        Assert.Contains("## Emergent Neighborhood Dynamics", md, StringComparison.Ordinal);
        Assert.Contains("## Completed Co-Owned Landmarks", md, StringComparison.Ordinal);
        Assert.Contains("## Zoning Covenant Debates & Disputes", md, StringComparison.Ordinal);
        Assert.Contains("## Daily Telemetry Breakdown", md, StringComparison.Ordinal);
        Assert.Contains("| Day 7 |", md, StringComparison.Ordinal);
    }
}
