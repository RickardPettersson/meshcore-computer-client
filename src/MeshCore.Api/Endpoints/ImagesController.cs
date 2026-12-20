using MeshCore.Api.Auth;
using MeshCore.Api.Images;
using MeshCore.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace MeshCore.Api.Endpoints;

/// <summary>
/// Share a photo in a chat: it's shrunk, stripped of EXIF (including GPS location) and uploaded to an image host,
/// and you get a short link back to put in a message. Nothing is stored here.
/// </summary>
[ApiController]
[Route("api/v1/images")]
[Tags("Images")]
public sealed partial class ImagesController(ImageHostClient host, IOptions<ImageUploadOptions> options, ImageExpirySetting expirySetting,
    TimeProvider time, ILoggerFactory loggers) : ControllerBase
{
    private readonly ILogger _audit = loggers.CreateLogger(AuditFile.Category);

    /// <summary>Whether photos can be shared, and how long they stay online (<c>DefaultExpiry</c>, the platform's setting).</summary>
    [HttpGet("settings")]
    public async Task<ImageSettingsResponse> Settings(CancellationToken ct) => SettingsOf(await expirySetting.GetAsync(ct));

    /// <summary>
    /// How long shared photos stay online, for everyone (Admin only): <c>1h</c>, <c>12h</c>, <c>24h</c> or <c>72h</c>
    /// (litterbox.catbox.moe) or <c>keep</c> (catbox.moe). Photos already shared keep the time they were shared with.
    /// </summary>
    [HttpPut("settings"), Authorize(AuthPolicies.Admin)]
    public async Task<ImageSettingsResponse> SetSettings(SetImageSettingsRequest request, CancellationToken ct)
    {
        if (!ImageExpiries.TryParse(request.DefaultExpiry, out var expiry))
        {
            throw new ArgumentException("defaultExpiry must be 1h, 12h, 24h, 72h or keep.");
        }
        await expirySetting.SetAsync(expiry, ct);
        var username = User.Identity?.Name ?? "?";
        var value = expiry.ToValue();
        LogExpiryChanged(_audit, username, value);
        return SettingsOf(expiry);
    }

    private ImageSettingsResponse SettingsOf(ImageExpiry expiry) =>
        new(options.Value.Enabled, expiry.ToValue(), [.. ImageExpiries.All.Select(e => e.Value)], options.Value.MaxUploadBytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "'{Username}' set how long shared photos stay online to {Expiry}")]
    private static partial void LogExpiryChanged(ILogger logger, string username, string expiry);

    /// <summary>
    /// Uploads an image (multipart field <c>file</c>). It stays online as long as the platform's setting says
    /// (<c>GET settings</c>); <c>expires</c> overrides it for this photo: <c>1h</c>, <c>12h</c>, <c>24h</c> or <c>72h</c>
    /// (litterbox.catbox.moe, deleted afterwards) or <c>keep</c> (catbox.moe, kept until unviewed for 2 years).
    /// Anyone with the link can open it, but uploads aren't listed or searchable.
    /// </summary>
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ImageUploadOptions.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = ImageUploadOptions.MaxRequestBytes)]
    [EnableRateLimiting(ImageSetup.RateLimit)]
    [ProducesResponseType<ImageUploadResponse>(StatusCodes.Status201Created)]
    public async Task<IActionResult> Upload(IFormFile file, [FromForm] string? expires, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.Enabled)
        {
            return Problem(statusCode: StatusCodes.Status403Forbidden, title: "Image upload is turned off",
                detail: "An admin turned it off (Images:Enabled in appsettings.json).");
        }
        if (file.Length == 0)
        {
            throw new ArgumentException("The file is empty.");
        }
        if (file.Length > o.MaxUploadBytes)
        {
            throw new ArgumentException($"That file is {file.Length / 1024 / 1024.0:0.#} MB; the limit is {o.MaxUploadBytes / 1024 / 1024} MB.");
        }
        ImageExpiry expiry;
        if (string.IsNullOrWhiteSpace(expires))
        {
            expiry = await expirySetting.GetAsync(ct);
        }
        else if (!ImageExpiries.TryParse(expires, out expiry))
        {
            throw new ArgumentException("expires must be 1h, 12h, 24h, 72h or keep.");
        }

        await using var stream = file.OpenReadStream();
        var image = await ImageProcessor.ProcessAsync(stream, o.MaxDimension, o.JpegQuality, ct);
        var url = await host.UploadAsync(image.Jpeg, expiry, ct);
        var expiresAt = expiry.Lifetime() is { } l ? time.GetUtcNow() + l : (DateTimeOffset?)null;
        return StatusCode(StatusCodes.Status201Created,
            new ImageUploadResponse(url.ToString(), expiry.ToValue(), expiresAt, image.Jpeg.Length, image.Width, image.Height));
    }
}
