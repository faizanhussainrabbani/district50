using District50.AI.Inference;
using District50.Contracts;
using District50.Contracts.Inference;
using District50.Domain.Rules;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace District50.AI.Embeddings;

/// <summary>
/// Locked-in self-hosted CPU ONNX embedder for nomic-embed-text-v1.5 (INT8 quantized, 768 dims, ADR-004).
/// Runs strictly on CPU so 100% of GPU VRAM stays available for Gemma 4 decoding and KV prefix caching.
/// Applies mandatory "search_document: " and "search_query: " task prefixes and L2-normalizes outputs.
/// </summary>
public sealed class NomicOnnxEmbedder : ITextEmbedder, IDisposable
{
    public const string DocumentPrefix = "search_document: ";
    public const string QueryPrefix = "search_query: ";

    private readonly InferenceSession _session;
    private readonly WordPieceTokenizer _tokenizer;
    private readonly bool _expectsTokenTypeIds;
    private readonly string _outputName;
    private bool _disposed;

    public NomicOnnxEmbedder(SelfHostedAiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!File.Exists(options.OnnxEmbeddingModelPath))
        {
            throw new FileNotFoundException(
                $"CPU ONNX embedding model not found at '{options.OnnxEmbeddingModelPath}'. Run ./infra/scripts/download-nomic-onnx.sh to fetch nomic-embed-text-v1.5 INT8 weights.",
                options.OnnxEmbeddingModelPath);
        }

        _tokenizer = WordPieceTokenizer.FromVocabFile(options.OnnxEmbeddingVocabPath);

        using var sessionOptions = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Max(1, options.OnnxIntraOpThreads),
            InterOpNumThreads = 1
        };

        _session = new InferenceSession(options.OnnxEmbeddingModelPath, sessionOptions);
        _expectsTokenTypeIds = _session.InputMetadata.ContainsKey("token_type_ids");
        _outputName = _session.OutputMetadata.ContainsKey("last_hidden_state")
            ? "last_hidden_state"
            : _session.OutputMetadata.Keys.First();
    }

    public static string ApplyTaskPrefix(string text, EmbeddingKind kind) =>
        (kind == EmbeddingKind.Document ? DocumentPrefix : QueryPrefix) + (text ?? string.Empty);

    public Task<float[]> EmbedAsync(string text, EmbeddingKind kind, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        var prefixed = ApplyTaskPrefix(text, kind);
        var sequence = _tokenizer.Encode(prefixed);
        var seqLen = sequence.InputIds.Length;

        var inputIdsTensor = new DenseTensor<long>(sequence.InputIds, [1, seqLen]);
        var attentionTensor = new DenseTensor<long>(sequence.AttentionMask, [1, seqLen]);

        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIdsTensor),
            NamedOnnxValue.CreateFromTensor("attention_mask", attentionTensor)
        };

        if (_expectsTokenTypeIds)
        {
            var typeIdsTensor = new DenseTensor<long>(sequence.TokenTypeIds, [1, seqLen]);
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", typeIdsTensor));
        }

        using var results = _session.Run(inputs);
        var output = results.First(r => string.Equals(r.Name, _outputName, StringComparison.Ordinal));
        var tensor = output.AsTensor<float>();

        float[] normalized;
        if (tensor.Dimensions.Length == 3)
        {
            var hiddenSize = tensor.Dimensions[2];
            if (hiddenSize != ShardKeys.EmbeddingDimensions)
            {
                throw new InvalidOperationException($"Expected {ShardKeys.EmbeddingDimensions}-dim embedding output, got {hiddenSize}.");
            }

            var flat = tensor is DenseTensor<float> dense ? dense.Buffer.Span : tensor.ToArray().AsSpan();
            normalized = MeanPoolAndNormalize(flat, sequence.AttentionMask, hiddenSize);
        }
        else if (tensor.Dimensions.Length == 2 && tensor.Dimensions[1] == ShardKeys.EmbeddingDimensions)
        {
            var flat = tensor is DenseTensor<float> dense ? dense.Buffer.Span : tensor.ToArray().AsSpan();
            normalized = AffinityCalculator.NormalizeL2(flat);
        }
        else
        {
            throw new InvalidOperationException($"Unexpected ONNX output tensor rank {tensor.Dimensions.Length}.");
        }

        return Task.FromResult(normalized);
    }

    /// <summary>
    /// Computes attention-masked mean pooling across [seqLen, hiddenSize] followed by L2 normalization.
    /// </summary>
    public static float[] MeanPoolAndNormalize(
        ReadOnlySpan<float> tokenHiddenStates,
        ReadOnlySpan<long> attentionMask,
        int hiddenSize)
    {
        if (hiddenSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(hiddenSize), hiddenSize, "Hidden size must be positive.");
        }

        var seqLen = attentionMask.Length;
        if (tokenHiddenStates.Length != seqLen * hiddenSize)
        {
            throw new ArgumentException($"Hidden states length {tokenHiddenStates.Length} does not match seqLen({seqLen}) * hiddenSize({hiddenSize}).");
        }

        var pooled = new float[hiddenSize];
        var activeTokens = 0;

        for (var t = 0; t < seqLen; t++)
        {
            if (attentionMask[t] <= 0)
            {
                continue;
            }

            activeTokens++;
            var offset = t * hiddenSize;
            for (var d = 0; d < hiddenSize; d++)
            {
                pooled[d] += tokenHiddenStates[offset + d];
            }
        }

        if (activeTokens > 0)
        {
            var inv = 1.0f / activeTokens;
            for (var d = 0; d < hiddenSize; d++)
            {
                pooled[d] *= inv;
            }
        }

        return AffinityCalculator.NormalizeL2(pooled);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _session.Dispose();
            _disposed = true;
        }
    }
}
