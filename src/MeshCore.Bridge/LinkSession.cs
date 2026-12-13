using System.Net.WebSockets;
using System.Threading.Channels;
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
    private readonly Channel<LinkMessage> _outbox = Channel.CreateUnbounded<LinkMessage>(new() { SingleReader = true });
    private readonly SemaphoreSlim _radioGate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private ITransport? _transport;
    private Task? _pump;
    private WebSocketCloseStatus _closeStatus = WebSocketCloseStatus.NormalClosure;
    private long _lastPongTicks;
    private ulong _pingId;

    /// <summary>Runs until the link ends; returns why, for the log and the status.</summary>
    /// <remarks>
    /// Cancelling a pending WebSocket receive or send aborts the socket, so the loops aren't cancelled to end the link:
    /// the sends drain, the bridge sends its close, and the receive loop ends when the API's close arrives.
    /// </remarks>
    public async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        using var stopPings = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        _lastPongTicks = time.GetTimestamp();
        Post(new HelloMessage(LinkCodec.Version, BridgeVersion.Current, options.DisplayName, radio.Description));

        var receive = ReceiveLoopAsync(cancellationToken);
        var send = SendLoopAsync(cancellationToken);
        var ping = PingLoopAsync(stopPings.Token);
        var first = await Task.WhenAny(receive, send, ping);
        string reason;
        try
        {
            reason = await first;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            reason = "The bridge is stopping.";
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
        {
            reason = $"The link dropped: {ex.Message}";
        }

        await stopPings.CancelAsync();
        await CloseRadioAsync(report: false, LinkCloseReason.Requested, null);
        _outbox.Writer.TryComplete();
        await QuietlyAsync(send, TimeSpan.FromSeconds(2));
        await CloseSocketAsync(reason);
        if (!await QuietlyAsync(receive, TimeSpan.FromSeconds(2)))
        {
            socket.Abort();
            await QuietlyAsync(receive, TimeSpan.FromSeconds(1));
        }
        await QuietlyAsync(ping, TimeSpan.FromSeconds(1));
        return reason;
    }

    /// <summary>Waits for a loop that is ending anyway; false if it didn't end in time.</summary>
    private static async Task<bool> QuietlyAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Ended with the link.
        }
        return true;
    }

    private async Task<string> ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[LinkCodec.MaxMessageBytes];
        while (true)
        {
            var count = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                if (count == buffer.Length)
                {
                    return EndWith(WebSocketCloseStatus.MessageTooBig, $"The API sent a message larger than {LinkCodec.MaxMessageBytes} bytes.");
                }
                result = await socket.ReceiveAsync(buffer.AsMemory(count), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return $"The API closed the link{(string.IsNullOrEmpty(socket.CloseStatusDescription) ? "." : $": {socket.CloseStatusDescription}")}";
                }
                count += result.Count;
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Binary)
            {
                return EndWith(WebSocketCloseStatus.InvalidMessageType, "The API sent a text message; the link carries binary messages only.");
            }
            if (!LinkCodec.TryDecode(buffer.AsSpan(0, count), out var message, out var error, out var detail))
            {
                return EndWith(WebSocketCloseStatus.ProtocolError, $"The API sent a message the bridge can't read ({error}): {detail}");
            }
            await HandleAsync(message!, cancellationToken);
        }
    }

    /// <summary>Ends the link with this close status, sent once the outgoing messages are done.</summary>
    private string EndWith(WebSocketCloseStatus closeStatus, string reason)
    {
        _closeStatus = closeStatus;
        return reason;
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
            case PingMessage ping:
                Post(new PongMessage(ping.Id));
                break;
            case PongMessage:
                Interlocked.Exchange(ref _lastPongTicks, time.GetTimestamp());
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

    private async Task<string> SendLoopAsync(CancellationToken cancellationToken)
    {
        await foreach (var message in _outbox.Reader.ReadAllAsync(cancellationToken))
        {
            await socket.SendAsync(LinkCodec.Encode(message), WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
        }
        return "The bridge stopped sending.";
    }

    private async Task<string> PingLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.PingInterval, time);
        var limit = options.PingInterval * options.MissedPings;
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (time.GetElapsedTime(Interlocked.Read(ref _lastPongTicks)) > limit)
            {
                return $"The API didn't answer {options.MissedPings} pings.";
            }
            Post(new PingMessage(++_pingId));
        }
        return "Stopped.";
    }

    private void Post(LinkMessage message) => _outbox.Writer.TryWrite(message);

    private async Task CloseSocketAsync(string reason)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(_closeStatus, Truncate(reason), timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Gone already.
        }
    }

    /// <summary>WebSocket close reasons are at most 123 bytes; link texts at most 255.</summary>
    private static string Truncate(string text) => text.Length <= 100 ? text : text[..100];

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _outbox.Writer.TryComplete();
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
        _stop.Dispose();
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
