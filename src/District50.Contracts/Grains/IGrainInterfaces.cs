using District50.Contracts.Actions;
using District50.Contracts.Models;
using Orleans;
using Orleans.Concurrency;

namespace District50.Contracts.Grains;

/// <summary>
/// Shard-level authority (Key: shardId, e.g. "district-01").
/// Owns 100x100 grid occupancy, road tiers, covenants, 50-seat roster, shard-level profile vectors,
/// single virtual-clock tick driver, and cached spectator snapshots.
/// </summary>
[Alias("District50.Contracts.Grains.INeighborhoodGrain")]
public interface INeighborhoodGrain : IGrainWithStringKey
{
    [ReadOnly, AlwaysInterleave]
    [Alias("GetMapSnapshotAsync")]
    Task<MapSnapshotDto> GetMapSnapshotAsync();

    [ReadOnly, AlwaysInterleave]
    [Alias("GetSpecialtyCountsAsync")]
    Task<IReadOnlyDictionary<CraftSpecialty, int>> GetSpecialtyCountsAsync();

    [ReadOnly, AlwaysInterleave]
    [Alias("GetTimelapseAsync")]
    Task<TimelapseResponseDto> GetTimelapseAsync(long fromTick, long toTick);

    [ReadOnly, AlwaysInterleave]
    [Alias("GetActiveProposalsAsync")]
    Task<IReadOnlyList<ProposalSnapshotDto>> GetActiveProposalsAsync();

    [Alias("SyncFromStorageAsync")]
    Task<MapSnapshotDto> SyncFromStorageAsync();

    [Alias("RegisterResidentSeatAsync")]
    Task<CommandResult> RegisterResidentSeatAsync(string residentId, string userId, CraftSpecialty specialty, int plotId);

    [Alias("ReleaseResidentSeatAsync")]
    Task<CommandResult> ReleaseResidentSeatAsync(string residentId, int plotId);

    [Alias("AdvanceTickAsync")]
    Task AdvanceTickAsync(long tickNumber);

    [Alias("ApplyZoningCovenantAsync")]
    Task<CommandResult> ApplyZoningCovenantAsync(ZoningCovenantDto covenant);

    [Alias("UpgradeRoadSegmentAsync")]
    Task<CommandResult> UpgradeRoadSegmentAsync(string roadSegmentId, string blueprintId);
}

/// <summary>
/// Authoritative residential plot actor (Key: "{shardId}:{plotNumber}", e.g. "district-01:14").
/// Serializes all ownership, construction, swap, and reclamation mutations.
/// </summary>
[Alias("District50.Contracts.Grains.IPlotGrain")]
public interface IPlotGrain : IGrainWithStringKey
{
    [ReadOnly, AlwaysInterleave]
    [Alias("GetSnapshotAsync")]
    Task<PlotSnapshotDto> GetSnapshotAsync();

    [Alias("ClaimAsync")]
    Task<CommandResult> ClaimAsync(string residentId);

    [Alias("StartBuildAsync")]
    Task<CommandResult> StartBuildAsync(string residentId, string blueprintId, AestheticTag aesthetic, int targetTier);

    [Alias("AdvanceBuildTickAsync")]
    Task<bool> AdvanceBuildTickAsync(double progressDelta, long currentTick);

    [Alias("TransferOwnershipAsync")]
    Task<CommandResult> TransferOwnershipAsync(string expectedCurrentOwnerId, string newOwnerResidentId);

    [Alias("ReclaimToVacantAsync")]
    Task<CommandResult> ReclaimToVacantAsync(string expectedOwnerResidentId);

    [Alias("UpdateAestheticScoreAsync")]
    Task UpdateAestheticScoreAsync(int aestheticScore, Guid? grandfatheredCovenantId);
}

