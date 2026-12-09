using System.Globalization;
using System.Text.Json;
using District50.Contracts;
using District50.Contracts.Grains;
using District50.Contracts.Models;
using District50.Domain.Clock;
using District50.Domain.Grid;
using District50.Grains.Persistence;
using Orleans;

namespace District50.Grains.Grains;

internal sealed class PlotGrain(
    IDistrict50Repository repository,
    Tier2WriteBehindChannel tier2Channel,
    ISimulationClock clock) : Grain, IPlotGrain
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private PlotSnapshotDto _state = null!;
    private int _pendingTargetTier;

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var (shardId, plotId) = ParseKey(this.GetPrimaryKeyString());
        var stored = await repository.GetPlotAsync(shardId, plotId, cancellationToken);
        if (stored is null)
        {
            await repository.EnsureNeighborhoodInitializedAsync(shardId, shardId, ShardVisibility.Public, cancellationToken);
            stored = await repository.GetPlotAsync(shardId, plotId, cancellationToken);
        }

        if (stored is null)
        {
            var fp = NeighborhoodGrid.GetPlot(plotId);
            stored = new PlotSnapshotDto(shardId, plotId, null, fp.X, fp.Y, fp.Width, fp.Height, null, null, 0, 0.0, 0, null);
        }

        _state = stored;
        _pendingTargetTier = _state.Tier;
        await base.OnActivateAsync(cancellationToken);
    }

    public Task<PlotSnapshotDto> GetSnapshotAsync() => Task.FromResult(_state);

    public async Task<CommandResult> ClaimAsync(string residentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(residentId);
        if (_state.OwnerResidentId is not null)
        {
            return CommandResult.Fail("PLOT_ALREADY_CLAIMED", $"Plot {_state.PlotId} is already owned by '{_state.OwnerResidentId}'.");
        }

        // Tier-1 synchronous write-through atomic guard (NFR-04, NFR-05)
        var claimed = await repository.TryClaimPlotAtomicAsync(_state.ShardId, _state.PlotId, residentId);
        if (!claimed)
        {
            return CommandResult.Fail("PLOT_CLAIM_CONFLICT", $"Plot {_state.PlotId} could not be claimed atomically.");
        }

        _state = _state with { OwnerResidentId = residentId };
        await repository.AppendWorldEventAsync(
            _state.ShardId,
            clock.CurrentTick,
            "PLOT_CLAIMED",
            residentId,
            JsonSerializer.Serialize(new { _state.PlotId, OwnerResidentId = residentId }, JsonOptions));

        return CommandResult.Ok();
    }

    public async Task<CommandResult> StartBuildAsync(string residentId, string blueprintId, AestheticTag aesthetic, int targetTier)
    {
        if (!string.Equals(_state.OwnerResidentId, residentId, StringComparison.Ordinal))
        {
            return CommandResult.Fail("PLOT_NOT_OWNED", $"Resident '{residentId}' does not own plot {_state.PlotId}.");
        }

        if (_state.BuildProgress is > 0.0 and < 1.0)
        {
            return CommandResult.Fail("BUILD_IN_PROGRESS", $"Plot {_state.PlotId} already has active construction.");
        }

        _pendingTargetTier = targetTier;
        _state = _state with
        {
            BlueprintId = blueprintId,
            Aesthetic = aesthetic,
            BuildProgress = 0.01,
            GrandfatheredCovenantId = null // New build/upgrade clears grandfathering (§6.6)
        };

        // Tier-1 synchronous commit on build start
        await repository.SavePlotAsync(_state);
        await repository.AppendWorldEventAsync(
            _state.ShardId,
            clock.CurrentTick,
            "BUILD_STARTED",
            residentId,
            JsonSerializer.Serialize(new { _state.PlotId, blueprintId, aesthetic, targetTier }, JsonOptions));

        return CommandResult.Ok();
    }

    public async Task<bool> AdvanceBuildTickAsync(double progressDelta, long currentTick)
    {
        if (_state.BuildProgress is <= 0.0 or >= 1.0)
        {
            return false;
        }

        var next = Math.Min(1.0, _state.BuildProgress + progressDelta);
        if (next >= 1.0)
        {
            var completedTier = Math.Max(_state.Tier, _pendingTargetTier == 0 ? _state.Tier + 1 : _pendingTargetTier);
            _state = _state with { BuildProgress = 1.0, Tier = completedTier };

            // Tier-1 synchronous write-through on completed build (NFR-05)
            await repository.SavePlotAsync(_state);
            await repository.AppendWorldEventAsync(
                _state.ShardId,
                currentTick,
                "BUILD_COMPLETED",
                _state.OwnerResidentId,
                JsonSerializer.Serialize(new { _state.PlotId, _state.BlueprintId, _state.Tier, _state.Aesthetic }, JsonOptions));
            return true;
        }

        _state = _state with { BuildProgress = next };

        // Tier-2 async write-behind for intermediate ticks (ADR-002)
        tier2Channel.EnqueueIntermediatePlotTick(_state);
        return false;
    }

    public async Task<CommandResult> TransferOwnershipAsync(string expectedCurrentOwnerId, string newOwnerResidentId)
    {
        if (!string.Equals(_state.OwnerResidentId, expectedCurrentOwnerId, StringComparison.Ordinal))
        {
            return CommandResult.Fail("OWNER_MISMATCH", $"Plot {_state.PlotId} is not owned by '{expectedCurrentOwnerId}'.");
        }

        _state = _state with { OwnerResidentId = newOwnerResidentId };
        await repository.SavePlotAsync(_state);
        await repository.AppendWorldEventAsync(
            _state.ShardId,
            clock.CurrentTick,
            "PLOT_TRANSFERRED",
            newOwnerResidentId,
            JsonSerializer.Serialize(new { _state.PlotId, From = expectedCurrentOwnerId, To = newOwnerResidentId }, JsonOptions));

        return CommandResult.Ok();
    }

    public async Task<CommandResult> ReclaimToVacantAsync(string expectedOwnerResidentId)
    {
        if (!string.Equals(_state.OwnerResidentId, expectedOwnerResidentId, StringComparison.Ordinal))
        {
            return CommandResult.Fail("OWNER_MISMATCH", $"Plot {_state.PlotId} is not owned by '{expectedOwnerResidentId}'.");
        }

        _state = _state with
        {
            OwnerResidentId = null,
            BlueprintId = null,
            Aesthetic = null,
            Tier = 0,
            BuildProgress = 0.0,
            AestheticScore = 0,
            GrandfatheredCovenantId = null
        };
        _pendingTargetTier = 0;

        await repository.SavePlotAsync(_state);
        await repository.AppendWorldEventAsync(
            _state.ShardId,
            clock.CurrentTick,
            "PLOT_RECLAIMED",
            expectedOwnerResidentId,
            JsonSerializer.Serialize(new { _state.PlotId }, JsonOptions));

        return CommandResult.Ok();
    }

    public async Task UpdateAestheticScoreAsync(int aestheticScore, Guid? grandfatheredCovenantId)
    {
        _state = _state with
        {
            AestheticScore = Math.Clamp(aestheticScore, 0, 100),
            GrandfatheredCovenantId = grandfatheredCovenantId
        };

        await repository.SavePlotAsync(_state);
    }

    private static (string ShardId, int PlotId) ParseKey(string key)
    {
        var idx = key.LastIndexOf(':');
        if (idx <= 0 || !int.TryParse(key[(idx + 1)..], CultureInfo.InvariantCulture, out var plotId))
        {
            throw new FormatException($"Invalid IPlotGrain key '{key}'. Expected '{{shardId}}:{{plotId}}'.");
        }

        return (key[..idx], plotId);
    }
}
