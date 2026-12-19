using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using MeshCore.Hosting;
using Microsoft.Extensions.Hosting;

namespace MeshCore.Bridge;

/// <summary>
/// <c>MeshCore.Bridge api-password</c>: stores the bridge password (made by <c>MeshCore.Api bridge-password</c>) encrypted
/// in the bridge's settings, like <c>MeshCore.Web api-password</c> does for the website. Asks for it with hidden input, or
/// reads it with <c>--stdin</c> (the last non-empty line). How the API's certificate is checked: <c>--thumbprint</c> pins
/// the API's own certificate, <c>--certificate-authority</c> trusts a cluster's own authority (a PEM file), and
/// <c>--public-certificate</c> trusts it as a browser does (a cluster's ingress with Let's Encrypt); each clears the
/// others. <c>--check</c> then asks the API whether the password is right, <c>--status</c> says whether one is set,
/// <c>--api-url</c> also sets where the API is (<c>Bridge:ApiUrl</c>), and <c>--file</c> picks the settings file.
/// </summary>
public static class ApiPasswordCommand
{
    public const string Name = "api-password";

    public static Task<int> RunAsync(string[] args) => RunAsync(args, Console.In, Console.Out, Console.Error, ReadHidden);

    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error,
        Func<string?>? prompt = null, HttpMessageHandler? checkHandler = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        bool stdin = false, check = false, status = false, publicCertificate = false;
        string? file = null, thumbprint = null, apiUrl = null, authority = null;
        var rest = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--stdin":
                    stdin = true;
                    break;
                case "--check":
                    check = true;
                    break;
                case "--status":
                    status = true;
                    break;
                case "--file" when i + 1 < args.Length:
                    file = args[++i];
                    break;
                case "--thumbprint" when i + 1 < args.Length:
                    thumbprint = args[++i];
                    break;
                case "--api-url" when i + 1 < args.Length:
                    apiUrl = args[++i].Trim();
                    break;
                case "--certificate-authority" when i + 1 < args.Length:
                    authority = args[++i].Trim();
                    break;
                case "--public-certificate":
                    publicCertificate = true;
                    break;
                case "--help" or "-h" or "/?":
                    await output.WriteLineAsync("Usage: MeshCore.Bridge api-password [--stdin] [--check] [--thumbprint <API certificate> | --certificate-authority <PEM file> | --public-certificate] [--api-url <wss://the API:5083>] [--file <settings file>] | --status");
                    return 0;
                default:
                    rest.Add(args[i]); // settings such as --Bridge:DataDirectory=...
                    break;
            }
        }

        HostApplicationBuilder builder;
        string dataDirectory;
        try
        {
            builder = BridgeProgram.CreateBuilder([.. rest]);
            if (file is not null)
            {
                // The chosen file counts too, for --status and --check (as it would if the bridge read it).
                Microsoft.Extensions.Configuration.JsonConfigurationExtensions.AddJsonFile(builder.Configuration, Path.GetFullPath(file), optional: true, reloadOnChange: false);
            }
            dataDirectory = BridgeProgram.DataDirectory(builder.Configuration);
            if (status)
            {
                var (code, message) = PasswordSettingStatus.Of(builder, dataDirectory, BridgeOptions.PasswordKey);
                await output.WriteLineAsync(message);
                return code;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            await error.WriteLineAsync($"MeshCore.Bridge api-password: {ex.Message}");
            return 1;
        }

        if (apiUrl is not null && BridgeOptions.ApiUrlProblem(apiUrl) is { } apiUrlProblem)
        {
            await error.WriteLineAsync($"MeshCore.Bridge api-password: {apiUrlProblem}");
            return 1;
        }

        if (new[] { thumbprint is not null, authority is not null, publicCertificate }.Count(x => x) > 1)
        {
            await error.WriteLineAsync("MeshCore.Bridge api-password: give one of --thumbprint (the API's own certificate), "
                                       + "--certificate-authority (a cluster's own authority) and --public-certificate.");
            return 1;
        }

        string? pin;
        try
        {
            pin = BridgeCertificatePin.Normalize(thumbprint);
            if (authority is not null)
            {
                authority = Path.GetFullPath(authority);
                _ = BridgeCertificatePin.LoadAuthorities(authority); // a file the bridge can use, before anything is saved
            }
        }
        catch (FormatException ex)
        {
            await error.WriteLineAsync($"MeshCore.Bridge api-password: {ex.Message}");
            return 1;
        }

        string? password;
        if (stdin || prompt is null)
        {
            // A byte order mark isn't part of it: Windows PowerShell puts one at the start of what it pipes when its
            // $OutputEncoding is UTF-8 with BOM, and string.Trim() keeps it.
            password = (await input.ReadToEndAsync()).Split('\n').Select(l => l.Trim().Trim('\uFEFF').Trim()).LastOrDefault(l => l.Length > 0);
        }
        else
        {
            await output.WriteAsync("Bridge password (from MeshCore.Api bridge-password; nothing shows while you type): ");
            password = prompt()?.Trim();
            await output.WriteLineAsync();
        }
        if (!PasswordSettingStatus.LooksLikePassword(password))
        {
            await error.WriteLineAsync($"MeshCore.Bridge api-password: that isn't a bridge password ({PasswordSettingStatus.Rule}). "
                                       + "Make one on the API's computer with: MeshCore.Api bridge-password");
            return 1;
        }

        string target;
        try
        {
            // From source (Development) into the local file, which no build or commit overwrites.
            target = file is not null ? Path.GetFullPath(file)
                : Path.Combine(builder.Environment.ContentRootPath, builder.Environment.IsDevelopment() ? BridgeProgram.LocalSettingsFile : "appsettings.json");
            JsonSettingsFile.SetString(target, BridgeOptions.PasswordKey, SettingsProtector.ForDataDirectory(dataDirectory).Protect(password));
            if (pin is not null || authority is not null || publicCertificate)
            {
                // One way to check the certificate: the others are cleared (the bridge refuses a thumbprint and an
                // authority together).
                JsonSettingsFile.SetString(target, BridgeOptions.ThumbprintKey, pin ?? "");
                JsonSettingsFile.SetString(target, BridgeOptions.AuthorityKey, authority ?? "");
                builder.Configuration[BridgeOptions.ThumbprintKey] = pin ?? ""; // for --check
                builder.Configuration[BridgeOptions.AuthorityKey] = authority ?? "";
            }
            if (apiUrl is not null)
            {
                JsonSettingsFile.SetString(target, BridgeOptions.ApiUrlKey, apiUrl);
                builder.Configuration[BridgeOptions.ApiUrlKey] = apiUrl; // for --check
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SettingsException or CryptographicException)
        {
            await error.WriteLineAsync($"MeshCore.Bridge api-password: {ex.Message}");
            return 1;
        }
        var alsoSaved = new[]
        {
            pin is null ? null : BridgeOptions.ThumbprintKey, authority is null ? null : BridgeOptions.AuthorityKey,
            publicCertificate ? "no pinned certificate" : null, apiUrl is null ? null : BridgeOptions.ApiUrlKey,
        }.OfType<string>().ToList();
        await output.WriteLineAsync($"Saved encrypted in {Path.GetRelativePath(Directory.GetCurrentDirectory(), target)} ({BridgeOptions.PasswordKey}"
                                    + (alsoSaved.Count == 0 ? "" : $", and {string.Join(" and ", alsoSaved)}") + "). Restart MeshCore.Bridge to use it.");
        if (!check)
        {
            return 0;
        }

        // The settings as the bridge will see them (the new thumbprint, or the one already set).
        var options = new BridgeOptions();
        Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(builder.Configuration.GetSection(BridgeOptions.Section), options);
        pin = string.IsNullOrWhiteSpace(options.Api.CertificateThumbprint) ? null : options.Api.CertificateThumbprint;
        if (!Uri.TryCreate(options.ApiUrl?.Trim(), UriKind.Absolute, out _))
        {
            await error.WriteLineAsync($"MeshCore.Bridge api-password: Bridge:ApiUrl '{options.ApiUrl}' isn't an address, so there's nothing to check.");
            return 2;
        }
        var link = options.LinkUri();
        await output.WriteAsync($"Checking with the API at {link} ... ");
        var (ok, verdict) = await CheckAsync(link, password, pin, checkHandler, options.Api.CertificateAuthority);
        await output.WriteLineAsync(verdict);
        return ok ? 0 : 2;
    }

    /// <summary>
    /// Asks the API whether it takes the password, without linking: a plain HTTPS request to the link address with the
    /// password. The API checks the password before it asks for a WebSocket, so "WebSocket required" (400) means
    /// accepted, and the running bridge's link, if any, isn't disturbed. A new password on the API takes a restart of the
    /// API first. The certificate is checked as the bridge checks it, before anything is sent.
    /// </summary>
    internal static async Task<(bool Ok, string Verdict)> CheckAsync(Uri link, string password, string? thumbprint, HttpMessageHandler? handler = null, string? authority = null)
    {
        BridgeCertificatePin pin;
        try
        {
            pin = new BridgeCertificatePin(thumbprint, BridgeCertificatePin.LoadAuthorities(authority));
        }
        catch (FormatException ex)
        {
            return (false, ex.Message);
        }
        var url = new UriBuilder(link) { Scheme = link.Scheme == "wss" ? "https" : "http", Port = link.IsDefaultPort ? -1 : link.Port }.Uri;
        using var client = handler is null
            ? new HttpClient(new SocketsHttpHandler { SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = pin.Validate } })
            : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(10);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BridgeOptions.Username}:{password}")));
        try
        {
            using var response = await client.SendAsync(request);
            return response.StatusCode switch
            {
                HttpStatusCode.BadRequest => (true, "accepted."),
                HttpStatusCode.Unauthorized => (false, "refused: it isn't the API's bridge password. If you just made a new one, restart MeshCore.Api first."),
                HttpStatusCode.ServiceUnavailable => (false, "the API has no bridge password yet. Run MeshCore.Api bridge-password, or restart MeshCore.Api if you just did."),
                HttpStatusCode.TooManyRequests => (false, "the API has blocked this computer for a few minutes after too many wrong passwords."),
                HttpStatusCode.NotFound => (false, "the API has no bridge endpoint at that address. Check Bridge:ApiUrl and the API's Kestrel:Endpoints:Bridge:Url."),
                var code => (false, $"unexpected answer {(int)code} {response.ReasonPhrase}."),
            };
        }
        catch (HttpRequestException ex) when (BridgeCertificatePin.IsCertificateFailure(ex))
        {
            return (false, pin.Explain(link));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, $"can't reach the API ({ex.Message}). Is MeshCore.Api running with its bridge endpoint on? The password is saved anyway.");
        }
    }

    /// <summary>Reads a line without showing it. Falls back to a plain read when there's no console (input redirected).</summary>
    private static string? ReadHidden()
    {
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine();
        }
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                return text.ToString();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
    }
}
