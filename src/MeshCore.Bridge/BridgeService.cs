using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MeshCore.Bridge;

/// <summary>
/// Dials out to the API and keeps the link up: connects, runs a <see cref="LinkSession"/>, and after a drop waits
/// (1, 2, 5, 10, 30 s, then 30 s again) before the next attempt. Nothing listens on the network at the radio's site.
/// </summary>
public sealed partial class BridgeService(
    BridgeOptions options,
    CommandGuard guard,
    RadioConnector radio,
    BridgeStatus status,
    TimeProvider time,
    ILoggerFactory loggerFactory) : BackgroundService
{
    private readonly ILogger _logger = loggerFactory.CreateLogger<BridgeService>();

    /// <summary>Counts finished links, for tests.</summary>
    internal int LinksEnded { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var uri = options.LinkUri();
        LogStarting(options.DisplayName, radio.Description, uri, guard.Allowed.Any() ? string.Join(", ", guard.Allowed) : "none");
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            status.SetLink(LinkState.Connecting);
            var started = time.GetUtcNow();
            var reason = await RunOnceAsync(uri, stoppingToken);
            LinksEnded++;
            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            failures = time.GetUtcNow() - started >= options.StableLink ? 1 : failures + 1;
            var delay = options.ReconnectDelays[Math.Min(failures, options.ReconnectDelays.Length) - 1];
            status.SetLink(LinkState.WaitingToRetry, reason, time.GetUtcNow() + delay);
            LogRetry(reason, delay);
            try
            {
                await Task.Delay(delay, time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        status.SetLink(LinkState.Stopped);
    }

    private async Task<string> RunOnceAsync(Uri uri, CancellationToken stoppingToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization",
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BridgeOptions.Username}:{options.Api.Password}")));
        socket.Options.KeepAliveInterval = TimeSpan.Zero; // the link's own pings
        socket.Options.CollectHttpResponseDetails = true;
        var pin = new BridgeCertificatePin(options.Api.CertificateThumbprint);
        socket.Options.RemoteCertificateValidationCallback = pin.Validate;
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            connect.CancelAfter(options.ConnectTimeout);
            await socket.ConnectAsync(uri, connect.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return "Stopping.";
        }
        catch (Exception ex) when (BridgeCertificatePin.IsCertificateFailure(ex))
        {
            return pin.Explain(uri);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or HttpRequestException)
        {
            return socket.HttpStatusCode switch
            {
                HttpStatusCode.Unauthorized => "The API refused the bridge password (401). Give the bridge the API's: MeshCore.Bridge api-password.",
                HttpStatusCode.ServiceUnavailable => "The API has no bridge password yet (503). Run MeshCore.Api bridge-password there, then restart it.",
                HttpStatusCode.TooManyRequests => "The API is blocking this address after wrong passwords (429). Wait 5 minutes.",
                HttpStatusCode.Conflict => "The API already has a bridge connected (409).",
                HttpStatusCode.NotFound => $"The API has no bridge endpoint at {uri} (404).",
                0 when ex is OperationCanceledException => $"No answer from {uri} within {options.ConnectTimeout.TotalSeconds:0} s.",
                0 => $"Can't reach the API at {uri}: {ex.Message}",
                var code => $"The API answered {(int)code} {code}.",
            };
        }

        status.SetLink(LinkState.Connected);
        LogConnected(uri);
        await using var session = new LinkSession(socket, options, guard, radio, status, time, loggerFactory.CreateLogger<LinkSession>());
        return await session.RunAsync(stoppingToken);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Radio bridge '{Name}': radio {Radio}, API {Api}; dangerous commands allowed: {Allowed}")]
    private partial void LogStarting(string name, string radio, Uri api, string allowed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Linked to the API at {Api}")]
    private partial void LogConnected(Uri api);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No link to the API: {Reason} (next attempt in {Delay})")]
    private partial void LogRetry(string reason, TimeSpan delay);
}
