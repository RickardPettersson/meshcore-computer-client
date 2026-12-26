using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Client;
using MeshCore.Client.Tests;
using MeshCore.Data;
using MeshCore.Api.Radio;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using static MeshCore.Client.Tests.FakeRadio;

namespace MeshCore.Web.Tests;

public class UnreadPageTests
{
    [Fact]
    public async Task A_muted_chat_is_greyed_out_and_left_out_of_the_badge_but_shows_what_is_new_when_opened()
    {
        var queue = new ConcurrentQueue<byte[]>([ChannelMessage(0, "Bob: one"), ChannelMessage(0, "Bob: two")]);
        var radio = ApiFactory.DefaultRadio().On(0x0A, _ => [queue.TryDequeue(out var m) ? m : [0x0A]]);
        using var app = new SiteFactory { Radio = radio };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var before = await browser.PageAsync("/Messages");
        var mute = await browser.SubmitAsync("/Messages", "/Messages/Mute", ("key", "c:0"), ("muted", "true"));
        var list = await browser.PageAsync("/Messages");
        var count = await browser.PageAsync("/Messages/UnreadCount");
        var opened = await browser.PageAsync("/Messages/Channel/0");
        var openedAgain = await browser.PageAsync("/Messages/Channel/0");

        Assert.Contains("data-unread-total=\"2\"", before, StringComparison.Ordinal);
        Assert.DoesNotContain("app-muted", before, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, mute.StatusCode);
        // The list: greyed out with a grey "2", and nothing in the navigation badge.
        Assert.Contains("app-muted", list, StringComparison.Ordinal);
        Assert.Contains("text-bg-secondary\" aria-label=\"2 unread (muted)\"", list, StringComparison.Ordinal);
        Assert.Contains("data-unread-total=\"0\" data-muted-chats=\"c:0\"", list, StringComparison.Ordinal);
        Assert.Contains("\"total\":0", count, StringComparison.Ordinal);
        // Opening it shows where the new messages start (above "one"), once.
        Assert.Matches("(?s)data-new-divider.*Bob.*one.*two", opened);
        Assert.Contains("bi-bell-slash\" aria-hidden=\"true\"></i> Muted</button>", opened, StringComparison.Ordinal);
        Assert.DoesNotContain("data-new-divider", openedAgain, StringComparison.Ordinal);
    }
}

public class LiveWebTests
{
    [Fact]
    public async Task Chat_page_sends_with_fetch_and_gets_json_back()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var response = await browser.SubmitWithHeaderAsync("/Messages/Channel/0", "/Messages/Send", ("X-Requested-With", "fetch"), ("channel", "0"), ("text", "via fetch"));
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("via fetch", json.GetProperty("text").GetString());
        Assert.Equal("Sent", json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Fetch_send_errors_come_back_as_json()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var tooLong = new string('x', 2000); // 13 messages: more than TextSplitter.MaxParts
        var response = await browser.SubmitWithHeaderAsync("/Messages/Channel/0", "/Messages/Send", ("X-Requested-With", "fetch"), ("channel", "0"), ("text", tooLong));
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("The message is too long: it would take 13 messages, and the most is 10.", json.GetProperty("error").GetString());
        Assert.Equal(tooLong, json.GetProperty("remaining").GetString());
        Assert.DoesNotContain(app.Radio!.Received, f => f[0] == 0x03); // nothing was sent
    }

