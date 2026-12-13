using System.Net.WebSockets;
using MeshCore.Link;
using MeshCore.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshCore.Bridge.Tests;

/// <summary>B-03: the bridge against a stand-in API endpoint, over real WebSockets on 127.0.0.1.</summary>
public sealed class BridgeTests : IAsyncLifetime
{
    private TestApi _api = null!;
    private readonly List<BridgeService> _bridges = [];

    public async Task InitializeAsync() => _api = await TestApi.StartAsync();

    public async Task DisposeAsync()
    {
        foreach (var bridge in _bridges)
        {
            await bridge.StopAsync(CancellationToken.None);
            bridge.Dispose();
        }
        await _api.DisposeAsync();
    }

    private BridgeOptions Options(string radio = "simulator", string password = TestApi.Password, params string[] allow) => new()
    {
        Radio = new() { Connection = radio, SimulatorMessageInterval = TimeSpan.FromHours(1) },
        ApiUrl = _api.Url,
        Api = new() { Password = password },
        Name = "Test bridge",
        AllowCommands = allow,
        ReconnectDelays = [TimeSpan.FromMilliseconds(100)],
    };

    private async Task<(BridgeService Bridge, BridgeStatus Status)> StartAsync(BridgeOptions options, RadioConnector? connector = null)
    {
        Assert.Empty(options.Validate());
        connector ??= new RadioConnector(options, NullLoggerFactory.Instance);
        var status = new BridgeStatus(null, options.LinkUri().ToString(), connector.Description, TimeProvider.System);
        var bridge = new BridgeService(options, new CommandGuard(options.AllowCommands), connector, status, TimeProvider.System, NullLoggerFactory.Instance);
        _bridges.Add(bridge);
        await bridge.StartAsync(CancellationToken.None);
        return (bridge, status);
    }

    [Fact]
    public async Task With_the_simulator_frames_pass_both_ways()
    {
        await StartAsync(Options());
        var link = await _api.NextLinkAsync();

        var hello = await link.ExpectAsync<HelloMessage>();
        Assert.Equal(LinkCodec.Version, hello.LinkVersion);
        Assert.Equal("Test bridge", hello.BridgeName);
        Assert.Equal("simulator", hello.Radio);

        await link.SendAsync(new OpenMessage());
        Assert.Equal(LinkRadioState.Opened, (await link.ExpectAsync<RadioStateMessage>()).State);

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await link.SendAsync(new FrameMessage(new byte[] { (byte)CommandCode.DeviceQuery, 3 }));
        var reply = await link.ExpectAsync<FrameMessage>();
        Assert.Equal((byte)ResponseCode.DeviceInfo, reply.Payload.Span[0]);
        Assert.NotNull(reply.ReceivedAt);
        Assert.InRange(reply.ReceivedAt!.Value, before, DateTimeOffset.UtcNow.AddSeconds(1));

        await link.SendAsync(new CloseMessage());
        var closed = await link.ExpectAsync<RadioStateMessage>();
        Assert.Equal((LinkRadioState.Closed, LinkCloseReason.Requested), (closed.State, closed.Reason));
        link.Done.TrySetResult();
    }

    [Theory]
    [InlineData(CommandCode.FactoryReset, "FactoryReset")]
    [InlineData(CommandCode.ExportPrivateKey, "ExportPrivateKey")]
    [InlineData(CommandCode.ImportPrivateKey, "ImportPrivateKey")]
    public async Task A_dangerous_command_is_refused_and_never_reaches_the_radio(CommandCode command, string name)
    {
        var options = Options("COM99");
        var connector = new FakeConnector(options);
        await StartAsync(options, connector);
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();
        await link.SendAsync(new OpenMessage());
        await link.ExpectAsync<RadioStateMessage>();
        Assert.True(connector.Radios.TryPeek(out var radio));

        await link.SendAsync(new FrameMessage(new byte[] { (byte)command, 0xAA, 0xBB }));
        var refused = await link.ExpectAsync<RefusedMessage>();
        Assert.Equal(((byte)command, name), (refused.Command, refused.Name));

        // An ordinary command after it still gets through, and the refused one never did.
        await link.SendAsync(new FrameMessage(new byte[] { (byte)CommandCode.GetBatteryAndStorage }));
        await WaitForAsync(() => !radio.Sent.IsEmpty);
        Assert.Equal([(byte)CommandCode.GetBatteryAndStorage], radio.Sent.Single());
        link.Done.TrySetResult();
    }

