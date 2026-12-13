using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;

namespace MeshCore.Hosting;

/// <summary>
/// Whether a program has a usable password setting (the website password, the bridge password), for <c>--status</c> on the password commands, which
/// <c>start-platform.ps1</c> uses to decide whether to set one up. Says nothing about the password itself and changes no file.
/// </summary>
public static class PasswordSettingStatus
{
    /// <summary>Exit code: set, and this program can read it.</summary>
    public const int Ready = 0;

    /// <summary>Exit code: not set.</summary>
    public const int NotSet = 3;

    /// <summary>Exit code: set, but this program can't use it (another key ring, or too short).</summary>
    public const int Unusable = 4;

    public const int MinimumLength = 32;

    public static (int Code, string Message) Of(IHostApplicationBuilder builder, string dataDirectory, string key)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var value = builder.Configuration[key];
        if (string.IsNullOrEmpty(value))
        {
            return (NotSet, $"{key}: not set.");
        }
        var plain = value;
        if (SettingsProtector.IsEncrypted(value))
        {
            try
            {
                plain = SettingsProtector.ForDataDirectory(dataDirectory).Unprotect(value);
            }
            catch (CryptographicException)
            {
                return (Unusable, $"{key}: set, but this program can't decrypt it (encrypted with another key ring: "
                                  + $"another data folder, computer or user). Make a new one.");
            }
        }
        if (plain.Length < MinimumLength || plain.Any(char.IsWhiteSpace))
        {
            return (Unusable, $"{key}: set, but it isn't one of these passwords (at least {MinimumLength} characters, no spaces).");
        }
        return (Ready, $"{key}: set.");
    }
}
