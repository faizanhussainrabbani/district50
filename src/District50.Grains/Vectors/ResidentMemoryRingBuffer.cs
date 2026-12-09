using District50.Contracts;
using District50.Domain.Rules;
using District50.Grains.Persistence;

namespace District50.Grains.Vectors;

public sealed record MemorySearchHit(StoredAgentMemory Memory, double Score);

/// <summary>
/// Per-resident hot-path in-RAM SIMD vector ring buffer (capacity 500 memories x 768 float32 dims).
/// Executes top-K cosine similarity retrieval in sub-millisecond time with zero network roundtrips (FR-04, ADR-002).
/// </summary>
public sealed class ResidentMemoryRingBuffer
{
    private readonly StoredAgentMemory[] _buffer;
    private int _writeIndex;
    private int _count;

    public ResidentMemoryRingBuffer(int capacity = ShardKeys.HotMemoryCacheCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be positive.");
        }

        _buffer = new StoredAgentMemory[capacity];
    }

    public int Count => _count;
    public int Capacity => _buffer.Length;

    public void Hydrate(IEnumerable<StoredAgentMemory> memories)
    {
        ArgumentNullException.ThrowIfNull(memories);
        _writeIndex = 0;
        _count = 0;

        foreach (var memory in memories.OrderBy(m => m.CreatedAt).TakeLast(_buffer.Length))
        {
            Add(memory);
        }
    }

    public void Add(StoredAgentMemory memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        _buffer[_writeIndex] = memory;
        _writeIndex = (_writeIndex + 1) % _buffer.Length;
        if (_count < _buffer.Length)
        {
            _count++;
        }
    }

    public IReadOnlyList<MemorySearchHit> SearchTopK(ReadOnlySpan<float> queryEmbedding, int k = 5)
    {
        if (_count == 0 || k <= 0)
        {
            return [];
        }

        var scored = new List<MemorySearchHit>(_count);
        for (var i = 0; i < _count; i++)
        {
            var mem = _buffer[i];
            if (mem.Embedding.Length != queryEmbedding.Length)
            {
                continue;
            }

            var cosine = AffinityCalculator.CosineSimilarity(queryEmbedding, mem.Embedding);
            var combined = (0.75 * cosine) + (0.25 * Math.Clamp(mem.ImportanceScore, 0.0, 1.0));
            scored.Add(new MemorySearchHit(mem, combined));
        }

        scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));
        return scored.Count <= k ? scored : scored.GetRange(0, k);
    }
}
