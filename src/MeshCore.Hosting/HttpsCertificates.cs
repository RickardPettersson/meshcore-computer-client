using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace MeshCore.Hosting;

/// <summary>The <c>Web:Https</c> configuration section.</summary>
public sealed class HttpsOptions
{
    public const string SectionName = "Web:Https";

    /// <summary>Serve the website over HTTPS too. Phones need it for secure cookies, offline support and app install.</summary>
    public bool Enabled { get; set; } = true;

    public int Port { get; set; } = 5443;

    /// <summary>Send website visitors on plain HTTP to HTTPS (the certificate help page stays reachable over HTTP).</summary>
    public bool RedirectHttp { get; set; } = true;

    /// <summary>Use your own certificate (.pfx) instead of the generated one.</summary>
    public string? CertificatePath { get; set; }

    public string? CertificatePassword { get; set; }
}

/// <summary>
/// The website's HTTPS certificates. Unless you configure your own, the app makes a small local certificate
/// authority (10 years) and a site certificate signed by it (2 years) covering localhost, this computer's name and its
/// LAN addresses. Phones install the authority certificate once; when the addresses change only the site certificate
/// is reissued, so phones keep trusting the site. Private keys are saved as .pfx files whose passwords are encrypted
/// with Data Protection (DPAPI on Windows).
/// </summary>
public sealed class HttpsCertificates
{
    private const string CaFile = "meshcore-ca.pfx";

    /// <summary>
    /// An authority handed over by <c>MeshCore.Api import-1x</c> (S-21): the 1.x authority, as a .pfx without a password,
    /// in the website's data folder. The next start takes it over (saved like its own, protected with this program's
    /// keys) and deletes this file, so phones that trust the 1.x authority keep trusting the site.
    /// </summary>
    public const string ImportFile = "meshcore-ca.import.pfx";

    /// <summary>The Data Protection purpose of the .pfx passwords (the same since 1.x).</summary>
    public const string PasswordPurpose = "MeshCore.Https.CertificatePassword.v1";
    private const string SiteFile = "meshcore-site.pfx";
    private static readonly TimeSpan CaLifetime = TimeSpan.FromDays(3650);
    private static readonly TimeSpan SiteLifetime = TimeSpan.FromDays(730);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    private HttpsCertificates(X509Certificate2 site, X509Certificate2? authority, bool created, bool imported = false)
    {
        SiteCertificate = site;
        Authority = authority;
        Created = created;
        ImportedAuthority = imported;
    }

    /// <summary>True if this start took over an authority from <see cref="ImportFile"/> (an upgrade from 1.x).</summary>
    public bool ImportedAuthority { get; }

    /// <summary>The certificate Kestrel serves.</summary>
    public X509Certificate2 SiteCertificate { get; }

    /// <summary>The local authority (public part is offered for download); null when using your own certificate.</summary>
    public X509Certificate2? Authority { get; }

    /// <summary>True if this start created or reissued the site certificate.</summary>
    public bool Created { get; }

    /// <summary>The authority certificate in DER form, for installing on phones.</summary>
    public byte[]? AuthorityDer => Authority?.Export(X509ContentType.Cert);

    public static HttpsCertificates Load(HttpsOptions options, string directory, IDataProtectionProvider dataProtection, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.CertificatePath is { Length: > 0 } path)
        {
            return new HttpsCertificates(X509CertificateLoader.LoadPkcs12FromFile(path, options.CertificatePassword), null, false);
        }

        Directory.CreateDirectory(directory);
        var protector = dataProtection.CreateProtector(PasswordPurpose);
        var now = time.GetUtcNow();
        var names = HostNames();
        var imported = TakeOverImport(directory, protector);

        var ca = CertificateIssuer.LoadProtected(directory, CaFile, protector);
        if (ca is null || ca.NotAfter.ToUniversalTime() - now.UtcDateTime < RenewBefore)
        {
            var subject = $"CN=MeshCore Computer Client local CA ({Environment.MachineName}), O=MeshCore Computer Client";
            CertificateIssuer.SaveProtected(directory, CaFile, CertificateIssuer.CreateAuthority(subject, CaLifetime, now), protector);
            ca = CertificateIssuer.LoadProtected(directory, CaFile, protector) ?? throw new InvalidOperationException("The new certificate authority couldn't be read back.");
            CertificateIssuer.DeleteProtected(directory, SiteFile); // a new authority means a new site certificate
        }

        var site = CertificateIssuer.LoadProtected(directory, SiteFile, protector);
        var created = false;
        if (site is null || site.NotAfter.ToUniversalTime() - now.UtcDateTime < RenewBefore || !Covers(site, names) || site.Issuer != ca.Subject)
        {
            var issued = CertificateIssuer.Issue(ca, $"CN={Environment.MachineName}, O=MeshCore Computer Client", names,
                CertificateIssuer.ServerAuthOid, SiteLifetime, now);
            CertificateIssuer.SaveProtected(directory, SiteFile, issued, protector);
            // Load it back from the file: a freshly created certificate's key only exists in memory, and Windows'
            // TLS stack (SChannel, used by Kestrel) can't use in-memory keys. The handshake would just fail.
            site = CertificateIssuer.LoadProtected(directory, SiteFile, protector)
                   ?? throw new InvalidOperationException("The new HTTPS certificate couldn't be read back.");
            created = true;
        }
        return new HttpsCertificates(site, ca, created, imported);
    }

    /// <summary>Saves an authority from <see cref="ImportFile"/> as this program's own, then deletes the file.</summary>
    private static bool TakeOverImport(string directory, IDataProtector protector)
    {
        var path = Path.Combine(directory, ImportFile);
        if (!File.Exists(path))
        {
            return false;
        }
        using (var authority = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.Exportable))
        {
            if (!authority.HasPrivateKey)
            {
                throw new InvalidOperationException($"{path} has no private key, so it can't sign the site certificate. Delete it, or import again.");
            }
            CertificateIssuer.SaveProtected(directory, CaFile, authority, protector);
        }
        CertificateIssuer.DeleteProtected(directory, SiteFile); // a site certificate from that authority comes next
        File.Delete(path);
        return true;
    }

    /// <summary>Names and addresses the site certificate must cover.</summary>
    public static IReadOnlyList<string> HostNames()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "::1", Environment.MachineName, $"{Environment.MachineName}.local" };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            {
                foreach (var address in nic.GetIPProperties().UnicastAddresses.Select(a => a.Address))
                {
                    if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                    {
                        names.Add(address.ToString());
                    }
                }
            }
        }
        catch (NetworkInformationException)
        {
            // No interface list available: localhost and the machine name still work.
        }
        return [.. names];
    }

    internal static bool Covers(X509Certificate2 cert, IEnumerable<string> names) => CertificateIssuer.Covers(cert, names);
}
