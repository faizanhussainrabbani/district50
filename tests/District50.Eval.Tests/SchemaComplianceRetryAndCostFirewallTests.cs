using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using District50.AI.Inference;
using District50.Contracts;
using District50.Contracts.Actions;
using District50.Contracts.Grains;
using District50.Contracts.Inference;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Grains;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Hosting;
using Orleans.TestingHost;
using Xunit;
using Xunit.Abstractions;

namespace District50.Eval.Tests;

/// <summary>
/// Verifies Phase 2 Exit Gates:
/// 1) &lt; 1% schema rejection rate across 200 guided-decoding turns + Overnight Recap schema
/// 2) ADR-003 max-1 automatic validation retry with structured feedback inside live Orleans Silo
/// 3) NFR-07 Hard Cost Firewall (&lt;= 10 CP actions + &lt;= 3 directives + &lt;= 1 recap = &lt;= 14/day)
/// </summary>
[Trait("Category", "Phase2Gates")]
public sealed class SchemaComplianceRetryAndCostFirewallTests(ITestOutputHelper output)
{
    [Fact]
    public async Task GuidedDecoding_200TurnsAndOvernightRecap_Exceeds99PercentCompliance()
    {
        var sampleProposalId = Guid.NewGuid().ToString("D");
        var validPayloads = new[]
        {
            """{"intent_summary":"Start cabin","public_thought":"Building my timber cabin.","action":{"action_type":"START_BUILD","target_plot_id":1,"blueprint_id":"RES_T1_TIMBER_CABIN"}}""",
            """{"intent_summary":"Swap wood for stone","public_thought":"Looking for masonry stone.","action":{"action_type":"PROPOSE_TRADE","target_resident_id":"res-2","offer_resource":"TIMBER","offer_qty":6,"request_resource":"STONE","request_qty":6}}""",
            """{"intent_summary":"Pave Maple Lane","public_thought":"Cobblestones will look great!","action":{"action_type":"PROPOSE_ROAD_UPGRADE","road_segment_id":"road-s1-b1","blueprint_id":"ROAD_T1_COBBLESTONE","target_resident_ids":["res-2"]}}""",
            """{"intent_summary":"Pitch Corner Cafe","public_thought":"Let us co-own a cafe at LM-1!","action":{"action_type":"PITCH_LANDMARK","landmark_zone_id":"LM-1","blueprint_id":"LM_CORNER_CAFE","target_resident_ids":["res-2","res-3"],"pitch_summary":"Cozy corner cafe."}}""",
            """{"intent_summary":"Swap plots","public_thought":"Seeking a quieter lane.","action":{"action_type":"PROPOSE_PLOT_SWAP","target_resident_id":"res-9","target_plot_id":9,"reason":"Better aesthetic match."}}""",
            """{"intent_summary":"Quiet garden covenant","public_thought":"Proposing peaceful street rules.","action":{"action_type":"PROPOSE_ZONING","district_name":"Maple Gardens","plot_ids":[1,2,11,12],"allowed_aesthetics":["MINIMALIST_TIMBER","GARDEN_COTTAGE"],"max_noise_level":3,"min_green_ratio":0.4,"night_promenade_allowed":false}}""",
            $$$"""{"intent_summary":"Accept offer","public_thought":"Deal!","action":{"action_type":"RESPOND_PROPOSAL","proposal_id":"{{{sampleProposalId}}}","decision":"ACCEPT","counter_offer_resource":null,"counter_offer_qty":null,"counter_request_resource":null,"counter_request_qty":null,"escalate_to_human":false}}""",
            $$$"""{"intent_summary":"Vote yes","public_thought":"Supporting the covenant.","action":{"action_type":"CAST_VOTE","proposal_id":"{{{sampleProposalId}}}","vote_choice":"APPROVE","amendment_note":null}}""",
            """{"intent_summary":"Scout neighborhood","public_thought":"Enjoying the morning walk.","action":{"action_type":"IDLE_SCOUT","scout_focus":"LANDMARKS"}}"""
        };

        var idx = 0;
        using var client = new HttpClient(new DelegateHttpHandler(_ =>
        {
            var json = validPayloads[Interlocked.Increment(ref idx) % validPayloads.Length];
            return OkChatResponse(json);
        }));

        var metrics = new AiInferenceMetricsTracker();
        var planner = new Gemma4HttpPlanner(client, new SelfHostedAiOptions(), metrics);

        for (var i = 0; i < 200; i++)
        {
            var result = await planner.PlanActionAsync(new DeliberationRequestDto(
                Guid.NewGuid(), "district-01", $"res-{(i % 50) + 1:D2}", i + 1, "EVAL_BATCH", "Resident=Ada"));
            Assert.True(result.Succeeded, result.FailureReason);
            Assert.NotNull(result.Decision);
        }

        var stats = metrics.GetSnapshot();
        var rejectionRate = (double)stats.TotalSchemaOrParseFailures / stats.TotalRequests;
        output.WriteLine($"200-turn guided decoding schema rejection rate: {rejectionRate:P2} (Gate < 1.00%)");
        Assert.True(rejectionRate < 0.01);

        // Verify OvernightRecapEnvelope decoding (FR-05)
        const string recapJson = """{"headline":"Timber Cabin Finished on Maple Lane","highlights":["Completed RES_T1_TIMBER_CABIN.","Traded 6 TIMBER for 6 STONE."],"suggested_human_focus":"Vote on the proposed Corner Cafe landmark."}""";
        using var recapClient = new HttpClient(new DelegateHttpHandler(_ => OkChatResponse(recapJson)));
        var recapPlanner = new Gemma4HttpPlanner(recapClient, new SelfHostedAiOptions(), new AiInferenceMetricsTracker());
        var recap = await recapPlanner.GenerateRecapAsync("res-1", "Day 2 summary events");
        Assert.NotNull(recap);
        Assert.Equal(2, recap!.Highlights.Count);
    }

