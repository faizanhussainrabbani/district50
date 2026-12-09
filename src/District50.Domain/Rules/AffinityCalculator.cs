using System.Numerics;
using District50.Contracts;

namespace District50.Domain.Rules;

/// <summary>
/// Deterministic blind affinity scoring &amp; Stage 0/1/2 progression (docs/06-GAME-RULES-AND-ECONOMY.md §6.6).
/// Uses hardware-accelerated Vector&lt;float&gt; SIMD (NEON/AVX2) with zero external dependencies.
/// </summary>
public static class AffinityCalculator
{
    public const double TasteWeight = 0.40;
    public const double PrivateMatchWeight = 0.30;
    public const double InteractionWeight = 0.30;

    public const double TradeOrRoadRatifiedDelta = 0.15;
    public const double CovenantCoRatifiedDelta = 0.25;
    public const double ProposalRejectedOrVetoedDelta = -0.15;

    public const double Stage1SparkAffinityThreshold = 0.45;
    public const double IncomingProposalMinAffinityThreshold = -0.30;

    /// <summary>
    /// Computes SIMD-accelerated cosine similarity in [-1.0, +1.0]; returns 0.0 for zero-norm vectors.
    /// </summary>
    public static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
        {
            throw new ArgumentException($"Vector dimension mismatch: {a.Length} vs {b.Length}.");
        }

        if (a.IsEmpty)
        {
            return 0.0;
        }

        double dot = 0.0;
        double normA = 0.0;
        double normB = 0.0;

        var i = 0;
        if (Vector.IsHardwareAccelerated && a.Length >= Vector<float>.Count)
        {
            var vDot = Vector<float>.Zero;
            var vNormA = Vector<float>.Zero;
            var vNormB = Vector<float>.Zero;
            var width = Vector<float>.Count;

            for (; i <= a.Length - width; i += width)
            {
                var va = new Vector<float>(a.Slice(i, width));
                var vb = new Vector<float>(b.Slice(i, width));
                vDot += va * vb;
                vNormA += va * va;
                vNormB += vb * vb;
            }

            dot = Vector.Sum(vDot);
            normA = Vector.Sum(vNormA);
            normB = Vector.Sum(vNormB);
        }

        for (; i < a.Length; i++)
        {
            var va = a[i];
            var vb = b[i];
            dot += va * vb;
            normA += va * va;
            normB += vb * vb;
        }

        if (normA <= 1e-12 || normB <= 1e-12)
        {
            return 0.0;
        }

        return Math.Clamp(dot / (Math.Sqrt(normA) * Math.Sqrt(normB)), -1.0, 1.0);
    }

    /// <summary>
    /// L2-normalizes an embedding vector into a new float array (returns zero array if input norm is zero).
    /// </summary>
    public static float[] NormalizeL2(ReadOnlySpan<float> input)
    {
        var output = new float[input.Length];
        double normSq = 0.0;
        for (var i = 0; i < input.Length; i++)
        {
            normSq += input[i] * input[i];
        }

        if (normSq <= 1e-12)
        {
            return output;
        }

        var invNorm = (float)(1.0 / Math.Sqrt(normSq));
        for (var i = 0; i < input.Length; i++)
        {
            output[i] = input[i] * invNorm;
        }

        return output;
    }

    public static double ClampInteractionScore(double rawScore) =>
        Math.Clamp(rawScore, -1.0, 1.0);

    public static double ApplyInteractionDelta(double currentInteractionScore, double delta) =>
        ClampInteractionScore(currentInteractionScore + delta);

    /// <summary>
    /// Computes blind server-side affinity score in [-1.0, +1.0].
    /// </summary>
    public static double ComputeAffinity(
        ReadOnlySpan<float> tasteVecA,
        ReadOnlySpan<float> tasteVecB,
        ReadOnlySpan<float> privateMatchVecA,
        ReadOnlySpan<float> privateMatchVecB,
        double interactionScore)
    {
        var tasteSim = CosineSimilarity(tasteVecA, tasteVecB);
        var privateSim = CosineSimilarity(privateMatchVecA, privateMatchVecB);
        var clampedInteraction = ClampInteractionScore(interactionScore);

        var score = (TasteWeight * tasteSim)
                  + (PrivateMatchWeight * privateSim)
                  + (InteractionWeight * clampedInteraction);

        return Math.Clamp(score, -1.0, 1.0);
    }

    public static SocialStage DetermineSocialStage(
        double affinityScore,
        int completedTradesOrRoadsCount,
        bool shareCompletedLandmark)
    {
        if (shareCompletedLandmark)
        {
            return SocialStage.HumanCoOwners;
        }

        if (affinityScore >= Stage1SparkAffinityThreshold && completedTradesOrRoadsCount >= 1)
        {
            return SocialStage.SparkAndCoProposal;
        }

        return SocialStage.Acquaintance;
    }
}