/// <summary>
/// Communal landmark zone actor (Key: "{shardId}:{landmarkZoneId}", e.g. "district-01:LM-1").
/// Owns 3-5 co-owners, pooled construction, and Stage 2 human-only chat (FR-09).
/// </summary>
[Alias("District50.Contracts.Grains.ILandmarkGrain")]
public interface ILandmarkGrain : IGrainWithStringKey
{
    [ReadOnly, AlwaysInterleave]
    [Alias("GetSnapshotAsync")]
    Task<LandmarkSnapshotDto> GetSnapshotAsync();

    [ReadOnly, AlwaysInterleave]
    [Alias("GetRecentChatMessagesAsync")]
    Task<IReadOnlyList<LandmarkChatMessageDto>> GetRecentChatMessagesAsync(string requestingUserId, int limit = 50);

    [Alias("BeginConstructionAsync")]
    Task<CommandResult> BeginConstructionAsync(string blueprintId, IReadOnlyList<LandmarkCoOwnerDto> coOwners);

    [Alias("AdvanceBuildTickAsync")]
    Task<bool> AdvanceBuildTickAsync(double progressDelta, long currentTick);

    [Alias("PostHumanChatMessageAsync")]
    Task<CommandResult> PostHumanChatMessageAsync(string authenticatedHumanUserId, string body);

    [Alias("TransitionCoOwnerToEmeritusAsync")]
    Task<CommandResult> TransitionCoOwnerToEmeritusAsync(string residentId);
}

/// <summary>
/// Resident agent actor (Key: residentId).
/// Never awaits LLM calls inside grain turns (ADR-001). Implements Reserve/Commit/Refund escrow (NFR-04).
/// </summary>
[Alias("District50.Contracts.Grains.IResidentAgentGrain")]
public interface IResidentAgentGrain : IGrainWithStringKey
{
    [ReadOnly, AlwaysInterleave]
    [Alias("GetSnapshotAsync")]
    Task<ResidentSnapshotDto> GetSnapshotAsync();

    [ReadOnly, AlwaysInterleave]
    [Alias("GetPendingEscalationsAsync")]
    Task<IReadOnlyList<HumanEscalationDto>> GetPendingEscalationsAsync();

    [Alias("InitializeAsync")]
    Task<CommandResult> InitializeAsync(
        string userId,
        string shardId,
        int plotId,
        string displayName,
        CraftSpecialty specialty,
        AestheticTag aesthetic,
        string initialStandingOrder,
        string? behavioralSeedSummary = null);

    [Alias("RecordHumanCheckinAsync")]
    Task<CommandResult> RecordHumanCheckinAsync();

    [Alias("SubmitHumanDirectiveAsync")]
    Task<CommandResult> SubmitHumanDirectiveAsync(string rawDirectiveText, DirectiveKind kind);

    [Alias("ResolveEscalationAsync")]
    Task<CommandResult> ResolveEscalationAsync(Guid escalationId, EscalationStatus decision, string? resolutionJson = null);

    [Alias("EnqueueEscalationAsync")]
    Task<CommandResult> EnqueueEscalationAsync(HumanEscalationDto escalation);

    [Alias("DismissProposalEscalationAsync")]
    Task<int> DismissProposalEscalationAsync(Guid proposalId, EscalationStatus finalStatus);

    [Alias("TriggerDeliberationAsync")]
    Task<CommandResult> TriggerDeliberationAsync(string triggerReason);

    [Alias("ApplyDeliberationResultAsync")]
    Task ApplyDeliberationResultAsync(long expectedStateVersion, DeliberationResultDto result);

    [Alias("ReserveResourcesAsync")]
    Task<CommandResult> ReserveResourcesAsync(Guid proposalId, IReadOnlyList<ResourceAmount> bundle);

    [Alias("CommitEscrowAsync")]
    Task<CommandResult> CommitEscrowAsync(Guid proposalId, IReadOnlyList<ResourceAmount>? incomingBundle = null);

    [Alias("RefundEscrowAsync")]
    Task<CommandResult> RefundEscrowAsync(Guid proposalId);

    [Alias("OnShardTickAsync")]
    Task OnShardTickAsync(long tickNumber, bool isDayRollover);

