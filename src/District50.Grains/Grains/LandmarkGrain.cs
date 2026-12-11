using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Domain.Grid;
using District50.Grains.Notifications;
using District50.Grains.Persistence;
using District50.Grains.Security;
using Orleans;

namespace District50.Grains.Grains;

internal sealed class LandmarkGrain(
    IDistrict50Repository repository,
    ISimulationClock clock,
    IUserNotificationSink notifications,
    NeighborhoodOptions options) : Grain, ILandmarkGrain
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, DateTimeOffset> _lastChatNotifiedUtcByUser = new(StringComparer.Ordinal);
    private LandmarkSnapshotDto _state = null!;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var (shardId, zoneId) = ParseKey(this.GetPrimaryKeyString());
        var stored = await repository.GetLandmarkAsync(shardId, zoneId, cancellationToken);
        if (stored is null)
        {
            await repository.EnsureNeighborhoodInitializedAsync(shardId, shardId, ShardVisibility.Public, cancellationToken);
            stored = await repository.GetLandmarkAsync(shardId, zoneId, cancellationToken);
        }

        if (stored is null)
        {
            var def = NeighborhoodGrid.GetLandmarkZone(zoneId);
            stored = new LandmarkSnapshotDto(
                shardId, zoneId, def.X, def.Y, null,
                def.UnlockedAtLaunch ? LandmarkStatus.Vacant : LandmarkStatus.Locked,
                0.0, [], null);
        }

        _state = stored;
        await base.OnActivateAsync(cancellationToken);
    }

    public Task<LandmarkSnapshotDto> GetSnapshotAsync() => Task.FromResult(_state);

    public async Task<IReadOnlyList<LandmarkChatMessageDto>> GetRecentChatMessagesAsync(string requestingUserId, int limit = 50)
    {
        if (_state.Status != LandmarkStatus.Completed
            || string.IsNullOrWhiteSpace(requestingUserId)
            || !_state.CoOwners.Any(o => string.Equals(o.UserId, requestingUserId, StringComparison.Ordinal)))
        {
            return [];
        }

        return await repository.GetRecentLandmarkChatMessagesAsync(_state.ShardId, _state.LandmarkZoneId, limit);
    }

    public async Task<CommandResult> BeginConstructionAsync(string blueprintId, IReadOnlyList<LandmarkCoOwnerDto> coOwners)
    {
        ArgumentNullException.ThrowIfNull(coOwners);
        if (_state.Status != LandmarkStatus.Vacant)
        {
            return CommandResult.Fail("LANDMARK_NOT_VACANT", $"Landmark zone '{_state.LandmarkZoneId}' is {_state.Status}.");
        }

        if (!BlueprintCatalog.TryGetLandmark(blueprintId, out var blueprint) || blueprint is null)
        {
            return CommandResult.Fail("UNKNOWN_LANDMARK_BLUEPRINT", $"Unknown landmark blueprint '{blueprintId}'.");
        }

        if (coOwners.Count < blueprint.MinCoOwners || coOwners.Count > blueprint.MaxCoOwners)
        {
            return CommandResult.Fail("INVALID_CO_OWNER_COUNT", $"Expected {blueprint.MinCoOwners}..{blueprint.MaxCoOwners} co-owners.");
        }

        var distinctResidents = coOwners.Select(o => o.ResidentId).Distinct(StringComparer.Ordinal).Count();
        var distinctUsers = coOwners.Select(o => o.UserId).Distinct(StringComparer.Ordinal).Count();
        if (distinctResidents != coOwners.Count || distinctUsers != coOwners.Count)
        {
            return CommandResult.Fail("DUPLICATE_CO_OWNER", "Landmark co-owners must be distinct residents and distinct human users.");
        }

        // Enforce Craft Specialty diversity fail-closed against Tier-1 resident storage (FR-06, §6.5).
        var distinctSpecialties = new HashSet<CraftSpecialty>();
        foreach (var owner in coOwners)
        {
            var snap = await TryResolveResidentSnapshotAsync(owner.ResidentId);
            if (snap is null)
            {
                return CommandResult.Fail(
                    "RESIDENT_NOT_FOUND",
                    $"Co-owner resident '{owner.ResidentId}' does not exist in shard storage.");
            }

            distinctSpecialties.Add(snap.Specialty);
        }

        if (distinctSpecialties.Count < blueprint.MinDistinctSpecialties)
        {
            return CommandResult.Fail(
                "INSUFFICIENT_SPECIALTY_DIVERSITY",
                $"Landmark '{blueprint.Id}' requires at least {blueprint.MinDistinctSpecialties} distinct Craft Specialties, got {distinctSpecialties.Count}.");
        }

        _state = _state with
        {
            BlueprintId = blueprint.Id,
            Status = LandmarkStatus.Building,
            BuildProgress = 0.01,
            CoOwners = coOwners.ToArray()
        };

        await repository.SaveLandmarkAsync(_state);
        await repository.AppendWorldEventAsync(
            _state.ShardId,
            clock.CurrentTick,
            "LANDMARK_STARTED",
            coOwners[0].ResidentId,
            JsonSerializer.Serialize(new { _state.LandmarkZoneId, blueprintId, CoOwners = coOwners.Select(c => c.ResidentId) }, JsonOptions));

        return CommandResult.Ok();
    }

    public async Task<bool> AdvanceBuildTickAsync(double progressDelta, long currentTick)
    {
        if (_state.Status != LandmarkStatus.Building)
        {
            return false;
        }

        var next = Math.Min(1.0, _state.BuildProgress + progressDelta);
        if (next >= 1.0)
        {
            _state = _state with
            {
                BuildProgress = 1.0,
                Status = LandmarkStatus.Completed,
                CompletedAt = clock.GetUtcAtTick(currentTick)
            };

            await repository.SaveLandmarkAsync(_state);
            await repository.AppendWorldEventAsync(
                _state.ShardId,
                currentTick,
                "LANDMARK_COMPLETED",
                null,
                JsonSerializer.Serialize(new { _state.LandmarkZoneId, _state.BlueprintId }, JsonOptions));

            var landmarkTitle = BlueprintCatalog.GetLandmarkDisplayName(_state.BlueprintId);
            foreach (var coOwner in _state.CoOwners)
            {
                await notifications.EmitAsync(new UserNotificationDto(
                    Guid.NewGuid(),
                    coOwner.UserId,
                    _state.ShardId,
                    NotificationKind.LandmarkCompleted,
                    $"Stage 2 Unlocked: {landmarkTitle}",
                    $"Your co-owned {landmarkTitle} ({_state.LandmarkZoneId}) is complete! The private human-only chat room is now open.",
                    IsRead: false,
                    clock.GetUtcAtTick(currentTick)));
            }

            return true;
        }

        _state = _state with { BuildProgress = next };
        await repository.SaveLandmarkAsync(_state);
        return false;
    }

    /// <summary>
    /// Stage 2 human-only landmark chat room (FR-09). Strictly verifies verified human co-owner membership.
    /// </summary>
    public async Task<CommandResult> PostHumanChatMessageAsync(string authenticatedHumanUserId, string body)
    {
        if (_state.Status != LandmarkStatus.Completed)
        {
            return CommandResult.Fail("LANDMARK_NOT_COMPLETED", "Stage 2 human chat unlocks only after landmark completion.");
        }

        if (string.IsNullOrWhiteSpace(authenticatedHumanUserId))
        {
            return CommandResult.Fail("UNAUTHENTICATED", "Human user identity is required.");
        }

        var coOwner = _state.CoOwners.FirstOrDefault(
            o => string.Equals(o.UserId, authenticatedHumanUserId, StringComparison.Ordinal)
              && o.Role == LandmarkRole.CoOwner);

        if (coOwner is null)
        {
            return CommandResult.Fail("NOT_LANDMARK_CO_OWNER", "Only verified active human co-owners may post in this landmark chat.");
        }

        var filtered = DirectiveSanitizer.FilterPublicText(body, maxLength: 1000);
        if (string.IsNullOrWhiteSpace(filtered))
        {
            return CommandResult.Fail("EMPTY_MESSAGE", "Chat message body cannot be empty.");
        }

        var message = new LandmarkChatMessageDto(
            Guid.NewGuid(),
            _state.ShardId,
            _state.LandmarkZoneId,
            authenticatedHumanUserId,
            filtered,
            clock.CurrentUtc);

        // Tier-1 synchronous write-through (NFR-05)
        await repository.AppendLandmarkChatMessageAsync(message);

        // Notify other active co-owners at most once per cooldown window per room (default 60 min)
        var nowReal = clock.RealWallClockUtc;
        var cooldown = TimeSpan.FromMinutes(Math.Max(0, options.ChatNotificationCooldownMinutes));
        var preview = filtered.Length > 100 ? $"{filtered[..97]}..." : filtered;
        var landmarkName = BlueprintCatalog.GetLandmarkDisplayName(_state.BlueprintId);
        var senderSnap = await TryResolveResidentSnapshotAsync(coOwner.ResidentId);
        var senderLabel = !string.IsNullOrWhiteSpace(senderSnap?.DisplayName)
            ? senderSnap.DisplayName
            : authenticatedHumanUserId;

        foreach (var recipient in _state.CoOwners)
        {
            if (recipient.Role != LandmarkRole.CoOwner
                || string.Equals(recipient.UserId, authenticatedHumanUserId, StringComparison.Ordinal))
            {
                continue;
            }

            if (cooldown > TimeSpan.Zero
                && _lastChatNotifiedUtcByUser.TryGetValue(recipient.UserId, out var lastSent)
                && nowReal - lastSent < cooldown)
            {
                continue;
            }

            _lastChatNotifiedUtcByUser[recipient.UserId] = nowReal;
            await notifications.EmitAsync(new UserNotificationDto(
                Guid.NewGuid(),
                recipient.UserId,
                _state.ShardId,
                NotificationKind.ChatMessage,
                $"New message in {_state.LandmarkZoneId} · {landmarkName}",
                $"{senderLabel}: {preview}",
                IsRead: false,
                nowReal));
        }

        return CommandResult.Ok();
    }

    public async Task<CommandResult> TransitionCoOwnerToEmeritusAsync(string residentId)
    {
        var updated = new List<LandmarkCoOwnerDto>(_state.CoOwners.Count);
        var found = false;
        foreach (var owner in _state.CoOwners)
        {
            if (string.Equals(owner.ResidentId, residentId, StringComparison.Ordinal))
            {
                updated.Add(owner with { Role = LandmarkRole.Emeritus });
                found = true;
            }
            else
            {
                updated.Add(owner);
            }
        }

        if (!found)
        {
            return CommandResult.Fail("CO_OWNER_NOT_FOUND", $"Resident '{residentId}' is not a co-owner of '{_state.LandmarkZoneId}'.");
        }

        _state = _state with { CoOwners = updated.ToArray() };
        await repository.SaveLandmarkAsync(_state);
        return CommandResult.Ok();
    }

    private async Task<ResidentSnapshotDto?> TryResolveResidentSnapshotAsync(string residentId)
    {
        var stored = await repository.GetResidentAsync(residentId);
        if (stored is not null)
        {
            return stored.Snapshot;
        }

        try
        {
            return await GrainFactory.GetGrain<IResidentAgentGrain>(residentId).GetSnapshotAsync();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static (string ShardId, string ZoneId) ParseKey(string key)
    {
        var idx = key.LastIndexOf(':');
        if (idx <= 0)
        {
            throw new FormatException($"Invalid ILandmarkGrain key '{key}'. Expected '{{shardId}}:{{landmarkZoneId}}'.");
        }

        return (key[..idx], key[(idx + 1)..]);
    }
}
