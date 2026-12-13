using MeshCore.Protocol;

namespace MeshCore.Bridge.Tests;

public class BridgeUnitTests
{
    private static BridgeOptions Valid() => new() { Api = new() { Password = TestApi.Password } };

    [Fact]
    public void The_guard_refuses_only_the_three_dangerous_commands_by_default()
    {
        var guard = new CommandGuard([]);
        var refused = Enumerable.Range(0, 256).Where(c => guard.IsRefused([(byte)c, 0], out _)).ToList();

        Assert.Equal(new[] { 23, 24, 51 }, refused);
        Assert.True(guard.IsRefused([(byte)CommandCode.FactoryReset], out var name));
        Assert.Equal("FactoryReset", name);
        Assert.False(guard.IsRefused([], out _));
        Assert.Empty(guard.Allowed);
    }

    [Fact]
    public void The_guard_lets_allowed_commands_through()
    {
        var guard = new CommandGuard([" exportprivatekey ", "ImportPrivateKey"]);

        Assert.False(guard.IsRefused([(byte)CommandCode.ExportPrivateKey], out _));
        Assert.False(guard.IsRefused([(byte)CommandCode.ImportPrivateKey], out _));
        Assert.True(guard.IsRefused([(byte)CommandCode.FactoryReset], out _));
    }

    [Theory]
    [InlineData("ws://127.0.0.1:5083/bridge/v1/link", "ws://127.0.0.1:5083/bridge/v1/link")]
    [InlineData("http://localhost:5083", "ws://localhost:5083/bridge/v1/link")]
    [InlineData("https://api.example.test:5083/", "wss://api.example.test:5083/bridge/v1/link")]
    [InlineData("wss://192.168.1.20:5083", "wss://192.168.1.20:5083/bridge/v1/link")]
    [InlineData("http://[::1]:5083", "ws://[::1]:5083/bridge/v1/link")]
    public void The_api_address_gets_the_link_path_and_a_websocket_scheme(string setting, string expected)
    {
        var options = Valid();
        options.ApiUrl = setting;

        Assert.Empty(options.Validate());
        Assert.Equal(expected, options.LinkUri().ToString());
    }

    [Theory]
    [InlineData("ws://192.168.1.20:5083", "plain ws://")]
    [InlineData("http://api.example.test:5083", "plain http://")]
    [InlineData("ftp://127.0.0.1", "not an address")]
    [InlineData("127.0.0.1:5083", "not an address")]
    public void Plain_links_beyond_this_computer_and_bad_addresses_are_refused(string setting, string error)
    {
        var options = Valid();
        options.ApiUrl = setting;

        Assert.Contains(options.Validate(), e => e.Contains(error, StringComparison.Ordinal));
    }

    [Fact]
    public void Other_settings_are_checked()
    {
        var options = new BridgeOptions { Radio = new() { Connection = "not a radio" }, AllowCommands = ["Reboot"], ReconnectDelays = [] };

        var errors = options.Validate();
        Assert.Contains(errors, e => e.Contains("not a radio address", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("No API password", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("'Reboot'", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("ReconnectDelays", StringComparison.Ordinal));

        foreach (var radio in new[] { "auto", "simulator", "COM11", "/dev/ttyACM0", "192.168.1.212:5000", "tcp://radio.local" })
        {
            Assert.Empty(new BridgeOptions { Radio = new() { Connection = radio }, Api = new() { Password = TestApi.Password } }.Validate());
        }
    }

    [Fact]
    public void The_status_file_is_written_and_printed()
    {
        var file = Path.Combine(Path.GetTempPath(), $"bridge-status-{Guid.NewGuid():N}", "status.json");
        try
        {
            var status = new BridgeStatus(file, "ws://127.0.0.1:5083/bridge/v1/link", "COM11", TimeProvider.System);
            status.SetLink(LinkState.Connected);
            status.SetRadio(RadioLinkState.Open);

            var output = new StringWriter();
            var exit = BridgeStatus.PrintStatusFile(file, output, TimeProvider.System);
            var text = output.ToString();
            Assert.Equal(0, exit);
            Assert.Contains($"running (process {Environment.ProcessId})", text, StringComparison.Ordinal);
            Assert.Contains("Link to the API: Connected", text, StringComparison.Ordinal);
            Assert.Contains("Radio:           Open (COM11)", text, StringComparison.Ordinal);

            status.SetLink(LinkState.Stopped);
            output = new StringWriter();
            Assert.Equal(2, BridgeStatus.PrintStatusFile(file, output, TimeProvider.System));
            Assert.Contains("not running", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Fact]
    public void Without_a_status_file_status_says_so()
    {
        var output = new StringWriter();

        Assert.Equal(1, BridgeStatus.PrintStatusFile(Path.Combine(Path.GetTempPath(), $"none-{Guid.NewGuid():N}.json"), output, TimeProvider.System));
        Assert.Contains("No status yet", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_self_check_passes()
    {
        var output = new StringWriter();

        Assert.Equal(0, await BridgeSelfCheck.RunAsync(output));
        Assert.Contains("Self-check passed.", output.ToString(), StringComparison.Ordinal);
    }
}
