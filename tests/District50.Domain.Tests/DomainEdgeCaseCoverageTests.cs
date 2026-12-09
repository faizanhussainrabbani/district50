using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Domain.Grid;
using District50.Domain.Rules;
using Xunit;

namespace District50.Domain.Tests;

public sealed class DomainEdgeCaseCoverageTests
{
    [Fact]
    public void Clock_CoversAdvanceTickAndLiveRollover()
    {
        var vclock = new VirtualSimulationClock();
        Assert.Equal(1, vclock.AdvanceTick());

        var epoch = SimulationTimeConstants.DefaultEpochUtc;
        var lclock = new LiveSimulationClock(new FixedTimeProvider(epoch.AddDays(1)), epoch);
        Assert.True(lclock.IsDayRollover);
        Assert.Equal(96, lclock.CurrentTick);
    }

    [Fact]
    public void Grid_CoversAllAdjacencyBranchesTryGetPlotAndNorthGreenbelt()
    {
        Assert.True(NeighborhoodGrid.TryGetPlot(25, out var p25));
        Assert.NotNull(p25);
        Assert.False(NeighborhoodGrid.TryGetPlot(99, out _));

        // Row 2 <-> Row 3 adjacency and Row 3 -> Row 2 reverse check
        var row2Neighbors = NeighborhoodGrid.GetDirectlyAdjacentPlots(25);
        Assert.Contains(35, row2Neighbors);
        var row3Neighbors = NeighborhoodGrid.GetDirectlyAdjacentPlots(35);
        Assert.Contains(25, row3Neighbors);

        // North greenbelt inside x=10..90, y=0..10 (non-landmark tile)
        Assert.Equal(TileKind.Greenbelt, NeighborhoodGrid.GetTileKind(20, 5));
        Assert.Equal("Street 1", NeighborhoodGrid.RoadSegments.First(r => r.RoadSegmentId == "road-s1-b1").StreetLabel);
    }

