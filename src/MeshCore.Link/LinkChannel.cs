using System.Net.WebSockets;
using System.Threading.Channels;

namespace MeshCore.Link;

/// <summary>
/// One end of the link over a connected WebSocket, used by both the bridge and the API: reads and checks messages
/// (one binary message each, at most <see cref="LinkCodec.MaxMessageBytes"/>), sends them in order, answers pings,
/// sends its own and measures the round trip, and ends the link cleanly.
/// </summary>
/// <remarks>
/// Cancelling a pending WebSocket receive or send aborts the socket without a close, so the link isn't ended by
/// cancelling the loops: the sends drain, this side sends its close, and the receive loop ends when the other side's
/// close arrives (or after 2 s, when the socket is aborted).
/// </remarks>
public sealed class LinkChannel
{
    private readonly WebSocket _socket;
    private readonly TimeSpan _pingInterval;
    private readonly int _missedPings;
    private readonly string _peer;
    private readonly TimeProvider _time;
    private readonly Channel<LinkMessage> _outbox = Channel.CreateUnbounded<LinkMessage>(new() { SingleReader = true });
    private readonly Channel<LinkMessage> _incoming = Channel.CreateUnbounded<LinkMessage>(new() { SingleWriter = true });
    private readonly TaskCompletionSource<string> _endRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, long> _pingsSent = new();
    private WebSocketCloseStatus _closeStatus = WebSocketCloseStatus.NormalClosure;
    private int _ending;
    private long _lastPongTicks;
    private long _roundTripTicks = -1;
    private ulong _pingId;

    /// <param name="peer">The other side, for the reasons given: "the API" or "the bridge".</param>
    public LinkChannel(WebSocket socket, TimeSpan pingInterval, int missedPings, string peer, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pingInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(missedPings, 1);
        _socket = socket;
        _pingInterval = pingInterval;
        _missedPings = missedPings;
        _peer = peer;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Every message from the other side except pings and pongs, in order. Completes when the link ends.</summary>
    public ChannelReader<LinkMessage> Incoming => _incoming.Reader;

    /// <summary>The last measured round trip (ping to pong), or null before the first pong.</summary>
    public TimeSpan? RoundTrip => Interlocked.Read(ref _roundTripTicks) is var t and >= 0 ? TimeSpan.FromTicks(t) : null;

    /// <summary>Queues a message; false once the link has ended.</summary>
    public bool Post(LinkMessage message) => _outbox.Writer.TryWrite(message);

    /// <summary>Asks the link to end with this reason and close status (sent after the queued messages).</summary>
    public void End(string reason, WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure)
    {
        // The status first: once the end is requested, RunAsync may send the close at once (on another thread).
        if (Interlocked.Exchange(ref _ending, 1) == 0)
        {
            _closeStatus = status;
            _endRequested.TrySetResult(reason);
        }
    }

    /// <summary>Runs until the link ends; returns why, for the log and the status.</summary>
    /// <param name="cancellationToken">Stopping: ends the link with a proper close (the loops themselves aren't cancelled).</param>
    public async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        // Not linked to cancellationToken: stopping must end the link through End("Stopping."), not by cancelling the ping
        // loop, which would race it and end the link as "dropped".
        using var stopPings = new CancellationTokenSource();
        using var stopping = cancellationToken.Register(() => End("Stopping."));
        _lastPongTicks = _time.GetTimestamp();
        var receive = ReceiveLoopAsync(CancellationToken.None);
        var send = SendLoopAsync(CancellationToken.None);
        var ping = PingLoopAsync(stopPings.Token);
        var first = await Task.WhenAny(receive, send, ping, _endRequested.Task).ConfigureAwait(false);
        string reason;
        try
        {
            reason = await first.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            reason = $"The link dropped: {ex.Message}";
        }

        await stopPings.CancelAsync().ConfigureAwait(false);
        _outbox.Writer.TryComplete();
        await QuietlyAsync(send, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await CloseAsync(reason).ConfigureAwait(false);
        if (!await QuietlyAsync(receive, TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            _socket.Abort();
            await QuietlyAsync(receive, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        await QuietlyAsync(ping, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        _incoming.Writer.TryComplete();
        return reason;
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
                    return EndWith(WebSocketCloseStatus.MessageTooBig, $"{Peer} sent a message larger than {LinkCodec.MaxMessageBytes} bytes.");
                }
                result = await _socket.ReceiveAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return $"{Peer} closed the link{(string.IsNullOrEmpty(_socket.CloseStatusDescription) ? "." : $": {_socket.CloseStatusDescription}")}";
                }
                count += result.Count;
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Binary)
            {
                return EndWith(WebSocketCloseStatus.InvalidMessageType, $"{Peer} sent a text message; the link carries binary messages only.");
            }
            if (!LinkCodec.TryDecode(buffer.AsSpan(0, count), out var message, out var error, out var detail))
            {
                return EndWith(WebSocketCloseStatus.ProtocolError, $"{Peer} sent a message this side can't read ({error}): {detail}");
            }
            switch (message)
            {
                case PingMessage ping:
                    Post(new PongMessage(ping.Id));
                    break;
                case PongMessage pong:
                    Interlocked.Exchange(ref _lastPongTicks, _time.GetTimestamp());
                    if (_pingsSent.TryRemove(pong.Id, out var sent))
                    {
                        Interlocked.Exchange(ref _roundTripTicks, _time.GetElapsedTime(sent).Ticks);
                    }
                    break;
                default:
                    _incoming.Writer.TryWrite(message!);
                    break;
            }
        }
    }

    private string EndWith(WebSocketCloseStatus status, string reason)
    {
        _closeStatus = status;
        return reason;
    }

    private async Task<string> SendLoopAsync(CancellationToken cancellationToken)
    {
        await foreach (var message in _outbox.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            await _socket.SendAsync(LinkCodec.Encode(message), WebSocketMessageType.Binary, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        return "Stopped sending.";
    }

    private async Task<string> PingLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_pingInterval, _time);
        var limit = _pingInterval * _missedPings;
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_time.GetElapsedTime(Interlocked.Read(ref _lastPongTicks)) > limit)
            {
                return $"{Peer} didn't answer {_missedPings} pings.";
            }
            var id = ++_pingId;
            _pingsSent[id] = _time.GetTimestamp();
            foreach (var old in _pingsSent.Keys.Where(k => k + 10 < id))
            {
                _pingsSent.TryRemove(old, out _);
            }
            Post(new PingMessage(id));
        }
        return "Stopped.";
    }

    private async Task CloseAsync(string reason)
    {
        if (_socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _socket.CloseOutputAsync(_closeStatus, Truncate(reason), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Gone already.
        }
    }

    private static async Task<bool> QuietlyAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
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

    private string Peer => _peer.Length > 0 ? char.ToUpperInvariant(_peer[0]) + _peer[1..] : "The other side";

    /// <summary>WebSocket close reasons are at most 123 UTF-8 bytes.</summary>
    internal static string Truncate(string text)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(text) <= 123)
        {
            return text;
        }
        var cut = text[..Math.Min(text.Length, 120)];
        while (System.Text.Encoding.UTF8.GetByteCount(cut) > 120)
        {
            cut = cut[..^1];
        }
        return cut;
    }
}
