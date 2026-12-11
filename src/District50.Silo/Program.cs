using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using District50.AI;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Grains;
using District50.Grains.Grains;
using District50.Grains.Inference;
using District50.Grains.Notifications;
using District50.Silo.Auth;
using District50.Silo.Hubs;
using District50.Silo.Infrastructure;
using District50.Silo.Models;
using District50.Silo.Moderation;
using District50.Silo.Telemetry;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.FileProviders;
using Npgsql;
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
var webhookUrl = builder.Configuration["Notifications:WebhookUrl"];
var userWebhooks = builder.Configuration.GetSection("Notifications:UserWebhooks").Get<Dictionary<string, string>>()
    ?? new Dictionary<string, string>(StringComparer.Ordinal);

var playtestOptions = new PlaytestOptions();
builder.Configuration.GetSection("Playtest").Bind(playtestOptions);
builder.Services.AddSingleton(playtestOptions);

var aiProvider = builder.Configuration["AI:Provider"] ?? "DeterministicMock";
var aiBaseUrl = builder.Configuration["AI:BaseUrl"] ?? "http://localhost:8000/v1";
var aiModelId = builder.Configuration["AI:ModelId"] ?? "google/gemma-4-E2B-it";
var onnxModelPath = ResolveRepoRelativePath(builder.Configuration["AI:OnnxEmbeddingModelPath"] ?? "./models/nomic-embed-text-v1.5/model_quantized.onnx");
var onnxVocabPath = ResolveRepoRelativePath(builder.Configuration["AI:OnnxEmbeddingVocabPath"] ?? "./models/nomic-embed-text-v1.5/vocab.txt");

var authOptions = new AuthOptions();
builder.Configuration.GetSection("Auth").Bind(authOptions);
if (!builder.Environment.IsDevelopment()
    && string.IsNullOrWhiteSpace(authOptions.OidcAuthority)
    && (string.IsNullOrWhiteSpace(authOptions.SigningKey)
        || string.Equals(authOptions.SigningKey, AuthOptions.DefaultDevSigningKey, StringComparison.Ordinal)
        || authOptions.SigningKey.Length < 32))
{
    throw new InvalidOperationException(
        "Production startup blocked: configure a strong Auth:SigningKey (>= 32 chars) or Auth:OidcAuthority.");
}

var authService = new District50AuthService(authOptions);
builder.Services.AddSingleton(authOptions);
builder.Services.AddSingleton(authService);

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        if (!string.IsNullOrWhiteSpace(authOptions.OidcAuthority))
        {
            options.Authority = authOptions.OidcAuthority;
            options.Audience = authOptions.Audience;
        }
        else
        {
            options.TokenValidationParameters = authService.CreateValidationParameters();
        }

        // Standard SignalR WebSocket bearer transport (?access_token=...)
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs/neighborhood"))
                {
                    context.Token = accessToken;
                }

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

