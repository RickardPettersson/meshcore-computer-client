using MeshCore.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace MeshCore.Hosting;

/// <summary>The authorization policies, the same in the API (bearer token) and the website (cookie).</summary>
public static class AuthorizationSetup
{
    public static IServiceCollection AddMeshCorePolicies(this IServiceCollection services)
    {
        // Every user policy refuses the website's own identity (MeshRoles.Website): the website password alone, without a
        // signed-in user, can't read or send anything.
        services.AddAuthorizationBuilder()
            .AddPolicy(AuthPolicies.SignedIn, p => p.RequireAuthenticatedUser().RequireAssertion(IsAPerson))
            .AddPolicy(AuthPolicies.User, p => p.RequireAuthenticatedUser().RequireAssertion(IsAPersonWithNoPendingPasswordChange))
            .AddPolicy(AuthPolicies.Admin, p => p.RequireAuthenticatedUser().RequireAssertion(IsAPersonWithNoPendingPasswordChange).RequireRole(nameof(UserRole.Admin)))
            .AddPolicy(AuthPolicies.LiveUpdates, p => p.RequireAuthenticatedUser().RequireAssertion(c => IsTheWebsite(c) || IsAPersonWithNoPendingPasswordChange(c)))
            // Secure by default: anything without its own [Authorize]/[AllowAnonymous] needs a normal sign-in.
            .SetDefaultPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(IsAPersonWithNoPendingPasswordChange).Build())
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().RequireAssertion(IsAPersonWithNoPendingPasswordChange).Build());
        return services;
    }

    private static bool IsTheWebsite(AuthorizationHandlerContext context) =>
        context.User.FindFirst(MeshClaims.Role)?.Value == MeshRoles.Website;

    private static bool IsAPerson(AuthorizationHandlerContext context) => !IsTheWebsite(context);

    private static bool IsAPersonWithNoPendingPasswordChange(AuthorizationHandlerContext context) =>
        IsAPerson(context) && NoPendingPasswordChange(context);

    private static bool NoPendingPasswordChange(AuthorizationHandlerContext context) =>
        context.User.FindFirst(MeshClaims.MustChangePassword)?.Value != "true";
}
