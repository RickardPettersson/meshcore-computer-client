using System.Net;

namespace MeshCore.Web.Tests;

/// <summary>Phase 11, task B-05: the website with the radio behind a radio bridge.</summary>
public sealed class BridgePageTests
{
    [Fact]
    public async Task The_device_page_shows_the_bridge_and_a_refused_command_says_where_to_allow_it()
    {
        using var app = new SiteFactory { ViaBridge = true, UseSimulator = true, BridgeAllowCommands = [] };
        var admin = new Browser(app);
        await admin.SetupAsync();
        await app.Api.WaitForRadioAsync();

        var device = await admin.PageAsync("/Device");
        Assert.Contains("data-bridge=\"linked\"", device, StringComparison.Ordinal);
        Assert.Contains("Test bridge", device, StringComparison.Ordinal);

        // Not "access denied": the admin may do this; the bridge has it turned off.
        var reveal = await admin.SubmitAsync("/Device/Settings", "/Device/RevealKey");
        Assert.Equal(HttpStatusCode.Redirect, reveal.StatusCode);
        Assert.Equal("/Device/Settings", reveal.Headers.Location?.OriginalString);
        var settings = await admin.PageAsync("/Device/Settings");
        Assert.Contains("turned off at the radio bridge", settings, StringComparison.Ordinal);
        Assert.Contains("Bridge:AllowCommands", settings, StringComparison.Ordinal);
    }
}
