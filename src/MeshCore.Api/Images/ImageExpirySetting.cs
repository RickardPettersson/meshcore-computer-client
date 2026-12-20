using MeshCore.Data;
using Microsoft.Extensions.Options;

namespace MeshCore.Api.Images;

/// <summary>
/// How long a shared photo stays online, for the whole platform: chosen by an Admin on the website's Settings page and
/// kept in the database (<see cref="PlatformSettingNames.ImageExpiry"/>). Until an Admin chooses, it's
/// <c>Images:DefaultExpiry</c> from the settings.
/// </summary>
public sealed class ImageExpirySetting(MeshStore store, IOptions<ImageUploadOptions> options)
{
    public async Task<ImageExpiry> GetAsync(CancellationToken cancellationToken = default)
    {
        var stored = await store.GetPlatformSettingAsync(PlatformSettingNames.ImageExpiry, cancellationToken);
        if (ImageExpiries.TryParse(stored, out var expiry) || ImageExpiries.TryParse(options.Value.DefaultExpiry, out expiry))
        {
            return expiry;
        }
        return ImageExpiry.ThreeDays;
    }

    public Task SetAsync(ImageExpiry expiry, CancellationToken cancellationToken = default) =>
        store.SetPlatformSettingAsync(PlatformSettingNames.ImageExpiry, expiry.ToValue(), cancellationToken);
}