if (string.Equals(storageMode, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddDistrict50PostgresGrains(
        connectionString,
        configureNeighborhood: o =>
        {
            o.EnableLiveTickReminder = enableLiveTickReminder;
            o.TempoPreset = tempoPreset;
            o.MaxSeatsPerSpecialty = playtestOptions.MaxSeatsPerSpecialty;
            o.CpRefillUtcHour = playtestOptions.CpRefillUtcHour;
            o.DevRefillCpPerInGameDay = playtestOptions.DevRefillCpPerInGameDay;
            o.ChatNotificationCooldownMinutes = playtestOptions.ChatNotificationCooldownMinutes;
            o.AllowedPlotIds = playtestOptions.AllowedPlotIds;
        },
        configureInference: o => o.DeliberationTimeoutSeconds = timeoutSeconds,
        configureNotifications: o =>
        {
            o.WebhookUrl = webhookUrl;
            foreach (var (uid, url) in userWebhooks)
            {
                o.UserWebhookUrls[uid] = url;
            }
        });
}
else
{
    builder.Services.AddDistrict50InMemoryGrains(
        configureNeighborhood: o =>
        {
            o.EnableLiveTickReminder = enableLiveTickReminder;
            o.TempoPreset = tempoPreset;
            o.MaxSeatsPerSpecialty = playtestOptions.MaxSeatsPerSpecialty;
            o.CpRefillUtcHour = playtestOptions.CpRefillUtcHour;
            o.DevRefillCpPerInGameDay = playtestOptions.DevRefillCpPerInGameDay;
            o.ChatNotificationCooldownMinutes = playtestOptions.ChatNotificationCooldownMinutes;
            o.AllowedPlotIds = playtestOptions.AllowedPlotIds;
        },
        configureInference: o => o.DeliberationTimeoutSeconds = timeoutSeconds);
}

var onnxEmbeddingsActive = false;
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
    onnxEmbeddingsActive = File.Exists(onnxModelPath) && File.Exists(onnxVocabPath);
}
else
{
    // Automatically upgrade to real local CPU ONNX nomic-embed-text-v1.5 whenever weights are downloaded!
    onnxEmbeddingsActive = builder.Services.TryAddDistrict50LocalOnnxEmbeddings(onnxModelPath, onnxVocabPath);
}

builder.Services.AddSingleton(sp => new ChatModerationService(sp.GetService<NpgsqlDataSource>()));
builder.Services.AddSingleton(sp => new PlaytestSessionTracker(playtestOptions, sp.GetService<NpgsqlDataSource>()));
builder.Services.AddSingleton<FoundingNeighborhoodSeeder>();
builder.Services.AddSingleton<NeighborhoodStoryEngine>();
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

if (string.Equals(storageMode, "Postgres", StringComparison.OrdinalIgnoreCase) && runMigrations)
{
    // Run forward-only SQL migrations BEFORE Orleans Silo starts so Orleans ADO.NET membership & reminders tables exist!
    var migrationsDir = ResolveRepoRelativePath(
        builder.Configuration["Database:MigrationsDirectory"] ?? "./infra/scripts/migrations");
    using var bootstrapLoggerFactory = LoggerFactory.Create(l => l.AddConsole());
    DatabaseMigrator.RunMigrations(connectionString, migrationsDir, bootstrapLoggerFactory.CreateLogger("DatabaseMigrator"));
}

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

var dispatcher = app.Services.GetRequiredService<InferenceDispatcher>();
District50Telemetry.Meter.CreateObservableGauge(
    "district50.inference.queue_depth",
    () => dispatcher.QueuedCount,
    description: "Current pending requests in the bounded IInferencePoolGrain dispatch queue.");

app.UseCors("District50Client");
app.UseOutputCache();
app.UseAuthentication();
app.UseAuthorization();

var webDistPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "district50-web", "dist"));
if (Directory.Exists(webDistPath))
{
    var fileProvider = new PhysicalFileProvider(webDistPath);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
}

app.MapHealthChecks("/health");

// ── Public Auth Session & Identity Endpoints (P0 Security) ──────────────────────────────────

