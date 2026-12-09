using District50.Contracts;
using District50.Domain.Grid;
using Xunit;

namespace District50.Domain.Tests;

public sealed class NeighborhoodGridTests
{
    [Fact]
    public void Grid_HasFiftyPlotsAndEightLandmarksWithinBoundsAndZeroOverlaps()
    {
        Assert.Equal(50, NeighborhoodGrid.Plots.Count);
        Assert.Equal(8, NeighborhoodGrid.LandmarkZones.Count);

        var occupied = new Dictionary<(int X, int Y), string>();

        foreach (var plot in NeighborhoodGrid.Plots)
        {
            Assert.Equal(7, plot.Width);
            Assert.Equal(7, plot.Height);

            for (var dx = 0; dx < plot.Width; dx++)
            {
                for (var dy = 0; dy < plot.Height; dy++)
                {
                    var x = plot.X + dx;
                    var y = plot.Y + dy;
                    Assert.InRange(x, 0, 99);
                    Assert.InRange(y, 0, 99);
                    Assert.True(occupied.TryAdd((x, y), $"plot-{plot.PlotId}"), $"Tile overlap at ({x},{y})");
                    Assert.Equal(TileKind.Plot, NeighborhoodGrid.GetTileKind(x, y));
                }
            }
        }

        foreach (var lm in NeighborhoodGrid.LandmarkZones)
        {
            Assert.Equal(10, lm.Width);
            Assert.Equal(10, lm.Height);

            for (var dx = 0; dx < lm.Width; dx++)
            {
                for (var dy = 0; dy < lm.Height; dy++)
                {
                    var x = lm.X + dx;
                    var y = lm.Y + dy;
                    Assert.InRange(x, 0, 99);
                    Assert.InRange(y, 0, 99);
                    Assert.True(occupied.TryAdd((x, y), lm.ZoneId), $"Tile overlap at ({x},{y})");
                    Assert.Equal(TileKind.Landmark, NeighborhoodGrid.GetTileKind(x, y));
                }
            }
        }
    }

