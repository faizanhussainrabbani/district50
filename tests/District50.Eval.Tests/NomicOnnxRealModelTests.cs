using System.Diagnostics;
using District50.AI.Embeddings;
using District50.AI.Inference;
using District50.Contracts;
using District50.Domain.Rules;
using Xunit;
using Xunit.Abstractions;

namespace District50.Eval.Tests;

/// <summary>
/// Real CPU ONNX integration &amp; semantic quality verification for nomic-embed-text-v1.5 INT8 (P0 / ADR-004).
/// Runs automatically whenever ./models/nomic-embed-text-v1.5/model_quantized.onnx is present on disk.
/// </summary>
[Trait("Category", "RealOnnxEmbeddings")]
public sealed class NomicOnnxRealModelTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RealNomicOnnxModel_ProducesNormalized768DimSemanticEmbeddingsWithinBudget()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var modelPath = Path.Combine(repoRoot, "models", "nomic-embed-text-v1.5", "model_quantized.onnx");
        var vocabPath = Path.Combine(repoRoot, "models", "nomic-embed-text-v1.5", "vocab.txt");

        if (!File.Exists(modelPath) || !File.Exists(vocabPath))
        {
            output.WriteLine($"Skipping real ONNX test — run ./infra/scripts/download-nomic-onnx.sh to fetch {modelPath}");
            return;
        }

        var options = new SelfHostedAiOptions
        {
            OnnxEmbeddingModelPath = modelPath,
            OnnxEmbeddingVocabPath = vocabPath
        };

        using var embedder = new NomicOnnxEmbedder(options);

        // Warm up ONNX session
        var warmup = await embedder.EmbedAsync("District 50 cedar pavilion garden courtyard", EmbeddingKind.Document);
        Assert.Equal(ShardKeys.EmbeddingDimensions, warmup.Length);

        var samples = new[]
        {
            ("cedar", "Minimalist timber wooden cabin with sunlit cedar courtyard and quiet pine garden"),
            ("wood", "Peaceful Scandinavian wood house surrounded by trees and timber decks"),
            ("neon", "Loud cyberpunk retro neon nightclub plaza with bass speakers and flashing strobe lights"),
            ("cafe", "Cozy neighborhood corner cafe serving espresso with warm stone patio seating")
        };

        var vectors = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var latenciesMs = new List<double>();

        foreach (var (key, text) in samples)
        {
            var sw = Stopwatch.StartNew();
            var vec = await embedder.EmbedAsync(text, EmbeddingKind.Document);
            sw.Stop();
            latenciesMs.Add(sw.Elapsed.TotalMilliseconds);

            Assert.Equal(ShardKeys.EmbeddingDimensions, vec.Length);
            var norm = Math.Sqrt(vec.Sum(v => (double)v * v));
            Assert.InRange(norm, 0.99, 1.01);
            vectors[key] = vec;
        }

        // Query embedding with search_query: prefix (asymmetric Nomic retrieval)
        var qSw = Stopwatch.StartNew();
        var queryVec = await embedder.EmbedAsync("quiet wooden timber house near trees", EmbeddingKind.Query);
        qSw.Stop();
        latenciesMs.Add(qSw.Elapsed.TotalMilliseconds);

        var simWood = AffinityCalculator.CosineSimilarity(vectors["cedar"], vectors["wood"]);
        var simNeon = AffinityCalculator.CosineSimilarity(vectors["cedar"], vectors["neon"]);
        var queryToWood = AffinityCalculator.CosineSimilarity(queryVec, vectors["wood"]);
        var queryToNeon = AffinityCalculator.CosineSimilarity(queryVec, vectors["neon"]);

        latenciesMs.Sort();
        var p50 = latenciesMs[latenciesMs.Count / 2];
        var p95 = latenciesMs[Math.Clamp((int)Math.Ceiling(0.95 * latenciesMs.Count) - 1, 0, latenciesMs.Count - 1)];

        output.WriteLine($"Real CPU ONNX nomic-embed-text-v1.5 INT8 verified:");
        output.WriteLine($"  cos(cedar, wood)  = {simWood:F4} vs cos(cedar, neon) = {simNeon:F4}");
        output.WriteLine($"  query -> wood     = {queryToWood:F4} vs query -> neon  = {queryToNeon:F4}");
        output.WriteLine($"  CPU latency       = P50 {p50:F2} ms, P95 {p95:F2} ms");

        Assert.True(simWood > simNeon + 0.10, $"Expected semantic clustering: wood ({simWood:F4}) >> neon ({simNeon:F4})");
        Assert.True(queryToWood > queryToNeon + 0.10, $"Expected asymmetric query match: wood ({queryToWood:F4}) >> neon ({queryToNeon:F4})");
        Assert.True(p95 < 250.0, $"CPU ONNX P95 {p95:F2} ms unexpectedly slow.");
    }
}
