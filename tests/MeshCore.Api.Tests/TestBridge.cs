using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using MeshCore.Api.Bridge;
using MeshCore.Bridge;
using MeshCore.Client.Transport;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshCore.Api.Tests;

/// <summary>
/// B-05: puts the test radio behind a real radio bridge. The bridge's own link code (<see cref="LinkSession"/>) and the
/// API's (<see cref="BridgeLinkHost"/>) talk over a WebSocket on a loopback TCP connection, and the API reaches the radio
/// through <see cref="RemoteTransport"/>. Set <c>MESHCORE_TESTS_VIA_BRIDGE=1</c> to run every API and website test this way.
/// </summary>
internal sealed class TestBridge : IAsyncDisposable
{
    public const string EnvironmentVariable = "MESHCORE_TESTS_VIA_BRIDGE";

    /// <summary>The commands a bridge refuses by default: allowed here so the whole suite runs unchanged.</summary>
    public static readonly string[] AllDangerousCommands = ["FactoryReset", "ExportPrivateKey", "ImportPrivateKey"];

    private readonly CancellationTokenSource _stop = new();
    private readonly List<IDisposable> _owned = [];
    private Task? _apiSide, _bridgeSide;
    private int _disposed;

    public static bool FromEnvironment => Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";

    public static async Task<TestBridge> StartAsync(BridgeLinkHost host, Func<ITransport> radio, string[] allowCommands)
    {
        var bridge = new TestBridge();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        var connecting = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var server = await listener.AcceptTcpClientAsync();
        await connecting;
        bridge._owned.AddRange([client, server]);

        var apiSocket = WebSocket.CreateFromStream(server.GetStream(), new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
        var bridgeSocket = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.Zero });
        bridge._owned.AddRange([apiSocket, bridgeSocket]);

        if (!host.TryReserve(IPAddress.Loopback, out _))
        {
            throw new InvalidOperationException("A bridge is already linked.");
        }
        bridge._apiSide = host.RunAsync(apiSocket, IPAddress.Loopback, bridge._stop.Token);

        var options = new BridgeOptions { Name = "Test bridge", AllowCommands = allowCommands, Api = new() { Password = "unused" } };
        var connector = new Connector(options, radio);
        var session = new LinkSession(bridgeSocket, options, new CommandGuard(allowCommands), connector,
            new BridgeStatus(null, "ws://test", connector.Description, TimeProvider.System), TimeProvider.System, NullLogger.Instance);
        bridge._bridgeSide = RunAndDisposeAsync(session, bridge._stop.Token);
        return bridge;
    }

    private static async Task RunAndDisposeAsync(LinkSession session, CancellationToken stop)
    {
        await using (session)
        {
            await session.RunAsync(stop);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }
        await _stop.CancelAsync();
        foreach (var side in new[] { _bridgeSide, _apiSide })
        {
            if (side is not null)
            {
                try
                {
                    await side.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or WebSocketException or IOException)
                {
                    // Ending anyway.
                }
            }
        }
        foreach (var owned in _owned)
        {
            owned.Dispose();
        }
        _stop.Dispose();
    }

    /// <summary>Hands the bridge the test's radio each time the API asks it to open one.</summary>
    private sealed class Connector(BridgeOptions options, Func<ITransport> radio) : RadioConnector(options, NullLoggerFactory.Instance)
    {
        public override string Description => "test radio";

        public override async Task<ITransport> OpenAsync(CancellationToken cancellationToken)
        {
            var transport = radio();
            await transport.OpenAsync(cancellationToken);
            return transport;
        }
    }
}
