using System.Collections.Concurrent;
using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Grid;

namespace District50.Grains.Persistence;

/// <summary>
/// Thread-safe in-memory repository for unit tests, Orleans.TestingHost benchmarks, and zero-DB headless sims.
/// Enforces the exact same uniqueness invariants as PostgreSQL (e.g. single owner per plot, 1 plot per resident).
/// </summary>
internal sealed class InMemoryDistrict50Repository : IDistrict50Repository
{
    private readonly Lock _plotClaimLock = new();
    private readonly ConcurrentDictionary<string, SubscriptionTier> _users = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NeighborhoodHeader> _neighborhoods = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ShardId, int PlotId), PlotSnapshotDto> _plots = new();
    private readonly ConcurrentDictionary<(string ShardId, string SegmentId), RoadSegmentDto> _roads = new();
    private readonly ConcurrentDictionary<(string ShardId, string ZoneId), LandmarkSnapshotDto> _landmarks = new();
    private readonly ConcurrentDictionary<(string ShardId, string ZoneId), List<LandmarkChatMessageDto>> _chats = new();
    private readonly ConcurrentDictionary<Guid, ZoningCovenantDto> _covenants = new();
    private readonly ConcurrentDictionary<string, ResidentStoredState> _residents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<HumanDirectiveDto>> _directives = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, HumanEscalationDto> _escalations = new();
    private readonly ConcurrentDictionary<Guid, ProposalSnapshotDto> _proposals = new();
    private readonly ConcurrentDictionary<string, List<TimelapseDeltaDto>> _events = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<StoredAgentMemory>> _memories = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, WaitlistEntryDto> _waitlist = new();
    private readonly ConcurrentBag<(string ShardId, int PlotId, string ResidentId, string UserId, string SnapshotJson)> _museumArchives = [];
    private long _eventSeq;

    public Task EnsureUserAsync(string userId, string authProvider, SubscriptionTier tier = SubscriptionTier.Free, CancellationToken ct = default)
    {
        _users.TryAdd(userId, tier);
        return Task.CompletedTask;
    }

    public Task<NeighborhoodHeader> EnsureNeighborhoodInitializedAsync(
        string shardId,
        string name,
        ShardVisibility visibility = ShardVisibility.Public,
        CancellationToken ct = default)
    {
        var header = _neighborhoods.GetOrAdd(shardId, id =>
        {
            foreach (var p in NeighborhoodGrid.Plots)
            {
                _plots.TryAdd((id, p.PlotId), new PlotSnapshotDto(
                    id, p.PlotId, null, p.X, p.Y, p.Width, p.Height, null, null, 0, 0.0, 0, null));
            }

            foreach (var r in NeighborhoodGrid.RoadSegments)
            {
                _roads.TryAdd((id, r.RoadSegmentId), new RoadSegmentDto(
                    id, r.RoadSegmentId, "ROAD_T0_DIRT", 0, 1.0, r.BorderingPlotIds));
            }

            foreach (var l in NeighborhoodGrid.LandmarkZones)
            {
                _landmarks.TryAdd((id, l.ZoneId), new LandmarkSnapshotDto(
                    id, l.ZoneId, l.X, l.Y, null,
                    l.UnlockedAtLaunch ? LandmarkStatus.Vacant : LandmarkStatus.Locked,
                    0.0, [], null));
            }

            return new NeighborhoodHeader(
                id, name, visibility, ShardKeys.MaxSeatsPerShard, 0, ShardKeys.DefaultEmbeddingModelVersion, "ACTIVE");
        });

        return Task.FromResult(header);
    }

    public Task<NeighborhoodHeader?> GetNeighborhoodHeaderAsync(string shardId, CancellationToken ct = default) =>
        Task.FromResult(_neighborhoods.TryGetValue(shardId, out var h) ? h : null);

    public Task UpdateNeighborhoodTickAsync(string shardId, long currentTick, CancellationToken ct = default)
    {
        _neighborhoods.AddOrUpdate(
            shardId,
            id => new NeighborhoodHeader(id, id, ShardVisibility.Public, ShardKeys.MaxSeatsPerShard, currentTick, ShardKeys.DefaultEmbeddingModelVersion, "ACTIVE"),
            (_, existing) => existing with { CurrentTick = currentTick });
        return Task.CompletedTask;
    }

    public Task<PlotSnapshotDto?> GetPlotAsync(string shardId, int plotId, CancellationToken ct = default) =>
        Task.FromResult(_plots.TryGetValue((shardId, plotId), out var p) ? p : null);

    public Task<IReadOnlyList<PlotSnapshotDto>> GetAllPlotsAsync(string shardId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PlotSnapshotDto>>(
            _plots.Values.Where(p => p.ShardId == shardId).OrderBy(p => p.PlotId).ToArray());

    public Task<bool> TryClaimPlotAtomicAsync(string shardId, int plotId, string residentId, CancellationToken ct = default)
    {
        lock (_plotClaimLock)
        {
            if (!_plots.TryGetValue((shardId, plotId), out var current) || current.OwnerResidentId is not null)
            {
                return Task.FromResult(false);
            }

            // Enforce UNIQUE (shard_id, owner_resident_id) WHERE owner_resident_id IS NOT NULL
            var alreadyOwnsPlot = _plots.Values.Any(p =>
                p.ShardId == shardId && string.Equals(p.OwnerResidentId, residentId, StringComparison.Ordinal));
            if (alreadyOwnsPlot)
            {
                return Task.FromResult(false);
            }

            _plots[(shardId, plotId)] = current with { OwnerResidentId = residentId };
            return Task.FromResult(true);
        }
    }

    public Task SavePlotAsync(PlotSnapshotDto plot, CancellationToken ct = default)
    {
        lock (_plotClaimLock)
        {
            _plots[(plot.ShardId, plot.PlotId)] = plot;
        }

        return Task.CompletedTask;
    }

    public Task<bool> TrySaveIntermediatePlotProgressAsync(PlotSnapshotDto plot, CancellationToken ct = default)
    {
        lock (_plotClaimLock)
        {
            if (!_plots.TryGetValue((plot.ShardId, plot.PlotId), out var current))
            {
                return Task.FromResult(false);
            }

            if (current.Tier != plot.Tier
                || !string.Equals(current.OwnerResidentId, plot.OwnerResidentId, StringComparison.Ordinal)
                || !string.Equals(current.BlueprintId, plot.BlueprintId, StringComparison.Ordinal)
                || current.BuildProgress >= 1.0
                || current.BuildProgress >= plot.BuildProgress)
            {
                return Task.FromResult(false);
            }

            _plots[(plot.ShardId, plot.PlotId)] = current with { BuildProgress = plot.BuildProgress };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<RoadSegmentDto>> GetAllRoadsAsync(string shardId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RoadSegmentDto>>(
            _roads.Values.Where(r => r.ShardId == shardId).OrderBy(r => r.RoadSegmentId, StringComparer.Ordinal).ToArray());

    public Task SaveRoadAsync(RoadSegmentDto road, CancellationToken ct = default)
    {
        _roads[(road.ShardId, road.RoadSegmentId)] = road;
        return Task.CompletedTask;
    }

    public Task<LandmarkSnapshotDto?> GetLandmarkAsync(string shardId, string landmarkZoneId, CancellationToken ct = default) =>
        Task.FromResult(_landmarks.TryGetValue((shardId, landmarkZoneId), out var l) ? l : null);

    public Task<IReadOnlyList<LandmarkSnapshotDto>> GetAllLandmarksAsync(string shardId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<LandmarkSnapshotDto>>(
            _landmarks.Values.Where(l => l.ShardId == shardId).OrderBy(l => l.LandmarkZoneId, StringComparer.Ordinal).ToArray());

    public Task SaveLandmarkAsync(LandmarkSnapshotDto landmark, CancellationToken ct = default)
    {
        _landmarks[(landmark.ShardId, landmark.LandmarkZoneId)] = landmark;
        return Task.CompletedTask;
    }

    public Task AppendLandmarkChatMessageAsync(LandmarkChatMessageDto message, CancellationToken ct = default)
    {
        var list = _chats.GetOrAdd((message.ShardId, message.LandmarkZoneId), _ => []);
        lock (list)
        {
            list.Add(message);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<LandmarkChatMessageDto>> GetRecentLandmarkChatMessagesAsync(string shardId, string landmarkZoneId, int limit, CancellationToken ct = default)
    {
        if (!_chats.TryGetValue((shardId, landmarkZoneId), out var list))
        {
            return Task.FromResult<IReadOnlyList<LandmarkChatMessageDto>>([]);
        }

        lock (list)
        {
            return Task.FromResult<IReadOnlyList<LandmarkChatMessageDto>>(
                list.TakeLast(Math.Max(1, limit)).ToArray());
        }
    }

    public Task<IReadOnlyList<ZoningCovenantDto>> GetActiveCovenantsAsync(string shardId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ZoningCovenantDto>>(
            _covenants.Values.Where(c => c.ShardId == shardId).ToArray());

    public Task SaveCovenantAsync(ZoningCovenantDto covenant, CancellationToken ct = default)
    {
        _covenants[covenant.CovenantId] = covenant;
        return Task.CompletedTask;
    }

    public Task<ResidentStoredState?> GetResidentAsync(string residentId, CancellationToken ct = default) =>
        Task.FromResult(_residents.TryGetValue(residentId, out var r) ? r : null);

    public Task<IReadOnlyList<ResidentStoredState>> GetAllResidentsInShardAsync(string shardId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ResidentStoredState>>(
            _residents.Values.Where(r => r.Snapshot.ShardId == shardId).ToArray());

    public Task SaveResidentAndInventoryAsync(ResidentStoredState state, CancellationToken ct = default)
    {
        _residents[state.Snapshot.ResidentId] = state;
        return Task.CompletedTask;
    }

    public Task SaveDirectiveAsync(string shardId, string residentId, HumanDirectiveDto directive, CancellationToken ct = default)
    {
        var list = _directives.GetOrAdd(residentId, _ => []);
        lock (list)
        {
            list.Add(directive);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HumanDirectiveDto>> GetActiveDirectivesAsync(string residentId, CancellationToken ct = default)
    {
        if (!_directives.TryGetValue(residentId, out var list))
        {
            return Task.FromResult<IReadOnlyList<HumanDirectiveDto>>([]);
        }

        lock (list)
        {
            return Task.FromResult<IReadOnlyList<HumanDirectiveDto>>(list.ToArray());
        }
    }

    public Task SaveEscalationAsync(HumanEscalationDto escalation, string? resolutionJson = null, CancellationToken ct = default)
    {
        _escalations[escalation.EscalationId] = escalation;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<HumanEscalationDto>> GetPendingEscalationsAsync(string residentId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<HumanEscalationDto>>(
            _escalations.Values
                .Where(e => e.ResidentId == residentId && e.Status == EscalationStatus.Pending)
                .OrderBy(e => e.ExpiresAt)
                .ToArray());

    public Task<ProposalSnapshotDto?> GetProposalAsync(Guid proposalId, CancellationToken ct = default) =>
        Task.FromResult(_proposals.TryGetValue(proposalId, out var p) ? p : null);

    public Task<IReadOnlyList<ProposalSnapshotDto>> GetActiveProposalsForShardAsync(string shardId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ProposalSnapshotDto>>(
            _proposals.Values
                .Where(p => p.ShardId == shardId && p.Status is ProposalStatus.Proposed or ProposalStatus.Countered)
                .ToArray());

    public Task SaveProposalAsync(ProposalSnapshotDto proposal, CancellationToken ct = default)
    {
        _proposals[proposal.ProposalId] = proposal;
        return Task.CompletedTask;
    }

    public Task AppendWorldEventAsync(string shardId, long tickNumber, string eventType, string? actorId, string deltaJson, CancellationToken ct = default)
    {
        var effectiveTick = _neighborhoods.TryGetValue(shardId, out var nb) && tickNumber > nb.CurrentTick + 1000
            ? nb.CurrentTick
            : tickNumber;
        var seq = Interlocked.Increment(ref _eventSeq);
        var list = _events.GetOrAdd(shardId, _ => []);
        lock (list)
        {
            list.Add(new TimelapseDeltaDto(seq, effectiveTick, eventType, actorId, deltaJson, DateTimeOffset.UtcNow));
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TimelapseDeltaDto>> GetTimelapseDeltasAsync(string shardId, long fromTick, long toTick, CancellationToken ct = default)
    {
        if (!_events.TryGetValue(shardId, out var list))
        {
            return Task.FromResult<IReadOnlyList<TimelapseDeltaDto>>([]);
        }

        lock (list)
        {
            return Task.FromResult<IReadOnlyList<TimelapseDeltaDto>>(
                list.Where(e => e.TickNumber >= fromTick && e.TickNumber <= toTick).ToArray());
        }
    }

    public Task SaveMuseumArchiveAsync(string shardId, int plotId, string formerResidentId, string formerUserId, string snapshotJson, CancellationToken ct = default)
    {
        _museumArchives.Add((shardId, plotId, formerResidentId, formerUserId, snapshotJson));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WaitlistEntryDto>> GetWaitlistEntriesAsync(string shardId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<WaitlistEntryDto>>(
            _waitlist.Values
                .OrderByDescending(w => w.PriorityTier)
                .ThenBy(w => w.CreatedAt)
                .ToArray());

    public Task SaveWaitlistEntryAsync(WaitlistEntryDto entry, string? invitedShardId, CancellationToken ct = default)
    {
        _waitlist[entry.EntryId] = entry;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredAgentMemory>> GetRecentMemoriesAsync(string residentId, int limit, CancellationToken ct = default)
    {
        if (!_memories.TryGetValue(residentId, out var list))
        {
            return Task.FromResult<IReadOnlyList<StoredAgentMemory>>([]);
        }

        lock (list)
        {
            return Task.FromResult<IReadOnlyList<StoredAgentMemory>>(
                list.OrderByDescending(m => m.CreatedAt).Take(limit).ToArray());
        }
    }

    public Task InsertMemoriesBatchAsync(IReadOnlyList<StoredAgentMemory> memories, CancellationToken ct = default)
    {
        foreach (var memory in memories)
        {
            var list = _memories.GetOrAdd(memory.ResidentId, _ => []);
            lock (list)
            {
                list.Add(memory);
            }
        }

        return Task.CompletedTask;
    }
}
