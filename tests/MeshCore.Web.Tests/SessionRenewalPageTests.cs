using System.Net;

namespace MeshCore.Web.Tests;

/// <summary>A sign-in in use is renewed, so a phone isn't signed out a fixed time after signing in.</summary>
public class SessionRenewalPageTests
{
    private static string? AuthCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.FirstOrDefault(c => c.StartsWith("MeshCore.Auth=", StringComparison.Ordinal))
            : null;

    [Fact]
    public async Task A_sign_in_in_use_is_renewed_and_keeps_going_past_its_first_token()
    {
        // Short tokens so the test can outlive one: renewed once they're half used up.
        using var app = new SiteFactory { Settings = [("Auth:TokenLifetime", "00:00:06"), ("Auth:RememberedTokenLifetime", "00:00:08")] };
        var admin = new Browser(app);
        await admin.SetupAsync();

        var browser = new Browser(app);
        var signIn = await browser.SubmitAsync("/Account/Login", "/Account/Login",
            ("Username", "admin"), ("Password", "correct horse battery"), ("RememberMe", "true"));
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Contains("expires=", AuthCookie(signIn)!, StringComparison.OrdinalIgnoreCase); // kept when the browser closes

        Assert.Null(AuthCookie(await browser.GetAsync("/"))); // too new to renew

        await Task.Delay(TimeSpan.FromSeconds(4.5));
        var renewed = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.Contains("expires=", AuthCookie(renewed) ?? "(no new cookie)", StringComparison.OrdinalIgnoreCase);

        // Past the first token's 8 seconds, still signed in.
        await Task.Delay(TimeSpan.FromSeconds(4.5));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task Without_keep_me_signed_in_the_cookie_still_outlives_the_browser()
    {
        // A phone's browser is closed in the background now and then; a cookie that ended with it signed the phone out.
        using var app = new SiteFactory { Settings = [("Auth:TokenLifetime", "00:00:06")] };
        var admin = new Browser(app);
        await admin.SetupAsync();

        var browser = new Browser(app);
        var signIn = await browser.SubmitAsync("/Account/Login", "/Account/Login",
            ("Username", "admin"), ("Password", "correct horse battery"));
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Contains("expires=", AuthCookie(signIn)!, StringComparison.OrdinalIgnoreCase);

        await Task.Delay(TimeSpan.FromSeconds(3.5));
        var renewed = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        Assert.Contains("expires=", AuthCookie(renewed) ?? "(no new cookie)", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_sign_in_left_unused_still_ends()
    {
        using var app = new SiteFactory { Settings = [("Auth:TokenLifetime", "00:00:03")] };
        var browser = new Browser(app);
        await browser.SetupAsync();
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(3.5));
        var later = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, later.StatusCode);
        Assert.StartsWith("/Account/Login", later.Headers.Location?.OriginalString.Replace("http://localhost", "", StringComparison.Ordinal), StringComparison.Ordinal);
    }
}
