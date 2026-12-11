using System.Security.Cryptography.X509Certificates;
using MeshCore.Api.Auth;
using MeshCore.Api.Hosting;
using MeshCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace MeshCore.Api.Tests;

/// <summary>
/// Phase 9, task S-15: the scripts' endpoint stays on this computer, the website's goes on the network only over HTTPS,
/// with the API's own certificate whose thumbprint the website pins.
/// </summary>
public sealed class EndpointBindingTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("meshcore-s15-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static IConfiguration Settings(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Theory]
    [InlineData("http://127.0.0.1:5081", "http://127.0.0.1:5082")]
    [InlineData("http://localhost:5081", "http://[::1]:5082")]
    [InlineData("http://127.0.0.1:5081", "https://0.0.0.0:5082")]
    [InlineData("http://127.0.0.1:5081", "https://*:5082")]
    [InlineData("http://[::1]:5081", "https://192.168.1.10:5082")]
    public void Safe_bindings_start(string local, string @internal) =>
        Assert.Null(EndpointBinding.Problem(Settings((EndpointBinding.LocalUrlKey, local), (EndpointBinding.InternalUrlKey, @internal))));

    [Theory]
    [InlineData("http://0.0.0.0:5082")]
    [InlineData("http://*:5082")]
    [InlineData("http://+:5082")]
    [InlineData("http://192.168.1.10:5082")]
    [InlineData("http://[::]:5082")]
    public void The_website_endpoint_on_the_network_over_plain_http_stops_startup(string @internal)
    {
        var problem = EndpointBinding.Problem(Settings((EndpointBinding.LocalUrlKey, "http://127.0.0.1:5081"), (EndpointBinding.InternalUrlKey, @internal)));

        Assert.NotNull(problem);
        Assert.Contains("plain HTTP", problem, StringComparison.Ordinal);
        Assert.Contains("https://", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://0.0.0.0:5081")]
    [InlineData("https://192.168.1.10:5081")]
    [InlineData("http://mycomputer:5081")]
    public void The_scripts_endpoint_only_listens_on_this_computer(string local)
    {
        var problem = EndpointBinding.Problem(Settings((EndpointBinding.LocalUrlKey, local), (EndpointBinding.InternalUrlKey, "http://127.0.0.1:5082")));

        Assert.NotNull(problem);
        Assert.Contains(EndpointBinding.LocalEnabledKey, problem, StringComparison.Ordinal);
        // Turned off, it isn't checked (and isn't bound at all).
        Assert.Null(EndpointBinding.Problem(Settings((EndpointBinding.LocalUrlKey, local), (EndpointBinding.InternalUrlKey, "http://127.0.0.1:5082"),
            (EndpointBinding.LocalEnabledKey, "false"))));
    }

    [Fact]
    public void Any_other_endpoint_counts_as_the_scripts_one()
    {
        // Untagged connections are treated as Local (bearer only), so the same rule applies to them.
        Assert.NotNull(EndpointBinding.Problem(Settings(("Kestrel:Endpoints:Extra:Url", "http://0.0.0.0:6000"))));
        Assert.NotNull(EndpointBinding.Problem(Settings((EndpointBinding.InternalUrlKey, "ftp://127.0.0.1:5082"))));
    }

    [Fact]
    public void The_internal_certificate_is_made_once_kept_and_remade_only_for_new_names()
    {
        var data = Path.Combine(folder, "data");
        var settings = Settings((EndpointBinding.InternalUrlKey, "https://192.168.1.10:5082"), (InternalCertificate.HostNamesKey, "api.home.lan"));
        var now = DateTimeOffset.UtcNow;

        var (first, created) = InternalCertificate.LoadOrCreate(data, settings, now);
        var (again, createdAgain) = InternalCertificate.LoadOrCreate(data, settings, now);
        var (renamed, createdRenamed) = InternalCertificate.LoadOrCreate(data,
            Settings((EndpointBinding.InternalUrlKey, "https://192.168.1.10:5082"), ("Api:Internal:HostNames:0", "api.home.lan"), ("Api:Internal:HostNames:1", "other.lan")), now);
        using (first)
        using (again)
        using (renamed)
        {
            Assert.True(created);
            Assert.False(createdAgain);
            Assert.Equal(InternalCertificate.Thumbprint(first), InternalCertificate.Thumbprint(again));
            Assert.True(createdRenamed);
            Assert.NotEqual(InternalCertificate.Thumbprint(first), InternalCertificate.Thumbprint(renamed));

            Assert.Matches("^[0-9A-F]{64}$", InternalCertificate.Thumbprint(first));
            Assert.True(first.HasPrivateKey);
            Assert.True(CertificateIssuer.Covers(first, ["192.168.1.10", "api.home.lan", "localhost", "127.0.0.1"]));
            Assert.Contains(first.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>(),
                o => o.Value == CertificateIssuer.ServerAuthOid);
            Assert.True(first.NotAfter > now.AddYears(9).UtcDateTime);
        }
    }

    [Fact]
    public async Task The_command_prints_the_thumbprint_with_the_password_and_on_its_own()
    {
        var data = Path.Combine(folder, "data");
        var settings = Path.Combine(folder, "appsettings.json");
        await File.WriteAllTextAsync(settings, "{}");
        string[] https = [$"--MeshCore:DataDirectory={data}", $"--{EndpointBinding.InternalUrlKey}=https://192.168.1.10:5082"];

        using var made = new StringWriter();
        Assert.Equal(0, await WebsitePasswordCommand.RunAsync(["website-password", "--file", settings, .. https], made, TextWriter.Null));
        using var alone = new StringWriter();
        Assert.Equal(0, await WebsitePasswordCommand.RunAsync(["website-password", "--thumbprint", .. https], alone, TextWriter.Null));

        var thumbprint = alone.ToString().Trim();
        Assert.Matches("^[0-9A-F]{64}$", thumbprint);
        Assert.Contains($"MeshCore.Web api-password --thumbprint {thumbprint}", made.ToString(), StringComparison.Ordinal);

        using var error = new StringWriter();
        Assert.Equal(1, await WebsitePasswordCommand.RunAsync(["website-password", "--thumbprint", $"--MeshCore:DataDirectory={data}",
            $"--{EndpointBinding.InternalUrlKey}=http://127.0.0.1:5082"], TextWriter.Null, error));
        Assert.Contains("doesn't use HTTPS", error.ToString(), StringComparison.Ordinal);
    }
}