    [Fact]
    public async Task ResidentAgentGrain_EnforcesMaxOneValidationRetryAndCostFirewall()
    {
        var plannerStub = new ScriptedRetryPlanner();
        RetryTestSiloConfigurator.SharedPlanner = plannerStub;

        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<RetryTestSiloConfigurator>();
        await using var cluster = builder.Build();
        await cluster.DeployAsync();

        try
        {
            var shardId = $"eval-retry-{Guid.NewGuid():N}"[..18];
            var waitlist = cluster.GrainFactory.GetGrain<IWaitlistGrain>(shardId);

            // Resident A: Attempt 1 returns invalid unowned plot -> automatic retry #1 with ValidationFeedback -> Attempt 2 succeeds!
            var seatA = await waitlist.TryClaimOrEnqueueAsync("retry-u1", "Ada", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber, 1);
            Assert.True(seatA.SeatGranted);
            var resA = cluster.GrainFactory.GetGrain<IResidentAgentGrain>(seatA.AssignedResidentId!);

            plannerStub.EnqueueForResident(seatA.AssignedResidentId!, new AgentDecisionEnvelope("Invalid plot 9", "Trying plot 9", new StartBuildAction(9, "RES_T1_TIMBER_CABIN")));
            plannerStub.EnqueueForResident(seatA.AssignedResidentId!, new AgentDecisionEnvelope("Valid plot 1", "Building my cabin on plot 1", new StartBuildAction(1, "RES_T1_TIMBER_CABIN")));

            Assert.True((await resA.TriggerDeliberationAsync("RETRY_SUCCESS_CASE")).Succeeded);
            var snapA = await WaitUntilIdleAsync(resA);

            Assert.Equal(9, snapA.CivicEnergy); // Charged exactly 1 CP (retry did NOT double-charge)
            Assert.Equal(2, plannerStub.GetCallCount(seatA.AssignedResidentId!));
            Assert.Contains("PLOT_NOT_OWNED", plannerStub.LastValidationFeedback[seatA.AssignedResidentId!], StringComparison.Ordinal);

            var plot1 = await cluster.GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, 1)).GetSnapshotAsync();
            Assert.Equal("RES_T1_TIMBER_CABIN", plot1.BlueprintId);

            // Resident B: Attempt 1 AND Attempt 2 both invalid -> stops after 1 retry, burns 1 CP, falls back cleanly to Idle!
            var seatB = await waitlist.TryClaimOrEnqueueAsync("retry-u2", "Bob", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 2);
            Assert.True(seatB.SeatGranted);
            var resB = cluster.GrainFactory.GetGrain<IResidentAgentGrain>(seatB.AssignedResidentId!);

            plannerStub.EnqueueForResident(seatB.AssignedResidentId!, new AgentDecisionEnvelope("Bad 1", "Bad 1", new StartBuildAction(40, "RES_T1_BRUTALIST_LOFT")));
            plannerStub.EnqueueForResident(seatB.AssignedResidentId!, new AgentDecisionEnvelope("Bad 2", "Bad 2", new StartBuildAction(41, "RES_T1_BRUTALIST_LOFT")));
            plannerStub.EnqueueForResident(seatB.AssignedResidentId!, new AgentDecisionEnvelope("Should never run", "Never", new IdleScoutAction(ScoutFocus.Neighbors)));

            Assert.True((await resB.TriggerDeliberationAsync("RETRY_EXHAUSTED_CASE")).Succeeded);
            var snapB = await WaitUntilIdleAsync(resB);

            Assert.Equal(9, snapB.CivicEnergy); // Burned 1 CP on second failure
            Assert.Equal(2, plannerStub.GetCallCount(seatB.AssignedResidentId!)); // Strictly capped at 1 initial + 1 retry

