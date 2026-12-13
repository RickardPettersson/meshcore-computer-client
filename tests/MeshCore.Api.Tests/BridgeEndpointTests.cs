using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MeshCore.Api.Auth;
using MeshCore.Api.Bridge;
using MeshCore.Api.Hosting;
using MeshCore.Hosting;
using MeshCore.Link;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeshCore.Api.Tests;

/// <summary>
/// Phase 11, task B-04: the API's bridge endpoint (5083). Only its WebSocket, only with the bridge password, one bridge
/// at a time; wrong passwords lock out; plain HTTP beyond this computer is refused at start.
/// </summary>
public sealed class BridgeEndpointTests : IDisposable
{
    /// <summary>A password long enough for the API (tests only), different from the website's.</summary>
    public const string BridgePassword = "test-bridge-password-0123456789abcdefgh";

    // These tests connect bridges themselves, so never the suite's test bridge (ViaBridge).
    private readonly ApiFactory app = new()
    {
        ViaBridge = false,
        Settings = [("Api:Bridge:Password", BridgePassword), ("Api:Bridge:HelloTimeout", "00:00:00.500")],
    };

    public void Dispose() => app.Dispose();

    private static string Basic(string password, string username = "bridge") =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

    /// <summary>A plain HTTP client arriving on one of the API's endpoints from an address.</summary>
    private HttpClient Client(ApiEndpointKind endpoint, string? authorization, IPAddress? from = null)
    {
        var client = new HttpClient(app.Server.CreateHandler(http =>
        {
            http.Connection.RemoteIpAddress = from ?? IPAddress.Loopback;
            ApiFactory.ArriveOn(http, endpoint);
        })) { BaseAddress = new Uri("http://localhost") };
        if (authorization is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", authorization);
        }
        return client;
    }

