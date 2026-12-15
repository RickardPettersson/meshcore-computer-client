using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeshCore.Client.Tests;
using MeshCore.Client.Transport;
using MeshCore.Api.Radio;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MeshCore.Simulator;

namespace MeshCore.Api.Tests;

/// <summary>Hosts <c>MeshCore.Api</c> on its own (no website), as it runs since S-05.</summary>
public sealed class ApiFactory : MeshAppFactory<ApiProgram>
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    internal static FakeRadio DefaultRadio() => new FakeRadio().WithHandshake("Base", maxChannels: 4)
        .On(0x04, [0x02, 1, 0, 0, 0], FakeRadio.Contact(10, "Alice"), [0x04, 0, 0, 0, 0])
        .On(0x1F, cmd => [cmd[1] == 0 ? FakeRadio.ChannelInfo(0, "Public") : FakeRadio.ChannelInfo(cmd[1], "")])
        .On(0x0A, [0x0A])
        .On(0x14, FakeRadio.Concat([0x0C, 0xAC, 0x0F], FakeRadio.U32(12), FakeRadio.U32(3000)))
        .On(0x02, FakeRadio.Concat([0x06, 0x00], FakeRadio.U32(0xACE), FakeRadio.U32(8000)))
        .On(0x03, FakeRadio.Ok);

    public static async Task AuthorizeAsync(HttpClient client, HttpResponseMessage tokenResponse)
    {
        var token = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>(Json);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.GetProperty("accessToken").GetString());
    }

    /// <summary>A password long enough for the API (tests only).</summary>
    public const string WebsitePassword = "test-website-password-0123456789abcdef";

    /// <summary>
    /// Makes a request look as if it came in on one of the API's Kestrel endpoints (Kestrel tags the connection; the in-memory
    /// test server has no endpoints). Untagged requests count as the local endpoint.
    /// </summary>
    internal static void ArriveOn(Microsoft.AspNetCore.Http.HttpContext http, Auth.ApiEndpointKind endpoint)
    {
        var feature = http.Features.Get<Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature>() ?? new ConnectionItems();
        feature.Items[Auth.ApiEndpoint.ItemKey] = endpoint;
        http.Features.Set(feature);
    }

    /// <summary>A client on the internal endpoint, from this computer, with the website password when given.</summary>
    public HttpClient WebsiteClient(string? password = WebsitePassword, string username = "website")
    {
        var client = new HttpClient(Server.CreateHandler(http =>
        {
            http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            ArriveOn(http, Auth.ApiEndpointKind.Internal);
        })) { BaseAddress = new Uri("http://localhost") };
        if (password is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{username}:{password}")));
        }
        return client;
    }

    private sealed class ConnectionItems : Microsoft.AspNetCore.Connections.Features.IConnectionItemsFeature
    {
        public IDictionary<object, object?> Items { get; set; } = new Dictionary<object, object?>();
    }
}

