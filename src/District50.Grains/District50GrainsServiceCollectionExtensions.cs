using District50.Contracts.Inference;
using District50.Domain.Clock;
using District50.Grains.Grains;
using District50.Grains.Inference;
using District50.Grains.Notifications;
using District50.Grains.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace District50.Grains;

public static class District50GrainsServiceCollectionExtensions
{
    /// <summary>
    /// Registers District 50 grain services backed by PostgreSQL 17 + pgvector 0.8.7 (ADR-002).
    /// </summary>
    public static IServiceCollection AddDistrict50PostgresGrains(
        this IServiceCollection services,
        string connectionString,
        Action<NeighborhoodOptions>? configureNeighborhood = null,
        Action<InferenceOptions>? configureInference = null,
        Action<NotificationDeliveryOptions>? configureNotifications = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var dataSource = NpgsqlDataSource.Create(connectionString);
        services.AddSingleton(dataSource);
        services.AddSingleton<IDistrict50Repository, PostgresDistrict50Repository>();

        var notifOptions = new NotificationDeliveryOptions();
        configureNotifications?.Invoke(notifOptions);
        services.AddSingleton(notifOptions);
        services.AddSingleton<WebhookNotificationDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<WebhookNotificationDispatcher>());
        services.AddSingleton<IUserNotificationSink, PostgresUserNotificationSink>();

        return AddSharedGrainServices(services, useVirtualClock: false, configureNeighborhood, configureInference);
    }

    /// <summary>
    /// Registers District 50 grain services backed by the thread-safe in-memory repository
    /// (ideal for Orleans.TestingHost concurrency/latency tests and virtual-clock headless sims).
    /// </summary>
    public static IServiceCollection AddDistrict50InMemoryGrains(
        this IServiceCollection services,
        VirtualSimulationClock? virtualClock = null,
        Action<NeighborhoodOptions>? configureNeighborhood = null,
        Action<InferenceOptions>? configureInference = null)
    {
        services.AddSingleton<IDistrict50Repository, InMemoryDistrict50Repository>();
        if (virtualClock is not null)
        {
            services.AddSingleton<ISimulationClock>(virtualClock);
            services.AddSingleton(virtualClock);
        }

        return AddSharedGrainServices(services, useVirtualClock: virtualClock is not null, configureNeighborhood, configureInference);
    }

    private static IServiceCollection AddSharedGrainServices(
        IServiceCollection services,
        bool useVirtualClock,
        Action<NeighborhoodOptions>? configureNeighborhood,
        Action<InferenceOptions>? configureInference)
    {
        var neighborhoodOptions = new NeighborhoodOptions();
        configureNeighborhood?.Invoke(neighborhoodOptions);
        services.AddSingleton(neighborhoodOptions);

        var inferenceOptions = new InferenceOptions();
        configureInference?.Invoke(inferenceOptions);
        services.AddSingleton(inferenceOptions);

        if (!useVirtualClock)
        {
            services.AddSingleton<ISimulationClock>(_ => new LiveSimulationClock(tempo: neighborhoodOptions.TempoPreset));
        }

        services.TryAddSingleton<IAgentPlanner, DeterministicMockPlanner>();
        services.TryAddSingleton<ITextEmbedder, DeterministicMockEmbedder>();
        services.TryAddSingleton<IUserNotificationSink, InMemoryUserNotificationSink>();

        services.AddSingleton<Tier2WriteBehindChannel>();
        services.AddHostedService(sp => sp.GetRequiredService<Tier2WriteBehindChannel>());

        services.AddSingleton<InferenceDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<InferenceDispatcher>());

        return services;
    }
}
