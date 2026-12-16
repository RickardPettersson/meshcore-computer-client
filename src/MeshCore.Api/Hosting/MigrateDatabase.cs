using System.Globalization;
using MeshCore.Api.Endpoints;
using MeshCore.Data;
using MeshCore.Hosting;

namespace MeshCore.Api.Hosting;

/// <summary>
/// <c>MeshCore.Api migrate-database --to MySql …</c> (docs/DATABASE-PLAN.md, section 4): copies everything from the database
/// the API uses (or <c>--from</c>) to another one, in either direction, and checks the copy row by row. The source is never
/// changed. The API must be stopped: a SQLite source is taken exclusively, so a running API is refused.
/// </summary>
public static class MigrateDatabaseCommand
{
    public const string Name = "migrate-database";

    /// <summary>Copied and checked.</summary>
    public const int Done = 0;

    /// <summary>Nothing copied, or the check found a difference (the target is left for inspection).</summary>
    public const int Failed = 1;

    /// <summary>Wrong use: the options don't make sense.</summary>
    public const int WrongUse = 2;

    /// <summary>The target isn't empty, and <c>--force</c> wasn't given.</summary>
    public const int TargetNotEmpty = 5;

    private const string Usage = """
        Usage: MeshCore.Api migrate-database --to <Sqlite|MySql> [options]

        Copies all data from the database the API uses to another one, then checks the copy row by row.
        Stop the API first. The source is never changed: it stays as the way back.

          --to <Sqlite|MySql>       the database to copy to
          --connection "<string>"   its connection string, without the password, e.g.
                                    "Server=db;Database=meshcore;User=meshcore" (SQLite: "Data Source=<file>";
                                    default for SQLite: meshcore.db in the data folder)
          --password-stdin          read the target's password from the first line of standard input
          --from <Sqlite|MySql>     copy from another database than the API's own; then also --from-connection
          --from-connection "<s>"   its connection string, without the password
          --from-password-stdin     read its password from the next line of standard input
          --dry-run                 check both sides and count the rows; copy nothing
          --force                   the target isn't empty: replace it (SQLite: the old file is kept, renamed;
                                    MySQL: the database is dropped). Asks first; give it twice not to ask.
          --switch                  afterwards, point the API at the target (its appsettings.json), the password
                                    encrypted with this user's keys: run it as the user the API runs as
          --settings <file>         the settings file --switch changes (default: this program's appsettings.json)

        Exit codes: 0 copied and checked; 1 failed; 2 wrong use; 5 the target isn't empty (see --force).
        """;

