using System.Diagnostics;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Silo.Auth;
using District50.Silo.Infrastructure;
using District50.Silo.Moderation;
using District50.Silo.Telemetry;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Orleans;

namespace District50.Silo.Hubs;

/// <summary>
/// Real-time SignalR (MessagePack) hub dedicated to the 50 authenticated residents &amp; Stage 2 landmark chats.
/// Enforces verified JWT identity (Context.User) on all resident mutations and human-only landmark chat (FR-09).
/// Read-only public spectators consume Cloudflare CDN-cached HTTP endpoints instead (ADR-004, FR-10).
/// Strictly obeys NFR-01: zero LLM calls on any hub method.
/// </summary>
[Authorize]
public sealed class NeighborhoodHub(
    IGrainFactory grainFactory,
    ChatModerationService moderation,
    LiveNeighborhoodCoordinator? coordinator = null,
    NeighborhoodStoryEngine? storyEngine = null) : Hub
{
    public Task JoinShardAsync(string shardId) =>
        Groups.AddToGroupAsync(Context.ConnectionId, $"shard:{shardId}");

    public async Task<MapSnapshotDto> GetMapSnapshotAsync(string shardId)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var grain = grainFactory.GetGrain<INeighborhoodGrain>(shardId);
            return await grain.GetMapSnapshotAsync();
        }
        finally
        {
            District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "hub.map_snapshot"));
        }
    }

    public async Task<ResidentSnapshotDto> GetResidentSnapshotAsync(string residentId)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var grain = grainFactory.GetGrain<IResidentAgentGrain>(residentId);
            var snapshot = await grain.GetSnapshotAsync();
            EnsureCallerOwnsResident(snapshot);
            return snapshot;
        }
        finally
        {
            District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "hub.resident_snapshot"));
        }
    }

    public async Task<IReadOnlyList<HumanEscalationDto>> GetPendingEscalationsAsync(string residentId)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var grain = grainFactory.GetGrain<IResidentAgentGrain>(residentId);
            var snapshot = await grain.GetSnapshotAsync();
            EnsureCallerOwnsResident(snapshot);
            return await grain.GetPendingEscalationsAsync();
        }
        finally
        {
            District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "hub.pending_escalations"));
        }
    }

    public async Task<CommandResult> RecordCheckinAsync(string residentId)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var grain = grainFactory.GetGrain<IResidentAgentGrain>(residentId);
            var snapshot = await grain.GetSnapshotAsync();
            if (!CallerOwnsResident(snapshot))
            {
                return CommandResult.Fail("FORBIDDEN", "Authenticated user does not own this resident.");
            }

            return await grain.RecordHumanCheckinAsync();
        }
        finally
        {
            District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "hub.record_checkin"));
        }
    }

    public async Task<CommandResult> SubmitDirectiveAsync(string residentId, string rawDirectiveText)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var grain = grainFactory.GetGrain<IResidentAgentGrain>(residentId);
            var snapshot = await grain.GetSnapshotAsync();
            if (!CallerOwnsResident(snapshot))
            {
                return CommandResult.Fail("FORBIDDEN", "Authenticated user does not own this resident.");
            }

            var result = await grain.SubmitHumanDirectiveAsync(rawDirectiveText, DirectiveKind.DailySteering);
            if (result.Succeeded)
            {
                // Fire-and-forget async Gemma 4 steering reaction + barter follow-through (strictly non-blocking NFR-01!)
                storyEngine?.QueueSteeringReaction(snapshot, rawDirectiveText);
                coordinator?.QueueDirectiveBarterFollowUp(snapshot, rawDirectiveText);
            }

            return result;
        }
        finally
        {
            District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "hub.submit_directive"));
        }
    }

    public async Task<CommandResult> ResolveEscalationAsync(string residentId, Guid escalationId, EscalationStatus decision, string? resolutionJson = null)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var grain = grainFactory.GetGrain<IResidentAgentGrain>(residentId);
            var snapshot = await grain.GetSnapshotAsync();
            if (!CallerOwnsResident(snapshot))
            {
                return CommandResult.Fail("FORBIDDEN", "Authenticated user does not own this resident.");
            }

            var pending = await grain.GetPendingEscalationsAsync();
            var matching = pending.FirstOrDefault(e => e.EscalationId == escalationId);
            var result = await grain.ResolveEscalationAsync(escalationId, decision, resolutionJson);

            if (result.Succeeded && matching is not null)
            {
                if (decision == EscalationStatus.Approved && coordinator is not null)
                {
                    await coordinator.TryLaunchLandmarkFromDecisionCardAsync(matching.ShardId, residentId, matching);
                }

                if (storyEngine is not null)
                {
                    var outcomeMsg = await storyEngine.ApplyDilemmaConsequenceAsync(matching.ShardId, snapshot, matching, decision);
                    return new CommandResult(true, null, outcomeMsg);
                }
            }

            return result;
        }
        finally
        {
            District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "hub.resolve_escalation"));
        }
    }

    public Task JoinLandmarkRoomAsync(string shardId, string landmarkZoneId) =>
        Groups.AddToGroupAsync(Context.ConnectionId, ShardKeys.LandmarkKey(shardId, landmarkZoneId));

    public async Task<IReadOnlyList<LandmarkChatMessageDto>> GetLandmarkChatHistoryAsync(string shardId, string landmarkZoneId, string requestingUserId)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // Strictly derive verified human user ID from JWT claims (ignore spoofed client parameter!)
            var verifiedUserId = District50AuthService.GetVerifiedUserId(Context.User) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(verifiedUserId))
            {
                return [];
            }

            _ = requestingUserId; // kept in signature for wire compatibility; never trusted for identity
            var key = ShardKeys.LandmarkKey(shardId, landmarkZoneId);
            var landmark = grainFactory.GetGrain<ILandmarkGrain>(key);
            var messages = await landmark.GetRecentChatMessagesAsync(verifiedUserId, 50);
            return messages.Where(m => !moderation.IsMuted(verifiedUserId, m.SenderUserId)).ToArray();
        }
        finally
        {
            District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "hub.landmark_chat_history"));
        }
    }

    public async Task<CommandResult> PostLandmarkChatMessageAsync(string shardId, string landmarkZoneId, string authenticatedHumanUserId, string body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            // Strictly derive verified human identity from signed JWT claims (FR-09)
            var verifiedUserId = District50AuthService.GetVerifiedUserId(Context.User);
            if (string.IsNullOrWhiteSpace(verifiedUserId))
            {
                return CommandResult.Fail("UNAUTHENTICATED", "Verified human JWT session is required.");
            }

            if (!string.IsNullOrWhiteSpace(authenticatedHumanUserId)
                && !string.Equals(authenticatedHumanUserId, verifiedUserId, StringComparison.Ordinal))
            {
                return CommandResult.Fail("IDENTITY_MISMATCH", "Cannot post as another user.");
            }

            var modCheck = moderation.ValidateBeforePost(verifiedUserId, body);
            if (!modCheck.Succeeded)
            {
                return modCheck;
            }

            var key = ShardKeys.LandmarkKey(shardId, landmarkZoneId);
            var landmark = grainFactory.GetGrain<ILandmarkGrain>(key);
            var result = await landmark.PostHumanChatMessageAsync(verifiedUserId, body);
            if (result.Succeeded)
            {
                await Clients.Group(key).SendAsync(
                    "LandmarkChatMessage",
                    shardId,
                    landmarkZoneId,
                    verifiedUserId,
                    body,
                    DateTimeOffset.UtcNow);
            }

            return result;
        }
        finally
        {
            District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "hub.landmark_chat"));
        }
    }

    private bool CallerOwnsResident(ResidentSnapshotDto snapshot)
    {
        var verifiedUserId = District50AuthService.GetVerifiedUserId(Context.User);
        return !string.IsNullOrWhiteSpace(verifiedUserId)
               && string.Equals(snapshot.UserId, verifiedUserId, StringComparison.Ordinal);
    }

    private void EnsureCallerOwnsResident(ResidentSnapshotDto snapshot)
    {
        if (!CallerOwnsResident(snapshot))
        {
            throw new HubException("Forbidden: authenticated user does not own the requested resident.");
        }
    }
}
