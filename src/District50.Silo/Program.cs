using System.Diagnostics;
using District50.AI;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Grains;
using District50.Grains.Inference;
using District50.Grains.Notifications;
using District50.Silo.Hubs;
using District50.Silo.Infrastructure;
using District50.Silo.Moderation;
using District50.Silo.Models;
using District50.Silo.Telemetry;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.FileProviders;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Orleans;

var builder = WebApplication.CreateBuilder(args);

var storageMode = builder.Configuration["Database:StorageMode"] ?? "InMemory";
var connectionString = builder.Configuration.GetConnectionString("District50") ?? string.Empty;
var runMigrations = builder.Configuration.GetValue("Database:RunMigrationsOnStartup", defaultValue: false);
var enableLiveTickReminder = builder.Configuration.GetValue("Simulation:EnableLiveTickReminder", defaultValue: true);
var seedDemoNeighborhood = builder.Configuration.GetValue("Simulation:SeedDemoNeighborhood", defaultValue: false);
var enableDevPlaytestControls = builder.Configuration.GetValue("Simulation:EnableDevPlaytestControls", defaultValue: builder.Environment.IsDevelopment());
var tempoArg = builder.Configuration["Simulation:TempoPreset"] ?? nameof(ShardTempoPreset.Live24MinDay);
var tempoPreset = Enum.TryParse<ShardTempoPreset>(tempoArg, ignoreCase: true, out var parsedTempo)
    ? parsedTempo
    : ShardTempoPreset.Live24MinDay;
var timeoutSeconds = builder.Configuration.GetValue("AI:DeliberationTimeoutSeconds", defaultValue: 15);

var aiProvider = builder.Configuration["AI:Provider"] ?? "DeterministicMock";
var aiBaseUrl = builder.Configuration["AI:BaseUrl"] ?? "http://localhost:8000/v1";
var aiModelId = builder.Configuration["AI:ModelId"] ?? "google/gemma-4-E2B-it";
var onnxModelPath = builder.Configuration["AI:OnnxEmbeddingModelPath"] ?? "./models/nomic-embed-text-v1.5/model_quantized.onnx";
var onnxVocabPath = builder.Configuration["AI:OnnxEmbeddingVocabPath"] ?? "./models/nomic-embed-text-v1.5/vocab.txt";

if (string.Equals(storageMode, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddDistrict50PostgresGrains(
        connectionString,
        configureNeighborhood: o =>
        {
            o.EnableLiveTickReminder = enableLiveTickReminder;
            o.TempoPreset = tempoPreset;
        },
        configureInference: o => o.DeliberationTimeoutSeconds = timeoutSeconds);
}
else
{
    builder.Services.AddDistrict50InMemoryGrains(
        configureNeighborhood: o =>
        {
            o.EnableLiveTickReminder = enableLiveTickReminder;
            o.TempoPreset = tempoPreset;
        },
        configureInference: o => o.DeliberationTimeoutSeconds = timeoutSeconds);
}

if (string.Equals(aiProvider, "SelfHosted", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddDistrict50SelfHostedAi(o =>
    {
        o.BaseUrl = aiBaseUrl;
        o.ModelId = aiModelId;
        o.RequestTimeoutSeconds = Math.Max(2, timeoutSeconds - 1);
        o.OnnxEmbeddingModelPath = onnxModelPath;
        o.OnnxEmbeddingVocabPath = onnxVocabPath;
    });
}

builder.Services.AddSingleton<ChatModerationService>();
builder.Services.AddSingleton<FoundingNeighborhoodSeeder>();
builder.Services.AddSingleton<LiveNeighborhoodCoordinator>();
if (enableLiveTickReminder)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<LiveNeighborhoodCoordinator>());
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("District50Client", policy =>
    {
        policy.WithOrigins(
                "http://localhost:5173",
                "http://127.0.0.1:5173",
                "http://localhost:4173",
                "http://127.0.0.1:4173")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

builder.UseOrleans(silo =>
{
    if (string.Equals(storageMode, "Postgres", StringComparison.OrdinalIgnoreCase))
    {
        silo.UseAdoNetClustering(options =>
        {
            options.Invariant = "Npgsql";
            options.ConnectionString = connectionString;
        });

        silo.UseAdoNetReminderService(options =>
        {
            options.Invariant = "Npgsql";
            options.ConnectionString = connectionString;
        });
    }
    else
    {
        silo.UseLocalhostClustering();
        silo.UseInMemoryReminderService();
    }

    if (seedDemoNeighborhood)
    {
        silo.AddStartupTask((sp, ct) => sp.GetRequiredService<FoundingNeighborhoodSeeder>().Execute(ct));
    }
});

builder.Services.AddOutputCache(options =>
{
    options.AddPolicy("SpectatorSnapshot", p => p.Expire(TimeSpan.FromSeconds(2)).SetVaryByRouteValue("shardId").Tag("spectator-snapshots"));
    options.AddPolicy("SpectatorTimelapse", p => p.Expire(TimeSpan.FromSeconds(5)).SetVaryByRouteValue("shardId").SetVaryByQuery("fromTick", "toTick").Tag("spectator-timelapse"));
});

builder.Services
    .AddSignalR()
    .AddMessagePackProtocol();

builder.Services.AddHealthChecks();

var otlpEndpoint = builder.Configuration["OpenTelemetry:OtlpEndpoint"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(District50Telemetry.ServiceName))
    .WithTracing(tracing =>
    {
        tracing.AddSource(District50Telemetry.ServiceName)
            .AddAspNetCoreInstrumentation();

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            tracing.AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint));
        }
    })
    .WithMetrics(metrics =>
    {
        metrics.AddMeter(District50Telemetry.ServiceName)
            .AddAspNetCoreInstrumentation();

        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            metrics.AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint));
        }
    });

