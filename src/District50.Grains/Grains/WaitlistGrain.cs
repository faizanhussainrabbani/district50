using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Grains.Notifications;
using District50.Grains.Persistence;
using Orleans;

namespace District50.Grains.Grains;

/// <summary>
/// Atomic 50-seat gatekeeper &amp; FIFO waitlist queue with 48-hour invite expiration cascade (FR-01, FR-11).
/// </summary>
internal sealed class WaitlistGrain(
    IDistrict50Repository repository,
    ISimulationClock clock,
    IUserNotificationSink notifications,
    NeighborhoodOptions options) : Grain, IWaitlistGrain
{
    private readonly List<WaitlistEntryDto> _entries = [];

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var shardId = this.GetPrimaryKeyString();
        _entries.Clear();
        _entries.AddRange(await repository.GetWaitlistEntriesAsync(shardId, cancellationToken));
        await base.OnActivateAsync(cancellationToken);
    }

    public Task<int> GetQueueLengthAsync() =>
        Task.FromResult(_entries.Count(e => e.Status == WaitlistStatus.Queued));

    public async Task<WaitlistAdmissionResult> TryClaimOrEnqueueAsync(
        string userId,
        string displayName,
        CraftSpecialty specialty,
        AestheticTag aesthetic,
        int preferredPlotId,
        int priorityTier = 0,
        string? behavioralSeedSummary = null)
    {
        var shardId = this.GetPrimaryKeyString();
        await repository.EnsureUserAsync(userId, "local", priorityTier > 0 ? SubscriptionTier.Citizen : SubscriptionTier.Free);

        var neighborhood = GrainFactory.GetGrain<INeighborhoodGrain>(shardId);
        var map = await neighborhood.GetMapSnapshotAsync();

        if (map.OccupiedSeats < map.MaxSeats)
        {
            var maxPerSpecialty = Math.Clamp(options.MaxSeatsPerSpecialty, 1, ShardKeys.MaxSeatsPerSpecialty);
            var specialtyCounts = await neighborhood.GetSpecialtyCountsAsync();
            if (specialtyCounts.TryGetValue(specialty, out var count) && !BlueprintCatalog.IsSpecialtySeatAvailable(count, maxPerSpecialty))
            {
                return new WaitlistAdmissionResult(false, null, null, $"Craft specialty {specialty} is currently full ({maxPerSpecialty}/{maxPerSpecialty}). Choose another specialty.");
            }

            // Use preferred plot if vacant & allowed for the active wave; otherwise pick first vacant allowed plot deterministically
            var targetPlot = map.Plots.FirstOrDefault(p => p.PlotId == preferredPlotId && p.OwnerResidentId is null && options.IsPlotAllowedForClaim(p.PlotId))
                          ?? map.Plots.FirstOrDefault(p => p.OwnerResidentId is null && options.IsPlotAllowedForClaim(p.PlotId));

            if (targetPlot is not null)
            {
                var residentId = $"res-{shardId}-{targetPlot.PlotId:D2}-{Guid.NewGuid().ToString("N")[..8]}";
                var residentGrain = GrainFactory.GetGrain<IResidentAgentGrain>(residentId);

                // Initialize resident record first so PostgreSQL FK on plots.owner_resident_id is satisfied
                var initRes = await residentGrain.InitializeAsync(
                    userId,
                    shardId,
                    targetPlot.PlotId,
                    displayName,
                    specialty,
                    aesthetic,
                    $"Build a {aesthetic} home and collaborate with neighbors.",
                    behavioralSeedSummary);

                if (!initRes.Succeeded)
                {
                    return new WaitlistAdmissionResult(false, null, null, initRes.Message);
                }

                var seatRes = await neighborhood.RegisterResidentSeatAsync(residentId, userId, specialty, targetPlot.PlotId);
                if (seatRes.Succeeded)
                {
                    // If user had a pending waitlist entry, mark claimed
                    var existingIdx = _entries.FindIndex(e => string.Equals(e.UserId, userId, StringComparison.Ordinal));
                    if (existingIdx >= 0)
                    {
                        var claimed = _entries[existingIdx] with { Status = WaitlistStatus.Claimed };
                        _entries[existingIdx] = claimed;
                        await repository.SaveWaitlistEntryAsync(claimed, shardId);
                    }

                    return new WaitlistAdmissionResult(true, residentId, null, $"Seated on plot {targetPlot.PlotId}.");
                }
            }
        }

        // Shard full (51st+ user) -> enqueue atomically in FIFO priority order (FR-01)
        var existingEntry = _entries.FirstOrDefault(e => string.Equals(e.UserId, userId, StringComparison.Ordinal) && e.Status == WaitlistStatus.Queued);
        if (existingEntry is null)
        {
            existingEntry = new WaitlistEntryDto(
                Guid.NewGuid(),
                userId,
                priorityTier,
                WaitlistStatus.Queued,
                InvitedAt: null,
                InviteExpiresAt: null,
                clock.CurrentUtc);

            _entries.Add(existingEntry);
            await repository.SaveWaitlistEntryAsync(existingEntry, null);
        }

        var ordered = _entries
            .Where(e => e.Status == WaitlistStatus.Queued)
            .OrderByDescending(e => e.PriorityTier)
            .ThenBy(e => e.CreatedAt)
            .ToList();

        var position = ordered.FindIndex(e => e.EntryId == existingEntry.EntryId) + 1;
        return new WaitlistAdmissionResult(false, null, position, $"Shard full. Routed to Spectator Mode + Waitlist position #{position}.");
    }

    public async Task<WaitlistEntryDto?> NotifySeatVacatedAsync(long currentTick)
    {
        var shardId = this.GetPrimaryKeyString();
        var next = _entries
            .Where(e => e.Status == WaitlistStatus.Queued)
            .OrderByDescending(e => e.PriorityTier)
            .ThenBy(e => e.CreatedAt)
            .FirstOrDefault();

        if (next is null)
        {
            return null;
        }

        var now = clock.GetUtcAtTick(currentTick);
        var expiresAt = clock.GetUtcAtTick(currentTick + SimulationTimeConstants.WaitlistInviteTtlTicks);
        var invited = next with
        {
            Status = WaitlistStatus.Invited,
            InvitedAt = now,
            InviteExpiresAt = expiresAt
        };

        var idx = _entries.FindIndex(e => e.EntryId == next.EntryId);
        _entries[idx] = invited;
        await repository.SaveWaitlistEntryAsync(invited, shardId);

        await notifications.EmitAsync(new UserNotificationDto(
            Guid.NewGuid(),
            invited.UserId,
            shardId,
            NotificationKind.WaitlistSeatInvite48h,
            $"A Founding Seat Opened in {shardId}!",
            "You are #1 on the waitlist! Claim your vacant residential plot within 48 hours before the invite cascades to the next person.",
            IsRead: false,
            now));

        return invited;
    }

    public async Task<int> SweepExpiredInvitesAsync(long currentTick)
    {
        var shardId = this.GetPrimaryKeyString();
        var now = clock.GetUtcAtTick(currentTick);
        var expiredCount = 0;

        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.Status == WaitlistStatus.Invited && entry.InviteExpiresAt.HasValue && now >= entry.InviteExpiresAt.Value)
            {
                var expired = entry with { Status = WaitlistStatus.Expired };
                _entries[i] = expired;
                await repository.SaveWaitlistEntryAsync(expired, shardId);
                expiredCount++;
            }
        }

        // Cascade each expired invite to the next queued user (FR-11)
        for (var c = 0; c < expiredCount; c++)
        {
            await NotifySeatVacatedAsync(currentTick);
        }

        return expiredCount;
    }
}
