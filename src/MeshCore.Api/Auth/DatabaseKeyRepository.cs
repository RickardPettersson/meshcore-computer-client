using System.Xml.Linq;
using MeshCore.Data;
using MeshCore.Hosting;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace MeshCore.Api.Auth;

/// <summary>
/// The API's Data Protection keys in the database's <c>KeyRings</c> table (KUBERNETES-PLAN K-02). Data Protection reads
/// them when it first needs a key and then every day or so; before the database is reached that throws, and the next use
/// tries again.
/// </summary>
public sealed class DatabaseKeyRepository(KeyRingTables tables) : IXmlRepository
{
    private readonly KeyRingTables _tables = tables ?? throw new ArgumentNullException(nameof(tables));

    public IReadOnlyCollection<XElement> GetAllElements() =>
        [.. _tables.Read(KeyRingNames.Api).Select(e => XElement.Parse(e.Xml))];

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);
        _tables.Add(KeyRingNames.Api, new KeyRingElement(KeyRingFiles.ElementName(friendlyName), element.ToString(SaveOptions.DisableFormatting)));
    }
}

/// <summary>Moving a <c>keys</c> folder from before 2.4 into a key ring in the database (K-02).</summary>
public static partial class KeyRingFiles
{
    /// <summary>The name an element is stored under: its friendly name, or a new one when that is missing or too long.</summary>
    public static string ElementName(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName) && friendlyName.Length <= KeyRingTables.MaxNameLength && !friendlyName.Any(char.IsControl)
            ? friendlyName
            : "element-" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// When the API's key ring in the database is empty, copies the keys from the data folder's <c>keys</c> folder into it,
    /// so what they protect (the token-signing key, sign-ins) keeps working. The folder stays: it still encrypts the
    /// passwords in the settings files. Returns how many keys were copied.
    /// </summary>
    public static async Task<int> MoveAsync(string dataDirectory, KeyRingTables tables, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(logger);
        if ((await tables.ReadAsync(KeyRingNames.Api, cancellationToken)).Count > 0)
        {
            return 0;
        }
        var copied = 0;
        foreach (var (name, xml) in HostingSetup.KeyFiles(dataDirectory))
        {
            var element = new KeyRingElement(ElementName(name), xml.Trim());
            try
            {
                _ = XElement.Parse(element.Xml);
                KeyRingTables.CheckElement(element);
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or ArgumentException)
            {
                LogSkipped(logger, name);
                continue;
            }
            if (await tables.AddAsync(KeyRingNames.Api, element, cancellationToken))
            {
                copied++;
            }
        }
        if (copied > 0)
        {
            LogCopied(logger, copied);
        }
        return copied;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Copied the encryption keys from the keys folder into the database (keys: {Count}); the folder stays for the passwords in the settings files")]
    private static partial void LogCopied(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped {Name} in the keys folder: it isn't a key file")]
    private static partial void LogSkipped(ILogger logger, string name);
}
