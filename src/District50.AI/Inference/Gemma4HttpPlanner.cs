using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using District50.AI.Prompts;
using District50.AI.Safety;
using District50.Contracts.Actions;
using District50.Contracts.Inference;
using District50.Contracts.Models;

namespace District50.AI.Inference;

public sealed record AiInferenceStatsSnapshot(
    long TotalRequests,
    long TotalSuccesses,
    long TotalSchemaOrParseFailures,
    long TotalPromptTokens,
    long TotalCachedPromptTokens,
    long TotalCompletionTokens,
    double PrefixCacheHitRate);

/// <summary>
/// Thread-safe accumulator tracking live KV prefix-cache hit rates and schema compliance (NFR-08, Phase 2 Gate).
/// </summary>
public sealed class AiInferenceMetricsTracker
{
    private long _totalRequests;
    private long _totalSuccesses;
    private long _totalSchemaFailures;
    private long _totalPromptTokens;
    private long _totalCachedPromptTokens;
    private long _totalCompletionTokens;

    public void RecordCall(bool succeeded, bool schemaFailure, long promptTokens, long cachedPromptTokens, long completionTokens)
    {
        Interlocked.Increment(ref _totalRequests);
        if (succeeded)
        {
            Interlocked.Increment(ref _totalSuccesses);
        }

        if (schemaFailure)
        {
            Interlocked.Increment(ref _totalSchemaFailures);
        }

        if (promptTokens > 0)
        {
            Interlocked.Add(ref _totalPromptTokens, promptTokens);
        }

        if (cachedPromptTokens > 0)
        {
            Interlocked.Add(ref _totalCachedPromptTokens, cachedPromptTokens);
        }

        if (completionTokens > 0)
        {
            Interlocked.Add(ref _totalCompletionTokens, completionTokens);
        }
    }

    public AiInferenceStatsSnapshot GetSnapshot()
    {
        var req = Volatile.Read(ref _totalRequests);
        var ok = Volatile.Read(ref _totalSuccesses);
        var fail = Volatile.Read(ref _totalSchemaFailures);
        var prompt = Volatile.Read(ref _totalPromptTokens);
        var cached = Volatile.Read(ref _totalCachedPromptTokens);
        var completion = Volatile.Read(ref _totalCompletionTokens);
        var hitRate = prompt > 0 ? (double)cached / prompt : 0.0;
        return new AiInferenceStatsSnapshot(req, ok, fail, prompt, cached, completion, hitRate);
    }
}

