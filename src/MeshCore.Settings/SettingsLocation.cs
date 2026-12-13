using System.Text.Json;

namespace MeshCore.Hosting;

/// <summary>
/// Which folder's <c>appsettings.json</c> a program uses. Normally the current folder's (<c>dotnet run</c> in the project, a
/// Linux service in <c>/etc/meshcore-computer-client/api</c>), otherwise the program's own folder (a Windows service starts
/// in System32). The current folder's file is used only if it is this program's: run from inside the release's <c>api</c>
/// folder, <c>MeshCore.Bridge api-password</c> would otherwise write the bridge password into the API's settings.
/// </summary>
public static class SettingsLocation
{
    /// <summary>The settings file's name in each folder.</summary>
    public const string FileName = "appsettings.json";

    /// <summary>The API's settings: they have a <c>MeshCore</c> section.</summary>
    public const string Api = "MeshCore";

    /// <summary>The website's settings: a <c>Web</c> section and no <c>MeshCore</c>.</summary>
    public const string Web = "Web";

    /// <summary>The bridge's settings: a <c>Bridge</c> section and neither of the above.</summary>
    public const string Bridge = "Bridge";

    /// <summary>
    /// The folder to use: <paramref name="current"/> when its settings file belongs to <paramref name="program"/>
    /// (<see cref="Api"/>, <see cref="Web"/> or <see cref="Bridge"/>), else <paramref name="programFolder"/> when the
    /// current folder has another program's file or the program's folder has one, else <see langword="null"/> (no
    /// settings file anywhere: the caller's default).
    /// </summary>
    public static string? Choose(string current, string programFolder, string program, bool isWindowsService)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(programFolder);
        if (isWindowsService)
        {
            return programFolder;
        }
        var here = Path.Combine(current, FileName);
        if (File.Exists(here))
        {
            return Owner(here) is { } owner && owner != program ? programFolder : current;
        }
        return File.Exists(Path.Combine(programFolder, FileName)) ? programFolder : null;
    }

    /// <summary>
    /// Whose settings file this is: <see cref="Api"/>, <see cref="Web"/> or <see cref="Bridge"/> by its top-level
    /// sections, or <see langword="null"/> when it can't tell (none of them, or the file can't be read; the program then
    /// reports a broken file as it always has).
    /// </summary>
    public static string? Owner(string file)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var sections = document.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return sections.Contains(Api) ? Api
                : sections.Contains(Web) ? Web
                : sections.Contains(Bridge) ? Bridge
                : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
