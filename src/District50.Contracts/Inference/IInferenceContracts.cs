using District50.Contracts.Actions;
using District50.Contracts.Models;

namespace District50.Contracts.Inference;

/// <summary>
/// Pluggable generative planner abstraction shared between District50.Grains and District50.AI.
/// Phase 1 uses DeterministicMockPlanner; Phase 2 swaps in self-hosted Gemma4HttpPlanner via DI.
/// </summary>
public interface IAgentPlanner
{
    Task<DeliberationResultDto> PlanActionAsync(DeliberationRequestDto request, CancellationToken ct = default);
    Task<OvernightRecapEnvelope?> GenerateRecapAsync(string residentId, string dynamicRecapContext, CancellationToken ct = default);
}

/// <summary>
/// Pluggable 768-dim CPU embedding abstraction (ADR-004: locked to nomic-embed-text-v1.5 INT8 ONNX).
/// </summary>
public interface ITextEmbedder
{
    Task<float[]> EmbedAsync(string text, EmbeddingKind kind, CancellationToken ct = default);
}

public sealed class InferenceOptions
{
    public int BoundedQueueCapacity { get; set; } = 256;
    public int WorkerConcurrency { get; set; } = 4;
    public int DeliberationTimeoutSeconds { get; set; } = 15;
    public int MockPlannerDelayMs { get; set; }
    public bool SimulatePlannerHang { get; set; }
}
