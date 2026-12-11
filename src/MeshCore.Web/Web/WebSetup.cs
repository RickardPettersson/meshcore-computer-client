using System.Threading.RateLimiting;
using MeshCore.Hosting;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace MeshCore.Web;

public sealed class WebOptions
{
    public const string SectionName = "Web";

    /// <summary>Where the website reaches the API: by default the API's <c>Internal</c> endpoint (<c>http://127.0.0.1:5082</c>).</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>Send auth cookies only over HTTPS. Turn on once HTTPS is set up (Phase 8).</summary>
    public bool RequireHttps { get; set; }

    /// <summary>
    /// Map tiles for the contact map, as a Leaflet URL template. The default is OpenStreetMap's free tile server
    /// (no key needed; see its tile usage policy). The browser loads the tiles directly, so the CSP allows this host.
    /// </summary>
    public string MapTileUrl { get; set; } = "https://tile.openstreetmap.org/{z}/{x}/{y}.png";

    /// <summary>Credit shown in the map's corner, as the tile provider requires.</summary>
    public string MapAttribution { get; set; } = "&copy; <a href=\"https://www.openstreetmap.org/copyright\">OpenStreetMap</a> contributors";

    /// <summary>The scheme and host of <see cref="MapTileUrl"/> for the CSP (null when it isn't an absolute http(s) URL).</summary>
    public string? MapTileOrigin()
    {
        var host = MapTileUrl.Replace("{s}", "a", StringComparison.Ordinal);
        if (!Uri.TryCreate(host, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return null;
        }
        // Tile servers with {s} subdomains (a., b., c.) need the wildcard.
        var authority = MapTileUrl.Contains("{s}.", StringComparison.Ordinal) ? "*." + uri.Authority[(uri.Authority.IndexOf('.') + 1)..] : uri.Authority;
        return $"{uri.Scheme}://{authority}";
    }
}

public static partial class WebSetup
{
    public const string AuthCookieName = "MeshCore.Auth";

    public static IServiceCollection AddMeshCoreWeb(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(WebOptions.SectionName).Get<WebOptions>() ?? new WebOptions();
        var apiBase = ApiBaseUrl(configuration);

        services.Configure<WebOptions>(configuration.GetSection(WebOptions.SectionName));
        services.AddControllersWithViews();
        services.AddHttpContextAccessor();
        services.AddTransient<ApiTokenHandler>();
        services.AddTransient<ClientIpHandler>();
        services.AddHttpClient<MeshApiClient>(c =>
            {
                c.BaseAddress = new Uri(apiBase.TrimEnd('/') + "/api/v1/");
                // Radio calls time out sooner on the API side; this mostly bounds image uploads (shrink + upload).
                c.Timeout = TimeSpan.FromSeconds(90);
            })
            .AddHttpMessageHandler<ApiTokenHandler>()
            .AddHttpMessageHandler<ClientIpHandler>();

        services.AddSingleton<SetupGate>();
        services.AddScoped<ForcePasswordChangeFilter>();
        services.AddScoped<ApiErrorFilter>();

        var secure = options.RequireHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
        {
            o.Cookie.Name = AuthCookieName;
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = secure;
            o.LoginPath = "/Account/Login";
            o.LogoutPath = "/Account/Logout";
            o.AccessDeniedPath = "/Account/AccessDenied";
            o.SlidingExpiration = false; // The cookie expires with the API token inside it.
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.Events.OnRedirectToAccessDenied = ctx =>
            {
                // A user with a temporary password is "denied" everywhere; send them to change it instead.
                var pending = ctx.HttpContext.User.FindFirst(MeshClaims.MustChangePassword)?.Value == "true";
                ctx.Response.Redirect(pending ? "/Account/ChangePassword" : ctx.RedirectUri);
                return Task.CompletedTask;
            };
        });

        services.AddAntiforgery(o =>
        {
            o.Cookie.Name = "MeshCore.Antiforgery";
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = secure;
        });

        return services;
    }

