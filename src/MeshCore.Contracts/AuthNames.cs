// Shared between MeshCore.Api and MeshCore.Web (Phase 9, task S-01): plain records, no behaviour.
// Mapping from storage and radio types (From methods) lives in the API: MeshCore.Api/Endpoints/ContractMappings.cs.

namespace MeshCore.Contracts;

public enum UserRole
{
    User = 0,
    Admin = 1,
}

/// <summary>Claim names in our access tokens (short, JWT-style; inbound claim mapping is off).</summary>
public static class MeshClaims
{
    public const string UserId = "sub";
    public const string Username = "name";
    public const string Role = "role";
    public const string SecurityStamp = "sstamp";
    public const string MustChangePassword = "mcp";
}

/// <summary>HTTP headers between the website and the API.</summary>
public static class MeshHeaders
{
    /// <summary>
    /// The browser's IP address, which the website adds to every API call. The API uses it for sign-in rate limits and the log,
    /// and believes it only from the website (see <c>ClientAddress</c> in the API).
    /// </summary>
    public const string ClientIp = "X-MeshCore-Client-IP";
}

public static class AuthPolicies
{
    /// <summary>Signed in and not waiting on a forced password change. The default for every endpoint.</summary>
    public const string User = "User";

    /// <summary><see cref="User"/> plus the Admin role.</summary>
    public const string Admin = "Admin";

    /// <summary>Signed in, even with a pending forced password change (only for change-password and "me").</summary>
    public const string SignedIn = "SignedIn";

    /// <summary>Rate-limit policy for anonymous auth endpoints.</summary>
    public const string AuthRateLimit = "auth";
}