    [Fact]
    public void Grid_ClassifiesNonPlotTileKindsAndChecksBounds()
    {
        Assert.Equal(TileKind.Greenbelt, NeighborhoodGrid.GetTileKind(0, 0));
        Assert.Equal(TileKind.Greenbelt, NeighborhoodGrid.GetTileKind(95, 50));
        Assert.Equal(TileKind.Road, NeighborhoodGrid.GetTileKind(6, 50));
        Assert.Equal(TileKind.Road, NeighborhoodGrid.GetTileKind(50, 29));
        Assert.Equal(TileKind.SideYard, NeighborhoodGrid.GetTileKind(15, 15));
        Assert.Equal(TileKind.Park, NeighborhoodGrid.GetTileKind(30, 35));
        Assert.Equal(TileKind.MuseumPark, NeighborhoodGrid.GetTileKind(10, 90));

        Assert.Throws<ArgumentOutOfRangeException>(() => NeighborhoodGrid.GetTileKind(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NeighborhoodGrid.GetTileKind(100, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NeighborhoodGrid.GetTileKind(0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => NeighborhoodGrid.GetTileKind(0, 100));
    }

    [Fact]
    public void Grid_EveryPlotBordersAtLeastOneRoadSegment()
    {
        for (var plotId = ShardKeys.MinPlotId; plotId <= ShardKeys.MaxPlotId; plotId++)
        {
            var roads = NeighborhoodGrid.GetRoadSegmentsBorderingPlot(plotId);
            Assert.NotEmpty(roads);
            Assert.All(roads, seg => Assert.Contains(plotId, seg.BorderingPlotIds));
        }

        Assert.True(NeighborhoodGrid.TryGetRoadSegment("road-s1-b1", out var seg));
        Assert.Equal([1, 2, 11, 12], seg!.BorderingPlotIds);
        Assert.False(NeighborhoodGrid.TryGetRoadSegment("road-unknown", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => NeighborhoodGrid.GetRoadSegmentsBorderingPlot(0));
    }

    [Fact]
    public void Grid_DirectAdjacencyRespectsRowsStreetsAndCivicStripBarriers()
    {
        // Same row neighbors
        Assert.True(NeighborhoodGrid.AreDirectlyAdjacent(1, 2));
        Assert.True(NeighborhoodGrid.AreDirectlyAdjacent(2, 1));
        Assert.False(NeighborhoodGrid.AreDirectlyAdjacent(10, 11)); // Row wrap is NOT adjacent

        // Across residential streets (Row 0 <-> Row 1, Row 2 <-> Row 3)
        Assert.True(NeighborhoodGrid.AreDirectlyAdjacent(1, 11));
        Assert.True(NeighborhoodGrid.AreDirectlyAdjacent(21, 31));

        // Across Civic Strips (Row 1 vs Row 2, Row 3 vs Row 4) are NOT directly adjacent
        Assert.False(NeighborhoodGrid.AreDirectlyAdjacent(11, 21));
        Assert.False(NeighborhoodGrid.AreDirectlyAdjacent(31, 41));

        // Self and out-of-range
        Assert.False(NeighborhoodGrid.AreDirectlyAdjacent(5, 5));
        Assert.False(NeighborhoodGrid.AreDirectlyAdjacent(0, 1));
        Assert.False(NeighborhoodGrid.AreDirectlyAdjacent(1, 51));
    }

    [Fact]
    public void Grid_ContiguousDistrictValidation_EnforcesSizeUniquenessAndConnectivity()
    {
        // Valid 2x2 block across Street 1
        Assert.True(NeighborhoodGrid.IsContiguousDistrict([1, 2, 11, 12]));
        // Valid 4-plot row on Orchard Way
        Assert.True(NeighborhoodGrid.IsContiguousDistrict([41, 42, 43, 44]));
        // Valid 15-plot max connected district
        Assert.True(NeighborhoodGrid.IsContiguousDistrict([1, 2, 3, 4, 5, 6, 7, 8, 11, 12, 13, 14, 15, 16, 17]));

        // Too small (< 4) or too large (> 15)
        Assert.False(NeighborhoodGrid.IsContiguousDistrict([1, 2, 3]));
        Assert.False(NeighborhoodGrid.IsContiguousDistrict(Enumerable.Range(1, 16).ToArray()));

        // Duplicates or invalid plot IDs
        Assert.False(NeighborhoodGrid.IsContiguousDistrict([1, 2, 11, 11]));
        Assert.False(NeighborhoodGrid.IsContiguousDistrict([0, 1, 2, 3]));

        // Disconnected across Upper Civic Strip
        Assert.False(NeighborhoodGrid.IsContiguousDistrict([11, 12, 21, 22]));
        // Disconnected gap along same row
        Assert.False(NeighborhoodGrid.IsContiguousDistrict([1, 2, 5, 6]));
    }

    [Fact]
    public void Grid_LandmarkUnlockAndProximityCalculations()
    {
        Assert.True(NeighborhoodGrid.IsLandmarkZoneUnlocked("LM-1", completedLandmarkCount: 0));
        Assert.False(NeighborhoodGrid.IsLandmarkZoneUnlocked("LM-7", completedLandmarkCount: 3));
        Assert.True(NeighborhoodGrid.IsLandmarkZoneUnlocked("LM-7", completedLandmarkCount: 4));
        Assert.True(NeighborhoodGrid.IsLandmarkZoneUnlocked("LM-8", completedLandmarkCount: 4));
        Assert.False(NeighborhoodGrid.IsLandmarkZoneUnlocked("LM-99", completedLandmarkCount: 6));

        // Plot 11 (x=8..14, y=22..28 -> center 11,25) is very close to LM-1 (x=12..21, y=32..41 -> center 17,37) => dist 18 <= 25
        Assert.Equal(18, NeighborhoodGrid.GetManhattanDistanceToLandmark(11, "LM-1"));
        Assert.True(NeighborhoodGrid.IsWithinLandmarkProximity(11, "LM-1"));

        // Plot 50 (east orchard way) is far from LM-1 (west upper plaza)
        Assert.False(NeighborhoodGrid.IsWithinLandmarkProximity(50, "LM-1"));

        Assert.Throws<ArgumentOutOfRangeException>(() => NeighborhoodGrid.GetPlot(51));
        Assert.Throws<ArgumentException>(() => NeighborhoodGrid.GetLandmarkZone("LM-99"));
    }
}
