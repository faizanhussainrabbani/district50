using District50.AI.Embeddings;
using District50.AI.Inference;
using District50.Contracts.Inference;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace District50.AI;

public static class District50AiServiceCollectionExtensions
{
    /// <summary>
    /// Registers the self-hosted Gemma 4 OpenAI-compatible HTTP planner (NFR-03 validated) and optionally
    /// the CPU ONNX nomic-embed-text-v1.5 embedder when ONNX weights are present on disk.
    /// Order-independent: cleanly overrides Phase 1 deterministic mock registrations.
    /// </summary>
    public static IServiceCollection AddDistrict50SelfHostedAi(
        this IServiceCollection services,
        Action<SelfHostedAiOptions>? configure = null,
        bool requireOnnxEmbeddingModel = false)
    {
        var options = new SelfHostedAiOptions();
        configure?.Invoke(options);

        // Enforce NFR-03 at DI registration time (fail fast on any external/cloud LLM endpoint)
        var baseUri = options.ValidateAndGetBaseUri();

        services.Replace(ServiceDescriptor.Singleton(options));
        services.TryAddSingleton<AiInferenceMetricsTracker>();

        services.Replace(ServiceDescriptor.Singleton<IAgentPlanner>(sp =>
        {
            var httpClient = new HttpClient
            {
                BaseAddress = baseUri,
                Timeout = TimeSpan.FromSeconds(Math.Max(2, options.RequestTimeoutSeconds))
            };
            var metrics = sp.GetRequiredService<AiInferenceMetricsTracker>();
            return new Gemma4HttpPlanner(httpClient, options, metrics);
        }));

        var hasOnnxFiles = File.Exists(options.OnnxEmbeddingModelPath) && File.Exists(options.OnnxEmbeddingVocabPath);
        if (hasOnnxFiles || requireOnnxEmbeddingModel)
        {
            services.Replace(ServiceDescriptor.Singleton<ITextEmbedder>(_ => new NomicOnnxEmbedder(options)));
        }

        return services;
    }

    /// <summary>
    /// Activates real local CPU ONNX nomic-embed-text-v1.5 embeddings independently of generative planner mode
    /// whenever the quantized ONNX model and WordPiece vocab.txt are present on disk (ADR-004, NFR-03).
    /// </summary>
    public static bool TryAddDistrict50LocalOnnxEmbeddings(
        this IServiceCollection services,
        string modelPath,
        string vocabPath)
    {
        if (!File.Exists(modelPath) || !File.Exists(vocabPath))
        {
            return false;
        }

        var options = new SelfHostedAiOptions
        {
            OnnxEmbeddingModelPath = modelPath,
            OnnxEmbeddingVocabPath = vocabPath
        };

        services.Replace(ServiceDescriptor.Singleton<ITextEmbedder>(_ => new NomicOnnxEmbedder(options)));
        return true;
    }
}
