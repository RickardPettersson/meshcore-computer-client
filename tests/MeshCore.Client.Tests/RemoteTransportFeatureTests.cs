using System.Threading.Channels;
using MeshCore.Client.Transport;
using MeshCore.Protocol;

namespace MeshCore.Client.Tests;

/// <summary>B-05: a transport with a link in front of the radio (the radio bridge) adds its delay and may refuse commands.</summary>
public class RemoteTransportFeatureTests
{
    private static readonly byte[] Battery = FakeRadio.Concat([0x0C, 0xAC, 0x0F], FakeRadio.U32(12), FakeRadio.U32(3000));

    /// <summary>Delays the radio's answer to the battery command, may refuse the private key export, and reports a link delay.</summary>
    private sealed class BridgedRadio(FakeRadio inner, TimeSpan lag, TimeSpan extraDelay) : ITransport, ITransportLatency, ICommandRefusingTransport
    {
        public string Description => "bridged";

        public ChannelReader<byte[]> Frames => inner.Frames;

        public TimeSpan ExtraDelay => extraDelay;

        public event EventHandler<CommandRefusedEventArgs>? CommandRefused;

        public Task OpenAsync(CancellationToken cancellationToken = default) => inner.OpenAsync(cancellationToken);

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            var copy = payload.ToArray();
            switch ((CommandCode)copy[0])
            {
                case CommandCode.GetBatteryAndStorage:
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(lag);
                        await inner.SendAsync(copy);
                    }, CancellationToken.None);
                    return ValueTask.CompletedTask;
                case CommandCode.ExportPrivateKey:
                    _ = Task.Run(() => CommandRefused?.Invoke(this, new CommandRefusedEventArgs(CommandCode.ExportPrivateKey, "ExportPrivateKey")), CancellationToken.None);
                    return ValueTask.CompletedTask;
                default:
                    return inner.SendAsync(copy, cancellationToken);
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private static async Task<MeshCoreClient> ConnectAsync(TimeSpan extraDelay)
    {
        var radio = new FakeRadio().WithHandshake().On(0x14, Battery);
        var client = new MeshCoreClient(new BridgedRadio(radio, TimeSpan.FromMilliseconds(700), extraDelay),
            new MeshCoreClientOptions { CommandTimeout = TimeSpan.FromMilliseconds(400), SyncDeviceClock = false });
        await client.ConnectAsync();
        return client;
    }

    [Fact]
    public async Task The_links_delay_is_added_to_the_timeout()
    {
        await using var slowLink = await ConnectAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(12u, (await slowLink.GetBatteryAndStorageAsync()).StorageUsedKb);

        await using var unknownDelay = await ConnectAsync(TimeSpan.Zero);
        await Assert.ThrowsAsync<MeshCoreTimeoutException>(() => unknownDelay.GetBatteryAndStorageAsync());
    }

    [Fact]
    public async Task A_refused_command_fails_at_once_with_its_own_error()
    {
        await using var client = await ConnectAsync(TimeSpan.Zero);

        var refused = await Assert.ThrowsAsync<MeshCoreRefusedException>(() => client.ExportPrivateKeyAsync());
        Assert.Equal((CommandCode.ExportPrivateKey, "ExportPrivateKey"), (refused.Command, refused.Name));
        Assert.Contains("turned off at the radio bridge", refused.Message, StringComparison.Ordinal);
        Assert.True(client.IsConnected);
    }
}
