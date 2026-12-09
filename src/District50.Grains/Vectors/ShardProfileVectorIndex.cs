using District50.Domain.Rules;
using District50.Grains.Persistence;

namespace District50.Grains.Vectors;

public sealed record NeighborAffinityMatch(string ResidentId, double AffinityScore);

/// <summary>
/// Shard-level in-RAM profile vector index (50 residents x 2 x 768 float32 = ~300 KB/shard).
/// Computes blind neighbor compatibility inside INeighborhoodGrain without 49-way grain fan-out
/// and keeps private_match_vec strictly server-internal (FR-04, ADR-002).
/// </summary>
internal sealed class ShardProfileVectorIndex
{
    private readonly Dictionary<string, ResidentPrivateVectors> _vectorsByResident = new(StringComparer.Ordinal);

    public int Count => _vectorsByResident.Count;

    public void Upsert(string residentId, ResidentPrivateVectors vectors)
    {
        _vectorsByResident[residentId] = vectors;
    }

    public bool Remove(string residentId) => _vectorsByResident.Remove(residentId);

    public double ComputeBlindAffinity(string residentA, string residentB, double interactionScore)
    {
        if (!_vectorsByResident.TryGetValue(residentA, out var vecA)
            || !_vectorsByResident.TryGetValue(residentB, out var vecB))
        {
            return 0.0;
        }

        return AffinityCalculator.ComputeAffinity(
            vecA.TasteVec,
            vecB.TasteVec,
            vecA.PrivateMatchVec,
            vecB.PrivateMatchVec,
            interactionScore);
    }

    public IReadOnlyList<NeighborAffinityMatch> FindTopCompatibleNeighbors(
        string residentId,
        IReadOnlyDictionary<string, double>? interactionScoresByTarget = null,
        int topK = 5)
    {
        if (!_vectorsByResident.TryGetValue(residentId, out var selfVec) || topK <= 0)
        {
            return [];
        }

        var matches = new List<NeighborAffinityMatch>(_vectorsByResident.Count);
        foreach (var (otherId, otherVec) in _vectorsByResident)
        {
            if (string.Equals(otherId, residentId, StringComparison.Ordinal))
            {
                continue;
            }

            var interaction = interactionScoresByTarget is not null
                && interactionScoresByTarget.TryGetValue(otherId, out var score)
                ? score
                : 0.0;

            var affinity = AffinityCalculator.ComputeAffinity(
                selfVec.TasteVec,
                otherVec.TasteVec,
                selfVec.PrivateMatchVec,
                otherVec.PrivateMatchVec,
                interaction);

            matches.Add(new NeighborAffinityMatch(otherId, affinity));
        }

        matches.Sort(static (a, b) => b.AffinityScore.CompareTo(a.AffinityScore));
        return matches.Count <= topK ? matches : matches.GetRange(0, topK);
    }
}
