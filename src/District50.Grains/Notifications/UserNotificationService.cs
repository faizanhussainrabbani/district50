using System.Collections.Concurrent;
using District50.Contracts.Models;
using Microsoft.Extensions.Logging;

namespace District50.Grains.Notifications;

/// <summary>
/// Delivers resident lifecycle alerts (Day 10/14/19/21 inactivity, Waitlist 48h seat invites,
/// pending human decision cards, and landmark completion notices — FR-07, FR-09, FR-11).
/// </summary>
public interface IUserNotificationSink
{
    Task EmitAsync(UserNotificationDto notification, CancellationToken ct = default);
    IReadOnlyList<UserNotificationDto> GetNotificationsForUser(string userId, int limit = 30);
    bool MarkRead(string userId, Guid notificationId);
}

public sealed class InMemoryUserNotificationSink(ILogger<InMemoryUserNotificationSink> logger) : IUserNotificationSink
{
    private const int MaxStoredPerUser = 100;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<UserNotificationDto>> _byUser = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, byte> _readIds = new();

    public Task EmitAsync(UserNotificationDto notification, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var queue = _byUser.GetOrAdd(notification.UserId, _ => new ConcurrentQueue<UserNotificationDto>());
        queue.Enqueue(notification);

        while (queue.Count > MaxStoredPerUser && queue.TryDequeue(out _))
        {
        }

        GrainsLog.NotificationDispatched(logger, notification.UserId, notification.Kind, notification.Title);
        return Task.CompletedTask;
    }

    public IReadOnlyList<UserNotificationDto> GetNotificationsForUser(string userId, int limit = 30)
    {
        if (string.IsNullOrWhiteSpace(userId) || !_byUser.TryGetValue(userId, out var queue))
        {
            return [];
        }

        return queue
            .ToArray()
            .Reverse()
            .Take(Math.Clamp(limit, 1, MaxStoredPerUser))
            .Select(n => _readIds.ContainsKey(n.NotificationId) ? n with { IsRead = true } : n)
            .ToArray();
    }

    public bool MarkRead(string userId, Guid notificationId)
    {
        if (string.IsNullOrWhiteSpace(userId) || !_byUser.TryGetValue(userId, out var queue))
        {
            return false;
        }

        if (!queue.Any(n => n.NotificationId == notificationId))
        {
            return false;
        }

        _readIds[notificationId] = 1;
        return true;
    }
}
