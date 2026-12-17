namespace MeshCore.Api.Radio;

/// <summary>
/// Messages taken off the radio, and delivery ticks, that the database refused (it had just gone away, or is away), kept
/// as the radio sent them in <c>unsaved-messages</c> in the data folder, one file each, until they're stored. The radio
/// forgets a message once it has handed it over and sends a tick only once, so this is what keeps them through a database
/// outage, and through a restart during one.
/// </summary>
public sealed class UnsavedMessages(string dataDirectory)
{
    public const string FolderName = "unsaved-messages";

    private const string Extension = ".frame";

    public string Folder { get; } = Path.Combine(dataDirectory, FolderName);

    /// <summary>Writes the message's bytes to its own file. False when that can't be done (a read-only folder).</summary>
    public bool TryKeep(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        try
        {
            Directory.CreateDirectory(Folder);
            var name = $"{DateTime.UtcNow.Ticks:D20}-{Guid.NewGuid():N}";
            var temporary = Path.Combine(Folder, name + ".tmp");
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, Path.Combine(Folder, name + Extension)); // whole files only
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The kept messages, oldest first.</summary>
    public IReadOnlyList<(string File, byte[] Bytes)> Read()
    {
        if (!Directory.Exists(Folder))
        {
            return [];
        }
        var kept = new List<(string, byte[])>();
        foreach (var file in Directory.GetFiles(Folder, "*" + Extension).Order(StringComparer.Ordinal))
        {
            try
            {
                kept.Add((file, File.ReadAllBytes(file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Tried again next time.
            }
        }
        return kept;
    }

    /// <summary>Once its message is stored.</summary>
    public static void Remove(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind: stored again next time, a duplicate at worst, never a loss.
        }
    }
}
