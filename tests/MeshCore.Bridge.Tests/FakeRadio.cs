using System.Collections.Concurrent;
using System.Threading.Channels;
using MeshCore.Client.Transport;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshCore.Bridge.Tests;

/// <summary>A radio the test controls: records what reaches it, sends what the test writes.</summary>
public sealed class FakeRadio : ITransport
{
    private readonly Channel<byte[]> _frames = Channel.CreateUnbounded<byte[]>();

    public string Description => "fake-radio";

    public ConcurrentQueue<byte[]> Sent { get; } = new();

    public bool Opened { get; private set; }

    public bool Disposed { get; private set; }

    public ChannelReader<byte[]> Frames => _frames.Reader;

    public Task OpenAsync(CancellationToken cancellationToken = default)
    {
        Opened = true;
        return Task.CompletedTask;
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        Sent.Enqueue(payload.ToArray());
        return ValueTask.CompletedTask;
    }

    public void Receive(byte[] frame) => _frames.Writer.TryWrite(frame);

    public void Drop(Exception? error) => _frames.Writer.TryComplete(error);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        _frames.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Hands out <see cref="FakeRadio"/>s (or fails), so the test sees every radio the bridge opened.</summary>
public sealed class FakeConnector(BridgeOptions options) : RadioConnector(options, NullLoggerFactory.Instance)
{
    public ConcurrentQueue<FakeRadio> Radios { get; } = new();

    public Exception? Fail { get; set; }

    public override string Description => "fake-radio";

    public override Task<ITransport> OpenAsync(CancellationToken cancellationToken)
    {
        if (Fail is not null)
        {
            return Task.FromException<ITransport>(Fail);
        }
        var radio = new FakeRadio();
        Radios.Enqueue(radio);
        radio.OpenAsync(cancellationToken);
        return Task.FromResult<ITransport>(radio);
    }
}
