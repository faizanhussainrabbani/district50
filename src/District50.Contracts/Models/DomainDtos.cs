using District50.Contracts.Actions;
using Orleans;

namespace District50.Contracts.Models;

[GenerateSerializer]
[Alias("District50.Contracts.Models.CommandResult")]
public sealed record CommandResult(
    [property: Id(0)] bool Succeeded,
    [property: Id(1)] string? ErrorCode = null,
    [property: Id(2)] string? Message = null)
{
    public static CommandResult Ok(string? message = null) => new(true, null, message);
    public static CommandResult Fail(string errorCode, string message) => new(false, errorCode, message);
}

[GenerateSerializer]
[Alias("District50.Contracts.Models.ResourceAmount")]
public sealed record ResourceAmount(
    [property: Id(0)] ResourceType Resource,
    [property: Id(1)] int Quantity);

[GenerateSerializer]
[Alias("District50.Contracts.Models.InventoryBalanceDto")]
public sealed record InventoryBalanceDto(
    [property: Id(0)] ResourceType Resource,
    [property: Id(1)] int AvailableQty,
    [property: Id(2)] int EscrowedQty);

[GenerateSerializer]
[Alias("District50.Contracts.Models.PlotSnapshotDto")]
public sealed record PlotSnapshotDto(
    [property: Id(0)] string ShardId,
    [property: Id(1)] int PlotId,
    [property: Id(2)] string? OwnerResidentId,
    [property: Id(3)] int X,
    [property: Id(4)] int Y,
    [property: Id(5)] int Width,
    [property: Id(6)] int Height,
    [property: Id(7)] string? BlueprintId,
    [property: Id(8)] AestheticTag? Aesthetic,
    [property: Id(9)] int Tier,
    [property: Id(10)] double BuildProgress,
    [property: Id(11)] int AestheticScore,
    [property: Id(12)] Guid? GrandfatheredCovenantId);

[GenerateSerializer]
[Alias("District50.Contracts.Models.RoadSegmentDto")]
public sealed record RoadSegmentDto(
    [property: Id(0)] string ShardId,
    [property: Id(1)] string RoadSegmentId,
    [property: Id(2)] string BlueprintId,
    [property: Id(3)] int Tier,
    [property: Id(4)] double BuildProgress,
    [property: Id(5)] IReadOnlyList<int> BorderingPlotIds);

