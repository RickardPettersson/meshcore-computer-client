using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace MeshCore.Api.Hosting;

/// <summary>
/// Limits that keep one misbehaving caller from tying up the API (S-14): small requests, prompt headers, a minimum upload
/// speed. The photo upload has its own, larger body limit (<c>[RequestSizeLimit]</c>). Answers that carry tokens or
/// account details are never stored by a browser or proxy.
/// </summary>
public static class ApiHardening
{
    /// <summary>Largest request body, except where an endpoint allows more (the photo upload).</summary>
    public const long MaxRequestBodyBytes = 1024 * 1024;

    public static WebApplicationBuilder AddApiLimits(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WebHost.ConfigureKestrel(k => Apply(k.Limits));
        return builder;
    }

    internal static void Apply(KestrelServerLimits limits)
    {
        limits.MaxRequestBodySize = MaxRequestBodyBytes;
        limits.MaxRequestHeadersTotalSize = 32 * 1024;
        limits.MaxRequestHeaderCount = 64;
        limits.MaxRequestLineSize = 8 * 1024;
        limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
        limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
        limits.MinRequestBodyDataRate = new MinDataRate(bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(10));
        limits.MaxConcurrentConnections = 500;
        limits.MaxConcurrentUpgradedConnections = 200; // live-update connections (the website's relay, scripts)
    }

    /// <summary><c>Cache-Control: no-store</c> on the sign-in, token and user-account answers.</summary>
    public static IApplicationBuilder UseNoStoreForAuth(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use((http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api/v1/auth") || http.Request.Path.StartsWithSegments("/api/v1/users"))
            {
                http.Response.OnStarting(() =>
                {
                    http.Response.Headers.CacheControl = "no-store";
                    http.Response.Headers.Pragma = "no-cache";
                    return Task.CompletedTask;
                });
            }
            return next(http);
        });
    }
}
