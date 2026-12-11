using System.Text.Json.Serialization;

namespace District50.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter<CraftSpecialty>))]
public enum CraftSpecialty
{
    [JsonStringEnumMemberName("TIMBERCRAFT")]
    Timbercraft,

    [JsonStringEnumMemberName("MASONRY")]
    Masonry,

    [JsonStringEnumMemberName("LANDSCAPING")]
    Landscaping,

    [JsonStringEnumMemberName("ACOUSTICS_VENUES")]
    AcousticsVenues,

    [JsonStringEnumMemberName("URBAN_LOGISTICS")]
    UrbanLogistics
}

[JsonConverter(typeof(JsonStringEnumConverter<ResourceType>))]
public enum ResourceType
{
    [JsonStringEnumMemberName("TIMBER")]
    Timber,

    [JsonStringEnumMemberName("STONE")]
    Stone,

    [JsonStringEnumMemberName("FLORA")]
    Flora,

    [JsonStringEnumMemberName("ACOUSTICS")]
    Acoustics,

    [JsonStringEnumMemberName("TRANSIT_KIT")]
    TransitKit
}

[JsonConverter(typeof(JsonStringEnumConverter<AestheticTag>))]
public enum AestheticTag
{
    [JsonStringEnumMemberName("MINIMALIST_TIMBER")]
    MinimalistTimber,

    [JsonStringEnumMemberName("GARDEN_COTTAGE")]
    GardenCottage,

    [JsonStringEnumMemberName("NEO_BRUTALIST")]
    NeoBrutalist,

    [JsonStringEnumMemberName("RETRO_NEON")]
    RetroNeon
}

[JsonConverter(typeof(JsonStringEnumConverter<ActionType>))]
public enum ActionType
{
    [JsonStringEnumMemberName("START_BUILD")]
    StartBuild,

    [JsonStringEnumMemberName("PROPOSE_TRADE")]
    ProposeTrade,

    [JsonStringEnumMemberName("PROPOSE_ROAD_UPGRADE")]
    ProposeRoadUpgrade,

    [JsonStringEnumMemberName("PITCH_LANDMARK")]
    PitchLandmark,

    [JsonStringEnumMemberName("PROPOSE_PLOT_SWAP")]
    ProposePlotSwap,

    [JsonStringEnumMemberName("PROPOSE_ZONING")]
    ProposeZoning,

    [JsonStringEnumMemberName("RESPOND_PROPOSAL")]
    RespondProposal,

    [JsonStringEnumMemberName("CAST_VOTE")]
    CastVote,

    [JsonStringEnumMemberName("IDLE_SCOUT")]
    IdleScout
}

[JsonConverter(typeof(JsonStringEnumConverter<ProposalType>))]
public enum ProposalType
{
    [JsonStringEnumMemberName("TRADE")]
    Trade,

    [JsonStringEnumMemberName("ROAD_UPGRADE")]
    RoadUpgrade,

    [JsonStringEnumMemberName("LANDMARK")]
    Landmark,

    [JsonStringEnumMemberName("ZONING")]
    Zoning,

    [JsonStringEnumMemberName("PLOT_SWAP")]
    PlotSwap
}

[JsonConverter(typeof(JsonStringEnumConverter<ProposalStatus>))]
public enum ProposalStatus
{
    [JsonStringEnumMemberName("DRAFT")]
    Draft,

    [JsonStringEnumMemberName("PROPOSED")]
    Proposed,

    [JsonStringEnumMemberName("COUNTERED")]
    Countered,

    [JsonStringEnumMemberName("RATIFIED")]
    Ratified,

    [JsonStringEnumMemberName("REJECTED")]
    Rejected,

    [JsonStringEnumMemberName("EXPIRED")]
    Expired
}

[JsonConverter(typeof(JsonStringEnumConverter<ProposalResponseStatus>))]
public enum ProposalResponseStatus
{
    [JsonStringEnumMemberName("PENDING")]
    Pending,

    [JsonStringEnumMemberName("ACCEPTED")]
    Accepted,

    [JsonStringEnumMemberName("COUNTERED")]
    Countered,

    [JsonStringEnumMemberName("REJECTED")]
    Rejected,

    [JsonStringEnumMemberName("ABSTAINED")]
    Abstained
}

[JsonConverter(typeof(JsonStringEnumConverter<ProposalDecision>))]
public enum ProposalDecision
{
    [JsonStringEnumMemberName("ACCEPT")]
    Accept,

    [JsonStringEnumMemberName("COUNTER")]
    Counter,

    [JsonStringEnumMemberName("REJECT")]
    Reject
}

[JsonConverter(typeof(JsonStringEnumConverter<VoteChoice>))]
public enum VoteChoice
{
    [JsonStringEnumMemberName("APPROVE")]
    Approve,

    [JsonStringEnumMemberName("COUNTER_AMEND")]
    CounterAmend,

    [JsonStringEnumMemberName("VETO")]
    Veto
}

[JsonConverter(typeof(JsonStringEnumConverter<ScoutFocus>))]
public enum ScoutFocus
{
    [JsonStringEnumMemberName("NEIGHBORS")]
    Neighbors,

    [JsonStringEnumMemberName("LANDMARKS")]
    Landmarks,

    [JsonStringEnumMemberName("STREETS")]
    Streets,

    [JsonStringEnumMemberName("RESOURCES")]
    Resources
}

[JsonConverter(typeof(JsonStringEnumConverter<ResidentStatus>))]
public enum ResidentStatus
{
    [JsonStringEnumMemberName("ACTIVE")]
    Active,

    [JsonStringEnumMemberName("VACATION_MODE")]
    VacationMode,

    [JsonStringEnumMemberName("ARCHIVED")]
    Archived
}

