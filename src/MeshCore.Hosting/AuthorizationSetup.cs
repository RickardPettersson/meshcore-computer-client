using MeshCore.Host.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace MeshCore.Host.Hosting;

/// <summary>The authorization policies, the same in the API (bearer token) and the website (cookie).</summary>
public static class AuthorizationSetup
{
    public static IServiceCollection AddMeshCorePolicies(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder()
            .AddPolicy(AuthPolicies.SignedIn, p => p.RequireAuthenticatedUser())
            .AddPolicy(AuthPolicies.User, p => p.RequireAuthenticatedUser().RequireAssertion(NoPendingPasswordChange))
            .AddPolicy(AuthPolicies.Admin, p => p.RequireAuthenticatedUser().RequireAssertion(NoPendingPasswordChange).RequireRole(nameof(UserRole.Admin)))
            // Secure by default: anything without its own [Authorize]/[AllowAnonymous] needs a normal sign-in.
            .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(NoPendingPasswordChange).Build())
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(NoPendingPasswordChange).Build());
        return services;
    }

    private static bool NoPendingPasswordChange(AuthorizationHandlerContext context) =>
        context.User.FindFirst(MeshClaims.MustChangePassword)?.Value != "true";
}