/// <summary>
/// Self-hosted OpenAI-compatible HTTP client for Gemma 4 (Linux vLLM &amp; macOS Metal llama-server).
/// Enforces NFR-03 zero-external-API check, thinking-disabled guided JSON decoding, static-first
/// prefix caching, and public text safety sanitization (ADR-003, ADR-004).
/// </summary>
public sealed class Gemma4HttpPlanner : IAgentPlanner
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonNode ActionSchemaNode = JsonNode.Parse(InferenceSchemas.AgentDecisionEnvelopeJsonSchema)!;
    private static readonly JsonNode RecapSchemaNode = JsonNode.Parse(InferenceSchemas.OvernightRecapJsonSchema)!;

    private readonly HttpClient _httpClient;
    private readonly SelfHostedAiOptions _options;
    private readonly AiInferenceMetricsTracker _metrics;
    private readonly Uri _chatCompletionsUri;

    public Gemma4HttpPlanner(
        HttpClient httpClient,
        SelfHostedAiOptions options,
        AiInferenceMetricsTracker metrics)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(metrics);

        var baseUri = options.ValidateAndGetBaseUri();
        _httpClient = httpClient;
        _options = options;
        _metrics = metrics;
        _chatCompletionsUri = new Uri(baseUri, "chat/completions");
    }

    public AiInferenceStatsSnapshot GetMetricsSnapshot() => _metrics.GetSnapshot();

    public async Task<DeliberationResultDto> PlanActionAsync(DeliberationRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        var userPrompt = PrefixCachedPromptBuilder.BuildActionUserPrompt(request);
        var payload = BuildChatCompletionRequest(
            PrefixCachedPromptBuilder.StaticActionSystemPrompt,
            userPrompt,
            InferenceSchemas.AgentDecisionEnvelopeSchemaName,
            ActionSchemaNode,
            _options.MaxActionTokens);

        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync(_chatCompletionsUri, content, ct);
            if (!response.IsSuccessStatusCode)
            {
                sw.Stop();
                _metrics.RecordCall(false, false, 0, 0, 0);
                return new DeliberationResultDto(
                    request.RequestId,
                    false,
                    null,
                    $"HTTP_{(int)response.StatusCode}",
                    (int)sw.ElapsedMilliseconds);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            var parsed = ParseOpenAiResponse(body);
            sw.Stop();

            if (string.IsNullOrWhiteSpace(parsed.Content))
            {
                _metrics.RecordCall(false, true, parsed.PromptTokens, parsed.CachedPromptTokens, parsed.CompletionTokens);
                return new DeliberationResultDto(request.RequestId, false, null, "EMPTY_MODEL_CONTENT", (int)sw.ElapsedMilliseconds);
            }

            var cleanedJson = StripOptionalCodeFence(parsed.Content);
            AgentDecisionEnvelope? envelope;
            try
            {
                envelope = JsonSerializer.Deserialize<AgentDecisionEnvelope>(cleanedJson, JsonOptions);
            }
            catch (JsonException)
            {
                _metrics.RecordCall(false, true, parsed.PromptTokens, parsed.CachedPromptTokens, parsed.CompletionTokens);
                return new DeliberationResultDto(request.RequestId, false, null, "JSON_SCHEMA_PARSE_ERROR", (int)sw.ElapsedMilliseconds);
            }

            if (envelope is null || envelope.Action is null)
            {
                _metrics.RecordCall(false, true, parsed.PromptTokens, parsed.CachedPromptTokens, parsed.CompletionTokens);
                return new DeliberationResultDto(request.RequestId, false, null, "NULL_ACTION_ENVELOPE", (int)sw.ElapsedMilliseconds);
            }

            // Sanitize publicly broadcast text fields (NFR-06, FR-10)
            var safeEnvelope = SanitizeEnvelope(envelope);
            _metrics.RecordCall(true, false, parsed.PromptTokens, parsed.CachedPromptTokens, parsed.CompletionTokens);
            return new DeliberationResultDto(request.RequestId, true, safeEnvelope, null, (int)sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            _metrics.RecordCall(false, false, 0, 0, 0);
            return new DeliberationResultDto(request.RequestId, false, null, "INFERENCE_TIMEOUT", (int)sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException)
        {
            sw.Stop();
            _metrics.RecordCall(false, false, 0, 0, 0);
            return new DeliberationResultDto(request.RequestId, false, null, "INFERENCE_UNREACHABLE", (int)sw.ElapsedMilliseconds);
        }
    }

    public async Task<OvernightRecapEnvelope?> GenerateRecapAsync(string residentId, string dynamicRecapContext, CancellationToken ct = default)
    {
        var userPrompt = PrefixCachedPromptBuilder.BuildRecapUserPrompt(residentId, dynamicRecapContext);
        var payload = BuildChatCompletionRequest(
            PrefixCachedPromptBuilder.StaticRecapSystemPrompt,
            userPrompt,
            InferenceSchemas.OvernightRecapSchemaName,
            RecapSchemaNode,
            _options.MaxRecapTokens);

        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync(_chatCompletionsUri, content, ct);
            if (!response.IsSuccessStatusCode)
            {
                _metrics.RecordCall(false, false, 0, 0, 0);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            var parsed = ParseOpenAiResponse(body);
            if (string.IsNullOrWhiteSpace(parsed.Content))
            {
                _metrics.RecordCall(false, true, parsed.PromptTokens, parsed.CachedPromptTokens, parsed.CompletionTokens);
                return null;
            }

            var recap = JsonSerializer.Deserialize<OvernightRecapEnvelope>(StripOptionalCodeFence(parsed.Content), JsonOptions);
            _metrics.RecordCall(recap is not null, recap is null, parsed.PromptTokens, parsed.CachedPromptTokens, parsed.CompletionTokens);
            return recap;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _metrics.RecordCall(false, ex is JsonException, 0, 0, 0);
            return null;
        }
    }

    private string BuildChatCompletionRequest(
        string staticSystemPrompt,
        string dynamicUserPrompt,
        string schemaName,
        JsonNode schemaNode,
        int maxTokens)
    {
        var root = new JsonObject
        {
            ["model"] = _options.ModelId,
            ["temperature"] = _options.Temperature,
            ["max_tokens"] = maxTokens,
            // ADR-003: Explicitly disable Gemma 4 thinking/reasoning traces (<|think|>) on routine turns
            ["chat_template_kwargs"] = new JsonObject
            {
                ["enable_thinking"] = false
            },
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = staticSystemPrompt
                },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = dynamicUserPrompt
                }
            },
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = schemaName,
                    ["strict"] = true,
                    ["schema"] = schemaNode.DeepClone()
                }
            }
        };

        return root.ToJsonString();
    }

    private static AgentDecisionEnvelope SanitizeEnvelope(AgentDecisionEnvelope envelope)
    {
        var safeIntent = AiContentSafetyFilter.SanitizePublicBroadcastText(envelope.IntentSummary, 140);
        var safeThought = AiContentSafetyFilter.SanitizePublicBroadcastText(envelope.PublicThought, 120);

        var safeAction = envelope.Action switch
        {
            PitchLandmarkAction pitch => pitch with
            {
                PitchSummary = AiContentSafetyFilter.SanitizePublicBroadcastText(pitch.PitchSummary, 180)
            },
            ProposePlotSwapAction swap => swap with
            {
                Reason = AiContentSafetyFilter.SanitizePublicBroadcastText(swap.Reason, 140)
            },
            _ => envelope.Action
        };

        return new AgentDecisionEnvelope(safeIntent, safeThought, safeAction);
    }

    private static string StripOptionalCodeFence(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewline = trimmed.IndexOf('\n');
        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (firstNewline > 0 && lastFence > firstNewline)
        {
            return trimmed[(firstNewline + 1)..lastFence].Trim();
        }

        return trimmed;
    }

    private static (string? Content, long PromptTokens, long CachedPromptTokens, long CompletionTokens) ParseOpenAiResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        string? content = null;
        if (root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg)
                && msg.TryGetProperty("content", out var contentElem)
                && contentElem.ValueKind == JsonValueKind.String)
            {
                content = contentElem.GetString();
            }
        }

        long promptTokens = 0;
        long cachedTokens = 0;
        long completionTokens = 0;

        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt64(out var ptVal))
            {
                promptTokens = ptVal;
            }

            if (usage.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt64(out var ctVal))
            {
                completionTokens = ctVal;
            }

            if (usage.TryGetProperty("prompt_tokens_details", out var details)
                && details.ValueKind == JsonValueKind.Object
                && details.TryGetProperty("cached_tokens", out var cached)
                && cached.TryGetInt64(out var cachedVal))
            {
                cachedTokens = cachedVal;
            }
        }

        // llama-server (Apple Silicon Metal / llama.cpp) also reports KV prefix reuse in timings.cache_n
        if (cachedTokens == 0
            && root.TryGetProperty("timings", out var timings)
            && timings.ValueKind == JsonValueKind.Object
            && timings.TryGetProperty("cache_n", out var cacheN)
            && cacheN.TryGetInt64(out var cacheNVal)
            && cacheNVal > 0)
        {
            cachedTokens = cacheNVal;
            if (promptTokens < cachedTokens)
            {
                promptTokens += cachedTokens;
            }
        }

        return (content, promptTokens, cachedTokens, completionTokens);
    }
}
