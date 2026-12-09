using System.Collections.Frozen;
using District50.Contracts;

namespace District50.Domain.Grid;

public enum TileKind
{
    Greenbelt,
    Road,
    SideYard,
    Plot,
    Landmark,
    Park,
    MuseumPark
}

public sealed record PlotFootprint(
    int PlotId,
    int Row,
    int Col,
    int X,
    int Y,
    int Width,
    int Height,
    string StreetName)
{
    public int CenterX => X + (Width / 2);
    public int CenterY => Y + (Height / 2);

    public bool ContainsTile(int x, int y) =>
        x >= X && x < X + Width && y >= Y && y < Y + Height;
}

public sealed record LandmarkZoneDefinition(
    string ZoneId,
    int X,
    int Y,
    int Width,
    int Height,
    bool UnlockedAtLaunch)
{
    public int CenterX => X + (Width / 2);
    public int CenterY => Y + (Height / 2);

    public bool ContainsTile(int x, int y) =>
        x >= X && x < X + Width && y >= Y && y < Y + Height;
}

public sealed record RoadSegmentDefinition(
    string RoadSegmentId,
    string StreetLabel,
    IReadOnlyList<int> BorderingPlotIds);

/// <summary>
/// Canonical 100x100 neighborhood grid geometry and graph topology (docs/06-GAME-RULES-AND-ECONOMY.md §6.3).
/// </summary>
public static class NeighborhoodGrid
{
    public const int PlotWidth = 7;
    public const int PlotHeight = 7;
    public const int LandmarkWidth = 10;
    public const int LandmarkHeight = 10;
    public const int MinDistrictPlots = 4;
    public const int MaxDistrictPlots = 15;
    public const int LandmarkProximityManhattanThreshold = 25;
    public const int CompletedLandmarksRequiredToUnlockBonusZones = 4;

    private static readonly int[] ColumnOriginsX = [8, 16, 25, 33, 42, 50, 59, 67, 76, 84];
    private static readonly int[] RowOriginsY = [13, 22, 44, 53, 75];
    private static readonly string[] RowStreetNames =
    [
        "Maple Lane",
        "Birch Street",
        "Market Row",
        "Cedar Terrace",
        "Orchard Way"
    ];

    public static IReadOnlyList<PlotFootprint> Plots { get; }
    public static IReadOnlyList<LandmarkZoneDefinition> LandmarkZones { get; }
    public static IReadOnlyList<RoadSegmentDefinition> RoadSegments { get; }

    private static readonly FrozenDictionary<int, PlotFootprint> PlotById;
    private static readonly FrozenDictionary<string, LandmarkZoneDefinition> LandmarkById;
    private static readonly FrozenDictionary<string, RoadSegmentDefinition> RoadSegmentById;
    private static readonly FrozenDictionary<int, IReadOnlyList<RoadSegmentDefinition>> RoadsByPlotId;

