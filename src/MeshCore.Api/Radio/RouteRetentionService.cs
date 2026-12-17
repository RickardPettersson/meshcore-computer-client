using MeshCore.Data;
using Microsoft.Extensions.Options;

namespace MeshCore.Api.Radio;

/// <summary>Removes routes older than <see cref="RouteMapOptions.Retention"/>, a minute after start and then every hour.</summary>
public sealed partial class RouteRetentionService(
    MeshStore store, IOptions<RouteMapOptions> options, TimeProvider time, ILogger<RouteRetentionService> logger,
    MeshCore.Data.DatabaseState? database = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (database is not null)
            {
                await database.WhenReadyAsync(stoppingToken);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (database is not null)
                {
                    await database.WhenReadyAsync(stoppingToken); // not while the database is gone
                }
                await PruneOnceAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromHours(1), time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>Removes the routes older than the retention time. Returns how many.</summary>
    public async Task<int> PruneOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var pruned = await store.PruneMessageRoutesAsync(time.GetUtcNow() - options.Value.Retention, cancellationToken);
            if (pruned > 0)
            {
                LogPruned(pruned);
            }
            return pruned;
        }
#pragma warning disable CA1031 // A failed clean-up is tried again next hour.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogPruneFailed(ex);
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Count} old route(s) removed")]
    private partial void LogPruned(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't remove old routes")]
    private partial void LogPruneFailed(Exception ex);
}
