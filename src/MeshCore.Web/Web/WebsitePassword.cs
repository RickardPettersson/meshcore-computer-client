using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using MeshCore.Hosting;
using Microsoft.Extensions.Options;

namespace MeshCore.Web;

/// <summary><c>Web:Api</c>: how the website proves itself to the API (docs/WEBSITE-PASSWORD.md).</summary>
public sealed class WebApiOptions
{
    public const string SectionName = "Web:Api";
    public const string PasswordKey = SectionName + ":Password";

    /// <summary>Must match the API's <c>Api:Website:Username</c>. Not a secret.</summary>
    public string Username { get; set; } = "website";

    /// <summary>The website password, decrypted at startup from its <c>enc:v1:</c> value.</summary>
    public string? Password { get; set; }

    internal bool HasPassword => !string.IsNullOrEmpty(Password) && !SettingsProtector.IsEncrypted(Password);
}

/// <summary>
/// The link between the website and the API doesn't work, through no fault of the user: pages show what's wrong instead of
/// failing (<see cref="WebSetup.UseMeshCoreApiUnreachablePage"/>), and the layout's badges hide.
/// </summary>
public abstract class ApiLinkException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The API refused the website itself (not a user), or the website has no password to give it.</summary>
public sealed class WebsitePasswordException(string problem)
    : ApiLinkException(problem switch
    {
        NotSetUpHere => "The website has no website password (Web:Api:Password).",
        WebsitePasswordProblems.NotSetUp => "The API has no website password (Api:Website:Password).",
        WebsitePasswordProblems.Blocked => "The API blocked this website for a few minutes after too many wrong website passwords.",
        _ => "The API refused the website password.",
    })
{
    /// <summary>The website itself has no password (the others come from the API's <see cref="MeshHeaders.WebsitePassword"/>).</summary>
    public const string NotSetUpHere = "not-set-up-here";

    /// <summary>One of <see cref="WebsitePasswordProblems"/>, or <see cref="NotSetUpHere"/>.</summary>
    public string Problem { get; } = problem;
}

/// <summary>
/// After the API refuses the website password, the website doesn't ask again for a while: pages and the relay show the
/// refusal without calling the API. Its own password can't change without a restart anyway, and asking on every page
/// load (pages refresh by themselves) would soon reach the API's limit of wrong passwords, which then blocks this
/// computer's address, the real website included, for minutes.
/// </summary>
public sealed class WebsiteRefusals(TimeProvider time)
{
    public static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(1);

    private (string Problem, DateTimeOffset Until)? _last;

    /// <summary>The refusal that still stands, or null when the API may be asked.</summary>
    public string? Current => _last is { } last && time.GetUtcNow() < last.Until ? last.Problem : null;

    public void Refused(string problem, TimeSpan? retryAfter)
    {
        var wait = retryAfter is { } r && r > QuietFor ? r : QuietFor;
        _last = (problem, time.GetUtcNow() + wait);
    }

    public void Accepted() => _last = null;
}

/// <summary>
/// Sends the website password (HTTP Basic) on every call to the API, and turns the API's refusals of the website itself
/// into <see cref="WebsitePasswordException"/>. With no password set, or while a refusal stands
/// (<see cref="WebsiteRefusals"/>), the API isn't called at all.
/// </summary>
public sealed class WebsitePasswordHandler(IOptions<WebApiOptions> options, WebsiteRefusals refusals) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Headers.Authorization = Header(options.Value) ?? throw new WebsitePasswordException(WebsitePasswordException.NotSetUpHere);
        if (refusals.Current is { } standing)
        {
            throw new WebsitePasswordException(standing);
        }
        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues(MeshHeaders.WebsitePassword, out var values) && values.FirstOrDefault() is { } problem)
        {
            refusals.Refused(problem, response.Headers.RetryAfter?.Delta);
            response.Dispose();
            throw new WebsitePasswordException(problem);
        }
        if (response.IsSuccessStatusCode)
        {
            refusals.Accepted();
        }
        return response;
    }

    /// <summary>The <c>Authorization</c> header value, or null when there's no password.</summary>
    public static AuthenticationHeaderValue? Header(WebApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.HasPassword
            ? new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Username}:{options.Password}")))
            : null;
    }
}

/// <summary>
/// <c>MeshCore.Web api-password</c>: stores the website password (made by <c>MeshCore.Api website-password</c>) encrypted
/// in the settings. Asks for it with hidden input, or reads it with <c>--stdin</c> (the last non-empty line, so build
/// messages from <c>dotnet run</c> don't matter). <c>--check</c> then asks the API whether it's right; <c>--file</c> picks
/// the settings file.
/// </summary>
public static class ApiPasswordCommand
{
    public const string Name = "api-password";
    public const int MinimumLength = 32;

