using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MeshCore.Api.Auth;

/// <summary>
/// The HMAC key that signs access tokens. Generated on first run, stored in the database encrypted
/// with Data Protection (DPAPI-protected keys on Windows), and kept in memory after that. One that can't be read here
/// (made on another computer) is replaced.
/// </summary>
public sealed class JwtKeyProvider(IUserStore store, IDataProtectionProvider dataProtection)
{
    private const int KeySizeBytes = 64; // HMAC-SHA512 block size
    private readonly IDataProtector _protector = dataProtection.CreateProtector("MeshCore.Auth.JwtSigningKey.v1");
    private SymmetricSecurityKey? _key;

    public SymmetricSecurityKey SigningKey => _key ?? throw new InvalidOperationException("Call InitializeAsync at startup first.");

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var protectedKey = await store.UpdateAsync(doc =>
        {
            if (doc.JwtKeyProtected is { } existing)
            {
                return (doc, existing);
            }
            var created = _protector.Protect(Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeySizeBytes)));
            return (doc with { JwtKeyProtected = created }, created);
        }, cancellationToken);
        string key;
        try
        {
            key = _protector.Unprotect(protectedKey);
        }
        catch (CryptographicException)
        {
            // Stored with other keys (a database copied from another computer): a new key, so everyone signs in again.
            key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeySizeBytes));
            var replaced = _protector.Protect(key);
            await store.UpdateAsync(doc => (doc with { JwtKeyProtected = replaced }, true), cancellationToken);
            Replaced = true;
        }
        _key = new SymmetricSecurityKey(Convert.FromBase64String(key)) { KeyId = "meshcore-1" };
    }

    /// <summary>The stored key couldn't be read with this API's keys and was replaced: earlier sign-ins have ended.</summary>
    public bool Replaced { get; private set; }
}

public sealed record IssuedToken(string AccessToken, DateTimeOffset ExpiresAt);

public sealed class TokenService(JwtKeyProvider keys, IOptions<AuthOptions> options, TimeProvider time)
{
    public const string Issuer = "MeshCoreComputerClient";

    /// <summary>Tokens issued through the website (internal endpoint): valid only there, with the website password.</summary>
    public const string WebsiteAudience = "meshcore-web";

    /// <summary>Tokens issued to your own scripts (local endpoint): valid only there.</summary>
    public const string LocalAudience = "meshcore-local";

    public static string AudienceFor(ApiEndpointKind endpoint) =>
        endpoint == ApiEndpointKind.Internal ? WebsiteAudience : LocalAudience;

    /// <param name="remember">A sign-in with "keep me signed in": the token lasts <see cref="AuthOptions.RememberedTokenLifetime"/>.</param>
    public IssuedToken Issue(UserAccount user, string audience, bool remember = false)
    {
        ArgumentNullException.ThrowIfNull(user);
        var now = time.GetUtcNow();
        var expires = now + (remember ? options.Value.RememberedTokenLifetime : options.Value.TokenLifetime);
        var claims = new List<Claim>
        {
            new(MeshClaims.UserId, user.Id),
            new(MeshClaims.Username, user.Username),
            new(MeshClaims.Role, user.Role.ToString()),
            new(MeshClaims.SecurityStamp, user.SecurityStamp),
            new(MeshClaims.MustChangePassword, user.MustChangePassword ? "true" : "false"),
        };
        if (remember)
        {
            claims.Add(new Claim(MeshClaims.Remember, "true"));
        }
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(keys.SigningKey, SecurityAlgorithms.HmacSha512),
            Subject = new ClaimsIdentity(claims),
        };
        return new IssuedToken(new JsonWebTokenHandler().CreateToken(descriptor), expires);
    }

    public TokenValidationParameters ValidationParameters() => new()
    {
        ValidIssuer = Issuer,
        ValidAudiences = [WebsiteAudience, LocalAudience], // and the endpoint must match: AuthSetup
        IssuerSigningKeyResolver = (_, _, _, _) => [keys.SigningKey],
        ValidAlgorithms = [SecurityAlgorithms.HmacSha512],
        NameClaimType = MeshClaims.Username,
        RoleClaimType = MeshClaims.Role,
        ClockSkew = TimeSpan.FromSeconds(30),
    };
}
