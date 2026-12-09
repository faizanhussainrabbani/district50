using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Domain.Grid;
using District50.Domain.Rules;
using Xunit;

namespace District50.Domain.Tests;

public sealed class CivicEnergyAndValidationGateTests
{
    [Fact]
    public void CivicEnergyPolicy_EnforcesHardCapCostsAndIncomingPreFilter()
    {
        // Zero rollover hoarding
        Assert.Equal(10, CivicEnergyPolicy.RefillDaily(0));
        Assert.Equal(10, CivicEnergyPolicy.RefillDaily(7));
        Assert.Equal(10, CivicEnergyPolicy.RefillDaily(10));

        // 1 CP vs 2 CP action costs
        Assert.Equal(1, CivicEnergyPolicy.GetActionCost(ActionType.StartBuild));
        Assert.Equal(1, CivicEnergyPolicy.GetActionCost(ActionType.ProposeTrade));
        Assert.Equal(1, CivicEnergyPolicy.GetActionCost(ActionType.ProposeRoadUpgrade));
        Assert.Equal(1, CivicEnergyPolicy.GetActionCost(ActionType.RespondProposal));
        Assert.Equal(1, CivicEnergyPolicy.GetActionCost(ActionType.CastVote));
        Assert.Equal(1, CivicEnergyPolicy.GetActionCost(ActionType.IdleScout));
        Assert.Equal(2, CivicEnergyPolicy.GetActionCost(ActionType.PitchLandmark));
        Assert.Equal(2, CivicEnergyPolicy.GetActionCost(ActionType.ProposeZoning));
        Assert.Equal(2, CivicEnergyPolicy.GetActionCost(ActionType.ProposePlotSwap));

        Assert.Equal(8, CivicEnergyPolicy.DeductActionCost(10, ActionType.PitchLandmark));
        Assert.Throws<InvalidOperationException>(() => CivicEnergyPolicy.DeductActionCost(1, ActionType.PitchLandmark));

        // Daily directive & recap ceilings
        Assert.True(CivicEnergyPolicy.CanSubmitHumanDirective(2));
        Assert.False(CivicEnergyPolicy.CanSubmitHumanDirective(3));
        Assert.True(CivicEnergyPolicy.CanRunOvernightRecap(0, ResidentStatus.Active));
        Assert.False(CivicEnergyPolicy.CanRunOvernightRecap(1, ResidentStatus.Active));
        Assert.False(CivicEnergyPolicy.CanRunOvernightRecap(0, ResidentStatus.VacationMode));

        // Outgoing proposal anti-spam cap
        Assert.True(CivicEnergyPolicy.CanSendOutgoingProposal(2, hasActiveProposalWithTarget: false));
        Assert.False(CivicEnergyPolicy.CanSendOutgoingProposal(3, hasActiveProposalWithTarget: false));
        Assert.False(CivicEnergyPolicy.CanSendOutgoingProposal(0, hasActiveProposalWithTarget: true));

        // 0-CP incoming proposal pre-filter
        Assert.Equal(
            IncomingProposalPreFilterOutcome.AutoRejectDeterministic,
            CivicEnergyPolicy.EvaluateIncomingProposalPreFilter(ResidentStatus.VacationMode, 0.8, true, 10).Outcome);
        Assert.Equal(
            IncomingProposalPreFilterOutcome.AutoRejectDeterministic,
            CivicEnergyPolicy.EvaluateIncomingProposalPreFilter(ResidentStatus.Active, -0.35, true, 10).Outcome);
        Assert.Equal(
            IncomingProposalPreFilterOutcome.AutoRejectDeterministic,
            CivicEnergyPolicy.EvaluateIncomingProposalPreFilter(ResidentStatus.Active, 0.5, false, 10).Outcome);
        Assert.Equal(
            IncomingProposalPreFilterOutcome.DeferUntilCpRefill,
            CivicEnergyPolicy.EvaluateIncomingProposalPreFilter(ResidentStatus.Active, 0.5, true, 0).Outcome);
        Assert.Equal(
            IncomingProposalPreFilterOutcome.InvokeLlm,
            CivicEnergyPolicy.EvaluateIncomingProposalPreFilter(ResidentStatus.Active, 0.5, true, 1).Outcome);
    }

