using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Client.Tests;
using MeshCore.Data;
using MeshCore.Host.Api;
using MeshCore.Host.Radio;
using MeshCore.Host.Web;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using static MeshCore.Client.Tests.FakeRadio;

namespace MeshCore.Host.Tests;

public class BatteryWebTests
{
    private static readonly string Alice = Convert.ToHexStringLower(Key(10));

    [Fact]
    public async Task Mark_a_contact_and_see_its_history_graph()
    {
        using var app = new SiteFactory
        {
            Radio = ApiFactory.DefaultRadio().On(0x27, _ => [Concat([0x06, 0x00], U32(1), U32(0)), Concat([0x8B, 0], Key(10)[..6], [1, 116, 0x01, 0x9F])]),
        };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var before = await browser.PageAsync($"/Contacts/Details/{Alice}");
        var mark = await browser.SubmitAsync($"/Contacts/Details/{Alice}", "/Contacts/Mine", ("key", Alice), ("mine", "true"));
        var store = app.Services.GetRequiredService<MeshStore>();
        await store.AddBatteryReadingAsync(Alice, 4100, 19.04, "telemetry", default);
        await store.AddBatteryReadingAsync(Alice, null, "no answer");
        await store.AddBatteryReadingAsync(Alice, 4150, 20.5, "telemetry", default);
        await store.AddBatteryReadingAsync(Alice, 4140, 21.25, "telemetry", default);
        var after = await browser.PageAsync($"/Contacts/Details/{Alice}");
        var list = await browser.PageAsync("/Battery");
        var graph = await browser.PageAsync($"/Battery/History?node={Alice}&days=1");

        Assert.Contains("Mark as my device", before, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Redirect, mark.StatusCode);
        Assert.Contains("btn btn-success", after, StringComparison.Ordinal);                 // the "My device ✓" button
        Assert.Contains($"href=\"/Battery/History?node={Alice}\"", list, StringComparison.Ordinal);
        Assert.Contains("Alice", list, StringComparison.Ordinal);
        Assert.Contains("<svg class=\"app-bchart\"", graph, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(graph, "<polyline class=\"line\""));  // 4.15 → 4.14 (the first point stands alone)
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(graph, "<rect class=\"miss\""));
        Assert.Contains("1 without an answer", graph, StringComparison.Ordinal);

        // Temperature: rounded to 0.1 °C, newest shown in the list, its own graph and a table column on the history page.
        Assert.Contains($"href=\"/Contacts/Details/{Alice}\"", list, StringComparison.Ordinal); // name opens the contact
        Assert.Contains("21.3 °C", list, StringComparison.Ordinal);
        Assert.Contains("<svg class=\"app-bchart app-tchart\"", graph, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(graph, "<polyline class=\"tline\""));
        Assert.Contains("19.0 °C", graph, StringComparison.Ordinal);
        Assert.Contains("<th class=\"text-end\">Temp</th>", graph, StringComparison.Ordinal);
    }

    [Fact]
    public async Task My_devices_is_in_the_menu_and_hides_temperature_when_there_is_none()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();
        await app.Services.GetRequiredService<MeshStore>().AddBatteryReadingAsync(BatteryReadingEntity.Self, 4000, "radio");

        var list = await browser.PageAsync("/Battery");
        var graph = await browser.PageAsync("/Battery/History?node=self&days=1");

        Assert.Contains("class=\"nav-link active\" aria-current=\"page\" href=\"/Battery\"", list, StringComparison.Ordinal);
        Assert.Contains("href=\"/Device\"", list, StringComparison.Ordinal); // this radio's name opens the Device page
        Assert.DoesNotContain("°C", list, StringComparison.Ordinal);
        Assert.DoesNotContain("app-tchart", graph, StringComparison.Ordinal);
        Assert.DoesNotContain(">Temp</th>", graph, StringComparison.Ordinal);
    }

    [Fact]
    public async Task This_radio_has_a_history_page_linked_from_the_device_page()
    {
        using var app = new SiteFactory();
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var device = await browser.PageAsync("/Device");
        var empty = await browser.PageAsync("/Battery/History?node=self");
        await app.Services.GetRequiredService<BatteryLogService>().RunOnceAsync();
        var one = await browser.PageAsync("/Battery/History?node=self&days=30");

        Assert.Contains("href=\"/Battery/History?node=self\"", device, StringComparison.Ordinal);
        Assert.Contains("No checks in this period yet", empty, StringComparison.Ordinal);
        Assert.Contains("84%", one, StringComparison.Ordinal);
        Assert.Matches("<a class=\"btn btn-primary\"[^>]*aria-current=\"page\"[^>]*>30 days</a>", one);
    }
}

public class BatteryChartTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_762_000_000);

    private static BatteryReadingResponse R(int hour, int? mv) =>
        new(T0.AddHours(hour), mv, mv / 1000.0, mv is { } m ? BatteryLevel.Percent(m) : null, mv is null ? "no answer" : "telemetry");

    [Fact]
    public void Line_breaks_at_silences_and_long_gaps()
    {
        var svg = BatteryChart.Render([R(0, 4100), R(1, 4080), R(2, null), R(3, 4000), R(4, 3990), R(10, 3950), R(11, 3940)],
            T0, T0.AddHours(12), TimeSpan.FromHours(1)).ToString()!;

        Assert.Equal(3, System.Text.RegularExpressions.Regex.Count(svg, "<polyline")); // 0–1, 3–4, 10–11
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(svg, "<rect class=\"miss\""));
        Assert.Contains("4.0 V", svg, StringComparison.Ordinal);
        Assert.Contains(">67%<", svg, StringComparison.Ordinal);    // right axis: 3.8 V ≈ 67%
    }
}