    [Alias("SpendCivicEnergyAsync")]
    Task<CommandResult> SpendCivicEnergyAsync(int amount, string reason);
}

/// <summary>
/// Multi-agent proposal FSM orchestrator (Key: Guid proposalId).
/// Coordinates Trade, Road Upgrade, Landmark, Zoning, and Plot Swap proposals with escrow guarantees.
/// </summary>
[Alias("District50.Contracts.Grains.IProposalGrain")]
public interface IProposalGrain : IGrainWithGuidKey
{
    [ReadOnly, AlwaysInterleave]
    [Alias("GetSnapshotAsync")]
    Task<ProposalSnapshotDto> GetSnapshotAsync();

    [Alias("InitiateAsync")]
    Task<CommandResult> InitiateAsync(
        string shardId,
        string initiatorResidentId,
        ProposalType type,
        string payloadJson,
        IReadOnlyList<string> targetResidentIds,
        IReadOnlyList<ResourceAmount> initiatorEscrow,
        long expiresAtTick);

    [Alias("InitiatePooledAsync")]
    Task<CommandResult> InitiatePooledAsync(
        string shardId,
        string initiatorResidentId,
        ProposalType type,
        string payloadJson,
        IReadOnlyList<ProposalContributionDto> contributions,
        long expiresAtTick);

    [Alias("RespondAsync")]
    Task<CommandResult> RespondAsync(
        string residentId,
        ProposalDecision decision,
        IReadOnlyList<ResourceAmount>? respondentEscrow = null,
        string? counterPayloadJson = null);

    [Alias("RecordHumanRatificationAsync")]
    Task<CommandResult> RecordHumanRatificationAsync(string residentId, VoteChoice voteChoice, string? note = null);

    [Alias("ExpireIfElapsedAsync")]
    Task<bool> ExpireIfElapsedAsync(long currentTick);
}

/// <summary>
/// Shard waitlist & atomic 50-seat gatekeeper (Key: shardId, e.g. "district-01").
/// </summary>
[Alias("District50.Contracts.Grains.IWaitlistGrain")]
public interface IWaitlistGrain : IGrainWithStringKey
{
    [ReadOnly, AlwaysInterleave]
    [Alias("GetQueueLengthAsync")]
    Task<int> GetQueueLengthAsync();

    [Alias("TryClaimOrEnqueueAsync")]
    Task<WaitlistAdmissionResult> TryClaimOrEnqueueAsync(
        string userId,
        string displayName,
        CraftSpecialty specialty,
        AestheticTag aesthetic,
        int preferredPlotId,
        int priorityTier = 0,
        string? behavioralSeedSummary = null);

    [Alias("NotifySeatVacatedAsync")]
    Task<WaitlistEntryDto?> NotifySeatVacatedAsync(long currentTick);

    [Alias("SweepExpiredInvitesAsync")]
    Task<int> SweepExpiredInvitesAsync(long currentTick);
}

/// <summary>
/// Stateless worker gateway & bounded priority queue to self-hosted Gemma 4 and CPU ONNX embeddings.
/// Key: 0 (Orleans [StatelessWorker]).
/// </summary>
[Alias("District50.Contracts.Grains.IInferencePoolGrain")]
public interface IInferencePoolGrain : IGrainWithIntegerKey
{
    /// <summary>
    /// Non-blocking fire-and-forget enqueue. Returns immediately (&lt; 2 ms) so calling grain turns never block on GPU inference.
    /// </summary>
    [Alias("EnqueueDeliberationAsync")]
    Task<CommandResult> EnqueueDeliberationAsync(DeliberationRequestDto request);

    [Alias("GenerateOvernightRecapAsync")]
    Task<OvernightRecapEnvelope?> GenerateOvernightRecapAsync(string residentId, string dynamicRecapContext);

    [Alias("ComputeEmbeddingAsync")]
    Task<float[]> ComputeEmbeddingAsync(string text, EmbeddingKind kind);
}
