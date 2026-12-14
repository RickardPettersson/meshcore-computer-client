using System.Net;
using MeshCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MeshCore.Web.Tests;

/// <summary>The website in container mode, and the setup code on its setup page (KUBERNETES-PLAN K-03).</summary>
public class ContainerWebTests
{
    private const string Code = "setup-code-for-tests-0123456789";

    [Fact]
    public async Task The_website_answers_its_probe_without_signing_in_even_while_the_api_is_down()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api);
        using var client = web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode); // before setup: no redirect
        web.Api = null;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode); // a restart wouldn't bring the API back
    }

    [Fact]
    public async Task With_a_setup_code_the_setup_page_asks_for_it_and_refuses_a_wrong_one()
    {
        using var app = new SiteFactory { Settings = [("MeshCore:SetupCode", Code)] };
        var browser = new Browser(app);

        Assert.Contains("Setup code", await browser.PageAsync("/Account/Setup"), StringComparison.Ordinal);
        var wrong = await browser.SubmitAsync("/Account/Setup", "/Account/Setup",
            ("Username", "admin"), ("Password", "correct horse battery"), ("ConfirmPassword", "correct horse battery"), ("SetupCode", "not the code"));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Contains("Wrong setup code", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var right = await browser.SubmitAsync("/Account/Setup", "/Account/Setup",
            ("Username", "admin"), ("Password", "correct horse battery"), ("ConfirmPassword", "correct horse battery"), ("SetupCode", Code));
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.Contains("Dashboard", await browser.PageAsync("/"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task In_container_mode_without_a_setup_code_the_setup_page_says_what_to_do()
    {
        using var app = new SiteFactory { Settings = [(ContainerMode.Key, "true")] };
        var browser = new Browser(app);

        var page = await browser.PageAsync("/Account/Setup");

        Assert.Contains("Setup is closed", page, StringComparison.Ordinal);
        Assert.Contains("MeshCore__SetupCode", page, StringComparison.Ordinal);
        Assert.DoesNotContain("Create Admin account", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Behind_the_clusters_ingress_the_sign_in_cookie_is_marked_secure()
    {
        using var app = new SiteFactory { Settings = [(ContainerMode.Key, "true"), ("MeshCore:SetupCode", Code)] };
        var browser = new Browser(app);

        var setup = await browser.SubmitWithHeaderAsync("/Account/Setup", "/Account/Setup", ("X-Forwarded-Proto", "https"),
            ("Username", "admin"), ("Password", "correct horse battery"), ("ConfirmPassword", "correct horse battery"), ("SetupCode", Code));

        Assert.Equal(HttpStatusCode.Redirect, setup.StatusCode);
        var cookie = setup.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(WebSetup.AuthCookieName + "=", StringComparison.Ordinal));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }
}
