using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace MeshCore.Host.Hosting;

/// <summary>Key type for a new certificate.</summary>
public enum CertificateKeyType
{
    /// <summary>RSA: 3072 bits for an authority, 2048 bits for others. What phones and older clients accept everywhere.</summary>
    Rsa,

    /// <summary>ECDSA on P-256: small and fast. For links between our own apps.</summary>
    EcdsaP256,
}

/// <summary>
/// Makes small private certificate authorities and the certificates they sign, and keeps them on disk.
/// Used for the website's HTTPS certificate (phones) and, from Phase 9, for the link between the API and the website.
/// </summary>
public static class CertificateIssuer
{
    /// <summary>Extended key usage: TLS server.</summary>
    public const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    /// <summary>Extended key usage: TLS client.</summary>
    public const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    /// <summary>A self-signed authority that can sign end certificates only (path length 0).</summary>
    public static X509Certificate2 CreateAuthority(string subject, TimeSpan lifetime, DateTimeOffset now, CertificateKeyType keyType = CertificateKeyType.Rsa)
    {
        var request = keyType == CertificateKeyType.Rsa
            ? NewRequest(subject, RSA.Create(3072), out var key)
            : NewRequest(subject, ECDsa.Create(ECCurve.NamedCurves.nistP256), out key);
        using (key)
        {
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            return request.CreateSelfSigned(now.AddDays(-1), now + lifetime);
        }
    }

    /// <summary>
    /// An end certificate signed by <paramref name="authority"/>, with its private key. <paramref name="names"/> become the
    /// subject alternative names (IP addresses or DNS names); <paramref name="extendedKeyUsage"/> is e.g.
    /// <see cref="ServerAuthOid"/>. It never outlives the authority.
    /// </summary>
    public static X509Certificate2 Issue(X509Certificate2 authority, string subject, IReadOnlyCollection<string> names, string extendedKeyUsage,
        TimeSpan lifetime, DateTimeOffset now, CertificateKeyType keyType = CertificateKeyType.Rsa)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(names);
        var request = keyType == CertificateKeyType.Rsa
            ? NewRequest(subject, RSA.Create(2048), out var key)
            : NewRequest(subject, ECDsa.Create(ECCurve.NamedCurves.nistP256), out key);
        using (key)
        {
            if (names.Count > 0)
            {
                var san = new SubjectAlternativeNameBuilder();
                foreach (var name in names)
                {
                    if (IPAddress.TryParse(name, out var ip))
                    {
                        san.AddIpAddress(ip);
                    }
                    else
                    {
                        san.AddDnsName(name);
                    }
                }
                request.CertificateExtensions.Add(san.Build());
            }
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            var usage = key is RSA ? X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment : X509KeyUsageFlags.DigitalSignature;
            request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(extendedKeyUsage)], false));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));

            var notAfter = now + lifetime < authority.NotAfter ? now + lifetime : new DateTimeOffset(authority.NotAfter);
            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7F; // positive
            using var signed = request.Create(authority, now.AddDays(-1), notAfter, serial);
            return key is RSA rsa ? signed.CopyWithPrivateKey(rsa) : signed.CopyWithPrivateKey((ECDsa)key);
        }
    }

    /// <summary>True when the certificate's subject alternative names include every one of <paramref name="names"/>.</summary>
    public static bool Covers(X509Certificate2 cert, IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(cert);
        var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (san is null)
        {
            return false;
        }
        var have = san.EnumerateDnsNames().Concat(san.EnumerateIPAddresses().Select(ip => ip.ToString())).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.All(have.Contains);
    }

    /// <summary>
    /// Reads <c>file</c> (.pfx) whose random password is kept beside it in <c>file.key</c>, encrypted with
    /// <paramref name="protector"/>. Null when missing or unreadable (e.g. the Data Protection keys were lost).
    /// </summary>
    public static X509Certificate2? LoadProtected(string directory, string file, IDataProtector protector)
    {
        ArgumentNullException.ThrowIfNull(protector);
        var pfx = Path.Combine(directory, file);
        var pass = pfx + ".key";
        if (!File.Exists(pfx) || !File.Exists(pass))
        {
            return null;
        }
        try
        {
            return X509CertificateLoader.LoadPkcs12FromFile(pfx, protector.Unprotect(File.ReadAllText(pass)), X509KeyStorageFlags.Exportable);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves a certificate with its private key as <c>file</c> (.pfx) under a new random password, kept in <c>file.key</c>
    /// encrypted with <paramref name="protector"/>. Load it back with <see cref="LoadProtected"/> before use: Windows' TLS
    /// stack can't use a freshly created in-memory key.
    /// </summary>
    public static void SaveProtected(string directory, string file, X509Certificate2 cert, IDataProtector protector)
    {
        ArgumentNullException.ThrowIfNull(cert);
        ArgumentNullException.ThrowIfNull(protector);
        Directory.CreateDirectory(directory);
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var pfx = Path.Combine(directory, file);
        File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pkcs12, password));
        File.WriteAllText(pfx + ".key", protector.Protect(password));
    }

    /// <summary>Deletes a file saved with <see cref="SaveProtected"/>, with its password file.</summary>
    public static void DeleteProtected(string directory, string file)
    {
        var pfx = Path.Combine(directory, file);
        File.Delete(pfx);
        File.Delete(pfx + ".key");
    }

    private static CertificateRequest NewRequest(string subject, AsymmetricAlgorithm created, out AsymmetricAlgorithm key)
    {
        key = created;
        return created switch
        {
            RSA rsa => new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            ECDsa ec => new CertificateRequest(subject, ec, HashAlgorithmName.SHA256),
            _ => throw new ArgumentOutOfRangeException(nameof(created)),
        };
    }
}