    private Task<WebSocket> ConnectAsync(string password = BridgePassword, IPAddress? from = null)
    {
        var client = app.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers.Authorization = Basic(password);
            request.HttpContext.Connection.RemoteIpAddress = from ?? IPAddress.Loopback;
            ApiFactory.ArriveOn(request.HttpContext, ApiEndpointKind.Bridge);
        };
        return client.ConnectAsync(new Uri("ws://localhost" + BridgeEndpoint.Path), CancellationToken.None);
    }

    private static Task SendAsync(WebSocket socket, LinkMessage message) =>
        socket.SendAsync(LinkCodec.Encode(message), WebSocketMessageType.Binary, true, CancellationToken.None);

    /// <summary>The next message, or null with the socket's close status set when the API closed the link.</summary>
    private static async Task<LinkMessage?> ReceiveAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[LinkCodec.MaxMessageBytes];
        var result = await socket.ReceiveAsync(buffer, timeout.Token);
        if (result.MessageType == WebSocketMessageType.Close)
        {
            return null;
        }
        Assert.True(LinkCodec.TryDecode(buffer.AsSpan(0, result.Count), out var message, out _, out var detail), detail);
        return message;
    }

    private static HelloMessage Hello(string name = "Garage bridge") => new(LinkCodec.Version, "2.2.0", name, "192.168.1.212:5000");

    private BridgeLinkHost Host => app.Services.GetRequiredService<BridgeLinkHost>();

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task With_the_password_and_a_hello_the_bridge_is_linked_and_pings_are_answered()
    {
        using var socket = await ConnectAsync();
        await SendAsync(socket, Hello());

        await WaitForAsync(() => Host.Current is not null);
        var current = Host.Current!;
        Assert.Equal(("Garage bridge", "192.168.1.212:5000", LinkCodec.Version), (current.Hello.BridgeName, current.Hello.Radio, current.Hello.LinkVersion));
        Assert.Equal(IPAddress.Loopback, current.RemoteAddress);

        await SendAsync(socket, new PingMessage(5));
        Assert.Equal(new PongMessage(5), await ReceiveAsync(socket));

        // Messages other than pings reach whoever uses the link (RemoteTransport, B-05).
        await SendAsync(socket, new RadioStateMessage(LinkRadioState.Opened));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(new RadioStateMessage(LinkRadioState.Opened), await current.Link.Incoming.ReadAsync(timeout.Token));

        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await WaitForAsync(() => Host.Current is null);
    }

    [Fact]
    public async Task Wrong_or_missing_passwords_are_refused_and_lock_the_address_out()
    {
        using var none = Client(ApiEndpointKind.Bridge, null);
        using var website = Client(ApiEndpointKind.Bridge, Basic(ApiFactory.WebsitePassword, "website"));
        using var wrongName = Client(ApiEndpointKind.Bridge, Basic(BridgePassword, "website"));
        using var garbled = Client(ApiEndpointKind.Bridge, "Basic !!!not-base64");

        var response = await none.GetAsync(BridgeEndpoint.Path);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(response.Headers.WwwAuthenticate); // no browser sign-in box
        Assert.Equal("Bridge password required", await TitleAsync(response));
        foreach (var client in new[] { website, wrongName, garbled })
        {
            response = await client.GetAsync(BridgeEndpoint.Path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Wrong bridge password", await TitleAsync(response));
        }

        // Two more wrong ones make five within the minute: blocked, even with the right password, and only this address.
        using var wrong = Client(ApiEndpointKind.Bridge, Basic(BridgePassword + "x"));
        await wrong.GetAsync(BridgeEndpoint.Path);
        await wrong.GetAsync(BridgeEndpoint.Path);
        using var right = Client(ApiEndpointKind.Bridge, Basic(BridgePassword));
        response = await right.GetAsync(BridgeEndpoint.Path);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync());

        using var elsewhere = Client(ApiEndpointKind.Bridge, Basic(BridgePassword), IPAddress.Parse("192.168.1.30"));
        Assert.Equal(HttpStatusCode.BadRequest, (await elsewhere.GetAsync(BridgeEndpoint.Path)).StatusCode); // not blocked; just not a WebSocket

        // The website's lockout is its own: the website still gets in from the blocked address.
        using var site = app.WebsiteClient();
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await site.GetAsync("/api/v1/auth/setup-required")).StatusCode);
    }

    [Fact]
    public async Task A_second_bridge_is_refused_until_the_first_leaves()
    {
        using var first = await ConnectAsync();
        await SendAsync(first, Hello("First"));
        await WaitForAsync(() => Host.Current is not null);

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(from: IPAddress.Parse("192.168.1.31")));
        Assert.Contains("409", refused.Message, StringComparison.Ordinal);
        Assert.Equal("First", Host.Current!.Hello.BridgeName);

        await first.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        await WaitForAsync(() => Host.Current is null);

        using var second = await ConnectAsync(from: IPAddress.Parse("192.168.1.31"));
        await SendAsync(second, Hello("Second"));
        await WaitForAsync(() => Host.Current?.Hello.BridgeName == "Second");
    }

    [Fact]
    public async Task A_link_without_a_hello_is_closed_and_frees_the_slot()
    {
        using var silent = await ConnectAsync();
        Assert.Null(await ReceiveAsync(silent));
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, silent.CloseStatus);
        await silent.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); // as the bridge does
        await WaitForAsync(() => !Host.Busy);

        using var wrongFirst = await ConnectAsync();
        await SendAsync(wrongFirst, new OpenMessage());
        Assert.Null(await ReceiveAsync(wrongFirst));
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, wrongFirst.CloseStatus);
        Assert.Null(Host.Current);
        await WaitForAsync(() => !Host.Busy); // freed even without the client's close (after 2 s)
    }

    [Fact]
    public async Task A_bridge_with_a_newer_link_version_is_told_to_update_the_api()
    {
        using var socket = await ConnectAsync();
        await socket.SendAsync(new byte[] { 0x01, 0x09, 0x00, 0, 0, 0 }, WebSocketMessageType.Binary, true, CancellationToken.None);

        Assert.Null(await ReceiveAsync(socket));
        Assert.Equal(WebSocketCloseStatus.ProtocolError, socket.CloseStatus);
        Assert.Contains("NewerVersion", socket.CloseStatusDescription, StringComparison.Ordinal);
        Assert.Null(Host.Current);
    }

    [Fact]
    public async Task The_bridge_endpoint_serves_only_the_link_and_the_link_is_only_there()
    {
        using var right = Client(ApiEndpointKind.Bridge, Basic(BridgePassword));
        Assert.Equal(HttpStatusCode.NotFound, (await right.GetAsync("/api/v1/device")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await right.GetAsync("/healthz")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await right.GetAsync(BridgeEndpoint.Path)).StatusCode);

        // The bridge password is no website password, and the link isn't on the other endpoints.
        using var internalWithBridge = Client(ApiEndpointKind.Internal, Basic(BridgePassword, "website"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await internalWithBridge.GetAsync("/api/v1/device")).StatusCode);
        using var local = Client(ApiEndpointKind.Local, null);
        Assert.Equal(HttpStatusCode.NotFound, (await local.GetAsync(BridgeEndpoint.Path)).StatusCode);
        using var site = app.WebsiteClient();
        Assert.Equal(HttpStatusCode.NotFound, (await site.GetAsync(BridgeEndpoint.Path)).StatusCode);
    }

    [Fact]
    public async Task Without_a_bridge_password_the_endpoint_says_it_isnt_set_up()
    {
        using var plain = new ApiFactory { ViaBridge = false };
        var client = new HttpClient(plain.Server.CreateHandler(http => ApiFactory.ArriveOn(http, ApiEndpointKind.Bridge)))
            { BaseAddress = new Uri("http://localhost") };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", Basic(""));

        var response = await client.GetAsync(BridgeEndpoint.Path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("Bridge password not set up", await TitleAsync(response));
    }

    private static IConfiguration Settings(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Theory]
    [InlineData("http://127.0.0.1:5083", true)]
    [InlineData("http://localhost:5083", true)]
    [InlineData("http://[::1]:5083", true)]
    [InlineData("https://0.0.0.0:5083", true)]
    [InlineData("https://192.168.1.10:5083", true)]
    [InlineData("http://0.0.0.0:5083", false)]
    [InlineData("http://192.168.1.10:5083", false)]
    [InlineData("http://*:5083", false)]
    public void Plain_http_beyond_this_computer_is_refused(string url, bool fine)
    {
        var problem = EndpointBinding.Problem(Settings((EndpointBinding.BridgeUrlKey, url)));

        if (fine)
        {
            Assert.Null(problem);
        }
        else
        {
            Assert.Contains("bridge password readably", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_bridge_password_must_be_long_and_not_the_website_password()
    {
        Assert.Null(Bridge.BridgePassword.Problem(Settings()));
        Assert.Null(Bridge.BridgePassword.Problem(Settings((BridgeLinkOptions.PasswordKey, BridgePassword))));
        Assert.Contains("too short", Bridge.BridgePassword.Problem(Settings((BridgeLinkOptions.PasswordKey, "short"))), StringComparison.Ordinal);
        Assert.Contains("same as the website password", Bridge.BridgePassword.Problem(Settings(
            (BridgeLinkOptions.PasswordKey, ApiFactory.WebsitePassword), (WebsiteOptions.PasswordKey, ApiFactory.WebsitePassword))), StringComparison.Ordinal);
    }

    [Fact]
    public void The_bridge_endpoints_host_is_on_the_certificate()
    {
        var names = InternalCertificate.Names(Settings((EndpointBinding.BridgeUrlKey, "https://bridge-api.example.test:5083")));

        Assert.Contains("bridge-api.example.test", names);
    }

    [Fact]
    public async Task The_command_stores_the_password_encrypted_and_prints_it_once()
    {
        var folder = Directory.CreateTempSubdirectory("meshcore-bridge-command-").FullName;
        try
        {
            var settings = Path.Combine(folder, "appsettings.json");
            await File.WriteAllTextAsync(settings, "{\n  \"Api\": {\n    \"Bridge\": {\n      \"Password\": null\n    }\n  }\n}\n");
            var data = Path.Combine(folder, "data");
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exit = await BridgePasswordCommand.RunAsync(
                ["bridge-password", "--quiet", "--file", settings, $"--MeshCore:DataDirectory={data}"], output, error);

            Assert.Equal(0, exit);
            Assert.Empty(error.ToString());
            var printed = output.ToString().Trim();
            Assert.Matches("^[A-Za-z0-9_-]{43}$", printed);
            var stored = new ConfigurationBuilder().AddJsonFile(settings).Build()[BridgeLinkOptions.PasswordKey];
            Assert.True(SettingsProtector.IsEncrypted(stored));
            Assert.DoesNotContain(printed, await File.ReadAllTextAsync(settings), StringComparison.Ordinal);
            Assert.Equal(printed, SettingsProtector.ForDataDirectory(data).Unprotect(stored!));

            using var thumbprint = new StringWriter();
            Assert.Equal(1, await BridgePasswordCommand.RunAsync(["bridge-password", "--thumbprint", $"--MeshCore:DataDirectory={data}"], thumbprint, error));
            Assert.Contains("doesn't use HTTPS", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task The_command_can_turn_the_endpoint_on_and_prints_the_thumbprint_to_pin()
    {
        var folder = Directory.CreateTempSubdirectory("meshcore-bridge-command-").FullName;
        try
        {
            var settings = Path.Combine(folder, "appsettings.Local.json");
            var data = Path.Combine(folder, "data");
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exit = await BridgePasswordCommand.RunAsync(["bridge-password", "--endpoint", "https://0.0.0.0:5083", "--file", settings,
                $"--MeshCore:DataDirectory={data}", "--MeshCore:Connection=192.0.2.1:5000"], output, error);

            Assert.Equal(0, exit);
            Assert.Empty(error.ToString());
            var stored = new ConfigurationBuilder().AddJsonFile(settings).Build();
            Assert.Equal("https://0.0.0.0:5083", stored[EndpointBinding.BridgeUrlKey]);
            Assert.Equal("bridge", stored["MeshCore:Connection"]);
            Assert.True(SettingsProtector.IsEncrypted(stored[BridgeLinkOptions.PasswordKey]));
            var shown = output.ToString();
            var pin = System.Text.RegularExpressions.Regex.Match(shown, "--thumbprint ([0-9A-F]{64})").Groups[1].Value;
            Assert.NotEmpty(pin);

            // The file now counts for the next commands, as it will for the API.
            using var thumbprint = new StringWriter();
            Assert.Equal(0, await BridgePasswordCommand.RunAsync(["bridge-password", "--thumbprint", "--file", settings, $"--MeshCore:DataDirectory={data}"], thumbprint, error));
            Assert.Equal(pin, thumbprint.ToString().Trim());
            Assert.Equal(0, await BridgePasswordCommand.RunAsync(["bridge-password", "--status", "--file", settings, $"--MeshCore:DataDirectory={data}"], TextWriter.Null, error));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://0.0.0.0:5083")]
    [InlineData("not an address")]
    public async Task The_command_refuses_an_endpoint_the_API_would_refuse(string endpoint)
    {
        var folder = Directory.CreateTempSubdirectory("meshcore-bridge-command-").FullName;
        try
        {
            var settings = Path.Combine(folder, "appsettings.Local.json");
            using var error = new StringWriter();

            var exit = await BridgePasswordCommand.RunAsync(["bridge-password", "--endpoint", endpoint, "--file", settings,
                $"--MeshCore:DataDirectory={Path.Combine(folder, "data")}"], TextWriter.Null, error);

            Assert.Equal(2, exit);
            Assert.NotEmpty(error.ToString());
            Assert.False(File.Exists(settings));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString();
}
