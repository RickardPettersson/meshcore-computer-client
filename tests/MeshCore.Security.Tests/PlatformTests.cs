using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MeshCore.Security.Tests;

/// <summary>
/// S-16: both programs running as they do on a computer, attacked over real sockets. Each attack comes from its own
/// loopback address (127.0.0.x), so blocks and rate limits it causes never touch the website on 127.0.0.1.
/// </summary>
public sealed class PlatformTests(Platform platform) : IClassFixture<Platform>
{
    [Fact]
    public async Task Without_the_right_website_password_the_internal_endpoint_answers_nothing_but_healthz()
    {
        using var caller = Lab.From("127.0.0.10", platform.Internal);

        async Task<HttpResponseMessage> Send(AuthenticationHeaderValue? auth, string path = "/api/v1/auth/setup-required")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path) { Headers = { Authorization = auth } };
            return await caller.SendAsync(request);
        }

        var none = await Send(null);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal(WebsitePasswordProblems.Missing, none.Headers.GetValues(MeshHeaders.WebsitePassword).Single());
        foreach (var (what, auth) in new[]
        {
            ("a wrong password", Lab.Basic("website", Lab.WebsitePassword + "x")),
            ("a wrong username", Lab.Basic("admin", Lab.WebsitePassword)),
            ("an empty password", Lab.Basic("website", "")),
        })
        {
            var refused = await Send(auth);
            Assert.True(refused.StatusCode == HttpStatusCode.Unauthorized, $"{what}: {(int)refused.StatusCode}");
            Assert.Equal(WebsitePasswordProblems.Wrong, refused.Headers.GetValues(MeshHeaders.WebsitePassword).Single());
        }
        foreach (var (what, auth) in new[]
        {
            ("not Basic at all", new AuthenticationHeaderValue("Basic", "!!not base64!!")),
            ("the password as a bearer token", new AuthenticationHeaderValue("Bearer", Lab.WebsitePassword)),
        })
        {
            var refused = await Send(auth);
            Assert.True(refused.StatusCode == HttpStatusCode.Unauthorized, $"{what}: {(int)refused.StatusCode}");
        }

        // Signing in isn't reachable either, and /healthz (the radio's state) is all there is without the password.
        var signIn = await Lab.SignInAsync(caller, Lab.Admin, Lab.AdminPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, signIn.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(null, "/healthz")).StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/device")]
    [InlineData("/api/v1/contacts")]
    [InlineData("/api/v1/channels")]
    [InlineData("/api/v1/channels/0/secret")]
    [InlineData("/api/v1/conversations")]
    [InlineData("/api/v1/users")]
    [InlineData("/api/v1/auth/me")]
    public async Task The_website_password_alone_gets_nothing_personal(string path)
    {
        using var website = platform.WebsiteClient();

        var response = await website.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(response.Headers.Contains(MeshHeaders.WebsitePassword)); // the password was right: the user is missing
    }

    [Fact]
    public async Task A_token_works_only_on_the_endpoint_that_issued_it()
    {
        using var script = Lab.From("127.0.0.20", platform.Local);
        using var website = platform.WebsiteClient("127.0.0.21");
        var scriptToken = await Lab.TokenAsync(await Lab.SignInAsync(script, Lab.Admin, Lab.AdminPassword));
        var websiteToken = await Lab.TokenAsync(await Lab.SignInAsync(website, Lab.Admin, Lab.AdminPassword));

        // Each on its own endpoint: fine.
        Assert.Equal(HttpStatusCode.OK, (await Me(script, bearer: scriptToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Me(website, user: websiteToken)).StatusCode);

        // A script's token, replayed through the website's door (with the website password, or on its own): refused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Me(website, user: scriptToken)).StatusCode);
        using (var bare = Lab.From("127.0.0.22", platform.Internal))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Me(bare, bearer: scriptToken)).StatusCode);
        }

        // The website's token, replayed on the scripts' endpoint: refused, as a bearer token and in the website's header.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Me(script, bearer: websiteToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Me(script, user: websiteToken)).StatusCode);

        // The website password on the scripts' endpoint: refused, alone or with the website's token.
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me"))
        {
            request.Headers.Authorization = Lab.Basic("website", Lab.WebsitePassword);
            request.Headers.Add(MeshHeaders.User, websiteToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await script.SendAsync(request)).StatusCode);
        }

        // Live updates: the token in the query string works only on its own endpoint too.
        Assert.Equal(HttpStatusCode.OK, (await script.PostAsync($"/api/v1/hub/negotiate?negotiateVersion=1&access_token={scriptToken}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await script.PostAsync($"/api/v1/hub/negotiate?negotiateVersion=1&access_token={websiteToken}", null)).StatusCode);
    }

    [Fact]
    public async Task A_forged_client_address_doesnt_dodge_the_sign_in_limit_and_never_reaches_the_log()
    {
        using var script = Lab.From("127.0.0.30", platform.Local);

        async Task<HttpStatusCode> SignIn(int i)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/token")
            {
                Content = JsonContent.Create(new { username = "nobody", password = "not the password" }),
            };
            request.Headers.Add(MeshHeaders.ClientIp, $"198.51.100.{i}");
            return (await script.SendAsync(request)).StatusCode;
        }

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await SignIn(i));
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, await SignIn(99));

        var logs = string.Concat(platform.Api.LogFiles().Select(f => f.Text));
        Assert.Contains("'nobody' from 127.0.0.30", logs, StringComparison.Ordinal); // the real caller
        Assert.DoesNotContain("198.51.100.", logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_an_account_and_the_lockout_ends()
    {
        using var admin = Lab.From("127.0.0.50", platform.Local);
        admin.DefaultRequestHeaders.Authorization = new("Bearer", await Lab.TokenAsync(await Lab.SignInAsync(admin, Lab.Admin, Lab.AdminPassword)));
        await Lab.OkAsync(admin.PostAsJsonAsync("/api/v1/users", new { username = "carol", temporaryPassword = "temporary password 7731" }));
        using var attacker = Lab.From("127.0.0.51", platform.Local);

        for (var i = 1; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Lab.SignInAsync(attacker, "carol", $"guess {i}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Locked, (await Lab.SignInAsync(attacker, "carol", "guess 5")).StatusCode);
        using var carol = Lab.From("127.0.0.52", platform.Local);
        Assert.Equal(HttpStatusCode.Locked, (await Lab.SignInAsync(carol, "carol", "temporary password 7731")).StatusCode); // even the right one

        await Task.Delay(TimeSpan.FromSeconds(3.5)); // Auth:LockoutDuration is 3 seconds here (15 minutes normally)
        Assert.Equal(HttpStatusCode.OK, (await Lab.SignInAsync(carol, "carol", "temporary password 7731")).StatusCode);
    }

    [Fact]
    public async Task Five_wrong_website_passwords_block_that_address_and_only_that_address()
    {
        using var attacker = Lab.From("127.0.0.60", platform.Internal);

        async Task<HttpResponseMessage> Try(string password, int i)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/setup-required");
            request.Headers.Authorization = Lab.Basic("website", password);
            request.Headers.Add(MeshHeaders.ClientIp, $"198.51.100.{i}"); // a forged address changes nothing
            return await attacker.SendAsync(request);
        }

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Try($"guess-{i}", i)).StatusCode);
        }
        var blocked = await Try(Lab.WebsitePassword, 9); // now even the right password
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(WebsitePasswordProblems.Blocked, blocked.Headers.GetValues(MeshHeaders.WebsitePassword).Single());
        Assert.InRange(blocked.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 290, 300);

        // The website, on its own address, carries on: the API and the website's sign-in page both answer.
        using var website = platform.WebsiteClient();
        Assert.Equal(HttpStatusCode.OK, (await website.GetAsync("/api/v1/auth/setup-required")).StatusCode);
        using var browser = new HttpClient { BaseAddress = platform.Website };
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Account/Login")).StatusCode);
        Assert.Contains(platform.Api.LogFiles(), f => f.Text.Contains("Too many wrong website passwords from 127.0.0.60", StringComparison.Ordinal));
    }

    [Fact]
    public void Both_programs_encrypted_the_plain_password_in_their_settings_file_on_start()
    {
        foreach (var (program, key) in new[] { (platform.Api, "Password"), (platform.Web, "Password") })
        {
            var text = File.ReadAllText(program.SettingsFile);
            Assert.DoesNotContain(Lab.WebsitePassword, text, StringComparison.Ordinal);
            Assert.Contains($"\"{key}\": \"enc:v1:", text, StringComparison.Ordinal);
        }
    }

    private static async Task<HttpResponseMessage> Me(HttpClient client, string? bearer = null, string? user = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        if (user is not null)
        {
            request.Headers.Add(MeshHeaders.User, user);
        }
        return await client.SendAsync(request);
    }
}
