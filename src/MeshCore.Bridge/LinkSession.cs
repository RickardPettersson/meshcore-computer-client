using System.Net.WebSockets;
using MeshCore.Client.Transport;
using MeshCore.Link;
using Microsoft.Extensions.Logging;

namespace MeshCore.Bridge;

/// <summary>
/// One link to the API over a connected WebSocket: says hello, opens and closes the radio when the API asks, passes
/// frames both ways (refusing the dangerous commands), answers and sends pings. Ends when the link drops, and always
/// closes the radio then, so the API starts a clean session next time (docs/BRIDGE-PLAN.md §3).
/// </summary>
public sealed partial class LinkSession(
    WebSocket socket,
    BridgeOptions options,
    CommandGuard guard,
    RadioConnector radio,
    BridgeStatus status,
    TimeProvider time,
    ILogger logger) : IAsyncDisposable
{
    private readonly LinkChannel _link = new(socket, options.PingInterval, options.MissedPings, "the API", time);
    private readonly SemaphoreSlim _radioGate = new(1, 1);
    private ITransport? _transport;
    private Task? _pump;

    /// <summary>Runs until the link ends; returns why, for the log and the status.</summary>
    public async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        Post(new HelloMessage(LinkCodec.Version, BridgeVersion.Current, options.DisplayName, radio.Description));
        var handle = HandleIncomingAsync(cancellationToken);
        var reason = await _link.RunAsync(cancellationToken);
        try
        {
            await handle;
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        await CloseRadioAsync(report: false, LinkCloseReason.Requested, null);
        return cancellationToken.IsCancellationRequested ? "The bridge is stopping." : reason;
    }

    private async Task HandleIncomingAsync(CancellationToken cancellationToken)
    {
        await foreach (var message in _link.Incoming.ReadAllAsync(cancellationToken))
        {
            await HandleAsync(message, cancellationToken);
        }
    }

    private async Task HandleAsync(LinkMessage message, CancellationToken cancellationToken)
    {
        switch (message)
        {
            case OpenMessage:
                await OpenRadioAsync(cancellationToken);
                break;
            case CloseMessage:
                await CloseRadioAsync(report: true, LinkCloseReason.Requested, null);
                break;
            case FrameMessage frame:
                await ToRadioAsync(frame.Payload, cancellationToken);
                break;
            default:
                LogUnexpected(message.Type);
                break;
        }
    }

    private async Task OpenRadioAsync(CancellationToken cancellationToken)
    {
        await _radioGate.WaitAsync(cancellationToken);
        try
        {
            if (_transport is not null)
            {
                Post(new RadioStateMessage(LinkRadioState.Opened));
                return;
            }
            status.SetRadio(RadioLinkState.Opening);
            ITransport transport;
            try
            {
                transport = await radio.OpenAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or UnauthorizedAccessException
                                           or TimeoutException or InvalidOperationException or FormatException
                                           or Client.MeshCoreException)
            {
                LogRadioRefused(radio.Description, ex.Message);
                status.SetRadio(RadioLinkState.Closed, error: $"Radio: {ex.Message}");
                Post(new RadioStateMessage(LinkRadioState.Closed, LinkCloseReason.Refused, Truncate(ex.Message)));
                return;
            }
            _transport = transport;
            _pump = PumpFromRadioAsync(transport);
            status.SetRadio(RadioLinkState.Open, transport.Description);
            LogRadioOpened(transport.Description);
            Post(new RadioStateMessage(LinkRadioState.Opened));
        }
        finally
        {
            _radioGate.Release();
        }
    }

    private async Task ToRadioAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (guard.IsRefused(payload.Span, out var name))
        {
            // The command's name only, never the frame's contents.
            LogRefused(name, payload.Span[0]);
            Post(new RefusedMessage(payload.Span[0], name));
            return;
        }
        var transport = _transport;
        if (transport is null)
        {
            Post(new RadioStateMessage(LinkRadioState.Closed, LinkCloseReason.Error, "The radio isn't open."));
            return;
        }
        try
        {
            await transport.SendAsync(payload, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException or ObjectDisposedException)
        {
            await CloseRadioAsync(report: true, LinkCloseReason.Dropped, ex.Message, transport);
        }
    }

    /// <summary>Radio → API, each frame with the time the bridge got it. Reports the radio closed when its stream ends.</summary>
    private async Task PumpFromRadioAsync(ITransport transport)
    {
        await Task.Yield();
        LinkCloseReason reason;
        string? detail = null;
        try
        {
            await foreach (var frame in transport.Frames.ReadAllAsync())
            {
                if (frame.Length is > 0 and <= LinkCodec.MaxFrameBytes)
                {
                    Post(new FrameMessage(frame, time.GetUtcNow()));
                }
            }
            reason = LinkCloseReason.Dropped;
            detail = "The radio connection closed.";
        }
        catch (EndOfStreamException ex)
        {
            // A WiFi radio closes the connection cleanly when another client connects: taken over.
            reason = LinkCloseReason.TakenOver;
            detail = ex.Message;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            reason = LinkCloseReason.Dropped;
            detail = ex.Message;
        }
        await CloseRadioAsync(report: true, reason, detail, transport);
    }

    /// <param name="only">Close only if this is still the open transport (the pump and a failed send may race).</param>
    private async Task CloseRadioAsync(bool report, LinkCloseReason reason, string? detail, ITransport? only = null)
    {
        ITransport? transport;
        await _radioGate.WaitAsync();
        try
        {
            transport = _transport;
            if (transport is null || only is not null && !ReferenceEquals(transport, only))
            {
                if (report && only is null)
                {
                    Post(new RadioStateMessage(LinkRadioState.Closed, reason));
                }
                return;
            }
            _transport = null;
            await transport.DisposeAsync();
        }
        finally
        {
            _radioGate.Release();
        }

        var error = reason is LinkCloseReason.Requested ? null : $"Radio: {detail}";
        status.SetRadio(RadioLinkState.Closed, error: error);
        LogRadioClosed(transport.Description, reason, detail);
        if (report)
        {
            Post(new RadioStateMessage(LinkRadioState.Closed, reason, Truncate(detail ?? "")));
        }
    }

    private void Post(LinkMessage message) => _link.Post(message);

    /// <summary>Link texts are at most 255 bytes; keep details short.</summary>
    private static string Truncate(string text) => text.Length <= 100 ? text : text[..100];

    public async ValueTask DisposeAsync()
    {
        if (_pump is not null)
        {
            try
            {
                await _pump.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                // The radio didn't finish closing; the transport is disposed already.
            }
        }
        _radioGate.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Radio opened: {Radio}")]
    private partial void LogRadioOpened(string radio);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Radio {Radio} couldn't be opened: {Error}")]
    private partial void LogRadioRefused(string radio, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Radio closed: {Radio} ({Reason}) {Detail}")]
    private partial void LogRadioClosed(string radio, LinkCloseReason reason, string? detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused {Command} (command {Code}) from the API: turned off at the radio bridge. Allow it with Bridge:AllowCommands.")]
    private partial void LogRefused(string command, byte code);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ignored an unexpected {Type} message from the API")]
    private partial void LogUnexpected(LinkMessageType type);
}