var app = builder.Build();

// Register observable gauge for bounded inference queue depth (NFR-08)
var dispatcher = app.Services.GetRequiredService<InferenceDispatcher>();
District50Telemetry.Meter.CreateObservableGauge(
    "district50.inference.queue_depth",
    () => dispatcher.QueuedCount,
    description: "Current pending requests in the bounded IInferencePoolGrain dispatch queue.");

if (string.Equals(storageMode, "Postgres", StringComparison.OrdinalIgnoreCase) && runMigrations)
{
    var migrationsDir = builder.Configuration["Database:MigrationsDirectory"]
        ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "infra", "scripts", "migrations"));
    DatabaseMigrator.RunMigrations(connectionString, migrationsDir, app.Logger);
}

app.UseCors("District50Client");
app.UseOutputCache();

// Serve built production thin aerial 2.5D web client bundle when present
var webDistPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "district50-web", "dist"));
if (Directory.Exists(webDistPath))
{
    var fileProvider = new PhysicalFileProvider(webDistPath);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
}

app.MapHealthChecks("/health");

// ── Cloudflare CDN-cached Read-Only Spectator Endpoints (FR-10, ADR-004, NFR-01) ─────────────

app.MapGet("/api/shards/{shardId}/snapshot", async (string shardId, IGrainFactory grains, HttpContext http) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var snapshot = await neighborhood.GetMapSnapshotAsync();
        var etag = $"\"d50-{snapshot.ShardId}-t{snapshot.CurrentTick}-s{snapshot.OccupiedSeats}\"";
        http.Response.Headers.CacheControl = "public, max-age=3, stale-while-revalidate=5";
        http.Response.Headers.ETag = etag;
        http.Response.Headers["X-District50-Delivery"] = "cdn-spectator-snapshot";
        return Results.Ok(snapshot);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.spectator_snapshot"));
    }
}).CacheOutput("SpectatorSnapshot");

app.MapGet("/api/shards/{shardId}/timelapse", async (string shardId, long? fromTick, long? toTick, IGrainFactory grains, HttpContext http) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var map = await neighborhood.GetMapSnapshotAsync();
        var end = toTick ?? map.CurrentTick;
        var start = fromTick ?? Math.Max(0, end - ShardKeys.TicksPerDay);
        var timelapse = await neighborhood.GetTimelapseAsync(start, end);
        http.Response.Headers.CacheControl = "public, max-age=10";
        return Results.Ok(timelapse);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.timelapse"));
    }
}).CacheOutput("SpectatorTimelapse");

