using System.Diagnostics;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Domain.Clock;
using District50.Grains;
using Orleans.Hosting;
using Orleans.TestingHost;
using Xunit;
using Xunit.Abstractions;

namespace District50.Grains.Tests;

[Trait("Category", "LatencyBenchmark")]
public sealed class FastPathLatencyAndWatchdogTests(ITestOutputHelper output)
{
    [Fact]
    public async Task FastPathUnder500MsSlowLlm_All50ResidentsDeliberating_MaintainsP95Under15Ms()
    {
        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<SlowLlm500MsConfigurator>();
        await using var cluster = builder.Build();
        await cluster.DeployAsync();

        try
        {
            var shardId = ShardKeys.DefaultShardId;
            var waitlist = cluster.GrainFactory.GetGrain<IWaitlistGrain>(shardId);
            var neighborhood = cluster.GrainFactory.GetGrain<INeighborhoodGrain>(shardId);
            var specialties = Enum.GetValues<CraftSpecialty>();

            // 1. Seat all 50 active residents
            var residentIds = new List<string>(50);
            for (var i = 0; i < 50; i++)
            {
                var res = await waitlist.TryClaimOrEnqueueAsync(
                    $"lat-user-{i:D2}",
                    $"Citizen {i:D2}",
                    specialties[i % specialties.Length],
                    AestheticTag.MinimalistTimber,
                    preferredPlotId: i + 1);
                Assert.True(res.SeatGranted);
                residentIds.Add(res.AssignedResidentId!);
            }

            // Warm up JIT on fast-path grain routes before timing
            _ = await neighborhood.GetMapSnapshotAsync();
            _ = await cluster.GrainFactory.GetGrain<IResidentAgentGrain>(residentIds[0]).GetSnapshotAsync();
            _ = await cluster.GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, 1)).GetSnapshotAsync();

            // 2. Trigger simultaneous 500ms-slow LLM deliberations across all 50 residents
            var triggerTasks = residentIds
                .Select(id => cluster.GrainFactory.GetGrain<IResidentAgentGrain>(id).TriggerDeliberationAsync("PEAK_CONCURRENCY_BENCH"))
                .ToArray();
            var triggerResults = await Task.WhenAll(triggerTasks);
            Assert.All(triggerResults, r => Assert.True(r.Succeeded));

            // 3. While all 50 residents are actively Deliberating behind the 500ms GPU queue,
            //    measure 250 synchronous fast-path reads, plot inspections, and human directive submissions.
            var latenciesMs = new List<double>(250);

            for (var round = 0; round < 5; round++)
            {
                for (var i = 0; i < 50; i++)
                {
                    var sw = Stopwatch.StartNew();
                    switch ((round + i) % 4)
                    {
                        case 0:
                            var map = await neighborhood.GetMapSnapshotAsync();
                            Assert.Equal(50, map.OccupiedSeats);
                            break;
                        case 1:
                            var snap = await cluster.GrainFactory.GetGrain<IResidentAgentGrain>(residentIds[i]).GetSnapshotAsync();
                            Assert.NotNull(snap);
                            break;
                        case 2:
                            var plot = await cluster.GrainFactory.GetGrain<IPlotGrain>(ShardKeys.PlotKey(shardId, i + 1)).GetSnapshotAsync();
                            Assert.Equal(i + 1, plot.PlotId);
                            break;
                        default:
                            if (round < 2)
                            {
                                var dirRes = await cluster.GrainFactory.GetGrain<IResidentAgentGrain>(residentIds[i])
                                    .SubmitHumanDirectiveAsync("Prioritize courtyard greenery on our block.", DirectiveKind.DailySteering);
                                Assert.True(dirRes.Succeeded);
                            }
                            else
                            {
                                _ = await cluster.GrainFactory.GetGrain<IResidentAgentGrain>(residentIds[i]).GetPendingEscalationsAsync();
                            }

                            break;
                    }

                    sw.Stop();
                    latenciesMs.Add(sw.Elapsed.TotalMilliseconds);
                }
            }

