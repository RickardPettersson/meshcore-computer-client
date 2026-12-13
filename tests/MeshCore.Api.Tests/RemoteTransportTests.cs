using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Api.Radio;
using Microsoft.Extensions.DependencyInjection;

namespace MeshCore.Api.Tests;

/// <summary>
/// Phase 11, task B-05: the API with <c>MeshCore:Connection = bridge</c>, the radio at the far end of a real bridge link.
/// (The whole suite also runs this way with <c>MESHCORE_TESTS_VIA_BRIDGE=1</c>.)
/// </summary>
public sealed class RemoteTransportTests
{
    [Fact]
    public async Task Through_the_bridge_the_device_page_and_healthz_show_the_bridge()
    {
        using var app = new ApiFactory { ViaBridge = true, UseSimulator = true };
        await app.WaitForRadioAsync();
        using var admin = await app.AdminClientAsync();

        var device = await admin.GetFromJsonAsync<DeviceResponse>("/api/v1/device", ApiFactory.Json);
        Assert.Equal(RadioState.Connected, device!.State);
        Assert.Equal("bridge 'Test bridge' (test radio)", device.Endpoint);
        Assert.NotNull(device.Node); // the handshake went through the bridge
        var bridge = device.Bridge!;
        Assert.True(bridge.Linked);
        Assert.Equal(("Test bridge", "test radio", "127.0.0.1"), (bridge.Name, bridge.Radio, bridge.Address));

        var health = await (await app.CreateClient().GetAsync("/healthz")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Linked", health.GetProperty("bridge").GetString());
        Assert.False(health.ToString().Contains("Test bridge", StringComparison.Ordinal)); // no names without signing in
    }

    [Fact]
    public async Task Without_the_bridge_the_device_has_no_bridge_section()
    {
        using var app = new ApiFactory { ViaBridge = false };
        await app.WaitForRadioAsync();
        using var admin = await app.AdminClientAsync();

        var device = await admin.GetFromJsonAsync<DeviceResponse>("/api/v1/device", ApiFactory.Json);
        Assert.Null(device!.Bridge);
        var health = await (await app.CreateClient().GetAsync("/healthz")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(health.TryGetProperty("bridge", out _));
    }

    [Fact]
    public async Task A_command_the_bridge_refuses_is_a_clear_403_at_once()
    {
        using var app = new ApiFactory { ViaBridge = true, UseSimulator = true, BridgeAllowCommands = [] };
        await app.WaitForRadioAsync();
        using var admin = await app.AdminClientAsync();

        var watch = Stopwatch.StartNew();
        var response = await admin.GetAsync("/api/v1/device/private-key");
        watch.Stop();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ProblemTitles.TurnedOffAtBridge, problem.GetProperty("title").GetString());
        Assert.Contains("Bridge:AllowCommands", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("ExportPrivateKey", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"Took {watch.Elapsed}: it waited for a timeout instead.");

        // The radio session carries on: the next command works.
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/device/battery")).StatusCode);
        Assert.True(app.Services.GetRequiredService<MeshRadio>().Status.IsConnected);
    }

    [Fact]
    public async Task A_radio_taken_over_at_the_bridge_backs_off_like_a_tcp_radio()
    {
        var radio = ApiFactory.DefaultRadio();
        using var app = new ApiFactory { ViaBridge = true, Radio = radio };
        await app.WaitForRadioAsync();

        radio.CloseByRemote(); // what a WiFi radio does when another app connects

        var meshRadio = app.Services.GetRequiredService<MeshRadio>();
        var until = DateTime.UtcNow.AddSeconds(10);
        while (meshRadio.Status.State != RadioState.InUseElsewhere)
        {
            Assert.True(DateTime.UtcNow < until, $"State is {meshRadio.Status.State}: {meshRadio.Status.LastError}");
            await Task.Delay(20);
        }
        Assert.Contains("another app", meshRadio.Status.LastError, StringComparison.Ordinal);
    }
}
