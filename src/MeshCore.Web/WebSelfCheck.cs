using System.Runtime.InteropServices;
using MeshCore.Host.Hosting;

namespace MeshCore.Host;

/// <summary>
/// <c>MeshCore.Web --self-check</c>: checks what a published website build depends on (creating its HTTPS certificates, and
/// the compiled pages being there), prints the result and exits. The release build runs it on every platform it ships.
/// </summary>
internal static class WebSelfCheck
{
    public const string Argument = "--self-check";

    public static int Run()
    {
        Console.WriteLine($"MeshCore.Web {AppVersion.Current} on {RuntimeInformation.RuntimeIdentifier} ({RuntimeInformation.OSDescription})");
        var ok = Check("Certificates", () =>
        {
            var now = DateTimeOffset.UtcNow;
            using var authority = CertificateIssuer.CreateAuthority("CN=Self-check CA", TimeSpan.FromDays(1), now);
            using var site = CertificateIssuer.Issue(authority, "CN=self-check", ["localhost"], CertificateIssuer.ServerAuthOid, TimeSpan.FromHours(1), now);
            using var linkAuthority = CertificateIssuer.CreateAuthority("CN=Self-check link CA", TimeSpan.FromDays(1), now, CertificateKeyType.EcdsaP256);
            using var client = CertificateIssuer.Issue(linkAuthority, "CN=self-check", ["localhost"], CertificateIssuer.ClientAuthOid, TimeSpan.FromHours(1), now, CertificateKeyType.EcdsaP256);
            return site.HasPrivateKey && client.HasPrivateKey && CertificateIssuer.Covers(site, ["localhost"])
                ? "RSA site and ECDSA client certificates ok"
                : throw new InvalidOperationException("an issued certificate is incomplete");
        });
        ok &= Check("Pages", () =>
        {
            var views = typeof(WebSelfCheck).Assembly.GetTypes().Count(t => t.Namespace == "AspNetCoreGeneratedDocument" && !t.IsNested && t.Name.StartsWith("Views_", StringComparison.Ordinal));
            return views > 20 ? $"{views} compiled views" : throw new InvalidOperationException($"only {views} compiled views");
        });
        Console.WriteLine(ok ? "Self-check passed." : "Self-check FAILED.");
        return ok ? 0 : 1;
    }

    private static bool Check(string name, Func<string> check)
    {
        try
        {
            Console.WriteLine($"  {name}: {check()}");
            return true;
        }
#pragma warning disable CA1031 // report any failure, whatever it is
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Console.WriteLine($"  {name}: FAILED: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
