using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Client.Tests;
using MeshCore.Data;
using MeshCore.Api.Endpoints;
using MeshCore.Api.Radio;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using static MeshCore.Client.Tests.FakeRadio;

namespace MeshCore.Api.Tests;

public class BatteryStoreTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_762_000_000);

    private static Contact ContactFrame(byte seed, string name) => Assert.IsType<Contact>(FrameParser.Parse(Contact(seed, name)));

    [Fact]
    public async Task My_device_survives_contact_syncs_from_the_radio()
    {
        await using var db = await TestDb.CreateAsync();
        var store = new MeshStore(db, new FakeTimeProvider(T0));
        await store.SaveContactsAsync([ContactFrame(10, "Alice")], fullList: true);
        var key = Convert.ToHexStringLower(Key(10));

        Assert.True(await store.SetMineAsync(key.ToUpperInvariant(), true));
        await store.SaveContactsAsync([ContactFrame(10, "Alice renamed")], fullList: true); // the radio knows nothing about it

        Assert.True(Assert.Single(await store.GetContactsAsync()).IsMine);
        Assert.False(await store.SetMineAsync(new string('f', 64), true));
    }

    [Fact]
    public async Task Readings_keep_answers_and_silences_and_old_ones_are_pruned()
    {
        await using var db = await TestDb.CreateAsync();
        var time = new FakeTimeProvider(T0);
        var store = new MeshStore(db, time);

        await store.AddBatteryReadingAsync("self", 4100, "radio");
        time.Advance(TimeSpan.FromHours(1));
        await store.AddBatteryReadingAsync("self", 4050, "radio");
        time.Advance(TimeSpan.FromHours(1));
        await store.AddBatteryReadingAsync("self", null, "not connected");
        await store.AddBatteryReadingAsync("ABCD", 3900, "telemetry");

        var latest = await store.GetLatestBatteryReadingsAsync();
        var history = await store.GetBatteryReadingsAsync("self", T0.AddMinutes(30));

        Assert.Null(latest["self"].Latest.Millivolts);                   // the last check got no answer…
        Assert.Equal(4050, latest["self"].LastAnswer!.Millivolts);       // …the last answer is kept apart
        Assert.Equal(3900, latest["abcd"].Latest.Millivolts);            // keys are stored lowercase
        Assert.Equal([4050, null], history.Select(r => r.Millivolts));   // oldest first, since the given time
        Assert.Equal(1, await store.PruneBatteryReadingsAsync(T0.AddMinutes(30)));
        Assert.Equal(3, (await store.GetBatteryReadingsAsync("self", T0.AddDays(-1))).Count + (await store.GetBatteryReadingsAsync("abcd", T0.AddDays(-1))).Count);
    }
}

public class BatteryLogTests
{
    private static readonly string Alice = Convert.ToHexStringLower(Key(10));

    private static byte[] Sent() => Concat([0x06, 0x00], U32(1), U32(0));

