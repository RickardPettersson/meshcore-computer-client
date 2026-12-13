using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MeshCore.Hosting;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.Net.Http.Headers;

namespace MeshCore.Api.Auth;

/// <summary><c>Api:Website</c>: how the website proves itself on the internal endpoint (docs/WEBSITE-PASSWORD.md).</summary>
public sealed class WebsiteOptions
{
    public const string SectionName = "Api:Website";
    public const string PasswordKey = SectionName + ":Password";

    /// <summary>Not a secret: it keeps the standard Basic format and makes the log readable.</summary>
    public string Username { get; set; } = "website";

    /// <summary>The website password, decrypted at startup from its <c>enc:v1:</c> value. Empty: not set up.</summary>
    public string? Password { get; set; }
}

/// <summary>Which of the API's two ports a request came in on.</summary>
public enum ApiEndpointKind
{
    /// <summary><c>127.0.0.1:5081</c>, for your own scripts: bearer tokens only.</summary>
    Local,

    /// <summary><c>127.0.0.1:5082</c>, for the website: the website password on every request.</summary>
    Internal,

    /// <summary><c>127.0.0.1:5083</c>, for the radio bridge: only its WebSocket, with the bridge password (Phase 11).</summary>
    Bridge,
}

public static class ApiEndpoint
{
    public const string LocalName = "Local";
    public const string InternalName = "Internal";
    public const string BridgeName = "Bridge";
    internal const string ItemKey = "MeshCore.ApiEndpoint";

    /// <summary>
    /// The endpoint of this request's connection, as tagged by <see cref="TagKestrelEndpoints"/>. Anything untagged counts as
    /// <see cref="ApiEndpointKind.Local"/>, the one that trusts nothing but a bearer token.
    /// </summary>
    public static ApiEndpointKind Of(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        return http.Features.Get<IConnectionItemsFeature>()?.Items is { } items
               && items.TryGetValue(ItemKey, out var kind) && kind is ApiEndpointKind k
            ? k
            : ApiEndpointKind.Local;
    }

    /// <summary>
    /// Tags each connection with the Kestrel endpoint (<c>Kestrel:Endpoints:Local</c> or <c>Internal</c>) it arrived on.
    /// Over HTTPS, the internal endpoint uses <paramref name="internalCertificate"/> unless the settings name a certificate
    /// of their own. With <c>Api:LocalEndpoint:Enabled</c> false the local endpoint is left out (S-15).
    /// </summary>
    public static void TagKestrelEndpoints(this WebApplicationBuilder builder, System.Security.Cryptography.X509Certificates.X509Certificate2? internalCertificate = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WebHost.ConfigureKestrel((context, kestrel) =>
        {
            var section = context.Configuration.GetSection("Kestrel");
            var loader = Hosting.EndpointBinding.LocalEnabled(context.Configuration)
                ? kestrel.Configure(section, reloadOnChange: true)
                : kestrel.Configure(WithoutEndpoint(section, LocalName));
            loader
                .Endpoint(InternalName, e =>
                {
                    // Kestrel may already have filled in a default (e.g. the .NET development certificate), so only a
                    // certificate named in this endpoint's own settings wins over the API's.
                    if (e.IsHttps && internalCertificate is not null && !e.ConfigSection.GetSection("Certificate").Exists())
                    {
                        e.HttpsOptions.ServerCertificate = internalCertificate;
                        e.HttpsOptions.ServerCertificateSelector = null;
                    }
                    e.ListenOptions.Use(Tag(ApiEndpointKind.Internal));
                })
                .Endpoint(BridgeName, e =>
                {
                    // The same certificate as the website's endpoint: the bridge pins its thumbprint too.
                    if (e.IsHttps && internalCertificate is not null && !e.ConfigSection.GetSection("Certificate").Exists())
                    {
                        e.HttpsOptions.ServerCertificate = internalCertificate;
                        e.HttpsOptions.ServerCertificateSelector = null;
                    }
                    e.ListenOptions.Use(Tag(ApiEndpointKind.Bridge));
                })
                .Endpoint(LocalName, e => e.ListenOptions.Use(Tag(ApiEndpointKind.Local)));
        });
    }

