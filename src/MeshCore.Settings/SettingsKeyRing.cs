using Microsoft.AspNetCore.DataProtection;

namespace MeshCore.Hosting;

/// <summary>
/// A program's Data Protection key ring outside its host: the <c>keys</c> folder in its data folder, the keys protected
/// with DPAPI on Windows. The API and website use the same keys and name in their hosts (<c>AddMeshCoreDataProtection</c>).
/// </summary>
public static class SettingsKeyRing
{
    public const string ApplicationName = "MeshCoreComputerClient";

    public static IDataProtectionProvider Create(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDirectory);
        return DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dataDirectory, "keys")), o =>
        {
            o.SetApplicationName(ApplicationName);
            if (OperatingSystem.IsWindows())
            {
                o.ProtectKeysWithDpapi();
            }
        });
    }
}
