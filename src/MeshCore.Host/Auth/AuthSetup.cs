using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;

namespace MeshCore.Host.Auth;

public static class AuthSetup
{
    private const string SelectorScheme = "BearerOrCookie";

    /// <summary>Registers users, password hashing, JWT bearer auth, policies and the auth rate limit.</summary>
    public static IServiceCollection AddMeshCoreAuth(this IServiceCollection services, IConfiguration configuration, string dataDirectory)
    {
        services.AddOptions<AuthOptions>().Bind(configuration.GetSection(AuthOptions.SectionName));

        var dataProtection = services.AddDataProtection()
            .SetApplicationName("MeshCoreComputerClient")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
        if (OperatingSystem.IsWindows())
        {
            dataProtection.ProtectKeysWithDpapi();
        }

        services.AddSingleton<IUserStore>(new JsonUserStore(Path.Combine(dataDirectory, "appsettings.auth.json")));
        services.AddSingleton<UserService>();
        services.AddSingleton<JwtKeyProvider>();
        services.AddSingleton<TokenService>();

        // Two front doors, one set of claims and policies:
        //  - /api/* accepts ONLY bearer tokens, never the cookie, so a signed-in browser can't be tricked
        //    into calling the API from another site (CSRF).
        //  - everything else (the website) uses the cookie.
        services.AddAuthentication(o =>
            {
                o.DefaultScheme = SelectorScheme;
                o.DefaultChallengeScheme = SelectorScheme;
            })
            .AddPolicyScheme(SelectorScheme, "Bearer for /api, cookie for the website", o =>
                o.ForwardDefaultSelector = http => http.Request.Path.StartsWithSegments("/api")
                    ? JwtBearerDefaults.AuthenticationScheme
                    : CookieAuthenticationDefaults.AuthenticationScheme)
            .AddJwtBearer()
            .AddCookie();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<TokenService>((o, tokens) =>
            {
                o.MapInboundClaims = false;
                o.TokenValidationParameters = tokens.ValidationParameters();
                o.Events = new JwtBearerEvents
                {
                    OnTokenValidated = RejectRevokedTokensAsync,
                    // Browsers can't set headers on WebSockets, so SignalR clients pass the token in the query string.
                    // Accept that only for the API hub, never for ordinary API calls (query strings end up in logs).
                    OnMessageReceived = ctx =>
                    {
                        if (ctx.Request.Path.StartsWithSegments("/api/v1/hub") && ctx.Request.Query["access_token"] is { Count: > 0 } token)
                        {
                            ctx.Token = token.ToString();
                        }
                        return Task.CompletedTask;
                    },
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(AuthPolicies.SignedIn, p => p.RequireAuthenticatedUser())
            .AddPolicy(AuthPolicies.User, p => p.RequireAuthenticatedUser().RequireAssertion(NoPendingPasswordChange))
            .AddPolicy(AuthPolicies.Admin, p => p.RequireAuthenticatedUser().RequireAssertion(NoPendingPasswordChange).RequireRole(nameof(UserRole.Admin)))
            // Secure by default: anything without its own [Authorize]/[AllowAnonymous] needs a normal sign-in.
            .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(NoPendingPasswordChange).Build())
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(NoPendingPasswordChange).Build());

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(AuthPolicies.AuthRateLimit, http =>
            {
                // Per client: on the API, the browser's address the website passes on (or the caller's own, see
                // ClientAddress); on the website's own pages, the browser's. Separate buckets, so one sign-in through the
                // website isn't counted twice while both run in one process. Account lockout applies as well.
                var api = http.Request.Path.StartsWithSegments("/api");
                var ip = api ? ClientAddress.Of(http) : ClientAddress.Normalize(http.Connection.RemoteIpAddress);
                return RateLimitPartition.GetFixedWindowLimiter((api ? "api:" : "web:") + (ip?.ToString() ?? "unknown"),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
        });

        return services;
    }

    private static bool NoPendingPasswordChange(AuthorizationHandlerContext context) =>
        context.User.FindFirst(MeshClaims.MustChangePassword)?.Value != "true";

    /// <summary>
    /// Tokens stay valid only while the user exists, is enabled, and has the same security stamp,
    /// so a password reset, role change or disable signs that user out immediately.
    /// </summary>
    private static async Task RejectRevokedTokensAsync(TokenValidatedContext context)
    {
        var users = context.HttpContext.RequestServices.GetRequiredService<UserService>();
        var id = context.Principal?.FindFirst(MeshClaims.UserId)?.Value;
        var stamp = context.Principal?.FindFirst(MeshClaims.SecurityStamp)?.Value;
        var user = id is null ? null : await users.FindAsync(id, context.HttpContext.RequestAborted);
        if (user is not { Enabled: true } || user.SecurityStamp != stamp)
        {
            context.Fail("The token has been revoked.");
        }
    }
}
