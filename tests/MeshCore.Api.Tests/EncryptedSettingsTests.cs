using System.Security.Cryptography;
using MeshCore.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;

namespace MeshCore.Api.Tests;

/// <summary>
/// Phase 9, task S-11: secret settings are stored as <c>enc:v1:</c> values, readable only with the program's own key
/// ring. A plain value is encrypted in its file on start, and the rest of the file stays exactly as it was.
/// </summary>
public sealed class EncryptedSettingsTests : IDisposable
{
    private const string Secret = "correct-horse-battery-staple-0123456789";
    private readonly string folder = Directory.CreateTempSubdirectory("meshcore-settings-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
            // a file watcher may still hold the folder; the temp folder is cleaned up eventually
        }
    }

    [Fact]
    public void A_value_encrypted_with_one_key_ring_cant_be_read_with_another()
    {
        var mine = SettingsProtector.ForDataDirectory(Path.Combine(folder, "a"));
        var theirs = SettingsProtector.ForDataDirectory(Path.Combine(folder, "b"));

        var encrypted = mine.Protect(Secret);

        Assert.StartsWith("enc:v1:", encrypted, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, encrypted, StringComparison.Ordinal);
        Assert.Equal(Secret, mine.Unprotect(encrypted));
        Assert.Equal(Secret, SettingsProtector.ForDataDirectory(Path.Combine(folder, "a")).Unprotect(encrypted)); // same keys, later
        Assert.ThrowsAny<CryptographicException>(() => theirs.Unprotect(encrypted));
    }

    [Fact]
    public void Setting_a_value_changes_only_that_value()
    {
        const string before = "{\r\n  // the radio\r\n  \"Web\": {\r\n    \"Name\": \"Café\",\r\n    \"Relay\": {\r\n      \"Username\": \"relay\",\r\n      \"Password\": null\r\n    }\r\n  },\r\n  \"Other\": [1, 2]\r\n}\r\n";

        var after = JsonSettingsFile.SetString(before, ["web", "relay", "password"], "enc:v1:abc+/=");

        Assert.Equal(before.Replace("\"Password\": null", "\"Password\": \"enc:v1:abc+/=\"", StringComparison.Ordinal), after);
    }

    [Theory]
    [InlineData("{\n  \"Web\": {\n    \"ApiBaseUrl\": \"http://x\"\n  }\n}\n",
                "{\n  \"Web\": {\n    \"ApiBaseUrl\": \"http://x\",\n    \"Api\": {\n      \"Password\": \"p\"\n    }\n  }\n}\n")]
    [InlineData("{\n  \"Web\": {\n    \"ApiBaseUrl\": \"http://x\",\n  }\n}\n", // a trailing comma is already there
                "{\n  \"Web\": {\n    \"ApiBaseUrl\": \"http://x\",\n    \"Api\": {\n      \"Password\": \"p\"\n    }\n  }\n}\n")]
    [InlineData("{\n  \"Web\": {}\n}\n",
                "{\n  \"Web\": {\n    \"Api\": {\n      \"Password\": \"p\"\n    }\n  }\n}\n")]
    [InlineData("{\n  \"Serilog\": { \"A\": 1 }\n}\n",
                "{\n  \"Serilog\": { \"A\": 1 },\n  \"Web\": {\n    \"Api\": {\n      \"Password\": \"p\"\n    }\n  }\n}\n")]
    [InlineData("{\n}\n",
                "{\n  \"Web\": {\n    \"Api\": {\n      \"Password\": \"p\"\n    }\n  }\n}\n")]
    public void Missing_sections_are_added_in_the_files_own_layout(string before, string expected)
    {
        Assert.Equal(expected, JsonSettingsFile.SetString(before, ["Web", "Api", "Password"], "p"));
    }

    [Fact]
    public void A_setting_inside_a_value_that_isnt_a_section_is_refused()
    {
        Assert.Throws<SettingsException>(() => JsonSettingsFile.SetString("{ \"Web\": \"text\" }", ["Web", "Api"], "p"));
        Assert.Throws<SettingsException>(() => JsonSettingsFile.SetString("[1]", ["Web"], "p"));
    }

    [Fact]
    public void A_file_with_a_byte_order_mark_keeps_it()
    {
        var path = Path.Combine(folder, "bom.json");
        File.WriteAllText(path, "{ \"A\": \"\" }", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        JsonSettingsFile.SetString(path, "A", "x");

        Assert.Equal([0xEF, 0xBB, 0xBF], File.ReadAllBytes(path)[..3]);
        Assert.Equal("{ \"A\": \"x\" }", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void A_plain_value_is_encrypted_in_its_file_on_start_and_used_as_it_was()
    {
        var settings = WriteSettings($$"""
            {
              "Web": {
                "ApiBaseUrl": "http://127.0.0.1:5082",
                "Relay": { "Username": "relay", "Password": "{{Secret}}" }
              }
            }
            """);

        var builder = Builder();
        var report = builder.UseEncryptedSettings(DataFolder, "Web:Relay:Password", "Web:Api:Password");

        Assert.Equal(Secret, builder.Configuration["Web:Relay:Password"]);
        Assert.Null(builder.Configuration["Web:Api:Password"]); // not set: left alone
        var file = File.ReadAllText(settings);
        Assert.DoesNotContain(Secret, file, StringComparison.Ordinal);
        var encrypted = new ConfigurationBuilder().AddJsonFile(settings).Build()["Web:Relay:Password"];
        Assert.True(SettingsProtector.IsEncrypted(encrypted));
        Assert.Contains(report.Notes, n => n.Message == "Encrypted Web:Relay:Password in appsettings.json.");

        // Next start: the encrypted value is read, and the file isn't touched again.
        var again = Builder();
        var secondReport = again.UseEncryptedSettings(DataFolder, "Web:Relay:Password");
        Assert.Equal(Secret, again.Configuration["Web:Relay:Password"]);
        Assert.Equal(file, File.ReadAllText(settings));
        Assert.Empty(secondReport.Notes);
    }

    [Fact]
    public void Only_the_value_changes_when_the_file_is_encrypted_on_start()
    {
        const string before = "{\n  \"Web\": {\n    \"Relay\": { \"Username\": \"relay\", \"Password\": \"" + Secret + "\" },\n    \"RequireHttps\": false\n  }\n}\n";
        var settings = WriteSettings(before);

        Builder().UseEncryptedSettings(DataFolder, "Web:Relay:Password");

        var after = File.ReadAllText(settings);
        var encrypted = new ConfigurationBuilder().AddJsonFile(settings).Build()["Web:Relay:Password"]!;
        Assert.Equal(before.Replace(Secret, encrypted, StringComparison.Ordinal), after);
    }

    [Fact]
    public void A_value_that_cant_be_decrypted_stops_startup_without_showing_it()
    {
        var foreign = SettingsProtector.ForDataDirectory(Path.Combine(folder, "another-computer")).Protect(Secret);
        WriteSettings($$"""{ "Api": { "Website": { "Password": "{{foreign}}" } } }""");

        var ex = Assert.Throws<SettingsException>(() => Builder().UseEncryptedSettings(DataFolder, "Api:Website:Password"));

        Assert.Contains("Can't decrypt Api:Website:Password", ex.Message, StringComparison.Ordinal);
        Assert.Contains("WEBSITE-PASSWORD.md", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(foreign[SettingsProtector.Prefix.Length..], ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_plain_value_from_the_command_line_is_used_and_no_file_is_written()
    {
        var settings = WriteSettings("""{ "Web": { "Relay": { "Password": null } } }""");
        var before = File.ReadAllText(settings);

        var builder = Builder($"--Web:Relay:Password={Secret}");
        var report = builder.UseEncryptedSettings(DataFolder, "Web:Relay:Password");

        Assert.Equal(Secret, builder.Configuration["Web:Relay:Password"]);
        Assert.Equal(before, File.ReadAllText(settings));
        var note = Assert.Single(report.Notes);
        Assert.DoesNotContain(Secret, note.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_local_settings_file_overrides_appsettings_and_its_plain_value_is_encrypted_there()
    {
        var settings = WriteSettings("""{ "Web": { "Relay": { "Username": "from-appsettings", "Password": null } } }""");
        var before = File.ReadAllText(settings);
        var local = Path.Combine(folder, HostingSetup.LocalSettingsFile);
        File.WriteAllText(local, $$"""{ "Web": { "Relay": { "Username": "from-local", "Password": "{{Secret}}" } } }""");

        var builder = Builder("--Web:Relay:Username=from-command-line");
        Assert.Equal("from-command-line", builder.Configuration["Web:Relay:Username"]); // the command line still wins
        builder.UseEncryptedSettings(DataFolder, "Web:Relay:Password");

        Assert.Equal(Secret, builder.Configuration["Web:Relay:Password"]);
        Assert.Equal(before, File.ReadAllText(settings)); // the tracked file isn't touched
        Assert.DoesNotContain(Secret, File.ReadAllText(local), StringComparison.Ordinal);

        File.WriteAllText(local, """{ "Web": { "Relay": { "Username": "from-local" } } }""");
        Assert.Equal("from-local", Builder().Configuration["Web:Relay:Username"]);
    }

    [Fact]
    public void In_container_mode_a_plain_value_is_used_as_it_is_and_no_file_is_written()
    {
        var before = "{\n  \"Web\": {\n    \"Relay\": { \"Password\": \"" + Secret + "\" }\n  }\n}\n";
        var settings = WriteSettings(before);

        var builder = Builder("--MeshCore:Container=true");
        var report = builder.UseEncryptedSettings(DataFolder, "Web:Relay:Password");

        Assert.Equal(Secret, builder.Configuration["Web:Relay:Password"]);
        Assert.Equal(before, File.ReadAllText(settings)); // the image's files are read-only, and Secrets aren't files
        Assert.False(Directory.Exists(Path.Combine(DataFolder, "keys"))); // nothing encrypted, so no key ring made
        Assert.Contains(report.Notes, n => n.Message.Contains("container mode", StringComparison.Ordinal));
    }

    private string DataFolder => Path.Combine(folder, "data");

    private string WriteSettings(string json)
    {
        var path = Path.Combine(folder, "appsettings.json");
        File.WriteAllText(path, json);
        return path;
    }

    private WebApplicationBuilder Builder(params string[] args) =>
        WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = folder, EnvironmentName = "Production" })
            .AddLocalSettingsFile();
}
