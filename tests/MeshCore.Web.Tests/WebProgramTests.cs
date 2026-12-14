using System.Net;
using MeshCore.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshCore.Web.Tests;

/// <summary>
/// Hosts <c>MeshCore.Web</c> on its own (S-06), as a separate program from the API. Its API client and its relay call
/// <see cref="Api"/> (<c>MeshCore.Api</c> on its own) in memory, from loopback as in real use. Setting <see cref="Api"/>
/// to a new one is like restarting the API program.
/// </summary>
public sealed class WebOnlyFactory(ApiFactory api) : WebApplicationFactory<WebProgram>
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "mcc-tests", Guid.NewGuid().ToString("N"));

    /// <summary>The website's data folder (deleted with the factory).</summary>
    internal string DataDirectory => _dataDir;

    /// <summary>The API program the website talks to; null means it's down.</summary>
    internal ApiFactory? Api { get; set; } = api;

    /// <summary>Extra settings, e.g. <c>("Images:Enabled", "false")</c>.</summary>
    internal (string Key, string Value)[] Settings { get; init; } = [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Start the API before the website (as start-platform.ps1 does): the website's relay calls it at once, and the
        // test thread may too (e.g. WaitForRadioAsync); building one factory's server from two threads makes two hosts.
        if (Api is { } api)
        {
            lock (api)
            {
                _ = api.Server;
            }
        }
        builder.UseEnvironment("Development");
        builder.UseSetting("Web:DataDirectory", _dataDir);
        builder.UseSetting("Web:Https:Enabled", "false"); // no certificates needed in memory
        builder.UseSetting("Web:ApiBaseUrl", "http://localhost");
        builder.UseSetting("Web:Api:Password", ApiFactory.WebsitePassword); // the same as the API's (S-13)
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        builder.ConfigureServices(services =>
        {
            services.AddHttpClient<MeshApiClient>().ConfigurePrimaryHttpMessageHandler(() => new ToCurrentApi(this));
            services.AddHttpClient(ApiHubRelay.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ToCurrentApi(this));
            services.AddHttpClient(ApiKeyRepository.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new ToCurrentApi(this));
            services.PostConfigure<RelayOptions>(o =>
            {
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                o.RetryDelays = [TimeSpan.FromMilliseconds(100)];
            });
        });
    }

    internal Browser NewBrowser() => new(CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true }));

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

    /// <summary>Sends each request to whichever API is current, as a connection to its port would.</summary>
    private sealed class ToCurrentApi(WebOnlyFactory web) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var api = web.Api ?? throw new HttpRequestException("Connection refused (the API is down).", null, null);
            // The factory builds its server on first use, and that isn't thread-safe: the relay and a page may both be first,
            // and two API hosts on one data folder collide. Build it once, under a lock.
            Microsoft.AspNetCore.TestHost.TestServer server;
            lock (api)
            {
                server = api.Server;
            }
            // Not disposed here: a long-polling response may still be streaming from it.
#pragma warning disable CA2000
            var invoker = new HttpMessageInvoker(server.CreateHandler(http =>
            {
                http.Connection.RemoteIpAddress = IPAddress.Loopback;
                ApiFactory.ArriveOn(http, MeshCore.Api.Auth.ApiEndpointKind.Internal); // the website uses the API's internal endpoint
            }));
#pragma warning restore CA2000
            return await invoker.SendAsync(request, cancellationToken);
        }
    }
}
/// <summary>S-06: the website as its own program, with its own sign-in cookie, reaching everything through the API program.</summary>
public class WebProgramTests
{
    [Fact]
    public async Task With_the_api_down_pages_say_so_and_carry_on_when_it_is_back()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api);
        web.Api = null; // MeshCore.Api isn't running (yet)
        using var browser = web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var page = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, page.StatusCode);
        Assert.Equal("5", page.Headers.GetValues("Retry-After").Single());
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("API unreachable", html, StringComparison.Ordinal);
        Assert.Contains("http-equiv=\"refresh\"", html, StringComparison.Ordinal);

        // A page's script gets a problem, not HTML.
        using var fetch = new HttpRequestMessage(HttpMethod.Get, "/Account/Setup");
        fetch.Headers.Add("X-Requested-With", "fetch");
        var problem = await browser.SendAsync(fetch);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, problem.StatusCode);
        Assert.Equal("application/problem+json", problem.Content.Headers.ContentType?.MediaType);

        // The API starts: the same request now works, with no restart of the website.
        web.Api = api;
        var again = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal("/Account/Setup", again.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task The_website_alone_sets_up_signs_in_and_shows_pages_from_the_api_program()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api);
        var browser = web.NewBrowser();

        var first = await browser.GetAsync("/");
        Assert.Equal("/Account/Setup", first.Headers.Location?.OriginalString); // the API says: no users yet
        await browser.SetupAsync();
        await api.WaitForRadioAsync();

        Assert.Contains("Dashboard", await browser.PageAsync("/"), StringComparison.Ordinal);
        Assert.Contains("Alice", await browser.PageAsync("/Contacts"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_website_alone_does_not_serve_the_api()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api);

        var response = await web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync("/api/v1/device");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("isn't on this port", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_website_alone_limits_sign_in_attempts_per_browser()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api);
        using var admin = await api.AdminClientAsync(); // the sign-in page needs an Admin to exist
        var browser = web.NewBrowser();

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await browser.LoginAsync("nobody", "not the password")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await browser.LoginAsync("nobody", "not the password")).StatusCode);
    }
}
