using Microsoft.AspNetCore.Builder;

namespace MeshCore.Hosting;

/// <summary>The web programs' side of <see cref="EncryptedSettings"/> (in MeshCore.Settings, shared with the radio bridge).</summary>
public static class EncryptedSettingsLogging
{
    /// <summary>Logs what <see cref="EncryptedSettings.UseEncryptedSettings"/> did (never a value).</summary>
    public static void LogEncryptedSettings(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        EncryptedSettings.LogEncryptedSettings(app.Services);
    }
}
