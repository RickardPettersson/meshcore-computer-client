using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MeshCore.Hosting;

/// <summary>
/// SHA-256 certificate thumbprints, for pinning a program's own HTTPS certificate: the website pins the API's, and so does
/// the radio bridge. Written as 64 upper-case hex digits.
/// </summary>
public static class CertificateThumbprint
{
    /// <summary>The thumbprint of <paramref name="certificate"/>.</summary>
    public static string Of(X509Certificate certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
    }

    /// <summary>Whether two normalized thumbprints are the same, in constant time.</summary>
    public static bool Matches(string expected, string actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(expected));
    }

    /// <summary>
    /// 64 hex digits, upper case, without the colons or spaces it's often written with; null for empty input. Throws
    /// <see cref="FormatException"/> naming <paramref name="settingKey"/> and how to get the right value.
    /// </summary>
    public static string? Normalize(string? thumbprint, string settingKey, string howToGet)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return null;
        }
        var hex = new string([.. thumbprint.Where(c => c is not (':' or ' ' or '-'))]).ToUpperInvariant();
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex
            : throw new FormatException($"{settingKey} isn't a SHA-256 thumbprint (64 hex digits): get it with {howToGet}");
    }
}
