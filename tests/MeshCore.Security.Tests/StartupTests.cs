using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeshCore.Hosting;

namespace MeshCore.Security.Tests;

/// <summary>
/// S-16: what the programs refuse to start with (an unreadable secret, an unsafe address), and the website refusing an API
/// whose HTTPS certificate isn't the pinned one. Each test starts its own programs.
/// </summary>
public sealed partial class StartupTests : IDisposable
{
    private readonly string folder = Lab.NewFolder();

    public void Dispose() => Lab.DeleteFolder(folder);

    [Theory]
    [InlineData("MeshCore.Api", "Api:Website:Password")]
    [InlineData("MeshCore.Web", "Web:Api:Password")]
    public async Task A_password_encrypted_with_another_key_ring_stops_startup_without_showing_it(string program, string key)
    {
        var elsewhere = SettingsProtector.ForDataDirectory(Path.Combine(folder, "another-computer", "data")).Protect(Lab.WebsitePassword);

        var (exit, output) = await RefusedAsync(program, elsewhere);

        Assert.Equal(1, exit);
        Assert.Contains($"Can't decrypt {key}", output, StringComparison.Ordinal);
        Assert.DoesNotContain(Lab.WebsitePassword, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MeshCore.Api", "Api:Website:Password")]
    [InlineData("MeshCore.Web", "Web:Api:Password")]
    public async Task A_broken_encrypted_value_stops_startup(string program, string key)
    {
        var (exit, output) = await RefusedAsync(program, "enc:v1:CfDJ8broken-not-a-payload");

        Assert.Equal(1, exit);
        Assert.Contains($"Can't decrypt {key}", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MeshCore.Api", "Local", "http://0.0.0.0:{port}")]
    [InlineData("MeshCore.Api", "Local", "https://0.0.0.0:{port}")]
    [InlineData("MeshCore.Api", "Internal", "http://0.0.0.0:{port}")]
    [InlineData("MeshCore.Api", "Internal", "http://[::]:{port}")]
    [InlineData("MeshCore.Api", "Internal", "http://192.0.2.10:{port}")]
    [InlineData("MeshCore.Web", "ApiBaseUrl", "http://192.0.2.10:{port}")]
    public async Task Startup_refuses_an_unsafe_address(string program, string what, string url)
    {
        // Refused before anything is bound, so nothing listens on the network even for a moment.
        url = url.Replace("{port}", Lab.FreePort().ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        JsonObject settings;
        if (program == "MeshCore.Api")
        {
            var (local, @internal) = ($"http://127.0.0.1:{Lab.FreePort()}", $"http://127.0.0.1:{Lab.FreePort()}");
            settings = Lab.ApiSettings(what == "Local" ? url : local, what == "Internal" ? url : @internal);
        }
        else
        {
            settings = Lab.WebSettings(Lab.FreePort(), url);
        }

        await using var running = RunningProgram.Start(program, Path.Combine(folder, "program"), settings);
        var exit = await running.WaitForExitAsync();

        Assert.True(exit == 1, $"exit {exit}:\n{running.Output}");
        Assert.Contains("can't start", running.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_website_sends_nothing_to_an_api_whose_certificate_isnt_the_pinned_one()
    {
        var (local, @internal) = (Lab.FreePort(), Lab.FreePort());
        var internalUrl = $"https://127.0.0.1:{@internal}";
        await using var api = RunningProgram.Start("MeshCore.Api", Path.Combine(folder, "api"), Lab.ApiSettings($"http://127.0.0.1:{local}", internalUrl));
        await api.WaitUntilListeningAsync(new Uri($"http://127.0.0.1:{local}/healthz"));
        // The local port can answer before the line with the thumbprint is written: wait for it.
        var thumbprint = "";
        for (var until = DateTime.UtcNow.AddSeconds(15); thumbprint.Length == 0 && DateTime.UtcNow < until; await Task.Delay(100))
        {
            thumbprint = ThumbprintRegex().Match(api.Output).Groups[1].Value;
        }
        Assert.False(string.IsNullOrEmpty(thumbprint), api.Output);

        // A pin that doesn't match: the certificate page, naming what the API has. The password never left the website.
        var port = Lab.FreePort();
        await using (var web = RunningProgram.Start("MeshCore.Web", Path.Combine(folder, "web-wrong"), Lab.WebSettings(port, internalUrl, thumbprint: new string('A', 64))))
        {
            await web.WaitUntilListeningAsync(new Uri($"http://127.0.0.1:{port}/healthz"));
            using var browser = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var page = await browser.GetAsync("/Account/Login");
            var html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.ServiceUnavailable, page.StatusCode);
            Assert.Contains("The API's certificate doesn't match", html, StringComparison.Ordinal);
            Assert.Contains(thumbprint, html, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(api.LogFiles(), f => f.Text.Contains("website password from", StringComparison.Ordinal));

        // The right pin: the sign-in page.
        port = Lab.FreePort();
        await using (var web = RunningProgram.Start("MeshCore.Web", Path.Combine(folder, "web-right"), Lab.WebSettings(port, internalUrl, thumbprint: thumbprint)))
        {
            await web.WaitUntilListeningAsync(new Uri($"http://127.0.0.1:{port}/healthz"));
            using var browser = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Account/Login")).StatusCode);
        }
    }

    [Fact]
    public async Task A_database_password_inside_the_connection_string_stops_startup_without_showing_it()
    {
        var settings = Lab.ApiSettings($"http://127.0.0.1:{Lab.FreePort()}", $"http://127.0.0.1:{Lab.FreePort()}");
        settings["Database"] = new JsonObject { ["ConnectionString"] = "Data Source=data/meshcore.db;Password=db-secret-in-plain-sight" };

        await using var running = RunningProgram.Start("MeshCore.Api", Path.Combine(folder, "program"), settings);
        var exit = await running.WaitForExitAsync();

        Assert.True(exit == 1, $"exit {exit}:\n{running.Output}");
        Assert.Contains("can't start: Database:ConnectionString has a password in it", running.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("db-secret-in-plain-sight", running.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plain_database_password_is_encrypted_in_place_even_when_the_start_is_refused()
    {
        // SQLite has no password, so the start is refused; the secret is encrypted in the file before that.
        var settings = Lab.ApiSettings($"http://127.0.0.1:{Lab.FreePort()}", $"http://127.0.0.1:{Lab.FreePort()}");
        settings["Database"] = new JsonObject { ["Password"] = "db-secret-in-plain-sight" };

        await using var running = RunningProgram.Start("MeshCore.Api", Path.Combine(folder, "program"), settings);
        var exit = await running.WaitForExitAsync();

        Assert.True(exit == 1, $"exit {exit}:\n{running.Output}");
        Assert.Contains("SQLite has no password", running.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("db-secret-in-plain-sight", running.Output, StringComparison.Ordinal);
        var file = await File.ReadAllTextAsync(Path.Combine(folder, "program", "appsettings.json"));
        Assert.DoesNotContain("db-secret-in-plain-sight", file, StringComparison.Ordinal);
        Assert.Contains("\"Password\": \"enc:v1:", file, StringComparison.Ordinal);
    }

    /// <summary>Starts <paramref name="program"/> with <paramref name="password"/> as its website password, expecting it to stop.</summary>
    private async Task<(int Exit, string Output)> RefusedAsync(string program, string password)
    {
        var settings = program == "MeshCore.Api"
            ? Lab.ApiSettings($"http://127.0.0.1:{Lab.FreePort()}", $"http://127.0.0.1:{Lab.FreePort()}", password)
            : Lab.WebSettings(Lab.FreePort(), $"http://127.0.0.1:{Lab.FreePort()}", password);
        await using var running = RunningProgram.Start(program, Path.Combine(folder, "program"), settings);
        var exit = await running.WaitForExitAsync();
        return (exit, running.Output);
    }

    [GeneratedRegex("SHA-256 thumbprint ([0-9A-F]{64})")]
    private static partial Regex ThumbprintRegex();
}
