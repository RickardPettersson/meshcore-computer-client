using System.Net;

namespace MeshCore.Api.Auth;

/// <summary>
/// Who an API request really comes from, for sign-in rate limits and the log.
/// The website calls the API for every browser, so it passes each browser's address in
/// <see cref="MeshHeaders.ClientIp"/>. The API believes that header only from the website: for now, a caller on this
/// computer (loopback). Phase 9 task S-12 narrows it to requests with the website password. From anywhere else the header is
/// ignored, so a caller can't choose its own address to dodge the limit.
/// </summary>
public static class ClientAddress
{
    public static IPAddress? Of(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var direct = Normalize(http.Connection.RemoteIpAddress);
        if (direct is not null && IPAddress.IsLoopback(direct)
            && http.Request.Headers.TryGetValue(MeshHeaders.ClientIp, out var values) && values.Count == 1
            && IPAddress.TryParse(values[0], out var forwarded))
        {
            return Normalize(forwarded);
        }
        return direct;
    }

    /// <summary>"::ffff:192.0.2.1" and "192.0.2.1" are the same client.</summary>
    public static IPAddress? Normalize(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
}