    private static readonly string LongText = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"word{i}")); // 410 bytes: 3 messages

    [Fact]
    public async Task A_message_longer_than_the_limit_goes_out_as_several_split_between_words()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();
        var page = await browser.PageAsync("/Messages/Channel/0");

        var response = await browser.SubmitWithHeaderAsync("/Messages/Channel/0", "/Messages/Send", ("X-Requested-With", "fetch"), ("channel", "0"), ("text", LongText));
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);

        Assert.Contains("data-byte-limit=\"154\" data-max-parts=\"10\"", page, StringComparison.Ordinal); // 160 - "Base: "
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var parts = json.EnumerateArray().Select(m => m.GetProperty("text").GetString()!).ToList();
        Assert.Equal(3, parts.Count);
        Assert.All(parts, p => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(p), 1, 154));
        Assert.Equal(LongText, string.Join(' ', parts)); // every word whole, in order
        Assert.Equal(3, app.Radio!.Received.Count(f => f[0] == 0x03));
        // A second apart, so each part has its own send time and every app shows them in order.
        var sentAt = json.EnumerateArray().Select(m => m.GetProperty("senderTimestamp").GetDateTimeOffset()).ToList();
        Assert.True(sentAt[0] < sentAt[1] && sentAt[1] < sentAt[2], string.Join(", ", sentAt));
    }

    [Fact]
    public async Task When_a_part_fails_what_was_not_sent_comes_back()
    {
        var sends = 0;
        var radio = ApiFactory.DefaultRadio().On(0x03, _ => [Interlocked.Increment(ref sends) == 1 ? Ok : Error(3)]);
        using var app = new SiteFactory { Radio = radio };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var response = await browser.SubmitWithHeaderAsync("/Messages/Channel/0", "/Messages/Send", ("X-Requested-With", "fetch"), ("channel", "0"), ("text", LongText));
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
        var stored = await app.Services.GetRequiredService<MeshRadio>().Store.GetMessagesAsync(channelIndex: 0);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.StartsWith("Sent 1 of 3 parts; the rest wasn't sent: ", json.GetProperty("error").GetString(), StringComparison.Ordinal);
        var first = stored.Single(m => m.Status == DeliveryStatus.Sent).Text;
        Assert.Equal(LongText, first + " " + json.GetProperty("remaining").GetString());
        Assert.Equal(2, sends); // stopped at the failed part
    }

    [Fact]
    public async Task Without_javascript_a_long_private_message_is_split_too()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();
        var alice = (await app.Services.GetRequiredService<MeshRadio>().Store.GetContactsAsync()).Single().PublicKey;

        var response = await browser.SubmitAsync($"/Messages/Direct/{alice}", "/Messages/Send", ("contact", alice), ("text", LongText));
        var stored = await app.Services.GetRequiredService<MeshRadio>().Store.GetMessagesAsync(contactKeyPrefix: alice[..12]);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(3, stored.Count);
        Assert.All(stored, m => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(m.Text), 1, 160));
        Assert.Equal(LongText, string.Join(' ', stored.OrderBy(m => m.Id).Select(m => m.Text)));
    }

    [Fact]
    public async Task Opening_a_chat_marks_it_read_and_updates_returns_newer_messages()
    {
        var queue = new ConcurrentQueue<byte[]>([ChannelMessage(0, "Bob: unread one")]);
        var radio = ApiFactory.DefaultRadio().On(0x0A, _ => [queue.TryDequeue(out var m) ? m : [0x0A]]);
        using var app = new SiteFactory { Radio = radio };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var dashboard = await browser.PageAsync("/");
        Assert.Contains("data-unread-total=\"1\"", dashboard, StringComparison.Ordinal);

        var chat = await browser.PageAsync("/Messages/Channel/0");
        Assert.Contains("data-conversation=\"c:0\"", chat, StringComparison.Ordinal);
        Assert.Contains("data-unread-total=\"0\"", chat, StringComparison.Ordinal);

        var updates = await browser.GetAsync("/Messages/Updates?key=c:0&after=0");
        var list = await updates.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
        Assert.Equal("unread one", Assert.Single(list.EnumerateArray()).GetProperty("text").GetString());
    }

    [Fact]
    public async Task Once_signed_out_the_pages_scripts_get_401_and_pages_go_to_sign_in()
    {
        using var app = new SiteFactory();
        await new Browser(app).SetupAsync();
        // A tab left open past the 8-hour sign-in: its requests come without a valid cookie.
        using var http = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var fromScript = new HttpRequestMessage(HttpMethod.Get, "/Messages/Updates?key=c:0&after=0");
        fromScript.Headers.Add("X-Requested-With", "fetch");
        var script = await http.SendAsync(fromScript);
        var negotiate = await http.PostAsync("/hubs/mesh/negotiate?negotiateVersion=1", null);
        var page = await http.GetAsync("/Messages/Channel/0");

        Assert.Equal(HttpStatusCode.Unauthorized, script.StatusCode); // not the sign-in page's HTML
        Assert.Equal("1", script.Headers.GetValues(WebSetup.SignedOutHeader).Single());
        Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.StartsWith("/Account/Login?ReturnUrl=", page.Headers.Location?.PathAndQuery, StringComparison.Ordinal);
        var site = await (await http.GetAsync("/js/site.js")).Content.ReadAsStringAsync();
        Assert.Contains("window.meshSignedOut", site, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pages_include_the_live_script_and_pwa_manifest()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();

        var page = await browser.PageAsync("/");
        var manifest = await browser.GetAsync("/manifest.webmanifest");

        Assert.Contains("data-hub=\"/hubs/mesh\"", page, StringComparison.Ordinal);
        Assert.Contains("/js/live.js", page, StringComparison.Ordinal);
        Assert.Contains("rel=\"manifest\"", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/sw.js")).StatusCode);
    }
}

public class ChannelSenderTests
{
    [Fact]
    public async Task Channel_senders_who_are_contacts_link_to_a_private_chat()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();
        var store = app.Services.GetRequiredService<MeshStore>();
        await store.SaveIncomingAsync(FrameParser.Parse(ChannelMessage(0, "Alice: anyone around?")));
        await store.SaveIncomingAsync(FrameParser.Parse(ChannelMessage(0, "Mallory: hi all")));

        var chat = await browser.PageAsync("/Messages/Channel/0");
        var alice = Convert.ToHexStringLower(Key(10));

        Assert.Contains($"title=\"Send Alice a private message\" href=\"/Messages/Direct/{alice}\"", chat, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("title=\"Mallory isn't in your contacts yet. Tap to see how to message them privately.\" href=\"/Messages/Sender?name=Mallory&amp;channel=0\"", chat, StringComparison.Ordinal);
        Assert.Contains("data-sender-contacts=\"{&quot;Alice&quot;:", chat, StringComparison.Ordinal); // for live messages (chat.js)
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync($"/Messages/Direct/{alice}")).StatusCode);
    }

    [Fact]
    public async Task Unknown_sender_page_explains_how_to_reach_them_and_contacts_go_straight_to_chat()
    {
        using var app = new SiteFactory { Radio = ApiFactory.DefaultRadio().On(0x07, Ok) };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var page = await browser.PageAsync("/Messages/Sender?name=Mallory&channel=0");
        var alice = await browser.GetAsync("/Messages/Sender?name=Alice&channel=0");
        var advert = await browser.SubmitAsync("/Messages/Sender?name=Mallory&channel=0", "/Device/Advert",
            ("flood", "true"), ("returnUrl", "/Messages/Sender?name=Mallory&channel=0"));
        var offsite = await browser.SubmitAsync("/Device", "/Device/Advert", ("flood", "false"), ("returnUrl", "https://example.com/"));

        Assert.Contains("Mallory isn't in your contacts yet", page, StringComparison.Ordinal);
        Assert.Contains("Ask them to send an advert.", page, StringComparison.Ordinal);
        Assert.Contains("action=\"/Device/Advert\"", page, StringComparison.Ordinal);
        Assert.Contains("href=\"/Messages/Channel/0\"", page, StringComparison.Ordinal);                  // back to the channel
        Assert.Equal(HttpStatusCode.Redirect, alice.StatusCode);
        Assert.Equal($"/Messages/Direct/{Convert.ToHexStringLower(Key(10))}", alice.Headers.Location?.OriginalString, ignoreCase: true);
        Assert.Equal("/Messages/Sender?name=Mallory&channel=0", advert.Headers.Location?.OriginalString);
        Assert.Equal("/Device", offsite.Headers.Location?.OriginalString);                                   // never off-site
    }

    [Fact]
    public void Senders_are_matched_by_exact_unique_name()
    {
        static ContactResponse C(string key, string name) =>
            new(key, key[..12], name, AdvertType.Chat, false, null, 0, 0, DateTimeOffset.UnixEpoch, null, true);

        var senders = Web.ChatViewModel.SendersFrom([C("aa".PadRight(64, '1'), "Alice"), C("bb".PadRight(64, '2'), " Twin "), C("cc".PadRight(64, '3'), "Twin"), C("dd".PadRight(64, '4'), "")]);
        var model = new Web.ChatViewModel("c:0", "Public", null, null, 0, [], new Dictionary<string, string>(), 150, null, SenderContacts: senders);

        Assert.Equal(["Alice"], senders.Keys);                   // "Twin" is ambiguous, "" is skipped
        Assert.Equal("aa".PadRight(64, '1'), model.SenderKey("Alice "));
        Assert.Null(model.SenderKey("alice"));                     // names are case-sensitive on the mesh
        Assert.Null(model.SenderKey("Twin"));
        Assert.Null(model.SenderKey(null));
    }
}
