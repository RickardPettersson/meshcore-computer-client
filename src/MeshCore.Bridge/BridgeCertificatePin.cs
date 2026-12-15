using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MeshCore.Hosting;

namespace MeshCore.Bridge;

/// <summary>
/// The bridge's check of the API's HTTPS certificate, the same as the website's (S-15). Three ways, never switched off:
/// <list type="bullet">
/// <item><see cref="BridgeOptions.ApiSettings.CertificateThumbprint"/> set (the API's own certificate at home): only the
/// certificate with that SHA-256 thumbprint is accepted, whoever signed it.</item>
/// <item>Neither set (a public certificate, e.g. a cluster's ingress with Let's Encrypt, K-06): the normal checks, the
/// system's certificate authorities and the host name, so the 90-day renewals need no change on the bridge.</item>
/// <item><see cref="BridgeOptions.ApiSettings.CertificateAuthority"/> set (a cluster with its own authority): those
/// authorities as well as the system's, with the host name still checked.</item>
/// </list>
/// TLS is set up before the bridge sends anything, so a refused certificate means the bridge password never left this
/// computer.
/// </summary>
public sealed class BridgeCertificatePin
{
    private readonly X509Certificate2Collection _roots = [];
    private readonly X509Certificate2Collection _intermediates = [];

    public BridgeCertificatePin(string? thumbprint, IEnumerable<X509Certificate2>? authorities = null)
    {
        Expected = Normalize(thumbprint);
        foreach (var certificate in authorities ?? [])
        {
            (certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData) ? _roots : _intermediates).Add(certificate);
        }
    }

    /// <summary>The check the settings ask for; throws <see cref="FormatException"/> for a bad thumbprint or authority file.</summary>
    public static BridgeCertificatePin From(BridgeOptions.ApiSettings api) =>
        new(api.CertificateThumbprint, LoadAuthorities(api.CertificateAuthority));

    /// <summary>The pinned thumbprint (64 upper-case hex digits), or null.</summary>
    public string? Expected { get; }

    /// <summary>Whether extra certificate authorities (<see cref="BridgeOptions.AuthorityKey"/>) are trusted.</summary>
    public bool HasAuthorities => _roots.Count > 0;

    /// <summary>The thumbprint of the last certificate the API showed that wasn't accepted.</summary>
    public string? LastRefused { get; private set; }

    /// <summary>What was wrong with the last refused certificate (no thumbprint set).</summary>
    public SslPolicyErrors LastErrors { get; private set; }

    public bool Validate(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null)
        {
            return false;
        }
        var actual = CertificateThumbprint.Of(certificate);
        bool ok;
        if (Expected is not null)
        {
            ok = CertificateThumbprint.Matches(Expected, actual);
        }
        else if (errors == SslPolicyErrors.None)
        {
            ok = true;
        }
        else
        {
            // Only a chain the system doesn't know can be helped by the extra authorities; a wrong name never is.
            ok = errors == SslPolicyErrors.RemoteCertificateChainErrors && HasAuthorities && ChainsToAuthority(certificate, chain);
        }
        if (!ok)
        {
            LastRefused = actual;
            LastErrors = errors;
        }
        return ok;
    }

    private bool ChainsToAuthority(X509Certificate certificate, X509Chain? presented)
    {
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(_roots);
        chain.ChainPolicy.ExtraStore.AddRange(_intermediates);
        if (presented is not null)
        {
            foreach (var element in presented.ChainElements)
            {
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // a cluster's own authority rarely publishes revocations
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); // server authentication
        return chain.Build(leaf);
    }

    /// <summary>What to tell a person after <see cref="Validate"/> refused the API's certificate.</summary>
    public string Explain(Uri api)
    {
        var has = LastRefused is null ? "" : $" The API at {api.Authority} has {LastRefused}.";
        if (Expected is not null)
        {
            return $"The API's HTTPS certificate doesn't match {BridgeOptions.ThumbprintKey} ({Expected}), so nothing was sent.{has} "
                   + "Check it with MeshCore.Api bridge-password --thumbprint on the API's computer. If it's the same, give it to the bridge "
                   + "(MeshCore.Bridge api-password --thumbprint <it>); if not, something else answers at that address.";
        }
        var why = LastErrors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)
            ? $"it's for another name than {api.Host}"
            : HasAuthorities
                ? $"it isn't signed by an authority this computer trusts or one in {BridgeOptions.AuthorityKey}"
                : "it isn't signed by an authority this computer trusts";
        return $"The API's HTTPS certificate isn't trusted ({why}), and {BridgeOptions.ThumbprintKey} isn't set, so nothing was sent.{has} "
               + "Behind a public certificate (a cluster's ingress): check that Bridge:ApiUrl uses the name the certificate is for. "
               + "The API's own certificate (check with MeshCore.Api bridge-password --thumbprint on its computer): "
               + "give it to the bridge with MeshCore.Bridge api-password --thumbprint <it>.";
    }

    public static string? Normalize(string? thumbprint) =>
        CertificateThumbprint.Normalize(thumbprint, BridgeOptions.ThumbprintKey, "MeshCore.Api bridge-password --thumbprint");

    /// <summary>The certificates in a PEM file (<see cref="BridgeOptions.AuthorityKey"/>), or none when it isn't set.</summary>
    public static X509Certificate2Collection LoadAuthorities(string? path)
    {
        var certificates = new X509Certificate2Collection();
        if (string.IsNullOrWhiteSpace(path))
        {
            return certificates;
        }
        var file = Path.GetFullPath(path.Trim(), AppContext.BaseDirectory);
        try
        {
            certificates.ImportFromPemFile(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new FormatException($"{BridgeOptions.AuthorityKey}: can't read certificates from {file} ({ex.Message}).", ex);
        }
        if (certificates.Count == 0)
        {
            throw new FormatException($"{BridgeOptions.AuthorityKey}: {file} has no PEM certificates (-----BEGIN CERTIFICATE-----).");
        }
        return certificates;
    }

    /// <summary>Whether a failed connection failed because a certificate was refused.</summary>
    public static bool IsCertificateFailure(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException)
            {
                return true;
            }
        }
        return false;
    }
}