app.MapPost("/api/auth/session", async (
    AuthSessionRequestBody body,
    HttpRequest request,
    IGrainFactory grains,
    District50AuthService jwt,
    PlaytestOptions pt) =>
{
    var operatorKey = request.Headers["X-Operator-Key"].ToString();
    if (!enableDevPlaytestControls && !pt.IsValidOperatorKey(operatorKey))
    {
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    if (string.IsNullOrWhiteSpace(body.ResidentId))
    {
        return Results.BadRequest(CommandResult.Fail("INVALID_RESIDENT", "ResidentId is required."));
    }

    try
    {
        var snap = await grains.GetGrain<IResidentAgentGrain>(body.ResidentId).GetSnapshotAsync();
        var session = jwt.IssueToken(snap.UserId, snap.ResidentId, snap.ShardId, snap.DisplayName);
        return Results.Ok(session);
    }
    catch (InvalidOperationException)
    {
        return Results.NotFound(CommandResult.Fail("RESIDENT_NOT_FOUND", $"Resident '{body.ResidentId}' not found."));
    }
});

app.MapGet("/api/auth/me", (ClaimsPrincipal user) =>
{
    var userId = District50AuthService.GetVerifiedUserId(user);
    var residentId = District50AuthService.GetVerifiedResidentId(user);
    return Results.Ok(new { userId, residentId, name = user.Identity?.Name });
}).RequireAuthorization();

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
        http.Response.Headers["X-District50-Storage"] = storageMode;
        http.Response.Headers["X-District50-Embeddings"] = onnxEmbeddingsActive ? "nomic-onnx-int8" : "deterministic-mock";
        http.Response.Headers["X-District50-Planner"] = string.Equals(aiProvider, "SelfHosted", StringComparison.OrdinalIgnoreCase)
            ? $"gemma-4-self-hosted ({aiModelId})"
            : "deterministic-mock";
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
        if (!fromTick.HasValue && timelapse.Deltas.Count == 0 && start > 0)
        {
            var recent = await neighborhood.GetTimelapseAsync(0, end);
            if (recent.Deltas.Count > 0)
            {
                var tail = recent.Deltas.TakeLast(60).ToArray();
                timelapse = recent with { FromTick = tail[0].TickNumber, Deltas = tail };
            }
        }
        http.Response.Headers.CacheControl = "public, max-age=10";
        return Results.Ok(timelapse);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.timelapse"));
    }
}).CacheOutput("SpectatorTimelapse");

