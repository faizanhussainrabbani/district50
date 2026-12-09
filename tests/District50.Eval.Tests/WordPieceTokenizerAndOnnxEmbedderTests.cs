using System.Diagnostics;
using District50.AI.Embeddings;
using District50.AI.Inference;
using District50.Contracts;
using District50.Domain.Rules;
using Xunit;
using Xunit.Abstractions;

namespace District50.Eval.Tests;

[Trait("Category", "Embeddings")]
public sealed class WordPieceTokenizerAndOnnxEmbedderTests(ITestOutputHelper output)
{
    [Fact]
    public void WordPieceTokenizer_EncodesKnownSubwordsPunctuationUnknownsAndTruncation()
    {
        var vocab = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["[PAD]"] = 0,
            ["[UNK]"] = 100,
            ["[CLS]"] = 101,
            ["[SEP]"] = 102,
            ["search"] = 200,
            ["_"] = 201,
            ["document"] = 202,
            [":"] = 203,
            ["timber"] = 204,
            ["##craft"] = 205,
            ["cabin"] = 206
        };

        var tokenizer = new WordPieceTokenizer(vocab);
        var encoded = tokenizer.Encode("search_document: Timbercraft cabin unknownword!");

        // [CLS], search, _, document, :, timber, ##craft, cabin, [UNK], [UNK] (!), [SEP]
        Assert.Equal(101, encoded.InputIds[0]);
        Assert.Equal(102, encoded.InputIds[^1]);
        Assert.Contains(204, encoded.InputIds); // timber
        Assert.Contains(205, encoded.InputIds); // ##craft
        Assert.Contains(206, encoded.InputIds); // cabin
        Assert.Contains(100, encoded.InputIds); // unknownword
        Assert.Equal(encoded.InputIds.Length, encoded.AttentionMask.Length);
        Assert.All(encoded.AttentionMask, m => Assert.Equal(1L, m));
        Assert.All(encoded.TokenTypeIds, t => Assert.Equal(0L, t));

        // Enforces max sequence truncation
        var truncated = tokenizer.Encode("timber cabin timber cabin timber cabin", maxSequenceLength: 5);
        Assert.Equal(5, truncated.InputIds.Length);
        Assert.Equal(101, truncated.InputIds[0]);
        Assert.Equal(102, truncated.InputIds[^1]);
    }

    [Fact]
    public void NomicOnnxEmbedder_AppliesTaskPrefixesAndComputesMaskedMeanPoolingWithL2Normalization()
    {
        Assert.Equal("search_document: Maple Lane", NomicOnnxEmbedder.ApplyTaskPrefix("Maple Lane", EmbeddingKind.Document));
        Assert.Equal("search_query: quiet garden", NomicOnnxEmbedder.ApplyTaskPrefix("quiet garden", EmbeddingKind.Query));

        // 3 tokens x 4 dims; token 2 is masked out (attention_mask = 0)
        // Token 0: [2, 0, 0, 0], Token 1: [4, 8, 0, 0], Token 2 (masked): [999, 999, 999, 999]
        // Mean of active tokens (0 & 1) = [3, 4, 0, 0] -> L2 normalized = [0.6, 0.8, 0, 0]
        var hidden = new float[]
        {
            2f, 0f, 0f, 0f,
            4f, 8f, 0f, 0f,
            999f, 999f, 999f, 999f
        };
        var mask = new long[] { 1, 1, 0 };

        var pooled = NomicOnnxEmbedder.MeanPoolAndNormalize(hidden, mask, hiddenSize: 4);
        Assert.Equal(4, pooled.Length);
        Assert.Equal(0.6f, pooled[0], precision: 5);
        Assert.Equal(0.8f, pooled[1], precision: 5);
        Assert.Equal(0.0f, pooled[2], precision: 5);
        Assert.Equal(0.0f, pooled[3], precision: 5);
    }

    [Fact]
    public async Task NomicOnnxEmbedder_LiveCpuOnnxInference_WhenWeightsPresentOnDisk()
    {
        var options = new SelfHostedAiOptions();
        if (!File.Exists(options.OnnxEmbeddingModelPath) || !File.Exists(options.OnnxEmbeddingVocabPath))
        {
            output.WriteLine($"Skipping live ONNX model benchmark (weights not yet downloaded at '{options.OnnxEmbeddingModelPath}').");
            return;
        }

        using var embedder = new NomicOnnxEmbedder(options);
        var sw = Stopwatch.StartNew();
        var doc1 = await embedder.EmbedAsync("Quiet timber courtyard cottage surrounded by pine trees", EmbeddingKind.Document);
        var doc2 = await embedder.EmbedAsync("Loud neon night market arcade venue", EmbeddingKind.Document);
        var query = await embedder.EmbedAsync("peaceful wooden garden house", EmbeddingKind.Query);
        sw.Stop();

        Assert.Equal(ShardKeys.EmbeddingDimensions, doc1.Length);
        Assert.Equal(ShardKeys.EmbeddingDimensions, query.Length);

        var simQuiet = AffinityCalculator.CosineSimilarity(query, doc1);
        var simLoud = AffinityCalculator.CosineSimilarity(query, doc2);
        output.WriteLine($"Live CPU ONNX nomic-embed-text-v1.5 (3 embeds in {sw.ElapsedMilliseconds} ms): sim(quiet)={simQuiet:F4} vs sim(loud)={simLoud:F4}");
        Assert.True(simQuiet > simLoud, $"Expected semantic similarity for quiet timber house ({simQuiet:F4}) > loud neon arcade ({simLoud:F4}).");
    }
}
