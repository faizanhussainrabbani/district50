using System.Globalization;
using System.Text;
using District50.Contracts;

namespace District50.HeadlessSim.Simulation;

public sealed record SimulationConfig(
    string ShardId = ShardKeys.DefaultShardId,
    int Seed = 42,
    int Days = 7,
    int AgentCount = 50,
    string PlannerMode = "deterministic",
    CohortProfile Profile = CohortProfile.Balanced,
    string InferenceUrl = "http://localhost:8000/v1",
    string ModelId = "google/gemma-4-E2B-it",
    bool InjectSeasonalCivicEvent = true);

public sealed record SocialEdgeReport(
    string ResidentA,
    string ResidentB,
    double AffinityScore,
    int CompletedInteractions,
    SocialStage Stage);

public sealed record BuildTimelineEntry(
    long Tick,
    int PlotId,
    string ResidentId,
    string BlueprintId,
    int Tier,
    AestheticTag Aesthetic);

public sealed record ZoningDisputeLogEntry(
    long Tick,
    string DistrictName,
    IReadOnlyList<int> PlotIds,
    int ApproveVotes,
    int TotalVotes,
    bool QuorumMet,
    bool Ratified,
    string OutcomeNote);

public sealed record LandmarkMilestoneReport(
    string ZoneId,
    string BlueprintId,
    LandmarkStatus Status,
    IReadOnlyList<string> CoOwnerIds,
    IReadOnlyList<CraftSpecialty> DistinctSpecialties,
    int Stage2HumanChatMessages);

public sealed record DailyTelemetryEntry(
    int Day,
    int TotalInferences,
    int MaxInferencesPerResident,
    int ValidationRejections,
    int RatifiedTrades,
    int CompletedBuilds,
    int TimelapseEvents,
    int TimelapseRawBytes,
    int TimelapseGzipBytes);

public sealed record Phase3GateEvaluation(
    bool ZeroDeadlocksAndExceptions,
    bool ExactResourceConservation,
    bool SchemaAndValidationUnderOnePercent,
    bool DailyInferencesWithinCostFirewall,
    bool FastPathP95Under15Ms,
    bool AtLeastTwoCompletedLandmarks,
    bool AtLeastTwoEmergentQuarters,
    bool ProposalExpiryStallUnder60Percent,
    bool TimelapseUnder250Kb)
{
    public bool AllGatesPassed =>
        ZeroDeadlocksAndExceptions
        && ExactResourceConservation
        && SchemaAndValidationUnderOnePercent
        && DailyInferencesWithinCostFirewall
        && FastPathP95Under15Ms
        && AtLeastTwoCompletedLandmarks
        && AtLeastTwoEmergentQuarters
        && ProposalExpiryStallUnder60Percent
        && TimelapseUnder250Kb;
}