    /// <summary>The Kestrel settings without one endpoint (configuration keys can't be removed, so a filtered copy).</summary>
    private static IConfiguration WithoutEndpoint(IConfigurationSection kestrel, string name)
    {
        var skip = $"Endpoints:{name}";
        return new ConfigurationBuilder().AddInMemoryCollection(kestrel.AsEnumerable(makePathsRelative: true)
            .Where(p => p.Value is not null && !p.Key.Equals(skip, StringComparison.OrdinalIgnoreCase)
                        && !p.Key.StartsWith(skip + ":", StringComparison.OrdinalIgnoreCase))).Build();
    }

    private static Func<Microsoft.AspNetCore.Connections.ConnectionDelegate, Microsoft.AspNetCore.Connections.ConnectionDelegate> Tag(ApiEndpointKind kind) =>
        next => connection =>
        {
            connection.Items[ItemKey] = kind;
            return next(connection);
        };
}

/// <summary>The website password itself: making one, and the rules for one typed by hand.</summary>
public static class WebsitePassword
{
    public const int MinimumLength = 32;

    /// <summary>256 random bits as 43 characters (base64url: letters, digits, '-' and '_').</summary>
    public static string Generate() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Why the configured password can't be used, or null when it's fine (or not set).</summary>
    public static string? Problem(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var password = configuration[WebsiteOptions.PasswordKey];
        if (string.IsNullOrEmpty(password))
        {
            return null;
        }
        if (password.Length < MinimumLength || string.IsNullOrWhiteSpace(password))
        {
            return $"{WebsiteOptions.PasswordKey} is too short: it needs at least {MinimumLength} characters. "
                   + "Make one with: MeshCore.Api website-password";
        }
        return null;
    }

