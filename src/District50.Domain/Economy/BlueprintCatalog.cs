using System.Collections.Frozen;
using District50.Contracts;

namespace District50.Domain.Economy;

public sealed record ResidentialBlueprint(
    string Id,
    int Tier,
    AestheticTag Aesthetic,
    IReadOnlyDictionary<ResourceType, int> Costs,
    int BuildTicks,
    int NoiseLevel,
    double GreenRatio);

public sealed record RoadBlueprint(
    string Id,
    int Tier,
    IReadOnlyDictionary<ResourceType, int> Costs,
    int BuildTicks,
    int AestheticBonus,
    int NoiseDelta,
    double GreenDelta,
    bool RequiresNoiseCovenantCheck);

public sealed record LandmarkBlueprint(
    string Id,
    int MinCoOwners,
    int MaxCoOwners,
    int MinDistinctSpecialties,
    IReadOnlyDictionary<ResourceType, int> Costs,
    int BuildTicks,
    int NoiseLevel,
    double GreenRatio);

/// <summary>
/// Canonical District 50 specialty economy &amp; blueprint definitions (docs/06-GAME-RULES-AND-ECONOMY.md §6.4–§6.5).
/// </summary>
public static class BlueprintCatalog
{
    public const int SpecialtyScarcityBadgeThreshold = 8;
    public const int WelcomeKitOwnResourceQty = 12;
    public const int WelcomeKitOtherResourceQty = 6;
    public const int PassiveProductionUnitsPerCycle = 1;
    public const int NightPromenadeMinAllowedNoiseCap = 5;

    public static IReadOnlyList<ResidentialBlueprint> ResidentialBlueprints { get; }
    public static IReadOnlyList<RoadBlueprint> RoadBlueprints { get; }
    public static IReadOnlyList<LandmarkBlueprint> LandmarkBlueprints { get; }

    private static readonly FrozenDictionary<string, ResidentialBlueprint> ResidentialById;
    private static readonly FrozenDictionary<string, RoadBlueprint> RoadById;
    private static readonly FrozenDictionary<string, LandmarkBlueprint> LandmarkById;

