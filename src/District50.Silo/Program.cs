using System.Diagnostics;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Grains;
using District50.Grains.Inference;
using District50.Silo.Hubs;
using District50.Silo.Infrastructure;
using District50.Silo.Telemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Orleans;

var builder = WebApplication.CreateBuilder(args);

var storageMode = builder.Configuration["Database:StorageMode"] ?? "InMemory";
var connectionString = builder.Configuration.GetConnectionString("District50") ?? string.Empty;
var runMigrations = builder.Configuration.GetValue("Database:RunMigrationsOnStartup", defaultValue: false);
var enableLiveTickReminder = builder.Configuration.GetValue("Simulation:EnableLiveTickReminder", defaultValue: true);
var timeoutSeconds = builder.Configuration.GetValue("AI:DeliberationTimeoutSeconds", defaultValue: 15);

if (string.Equals(storageMode, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddDistrict50PostgresGrains(
        connectionString,
        configureNeighborhood: o => o.EnableLiveTickReminder = enableLiveTickReminder,
        configureInference: o => o.DeliberationTimeoutSeconds = timeoutSeconds);
}
else
{
    builder.Services.AddDistrict50InMemoryGrains(
        configureNeighborhood: o => o.EnableLiveTickReminder = enableLiveTickReminder,
        configureInference: o => o.DeliberationTimeoutSeconds = timeoutSeconds);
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

app.MapHealthChecks("/health");

// Cloudflare CDN-cached read-only Spectator endpoints (FR-10, ADR-004, NFR-01)
app.MapGet("/api/shards/{shardId}/snapshot", async (string shardId, IGrainFactory grains, HttpContext http) =>
{
    var sw = Stopwatch.StartNew();
    try
    {
        var neighborhood = grains.GetGrain<INeighborhoodGrain>(shardId);
        var snapshot = await neighborhood.GetMapSnapshotAsync();
        http.Response.Headers.CacheControl = "public, max-age=3, stale-while-revalidate=5";
        return Results.Ok(snapshot);
    }
    finally
    {
        District50Telemetry.FastPathDurationMs.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("op", "http.spectator_snapshot"));
    }
});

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
});

app.MapHub<NeighborhoodHub>("/hubs/neighborhood");

await app.RunAsync();
