using System.Threading.Channels;
using MeshCore.Client.Transport;
using MeshCore.Link;
using MeshCore.Protocol;

namespace MeshCore.Api.Bridge;

/// <summary>
/// <c>MeshCore:Connection = bridge</c>: the radio at the far end of the radio bridge's link (docs/BRIDGE-PLAN.md §2).
/// Everything above the transport (handshake, reconnects, takeover backoff, sync, route map) works as with TCP.
/// </summary>
public sealed record BridgeRadioEndpoint(BridgeLinkHost Host, TimeSpan WaitForBridge) : MeshCoreEndpoint
{
    public const string Name = "bridge";

    public override ITransport CreateTransport(ILoggerFactory? loggerFactory = null) => new RemoteTransport(Host, WaitForBridge);

    public override string ToString() => "radio bridge";
}

/// <summary>
/// One radio session through the bridge: <see cref="OpenAsync"/> asks the bridge to open the radio, frames pass both
/// ways, and the session ends when the bridge reports the radio closed or the link drops: the frame stream then
/// completes with the error, exactly as a TCP connection's would (a radio taken over by another app ends with
/// <see cref="EndOfStreamException"/>, as with TCP). A command the bridge refuses is reported through
/// <see cref="CommandRefused"/>, so it fails with its own clear error instead of a timeout.
/// </summary>
public sealed class RemoteTransport(BridgeLinkHost host, TimeSpan waitForBridge) : ITransport, ITransportLatency, ICommandRefusingTransport
{
    /// <summary>How long the bridge has to answer "open the radio" (it may be finding a USB radio).</summary>
    public static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(30);

    private readonly Channel<byte[]> _frames = Channel.CreateUnbounded<byte[]>(new() { SingleWriter = true });
    private readonly CancellationTokenSource _stop = new();
    private BridgeConnection? _connection;
    private Task? _pump;
    private int _disposed;

    public string Description => _connection is { } c ? $"bridge '{c.Hello.BridgeName}' ({c.Hello.Radio})" : "radio bridge";

    public ChannelReader<byte[]> Frames => _frames.Reader;

    public TimeSpan ExtraDelay => _connection?.Link.RoundTrip ?? TimeSpan.Zero;

    public event EventHandler<CommandRefusedEventArgs>? CommandRefused;

    public async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = host.Current ?? await host.WaitForBridgeAsync(waitForBridge, cancellationToken)
            ?? throw new IOException("No radio bridge is connected. Start MeshCore.Bridge next to the radio, with this API's address and the bridge password.");
        _connection = connection;
        var link = connection.Link;
        if (!link.Post(new OpenMessage()))
        {
            throw new IOException("The link to the radio bridge just closed.");
        }

        // The answer to "open". A "closed (requested)" left over from the previous session is skipped, as are its frames.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        timeout.CancelAfter(OpenTimeout + ExtraDelay);
        try
        {
            while (true)
            {
                var message = await link.Incoming.ReadAsync(timeout.Token);
                switch (message)
                {
                    case RadioStateMessage { State: LinkRadioState.Opened }:
                        _pump = PumpAsync(connection, _stop.Token);
                        return;
                    case RadioStateMessage { Reason: LinkCloseReason.Requested }:
                        continue;
                    case RadioStateMessage closed:
                        throw Closed(closed, connection);
                    default:
                        continue;
                }
            }
        }
        catch (ChannelClosedException)
        {
            throw new IOException("The link to the radio bridge dropped.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The radio bridge didn't open the radio within {OpenTimeout.TotalSeconds:0} s.");
        }
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (_connection is not { } connection || _frames.Reader.Completion.IsCompleted || !connection.Link.Post(new FrameMessage(payload.ToArray())))
        {
            throw new IOException("The radio isn't open through the bridge.");
        }
        return ValueTask.CompletedTask;
    }

    private async Task PumpAsync(BridgeConnection connection, CancellationToken stop)
    {
        Exception? end = null;
        try
        {
            await foreach (var message in connection.Link.Incoming.ReadAllAsync(stop))
            {
                switch (message)
                {
                    case FrameMessage frame:
                        _frames.Writer.TryWrite(frame.Payload.ToArray());
                        break;
                    case RefusedMessage refused:
                        CommandRefused?.Invoke(this, new CommandRefusedEventArgs((CommandCode)refused.Command, refused.Name));
                        break;
                    case RadioStateMessage { State: LinkRadioState.Closed } closed:
                        end = Closed(closed, connection);
                        return;
                }
            }
            end = new IOException($"The link to radio bridge '{connection.Hello.BridgeName}' dropped.");
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
        finally
        {
            _frames.Writer.TryComplete(end);
        }
    }

    private static IOException Closed(RadioStateMessage closed, BridgeConnection connection)
    {
        var detail = string.IsNullOrEmpty(closed.Detail) ? "" : $": {closed.Detail}";
        var where = $"radio bridge '{connection.Hello.BridgeName}' ({connection.Hello.Radio})";
        return closed.Reason switch
        {
            // As with TCP: a clean close from a WiFi radio means another app took it over.
            LinkCloseReason.TakenOver => new EndOfStreamException($"The radio at {where} closed the connection{detail}"),
            LinkCloseReason.Refused => new IOException($"The {where} couldn't open the radio{detail}"),
            _ => new IOException($"The radio connection at {where} closed ({closed.Reason}){detail}"),
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }
        // Close the radio at the bridge if this session still holds it (the link may be gone already).
        if (_connection is { } connection && !_frames.Reader.Completion.IsCompleted && ReferenceEquals(host.Current, connection))
        {
            connection.Link.Post(new CloseMessage());
        }
        await _stop.CancelAsync();
        if (_pump is not null)
        {
            await _pump;
        }
        _frames.Writer.TryComplete();
        _stop.Dispose();
    }
}
