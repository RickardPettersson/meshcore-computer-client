using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeshCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace MeshCore.Api.Hosting;

/// <summary>
/// <c>MeshCore.Api import-1x --from &lt;1.x data folder&gt;</c> (S-21): brings a 1.x install's data into 2.0.
/// <list type="bullet">
/// <item>The database (messages, contacts, channels, battery history, read and mute settings) and the users go to the
/// API's data folder. The 1.x token-signing key stays behind, so everyone signs in again once.</item>
/// <item>The LAN HTTPS certificate authority goes to the website's data folder, as <see cref="HttpsCertificates.ImportFile"/>,
/// which the website takes over on its next start: phones keep trusting the site.</item>
/// <item>The radio (<c>MeshCore:Connection</c>) from the 1.x <c>appsettings.json</c> goes to the API's settings.</item>
/// </list>
/// The 1.x folder is only read. Its authority's password is protected with the 1.x keys, which on Windows only the
/// account that ran 1.x can read: run this as that account (the Windows installer does).
/// </summary>
public static class Import1xCommand
{
    public const string Name = "import-1x";

    /// <summary>Everything came over except the certificate authority (phones need the new one once).</summary>
    public const int WithoutAuthority = 5;

    private const string Usage = """
        Usage: MeshCore.Api import-1x --from <1.x data folder> [options]

          --from <folder>       the 1.x data folder (with meshcore.db), e.g. C:\MeshCore\data
          --settings <file>     the 1.x appsettings.json, for the radio (default: the one next to the data folder)
          --no-settings         don't copy the radio setting
          --api-settings <file> where the radio setting goes (default: this program's appsettings.json)
          --api-data <folder>   where the API's data goes (default: this program's data folder)
          --web-data <folder>   where the website's data goes (default: data in the web folder next to this program's)
          --force               replace data the API already has (it's kept as *.before-1x-import)

        Exit codes: 0 done; 5 done, but without the certificate authority; 1 nothing imported.
        """;

