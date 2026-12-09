using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Inference;
using District50.Contracts.Models;
using District50.Grains.Inference;
using Orleans;
using Orleans.Concurrency;

namespace District50.Grains.Grains;

/// <summary>
/// Centralized stateless worker gateway and bounded priority queue to self-hosted Gemma 4 &amp; CPU ONNX embeddings.
/// EnqueueDeliberationAsync returns immediately (&lt; 2 ms) so resident grains never block on GPU inference (ADR-001).
/// </summary>
[StatelessWorker(maxLocalWorkers: 8)]
internal sealed class InferencePoolGrain(
    InferenceDispatcher dispatcher,
    IAgentPlanner planner,
    ITextEmbedder embedder) : Grain, IInferencePoolGrain
{
    public Task<CommandResult> EnqueueDeliberationAsync(DeliberationRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!dispatcher.TryEnqueue(request))
        {
            return Task.FromResult(CommandResult.Fail("INFERENCE_QUEUE_FULL", "Bounded inference queue is temporarily saturated."));
        }

        return Task.FromResult(CommandResult.Ok());
    }

    public Task<OvernightRecapEnvelope?> GenerateOvernightRecapAsync(string residentId, string dynamicRecapContext) =>
        planner.GenerateRecapAsync(residentId, dynamicRecapContext);

    public Task<float[]> ComputeEmbeddingAsync(string text, EmbeddingKind kind) =>
        embedder.EmbedAsync(text, kind);
}