app.MapGet("/api/shards/{shardId}/specialties", async (string shardId, IGrainFactory grains, NeighborhoodOptions options, HttpContext http) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var counts = await neighborhood.GetSpecialtyCountsAsync();
        var maxPerSpecialty = Math.Clamp(options.MaxSeatsPerSpecialty, 1, ShardKeys.MaxSeatsPerSpecialty);
        var result = Enum.GetValues<CraftSpecialty>()
            .Select(spec =>
            {
                var occupied = counts.TryGetValue(spec, out var c) ? c : 0;
                return new SpecialtyAvailabilityDto(
                    spec,
                    BlueprintCatalog.GetProducedResource(spec),
                    occupied,
                    maxPerSpecialty,
                    BlueprintCatalog.IsSpecialtySeatAvailable(occupied, maxPerSpecialty),
                    BlueprintCatalog.ShouldShowSpecialtyScarcityBadge(occupied, maxPerSpecialty));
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

app.MapGet("/api/shards/{shardId}/directory", async (string shardId, IGrainFactory grains, HttpContext http) =>
{
    var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
    var snapshot = await neighborhood.GetMapSnapshotAsync();
    var claimedPlots = snapshot.Plots.Where(p => p.OwnerResidentId is not null).ToArray();

    var tasks = claimedPlots.Select(async plot =>
    {
        try
        {
            var res = await grains.GetGrain<IResidentAgentGrain>(plot.OwnerResidentId!).GetSnapshotAsync();
            return new
            {
                res.ResidentId,
                res.UserId,
                res.DisplayName,
                PlotId = plot.PlotId,
                res.Specialty,
                res.Aesthetic
            };
        }
        catch
        {
            return null;
        }
    });

    var entries = (await Task.WhenAll(tasks)).Where(e => e is not null).ToArray();
    http.Response.Headers.CacheControl = "public, max-age=5";
    return Results.Ok(entries);
}).CacheOutput("SpectatorSnapshot");

app.MapGet("/api/shards/{shardId}/demo-resident", (string shardId, FoundingNeighborhoodSeeder seeder) =>
{
    if (seeder.DemoResident is null || !string.Equals(seeder.DemoResident.ShardId, shardId, StringComparison.Ordinal))
    {
        return Results.NotFound(new { error = "DEMO_SEED_DISABLED" });
    }

    return Results.Ok(seeder.DemoResident);
});

app.MapGet("/api/shards/{shardId}/tempo", (string shardId, NeighborhoodOptions options, PlaytestOptions pt) =>
    Results.Ok(new TempoInfoDto(
        shardId,
        options.TempoPreset,
        options.TickIntervalSeconds,
        (ShardKeys.TicksPerDay * options.TickIntervalSeconds) / 60.0,
        enableDevPlaytestControls,
        pt.HideDevControlsInUi,
        pt.ScriptedDilemmas,
        pt.WaveId,
        options.AllowedPlotIds,
        Math.Clamp(options.MaxSeatsPerSpecialty, 1, ShardKeys.MaxSeatsPerSpecialty),
        Math.Clamp(options.CpRefillUtcHour, 0, 23))));

app.MapGet("/api/shards/{shardId}/season", (string shardId, NeighborhoodStoryEngine story) =>
    Results.Ok(story.GetSeasonState(shardId)));

app.MapGet("/api/shards/{shardId}/speech", (string shardId, NeighborhoodStoryEngine story) =>
    Results.Ok(story.GetRecentSpeech(shardId, 20)));

if (enableDevPlaytestControls)
{
    app.MapPost("/api/dev/shards/{shardId}/residents/{residentId}/run-turn", async (
        string shardId,
        string residentId,
        ClaimsPrincipal user,
        IGrainFactory grains,
        LiveNeighborhoodCoordinator coordinator,
        CancellationToken ct) =>
    {
        var snap = await grains.GetGrain<IResidentAgentGrain>(residentId).GetSnapshotAsync();
        if (!IsOwner(user, snap))
        {
            return Results.Forbid();
        }

        return Results.Ok(await coordinator.ExecuteAutonomousAgentTurnAsync(shardId, residentId, consumeCp: true, ct));
    }).RequireAuthorization();

    app.MapPost("/api/dev/shards/{shardId}/advance-ticks", async (
        string shardId,
        int? ticks,
        LiveNeighborhoodCoordinator coordinator,
        CancellationToken ct) =>
        Results.Ok(await coordinator.AdvanceWorldTicksAsync(shardId, ticks ?? 4, ct)))
        .RequireAuthorization();
}

// ── 3-Minute Behavioral Onboarding & Seat Claim (FR-01, NFR-01) ─────────────────────────────

app.MapPost("/api/shards/{shardId}/onboard", async (
    string shardId,
    OnboardingInterviewRequestDto request,
    IGrainFactory grains,
    IHubContext<NeighborhoodHub> hubContext,
    IOutputCacheStore cacheStore,
    District50AuthService jwt,
    CancellationToken ct) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        if (string.IsNullOrWhiteSpace(request.UserId) || string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return Results.BadRequest(CommandResult.Fail("INVALID_ONBOARDING", "UserId and DisplayName are required."));
        }

        var ephemeralBehavioralSeed = string.Create(
            CultureInfo.InvariantCulture,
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

        AuthSessionResponseDto? session = null;
        if (admission.SeatGranted && admission.AssignedResidentId is not null)
        {
            var resident = grains.GetGrain<IResidentAgentGrain>(admission.AssignedResidentId);
            if (!string.IsNullOrWhiteSpace(request.StandingOrder))
            {
                await resident.SubmitHumanDirectiveAsync(request.StandingOrder, DirectiveKind.StandingOrder);
            }

            var snap = await resident.GetSnapshotAsync();
            session = jwt.IssueToken(snap.UserId, snap.ResidentId, snap.ShardId, snap.DisplayName);

            var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
            var updatedMap = await neighborhood.GetMapSnapshotAsync();
            await cacheStore.EvictByTagAsync("spectator-snapshots", ct);
            await hubContext.Clients.Group($"shard:{shardId}").SendAsync("MapUpdated", updatedMap, ct);
        }

        return Results.Ok(new
        {
            admission.SeatGranted,
            admission.AssignedResidentId,
            admission.WaitlistPosition,
            admission.Message,
            accessToken = session?.AccessToken,
            expiresAt = session?.ExpiresAt
        });
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.onboard"));
    }
});

// ── Authenticated Resident Fast-Path Endpoints (P0 JWT Auth, NFR-01, FR-07) ─────────────────

app.MapGet("/api/residents/{residentId}", async (string residentId, ClaimsPrincipal user, IGrainFactory grains) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var snap = await resident.GetSnapshotAsync();
        return IsOwner(user, snap) ? Results.Ok(snap) : Results.Forbid();
    }
    catch (InvalidOperationException)
    {
        return Results.NotFound(CommandResult.Fail("RESIDENT_NOT_FOUND", $"Resident '{residentId}' not found."));
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.resident_snapshot"));
    }
}).RequireAuthorization();

