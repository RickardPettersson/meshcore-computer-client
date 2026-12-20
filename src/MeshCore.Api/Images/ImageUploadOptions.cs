namespace MeshCore.Api.Images;

/// <summary>
/// Image upload (<c>Images</c> in appsettings.json). Photos are shrunk, stripped of EXIF (including GPS) and uploaded
/// to catbox.moe (kept) or litterbox.catbox.moe (expires), which return a short, unlisted link to send in a chat.
/// </summary>
public sealed class ImageUploadOptions
{
    public const string SectionName = "Images";

    /// <summary>Largest request the upload endpoints accept (the original photo, before shrinking).</summary>
    public const long MaxRequestBytes = ImageLimits.MaxRequestBytes;

    /// <summary>Turn image upload off entirely (the button disappears and the API answers 403).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long shared photos stay online until an Admin chooses on the Settings page: <c>1h</c>, <c>12h</c>, <c>24h</c>, <c>72h</c> (Litterbox) or <c>keep</c> (Catbox).</summary>
    public string DefaultExpiry { get; set; } = "72h";

    /// <summary>Longest side after shrinking, in pixels.</summary>
    public int MaxDimension { get; set; } = 1600;

    /// <summary>JPEG quality of the uploaded image, 1–100.</summary>
    public int JpegQuality { get; set; } = 82;

    /// <summary>Largest original photo accepted, in bytes (at most <see cref="MaxRequestBytes"/>).</summary>
    public long MaxUploadBytes { get; set; } = 20L * 1024 * 1024;

    /// <summary>Upload endpoint for kept images.</summary>
    public Uri CatboxUrl { get; set; } = new("https://catbox.moe/user/api.php");

    /// <summary>Upload endpoint for expiring images.</summary>
    public Uri LitterboxUrl { get; set; } = new("https://litterbox.catbox.moe/resources/internals/api.php");

    /// <summary>How long one upload may take.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);
}
