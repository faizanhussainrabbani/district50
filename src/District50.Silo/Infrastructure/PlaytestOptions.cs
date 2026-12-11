using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using District50.Contracts;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace District50.Silo.Infrastructure;

internal static partial class PlaytestLog
{
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Playtest:DevRefillCpPerInGameDay is ENABLED (Wave={WaveId}). Use only for solo Wave 0 dry-runs — disable before real multi-day playtests.")]
    public static partial void DevCpRefillPerInGameDayEnabled(ILogger logger, string waveId);
}

/// <summary>
/// Configuration controls for staged real-player playtest waves (Wave 0 dry-run, Wave 1 Triad,
/// Wave 2 Choice, Wave 3 Quarters) without seeded/fake residents.
/// </summary>
public sealed class PlaytestOptions
{
    public string WaveId { get; set; } = "DEV";

    /// <summary>
    /// When false (playtest waves), disables the 4 canned rotating dilemmas so all Decision Cards
    /// originate exclusively from authentic neighborhood events (landmarks, high-value trades, zoning, plot swaps).
    /// </summary>
    public bool ScriptedDilemmas { get; set; } = true;

    /// <summary>
    /// Configurable per-specialty seat cap (default 12 for Founding 50; set to 1 in Wave 1/2, 2 in Wave 3).
    /// </summary>
    public int MaxSeatsPerSpecialty { get; set; } = ShardKeys.MaxSeatsPerSpecialty;

    /// <summary>
    /// Minimum real-world minutes between autonomous CP-spending turns for a Tier-1+ resident in the
    /// background loop (0 = unthrottled dev/test default; 144 = 24h / 10 CP paced across the real day).
    /// </summary>
    public int AgentTurnPacingMinutes { get; set; }

    /// <summary>
    /// Real UTC hour (0..23) at which the daily 10 CP &amp; 3-directive quota rolls over.
    /// </summary>
    public int CpRefillUtcHour { get; set; }

    /// <summary>
    /// Dev / Wave-0 dry-run only: refills CP and directives on each accelerated in-game day rollover
    /// without accelerating real-calendar-day inactivity reclamation.
    /// </summary>
    public bool DevRefillCpPerInGameDay { get; set; }

    /// <summary>
    /// Hides dev buttons in the client UI (e.g. during live multi-human playtests).
    /// </summary>
    public bool HideDevControlsInUi { get; set; }

    /// <summary>
    /// Optional operator-only secret (configured via Playtest__OperatorSessionSecret env var) that authorizes
    /// emergency POST /api/auth/session recovery via the X-Operator-Key header when EnableDevPlaytestControls=false.
    /// </summary>
    public string? OperatorSessionSecret { get; set; }

    public bool IsValidOperatorKey(string? providedKey)
    {
        if (string.IsNullOrWhiteSpace(OperatorSessionSecret) || string.IsNullOrWhiteSpace(providedKey))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(OperatorSessionSecret);
        var providedBytes = Encoding.UTF8.GetBytes(providedKey);
        return expectedBytes.Length == providedBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    /// <summary>
    /// Minimum minutes between Stage 2 chat notifications per landmark room per recipient (default 60).
    /// </summary>
    public int ChatNotificationCooldownMinutes { get; set; } = 60;

    /// <summary>
    /// Optional whitelist of claimable plot IDs for small playtest waves (e.g. [1, 2, 11] for Wave 1).
    /// When null or empty, all 50 plots are open.
    /// </summary>
    public int[]? AllowedPlotIds { get; set; }
}

public sealed record HeartbeatRequestBody(Guid? SessionId);

public sealed record PlaytestSessionSnapshot(
    Guid SessionId,
    string ShardId,
    string WaveId,
    string ResidentId,
    string UserId,
    DateTimeOffset StartedAt,
    DateTimeOffset LastHeartbeatAt,
    int HeartbeatCount);

/// <summary>
/// Fast-path client visibility heartbeat tracker for measuring check-in duration across playtest waves.
/// Persists to PostgreSQL when NpgsqlDataSource is configured, falling back cleanly to in-memory storage.
/// </summary>
public sealed class PlaytestSessionTracker(PlaytestOptions options, NpgsqlDataSource? dataSource = null)
{
    private readonly ConcurrentDictionary<Guid, PlaytestSessionSnapshot> _sessions = new();

    public async Task<PlaytestSessionSnapshot> RecordHeartbeatAsync(
        Guid sessionId,
        string shardId,
        string residentId,
        string userId,
        CancellationToken ct = default)
    {
        var id = sessionId == Guid.Empty ? Guid.NewGuid() : sessionId;
        // Prevent cross-resident session hijacking or tab-switch collision: never mutate another resident's session row.
        if (_sessions.TryGetValue(id, out var existingOwner)
            && (!string.Equals(existingOwner.ResidentId, residentId, StringComparison.Ordinal)
                || !string.Equals(existingOwner.UserId, userId, StringComparison.Ordinal)))
        {
            id = Guid.NewGuid();
        }

        var now = DateTimeOffset.UtcNow;
        var waveId = string.IsNullOrWhiteSpace(options.WaveId) ? "DEV" : options.WaveId;

        var updated = _sessions.AddOrUpdate(
            id,
            _ => new PlaytestSessionSnapshot(id, shardId, waveId, residentId, userId, now, now, 1),
            (_, existing) => string.Equals(existing.ResidentId, residentId, StringComparison.Ordinal)
                             && string.Equals(existing.UserId, userId, StringComparison.Ordinal)
                ? existing with
                {
                    LastHeartbeatAt = now,
                    HeartbeatCount = existing.HeartbeatCount + 1
                }
                : existing);

        if (_sessions.Count > 2048)
        {
            foreach (var staleKey in _sessions.Values
                .OrderBy(s => s.LastHeartbeatAt)
                .Take(_sessions.Count - 1024)
                .Select(s => s.SessionId)
                .ToArray())
            {
                _sessions.TryRemove(staleKey, out _);
            }
        }

        if (dataSource is not null)
        {
            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(ct);
                await conn.ExecuteAsync(
                    """
                    INSERT INTO playtest_sessions
                        (session_id, shard_id, wave_id, resident_id, user_id, started_at, last_heartbeat_at, heartbeat_count)
                    VALUES
                        (@SessionId, @ShardId, @WaveId, @ResidentId, @UserId, @StartedAt, @LastHeartbeatAt, 1)
                    ON CONFLICT (session_id) DO UPDATE SET
                        last_heartbeat_at = EXCLUDED.last_heartbeat_at,
                        heartbeat_count = playtest_sessions.heartbeat_count + 1
                    WHERE playtest_sessions.resident_id = EXCLUDED.resident_id
                      AND playtest_sessions.user_id = EXCLUDED.user_id;
                    """,
                    updated);
            }
            catch
            {
                // Non-fatal: never break playtest check-in flow if metrics table is unavailable.
            }
        }

        return updated;
    }

    public IReadOnlyList<PlaytestSessionSnapshot> GetRecentSessions(string residentId) =>
        _sessions.Values
            .Where(s => string.Equals(s.ResidentId, residentId, StringComparison.Ordinal))
            .OrderByDescending(s => s.LastHeartbeatAt)
            .ToArray();
}
