using District50.Contracts;
using District50.Domain.Rules;

namespace District50.HeadlessSim.Simulation;

public enum CohortProfile
{
    Balanced,
    PolarizedConflict,
    QuietCozy
}

public sealed record SyntheticPersona(
    string UserId,
    string DisplayName,
    int PreferredPlotId,
    CraftSpecialty Specialty,
    AestheticTag Aesthetic,
    double SocialEnergy,
    double ConflictTolerance,
    int MaxNoiseTolerance,
    double MinGreenPreference,
    double HumanCheckinReliability,
    string StandingOrder,
    float[] TasteVec,
    float[] PrivateMatchVec);

/// <summary>
/// Generates deterministic 50-resident synthetic cohorts with balanced Craft Specialties (10 each)
/// and varied personality/aesthetic profiles for Phase 3 emergent validation (FR-12).
/// </summary>
public static class SyntheticPersonaCatalog
{
    private static readonly string[] FirstNames =
    [
        "Ada", "Bram", "Cora", "Dax", "Elin", "Finn", "Gale", "Hana", "Ivan", "Juno",
        "Kael", "Lina", "Milo", "Nora", "Omar", "Pia", "Quin", "Rhea", "Sora", "Theo",
        "Uma", "Vance", "Wren", "Xena", "Yuki", "Zane", "Aria", "Bryn", "Cyrus", "Dara",
        "Ezra", "Freya", "Gabe", "Hope", "Iris", "Joel", "Kira", "Liam", "Maya", "Nico",
        "Opal", "Paul", "Rory", "Sage", "Tess", "Uri", "Vera", "Wade", "Yara", "Zara"
    ];

    public static IReadOnlyList<SyntheticPersona> GenerateCohort(int count, int seed, CohortProfile profile)
    {
        var rng = new Random(seed);
        var specialties = Enum.GetValues<CraftSpecialty>();
        var personas = new List<SyntheticPersona>(count);

        for (var i = 0; i < count; i++)
        {
            var plotId = i + 1;
            var row = i / 10;
            var specialty = specialties[i % specialties.Length];
            var aesthetic = SelectAesthetic(row, i, profile, rng);

            var (noiseTol, greenPref, socialEnergy, conflictTol) = profile switch
            {
                CohortProfile.PolarizedConflict => aesthetic is AestheticTag.RetroNeon or AestheticTag.NeoBrutalist
                    ? (rng.Next(6, 10), 0.1 + (rng.NextDouble() * 0.2), 0.65 + (rng.NextDouble() * 0.30), 0.55 + (rng.NextDouble() * 0.35))
                    : (rng.Next(2, 4), 0.45 + (rng.NextDouble() * 0.30), 0.35 + (rng.NextDouble() * 0.45), 0.20 + (rng.NextDouble() * 0.35)),

                CohortProfile.QuietCozy => (
                    rng.Next(2, 5),
                    0.45 + (rng.NextDouble() * 0.30),
                    0.40 + (rng.NextDouble() * 0.45),
                    0.15 + (rng.NextDouble() * 0.30)),

                _ => aesthetic is AestheticTag.RetroNeon or AestheticTag.NeoBrutalist
                    ? (rng.Next(5, 9), 0.15 + (rng.NextDouble() * 0.25), 0.55 + (rng.NextDouble() * 0.35), 0.40 + (rng.NextDouble() * 0.40))
                    : (rng.Next(2, 5), 0.40 + (rng.NextDouble() * 0.30), 0.40 + (rng.NextDouble() * 0.45), 0.25 + (rng.NextDouble() * 0.35))
            };

            var reliability = 0.72 + (rng.NextDouble() * 0.26);
            var standingOrder = BuildStandingOrder(aesthetic, noiseTol, greenPref);
            var tasteVec = BuildArchetypeVector(aesthetic, greenPref, noiseTol, rng);
            var privateVec = BuildPrivateCompatibilityVector(socialEnergy, conflictTol, rng);

            personas.Add(new SyntheticPersona(
                $"sim-user-{plotId:D2}",
                $"{FirstNames[i % FirstNames.Length]}-{plotId:D2}",
                plotId,
                specialty,
                aesthetic,
                socialEnergy,
                conflictTol,
                noiseTol,
                greenPref,
                reliability,
                standingOrder,
                tasteVec,
                privateVec));
        }

        return personas;
    }

    private static AestheticTag SelectAesthetic(int row, int index, CohortProfile profile, Random rng)
    {
        if (profile == CohortProfile.QuietCozy)
        {
            return (index % 2 == 0) ? AestheticTag.GardenCottage : AestheticTag.MinimalistTimber;
        }

        // Seed subtle street-culture tendencies with intentional misfits so plot swaps & zoning debates emerge organically
        if (rng.NextDouble() < 0.22)
        {
            return (AestheticTag)rng.Next(4);
        }

        return row switch
        {
            0 or 1 => (index % 2 == 0) ? AestheticTag.MinimalistTimber : AestheticTag.GardenCottage,
            2 or 3 => (index % 2 == 0) ? AestheticTag.NeoBrutalist : AestheticTag.RetroNeon,
            _ => (AestheticTag)(index % 4)
        };
    }

    private static string BuildStandingOrder(AestheticTag aesthetic, int noiseTol, double greenPref) =>
        aesthetic switch
        {
            AestheticTag.MinimalistTimber => $"Favor minimalist timber courtyards, keep street noise <= {noiseTol}, trade generously.",
            AestheticTag.GardenCottage => $"Build lush garden cottages with green ratio >= {greenPref:0.0}, resist loud night markets.",
            AestheticTag.NeoBrutalist => "Construct bold architectural terraces, pave boulevards, and co-own civic venues.",
            AestheticTag.RetroNeon => "Champion lively night promenades, rooftop cinemas, and energetic street culture.",
            _ => "Collaborate constructively with neighbors."
        };

    private static float[] BuildArchetypeVector(AestheticTag aesthetic, double greenPref, int noiseTol, Random rng)
    {
        var vec = new float[ShardKeys.EmbeddingDimensions];
        var clusterBase = (int)aesthetic * 64;
        for (var i = 0; i < vec.Length; i++)
        {
            vec[i] = (float)((rng.NextDouble() - 0.5) * 0.15);
        }

        for (var j = 0; j < 64; j++)
        {
            vec[clusterBase + j] += 0.85f;
        }

        vec[300] = (float)greenPref;
        vec[301] = noiseTol / 10.0f;
        return AffinityCalculator.NormalizeL2(vec);
    }

    private static float[] BuildPrivateCompatibilityVector(double socialEnergy, double conflictTol, Random rng)
    {
        var vec = new float[ShardKeys.EmbeddingDimensions];
        for (var i = 0; i < vec.Length; i++)
        {
            vec[i] = (float)((rng.NextDouble() - 0.5) * 0.20);
        }

        var civicBucket = socialEnergy > 0.55 ? 0 : 128;
        for (var j = 0; j < 96; j++)
        {
            vec[civicBucket + j] += 0.65f;
        }

        vec[400] = (float)socialEnergy;
        vec[401] = (float)conflictTol;
        return AffinityCalculator.NormalizeL2(vec);
    }
}
