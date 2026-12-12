using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace MeshCore.Security.Tests;

/// <summary>
/// S-16: after a full run of both programs (scripts, the website, live updates, a password change, wrong passwords of
/// every kind), no password and no token is in any log file or on either console, even with ASP.NET's own logging turned
/// up to Information.
/// </summary>
public sealed partial class LogTests
{
    [Fact]
    public async Task No_secret_reaches_a_log_after_a_full_run()
    {
        var platform = new Platform { FrameworkLogging = true }; // the strictest case: ASP.NET logs every request's address
        var secrets = new List<(string What, string Value)>
        {
            ("the website password", Lab.WebsitePassword),
            ("the Admin's password", Lab.AdminPassword),
        };
        try
        {
            await platform.InitializeAsync();
            var (bobTemporary, bobNew) = ("temporary-password-7781", "a-new-password-4412");
            var guesses = new[] { "a-wrong-website-password-5531", "a-wrong-user-password-9902" };
            secrets.AddRange([("Bob's temporary password", bobTemporary), ("Bob's new password", bobNew)]);
            secrets.AddRange(guesses.Select(g => ("a wrong guess", g)));

            // A script: signs in, reads, opens live updates with the token in the query string, adds a user.
            using var script = Lab.From("127.0.0.80", platform.Local);
            var adminToken = await Lab.TokenAsync(await Lab.SignInAsync(script, Lab.Admin, Lab.AdminPassword));
            secrets.Add(("the Admin's token", adminToken));
            script.DefaultRequestHeaders.Authorization = new("Bearer", adminToken);
            await Lab.OkAsync(script.GetAsync("/api/v1/contacts"));
            await Lab.OkAsync(script.PostAsync($"/api/v1/hub/negotiate?negotiateVersion=1&access_token={adminToken}", null));
            await Lab.OkAsync(script.PostAsJsonAsync("/api/v1/users", new { username = "bob", temporaryPassword = bobTemporary }));

            // Bob: signs in, changes his password, uses the new token; then a wrong password.
            using var bob = Lab.From("127.0.0.81", platform.Local);
            var bobToken = await Lab.TokenAsync(await Lab.SignInAsync(bob, "bob", bobTemporary));
            secrets.Add(("Bob's first token", bobToken));
            bob.DefaultRequestHeaders.Authorization = new("Bearer", bobToken);
            var changed = await Lab.TokenAsync(await bob.PostAsJsonAsync("/api/v1/auth/change-password", new { currentPassword = bobTemporary, newPassword = bobNew }));
            secrets.Add(("Bob's second token", changed));
            bob.DefaultRequestHeaders.Authorization = new("Bearer", bobToken); // revoked by the change
            Assert.Equal(HttpStatusCode.Unauthorized, (await bob.GetAsync("/api/v1/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Lab.SignInAsync(bob, "bob", guesses[1])).StatusCode);

            // Someone guessing the website password.
            using var guesser = platform.WebsiteClient("127.0.0.82", guesses[0]);
            Assert.Equal(HttpStatusCode.Unauthorized, (await guesser.GetAsync("/api/v1/contacts")).StatusCode);

            // A browser: signs in on the website, loads pages, gets live updates through the website's relay, signs out.
            var cookies = new CookieContainer();
            using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { BaseAddress = platform.Website };
            var login = await SubmitAsync(http, "/Account/Login", "/Account/Login", ("Username", Lab.Admin), ("Password", Lab.AdminPassword));
            Assert.True(login.StatusCode == HttpStatusCode.Redirect, $"{(int)login.StatusCode}: {await login.Content.ReadAsStringAsync()}");
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/Contacts")).StatusCode);
            var relay = new ConcurrentQueue<bool>();
            await using (var hub = new HubConnectionBuilder()
                .WithUrl(new Uri(platform.Website, "/hubs/mesh"), o =>
                {
                    o.Cookies = cookies;
                    o.Transports = HttpTransportType.WebSockets;
                    o.SkipNegotiation = true;
                })
                .Build())
            {
                hub.On<JsonElement>("relay", s => relay.Enqueue(s.GetProperty("live").GetBoolean()));
                await hub.StartAsync();
                var until = DateTime.UtcNow.AddSeconds(15);
                while (!relay.Contains(true))
                {
                    Assert.True(DateTime.UtcNow < until, "The website's relay never connected to the API's hub.");
                    await Task.Delay(50);
                }
            }
            secrets.AddRange(cookies.GetAllCookies().Where(c => c.Value.Length >= 16).Select(c => ($"the browser's cookie {c.Name}", c.Value)));
            await SubmitAsync(http, "/", "/Account/Logout");
        }
        finally
        {
            if (platform.Web is { } web)
            {
                await web.StopAsync(); // closes the log files
            }
            if (platform.Api is { } api)
            {
                await api.StopAsync();
            }
        }

        try
        {
            var places = platform.Api.LogFiles().Concat(platform.Web.LogFiles())
                .Append(("the API's console", platform.Api.Output))
                .Append(("the website's console", platform.Web.Output))
                .ToList();
            Assert.Contains(places, p => Path.GetFileName(p.Item1).StartsWith("audit-", StringComparison.Ordinal));
            Assert.Contains(places, p => p.Item2.Contains("Refused a wrong website password from 127.0.0.82", StringComparison.Ordinal));
            Assert.Contains(places, p => p.Item2.Contains("User 'admin' signed in", StringComparison.Ordinal));
            Assert.Contains(places, p => p.Item2.Contains("access_token=***", StringComparison.Ordinal)); // the address was logged, masked
            foreach (var (place, text) in places)
            {
                foreach (var (what, value) in secrets)
                {
                    Assert.False(text.Contains(value, StringComparison.Ordinal), $"{what} is in {place}");
                    if (value.Count(c => c == '.') == 2)
                    {
                        // A token's signature alone would be enough to forge nothing, but it would show the token was logged.
                        var signature = value[(value.LastIndexOf('.') + 1)..];
                        Assert.False(text.Contains(signature, StringComparison.Ordinal), $"part of {what} is in {place}");
                    }
                }
            }
        }
        finally
        {
            await platform.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("/api/v1/hub?access_token=eyJ.a.b", "/api/v1/hub?access_token=***")]
    [InlineData("?id=1&ACCESS_TOKEN=x-y_z&negotiateVersion=1", "?id=1&ACCESS_TOKEN=***&negotiateVersion=1")]
    [InlineData("GET /x?access_token=a HTTP/1.1 access_token=b", "GET /x?access_token=*** HTTP/1.1 access_token=***")]
    [InlineData("/api/v1/contacts?q=token", "/api/v1/contacts?q=token")]
    public void Tokens_in_addresses_are_masked(string text, string logged) => Assert.Equal(logged, MeshCore.Hosting.LogRedaction.Redact(text));

    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient http, string formPage, string action, params (string Name, string Value)[] fields)
    {
        var page = await (await http.GetAsync(formPage)).Content.ReadAsStringAsync();
        var token = AntiforgeryRegex().Match(page).Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(token), $"No antiforgery token on {formPage}:\n{page[..Math.Min(page.Length, 1500)]}");
        return await http.PostAsync(action, new FormUrlEncodedContent([.. fields.Select(f => KeyValuePair.Create(f.Name, f.Value)), KeyValuePair.Create("__RequestVerificationToken", token)]));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryRegex();
}
