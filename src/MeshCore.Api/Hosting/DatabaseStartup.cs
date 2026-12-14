using MeshCore.Data;

namespace MeshCore.Api.Hosting;

/// <summary>
/// Brings the database up to date on start. When it can't be reached the API still starts: it logs why, then keeps
/// trying with a growing delay (in a cluster the database may start after the API). Until it's ready, <c>/healthz</c>
/// reports <c>database: Unavailable</c>, the REST API answers 503, and the radio waits.
/// </summary>
public static partial class DatabaseStartup
{
    /// <summary>The delays between attempts; the last one repeats.</summary>
    public static readonly TimeSpan[] DefaultRetryDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    /// <summary>
    /// Tries once now. True when the database is ready; otherwise the attempts go on in the background until it is, or
    /// until <paramref name="stopping"/>.
    /// </summary>
    /// <param name="whenUpToDate">Runs once the database is up to date and before it counts as ready (the users moved in
    /// from their old file, the token key read). If it fails, the attempt counts as failed and is tried again.</param>
    public static async Task<bool> StartAsync(
        MeshStore store, DatabaseState state, DatabaseSettings settings, ILogger logger, CancellationToken stopping, TimeSpan[]? retryDelays = null,
        TimeProvider? time = null, Func<CancellationToken, Task>? whenUpToDate = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);
        var delays = retryDelays is { Length: > 0 } d ? d : DefaultRetryDelays;
        time ??= TimeProvider.System;
        if (await TryAsync(store, state, settings, logger, attempt: 1, whenUpToDate, stopping).ConfigureAwait(false))
        {
            return true;
        }
        _ = Task.Run(async () =>
        {
            for (var attempt = 2; !stopping.IsCancellationRequested; attempt++)
            {
                try
                {
                    await Task.Delay(delays[Math.Min(attempt - 2, delays.Length - 1)], time, stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (await TryAsync(store, state, settings, logger, attempt, whenUpToDate, stopping).ConfigureAwait(false))
                {
                    return;
                }
            }
        }, CancellationToken.None);
        return false;
    }

    private static async Task<bool> TryAsync(MeshStore store, DatabaseState state, DatabaseSettings settings, ILogger logger, int attempt,
        Func<CancellationToken, Task>? whenUpToDate, CancellationToken stopping)
    {
        var where = settings.Describe();
        try
        {
            await store.MigrateAsync(stopping).ConfigureAwait(false);
            var version = await VersionAsync(store, settings, stopping).ConfigureAwait(false);
            where = $"{settings.Database.Name}{(version is null ? "" : " " + version)} ({settings.Database.Location(settings.ConnectionString)})";
            if (attempt == 1)
            {
                LogReady(logger, where);
            }
            else
            {
                LogReachedAfter(logger, where, attempt);
            }
            if (whenUpToDate is not null)
            {
                await whenUpToDate(stopping).ConfigureAwait(false);
            }
            state.SetReady(version); // after the log line, so the log reads in order
            return true;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return false;
        }
#pragma warning disable CA1031 // any failure means "not reachable yet": keep trying
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var reason = Reason(ex);
            state.SetUnavailable(reason);
            if (attempt == 1)
            {
                LogUnavailable(logger, where, reason);
            }
            else
            {
                LogStillUnavailable(logger, where, attempt, reason);
            }
            return false;
        }
    }

    /// <summary>For the log and the Admin's Device page; not worth failing the start for.</summary>
    private static async Task<string?> VersionAsync(MeshStore store, DatabaseSettings settings, CancellationToken stopping)
    {
        try
        {
            return await store.DatabaseVersionAsync(settings.Database.VersionQuery, stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The innermost message: the driver's own words ("unable to open database file").</summary>
    private static string Reason(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null)
        {
            inner = inner.InnerException;
        }
        return inner == ex ? ex.Message : $"{ex.Message} ({inner.Message})";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Database: {Database}, up to date")]
    private static partial void LogReady(ILogger logger, string database);

    [LoggerMessage(Level = LogLevel.Information, Message = "Database: {Database} reached on attempt {Attempt}, up to date")]
    private static partial void LogReachedAfter(ILogger logger, string database, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Can't reach the database, {Database}: {Reason}. The API keeps trying; until then it answers 503 and the radio waits.")]
    private static partial void LogUnavailable(ILogger logger, string database, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Still can't reach the database, {Database} (attempt {Attempt}): {Reason}")]
    private static partial void LogStillUnavailable(ILogger logger, string database, int attempt, string reason);
}

/// <summary>The REST API's answer while the database can't be reached yet.</summary>
public static class DatabaseGate
{
    /// <summary>
    /// Until the database is ready, every request but <c>/healthz</c> gets 503 with a <c>Retry-After</c>. The reason isn't
    /// given (it may name the server): it's in the API's log.
    /// </summary>
    public static IApplicationBuilder UseDatabaseGate(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var database = app.ApplicationServices.GetRequiredService<DatabaseState>();
        return app.Use(async (http, next) =>
        {
            if (database.IsReady || http.Request.Path.StartsWithSegments("/healthz"))
            {
                await next(http);
                return;
            }
            http.Response.Headers.RetryAfter = "10";
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The database isn't available",
                detail: "The API can't reach its database yet and keeps trying. Its log says why.").ExecuteAsync(http);
        });
    }
}
