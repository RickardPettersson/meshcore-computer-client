using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MeshCore.Host.Hosting;
using Microsoft.AspNetCore.DataProtection;

namespace MeshCore.Host.Tests;

/// <summary>The certificate helpers shared by the website's HTTPS and (Phase 9) the internal API link.</summary>
public sealed class CertificateIssuerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mc-issuer-" + Guid.NewGuid().ToString("N"));
    private readonly IDataProtector _protector = new EphemeralDataProtectionProvider().CreateProtector("test");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void An_ecdsa_client_certificate_chains_to_its_own_authority_only()
    {
        var now = DateTimeOffset.UtcNow;
        using var ca = CertificateIssuer.CreateAuthority("CN=Test internal CA", TimeSpan.FromDays(3650), now, CertificateKeyType.EcdsaP256);
        using var client = CertificateIssuer.Issue(ca, "CN=web1", [], CertificateIssuer.ClientAuthOid, TimeSpan.FromDays(90), now, CertificateKeyType.EcdsaP256);

        Assert.True(client.HasPrivateKey);
        Assert.NotNull(client.GetECDsaPublicKey());
        var eku = Assert.Single(client.Extensions.OfType<X509EnhancedKeyUsageExtension>());
        Assert.Equal(CertificateIssuer.ClientAuthOid, Assert.Single(eku.EnhancedKeyUsages.Cast<Oid>()).Value);
        Assert.InRange(client.NotAfter.ToUniversalTime(), now.UtcDateTime.AddDays(89), now.UtcDateTime.AddDays(91));

        Assert.True(Chains(client, ca));
        using var other = CertificateIssuer.CreateAuthority("CN=Someone else's CA", TimeSpan.FromDays(10), now, CertificateKeyType.EcdsaP256);
        Assert.False(Chains(client, other));
    }

    [Fact]
    public void An_issued_certificate_never_outlives_its_authority()
    {
        var now = DateTimeOffset.UtcNow;
        using var ca = CertificateIssuer.CreateAuthority("CN=Short CA", TimeSpan.FromDays(10), now);
        using var site = CertificateIssuer.Issue(ca, "CN=site", ["localhost", "127.0.0.1"], CertificateIssuer.ServerAuthOid, TimeSpan.FromDays(730), now);

        Assert.True(site.NotAfter <= ca.NotAfter);
        Assert.True(CertificateIssuer.Covers(site, ["localhost", "127.0.0.1"]));
        Assert.False(CertificateIssuer.Covers(site, ["example.org"]));
    }

    [Fact]
    public void Saved_certificates_need_the_key_ring_to_load()
    {
        var now = DateTimeOffset.UtcNow;
        using var ca = CertificateIssuer.CreateAuthority("CN=Saved CA", TimeSpan.FromDays(30), now, CertificateKeyType.EcdsaP256);
        CertificateIssuer.SaveProtected(_dir, "ca.pfx", ca, _protector);

        using var loaded = CertificateIssuer.LoadProtected(_dir, "ca.pfx", _protector);
        Assert.NotNull(loaded);
        Assert.True(loaded.HasPrivateKey);
        Assert.Equal(ca.Thumbprint, loaded.Thumbprint);

        // Another key ring can't read the password, so the private key stays unusable.
        var stranger = new EphemeralDataProtectionProvider().CreateProtector("test");
        Assert.Null(CertificateIssuer.LoadProtected(_dir, "ca.pfx", stranger));

        CertificateIssuer.DeleteProtected(_dir, "ca.pfx");
        Assert.Null(CertificateIssuer.LoadProtected(_dir, "ca.pfx", _protector));
    }

    private static bool Chains(X509Certificate2 leaf, X509Certificate2 root)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }
}
