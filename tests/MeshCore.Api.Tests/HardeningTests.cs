using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using MeshCore.Api.Auth;
using MeshCore.Api.Hosting;
using MeshCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MeshCore.Api.Tests;

/// <summary>
/// Phase 9, task S-14: <c>--status</c> for <c>start-platform.ps1</c>, the audit log, Kestrel limits and <c>no-store</c>.
/// </summary>
public sealed class HardeningTests : IDisposable
{
    private readonly ApiFactory app = new();
    private readonly string folder = Directory.CreateTempSubdirectory("meshcore-s14-").FullName;

    public void Dispose()
    {
        app.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public async Task Status_says_whether_the_api_has_a_password_it_can_use_without_showing_it()
    {
        var data = Path.Combine(folder, "data");
        var mine = SettingsProtector.ForDataDirectory(data).Protect(ApiFactory.WebsitePassword);
        var others = SettingsProtector.ForDataDirectory(Path.Combine(folder, "data-sim")).Protect(ApiFactory.WebsitePassword);

        Assert.Equal((PasswordSettingStatus.NotSet, "Api:Website:Password: not set."), await StatusAsync(data, ""));
        Assert.Equal(PasswordSettingStatus.Ready, (await StatusAsync(data, mine)).Code);
        Assert.Equal(PasswordSettingStatus.Ready, (await StatusAsync(data, ApiFactory.WebsitePassword)).Code); // plain: encrypted on start
        var (code, message) = await StatusAsync(data, others);
        Assert.Equal(PasswordSettingStatus.Unusable, code);
        Assert.Contains("can't decrypt", message, StringComparison.Ordinal);
        Assert.Equal(PasswordSettingStatus.Unusable, (await StatusAsync(data, "short")).Code);
        Assert.DoesNotContain(ApiFactory.WebsitePassword, message, StringComparison.Ordinal);
    }

    private static async Task<(int Code, string Message)> StatusAsync(string data, string password)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await WebsitePasswordCommand.RunAsync(
            ["website-password", "--status", $"--MeshCore:DataDirectory={data}", $"--Api:Website:Password={password}"], output, error);
        Assert.Empty(error.ToString());
        return (code, output.ToString().Trim());
    }

    [Fact]
    public async Task Making_a_password_is_in_the_audit_log_without_the_password()
    {
        var data = Path.Combine(folder, "data");
        var settings = Path.Combine(folder, "appsettings.json");
        await File.WriteAllTextAsync(settings, "{}");
        using var output = new StringWriter();

        Assert.Equal(0, await WebsitePasswordCommand.RunAsync(["website-password", "--quiet", "--file", settings, $"--MeshCore:DataDirectory={data}"], output, TextWriter.Null));

        var audit = await ReadAuditAsync(data, "A new website password");
        Assert.Contains("A new website password was made and saved encrypted in", audit, StringComparison.Ordinal);
        Assert.DoesNotContain(output.ToString().Trim(), audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refused_passwords_blocks_refused_tokens_and_sign_ins_go_to_the_audit_log()
    {
        using var admin = await app.AdminClientAsync();
        using var wrong = app.WebsiteClient(password: ApiFactory.WebsitePassword + "x");
        await wrong.GetAsync("/api/v1/auth/setup-required");
        using var script = app.CreateClient();
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token");
        await script.GetAsync("/api/v1/device");
        using var failed = app.CreateClient();
        await failed.PostAsJsonAsync("/api/v1/auth/token", new { username = "admin", password = "wrong password here" });

        var audit = await ReadAuditAsync(app.DataDirectory, "Refused a wrong website password", "Refused a token", "Failed sign-in");

        Assert.Contains("Admin 'admin' created", audit, StringComparison.Ordinal);
        Assert.Contains("Refused a wrong website password from", audit, StringComparison.Ordinal);
        Assert.Contains("Refused a token (invalid) on the Local endpoint", audit, StringComparison.Ordinal);
        Assert.Contains("Failed sign-in for 'admin'", audit, StringComparison.Ordinal);
        Assert.DoesNotContain("not-a-token", audit, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong password here", audit, StringComparison.Ordinal);
        Assert.DoesNotContain(ApiFactory.WebsitePassword, audit, StringComparison.Ordinal);
        // Only security events. A radio bridge linking is one (it controls the radio); nothing else about the radio is.
        var withoutBridgeLinks = string.Join('\n', audit.Split('\n').Where(l => !l.Contains("Radio bridge link", StringComparison.Ordinal)));
        Assert.DoesNotContain("radio", withoutBridgeLinks, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The audit log, once it has all of <paramref name="expected"/> (or after 5 seconds, for the asserts to say what's missing).</summary>
    private static async Task<string> ReadAuditAsync(string data, params string[] expected)
    {
        var text = "";
        var logs = Path.Combine(data, "logs");
        for (var i = 0; i < 50; i++)
        {
            var file = Directory.Exists(logs) ? Directory.GetFiles(logs, "audit-*.log").SingleOrDefault() : null;
            if (file is not null)
            {
                await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                text = await reader.ReadToEndAsync();
                if (text.Length > 0 && expected.All(e => text.Contains(e, StringComparison.Ordinal)))
                {
                    return text;
                }
            }
            await Task.Delay(100);
        }
        return text.Length > 0 ? text : throw new Xunit.Sdk.XunitException("No audit log was written in " + logs + ": " + string.Join(", ", Directory.Exists(logs) ? Directory.GetFileSystemEntries(data, "*", SearchOption.AllDirectories) : ["(no logs folder)", .. Directory.Exists(data) ? Directory.GetFileSystemEntries(data) : []]));
    }

    [Fact]
    public async Task Auth_answers_are_never_stored_and_others_are_left_alone()
    {
        using var script = app.CreateClient();

        var setup = await script.GetAsync("/api/v1/auth/setup-required");
        Assert.True(setup.Headers.CacheControl?.NoStore);
        var health = await script.GetAsync("/healthz");
        Assert.NotEqual(true, health.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public void Kestrel_has_limits_and_the_photo_upload_its_own()
    {
        var limits = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;

        Assert.Equal(ApiHardening.MaxRequestBodyBytes, limits.MaxRequestBodySize);
        Assert.Equal(TimeSpan.FromSeconds(15), limits.RequestHeadersTimeout);
        Assert.Equal(32 * 1024, limits.MaxRequestHeadersTotalSize);
        Assert.NotNull(limits.MinRequestBodyDataRate);
        Assert.True(ImageLimits.MaxRequestBytes > ApiHardening.MaxRequestBodyBytes);
    }
}
