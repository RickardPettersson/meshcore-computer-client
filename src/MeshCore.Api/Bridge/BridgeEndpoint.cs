using System.Net;
using MeshCore.Api.Auth;
using MeshCore.Hosting;

namespace MeshCore.Api.Bridge;

/// <summary>
/// The bridge endpoint (<c>Kestrel:Endpoints:Bridge</c>, port 5083): nothing but <c>/bridge/v1/link</c>, a WebSocket that
/// needs the bridge password (HTTP Basic) on the upgrade. Wrong passwords count towards a lockout of their own (5 in a
/// minute block the address for 5 minutes) and go to the audit log, as do refused second bridges.
/// </summary>
public sealed partial class BridgeEndpoint
{
    public const string Path = "/bridge/v1/link";

    private readonly BridgeLinkHost _host;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly WebsiteLockout _lockout;
    private readonly TimeProvider _time;
    private readonly ILogger _audit;
    private readonly string _username;
    private readonly string? _password;

    public BridgeEndpoint(BridgeLinkHost host, Microsoft.Extensions.Options.IOptions<BridgeLinkOptions> options, TimeProvider time,
        IHostApplicationLifetime lifetime, ILogger<BridgeEndpoint> logger, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(options);
        _host = host;
        _lifetime = lifetime;
        _time = time;
        _lockout = new WebsiteLockout(time); // its own count: the website's guesses don't block the bridge, nor the reverse
        _audit = loggers.CreateLogger(AuditFile.Category);
        _username = options.Value.Username;
        _password = string.IsNullOrEmpty(options.Value.Password) || SettingsProtector.IsEncrypted(options.Value.Password) ? null : options.Value.Password;
        if (_password is null)
        {
            LogNoPassword(logger);
        }
    }

    public async Task HandleAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!http.Request.Path.Equals(Path, StringComparison.Ordinal))
        {
            await RefuseAsync(http, StatusCodes.Status404NotFound, "Not found", $"This is the API's endpoint for the radio bridge; it has only {Path}.");
            return;
        }
        var from = ClientAddress.Normalize(http.Connection.RemoteIpAddress) ?? IPAddress.None;
        if (_password is null)
        {
            await RefuseAsync(http, StatusCodes.Status503ServiceUnavailable, "Bridge password not set up",
                "The API has no bridge password. Run MeshCore.Api bridge-password, give it to the bridge (MeshCore.Bridge api-password), and restart both.");
            return;
        }
        if (_lockout.BlockedUntil(from) is { } until)
        {
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling((until - _time.GetUtcNow()).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await RefuseAsync(http, StatusCodes.Status429TooManyRequests, "Too many wrong bridge passwords", "This address is blocked for a few minutes.");
            return;
        }
        if (BasicCredentials(http.Request) is not { } credentials)
        {
            await RefuseAsync(http, StatusCodes.Status401Unauthorized, "Bridge password required", "This endpoint is for MeshCore.Bridge, with the bridge password.");
            return;
        }
        if (!WebsitePassword.Matches(_username, _password, credentials.Username, credentials.Password))
        {
            LogRefused(_audit, from);
            if (_lockout.Failed(from))
            {
                LogBlocked(_audit, from, WebsiteLockout.BlockFor.TotalMinutes);
            }
            await RefuseAsync(http, StatusCodes.Status401Unauthorized, "Wrong bridge password", "Give the bridge the same password as the API.");
            return;
        }
        if (!http.WebSockets.IsWebSocketRequest)
        {
            await RefuseAsync(http, StatusCodes.Status400BadRequest, "WebSocket required", "The bridge link is a WebSocket.");
            return;
        }
        if (!_host.TryReserve(from, out var heldBy))
        {
            LogSecond(_audit, from, heldBy!);
            await RefuseAsync(http, StatusCodes.Status409Conflict, "A radio bridge is already connected",
                "The API takes one radio bridge at a time.");
            return;
        }

        try
        {
            using var socket = await http.WebSockets.AcceptWebSocketAsync();
            // The API stopping closes the link properly; a bridge that vanishes shows as the link dropping.
            await _host.RunAsync(socket, from, _lifetime.ApplicationStopping);
        }
        catch
        {
            // RunAsync frees the slot itself; this covers a failed accept.
            _host.Release(from);
            throw;
        }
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
            var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
            var colon = decoded.IndexOf(':', StringComparison.Ordinal);
            return colon < 0 ? ("", "") : (decoded[..colon], decoded[(colon + 1)..]);
        }
        catch (FormatException)
        {
            return ("", ""); // malformed: counts as a wrong password
        }
    }

    // No WWW-Authenticate header: a browser that wanders onto this port never shows a sign-in box.
    private static Task RefuseAsync(HttpContext http, int status, string title, string detail) =>
        Results.Problem(statusCode: status, title: title, detail: detail).ExecuteAsync(http);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The bridge endpoint is on, but there's no bridge password (Api:Bridge:Password). Run: MeshCore.Api bridge-password")]
    private static partial void LogNoPassword(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a wrong bridge password from {Address}")]
    private static partial void LogRefused(ILogger logger, IPAddress address);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Too many wrong bridge passwords from {Address}: blocked for {Minutes} minutes")]
    private static partial void LogBlocked(ILogger logger, IPAddress address, double minutes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a second radio bridge from {Address}: one is connected from {HeldBy}")]
    private static partial void LogSecond(ILogger logger, IPAddress address, IPAddress heldBy);
}

public static class BridgeSetup
{
    public static IServiceCollection AddMeshCoreBridgeLink(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BridgeLinkOptions>().Bind(configuration.GetSection(BridgeLinkOptions.SectionName));
        services.AddSingleton<BridgeLinkHost>();
        services.AddSingleton<BridgeEndpoint>();
        return services;
    }

    /// <summary>
    /// Requests on the bridge endpoint go to <see cref="BridgeEndpoint"/> and nowhere else; the other endpoints never see
    /// <c>/bridge</c>. Before anything else in the pipeline.
    /// </summary>
    public static IApplicationBuilder UseMeshCoreBridgeEndpoint(this IApplicationBuilder app) =>
        app.MapWhen(http => ApiEndpoint.Of(http) == ApiEndpointKind.Bridge, bridge =>
        {
            bridge.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.Zero }); // the link pings itself
            bridge.Run(http => http.RequestServices.GetRequiredService<BridgeEndpoint>().HandleAsync(http));
        });
}