            latenciesMs.Sort();
            var p50 = Percentile(latenciesMs, 0.50);
            var p95 = Percentile(latenciesMs, 0.95);
            var max = latenciesMs[^1];

            output.WriteLine($"50-Resident Slow-LLM (500ms) Fast-Path Benchmark (N={latenciesMs.Count}): P50={p50:F2} ms, P95={p95:F2} ms, Max={max:F2} ms");

            // Phase 1 Exit Gate (NFR-01 in-process Orleans budget): P95 < 15 ms
            Assert.True(p95 < 15.0, $"Fast-path P95 latency {p95:F2} ms exceeded Phase 1 gate of 15.0 ms (P50={p50:F2} ms, Max={max:F2} ms).");
        }
        finally
        {
            await cluster.StopAllSilosAsync();
        }
    }

    [Fact]
    public async Task DeliberationWatchdog_HangingGpuInference_RefundsCpAndFallsBackToIdleCleanly()
    {
        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<HangingLlmWatchdogConfigurator>();
        await using var cluster = builder.Build();
        await cluster.DeployAsync();

        try
        {
            var shardId = $"wd-{Guid.NewGuid():N}"[..16];
            var waitlist = cluster.GrainFactory.GetGrain<IWaitlistGrain>(shardId);
            var seat = await waitlist.TryClaimOrEnqueueAsync("wd-user-1", "Watchdog Citizen", CraftSpecialty.Masonry, AestheticTag.NeoBrutalist, 1);
            Assert.True(seat.SeatGranted);

            var resident = cluster.GrainFactory.GetGrain<IResidentAgentGrain>(seat.AssignedResidentId!);
            var before = await resident.GetSnapshotAsync();
            Assert.Equal(10, before.CivicEnergy);

            // Trigger deliberation against a hanging GPU worker (timeout configured to 2s in test)
            var triggerRes = await resident.TriggerDeliberationAsync("GPU_OUTAGE_SIM");
            Assert.True(triggerRes.Succeeded);

            var mid = await resident.GetSnapshotAsync();
            Assert.Equal(AgentActivityStatus.Deliberating, mid.ActivityStatus);
            Assert.Equal(9, mid.CivicEnergy); // 1 CP provisionally reserved

            // Wait for watchdog timer to fire and recover resident automatically
            var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
            var after = mid;
            while (after.ActivityStatus == AgentActivityStatus.Deliberating && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(100);
                after = await resident.GetSnapshotAsync();
            }

            Assert.Equal(AgentActivityStatus.Idle, after.ActivityStatus);
            Assert.Equal(10, after.CivicEnergy); // Provisionally reserved CP refunded cleanly!
            output.WriteLine($"GPU Outage Watchdog recovered resident to Idle with full CP={after.CivicEnergy}.");
        }
        finally
        {
            await cluster.StopAllSilosAsync();
        }
    }

    private static double Percentile(List<double> sorted, double p)
    {
        var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    private sealed class SlowLlm500MsConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder.UseInMemoryReminderService();
            siloBuilder.ConfigureServices(services =>
            {
                services.AddDistrict50InMemoryGrains(
                    new VirtualSimulationClock(),
                    configureNeighborhood: o => o.EnableLiveTickReminder = false,
                    configureInference: o =>
                    {
                        o.MockPlannerDelayMs = 500;
                        o.WorkerConcurrency = 4;
                        o.DeliberationTimeoutSeconds = 15;
                    });
            });
        }
    }

    private sealed class HangingLlmWatchdogConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder.UseInMemoryReminderService();
            siloBuilder.ConfigureServices(services =>
            {
                services.AddDistrict50InMemoryGrains(
                    new VirtualSimulationClock(),
                    configureNeighborhood: o => o.EnableLiveTickReminder = false,
                    configureInference: o =>
                    {
                        o.SimulatePlannerHang = true;
                        o.DeliberationTimeoutSeconds = 2;
                    });
            });
        }
    }
}