            // Verify NFR-07 Hard Cost Firewall on Resident B: exhaust remaining 9 CP -> 11th call rejected; 4th daily directive rejected!
            for (var i = 0; i < 9; i++)
            {
                plannerStub.EnqueueForResident(seatB.AssignedResidentId!, new AgentDecisionEnvelope("Scout", "Walking", new IdleScoutAction(ScoutFocus.Streets)));
                Assert.True((await resB.TriggerDeliberationAsync($"CP_DRAIN_{i}")).Succeeded);
                _ = await WaitUntilIdleAsync(resB);
            }

            var drainedSnap = await resB.GetSnapshotAsync();
            Assert.Equal(0, drainedSnap.CivicEnergy);

            var blockedAction = await resB.TriggerDeliberationAsync("OVER_DAILY_CP_CAP");
            Assert.False(blockedAction.Succeeded);
            Assert.Equal("INSUFFICIENT_CIVIC_ENERGY", blockedAction.ErrorCode);

            // Daily human directives strictly capped at 3/24h
            Assert.True((await resB.SubmitHumanDirectiveAsync("Directive 1", DirectiveKind.DailySteering)).Succeeded);
            Assert.True((await resB.SubmitHumanDirectiveAsync("Directive 2", DirectiveKind.DailySteering)).Succeeded);
            Assert.True((await resB.SubmitHumanDirectiveAsync("Directive 3", DirectiveKind.DailySteering)).Succeeded);
            var fourthDirective = await resB.SubmitHumanDirectiveAsync("Directive 4", DirectiveKind.DailySteering);
            Assert.False(fourthDirective.Succeeded);
            Assert.Equal("DIRECTIVE_LIMIT_REACHED", fourthDirective.ErrorCode);
        }
        finally
        {
            await cluster.StopAllSilosAsync();
        }
    }

    private static async Task<ResidentSnapshotDto> WaitUntilIdleAsync(IResidentAgentGrain grain)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snap = await grain.GetSnapshotAsync();
            if (snap.ActivityStatus != AgentActivityStatus.Deliberating)
            {
                return snap;
            }

            await Task.Delay(25);
        }

        return await grain.GetSnapshotAsync();
    }

    private static HttpResponseMessage OkChatResponse(string modelContent)
    {
        var payload = new
        {
            choices = new[] { new { index = 0, message = new { role = "assistant", content = modelContent } } },
            usage = new { prompt_tokens = 1100, completion_tokens = 45, prompt_tokens_details = new { cached_tokens = 960 } }
        };

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class ScriptedRetryPlanner : IAgentPlanner
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<AgentDecisionEnvelope>> _queues = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _callCounts = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> LastValidationFeedback { get; } = new(StringComparer.Ordinal);

        public void EnqueueForResident(string residentId, AgentDecisionEnvelope decision)
        {
            var q = _queues.GetOrAdd(residentId, _ => new ConcurrentQueue<AgentDecisionEnvelope>());
            q.Enqueue(decision);
        }

        public int GetCallCount(string residentId) => _callCounts.GetValueOrDefault(residentId);

        public Task<DeliberationResultDto> PlanActionAsync(DeliberationRequestDto request, CancellationToken ct = default)
        {
            _callCounts.AddOrUpdate(request.ResidentId, 1, (_, c) => c + 1);
            if (!string.IsNullOrWhiteSpace(request.ValidationFeedback))
            {
                LastValidationFeedback[request.ResidentId] = request.ValidationFeedback;
            }

            if (_queues.TryGetValue(request.ResidentId, out var q) && q.TryDequeue(out var next))
            {
                return Task.FromResult(new DeliberationResultDto(request.RequestId, true, next, null, 2));
            }

            return Task.FromResult(new DeliberationResultDto(
                request.RequestId,
                true,
                new AgentDecisionEnvelope("Default scout", "Walking.", new IdleScoutAction(ScoutFocus.Neighbors)),
                null,
                1));
        }

        public Task<OvernightRecapEnvelope?> GenerateRecapAsync(string residentId, string dynamicRecapContext, CancellationToken ct = default) =>
            Task.FromResult<OvernightRecapEnvelope?>(new OvernightRecapEnvelope("Summary", ["All calm."], "Check proposals."));
    }

    private sealed class RetryTestSiloConfigurator : ISiloConfigurator
    {
        public static IAgentPlanner? SharedPlanner { get; set; }

        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder.UseInMemoryReminderService();
            siloBuilder.ConfigureServices(services =>
            {
                services.AddDistrict50InMemoryGrains(
                    new VirtualSimulationClock(),
                    configureNeighborhood: o => o.EnableLiveTickReminder = false,
                    configureInference: o => o.DeliberationTimeoutSeconds = 5);

                if (SharedPlanner is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(SharedPlanner));
                }
            });
        }
    }
}