app.MapGet("/api/shards/{shardId}/specialties", async (string shardId, IGrainFactory grains, HttpContext http) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var counts = await neighborhood.GetSpecialtyCountsAsync();
        var result = Enum.GetValues<CraftSpecialty>()
            .Select(spec =>
            {
                var occupied = counts.TryGetValue(spec, out var c) ? c : 0;
                return new SpecialtyAvailabilityDto(
                    spec,
                    BlueprintCatalog.GetProducedResource(spec),
                    occupied,
                    ShardKeys.MaxSeatsPerSpecialty,
                    BlueprintCatalog.IsSpecialtySeatAvailable(occupied),
                    BlueprintCatalog.ShouldShowSpecialtyScarcityBadge(occupied));
            })
            .ToArray();

        http.Response.Headers.CacheControl = "public, max-age=3";
        return Results.Ok(result);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.specialties"));
    }
});

app.MapGet("/api/shards/{shardId}/waitlist", async (string shardId, IGrainFactory grains, HttpContext http) =>
{
    var waitlist = grains.GetGrain<IWaitlistGrain>(shardId);
    var count = await waitlist.GetQueueLengthAsync();
    http.Response.Headers.CacheControl = "public, max-age=3";
    return Results.Ok(new { shardId, queuedCount = count });
});

app.MapGet("/api/shards/{shardId}/demo-resident", (string shardId, FoundingNeighborhoodSeeder seeder) =>
{
    if (seeder.DemoResident is null || !string.Equals(seeder.DemoResident.ShardId, shardId, StringComparison.Ordinal))
    {
        return Results.NotFound(new { error = "DEMO_SEED_DISABLED" });
    }

    return Results.Ok(seeder.DemoResident);
});

app.MapGet("/api/shards/{shardId}/tempo", (string shardId, District50.Grains.Grains.NeighborhoodOptions options) =>
    Results.Ok(new TempoInfoDto(
        shardId,
        options.TempoPreset,
        options.TickIntervalSeconds,
        (ShardKeys.TicksPerDay * options.TickIntervalSeconds) / 60.0,
        enableDevPlaytestControls)));

if (enableDevPlaytestControls)
{
    app.MapPost("/api/dev/shards/{shardId}/residents/{residentId}/run-turn", async (
        string shardId,
        string residentId,
        LiveNeighborhoodCoordinator coordinator,
        CancellationToken ct) =>
        Results.Ok(await coordinator.ExecuteAutonomousAgentTurnAsync(shardId, residentId, consumeCp: true, ct)));

    app.MapPost("/api/dev/shards/{shardId}/advance-ticks", async (
        string shardId,
        int? ticks,
        LiveNeighborhoodCoordinator coordinator,
        CancellationToken ct) =>
        Results.Ok(await coordinator.AdvanceWorldTicksAsync(shardId, ticks ?? 4, ct)));
}

// ── 3-Minute Behavioral Onboarding & Seat Claim (FR-01, NFR-01) ─────────────────────────────

app.MapPost("/api/shards/{shardId}/onboard", async (
    string shardId,
    OnboardingInterviewRequestDto request,
    IGrainFactory grains,
    IHubContext<NeighborhoodHub> hubContext,
    IOutputCacheStore cacheStore,
    CancellationToken ct) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        if (string.IsNullOrWhiteSpace(request.UserId) || string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return Results.BadRequest(CommandResult.Fail("INVALID_ONBOARDING", "UserId and DisplayName are required."));
        }

        // Raw behavioral interview answers (SocialCadence, ConflictTolerance, MaxNoiseTolerance, MinGreenRatio)
        // are vectorized strictly into server-only private_match_vec during initialization and immediately discarded (FR-01).
        var ephemeralBehavioralSeed = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"social:{request.SocialCadence:F2};conflict:{request.ConflictTolerance:F2};noise:{request.MaxNoiseTolerance};green:{request.MinGreenRatio:F2}");

        var waitlist = grains.GetGrain<IWaitlistGrain>(shardId);
        var admission = await waitlist.TryClaimOrEnqueueAsync(
            request.UserId.Trim(),
            request.DisplayName.Trim(),
            request.Specialty,
            request.Aesthetic,
            request.PreferredPlotId,
            request.PriorityTier,
            ephemeralBehavioralSeed);

        if (admission.SeatGranted && admission.AssignedResidentId is not null)
        {
            if (!string.IsNullOrWhiteSpace(request.StandingOrder))
            {
                var resident = grains.GetGrain<IResidentAgentGrain>(admission.AssignedResidentId);
                await resident.SubmitHumanDirectiveAsync(request.StandingOrder, DirectiveKind.StandingOrder);
            }

            var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
            var updatedMap = await neighborhood.GetMapSnapshotAsync();
            await cacheStore.EvictByTagAsync("spectator-snapshots", ct);
            await hubContext.Clients.Group($"shard:{shardId}").SendAsync("MapUpdated", updatedMap, ct);
        }

        return Results.Ok(admission);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.onboard"));
    }
});

