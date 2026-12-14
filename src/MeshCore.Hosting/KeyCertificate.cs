using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;

namespace MeshCore.Hosting;

/// <summary>
/// <c>MeshCore:KeyCertificate</c> (KUBERNETES-PLAN K-02): an optional certificate that encrypts the Data Protection keys
/// before they are stored in the database. Without it they are encrypted with DPAPI on Windows and stored as they are
/// elsewhere, readable by whoever can read the database. Either a <c>.pfx</c> (<c>Path</c>, optional <c>Password</c>) or a
/// PEM certificate and key (<c>Path</c> and <c>KeyPath</c>, as in a Kubernetes TLS Secret: <c>tls.crt</c>, <c>tls.key</c>).
/// </summary>
public static class KeyCertificate
{
    public const string SectionName = "MeshCore:KeyCertificate";
    public const string PathKey = SectionName + ":Path";
    public const string KeyPathKey = SectionName + ":KeyPath";
    public const string PasswordKey = SectionName + ":Password";

    /// <summary>The certificate, or null when none is set.</summary>
    /// <exception cref="SettingsException">It is set but can't be used; the message says why.</exception>
    public static X509Certificate2? Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var path = configuration[PathKey];
        if (string.IsNullOrWhiteSpace(path))
        {
            if (!string.IsNullOrWhiteSpace(configuration[KeyPathKey]))
            {
                throw new SettingsException($"{KeyPathKey} is set but {PathKey} isn't: give the certificate's file too.");
            }
            return null;
        }
        if (!File.Exists(path))
        {
            throw new SettingsException($"{PathKey} is {path}, but there's no such file.");
        }
        var keyPath = configuration[KeyPathKey];
        X509Certificate2 certificate;
        try
        {
            if (!string.IsNullOrWhiteSpace(keyPath))
            {
                if (!File.Exists(keyPath))
                {
                    throw new SettingsException($"{KeyPathKey} is {keyPath}, but there's no such file.");
                }
                certificate = X509Certificate2.CreateFromPemFile(path, keyPath);
            }
            else
            {
                certificate = X509CertificateLoader.LoadPkcs12FromFile(path, configuration[PasswordKey], X509KeyStorageFlags.EphemeralKeySet);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new SettingsException($"{PathKey} ({path}) couldn't be read as a certificate with its private key: {ex.Message} "
                                        + $"Give a .pfx (with {PasswordKey} if it has one), or a PEM certificate with {KeyPathKey}.", ex);
        }
        if (!certificate.HasPrivateKey || certificate.GetRSAPrivateKey() is not { } rsa)
        {
            certificate.Dispose();
            throw new SettingsException($"{PathKey} ({path}) needs an RSA certificate with its private key: the keys are encrypted "
                                        + "with it and read back with it.");
        }
        rsa.Dispose();
        return certificate;
    }
}
