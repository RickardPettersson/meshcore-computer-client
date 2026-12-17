using System.Threading.Channels;
using MeshCore.Data;

namespace MeshCore.Api.Hosting;

/// <summary>
/// How often a database that can't be reached is tried again: every <see cref="First"/> for the first
/// <see cref="FirstFor"/>, then every <see cref="Then"/>. The API keeps running all the while.
/// </summary>
public sealed record DatabaseRetrySchedule(TimeSpan First, TimeSpan FirstFor, TimeSpan Then)
{
    /// <summary>Every minute for 15 minutes, then every 5 minutes.</summary>
    public static readonly DatabaseRetrySchedule Default = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(5));

    /// <summary>The wait before the next attempt, when the database has been unreachable for <paramref name="down"/>.</summary>
    public TimeSpan Next(TimeSpan down) => down < FirstFor ? First : Then;

    /// <summary>"every minute for 15 minutes, then every 5 minutes", for the log.</summary>
    public string Describe() => $"every {Words(First)} for {Words(FirstFor, plural: true)}, then every {Words(Then)}";

    private static string Words(TimeSpan span, bool plural = false) => span switch
    {
        { TotalMinutes: 1 } when !plural => "minute",
        { TotalSeconds: >= 60 } when span.TotalSeconds % 60 == 0 => $"{span.TotalMinutes:0} minutes",
        _ => $"{span.TotalSeconds:0.###} seconds",
    };
}

/// <summary>
/// Notices a database that goes away while the API runs, and keeps the API running until it's back. Any failed
/// connection or command (reported by <see cref="DatabaseFailureInterceptor"/>) makes it check whether the database
/// still answers; when it doesn't, the database counts as lost: the REST API answers 503, <c>/healthz</c> says
/// Unavailable, the radio disconnects (so the radio keeps its messages queued until they can be stored), and the
/// background jobs wait. It then tries again on the <see cref="DatabaseRetrySchedule"/> until the database answers.
/// </summary>
public sealed partial class DatabaseWatch(
    MeshStore store, DatabaseState state, DatabaseSettings settings, TimeProvider time, ILogger<DatabaseWatch> logger,
    DatabaseRetrySchedule? schedule = null) : BackgroundService
{
    private readonly DatabaseRetrySchedule _schedule = schedule ?? DatabaseRetrySchedule.Default;
    private readonly Channel<Exception> _reports = Channel.CreateBounded<Exception>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    /// <summary>How long one check may take before it counts as failed.</summary>
    internal TimeSpan CheckTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        state.FailureReported += OnFailure;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        state.FailureReported -= OnFailure;
        await base.StopAsync(cancellationToken);
    }

    private void OnFailure(object? sender, Exception exception) => _reports.Writer.TryWrite(exception);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var _ in _reports.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
#pragma warning disable CA1031 // Watching the database must never stop the API.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    LogWatchFailed(ex);
                }
                while (_reports.Reader.TryRead(out var _))
                {
                    // Failures from the outage just handled: already dealt with.
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>After a reported failure: still answering? If not, lost until it answers again.</summary>
    internal async Task CheckAsync(CancellationToken stoppingToken)
    {
        if (!state.IsReady || await AnswersAsync(stoppingToken) is null)
        {
            return; // a failure of that one query (a constraint, a bad value), not the database
        }
        var reason = state.LastError ?? "no answer";
        if (!state.SetLost(reason))
        {
            return;
        }
        var lostAt = time.GetUtcNow();
        var lost = settings.Describe();
        var plan = _schedule.Describe();
        LogLost(lost, reason, plan);
        for (var attempt = 1; ; attempt++)
        {
            await Task.Delay(_schedule.Next(time.GetUtcNow() - lostAt), time, stoppingToken);
            if (await AnswersAsync(stoppingToken) is not { } error)
            {
                var version = await VersionAsync(stoppingToken);
                var back = settings.Describe();
                var after = Duration(time.GetUtcNow() - lostAt);
                LogBack(back, after, attempt);
                state.SetReady(version);
                return;
            }
            state.SetUnavailable(error);
            var down = time.GetUtcNow() - lostAt;
            var where = settings.Describe();
            LogStillLost(where, Duration(down), _schedule.Next(down), error);
        }
    }

    /// <summary>Null when the database answers; otherwise why not (also kept in <see cref="DatabaseState.LastError"/>).</summary>
    private async Task<string?> AnswersAsync(CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            await store.DatabaseVersionAsync(settings.Database.VersionQuery, timeout.Token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // any failure means "doesn't answer"
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var reason = timeout.IsCancellationRequested ? $"no answer within {CheckTimeout.TotalSeconds:0} seconds" : settings.Explain(ex);
            state.SetUnavailable(reason);
            return reason;
        }
    }

    private async Task<string?> VersionAsync(CancellationToken stoppingToken)
    {
        try
        {
            return await store.DatabaseVersionAsync(settings.Database.VersionQuery, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string Duration(TimeSpan span) => span.TotalMinutes >= 1
        ? (span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{(int)span.TotalMinutes} min")
        : $"{Math.Max(1, (int)span.TotalSeconds)} s";

    [LoggerMessage(Level = LogLevel.Error, Message = "Lost the database, {Database}: {Reason}. The API keeps running: it answers 503, the radio waits (its messages stay queued on the radio), and it tries again {Schedule}.")]
    private partial void LogLost(string database, string reason, string schedule);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Still can't reach the database, {Database} (down {Down}; next try in {Next}): {Reason}")]
    private partial void LogStillLost(string database, string down, TimeSpan next, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The database is back, {Database}, after {Down} (attempt {Attempt}); carrying on")]
    private partial void LogBack(string database, string down, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Checking the database failed")]
    private partial void LogWatchFailed(Exception ex);
}
