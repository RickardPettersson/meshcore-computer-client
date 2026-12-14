using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MeshCore.Hosting;

namespace MeshCore.Api.Hosting;

/// <summary>
/// Which addresses the API's two endpoints may listen on (S-15). The local endpoint (scripts, bearer tokens) only ever
/// listens on this computer. The internal endpoint (the website, with the website password) may listen on the network
/// only over HTTPS, because Basic auth over plain HTTP would send the password readably.
/// </summary>
public static class EndpointBinding
{
    public const string LocalUrlKey = "Kestrel:Endpoints:Local:Url";
    public const string InternalUrlKey = "Kestrel:Endpoints:Internal:Url";

    /// <summary>The radio bridge's endpoint (Phase 11). Listened on only when set.</summary>
    public const string BridgeUrlKey = "Kestrel:Endpoints:Bridge:Url";

    /// <summary>With <c>MeshCore:Connection = bridge</c> and no bridge endpoint set: the bridge on this computer.</summary>
    public const string DefaultBridgeUrl = "http://127.0.0.1:5083";

    /// <summary><c>Api:LocalEndpoint:Enabled</c> (default true): false leaves the scripts' port out altogether.</summary>
    public const string LocalEnabledKey = "Api:LocalEndpoint:Enabled";

    public static bool LocalEnabled(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return !bool.TryParse(configuration[LocalEnabledKey], out var enabled) || enabled;
    }

    /// <summary>True when the bridge endpoint is set to HTTPS.</summary>
    public static bool BridgeIsHttps(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[BridgeUrlKey] is { } url && url.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the bridge endpoint is set at all.</summary>
    public static bool BridgeEnabled(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return !string.IsNullOrWhiteSpace(configuration[BridgeUrlKey]);
    }

    /// <summary>True when the internal endpoint is set to HTTPS.</summary>
    public static bool InternalIsHttps(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[InternalUrlKey] is { } url && url.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Why the API mustn't start with these endpoints, or null when they're fine. In container mode the website's and the
    /// bridge's endpoints may use plain HTTP on the pod's network: the ingress has the certificate, and a NetworkPolicy
    /// lets only the website and the ingress connect (KUBERNETES-PLAN §8).
    /// </summary>
    public static string? Problem(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var localEnabled = LocalEnabled(configuration);
        var container = ContainerMode.IsOn(configuration);
        foreach (var endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            var url = endpoint["Url"];
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }
            var isInternal = endpoint.Key.Equals("Internal", StringComparison.OrdinalIgnoreCase);
            var isBridge = endpoint.Key.Equals("Bridge", StringComparison.OrdinalIgnoreCase);
            if (!isInternal && endpoint.Key.Equals("Local", StringComparison.OrdinalIgnoreCase) && !localEnabled)
            {
                continue;
            }
            if (!TryParse(url, out var scheme, out var host))
            {
                return $"Kestrel:Endpoints:{endpoint.Key}:Url isn't an address the API understands: {url}";
            }
            if (isBridge)
            {
                if (scheme == "http" && !IsLoopback(host) && !container)
                {
                    return $"{BridgeUrlKey} is {url}: that listens on the network over plain HTTP, which would send the "
                           + "bridge password readably. Use https:// there (the API makes its own certificate for it), or "
                           + "listen on 127.0.0.1 when the bridge runs on this computer.";
                }
            }
            else if (isInternal)
            {
                if (scheme == "http" && !IsLoopback(host) && !container)
                {
                    return $"{InternalUrlKey} is {url}: that listens on the network over plain HTTP, which would send the "
                           + "website password readably. Use https:// there (the API makes its own certificate for it), or "
                           + "listen on 127.0.0.1 when the website runs on this computer. See docs/WEBSITE-PASSWORD.md.";
                }
            }
            else if (!IsLoopback(host))
            {
                // Every endpoint but Internal counts as the local one (bearer tokens only), so the same rule holds.
                return $"Kestrel:Endpoints:{endpoint.Key}:Url is {url}: the API's endpoint for scripts only listens on this "
                       + $"computer (127.0.0.1, ::1 or localhost). To reach the API from elsewhere, go through the website. "
                       + $"To turn this endpoint off, set {LocalEnabledKey} to false.";
            }
        }
        return null;
    }

    /// <summary>Scheme and host of a Kestrel URL such as <c>http://127.0.0.1:5082</c>, <c>https://*:5082</c> or <c>http://[::1]:5081</c>.</summary>
    internal static bool TryParse(string url, out string scheme, out string host)
    {
        scheme = host = "";
        var text = url.Trim();
        var marker = text.IndexOf("://", StringComparison.Ordinal);
        if (marker <= 0)
        {
            return false;
        }
        scheme = text[..marker].ToLowerInvariant();
        if (scheme is not ("http" or "https"))
        {
            return false;
        }
        var rest = text[(marker + 3)..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var authority = slash >= 0 ? rest[..slash] : rest;
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                return false;
            }
            host = authority[1..close];
        }
        else
        {
            var colon = authority.LastIndexOf(':');
            host = colon >= 0 ? authority[..colon] : authority;
        }
        return host.Length > 0;
    }

