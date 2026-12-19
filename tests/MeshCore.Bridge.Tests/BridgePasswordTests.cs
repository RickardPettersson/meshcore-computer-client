using System.Security.Cryptography.X509Certificates;
using MeshCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshCore.Bridge.Tests;

/// <summary>Phase 11, task B-06: the bridge password in the bridge's settings, and the API's certificate pinned.</summary>
public sealed class BridgePasswordTests : IDisposable
{
    private const string WrongThumbprint = "AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:AB:CD:EF:01:23:45:67:89";

    private readonly string _folder = Directory.CreateTempSubdirectory("meshcore-bridge-").FullName;
    private readonly List<BridgeService> _bridges = [];

    private string Settings => Path.Combine(_folder, "appsettings.json");

    private string Data => Path.Combine(_folder, "data");

    public void Dispose()
    {
        foreach (var bridge in _bridges)
        {
            bridge.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            bridge.Dispose();
        }
        Directory.Delete(_folder, recursive: true);
    }

    private async Task<(int Code, string Output, string Error)> RunAsync(string input, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] all = [ApiPasswordCommand.Name, "--file", Settings, $"--{BridgeOptions.DataDirectoryKey}={Data}", .. args];
        var code = await ApiPasswordCommand.RunAsync(all, new StringReader(input), output, error);
        return (code, output.ToString(), error.ToString());
    }

    private string Stored(string key) =>
        new ConfigurationBuilder().AddJsonFile(Settings).Build()[key] ?? "";

    [Fact]
    public async Task The_password_is_stored_encrypted_with_the_pinned_thumbprint()
    {
        File.WriteAllText(Settings, """
            {
              // the bridge's settings
              "Bridge": { "Name": "Desk", "Api": { "Password": "" } }
            }
            """);

        var (code, output, _) = await RunAsync("build output\n" + TestApi.Password + "\n", "--stdin", "--thumbprint", WrongThumbprint.ToLowerInvariant());

        Assert.Equal(0, code);
        Assert.Contains("Saved encrypted", output, StringComparison.Ordinal);
        Assert.DoesNotContain(TestApi.Password, output, StringComparison.Ordinal);
        var stored = Stored(BridgeOptions.PasswordKey);
        Assert.StartsWith(SettingsProtector.Prefix, stored, StringComparison.Ordinal);
        Assert.Equal(TestApi.Password, SettingsProtector.ForDataDirectory(Data).Unprotect(stored));
        Assert.Equal(WrongThumbprint.Replace(":", "", StringComparison.Ordinal), Stored(BridgeOptions.ThumbprintKey));
        var text = File.ReadAllText(Settings);
        Assert.Contains("// the bridge's settings", text, StringComparison.Ordinal); // the rest of the file is kept
        Assert.Contains("\"Desk\"", text, StringComparison.Ordinal);

        var (status, said, _) = await RunAsync("", "--status");
        Assert.Equal((PasswordSettingStatus.Ready, $"{BridgeOptions.PasswordKey}: set."), (status, said.Trim()));
    }

    [Fact]
    public async Task The_API_address_can_be_set_with_the_password()
    {
        var (code, said, _) = await RunAsync(TestApi.Password, "--stdin", "--api-url", "wss://192.0.2.20:5083");

        Assert.Equal(0, code);
        Assert.Equal("wss://192.0.2.20:5083", Stored(BridgeOptions.ApiUrlKey));
        Assert.Contains(BridgeOptions.ApiUrlKey, said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plain_API_address_to_another_computer_is_refused_and_nothing_is_stored()
    {
        var (code, _, error) = await RunAsync(TestApi.Password, "--stdin", "--api-url", "ws://192.0.2.20:5083");

        Assert.Equal(1, code);
        Assert.Contains("unencrypted", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Settings) && Stored(BridgeOptions.PasswordKey).Length > 0);
    }

    [Fact]
    public async Task A_byte_order_mark_in_front_of_the_password_is_not_part_of_it()
    {
        // What Windows PowerShell pipes when its $OutputEncoding is UTF-8 with BOM (start-platform.ps1 sets it without).
        var (code, _, _) = await RunAsync("\uFEFF" + TestApi.Password + "\r\n", "--stdin");

        Assert.Equal(0, code);
        Assert.Equal(TestApi.Password, SettingsProtector.ForDataDirectory(Data).Unprotect(Stored(BridgeOptions.PasswordKey)));
    }

    [Fact]
    public async Task A_stored_password_with_an_invisible_character_is_reported_unusable_so_it_is_made_again()
    {
        // Stored before the byte order mark was ignored: --status must not call it fine, or start-platform keeps it.
        File.WriteAllText(Settings, $$"""{ "Bridge": { "Api": { "Password": "{{SettingsProtector.ForDataDirectory(Data).Protect("\uFEFF" + TestApi.Password)}}" } } }""");

        var (code, said, _) = await RunAsync("", "--status");

        Assert.Equal(PasswordSettingStatus.Unusable, code);
        Assert.Contains("invisible", said, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("short", "", "isn't a bridge password")]
    [InlineData("has a space in the middle of it but is long enough", "", "isn't a bridge password")]
    [InlineData(TestApi.Password, "not-a-thumbprint", "isn't a SHA-256 thumbprint")]
    public async Task Bad_passwords_and_thumbprints_are_refused_and_nothing_is_saved(string password, string thumbprint, string error)
    {
        var (code, _, said) = thumbprint.Length > 0
            ? await RunAsync(password, "--stdin", "--thumbprint", thumbprint)
            : await RunAsync(password, "--stdin");

        Assert.Equal(1, code);
        Assert.Contains(error, said, StringComparison.Ordinal);
        Assert.False(File.Exists(Settings));
        Assert.Equal(PasswordSettingStatus.NotSet, (await RunAsync("", "--status")).Code);
    }

    [Fact]
    public void At_startup_a_plain_password_is_encrypted_in_the_file_and_used()
    {
        File.WriteAllText(Settings, $$"""{ "Bridge": { "Api": { "Password": "{{TestApi.Password}}" } } }""");
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new Microsoft.Extensions.Hosting.HostApplicationBuilderSettings
        {
            ContentRootPath = _folder,
            DisableDefaults = true,
        });
        builder.Configuration.AddJsonFile(Settings, optional: false, reloadOnChange: false);

        builder.UseEncryptedSettings(Data, BridgeOptions.PasswordKey);

        Assert.Equal(TestApi.Password, builder.Configuration[BridgeOptions.PasswordKey]);
        Assert.StartsWith(SettingsProtector.Prefix, Stored(BridgeOptions.PasswordKey), StringComparison.Ordinal);
        Assert.DoesNotContain(TestApi.Password, File.ReadAllText(Settings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_wrong_thumbprint_the_bridge_sends_nothing_and_says_which_one_the_api_has()
    {
        await using var api = await TestApi.StartAsync(https: true);

        var status = Start(api, WrongThumbprint);
        var error = await LastErrorAsync(status);

        Assert.Contains("doesn't match Bridge:Api:CertificateThumbprint", error, StringComparison.Ordinal);
        Assert.Contains($"has {api.Thumbprint}", error, StringComparison.Ordinal);
        Assert.Contains("nothing was sent", error, StringComparison.Ordinal);
        Assert.Equal(0, api.Requests); // the password never left: TLS failed before the request
    }

    [Fact]
    public async Task Without_a_thumbprint_the_apis_own_certificate_is_refused_with_its_thumbprint()
    {
        await using var api = await TestApi.StartAsync(https: true);

        var error = await LastErrorAsync(Start(api, thumbprint: ""));

        Assert.Contains("isn't trusted", error, StringComparison.Ordinal);
        Assert.Contains(api.Thumbprint!, error, StringComparison.Ordinal);
        Assert.Equal(0, api.Requests);
    }

    [Fact]
    public async Task With_the_right_thumbprint_the_bridge_links_over_https()
    {
        await using var api = await TestApi.StartAsync(https: true);

        Start(api, api.Thumbprint!);
        var link = await api.NextLinkAsync();
        var hello = await link.ExpectAsync<MeshCore.Link.HelloMessage>();

        Assert.Equal("Test bridge", hello.BridgeName);
        link.Done.TrySetResult();
    }

    [Fact]
    public async Task Check_asks_the_api_without_linking_and_refuses_a_wrong_certificate_before_sending()
    {
        await using var api = await TestApi.StartAsync(https: true);
        var link = new Uri(api.Url);

        Assert.Equal((true, "accepted."), await ApiPasswordCommand.CheckAsync(link, TestApi.Password, api.Thumbprint));
        var (ok, verdict) = await ApiPasswordCommand.CheckAsync(link, "wrong-password-0123456789abcdef-0123", api.Thumbprint);
        Assert.False(ok);
        Assert.Contains("refused", verdict, StringComparison.Ordinal);
        Assert.Equal(2, api.Requests);

        (ok, verdict) = await ApiPasswordCommand.CheckAsync(link, TestApi.Password, WrongThumbprint);
        Assert.False(ok);
        Assert.Contains($"has {api.Thumbprint}", verdict, StringComparison.Ordinal);
        Assert.Equal(2, api.Requests);
    }

    [Fact]
    public async Task The_command_checks_with_the_api_after_saving()
    {
        await using var api = await TestApi.StartAsync(https: true);
        File.WriteAllText(Settings, $$"""{ "Bridge": { "ApiUrl": "{{api.Url}}" } }""");

        var (code, output, _) = await RunAsync(TestApi.Password, "--stdin", "--check", "--thumbprint", api.Thumbprint!);

        Assert.Equal(0, code);
        Assert.Contains("accepted.", output, StringComparison.Ordinal);
    }

    // K-06: a certificate from an authority, as behind a cluster's ingress. The system's authorities don't know the test
    // authority (adding it would need admin), so Bridge:Api:CertificateAuthority stands in for them; the name check is
    // the system's either way.

    [Fact]
    public async Task With_the_apis_authority_the_bridge_links_without_a_thumbprint()
    {
        using var authority = TestApi.Authority();
        await using var api = await TestApi.StartAsync(certificate: TestApi.SignedBy(authority));

        Start(api, thumbprint: "", authority: AuthorityFile(authority));
        var link = await api.NextLinkAsync();
        await link.ExpectAsync<MeshCore.Link.HelloMessage>();
        link.Done.TrySetResult();

        Assert.Equal((true, "accepted."), await ApiPasswordCommand.CheckAsync(new Uri(api.Url), TestApi.Password, null, authority: AuthorityFile(authority)));
    }

    [Fact]
    public async Task A_certificate_for_another_name_is_refused_even_from_the_apis_authority()
    {
        using var authority = TestApi.Authority();
        await using var api = await TestApi.StartAsync(certificate: TestApi.SignedBy(authority, "meshcore.example.com"));

        var error = await LastErrorAsync(Start(api, thumbprint: "", authority: AuthorityFile(authority)));

        Assert.Contains("isn't trusted (it's for another name than 127.0.0.1)", error, StringComparison.Ordinal);
        Assert.Contains("nothing was sent", error, StringComparison.Ordinal);
        Assert.Equal(0, api.Requests);
    }

    [Fact]
    public async Task An_authority_this_computer_doesnt_trust_is_refused_and_said_so()
    {
        using var authority = TestApi.Authority();
        using var other = TestApi.Authority("Some other authority");
        await using var api = await TestApi.StartAsync(certificate: TestApi.SignedBy(authority));

        var error = await LastErrorAsync(Start(api, thumbprint: ""));
        Assert.Contains("it isn't signed by an authority this computer trusts)", error, StringComparison.Ordinal);
        Assert.Contains("public certificate", error, StringComparison.Ordinal);
        Assert.Equal(0, api.Requests);

        var (ok, verdict) = await ApiPasswordCommand.CheckAsync(new Uri(api.Url), TestApi.Password, null, authority: AuthorityFile(other));
        Assert.False(ok);
        Assert.Contains($"or one in {BridgeOptions.AuthorityKey}", verdict, StringComparison.Ordinal);
        Assert.Equal(0, api.Requests);
    }

    [Fact]
    public async Task One_way_to_check_the_apis_certificate_is_kept_and_the_others_are_cleared()
    {
        using var authority = TestApi.Authority();
        var file = AuthorityFile(authority);

        Assert.Equal(0, (await RunAsync(TestApi.Password, "--stdin", "--thumbprint", WrongThumbprint)).Code);
        Assert.Equal((WrongThumbprint.Replace(":", "", StringComparison.Ordinal), ""), (Stored(BridgeOptions.ThumbprintKey), Stored(BridgeOptions.AuthorityKey)));

        // A cluster with its own authority: the pin goes.
        var (code, said, _) = await RunAsync(TestApi.Password, "--stdin", "--certificate-authority", file,
            "--api-url", "wss://meshcore.example.com/bridge/v1/link");
        Assert.Equal(0, code);
        Assert.Equal(("", file), (Stored(BridgeOptions.ThumbprintKey), Stored(BridgeOptions.AuthorityKey)));
        Assert.Contains(BridgeOptions.AuthorityKey, said, StringComparison.Ordinal);

        // A public certificate (Let's Encrypt behind the ingress): neither.
        Assert.Equal(0, (await RunAsync(TestApi.Password, "--stdin", "--public-certificate")).Code);
        Assert.Equal(("", ""), (Stored(BridgeOptions.ThumbprintKey), Stored(BridgeOptions.AuthorityKey)));
        Assert.Equal("wss://meshcore.example.com/bridge/v1/link", Stored(BridgeOptions.ApiUrlKey));
    }

    [Theory]
    [InlineData("--public-certificate", "--thumbprint")]
    [InlineData("--certificate-authority", "--thumbprint")]
    [InlineData("--public-certificate", "--certificate-authority")]
    public async Task Two_ways_to_check_the_certificate_or_an_unusable_authority_are_refused_and_nothing_is_stored(string first, string second)
    {
        using var authority = TestApi.Authority();
        string[] Option(string name) => name switch
        {
            "--thumbprint" => [name, WrongThumbprint],
            "--certificate-authority" => [name, AuthorityFile(authority)],
            _ => [name],
        };

        var (code, _, error) = await RunAsync(TestApi.Password, ["--stdin", .. Option(first), .. Option(second)]);
        Assert.Equal(1, code);
        Assert.Contains("give one of", error, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(_folder, "not.pem"), "not a certificate");
        (code, _, error) = await RunAsync(TestApi.Password, "--stdin", "--certificate-authority", Path.Combine(_folder, "not.pem"));
        Assert.Equal(1, code);
        Assert.Contains("has no PEM certificates", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Settings));
    }

    [Fact]
    public async Task The_check_uses_the_authority_given_with_the_password()
    {
        using var authority = TestApi.Authority();
        await using var api = await TestApi.StartAsync(certificate: TestApi.SignedBy(authority));
        File.WriteAllText(Settings, $$"""{ "Bridge": { "ApiUrl": "{{api.Url}}", "Api": { "CertificateThumbprint": "{{WrongThumbprint}}" } } }""");

        var (code, output, _) = await RunAsync(TestApi.Password, "--stdin", "--check", "--certificate-authority", AuthorityFile(authority));

        Assert.Equal(0, code);
        Assert.Contains("accepted.", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_authority_file_is_checked_at_start()
    {
        using var authority = TestApi.Authority();
        var options = new BridgeOptions { Api = new() { Password = TestApi.Password } };

        options.Api.CertificateAuthority = Path.Combine(_folder, "missing.pem");
        Assert.Contains(options.Validate(), e => e.Contains(BridgeOptions.AuthorityKey, StringComparison.Ordinal) && e.Contains("can't read", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(_folder, "empty.pem"), "not a certificate");
        options.Api.CertificateAuthority = Path.Combine(_folder, "empty.pem");
        Assert.Contains(options.Validate(), e => e.Contains("has no PEM certificates", StringComparison.Ordinal));

        options.Api.CertificateAuthority = AuthorityFile(authority);
        Assert.DoesNotContain(options.Validate(), e => e.Contains(BridgeOptions.AuthorityKey, StringComparison.Ordinal));

        options.Api.CertificateThumbprint = WrongThumbprint;
        Assert.Contains(options.Validate(), e => e.Contains("not both", StringComparison.Ordinal));
    }

    private string AuthorityFile(X509Certificate2 authority)
    {
        var file = Path.Combine(_folder, $"authority-{authority.Thumbprint}.pem");
        File.WriteAllText(file, authority.ExportCertificatePem());
        return file;
    }

    private BridgeStatus Start(TestApi api, string thumbprint, string authority = "")
    {
        var options = new BridgeOptions
        {
            Radio = new() { Connection = "simulator", SimulatorMessageInterval = TimeSpan.FromHours(1) },
            ApiUrl = api.Url,
            Api = new() { Password = TestApi.Password, CertificateThumbprint = thumbprint, CertificateAuthority = authority },
            Name = "Test bridge",
            ReconnectDelays = [TimeSpan.FromSeconds(30)],
        };
        Assert.Empty(options.Validate());
        var connector = new RadioConnector(options, NullLoggerFactory.Instance);
        var status = new BridgeStatus(null, options.LinkUri().ToString(), connector.Description, TimeProvider.System);
        var bridge = new BridgeService(options, new CommandGuard([]), connector, status, TimeProvider.System, NullLoggerFactory.Instance);
        _bridges.Add(bridge);
        bridge.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return status;
    }

    private static async Task<string> LastErrorAsync(BridgeStatus status)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            if (status.Current.LastError is { Length: > 0 } error)
            {
                return error;
            }
            Assert.True(DateTime.UtcNow < until, "The bridge reported no error.");
            await Task.Delay(20);
        }
    }
}
