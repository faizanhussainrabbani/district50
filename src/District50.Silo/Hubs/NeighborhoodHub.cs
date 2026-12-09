using System.Diagnostics;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Silo.Infrastructure;
using District50.Silo.Moderation;
using District50.Silo.Telemetry;
using Microsoft.AspNetCore.SignalR;
using Orleans;

namespace District50.Silo.Hubs;

/// <summary>
/// Real-time SignalR (MessagePack) hub dedicated to the 50 authenticated residents &amp; Stage 2 landmark chats.
/// Read-only public spectators consume Cloudflare CDN-cached HTTP endpoints instead (ADR-004, FR-10).
/// Strictly obeys NFR-01: zero LLM calls on any hub method.
/// </summary>
public sealed class NeighborhoodHub(
    IGrainFactory grainFactory,
    ChatModerationService moderation,
    LiveNeighborhoodCoordinator? coordinator = null) : Hub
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
            return await grain.GetSnapshotAsync();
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
            return await grain.SubmitHumanDirectiveAsync(rawDirectiveText, DirectiveKind.DailySteering);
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
            var pending = await grain.GetPendingEscalationsAsync();
            var matching = pending.FirstOrDefault(e => e.EscalationId == escalationId);
            var result = await grain.ResolveEscalationAsync(escalationId, decision, resolutionJson);

            if (result.Succeeded
                && decision == EscalationStatus.Approved
                && matching is not null
                && coordinator is not null)
            {
                await coordinator.TryLaunchLandmarkFromDecisionCardAsync(matching.ShardId, residentId, matching);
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
            var key = ShardKeys.LandmarkKey(shardId, landmarkZoneId);
            var landmark = grainFactory.GetGrain<ILandmarkGrain>(key);
            var messages = await landmark.GetRecentChatMessagesAsync(requestingUserId, 50);
            return messages.Where(m => !moderation.IsMuted(requestingUserId, m.SenderUserId)).ToArray();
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
            var modCheck = moderation.ValidateBeforePost(authenticatedHumanUserId, body);
            if (!modCheck.Succeeded)
            {
                return modCheck;
            }

            var key = ShardKeys.LandmarkKey(shardId, landmarkZoneId);
            var landmark = grainFactory.GetGrain<ILandmarkGrain>(key);
            var result = await landmark.PostHumanChatMessageAsync(authenticatedHumanUserId, body);
            if (result.Succeeded)
            {
                await Clients.Group(key).SendAsync(
                    "LandmarkChatMessage",
                    shardId,
                    landmarkZoneId,
                    authenticatedHumanUserId,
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
}
