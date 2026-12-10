using System.Net;
using System.Text;
using System.Text.Json;
using District50.AI.Inference;
using District50.AI.Prompts;
using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Economy;
using Xunit;
using Xunit.Abstractions;

namespace District50.Eval.Tests;

[Trait("Category", "PrefixCache")]
public sealed class PrefixCacheAndPromptBuilderTests(ITestOutputHelper output)
{
    [Fact]
    public void StaticSystemPrompt_ContainsEveryCanonicalBlueprintResourceAestheticAndAction()
    {
        var prompt = PrefixCachedPromptBuilder.StaticActionSystemPrompt;

        foreach (var bp in BlueprintCatalog.ResidentialBlueprints)
        {
            Assert.Contains(bp.Id, prompt, StringComparison.Ordinal);
        }

        foreach (var bp in BlueprintCatalog.RoadBlueprints.Where(r => r.Tier > 0))
        {
            Assert.Contains(bp.Id, prompt, StringComparison.Ordinal);
        }

        foreach (var bp in BlueprintCatalog.LandmarkBlueprints)
        {
            Assert.Contains(bp.Id, prompt, StringComparison.Ordinal);
        }

        foreach (var zone in new[] { "LM-1", "LM-8" })
        {
            Assert.Contains(zone, prompt, StringComparison.Ordinal);
        }

        foreach (var action in new[]
        {
            "START_BUILD", "PROPOSE_TRADE", "PROPOSE_ROAD_UPGRADE", "PITCH_LANDMARK",
            "PROPOSE_PLOT_SWAP", "PROPOSE_ZONING", "RESPOND_PROPOSAL", "CAST_VOTE", "IDLE_SCOUT"
        })
        {
            Assert.Contains(action, prompt, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("private_match_vec", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(64, PrefixCachedPromptBuilder.StaticActionSystemPromptSha256.Length);
    }

    [Fact]
    public async Task Gemma4HttpPlanner_MaintainsByteIdenticalStaticPrefixDisablesThinkingAndHitsOver75PercentKvCache()
    {
        var handler = new PrefixCacheSimulatingVllmHandler();
        using var httpClient = new HttpClient(handler);
        var metrics = new AiInferenceMetricsTracker();
        var options = new SelfHostedAiOptions
        {
            BaseUrl = "http://localhost:8000/v1",
            ModelId = "google/gemma-4-E2B-it"
        };

        var planner = new Gemma4HttpPlanner(httpClient, options, metrics);

        // Execute 200 multi-resident deliberation requests across 50 residents
        for (var i = 0; i < 200; i++)
        {
            var req = new DeliberationRequestDto(
                Guid.NewGuid(),
                ShardKeys.DefaultShardId,
                $"res-{(i % 50) + 1:D2}",
                ExpectedStateVersion: i + 1,
                TriggerReason: "TICK_DELIBERATION",
                DynamicContextPrompt: $"Resident=Citizen {(i % 50) + 1}; OwnedPlotId={(i % 50) + 1}; CP=8; Turn={i}");

            var res = await planner.PlanActionAsync(req);
            Assert.True(res.Succeeded, res.FailureReason);
            Assert.NotNull(res.Decision);
        }

        // Verify byte-identical static system prompt across all 200 requests
        Assert.Single(handler.ObservedSystemPrompts);
        Assert.True(handler.AllRequestsDisabledThinking);
        Assert.True(handler.AllRequestsUsedStrictJsonSchema);

        var stats = metrics.GetSnapshot();
        output.WriteLine($"Simulated vLLM Prefix Cache Stats (N={stats.TotalRequests}): PromptTokens={stats.TotalPromptTokens}, CachedTokens={stats.TotalCachedPromptTokens}, HitRate={stats.PrefixCacheHitRate:P2}");

        // Phase 2 Exit Gate: KV prefix cache hit rate > 75% (stretch > 80%)
        Assert.True(stats.PrefixCacheHitRate > 0.80, $"Expected KV cache hit rate > 80%, got {stats.PrefixCacheHitRate:P2}");
        Assert.Equal(0, stats.TotalSchemaOrParseFailures);
    }

    [Fact]
    public async Task Gemma4HttpPlanner_ParsesLlamaServerTimingsCacheN_WhenCachedTokensDetailsOmitted()
    {
        var handler = new LlamaServerTimingsHandler();
        using var client = new HttpClient(handler);
        var metrics = new AiInferenceMetricsTracker();
        var options = new SelfHostedAiOptions
        {
            BaseUrl = "http://127.0.0.1:8000/v1",
            ModelId = "gemma-4-E2B-it"
        };
        var planner = new Gemma4HttpPlanner(client, options, metrics);

        var req = new DeliberationRequestDto(
            Guid.NewGuid(),
            "district-01",
            "res-01",
            ExpectedStateVersion: 1,
            TriggerReason: "SCHEDULED_TICK",
            DynamicContextPrompt: "Resident=Ada; OwnedPlotId=1; CP=10;");

        var res = await planner.PlanActionAsync(req);
        Assert.True(res.Succeeded, res.FailureReason);
        var stats = metrics.GetSnapshot();
        Assert.Equal(1200, stats.TotalPromptTokens);
        Assert.Equal(980, stats.TotalCachedPromptTokens);
        Assert.True(stats.PrefixCacheHitRate > 0.80, $"Expected > 80% cache hit from timings.cache_n, got {stats.PrefixCacheHitRate:P2}");
    }

    private sealed class LlamaServerTimingsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string modelJson = """{"intent_summary":"Scout street","public_thought":"Checking neighbor progress.","action":{"action_type":"IDLE_SCOUT","scout_focus":"NEIGHBORS"}}""";
            var responseObj = new
            {
                id = "chatcmpl-llama-test",
                choices = new[]
                {
                    new { index = 0, message = new { role = "assistant", content = modelJson }, finish_reason = "stop" }
                },
                usage = new
                {
                    prompt_tokens = 1200,
                    completion_tokens = 32
                },
                timings = new
                {
                    cache_n = 980,
                    prompt_n = 220,
                    predicted_n = 32
                }
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(responseObj), Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class PrefixCacheSimulatingVllmHandler : HttpMessageHandler
    {
        private string? _cachedPrefix;
        public HashSet<string> ObservedSystemPrompts { get; } = new(StringComparer.Ordinal);
        public bool AllRequestsDisabledThinking { get; private set; } = true;
        public bool AllRequestsUsedStrictJsonSchema { get; private set; } = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var rawBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;

            // Verify Gemma 4 thinking is disabled
            if (!root.TryGetProperty("chat_template_kwargs", out var kwargs)
                || !kwargs.TryGetProperty("enable_thinking", out var enableThinking)
                || enableThinking.GetBoolean())
            {
                AllRequestsDisabledThinking = false;
            }

            // Verify strict response_format json_schema
            if (!root.TryGetProperty("response_format", out var rf)
                || rf.GetProperty("type").GetString() != "json_schema"
                || !rf.GetProperty("json_schema").GetProperty("strict").GetBoolean())
            {
                AllRequestsUsedStrictJsonSchema = false;
            }

            var messages = root.GetProperty("messages");
            var systemContent = messages[0].GetProperty("content").GetString()!;
            var userContent = messages[1].GetProperty("content").GetString()!;
            ObservedSystemPrompts.Add(systemContent);

            // Simulate vLLM automatic prefix caching (token approx = chars / 4)
            var prefixTokens = systemContent.Length / 4;
            var dynamicTokens = userContent.Length / 4;
            var totalPromptTokens = prefixTokens + dynamicTokens;
            var cachedTokens = string.Equals(_cachedPrefix, systemContent, StringComparison.Ordinal) ? prefixTokens : 0;
            _cachedPrefix = systemContent;

            var modelJson = """{"intent_summary":"Scout street","public_thought":"Checking neighbor progress.","action":{"action_type":"IDLE_SCOUT","scout_focus":"NEIGHBORS"}}""";
            var responseObj = new
            {
                id = "chatcmpl-test",
                choices = new[]
                {
                    new { index = 0, message = new { role = "assistant", content = modelJson }, finish_reason = "stop" }
                },
                usage = new
                {
                    prompt_tokens = totalPromptTokens,
                    completion_tokens = 38,
                    prompt_tokens_details = new { cached_tokens = cachedTokens }
                }
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(responseObj), Encoding.UTF8, "application/json")
            };
        }
    }
}
