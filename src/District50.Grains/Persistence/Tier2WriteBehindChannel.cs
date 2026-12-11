using System.Threading.Channels;
using District50.Contracts.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace District50.Grains.Persistence;

/// <summary>
/// Tier-2 asynchronous write-behind pipeline for non-critical, high-volume persistence
/// (episodic memory embeddings and intermediate build ticks) per ADR-002.
/// Never blocks synchronous grain turns.
/// </summary>
internal sealed class Tier2WriteBehindChannel : BackgroundService
{
    private readonly Channel<StoredAgentMemory> _memoryChannel;
    private readonly Channel<PlotSnapshotDto> _tickPlotChannel;
    private readonly IDistrict50Repository _repository;
    private readonly ILogger<Tier2WriteBehindChannel> _logger;

    public Tier2WriteBehindChannel(
        IDistrict50Repository repository,
        ILogger<Tier2WriteBehindChannel> logger)
    {
        _repository = repository;
        _logger = logger;

        _memoryChannel = Channel.CreateBounded<StoredAgentMemory>(new BoundedChannelOptions(4096)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _tickPlotChannel = Channel.CreateBounded<PlotSnapshotDto>(new BoundedChannelOptions(2048)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public bool EnqueueMemory(StoredAgentMemory memory) => _memoryChannel.Writer.TryWrite(memory);

    public bool EnqueueIntermediatePlotTick(PlotSnapshotDto plot) => _tickPlotChannel.Writer.TryWrite(plot);

    public async Task FlushPendingAsync(CancellationToken ct = default)
    {
        var memories = new List<StoredAgentMemory>(64);
        while (_memoryChannel.Reader.TryRead(out var mem))
        {
            memories.Add(mem);
            if (memories.Count >= 64)
            {
                await _repository.InsertMemoriesBatchAsync(memories, ct);
                memories.Clear();
            }
        }

        if (memories.Count > 0)
        {
            await _repository.InsertMemoriesBatchAsync(memories, ct);
        }

        var latestPlots = new Dictionary<(string ShardId, int PlotId), PlotSnapshotDto>();
        while (_tickPlotChannel.Reader.TryRead(out var plot))
        {
            latestPlots[(plot.ShardId, plot.PlotId)] = plot;
        }

        foreach (var plot in latestPlots.Values)
        {
            // Single atomic conditional update prevents out-of-order Tier-2 write-behind from
            // clobbering newer Tier-1 commits (completed builds, upgrades, score updates, transfers, reclamation).
            await _repository.TrySaveIntermediatePlotProgressAsync(plot, ct);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await FlushPendingAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    GrainsLog.Tier2FlushError(_logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown
        }
    }
}
