using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using MeshCore.Client.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static MeshCore.Client.Tests.FakeRadio;

namespace MeshCore.Web.Tests;

/// <summary>
/// S-08: the two programs over real sockets, as they run on a computer. <c>MeshCore.Api</c> and <c>MeshCore.Web</c> each
/// listen on their own loopback port (Kestrel, not the in-memory test server); a browser signs in to the website and
/// gets live updates over WebSockets, relayed from the API's hub.
/// </summary>
public class EndToEndTests
{
    private const string Admin = "admin";
    private const string AdminPassword = "correct horse battery";

    [Fact]
    public async Task A_radio_message_reaches_a_browser_through_both_programs_over_real_sockets()
    {
        var (apiLocal, apiInternal, webPort) = (FreePort(), FreePort(), FreePort());
        var queue = new ConcurrentQueue<byte[]>();
        var radio = ApiFactory.DefaultRadio().On(0x0A, _ => [queue.TryDequeue(out var m) ? m : [0x0A]]);
        using var api = new ApiFactory
        {
            Radio = radio,
            Settings =
            [
                ("Kestrel:Endpoints:Local:Url", $"http://127.0.0.1:{apiLocal}"),
                ("Kestrel:Endpoints:Internal:Url", $"http://127.0.0.1:{apiInternal}"),
            ],
        };
        api.UseKestrel();
        api.StartServer();
        await api.WaitForRadioAsync();
        await CreateAccountsAsync(new Uri($"http://127.0.0.1:{apiLocal}"));

        using var web = new KestrelWebsite(webPort, new Uri($"http://127.0.0.1:{apiInternal}"));
        web.UseKestrel();
        web.StartServer();
        var site = new Uri($"http://127.0.0.1:{webPort}");

        // A browser: signs in with the website's form, then opens live updates over a WebSocket with its cookie.
        var cookies = new CookieContainer();
        using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { BaseAddress = site };
        var browser = new Browser(http);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.LoginAsync(Admin, AdminPassword)).StatusCode);

        var messages = new ConcurrentQueue<JsonElement>();
        var relay = new ConcurrentQueue<bool>();
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(site, "/hubs/mesh"), o =>
            {
                o.Cookies = cookies;
                o.Transports = HttpTransportType.WebSockets; // only a real socket can carry this
                o.SkipNegotiation = true;
            })
            .Build();
        hub.On<JsonElement>("message", m => messages.Enqueue(m));
        hub.On<JsonElement>("relay", s => relay.Enqueue(s.GetProperty("live").GetBoolean()));
        await hub.StartAsync();

        await WaitForAsync(() => relay.Contains(true), "the website's relay to connect to the API's hub");
        queue.Enqueue(ChannelMessage(0, "Bob: over real sockets"));
        radio.Push([0x83]);
        await WaitForAsync(() => messages.Any(m => m.GetProperty("text").GetString() == "over real sockets"), "the message to reach the browser");
    }

    /// <summary>
    /// S-15: the website reaches the API over HTTPS with the API's own certificate, pinned by its thumbprint: pages and the
    /// relay's WebSocket work. Any other thumbprint, or none, and the website sends nothing and says why.
    /// </summary>
    [Fact]
    public async Task Over_https_the_website_accepts_only_the_pinned_api_certificate()
    {
        var (apiLocal, apiInternal) = (FreePort(), FreePort());
        using var api = new ApiFactory
        {
            UseSimulator = true,
            Settings =
            [
                ("Kestrel:Endpoints:Local:Url", $"http://127.0.0.1:{apiLocal}"),
                ("Kestrel:Endpoints:Internal:Url", $"https://127.0.0.1:{apiInternal}"),
            ],
        };
        api.UseKestrel();
        api.StartServer();
        await CreateAccountsAsync(new Uri($"http://127.0.0.1:{apiLocal}"));
        var configuration = api.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        var (certificate, created) = MeshCore.Api.Hosting.InternalCertificate.LoadOrCreate(api.DataDirectory, configuration, DateTimeOffset.UtcNow);
        Assert.False(created); // the one the API made on start
        var thumbprint = MeshCore.Api.Hosting.InternalCertificate.Thumbprint(certificate);
        certificate.Dispose();
        var apiUrl = new Uri($"https://127.0.0.1:{apiInternal}");

        // The right thumbprint, written the way people copy it (lower case, with colons).
        var written = string.Join(':', thumbprint.Chunk(2).Select(c => new string(c))).ToLowerInvariant();
        var webPort = FreePort();
        using (var web = new KestrelWebsite(webPort, apiUrl, ("Web:Api:CertificateThumbprint", written)))
        {
            web.UseKestrel();
            web.StartServer();
            var cookies = new CookieContainer();
            using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{webPort}") };
            Assert.Equal(HttpStatusCode.Redirect, (await new Browser(http).LoginAsync(Admin, AdminPassword)).StatusCode);
            var relay = new ConcurrentQueue<bool>();
            await using var hub = new HubConnectionBuilder()
                .WithUrl(new Uri(http.BaseAddress, "/hubs/mesh"), o =>
                {
                    o.Cookies = cookies;
                    o.Transports = HttpTransportType.WebSockets;
                    o.SkipNegotiation = true;
                })
                .Build();
            hub.On<JsonElement>("relay", s => relay.Enqueue(s.GetProperty("live").GetBoolean()));
            await hub.StartAsync();
            await WaitForAsync(() => relay.Contains(true), "the relay to connect to the API's hub over HTTPS");
        }

        // Another thumbprint, then none: the certificate page, naming what the API has.
        foreach (var pin in new[] { new string('A', 64), null })
        {
            var port = FreePort();
            using var web = new KestrelWebsite(port, apiUrl, pin is null ? [] : [("Web:Api:CertificateThumbprint", pin)]);
            web.UseKestrel();
            web.StartServer();
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var page = await http.GetAsync("/Account/Login");
            var html = await page.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, page.StatusCode);
            Assert.Contains("The API&#39;s certificate doesn&#39;t match", html.Replace("'", "&#39;", StringComparison.Ordinal), StringComparison.Ordinal);
            if (pin is not null)
            {
                Assert.Contains(thumbprint, html, StringComparison.Ordinal);
            }
        }
    }

    /// <summary>The Admin, made by a script on the API's local endpoint. The relay needs no account (S-13).</summary>
    private static async Task CreateAccountsAsync(Uri api)
    {
        using var admin = new HttpClient { BaseAddress = api };
        (await admin.PostAsJsonAsync("/api/v1/auth/setup", new { username = Admin, password = AdminPassword })).EnsureSuccessStatusCode();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}.");
            await Task.Delay(50);
        }
    }

    /// <summary><c>MeshCore.Web</c> on a real port, its API client and relay pointed at the API's real port.</summary>
    private sealed class KestrelWebsite(int port, Uri api, params (string Key, string Value)[] settings) : WebApplicationFactory<WebProgram>
    {
        private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "mcc-tests", Guid.NewGuid().ToString("N"));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Web:DataDirectory", _dataDir);
            builder.UseSetting("Web:Https:Enabled", "false");
            builder.UseSetting("Kestrel:Endpoints:Web:Url", $"http://127.0.0.1:{port}");
            builder.UseSetting("Web:ApiBaseUrl", api.ToString());
            builder.UseSetting("Web:Api:Password", ApiFactory.WebsitePassword); // the relay's WebSocket carries it in a header
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
            builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try
            {
                Directory.Delete(_dataDir, recursive: true);
            }
            catch (IOException)
            {
                // Still in use for a moment on Windows; it's in %TEMP% anyway.
            }
        }
    }
}