    [Fact]
    public void ActionValidationGate_ValidatesStartBuildAndRejectsCovenantOrOwnershipViolations()
    {
        var ctx = BuildBaseContext();

        // Valid Tier-1 build on owned vacant plot 1
        var validBuild = Envelope(new StartBuildAction(1, "RES_T1_TIMBER_CABIN"));
        var res = ActionValidationGate.Validate(validBuild, ctx);
        Assert.True(res.IsValid);
        Assert.Equal(1, res.CivicEnergyCost);

        // Cannot build on neighbor's plot
        var stealBuild = ActionValidationGate.Validate(Envelope(new StartBuildAction(2, "RES_T1_TIMBER_CABIN")), ctx);
        Assert.False(stealBuild.IsValid);
        Assert.Equal("PLOT_NOT_OWNED", stealBuild.ErrorCode);

        // Cannot skip from Tier 0 directly to Tier 2
        var skipTier = ActionValidationGate.Validate(Envelope(new StartBuildAction(1, "RES_T2_COURTYARD_HOUSE")), ctx);
        Assert.False(skipTier.IsValid);
        Assert.Equal("INVALID_TIER_PROGRESSION", skipTier.ErrorCode);

        // Active covenant forbidding MinimalistTimber rejects build deterministically
        var strictCovenant = new ZoningCovenantDto(
            Guid.NewGuid(), "district-01", "Garden Only", [1, 2, 11, 12],
            new ZoningCovenantRulesDto([AestheticTag.GardenCottage], 3, 0.5, false),
            DateTimeOffset.UtcNow);

        var covenantBlocked = ActionValidationGate.Validate(validBuild, ctx with { ActiveCovenants = [strictCovenant] });
        Assert.False(covenantBlocked.IsValid);
        Assert.Equal("COVENANT_AESTHETIC_VIOLATION", covenantBlocked.ErrorCode);
    }

    [Fact]
    public void ActionValidationGate_ValidatesTradeRoadSwapZoningRespondVoteAndScout()
    {
        var proposalId = Guid.NewGuid();
        var ctx = BuildBaseContext(openProposalId: proposalId);

        // 1. Trade: valid (low value -> no human escalation) vs self-trade rejected
        var validTrade = ActionValidationGate.Validate(
            Envelope(new ProposeTradeAction("res-2", ResourceType.Timber, 6, ResourceType.Stone, 6)), ctx);
        Assert.True(validTrade.IsValid);
        Assert.False(validTrade.RequiresHumanEscalation);

        var selfTrade = ActionValidationGate.Validate(
            Envelope(new ProposeTradeAction("res-1", ResourceType.Timber, 6, ResourceType.Stone, 6)), ctx);
        Assert.False(selfTrade.IsValid);
        Assert.Equal("SELF_TRADE_FORBIDDEN", selfTrade.ErrorCode);

        // 2. Road upgrade: valid bordering neighbor; non-bordering rejected
        var validRoad = ActionValidationGate.Validate(
            Envelope(new ProposeRoadUpgradeAction("road-s1-b1", "ROAD_T1_COBBLESTONE", ["res-2"])), ctx);
        Assert.True(validRoad.IsValid);
        Assert.False(validRoad.RequiresHumanEscalation);

        var wrongNeighborRoad = ActionValidationGate.Validate(
            Envelope(new ProposeRoadUpgradeAction("road-s1-b1", "ROAD_T1_COBBLESTONE", ["res-3"])), ctx);
        Assert.False(wrongNeighborRoad.IsValid);
        Assert.Equal("TARGET_DOES_NOT_BORDER_ROAD", wrongNeighborRoad.ErrorCode);

        // 3. Plot swap: valid (2 CP, mandatory human escalation)
        var validSwap = ActionValidationGate.Validate(
            Envelope(new ProposePlotSwapAction("res-2", 2, "Closer to the park.")), ctx);
        Assert.True(validSwap.IsValid);
        Assert.Equal(2, validSwap.CivicEnergyCost);
        Assert.True(validSwap.RequiresHumanEscalation);

        // 4. Zoning covenant: valid contiguous 4-plot district (2 CP, mandatory human escalation)
        var validZoning = ActionValidationGate.Validate(
            Envelope(new ProposeZoningAction("Maple Commons", [1, 2, 11, 12], [AestheticTag.MinimalistTimber, AestheticTag.GardenCottage], 4, 0.4, false)), ctx);
        Assert.True(validZoning.IsValid);
        Assert.Equal(2, validZoning.CivicEnergyCost);
        Assert.True(validZoning.RequiresHumanEscalation);

        // 5. RespondProposal: accept valid; invalid trade counter rejected
        var validRespond = ActionValidationGate.Validate(
            Envelope(new RespondProposalAction(proposalId.ToString("D"), ProposalDecision.Accept, null, null, null, null, false)), ctx);
        Assert.True(validRespond.IsValid);

        var badCounter = ActionValidationGate.Validate(
            Envelope(new RespondProposalAction(proposalId.ToString("D"), ProposalDecision.Counter, ResourceType.Timber, 4, ResourceType.Timber, 4, false)), ctx);
        Assert.False(badCounter.IsValid);
        Assert.Equal("IDENTICAL_TRADE_RESOURCES", badCounter.ErrorCode);

        // 6. CastVote: approve valid; CounterAmend without note rejected
        var validVote = ActionValidationGate.Validate(
            Envelope(new CastVoteAction(proposalId.ToString("D"), VoteChoice.Approve, null)), ctx);
        Assert.True(validVote.IsValid);

        var emptyAmend = ActionValidationGate.Validate(
            Envelope(new CastVoteAction(proposalId.ToString("D"), VoteChoice.CounterAmend, "")), ctx);
        Assert.False(emptyAmend.IsValid);
        Assert.Equal("AMENDMENT_NOTE_REQUIRED", emptyAmend.ErrorCode);

        // 7. IdleScout: valid (1 CP)
        var validScout = ActionValidationGate.Validate(Envelope(new IdleScoutAction(ScoutFocus.Landmarks)), ctx);
        Assert.True(validScout.IsValid);
        Assert.Equal(1, validScout.CivicEnergyCost);
    }

