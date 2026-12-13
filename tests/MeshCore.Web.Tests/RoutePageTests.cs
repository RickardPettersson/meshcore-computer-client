using System.Net;
using System.Text.RegularExpressions;

namespace MeshCore.Web.Tests;

/// <summary>The route map on the website (R-08): the route button, the route page, and a contact's routes.</summary>
public partial class RoutePageTests
{
    // Simulator contacts; see SimulatedRadio.
    private static readonly string Alice = string.Concat(Enumerable.Range(0x10, 32).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
    private static readonly string Hilltop = string.Concat(Enumerable.Range(0x50, 32).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));

    [GeneratedRegex("href=\"(/Messages/Route/(\\d+)\\?back=[^\"]+)\"")]
    private static partial Regex RouteLink();

    [Fact]
    public async Task A_received_message_links_to_its_route_on_a_map_with_a_list()
    {
        using var app = new SiteFactory { UseSimulator = true, SimulatorInterval = TimeSpan.FromMilliseconds(300) };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        // A message from Alice that came through Ridge, Hilltop's neighbour: Alice → Ridge → Hilltop → us.
        string? page = null;
        await WaitAsync(async () =>
        {
            var chat = await browser.PageAsync("/Messages/Channel/0");
            foreach (Match link in RouteLink().Matches(chat))
            {
                var url = WebUtility.HtmlDecode(link.Groups[1].Value);
                for (var copy = 1; copy <= 3; copy++)
                {
                    var p = await browser.PageAsync($"{url}&copy={copy}");
                    if (p.Contains("a message from Alice", StringComparison.Ordinal) && p.Contains("Copy 2", StringComparison.Ordinal)
                        && Regex.IsMatch(p, "Ridge RPT.*Hilltop RPT", RegexOptions.Singleline) && p.Contains("Repeater <span class=\"app-mono\">60</span>", StringComparison.Ordinal))
                    {
                        page = p;
                        return true;
                    }
                }
            }
            return false;
        });

        Assert.NotNull(page);
        // The list, server-rendered (works without JavaScript): the sender, the hops, this radio, with distances.
        Assert.Contains("data-route-list", page, StringComparison.Ordinal);
        Assert.Contains("Sender", page, StringComparison.Ordinal);
        Assert.Contains("This radio", page, StringComparison.Ordinal);
        Assert.Matches(@"\d+\.\d km", page);
        // A shared ID is a best guess, with the other candidate listed.
        Assert.Contains("probably", page, StringComparison.Ordinal);
        Assert.Contains("or Harbour RPT", page, StringComparison.Ordinal);
        // The copies as tabs, the signal, the map and the way back.
        Assert.Contains("Copy 2", page, StringComparison.Ordinal); // a tab per copy: Alice's flood is heard three ways
        Assert.Contains("Last hop: ", page, StringComparison.Ordinal);
        Assert.Contains("matched exactly", page, StringComparison.Ordinal);
        Assert.Contains("id=\"route-map\"", page, StringComparison.Ordinal);
        Assert.Contains("/js/route.js", page, StringComparison.Ordinal);
        Assert.Contains("href=\"/Messages/Channel/0\" aria-label=\"Back to the chat\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Contacts_show_their_known_route_and_a_foreign_back_link_is_ignored()
    {
        using var app = new SiteFactory { UseSimulator = true };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var details = await browser.PageAsync($"/Contacts/Details/{Alice}");
        var alice = await browser.PageAsync($"/Contacts/Route/{Alice}");
        var hilltop = await browser.PageAsync($"/Contacts/Route/{Hilltop}");

        Assert.Contains($"href=\"/Contacts/Route/{Alice}\"", details, StringComparison.Ordinal);
        Assert.Contains("Route on map", details, StringComparison.Ordinal);
        Assert.Contains("No known route (floods)", alice, StringComparison.Ordinal);
        Assert.Contains("messages to it flood", alice, StringComparison.Ordinal);
        Assert.Contains("data-lines=\"false\"", alice, StringComparison.Ordinal); // no line drawn for a route nobody knows
        Assert.Contains("Trace route", alice, StringComparison.Ordinal);
        Assert.Contains("is in direct range", hilltop, StringComparison.Ordinal);
        Assert.Contains("Known route: no repeaters", hilltop, StringComparison.Ordinal);
        Assert.Contains("data-lines=\"true\"", hilltop, StringComparison.Ordinal);
        Assert.Contains(">Contact</span>", hilltop, StringComparison.Ordinal);

        // A foreign back link is ignored, and an unknown message is 404.
        await browser.SubmitAsync("/Messages/Channel/0", "/Messages/Send", ("channel", "0"), ("text", "hello"));
        var chat = await browser.PageAsync("/Messages/Channel/0");
        var sentId = Regex.Matches(chat, "data-id=\"(\\d+)\"").Last().Groups[1].Value;
        var sent = await browser.PageAsync($"/Messages/Route/{sentId}?back=https://evil.example/");
        Assert.DoesNotContain("evil.example", sent, StringComparison.Ordinal);
        Assert.Contains("href=\"/Messages\" aria-label=\"Back to the chat\"", sent, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/Messages/Route/999999")).StatusCode);
    }

    [Fact]
    public async Task A_sent_channel_message_shows_its_heard_repeats()
    {
        using var app = new SiteFactory { UseSimulator = true };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        // The simulator's repeaters flood it on: Tower, Hilltop (or Harbour, which shares its ID), Ridge after Tower.
        await browser.SubmitAsync("/Messages/Channel/0", "/Messages/Send", ("channel", "0"), ("text", "anyone hear me?"));
        string chat = "", sentId = "";
        await WaitAsync(async () =>
        {
            chat = await browser.PageAsync("/Messages/Channel/0");
            sentId = Regex.Matches(chat, "class=\"app-bubble mine[^\"]*\" data-id=\"(\\d+)\"").Last().Groups[1].Value;
            var page = await browser.PageAsync($"/Messages/Route/{sentId}");
            return page.Contains("Heard repeated 3 times", StringComparison.Ordinal);
        });

        // The chat links its own message to its repeats.
        Assert.Contains($"href=\"/Messages/Route/{sentId}?back=", chat, StringComparison.Ordinal);
        Assert.Contains("title=\"Heard repeats on map\"", chat, StringComparison.Ordinal);

        var first = await browser.PageAsync($"/Messages/Route/{sentId}?copy=1");
        Assert.Contains("Heard repeats of your message", first, StringComparison.Ordinal);
        Assert.Contains("Tower RPT", first, StringComparison.Ordinal);
        Assert.Matches(@"Repeat 3 (·|&#xB7;) Ridge RPT", first); // tabs name the repeater heard
        Assert.Contains("You sent it", first, StringComparison.Ordinal);
        Assert.Contains("This radio", first, StringComparison.Ordinal);
        Assert.Contains("a repeater flooded it on", first, StringComparison.Ordinal);
        Assert.Contains("matched exactly", first, StringComparison.Ordinal);
        Assert.DoesNotContain("/Contacts/Details/" + string.Concat(Enumerable.Range(1, 6).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture))), first, StringComparison.Ordinal);

        var viaRidge = await browser.PageAsync($"/Messages/Route/{sentId}?copy=3");
        Assert.Matches(new Regex("Tower RPT.*Ridge RPT", RegexOptions.Singleline), viaRidge);
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the simulator.");
            await Task.Delay(300);
        }
    }
}
