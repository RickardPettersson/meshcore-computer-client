using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Api.Auth;
using MeshCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace MeshCore.Api.Tests;

/// <summary>
/// Phase 9, task S-12: the website proves itself on the API's internal endpoint with the website password (HTTP Basic). The
/// password alone gets nothing personal; a user's token works only on the endpoint that issued it. See docs/WEBSITE-PASSWORD.md.
/// </summary>
public sealed class WebsitePasswordTests : IDisposable
{
    private readonly ApiFactory app = new(); // with ApiFactory.WebsitePassword

    public void Dispose() => app.Dispose();

    [Fact]
    public async Task Without_the_right_password_the_internal_endpoint_answers_only_healthz()
    {
        using var none = app.WebsiteClient(password: null);
        using var wrong = app.WebsiteClient(password: ApiFactory.WebsitePassword + "x");
        using var wrongName = app.WebsiteClient(username: "someone");
        using var empty = app.WebsiteClient(password: "");

        foreach (var client in new[] { none, wrong, wrongName, empty })
        {
            var response = await client.GetAsync("/api/v1/auth/setup-required");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Empty(response.Headers.WwwAuthenticate); // no browser sign-in box
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        }
        var problem = await (await none.GetAsync("/api/v1/device")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Website password required", problem.GetProperty("title").GetString());
        problem = await (await wrong.GetAsync("/api/v1/device")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Wrong website password", problem.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Without_a_website_password_the_api_says_it_isnt_set_up()
    {
        using var unset = new ApiFactory { Settings = [("Api:Website:Password", "")] };
        using var website = unset.WebsiteClient();

        var response = await website.GetAsync("/api/v1/auth/setup-required");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(WebsitePasswordProblems.NotSetUp, response.Headers.GetValues(MeshHeaders.WebsitePassword).Single());
        Assert.Equal(HttpStatusCode.OK, (await website.GetAsync("/healthz")).StatusCode);
        using var script = unset.CreateClient(); // scripts don't need the website password
        Assert.Equal(HttpStatusCode.OK, (await script.GetAsync("/api/v1/auth/setup-required")).StatusCode);
    }

    [Fact]
    public async Task Refusals_of_the_website_say_why_and_refusals_of_a_user_dont()
    {
        using var wrong = app.WebsiteClient(password: ApiFactory.WebsitePassword + "x");
        using var website = app.WebsiteClient();

        var refused = await wrong.GetAsync("/api/v1/device");
        Assert.Equal(WebsitePasswordProblems.Wrong, refused.Headers.GetValues(MeshHeaders.WebsitePassword).Single());
        var noUser = await website.GetAsync("/api/v1/device");
        Assert.Equal(HttpStatusCode.Unauthorized, noUser.StatusCode);
        Assert.False(noUser.Headers.Contains(MeshHeaders.WebsitePassword)); // to the website: this user isn't signed in
    }

    [Theory]
    [InlineData("/api/v1/device")]
    [InlineData("/api/v1/contacts")]
    [InlineData("/api/v1/channels")]
    [InlineData("/api/v1/users")]
    [InlineData("/api/v1/auth/me")]
    public async Task The_password_alone_gets_nothing_personal(string path)
    {
        using var website = app.WebsiteClient();
        await SetUpAdminAsync(website);

        Assert.Equal(HttpStatusCode.Unauthorized, (await website.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task The_website_signs_users_in_and_acts_for_them_with_both()
    {
        using var website = app.WebsiteClient();
        Assert.True((await website.GetFromJsonAsync<JsonElement>("/api/v1/auth/setup-required")).GetProperty("setupRequired").GetBoolean());
        var token = await SetUpAdminAsync(website);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        request.Headers.Add(MeshHeaders.User, token);
        var me = await website.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal("admin", (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("username").GetString());
    }

    [Fact]
    public async Task A_token_from_the_website_is_refused_on_the_local_endpoint_and_the_reverse()
    {
        using var website = app.WebsiteClient();
        var websiteToken = await SetUpAdminAsync(website);
        using var script = app.CreateClient(); // untagged: the local endpoint
        var localToken = await SignInAsync(script);

        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", websiteToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await script.GetAsync("/api/v1/auth/me")).StatusCode);
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", localToken);
        Assert.Equal(HttpStatusCode.OK, (await script.GetAsync("/api/v1/auth/me")).StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        request.Headers.Add(MeshHeaders.User, localToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await website.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task The_local_endpoint_refuses_the_website_password()
    {
        using var script = app.CreateClient();
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("website:" + ApiFactory.WebsitePassword)));

        var response = await script.GetAsync("/api/v1/auth/setup-required");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer token required", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task The_website_alone_may_receive_live_updates_but_a_caller_without_anything_may_not()
    {
        using var website = app.WebsiteClient();
        using var nobody = app.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await website.PostAsync("/api/v1/hub/negotiate?negotiateVersion=1", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.PostAsync("/api/v1/hub/negotiate?negotiateVersion=1", null)).StatusCode);
    }

    [Fact]
    public async Task The_sixth_wrong_password_in_a_minute_blocks_the_address_even_with_the_right_one()
    {
        using var wrong = app.WebsiteClient(password: "guess-guess-guess-guess-guess-guess");
        for (var i = 0; i < WebsiteLockout.Attempts; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/v1/device")).StatusCode);
        }

        using var right = app.WebsiteClient();
        var blocked = await right.GetAsync("/api/v1/auth/setup-required");

        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.NotNull(blocked.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, (await right.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public void A_block_ends_after_five_minutes_and_old_failures_are_forgotten()
    {
        var clock = new ManualClock();
        var lockout = new WebsiteLockout(clock);
        var address = IPAddress.Parse("192.0.2.7");

        for (var i = 0; i < WebsiteLockout.Attempts - 1; i++)
        {
            Assert.False(lockout.Failed(address));
        }
        clock.Advance(TimeSpan.FromMinutes(2)); // the window is over: counting starts again
        Assert.False(lockout.Failed(address));
        Assert.Null(lockout.BlockedUntil(address));

        for (var i = 0; i < WebsiteLockout.Attempts - 2; i++)
        {
            Assert.False(lockout.Failed(address));
        }
        Assert.True(lockout.Failed(address));
        Assert.NotNull(lockout.BlockedUntil(address));
        Assert.Null(lockout.BlockedUntil(IPAddress.Parse("192.0.2.8"))); // others aren't affected

        clock.Advance(WebsiteLockout.BlockFor);
        Assert.Null(lockout.BlockedUntil(address));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("short", false)]
    [InlineData("                                        ", false)]
    [InlineData(ApiFactory.WebsitePassword, true)]
    public void A_password_typed_by_hand_must_be_long_enough(string? password, bool accepted)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("Api:Website:Password", password)]).Build();

        Assert.Equal(accepted, WebsitePassword.Problem(configuration) is null);
    }

    [Fact]
    public void A_generated_password_has_256_random_bits_in_43_safe_characters()
    {
        var one = WebsitePassword.Generate();

        Assert.Matches("^[A-Za-z0-9_-]{43}$", one);
        Assert.NotEqual(one, WebsitePassword.Generate());
    }

    [Fact]
    public async Task The_command_stores_the_password_encrypted_and_prints_it_once()
    {
        var folder = Directory.CreateTempSubdirectory("meshcore-command-").FullName;
        try
        {
            var settings = Path.Combine(folder, "appsettings.json");
            await File.WriteAllTextAsync(settings, "{\n  \"Api\": {\n    \"Website\": {\n      \"Username\": \"website\",\n      \"Password\": null\n    }\n  }\n}\n");
            var data = Path.Combine(folder, "data");
            using var output = new StringWriter();
            using var error = new StringWriter();

            var exit = await WebsitePasswordCommand.RunAsync(
                ["website-password", "--quiet", "--file", settings, $"--MeshCore:DataDirectory={data}"], output, error);

            Assert.Equal(0, exit);
            Assert.Empty(error.ToString());
            var printed = output.ToString().Trim();
            Assert.Matches("^[A-Za-z0-9_-]{43}$", printed);
            var stored = new ConfigurationBuilder().AddJsonFile(settings).Build()["Api:Website:Password"];
            Assert.True(SettingsProtector.IsEncrypted(stored));
            Assert.DoesNotContain(printed, await File.ReadAllTextAsync(settings), StringComparison.Ordinal);
            Assert.Equal(printed, SettingsProtector.ForDataDirectory(data).Unprotect(stored!));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<string> SetUpAdminAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/setup", new { username = "admin", password = "correct horse battery" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private static async Task<string> SignInAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/token", new { username = "admin", password = "correct horse battery" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