    /// <summary>
    /// Sign-in for the website on its own: the auth cookie (set up in <see cref="AddMeshCoreWeb"/>), the shared policies,
    /// Data Protection keys for the cookie, and the sign-in rate limit per browser.
    /// </summary>
    public static IServiceCollection AddMeshCoreWebAuth(this IServiceCollection services, string dataDirectory)
    {
        services.AddMeshCoreDataProtection(dataDirectory);
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        services.AddMeshCorePolicies();
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Per browser. The API also limits sign-ins, by the browser's address the website passes on.
            o.AddPolicy(AuthPolicies.AuthRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                "web:" + (ClientIpHandler.Normalize(http.Connection.RemoteIpAddress)?.ToString() ?? "unknown"),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        return services;
    }

    /// <summary>Security headers for website pages. Everything is self-hosted, so the CSP can be strict.</summary>
    public static IApplicationBuilder UseMeshCoreSecurityHeaders(this IApplicationBuilder app)
    {
        var options = app.ApplicationServices.GetRequiredService<IConfiguration>().GetSection(WebOptions.SectionName).Get<WebOptions>() ?? new WebOptions();
        var tiles = options.MapTileOrigin() is { } origin ? " " + origin : "";
        return app.Use(async (http, next) =>
    {
        if (!http.Request.Path.StartsWithSegments("/api") && !http.Request.Path.StartsWithSegments("/scalar"))
        {
            var headers = http.Response.Headers;
            headers.ContentSecurityPolicy = $"default-src 'self'; img-src 'self' data:{tiles}; style-src 'self'; script-src 'self'; " +
                                            "font-src 'self'; connect-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'self'";
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "same-origin";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(self)"; // location: "use this device's location" in node settings
        }
        await next();
    });
    }

    /// <summary>
    /// Until the first Admin exists, every website page redirects to setup. Runs before authentication
    /// so a fresh install shows setup rather than a sign-in page nobody can use yet.
    /// </summary>
    public static IApplicationBuilder UseMeshCoreSetupGate(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        var path = http.Request.Path;
        var isPage = HttpMethods.IsGet(http.Request.Method)
                     && !path.StartsWithSegments("/api") && !path.StartsWithSegments("/Account/Setup")
                     && !path.StartsWithSegments("/Account/Status") && !path.StartsWithSegments("/Account/Certificate") && !path.StartsWithSegments("/Account/CertificateFile") && !path.StartsWithSegments("/healthz")
                     && !path.StartsWithSegments("/openapi") && !path.StartsWithSegments("/scalar");
        if (isPage && await http.RequestServices.GetRequiredService<SetupGate>().IsSetupRequiredAsync(http.RequestAborted))
        {
            http.Response.Redirect("/Account/Setup");
            return;
        }
        await next();
    });

    /// <summary>
    /// The website starts and runs while the API program is down (S-10). A request that needs the API then gets a 503
    /// "API unreachable" page that tries again every few seconds, so the page carries on by itself once the API is up.
    /// Calls from the pages' scripts get a JSON problem instead. Logged at most every 30 seconds.
    /// </summary>
    public static IApplicationBuilder UseMeshCoreApiUnreachablePage(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        try
        {
            await next();
        }
        catch (ApiUnreachableException ex) when (!http.Response.HasStarted)
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastUnreachableLog);
            if (now - last > 30_000 && Interlocked.CompareExchange(ref _lastUnreachableLog, now, last) == last)
            {
                LogApiUnreachable(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MeshCore.Web.Api"), ex.Api, ex.InnerException?.Message);
            }

            http.Response.Clear();
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            http.Response.Headers.RetryAfter = "5";
            http.Response.Headers.CacheControl = "no-store";
            var fromScript = http.Request.Headers["X-Requested-With"] == "fetch"
                             || http.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
            if (fromScript || !HttpMethods.IsGet(http.Request.Method))
            {
                await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "API unreachable",
                    detail: "The website can't reach the MeshCore API. Is MeshCore.Api running? Try again in a moment.").ExecuteAsync(http);
                return;
            }
            http.Response.ContentType = "text/html; charset=utf-8";
            await http.Response.WriteAsync(ApiUnreachableHtml, http.RequestAborted);
        }
    });

    private static long _lastUnreachableLog = -60_000;

    [LoggerMessage(Level = LogLevel.Warning, Message = "API unreachable at {Api}: {Reason}. Is MeshCore.Api running? Pages retry by themselves.")]
    private static partial void LogApiUnreachable(ILogger logger, Uri? api, string? reason);

    private const string ApiUnreachableHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="refresh" content="5">
            <title>API unreachable · MeshCore</title>
            <link rel="stylesheet" href="/lib/bootstrap/dist/css/bootstrap.min.css">
        </head>
        <body class="bg-body-tertiary">
            <main class="container py-5" style="max-width: 36rem">
                <div class="card shadow-sm">
                    <div class="card-body p-4">
                        <h1 class="h4">API unreachable</h1>
                        <p>The website is running, but it can't reach the MeshCore API, which holds the radio connection and
                           the messages.</p>
                        <p class="mb-0">Start <code>MeshCore.Api</code>, or wait while it starts. This page tries again every
                           5 seconds and carries on by itself once the API answers.</p>
                    </div>
                </div>
            </main>
        </body>
        </html>
        """;

    /// <summary>Where the website reaches the API (see <see cref="WebOptions.ApiBaseUrl"/>).</summary>
    public static string ApiBaseUrl(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[$"{WebOptions.SectionName}:{nameof(WebOptions.ApiBaseUrl)}"]
               ?? "http://127.0.0.1:5082";
    }
}
