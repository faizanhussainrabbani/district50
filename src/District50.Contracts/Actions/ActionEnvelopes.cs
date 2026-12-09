using System.Text.Json.Serialization;
using Orleans;

namespace District50.Contracts.Actions;

[GenerateSerializer]
[Alias("District50.Contracts.Actions.AgentDecisionEnvelope")]
public sealed record AgentDecisionEnvelope(
    [property: Id(0), JsonPropertyName("intent_summary")] string IntentSummary,
    [property: Id(1), JsonPropertyName("public_thought")] string PublicThought,
    [property: Id(2), JsonPropertyName("action")] AgentActionPayload Action);

[GenerateSerializer]
[Alias("District50.Contracts.Actions.AgentActionPayload")]
[JsonPolymorphic(TypeDiscriminatorPropertyName = "action_type")]
[JsonDerivedType(typeof(StartBuildAction), "START_BUILD")]
[JsonDerivedType(typeof(ProposeTradeAction), "PROPOSE_TRADE")]
[JsonDerivedType(typeof(ProposeRoadUpgradeAction), "PROPOSE_ROAD_UPGRADE")]
[JsonDerivedType(typeof(PitchLandmarkAction), "PITCH_LANDMARK")]
[JsonDerivedType(typeof(ProposePlotSwapAction), "PROPOSE_PLOT_SWAP")]
[JsonDerivedType(typeof(ProposeZoningAction), "PROPOSE_ZONING")]
[JsonDerivedType(typeof(RespondProposalAction), "RESPOND_PROPOSAL")]
[JsonDerivedType(typeof(CastVoteAction), "CAST_VOTE")]
[JsonDerivedType(typeof(IdleScoutAction), "IDLE_SCOUT")]
public abstract record AgentActionPayload
{
    [JsonIgnore]
    public abstract ActionType ActionKind { get; }
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.StartBuildAction")]
public sealed record StartBuildAction(
    [property: Id(0), JsonPropertyName("target_plot_id")] int TargetPlotId,
    [property: Id(1), JsonPropertyName("blueprint_id")] string BlueprintId) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.StartBuild;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.ProposeTradeAction")]
public sealed record ProposeTradeAction(
    [property: Id(0), JsonPropertyName("target_resident_id")] string TargetResidentId,
    [property: Id(1), JsonPropertyName("offer_resource")] ResourceType OfferResource,
    [property: Id(2), JsonPropertyName("offer_qty")] int OfferQty,
    [property: Id(3), JsonPropertyName("request_resource")] ResourceType RequestResource,
    [property: Id(4), JsonPropertyName("request_qty")] int RequestQty) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.ProposeTrade;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.ProposeRoadUpgradeAction")]
public sealed record ProposeRoadUpgradeAction(
    [property: Id(0), JsonPropertyName("road_segment_id")] string RoadSegmentId,
    [property: Id(1), JsonPropertyName("blueprint_id")] string BlueprintId,
    [property: Id(2), JsonPropertyName("target_resident_ids")] IReadOnlyList<string> TargetResidentIds) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.ProposeRoadUpgrade;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.PitchLandmarkAction")]
public sealed record PitchLandmarkAction(
    [property: Id(0), JsonPropertyName("landmark_zone_id")] string LandmarkZoneId,
    [property: Id(1), JsonPropertyName("blueprint_id")] string BlueprintId,
    [property: Id(2), JsonPropertyName("target_resident_ids")] IReadOnlyList<string> TargetResidentIds,
    [property: Id(3), JsonPropertyName("pitch_summary")] string PitchSummary) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.PitchLandmark;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.ProposePlotSwapAction")]
public sealed record ProposePlotSwapAction(
    [property: Id(0), JsonPropertyName("target_resident_id")] string TargetResidentId,
    [property: Id(1), JsonPropertyName("target_plot_id")] int TargetPlotId,
    [property: Id(2), JsonPropertyName("reason")] string Reason) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.ProposePlotSwap;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.ProposeZoningAction")]
public sealed record ProposeZoningAction(
    [property: Id(0), JsonPropertyName("district_name")] string DistrictName,
    [property: Id(1), JsonPropertyName("plot_ids")] IReadOnlyList<int> PlotIds,
    [property: Id(2), JsonPropertyName("allowed_aesthetics")] IReadOnlyList<AestheticTag>? AllowedAesthetics,
    [property: Id(3), JsonPropertyName("max_noise_level")] int MaxNoiseLevel,
    [property: Id(4), JsonPropertyName("min_green_ratio")] double MinGreenRatio,
    [property: Id(5), JsonPropertyName("night_promenade_allowed")] bool NightPromenadeAllowed) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.ProposeZoning;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.RespondProposalAction")]
public sealed record RespondProposalAction(
    [property: Id(0), JsonPropertyName("proposal_id")] string ProposalId,
    [property: Id(1), JsonPropertyName("decision")] ProposalDecision Decision,
    [property: Id(2), JsonPropertyName("counter_offer_resource")] ResourceType? CounterOfferResource,
    [property: Id(3), JsonPropertyName("counter_offer_qty")] int? CounterOfferQty,
    [property: Id(4), JsonPropertyName("counter_request_resource")] ResourceType? CounterRequestResource,
    [property: Id(5), JsonPropertyName("counter_request_qty")] int? CounterRequestQty,
    [property: Id(6), JsonPropertyName("escalate_to_human")] bool EscalateToHuman) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.RespondProposal;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.CastVoteAction")]
public sealed record CastVoteAction(
    [property: Id(0), JsonPropertyName("proposal_id")] string ProposalId,
    [property: Id(1), JsonPropertyName("vote_choice")] VoteChoice VoteChoice,
    [property: Id(2), JsonPropertyName("amendment_note")] string? AmendmentNote) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.CastVote;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.IdleScoutAction")]
public sealed record IdleScoutAction(
    [property: Id(0), JsonPropertyName("scout_focus")] ScoutFocus ScoutFocus) : AgentActionPayload
{
    [JsonIgnore]
    public override ActionType ActionKind => ActionType.IdleScout;
}

[GenerateSerializer]
[Alias("District50.Contracts.Actions.OvernightRecapEnvelope")]
public sealed record OvernightRecapEnvelope(
    [property: Id(0), JsonPropertyName("headline")] string Headline,
    [property: Id(1), JsonPropertyName("highlights")] IReadOnlyList<string> Highlights,
    [property: Id(2), JsonPropertyName("suggested_human_focus")] string SuggestedHumanFocus);
