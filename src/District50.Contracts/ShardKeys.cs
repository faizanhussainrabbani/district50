namespace District50.Contracts;

/// <summary>
/// Canonical Orleans grain key conventions and domain boundary constants from docs/06-GAME-RULES-AND-ECONOMY.md.
/// </summary>
public static class ShardKeys
{
    public const string DefaultShardId = "district-01";
    public const int GridWidth = 100;
    public const int GridHeight = 100;
    public const int MaxSeatsPerShard = 50;
    public const int MinPlotId = 1;
    public const int MaxPlotId = 50;
    public const int MaxSeatsPerSpecialty = 12;
    public const int TicksPerDay = 96;
    public const int TickDurationMinutes = 15;
    public const int MaxCivicEnergy = 10;
    public const int MaxDailyDirectives = 3;
    public const int MaxDailyRecaps = 1;
    public const int MaxDailyInferencesPerResident = 14;
    public const int MaxInventoryPerResource = 100;
    public const int EmbeddingDimensions = 768;
    public const int HotMemoryCacheCapacity = 500;
    public const string DefaultEmbeddingModelVersion = "nomic-embed-text-v1.5-int8";

    public static readonly IReadOnlyList<string> AllLandmarkZoneIds =
    [
        "LM-1", "LM-2", "LM-3", "LM-4", "LM-5", "LM-6", "LM-7", "LM-8"
    ];

    public static string PlotKey(string shardId, int plotId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        if (plotId is < MinPlotId or > MaxPlotId)
        {
            throw new ArgumentOutOfRangeException(nameof(plotId), plotId, $"Plot ID must be between {MinPlotId} and {MaxPlotId}.");
        }

        return $"{shardId}:{plotId}";
    }

    public static string LandmarkKey(string shardId, string landmarkZoneId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(landmarkZoneId);
        if (!AllLandmarkZoneIds.Contains(landmarkZoneId, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown landmark zone ID '{landmarkZoneId}'.", nameof(landmarkZoneId));
        }

        return $"{shardId}:{landmarkZoneId}";
    }
}
