using System.Net;
using MeshCore.Api;
using MeshCore.Api.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace MeshCore.Security.Tests;

/// <summary>
/// S-16: a block for wrong website passwords lasts five minutes, then ends. Too long to wait for, so this one test hosts
/// the API in this process (still on real loopback sockets) with a clock it can move forward.
/// </summary>
public sealed class BlockEndsTests
{
    [Fact]
    public async Task A_block_for_wrong_website_passwords_ends_after_five_minutes()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var (local, @internal) = (Lab.FreePort(), Lab.FreePort());
        using var api = new ClockedApi(clock, local, @internal);
        api.UseKestrel();
        api.StartServer();
        using var attacker = Lab.From("127.0.0.90", new Uri($"http://127.0.0.1:{@internal}"));

        async Task<HttpStatusCode> Try(string password)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/setup-required");
            request.Headers.Authorization = Lab.Basic("website", password);
            return (await attacker.SendAsync(request)).StatusCode;
        }

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Try($"guess-{i}"));
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, await Try(Lab.WebsitePassword));

        clock.Advance(TimeSpan.FromMinutes(4.9));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Try(Lab.WebsitePassword));
        clock.Advance(TimeSpan.FromMinutes(0.2));
        Assert.Equal(HttpStatusCode.OK, await Try(Lab.WebsitePassword));

        // And the slate is clean: one more wrong password doesn't block again.
        Assert.Equal(HttpStatusCode.Unauthorized, await Try("guess-again"));
        Assert.Equal(HttpStatusCode.OK, await Try(Lab.WebsitePassword));
    }

    private sealed class ClockedApi(TimeProvider clock, int local, int @internal) : WebApplicationFactory<ApiProgram>
    {
        private readonly string folder = Lab.NewFolder();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("MeshCore:DataDirectory", folder);
            builder.UseSetting("MeshCore:Connection", "simulator");
            builder.UseSetting("MeshCore:ConsoleChat", "false");
            builder.UseSetting("BatteryLog:Enabled", "false");
            builder.UseSetting("Api:Website:Password", Lab.WebsitePassword);
            builder.UseSetting("Kestrel:Endpoints:Local:Url", $"http://127.0.0.1:{local}");
            builder.UseSetting("Kestrel:Endpoints:Internal:Url", $"http://127.0.0.1:{@internal}");
            builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));
            // Only the website lockout's clock moves; the rest of the API keeps real time.
            builder.ConfigureTestServices(s => s.AddSingleton(new WebsiteLockout(clock)));
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // pooled connections keep the database file open
            Lab.DeleteFolder(folder);
        }
    }
}
