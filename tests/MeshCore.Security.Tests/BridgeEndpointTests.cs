using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeshCore.Link;

namespace MeshCore.Security.Tests;

/// <summary>
/// Phase 11, task B-07: the API's bridge endpoint attacked over real sockets. The real API runs as its own process with
/// <c>MeshCore:Connection = bridge</c> and its bridge endpoint on loopback, with short hello and ping times so the slow
/// clients are dropped within the test. Callers come from other 127.x addresses, so the API sees each as its own address.
/// </summary>
public sealed partial class BridgeEndpointTests : IAsyncLifetime
{
    public const string BridgePassword = "security-suite-bridge-password-0123456789";

    private readonly string folder = Lab.NewFolder();

    private RunningProgram api = null!;

    private Uri local = null!, @internal = null!, bridge = null!;

    private Uri Link => new(bridge, "/bridge/v1/link");

    public Task InitializeAsync() => StartApiAsync("http");

    private async Task StartApiAsync(string scheme)
    {
        (local, @internal, bridge) = (new Uri($"http://127.0.0.1:{Lab.FreePort()}"), new Uri($"http://127.0.0.1:{Lab.FreePort()}"),
            new Uri($"{scheme}://127.0.0.1:{Lab.FreePort()}"));
        api = RunningProgram.Start("MeshCore.Api", Path.Combine(folder, "api-" + scheme), Settings(local, @internal, bridge.ToString()));
        await api.WaitUntilListeningAsync(new Uri(local, "/healthz"));
    }

    public async Task DisposeAsync()
    {
        if (api is not null)
        {
            await api.DisposeAsync();
        }
        Lab.DeleteFolder(folder);
    }

    private static JsonObject Settings(Uri local, Uri @internal, string bridgeUrl)
    {
        var settings = Lab.ApiSettings(local.ToString(), @internal.ToString());
        settings["MeshCore"]!["Connection"] = "bridge";
        settings["Kestrel"]!["Endpoints"]!["Bridge"] = new JsonObject { ["Url"] = bridgeUrl };
        settings["Api"]!["Bridge"] = new JsonObject
        {
            ["Password"] = BridgePassword, // plain: encrypted on start
            // Pings give up after 4 s, well after the 2 s for a hello, so each test meets the rule it's about.
            ["HelloTimeout"] = "00:00:02",
            ["PingInterval"] = "00:00:01",
            ["MissedPings"] = 4,
        };
        return settings;
    }

    private string Audit() => string.Join('\n', api.LogFiles().Where(f => Path.GetFileName(f.File).StartsWith("audit", StringComparison.Ordinal)).Select(f => f.Text));

    private string AllLogs() => string.Join('\n', api.LogFiles().Select(f => f.Text)) + api.Output;

    /// <summary>A plain request to the link address, as a guesser sends it (no WebSocket needed to test a password).</summary>
    private async Task<HttpStatusCode> TryAsync(string from, string password)
    {
        using var client = Lab.From(from, bridge);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/bridge/v1/link");
        request.Headers.Authorization = Lab.Basic("bridge", password);
        return (await client.SendAsync(request)).StatusCode;
    }