    static BlueprintCatalog()
    {
        var residential = new List<ResidentialBlueprint>
        {
            // Tier 1 (16 ticks = 4h)
            new("RES_T1_TIMBER_CABIN", 1, AestheticTag.MinimalistTimber, Cost((ResourceType.Timber, 10), (ResourceType.Stone, 4)), 16, 1, 0.4),
            new("RES_T1_GARDEN_STUDIO", 1, AestheticTag.GardenCottage, Cost((ResourceType.Flora, 10), (ResourceType.Timber, 4)), 16, 1, 0.6),
            new("RES_T1_BRUTALIST_LOFT", 1, AestheticTag.NeoBrutalist, Cost((ResourceType.Stone, 10), (ResourceType.TransitKit, 4)), 16, 2, 0.2),
            new("RES_T1_NEON_POD", 1, AestheticTag.RetroNeon, Cost((ResourceType.Acoustics, 10), (ResourceType.TransitKit, 4)), 16, 3, 0.1),

            // Tier 2 (32 ticks = 8h)
            new("RES_T2_COURTYARD_HOUSE", 2, AestheticTag.MinimalistTimber, Cost((ResourceType.Timber, 20), (ResourceType.Stone, 12), (ResourceType.Flora, 12)), 32, 2, 0.5),
            new("RES_T2_GREENHOUSE_VILLA", 2, AestheticTag.GardenCottage, Cost((ResourceType.Flora, 20), (ResourceType.Timber, 12), (ResourceType.Stone, 12)), 32, 1, 0.7),
            new("RES_T2_TERRACE_MONOLITH", 2, AestheticTag.NeoBrutalist, Cost((ResourceType.Stone, 20), (ResourceType.TransitKit, 12), (ResourceType.Acoustics, 12)), 32, 3, 0.2),
            new("RES_T2_ARCADE_TOWNHOUSE", 2, AestheticTag.RetroNeon, Cost((ResourceType.Acoustics, 20), (ResourceType.TransitKit, 12), (ResourceType.Timber, 12)), 32, 5, 0.1),

            // Tier 3 (48 ticks = 12h)
            new("RES_T3_CEDAR_PAVILION", 3, AestheticTag.MinimalistTimber, Cost((ResourceType.Timber, 30), (ResourceType.Stone, 20), (ResourceType.Flora, 20), (ResourceType.TransitKit, 10)), 48, 2, 0.6),
            new("RES_T3_BOTANICAL_MANOR", 3, AestheticTag.GardenCottage, Cost((ResourceType.Flora, 30), (ResourceType.Timber, 20), (ResourceType.Stone, 20), (ResourceType.Acoustics, 10)), 48, 2, 0.8),
            new("RES_T3_GALLERY_TOWER", 3, AestheticTag.NeoBrutalist, Cost((ResourceType.Stone, 30), (ResourceType.TransitKit, 20), (ResourceType.Acoustics, 20), (ResourceType.Flora, 10)), 48, 4, 0.3),
            new("RES_T3_SYNTH_ATELIER", 3, AestheticTag.RetroNeon, Cost((ResourceType.Acoustics, 30), (ResourceType.TransitKit, 20), (ResourceType.Timber, 20), (ResourceType.Stone, 10)), 48, 6, 0.2)
        };

        var roads = new List<RoadBlueprint>
        {
            new("ROAD_T0_DIRT", 0, Cost(), 0, AestheticBonus: 0, NoiseDelta: 0, GreenDelta: 0.0, RequiresNoiseCovenantCheck: false),
            new("ROAD_T1_COBBLESTONE", 1, Cost((ResourceType.Stone, 12), (ResourceType.TransitKit, 12)), 16, AestheticBonus: 5, NoiseDelta: 0, GreenDelta: 0.0, RequiresNoiseCovenantCheck: false),
            new("ROAD_T2_GARDEN_WALK", 2, Cost((ResourceType.Flora, 16), (ResourceType.Stone, 12), (ResourceType.TransitKit, 12)), 24, AestheticBonus: 10, NoiseDelta: -1, GreenDelta: 0.1, RequiresNoiseCovenantCheck: false),
            new("ROAD_T2_NIGHT_PROMENADE", 2, Cost((ResourceType.Acoustics, 16), (ResourceType.TransitKit, 12), (ResourceType.Timber, 12)), 24, AestheticBonus: 10, NoiseDelta: 2, GreenDelta: 0.0, RequiresNoiseCovenantCheck: true)
        };

        var landmarks = new List<LandmarkBlueprint>
        {
            new("LM_CORNER_CAFE", 3, 5, 3, Cost((ResourceType.Timber, 24), (ResourceType.Stone, 20), (ResourceType.Acoustics, 20), (ResourceType.Flora, 12)), 48, 4, 0.3),
            new("LM_ROOFTOP_CINEMA", 3, 5, 3, Cost((ResourceType.Stone, 20), (ResourceType.Acoustics, 28), (ResourceType.TransitKit, 20), (ResourceType.Timber, 12)), 48, 6, 0.1),
            new("LM_MUSIC_PAVILION", 3, 5, 3, Cost((ResourceType.Timber, 24), (ResourceType.Acoustics, 32), (ResourceType.Flora, 16), (ResourceType.TransitKit, 12)), 64, 7, 0.4),
            new("LM_BOTANICAL_CONSERVATORY", 3, 5, 3, Cost((ResourceType.Timber, 20), (ResourceType.Stone, 16), (ResourceType.Flora, 36), (ResourceType.TransitKit, 12)), 64, 1, 0.9),
            new("LM_NEIGHBORHOOD_COURT", 4, 5, 3, Cost((ResourceType.Stone, 28), (ResourceType.TransitKit, 20), (ResourceType.Acoustics, 16), (ResourceType.Flora, 16)), 64, 5, 0.3),
            new("LM_NIGHT_MARKET_HALL", 4, 5, 4, Cost((ResourceType.Timber, 24), (ResourceType.Stone, 24), (ResourceType.Acoustics, 24), (ResourceType.TransitKit, 24)), 72, 8, 0.1)
        };

        ResidentialBlueprints = residential.AsReadOnly();
        RoadBlueprints = roads.AsReadOnly();
        LandmarkBlueprints = landmarks.AsReadOnly();

        ResidentialById = residential.ToFrozenDictionary(b => b.Id, StringComparer.Ordinal);
        RoadById = roads.ToFrozenDictionary(b => b.Id, StringComparer.Ordinal);
        LandmarkById = landmarks.ToFrozenDictionary(b => b.Id, StringComparer.Ordinal);
    }