    /// <summary>Constant-time comparison of both parts, so the time taken says nothing about how close a guess was.</summary>
    internal static bool Matches(string expectedUsername, string expectedPassword, string username, string password)
    {
        var sameName = CryptographicOperations.FixedTimeEquals(Hash(expectedUsername), Hash(username));
        var samePassword = CryptographicOperations.FixedTimeEquals(Hash(expectedPassword), Hash(password));
        return sameName & samePassword;
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

/// <summary>Five wrong website passwords from one address within a minute block that address for five minutes.</summary>
public sealed class WebsiteLockout(TimeProvider time)
{
    public const int Attempts = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan BlockFor = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<IPAddress, Entry> entries = new();

    private sealed record Entry(int Failures, DateTimeOffset WindowStart, DateTimeOffset? BlockedUntil);

    /// <summary>When the address may try again, or null when it isn't blocked.</summary>
    public DateTimeOffset? BlockedUntil(IPAddress address)
    {
        if (entries.TryGetValue(address, out var entry) && entry.BlockedUntil is { } until)
        {
            if (time.GetUtcNow() < until)
            {
                return until;
            }
            entries.TryRemove(KeyValuePair.Create(address, entry));
        }
        return null;
    }

    /// <summary>Counts a wrong password; true when this one started a block.</summary>
    public bool Failed(IPAddress address)
    {
        var now = time.GetUtcNow();
        var entry = entries.AddOrUpdate(address,
            _ => new Entry(1, now, null),
            (_, e) => now - e.WindowStart > Window ? new Entry(1, now, null) : e with { Failures = e.Failures + 1 });
        if (entry.Failures >= Attempts && entry.BlockedUntil is null)
        {
            entries[address] = entry with { BlockedUntil = now + BlockFor };
            return true;
        }
        return false;
    }
}

/// <summary>
/// The internal endpoint's door: every request but <c>/healthz</c> needs the website password (HTTP Basic). With it, the
/// request is the website's (<see cref="MeshRoles.Website"/>), plus the signed-in user whose token comes in
/// <see cref="MeshHeaders.User"/>. The local endpoint refuses the website password: it takes bearer tokens only.
/// </summary>
public sealed partial class WebsiteAuthMiddleware
{
    private const string WebsiteItem = "MeshCore.Website";
    private const string TrustClientAddressItem = "MeshCore.TrustClientAddress";
    private const string AuthenticationType = "MeshCore.WebsitePassword";

    private readonly RequestDelegate next;
    private readonly WebsiteLockout lockout;
    private readonly TimeProvider time;
    private readonly ILogger<WebsiteAuthMiddleware> logger;
    private readonly ILogger audit; // refused and blocked: the audit log (AuditFile)
    private readonly string username;
    private readonly string? password;

    public WebsiteAuthMiddleware(RequestDelegate next, IConfiguration configuration, WebsiteLockout lockout, TimeProvider time,
        ILogger<WebsiteAuthMiddleware> logger, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        this.next = next;
        this.lockout = lockout;
        this.time = time;
        this.logger = logger;
        audit = loggers.CreateLogger(AuditFile.Category);
        // Read once: the value was decrypted at startup, and a new password takes a restart (as the guide says).
        var options = configuration.GetSection(WebsiteOptions.SectionName).Get<WebsiteOptions>() ?? new WebsiteOptions();
        username = options.Username;
        password = string.IsNullOrEmpty(options.Password) || SettingsProtector.IsEncrypted(options.Password) ? null : options.Password;
        if (password is null)
        {
            LogNoPassword(logger);
        }
    }

    /// <summary>True when this request carried the right website password.</summary>
    public static bool IsWebsite(HttpContext http) => http?.Items.ContainsKey(WebsiteItem) == true;

    /// <summary>True when <see cref="MeshHeaders.ClientIp"/> may be believed on this request (see <see cref="ClientAddress"/>).</summary>
    public static bool MayForwardClientAddress(HttpContext http) => http?.Items.ContainsKey(TrustClientAddressItem) == true;

    /// <summary>Marks a request as coming from the website, for tests of what follows.</summary>
    internal static void TrustClientAddress(HttpContext http) => http.Items[TrustClientAddressItem] = true;

    public async Task InvokeAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var basic = BasicCredentials(http.Request);

        if (ApiEndpoint.Of(http) == ApiEndpointKind.Local)
        {
            if (basic is not null)
            {
                await RefuseAsync(http, StatusCodes.Status401Unauthorized, problem: null, "Bearer token required",
                    "This is the endpoint for your own scripts: sign in with POST /api/v1/auth/token and send 'Authorization: Bearer <token>'. "
                    + "The website password works only on the website's endpoint.");
                return;
            }
            await next(http);
            return;
        }

        if (http.Request.Path.StartsWithSegments("/healthz"))
        {
            await next(http);
            return;
        }

        var from = ClientAddress.Normalize(http.Connection.RemoteIpAddress) ?? IPAddress.None;
        if (password is null)
        {
            await RefuseAsync(http, StatusCodes.Status503ServiceUnavailable, WebsitePasswordProblems.NotSetUp, "Website password not set up",
                "The API has no website password, so the website can't use it yet. Run MeshCore.Api website-password, give the "
                + "same password to the website (MeshCore.Web api-password), and restart both. See docs/WEBSITE-PASSWORD.md.");
            return;
        }

        if (lockout.BlockedUntil(from) is { } until)
        {
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling((until - time.GetUtcNow()).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await RefuseAsync(http, StatusCodes.Status429TooManyRequests, WebsitePasswordProblems.Blocked, "Too many wrong website passwords",
                "This address is blocked for a few minutes.");
            return;
        }

        if (basic is not { } credentials)
        {
            await RefuseAsync(http, StatusCodes.Status401Unauthorized, WebsitePasswordProblems.Missing, "Website password required",
                "This endpoint is for MeshCore.Web, with the website password (docs/WEBSITE-PASSWORD.md). "
                + "Your own scripts use the local endpoint (port 5081) with a bearer token.");
            return;
        }
        if (!WebsitePassword.Matches(username, password, credentials.Username, credentials.Password))
        {
            LogRefused(audit, from);
            if (lockout.Failed(from))
            {
                LogBlocked(audit, from, WebsiteLockout.BlockFor.TotalMinutes);
            }
            await RefuseAsync(http, StatusCodes.Status401Unauthorized, WebsitePasswordProblems.Wrong, "Wrong website password",
                "The API refused the website password. Give the website the same password as the API (docs/WEBSITE-PASSWORD.md).");
            return;
        }

        // The website. Its own identity, and the user's token (if any) where the bearer handler looks for it.
        http.Items[WebsiteItem] = true;
        TrustClientAddress(http);
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(MeshClaims.ClientId, username), new Claim(MeshClaims.Role, MeshRoles.Website)],
            AuthenticationType, MeshClaims.ClientId, MeshClaims.Role));
        var userToken = http.Request.Headers[MeshHeaders.User].ToString();
        http.Request.Headers.Remove(MeshHeaders.User);
        if (string.IsNullOrEmpty(userToken))
        {
            http.Request.Headers.Remove(HeaderNames.Authorization);
        }
        else
        {
            http.Request.Headers.Authorization = "Bearer " + userToken;
        }
        await next(http);
    }

    private static (string Username, string Password)? BasicCredentials(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
            var colon = decoded.IndexOf(':', StringComparison.Ordinal);
            return colon < 0 ? null : (decoded[..colon], decoded[(colon + 1)..]);
        }
        catch (FormatException)
        {
            return ("", ""); // malformed: counts as a wrong password
        }
    }

    // No WWW-Authenticate header: a browser that wanders onto this port never shows a sign-in box.
    private static Task RefuseAsync(HttpContext http, int status, string? problem, string title, string detail)
    {
        if (problem is not null)
        {
            http.Response.Headers[MeshHeaders.WebsitePassword] = problem;
        }
        return Results.Problem(statusCode: status, title: title, detail: detail).ExecuteAsync(http);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No website password (Api:Website:Password): the website can't use the API until it has one. Run: MeshCore.Api website-password (docs/WEBSITE-PASSWORD.md)")]
    private static partial void LogNoPassword(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a wrong website password from {Address}")]
    private static partial void LogRefused(ILogger logger, IPAddress address);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Too many wrong website passwords from {Address}: blocked for {Minutes} minutes")]
    private static partial void LogBlocked(ILogger logger, IPAddress address, double minutes);
}

/// <summary>
/// The website alone (no user, or a user token that didn't validate) gets 401, not 403: to the website that means "this
/// user isn't signed in (any more)", so it sends them to the sign-in page.
/// </summary>
internal sealed class WebsiteAloneIsUnauthorized : Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler
{
    private readonly Microsoft.AspNetCore.Authorization.Policy.AuthorizationMiddlewareResultHandler fallback = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, Microsoft.AspNetCore.Authorization.AuthorizationPolicy policy,
        Microsoft.AspNetCore.Authorization.Policy.PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden && context.User.FindFirst(MeshClaims.Role)?.Value == MeshRoles.Website)
        {
            authorizeResult = Microsoft.AspNetCore.Authorization.Policy.PolicyAuthorizationResult.Challenge();
        }
        return fallback.HandleAsync(next, context, policy, authorizeResult);
    }
}