// ── Resident Fast-Path Endpoints (NFR-01, FR-07) ────────────────────────────────────────────

app.MapGet("/api/residents/{residentId}", async (string residentId, IGrainFactory grains) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        return Results.Ok(await resident.GetSnapshotAsync());
    }
    catch (InvalidOperationException)
    {
        return Results.NotFound(CommandResult.Fail("RESIDENT_NOT_FOUND", $"Resident '{residentId}' not found."));
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.resident_snapshot"));
    }
});

app.MapPost("/api/residents/{residentId}/checkin", async (string residentId, IGrainFactory grains) =>
{
    var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
    return Results.Ok(await resident.RecordHumanCheckinAsync());
});

app.MapPost("/api/residents/{residentId}/directives", async (string residentId, DirectiveSubmissionBody body, IGrainFactory grains) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        return Results.Ok(await resident.SubmitHumanDirectiveAsync(body.Text, DirectiveKind.DailySteering));
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.submit_directive"));
    }
});

app.MapGet("/api/residents/{residentId}/escalations", async (string residentId, IGrainFactory grains) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        return Results.Ok(await resident.GetPendingEscalationsAsync());
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.pending_escalations"));
    }
});

app.MapPost("/api/residents/{residentId}/escalations/{escalationId:guid}/resolve", async (
    string residentId,
    Guid escalationId,
    ResolveEscalationBody body,
    IGrainFactory grains,
    LiveNeighborhoodCoordinator coordinator,
    CancellationToken ct) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var pending = await resident.GetPendingEscalationsAsync();
        var matching = pending.FirstOrDefault(e => e.EscalationId == escalationId);
        var res = await resident.ResolveEscalationAsync(escalationId, body.Decision, body.ResolutionJson);
        if (res.Succeeded && body.Decision == EscalationStatus.Approved && matching is not null)
        {
            await coordinator.TryLaunchLandmarkFromDecisionCardAsync(matching.ShardId, residentId, matching, ct);
        }

        return Results.Ok(res);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.resolve_escalation"));
    }
});

// ── Stage 2 Landmark Human Chat & Basic Moderation (FR-09) ──────────────────────────────────

app.MapGet("/api/shards/{shardId}/landmarks/{zoneId}/chat", async (
    string shardId,
    string zoneId,
    string userId,
    IGrainFactory grains,
    ChatModerationService moderation) =>
{
    var landmark = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, zoneId));
    var messages = await landmark.GetRecentChatMessagesAsync(userId, 50);
    var visible = messages.Where(m => !moderation.IsMuted(userId, m.SenderUserId)).ToArray();
    return Results.Ok(visible);
});

app.MapPost("/api/shards/{shardId}/landmarks/{zoneId}/chat/report", (
    string shardId,
    string zoneId,
    ChatReportBody body,
    ChatModerationService moderation) =>
{
    var report = moderation.SubmitReport(shardId, zoneId, body.MessageId, body.ReporterUserId, body.TargetUserId, body.Reason);
    return Results.Ok(report);
});

app.MapGet("/api/users/{userId}/mutes", (string userId, ChatModerationService moderation) =>
    Results.Ok(moderation.GetMutedUsers(userId)));

app.MapPost("/api/users/{userId}/mute/{targetUserId}", (string userId, string targetUserId, ChatModerationService moderation) =>
{
    moderation.MuteUser(userId, targetUserId);
    return Results.Ok(new { userId, muted = moderation.GetMutedUsers(userId) });
});

// ── Notification Inbox (FR-11: Day 10/14/19/21 & Waitlist 48h Invites) ──────────────────────

app.MapGet("/api/users/{userId}/notifications", (string userId, IUserNotificationSink sink) =>
    Results.Ok(sink.GetNotificationsForUser(userId, 30)));

app.MapPost("/api/users/{userId}/notifications/{notificationId:guid}/read", (string userId, Guid notificationId, IUserNotificationSink sink) =>
    sink.MarkRead(userId, notificationId) ? Results.Ok(new { read = true }) : Results.NotFound());

app.MapHub<NeighborhoodHub>("/hubs/neighborhood");

await app.RunAsync();

public partial class Program;