    [Fact]
    public void ActionValidationGate_EnforcesLandmarkStage1SpecialtiesAndBonusZoneLock()
    {
        var ctx = BuildBaseContext();

        // Valid 3-owner, 3-specialty Corner Cafe pitch on LM-1 (2 CP, mandatory human escalation)
        var validPitch = ActionValidationGate.Validate(
            Envelope(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2", "res-3"], "Cozy cafe for everyone!")), ctx);
        Assert.True(validPitch.IsValid);
        Assert.Equal(2, validPitch.CivicEnergyCost);
        Assert.True(validPitch.RequiresHumanEscalation);

        // Bonus zone LM-7 rejected when fewer than 4 landmarks are completed
        var lockedPitch = ActionValidationGate.Validate(
            Envelope(new PitchLandmarkAction("LM-7", "LM_CORNER_CAFE", ["res-2", "res-3"], "North park cafe")), ctx);
        Assert.False(lockedPitch.IsValid);
        Assert.Equal("LANDMARK_ZONE_LOCKED", lockedPitch.ErrorCode);

        // Target without Stage 1 Spark rejected
        var stage0Pitch = ActionValidationGate.Validate(
            Envelope(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2", "res-4"], "Pitching with stranger")), ctx);
        Assert.False(stage0Pitch.IsValid);
        Assert.Equal("STAGE_1_REQUIRED", stage0Pitch.ErrorCode);

        // Insufficient specialty diversity rejected (res-1 Timbercraft + res-2 Masonry + res-5 Timbercraft = only 2 distinct!)
        var lowDiversity = ActionValidationGate.Validate(
            Envelope(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2", "res-5"], "Only 2 specialties")), ctx);
        Assert.False(lowDiversity.IsValid);
        Assert.Equal("INSUFFICIENT_SPECIALTY_DIVERSITY", lowDiversity.ErrorCode);

        // Actor with 1 CP cannot afford 2-CP PitchLandmark
        var lowCpCtx = ctx with { Actor = ctx.Actor with { CivicEnergy = 1 } };
        var noCp = ActionValidationGate.Validate(
            Envelope(new PitchLandmarkAction("LM-1", "LM_CORNER_CAFE", ["res-2", "res-3"], "Not enough CP")), lowCpCtx);
        Assert.False(noCp.IsValid);
        Assert.Equal("INSUFFICIENT_CIVIC_ENERGY", noCp.ErrorCode);
    }

    private static AgentDecisionEnvelope Envelope(AgentActionPayload action) =>
        new("Execute planned civic action", "Working on our neighborhood.", action);

    private static ActionValidationContext BuildBaseContext(Guid? openProposalId = null)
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
            ["res-3"] = new("res-3", ResidentStatus.Active, CraftSpecialty.AcousticsVenues, 25, SocialStage.SparkAndCoProposal, false),
            ["res-4"] = new("res-4", ResidentStatus.Active, CraftSpecialty.Landscaping, 11, SocialStage.Acquaintance, false),
            ["res-5"] = new("res-5", ResidentStatus.Active, CraftSpecialty.Timbercraft, 12, SocialStage.SparkAndCoProposal, false)
        };

        var proposals = new Dictionary<Guid, ProposalSnapshotDto>();
        if (openProposalId.HasValue)
        {
            proposals[openProposalId.Value] = new ProposalSnapshotDto(
                openProposalId.Value,
                "district-01",
                "res-2",
                ProposalType.Trade,
                ProposalStatus.Proposed,
                "{}",
                ExpiresAtTick: 200,
                DateTimeOffset.UtcNow.AddHours(24),
                [new ProposalParticipantDto("res-1", ProposalResponseStatus.Pending, [], null)]);
        }

        return new ActionValidationContext(
            actor, ledger, OutgoingProposalsToday: 0, plots, roads, landmarks, [], neighbors, proposals);
    }
}