    /// <summary>Alice answers telemetry with 4.15 V (LPP channel 1, type 116, 0.01 V units).</summary>
    private static FakeRadio AliceAnswers() => ApiFactory.DefaultRadio()
        .On(0x27, _ => [Sent(), Concat([0x8B, 0], Key(10)[..6], [1, 116, 0x01, 0x9F, 1, 103, 0x00, 0xD7])]);

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return await r.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
    }

    [Fact]
    public async Task Hourly_check_logs_this_radio_and_my_devices()
    {
        using var app = new ApiFactory { Radio = AliceAnswers() };
        var admin = await app.AdminClientAsync();
        await app.WaitForRadioAsync();

        var marked = await Json(await admin.PutAsJsonAsync($"/api/v1/contacts/{Alice}/mine", new { mine = true }));
        await app.Services.GetRequiredService<BatteryLogService>().RunOnceAsync();
        var devices = (await Json(await admin.GetAsync("/api/v1/battery"))).EnumerateArray().ToList();
        var history = await Json(await admin.GetAsync($"/api/v1/battery/{Alice}?days=1"));

        Assert.True(marked.GetProperty("isMine").GetBoolean());
        Assert.Equal(["self", Alice], devices.Select(d => d.GetProperty("node").GetString()));
        Assert.Equal(4012, devices[0].GetProperty("latest").GetProperty("millivolts").GetInt32());
        Assert.Equal("radio", devices[0].GetProperty("latest").GetProperty("note").GetString());
        Assert.Equal(4150, devices[1].GetProperty("latest").GetProperty("millivolts").GetInt32());
        Assert.Equal(96, devices[1].GetProperty("latest").GetProperty("percent").GetInt32()); // 4.15 V
        var reading = Assert.Single(history.GetProperty("readings").EnumerateArray());
        Assert.Equal("telemetry", reading.GetProperty("note").GetString());
        Assert.Equal(21.5, reading.GetProperty("temperatureC").GetDouble());                  // from the same telemetry answer
        Assert.Equal(JsonValueKind.Null, devices[0].GetProperty("latest").GetProperty("temperatureC").ValueKind); // this radio: none
        Assert.Equal("Alice", history.GetProperty("device").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_device_that_refuses_is_logged_without_voltage()
    {
        using var app = new ApiFactory { Radio = ApiFactory.DefaultRadio().On(0x27, [0x01, 0x02]) }; // ERR: not found
        var admin = await app.AdminClientAsync();
        await app.WaitForRadioAsync();
        await admin.PutAsJsonAsync($"/api/v1/contacts/{Alice}/mine", new { mine = true });

        await app.Services.GetRequiredService<BatteryLogService>().RunOnceAsync();
        var alice = (await Json(await admin.GetAsync("/api/v1/battery"))).EnumerateArray().Last();

        Assert.Equal(JsonValueKind.Null, alice.GetProperty("latest").GetProperty("millivolts").ValueKind);
        Assert.StartsWith("refused", alice.GetProperty("latest").GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, alice.GetProperty("lastAnswer").ValueKind);
    }

    [Fact]
    public async Task Only_admins_mark_devices_and_unknown_nodes_are_404()
    {
        using var app = new ApiFactory();
        var admin = await app.AdminClientAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"/api/v1/contacts/{new string('f', 64)}/mine", new { mine = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/battery/{new string('f', 64)}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync("/api/v1/battery")).StatusCode);
    }

    [Theory]
    [InlineData(new byte[] { 1, 116, 0x01, 0x9F }, 4150)]
    [InlineData(new byte[] { 2, 116, 0x01, 0x40, 1, 116, 0x01, 0x9F }, 4150)] // channel 1 (the node itself) wins
    [InlineData(new byte[] { 2, 116, 0x01, 0x40 }, 3200)]                     // else the first voltage
    [InlineData(new byte[] { 1, 103, 0x00, 0xD7 }, null)]                     // temperature only
    public void Voltage_is_taken_from_the_telemetry(byte[] lpp, int? millivolts) =>
        Assert.Equal(millivolts, BatteryLogService.VoltageOf(CayenneLpp.Decode(lpp)));

    [Theory]
    [InlineData(new byte[] { 1, 103, 0x00, 0xD7 }, 21.5)]
    [InlineData(new byte[] { 2, 103, 0x00, 0x64, 1, 103, 0xFF, 0x9C }, -10.0)] // channel 1 (the node itself) wins; below zero works
    [InlineData(new byte[] { 2, 103, 0x00, 0x64 }, 10.0)]                      // else the first temperature
    [InlineData(new byte[] { 1, 116, 0x01, 0x9F }, null)]                      // voltage only
    public void Temperature_is_taken_from_the_telemetry(byte[] lpp, double? celsius) =>
        Assert.Equal(celsius, BatteryLogService.TemperatureOf(CayenneLpp.Decode(lpp)));

    [Fact]
    public void Telemetry_shows_battery_percent_for_the_nodes_own_voltage_only()
    {
        // ch 1 voltage 4.10 V (the node's battery), ch 2 voltage 3.20 V (another sensor), ch 1 temperature 21.5 °C.
        var readings = CayenneLpp.Decode([1, 116, 0x01, 0x9A, 2, 116, 0x01, 0x40, 1, 103, 0x00, 0xD7]).Select(TelemetryReadingResponse.From).ToList();
        Assert.Equal([BatteryLevel.Percent(4100), null, null], readings.Select(r => r.BatteryPercent));
    }

    [Fact]
    public void Repeater_status_shows_battery_percent()
    {
        var stats = Assert.IsType<StatusResponsePush>(FrameParser.Parse(Concat([0x87, 0], Key(10)[..6], [0xD4, 0x0D], new byte[54]))).Stats;
        Assert.Equal(BatteryLevel.Percent(3540), RepeaterStatsResponse.From(stats!).BatteryPercent);
    }
}
