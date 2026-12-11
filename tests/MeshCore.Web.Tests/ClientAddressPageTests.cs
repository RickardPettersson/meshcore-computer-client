using System.Net;
using System.Net.Http.Json;
using MeshCore.Host.Auth;
using Microsoft.AspNetCore.Http;

namespace MeshCore.Host.Tests;

/// <summary>
/// Phase 9, task S-04: sign-in rate limits and the log use the real client's address. The website passes each browser's
/// address to the API; the API believes it only from the website (loopback until S-14), never from anyone else.
/// </summary>
public sealed class ClientAddressPageTests
{
    [Fact]
    public async Task One_browser_using_up_its_sign_in_attempts_does_not_lock_out_another()
    {
        using var app = new SiteFactory();
        using var admin = await app.AdminClientAsync(); // the sign-in page needs an Admin to exist
        var first = new Browser(app, IPAddress.Parse("192.0.2.20"));
        var second = new Browser(app, IPAddress.Parse("192.0.2.21"));

        for (var i = 0; i < 10; i++)
        {
            Assert.Contains("Wrong username or password.", await WrongSignInAsync(first), StringComparison.Ordinal);
        }

        // If the website didn't pass on each browser's address, the API would see all ten from one caller (the website)
        // and refuse this one with "Too many attempts".
        var page = await WrongSignInAsync(second);
        Assert.Contains("Wrong username or password.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Too many attempts", page, StringComparison.Ordinal);
    }

    private static async Task<string> WrongSignInAsync(Browser browser)
    {
        var response = await browser.SubmitAsync("/Account/Login", "/Account/Login", ("Username", "nobody"), ("Password", "not the password"));
        return await response.Content.ReadAsStringAsync();
    }
}
