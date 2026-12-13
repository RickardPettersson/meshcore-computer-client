using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MeshCore.Web.Tests;

/// <summary>
/// Phase 9, task S-13: the website sends the website password on every call to the API. Without it, or with the wrong
/// one, pages say so and what to do, instead of failing. <c>MeshCore.Web api-password</c> stores it encrypted.
/// </summary>
public sealed class WebsitePasswordPageTests
{
    [Fact]
    public async Task Without_a_password_on_the_website_pages_say_how_to_set_it_up()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api) { Settings = [("Web:Api:Password", "")] };
        var browser = web.NewBrowser();

        var page = await browser.GetAsync("/");
        var html = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, page.StatusCode);
        Assert.Contains("The website password isn't set up", html, StringComparison.Ordinal);
        Assert.Contains("The website has no website password (Web:Api:Password).", html, StringComparison.Ordinal);
        Assert.Contains("MeshCore.Api website-password --quiet | MeshCore.Web api-password --stdin", html, StringComparison.Ordinal);
        Assert.Contains("http-equiv=\"refresh\" content=\"10\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_password_on_the_api_pages_say_so()
    {
        using var api = new ApiFactory { Settings = [("Api:Website:Password", "")] };
        using var web = new WebOnlyFactory(api);

        var html = await (await web.NewBrowser().GetAsync("/")).Content.ReadAsStringAsync();

        Assert.Contains("The API has no website password (Api:Website:Password).", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_different_password_pages_say_the_api_refused_it_and_scripts_get_json()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api) { Settings = [("Web:Api:Password", "not-the-apis-password-0123456789abc")] };
        var browser = web.NewBrowser();

        var page = await browser.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, page.StatusCode);
        Assert.Contains("The API refused the website password", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("X-Requested-With", "fetch");
        var json = await web.CreateClient().SendAsync(request);
        Assert.Equal("application/problem+json", json.Content.Headers.ContentType?.MediaType);
        Assert.Equal("The API refused the website password", (await json.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_website_with_the_wrong_password_doesnt_get_this_computer_blocked_however_often_pages_reload()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api) { Settings = [("Web:Api:Password", "not-the-apis-password-0123456789abc")] };
        var browser = web.NewBrowser();

        for (var i = 0; i < 3 * MeshCore.Api.Auth.WebsiteLockout.Attempts; i++)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.GetAsync("/")).StatusCode);
        }

        // The relay tries too, so allow it one; well under the API's limit either way.
        var lockout = api.Services.GetRequiredService<MeshCore.Api.Auth.WebsiteLockout>();
        Assert.Null(lockout.BlockedUntil(IPAddress.Loopback));
    }

    [Fact]
    public async Task With_the_same_password_on_both_sides_the_site_works_and_signs_users_in()
    {
        using var app = new SiteFactory(); // both have ApiFactory.WebsitePassword
        var browser = new Browser(app);

        await browser.SetupAsync();

        Assert.Contains("Dashboard", await browser.PageAsync("/"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Using launch settings from src\\MeshCore.Api\\Properties\\launchSettings.json...\r\n{0}\r\n\r\n")] // from source, dotnet run prints a line first
    [InlineData("\uFEFF{0}\r\n")] // Windows PowerShell with $OutputEncoding UTF-8 with BOM puts a byte order mark first
    public async Task The_command_takes_the_last_line_of_its_input_and_stores_it_encrypted(string piped)
    {
        var folder = Directory.CreateTempSubdirectory("meshcore-api-password-").FullName;
        try
        {
            var settings = Path.Combine(folder, "appsettings.json");
            await File.WriteAllTextAsync(settings, "{\n  \"Web\": {\n    \"Api\": { \"Username\": \"website\", \"Password\": null }\n  }\n}\n");
            var data = Path.Combine(folder, "data");
            var password = ApiFactory.WebsitePassword;
            using var input = new StringReader(string.Format(System.Globalization.CultureInfo.InvariantCulture, piped, password));
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exit = await ApiPasswordCommand.RunAsync(["api-password", "--stdin", "--file", settings, $"--Web:DataDirectory={data}"], input, output, error);

            Assert.Equal(0, exit);
            Assert.Empty(error.ToString());
            Assert.DoesNotContain(password, output.ToString(), StringComparison.Ordinal);
            var stored = new ConfigurationBuilder().AddJsonFile(settings).Build()["Web:Api:Password"];
            Assert.True(SettingsProtector.IsEncrypted(stored));
            Assert.Equal(password, SettingsProtector.ForDataDirectory(data).Unprotect(stored!));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Status_says_whether_the_website_has_a_password_it_can_use()
    {
        var folder = Directory.CreateTempSubdirectory("meshcore-api-password-").FullName;
        try
        {
            var data = Path.Combine(folder, "data");
            async Task<int> Status(string password) => await ApiPasswordCommand.RunAsync(
                ["api-password", "--status", $"--Web:DataDirectory={data}", $"--Web:Api:Password={password}"], TextReader.Null, TextWriter.Null, TextWriter.Null);

            Assert.Equal(PasswordSettingStatus.NotSet, await Status(""));
            Assert.Equal(PasswordSettingStatus.Ready, await Status(SettingsProtector.ForDataDirectory(data).Protect(ApiFactory.WebsitePassword)));
            Assert.Equal(PasswordSettingStatus.Unusable, await Status(SettingsProtector.ForDataDirectory(folder).Protect(ApiFactory.WebsitePassword)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:5082", null, null)]
    [InlineData("http://localhost:5082", null, null)]
    [InlineData("https://192.168.1.10:5082", "ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89", null)]
    [InlineData("http://192.168.1.10:5082", null, "plain HTTP to another computer")]
    [InlineData("https://192.168.1.10:5082", "not-a-thumbprint", "isn't a SHA-256 thumbprint")]
    public void The_website_refuses_an_unsafe_link_to_the_api(string url, string? thumbprint, string? problem)
    {
        var settings = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Web:ApiBaseUrl"] = url,
            [WebApiOptions.ThumbprintKey] = thumbprint,
        }).Build();

        var found = WebSetup.ApiLinkProblem(settings);

        if (problem is null)
        {
            Assert.Null(found);
        }
        else
        {
            Assert.Contains(problem, found, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_command_stores_the_api_certificate_thumbprint_with_the_password()
    {
        var folder = Directory.CreateTempSubdirectory("meshcore-api-password-").FullName;
        try
        {
            var settings = Path.Combine(folder, "appsettings.json");
            await File.WriteAllTextAsync(settings, "{}");
            var written = "ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:ab:cd:ef:01:23:45:67:89";

            var exit = await ApiPasswordCommand.RunAsync(["api-password", "--stdin", "--thumbprint", written, "--file", settings,
                $"--Web:DataDirectory={Path.Combine(folder, "data")}"], new StringReader(ApiFactory.WebsitePassword), TextWriter.Null, TextWriter.Null);

            Assert.Equal(0, exit);
            var stored = new ConfigurationBuilder().AddJsonFile(settings).Build();
            Assert.Equal(written.Replace(":", "", StringComparison.Ordinal).ToUpperInvariant(), stored[WebApiOptions.ThumbprintKey]);
            Assert.Equal(1, await ApiPasswordCommand.RunAsync(["api-password", "--stdin", "--thumbprint", "1234", "--file", settings],
                new StringReader(ApiFactory.WebsitePassword), TextWriter.Null, TextWriter.Null));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("a password with spaces in it that is long enough")]
    public async Task The_command_refuses_something_that_isnt_a_website_password(string typed)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var exit = await ApiPasswordCommand.RunAsync(["api-password"], new StringReader(""), output, error, prompt: () => typed);

        Assert.Equal(1, exit);
        Assert.Contains("isn't a website password", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_check_says_whether_the_api_accepts_the_password()
    {
        using var api = new ApiFactory();
        using var unset = new ApiFactory { Settings = [("Api:Website:Password", "")] };
        var url = new Uri("http://localhost/api/v1/auth/setup-required");

        Assert.Equal((true, "accepted."), await ApiPasswordCommand.CheckAsync(url, new WebApiOptions { Password = ApiFactory.WebsitePassword }, Internal(api)));
        var (ok, verdict) = await ApiPasswordCommand.CheckAsync(url, new WebApiOptions { Password = "not-the-apis-password-0123456789abc" }, Internal(api));
        Assert.False(ok);
        Assert.StartsWith("refused", verdict, StringComparison.Ordinal);
        (ok, verdict) = await ApiPasswordCommand.CheckAsync(url, new WebApiOptions { Password = ApiFactory.WebsitePassword }, Internal(unset));
        Assert.False(ok);
        Assert.StartsWith("the API has no website password", verdict, StringComparison.Ordinal);
    }

    private static HttpMessageHandler Internal(ApiFactory api) => api.Server.CreateHandler(http =>
    {
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        ApiFactory.ArriveOn(http, MeshCore.Api.Auth.ApiEndpointKind.Internal);
    });
}
