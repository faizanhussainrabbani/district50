using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Threading.Channels;
using Dapper;
using District50.Contracts;
using District50.Contracts.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace District50.Grains.Notifications;

public sealed class NotificationDeliveryOptions
{
    /// <summary>
    /// Optional outbound webhook URL (Discord / Slack / custom JSON endpoint) for Day 10/14/19/21
    /// inactivity alerts, Waitlist 48h seat invites, and Landmark completions (FR-11).
    /// Dispatched asynchronously via bounded background channel so fast-path latency is never impacted.
    /// </summary>
    public string? WebhookUrl { get; set; }

    /// <summary>
    /// Optional per-user private webhook overrides (keyed by userId) so playtesters receive
    /// personal notifications in private channels without cross-tester leakage.
    /// </summary>
    public Dictionary<string, string> UserWebhookUrls { get; set; } = new(StringComparer.Ordinal);

    public string? ResolveWebhookUrl(string userId)
    {
        if (!string.IsNullOrWhiteSpace(userId)
            && UserWebhookUrls.TryGetValue(userId, out var userUrl)
            && !string.IsNullOrWhiteSpace(userUrl))
        {
            return userUrl;
        }

        return string.IsNullOrWhiteSpace(WebhookUrl) ? null : WebhookUrl;
    }

    public bool HasAnyWebhookConfigured =>
        !string.IsNullOrWhiteSpace(WebhookUrl)
        || UserWebhookUrls.Values.Any(v => !string.IsNullOrWhiteSpace(v));
}

/// <summary>
/// Non-blocking outbound webhook dispatcher for FR-11 lifecycle alerts.
/// </summary>
public sealed partial class WebhookNotificationDispatcher(
    NotificationDeliveryOptions options,
    ILogger<WebhookNotificationDispatcher> logger) : BackgroundService
{
    private readonly Channel<UserNotificationDto> _channel = Channel.CreateBounded<UserNotificationDto>(
        new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    public void Enqueue(UserNotificationDto notification)
    {
        if (options.ResolveWebhookUrl(notification.UserId) is null)
        {
            return;
        }

        _channel.Writer.TryWrite(notification);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.HasAnyWebhookConfigured)
        {
            return;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(stoppingToken))
            {
                var targetUrl = options.ResolveWebhookUrl(item.UserId);
                if (string.IsNullOrWhiteSpace(targetUrl))
                {
                    continue;
                }

                try
                {
                    // Payload shape compatible with Discord (`content`) + generic JSON webhooks
                    var payload = new
                    {
                        content = $"**[District 50 · {item.ShardId}]** `{item.Kind}` for `{item.UserId}`: **{item.Title}** — {item.Body}",
                        notification = item
                    };

                    using var resp = await http.PostAsJsonAsync(targetUrl, payload, stoppingToken);
                    if (!resp.IsSuccessStatusCode)
                    {
                        LogWebhookNonSuccess(logger, (int)resp.StatusCode, item.Kind);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogWebhookFailed(logger, ex, item.Kind);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification webhook returned HTTP {StatusCode} for {Kind}.")]
    private static partial void LogWebhookNonSuccess(ILogger logger, int statusCode, NotificationKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed delivering notification webhook for {Kind}.")]
    private static partial void LogWebhookFailed(ILogger logger, Exception ex, NotificationKind kind);
}

/// <summary>
/// Durable PostgreSQL-backed implementation of IUserNotificationSink with hot in-memory read cache
/// and non-blocking outbound webhook dispatch (ADR-002, FR-11).
/// </summary>
public sealed class PostgresUserNotificationSink(
    NpgsqlDataSource dataSource,
    WebhookNotificationDispatcher webhookDispatcher,
    ILogger<PostgresUserNotificationSink> logger) : IUserNotificationSink
{
    private readonly ConcurrentDictionary<string, List<UserNotificationDto>> _cache = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public async Task EmitAsync(UserNotificationDto notification, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await conn.ExecuteAsync(
            """
            INSERT INTO user_notifications (notification_id, user_id, shard_id, kind, title, body, is_read, created_at)
            VALUES (@NotificationId, @UserId, @ShardId, @Kind, @Title, @Body, @IsRead, @CreatedAt)
            ON CONFLICT (notification_id) DO NOTHING;
            """,
            new
            {
                notification.NotificationId,
                notification.UserId,
                notification.ShardId,
                Kind = notification.Kind.ToString(),
                notification.Title,
                notification.Body,
                notification.IsRead,
                notification.CreatedAt
            });

        lock (_lock)
        {
            var list = _cache.GetOrAdd(notification.UserId, _ => []);
            list.Insert(0, notification);
            if (list.Count > 100)
            {
                list.RemoveRange(100, list.Count - 100);
            }
        }

        webhookDispatcher.Enqueue(notification);
        GrainsLog.NotificationDispatched(logger, notification.UserId, notification.Kind, notification.Title);
    }

    public IReadOnlyList<UserNotificationDto> GetNotificationsForUser(string userId, int limit = 30)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return [];
        }

        var clamped = Math.Clamp(limit, 1, 100);
        using var conn = dataSource.OpenConnection();
        var rows = conn.Query<NotificationRow>(
            """
            SELECT notification_id AS NotificationId,
                   user_id AS UserId,
                   shard_id AS ShardId,
                   kind AS Kind,
                   title AS Title,
                   body AS Body,
                   is_read AS IsRead,
                   created_at AS CreatedAt
            FROM user_notifications
            WHERE user_id = @UserId
            ORDER BY created_at DESC
            LIMIT @Limit;
            """,
            new { UserId = userId, Limit = clamped });

        return rows.Select(r => new UserNotificationDto(
            r.NotificationId,
            r.UserId,
            r.ShardId,
            Enum.TryParse<NotificationKind>(r.Kind, ignoreCase: true, out var k) ? k : NotificationKind.DecisionCardPending,
            r.Title,
            r.Body,
            r.IsRead,
            r.CreatedAt)).ToArray();
    }

    public bool MarkRead(string userId, Guid notificationId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        using var conn = dataSource.OpenConnection();
        var updated = conn.Execute(
            """
            UPDATE user_notifications
            SET is_read = TRUE
            WHERE user_id = @UserId AND notification_id = @NotificationId;
            """,
            new { UserId = userId, NotificationId = notificationId });

        return updated > 0;
    }

    private sealed class NotificationRow
    {
        public Guid NotificationId { get; set; }
        public string UserId { get; set; } = string.Empty;
        public string ShardId { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public bool IsRead { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }
}