    /// <summary>A WebSocket to the link from <paramref name="from"/> with the right password (or <paramref name="password"/>).</summary>
    private async Task<ClientWebSocket> ConnectAsync(string from, string password = BridgePassword)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", Lab.Basic("bridge", password).ToString());
        socket.Options.KeepAliveInterval = TimeSpan.Zero;
        socket.Options.CollectHttpResponseDetails = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new UriBuilder(Link) { Scheme = "ws" }.Uri, new HttpMessageInvoker(Lab.Handler(from)), timeout.Token);
        return socket;
    }

    private static Task SendAsync(WebSocket socket, LinkMessage message) =>
        socket.SendAsync(LinkCodec.Encode(message), WebSocketMessageType.Binary, true, CancellationToken.None);

    private static HelloMessage Hello(string name = "attacker") => new(LinkCodec.Version, "1.0.0", name, "simulator");

    /// <summary>Reads until the API closes the link; returns its close status, failing after <paramref name="within"/>.</summary>
    private static async Task<WebSocketCloseStatus?> ClosedByApiAsync(WebSocket socket, TimeSpan within)
    {
        using var timeout = new CancellationTokenSource(within);
        var buffer = new byte[LinkCodec.MaxMessageBytes];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, timeout.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return result.CloseStatus;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"The API kept the link open for more than {within}.");
            return null;
        }
        catch (WebSocketException)
        {
            return socket.CloseStatus; // the API ended the connection without waiting for the close handshake
        }
    }

    /// <summary>The slot is free again: a proper bridge links (and is then closed).</summary>
    private async Task AssertSlotFreeAsync(string from)
    {
        // 30 s: a connect gives up after 10, and a busy runner's API can be that slow to answer (CI #180, Windows).
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                using var next = await ConnectAsync(from);
                await SendAsync(next, Hello("next"));
                await next.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
                return;
            }
            catch (Exception ex) when ((ex is WebSocketException or OperationCanceledException) && DateTime.UtcNow < until)
            {
                await Task.Delay(100); // the API may still be ending the last link, or slow to answer
            }
        }
    }

    [Fact]
    public async Task Guessing_is_blocked_per_address_logged_and_kept_apart_from_the_website_password()
    {
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await TryAsync("127.0.0.21", $"guess-number-{i}-0123456789abcdefghijkl"));
        }

        // Blocked now, even with the right password, and also for a WebSocket.
        Assert.Equal(HttpStatusCode.TooManyRequests, await TryAsync("127.0.0.21", BridgePassword));
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync("127.0.0.21"));
        Assert.Contains("429", refused.Message + refused.InnerException?.Message, StringComparison.Ordinal);

        // Another address isn't blocked: the right password is accepted there ("WebSocket required" after it).
        Assert.Equal(HttpStatusCode.BadRequest, await TryAsync("127.0.0.22", BridgePassword));
        // Separate from the website password: the blocked address still reaches the website's endpoint with it.
        using (var website = Lab.From("127.0.0.21", @internal))
        {
            website.DefaultRequestHeaders.Authorization = Lab.Basic("website", Lab.WebsitePassword);
            Assert.Equal(HttpStatusCode.OK, (await website.GetAsync("/api/v1/auth/setup-required")).StatusCode);
        }

        var audit = await WaitForAsync(Audit, "Too many wrong bridge passwords from 127.0.0.21");
        Assert.Equal(5, Regex.Count(audit, "Refused a wrong bridge password from 127\\.0\\.0\\.21"));
        var logs = AllLogs();
        Assert.DoesNotContain("guess-number", logs, StringComparison.Ordinal);
        Assert.DoesNotContain(BridgePassword, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(BridgePassword, File.ReadAllText(api.SettingsFile), StringComparison.Ordinal); // encrypted on start
    }

    [Fact]
    public async Task Without_the_password_nothing_takes_the_slot()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await TryAsync("127.0.0.23", ""));
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync("127.0.0.24", "wrong-password-0123456789abcdefghijkl"));
        Assert.Contains("401", refused.Message + refused.InnerException?.Message, StringComparison.Ordinal);

        await AssertSlotFreeAsync("127.0.0.25");
        await WaitForAsync(Audit, "Radio bridge linked from 127.0.0.25");
    }

    [Theory]
    [InlineData(64 * 1024, false)]
    [InlineData(16 * 1024 * 1024, true)]
    public async Task An_oversized_message_ends_the_link_without_being_read_whole(int size, bool beforeHello)
    {
        using var socket = await ConnectAsync("127.0.0.26");
        if (!beforeHello)
        {
            await SendAsync(socket, Hello());
            await WaitForAsync(Audit, "Radio bridge linked from 127.0.0.26");
        }

        // Sent in pieces of one message; the API gives up as soon as it passes the limit, long before 16 MiB arrive.
        var piece = new byte[64 * 1024];
        var sent = 0;
        var closing = ClosedByApiAsync(socket, TimeSpan.FromSeconds(15));
        // Once the API stops reading, a send waits for room that never comes: give up sending when it has closed.
        using var stopSending = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _ = closing.ContinueWith(_ => stopSending.Cancel(), TaskScheduler.Default);
        try
        {
            while (sent < size && !closing.IsCompleted)
            {
                await socket.SendAsync(piece, WebSocketMessageType.Binary, endOfMessage: sent + piece.Length >= size, stopSending.Token);
                sent += piece.Length;
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The API closed the connection while we were still sending.
        }
        var status = await closing;

        Assert.True(status is WebSocketCloseStatus.MessageTooBig or null, $"closed with {status}");
        Assert.True(sent < 4 * 1024 * 1024 || size == 64 * 1024, $"The API took {sent} bytes before closing.");
        await AssertSlotFreeAsync("127.0.0.27");
        Assert.Equal(HttpStatusCode.OK, (await new HttpClient().GetAsync(new Uri(local, "/healthz"))).StatusCode);
    }

    [Fact]
    public async Task A_link_that_never_says_hello_is_closed_and_frees_the_slot()
    {
        using var silent = await ConnectAsync("127.0.0.28");

        // Holding the slot: a second bridge is refused for now.
        var second = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync("127.0.0.29"));
        Assert.Contains("409", second.Message + second.InnerException?.Message, StringComparison.Ordinal);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, await ClosedByApiAsync(silent, TimeSpan.FromSeconds(10)));
        await WaitForAsync(Audit, "A link from 127.0.0.28 had the right bridge password but sent no hello");
        await AssertSlotFreeAsync("127.0.0.29");
    }

    [Fact]
    public async Task A_bridge_that_stops_answering_pings_is_dropped_and_frees_the_slot()
    {
        using var mute = await ConnectAsync("127.0.0.30");
        await SendAsync(mute, Hello("mute"));

        // It reads the API's pings (and the request to open the radio) but never answers.
        await ClosedByApiAsync(mute, TimeSpan.FromSeconds(15));
        await WaitForAsync(Audit, "Radio bridge link from 127.0.0.30 ('mute') ended");
        await AssertSlotFreeAsync("127.0.0.31");
    }

    [Fact]
    public async Task A_client_sending_its_request_slowly_is_cut_off()
    {
        using var tcp = new TcpClient();
        tcp.Client.Bind(new IPEndPoint(IPAddress.Parse("127.0.0.32"), 0));
        await tcp.ConnectAsync(IPAddress.Loopback, bridge.Port);
        var stream = tcp.GetStream();
        var request = Encoding.ASCII.GetBytes($"GET /bridge/v1/link HTTP/1.1\r\nHost: 127.0.0.1:{bridge.Port}\r\nUpgrade: websocket\r\nX-Slow: ");
        await stream.WriteAsync(request);

        // One more byte every second, never finishing the headers: the API's 15 s limit for them ends it.
        var started = DateTime.UtcNow;
        var cutOff = false;
        while (DateTime.UtcNow - started < TimeSpan.FromSeconds(40))
        {
            try
            {
                await stream.WriteAsync("a"u8.ToArray());
                if (tcp.Client.Poll(1_000_000, SelectMode.SelectRead) && (tcp.Available == 0 || await ReadsResponseAsync(stream)))
                {
                    cutOff = true;
                    break;
                }
            }
            catch (IOException)
            {
                cutOff = true;
                break;
            }
        }
        Assert.True(cutOff, "The API kept a connection that never finished its headers.");
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        await AssertSlotFreeAsync("127.0.0.33");
    }

    private static async Task<bool> ReadsResponseAsync(NetworkStream stream)
    {
        var buffer = new byte[1024];
        var read = await stream.ReadAsync(buffer);
        return read == 0 || Encoding.ASCII.GetString(buffer, 0, read).StartsWith("HTTP/1.1 408", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://0.0.0.0:{port}")]
    [InlineData("http://[::]:{port}")]
    [InlineData("http://192.0.2.10:{port}")]
    public async Task Startup_refuses_a_plain_bridge_endpoint_beyond_this_computer(string url)
    {
        // Refused before anything is bound, so nothing listens on the network even for a moment.
        url = url.Replace("{port}", Lab.FreePort().ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        await using var refused = RunningProgram.Start("MeshCore.Api", Path.Combine(folder, "refused"),
            Settings(new Uri($"http://127.0.0.1:{Lab.FreePort()}"), new Uri($"http://127.0.0.1:{Lab.FreePort()}"), url));

        var exit = await refused.WaitForExitAsync();

        Assert.True(exit == 1, $"exit {exit}:\n{refused.Output}");
        Assert.Contains("can't start", refused.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_bridge_sends_nothing_to_an_api_whose_certificate_isnt_the_pinned_one()
    {
        await api.DisposeAsync();
        await StartApiAsync("https"); // the bridge endpoint with the API's own certificate
        var thumbprint = await WaitForAsync(() => api.Output, "SHA-256 thumbprint ", ThumbprintRegex());

        // A pin that doesn't match: the bridge says what the API has and the API never sees a request.
        await using (var wrong = StartBridge("wrong", new string('A', 64)))
        {
            var said = await WaitForAsync(() => wrong.Output, "nothing was sent");
            Assert.Contains(thumbprint, said, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("bridge", Audit(), StringComparison.OrdinalIgnoreCase);

        // The right pin: linked.
        await using var right = StartBridge("right", thumbprint);
        await WaitForAsync(Audit, "Radio bridge linked from 127.0.0.1: 'Security bridge'");
    }

    private RunningProgram StartBridge(string name, string thumbprint) =>
        RunningProgram.Start("MeshCore.Bridge", Path.Combine(folder, "bridge-" + name), [],
            "--Bridge:Radio:Connection=simulator", "--Bridge:Name=Security bridge", $"--Bridge:ApiUrl={Link}",
            $"--Bridge:Api:Password={BridgePassword}", $"--Bridge:Api:CertificateThumbprint={thumbprint}",
            $"--Bridge:DataDirectory={Path.Combine(folder, "bridge-" + name, "data")}");

    /// <summary>Waits until <paramref name="text"/> contains <paramref name="expected"/>; returns it (or a regex match's group 1).</summary>
    private static async Task<string> WaitForAsync(Func<string> text, string expected, Regex? pick = null)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var now = text();
            if (now.Contains(expected, StringComparison.Ordinal) && (pick is null || pick.IsMatch(now)))
            {
                return pick is null ? now : pick.Match(now).Groups[1].Value;
            }
            Assert.True(DateTime.UtcNow < until, $"No \"{expected}\" in:\n{now}");
            await Task.Delay(100);
        }
    }

    [GeneratedRegex("SHA-256 thumbprint ([0-9A-F]{64})")]
    private static partial Regex ThumbprintRegex();
}