    public static Task<int> RunAsync(string[] args) => RunAsync(args, Console.Out, Console.Error);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        string? from = null, settings = null, apiSettings = null, apiData = null, webData = null;
        bool noSettings = false, force = false;
        var rest = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--from" when i + 1 < args.Length:
                    from = args[++i];
                    break;
                case "--settings" when i + 1 < args.Length:
                    settings = args[++i];
                    break;
                case "--api-settings" when i + 1 < args.Length:
                    apiSettings = args[++i];
                    break;
                case "--api-data" when i + 1 < args.Length:
                    apiData = args[++i];
                    break;
                case "--web-data" when i + 1 < args.Length:
                    webData = args[++i];
                    break;
                case "--no-settings":
                    noSettings = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--help" or "-h" or "/?":
                    await output.WriteLineAsync(Usage);
                    return 0;
                default:
                    rest.Add(args[i]); // settings such as --MeshCore:DataDirectory=...
                    break;
            }
        }
        if (from is null)
        {
            await error.WriteLineAsync(Usage);
            return 1;
        }

        try
        {
            from = Path.GetFullPath(from);
            if (!File.Exists(Path.Combine(from, "meshcore.db")))
            {
                throw new Import1xException($"{from} has no meshcore.db. Give the 1.x data folder: the \"data\" folder next to MeshCore.Host, "
                                            + "or /var/lib/meshcore-computer-client for the 1.x .deb.");
            }

            // The same content root, environment and data folder as the program itself, without starting it.
            var builder = WebApplication.CreateBuilder(HostingSetup.Options([.. rest], SettingsLocation.Api)).AddLocalSettingsFile();
            var root = builder.Environment.ContentRootPath;
            apiData = apiData is null ? builder.DataDirectory("MeshCore:DataDirectory") : Path.GetFullPath(apiData);
            webData = webData is null ? DefaultWebData(root) : Path.GetFullPath(webData);
            if (SameFolder(from, apiData))
            {
                throw new Import1xException($"The 1.x folder and the API's data folder are the same ({from}). Give the API its own folder (--api-data).");
            }
            Directory.CreateDirectory(apiData);

            var counts = CopyDatabase(from, apiData, force);
            var users = CopyUsers(from, apiData, force);
            var authority = ExportAuthority(from, webData, out var authorityProblem);
            var radio = noSettings ? null : CopyRadio(settings ?? Path.Combine(from, "..", "appsettings.json"),
                apiSettings is null ? Path.Combine(root, "appsettings.json") : Path.GetFullPath(apiSettings), settings is not null);
            AuditFile.Write(apiData, "1.x data imported from {From}: {Users} users, {Messages} messages", from, users, counts.Messages);

            await output.WriteLineAsync($"""
                Imported from {from}:
                  into {apiData}: {counts.Messages} messages, {counts.Contacts} contacts, {counts.Channels} channels, {counts.BatteryReadings} battery readings, {counts.Muted} muted chats; {users} users (everyone signs in again once)
                """);
            if (authority is not null)
            {
                await output.WriteLineAsync($"  into {webData}: the certificate authority phones trust ({authority}); the website takes it over on its next start");
            }
            else
            {
                await output.WriteLineAsync($"  NOT the certificate authority: {authorityProblem} Phones will need the new certificate once.");
            }
            if (radio is not null)
            {
                await output.WriteLineAsync($"  the radio: MeshCore:Connection = {radio}");
            }
            await output.WriteLineAsync("The 1.x folder is unchanged. Delete it once 2.0 works. Other 1.x settings weren't copied: compare its appsettings.json with the new ones.");
            return authority is null ? WithoutAuthority : 0;
        }
        catch (Exception ex) when (ex is Import1xException or IOException or UnauthorizedAccessException or SqliteException or JsonException or SettingsException)
        {
            await error.WriteLineAsync($"MeshCore.Api import-1x: {ex.Message}");
            return 1;
        }
    }

    public sealed record Counts(long Messages, long Contacts, long Channels, long BatteryReadings, long Muted);

    /// <summary>The website's data folder in a release package: <c>web/data</c> next to the API's <c>api</c> folder.</summary>
    private static string DefaultWebData(string apiRoot)
    {
        var web = Path.GetFullPath(Path.Combine(apiRoot, "..", "web"));
        if (!File.Exists(Path.Combine(web, "appsettings.json")))
        {
            throw new Import1xException($"Can't find the website next to this program ({web}). Say where its data goes with --web-data.");
        }
        return Path.Combine(web, "data");
    }

    /// <summary>
    /// A consistent copy through SQLite's backup API, so a 1.x database in WAL mode (even one still open) comes over whole.
    /// The API brings it up to date (its migrations) on start.
    /// </summary>
    private static Counts CopyDatabase(string from, string apiData, bool force)
    {
        var target = Path.Combine(apiData, "meshcore.db");
        if (File.Exists(target))
        {
            if (!force)
            {
                throw new Import1xException($"The API already has a database ({target}). Use --force to replace it (it's kept as meshcore.db.before-1x-import).");
            }
            KeepAside(target);
            foreach (var extra in new[] { target + "-wal", target + "-shm" })
            {
                File.Delete(extra);
            }
        }
        var temp = target + ".importing";
        File.Delete(temp);
        using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(from, "meshcore.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp, Pooling = false }.ToString()))
        {
            source.Open();
            copy.Open();
            source.BackupDatabase(copy);
        }
        File.Move(temp, target);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        return new Counts(Count(db, "Messages"), Count(db, "Contacts"), Count(db, "Channels"), Count(db, "BatteryReadings"),
            Count(db, "ReadMarkers", "IsMuted = 1"));
    }

    private static long Count(SqliteConnection db, string table, string? where = null)
    {
        using var exists = db.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
        exists.Parameters.AddWithValue("$name", table);
        if ((long)exists.ExecuteScalar()! == 0)
        {
            return 0; // an older 1.x without that table: the API's migrations add it
        }
        using var count = db.CreateCommand();
        // Only fixed table names from this file go in here.
        count.CommandText = $"SELECT COUNT(*) FROM \"{table}\"" + (where is null ? "" : $" WHERE {where}");
        try
        {
            return (long)count.ExecuteScalar()!;
        }
        catch (SqliteException) when (where is not null)
        {
            return 0; // a 1.x from before that column
        }
    }

    /// <summary>The users, without the 1.x token-signing key (protected with the 1.x keys; the API makes a new one).</summary>
    private static int CopyUsers(string from, string apiData, bool force)
    {
        var source = Path.Combine(from, "appsettings.auth.json");
        if (!File.Exists(source))
        {
            return 0; // 1.x without users yet: the website asks for the first Admin
        }
        var document = JsonNode.Parse(File.ReadAllText(source), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })
                       as JsonObject ?? throw new Import1xException($"{source} isn't a JSON object.");
        var users = 0;
        foreach (var (_, section) in document.Where(p => p.Key.Equals("Auth", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            if (section is not JsonObject auth)
            {
                continue;
            }
            foreach (var key in auth.Select(p => p.Key).Where(k => k.Equals("JwtKeyProtected", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                auth.Remove(key);
            }
            users += auth.Where(p => p.Key.Equals("Users", StringComparison.OrdinalIgnoreCase)).Select(p => (p.Value as JsonArray)?.Count ?? 0).Sum();
        }

        var target = Path.Combine(apiData, "appsettings.auth.json");
        if (File.Exists(target))
        {
            if (!force)
            {
                throw new Import1xException($"The API already has users ({target}). Use --force to replace them.");
            }
            KeepAside(target);
        }
        File.WriteAllText(target + ".importing", document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(target + ".importing", target, overwrite: true);
        return users;
    }

    /// <summary>
    /// The 1.x certificate authority, decrypted with the 1.x keys, saved without a password for the website to take over.
    /// Returns its thumbprint, or null (with the reason) when 1.x had none or its keys can't be read here.
    /// </summary>
    private static string? ExportAuthority(string from, string webData, out string? problem)
    {
        problem = null;
        var https = Path.Combine(from, "https");
        if (!File.Exists(Path.Combine(https, "meshcore-ca.pfx")))
        {
            problem = "1.x had no certificate authority (HTTPS was off, or it used its own certificate).";
            return null;
        }
        var keyFolder = Path.Combine(from, "keys");
        if (!Directory.Exists(keyFolder))
        {
            problem = $"the 1.x keys that protect its password aren't there ({keyFolder}).";
            return null;
        }
        // Read only: no new key may be made in the 1.x folder.
        var keys = DataProtectionProvider.Create(new DirectoryInfo(keyFolder),
            b => b.SetApplicationName(HostingSetup.DataProtectionApplicationName).DisableAutomaticKeyGeneration());
        X509Certificate2? authority;
        try
        {
            authority = CertificateIssuer.LoadProtected(https, "meshcore-ca.pfx", keys.CreateProtector(HttpsCertificates.PasswordPurpose));
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException)
        {
            authority = null;
        }
        if (authority is null || !authority.HasPrivateKey)
        {
            problem = OperatingSystem.IsWindows()
                ? "its password is protected for the Windows account that ran 1.x, and this isn't it. Run this command as that account."
                : $"its password couldn't be read with the 1.x keys in {Path.Combine(from, "keys")}.";
            authority?.Dispose();
            return null;
        }
        using (authority)
        {
            var folder = Path.Combine(webData, "https");
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, HttpsCertificates.ImportFile);
            File.WriteAllBytes(target + ".importing", authority.Export(X509ContentType.Pkcs12));
            File.Move(target + ".importing", target, overwrite: true);
            return $"SHA-1 {authority.Thumbprint}";
        }
    }

    /// <summary>The 1.x radio setting into the API's appsettings.json; null when there's none to copy.</summary>
    private static string? CopyRadio(string source, string target, bool required)
    {
        source = Path.GetFullPath(source);
        if (!File.Exists(source))
        {
            return required ? throw new Import1xException($"{source} doesn't exist.") : null;
        }
        var json = JsonNode.Parse(File.ReadAllText(source), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var connection = (json as JsonObject)?.FirstOrDefault(p => p.Key.Equals("MeshCore", StringComparison.OrdinalIgnoreCase)).Value is JsonObject meshCore
            ? meshCore.FirstOrDefault(p => p.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>()
            : null;
        if (string.IsNullOrWhiteSpace(connection))
        {
            return null;
        }
        JsonSettingsFile.SetString(target, "MeshCore:Connection", connection);
        return connection;
    }

    private static void KeepAside(string path) => File.Move(path, path + ".before-1x-import", overwrite: true);

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private sealed class Import1xException(string message) : Exception(message);
}
