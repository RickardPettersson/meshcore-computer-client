using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using MeshCore.Host.Hosting;

namespace MeshCore.Host.Auth;

public static class AuthSetup
{
    /// <summary>Registers users, password hashing, JWT bearer auth, policies and the auth rate limit.</summary>
    public static IServiceCollection AddMeshCoreAuth(this IServiceCollection services, IConfiguration configuration, string dataDirectory)
    {
        services.AddOptions<AuthOptions>().Bind(configuration.GetSection(AuthOptions.SectionName));

        services.AddMeshCoreDataProtection(dataDirectory);
        services.AddSingleton<IUserStore>(new JsonUserStore(Path.Combine(dataDirectory, "appsettings.auth.json")));
        services.AddSingleton<UserService>();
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

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(AuthPolicies.AuthRateLimit, http =>
            {
                // Per client: on the API, the browser's address the website passes on (or the caller's own, see
                // ClientAddress). Account lockout applies as well. Until S-09 the combined MeshCore.Host uses this policy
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
