using System.Security.Cryptography;
using MeshCore.Api.Auth;
using MeshCore.Api.Hosting;
using MeshCore.Hosting;

namespace MeshCore.Api.Bridge;

/// <summary>
/// <c>MeshCore.Api bridge-password</c>: makes a new bridge password (256 random bits, separate from the website's),
/// stores it encrypted in the settings and prints it once, with the certificate thumbprint when the bridge endpoint uses
/// HTTPS. <c>--quiet</c> prints only the password (for a pipe), <c>--file &lt;path&gt;</c> picks the settings file,
/// <c>--status</c> says whether one is set, <c>--thumbprint</c> prints only the thumbprint. <c>--endpoint &lt;url&gt;</c>
/// also turns the bridge endpoint on at that address and takes the radio through the bridge
/// (<c>MeshCore:Connection = bridge</c>), in the same settings file: what the Linux and macOS installers use.
/// </summary>
public static class BridgePasswordCommand
{
    public const string Name = "bridge-password";

    public static Task<int> RunAsync(string[] args) => RunAsync(args, Console.Out, Console.Error);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        bool quiet = false, status = false, thumbprint = false;
        string? file = null, endpoint = null;
        var rest = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--quiet":
                    quiet = true;
                    break;
                case "--status":
                    status = true;
                    break;
                case "--thumbprint":
                    thumbprint = true;
                    break;
                case "--file" when i + 1 < args.Length:
                    file = args[++i];
                    break;
                case "--endpoint" when i + 1 < args.Length:
                    endpoint = args[++i];
                    break;
                case "--help" or "-h" or "/?":
                    await output.WriteLineAsync("Usage: MeshCore.Api bridge-password [--quiet] [--endpoint <url, e.g. https://0.0.0.0:5083>] [--file <settings file>] | --status | --thumbprint");
                    return 0;
                default:
                    rest.Add(args[i]); // settings such as --MeshCore:DataDirectory=...
                    break;
            }
        }

        try
        {
            var builder = WebApplication.CreateBuilder(HostingSetup.Options([.. rest], SettingsLocation.Api)).AddLocalSettingsFile();
            if (file is not null)
            {
                // The chosen file counts too, for --status and the thumbprint (as it would when the API reads it).
                builder.Configuration.AddJsonFile(Path.GetFullPath(file), optional: true, reloadOnChange: false);
            }
            if (endpoint is not null)
            {
                endpoint = endpoint.Trim();
                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                {
                    await error.WriteLineAsync($"MeshCore.Api bridge-password: --endpoint {endpoint} isn't an address like https://0.0.0.0:5083.");
                    return 2;
                }
                builder.Configuration[EndpointBinding.BridgeUrlKey] = endpoint;
                builder.Configuration["MeshCore:Connection"] = BridgeRadioEndpoint.Name;
                // The same rule as on start: plain HTTP only on this computer.
                if (EndpointBinding.Problem(builder.Configuration) is { } problem)
                {
                    await error.WriteLineAsync($"MeshCore.Api bridge-password: {problem}");
                    return 2;
                }
            }
            var dataDirectory = builder.DataDirectory("MeshCore:DataDirectory");
            if (status)
            {
                var (code, message) = PasswordSettingStatus.Of(builder, dataDirectory, BridgeLinkOptions.PasswordKey);
                await output.WriteLineAsync(message);
                return code;
            }
            // Over HTTPS the bridge pins the API's own certificate (the same one as the website's endpoint).
            string? pin = null;
            if (EndpointBinding.BridgeIsHttps(builder.Configuration))
            {
                var (certificate, _) = InternalCertificate.LoadOrCreate(dataDirectory, builder.Configuration, DateTimeOffset.UtcNow);
                using (certificate)
                {
                    pin = InternalCertificate.Thumbprint(certificate);
                }
            }
            if (thumbprint)
            {
                if (pin is null)
                {
                    await error.WriteLineAsync($"MeshCore.Api bridge-password: the bridge endpoint ({EndpointBinding.BridgeUrlKey}) "
                                               + "doesn't use HTTPS, so there's no certificate to pin.");
                    return 1;
                }
                await output.WriteLineAsync(pin);
                return 0;
            }
            var root = builder.Environment.ContentRootPath;
            var target = file is not null ? Path.GetFullPath(file)
                : Path.Combine(root, builder.Environment.IsDevelopment() ? HostingSetup.LocalSettingsFile : "appsettings.json");

            var password = WebsitePassword.Generate();
            JsonSettingsFile.SetString(target, BridgeLinkOptions.PasswordKey, SettingsProtector.ForDataDirectory(dataDirectory).Protect(password));
            AuditFile.Write(dataDirectory, "A new bridge password was made and saved encrypted in {File}", target);
            if (endpoint is not null)
            {
                JsonSettingsFile.SetString(target, EndpointBinding.BridgeUrlKey, endpoint);
                JsonSettingsFile.SetString(target, "MeshCore:Connection", BridgeRadioEndpoint.Name);
            }

            if (quiet)
            {
                await output.WriteLineAsync(password);
                return 0;
            }
            var shown = Path.GetRelativePath(Directory.GetCurrentDirectory(), target);
            await output.WriteLineAsync($"""
                Bridge password (give it to MeshCore.Bridge; it isn't shown again):

                    {password}

                Saved encrypted in {shown} ({BridgeLinkOptions.PasswordKey}). Restart MeshCore.Api to use it.
                Next: on the bridge's computer run  MeshCore.Bridge api-password  and paste it.
                """);
            if (!EndpointBinding.BridgeEnabled(builder.Configuration))
            {
                await output.WriteLineAsync($"""

                    The bridge endpoint isn't on yet: set {EndpointBinding.BridgeUrlKey} (e.g. http://127.0.0.1:5083, or
                    https://0.0.0.0:5083 for a bridge on another computer).
                    """);
            }
            if (pin is not null)
            {
                await output.WriteLineAsync($"""

                    The bridge endpoint uses HTTPS with this API's own certificate. Its SHA-256 thumbprint (not a secret):

                        {pin}

                    On the bridge's computer:  MeshCore.Bridge api-password --thumbprint {pin}
                    """);
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SettingsException or CryptographicException)
        {
            await error.WriteLineAsync($"MeshCore.Api bridge-password: {ex.Message}");
            return 1;
        }
    }
}