    static NeighborhoodGrid()
    {
        var plots = new List<PlotFootprint>(ShardKeys.MaxSeatsPerShard);
        for (var row = 0; row < RowOriginsY.Length; row++)
        {
            for (var col = 0; col < ColumnOriginsX.Length; col++)
            {
                var plotId = (row * 10) + col + 1;
                plots.Add(new PlotFootprint(
                    plotId,
                    row,
                    col,
                    ColumnOriginsX[col],
                    RowOriginsY[row],
                    PlotWidth,
                    PlotHeight,
                    RowStreetNames[row]));
            }
        }

        Plots = plots.AsReadOnly();
        PlotById = plots.ToFrozenDictionary(p => p.PlotId);

        var landmarks = new List<LandmarkZoneDefinition>
        {
            new("LM-1", 12, 32, LandmarkWidth, LandmarkHeight, UnlockedAtLaunch: true),
            new("LM-2", 44, 32, LandmarkWidth, LandmarkHeight, UnlockedAtLaunch: true),
            new("LM-3", 77, 32, LandmarkWidth, LandmarkHeight, UnlockedAtLaunch: true),
            new("LM-4", 12, 63, LandmarkWidth, LandmarkHeight, UnlockedAtLaunch: true),
            new("LM-5", 44, 63, LandmarkWidth, LandmarkHeight, UnlockedAtLaunch: true),
            new("LM-6", 77, 63, LandmarkWidth, LandmarkHeight, UnlockedAtLaunch: true),
            new("LM-7", 44, 1, LandmarkWidth, LandmarkHeight, UnlockedAtLaunch: false),
            new("LM-8", 44, 86, LandmarkWidth, LandmarkHeight, UnlockedAtLaunch: false)
        };

        LandmarkZones = landmarks.AsReadOnly();
        LandmarkById = landmarks.ToFrozenDictionary(l => l.ZoneId, StringComparer.Ordinal);

        var segments = new List<RoadSegmentDefinition>(35);
        for (var pair = 0; pair < 5; pair++)
        {
            var leftCol = pair * 2;
            var rightCol = leftCol + 1;
            var blockNum = pair + 1;

            // North Ring Road (Row 0 north edge)
            segments.Add(new RoadSegmentDefinition(
                $"road-nr-b{blockNum}",
                "North Ring Road",
                [1 + leftCol, 1 + rightCol]));

            // Street 1 (between Row 0 and Row 1)
            segments.Add(new RoadSegmentDefinition(
                $"road-s1-b{blockNum}",
                "Street 1",
                [1 + leftCol, 1 + rightCol, 11 + leftCol, 11 + rightCol]));

            // North Civic Promenade (Row 1 south edge)
            segments.Add(new RoadSegmentDefinition(
                $"road-np-b{blockNum}",
                "North Civic Promenade",
                [11 + leftCol, 11 + rightCol]));

            // Mid-North Street (Row 2 north edge)
            segments.Add(new RoadSegmentDefinition(
                $"road-mn-b{blockNum}",
                "Mid-North Street",
                [21 + leftCol, 21 + rightCol]));

            // Mid-South Street (between Row 2 and Row 3)
            segments.Add(new RoadSegmentDefinition(
                $"road-s2-b{blockNum}",
                "Mid-South Street",
                [21 + leftCol, 21 + rightCol, 31 + leftCol, 31 + rightCol]));

            // South Civic Promenade (Row 3 south edge)
            segments.Add(new RoadSegmentDefinition(
                $"road-sp-b{blockNum}",
                "South Civic Promenade",
                [31 + leftCol, 31 + rightCol]));

            // South Street (Row 4 north edge)
            segments.Add(new RoadSegmentDefinition(
                $"road-s4-b{blockNum}",
                "South Street",
                [41 + leftCol, 41 + rightCol]));
        }

        RoadSegments = segments.AsReadOnly();
        RoadSegmentById = segments.ToFrozenDictionary(r => r.RoadSegmentId, StringComparer.Ordinal);

        var plotRoadMap = new Dictionary<int, List<RoadSegmentDefinition>>(ShardKeys.MaxSeatsPerShard);
        for (var p = ShardKeys.MinPlotId; p <= ShardKeys.MaxPlotId; p++)
        {
            plotRoadMap[p] = [];
        }

        foreach (var seg in segments)
        {
            foreach (var p in seg.BorderingPlotIds)
            {
                plotRoadMap[p].Add(seg);
            }
        }

        RoadsByPlotId = plotRoadMap.ToFrozenDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<RoadSegmentDefinition>)kvp.Value.AsReadOnly());
    }

    public static bool IsValidPlotId(int plotId) => PlotById.ContainsKey(plotId);

    public static PlotFootprint GetPlot(int plotId)
    {
        if (!PlotById.TryGetValue(plotId, out var footprint))
        {
            throw new ArgumentOutOfRangeException(nameof(plotId), plotId, $"Plot ID must be between {ShardKeys.MinPlotId} and {ShardKeys.MaxPlotId}.");
        }

        return footprint;
    }

    public static bool TryGetPlot(int plotId, out PlotFootprint? footprint) =>
        PlotById.TryGetValue(plotId, out footprint);

    public static LandmarkZoneDefinition GetLandmarkZone(string landmarkZoneId)
    {
        if (!LandmarkById.TryGetValue(landmarkZoneId, out var zone))
        {
            throw new ArgumentException($"Unknown landmark zone '{landmarkZoneId}'.", nameof(landmarkZoneId));
        }

        return zone;
    }

    public static bool TryGetLandmarkZone(string landmarkZoneId, out LandmarkZoneDefinition? zone) =>
        LandmarkById.TryGetValue(landmarkZoneId, out zone);

    public static bool IsLandmarkZoneUnlocked(string landmarkZoneId, int completedLandmarkCount)
    {
        if (!LandmarkById.TryGetValue(landmarkZoneId, out var zone))
        {
            return false;
        }

        return zone.UnlockedAtLaunch || completedLandmarkCount >= CompletedLandmarksRequiredToUnlockBonusZones;
    }

    public static bool TryGetRoadSegment(string roadSegmentId, out RoadSegmentDefinition? segment) =>
        RoadSegmentById.TryGetValue(roadSegmentId, out segment);

    public static IReadOnlyList<RoadSegmentDefinition> GetRoadSegmentsBorderingPlot(int plotId)
    {
        if (!RoadsByPlotId.TryGetValue(plotId, out var segments))
        {
            throw new ArgumentOutOfRangeException(nameof(plotId), plotId, $"Plot ID must be between {ShardKeys.MinPlotId} and {ShardKeys.MaxPlotId}.");
        }

        return segments;
    }

    /// <summary>
    /// Direct adjacency per §6.3: same row with |c1 - c2| == 1, or same column across a residential lane (0&lt;-&gt;1 or 2&lt;-&gt;3).
    /// </summary>
    public static bool AreDirectlyAdjacent(int plotA, int plotB)
    {
        if (plotA == plotB || !PlotById.TryGetValue(plotA, out var a) || !PlotById.TryGetValue(plotB, out var b))
        {
            return false;
        }

        if (a.Row == b.Row && Math.Abs(a.Col - b.Col) == 1)
        {
            return true;
        }

        if (a.Col == b.Col)
        {
            return (a.Row == 0 && b.Row == 1)
                || (a.Row == 1 && b.Row == 0)
                || (a.Row == 2 && b.Row == 3)
                || (a.Row == 3 && b.Row == 2);
        }

        return false;
    }

    public static IReadOnlyList<int> GetDirectlyAdjacentPlots(int plotId)
    {
        var p = GetPlot(plotId);
        var neighbors = new List<int>(4);

        if (p.Col > 0)
        {
            neighbors.Add(plotId - 1);
        }

        if (p.Col < 9)
        {
            neighbors.Add(plotId + 1);
        }

        if (p.Row == 0)
        {
            neighbors.Add(plotId + 10);
        }
        else if (p.Row == 1)
        {
            neighbors.Add(plotId - 10);
        }
        else if (p.Row == 2)
        {
            neighbors.Add(plotId + 10);
        }
        else if (p.Row == 3)
        {
            neighbors.Add(plotId - 10);
        }

        return neighbors;
    }

    /// <summary>
    /// Validates that plotIds forms a connected component of 4 to 15 unique valid plots.
    /// </summary>
    public static bool IsContiguousDistrict(IReadOnlyCollection<int> plotIds)
    {
        ArgumentNullException.ThrowIfNull(plotIds);
        if (plotIds.Count is < MinDistrictPlots or > MaxDistrictPlots)
        {
            return false;
        }

        var unique = new HashSet<int>(plotIds.Count);
        foreach (var id in plotIds)
        {
            if (!IsValidPlotId(id) || !unique.Add(id))
            {
                return false;
            }
        }

        var visited = new HashSet<int>(unique.Count);
        var queue = new Queue<int>();
        var first = unique.First();
        visited.Add(first);
        queue.Enqueue(first);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var neighbor in GetDirectlyAdjacentPlots(current))
            {
                if (unique.Contains(neighbor) && visited.Add(neighbor))
                {
                    queue.Enqueue(neighbor);
                }
            }
        }

        return visited.Count == unique.Count;
    }

    public static int GetManhattanDistanceToLandmark(int plotId, string landmarkZoneId)
    {
        var plot = GetPlot(plotId);
        var landmark = GetLandmarkZone(landmarkZoneId);
        return Math.Abs(plot.CenterX - landmark.CenterX) + Math.Abs(plot.CenterY - landmark.CenterY);
    }

    public static bool IsWithinLandmarkProximity(int plotId, string landmarkZoneId) =>
        GetManhattanDistanceToLandmark(plotId, landmarkZoneId) <= LandmarkProximityManhattanThreshold;

    public static TileKind GetTileKind(int x, int y)
    {
        if (x is < 0 or >= ShardKeys.GridWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "X coordinate out of 0..99 bounds.");
        }

        if (y is < 0 or >= ShardKeys.GridHeight)
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, "Y coordinate out of 0..99 bounds.");
        }

        foreach (var landmark in LandmarkZones)
        {
            if (landmark.ContainsTile(x, y))
            {
                return TileKind.Landmark;
            }
        }

        foreach (var plot in Plots)
        {
            if (plot.ContainsTile(x, y))
            {
                return TileKind.Plot;
            }
        }

        if (x is <= 5 or >= 93)
        {
            return TileKind.Greenbelt;
        }

        if (y <= 10)
        {
            return TileKind.Greenbelt;
        }

        if (y >= 84)
        {
            return TileKind.MuseumPark;
        }

        if (y is 11 or 12 or 20 or 21 or 29 or 30 or 31 or 42 or 43 or 51 or 52 or 60 or 61 or 62 or 73 or 74 or 82 or 83)
        {
            return TileKind.Road;
        }

        if (x is 6 or 7 or 23 or 24 or 40 or 41 or 57 or 58 or 74 or 75 or 91 or 92)
        {
            return TileKind.Road;
        }

        if (y is (>= 32 and <= 41) or (>= 63 and <= 72))
        {
            return TileKind.Park;
        }

        return TileKind.SideYard;
    }
}