public sealed record EmergentSimulationReport(
    SimulationConfig Config,
    long TotalTicks,
    long ElapsedWallMs,
    int SeatedResidents,
    int CompletedTier1Builds,
    int CompletedTier2Builds,
    int CompletedTier3Builds,
    int CompletedPlotSwaps,
    int UpgradedRoads,
    int TotalProposalsInitiated,
    int RatifiedTrades,
    int RejectedProposals,
    int ExpiredProposals,
    double ProposalExpiryStallRate,
    int ZoningProposalsDebated,
    int RatifiedZoningCovenants,
    int CohesiveAestheticQuarters,
    int CompletedLandmarksCount,
    int TotalStage1Sparks,
    int TotalStage2HumanConnections,
    int Stage2HumanChatMessages,
    double AveragePlotAestheticScore,
    long InitialResourceUnits,
    long TotalPassiveProducedUnits,
    long TotalBlueprintSpentUnits,
    long FinalResourceUnits,
    long ResourceConservationDelta,
    int StuckEscrowUnits,
    int TotalInferencesExecuted,
    int PeakDailyInferencesSingleResident,
    int TotalValidationRejections,
    double ValidationRejectionRate,
    double FastPathP50Ms,
    double FastPathP95Ms,
    int Peak24hTimelapseEvents,
    int Peak24hTimelapseRawBytes,
    int Peak24hTimelapseGzipBytes,
    int UnhandledExceptions,
    Phase3GateEvaluation Gates,
    IReadOnlyList<LandmarkMilestoneReport> Landmarks,
    IReadOnlyList<ZoningDisputeLogEntry> ZoningDisputes,
    IReadOnlyList<DailyTelemetryEntry> DailyTelemetry,
    IReadOnlyList<SocialEdgeReport> TopSocialEdges,
    IReadOnlyList<BuildTimelineEntry> BuildTimeline)
{
    public string ToMarkdownReport()
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine(CultureInfo.InvariantCulture, $"# District 50 — Phase 3 Headless Emergent Validation Report (`{Config.ShardId}`)");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Planner:** `{Config.PlannerMode}` | **Cohort Profile:** `{Config.Profile}` | **Seed:** `{Config.Seed}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Horizon:** `{Config.Days}` simulated days (`{TotalTicks}` virtual ticks) across `{SeatedResidents}` residents in **`{ElapsedWallMs} ms`** wall time");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Overall Phase 3 Gate Verdict:** **{(Gates.AllGatesPassed ? "PASSED" : "FAILED")}**");
        sb.AppendLine();

        sb.AppendLine("## Exit Gate Scorecard (`SKILL.md` / `FR-12`)");
        sb.AppendLine();
        sb.AppendLine("| Gate | Target | Observed | Status |");
        sb.AppendLine("|---|---|---|---|");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Deadlocks & Unhandled Exceptions | `0` | `{UnhandledExceptions}` | {Pass(Gates.ZeroDeadlocksAndExceptions)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Resource / Escrow Conservation Delta | `0` (`0` stuck escrows) | `{ResourceConservationDelta}` (`{StuckEscrowUnits}` stuck) | {Pass(Gates.ExactResourceConservation)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Schema / Rule Rejection Rate | `< 1.0%` | `{ValidationRejectionRate:P2}` (`{TotalValidationRejections}/{TotalInferencesExecuted}`) | {Pass(Gates.SchemaAndValidationUnderOnePercent)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Daily Cost Firewall (`NFR-07`) | `<= 14 / resident / day` | `{PeakDailyInferencesSingleResident}` max/resident | {Pass(Gates.DailyInferencesWithinCostFirewall)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| In-Process Fast-Path Latency (`NFR-01`) | `P95 < 15 ms` | `P50 = {FastPathP50Ms:F2} ms`, `P95 = {FastPathP95Ms:F2} ms` | {Pass(Gates.FastPathP95Under15Ms)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Completed Co-Owned Landmarks | `>= 2` | `{CompletedLandmarksCount}` | {Pass(Gates.AtLeastTwoCompletedLandmarks)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Distinct Emergent Quarters / Covenants | `>= 2` | `{RatifiedZoningCovenants}` covenants, `{CohesiveAestheticQuarters}` cohesive quarters | {Pass(Gates.AtLeastTwoEmergentQuarters)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Proposal Expiry Stall Rate | `< 60%` | `{ProposalExpiryStallRate:P1}` (`{ExpiredProposals}/{TotalProposalsInitiated}`) | {Pass(Gates.ProposalExpiryStallUnder60Percent)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Peak 24h Timelapse Payload (`FR-08`) | `< 250 KB` | `{Peak24hTimelapseRawBytes / 1024.0:F1} KB` raw (`{Peak24hTimelapseGzipBytes / 1024.0:F1} KB` gzip) | {Pass(Gates.TimelapseUnder250Kb)} |");
        sb.AppendLine();

        sb.AppendLine("## Emergent Neighborhood Dynamics");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Construction Progression:** `{CompletedTier1Builds}` Tier-1, `{CompletedTier2Builds}` Tier-2, `{CompletedTier3Builds}` Tier-3 builds; `{UpgradedRoads}` shared streets upgraded; average plot aesthetic score **`{AveragePlotAestheticScore:F1} / 100`**.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Economy & Trade:** `{RatifiedTrades}` ratified cross-specialty trades, `{RejectedProposals}` rejected, `{ExpiredProposals}` expired; `{CompletedPlotSwaps}` voluntary aesthetic plot swaps.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Social Funnel:** `{TotalStage1Sparks}` Stage 1 (Spark & Co-Proposal) pairs -> `{TotalStage2HumanConnections}` Stage 2 human co-owners across `{CompletedLandmarksCount}` landmarks (`{Stage2HumanChatMessages}` human-only chat messages).");
        sb.AppendLine();

        sb.AppendLine("## Completed Co-Owned Landmarks");
        sb.AppendLine();
        sb.AppendLine("| Zone | Blueprint | Status | Co-Owners | Distinct Specialties | Stage 2 Chats |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var lm in Landmarks)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| `{lm.ZoneId}` | `{lm.BlueprintId}` | `{lm.Status}` | `{lm.CoOwnerIds.Count}` | `{lm.DistinctSpecialties.Count}` | `{lm.Stage2HumanChatMessages}` |");
        }

        sb.AppendLine();
        sb.AppendLine("## Zoning Covenant Debates & Disputes");
        sb.AppendLine();
        sb.AppendLine("| Tick | District | Plots | Votes (Approve/Total) | Outcome | Notes |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var z in ZoningDisputes)
        {
            var outcome = z.Ratified ? "RATIFIED" : "REJECTED / DISPUTED";
            sb.AppendLine(CultureInfo.InvariantCulture, $"| `{z.Tick}` | {z.DistrictName} | `{z.PlotIds.Count}` | `{z.ApproveVotes}/{z.TotalVotes}` | **{outcome}** | {z.OutcomeNote} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Daily Telemetry Breakdown");
        sb.AppendLine();
        sb.AppendLine("| Day | Total Inferences | Max/Resident | Trades | Builds | 24h Events | Raw Bytes | Gzip Bytes |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var d in DailyTelemetry)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| Day {d.Day} | `{d.TotalInferences}` | `{d.MaxInferencesPerResident}` | `{d.RatifiedTrades}` | `{d.CompletedBuilds}` | `{d.TimelapseEvents}` | `{d.TimelapseRawBytes}` | `{d.TimelapseGzipBytes}` |");
        }

        return sb.ToString();
    }

    private static string Pass(bool ok) => ok ? "PASS" : "FAIL";
}