public static class WebsiteAuthSetup
{
    public static IServiceCollection AddMeshCoreWebsiteAuth(this IServiceCollection services)
    {
        services.AddSingleton<WebsiteLockout>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, WebsiteAloneIsUnauthorized>();
        return services;
    }

    /// <summary>Before authentication, rate limits and routing to controllers.</summary>
    public static IApplicationBuilder UseMeshCoreWebsiteAuth(this IApplicationBuilder app) => app.UseMiddleware<WebsiteAuthMiddleware>();
}

/// <summary>
/// <c>MeshCore.Api website-password</c>: makes a new website password, stores it encrypted in the settings and prints it
/// once. <c>--quiet</c> prints only the password (for a pipe), <c>--file &lt;path&gt;</c> picks the settings file.
/// </summary>
public static class WebsitePasswordCommand
{
    public const string Name = "website-password";

    public static Task<int> RunAsync(string[] args) => RunAsync(args, Console.Out, Console.Error);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        bool quiet = false, status = false, thumbprint = false;
        string? file = null;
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
                case "--help" or "-h" or "/?":
                    await output.WriteLineAsync("Usage: MeshCore.Api website-password [--quiet] [--file <settings file>] | --status | --thumbprint");
                    return 0;
                default:
                    rest.Add(args[i]); // settings such as --MeshCore:DataDirectory=...
                    break;
            }
        }

        try
        {
            // The same content root, environment and data folder as the program itself, without starting it.
            var builder = WebApplication.CreateBuilder(HostingSetup.Options([.. rest], SettingsLocation.Api)).AddLocalSettingsFile();
            var dataDirectory = builder.DataDirectory("MeshCore:DataDirectory");
            if (status)
            {
                var (code, message) = PasswordSettingStatus.Of(builder, dataDirectory, WebsiteOptions.PasswordKey);
                await output.WriteLineAsync(message);
                return code;
            }
            // Over HTTPS the website pins the internal endpoint's certificate (S-15): its thumbprint goes with the password.
            string? pin = null;
            if (Hosting.EndpointBinding.InternalIsHttps(builder.Configuration))
            {
                var (certificate, _) = Hosting.InternalCertificate.LoadOrCreate(dataDirectory, builder.Configuration, DateTimeOffset.UtcNow);
                using (certificate)
                {
                    pin = Hosting.InternalCertificate.Thumbprint(certificate);
                }
            }
            if (thumbprint)
            {
                if (pin is null)
                {
                    await error.WriteLineAsync($"MeshCore.Api website-password: the website's endpoint ({Hosting.EndpointBinding.InternalUrlKey}) "
                                               + "doesn't use HTTPS, so there's no certificate to pin.");
                    return 1;
                }
                await output.WriteLineAsync(pin);
                return 0;
            }
            var root = builder.Environment.ContentRootPath;
            // From source (Development) into the git-ignored local file, so a password never lands in a commit.
            var target = file is not null ? Path.GetFullPath(file)
                : Path.Combine(root, builder.Environment.IsDevelopment() ? HostingSetup.LocalSettingsFile : "appsettings.json");

            var password = WebsitePassword.Generate();
            JsonSettingsFile.SetString(target, WebsiteOptions.PasswordKey, SettingsProtector.ForDataDirectory(dataDirectory).Protect(password));
            AuditFile.Write(dataDirectory, "A new website password was made and saved encrypted in {File}", target);

            if (quiet)
            {
                await output.WriteLineAsync(password);
                return 0;
            }
            var shown = Path.GetRelativePath(Directory.GetCurrentDirectory(), target);
            await output.WriteLineAsync($"""
                Website password (give it to MeshCore.Web; it isn't shown again):

                    {password}

                Saved encrypted in {shown} ({WebsiteOptions.PasswordKey}). Restart MeshCore.Api to use it.
                Next: on the website's computer run  MeshCore.Web api-password  and paste it.
                On one computer, one line does both:  MeshCore.Api website-password --quiet | MeshCore.Web api-password --stdin
                """);
            if (pin is not null)
            {
                await output.WriteLineAsync($"""

                    The website's endpoint uses HTTPS with this API's own certificate. Its SHA-256 thumbprint (not a secret):

                        {pin}

                    On the website's computer:  MeshCore.Web api-password --thumbprint {pin}
                    """);
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SettingsException or CryptographicException)
        {
            await error.WriteLineAsync($"MeshCore.Api website-password: {ex.Message}");
            return 1;
        }
    }
}