    [Fact]
    public void BlueprintAndLedger_CoversRemainingGuardsAndOverflowBranches()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BlueprintCatalog.GetProducedResource((CraftSpecialty)99));
        Assert.True(BlueprintCatalog.TryGetRoad("ROAD_T1_COBBLESTONE", out var cobble));
        Assert.Equal(16, cobble!.BuildTicks);
        Assert.Equal(5, cobble.AestheticBonus);
        Assert.Equal(0, cobble.NoiseDelta);
        Assert.Equal(0.0, cobble.GreenDelta);

        Assert.True(BlueprintCatalog.TryGetLandmark("LM_CORNER_CAFE", out var cafe));
        Assert.Equal(48, cafe!.BuildTicks);
        Assert.Equal(4, cafe.NoiseLevel);
        Assert.Equal(0.3, cafe.GreenRatio);
        Assert.True(BlueprintCatalog.TryGetResidential("RES_T1_TIMBER_CABIN", out var cabin));
        Assert.Equal(16, cabin!.BuildTicks);

        var ledger = ResourceLedger.CreateWithWelcomeKit(CraftSpecialty.Timbercraft);
        Assert.True(ledger.HasSufficientAvailable(new Dictionary<ResourceType, int> { [ResourceType.Timber] = 12 }));
        Assert.False(ledger.HasSufficientAvailable(new Dictionary<ResourceType, int> { [ResourceType.Timber] = 13 }));
        Assert.False(ledger.HasSufficientAvailable(new Dictionary<ResourceType, int> { [ResourceType.Timber] = -1 }));

        Assert.True(ledger.CanReceiveWithoutOverflow([new ResourceAmount(ResourceType.Timber, 88)]));
        Assert.False(ledger.CanReceiveWithoutOverflow([new ResourceAmount(ResourceType.Timber, 89)]));
        Assert.Empty(ledger.ActiveEscrowProposalIds);
        Assert.False(ledger.HasEscrowFor(Guid.NewGuid()));

        // TrySpendAvailable failures
        Assert.False(ledger.TrySpendAvailable(new Dictionary<ResourceType, int> { [ResourceType.Timber] = -1 }).Succeeded);
        Assert.False(ledger.TrySpendAvailable(new Dictionary<ResourceType, int> { [ResourceType.Timber] = 99 }).Succeeded);

        // CommitEscrow failures
        var unknownId = Guid.NewGuid();
        Assert.False(ledger.CommitEscrow(unknownId).Succeeded);

        var pId = Guid.NewGuid();
        Assert.True(ledger.ReserveForProposal(pId, [new ResourceAmount(ResourceType.Timber, 4)]).Succeeded);
        Assert.True(ledger.HasEscrowFor(pId));
        Assert.False(ledger.CommitEscrow(pId, [new ResourceAmount(ResourceType.Stone, 0)]).Succeeded);
        Assert.True(ledger.CommitEscrow(pId, [new ResourceAmount(ResourceType.Stone, 200)]).Succeeded); // clamps at 100
        Assert.Equal(100, ledger.GetAvailable(ResourceType.Stone));
    }

    [Fact]
    public void ScoringAffinityZoningAndInactivity_CoversRemainingEdgeBranches()
    {
        // Odd-length vector (exercises scalar tail loop after SIMD) + zero NormalizeL2
        var oddA = new float[] { 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 2f };
        var oddB = new float[] { 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 2f };
        Assert.Equal(1.0, AffinityCalculator.CosineSimilarity(oddA, oddB), precision: 5);
        Assert.All(AffinityCalculator.NormalizeL2([0f, 0f, 0f]), v => Assert.Equal(0f, v));

        // AestheticScore Tier 0, Tier 1, Tier-1 road, non-compliant noise/green
        var p1 = NeighborhoodGrid.GetPlot(1);
        var vacantPlot = new PlotSnapshotDto("district-01", 1, null, p1.X, p1.Y, 7, 7, null, null, 0, 0.0, 0, null);
        var tier1Road = new Dictionary<string, RoadSegmentDto>
        {
            ["road-s1-b1"] = new("district-01", "road-s1-b1", "ROAD_T1_COBBLESTONE", 1, 1.0, [1, 2, 11, 12])
        };
        Assert.Equal(5, AestheticScoreCalculator.Calculate(vacantPlot, new Dictionary<int, PlotSnapshotDto> { [1] = vacantPlot }, tier1Road, [], null));

        var t1Plot = vacantPlot with { OwnerResidentId = "res-1", BlueprintId = "RES_T1_TIMBER_CABIN", Aesthetic = AestheticTag.MinimalistTimber, Tier = 1, BuildProgress = 1.0 };
        Assert.Equal(30, AestheticScoreCalculator.Calculate(t1Plot, new Dictionary<int, PlotSnapshotDto> { [1] = t1Plot }, tier1Road, [], null));

        // Covenant noise & green violations + EvaluateVote guardrails
        Assert.True(BlueprintCatalog.TryGetResidential("RES_T3_SYNTH_ATELIER", out var synth));
        var quietCov = new ZoningCovenantDto(
            Guid.NewGuid(), "district-01", "Zen Street", [1, 2, 11, 12],
            new ZoningCovenantRulesDto(null, MaxNoiseLevel: 2, MinGreenRatio: 0.1, NightPromenadeAllowed: false),
            DateTimeOffset.UtcNow);
        Assert.Equal("COVENANT_NOISE_VIOLATION", ZoningCovenantValidator.CheckResidentialCompliance(synth!, quietCov, null).ErrorCode);

        var greenCov = quietCov with { Rules = new ZoningCovenantRulesDto(null, MaxNoiseLevel: 10, MinGreenRatio: 0.7, NightPromenadeAllowed: true) };
        Assert.Equal("COVENANT_GREEN_VIOLATION", ZoningCovenantValidator.CheckResidentialCompliance(synth!, greenCov, null).ErrorCode);

        var zeroVote = ZoningCovenantValidator.EvaluateVote(0, 0, 0);
        Assert.False(zeroVote.Ratified);
        Assert.Equal(0, zeroVote.OccupiedPlots);
        Assert.Equal(0, zeroVote.TotalVotesCast);
        Assert.Equal(0, zeroVote.ApproveVotes);
        Assert.Throws<ArgumentOutOfRangeException>(() => ZoningCovenantValidator.EvaluateVote(-1, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZoningCovenantValidator.EvaluateVote(5, 0, 6));
        Assert.Throws<ArgumentOutOfRangeException>(() => ZoningCovenantValidator.EvaluateVote(5, 4, 3));

        // CivicEnergyPolicy & Inactivity unknown enum guards + GuildOwner tier
        Assert.Throws<ArgumentOutOfRangeException>(() => CivicEnergyPolicy.GetActionCost((ActionType)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => InactivityLifecyclePolicy.GetReclamationThresholdDays((SubscriptionTier)99));
        var guildEval = InactivityLifecyclePolicy.Evaluate(ResidentStatus.Active, SubscriptionTier.GuildOwner, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(-1));
        Assert.Equal(30, guildEval.ReclamationThresholdDays);
        Assert.Equal(0, guildEval.InactiveDays);
        Assert.Equal(1, guildEval.PriorityTierOnReturn);
    }

    [Fact]
    public void ActionValidationGate_CoversAllDefensiveRejectionBranches()
    {
        var proposalId = Guid.NewGuid();
        var closedProposalId = Guid.NewGuid();
        var ctx = BuildRichContext(proposalId, closedProposalId);

        // Envelope & actor guards
        Assert.Equal("INVALID_INTENT_SUMMARY", ActionValidationGate.Validate(new AgentDecisionEnvelope("", "ok", new IdleScoutAction(ScoutFocus.Neighbors)), ctx).ErrorCode);
        Assert.Equal("INVALID_PUBLIC_THOUGHT", ActionValidationGate.Validate(new AgentDecisionEnvelope("ok", "", new IdleScoutAction(ScoutFocus.Neighbors)), ctx).ErrorCode);
        Assert.Equal("ACTOR_NOT_ACTIVE", ActionValidationGate.Validate(Env(new IdleScoutAction(ScoutFocus.Neighbors)), ctx with { Actor = ctx.Actor with { Status = ResidentStatus.VacationMode } }).ErrorCode);

        // StartBuild negative branches
        Assert.Equal("INVALID_PLOT_ID", ActionValidationGate.Validate(Env(new StartBuildAction(99, "RES_T1_TIMBER_CABIN")), ctx).ErrorCode);
        Assert.Equal("UNKNOWN_BLUEPRINT", ActionValidationGate.Validate(Env(new StartBuildAction(1, "RES_UNKNOWN")), ctx).ErrorCode);

        var midBuildPlots = new Dictionary<int, PlotSnapshotDto>(ctx.PlotsById)
        {
            [1] = ctx.PlotsById[1] with { BuildProgress = 0.5 }
        };
        Assert.Equal("BUILD_IN_PROGRESS", ActionValidationGate.Validate(Env(new StartBuildAction(1, "RES_T1_TIMBER_CABIN")), ctx with { PlotsById = midBuildPlots }).ErrorCode);

        var poorLedger = ResourceLedger.FromBalances([]);
        Assert.Equal("INSUFFICIENT_RESOURCES", ActionValidationGate.Validate(Env(new StartBuildAction(1, "RES_T1_TIMBER_CABIN")), ctx with { ActorLedger = poorLedger }).ErrorCode);

        // Same-tier aesthetic rebuild succeeds when plot is Tier 1 with different blueprint
        var builtPlots = new Dictionary<int, PlotSnapshotDto>(ctx.PlotsById)
        {
            [1] = ctx.PlotsById[1] with { Tier = 1, BlueprintId = "RES_T1_TIMBER_CABIN", BuildProgress = 1.0 }
        };
        Assert.True(ActionValidationGate.Validate(Env(new StartBuildAction(1, "RES_T1_GARDEN_STUDIO")), ctx with { PlotsById = builtPlots }).IsValid);

        // ProposeTrade negative branches + high-value escalation
        Assert.Equal("INVALID_TARGET_RESIDENT", ActionValidationGate.Validate(Env(new ProposeTradeAction("res-missing", ResourceType.Timber, 2, ResourceType.Stone, 2)), ctx).ErrorCode);
        Assert.Equal("PROPOSAL_LIMIT_REACHED", ActionValidationGate.Validate(Env(new ProposeTradeAction("res-2", ResourceType.Timber, 2, ResourceType.Stone, 2)), ctx with { OutgoingProposalsToday = 3 }).ErrorCode);
        Assert.Equal("IDENTICAL_TRADE_RESOURCES", ActionValidationGate.Validate(Env(new ProposeTradeAction("res-2", ResourceType.Timber, 2, ResourceType.Timber, 2)), ctx).ErrorCode);
        Assert.Equal("INVALID_TRADE_QUANTITY", ActionValidationGate.Validate(Env(new ProposeTradeAction("res-2", ResourceType.Timber, 0, ResourceType.Stone, 2)), ctx).ErrorCode);
        Assert.Equal("INSUFFICIENT_RESOURCES", ActionValidationGate.Validate(Env(new ProposeTradeAction("res-2", ResourceType.Timber, 50, ResourceType.Stone, 2)), ctx).ErrorCode);

        var richLedger = ResourceLedger.FromBalances([new InventoryBalanceDto(ResourceType.Timber, 50, 0)]);
        var highTrade = ActionValidationGate.Validate(Env(new ProposeTradeAction("res-2", ResourceType.Timber, 35, ResourceType.Stone, 10)), ctx with { ActorLedger = richLedger });
        Assert.True(highTrade.IsValid);
        Assert.True(highTrade.RequiresHumanEscalation);

        // ProposeRoadUpgrade negative branches + noise covenant escalation
        Assert.Equal("UNKNOWN_ROAD_SEGMENT", ActionValidationGate.Validate(Env(new ProposeRoadUpgradeAction("road-404", "ROAD_T1_COBBLESTONE", ["res-2"])), ctx).ErrorCode);
        Assert.Equal("PLOT_DOES_NOT_BORDER_ROAD", ActionValidationGate.Validate(Env(new ProposeRoadUpgradeAction("road-s4-b1", "ROAD_T1_COBBLESTONE", ["res-2"])), ctx).ErrorCode);
        Assert.Equal("UNKNOWN_ROAD_BLUEPRINT", ActionValidationGate.Validate(Env(new ProposeRoadUpgradeAction("road-s1-b1", "ROAD_T0_DIRT", ["res-2"])), ctx).ErrorCode);
        Assert.Equal("PROPOSAL_LIMIT_REACHED", ActionValidationGate.Validate(Env(new ProposeRoadUpgradeAction("road-s1-b1", "ROAD_T1_COBBLESTONE", ["res-2"])), ctx with { OutgoingProposalsToday = 3 }).ErrorCode);
        Assert.Equal("INVALID_TARGET_COUNT", ActionValidationGate.Validate(Env(new ProposeRoadUpgradeAction("road-s1-b1", "ROAD_T1_COBBLESTONE", [])), ctx).ErrorCode);
        Assert.Equal("INVALID_TARGET_RESIDENT", ActionValidationGate.Validate(Env(new ProposeRoadUpgradeAction("road-s1-b1", "ROAD_T1_COBBLESTONE", ["res-1"])), ctx).ErrorCode);

        var midRoad = new Dictionary<string, RoadSegmentDto>
        {
            ["road-s1-b1"] = new("district-01", "road-s1-b1", "ROAD_T1_COBBLESTONE", 1, 0.5, [1, 2, 11, 12])
        };
        Assert.Equal("ROAD_UPGRADE_IN_PROGRESS", ActionValidationGate.Validate(Env(new ProposeRoadUpgradeAction("road-s1-b1", "ROAD_T2_GARDEN_WALK", ["res-2"])), ctx with { RoadsBySegmentId = midRoad }).ErrorCode);

        var upgradedRoad = new Dictionary<string, RoadSegmentDto>
        {
            ["road-s1-b1"] = new("district-01", "road-s1-b1", "ROAD_T1_COBBLESTONE", 1, 1.0, [1, 2, 11, 12])
        };
        Assert.Equal("ROAD_TIER_NOT_HIGHER", ActionValidationGate.Validate(Env(new ProposeRoadUpgradeAction("road-s1-b1", "ROAD_T1_COBBLESTONE", ["res-2"])), ctx with { RoadsBySegmentId = upgradedRoad }).ErrorCode);

        // PitchLandmark negative branches
        Assert.Equal("INVALID_PITCH_SUMMARY", ActionValidationGate.Validate(Env(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2", "res-3"], "")), ctx).ErrorCode);
        Assert.Equal("UNKNOWN_LANDMARK_ZONE", ActionValidationGate.Validate(Env(new PitchLandmarkAction("LM-99", "LM_CORNER_CAFE", ["res-2", "res-3"], "Hi")), ctx).ErrorCode);
        Assert.Equal("UNKNOWN_LANDMARK_BLUEPRINT", ActionValidationGate.Validate(Env(new PitchLandmarkAction("LM-1", "LM_FAKE", ["res-2", "res-3"], "Hi")), ctx).ErrorCode);
        Assert.Equal("PROPOSAL_LIMIT_REACHED", ActionValidationGate.Validate(Env(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2", "res-3"], "Hi")), ctx with { OutgoingProposalsToday = 3 }).ErrorCode);
        Assert.Equal("INVALID_CO_OWNER_COUNT", ActionValidationGate.Validate(Env(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2"], "Hi")), ctx).ErrorCode);
        Assert.Equal("INVALID_TARGET_RESIDENT", ActionValidationGate.Validate(Env(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-1", "res-2"], "Hi")), ctx).ErrorCode);
        Assert.Equal("INVALID_TARGET_RESIDENT", ActionValidationGate.Validate(Env(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2", "res-missing"], "Hi")), ctx).ErrorCode);

        var busyLandmarks = new Dictionary<string, LandmarkSnapshotDto>(ctx.LandmarksByZoneId)
        {
            ["LM-1"] = ctx.LandmarksByZoneId["LM-1"] with { Status = LandmarkStatus.Building }
        };
        Assert.Equal("LANDMARK_ZONE_UNAVAILABLE", ActionValidationGate.Validate(Env(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2", "res-3"], "Hi")), ctx with { LandmarksByZoneId = busyLandmarks }).ErrorCode);

        // ProposePlotSwap negative branches
        Assert.Equal("ACTOR_HAS_NO_PLOT", ActionValidationGate.Validate(Env(new ProposePlotSwapAction("res-2", 2, "swap")), ctx with { Actor = ctx.Actor with { OwnedPlotId = null } }).ErrorCode);
        Assert.Equal("SELF_SWAP_FORBIDDEN", ActionValidationGate.Validate(Env(new ProposePlotSwapAction("res-1", 1, "swap")), ctx).ErrorCode);
        Assert.Equal("INVALID_SWAP_REASON", ActionValidationGate.Validate(Env(new ProposePlotSwapAction("res-2", 2, "")), ctx).ErrorCode);
        Assert.Equal("INVALID_TARGET_RESIDENT", ActionValidationGate.Validate(Env(new ProposePlotSwapAction("res-missing", 2, "swap")), ctx).ErrorCode);
        Assert.Equal("PROPOSAL_LIMIT_REACHED", ActionValidationGate.Validate(Env(new ProposePlotSwapAction("res-2", 2, "swap")), ctx with { OutgoingProposalsToday = 3 }).ErrorCode);
        Assert.Equal("TARGET_PLOT_MISMATCH", ActionValidationGate.Validate(Env(new ProposePlotSwapAction("res-2", 25, "swap")), ctx).ErrorCode);

        // ProposeZoning negative branches
        Assert.Equal("ACTOR_PLOT_NOT_IN_DISTRICT", ActionValidationGate.Validate(Env(new ProposeZoningAction("Other Street", [2, 3, 12, 13], null, 5, 0.2, true)), ctx).ErrorCode);
        Assert.Equal("PROPOSAL_LIMIT_REACHED", ActionValidationGate.Validate(Env(new ProposeZoningAction("Maple", [1, 2, 11, 12], null, 5, 0.2, true)), ctx with { OutgoingProposalsToday = 3 }).ErrorCode);
        Assert.Equal("NON_CONTIGUOUS_DISTRICT", ActionValidationGate.Validate(Env(new ProposeZoningAction("Bad", [1, 2, 9, 10], null, 5, 0.2, true)), ctx).ErrorCode);

        // RespondProposal negative branches
        Assert.Equal("PROPOSAL_NOT_FOUND", ActionValidationGate.Validate(Env(new RespondProposalAction("not-a-guid", ProposalDecision.Accept, null, null, null, null, false)), ctx).ErrorCode);
        Assert.Equal("PROPOSAL_NOT_OPEN", ActionValidationGate.Validate(Env(new RespondProposalAction(closedProposalId.ToString("D"), ProposalDecision.Accept, null, null, null, null, false)), ctx).ErrorCode);
        Assert.Equal("INCOMPLETE_TRADE_COUNTER", ActionValidationGate.Validate(Env(new RespondProposalAction(proposalId.ToString("D"), ProposalDecision.Counter, null, null, null, null, false)), ctx).ErrorCode);
        Assert.Equal("INVALID_TRADE_QUANTITY", ActionValidationGate.Validate(Env(new RespondProposalAction(proposalId.ToString("D"), ProposalDecision.Counter, ResourceType.Timber, 0, ResourceType.Stone, 5, false)), ctx).ErrorCode);
        Assert.Equal("INSUFFICIENT_RESOURCES", ActionValidationGate.Validate(Env(new RespondProposalAction(proposalId.ToString("D"), ProposalDecision.Counter, ResourceType.Timber, 50, ResourceType.Stone, 5, false)), ctx).ErrorCode);

        // CastVote negative branches
        Assert.Equal("PROPOSAL_NOT_FOUND", ActionValidationGate.Validate(Env(new CastVoteAction("not-a-guid", VoteChoice.Approve, null)), ctx).ErrorCode);
        Assert.Equal("PROPOSAL_NOT_OPEN", ActionValidationGate.Validate(Env(new CastVoteAction(closedProposalId.ToString("D"), VoteChoice.Approve, null)), ctx).ErrorCode);

        var nonParticipantProposals = new Dictionary<Guid, ProposalSnapshotDto>
        {
            [proposalId] = ctx.ActiveProposalsById[proposalId] with { Participants = [] }
        };
        Assert.Equal("NOT_PENDING_PARTICIPANT", ActionValidationGate.Validate(Env(new RespondProposalAction(proposalId.ToString("D"), ProposalDecision.Accept, null, null, null, null, false)), ctx with { ActiveProposalsById = nonParticipantProposals }).ErrorCode);
        Assert.Equal("NOT_ELIGIBLE_VOTER", ActionValidationGate.Validate(Env(new CastVoteAction(proposalId.ToString("D"), VoteChoice.Approve, null)), ctx with { ActiveProposalsById = nonParticipantProposals }).ErrorCode);

        // Verify validation result properties are exercised
        var sampleRes = ActionValidationResult.Invalid("TEST", "Reason");
        Assert.Equal("Reason", sampleRes.Reason);
    }

    private static AgentDecisionEnvelope Env(AgentActionPayload action) =>
        new("Execute planned action", "Working on our street.", action);

    private static ActionValidationContext BuildRichContext(Guid openProposalId, Guid closedProposalId)
    {
        var ledger = ResourceLedger.CreateWithWelcomeKit(CraftSpecialty.Timbercraft);
        var actor = new ResidentSnapshotDto(
            "res-1", "user-1", "district-01", OwnedPlotId: 1, "Ada",
            CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber,
            CivicEnergy: 10, DirectivesUsedToday: 0,
            ResidentStatus.Active, AgentActivityStatus.Idle, StateVersion: 1,
            DateTimeOffset.UtcNow, ledger.ToBalanceDtos(), []);

        var p1 = NeighborhoodGrid.GetPlot(1);
        var p2 = NeighborhoodGrid.GetPlot(2);
        var p25 = NeighborhoodGrid.GetPlot(25);

        var plots = new Dictionary<int, PlotSnapshotDto>
        {
            [1] = new("district-01", 1, "res-1", p1.X, p1.Y, 7, 7, null, null, 0, 0.0, 0, null),
            [2] = new("district-01", 2, "res-2", p2.X, p2.Y, 7, 7, null, null, 0, 0.0, 0, null),
            [25] = new("district-01", 25, "res-3", p25.X, p25.Y, 7, 7, null, null, 0, 0.0, 0, null)
        };

        var roads = new Dictionary<string, RoadSegmentDto>
        {
            ["road-s1-b1"] = new("district-01", "road-s1-b1", "ROAD_T0_DIRT", 0, 1.0, [1, 2, 11, 12])
        };

        var landmarks = NeighborhoodGrid.LandmarkZones.ToDictionary(
            z => z.ZoneId,
            z => new LandmarkSnapshotDto(
                "district-01", z.ZoneId, z.X, z.Y, null,
                z.UnlockedAtLaunch ? LandmarkStatus.Vacant : LandmarkStatus.Locked,
                0.0, [], null));

        var neighbors = new Dictionary<string, NeighborSummary>
        {
            ["res-2"] = new("res-2", ResidentStatus.Active, CraftSpecialty.Masonry, 2, SocialStage.SparkAndCoProposal, false),
            ["res-3"] = new("res-3", ResidentStatus.Active, CraftSpecialty.AcousticsVenues, 25, SocialStage.SparkAndCoProposal, false)
        };

        var proposals = new Dictionary<Guid, ProposalSnapshotDto>
        {
            [openProposalId] = new(
                openProposalId, "district-01", "res-2", ProposalType.Trade, ProposalStatus.Proposed, "{}", 200,
                DateTimeOffset.UtcNow.AddHours(24),
                [new ProposalParticipantDto("res-1", ProposalResponseStatus.Pending, [], null)]),
            [closedProposalId] = new(
                closedProposalId, "district-01", "res-2", ProposalType.Trade, ProposalStatus.Expired, "{}", 10,
                DateTimeOffset.UtcNow.AddHours(-1),
                [new ProposalParticipantDto("res-1", ProposalResponseStatus.Pending, [], null)])
        };

        return new ActionValidationContext(actor, ledger, 0, plots, roads, landmarks, [], neighbors, proposals);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