    [Fact]
    public async Task An_allowed_dangerous_command_reaches_the_radio()
    {
        var options = Options("COM99", allow: "factoryreset");
        var connector = new FakeConnector(options);
        await StartAsync(options, connector);
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();
        await link.SendAsync(new OpenMessage());
        await link.ExpectAsync<RadioStateMessage>();
        Assert.True(connector.Radios.TryPeek(out var radio));

        await link.SendAsync(new FrameMessage(new byte[] { (byte)CommandCode.FactoryReset }));
        await link.SendAsync(new FrameMessage(new byte[] { (byte)CommandCode.ExportPrivateKey }));
        var refused = await link.ExpectAsync<RefusedMessage>();
        Assert.Equal("ExportPrivateKey", refused.Name); // only the one not allowed
        await WaitForAsync(() => !radio.Sent.IsEmpty);
        Assert.Equal([(byte)CommandCode.FactoryReset], radio.Sent.Single());
        link.Done.TrySetResult();
    }

    [Fact]
    public async Task The_radio_dropping_or_being_taken_over_is_reported()
    {
        var options = Options("COM99");
        var connector = new FakeConnector(options);
        await StartAsync(options, connector);
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();

        await link.SendAsync(new OpenMessage());
        await link.ExpectAsync<RadioStateMessage>();
        connector.Radios.TryPeek(out var first);
        first!.Receive([0x80, 1, 2]);
        Assert.Equal([0x80, 1, 2], (await link.ExpectAsync<FrameMessage>()).Payload.ToArray());
        first.Drop(new EndOfStreamException("closed"));
        var takenOver = await link.ExpectAsync<RadioStateMessage>();
        Assert.Equal((LinkRadioState.Closed, LinkCloseReason.TakenOver), (takenOver.State, takenOver.Reason));
        Assert.True(first.Disposed);

        await link.SendAsync(new OpenMessage());
        await link.ExpectAsync<RadioStateMessage>();
        Assert.Equal(2, connector.Radios.Count);
        connector.Radios.Last().Drop(new IOException("Cable unplugged"));
        var dropped = await link.ExpectAsync<RadioStateMessage>();
        Assert.Equal((LinkCloseReason.Dropped, "Cable unplugged"), (dropped.Reason, dropped.Detail));
        link.Done.TrySetResult();
    }

    [Fact]
    public async Task A_radio_that_cant_be_reached_is_reported_as_refused()
    {
        var options = Options("COM99");
        var connector = new FakeConnector(options) { Fail = new IOException("Connection refused") };
        var (_, status) = await StartAsync(options, connector);
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();

        await link.SendAsync(new OpenMessage());
        var state = await link.ExpectAsync<RadioStateMessage>();
        Assert.Equal((LinkRadioState.Closed, LinkCloseReason.Refused, "Connection refused"), (state.State, state.Reason, state.Detail));
        Assert.Contains("Connection refused", status.Current.LastError, StringComparison.Ordinal);

        // A frame while the radio is closed isn't lost silently.
        await link.SendAsync(new FrameMessage(new byte[] { 1 }));
        Assert.Equal(LinkCloseReason.Error, (await link.ExpectAsync<RadioStateMessage>()).Reason);
        link.Done.TrySetResult();
    }

    [Fact]
    public async Task When_the_link_drops_the_radio_closes_and_the_bridge_dials_again()
    {
        var options = Options("COM99");
        var connector = new FakeConnector(options);
        var (_, status) = await StartAsync(options, connector);
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();
        await link.SendAsync(new OpenMessage());
        await link.ExpectAsync<RadioStateMessage>();
        Assert.Equal(RadioLinkState.Open, status.Current.Radio);

        link.Socket.Abort();
        link.Done.TrySetResult();

        var again = await _api.NextLinkAsync();
        await again.ExpectAsync<HelloMessage>();
        Assert.True(connector.Radios.Single().Disposed);
        Assert.Equal(RadioLinkState.Closed, status.Current.Radio);
        Assert.Equal(LinkState.Connected, status.Current.Link);
        again.Done.TrySetResult();
    }

