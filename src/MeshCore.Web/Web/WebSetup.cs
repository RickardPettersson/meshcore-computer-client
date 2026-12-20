using System.Threading.RateLimiting;
using MeshCore.Hosting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection.Extensions;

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
        services.Configure<WebApiOptions>(configuration.GetSection(WebApiOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<WebsiteRefusals>();
        services.TryAddTransient<WebsitePasswordHandler>();
        services.TryAddSingleton<ApiCertificatePin>();
        services.TryAddTransient<ApiCertificateHandler>();
        services.AddTransient<ApiTokenHandler>();
        services.AddTransient<ClientIpHandler>();
        services.AddHttpClient<MeshApiClient>(c =>
            {
                c.BaseAddress = new Uri(apiBase.TrimEnd('/') + "/api/v1/");
                // Radio calls time out sooner on the API side; this mostly bounds image uploads (shrink + upload).
                c.Timeout = TimeSpan.FromSeconds(90);
            })
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<ApiCertificatePin>().CreateHandler()) // pinned HTTPS (S-15)
            .AddHttpMessageHandler<ApiCertificateHandler>()
            .AddHttpMessageHandler<WebsitePasswordHandler>()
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
            o.SlidingExpiration = false; // The cookie expires with the API token inside it,
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            o.Events.OnValidatePrincipal = WebSessionRenewal.RenewAsync; // which is renewed while the user is active.
            o.Events.OnRedirectToLogin = ctx =>
            {
                // The page's scripts and its live updates can't follow a redirect to the sign-in page (they'd get its
                // HTML: a chat list showing the sign-in form, "Unexpected token '<'" when sending). They get 401, and
                // the page itself goes to sign in (site.js).
                if (IsFromScript(ctx.Request))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    ctx.Response.Headers[SignedOutHeader] = "1";
                    return Task.CompletedTask;
                }
                ctx.Response.Redirect(ctx.RedirectUri);
                return Task.CompletedTask;
            };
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

    /// <summary>Set on the 401 a script gets once its sign-in has expired.</summary>
    public const string SignedOutHeader = "X-MeshCore-Signed-Out";

    /// <summary>A request from the page's scripts (<c>X-Requested-With: fetch</c>) or its live updates (<c>/hubs</c>).</summary>
    internal static bool IsFromScript(HttpRequest request) =>
        request.Headers.XRequestedWith == "fetch" || request.Path.StartsWithSegments("/hubs");

    /// <summary>
    /// Sign-in for the website on its own: the auth cookie (set up in <see cref="AddMeshCoreWeb"/>), the shared policies,
    /// Data Protection keys for the cookie (kept by the API, K-02), and the sign-in rate limit per browser.
    /// </summary>
    public static IServiceCollection AddMeshCoreWebAuth(this IServiceCollection services, IConfiguration configuration, string dataDirectory)
    {
        // Its own client: the website password and the pinned certificate, but no user's token and no browser address,
        // so reading a sign-in cookie never needs the cookie it is reading.
        services.AddHttpClient(ApiKeyRepository.HttpClientName, c =>
            {
                c.BaseAddress = new Uri(ApiBaseUrl(configuration).TrimEnd('/') + "/api/v1/");
                c.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<ApiCertificatePin>().CreateHandler()) // pinned HTTPS (S-15)
            .AddHttpMessageHandler<ApiCertificateHandler>()
            .AddHttpMessageHandler<WebsitePasswordHandler>();
        services.AddMeshCoreDataProtection(configuration, sp => new ApiKeyRepository(sp.GetRequiredService<IHttpClientFactory>(), dataDirectory,
            sp.GetRequiredService<ILogger<ApiKeyRepository>>()));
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
    /// The website starts and runs while its link to the API doesn't work (S-10, S-13). A request that needs the API then
    /// gets a 503 page that says what's wrong and tries again, so the page carries on by itself once it's fixed:
    /// "API unreachable" (the API program is down or starting), or one of the website password pages (not set up, or
    /// refused). Calls from the pages' scripts get a JSON problem instead. Each kind is logged at most every 30 seconds.
    /// </summary>
    public static IApplicationBuilder UseMeshCoreApiUnreachablePage(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        try
        {
            await next();
        }
        catch (ApiLinkException ex) when (!http.Response.HasStarted)
        {
            var page = LinkPage.For(ex);
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastLinkLog);
            if (now - last > 30_000 && Interlocked.CompareExchange(ref _lastLinkLog, now, last) == last)
            {
                var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MeshCore.Web.Api");
                if (ex is ApiUnreachableException unreachable)
                {
                    LogApiUnreachable(logger, unreachable.Api, ex.InnerException?.Message);
                }
                else
                {
                    LogWebsitePassword(logger, ex.Message);
                }
            }

            http.Response.Clear();
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            http.Response.Headers.RetryAfter = page.RetrySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            http.Response.Headers.CacheControl = "no-store";
            var fromScript = http.Request.Headers["X-Requested-With"] == "fetch"
                             || http.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
            if (fromScript || !HttpMethods.IsGet(http.Request.Method))
            {
                await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: page.Title, detail: page.Detail).ExecuteAsync(http);
                return;
            }
            http.Response.ContentType = "text/html; charset=utf-8";
            await http.Response.WriteAsync(page.Html(), http.RequestAborted);
        }
    });

    private static long _lastLinkLog = -60_000;

    [LoggerMessage(Level = LogLevel.Warning, Message = "API unreachable at {Api}: {Reason}. Is MeshCore.Api running? Pages retry by themselves.")]
    private static partial void LogApiUnreachable(ILogger logger, Uri? api, string? reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Problem} Pages show what to do; see docs/WEBSITE-PASSWORD.md.")]
    private static partial void LogWebsitePassword(ILogger logger, string problem);

    /// <summary>What a page says when the link to the API doesn't work. The texts are fixed: nothing from the request.</summary>
    private sealed record LinkPage(string Title, string Detail, string BodyHtml, int RetrySeconds)
    {
        private const string SetUp = """
            <p>To set it up, on the computer with <code>MeshCore.Api</code>:</p>
            <pre class="bg-body-secondary p-2 rounded small mb-3">MeshCore.Api website-password --quiet | MeshCore.Web api-password --stdin</pre>
            <p>(on two computers: <code>MeshCore.Api website-password</code> on one, <code>MeshCore.Web api-password</code> on the
               other). Then restart both programs. See <code>docs/WEBSITE-PASSWORD.md</code>.</p>
            """;

        public static LinkPage For(ApiLinkException ex) => ex switch
        {
            ApiCertificateException c => new("The API's certificate doesn't match",
                c.Message + " The website accepts only the API certificate it was given.",
                $"""
                <p>The website reaches the API over HTTPS and accepts only the certificate whose SHA-256 thumbprint is in
                   <code>{WebApiOptions.ThumbprintKey}</code>. The API answered with another one, so the website didn't
                   send it anything.</p>
                <dl class="small">
                  <dt>Expected</dt><dd><code>{c.Expected ?? "(not set)"}</code></dd>
                  <dt>The API has</dt><dd><code>{System.Net.WebUtility.HtmlEncode(c.Actual ?? "(unknown)")}</code></dd>
                </dl>
                <p>On the API's computer, <code>MeshCore.Api website-password --thumbprint</code> shows its thumbprint. If
                   that's the one the API has, give it to the website (<code>MeshCore.Web api-password --thumbprint &lt;it&gt;</code>,
                   or edit <code>{WebApiOptions.ThumbprintKey}</code>) and restart it. If it isn't, something else answers
                   at the API's address: check <code>Web:ApiBaseUrl</code>.</p>
                <p class="mb-0 text-body-secondary small">This page checks again by itself.</p>
                """, 10),
            ApiUnreachableException => new("API unreachable",
                "The website can't reach the MeshCore API. Is MeshCore.Api running? Try again in a moment.",
                """
                <p>The website is running, but it can't reach the MeshCore API, which holds the radio connection and
                   the messages.</p>
                <p class="mb-0">Start <code>MeshCore.Api</code>, or wait while it starts. This page tries again every
                   5 seconds and carries on by itself once the API answers.</p>
                """, 5),
            WebsitePasswordException { Problem: WebsitePasswordException.NotSetUpHere or WebsitePasswordProblems.NotSetUp } p => new(
                "The website password isn't set up",
                p.Message + " The website and the API need the same website password before the website can show anything.",
                $"""
                <p>{System.Net.WebUtility.HtmlEncode(p.Message)} The website and the API need the same website password
                   before the website can show anything.</p>
                {SetUp}
                <p class="mb-0 text-body-secondary small">This page checks again by itself.</p>
                """, 10),
            WebsitePasswordException p => new("The API refused the website password",
                p.Message + " The website and the API must have the same website password.",
                $"""
                <p>{System.Net.WebUtility.HtmlEncode(p.Message)} The website and the API must have the same website
                   password: often one side got a new password and the other didn't.</p>
                {SetUp}
                <p class="mb-0 text-body-secondary small">This page checks again by itself, and asks the API at most once a
                   minute, so it doesn't get this computer blocked for too many wrong passwords.</p>
                """, 10),
            _ => new("API problem", ex.Message, $"<p class=\"mb-0\">{System.Net.WebUtility.HtmlEncode(ex.Message)}</p>", 10),
        };

        public string Html() => $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <meta http-equiv="refresh" content="{RetrySeconds}">
                <title>{Title} · MeshCore</title>
                <link rel="stylesheet" href="/lib/bootstrap/dist/css/bootstrap.min.css">
            </head>
            <body class="bg-body-tertiary">
                <main class="container py-5" style="max-width: 40rem">
                    <div class="card shadow-sm">
                        <div class="card-body p-4">
                            <h1 class="h4">{Title}</h1>
                            {BodyHtml}
                        </div>
                    </div>
                </main>
            </body>
            </html>
            """;
    }

    /// <summary>Where the website reaches the API (see <see cref="WebOptions.ApiBaseUrl"/>).</summary>
    /// <summary>
    /// Why the website mustn't start with this link to the API, or null (S-15): the website password may cross the
    /// network only over HTTPS, and a pinned thumbprint must be one.
    /// </summary>
    public static string? ApiLinkProblem(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        try
        {
            ApiCertificatePin.Normalize(configuration[WebApiOptions.ThumbprintKey]);
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }
        var url = ApiBaseUrl(configuration);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var api) || api.Scheme is not ("http" or "https"))
        {
            return $"Web:ApiBaseUrl isn't an http:// or https:// address: {url}";
        }
        // In container mode plain HTTP stays on the cluster network, where a NetworkPolicy lets only the website in (K-03).
        if (api.Scheme == "http" && !api.IsLoopback && !ContainerMode.IsOn(configuration))
        {
            return $"Web:ApiBaseUrl is {url}: plain HTTP to another computer would send the website password readably. "
                   + "Use https:// (the API's own certificate, pinned with Web:Api:CertificateThumbprint). See docs/WEBSITE-PASSWORD.md.";
        }
        return null;
    }

    public static string ApiBaseUrl(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[$"{WebOptions.SectionName}:{nameof(WebOptions.ApiBaseUrl)}"]
               ?? "http://127.0.0.1:5082";
    }
}
