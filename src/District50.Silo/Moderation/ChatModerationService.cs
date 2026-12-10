using System.Collections.Concurrent;
using Dapper;
using District50.Contracts.Models;
using Npgsql;

namespace District50.Silo.Moderation;

/// <summary>
/// Stage 2 human landmark chat moderation: per-user mute lists, abuse reports,
/// and per-human burst rate limiting (FR-09). Persists to PostgreSQL when NpgsqlDataSource is configured.
/// </summary>
public sealed class ChatModerationService(NpgsqlDataSource? dataSource = null)
{
    private const int MaxMessagesPerMinute = 20;

    private static readonly string[] BlockedTerms =
    [
        "kill yourself",
        "doxx",
        "swat you"
    ];

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _mutesByUser = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _recentPostTimes = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<ChatModerationReportDto> _reports = new();

    public CommandResult ValidateBeforePost(string userId, string body)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return CommandResult.Fail("UNAUTHENTICATED", "Verified human identity is required.");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return CommandResult.Fail("EMPTY_MESSAGE", "Chat message cannot be empty.");
        }

        foreach (var term in BlockedTerms)
        {
            if (body.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return CommandResult.Fail("MODERATION_BLOCKED", "Message violates District 50 community safety rules.");
            }
        }

        var now = DateTimeOffset.UtcNow;
        var window = _recentPostTimes.GetOrAdd(userId, _ => new ConcurrentQueue<DateTimeOffset>());
        while (window.TryPeek(out var oldest) && now - oldest > TimeSpan.FromMinutes(1))
        {
            window.TryDequeue(out _);
        }

        if (window.Count >= MaxMessagesPerMinute)
        {
            return CommandResult.Fail("CHAT_RATE_LIMITED", "Please wait a moment before sending more messages.");
        }

        window.Enqueue(now);
        return CommandResult.Ok();
    }

    public void MuteUser(string userId, string targetUserId)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(targetUserId) || string.Equals(userId, targetUserId, StringComparison.Ordinal))
        {
            return;
        }

        var set = _mutesByUser.GetOrAdd(userId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        set[targetUserId] = 1;

        if (dataSource is not null)
        {
            using var conn = dataSource.OpenConnection();
            conn.Execute(
                """
                INSERT INTO user_mutes (user_id, target_user_id)
                VALUES (@UserId, @TargetUserId)
                ON CONFLICT DO NOTHING;
                """,
                new { UserId = userId, TargetUserId = targetUserId });
        }
    }

    public void UnmuteUser(string userId, string targetUserId)
    {
        if (_mutesByUser.TryGetValue(userId, out var set))
        {
            set.TryRemove(targetUserId, out _);
        }

        if (dataSource is not null)
        {
            using var conn = dataSource.OpenConnection();
            conn.Execute(
                "DELETE FROM user_mutes WHERE user_id = @UserId AND target_user_id = @TargetUserId;",
                new { UserId = userId, TargetUserId = targetUserId });
        }
    }

    public IReadOnlyList<string> GetMutedUsers(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return [];
        }

        HydrateMutesIfNeeded(userId);
        if (!_mutesByUser.TryGetValue(userId, out var set))
        {
            return [];
        }

        return set.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
    }

    public bool IsMuted(string viewerUserId, string senderUserId)
    {
        HydrateMutesIfNeeded(viewerUserId);
        return _mutesByUser.TryGetValue(viewerUserId, out var set) && set.ContainsKey(senderUserId);
    }

    public ChatModerationReportDto SubmitReport(
        string shardId,
        string landmarkZoneId,
        Guid messageId,
        string reporterUserId,
        string targetUserId,
        string reason)
    {
        var report = new ChatModerationReportDto(
            Guid.NewGuid(),
            shardId,
            landmarkZoneId,
            messageId,
            reporterUserId,
            targetUserId,
            string.IsNullOrWhiteSpace(reason) ? "Inappropriate message" : reason.Trim(),
            DateTimeOffset.UtcNow);

        _reports.Enqueue(report);
        while (_reports.Count > 500 && _reports.TryDequeue(out _))
        {
        }

        if (dataSource is not null)
        {
            using var conn = dataSource.OpenConnection();
            conn.Execute(
                """
                INSERT INTO chat_moderation_reports (report_id, shard_id, landmark_zone_id, message_id, reporter_user_id, target_user_id, reason, created_at)
                VALUES (@ReportId, @ShardId, @LandmarkZoneId, @MessageId, @ReporterUserId, @TargetUserId, @Reason, @CreatedAt)
                ON CONFLICT DO NOTHING;
                """,
                report);
        }

        return report;
    }

    public IReadOnlyList<ChatModerationReportDto> GetRecentReports() => _reports.ToArray();

    private void HydrateMutesIfNeeded(string userId)
    {
        if (dataSource is null || string.IsNullOrWhiteSpace(userId) || _mutesByUser.ContainsKey(userId))
        {
            return;
        }

        using var conn = dataSource.OpenConnection();
        var targets = conn.Query<string>("SELECT target_user_id FROM user_mutes WHERE user_id = @UserId;", new { UserId = userId });
        var set = _mutesByUser.GetOrAdd(userId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        foreach (var t in targets)
        {
            set[t] = 1;
        }
    }
}