[JsonConverter(typeof(JsonStringEnumConverter<AgentActivityStatus>))]
public enum AgentActivityStatus
{
    [JsonStringEnumMemberName("IDLE")]
    Idle,

    [JsonStringEnumMemberName("DELIBERATING")]
    Deliberating,

    [JsonStringEnumMemberName("BUILDING")]
    Building,

    [JsonStringEnumMemberName("VACATION")]
    Vacation
}

[JsonConverter(typeof(JsonStringEnumConverter<LandmarkStatus>))]
public enum LandmarkStatus
{
    [JsonStringEnumMemberName("LOCKED")]
    Locked,

    [JsonStringEnumMemberName("VACANT")]
    Vacant,

    [JsonStringEnumMemberName("BUILDING")]
    Building,

    [JsonStringEnumMemberName("COMPLETED")]
    Completed
}

[JsonConverter(typeof(JsonStringEnumConverter<LandmarkRole>))]
public enum LandmarkRole
{
    [JsonStringEnumMemberName("CO_OWNER")]
    CoOwner,

    [JsonStringEnumMemberName("EMERITUS")]
    Emeritus
}

[JsonConverter(typeof(JsonStringEnumConverter<EscalationCardType>))]
public enum EscalationCardType
{
    [JsonStringEnumMemberName("LANDMARK_RATIFY")]
    LandmarkRatify,

    [JsonStringEnumMemberName("ZONING_VOTE")]
    ZoningVote,

    [JsonStringEnumMemberName("PLOT_SWAP")]
    PlotSwap,

    [JsonStringEnumMemberName("HIGH_VALUE_TRADE")]
    HighValueTrade
}

[JsonConverter(typeof(JsonStringEnumConverter<EscalationStatus>))]
public enum EscalationStatus
{
    [JsonStringEnumMemberName("PENDING")]
    Pending,

    [JsonStringEnumMemberName("APPROVED")]
    Approved,

    [JsonStringEnumMemberName("REJECTED")]
    Rejected,

    [JsonStringEnumMemberName("COUNTERED")]
    Countered,

    [JsonStringEnumMemberName("EXPIRED")]
    Expired
}

[JsonConverter(typeof(JsonStringEnumConverter<SocialStage>))]
public enum SocialStage
{
    [JsonStringEnumMemberName("ACQUAINTANCE")]
    Acquaintance = 0,

    [JsonStringEnumMemberName("SPARK_AND_CO_PROPOSAL")]
    SparkAndCoProposal = 1,

    [JsonStringEnumMemberName("HUMAN_CO_OWNERS")]
    HumanCoOwners = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<SubscriptionTier>))]
public enum SubscriptionTier
{
    [JsonStringEnumMemberName("FREE")]
    Free,

    [JsonStringEnumMemberName("CITIZEN")]
    Citizen,

    [JsonStringEnumMemberName("GUILD_OWNER")]
    GuildOwner
}

[JsonConverter(typeof(JsonStringEnumConverter<WaitlistStatus>))]
public enum WaitlistStatus
{
    [JsonStringEnumMemberName("QUEUED")]
    Queued,

    [JsonStringEnumMemberName("INVITED")]
    Invited,

    [JsonStringEnumMemberName("CLAIMED")]
    Claimed,

    [JsonStringEnumMemberName("EXPIRED")]
    Expired
}

[JsonConverter(typeof(JsonStringEnumConverter<ShardVisibility>))]
public enum ShardVisibility
{
    [JsonStringEnumMemberName("PUBLIC")]
    Public,

    [JsonStringEnumMemberName("PRIVATE_GUILD")]
    PrivateGuild
}

[JsonConverter(typeof(JsonStringEnumConverter<DirectiveKind>))]
public enum DirectiveKind
{
    [JsonStringEnumMemberName("STANDING_ORDER")]
    StandingOrder,

    [JsonStringEnumMemberName("DAILY_STEERING")]
    DailySteering
}

[JsonConverter(typeof(JsonStringEnumConverter<EmbeddingKind>))]
public enum EmbeddingKind
{
    [JsonStringEnumMemberName("DOCUMENT")]
    Document,

    [JsonStringEnumMemberName("QUERY")]
    Query
}

[JsonConverter(typeof(JsonStringEnumConverter<NotificationKind>))]
public enum NotificationKind
{
    [JsonStringEnumMemberName("INACTIVITY_WARNING_DAY_10")]
    InactivityWarningDay10,

    [JsonStringEnumMemberName("VACATION_MODE_DAY_14")]
    VacationModeDay14,

    [JsonStringEnumMemberName("FINAL_WARNING_DAY_19")]
    FinalWarningDay19,

    [JsonStringEnumMemberName("PLOT_RECLAIMED_DAY_21")]
    PlotReclaimedDay21,

    [JsonStringEnumMemberName("WAITLIST_SEAT_INVITE_48H")]
    WaitlistSeatInvite48h,

    [JsonStringEnumMemberName("DECISION_CARD_PENDING")]
    DecisionCardPending,

    [JsonStringEnumMemberName("LANDMARK_RATIFIED")]
    LandmarkRatified,

    [JsonStringEnumMemberName("LANDMARK_COMPLETED")]
    LandmarkCompleted,

    [JsonStringEnumMemberName("CHAT_MESSAGE")]
    ChatMessage
}

[JsonConverter(typeof(JsonStringEnumConverter<ShardTempoPreset>))]
public enum ShardTempoPreset
{
    [JsonStringEnumMemberName("LIVE_24_MIN_DAY")]
    Live24MinDay,

    [JsonStringEnumMemberName("COZY_24_HOUR_DAY")]
    Cozy24HourDay
}
