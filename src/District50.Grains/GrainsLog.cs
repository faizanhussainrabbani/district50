using Microsoft.Extensions.Logging;

namespace District50.Grains;

internal static partial class GrainsLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Tier-2 write-behind flush encountered an error; continuing.")]
    public static partial void Tier2FlushError(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Inference worker failed for resident {ResidentId}.")]
    public static partial void InferenceWorkerFailed(ILogger logger, Exception ex, string residentId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed delivering deliberation callback to resident {ResidentId}.")]
    public static partial void DeliberationCallbackFailed(ILogger logger, Exception ex, string residentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Shard {ShardId} advancing live tick to {Tick}.")]
    public static partial void AdvancingLiveTick(ILogger logger, string shardId, long tick);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignoring stale deliberation callback {RequestId} for resident {ResidentId}.")]
    public static partial void StaleDeliberationIgnored(ILogger logger, Guid requestId, string residentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected AI action for {ResidentId}: {ErrorCode} - {Reason}.")]
    public static partial void AiActionRejected(ILogger logger, string residentId, string? errorCode, string? reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deliberation watchdog fired for resident {ResidentId} (request {RequestId}); refunding CP and falling back to IDLE_SCOUT.")]
    public static partial void WatchdogTimeoutFired(ILogger logger, string residentId, Guid requestId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Notification dispatched to {UserId} [{Kind}]: {Title}")]
    public static partial void NotificationDispatched(ILogger logger, string userId, District50.Contracts.NotificationKind kind, string title);
}