/// <summary>
/// Hosts a real app in memory with its own temp data folder (DB, keys, users) and a scripted
/// radio instead of the network. Set <see cref="Radio"/> to null to simulate "radio not connected".
/// </summary>
public abstract class MeshAppFactory<TEntryPoint> : WebApplicationFactory<TEntryPoint> where TEntryPoint : class
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "mcc-tests", Guid.NewGuid().ToString("N"));

    /// <summary>The MySQL database this app uses with <c>MESHCORE_TEST_MYSQL</c> set (else SQLite in the data folder).</summary>
    private (string ConnectionString, string? Password)? _mysql;

    /// <summary>The program's data folder (database, keys, logs), deleted with the factory.</summary>
    internal string DataDirectory => _dataDir;

    internal FakeRadio? Radio { get; init; } = ApiFactory.DefaultRadio();

    /// <summary>Stands in for catbox.moe / litterbox.catbox.moe. Default: answers every upload with a fixed link.</summary>
    internal FakeImageHost ImageHost { get; init; } = new();

    /// <summary>Extra settings, e.g. <c>("Images:Enabled", "false")</c>.</summary>
    internal (string Key, string Value)[] Settings { get; init; } = [];

    /// <summary>Use the built-in radio simulator instead of <see cref="Radio"/> (no chatter during tests).</summary>
    internal bool UseSimulator { get; init; }

    /// <summary>
    /// The radio behind a radio bridge (B-05): <c>MeshCore:Connection = bridge</c>, and the test radio at the far end of a
    /// real bridge link. Default: the <c>MESHCORE_TESTS_VIA_BRIDGE</c> environment variable, so the whole suite can run this way.
    /// </summary>
    internal bool ViaBridge { get; init; } = TestBridge.FromEnvironment;

    /// <summary>With <see cref="ViaBridge"/>: what the bridge lets through (default: everything, so the suite runs unchanged).</summary>
    internal string[] BridgeAllowCommands { get; init; } = TestBridge.AllDangerousCommands;

    private readonly Lock _bridgeGate = new();
    private Task<TestBridge>? _bridge;

    /// <summary>How often the simulator receives a message (default: once an hour, so never during a test).</summary>
    internal TimeSpan SimulatorInterval { get; init; } = TimeSpan.FromHours(1);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("MeshCore:DataDirectory", _dataDir);
        builder.UseSetting("MeshCore:Connection", ViaBridge ? "bridge" : "192.0.2.1:5000");
        builder.UseSetting("MeshCore:ConsoleChat", "false");
        builder.UseSetting("MeshCore:ReconnectDelays:0", "00:00:00.200");
        builder.UseSetting("Web:Https:Enabled", "false"); // no certificates needed in memory
        builder.UseSetting("BatteryLog:Enabled", "false"); // tests run checks themselves (BatteryLogService.RunOnceAsync)
        builder.UseSetting("BatteryLog:DelayBetweenDevices", "00:00:00");
        builder.UseSetting("Api:Website:Password", ApiFactory.WebsitePassword); // the same as WebOnlyFactory's (S-13)
        // On MySQL when the environment says so, unless the test chooses the database itself.
        if (TestMySql.Enabled && !Settings.Any(s => s.Key.StartsWith("Database:", StringComparison.Ordinal) || s.Key.StartsWith("ConnectionStrings:", StringComparison.Ordinal)))
        {
            _mysql ??= TestMySql.NewDatabase();
            builder.UseSetting("Database:Provider", "MySql");
            builder.UseSetting("Database:ConnectionString", _mysql.Value.ConnectionString);
            if (_mysql.Value.Password is { } password)
            {
                builder.UseSetting("Database:Password", password);
            }
        }
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<RadioConnectionService>();
            services.AddSingleton(sp =>
            {
                var service = ActivatorUtilities.CreateInstance<RadioConnectionService>(sp);
                ITransport TestRadio() => UseSimulator
                    ? new SimulatedRadio(SimulatorInterval, TimeProvider.System)
                    : Radio ?? (ITransport)new UnreachableTransport();
                service.TransportFactory = endpoint =>
                {
                    if (endpoint is not MeshCore.Api.Bridge.BridgeRadioEndpoint)
                    {
                        return TestRadio();
                    }
                    lock (_bridgeGate)
                    {
                        // One bridge link for the factory's life; RemoteTransport waits for it to say hello.
                        _bridge ??= TestBridge.StartAsync(sp.GetRequiredService<MeshCore.Api.Bridge.BridgeLinkHost>(), TestRadio, BridgeAllowCommands);
                    }
                    return endpoint.CreateTransport();
                };
                return service;
            });
            services.PostConfigure<RadioOptions>(o => o.ReconnectDelays = [TimeSpan.FromMilliseconds(200)]);
            // Never upload to the real image host from tests.
            services.AddHttpClient<Images.ImageHostClient>().ConfigurePrimaryHttpMessageHandler(() => ImageHost);
        });
    }

    /// <summary>
    /// Waits until the database is ready (or fails the test). Until then every request but /healthz gets 503 from the
    /// database gate, before authentication: a test of what an anonymous caller gets must wait first (CI #146, MySQL).
    /// </summary>
    public async Task WaitForDatabaseAsync()
    {
        var state = Services.GetRequiredService<MeshCore.Data.DatabaseState>();
        var until = DateTime.UtcNow.AddSeconds(20);
        while (state.Status != MeshCore.Data.DatabaseStatus.Ready)
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException($"The database isn't ready after 20 s ({state.Status}).");
            }
            await Task.Delay(50);
        }
    }

    /// <summary>Waits until the scripted radio is connected and synced (or fails the test).</summary>
    public async Task WaitForRadioAsync()
    {
        var radio = Services.GetRequiredService<MeshRadio>();
        // Usually well under a second; a busy CI runner has taken over 5 s (CI #116), so allow 20.
        var until = DateTime.UtcNow.AddSeconds(20);
        // Connected is reported before the queued messages are fetched, so wait for the sync too.
        while (!radio.IsSynced)
        {
            Assert.True(DateTime.UtcNow < until, "The scripted radio never connected and synced.");
            await Task.Delay(20);
        }
    }

    public async Task<HttpClient> AdminClientAsync(string username = "admin", string password = "correct horse battery")
    {
        var client = CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/setup", new { username, password });
        response.EnsureSuccessStatusCode();
        await ApiFactory.AuthorizeAsync(client, response);
        return client;
    }

    public async Task<HttpClient> SignInAsync(string username, string password)
    {
        var client = CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/token", new { username, password });
        response.EnsureSuccessStatusCode();
        await ApiFactory.AuthorizeAsync(client, response);
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _bridge is { IsCompletedSuccessfully: true } bridge)
        {
            bridge.Result.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
        if (_mysql is { } mysql)
        {
            TestMySql.Drop(mysql.ConnectionString, mysql.Password);
        }
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
            // SQLite may still hold the file briefly on Windows; it's in %TEMP% anyway.
        }
    }

    private sealed class UnreachableTransport : ITransport
    {
        public string Description => "unreachable";

        public System.Threading.Channels.ChannelReader<byte[]> Frames { get; } = System.Threading.Channels.Channel.CreateUnbounded<byte[]>().Reader;

        public Task OpenAsync(CancellationToken cancellationToken = default) =>
            throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostUnreachable);

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>A fake image host: records each upload (endpoint and form fields) and answers like Catbox does.</summary>
internal sealed class FakeImageHost : HttpMessageHandler
{
    public List<(Uri Endpoint, Dictionary<string, string> Fields, byte[] File)> Uploads { get; } = [];

    /// <summary>Status and body to answer with; the body is the link on success.</summary>
    public Func<Uri, (System.Net.HttpStatusCode Status, string Body)> Respond { get; set; } =
        endpoint => (System.Net.HttpStatusCode.OK, endpoint.Host.StartsWith("litterbox", StringComparison.Ordinal)
            ? "https://litter.catbox.moe/abc123.jpg" : "https://files.catbox.moe/xyz789.jpg");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>();
        byte[] file = [];
        if (request.Content is MultipartFormDataContent form)
        {
            foreach (var part in form)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"') ?? "";
                if (part.Headers.ContentDisposition?.FileName is not null)
                {
                    file = await part.ReadAsByteArrayAsync(cancellationToken);
                }
                else
                {
                    fields[name] = await part.ReadAsStringAsync(cancellationToken);
                }
            }
        }
        lock (Uploads)
        {
            Uploads.Add((request.RequestUri!, fields, file));
        }
        var (status, body) = Respond(request.RequestUri!);
        return new HttpResponseMessage(status) { Content = new StringContent(body) };
    }
}
