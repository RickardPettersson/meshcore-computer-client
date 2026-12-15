using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace MeshCore.Link.Tests;

/// <summary>
/// How a link ends, repeated many times over real WebSockets on loopback: the two races behind the flaky bridge tests
/// (CI #162, #154). Each round is a few milliseconds.
/// </summary>
public sealed class LinkChannelTests
{
    private const int Rounds = 500;

    [Fact]
    public async Task Stopping_always_closes_the_link_as_stopping()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var (near, far) = await PairAsync();
            using (near)
            using (far)
            {
                // Pings every millisecond, so the ping loop is always busy when stopping cancels.
                var link = new LinkChannel(near, TimeSpan.FromMilliseconds(1), 1000, "the API");
                using var stop = new CancellationTokenSource();
                var run = link.RunAsync(stop.Token);
                await stop.CancelAsync();

                var (status, description) = await CloseSeenByAsync(far);
                Assert.Equal("Stopping.", await EndAsync(run, near, far));
                Assert.Equal(WebSocketCloseStatus.NormalClosure, status);
                Assert.Equal("Stopping.", description);
            }
        }
    }

    [Fact]
    public async Task The_close_status_given_to_end_is_the_one_sent()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var (near, far) = await PairAsync();
            using (near)
            using (far)
            {
                var link = new LinkChannel(near, TimeSpan.FromHours(1), 3, "the bridge");
                var run = link.RunAsync(CancellationToken.None);
                link.End("No hello from the bridge.", WebSocketCloseStatus.PolicyViolation);
                link.End("Too late.", WebSocketCloseStatus.InternalServerError); // only the first end counts

                var (status, description) = await CloseSeenByAsync(far);
                Assert.Equal("No hello from the bridge.", await EndAsync(run, near, far));
                Assert.Equal(WebSocketCloseStatus.PolicyViolation, status);
                Assert.Equal("No hello from the bridge.", description);
            }
        }
    }

    /// <summary>
    /// Answers the close and lets the link finish. The far side is a client, and a client waits up to a second for the
    /// server to drop the connection after the close: so the near side (the server) is disposed before that wait.
    /// </summary>
    private static async Task<string> EndAsync(Task<string> run, WebSocket near, WebSocket far)
    {
        var answer = far.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        var reason = await run.WaitAsync(TimeSpan.FromSeconds(10));
        near.Dispose();
        try
        {
            await answer;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            // The connection went first.
        }
        return reason;
    }

    /// <summary>Reads on the far side until the close arrives.</summary>
    private static async Task<(WebSocketCloseStatus? Status, string? Description)> CloseSeenByAsync(WebSocket far)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[LinkCodec.MaxMessageBytes];
        while (true)
        {
            var result = await far.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return (far.CloseStatus, far.CloseStatusDescription);
            }
        }
    }

    /// <summary>Two connected WebSockets over a loopback TCP connection.</summary>
    private static async Task<(WebSocket Near, WebSocket Far)> PairAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        var connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var server = await listener.AcceptTcpClientAsync();
        await connect;
        var near = WebSocket.CreateFromStream(server.GetStream(), new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
        var far = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.Zero });
        return (near, far);
    }
}
