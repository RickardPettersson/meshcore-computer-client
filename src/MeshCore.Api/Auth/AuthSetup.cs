using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using MeshCore.Hosting;

namespace MeshCore.Api.Auth;

public static partial class AuthSetup
{
    /// <summary>Registers users, password hashing, JWT bearer auth, policies and the auth rate limit.</summary>
    public static IServiceCollection AddMeshCoreAuth(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AuthOptions>().Bind(configuration.GetSection(AuthOptions.SectionName));

        // The keys behind the token-signing key, in the database (K-02); the old keys folder is copied in on start.
        services.AddMeshCoreDataProtection(configuration, sp => new DatabaseKeyRepository(sp.GetRequiredService<MeshCore.Data.KeyRingTables>()));
        services.AddSingleton<DatabaseUserStore>(); // the users in the database (K-01); the old file moves in on start
        services.AddSingleton<IUserStore>(sp => sp.GetRequiredService<DatabaseUserStore>());
        services.AddSingleton<UserService>();
        services.AddSingleton<SetupCode>(); // the first Admin needs it in container mode (K-03)
        services.AddSingleton<JwtKeyProvider>();
        services.AddSingleton<TokenService>();

        // The API accepts ONLY bearer tokens, never a cookie, so a signed-in browser can't be tricked into calling it
        // from another site (CSRF). The website has its own cookie, in its own program.
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<TokenService>((o, tokens) =>
            {
                o.MapInboundClaims = false;
                o.TokenValidationParameters = tokens.ValidationParameters();
                o.Events = new JwtBearerEvents
                {
                    OnTokenValidated = RejectRevokedTokensAsync,
                    // Bad, expired or revoked tokens go to the audit log (never the token itself).
                    OnAuthenticationFailed = ctx =>
                    {
                        AuditTokenRefused(ctx.HttpContext, ctx.Exception switch
                        {
                            Microsoft.IdentityModel.Tokens.SecurityTokenExpiredException => "expired",
                            _ => "invalid",
                        });
                        return Task.CompletedTask;
                    },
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

        services.AddMeshCorePolicies();
        services.AddMeshCoreWebsiteAuth();

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(AuthPolicies.AuthRateLimit, http =>
            {
                // Per client: on the API, the browser's address the website passes on (or the caller's own, see
                // ClientAddress). Account lockout applies as well. The website uses this policy
                // for the website's own pages too, with the browser's address in a separate bucket, so one sign-in through
                // the website isn't counted twice.
                var api = http.Request.Path.StartsWithSegments("/api");
                var ip = api ? ClientAddress.Of(http) : ClientAddress.Normalize(http.Connection.RemoteIpAddress);
                return RateLimitPartition.GetFixedWindowLimiter((api ? "api:" : "web:") + (ip?.ToString() ?? "unknown"),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
        });

        return services;
    }

    /// <summary>
    /// Tokens stay valid only while the user exists, is enabled, and has the same security stamp,
    /// so a password reset, role change or disable signs that user out immediately.
    /// </summary>
    private static async Task RejectRevokedTokensAsync(TokenValidatedContext context)
    {
        // A token works only on the endpoint it was issued on, so one taken from the website is useless to a script,
        // and the reverse.
        var expected = TokenService.AudienceFor(ApiEndpoint.Of(context.HttpContext));
        if (context.Principal?.FindFirst("aud")?.Value != expected)
        {
            context.Fail("The token was issued for the other endpoint.");
            AuditTokenRefused(context.HttpContext, "issued for the other endpoint");
            return;
        }
        var users = context.HttpContext.RequestServices.GetRequiredService<UserService>();
        var id = context.Principal?.FindFirst(MeshClaims.UserId)?.Value;
        var stamp = context.Principal?.FindFirst(MeshClaims.SecurityStamp)?.Value;
        var user = id is null ? null : await users.FindAsync(id, context.HttpContext.RequestAborted);
        if (user is not { Enabled: true } || user.SecurityStamp != stamp)
        {
            context.Fail("The token has been revoked.");
            AuditTokenRefused(context.HttpContext, "revoked");
        }
    }

    private static void AuditTokenRefused(HttpContext http, string reason) =>
        LogTokenRefused(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(AuditFile.Category),
            reason, ApiEndpoint.Of(http).ToString(), ClientAddress.Of(http)?.ToString() ?? "unknown", http.Request.Path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a token ({Reason}) on the {Endpoint} endpoint from {Client} for {Path}")]
    private static partial void LogTokenRefused(ILogger logger, string reason, string endpoint, string client, string path);
}
