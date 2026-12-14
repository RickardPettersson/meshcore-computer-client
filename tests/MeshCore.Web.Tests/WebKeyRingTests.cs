using System.Net;
using MeshCore.Data;
using MeshCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshCore.Web.Tests;

/// <summary>The website's keys, kept by the API (KUBERNETES-PLAN K-02): no key files, one ring for every replica.</summary>
public class WebKeyRingTests
{
    [Fact]
    public async Task Another_website_on_the_same_api_accepts_the_sign_in_and_neither_keeps_key_files()
    {
        using var api = new ApiFactory();
        using var first = new WebOnlyFactory(api);
        var browser = first.NewBrowser();
        await api.WaitForRadioAsync();
        var setup = await browser.SubmitAsync("/Account/Setup", "/Account/Setup",
            ("Username", "admin"), ("Password", "correct horse battery"), ("ConfirmPassword", "correct horse battery"));
        var cookie = setup.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(WebSetup.AuthCookieName + "=", StringComparison.Ordinal)).Split(';')[0];

        // A second replica, or the website started again with an empty data folder: the same keys, from the API.
        using var second = new WebOnlyFactory(api);
        using var client = second.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", cookie);
        var page = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Dashboard", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.NotEmpty(await api.Services.GetRequiredService<KeyRingTables>().ReadAsync(KeyRingNames.Website));
        Assert.False(Directory.Exists(Path.Combine(first.DataDirectory, "keys")));
        Assert.False(Directory.Exists(Path.Combine(second.DataDirectory, "keys")));
    }

    [Fact]
    public async Task The_websites_keys_folder_goes_to_the_api_the_first_time_and_what_it_protected_still_opens()
    {
        using var api = new ApiFactory();
        var dataDir = Path.Combine(Path.GetTempPath(), "mcc-tests", "webkeys-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Before 2.4: the website's keys in its data folder, protecting its sign-in cookies.
            var cookie = HostingSetup.KeyRing(dataDir).CreateProtector("test").Protect("a sign-in");
            var files = Directory.GetFiles(Path.Combine(dataDir, "keys"), "*.xml").Length;
            var repository = new ApiKeyRepository(new ToApi(api), dataDir, NullLogger<ApiKeyRepository>.Instance);

            var services = new ServiceCollection().AddLogging();
            services.AddMeshCoreDataProtection(new ConfigurationBuilder().Build(), _ => repository);
            var protector = services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>().CreateProtector("test");

            Assert.Equal("a sign-in", protector.Unprotect(cookie));
            var tables = api.Services.GetRequiredService<KeyRingTables>();
            var moved = await tables.ReadAsync(KeyRingNames.Website);
            Assert.Equal(files, moved.Count);
            Assert.DoesNotContain(await tables.ReadAsync(KeyRingNames.Api), e => moved.Any(m => m.Name == e.Name)); // its own ring
            Assert.Equal(files, repository.GetAllElements().Count); // read again: nothing sent twice
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public void The_website_does_not_read_its_keys_while_it_starts()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api);
        Assert.DoesNotContain(web.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s.GetType().FullName == HostingSetup.KeyPreloadService);
    }

    [Fact]
    public async Task While_the_api_is_down_the_keys_say_so_and_pages_retry()
    {
        using var api = new ApiFactory();
        using var web = new WebOnlyFactory(api);
        var browser = web.NewBrowser();
        await browser.SetupAsync();
        // The website's own key ring client (website password, no user), as Data Protection uses it.
        var repository = new ApiKeyRepository(web.Services.GetRequiredService<IHttpClientFactory>(), web.DataDirectory, NullLogger<ApiKeyRepository>.Instance);
        web.Api = null;
        Assert.Throws<ApiUnreachableException>(() => repository.GetAllElements());
        web.Api = api;
        Assert.NotEmpty(repository.GetAllElements());
    }

    /// <summary>The website's key ring client, straight to the API's internal endpoint with the website password.</summary>
    private sealed class ToApi(ApiFactory api) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = api.WebsiteClient();
            client.BaseAddress = new Uri("http://localhost/api/v1/");
            return client;
        }
    }
}
