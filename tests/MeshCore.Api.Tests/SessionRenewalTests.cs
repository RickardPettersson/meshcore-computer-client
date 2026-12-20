using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Contracts;
using Microsoft.IdentityModel.JsonWebTokens;

namespace MeshCore.Api.Tests;

/// <summary>"Keep me signed in" gives a longer token, and a token in use can be renewed (so phones stay signed in).</summary>
public class SessionRenewalTests
{
    private static async Task<JsonElement> SignInAsync(HttpClient anon, bool rememberMe)
    {
        var response = await anon.PostAsJsonAsync("/api/v1/auth/token", new { username = "admin", password = "correct horse battery", rememberMe });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
    }

    private static async Task<HttpResponseMessage> RenewAsync(HttpClient anon, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/renew");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return await anon.SendAsync(request);
    }

    private static TimeSpan Left(JsonElement token) => token.GetProperty("expiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow;

    private static string Access(JsonElement token) => token.GetProperty("accessToken").GetString()!;

    private static bool Remembered(JsonElement token) =>
        new JsonWebToken(Access(token)).TryGetClaim(MeshClaims.Remember, out var claim) && claim.Value == "true";

    [Fact]
    public async Task Keep_me_signed_in_lasts_30_days_and_renewing_keeps_the_kind_of_sign_in()
    {
        using var app = new ApiFactory();
        await app.AdminClientAsync();
        var anon = app.CreateClient();

        var normal = await SignInAsync(anon, rememberMe: false);
        var remembered = await SignInAsync(anon, rememberMe: true);
        Assert.InRange(Left(normal), TimeSpan.FromHours(7.9), TimeSpan.FromHours(8));
        Assert.InRange(Left(remembered), TimeSpan.FromDays(29.9), TimeSpan.FromDays(30));
        Assert.False(Remembered(normal));
        Assert.True(Remembered(remembered));

        var renewedNormal = await RenewAsync(anon, Access(normal));
        var renewedRemembered = await RenewAsync(anon, Access(remembered));
        Assert.Equal(HttpStatusCode.OK, renewedNormal.StatusCode);
        Assert.Equal(HttpStatusCode.OK, renewedRemembered.StatusCode);
        var freshNormal = await renewedNormal.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
        var freshRemembered = await renewedRemembered.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
        Assert.InRange(Left(freshNormal), TimeSpan.FromHours(7.9), TimeSpan.FromHours(8));
        Assert.InRange(Left(freshRemembered), TimeSpan.FromDays(29.9), TimeSpan.FromDays(30));
        Assert.False(Remembered(freshNormal));
        Assert.True(Remembered(freshRemembered));
        Assert.Equal("admin", freshRemembered.GetProperty("user").GetProperty("username").GetString());

        // Changing the password keeps "keep me signed in" too.
        var rememberedClient = app.CreateClient();
        rememberedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Access(freshRemembered));
        var changed = await rememberedClient.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = "correct horse battery", newPassword = "another long secret" });
        changed.EnsureSuccessStatusCode();
        Assert.True(Remembered(await changed.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json)));
    }

    [Fact]
    public async Task Only_a_valid_sign_in_can_be_renewed()
    {
        using var app = new ApiFactory();
        await app.AdminClientAsync();
        var anon = app.CreateClient();
        var remembered = await SignInAsync(anon, rememberMe: true);

        Assert.Equal(HttpStatusCode.Unauthorized, (await RenewAsync(anon, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RenewAsync(anon, "not-a-token")).StatusCode);

        // A password change ends every other sign-in, remembered ones included: they can't be renewed either.
        var other = app.CreateClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Access(await SignInAsync(anon, rememberMe: false)));
        (await other.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = "correct horse battery", newPassword = "another long secret" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await RenewAsync(anon, Access(remembered))).StatusCode);
    }
}