    public static Task<int> RunAsync(string[] args) =>
        RunAsync(args, Console.In, Console.Out, Console.Error, interactive: !Console.IsInputRedirected);

    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error, bool interactive,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        string? to = null, connection = null, from = null, fromConnection = null, settingsFile = null;
        bool passwordStdin = false, fromPasswordStdin = false, dryRun = false, switchTo = false;
        var force = 0;
        var rest = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--to" when i + 1 < args.Length:
                    to = args[++i];
                    break;
                case "--connection" when i + 1 < args.Length:
                    connection = args[++i];
                    break;
                case "--from" when i + 1 < args.Length:
                    from = args[++i];
                    break;
                case "--from-connection" when i + 1 < args.Length:
                    fromConnection = args[++i];
                    break;
                case "--settings" when i + 1 < args.Length:
                    settingsFile = Path.GetFullPath(args[++i]);
                    break;
                case "--password-stdin":
                    passwordStdin = true;
                    break;
                case "--from-password-stdin":
                    fromPasswordStdin = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--force":
                    force++;
                    break;
                case "--switch":
                    switchTo = true;
                    break;
                case "--help" or "-h" or "/?":
                    await output.WriteLineAsync(Usage);
                    return Done;
                case var other when other.StartsWith("--", StringComparison.Ordinal) && other.Contains('=', StringComparison.Ordinal):
                    rest.Add(other); // settings such as --MeshCore:DataDirectory=...
                    break;
                default:
                    await error.WriteLineAsync($"MeshCore.Api migrate-database: unknown option {args[i]}\n\n{Usage}");
                    return WrongUse;
            }
        }
        if (to is null)
        {
            await error.WriteLineAsync(Usage);
            return WrongUse;
        }
        if ((from is null && fromConnection is not null) || (from is not null && fromConnection is null && !IsSqlite(from)))
        {
            await error.WriteLineAsync("MeshCore.Api migrate-database: --from and --from-connection go together (for SQLite the connection may be left out: meshcore.db in the data folder).");
            return WrongUse;
        }
        if (fromPasswordStdin && from is null)
        {
            await error.WriteLineAsync("MeshCore.Api migrate-database: --from-password-stdin goes with --from.");
            return WrongUse;
        }

        // The same settings and data folder as the program itself, without starting it. Plain secrets get encrypted, as on start.
        var builder = WebApplication.CreateBuilder(HostingSetup.Options([.. rest], SettingsLocation.Api)).AddLocalSettingsFile();
        var dataDirectory = builder.DataDirectory();
        DatabaseSettings source, target;
        try
        {
            if (from is null)
            {
                // The API's own database: its password decrypted. With --from the settings' password isn't needed, and
                // isn't touched (it may be another account's, e.g. a Windows service's).
                builder.UseEncryptedSettings(dataDirectory, DatabaseSettings.PasswordKey);
            }
            var password = passwordStdin ? await ReadLineAsync(input, "--password-stdin") : null;
            var fromPassword = fromPasswordStdin ? await ReadLineAsync(input, "--from-password-stdin") : null;
            source = from is null
                ? builder.Configuration.DatabaseSettings(dataDirectory)
                : DatabaseSettings.Read(from, fromConnection, null, fromPassword, dataDirectory, MeshDatabases.All);
            target = DatabaseSettings.Read(to, connection, null, password, dataDirectory, MeshDatabases.All);
        }
        catch (Exception ex) when (ex is DatabaseSettingsException or SettingsException or WrongUseException)
        {
            await error.WriteLineAsync($"MeshCore.Api migrate-database: {ex.Message}");
            return WrongUse;
        }
        if (source.Provider == target.Provider && source.ConnectionString == target.ConnectionString)
        {
            await error.WriteLineAsync($"MeshCore.Api migrate-database: the source and the target are the same ({source.Describe()}).");
            return WrongUse;
        }

        await output.WriteLineAsync($"From: {source.Describe()}");
        await output.WriteLineAsync($"To:   {target.Describe()}");
        var at = source; // the side a failure is explained for: the source until the target is first opened
        try
        {
            await using var sourceEnd = await source.Database.OpenForCopyAsync(source, asSource: true, cancellationToken);
            await DatabaseCopy.CheckSourceAsync(sourceEnd, cancellationToken);
            var before = await DatabaseCopy.SummarizeAsync(sourceEnd, cancellationToken);
            await output.WriteLineAsync("Source: " + string.Join(", ", before.Select(t => $"{t.Table} {t.Rows:N0}")));

            var empty = false;
            at = target;
            await using (var probe = await target.Database.OpenForCopyAsync(target, asSource: false, cancellationToken))
            {
                empty = await DatabaseCopy.TargetIsEmptyAsync(probe, cancellationToken);
            }
            if (!empty)
            {
                if (force == 0)
                {
                    await error.WriteLineAsync($"MeshCore.Api migrate-database: {target.Describe()} isn't empty. Copy into an empty database, or replace this one with --force.");
                    return TargetNotEmpty;
                }
                if (dryRun)
                {
                    await output.WriteLineAsync("The target isn't empty: --force would replace it.");
                }
                else if (force == 1)
                {
                    if (!interactive)
                    {
                        await error.WriteLineAsync("MeshCore.Api migrate-database: the target isn't empty, and there's no console to ask on. Give --force twice to replace it without asking.");
                        return WrongUse;
                    }
                    await output.WriteAsync($"{target.Describe()} isn't empty. Replace everything in it? Type yes: ");
                    if (!string.Equals((await input.ReadLineAsync(cancellationToken))?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                    {
                        await output.WriteLineAsync("Nothing copied.");
                        return TargetNotEmpty;
                    }
                }
            }
            if (dryRun)
            {
                await output.WriteLineAsync($"Dry run: both sides can be reached; {before.Sum(t => t.Rows):N0} rows would be copied. Nothing was changed.");
                return Done;
            }
            if (!empty)
            {
                await output.WriteLineAsync(await target.Database.ClearForCopyAsync(target, cancellationToken));
            }

            await using var targetEnd = await target.Database.OpenForCopyAsync(target, asSource: false, cancellationToken);
            await DatabaseCopy.CreateSchemaAsync(targetEnd, cancellationToken);
            await DatabaseCopy.CopyAsync(sourceEnd, targetEnd, (table, done, total) =>
                output.WriteLine($"  {table}: {done.ToString("N0", CultureInfo.InvariantCulture)} / {total.ToString("N0", CultureInfo.InvariantCulture)}"), cancellationToken);

            var after = await DatabaseCopy.SummarizeAsync(targetEnd, cancellationToken);
            var differences = DatabaseCopy.Compare(before, after);
            if (differences.Count > 0)
            {
                await error.WriteLineAsync("MeshCore.Api migrate-database: the copy differs from the source. The target is left as it is, for inspection:");
                foreach (var difference in differences)
                {
                    await error.WriteLineAsync("  " + difference);
                }
                return Failed;
            }
            await output.WriteLineAsync($"Checked: every table has the same rows, highest IDs and values ({after.Sum(t => t.Rows):N0} rows).");
            AuditFile.Write(dataDirectory, "Database copied from {From} to {To}: {Rows} rows", source.Describe(), target.Describe(), after.Sum(t => t.Rows));
        }
        catch (Exception ex) when (ex is DatabaseCopyException or System.Data.Common.DbException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await error.WriteLineAsync($"MeshCore.Api migrate-database: {(ex is DatabaseCopyException ? ex.Message : at.Explain(ex))}");
            return Failed;
        }

        settingsFile ??= Path.Combine(builder.Environment.ContentRootPath, "appsettings.json");
        if (switchTo)
        {
            JsonSettingsFile.SetString(settingsFile, DatabaseSettings.ProviderKey, target.Provider.ToString());
            JsonSettingsFile.SetString(settingsFile, DatabaseSettings.ConnectionStringKey, target.ConnectionString);
            // Encrypted with this user's keys, which are the API's when this runs as the API's user (a Linux service
            // can't write its settings itself).
            JsonSettingsFile.SetString(settingsFile, DatabaseSettings.PasswordKey,
                target.Password is null ? "" : SettingsProtector.ForDataDirectory(dataDirectory).Protect(target.Password));
            // The old setting, wherever it is, would point elsewhere: blanked in the file that wins.
            if (HasLegacySetting(settingsFile) || !string.IsNullOrEmpty(builder.Configuration[DatabaseSettings.LegacyConnectionStringKey]))
            {
                JsonSettingsFile.SetString(settingsFile, DatabaseSettings.LegacyConnectionStringKey, "");
            }
            await output.WriteLineAsync($"The API now uses {target.Describe()} ({settingsFile}). Start it again.");
        }
        else
        {
            // Easy to miss (D-08): without --switch the API carries on with the old database, and what arrives goes there.
            await output.WriteLineAsync($"""

                Not switched: the API's settings weren't changed, so it still uses {(from is null ? source.Describe() : "the database set there")}.
                To use the copy, either copy again with --force --switch (which also brings what has arrived since), or set
                these in {settingsFile} and start the API:
                  {DatabaseSettings.ProviderKey} = {target.Provider}
                  {DatabaseSettings.ConnectionStringKey} = {target.ConnectionString}
                """);
            if (target.Password is not null)
            {
                await output.WriteLineAsync($"  {DatabaseSettings.PasswordKey} = the password (the API encrypts it on start)");
            }
        }
        return Done;
    }

    /// <summary>Whether the file sets <c>ConnectionStrings:Mesh</c>, which would then point at another database.</summary>
    private static bool HasLegacySetting(string file)
    {
        if (!File.Exists(file))
        {
            return false;
        }
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file), documentOptions: new System.Text.Json.JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        });
        return json?["ConnectionStrings"]?["Mesh"] is System.Text.Json.Nodes.JsonValue value
            && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text);
    }

    private static bool IsSqlite(string provider) => provider.Trim().Equals(nameof(DatabaseProvider.Sqlite), StringComparison.OrdinalIgnoreCase);

    private static async Task<string> ReadLineAsync(TextReader input, string option) =>
        (await input.ReadLineAsync())?.TrimEnd('\r', '\n') is { Length: > 0 } line ? line : throw new WrongUseException($"{option}: no password on standard input.");

    /// <summary>The innermost message: the driver's own words. Never a connection string.</summary>
    private sealed class WrongUseException(string message) : Exception(message);
}
