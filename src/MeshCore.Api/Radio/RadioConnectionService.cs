using System.Net.Sockets;
using MeshCore.Client;
using MeshCore.Client.Discovery;
using MeshCore.Client.Transport;
using Microsoft.Extensions.Options;
using MeshCore.Simulator;

namespace MeshCore.Api.Radio;

/// <summary>
/// Keeps the app connected to the radio: connects, hands the client to <see cref="MeshRadio"/>,
/// polls as a safety net, and reconnects with backoff when the link drops. It connects only once the database is there.
/// If the database goes away later, it stays connected but takes no messages off the radio: they stay queued there until
/// the database is back. Staying connected keeps the delivery ticks that arrive meanwhile (the radio doesn't keep those).
/// </summary>
public sealed partial class RadioConnectionService(
    MeshRadio radio,
    IOptions<RadioOptions> options,
    ILoggerFactory loggerFactory,
    TimeProvider time,
    ILogger<RadioConnectionService> logger,
    Bridge.BridgeLinkHost? bridges = null,
    MeshCore.Data.DatabaseState? database = null) : BackgroundService
{
    private readonly RadioOptions _options = options.Value;

    /// <summary>Overridable in tests to supply a fake radio instead of a real transport.</summary>
    internal Func<MeshCoreEndpoint, ITransport> TransportFactory { get; set; } = e => e.CreateTransport(loggerFactory);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (database is not null)
        {
            try
            {
                await database.WhenReadyAsync(stoppingToken); // messages are stored before the radio drops them: no radio without a database
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
        MeshCoreEndpoint? endpoint = null;
        if (!string.Equals(_options.Connection, "auto", StringComparison.OrdinalIgnoreCase))
        {
            endpoint = _options.IsBridge ? new Bridge.BridgeRadioEndpoint(
                    bridges ?? throw new InvalidOperationException("MeshCore:Connection is bridge, but the bridge link isn't set up."), _options.WaitForBridge)
                : string.Equals(_options.Connection, SimulatorEndpoint.Name, StringComparison.OrdinalIgnoreCase)
                    ? new SimulatorEndpoint(_options.SimulatorMessageInterval)
                    : MeshCoreEndpoint.Parse(_options.Connection);
        }
        var description = endpoint?.ToString() ?? "USB (auto-detect)";
        var failures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (database is { IsReady: false })
            {
                radio.SetStatus(new RadioStatus(RadioState.WaitingToRetry, description, LastError: WaitingForDatabase));
                LogWaitingForDatabase(description);
                try
                {
                    await database.WhenReadyAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            radio.SetStatus(new RadioStatus(RadioState.Connecting, description));
            var outcome = await RunOnceAsync(endpoint, description, stoppingToken);
            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            if (outcome.DatabaseLost)
            {
                failures = 0;
                continue; // straight back to waiting for the database, then connect at once
            }
            failures = outcome.Stable ? 0 : failures + 1;
            var (state, delay) = outcome.TakenOver
                ? (RadioState.InUseElsewhere, _options.TakeoverBackoff)
                : (RadioState.WaitingToRetry, _options.ReconnectDelays[Math.Min(Math.Max(failures, 1), _options.ReconnectDelays.Length) - 1]);

            var next = time.GetUtcNow() + delay;
            radio.SetStatus(new RadioStatus(state, description, LastError: outcome.Error, NextAttempt: next));
            LogRetry(state, description, delay, outcome.Error);
            try
            {
                await Task.Delay(delay, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        radio.SetStatus(new RadioStatus(RadioState.Stopped, description));
    }

    private const string WaitingForDatabase = "Waiting for the database: the radio keeps its messages until they can be stored.";

    private sealed record Outcome(bool Stable, bool TakenOver, string? Error, bool DatabaseLost = false);

    private async Task<Outcome> RunOnceAsync(MeshCoreEndpoint? endpoint, string description, CancellationToken stoppingToken)
    {
        var clientOptions = new MeshCoreClientOptions { AppName = _options.AppName, TimeProvider = time };
        MeshCoreClient? client = null;
        var connectedAt = time.GetUtcNow();
        try
        {
            if (endpoint is null)
            {
                var candidates = CompanionLocator.Candidates(SerialPortDiscovery.GetPorts());
                var found = await new CompanionLocator(clientOptions, loggerFactory).FindAsync(candidates, stoppingToken);
                if (found is null)
                {
                    return new Outcome(false, false, "No companion radio found on USB.");
                }
                client = found.Client;
                description = found.Port.PortName;
            }
            else
            {
                client = new MeshCoreClient(TransportFactory(endpoint), clientOptions, loggerFactory.CreateLogger<MeshCoreClient>());
                await client.ConnectAsync(stoppingToken);
                if (endpoint is Bridge.BridgeRadioEndpoint)
                {
                    description = client.TransportDescription; // which bridge, and its radio
                }
            }

            var lost = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += (_, e) => lost.TrySetResult(e.Error);
            if (!client.IsConnected)
            {
                lost.TrySetResult(null); // Dropped between connect and subscribing.
            }
            connectedAt = time.GetUtcNow();
            await radio.AttachAsync(client, description, connectedAt, stoppingToken);

            // Stay here until the link drops, polling now and then in case a push was missed. If the database goes,
            // stay connected without storing anything, and catch up once it's back.
            using var poll = new PeriodicTimer(_options.PollInterval, time);
            var tick = poll.WaitForNextTickAsync(stoppingToken).AsTask();
            var databaseChanged = database?.WhenLostAsync(stoppingToken) ?? Task.Delay(Timeout.Infinite, stoppingToken);
            var holding = false;
            while (true)
            {
                var done = await Task.WhenAny(lost.Task, tick, databaseChanged);
                if (done == lost.Task)
                {
                    var error = await lost.Task;
                    return Classify(error, connectedAt);
                }
                if (done == databaseChanged)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    var ready = database!.IsReady;
                    if (!ready && !holding)
                    {
                        LogHoldingOn(description);
                    }
                    if (ready)
                    {
                        if (holding)
                        {
                            LogCatchingUp(description);
                        }
                        await StoreAsync(() => radio.CatchUpAsync(stoppingToken), description);
                    }
                    holding = !ready;
                    databaseChanged = ready ? database.WhenLostAsync(stoppingToken) : database.WhenReadyAsync(stoppingToken);
                    continue;
                }

                await tick; // Throws when stopping.
                if (database is not { IsReady: false })
                {
                    await StoreAsync(async () =>
                    {
                        await radio.ExpireAcksAsync(stoppingToken);
                        await radio.SyncMessagesAsync(stoppingToken);
                    }, description);
                }
                tick = poll.WaitForNextTickAsync(stoppingToken).AsTask();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return new Outcome(true, false, null);
        }
        catch (Exception ex) when (ex is MeshCoreException or IOException or SocketException or UnauthorizedAccessException or FormatException or TimeoutException)
        {
            return Classify(ex, connectedAt);
        }
        catch (Exception ex) when (database is { IsReady: false } && !stoppingToken.IsCancellationRequested)
        {
            // Storing failed because the database went away (the watch has marked it lost): wait for it.
            LogDatabaseFailed(description, ex.Message);
            return new Outcome(true, false, WaitingForDatabase, DatabaseLost: true);
        }
#pragma warning disable CA1031 // Anything else (a database error the watch is still checking, a bug) must not stop the API: retry.
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            LogUnexpected(ex, description);
            return new Outcome(false, false, ex.Message);
        }
        finally
        {
            if (client is not null)
            {
                radio.Detach(client);
                await client.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Runs work that stores what the radio sent. A database failure doesn't drop the radio: the database watch decides
    /// whether the database is gone, and until it's back nothing more is taken off the radio.
    /// </summary>
    private async Task StoreAsync(Func<Task> work, string description)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (IsDatabaseError(ex) || (database is { IsReady: false } && ex is not (OperationCanceledException or MeshCoreException)))
        {
            LogStoreFailed(description, ex.Message);
        }
    }

    private static bool IsDatabaseError(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Data.Common.DbException)
            {
                return true;
            }
        }
        return false;
    }

    private Outcome Classify(Exception? error, DateTimeOffset connectedAt)
    {
        var stable = time.GetUtcNow() - connectedAt >= _options.StableConnection;
        // A clean close from a WiFi radio means another client connected and took the radio over.
        var takenOver = error is EndOfStreamException
                        || error is MeshCoreDisconnectedException { InnerException: EndOfStreamException };
        var message = takenOver
            ? "The radio closed the connection; another app is probably connected to it."
            : error?.Message;
        return new Outcome(stable, takenOver, message);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Radio on {Endpoint}: waiting for the database before connecting; the radio keeps its messages until then")]
    private partial void LogWaitingForDatabase(string endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Radio on {Endpoint}: the database was lost; staying connected, but no messages are taken off the radio until it's back (delivery ticks are kept)")]
    private partial void LogHoldingOn(string endpoint);

    [LoggerMessage(Level = LogLevel.Information, Message = "Radio on {Endpoint}: the database is back; storing what was kept and fetching what the radio queued")]
    private partial void LogCatchingUp(string endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Radio on {Endpoint}: couldn't store what the radio sent ({Error}); tried again later")]
    private partial void LogStoreFailed(string endpoint, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Radio on {Endpoint}: couldn't store what the radio sent, the database is gone ({Error})")]
    private partial void LogDatabaseFailed(string endpoint, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Radio on {Endpoint}: unexpected error; reconnecting")]
    private partial void LogUnexpected(Exception ex, string endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Radio {State} on {Endpoint}; retrying in {Delay}. {Error}")]
    private partial void LogRetry(RadioState state, string endpoint, TimeSpan delay, string? error);
}