app.MapPost("/api/residents/{residentId}/checkin", async (string residentId, ClaimsPrincipal user, IGrainFactory grains) =>
{
    var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
    var snap = await resident.GetSnapshotAsync();
    if (!IsOwner(user, snap))
    {
        return Results.Forbid();
    }

    return Results.Ok(await resident.RecordHumanCheckinAsync());
}).RequireAuthorization();

app.MapPost("/api/residents/{residentId}/deliberate", async (string residentId, ClaimsPrincipal user, IGrainFactory grains) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var snap = await resident.GetSnapshotAsync();
        if (!IsOwner(user, snap))
        {
            return Results.Forbid();
        }

        // Strict NFR-01 fast-path: non-blocking fire-and-forget enqueue (< 15 ms); never awaits LLM decoding!
        var result = await resident.TriggerDeliberationAsync("HUMAN_REQUESTED_DELIBERATION");
        return Results.Accepted(value: new
        {
            result.Succeeded,
            result.ErrorCode,
            result.Message,
            enqueuedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            planner = string.Equals(aiProvider, "SelfHosted", StringComparison.OrdinalIgnoreCase) ? aiModelId : "deterministic-mock"
        });
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.trigger_deliberation"));
    }
}).RequireAuthorization();

app.MapPost("/api/residents/{residentId}/directives", async (
    string residentId,
    DirectiveSubmissionBody body,
    ClaimsPrincipal user,
    IGrainFactory grains,
    NeighborhoodStoryEngine story,
    LiveNeighborhoodCoordinator coordinator) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var snap = await resident.GetSnapshotAsync();
        if (!IsOwner(user, snap))
        {
            return Results.Forbid();
        }

        var res = await resident.SubmitHumanDirectiveAsync(body.Text, DirectiveKind.DailySteering);
        if (res.Succeeded)
        {
            // Non-blocking Gemma 4 reaction + trade follow-through (NFR-01 safe)
            story.QueueSteeringReaction(snap, body.Text);
            coordinator.QueueDirectiveBarterFollowUp(snap, body.Text);
        }

        return Results.Ok(res);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.submit_directive"));
    }
}).RequireAuthorization();

app.MapPost("/api/residents/{residentId}/barter", async (
    string residentId,
    DirectBarterBody body,
    ClaimsPrincipal user,
    IGrainFactory grains,
    LiveNeighborhoodCoordinator coordinator,
    CancellationToken ct) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var snap = await resident.GetSnapshotAsync();
        if (!IsOwner(user, snap))
        {
            return Results.Forbid();
        }

        var outcome = await coordinator.ExecuteTargetedBarterAsync(
            snap.ShardId,
            residentId,
            body.RequestResource,
            body.Quantity,
            consumeCp: true,
            ct);

        return Results.Ok(outcome);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.direct_barter"));
    }
}).RequireAuthorization();

app.MapGet("/api/residents/{residentId}/gazette", async (
    string residentId,
    ClaimsPrincipal user,
    IGrainFactory grains,
    NeighborhoodStoryEngine story,
    CancellationToken ct) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var snap = await resident.GetSnapshotAsync();
        if (!IsOwner(user, snap))
        {
            return Results.Forbid();
        }

        return Results.Ok(await story.GetOrScheduleMorningGazetteAsync(snap.ShardId, snap, ct));
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.morning_gazette"));
    }
}).RequireAuthorization();

