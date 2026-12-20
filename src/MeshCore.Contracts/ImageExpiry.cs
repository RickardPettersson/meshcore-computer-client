// Shared between MeshCore.Api and MeshCore.Web (Phase 9, tasks S-01 and S-03): plain values, no I/O.

namespace MeshCore.Contracts;

/// <summary>How long an uploaded image stays online.</summary>
public enum ImageExpiry
{
    OneHour,
    TwelveHours,
    OneDay,
    ThreeDays,
    /// <summary>Catbox: kept until it hasn't been viewed for 2 years.</summary>
    Keep,
}

public static class ImageExpiries
{
    /// <summary>Wire values, in picker order.</summary>
    public static readonly IReadOnlyList<(string Value, ImageExpiry Expiry, string Label)> All =
    [
        ("1h", ImageExpiry.OneHour, "1 hour"),
        ("12h", ImageExpiry.TwelveHours, "12 hours"),
        ("24h", ImageExpiry.OneDay, "1 day"),
        ("72h", ImageExpiry.ThreeDays, "3 days"),
        ("keep", ImageExpiry.Keep, "Keep (Catbox)"),
    ];

    public static bool TryParse(string? value, out ImageExpiry expiry)
    {
        foreach (var e in All)
        {
            if (string.Equals(e.Value, value?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                expiry = e.Expiry;
                return true;
            }
        }
        expiry = default;
        return false;
    }

    public static string ToValue(this ImageExpiry expiry) => All.First(e => e.Expiry == expiry).Value;

    /// <summary>"online for 3 days", or "kept on Catbox", for a wire value (unknown values as they are).</summary>
    public static string Describe(string? value) =>
        !TryParse(value, out var expiry) ? value ?? ""
        : expiry == ImageExpiry.Keep ? "kept on Catbox"
        : "online for " + All.First(e => e.Expiry == expiry).Label;

    /// <summary>Litterbox's <c>time</c> value, or null for a kept Catbox upload.</summary>
    public static TimeSpan? Lifetime(this ImageExpiry expiry) => expiry switch
    {
        ImageExpiry.OneHour => TimeSpan.FromHours(1),
        ImageExpiry.TwelveHours => TimeSpan.FromHours(12),
        ImageExpiry.OneDay => TimeSpan.FromHours(24),
        ImageExpiry.ThreeDays => TimeSpan.FromHours(72),
        _ => null,
    };
}

/// <summary>Upload limits that the API and the website must agree on.</summary>
public static class ImageLimits
{
    /// <summary>Largest request the upload endpoints accept (the original photo, before shrinking).</summary>
    public const long MaxRequestBytes = 25L * 1024 * 1024;
}
