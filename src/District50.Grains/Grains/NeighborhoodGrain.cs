using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Domain.Grid;
using District50.Domain.Rules;
using District50.Grains.Persistence;
using District50.Grains.Vectors;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;

namespace District50.Grains.Grains;

public sealed class NeighborhoodOptions
{
    public bool EnableLiveTickReminder { get; set; }
    public ShardTempoPreset TempoPreset { get; set; } = ShardTempoPreset.Live24MinDay;
    public string DefaultShardName { get; set; } = "Founding 50 — District 01";
    public int MaxSeatsPerSpecialty { get; set; } = ShardKeys.MaxSeatsPerSpecialty;
    public int CpRefillUtcHour { get; set; }
    public bool DevRefillCpPerInGameDay { get; set; }
    public int ChatNotificationCooldownMinutes { get; set; } = 60;
    public int[]? AllowedPlotIds { get; set; }
    public int TickIntervalSeconds => SimulationTimeConstants.GetTickIntervalSeconds(TempoPreset);

    public bool IsPlotAllowedForClaim(int plotId) =>
        AllowedPlotIds is null || AllowedPlotIds.Length == 0 || AllowedPlotIds.Contains(plotId);
}

internal sealed class NeighborhoodGrain(
    IDistrict50Repository repository,
    ISimulationClock clock,
    NeighborhoodOptions options,
    ILogger<NeighborhoodGrain> logger) : Grain, INeighborhoodGrain, IRemindable
{
    private const string ShardTickReminderName = "district50-shard-tick";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<int, PlotSnapshotDto> _plots = new(ShardKeys.MaxSeatsPerShard);
    private readonly Dictionary<string, RoadSegmentDto> _roads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LandmarkSnapshotDto> _landmarks = new(StringComparer.Ordinal);
    private readonly List<ZoningCovenantDto> _covenants = [];
    private readonly Dictionary<string, (string UserId, CraftSpecialty Specialty, int PlotId)> _roster = new(StringComparer.Ordinal);
    private readonly ShardProfileVectorIndex _profileVectors = new();

    private NeighborhoodHeader _header = null!;
    private MapSnapshotDto _cachedSnapshot = null!;
    private IGrainTimer? _fastTempoTimer;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var shardId = this.GetPrimaryKeyString();
        _header = await repository.EnsureNeighborhoodInitializedAsync(shardId, options.DefaultShardName, ShardVisibility.Public, cancellationToken);

        foreach (var plot in await repository.GetAllPlotsAsync(shardId, cancellationToken))
        {
            _plots[plot.PlotId] = plot;
        }

        foreach (var road in await repository.GetAllRoadsAsync(shardId, cancellationToken))
        {
            _roads[road.RoadSegmentId] = road;
        }

        foreach (var landmark in await repository.GetAllLandmarksAsync(shardId, cancellationToken))
        {
            _landmarks[landmark.LandmarkZoneId] = landmark;
        }

        _covenants.Clear();
        _covenants.AddRange(await repository.GetActiveCovenantsAsync(shardId, cancellationToken));

        foreach (var resident in await repository.GetAllResidentsInShardAsync(shardId, cancellationToken))
        {
            if (resident.Snapshot.Status != ResidentStatus.Archived && resident.Snapshot.OwnedPlotId.HasValue)
            {
                _roster[resident.Snapshot.ResidentId] = (resident.Snapshot.UserId, resident.Snapshot.Specialty, resident.Snapshot.OwnedPlotId.Value);
                _profileVectors.Upsert(resident.Snapshot.ResidentId, resident.Vectors);
            }
        }

        RebuildCachedSnapshot();

        if (options.EnableLiveTickReminder)
        {
            var tickPeriod = TimeSpan.FromSeconds(options.TickIntervalSeconds);
            if (tickPeriod < TimeSpan.FromMinutes(1))
            {
                // Orleans Reminders enforce a >= 1 minute minimum period; use a GrainTimer for sub-minute 15s ticks
                // plus a 5-minute Reminder keep-alive so the shard stays active across restarts.
                _fastTempoTimer?.Dispose();
                _fastTempoTimer = this.RegisterGrainTimer(
                    OnFastTempoTickAsync,
                    new GrainTimerCreationOptions { DueTime = tickPeriod, Period = tickPeriod });

                await this.RegisterOrUpdateReminder(
                    ShardTickReminderName,
                    TimeSpan.FromMinutes(5),
                    TimeSpan.FromMinutes(5),
                    cancellationToken);
            }
            else
            {
                await this.RegisterOrUpdateReminder(
                    ShardTickReminderName,
                    tickPeriod,
                    tickPeriod,
                    cancellationToken);
            }
        }

        await base.OnActivateAsync(cancellationToken);
    }

    public Task<MapSnapshotDto> GetMapSnapshotAsync() => Task.FromResult(_cachedSnapshot);

    public Task<IReadOnlyDictionary<CraftSpecialty, int>> GetSpecialtyCountsAsync()
    {
        var counts = Enum.GetValues<CraftSpecialty>().ToDictionary(s => s, _ => 0);
        foreach (var entry in _roster.Values)
        {
            counts[entry.Specialty]++;
        }

        return Task.FromResult<IReadOnlyDictionary<CraftSpecialty, int>>(counts);
    }

    public async Task<TimelapseResponseDto> GetTimelapseAsync(long fromTick, long toTick)
    {
        var shardId = this.GetPrimaryKeyString();
        var deltas = await repository.GetTimelapseDeltasAsync(shardId, fromTick, toTick);
        return new TimelapseResponseDto(shardId, fromTick, toTick, deltas);
    }

    public Task<IReadOnlyList<ProposalSnapshotDto>> GetActiveProposalsAsync() =>
        repository.GetActiveProposalsForShardAsync(_header.ShardId);

    public async Task<MapSnapshotDto> SyncFromStorageAsync()
    {
        var shardId = _header.ShardId;
        foreach (var p in await repository.GetAllPlotsAsync(shardId))
        {
            _plots[p.PlotId] = p;
        }

        foreach (var l in await repository.GetAllLandmarksAsync(shardId))
        {
            _landmarks[l.LandmarkZoneId] = l;
        }

        await RecalculateAllPlotAestheticScoresAsync();
        RebuildCachedSnapshot();
        return _cachedSnapshot;
    }

    public async Task<CommandResult> RegisterResidentSeatAsync(string residentId, string userId, CraftSpecialty specialty, int plotId)
    {
        if (!NeighborhoodGrid.IsValidPlotId(plotId))
        {
            return CommandResult.Fail("INVALID_PLOT_ID", $"Plot {plotId} is out of bounds.");
        }

        if (!options.IsPlotAllowedForClaim(plotId))
        {
            return CommandResult.Fail("PLOT_RESERVED", $"Plot {plotId} is reserved for a later Founding 50 wave.");
        }

        if (_roster.Count >= _header.MaxSeats)
        {
            return CommandResult.Fail("SHARD_FULL", $"Shard '{_header.ShardId}' has reached its {_header.MaxSeats}-seat cap.");
        }

        var maxPerSpecialty = Math.Clamp(options.MaxSeatsPerSpecialty, 1, ShardKeys.MaxSeatsPerSpecialty);
        var specialtyCount = _roster.Values.Count(r => r.Specialty == specialty);
        if (!BlueprintCatalog.IsSpecialtySeatAvailable(specialtyCount, maxPerSpecialty))
        {
            return CommandResult.Fail("SPECIALTY_CAP_REACHED", $"Craft specialty {specialty} has reached the {maxPerSpecialty}-seat cap.");
        }

        var plotGrain = GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(_header.ShardId, plotId));
        var claimResult = await plotGrain.ClaimAsync(residentId);
        if (!claimResult.Succeeded)
        {
            return claimResult;
        }

        _roster[residentId] = (userId, specialty, plotId);
        var storedResident = await repository.GetResidentAsync(residentId);
        if (storedResident is not null)
        {
            _profileVectors.Upsert(residentId, storedResident.Vectors);
        }

        _plots[plotId] = await plotGrain.GetSnapshotAsync();
        RebuildCachedSnapshot();
        return CommandResult.Ok();
    }

    public async Task<CommandResult> ReleaseResidentSeatAsync(string residentId, int plotId)
    {
        var plotGrain = GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(_header.ShardId, plotId));
        var reclaimResult = await plotGrain.ReclaimToVacantAsync(residentId);
        if (!reclaimResult.Succeeded)
        {
            return reclaimResult;
        }

        _roster.Remove(residentId);
        _profileVectors.Remove(residentId);
        _plots[plotId] = await plotGrain.GetSnapshotAsync();
        RebuildCachedSnapshot();
        return CommandResult.Ok();
    }

    public async Task AdvanceTickAsync(long tickNumber)
    {
        if (tickNumber <= _header.CurrentTick)
        {
            return;
        }

        var shardId = _header.ShardId;
        _header = _header with { CurrentTick = tickNumber };
        await repository.UpdateNeighborhoodTickAsync(shardId, tickNumber);

        var isDayRollover = tickNumber > 0 && tickNumber % ShardKeys.TicksPerDay == 0;
        var anyMapChange = false;

        // Sync latest Tier-1 plot/landmark states so builds started directly on IPlotGrain/ILandmarkGrain advance reliably
        foreach (var p in await repository.GetAllPlotsAsync(shardId))
        {
            _plots[p.PlotId] = p;
        }

        foreach (var l in await repository.GetAllLandmarksAsync(shardId))
        {
            _landmarks[l.LandmarkZoneId] = l;
        }

        // 1. Advance active plot builds
        foreach (var plot in _plots.Values.Where(p => p.BuildProgress is > 0.0 and < 1.0 && !string.IsNullOrWhiteSpace(p.BlueprintId)).ToArray())
        {
            if (BlueprintCatalog.TryGetResidential(plot.BlueprintId!, out var bp) && bp is not null)
            {
                var plotGrain = GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, plot.PlotId));
                var completed = await plotGrain.AdvanceBuildTickAsync(1.0 / bp.BuildTicks, tickNumber);
                _plots[plot.PlotId] = await plotGrain.GetSnapshotAsync();
                if (completed)
                {
                    anyMapChange = true;
                }
            }
        }

        // 2. Advance active landmark builds & check bonus zone unlock (LM-7, LM-8 at >= 4 completed)
        foreach (var landmark in _landmarks.Values.Where(l => l.Status == LandmarkStatus.Building && !string.IsNullOrWhiteSpace(l.BlueprintId)).ToArray())
        {
            if (BlueprintCatalog.TryGetLandmark(landmark.BlueprintId!, out var bp) && bp is not null)
            {
                var lmGrain = GrainFactory.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, landmark.LandmarkZoneId));
                var completed = await lmGrain.AdvanceBuildTickAsync(1.0 / bp.BuildTicks, tickNumber);
                _landmarks[landmark.LandmarkZoneId] = await lmGrain.GetSnapshotAsync();
                if (completed)
                {
                    anyMapChange = true;
                }
            }
        }

        var completedLandmarks = _landmarks.Values.Count(l => l.Status == LandmarkStatus.Completed);
        if (completedLandmarks >= NeighborhoodGrid.CompletedLandmarksRequiredToUnlockBonusZones)
        {
            foreach (var bonusId in new[] { "LM-7", "LM-8" })
            {
                if (_landmarks.TryGetValue(bonusId, out var locked) && locked.Status == LandmarkStatus.Locked)
                {
                    var unlocked = locked with { Status = LandmarkStatus.Vacant };
                    _landmarks[bonusId] = unlocked;
                    await repository.SaveLandmarkAsync(unlocked);
                    anyMapChange = true;
                }
            }
        }

        // 3. Notify active residents (production ticks, daily CP refill, inactivity checks)
        foreach (var residentId in _roster.Keys.ToArray())
        {
            var agent = GrainFactory.GetGrain<IResidentAgentGrain>(residentId);
            await agent.OnShardTickAsync(tickNumber, isDayRollover);

            if (isDayRollover)
            {
                var updated = await repository.GetResidentAsync(residentId);
                if (updated?.Snapshot.Status == ResidentStatus.Archived)
                {
                    _roster.Remove(residentId);
                    _profileVectors.Remove(residentId);
                    anyMapChange = true;
                }
            }
        }

        if (isDayRollover && anyMapChange)
        {
            foreach (var p in await repository.GetAllPlotsAsync(shardId))
            {
                _plots[p.PlotId] = p;
            }
        }

        // 4. Expire elapsed open proposals (guaranteed escrow refunds + dismiss stale escalations)
        var openProposals = await repository.GetActiveProposalsForShardAsync(shardId);
        foreach (var prop in openProposals)
        {
            if (tickNumber >= prop.ExpiresAtTick)
            {
                var propGrain = GrainFactory.GetGrain<IProposalGrain>(prop.ProposalId);
                var expired = await propGrain.ExpireIfElapsedAsync(tickNumber);
                if (expired)
                {
                    foreach (var participant in prop.Participants)
                    {
                        var agent = GrainFactory.GetGrain<IResidentAgentGrain>(participant.ResidentId);
                        await agent.DismissProposalEscalationAsync(prop.ProposalId, EscalationStatus.Expired);
                    }
                }
            }
        }

        // 5. Sweep expired 48h waitlist invites
        var waitlist = GrainFactory.GetGrain<IWaitlistGrain>(shardId);
        await waitlist.SweepExpiredInvitesAsync(tickNumber);

        // 6. Recompute aesthetic scores whenever structures or landmarks completed
        if (anyMapChange)
        {
            await RecalculateAllPlotAestheticScoresAsync();
        }

        RebuildCachedSnapshot();
    }

    public async Task<CommandResult> ApplyZoningCovenantAsync(ZoningCovenantDto covenant)
    {
        ArgumentNullException.ThrowIfNull(covenant);
        var covenantedPlots = _covenants.SelectMany(c => c.PlotIds).ToHashSet();
        var validation = ZoningCovenantValidator.ValidateProposal(
            covenant.DistrictName, covenant.PlotIds, covenant.Rules, covenantedPlots);
        if (!validation.Succeeded)
        {
            return validation;
        }

        await repository.SaveCovenantAsync(covenant);
        _covenants.Add(covenant);

        // Grandfather pre-existing built plots inside the newly ratified covenant (§6.6)
        foreach (var plotId in covenant.PlotIds)
        {
            if (_plots.TryGetValue(plotId, out var plot) && plot.Tier > 0)
            {
                var plotGrain = GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(_header.ShardId, plotId));
                await plotGrain.UpdateAestheticScoreAsync(plot.AestheticScore, covenant.CovenantId);
                _plots[plotId] = await plotGrain.GetSnapshotAsync();
            }
        }

        await RecalculateAllPlotAestheticScoresAsync();
        await repository.AppendWorldEventAsync(
            _header.ShardId,
            _header.CurrentTick,
            "ZONING_COVENANT_RATIFIED",
            null,
            JsonSerializer.Serialize(new { covenant.CovenantId, covenant.DistrictName, covenant.PlotIds }, JsonOptions));

        RebuildCachedSnapshot();
        return CommandResult.Ok();
    }

    public async Task<CommandResult> UpgradeRoadSegmentAsync(string roadSegmentId, string blueprintId)
    {
        if (!_roads.TryGetValue(roadSegmentId, out var existing))
        {
            return CommandResult.Fail("UNKNOWN_ROAD_SEGMENT", $"Road segment '{roadSegmentId}' not found.");
        }

        if (!BlueprintCatalog.TryGetRoad(blueprintId, out var blueprint) || blueprint is null || blueprint.Tier <= existing.Tier)
        {
            return CommandResult.Fail("INVALID_ROAD_UPGRADE", $"Blueprint '{blueprintId}' is not a valid upgrade over Tier {existing.Tier}.");
        }

        var updated = existing with { BlueprintId = blueprint.Id, Tier = blueprint.Tier, BuildProgress = 1.0 };
        await repository.SaveRoadAsync(updated);
        _roads[roadSegmentId] = updated;

        await RecalculateAllPlotAestheticScoresAsync();
        await repository.AppendWorldEventAsync(
            _header.ShardId,
            _header.CurrentTick,
            "ROAD_UPGRADED",
            null,
            JsonSerializer.Serialize(new { roadSegmentId, blueprintId, blueprint.Tier }, JsonOptions));

        RebuildCachedSnapshot();
        return CommandResult.Ok();
    }

    public async Task ReceiveReminder(string reminderName, TickStatus status)
    {
        if (string.Equals(reminderName, ShardTickReminderName, StringComparison.Ordinal)
            && options.TickIntervalSeconds >= 60)
        {
            var nextTick = _header.CurrentTick + 1;
            GrainsLog.AdvancingLiveTick(logger, _header.ShardId, nextTick);
            await AdvanceTickAsync(nextTick);
        }
    }

    private async Task OnFastTempoTickAsync()
    {
        var nextTick = _header.CurrentTick + 1;
        GrainsLog.AdvancingLiveTick(logger, _header.ShardId, nextTick);
        await AdvanceTickAsync(nextTick);
    }

    private async Task RecalculateAllPlotAestheticScoresAsync()
    {
        var landmarksList = _landmarks.Values.ToArray();
        foreach (var plot in _plots.Values.ToArray())
        {
            var covenant = _covenants.FirstOrDefault(c => c.PlotIds.Contains(plot.PlotId));
            var newScore = AestheticScoreCalculator.Calculate(plot, _plots, _roads, landmarksList, covenant);
            if (newScore != plot.AestheticScore)
            {
                var plotGrain = GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(_header.ShardId, plot.PlotId));
                await plotGrain.UpdateAestheticScoreAsync(newScore, plot.GrandfatheredCovenantId);
                _plots[plot.PlotId] = plot with { AestheticScore = newScore };
            }
        }
    }

    private void RebuildCachedSnapshot()
    {
        _cachedSnapshot = new MapSnapshotDto(
            _header.ShardId,
            _header.Name,
            _header.Visibility,
            _header.CurrentTick,
            _roster.Count,
            _header.MaxSeats,
            _plots.Values.OrderBy(p => p.PlotId).ToArray(),
            _roads.Values.OrderBy(r => r.RoadSegmentId, StringComparer.Ordinal).ToArray(),
            _landmarks.Values.OrderBy(l => l.LandmarkZoneId, StringComparer.Ordinal).ToArray(),
            _covenants.ToArray(),
            clock.CurrentUtc);
    }
}
