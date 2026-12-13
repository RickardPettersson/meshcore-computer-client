using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using MeshCore.Hosting;

namespace MeshCore.Bridge;

/// <summary>
/// The bridge's check of the API's HTTPS certificate, the same as the website's (S-15). With
/// <see cref="BridgeOptions.ApiSettings.CertificateThumbprint"/> set, only the certificate with that SHA-256 thumbprint is
/// accepted, whoever signed it; without it, the normal checks apply. Checking is never switched off. TLS is set up before
/// the bridge sends anything, so a refused certificate means the bridge password never left this computer.
/// </summary>
public sealed class BridgeCertificatePin(string? thumbprint)
{
    /// <summary>The pinned thumbprint (64 upper-case hex digits), or null.</summary>
    public string? Expected { get; } = Normalize(thumbprint);

    /// <summary>The thumbprint of the last certificate the API showed that wasn't accepted.</summary>
    public string? LastRefused { get; private set; }

    public bool Validate(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null)
        {
            return false;
        }
        var actual = CertificateThumbprint.Of(certificate);
        var ok = Expected is null ? errors == SslPolicyErrors.None : CertificateThumbprint.Matches(Expected, actual);
        if (!ok)
        {
            LastRefused = actual;
        }
        return ok;
    }

    /// <summary>What to tell a person after <see cref="Validate"/> refused the API's certificate.</summary>
    public string Explain(Uri api)
    {
        var has = LastRefused is null ? "" : $" The API at {api.Authority} has {LastRefused}.";
        return Expected is null
            ? $"The API's HTTPS certificate isn't trusted, and {BridgeOptions.ThumbprintKey} isn't set, so nothing was sent.{has} "
              + "If that's the API's own certificate (check with MeshCore.Api bridge-password --thumbprint on its computer), "
              + "give it to the bridge: MeshCore.Bridge api-password --thumbprint <it>."
            : $"The API's HTTPS certificate doesn't match {BridgeOptions.ThumbprintKey} ({Expected}), so nothing was sent.{has} "
              + "Check it with MeshCore.Api bridge-password --thumbprint on the API's computer. If it's the same, give it to the bridge "
              + "(MeshCore.Bridge api-password --thumbprint <it>); if not, something else answers at that address.";
    }

    public static string? Normalize(string? thumbprint) =>
        CertificateThumbprint.Normalize(thumbprint, BridgeOptions.ThumbprintKey, "MeshCore.Api bridge-password --thumbprint");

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