app.MapGet("/api/residents/{residentId}/sparks", async (
    string residentId,
    ClaimsPrincipal user,
    IGrainFactory grains,
    NeighborhoodStoryEngine story) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var snap = await resident.GetSnapshotAsync();
        if (!IsOwner(user, snap))
        {
            return Results.Forbid();
        }

        return Results.Ok(await story.GetNeighborSparksAsync(snap.ShardId, snap));
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.neighbor_sparks"));
    }
}).RequireAuthorization();

app.MapPost("/api/residents/{residentId}/heartbeat", async (
    string residentId,
    HeartbeatRequestBody? body,
    ClaimsPrincipal user,
    IGrainFactory grains,
    PlaytestSessionTracker sessions,
    CancellationToken ct) =>
{
    var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
    var snap = await resident.GetSnapshotAsync();
    if (!IsOwner(user, snap))
    {
        return Results.Forbid();
    }

    var session = await sessions.RecordHeartbeatAsync(
        body?.SessionId ?? Guid.Empty,
        snap.ShardId,
        snap.ResidentId,
        snap.UserId,
        ct);

    return Results.Ok(new { sessionId = session.SessionId, heartbeatCount = session.HeartbeatCount });
}).RequireAuthorization();

app.MapPost("/api/residents/{residentId}/dilemmas/ensure", async (
    string residentId,
    bool? force,
    ClaimsPrincipal user,
    IGrainFactory grains,
    NeighborhoodStoryEngine story,
    PlaytestOptions pt) =>
{
    var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
    var snap = await resident.GetSnapshotAsync();
    if (!IsOwner(user, snap))
    {
        return Results.Forbid();
    }

    var card = pt.ScriptedDilemmas
        ? await story.EnsureFreshDilemmaAsync(snap.ShardId, snap, force == true)
        : null;
    var all = await resident.GetPendingEscalationsAsync();
    return Results.Ok(new { created = card is not null, scriptedDilemmasEnabled = pt.ScriptedDilemmas, pending = all });
}).RequireAuthorization();

app.MapGet("/api/residents/{residentId}/escalations", async (string residentId, ClaimsPrincipal user, IGrainFactory grains) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var snap = await resident.GetSnapshotAsync();
        if (!IsOwner(user, snap))
        {
            return Results.Forbid();
        }

        return Results.Ok(await resident.GetPendingEscalationsAsync());
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.pending_escalations"));
    }
}).RequireAuthorization();

app.MapPost("/api/residents/{residentId}/escalations/{escalationId:guid}/resolve", async (
    string residentId,
    Guid escalationId,
    ResolveEscalationBody body,
    ClaimsPrincipal user,
    IGrainFactory grains,
    LiveNeighborhoodCoordinator coordinator,
    CancellationToken ct) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var resident = grains.GetGrain<IResidentAgentGrain>(residentId);
        var snap = await resident.GetSnapshotAsync();
        if (!IsOwner(user, snap))
        {
            return Results.Forbid();
        }

        var res = await coordinator.ResolveEscalationAsync(snap.ShardId, residentId, escalationId, body.Decision, body.ResolutionJson, ct);
        return Results.Ok(res);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.resolve_escalation"));
    }
}).RequireAuthorization();

// ── Stage 2 Landmark Human Chat & Basic Moderation (FR-09, Verified JWT Identity) ───────────

app.MapGet("/api/shards/{shardId}/landmarks/{zoneId}/chat", async (
    string shardId,
    string zoneId,
    ClaimsPrincipal user,
    IGrainFactory grains,
    ChatModerationService moderation) =>
{
    var verifiedUserId = District50AuthService.GetVerifiedUserId(user);
    if (string.IsNullOrWhiteSpace(verifiedUserId))
    {
        return Results.Unauthorized();
    }

    var landmark = grains.GetGrain<ILandmarkGrain>(ShardKeys.LandmarkKey(shardId, zoneId));
    var messages = await landmark.GetRecentChatMessagesAsync(verifiedUserId, 50);
    var visible = messages.Where(m => !moderation.IsMuted(verifiedUserId, m.SenderUserId)).ToArray();
    return Results.Ok(visible);
}).RequireAuthorization();

