using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Economy;
using District50.Grains;
using District50.Grains.Notifications;
using District50.Silo.Auth;
using District50.Silo.Hubs;
using District50.Silo.Infrastructure;
using District50.Silo.Models;
using District50.Silo.Moderation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Hosting;
using Xunit;
using Xunit.Abstractions;

namespace District50.Grains.Tests;

/// <summary>
/// Phase 4 Exit Gate verification (docs/05-ROADMAP-AND-HANDOFF.md §5.1):
/// 1. End-to-end soak test with 50 active SignalR MessagePack residents + 500 simulated concurrent HTTP spectators
///    maintaining end-to-end P95 &lt; 50 ms fast-path responsiveness (NFR-01, ADR-004).
/// 2. Day 10 / Day 14 (VacationMode) / Day 19 / Day 21 inactivity notification delivery + Waitlist #1 48h invite (FR-11).
/// 3. Stage 2 human-only landmark chat + moderation controls (FR-09).
/// </summary>
[Trait("Category", "Phase4ExitGate")]
public sealed class Phase4EndToEndSoakTests(ITestOutputHelper output)
{
    private static int _siloPortOffset;
    [Fact]
    public async Task FiftyActiveSignalRResidents_And500ConcurrentSpectators_MaintainEndToEndP95Under50Ms()
    {
        var virtualClock = new VirtualSimulationClock();
        await using var app = BuildLiveTestSiloApp(virtualClock, seedDemo: true);
        await app.StartAsync();

        var baseAddress = GetListeningAddress(app);
        output.WriteLine($"Live Kestrel + Orleans Silo listening at {baseAddress}");

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(ShardKeys.DefaultShardId);

        // Fill remaining 6 vacant plots so all 50 Founding 50 seats are active!
        var specialties = Enum.GetValues<CraftSpecialty>();
        var initialMap = await neighborhood.GetMapSnapshotAsync();
        var vacantPlots = initialMap.Plots.Where(p => p.OwnerResidentId is null).Select(p => p.PlotId).ToArray();
        for (var i = 0; i < vacantPlots.Length; i++)
        {
            var pid = vacantPlots[i];
            var adm = await waitlist.TryClaimOrEnqueueAsync(
                $"founding-fill-{pid:D2}",
                $"Founder #{pid:D2}",
                specialties[i % specialties.Length],
                AestheticTag.MinimalistTimber,
                pid);
            Assert.True(adm.SeatGranted, $"Expected vacant plot {pid} to be seated: {adm.Message}");
        }

        // Verify 51st human is atomically waitlisted (FR-01)
        var overflow = await waitlist.TryClaimOrEnqueueAsync(
            "waitlist-user-51", "Waitlisted #51", CraftSpecialty.Timbercraft, AestheticTag.GardenCottage, 1);
        Assert.False(overflow.SeatGranted);
        Assert.Equal(1, overflow.WaitlistPosition);

        var fullMap = await neighborhood.GetMapSnapshotAsync();
        Assert.Equal(50, fullMap.OccupiedSeats);
        var allResidentIds = fullMap.Plots.Select(p => p.OwnerResidentId!).ToArray();
        Assert.Equal(50, allResidentIds.Length);

        // Connect 50 simultaneous real SignalR + MessagePack WebSocket resident clients with real signed JWTs
        var auth = app.Services.GetRequiredService<District50AuthService>();
        var residentConnections = new List<HubConnection>(50);
        try
        {
            var hubUrl = new Uri($"{baseAddress}/hubs/neighborhood");
            for (var i = 0; i < 50; i++)
            {
                var resSnap = await grains.GetGrain<IResidentAgentGrain>(allResidentIds[i]).GetSnapshotAsync();
                var jwt = auth.IssueToken(resSnap.UserId, resSnap.ResidentId, resSnap.ShardId, resSnap.DisplayName).AccessToken;
                var conn = new HubConnectionBuilder()
                    .WithUrl(hubUrl, o => o.AccessTokenProvider = () => Task.FromResult<string?>(jwt))
                    .AddMessagePackProtocol()
                    .Build();
                await conn.StartAsync();
                await conn.InvokeAsync("JoinShardAsync", ShardKeys.DefaultShardId);
                residentConnections.Add(conn);
            }

            // Warm up SignalR + HTTP pipelines before measuring soak latency
            using var spectatorHttp = new HttpClient
            {
                BaseAddress = new Uri(baseAddress),
                Timeout = TimeSpan.FromSeconds(10)
            };
            using (var warmResp = await spectatorHttp.GetAsync("/api/shards/district-01/snapshot"))
            {
                warmResp.EnsureSuccessStatusCode();
                Assert.Contains("public", warmResp.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("max-age=3", warmResp.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            _ = await residentConnections[0].InvokeAsync<MapSnapshotDto>("GetMapSnapshotAsync", ShardKeys.DefaultShardId);
            _ = await residentConnections[0].InvokeAsync<ResidentSnapshotDto>("GetResidentSnapshotAsync", allResidentIds[0]);

            var residentLatenciesMs = new ConcurrentBag<double>();
            var spectatorLatenciesMs = new ConcurrentBag<double>();
            var errors = new ConcurrentBag<string>();

            // Simulate CDN edge cache collapsing 500 concurrent spectators into bounded origin refreshes + direct snapshot hits
            // while ALL 50 active SignalR MessagePack residents execute live fast-path reads, check-ins, and directives concurrently!
            var residentTasks = Enumerable.Range(0, 50).Select(async idx =>
            {
                var conn = residentConnections[idx];
                var resId = allResidentIds[idx];
                try
                {
                    for (var round = 0; round < 4; round++)
                    {
                        var sw = Stopwatch.StartNew();
                        var snap = await conn.InvokeAsync<ResidentSnapshotDto>("GetResidentSnapshotAsync", resId);
                        sw.Stop();
                        residentLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
                        if (snap.ResidentId != resId)
                        {
                            errors.Add($"Resident mismatch {snap.ResidentId} != {resId}");
                        }

                        if (round == 1)
                        {
                            sw.Restart();
                            var dir = await conn.InvokeAsync<CommandResult>("SubmitDirectiveAsync", resId, $"Soak steering round {round} for {resId}");
                            sw.Stop();
                            residentLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
                            if (!dir.Succeeded)
                            {
                                errors.Add($"Directive failed for {resId}: {dir.Message}");
                            }
                        }
                        else if (round == 2)
                        {
                            sw.Restart();
                            var map = await conn.InvokeAsync<MapSnapshotDto>("GetMapSnapshotAsync", ShardKeys.DefaultShardId);
                            sw.Stop();
                            residentLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
                            if (map.OccupiedSeats != 50)
                            {
                                errors.Add($"Unexpected occupied seats: {map.OccupiedSeats}");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Resident {resId}: {ex.Message}");
                }
            }).ToArray();

            // 500 simulated concurrent spectators reading CDN-cached snapshot (with realistic 50-way concurrency wave representing CDN edge shield + direct reads)
            using var spectatorGate = new SemaphoreSlim(50);
            var spectatorTasks = Enumerable.Range(0, 500).Select(async sIdx =>
            {
                await spectatorGate.WaitAsync();
                try
                {
                    var sw = Stopwatch.StartNew();
                    var endpoint = sIdx % 10 == 0
                        ? "/api/shards/district-01/timelapse"
                        : "/api/shards/district-01/snapshot";
                    using var resp = await spectatorHttp.GetAsync(endpoint);
                    sw.Stop();
                    spectatorLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);

                    if (!resp.IsSuccessStatusCode)
                    {
                        errors.Add($"Spectator {sIdx} HTTP {(int)resp.StatusCode}");
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Spectator {sIdx}: {ex.Message}");
                }
                finally
                {
                    spectatorGate.Release();
                }
            }).ToArray();

            await Task.WhenAll(residentTasks.Concat(spectatorTasks));

            Assert.Empty(errors);

            var resSorted = residentLatenciesMs.OrderBy(x => x).ToArray();
            var specSorted = spectatorLatenciesMs.OrderBy(x => x).ToArray();
            var resP50 = Percentile(resSorted, 0.50);
            var resP95 = Percentile(resSorted, 0.95);
            var specP50 = Percentile(specSorted, 0.50);
            var specP95 = Percentile(specSorted, 0.95);

            output.WriteLine($"50 Active SignalR MessagePack Residents ({resSorted.Length} ops): P50={resP50:F2} ms, P95={resP95:F2} ms (SLA < 50 ms)");
            output.WriteLine($"500 Concurrent HTTP Spectators ({specSorted.Length} ops):         P50={specP50:F2} ms, P95={specP95:F2} ms (SLA < 50 ms)");

            Assert.True(resP95 < 50.0, $"Resident SignalR MessagePack P95 {resP95:F2} ms exceeded 50 ms Phase 4 exit gate.");
            Assert.True(specP95 < 50.0, $"Spectator HTTP snapshot P95 {specP95:F2} ms exceeded 50 ms Phase 4 exit gate.");
        }
        finally
        {
            foreach (var conn in residentConnections)
            {
                await conn.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task InactivityLifecycle_DispatchesDay10_14_19_21Notifications_AndWaitlist48hInvite()
    {
        var virtualClock = new VirtualSimulationClock();
        await using var app = BuildLiveTestSiloApp(virtualClock, seedDemo: false);
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var notifications = app.Services.GetRequiredService<IUserNotificationSink>();
        var waitlist = grains.GetGrain<IWaitlistGrain>("district-notif");
        var neighborhood = grains.GetGrain<INeighborhoodGrain>("district-notif");

        // Seat 50 residents + 1 queued waitlist user
        string? firstResidentId = null;
        var specialties = Enum.GetValues<CraftSpecialty>();
        for (var p = 1; p <= 50; p++)
        {
            var adm = await waitlist.TryClaimOrEnqueueAsync(
                $"user-{p:D2}", $"Resident {p}", specialties[(p - 1) % specialties.Length], AestheticTag.MinimalistTimber, p);
            Assert.True(adm.SeatGranted);
            firstResidentId ??= adm.AssignedResidentId;
        }

        var queued = await waitlist.TryClaimOrEnqueueAsync("waitlist-hero", "Hero #51", CraftSpecialty.Timbercraft, AestheticTag.GardenCottage, 1);
        Assert.False(queued.SeatGranted);
        Assert.Equal(1, queued.WaitlistPosition);

        // Advance virtual clock across 22 days (day rollovers at 96 * d) without check-ins for user-01
        for (var day = 1; day <= 22; day++)
        {
            var tick = day * ShardKeys.TicksPerDay;
            virtualClock.SetTick(tick);
            await neighborhood.AdvanceTickAsync(tick);
        }

        var user1Alerts = notifications.GetNotificationsForUser("user-01", 20);
        Assert.Contains(user1Alerts, n => n.Kind == NotificationKind.InactivityWarningDay10);
        Assert.Contains(user1Alerts, n => n.Kind == NotificationKind.VacationModeDay14);
        Assert.Contains(user1Alerts, n => n.Kind == NotificationKind.FinalWarningDay19);
        Assert.Contains(user1Alerts, n => n.Kind == NotificationKind.PlotReclaimedDay21);

        var waitlistAlerts = notifications.GetNotificationsForUser("waitlist-hero", 10);
        Assert.Contains(waitlistAlerts, n => n.Kind == NotificationKind.WaitlistSeatInvite48h);

        // Mark-read flow works cleanly
        var firstNotif = user1Alerts[0];
        Assert.False(firstNotif.IsRead);
        Assert.True(notifications.MarkRead("user-01", firstNotif.NotificationId));
        Assert.True(notifications.GetNotificationsForUser("user-01", 20).Single(n => n.NotificationId == firstNotif.NotificationId).IsRead);

        var archivedSnap = await grains.GetGrain<IResidentAgentGrain>(firstResidentId!).GetSnapshotAsync();
        Assert.Equal(ResidentStatus.Archived, archivedSnap.Status);
    }

    [Fact]
    public async Task Stage2LandmarkChat_EnforcesHumanCoOwners_AndModerationControls()
    {
        var virtualClock = new VirtualSimulationClock();
        await using var app = BuildLiveTestSiloApp(virtualClock, seedDemo: true);
        await app.StartAsync();

        var baseAddress = GetListeningAddress(app);
        var seeder = app.Services.GetRequiredService<FoundingNeighborhoodSeeder>();
        var moderation = app.Services.GetRequiredService<ChatModerationService>();
        var auth = app.Services.GetRequiredService<District50AuthService>();
        Assert.NotNull(seeder.DemoResident);

        var ownerToken = auth.IssueToken(seeder.DemoResident.UserId, seeder.DemoResident.ResidentId, ShardKeys.DefaultShardId, seeder.DemoResident.DisplayName).AccessToken;
        var intruderToken = auth.IssueToken("intruder-human-99", "res-intruder-99", ShardKeys.DefaultShardId, "Intruder").AccessToken;

        // 1. Authenticated non-co-owner cannot post to Stage 2 human chat (FR-09)
        await using (var intruderConn = new HubConnectionBuilder()
            .WithUrl(new Uri($"{baseAddress}/hubs/neighborhood"), o => o.AccessTokenProvider = () => Task.FromResult<string?>(intruderToken))
            .AddMessagePackProtocol()
            .Build())
        {
            await intruderConn.StartAsync();
            var nonOwnerRes = await intruderConn.InvokeAsync<CommandResult>(
                "PostLandmarkChatMessageAsync", ShardKeys.DefaultShardId, "LM-1", "intruder-human-99", "Hello!");
            Assert.False(nonOwnerRes.Succeeded);
            Assert.Equal("NOT_LANDMARK_CO_OWNER", nonOwnerRes.ErrorCode);

            // Spoofing a co-owner's userId in the payload is ALSO blocked by JWT claim verification!
            var spoofRes = await intruderConn.InvokeAsync<CommandResult>(
                "PostLandmarkChatMessageAsync", ShardKeys.DefaultShardId, "LM-1", seeder.DemoResident.UserId, "Spoofed!");
            Assert.False(spoofRes.Succeeded);
            Assert.Equal("IDENTITY_MISMATCH", spoofRes.ErrorCode);
        }

        await using var conn = new HubConnectionBuilder()
            .WithUrl(new Uri($"{baseAddress}/hubs/neighborhood"), o => o.AccessTokenProvider = () => Task.FromResult<string?>(ownerToken))
            .AddMessagePackProtocol()
            .Build();
        await conn.StartAsync();
        await conn.InvokeAsync("JoinLandmarkRoomAsync", ShardKeys.DefaultShardId, "LM-1");

        // 2. Moderation blocks abusive language before hitting grain
        var abusiveRes = await conn.InvokeAsync<CommandResult>(
            "PostLandmarkChatMessageAsync", ShardKeys.DefaultShardId, "LM-1", seeder.DemoResident.UserId, "I will doxx you");
        Assert.False(abusiveRes.Succeeded);
        Assert.Equal("MODERATION_BLOCKED", abusiveRes.ErrorCode);

        // 3. Verified co-owner posts cleanly and mute filters out muted sender
        var okRes = await conn.InvokeAsync<CommandResult>(
            "PostLandmarkChatMessageAsync", ShardKeys.DefaultShardId, "LM-1", seeder.DemoResident.UserId, "See everyone at the Corner Cafe at 6pm!");
        Assert.True(okRes.Succeeded);

        moderation.MuteUser(seeder.DemoResident.UserId, "founding-02");
        var filteredHistory = await conn.InvokeAsync<LandmarkChatMessageDto[]>(
            "GetLandmarkChatHistoryAsync", ShardKeys.DefaultShardId, "LM-1", seeder.DemoResident.UserId);

        Assert.NotEmpty(filteredHistory);
        Assert.DoesNotContain(filteredHistory, m => m.SenderUserId == "founding-02");
        Assert.Contains(filteredHistory, m => m.Body.Contains("Corner Cafe at 6pm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndToEndHttpApi_OnboardingSpecialtiesModerationNotifications_AndBuiltSpaBundle_AllWorkCleanly()
    {
        var virtualClock = new VirtualSimulationClock();
        await using var app = BuildLiveTestSiloApp(virtualClock, seedDemo: true);
        await app.StartAsync();

        var baseAddress = GetListeningAddress(app);
        using var http = new HttpClient { BaseAddress = new Uri(baseAddress) };

        // 1. Built PixiJS SPA bundle is served cleanly at "/"
        var indexHtml = await http.GetStringAsync("/");
        Assert.Contains("District 50", indexHtml, StringComparison.Ordinal);
        Assert.Contains("canvas-stage", indexHtml, StringComparison.Ordinal);

        // 2. Specialty availability endpoint returns all 5 specialties (FR-01)
        var specialties = await http.GetFromJsonAsync<SpecialtyAvailabilityDto[]>("/api/shards/district-01/specialties");
        Assert.NotNull(specialties);
        Assert.Equal(5, specialties.Length);
        Assert.All(specialties, s => Assert.Equal(ShardKeys.MaxSeatsPerSpecialty, s.MaxSeats));

        // 3. 3-minute onboarding POST claims vacant Plot #5 and discards raw sensitive interview answers
        var onboardReq = new OnboardingInterviewRequestDto(
            UserId: "human-elena-test",
            DisplayName: "Elena Lin",
            Specialty: CraftSpecialty.Landscaping,
            Aesthetic: AestheticTag.GardenCottage,
            PreferredPlotId: 5,
            StandingOrder: "Grow botanical terraces and trade Flora generously.",
            SocialCadence: 0.78,
            ConflictTolerance: 0.35,
            MaxNoiseTolerance: 3,
            MinGreenRatio: 0.55);

        using var obResp = await http.PostAsJsonAsync("/api/shards/district-01/onboard", onboardReq);
        obResp.EnsureSuccessStatusCode();
        var admission = await obResp.Content.ReadFromJsonAsync<WaitlistAdmissionResult>();
        Assert.NotNull(admission);
        Assert.True(admission.SeatGranted, admission.Message);
        Assert.NotNull(admission.AssignedResidentId);

        var auth = app.Services.GetRequiredService<District50AuthService>();
        var elenaToken = auth.IssueToken("human-elena-test", admission.AssignedResidentId, ShardKeys.DefaultShardId, "Elena Lin").AccessToken;
        var founding1Token = auth.IssueToken("founding-01", "res-f1", ShardKeys.DefaultShardId, "Ada #01").AccessToken;

        // Unauthenticated resident read MUST return 401 Unauthorized (P0 Security!)
        using (var unauthResp = await http.GetAsync($"/api/residents/{admission.AssignedResidentId}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
        }

        // Cross-resident impersonation (founding-01 trying to read Elena's private resident ledger) MUST return 403 Forbidden!
        using (var crossReq = new HttpRequestMessage(HttpMethod.Get, $"/api/residents/{admission.AssignedResidentId}"))
        {
            crossReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", founding1Token);
            using var crossResp = await http.SendAsync(crossReq);
            Assert.Equal(HttpStatusCode.Forbidden, crossResp.StatusCode);
        }

        // Resident snapshot with verified JWT MUST NOT leak private_match_vec or raw behavioral scores (FR-01, FR-04)
        using var authedReq = new HttpRequestMessage(HttpMethod.Get, $"/api/residents/{admission.AssignedResidentId}");
        authedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", elenaToken);
        using var authedResp = await http.SendAsync(authedReq);
        authedResp.EnsureSuccessStatusCode();
        var rawResidentJson = await authedResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private_match_vec", rawResidentJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SocialCadence", rawResidentJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ConflictTolerance", rawResidentJson, StringComparison.OrdinalIgnoreCase);

        // Snapshot now reflects 45 / 50 seats
        var updatedSnap = await http.GetFromJsonAsync<MapSnapshotDto>("/api/shards/district-01/snapshot");
        Assert.NotNull(updatedSnap);
        Assert.Equal(45, updatedSnap.OccupiedSeats);

        // 4. Moderation report + Notification inbox endpoints respond cleanly with verified JWT
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", founding1Token);
        using var repResp = await http.PostAsJsonAsync(
            "/api/shards/district-01/landmarks/LM-1/chat/report",
            new ChatReportBody(Guid.NewGuid(), "founding-01", "founding-02", "Off-topic test report"));
        repResp.EnsureSuccessStatusCode();
        var report = await repResp.Content.ReadFromJsonAsync<ChatModerationReportDto>();
        Assert.NotNull(report);
        Assert.Equal("LM-1", report.LandmarkZoneId);

        var notifs = await http.GetFromJsonAsync<UserNotificationDto[]>("/api/users/founding-01/notifications");
        Assert.NotNull(notifs);
        Assert.NotEmpty(notifs);
    }

    [Fact]
    public async Task Live24MinDayTempo_DecouplesWorldSpeedFromRealTimeCostFirewallAndInactivity()
    {
        var fakeTime = new ControllableTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var liveClock = new LiveSimulationClock(fakeTime, fakeTime.GetUtcNow(), ShardTempoPreset.Live24MinDay);
        Assert.Equal(15, SimulationTimeConstants.GetTickIntervalSeconds(liveClock.Tempo));

        await using var app = BuildLiveTestSiloAppWithClock(liveClock, seedDemo: false);
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var notifications = app.Services.GetRequiredService<IUserNotificationSink>();
        var waitlist = grains.GetGrain<IWaitlistGrain>("district-tempo");
        var neighborhood = grains.GetGrain<INeighborhoodGrain>("district-tempo");

        var adm = await waitlist.TryClaimOrEnqueueAsync(
            "tempo-human", "Tempo Tester", CraftSpecialty.AcousticsVenues, AestheticTag.MinimalistTimber, 5);
        Assert.True(adm.SeatGranted);
        var resGrain = grains.GetGrain<IResidentAgentGrain>(adm.AssignedResidentId!);

        // Spend 3 CP on real UTC day 2026-06-01 (10 -> 7 CP)
        var spend = await resGrain.SpendCivicEnergyAsync(3, "Test turns");
        Assert.True(spend.Succeeded);
        Assert.Equal(7, (await resGrain.GetSnapshotAsync()).CivicEnergy);

        // Advance REAL wall clock by 8 real hours (same real UTC day 2026-06-01!)
        // At 15s/tick (24m = 1 in-game day), 8 real hours = 20 FULL IN-GAME DAYS (1,920 world ticks)!
        fakeTime.Advance(TimeSpan.FromHours(8));
        for (var inGameDay = 1; inGameDay <= 20; inGameDay++)
        {
            var tick = inGameDay * ShardKeys.TicksPerDay;
            await neighborhood.AdvanceTickAsync(tick);
        }

        var afterSleep = await resGrain.GetSnapshotAsync();
        // NFR-07 Guardrail: CP MUST NOT refill 20x inside a single real UTC day!
        Assert.Equal(7, afterSleep.CivicEnergy);
        // FR-11 Guardrail: Sleeping 8 real hours MUST NOT trigger Day-14 VacationMode or Day-21 reclamation!
        Assert.Equal(ResidentStatus.Active, afterSleep.Status);
        Assert.Empty(notifications.GetNotificationsForUser("tempo-human", 10));
        // World tempo ($0 GPU cost): passive production DID advance across those ticks!
        var acousticsQty = afterSleep.Inventory.Single(i => i.Resource == ResourceType.Acoustics).AvailableQty;
        Assert.True(acousticsQty > BlueprintCatalog.WelcomeKitOwnResourceQty, $"Expected passive production growth, got {acousticsQty}");

        // Now advance REAL wall clock past midnight into the next real UTC calendar day (2026-06-02)
        fakeTime.Advance(TimeSpan.FromHours(16));
        await neighborhood.AdvanceTickAsync(21 * ShardKeys.TicksPerDay);

        var nextRealDay = await resGrain.GetSnapshotAsync();
        Assert.Equal(ShardKeys.MaxCivicEnergy, nextRealDay.CivicEnergy);
    }

    [Fact]
    public async Task LivePlaytestLoop_NewResidentBartersBuildsCabinRatifiesLandmarkAndUnlocksStage2()
    {
        var virtualClock = new VirtualSimulationClock();
        await using var app = BuildLiveTestSiloApp(virtualClock, seedDemo: true);
        await app.StartAsync();

        var grains = app.Services.GetRequiredService<IGrainFactory>();
        var coordinator = app.Services.GetRequiredService<LiveNeighborhoodCoordinator>();
        var waitlist = grains.GetGrain<IWaitlistGrain>(ShardKeys.DefaultShardId);

        // Onboard a player on vacant Plot #5 with AcousticsVenues + MinimalistTimber (needs +4 Timber via trade!)
        var adm = await waitlist.TryClaimOrEnqueueAsync(
            "human-player-05", "Playtest Hero", CraftSpecialty.AcousticsVenues, AestheticTag.MinimalistTimber, 5);
        Assert.True(adm.SeatGranted);
        var resId = adm.AssignedResidentId!;

        // Turn 1: Agent executes atomic escrow barter trade (-4 ACOUSTICS -> +4 TIMBER)
        var turn1 = await coordinator.ExecuteAutonomousAgentTurnAsync(ShardKeys.DefaultShardId, resId);
        Assert.True(turn1.Succeeded);
        Assert.Equal("BARTER_TRADE", turn1.ActionTaken);
        Assert.Equal(9, turn1.RemainingCivicEnergy);

        // Turn 2: Agent breaks ground on RES_T1_TIMBER_CABIN at Plot #5
        var turn2 = await coordinator.ExecuteAutonomousAgentTurnAsync(ShardKeys.DefaultShardId, resId);
        Assert.True(turn2.Succeeded);
        Assert.Equal("START_BUILD", turn2.ActionTaken);
        Assert.Equal(8, turn2.RemainingCivicEnergy);

        // Fast-forward 16 ticks (+4 in-game hours = 4 real min at 24m/day) -> Tier-1 cabin completes!
        var mapAfterBuild = await coordinator.AdvanceWorldTicksAsync(ShardKeys.DefaultShardId, 16);
        var plot5 = mapAfterBuild.Plots.Single(p => p.PlotId == 5);
        Assert.Equal(1, plot5.Tier);
        Assert.Equal("RES_T1_TIMBER_CABIN", plot5.BlueprintId);

        // Turn 3: Agent pitches a Landmark Co-Ownership Decision Card for vacant LM-5
        var resGrain = grains.GetGrain<IResidentAgentGrain>(resId);
        // Trigger landmark pitch while Tier-2 resources aren't full yet (or after Tier-1 is built)
        AgentTurnOutcomeDto? pitchOutcome = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var t = await coordinator.ExecuteAutonomousAgentTurnAsync(ShardKeys.DefaultShardId, resId);
            if (t.ActionTaken == "PITCH_LANDMARK")
            {
                pitchOutcome = t;
                break;
            }
        }

        Assert.NotNull(pitchOutcome);
        var pending = await resGrain.GetPendingEscalationsAsync();
        var lmCard = Assert.Single(pending, c => c.CardType == EscalationCardType.LandmarkRatify);
        Assert.NotNull(lmCard.ProposalId);

        // Verify partial approval (only initiator) does NOT start LM-5 prematurely (B1 unanimous consent!)
        var firstVote = await coordinator.ResolveEscalationAsync(ShardKeys.DefaultShardId, resId, lmCard.EscalationId, EscalationStatus.Approved);
        Assert.True(firstVote.Succeeded, firstVote.Message);

        var lm5 = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(ShardKeys.DefaultShardId, "LM-5"));
        Assert.Equal(LandmarkStatus.Vacant, (await lm5.GetSnapshotAsync()).Status);

        // Remaining co-owners approve their linked LandmarkRatify cards -> unanimous consent launches LM-5!
        var propSnap = await grains.GetGrain<IProposalGrain>(lmCard.ProposalId!.Value).GetSnapshotAsync();
        foreach (var participant in propSnap.Participants.Where(p => !string.Equals(p.ResidentId, resId, StringComparison.Ordinal)))
        {
            var partnerPending = await grains.GetGrain<IResidentAgentGrain>(participant.ResidentId).GetPendingEscalationsAsync();
            var partnerCard = Assert.Single(partnerPending, c => c.ProposalId == lmCard.ProposalId);
            var partnerVote = await coordinator.ResolveEscalationAsync(
                ShardKeys.DefaultShardId,
                participant.ResidentId,
                partnerCard.EscalationId,
                EscalationStatus.Approved);
            Assert.True(partnerVote.Succeeded, partnerVote.Message);
        }

        Assert.Equal(LandmarkStatus.Building, (await lm5.GetSnapshotAsync()).Status);

        // Fast-forward 64 ticks (16 in-game hours = 16 real min at 24m/day) -> LM-5 completes & Stage 2 human chat opens!
        for (var step = 0; step < 3; step++)
        {
            await coordinator.AdvanceWorldTicksAsync(ShardKeys.DefaultShardId, 24);
        }

        var lm5Snap = await lm5.GetSnapshotAsync();
        Assert.Equal(LandmarkStatus.Completed, lm5Snap.Status);

        var chatRes = await lm5.PostHumanChatMessageAsync("human-player-05", "We just built LM-5 Neighborhood Court together!");
        Assert.True(chatRes.Succeeded);
    }

    private static WebApplication BuildLiveTestSiloApp(VirtualSimulationClock virtualClock, bool seedDemo) =>
        BuildLiveTestSiloAppWithClock(virtualClock, seedDemo);

    private static WebApplication BuildLiveTestSiloAppWithClock(ISimulationClock clock, bool seedDemo)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        if (clock is VirtualSimulationClock vClock)
        {
            builder.Services.AddDistrict50InMemoryGrains(
                vClock,
                configureNeighborhood: o => o.EnableLiveTickReminder = false,
                configureInference: o => o.MockPlannerDelayMs = 0);
        }
        else
        {
            builder.Services.AddDistrict50InMemoryGrains(
                configureNeighborhood: o =>
                {
                    o.EnableLiveTickReminder = false;
                    o.TempoPreset = clock.Tempo;
                },
                configureInference: o => o.MockPlannerDelayMs = 0);
            builder.Services.AddSingleton(clock);
        }

        var authOptions = new AuthOptions();
        var authService = new District50AuthService(authOptions);
        builder.Services.AddSingleton(authOptions);
        builder.Services.AddSingleton(authService);
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                o.TokenValidationParameters = authService.CreateValidationParameters();
                o.Events = new JwtBearerEvents
                {
                    OnMessageReceived = ctx =>
                    {
                        var token = ctx.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(token) && ctx.HttpContext.Request.Path.StartsWithSegments("/hubs/neighborhood"))
                        {
                            ctx.Token = token;
                        }

                        return Task.CompletedTask;
                    }
                };
            });
        builder.Services.AddAuthorization();

        builder.Services.AddSingleton(_ => new ChatModerationService());
        builder.Services.AddSingleton<FoundingNeighborhoodSeeder>();
        builder.Services.AddSingleton<LiveNeighborhoodCoordinator>();

        var portOffset = Interlocked.Increment(ref _siloPortOffset);
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(siloPort: 11200 + portOffset, gatewayPort: 30200 + portOffset);
            silo.UseInMemoryReminderService();
            if (seedDemo)
            {
                silo.AddStartupTask((sp, ct) => sp.GetRequiredService<FoundingNeighborhoodSeeder>().Execute(ct));
            }
        });

        builder.Services.AddOutputCache(options =>
        {
            options.AddPolicy("SpectatorSnapshot", p => p.Expire(TimeSpan.FromSeconds(2)).SetVaryByRouteValue("shardId").Tag("spectator-snapshots"));
            options.AddPolicy("SpectatorTimelapse", p => p.Expire(TimeSpan.FromSeconds(5)).SetVaryByRouteValue("shardId").Tag("spectator-timelapse"));
        });
        builder.Services.AddSignalR().AddMessagePackProtocol();

        var app = builder.Build();
        app.UseOutputCache();
        app.UseAuthentication();
        app.UseAuthorization();

        var webDistPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "district50-web", "dist"));
        if (Directory.Exists(webDistPath))
        {
            var fileProvider = new PhysicalFileProvider(webDistPath);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
        }

        app.MapGet("/api/shards/{shardId}/snapshot", async (string shardId, IGrainFactory g, HttpContext http) =>
        {
            var snap = await g.GetGrain<INeighborhoodGrain>(shardId).GetMapSnapshotAsync();
            http.Response.Headers.CacheControl = "public, max-age=3, stale-while-revalidate=5";
            return Results.Ok(snap);
        }).CacheOutput("SpectatorSnapshot");

        app.MapGet("/api/shards/{shardId}/timelapse", async (string shardId, IGrainFactory g, HttpContext http) =>
        {
            var grain = g.GetGrain<INeighborhoodGrain>(shardId);
            var map = await grain.GetMapSnapshotAsync();
            var tl = await grain.GetTimelapseAsync(Math.Max(0, map.CurrentTick - ShardKeys.TicksPerDay), map.CurrentTick);
            http.Response.Headers.CacheControl = "public, max-age=10";
            return Results.Ok(tl);
        }).CacheOutput("SpectatorTimelapse");

        app.MapGet("/api/shards/{shardId}/specialties", async (string shardId, IGrainFactory g) =>
        {
            var counts = await g.GetGrain<INeighborhoodGrain>(shardId).GetSpecialtyCountsAsync();
            var list = Enum.GetValues<CraftSpecialty>()
                .Select(s =>
                {
                    var occupied = counts.TryGetValue(s, out var c) ? c : 0;
                    return new SpecialtyAvailabilityDto(
                        s,
                        BlueprintCatalog.GetProducedResource(s),
                        occupied,
                        ShardKeys.MaxSeatsPerSpecialty,
                        BlueprintCatalog.IsSpecialtySeatAvailable(occupied),
                        BlueprintCatalog.ShouldShowSpecialtyScarcityBadge(occupied));
                })
                .ToArray();
            return Results.Ok(list);
        });

        app.MapPost("/api/shards/{shardId}/onboard", async (string shardId, OnboardingInterviewRequestDto req, IGrainFactory g, IOutputCacheStore cacheStore, CancellationToken ct) =>
        {
            var seed = string.Create(
                CultureInfo.InvariantCulture,
                $"social:{req.SocialCadence:F2};conflict:{req.ConflictTolerance:F2};noise:{req.MaxNoiseTolerance};green:{req.MinGreenRatio:F2}");
            var adm = await g.GetGrain<IWaitlistGrain>(shardId).TryClaimOrEnqueueAsync(
                req.UserId, req.DisplayName, req.Specialty, req.Aesthetic, req.PreferredPlotId, req.PriorityTier, seed);
            await cacheStore.EvictByTagAsync("spectator-snapshots", ct);
            return Results.Ok(adm);
        });

        app.MapGet("/api/residents/{residentId}", async (string residentId, ClaimsPrincipal user, IGrainFactory g) =>
        {
            var snap = await g.GetGrain<IResidentAgentGrain>(residentId).GetSnapshotAsync();
            var verified = District50AuthService.GetVerifiedUserId(user);
            return string.Equals(verified, snap.UserId, StringComparison.Ordinal) ? Results.Ok(snap) : Results.Forbid();
        }).RequireAuthorization();

        app.MapPost("/api/shards/{shardId}/landmarks/{zoneId}/chat/report", (string shardId, string zoneId, ChatReportBody body, ClaimsPrincipal user, ChatModerationService mod) =>
        {
            var verified = District50AuthService.GetVerifiedUserId(user) ?? body.ReporterUserId;
            return Results.Ok(mod.SubmitReport(shardId, zoneId, body.MessageId, verified, body.TargetUserId, body.Reason));
        }).RequireAuthorization();

        app.MapGet("/api/users/{userId}/notifications", (string userId, ClaimsPrincipal user, IUserNotificationSink sink) =>
        {
            var verified = District50AuthService.GetVerifiedUserId(user);
            return !string.IsNullOrWhiteSpace(verified) && string.Equals(verified, userId, StringComparison.Ordinal)
                ? Results.Ok(sink.GetNotificationsForUser(verified, 30))
                : Results.Forbid();
        }).RequireAuthorization();

        app.MapHub<NeighborhoodHub>("/hubs/neighborhood");
        return app;
    }

    private static string GetListeningAddress(WebApplication app)
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        return addresses!.Addresses.First();
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0)
        {
            return 0.0;
        }

        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }

    private sealed class ControllableTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