    /// <summary>Only this computer: <c>localhost</c> or a loopback address. Wildcards (<c>*</c>, <c>+</c>, <c>0.0.0.0</c>, <c>::</c>) are not.</summary>
    internal static bool IsLoopback(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
}

/// <summary>
/// The internal endpoint's own HTTPS certificate (S-15), made by the API and kept in <c>data/internal-https</c>, encrypted
/// with the API's key ring. It is separate from the website's LAN certificate that phones trust: the website doesn't
/// trust it through any authority but pins its SHA-256 thumbprint (<c>Web:Api:CertificateThumbprint</c>). It lasts ten
/// years, so the pin rarely changes; a new one is made only when it's missing, nearly expired, or the names changed.
/// </summary>
public static class InternalCertificate
{
    public const string HostNamesKey = "Api:Internal:HostNames";
    private const string Folder = "internal-https";
    private const string File = "internal.pfx";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(3650);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    /// <summary>The certificate and whether it was just made (so its thumbprint is new).</summary>
    public static (X509Certificate2 Certificate, bool Created) LoadOrCreate(string dataDirectory, IConfiguration configuration, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var directory = Path.Combine(dataDirectory, Folder);
        var protector = HostingSetup.KeyRing(dataDirectory).CreateProtector("MeshCore.Api.InternalCertificate.v1");
        var names = Names(configuration);
        var existing = CertificateIssuer.LoadProtected(directory, File, protector);
        if (existing is not null && existing.NotAfter.ToUniversalTime() - now.UtcDateTime > RenewBefore && CertificateIssuer.Covers(existing, names))
        {
            return (existing, false);
        }
        existing?.Dispose();

        // A throwaway authority signs it: the website pins this certificate itself, never the authority.
        using var authority = CertificateIssuer.CreateAuthority($"CN=MeshCore API internal ({Environment.MachineName})", Lifetime + TimeSpan.FromDays(1), now,
            CertificateKeyType.EcdsaP256);
        using var issued = CertificateIssuer.Issue(authority, $"CN=MeshCore API ({Environment.MachineName}), O=MeshCore Computer Client", names,
            CertificateIssuer.ServerAuthOid, Lifetime, now, CertificateKeyType.EcdsaP256);
        CertificateIssuer.SaveProtected(directory, File, issued, protector);
        // Loaded back from the file: Windows' TLS stack can't use a key that only exists in memory.
        var saved = CertificateIssuer.LoadProtected(directory, File, protector)
                    ?? throw new InvalidOperationException("The new certificate for the internal endpoint couldn't be read back.");
        return (saved, true);
    }

    /// <summary>The SHA-256 thumbprint the website pins: 64 hex digits.</summary>
    public static string Thumbprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
    }

    /// <summary>localhost, the loopback addresses, this computer's name, the internal endpoint's own host and <c>Api:Internal:HostNames</c>.</summary>
    internal static IReadOnlyList<string> Names(IConfiguration configuration)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "::1", Environment.MachineName };
        foreach (var key in new[] { EndpointBinding.InternalUrlKey, EndpointBinding.BridgeUrlKey })
        {
            if (configuration[key] is { } url && EndpointBinding.TryParse(url, out _, out var host)
                && host is not ("*" or "+" or "0.0.0.0" or "::"))
            {
                names.Add(host);
            }
        }
        var section = configuration.GetSection(HostNamesKey);
        var listed = section.GetChildren().Select(c => c.Value).Append(section.Value);
        foreach (var item in listed.Where(v => !string.IsNullOrWhiteSpace(v)))
        {
            foreach (var name in item!.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                names.Add(name);
            }
        }
        return [.. names];
    }
}