    public static Task<int> RunAsync(string[] args) => RunAsync(args, Console.In, Console.Out, Console.Error, ReadHidden);

    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error, Func<string?>? prompt = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        bool stdin = false, check = false, status = false;
        string? file = null;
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
                case "--help" or "-h" or "/?":
                    await output.WriteLineAsync("Usage: MeshCore.Web api-password [--stdin] [--check] [--file <settings file>] | --status");
                    return 0;
                default:
                    rest.Add(args[i]); // settings such as --Web:DataDirectory=...
                    break;
            }
        }

        if (status)
        {
            try
            {
                var builder = WebApplication.CreateBuilder(HostingSetup.Options([.. rest])).AddLocalSettingsFile();
                var (code, message) = PasswordSettingStatus.Of(builder, builder.DataDirectory("Web:DataDirectory"), WebApiOptions.PasswordKey);
                await output.WriteLineAsync(message);
                return code;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await error.WriteLineAsync($"MeshCore.Web api-password: {ex.Message}");
                return 1;
            }
        }

        string? password;
        if (stdin || prompt is null)
        {
            password = (await input.ReadToEndAsync()).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        }
        else
        {
            await output.WriteAsync("Website password (from MeshCore.Api website-password; nothing shows while you type): ");
            password = prompt()?.Trim();
            await output.WriteLineAsync();
        }
        if (string.IsNullOrEmpty(password) || password.Length < MinimumLength || password.Any(char.IsWhiteSpace))
        {
            await error.WriteLineAsync($"MeshCore.Web api-password: that isn't a website password (at least {MinimumLength} characters, no spaces). "
                                       + "Make one with: MeshCore.Api website-password");
            return 1;
        }

        string target, apiBase;
        try
        {
            var builder = WebApplication.CreateBuilder(HostingSetup.Options([.. rest])).AddLocalSettingsFile();
            var dataDirectory = builder.DataDirectory("Web:DataDirectory");
            var root = builder.Environment.ContentRootPath;
            // From source (Development) into the git-ignored local file, so a password never lands in a commit.
            target = file is not null ? Path.GetFullPath(file)
                : Path.Combine(root, builder.Environment.IsDevelopment() ? HostingSetup.LocalSettingsFile : "appsettings.json");
            JsonSettingsFile.SetString(target, WebApiOptions.PasswordKey, SettingsProtector.ForDataDirectory(dataDirectory).Protect(password));
            AuditFile.Write(dataDirectory, "The website password was saved encrypted in {File}", target);
            apiBase = WebSetup.ApiBaseUrl(builder.Configuration);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SettingsException or CryptographicException)
        {
            await error.WriteLineAsync($"MeshCore.Web api-password: {ex.Message}");
            return 1;
        }
        await output.WriteLineAsync($"Saved encrypted in {Path.GetRelativePath(Directory.GetCurrentDirectory(), target)} ({WebApiOptions.PasswordKey}). Restart MeshCore.Web to use it.");

        if (!check)
        {
            return 0;
        }
        await output.WriteAsync($"Checking with the API at {apiBase} ... ");
        var (ok, verdict) = await CheckAsync(new Uri(apiBase.TrimEnd('/') + "/api/v1/auth/setup-required"), new WebApiOptions { Password = password });
        await output.WriteLineAsync(verdict);
        return ok ? 0 : 2;
    }

    /// <summary>Asks the API whether it accepts the password. A new password on the API takes a restart of the API first.</summary>
    internal static async Task<(bool Ok, string Verdict)> CheckAsync(Uri url, WebApiOptions options, HttpMessageHandler? handler = null)
    {
        using var client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(10);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = WebsitePasswordHandler.Header(options);
        try
        {
            using var response = await client.SendAsync(request);
            var problem = response.Headers.TryGetValues(MeshHeaders.WebsitePassword, out var values) ? values.FirstOrDefault() : null;
            return (response.IsSuccessStatusCode, problem) switch
            {
                (true, _) => (true, "accepted."),
                (_, WebsitePasswordProblems.NotSetUp) => (false, "the API has no website password yet. Run MeshCore.Api website-password, or restart MeshCore.Api if you just did."),
                (_, WebsitePasswordProblems.Blocked) => (false, "the API has blocked this computer for a few minutes after too many wrong passwords."),
                (_, WebsitePasswordProblems.Wrong or WebsitePasswordProblems.Missing) => (false, "refused: it isn't the API's password. If you just made a new one, restart MeshCore.Api first."),
                _ => (false, $"unexpected answer {(int)response.StatusCode} {response.ReasonPhrase}."),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, $"can't reach the API ({ex.Message}). Is MeshCore.Api running? The password is saved anyway.");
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
