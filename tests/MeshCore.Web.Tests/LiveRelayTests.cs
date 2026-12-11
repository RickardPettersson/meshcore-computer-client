using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.SignalR.Client;
using static MeshCore.Client.Tests.FakeRadio;

namespace MeshCore.Host.Tests;

/// <summary>
/// S-07: the website on its own has a hub for browsers (<c>/hubs/mesh</c>), fed by one relay connection to the API's hub.
/// </summary>
public class LiveRelayTests
{
    private const string RelayUser = "web-relay";
    private const string RelayPassword = "relay secret pw 1";

    [Fact]
    public async Task The_website_relays_live_updates_from_the_api_to_its_browsers()
    {
        var (api, radio) = await StartApiAsync();
        using var _ = api;
        using var web = new WebOnlyFactory(api) { RelayAccount = (RelayUser, RelayPassword) };
        await using var browser = await BrowserHubAsync(web);

        await WaitForAsync(() => browser.Relay.Contains(true));
        radio.Queue.Enqueue(ChannelMessage(0, "Bob: through the relay"));
        radio.Fake.Push([0x83]);

        await WaitForAsync(() => browser.Messages.Any(m => m.GetProperty("text").GetString() == "through the relay"));
        Assert.Contains(browser.Messages, m => m.GetProperty("senderName").GetString() == "Bob");
    }

    [Fact]
    public async Task Restarting_the_api_pauses_live_updates_then_they_resume_without_a_reload()
    {
        var (first, _) = await StartApiAsync();
        using var web = new WebOnlyFactory(first) { RelayAccount = (RelayUser, RelayPassword) };
        await using var browser = await BrowserHubAsync(web);
        await WaitForAsync(() => browser.Relay.Contains(true));

        // The API stops: the browser stays connected to the website and is told live updates are paused.
        web.Api = null;
        first.Dispose();
        await WaitForAsync(() => browser.Relay.LastOrDefault() == false);

        // It comes back (a new one, with new signing keys, so the relay must sign in again)...
        var (second, radio) = await StartApiAsync();
        using var __ = second;
        web.Api = second;
        await WaitForAsync(() => browser.Relay.LastOrDefault());

        // ...and events flow again over the same browser connection.
        radio.Queue.Enqueue(ChannelMessage(0, "Bob: back again"));
        radio.Fake.Push([0x83]);
        await WaitForAsync(() => browser.Messages.Any(m => m.GetProperty("text").GetString() == "back again"));
    }

    [Fact]
    public async Task Without_a_relay_account_browsers_are_told_live_updates_are_paused()
    {
        var (api, _) = await StartApiAsync();
        using var __ = api;
        using var web = new WebOnlyFactory(api);
        await using var browser = await BrowserHubAsync(web);

        await WaitForAsync(() => browser.Relay.Contains(false));
        Assert.DoesNotContain(true, browser.Relay);
    }

    [Fact]
    public async Task The_browser_hub_needs_a_signed_in_user()
    {
        var (api, _) = await StartApiAsync();
        using var __ = api;
        using var web = new WebOnlyFactory(api);
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(web.Server.BaseAddress, "/hubs/mesh"), o =>
            {
                o.HttpMessageHandlerFactory = _ => web.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
            })
            .Build();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => hub.StartAsync());
        Assert.False(hub.State == HubConnectionState.Connected, ex.Message);
    }

    /// <summary>An API with an Admin, a relay account (a plain User whose password is set) and a scriptable radio.</summary>
    private static async Task<(ApiFactory Api, (ConcurrentQueue<byte[]> Queue, Client.Tests.FakeRadio Fake) Radio)> StartApiAsync()
    {
        var queue = new ConcurrentQueue<byte[]>();
        var radio = ApiFactory.DefaultRadio().On(0x0A, _ => [queue.TryDequeue(out var m) ? m : [0x0A]]);
        var api = new ApiFactory { Radio = radio };
        using var admin = await api.AdminClientAsync();
        await api.WaitForRadioAsync();

        (await admin.PostAsJsonAsync("/api/v1/users", new { username = RelayUser, temporaryPassword = "temporary pass 1" })).EnsureSuccessStatusCode();
        using var relay = await api.SignInAsync(RelayUser, "temporary pass 1");
        (await relay.PostAsJsonAsync("/api/v1/auth/change-password", new { currentPassword = "temporary pass 1", newPassword = RelayPassword })).EnsureSuccessStatusCode();
        return (api, (queue, radio));
    }

    /// <summary>Signs in to the website as the Admin and opens the browser's live-update connection with that cookie.</summary>
    private static async Task<BrowserHub> BrowserHubAsync(WebOnlyFactory web)
    {
        var cookies = new CookieContainer();
        var site = new Browser(new HttpClient(new CookieContainerHandler(cookies) { InnerHandler = web.Server.CreateHandler() })
        {
            BaseAddress = web.Server.BaseAddress,
        });
        Assert.Equal(HttpStatusCode.Redirect, (await site.LoginAsync("admin", "correct horse battery")).StatusCode);

        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(web.Server.BaseAddress, "/hubs/mesh"), o =>
            {
                o.HttpMessageHandlerFactory = _ => new CookieContainerHandler(cookies) { InnerHandler = web.Server.CreateHandler() };
                o.Transports = HttpTransportType.LongPolling;
            })
            .Build();
        var browser = new BrowserHub(hub);
        hub.On<JsonElement>("message", m => browser.Messages.Enqueue(m));
        hub.On<JsonElement>("relay", s => browser.Relay.Enqueue(s.GetProperty("live").GetBoolean()));
        await hub.StartAsync();
        return browser;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for a live update.");
            await Task.Delay(20);
        }
    }

    private sealed class BrowserHub(HubConnection hub) : IAsyncDisposable
    {
        public ConcurrentQueue<JsonElement> Messages { get; } = new();

        public ConcurrentQueue<bool> Relay { get; } = new();

        public ValueTask DisposeAsync() => hub.DisposeAsync();
    }
}