app.MapPost("/api/shards/{shardId}/landmarks/{zoneId}/chat/report", (
    string shardId,
    string zoneId,
    ChatReportBody body,
    ClaimsPrincipal user,
    ChatModerationService moderation) =>
{
    var verifiedUserId = District50AuthService.GetVerifiedUserId(user);
    if (string.IsNullOrWhiteSpace(verifiedUserId))
    {
        return Results.Unauthorized();
    }

    var report = moderation.SubmitReport(shardId, zoneId, body.MessageId, verifiedUserId, body.TargetUserId, body.Reason);
    return Results.Ok(report);
}).RequireAuthorization();

app.MapGet("/api/users/{userId}/mutes", (string userId, ClaimsPrincipal user, ChatModerationService moderation) =>
{
    var verified = District50AuthService.GetVerifiedUserId(user);
    if (string.IsNullOrWhiteSpace(verified) || !string.Equals(verified, userId, StringComparison.Ordinal))
    {
        return Results.Forbid();
    }

    return Results.Ok(moderation.GetMutedUsers(verified));
}).RequireAuthorization();

app.MapPost("/api/users/{userId}/mute/{targetUserId}", (string userId, string targetUserId, ClaimsPrincipal user, ChatModerationService moderation) =>
{
    var verified = District50AuthService.GetVerifiedUserId(user);
    if (string.IsNullOrWhiteSpace(verified) || !string.Equals(verified, userId, StringComparison.Ordinal))
    {
        return Results.Forbid();
    }

    moderation.MuteUser(verified, targetUserId);
    return Results.Ok(new { userId = verified, muted = moderation.GetMutedUsers(verified) });
}).RequireAuthorization();

// ── Notification Inbox (FR-11: Day 10/14/19/21 & Waitlist 48h Invites) ──────────────────────

app.MapGet("/api/users/{userId}/notifications", (string userId, ClaimsPrincipal user, IUserNotificationSink sink) =>
{
    var verified = District50AuthService.GetVerifiedUserId(user);
    if (string.IsNullOrWhiteSpace(verified) || !string.Equals(verified, userId, StringComparison.Ordinal))
    {
        return Results.Forbid();
    }

    return Results.Ok(sink.GetNotificationsForUser(verified, 30));
}).RequireAuthorization();

app.MapPost("/api/users/{userId}/notifications/{notificationId:guid}/read", (string userId, Guid notificationId, ClaimsPrincipal user, IUserNotificationSink sink) =>
{
    var verified = District50AuthService.GetVerifiedUserId(user);
    if (string.IsNullOrWhiteSpace(verified) || !string.Equals(verified, userId, StringComparison.Ordinal))
    {
        return Results.Forbid();
    }

    return sink.MarkRead(verified, notificationId) ? Results.Ok(new { read = true }) : Results.NotFound();
}).RequireAuthorization();

app.MapHub<NeighborhoodHub>("/hubs/neighborhood");

if (playtestOptions.DevRefillCpPerInGameDay)
{
    PlaytestLog.DevCpRefillPerInGameDayEnabled(app.Logger, playtestOptions.WaveId);
}

await app.RunAsync();

static bool IsOwner(ClaimsPrincipal user, ResidentSnapshotDto snapshot)
{
    var verifiedUserId = District50AuthService.GetVerifiedUserId(user);
    return !string.IsNullOrWhiteSpace(verifiedUserId)
           && string.Equals(verifiedUserId, snapshot.UserId, StringComparison.Ordinal);
}

static string ResolveRepoRelativePath(string configuredPath)
{
    if (Path.IsPathRooted(configuredPath) || File.Exists(configuredPath) || Directory.Exists(configuredPath))
    {
        return configuredPath;
    }

    var candidateFromBin = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", configuredPath));
    return File.Exists(candidateFromBin) || Directory.Exists(candidateFromBin) ? candidateFromBin : configuredPath;
}

public partial class Program;
