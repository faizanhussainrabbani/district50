using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Rules;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;

namespace District50.Grains.Inference;

public interface IAgentPlanner
{
    Task<DeliberationResultDto> PlanActionAsync(DeliberationRequestDto request, CancellationToken ct = default);
    Task<OvernightRecapEnvelope?> GenerateRecapAsync(string residentId, string dynamicRecapContext, CancellationToken ct = default);
}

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

/// <summary>
/// Deterministic Phase 1 planner for zero-GPU engine testing, concurrency benchmarks, and 7-day deterministic soaks.
/// Phase 2 swaps this registration to the self-hosted Gemma 4 OpenAI-compatible HTTP planner via DI.
/// </summary>
public sealed class DeterministicMockPlanner(InferenceOptions options) : IAgentPlanner
{
    public async Task<DeliberationResultDto> PlanActionAsync(DeliberationRequestDto request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (options.SimulatePlannerHang)
        {
            await Task.Delay(TimeSpan.FromSeconds(options.DeliberationTimeoutSeconds + 5), ct);
        }
        else if (options.MockPlannerDelayMs > 0)
        {
            await Task.Delay(options.MockPlannerDelayMs, ct);
        }

        // Deterministic valid fallback: scout neighborhood or pick focus from hash of resident+version
        var focuses = Enum.GetValues<ScoutFocus>();
        var idx = Math.Abs(HashCode.Combine(request.ResidentId, request.ExpectedStateVersion)) % focuses.Length;

        var envelope = new AgentDecisionEnvelope(
            $"Scout {focuses[idx]} after {request.TriggerReason}",
            $"Checking out the neighborhood ({focuses[idx]}).",
            new IdleScoutAction(focuses[idx]));

        sw.Stop();
        return new DeliberationResultDto(request.RequestId, true, envelope, null, (int)sw.ElapsedMilliseconds);
    }

    public Task<OvernightRecapEnvelope?> GenerateRecapAsync(string residentId, string dynamicRecapContext, CancellationToken ct = default)
    {
        var recap = new OvernightRecapEnvelope(
            $"Quiet progress for {residentId}",
            ["Checked local streets and neighboring plots.", "Conserved Civic Energy for upcoming collaborations."],
            "Review any pending neighbor proposals or issue a steering directive.");

        return Task.FromResult<OvernightRecapEnvelope?>(recap);
    }
}

/// <summary>
/// Deterministic Phase 1 CPU embedder producing L2-normalized 768-dim vectors.
/// Phase 2 swaps this registration to CPU ONNX nomic-embed-text-v1.5 via DI.
/// </summary>
public sealed class DeterministicMockEmbedder : ITextEmbedder
{
    public Task<float[]> EmbedAsync(string text, EmbeddingKind kind, CancellationToken ct = default)
    {
        var prefix = kind == EmbeddingKind.Document ? "search_document: " : "search_query: ";
        var seedBytes = SHA256.HashData(Encoding.UTF8.GetBytes(prefix + (text ?? string.Empty)));
        var raw = new float[ShardKeys.EmbeddingDimensions];

        for (var i = 0; i < raw.Length; i++)
        {
            var b0 = seedBytes[i % seedBytes.Length];
            var b1 = seedBytes[(i * 7 + 3) % seedBytes.Length];
            var val = ((b0 << 8) | b1) / 32768.0f - 1.0f;
            raw[i] = val;
        }

        return Task.FromResult(AffinityCalculator.NormalizeL2(raw));
    }
}

/// <summary>
/// Bounded non-blocking inference queue backing IInferencePoolGrain (ADR-001, NFR-01, NFR-07).
/// Returns from TryEnqueue in &lt; 1 ms so grain turns never await GPU decoding.
/// </summary>
public sealed class InferenceDispatcher : BackgroundService
{
    private readonly Channel<DeliberationRequestDto> _channel;
    private readonly IAgentPlanner _planner;
    private readonly IGrainFactory _grainFactory;
    private readonly InferenceOptions _options;
    private readonly ILogger<InferenceDispatcher> _logger;
    private int _queuedCount;

    public InferenceDispatcher(
        IAgentPlanner planner,
        IGrainFactory grainFactory,
        InferenceOptions options,
        ILogger<InferenceDispatcher> logger)
    {
        _planner = planner;
        _grainFactory = grainFactory;
        _options = options;
        _logger = logger;

        _channel = Channel.CreateBounded<DeliberationRequestDto>(new BoundedChannelOptions(Math.Max(16, options.BoundedQueueCapacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
    }

    public int QueuedCount => Volatile.Read(ref _queuedCount);

    public bool TryEnqueue(DeliberationRequestDto request)
    {
        if (_channel.Writer.TryWrite(request))
        {
            Interlocked.Increment(ref _queuedCount);
            return true;
        }

        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workerCount = Math.Max(1, _options.WorkerConcurrency);
        var workers = Enumerable.Range(0, workerCount)
            .Select(_ => RunWorkerAsync(stoppingToken))
            .ToArray();

        await Task.WhenAll(workers);
    }

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        await foreach (var request in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            Interlocked.Decrement(ref _queuedCount);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.DeliberationTimeoutSeconds)));

            DeliberationResultDto result;
            try
            {
                result = await _planner.PlanActionAsync(request, timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                result = new DeliberationResultDto(request.RequestId, false, null, "INFERENCE_TIMEOUT");
            }
            catch (Exception ex)
            {
                GrainsLog.InferenceWorkerFailed(_logger, ex, request.ResidentId);
                result = new DeliberationResultDto(request.RequestId, false, null, "INFERENCE_ERROR");
            }

            try
            {
                var resident = _grainFactory.GetGrain<IResidentAgentGrain>(request.ResidentId);
                await resident.ApplyDeliberationResultAsync(request.ExpectedStateVersion, result);
            }
            catch (Exception ex)
            {
                GrainsLog.DeliberationCallbackFailed(_logger, ex, request.ResidentId);
            }
        }
    }
}
