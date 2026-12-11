using System.Globalization;
using System.Text.Json;
using Dapper;
using District50.Contracts;
using District50.Contracts.Models;
using District50.Domain.Grid;
using Npgsql;

namespace District50.Grains.Persistence;

/// <summary>
/// Direct Npgsql + Dapper repository against PostgreSQL 17 + pgvector 0.8.7 (ADR-002).
/// Tier-1 authoritative mutations commit synchronously inside explicit SQL transactions.
/// </summary>
internal sealed class PostgresDistrict50Repository(NpgsqlDataSource dataSource) : IDistrict50Repository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task EnsureUserAsync(string userId, string authProvider, SubscriptionTier tier = SubscriptionTier.Free, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO users (user_id, auth_provider, subscription_tier)
            VALUES (@UserId, @AuthProvider, @SubscriptionTier)
            ON CONFLICT (user_id) DO NOTHING;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new { UserId = userId, AuthProvider = authProvider, SubscriptionTier = ToWire(tier) },
            cancellationToken: ct));
    }

    public async Task<NeighborhoodHeader> EnsureNeighborhoodInitializedAsync(
        string shardId,
        string name,
        ShardVisibility visibility = ShardVisibility.Public,
        CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        const string insertShard = """
            INSERT INTO neighborhoods (shard_id, name, visibility, grid_width, grid_height, max_seats, current_tick, embedding_model_version, status)
            VALUES (@ShardId, @Name, @Visibility, @GridWidth, @GridHeight, @MaxSeats, 0, @EmbeddingModelVersion, 'ACTIVE')
            ON CONFLICT (shard_id) DO NOTHING;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            insertShard,
            new
            {
                ShardId = shardId,
                Name = name,
                Visibility = ToWire(visibility),
                GridWidth = ShardKeys.GridWidth,
                GridHeight = ShardKeys.GridHeight,
                MaxSeats = ShardKeys.MaxSeatsPerShard,
                EmbeddingModelVersion = ShardKeys.DefaultEmbeddingModelVersion
            },
            tx,
            cancellationToken: ct));

        const string insertPlot = """
            INSERT INTO plots (shard_id, plot_id, x, y, width, height, tier, build_progress, aesthetic_score)
            VALUES (@ShardId, @PlotId, @X, @Y, @Width, @Height, 0, 0.0, 0)
            ON CONFLICT (shard_id, plot_id) DO NOTHING;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            insertPlot,
            NeighborhoodGrid.Plots.Select(p => new
            {
                ShardId = shardId,
                p.PlotId,
                p.X,
                p.Y,
                p.Width,
                p.Height
            }),
            tx,
            cancellationToken: ct));

        const string insertRoad = """
            INSERT INTO shard_roads (shard_id, road_segment_id, blueprint_id, tier, build_progress, bordering_plot_ids)
            VALUES (@ShardId, @RoadSegmentId, 'ROAD_T0_DIRT', 0, 1.0, @BorderingPlotIds)
            ON CONFLICT (shard_id, road_segment_id) DO NOTHING;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            insertRoad,
            NeighborhoodGrid.RoadSegments.Select(r => new
            {
                ShardId = shardId,
                r.RoadSegmentId,
                BorderingPlotIds = r.BorderingPlotIds.ToArray()
            }),
            tx,
            cancellationToken: ct));

        const string insertLandmark = """
            INSERT INTO landmarks (shard_id, landmark_zone_id, x, y, status, build_progress)
            VALUES (@ShardId, @LandmarkZoneId, @X, @Y, @Status, 0.0)
            ON CONFLICT (shard_id, landmark_zone_id) DO NOTHING;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            insertLandmark,
            NeighborhoodGrid.LandmarkZones.Select(l => new
            {
                ShardId = shardId,
                LandmarkZoneId = l.ZoneId,
                l.X,
                l.Y,
                Status = ToWire(l.UnlockedAtLaunch ? LandmarkStatus.Vacant : LandmarkStatus.Locked)
            }),
            tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);

        return (await GetNeighborhoodHeaderAsync(shardId, ct))!;
    }

    public async Task<NeighborhoodHeader?> GetNeighborhoodHeaderAsync(string shardId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT shard_id AS ShardId, name AS Name, visibility AS Visibility, max_seats AS MaxSeats,
                   current_tick AS CurrentTick, embedding_model_version AS EmbeddingModelVersion, status AS Status
            FROM neighborhoods WHERE shard_id = @ShardId;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<NeighborhoodRow>(
            new CommandDefinition(sql, new { ShardId = shardId }, cancellationToken: ct));

        return row is null
            ? null
            : new NeighborhoodHeader(
                row.ShardId,
                row.Name,
                FromWire<ShardVisibility>(row.Visibility),
                row.MaxSeats,
                row.CurrentTick,
                row.EmbeddingModelVersion,
                row.Status);
    }

    public async Task UpdateNeighborhoodTickAsync(string shardId, long currentTick, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = "UPDATE neighborhoods SET current_tick = @CurrentTick WHERE shard_id = @ShardId;";
        await conn.ExecuteAsync(new CommandDefinition(sql, new { ShardId = shardId, CurrentTick = currentTick }, cancellationToken: ct));
    }

    public async Task<PlotSnapshotDto?> GetPlotAsync(string shardId, int plotId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT shard_id AS ShardId, plot_id AS PlotId, owner_resident_id AS OwnerResidentId,
                   x AS X, y AS Y, width AS Width, height AS Height, blueprint_id AS BlueprintId,
                   aesthetic_tag AS AestheticTag, tier AS Tier, build_progress AS BuildProgress,
                   aesthetic_score AS AestheticScore, grandfathered_covenant_id AS GrandfatheredCovenantId
            FROM plots WHERE shard_id = @ShardId AND plot_id = @PlotId;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<PlotRow>(
            new CommandDefinition(sql, new { ShardId = shardId, PlotId = plotId }, cancellationToken: ct));
        return row?.ToDto();
    }

    public async Task<IReadOnlyList<PlotSnapshotDto>> GetAllPlotsAsync(string shardId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT shard_id AS ShardId, plot_id AS PlotId, owner_resident_id AS OwnerResidentId,
                   x AS X, y AS Y, width AS Width, height AS Height, blueprint_id AS BlueprintId,
                   aesthetic_tag AS AestheticTag, tier AS Tier, build_progress AS BuildProgress,
                   aesthetic_score AS AestheticScore, grandfathered_covenant_id AS GrandfatheredCovenantId
            FROM plots WHERE shard_id = @ShardId ORDER BY plot_id ASC;
            """;

        var rows = await conn.QueryAsync<PlotRow>(new CommandDefinition(sql, new { ShardId = shardId }, cancellationToken: ct));
        return rows.Select(r => r.ToDto()).ToArray();
    }

    public async Task<bool> TryClaimPlotAtomicAsync(string shardId, int plotId, string residentId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            UPDATE plots
            SET owner_resident_id = @ResidentId, updated_at = NOW()
            WHERE shard_id = @ShardId AND plot_id = @PlotId AND owner_resident_id IS NULL;
            """;

        try
        {
            var affected = await conn.ExecuteAsync(new CommandDefinition(
                sql, new { ShardId = shardId, PlotId = plotId, ResidentId = residentId }, cancellationToken: ct));
            return affected == 1;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    public async Task SavePlotAsync(PlotSnapshotDto plot, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            UPDATE plots
            SET owner_resident_id = @OwnerResidentId,
                blueprint_id = @BlueprintId,
                aesthetic_tag = @AestheticTag,
                tier = @Tier,
                build_progress = @BuildProgress,
                aesthetic_score = @AestheticScore,
                grandfathered_covenant_id = @GrandfatheredCovenantId,
                updated_at = NOW()
            WHERE shard_id = @ShardId AND plot_id = @PlotId;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new
            {
                plot.ShardId,
                plot.PlotId,
                plot.OwnerResidentId,
                plot.BlueprintId,
                AestheticTag = plot.Aesthetic.HasValue ? ToWire(plot.Aesthetic.Value) : null,
                plot.Tier,
                plot.BuildProgress,
                plot.AestheticScore,
                plot.GrandfatheredCovenantId
            },
            cancellationToken: ct));
    }

    public async Task<bool> TrySaveIntermediatePlotProgressAsync(PlotSnapshotDto plot, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            UPDATE plots
            SET build_progress = @BuildProgress,
                updated_at = NOW()
            WHERE shard_id = @ShardId
              AND plot_id = @PlotId
              AND owner_resident_id IS NOT DISTINCT FROM @OwnerResidentId
              AND blueprint_id IS NOT DISTINCT FROM @BlueprintId
              AND tier = @Tier
              AND build_progress < 1.0
              AND build_progress < @BuildProgress;
            """;

        var affected = await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new
            {
                plot.ShardId,
                plot.PlotId,
                plot.OwnerResidentId,
                plot.BlueprintId,
                plot.Tier,
                plot.BuildProgress
            },
            cancellationToken: ct));
        return affected > 0;
    }

    public async Task<IReadOnlyList<RoadSegmentDto>> GetAllRoadsAsync(string shardId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT shard_id AS ShardId, road_segment_id AS RoadSegmentId, blueprint_id AS BlueprintId,
                   tier AS Tier, build_progress AS BuildProgress, bordering_plot_ids AS BorderingPlotIds
            FROM shard_roads WHERE shard_id = @ShardId ORDER BY road_segment_id ASC;
            """;

        var rows = await conn.QueryAsync<RoadRow>(new CommandDefinition(sql, new { ShardId = shardId }, cancellationToken: ct));
        return rows.Select(r => new RoadSegmentDto(r.ShardId, r.RoadSegmentId, r.BlueprintId, r.Tier, r.BuildProgress, r.BorderingPlotIds)).ToArray();
    }

    public async Task SaveRoadAsync(RoadSegmentDto road, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO shard_roads (shard_id, road_segment_id, blueprint_id, tier, build_progress, bordering_plot_ids, updated_at)
            VALUES (@ShardId, @RoadSegmentId, @BlueprintId, @Tier, @BuildProgress, @BorderingPlotIds, NOW())
            ON CONFLICT (shard_id, road_segment_id) DO UPDATE
            SET blueprint_id = EXCLUDED.blueprint_id,
                tier = EXCLUDED.tier,
                build_progress = EXCLUDED.build_progress,
                updated_at = NOW();
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new
            {
                road.ShardId,
                road.RoadSegmentId,
                road.BlueprintId,
                road.Tier,
                road.BuildProgress,
                BorderingPlotIds = road.BorderingPlotIds.ToArray()
            },
            cancellationToken: ct));
    }

    public async Task<LandmarkSnapshotDto?> GetLandmarkAsync(string shardId, string landmarkZoneId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT shard_id AS ShardId, landmark_zone_id AS LandmarkZoneId, x AS X, y AS Y,
                   blueprint_id AS BlueprintId, status AS Status, build_progress AS BuildProgress, completed_at AS CompletedAt
            FROM landmarks WHERE shard_id = @ShardId AND landmark_zone_id = @LandmarkZoneId;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<LandmarkRow>(
            new CommandDefinition(sql, new { ShardId = shardId, LandmarkZoneId = landmarkZoneId }, cancellationToken: ct));
        if (row is null)
        {
            return null;
        }

        const string ownersSql = """
            SELECT c.resident_id AS ResidentId, r.user_id AS UserId, c.role AS Role, c.ratified_at AS RatifiedAt
            FROM landmark_co_owners c
            INNER JOIN residents r ON r.resident_id = c.resident_id
            WHERE c.shard_id = @ShardId AND c.landmark_zone_id = @LandmarkZoneId;
            """;

        var owners = (await conn.QueryAsync<LandmarkCoOwnerRow>(
            new CommandDefinition(ownersSql, new { ShardId = shardId, LandmarkZoneId = landmarkZoneId }, cancellationToken: ct)))
            .Select(o => new LandmarkCoOwnerDto(o.ResidentId, o.UserId, FromWire<LandmarkRole>(o.Role), o.RatifiedAt))
            .ToArray();

        return new LandmarkSnapshotDto(
            row.ShardId, row.LandmarkZoneId, row.X, row.Y, row.BlueprintId,
            FromWire<LandmarkStatus>(row.Status), row.BuildProgress, owners, row.CompletedAt);
    }

    public async Task<IReadOnlyList<LandmarkSnapshotDto>> GetAllLandmarksAsync(string shardId, CancellationToken ct = default)
    {
        var results = new List<LandmarkSnapshotDto>(ShardKeys.AllLandmarkZoneIds.Count);
        foreach (var zoneId in ShardKeys.AllLandmarkZoneIds)
        {
            var lm = await GetLandmarkAsync(shardId, zoneId, ct);
            if (lm is not null)
            {
                results.Add(lm);
            }
        }

        return results;
    }

    public async Task SaveLandmarkAsync(LandmarkSnapshotDto landmark, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        const string updateLandmark = """
            UPDATE landmarks
            SET blueprint_id = @BlueprintId, status = @Status, build_progress = @BuildProgress, completed_at = @CompletedAt
            WHERE shard_id = @ShardId AND landmark_zone_id = @LandmarkZoneId;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            updateLandmark,
            new
            {
                landmark.ShardId,
                landmark.LandmarkZoneId,
                landmark.BlueprintId,
                Status = ToWire(landmark.Status),
                landmark.BuildProgress,
                landmark.CompletedAt
            },
            tx,
            cancellationToken: ct));

        const string upsertOwner = """
            INSERT INTO landmark_co_owners (shard_id, landmark_zone_id, resident_id, role, ratified_at)
            VALUES (@ShardId, @LandmarkZoneId, @ResidentId, @Role, @RatifiedAt)
            ON CONFLICT (shard_id, landmark_zone_id, resident_id) DO UPDATE
            SET role = EXCLUDED.role;
            """;

        if (landmark.CoOwners.Count > 0)
        {
            await conn.ExecuteAsync(new CommandDefinition(
                upsertOwner,
                landmark.CoOwners.Select(o => new
                {
                    landmark.ShardId,
                    landmark.LandmarkZoneId,
                    o.ResidentId,
                    Role = ToWire(o.Role),
                    o.RatifiedAt
                }),
                tx,
                cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
    }

    public async Task AppendLandmarkChatMessageAsync(LandmarkChatMessageDto message, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO landmark_chat_messages (message_id, shard_id, landmark_zone_id, sender_user_id, body, created_at)
            VALUES (@MessageId, @ShardId, @LandmarkZoneId, @SenderUserId, @Body, @CreatedAt);
            """;

        await conn.ExecuteAsync(new CommandDefinition(sql, message, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<LandmarkChatMessageDto>> GetRecentLandmarkChatMessagesAsync(string shardId, string landmarkZoneId, int limit, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT message_id AS MessageId, shard_id AS ShardId, landmark_zone_id AS LandmarkZoneId,
                   sender_user_id AS SenderUserId, body AS Body, created_at AS CreatedAt
            FROM landmark_chat_messages
            WHERE shard_id = @ShardId AND landmark_zone_id = @LandmarkZoneId
            ORDER BY created_at DESC
            LIMIT @Limit;
            """;

        var rows = await conn.QueryAsync<LandmarkChatRow>(
            new CommandDefinition(sql, new { ShardId = shardId, LandmarkZoneId = landmarkZoneId, Limit = Math.Max(1, limit) }, cancellationToken: ct));
        return rows.Reverse().Select(r => new LandmarkChatMessageDto(r.MessageId, r.ShardId, r.LandmarkZoneId, r.SenderUserId, r.Body, r.CreatedAt)).ToArray();
    }

    public async Task<IReadOnlyList<ZoningCovenantDto>> GetActiveCovenantsAsync(string shardId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT covenant_id AS CovenantId, shard_id AS ShardId, district_name AS DistrictName,
                   plot_ids AS PlotIds, rules_jsonb::text AS RulesJson, ratified_at AS RatifiedAt
            FROM zoning_covenants
            WHERE shard_id = @ShardId AND status = 'ACTIVE';
            """;

        var rows = await conn.QueryAsync<CovenantRow>(new CommandDefinition(sql, new { ShardId = shardId }, cancellationToken: ct));
        return rows.Select(r => new ZoningCovenantDto(
            r.CovenantId,
            r.ShardId,
            r.DistrictName,
            r.PlotIds,
            JsonSerializer.Deserialize<ZoningCovenantRulesDto>(r.RulesJson, JsonOptions)!,
            r.RatifiedAt)).ToArray();
    }

    public async Task SaveCovenantAsync(ZoningCovenantDto covenant, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO zoning_covenants (covenant_id, shard_id, district_name, plot_ids, rules_jsonb, status, ratified_at)
            VALUES (@CovenantId, @ShardId, @DistrictName, @PlotIds, @RulesJson::jsonb, 'ACTIVE', @RatifiedAt)
            ON CONFLICT (covenant_id) DO UPDATE
            SET rules_jsonb = EXCLUDED.rules_jsonb, plot_ids = EXCLUDED.plot_ids;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new
            {
                covenant.CovenantId,
                covenant.ShardId,
                covenant.DistrictName,
                PlotIds = covenant.PlotIds.ToArray(),
                RulesJson = JsonSerializer.Serialize(covenant.Rules, JsonOptions),
                covenant.RatifiedAt
            },
            cancellationToken: ct));
    }

    public async Task<ResidentStoredState?> GetResidentAsync(string residentId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT r.resident_id AS ResidentId, r.user_id AS UserId, r.shard_id AS ShardId,
                   p.plot_id AS OwnedPlotId, r.display_name AS DisplayName, r.specialty AS Specialty,
                   r.aesthetic_tag AS AestheticTag, r.civic_energy AS CivicEnergy,
                   r.directives_used_today AS DirectivesUsedToday, r.last_human_checkin_at AS LastHumanCheckinAt,
                   r.last_quota_reset_day AS LastQuotaResetDay,
                   r.status AS Status, u.subscription_tier AS SubscriptionTier,
                   r.private_match_vec::vector::real[] AS PrivateMatchVec,
                   r.taste_vec::vector::real[] AS TasteVec
            FROM residents r
            INNER JOIN users u ON u.user_id = r.user_id
            LEFT JOIN plots p ON p.shard_id = r.shard_id AND p.owner_resident_id = r.resident_id
            WHERE r.resident_id = @ResidentId;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<ResidentRow>(
            new CommandDefinition(sql, new { ResidentId = residentId }, cancellationToken: ct));
        if (row is null)
        {
            return null;
        }

        const string invSql = """
            SELECT resource_type AS ResourceType, available_qty AS AvailableQty, escrowed_qty AS EscrowedQty
            FROM resident_inventories WHERE resident_id = @ResidentId;
            """;

        var invRows = await conn.QueryAsync<InventoryRow>(new CommandDefinition(invSql, new { ResidentId = residentId }, cancellationToken: ct));
        var inventory = invRows.Select(i => new InventoryBalanceDto(FromWire<ResourceType>(i.ResourceType), i.AvailableQty, i.EscrowedQty)).ToArray();

        var directives = await GetActiveDirectivesAsync(residentId, ct);

        const string escrowSql = """
            SELECT pp.proposal_id AS ProposalId, pp.escrow_jsonb::text AS EscrowJson
            FROM proposal_participants pp
            INNER JOIN proposals pr ON pr.proposal_id = pp.proposal_id
            WHERE pp.resident_id = @ResidentId
              AND pr.status IN ('PROPOSED', 'COUNTERED')
              AND pp.escrow_jsonb <> '{}'::jsonb
              AND pp.escrow_jsonb <> '[]'::jsonb;
            """;

        var escrowRows = await conn.QueryAsync<ParticipantEscrowRow>(new CommandDefinition(escrowSql, new { ResidentId = residentId }, cancellationToken: ct));
        var escrows = new Dictionary<Guid, IReadOnlyList<ResourceAmount>>();
        foreach (var er in escrowRows)
        {
            var items = JsonSerializer.Deserialize<List<ResourceAmount>>(er.EscrowJson, JsonOptions);
            if (items is { Count: > 0 })
            {
                escrows[er.ProposalId] = items;
            }
        }

        var snapshot = new ResidentSnapshotDto(
            row.ResidentId,
            row.UserId,
            row.ShardId,
            row.OwnedPlotId,
            row.DisplayName,
            FromWire<CraftSpecialty>(row.Specialty),
            FromWire<AestheticTag>(row.AestheticTag),
            row.CivicEnergy,
            row.DirectivesUsedToday,
            FromWire<ResidentStatus>(row.Status),
            row.Status == "VACATION_MODE" ? AgentActivityStatus.Vacation : AgentActivityStatus.Idle,
            StateVersion: 1,
            row.LastHumanCheckinAt,
            inventory,
            directives);

        var vectors = new ResidentPrivateVectors(
            row.TasteVec ?? new float[ShardKeys.EmbeddingDimensions],
            row.PrivateMatchVec ?? new float[ShardKeys.EmbeddingDimensions]);

        DateOnly? lastQuotaDay = !string.IsNullOrWhiteSpace(row.LastQuotaResetDay)
            && DateOnly.TryParseExact(row.LastQuotaResetDay, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedQuotaDay)
                ? parsedQuotaDay
                : null;

        return new ResidentStoredState(
            snapshot,
            vectors,
            FromWire<SubscriptionTier>(row.SubscriptionTier),
            HighestWarningDaySent: 0,
            OutgoingProposalsToday: 0,
            RecapsRunToday: 0,
            escrows,
            lastQuotaDay);
    }

    public async Task<IReadOnlyList<ResidentStoredState>> GetAllResidentsInShardAsync(string shardId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var ids = (await conn.QueryAsync<string>(
            new CommandDefinition("SELECT resident_id FROM residents WHERE shard_id = @ShardId;", new { ShardId = shardId }, cancellationToken: ct)))
            .ToArray();

        var results = new List<ResidentStoredState>(ids.Length);
        foreach (var id in ids)
        {
            var r = await GetResidentAsync(id, ct);
            if (r is not null)
            {
                results.Add(r);
            }
        }

        return results;
    }

    public async Task SaveResidentAndInventoryAsync(ResidentStoredState state, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var s = state.Snapshot;
        const string upsertResident = """
            INSERT INTO residents (
                resident_id, user_id, shard_id, display_name, specialty, aesthetic_tag,
                civic_energy, directives_used_today, last_human_checkin_at, last_quota_reset_day, status,
                private_match_vec, taste_vec)
            VALUES (
                @ResidentId, @UserId, @ShardId, @DisplayName, @Specialty, @AestheticTag,
                @CivicEnergy, @DirectivesUsedToday, @LastHumanCheckinAt, @LastQuotaResetDay, @Status,
                @PrivateMatchVec::vector::halfvec, @TasteVec::vector::halfvec)
            ON CONFLICT (resident_id) DO UPDATE
            SET display_name = EXCLUDED.display_name,
                civic_energy = EXCLUDED.civic_energy,
                directives_used_today = EXCLUDED.directives_used_today,
                last_human_checkin_at = EXCLUDED.last_human_checkin_at,
                last_quota_reset_day = COALESCE(EXCLUDED.last_quota_reset_day, residents.last_quota_reset_day),
                status = EXCLUDED.status,
                private_match_vec = EXCLUDED.private_match_vec,
                taste_vec = EXCLUDED.taste_vec;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            upsertResident,
            new
            {
                s.ResidentId,
                s.UserId,
                s.ShardId,
                s.DisplayName,
                Specialty = ToWire(s.Specialty),
                AestheticTag = ToWire(s.Aesthetic),
                s.CivicEnergy,
                s.DirectivesUsedToday,
                s.LastHumanCheckinAt,
                LastQuotaResetDay = state.LastQuotaResetRealDayUtc?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Status = ToWire(s.Status),
                state.Vectors.PrivateMatchVec,
                state.Vectors.TasteVec
            },
            tx,
            cancellationToken: ct));

        const string upsertInv = """
            INSERT INTO resident_inventories (resident_id, resource_type, available_qty, escrowed_qty, updated_at)
            VALUES (@ResidentId, @ResourceType, @AvailableQty, @EscrowedQty, NOW())
            ON CONFLICT (resident_id, resource_type) DO UPDATE
            SET available_qty = EXCLUDED.available_qty,
                escrowed_qty = EXCLUDED.escrowed_qty,
                updated_at = NOW();
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            upsertInv,
            s.Inventory.Select(i => new
            {
                s.ResidentId,
                ResourceType = ToWire(i.Resource),
                i.AvailableQty,
                i.EscrowedQty
            }),
            tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
    }

    public async Task SaveDirectiveAsync(string shardId, string residentId, HumanDirectiveDto directive, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO human_directives (directive_id, resident_id, shard_id, directive_kind, sanitized_text, is_active, created_at)
            VALUES (@DirectiveId, @ResidentId, @ShardId, @DirectiveKind, @SanitizedText, TRUE, @CreatedAt)
            ON CONFLICT (directive_id) DO NOTHING;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new
            {
                directive.DirectiveId,
                ResidentId = residentId,
                ShardId = shardId,
                DirectiveKind = ToWire(directive.Kind),
                directive.SanitizedText,
                directive.CreatedAt
            },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<HumanDirectiveDto>> GetActiveDirectivesAsync(string residentId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT directive_id AS DirectiveId, directive_kind AS DirectiveKind,
                   sanitized_text AS SanitizedText, created_at AS CreatedAt
            FROM human_directives
            WHERE resident_id = @ResidentId AND is_active = TRUE
            ORDER BY created_at DESC;
            """;

        var rows = await conn.QueryAsync<DirectiveRow>(new CommandDefinition(sql, new { ResidentId = residentId }, cancellationToken: ct));
        return rows.Select(r => new HumanDirectiveDto(r.DirectiveId, FromWire<DirectiveKind>(r.DirectiveKind), r.SanitizedText, r.CreatedAt)).ToArray();
    }

    public async Task SaveEscalationAsync(HumanEscalationDto escalation, string? resolutionJson = null, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO human_escalations (
                escalation_id, shard_id, resident_id, proposal_id, card_type,
                summary_jsonb, status, resolution_jsonb, expires_at, created_at, resolved_at)
            VALUES (
                @EscalationId, @ShardId, @ResidentId, @ProposalId, @CardType,
                @SummaryJson::jsonb, @Status, @ResolutionJson::jsonb, @ExpiresAt, @CreatedAt, @ResolvedAt)
            ON CONFLICT (escalation_id) DO UPDATE
            SET status = EXCLUDED.status,
                resolution_jsonb = EXCLUDED.resolution_jsonb,
                resolved_at = EXCLUDED.resolved_at;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new
            {
                escalation.EscalationId,
                escalation.ShardId,
                escalation.ResidentId,
                escalation.ProposalId,
                CardType = ToWire(escalation.CardType),
                escalation.SummaryJson,
                Status = ToWire(escalation.Status),
                ResolutionJson = resolutionJson,
                escalation.ExpiresAt,
                escalation.CreatedAt,
                ResolvedAt = escalation.Status == EscalationStatus.Pending ? (DateTimeOffset?)null : DateTimeOffset.UtcNow
            },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<HumanEscalationDto>> GetPendingEscalationsAsync(string residentId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT escalation_id AS EscalationId, shard_id AS ShardId, resident_id AS ResidentId,
                   proposal_id AS ProposalId, card_type AS CardType, summary_jsonb::text AS SummaryJson,
                   status AS Status, expires_at AS ExpiresAt, created_at AS CreatedAt
            FROM human_escalations
            WHERE resident_id = @ResidentId AND status = 'PENDING'
            ORDER BY expires_at ASC;
            """;

        var rows = await conn.QueryAsync<EscalationRow>(new CommandDefinition(sql, new { ResidentId = residentId }, cancellationToken: ct));
        return rows.Select(r => new HumanEscalationDto(
            r.EscalationId, r.ShardId, r.ResidentId, r.ProposalId,
            FromWire<EscalationCardType>(r.CardType), r.SummaryJson,
            FromWire<EscalationStatus>(r.Status), r.ExpiresAt, r.CreatedAt)).ToArray();
    }

    public async Task<ProposalSnapshotDto?> GetProposalAsync(Guid proposalId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT proposal_id AS ProposalId, shard_id AS ShardId, initiator_id AS InitiatorId,
                   proposal_type AS ProposalType, status AS Status, payload_jsonb::text AS PayloadJson,
                   expires_at_tick AS ExpiresAtTick, expires_at AS ExpiresAt
            FROM proposals WHERE proposal_id = @ProposalId;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<ProposalRow>(new CommandDefinition(sql, new { ProposalId = proposalId }, cancellationToken: ct));
        if (row is null)
        {
            return null;
        }

        const string partSql = """
            SELECT resident_id AS ResidentId, response_status AS ResponseStatus,
                   escrow_jsonb::text AS EscrowJson, responded_at AS RespondedAt
            FROM proposal_participants WHERE proposal_id = @ProposalId;
            """;

        var parts = (await conn.QueryAsync<ProposalParticipantRow>(new CommandDefinition(partSql, new { ProposalId = proposalId }, cancellationToken: ct)))
            .Select(p => new ProposalParticipantDto(
                p.ResidentId,
                FromWire<ProposalResponseStatus>(p.ResponseStatus),
                ParseEscrow(p.EscrowJson),
                p.RespondedAt))
            .ToArray();

        return new ProposalSnapshotDto(
            row.ProposalId, row.ShardId, row.InitiatorId,
            FromWire<ProposalType>(row.ProposalType),
            FromWire<ProposalStatus>(row.Status),
            row.PayloadJson, row.ExpiresAtTick, row.ExpiresAt, parts);
    }

    public async Task<IReadOnlyList<ProposalSnapshotDto>> GetActiveProposalsForShardAsync(string shardId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var ids = (await conn.QueryAsync<Guid>(
            new CommandDefinition(
                "SELECT proposal_id FROM proposals WHERE shard_id = @ShardId AND status IN ('PROPOSED', 'COUNTERED');",
                new { ShardId = shardId },
                cancellationToken: ct))).ToArray();

        var list = new List<ProposalSnapshotDto>(ids.Length);
        foreach (var id in ids)
        {
            var p = await GetProposalAsync(id, ct);
            if (p is not null)
            {
                list.Add(p);
            }
        }

        return list;
    }

    public async Task SaveProposalAsync(ProposalSnapshotDto proposal, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        const string upsertProposal = """
            INSERT INTO proposals (proposal_id, shard_id, initiator_id, proposal_type, payload_jsonb, status, expires_at_tick, expires_at)
            VALUES (@ProposalId, @ShardId, @InitiatorId, @ProposalType, @PayloadJson::jsonb, @Status, @ExpiresAtTick, @ExpiresAt)
            ON CONFLICT (proposal_id) DO UPDATE
            SET payload_jsonb = EXCLUDED.payload_jsonb,
                status = EXCLUDED.status;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            upsertProposal,
            new
            {
                proposal.ProposalId,
                proposal.ShardId,
                InitiatorId = proposal.InitiatorResidentId,
                ProposalType = ToWire(proposal.Type),
                proposal.PayloadJson,
                Status = ToWire(proposal.Status),
                proposal.ExpiresAtTick,
                proposal.ExpiresAt
            },
            tx,
            cancellationToken: ct));

        const string upsertParticipant = """
            INSERT INTO proposal_participants (proposal_id, resident_id, response_status, escrow_jsonb, responded_at)
            VALUES (@ProposalId, @ResidentId, @ResponseStatus, @EscrowJson::jsonb, @RespondedAt)
            ON CONFLICT (proposal_id, resident_id) DO UPDATE
            SET response_status = EXCLUDED.response_status,
                escrow_jsonb = EXCLUDED.escrow_jsonb,
                responded_at = EXCLUDED.responded_at;
            """;

        if (proposal.Participants.Count > 0)
        {
            await conn.ExecuteAsync(new CommandDefinition(
                upsertParticipant,
                proposal.Participants.Select(p => new
                {
                    proposal.ProposalId,
                    p.ResidentId,
                    ResponseStatus = ToWire(p.ResponseStatus),
                    EscrowJson = JsonSerializer.Serialize(p.EscrowedResources, JsonOptions),
                    p.RespondedAt
                }),
                tx,
                cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
    }

    public async Task AppendWorldEventAsync(string shardId, long tickNumber, string eventType, string? actorId, string deltaJson, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO world_events_log (shard_id, tick_number, event_type, actor_id, delta_jsonb)
            VALUES (
                @ShardId,
                COALESCE(
                    (SELECT CASE WHEN @TickNumber > current_tick + 1000 THEN current_tick ELSE @TickNumber END
                     FROM neighborhoods WHERE shard_id = @ShardId),
                    @TickNumber),
                @EventType,
                @ActorId,
                @DeltaJson::jsonb);
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new { ShardId = shardId, TickNumber = tickNumber, EventType = eventType, ActorId = actorId, DeltaJson = deltaJson },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<TimelapseDeltaDto>> GetTimelapseDeltasAsync(string shardId, long fromTick, long toTick, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT event_seq AS EventSeq, tick_number AS TickNumber, event_type AS EventType,
                   actor_id AS ActorId, delta_jsonb::text AS DeltaJson, created_at AS CreatedAt
            FROM world_events_log
            WHERE shard_id = @ShardId AND tick_number >= @FromTick AND tick_number <= @ToTick
            ORDER BY event_seq ASC;
            """;

        var rows = await conn.QueryAsync<TimelapseRow>(
            new CommandDefinition(sql, new { ShardId = shardId, FromTick = fromTick, ToTick = toTick }, cancellationToken: ct));
        return rows.Select(r => new TimelapseDeltaDto(r.EventSeq, r.TickNumber, r.EventType, r.ActorId, r.DeltaJson, r.CreatedAt)).ToArray();
    }

    public async Task SaveMuseumArchiveAsync(string shardId, int plotId, string formerResidentId, string formerUserId, string snapshotJson, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO neighborhood_museum_archives (archive_id, shard_id, plot_id, former_resident_id, former_user_id, snapshot_jsonb)
            VALUES (@ArchiveId, @ShardId, @PlotId, @FormerResidentId, @FormerUserId, @SnapshotJson::jsonb);
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new
            {
                ArchiveId = Guid.NewGuid(),
                ShardId = shardId,
                PlotId = plotId,
                FormerResidentId = formerResidentId,
                FormerUserId = formerUserId,
                SnapshotJson = snapshotJson
            },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<WaitlistEntryDto>> GetWaitlistEntriesAsync(string shardId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT entry_id AS EntryId, user_id AS UserId, priority_tier AS PriorityTier,
                   status AS Status, invited_at AS InvitedAt, invite_expires_at AS InviteExpiresAt, created_at AS CreatedAt
            FROM waitlist_entries
            WHERE invited_shard_id IS NULL OR invited_shard_id = @ShardId
            ORDER BY priority_tier DESC, created_at ASC;
            """;

        var rows = await conn.QueryAsync<WaitlistRow>(new CommandDefinition(sql, new { ShardId = shardId }, cancellationToken: ct));
        return rows.Select(r => new WaitlistEntryDto(
            r.EntryId, r.UserId, r.PriorityTier, FromWire<WaitlistStatus>(r.Status),
            r.InvitedAt, r.InviteExpiresAt, r.CreatedAt)).ToArray();
    }

    public async Task SaveWaitlistEntryAsync(WaitlistEntryDto entry, string? invitedShardId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            INSERT INTO waitlist_entries (entry_id, user_id, priority_tier, invited_shard_id, status, invited_at, invite_expires_at, created_at)
            VALUES (@EntryId, @UserId, @PriorityTier, @InvitedShardId, @Status, @InvitedAt, @InviteExpiresAt, @CreatedAt)
            ON CONFLICT (user_id) DO UPDATE
            SET priority_tier = GREATEST(waitlist_entries.priority_tier, EXCLUDED.priority_tier),
                invited_shard_id = EXCLUDED.invited_shard_id,
                status = EXCLUDED.status,
                invited_at = EXCLUDED.invited_at,
                invite_expires_at = EXCLUDED.invite_expires_at;
            """;

        await conn.ExecuteAsync(new CommandDefinition(
            sql,
            new
            {
                entry.EntryId,
                entry.UserId,
                entry.PriorityTier,
                InvitedShardId = invitedShardId,
                Status = ToWire(entry.Status),
                entry.InvitedAt,
                entry.InviteExpiresAt,
                entry.CreatedAt
            },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<StoredAgentMemory>> GetRecentMemoriesAsync(string residentId, int limit, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        const string sql = """
            SELECT memory_id AS MemoryId, resident_id AS ResidentId, shard_id AS ShardId,
                   event_type AS EventType, summary_text AS SummaryText, importance_score AS ImportanceScore,
                   embedding::vector::real[] AS Embedding, created_at AS CreatedAt
            FROM agent_memories
            WHERE resident_id = @ResidentId
            ORDER BY created_at DESC
            LIMIT @Limit;
            """;

        var rows = await conn.QueryAsync<MemoryRow>(
            new CommandDefinition(sql, new { ResidentId = residentId, Limit = Math.Max(1, limit) }, cancellationToken: ct));
        return rows.Select(m => new StoredAgentMemory(
            m.MemoryId, m.ResidentId, m.ShardId, m.EventType, m.SummaryText,
            m.ImportanceScore, m.Embedding, m.CreatedAt)).ToArray();
    }

    public async Task InsertMemoriesBatchAsync(IReadOnlyList<StoredAgentMemory> memories, CancellationToken ct = default)
    {
        if (memories.Count == 0)
        {
            return;
        }

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        const string sql = """
            INSERT INTO agent_memories (memory_id, resident_id, shard_id, event_type, summary_text, importance_score, embedding, created_at)
            VALUES (@MemoryId, @ResidentId, @ShardId, @EventType, @SummaryText, @ImportanceScore, @Embedding::vector::halfvec, @CreatedAt)
            ON CONFLICT (memory_id) DO NOTHING;
            """;

        await conn.ExecuteAsync(new CommandDefinition(sql, memories, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    private static string ToWire<TEnum>(TEnum value) where TEnum : struct, Enum =>
        JsonSerializer.Serialize(value, JsonOptions).Trim('"');

    private static TEnum FromWire<TEnum>(string wire) where TEnum : struct, Enum =>
        JsonSerializer.Deserialize<TEnum>($"\"{wire}\"", JsonOptions);

    private static List<ResourceAmount> ParseEscrow(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json is "{}" or "[]")
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<ResourceAmount>>(json, JsonOptions) ?? [];
    }

    private sealed class NeighborhoodRow
    {
        public string ShardId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Visibility { get; set; } = "PUBLIC";
        public int MaxSeats { get; set; }
        public long CurrentTick { get; set; }
        public string EmbeddingModelVersion { get; set; } = string.Empty;
        public string Status { get; set; } = "ACTIVE";
    }

    private sealed class PlotRow
    {
        public string ShardId { get; set; } = string.Empty;
        public int PlotId { get; set; }
        public string? OwnerResidentId { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string? BlueprintId { get; set; }
        public string? AestheticTag { get; set; }
        public int Tier { get; set; }
        public double BuildProgress { get; set; }
        public int AestheticScore { get; set; }
        public Guid? GrandfatheredCovenantId { get; set; }

        public PlotSnapshotDto ToDto() => new(
            ShardId, PlotId, OwnerResidentId, X, Y, Width, Height, BlueprintId,
            string.IsNullOrWhiteSpace(AestheticTag) ? null : FromWire<AestheticTag>(AestheticTag),
            Tier, BuildProgress, AestheticScore, GrandfatheredCovenantId);
    }

    private sealed class RoadRow
    {
        public string ShardId { get; set; } = string.Empty;
        public string RoadSegmentId { get; set; } = string.Empty;
        public string BlueprintId { get; set; } = string.Empty;
        public int Tier { get; set; }
        public double BuildProgress { get; set; }
        public int[] BorderingPlotIds { get; set; } = [];
    }

    private sealed class LandmarkRow
    {
        public string ShardId { get; set; } = string.Empty;
        public string LandmarkZoneId { get; set; } = string.Empty;
        public int X { get; set; }
        public int Y { get; set; }
        public string? BlueprintId { get; set; }
        public string Status { get; set; } = "VACANT";
        public double BuildProgress { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
    }

    private sealed class LandmarkCoOwnerRow
    {
        public string ResidentId { get; set; } = string.Empty;
        public string UserId { get; set; } = string.Empty;
        public string Role { get; set; } = "CO_OWNER";
        public DateTimeOffset RatifiedAt { get; set; }
    }

    private sealed class LandmarkChatRow
    {
        public Guid MessageId { get; set; }
        public string ShardId { get; set; } = string.Empty;
        public string LandmarkZoneId { get; set; } = string.Empty;
        public string SenderUserId { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class CovenantRow
    {
        public Guid CovenantId { get; set; }
        public string ShardId { get; set; } = string.Empty;
        public string DistrictName { get; set; } = string.Empty;
        public int[] PlotIds { get; set; } = [];
        public string RulesJson { get; set; } = "{}";
        public DateTimeOffset RatifiedAt { get; set; }
    }

    private sealed class ResidentRow
    {
        public string ResidentId { get; set; } = string.Empty;
        public string UserId { get; set; } = string.Empty;
        public string ShardId { get; set; } = string.Empty;
        public int? OwnedPlotId { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string Specialty { get; set; } = "TIMBERCRAFT";
        public string AestheticTag { get; set; } = "MINIMALIST_TIMBER";
        public int CivicEnergy { get; set; }
        public int DirectivesUsedToday { get; set; }
        public DateTimeOffset LastHumanCheckinAt { get; set; }
        public string? LastQuotaResetDay { get; set; }
        public string Status { get; set; } = "ACTIVE";
        public string SubscriptionTier { get; set; } = "FREE";
        public float[]? PrivateMatchVec { get; set; }
        public float[]? TasteVec { get; set; }
    }

    private sealed class InventoryRow
    {
        public string ResourceType { get; set; } = "TIMBER";
        public int AvailableQty { get; set; }
        public int EscrowedQty { get; set; }
    }

    private sealed class ParticipantEscrowRow
    {
        public Guid ProposalId { get; set; }
        public string EscrowJson { get; set; } = "[]";
    }

    private sealed class DirectiveRow
    {
        public Guid DirectiveId { get; set; }
        public string DirectiveKind { get; set; } = "STANDING_ORDER";
        public string SanitizedText { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class EscalationRow
    {
        public Guid EscalationId { get; set; }
        public string ShardId { get; set; } = string.Empty;
        public string ResidentId { get; set; } = string.Empty;
        public Guid? ProposalId { get; set; }
        public string CardType { get; set; } = "LANDMARK_RATIFY";
        public string SummaryJson { get; set; } = "{}";
        public string Status { get; set; } = "PENDING";
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class ProposalRow
    {
        public Guid ProposalId { get; set; }
        public string ShardId { get; set; } = string.Empty;
        public string InitiatorId { get; set; } = string.Empty;
        public string ProposalType { get; set; } = "TRADE";
        public string Status { get; set; } = "PROPOSED";
        public string PayloadJson { get; set; } = "{}";
        public long ExpiresAtTick { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private sealed class ProposalParticipantRow
    {
        public string ResidentId { get; set; } = string.Empty;
        public string ResponseStatus { get; set; } = "PENDING";
        public string EscrowJson { get; set; } = "[]";
        public DateTimeOffset? RespondedAt { get; set; }
    }

    private sealed class TimelapseRow
    {
        public long EventSeq { get; set; }
        public long TickNumber { get; set; }
        public string EventType { get; set; } = string.Empty;
        public string? ActorId { get; set; }
        public string DeltaJson { get; set; } = "{}";
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class WaitlistRow
    {
        public Guid EntryId { get; set; }
        public string UserId { get; set; } = string.Empty;
        public int PriorityTier { get; set; }
        public string Status { get; set; } = "QUEUED";
        public DateTimeOffset? InvitedAt { get; set; }
        public DateTimeOffset? InviteExpiresAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
    }

    private sealed class MemoryRow
    {
        public Guid MemoryId { get; set; }
        public string ResidentId { get; set; } = string.Empty;
        public string ShardId { get; set; } = string.Empty;
        public string EventType { get; set; } = string.Empty;
        public string SummaryText { get; set; } = string.Empty;
        public float ImportanceScore { get; set; }
        public float[] Embedding { get; set; } = [];
        public DateTimeOffset CreatedAt { get; set; }
    }
}