    [Fact]
    public async Task Pings_are_answered_and_a_silent_api_is_dropped()
    {
        var options = Options("COM99");
        options.PingInterval = TimeSpan.FromMilliseconds(200);
        options.MissedPings = 3;
        var (bridge, status) = await StartAsync(options, new FakeConnector(options));
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        status.Changed += (_, s) => errors.Enqueue(s.LastError ?? "");
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();

        await link.SendAsync(new PingMessage(77));
        Assert.Equal(77UL, (await link.ExpectAsync<PongMessage>()).Id);

        // The bridge pings too; this test never answers, so after 3 intervals the bridge ends the link.
        var ping = await link.ExpectAsync<PingMessage>();
        Assert.True(ping.Id >= 1);
        LinkMessage? message;
        do
        {
            message = await link.ReceiveAsync(TimeSpan.FromSeconds(5));
        }
        while (message is not null);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, link.Socket.CloseStatus);
        Assert.Contains("didn't answer 3 pings", link.Socket.CloseStatusDescription, StringComparison.Ordinal);
        link.Done.TrySetResult();
        await WaitForAsync(() => bridge.LinksEnded >= 1);
        Assert.Contains(errors, e => e.Contains("didn't answer 3 pings", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(new byte[] { 0x7E })]                         // unknown type
    [InlineData(new byte[] { 0x01, 0x09, 0x00, 0, 0, 0 })]    // a hello from a newer API
    public async Task A_message_the_bridge_cant_read_ends_the_link(byte[] bad)
    {
        var options = Options("COM99");
        var connector = new FakeConnector(options);
        await StartAsync(options, connector);
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();
        await link.SendAsync(new OpenMessage());
        await link.ExpectAsync<RadioStateMessage>();

        await link.SendRawAsync(bad);
        while (await link.ReceiveAsync() is not null)
        {
        }
        Assert.Equal(WebSocketCloseStatus.ProtocolError, link.Socket.CloseStatus);
        await WaitForAsync(() => connector.Radios.Single().Disposed);
        link.Done.TrySetResult();
    }

    [Fact]
    public async Task An_oversized_message_ends_the_link()
    {
        var options = Options("COM99");
        await StartAsync(options, new FakeConnector(options));
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();

        var huge = new byte[LinkCodec.MaxMessageBytes + 500];
        huge[0] = (byte)LinkMessageType.Frame;
        await link.SendRawAsync(huge);
        while (await link.ReceiveAsync() is not null)
        {
        }
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, link.Socket.CloseStatus);
        link.Done.TrySetResult();
    }

    [Fact]
    public async Task Stopping_the_bridge_closes_the_link_properly_and_the_radio()
    {
        var options = Options("COM99");
        var connector = new FakeConnector(options);
        var (bridge, status) = await StartAsync(options, connector);
        var link = await _api.NextLinkAsync();
        await link.ExpectAsync<HelloMessage>();
        await link.SendAsync(new OpenMessage());
        await link.ExpectAsync<RadioStateMessage>();

        var stopping = bridge.StopAsync(CancellationToken.None);
        while (await link.ReceiveAsync() is not null)
        {
        }
        Assert.Equal(WebSocketCloseStatus.NormalClosure, link.Socket.CloseStatus);
        Assert.Equal("Stopping.", link.Socket.CloseStatusDescription);
        await link.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        link.Done.TrySetResult();
        await stopping;
        Assert.True(connector.Radios.Single().Disposed);
        Assert.Equal(LinkState.Stopped, status.Current.Link);
    }

    [Fact]
    public async Task A_wrong_password_is_reported_and_retried()
    {
        var (bridge, status) = await StartAsync(Options(password: "wrong-password-0123456789abcdef-0123"));

        await WaitForAsync(() => bridge.LinksEnded >= 2);
        Assert.Equal(LinkState.WaitingToRetry, status.Current.Link);
        Assert.Contains("refused the bridge password (401)", status.Current.LastError, StringComparison.Ordinal);
        Assert.True(_api.Refusals >= 2);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting.");
            await Task.Delay(20);
        }
    }
}
