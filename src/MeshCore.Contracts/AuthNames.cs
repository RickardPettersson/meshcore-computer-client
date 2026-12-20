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

    /// <summary>"true" on a token from a sign-in with "keep me signed in": renewing it keeps the longer lifetime.</summary>
    public const string Remember = "rem";

    /// <summary>The website's name (<c>Api:Website:Username</c>) on the website's own identity, see <see cref="MeshRoles.Website"/>.</summary>
    public const string ClientId = "client_id";
}

/// <summary>Roles that aren't a <see cref="UserRole"/>.</summary>
public static class MeshRoles
{
    /// <summary>
    /// The website itself, signed in to the API with the website password (no user). It may use the anonymous auth endpoints
    /// on a browser's behalf and receive live updates, and nothing else: every user policy refuses it.
    /// </summary>
    public const string Website = "WebFrontend";
}

/// <summary>HTTP headers between the website and the API.</summary>
public static class MeshHeaders
{
    /// <summary>
    /// The browser's IP address, which the website adds to every API call. The API uses it for sign-in rate limits and the log,
    /// and believes it only from the website (see <c>ClientAddress</c> in the API).
    /// </summary>
    public const string ClientIp = "X-MeshCore-Client-IP";

    /// <summary>
    /// The signed-in user's access token, on calls from the website to the API's internal endpoint. The <c>Authorization</c>
    /// header carries the website password there (HTTP Basic), so the user's token travels in this one.
    /// </summary>
    public const string User = "X-MeshCore-User";

    /// <summary>
    /// On the API's refusals of the website itself (not of a user): why, one of <see cref="WebsitePasswordProblems"/>. A 401
    /// without it means the user isn't signed in.
    /// </summary>
    public const string WebsitePassword = "X-MeshCore-Website-Password";
}

/// <summary>Values of <see cref="MeshHeaders.WebsitePassword"/>.</summary>
public static class WebsitePasswordProblems
{
    /// <summary>The API has no website password (503).</summary>
    public const string NotSetUp = "not-set-up";

    /// <summary>The request had no website password (401).</summary>
    public const string Missing = "missing";

    /// <summary>The website password was wrong (401).</summary>
    public const string Wrong = "wrong";

    /// <summary>Too many wrong passwords from this address (429).</summary>
    public const string Blocked = "blocked";
}

public static class AuthPolicies
{
    /// <summary>Signed in and not waiting on a forced password change. The default for every endpoint.</summary>
    public const string User = "User";

    /// <summary><see cref="User"/> plus the Admin role.</summary>
    public const string Admin = "Admin";

    /// <summary>Signed in, even with a pending forced password change (only for change-password and "me").</summary>
    public const string SignedIn = "SignedIn";

    /// <summary>Live updates (the hub): a <see cref="User"/>, or the website itself (<see cref="MeshRoles.Website"/>).</summary>
    public const string LiveUpdates = "LiveUpdates";

    /// <summary>Rate-limit policy for anonymous auth endpoints.</summary>
    public const string AuthRateLimit = "auth";
}
