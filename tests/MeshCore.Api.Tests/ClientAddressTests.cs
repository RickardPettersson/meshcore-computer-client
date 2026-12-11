using System.Net;
using System.Net.Http.Json;
using MeshCore.Api.Auth;
using Microsoft.AspNetCore.Http;

namespace MeshCore.Api.Tests;

/// <summary>
/// Phase 9, task S-04: sign-in rate limits and the log use the real client's address. The website passes each browser's
/// address to the API; the API believes it only from the website (S-12: a request with the website password on the internal
/// endpoint, or while none is set up, a caller on this computer there), never from anyone else.
/// </summary>
public sealed class ClientAddressTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("192.0.2.50");

    [Theory]
    [InlineData(true, "127.0.0.1", "192.0.2.10", "192.0.2.10")] // the website: believed
    [InlineData(true, "::ffff:127.0.0.1", "::ffff:192.0.2.10", "192.0.2.10")] // IPv4 written as IPv6 is the same client
    [InlineData(false, "127.0.0.1", "192.0.2.10", "127.0.0.1")] // a script on this computer: ignored
    [InlineData(false, "192.0.2.50", "192.0.2.10", "192.0.2.50")] // anyone else: ignored
    [InlineData(true, "127.0.0.1", null, "127.0.0.1")] // no header
    [InlineData(true, "127.0.0.1", "not an address", "127.0.0.1")]
    public void The_forwarded_address_is_believed_only_from_the_website(bool website, string direct, string? header, string expected)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(direct);
        if (website)
        {
            WebsiteAuthMiddleware.TrustClientAddress(http);
        }
        if (header is not null)
        {
            http.Request.Headers[MeshHeaders.ClientIp] = header;
        }

        Assert.Equal(IPAddress.Parse(expected), ClientAddress.Of(http));
    }

    [Fact]
    public void Two_forwarded_values_are_ignored()
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        WebsiteAuthMiddleware.TrustClientAddress(http);
        http.Request.Headers[MeshHeaders.ClientIp] = new Microsoft.Extensions.Primitives.StringValues(["192.0.2.10", "192.0.2.11"]);

        Assert.Equal(IPAddress.Loopback, ClientAddress.Of(http));
    }

    [Fact]
    public async Task A_caller_on_the_network_cannot_dodge_the_sign_in_limit_with_the_header()
    {
        using var app = new ApiFactory();
        using var api = ApiFrom(app, Lan);

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(api, forwardedFor: $"198.51.100.{i}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(api, forwardedFor: "198.51.100.99")).StatusCode);
    }

    [Fact]
    public async Task The_api_limits_each_browser_the_website_passes_on_separately()
    {
        using var app = new ApiFactory();
        using var website = ApiFrom(app, IPAddress.Loopback, ApiEndpointKind.Internal);

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(website, forwardedFor: "192.0.2.10")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(website, forwardedFor: "192.0.2.10")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(website, forwardedFor: "192.0.2.11")).StatusCode);
    }

    [Fact]
    public async Task A_local_script_is_limited_too_now()
    {
        // Before S-04, loopback callers skipped the limit (they were assumed to be the website).
        using var app = new ApiFactory();
        using var script = ApiFrom(app, IPAddress.Loopback);

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(script)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(script)).StatusCode);
    }

    [Fact]
    public async Task A_local_script_cant_dodge_the_limit_with_the_header_either()
    {
        using var app = new ApiFactory();
        using var script = ApiFrom(app, IPAddress.Loopback); // the local endpoint

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(script, forwardedFor: $"198.51.100.{i}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(script, forwardedFor: "198.51.100.99")).StatusCode);
    }

    [Fact]
    public async Task With_a_website_password_only_the_website_may_pass_on_an_address()
    {
        using var app = new ApiFactory { Settings = [("Api:Website:Password", ApiFactory.WebsitePassword)] };
        using var website = app.WebsiteClient();

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(website, forwardedFor: "192.0.2.10")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(website, forwardedFor: "192.0.2.10")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(website, forwardedFor: "192.0.2.11")).StatusCode);
    }

    private static HttpClient ApiFrom(ApiFactory app, IPAddress from, ApiEndpointKind endpoint = ApiEndpointKind.Local) =>
        new(app.Server.CreateHandler(http =>
        {
            http.Connection.RemoteIpAddress = from;
            ApiFactory.ArriveOn(http, endpoint);
        })) { BaseAddress = new Uri("http://localhost") };

    private static async Task<HttpResponseMessage> SignInAsync(HttpClient api, string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/token")
        {
            Content = JsonContent.Create(new { username = "nobody", password = "not the password" }),
        };
        if (forwardedFor is not null)
        {
            request.Headers.Add(MeshHeaders.ClientIp, forwardedFor);
        }
        return await api.SendAsync(request);
    }
}
