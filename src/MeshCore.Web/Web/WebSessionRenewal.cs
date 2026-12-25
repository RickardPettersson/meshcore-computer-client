using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace MeshCore.Web;

/// <summary>
/// Keeps a sign-in going while it is used. The cookie carries an API token and ends with it (8 hours, or 30 days with
/// "keep me signed in"). Once the token is an hour old (half its lifetime, if that's shorter), the next request asks the API
/// for a fresh one of the same kind and re-issues the cookie with it. So a browser is signed out only after that long without
/// using the site, not that long after signing in, which used to sign phones out in the middle of the day.
/// </summary>
public static partial class WebSessionRenewal
{
    /// <summary>How old a token gets before the next request renews it.</summary>
    public static readonly TimeSpan RenewAfter = TimeSpan.FromHours(1);

    public static async Task RenewAsync(CookieValidatePrincipalContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var properties = context.Properties;
        var http = context.HttpContext;
        if (properties.GetTokenValue(ApiTokenHandler.TokenName) is not { } token
            || properties.IssuedUtc is not { } issued || properties.ExpiresUtc is not { } expires
            || http.WebSockets.IsWebSocketRequest) // the cookie can't be re-issued on a WebSocket's upgrade
        {
            return;
        }
        var now = (context.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();
        var lifetime = expires - issued;
        if (now - issued < (lifetime / 2 < RenewAfter ? lifetime / 2 : RenewAfter) || now >= expires)
        {
            return;
        }

        TokenResponse fresh;
        try
        {
            fresh = await http.RequestServices.GetRequiredService<MeshApiClient>().RenewTokenAsync(token, http.RequestAborted);
        }
        catch (Exception ex) when (ex is ApiException or ApiLinkException or HttpRequestException or OperationCanceledException)
        {
            // Not now (the API is away, or refused: a revoked sign-in then gets 401 from the page's own call). The cookie
            // stays as it is, and a later request tries again.
            var reason = ex.Message;
            var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(WebSessionRenewal));
            LogNotRenewed(logger, reason);
            return;
        }

        properties.StoreTokens([new AuthenticationToken { Name = ApiTokenHandler.TokenName, Value = fresh.AccessToken }]);
        properties.IssuedUtc = now;
        properties.ExpiresUtc = fresh.ExpiresAt;
        properties.AllowRefresh = true; // lets ShouldRenew re-issue the cookie; with sliding expiration off nothing else does
        properties.IsPersistent = true; // an older version issued cookies that ended with the browser
        context.ReplacePrincipal(WebSignIn.PrincipalFor(fresh.AccessToken));
        context.ShouldRenew = true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Didn't renew a sign-in this time: {Reason}")]
    private static partial void LogNotRenewed(ILogger logger, string reason);
}
