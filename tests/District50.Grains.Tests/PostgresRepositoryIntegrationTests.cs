using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Economy;
using District50.Domain.Rules;
using District50.Grains.Persistence;
using Npgsql;
using Xunit;

namespace District50.Grains.Tests;

/// <summary>
/// Live PostgreSQL 17 + pgvector 0.8.7 repository integration tests (ADR-002).
/// Runs automatically when DISTRICT50_TEST_POSTGRES_CONN is set in the environment.
/// </summary>
public sealed class PostgresRepositoryIntegrationTests
{
    [Fact]
    public async Task PostgresRepository_RoundTripsShardPlotsResidentsHalfvecMemoriesAndStage2Chat()
    {
        var connStr = Environment.GetEnvironmentVariable("DISTRICT50_TEST_POSTGRES_CONN");
        if (string.IsNullOrWhiteSpace(connStr))
        {
            return; // Skipped in offline unit-test mode; executed explicitly against Docker Postgres in verification gates
        }

        await using var dataSource = NpgsqlDataSource.Create(connStr);
        var repo = new PostgresDistrict50Repository(dataSource);
        var shardId = $"pg-test-{Guid.NewGuid():N}"[..18];

        // 1. Initialize shard + 50 plots + 35 roads + 8 landmarks
        var header = await repo.EnsureNeighborhoodInitializedAsync(shardId, "PG Integration Shard");
        Assert.Equal(shardId, header.ShardId);
        Assert.Equal(50, (await repo.GetAllPlotsAsync(shardId)).Count);
        Assert.Equal(35, (await repo.GetAllRoadsAsync(shardId)).Count);
        Assert.Equal(8, (await repo.GetAllLandmarksAsync(shardId)).Count);

        // 2. Save user + resident with 768-dim halfvec embeddings + inventory escrow
        var userId = $"user-{shardId}";
        var residentId = $"res-{shardId}";
        await repo.EnsureUserAsync(userId, "local", SubscriptionTier.Citizen);

        var vec = AffinityCalculator.NormalizeL2(Enumerable.Range(1, 768).Select(i => (float)i).ToArray());
        var ledger = ResourceLedger.CreateWithWelcomeKit(CraftSpecialty.Timbercraft);
        var snapshot = new ResidentSnapshotDto(
            residentId, userId, shardId, 1, "Ada", CraftSpecialty.Timbercraft, AestheticTag.MinimalistTimber,
            10, 0, ResidentStatus.Active, AgentActivityStatus.Idle, 1, DateTimeOffset.UtcNow,
            ledger.ToBalanceDtos(), []);

        await repo.SaveResidentAndInventoryAsync(new ResidentStoredState(
            snapshot, new ResidentPrivateVectors(vec, vec), SubscriptionTier.Citizen, 0, 0, 0,
            new Dictionary<Guid, IReadOnlyList<ResourceAmount>>()));

        // 3. Atomic plot claim + duplicate claim rejection
        Assert.True(await repo.TryClaimPlotAtomicAsync(shardId, 1, residentId));
        Assert.False(await repo.TryClaimPlotAtomicAsync(shardId, 1, residentId));

        // 4. Reload resident and verify halfvec(768) round-trip + inventory balances
        var loaded = await repo.GetResidentAsync(residentId);
        Assert.NotNull(loaded);
        Assert.Equal(1, loaded!.Snapshot.OwnedPlotId);
        Assert.Equal(768, loaded.Vectors.TasteVec.Length);
        Assert.Equal(768, loaded.Vectors.PrivateMatchVec.Length);
        Assert.Equal(12, loaded.Snapshot.Inventory.Single(i => i.Resource == ResourceType.Timber).AvailableQty);

        // 5. Batch insert Tier-2 episodic memory with halfvec(768) + recency hydration
        var mem = new StoredAgentMemory(Guid.NewGuid(), residentId, shardId, "SCOUT", "Explored Maple Lane", 0.7f, vec, DateTimeOffset.UtcNow);
        await repo.InsertMemoriesBatchAsync([mem]);
        var recent = await repo.GetRecentMemoriesAsync(residentId, 10);
        Assert.Single(recent);
        Assert.Equal(768, recent[0].Embedding.Length);

        // 6. World event timelapse delta round-trip
        await repo.AppendWorldEventAsync(shardId, 1, "PLOT_CLAIMED", residentId, "{\"plotId\":1}");
        var deltas = await repo.GetTimelapseDeltasAsync(shardId, 0, 10);
        Assert.Single(deltas);
        Assert.Equal("PLOT_CLAIMED", deltas[0].EventType);
    }
}
