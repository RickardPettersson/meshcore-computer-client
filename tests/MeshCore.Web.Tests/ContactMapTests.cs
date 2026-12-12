namespace MeshCore.Web.Tests;

public class ContactMapTests
{
    // Simulator contacts: Alice (0x10, a companion) and Hilltop RPT (0x50, a repeater); see SimulatedRadio.
    private static readonly string Alice = string.Concat(Enumerable.Range(0x10, 32).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
    private static readonly string Hilltop = string.Concat(Enumerable.Range(0x50, 32).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public async Task Contact_list_has_a_map_box_per_contact_and_a_map_button()
    {
        using var app = new SiteFactory { UseSimulator = true };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var list = await browser.PageAsync("/Contacts");

        Assert.Contains("<form id=\"map-form\" method=\"get\" data-map-form action=\"/Contacts/Map\">", list, StringComparison.Ordinal);
        Assert.Contains($"name=\"id\" value=\"{Alice}\" form=\"map-form\"", list, StringComparison.Ordinal);
        Assert.Contains("Show all on map", list, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Map_shows_all_contacts_when_none_are_ticked_and_only_the_ticked_ones_otherwise()
    {
        using var app = new SiteFactory { UseSimulator = true };
        var browser = new Browser(app);
        await browser.SetupAsync();
        await app.WaitForRadioAsync();

        var all = await browser.GetAsync("/Contacts/Map");
        var allPage = await all.Content.ReadAsStringAsync();
        var ticked = await browser.PageAsync($"/Contacts/Map?id={Hilltop}");

        // The six simulator contacts with a position (Island RPT shares none) plus this radio, with the free
        // OpenStreetMap tiles allowed by the CSP.
        Assert.Contains("6 of all 7 contacts", allPage, StringComparison.Ordinal);
        Assert.Contains("&quot;name&quot;:&quot;Alice&quot;", allPage, StringComparison.Ordinal);
        Assert.Contains("&quot;self&quot;:true", allPage, StringComparison.Ordinal);
        Assert.Contains("https://tile.openstreetmap.org", all.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Contains("/lib/leaflet/dist/leaflet.js", allPage, StringComparison.Ordinal);
        // Only the ticked repeater (and this radio for orientation).
        Assert.Contains("1 of the 1 ticked contact(s)", ticked, StringComparison.Ordinal);
        Assert.Contains("&quot;name&quot;:&quot;Hilltop RPT&quot;", ticked, StringComparison.Ordinal);
        Assert.DoesNotContain("&quot;name&quot;:&quot;Alice&quot;", ticked, StringComparison.Ordinal);
        Assert.Contains("Show all", ticked, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0, false)]          // MeshCore's "no location"
    [InlineData(59.33, 18.07, true)]
    [InlineData(0, 18.07, true)]       // on the equator is still a place
    [InlineData(91, 0, false)]
    public void Only_real_coordinates_count_as_a_location(double lat, double lon, bool expected) =>
        Assert.Equal(expected, Web.MapViewModel.HasLocation(lat, lon));
}
