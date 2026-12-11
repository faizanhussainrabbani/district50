using District50.Contracts;
using District50.Contracts.Models;

namespace District50.Grains.Persistence;

/// <summary>
/// Server-only profile vectors encapsulated internally inside District50.Grains (ADR-002).
/// Never exposed on District50.Contracts DTOs, SignalR hubs, prompts, or telemetry.
/// </summary>
internal sealed record ResidentPrivateVectors(
    float[] TasteVec,
    float[] PrivateMatchVec);

public sealed record StoredAgentMemory(
    Guid MemoryId,
    string ResidentId,
    string ShardId,
    string EventType,
    string SummaryText,
    float ImportanceScore,
    float[] Embedding,
    DateTimeOffset CreatedAt);

internal sealed record ResidentStoredState(
    ResidentSnapshotDto Snapshot,
    ResidentPrivateVectors Vectors,
    SubscriptionTier SubscriptionTier,
    int HighestWarningDaySent,
    int OutgoingProposalsToday,
    int RecapsRunToday,
    IReadOnlyDictionary<Guid, IReadOnlyList<ResourceAmount>> ActiveProposalEscrows,
    DateOnly? LastQuotaResetRealDayUtc = null);

public sealed record NeighborhoodHeader(
    string ShardId,
    string Name,
    ShardVisibility Visibility,
    int MaxSeats,
    long CurrentTick,
    string EmbeddingModelVersion,
    string Status);

/// <summary>
/// Direct relational repository contract (ADR-002).
/// Tier-1 methods commit synchronously before returning; Tier-2 memory/tick batches run through Tier2WriteBehindChannel.
/// </summary>
internal interface IDistrict50Repository
{
    Task EnsureUserAsync(string userId, string authProvider, SubscriptionTier tier = SubscriptionTier.Free, CancellationToken ct = default);

    Task<NeighborhoodHeader> EnsureNeighborhoodInitializedAsync(
        string shardId,
        string name,
        ShardVisibility visibility = ShardVisibility.Public,
        CancellationToken ct = default);

    Task<NeighborhoodHeader?> GetNeighborhoodHeaderAsync(string shardId, CancellationToken ct = default);
    Task UpdateNeighborhoodTickAsync(string shardId, long currentTick, CancellationToken ct = default);

    Task<PlotSnapshotDto?> GetPlotAsync(string shardId, int plotId, CancellationToken ct = default);
    Task<IReadOnlyList<PlotSnapshotDto>> GetAllPlotsAsync(string shardId, CancellationToken ct = default);
    Task<bool> TryClaimPlotAtomicAsync(string shardId, int plotId, string residentId, CancellationToken ct = default);
    Task SavePlotAsync(PlotSnapshotDto plot, CancellationToken ct = default);
    Task<bool> TrySaveIntermediatePlotProgressAsync(PlotSnapshotDto plot, CancellationToken ct = default);

    Task<IReadOnlyList<RoadSegmentDto>> GetAllRoadsAsync(string shardId, CancellationToken ct = default);
    Task SaveRoadAsync(RoadSegmentDto road, CancellationToken ct = default);

    Task<LandmarkSnapshotDto?> GetLandmarkAsync(string shardId, string landmarkZoneId, CancellationToken ct = default);
    Task<IReadOnlyList<LandmarkSnapshotDto>> GetAllLandmarksAsync(string shardId, CancellationToken ct = default);
    Task SaveLandmarkAsync(LandmarkSnapshotDto landmark, CancellationToken ct = default);

    Task AppendLandmarkChatMessageAsync(LandmarkChatMessageDto message, CancellationToken ct = default);
    Task<IReadOnlyList<LandmarkChatMessageDto>> GetRecentLandmarkChatMessagesAsync(string shardId, string landmarkZoneId, int limit, CancellationToken ct = default);

    Task<IReadOnlyList<ZoningCovenantDto>> GetActiveCovenantsAsync(string shardId, CancellationToken ct = default);
    Task SaveCovenantAsync(ZoningCovenantDto covenant, CancellationToken ct = default);

    Task<ResidentStoredState?> GetResidentAsync(string residentId, CancellationToken ct = default);
    Task<IReadOnlyList<ResidentStoredState>> GetAllResidentsInShardAsync(string shardId, CancellationToken ct = default);
    Task SaveResidentAndInventoryAsync(ResidentStoredState state, CancellationToken ct = default);

    Task SaveDirectiveAsync(string shardId, string residentId, HumanDirectiveDto directive, CancellationToken ct = default);
    Task<IReadOnlyList<HumanDirectiveDto>> GetActiveDirectivesAsync(string residentId, CancellationToken ct = default);

    Task SaveEscalationAsync(HumanEscalationDto escalation, string? resolutionJson = null, CancellationToken ct = default);
    Task<IReadOnlyList<HumanEscalationDto>> GetPendingEscalationsAsync(string residentId, CancellationToken ct = default);

    Task<ProposalSnapshotDto?> GetProposalAsync(Guid proposalId, CancellationToken ct = default);
    Task<IReadOnlyList<ProposalSnapshotDto>> GetActiveProposalsForShardAsync(string shardId, CancellationToken ct = default);
    Task SaveProposalAsync(ProposalSnapshotDto proposal, CancellationToken ct = default);

    Task AppendWorldEventAsync(string shardId, long tickNumber, string eventType, string? actorId, string deltaJson, CancellationToken ct = default);
    Task<IReadOnlyList<TimelapseDeltaDto>> GetTimelapseDeltasAsync(string shardId, long fromTick, long toTick, CancellationToken ct = default);

    Task SaveMuseumArchiveAsync(string shardId, int plotId, string formerResidentId, string formerUserId, string snapshotJson, CancellationToken ct = default);

    Task<IReadOnlyList<WaitlistEntryDto>> GetWaitlistEntriesAsync(string shardId, CancellationToken ct = default);
    Task SaveWaitlistEntryAsync(WaitlistEntryDto entry, string? invitedShardId, CancellationToken ct = default);

    Task<IReadOnlyList<StoredAgentMemory>> GetRecentMemoriesAsync(string residentId, int limit, CancellationToken ct = default);
    Task InsertMemoriesBatchAsync(IReadOnlyList<StoredAgentMemory> memories, CancellationToken ct = default);
}