    public static ResourceType GetProducedResource(CraftSpecialty specialty) => specialty switch
    {
        CraftSpecialty.Timbercraft => ResourceType.Timber,
        CraftSpecialty.Masonry => ResourceType.Stone,
        CraftSpecialty.Landscaping => ResourceType.Flora,
        CraftSpecialty.AcousticsVenues => ResourceType.Acoustics,
        CraftSpecialty.UrbanLogistics => ResourceType.TransitKit,
        _ => throw new ArgumentOutOfRangeException(nameof(specialty), specialty, "Unknown craft specialty.")
    };

    public static bool IsSpecialtySeatAvailable(int currentCountInShard, int maxSeatsPerSpecialty = ShardKeys.MaxSeatsPerSpecialty) =>
        maxSeatsPerSpecialty > 0 && currentCountInShard >= 0 && currentCountInShard < maxSeatsPerSpecialty;

    public static bool ShouldShowSpecialtyScarcityBadge(int currentCountInShard, int maxSeatsPerSpecialty = ShardKeys.MaxSeatsPerSpecialty)
    {
        var threshold = Math.Min(SpecialtyScarcityBadgeThreshold, Math.Max(1, maxSeatsPerSpecialty));
        return currentCountInShard >= 0 && currentCountInShard < threshold;
    }

    public static bool TryGetResidential(string blueprintId, out ResidentialBlueprint? blueprint) =>
        ResidentialById.TryGetValue(blueprintId, out blueprint);

    public static bool TryGetRoad(string blueprintId, out RoadBlueprint? blueprint) =>
        RoadById.TryGetValue(blueprintId, out blueprint);

    public static bool TryGetLandmark(string blueprintId, out LandmarkBlueprint? blueprint) =>
        LandmarkById.TryGetValue(blueprintId, out blueprint);

    public static string GetLandmarkDisplayName(string? blueprintId) => blueprintId switch
    {
        "LM_CORNER_CAFE" => "Corner Café",
        "LM_ROOFTOP_CINEMA" => "Rooftop Cinema",
        "LM_MUSIC_PAVILION" => "Music Pavilion",
        "LM_BOTANICAL_CONSERVATORY" => "Botanical Conservatory",
        "LM_NEIGHBORHOOD_COURT" => "Neighborhood Court",
        "LM_NIGHT_MARKET_HALL" => "Night Market Hall",
        null or "" => "Communal Landmark",
        _ => blueprintId
    };

    /// <summary>
    /// Computes effective cost for residential construction: full cost for next tier upgrade,
    /// or 50% (rounded up) for a same-tier aesthetic rebuild (§6.5).
    /// </summary>
    public static IReadOnlyDictionary<ResourceType, int> GetEffectiveResidentialCost(
        ResidentialBlueprint target,
        int currentPlotTier)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Tier == currentPlotTier && currentPlotTier > 0)
        {
            return target.Costs.ToDictionary(
                kvp => kvp.Key,
                kvp => (kvp.Value + 1) / 2);
        }

        return target.Costs;
    }

    private static FrozenDictionary<ResourceType, int> Cost(params (ResourceType Resource, int Qty)[] entries)
    {
        var dict = new Dictionary<ResourceType, int>(entries.Length);
        foreach (var (resource, qty) in entries)
        {
            dict[resource] = qty;
        }

        return dict.ToFrozenDictionary();
    }
}