[GenerateSerializer]
[Alias("District50.Contracts.Models.LandmarkCoOwnerDto")]
public sealed record LandmarkCoOwnerDto(
    [property: Id(0)] string ResidentId,
    [property: Id(1)] string UserId,
    [property: Id(2)] LandmarkRole Role,
    [property: Id(3)] DateTimeOffset RatifiedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.LandmarkSnapshotDto")]
public sealed record LandmarkSnapshotDto(
    [property: Id(0)] string ShardId,
    [property: Id(1)] string LandmarkZoneId,
    [property: Id(2)] int X,
    [property: Id(3)] int Y,
    [property: Id(4)] string? BlueprintId,
    [property: Id(5)] LandmarkStatus Status,
    [property: Id(6)] double BuildProgress,
    [property: Id(7)] IReadOnlyList<LandmarkCoOwnerDto> CoOwners,
    [property: Id(8)] DateTimeOffset? CompletedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.LandmarkChatMessageDto")]
public sealed record LandmarkChatMessageDto(
    [property: Id(0)] Guid MessageId,
    [property: Id(1)] string ShardId,
    [property: Id(2)] string LandmarkZoneId,
    [property: Id(3)] string SenderUserId,
    [property: Id(4)] string Body,
    [property: Id(5)] DateTimeOffset CreatedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.ZoningCovenantRulesDto")]
public sealed record ZoningCovenantRulesDto(
    [property: Id(0)] IReadOnlyList<AestheticTag>? AllowedAesthetics,
    [property: Id(1)] int MaxNoiseLevel,
    [property: Id(2)] double MinGreenRatio,
    [property: Id(3)] bool NightPromenadeAllowed);

[GenerateSerializer]
[Alias("District50.Contracts.Models.ZoningCovenantDto")]
public sealed record ZoningCovenantDto(
    [property: Id(0)] Guid CovenantId,
    [property: Id(1)] string ShardId,
    [property: Id(2)] string DistrictName,
    [property: Id(3)] IReadOnlyList<int> PlotIds,
    [property: Id(4)] ZoningCovenantRulesDto Rules,
    [property: Id(5)] DateTimeOffset RatifiedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.HumanDirectiveDto")]
public sealed record HumanDirectiveDto(
    [property: Id(0)] Guid DirectiveId,
    [property: Id(1)] DirectiveKind Kind,
    [property: Id(2)] string SanitizedText,
    [property: Id(3)] DateTimeOffset CreatedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.HumanEscalationDto")]
public sealed record HumanEscalationDto(
    [property: Id(0)] Guid EscalationId,
    [property: Id(1)] string ShardId,
    [property: Id(2)] string ResidentId,
    [property: Id(3)] Guid? ProposalId,
    [property: Id(4)] EscalationCardType CardType,
    [property: Id(5)] string SummaryJson,
    [property: Id(6)] EscalationStatus Status,
    [property: Id(7)] DateTimeOffset ExpiresAt,
    [property: Id(8)] DateTimeOffset CreatedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.ResidentSnapshotDto")]
public sealed record ResidentSnapshotDto(
    [property: Id(0)] string ResidentId,
    [property: Id(1)] string UserId,
    [property: Id(2)] string ShardId,
    [property: Id(3)] int? OwnedPlotId,
    [property: Id(4)] string DisplayName,
    [property: Id(5)] CraftSpecialty Specialty,
    [property: Id(6)] AestheticTag Aesthetic,
    [property: Id(7)] int CivicEnergy,
    [property: Id(8)] int DirectivesUsedToday,
    [property: Id(9)] ResidentStatus Status,
    [property: Id(10)] AgentActivityStatus ActivityStatus,
    [property: Id(11)] long StateVersion,
    [property: Id(12)] DateTimeOffset LastHumanCheckinAt,
    [property: Id(13)] IReadOnlyList<InventoryBalanceDto> Inventory,
    [property: Id(14)] IReadOnlyList<HumanDirectiveDto> ActiveDirectives);

[GenerateSerializer]
[Alias("District50.Contracts.Models.ProposalParticipantDto")]
public sealed record ProposalParticipantDto(
    [property: Id(0)] string ResidentId,
    [property: Id(1)] ProposalResponseStatus ResponseStatus,
    [property: Id(2)] IReadOnlyList<ResourceAmount> EscrowedResources,
    [property: Id(3)] DateTimeOffset? RespondedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.ProposalContributionDto")]
public sealed record ProposalContributionDto(
    [property: Id(0)] string ResidentId,
    [property: Id(1)] IReadOnlyList<ResourceAmount> Escrow);

[GenerateSerializer]
[Alias("District50.Contracts.Models.ProposalSnapshotDto")]
public sealed record ProposalSnapshotDto(
    [property: Id(0)] Guid ProposalId,
    [property: Id(1)] string ShardId,
    [property: Id(2)] string InitiatorResidentId,
    [property: Id(3)] ProposalType Type,
    [property: Id(4)] ProposalStatus Status,
    [property: Id(5)] string PayloadJson,
    [property: Id(6)] long ExpiresAtTick,
    [property: Id(7)] DateTimeOffset ExpiresAt,
    [property: Id(8)] IReadOnlyList<ProposalParticipantDto> Participants);

[GenerateSerializer]
[Alias("District50.Contracts.Models.MapSnapshotDto")]
public sealed record MapSnapshotDto(
    [property: Id(0)] string ShardId,
    [property: Id(1)] string Name,
    [property: Id(2)] ShardVisibility Visibility,
    [property: Id(3)] long CurrentTick,
    [property: Id(4)] int OccupiedSeats,
    [property: Id(5)] int MaxSeats,
    [property: Id(6)] IReadOnlyList<PlotSnapshotDto> Plots,
    [property: Id(7)] IReadOnlyList<RoadSegmentDto> Roads,
    [property: Id(8)] IReadOnlyList<LandmarkSnapshotDto> Landmarks,
    [property: Id(9)] IReadOnlyList<ZoningCovenantDto> ActiveCovenants,
    [property: Id(10)] DateTimeOffset GeneratedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.WaitlistEntryDto")]
public sealed record WaitlistEntryDto(
    [property: Id(0)] Guid EntryId,
    [property: Id(1)] string UserId,
    [property: Id(2)] int PriorityTier,
    [property: Id(3)] WaitlistStatus Status,
    [property: Id(4)] DateTimeOffset? InvitedAt,
    [property: Id(5)] DateTimeOffset? InviteExpiresAt,
    [property: Id(6)] DateTimeOffset CreatedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.WaitlistAdmissionResult")]
public sealed record WaitlistAdmissionResult(
    [property: Id(0)] bool SeatGranted,
    [property: Id(1)] string? AssignedResidentId,
    [property: Id(2)] int? WaitlistPosition,
    [property: Id(3)] string? Message);

[GenerateSerializer]
[Alias("District50.Contracts.Models.DeliberationRequestDto")]
public sealed record DeliberationRequestDto(
    [property: Id(0)] Guid RequestId,
    [property: Id(1)] string ShardId,
    [property: Id(2)] string ResidentId,
    [property: Id(3)] long ExpectedStateVersion,
    [property: Id(4)] string TriggerReason,
    [property: Id(5)] string DynamicContextPrompt,
    [property: Id(6)] string? ValidationFeedback = null);

[GenerateSerializer]
[Alias("District50.Contracts.Models.DeliberationResultDto")]
public sealed record DeliberationResultDto(
    [property: Id(0)] Guid RequestId,
    [property: Id(1)] bool Succeeded,
    [property: Id(2)] AgentDecisionEnvelope? Decision,
    [property: Id(3)] string? FailureReason = null,
    [property: Id(4)] int LatencyMs = 0);

[GenerateSerializer]
[Alias("District50.Contracts.Models.TimelapseDeltaDto")]
public sealed record TimelapseDeltaDto(
    [property: Id(0)] long EventSeq,
    [property: Id(1)] long TickNumber,
    [property: Id(2)] string EventType,
    [property: Id(3)] string? ActorId,
    [property: Id(4)] string DeltaJson,
    [property: Id(5)] DateTimeOffset CreatedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.TimelapseResponseDto")]
public sealed record TimelapseResponseDto(
    [property: Id(0)] string ShardId,
    [property: Id(1)] long FromTick,
    [property: Id(2)] long ToTick,
    [property: Id(3)] IReadOnlyList<TimelapseDeltaDto> Deltas);

[GenerateSerializer]
[Alias("District50.Contracts.Models.UserNotificationDto")]
public sealed record UserNotificationDto(
    [property: Id(0)] Guid NotificationId,
    [property: Id(1)] string UserId,
    [property: Id(2)] string ShardId,
    [property: Id(3)] NotificationKind Kind,
    [property: Id(4)] string Title,
    [property: Id(5)] string Body,
    [property: Id(6)] bool IsRead,
    [property: Id(7)] DateTimeOffset CreatedAt);

[GenerateSerializer]
[Alias("District50.Contracts.Models.SpecialtyAvailabilityDto")]
public sealed record SpecialtyAvailabilityDto(
    [property: Id(0)] CraftSpecialty Specialty,
    [property: Id(1)] ResourceType ProducedResource,
    [property: Id(2)] int OccupiedSeats,
    [property: Id(3)] int MaxSeats,
    [property: Id(4)] bool IsAvailable,
    [property: Id(5)] bool ShowScarcityBadge);

[GenerateSerializer]
[Alias("District50.Contracts.Models.OnboardingInterviewRequestDto")]
public sealed record OnboardingInterviewRequestDto(
    [property: Id(0)] string UserId,
    [property: Id(1)] string DisplayName,
    [property: Id(2)] CraftSpecialty Specialty,
    [property: Id(3)] AestheticTag Aesthetic,
    [property: Id(4)] int PreferredPlotId,
    [property: Id(5)] string StandingOrder,
    [property: Id(6)] double SocialCadence,
    [property: Id(7)] double ConflictTolerance,
    [property: Id(8)] int MaxNoiseTolerance,
    [property: Id(9)] double MinGreenRatio,
    [property: Id(10)] int PriorityTier = 0);

[GenerateSerializer]
[Alias("District50.Contracts.Models.ChatModerationReportDto")]
public sealed record ChatModerationReportDto(
    [property: Id(0)] Guid ReportId,
    [property: Id(1)] string ShardId,
    [property: Id(2)] string LandmarkZoneId,
    [property: Id(3)] Guid MessageId,
    [property: Id(4)] string ReporterUserId,
    [property: Id(5)] string TargetUserId,
    [property: Id(6)] string Reason,
    [property: Id(7)] DateTimeOffset CreatedAt);
