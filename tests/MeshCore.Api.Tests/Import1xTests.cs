using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using MeshCore.Api.Hosting;
using MeshCore.Data;
using MeshCore.Data.Sqlite;
using MeshCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Api.Tests;

/// <summary>S-21: <c>MeshCore.Api import-1x</c> brings a 1.x data folder into the API's and the website's data folders.</summary>
public sealed class Import1xTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mcc-import1x", Guid.NewGuid().ToString("N"));
    private string V1 => Path.Combine(_root, "v1", "data");
    private string ApiData => Path.Combine(_root, "api", "data");
    private string ApiSettings => Path.Combine(_root, "api", "appsettings.json");
    private string WebData => Path.Combine(_root, "web", "data");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>A 1.x data folder as 1.4 leaves it: database, users with the protected signing key, the CA, the settings.</summary>
    private async Task<X509Certificate2> Make1xAsync()
    {
        Directory.CreateDirectory(V1);
        var options = new DbContextOptionsBuilder<MeshDbContext>()
            .UseMeshSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(V1, "meshcore.db"), Pooling = false }.ToString()).Options;
        await using (var db = new MeshDbContext(options))
        {
            await db.Database.MigrateAsync();
            var now = DateTimeOffset.UtcNow;
            db.Messages.Add(new MessageEntity { Text = "hello from 1.x", ChannelIndex = 0, SenderTimestamp = now, ReceivedAt = now });
            db.Channels.Add(new ChannelEntity { Name = "Public", UpdatedAt = now });
            db.BatteryReadings.Add(new BatteryReadingEntity { Node = "repeater", Millivolts = 3990, At = now });
            db.ReadMarkers.Add(new ReadMarkerEntity { UserId = "u-1", ConversationKey = "channel:0", IsMuted = true });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL"); // as 1.x runs it
        }

        await File.WriteAllTextAsync(Path.Combine(V1, "appsettings.auth.json"), """
            {
              "auth": {
                "jwtKeyProtected": "CfDJ8-protected-with-the-1x-keys",
                "users": [ { "id": "u-1", "username": "rickard", "passwordHash": "AQAAAA-hash", "role": "Admin" } ]
              }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(_root, "v1", "appsettings.json"), """
            { "MeshCore": { "Connection": "192.168.1.212:5000" } }
            """);
        // The CA as 1.x saved it: its password protected with the 1.x key ring (same application name as 2.0).
        var ca = CertificateIssuer.CreateAuthority("CN=MeshCore Computer Client local CA (test)", TimeSpan.FromDays(3650), DateTimeOffset.UtcNow);
        var protector = HostingSetup.KeyRing(V1).CreateProtector(HttpsCertificates.PasswordPurpose);
        CertificateIssuer.SaveProtected(Path.Combine(V1, "https"), "meshcore-ca.pfx", ca, protector);

        Directory.CreateDirectory(Path.GetDirectoryName(ApiSettings)!);
        await File.WriteAllTextAsync(ApiSettings, """
            { "MeshCore": { "Connection": "auto" } }
            """);
        return ca;
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(params string[] extra)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await Import1xCommand.RunAsync(
            ["import-1x", "--from", V1, "--api-data", ApiData, "--web-data", WebData, "--api-settings", ApiSettings, .. extra], output, error);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Brings_the_database_users_authority_and_radio_over()
    {
        using var ca = await Make1xAsync();

        var (exit, output, error) = await RunAsync();

        Assert.True(exit == 0, error + output);
        Assert.Contains("1 messages, 0 contacts, 1 channels, 1 battery readings, 1 muted chats; 1 users", output, StringComparison.Ordinal);

        // The database, whole (WAL included), and up to date for the API.
        var options = new DbContextOptionsBuilder<MeshDbContext>()
            .UseMeshSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(ApiData, "meshcore.db"), Pooling = false }.ToString()).Options;
        await using (var db = new MeshDbContext(options))
        {
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.Equal("hello from 1.x", (await db.Messages.SingleAsync()).Text);
            Assert.Equal(3990, (await db.BatteryReadings.SingleAsync()).Millivolts);
            Assert.True((await db.ReadMarkers.SingleAsync(r => r.UserId == "u-1")).IsMuted);
        }

        // The users, without the signing key the 2.0 API couldn't read.
        var auth = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(ApiData, "appsettings.auth.json")))!["auth"]!.AsObject();
        Assert.False(auth.ContainsKey("jwtKeyProtected"));
        Assert.Equal("rickard", auth["users"]![0]!["username"]!.GetValue<string>());

        // The authority, for the website: the same certificate, with its private key.
        using var handed = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(WebData, "https", HttpsCertificates.ImportFile), null);
        Assert.Equal(ca.Thumbprint, handed.Thumbprint);
        Assert.True(handed.HasPrivateKey);

        Assert.Contains("192.168.1.212:5000", await File.ReadAllTextAsync(ApiSettings), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(V1, "meshcore.db")), "the 1.x folder is only read");
    }

    [Fact]
    public async Task Without_the_1x_keys_everything_but_the_authority_comes_over()
    {
        using var ca = await Make1xAsync();
        Directory.Delete(Path.Combine(V1, "keys"), recursive: true); // as when another account's DPAPI protects them

        var (exit, output, _) = await RunAsync();

        Assert.Equal(Import1xCommand.WithoutAuthority, exit);
        Assert.Contains("NOT the certificate authority", output, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(ApiData, "meshcore.db")));
        Assert.False(File.Exists(Path.Combine(WebData, "https", HttpsCertificates.ImportFile)));
        Assert.False(Directory.Exists(Path.Combine(V1, "keys")), "no key is made in the 1.x folder");
    }

    [Fact]
    public async Task Refuses_to_replace_the_APIs_data_unless_forced()
    {
        using var ca = await Make1xAsync();
        Directory.CreateDirectory(ApiData);
        await File.WriteAllTextAsync(Path.Combine(ApiData, "meshcore.db"), "2.0 data");

        var (exit, _, error) = await RunAsync();
        Assert.Equal(1, exit);
        Assert.Contains("--force", error, StringComparison.Ordinal);
        Assert.Equal("2.0 data", await File.ReadAllTextAsync(Path.Combine(ApiData, "meshcore.db")));

        var (forced, output, forcedError) = await RunAsync("--force");
        Assert.True(forced == 0, forcedError + output);
        Assert.Equal("2.0 data", await File.ReadAllTextAsync(Path.Combine(ApiData, "meshcore.db.before-1x-import")));
    }

    [Fact]
    public async Task Says_what_it_needs_for_a_folder_that_isnt_1x_data()
    {
        Directory.CreateDirectory(V1);

        var (exit, _, error) = await RunAsync();

        Assert.Equal(1, exit);
        Assert.Contains("has no meshcore.db", error, StringComparison.Ordinal);
    }
}
