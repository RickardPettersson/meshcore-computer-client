using System.Globalization;
using MeshCore.Data;

namespace MeshCore.Api.Auth;

/// <summary>
/// The users and the protected token-signing key in the database (<c>Users</c> and <c>AuthValues</c>, KUBERNETES-PLAN
/// K-01). The whole set is kept in memory after the first read; changes go through one lock, so checks made inside an
/// update hold. Only one API runs against a database (the radio link can't be held twice), so the memory copy is the
/// truth.
/// </summary>
public sealed class DatabaseUserStore(AuthTables tables) : IUserStore, IDisposable
{
    /// <summary>The <c>AuthValues</c> row with <see cref="AuthDocument.JwtKeyProtected"/>.</summary>
    public const string JwtKeyName = "JwtSigningKey";

    private readonly AuthTables _tables = tables ?? throw new ArgumentNullException(nameof(tables));
    private readonly SemaphoreSlim _lock = new(1, 1);
    private AuthDocument? _cache;

    public async Task<AuthDocument> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _cache) is { } cached)
        {
            return cached;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            return _cache ??= ToDocument(await _tables.ReadAsync(cancellationToken));
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<T> UpdateAsync<T>(Func<AuthDocument, (AuthDocument Updated, T Result)> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var current = _cache ??= ToDocument(await _tables.ReadAsync(cancellationToken));
            var (updated, result) = change(current);
            if (!ReferenceEquals(updated, current))
            {
                await _tables.SaveAsync(ToRows(updated), cancellationToken);
                Volatile.Write(ref _cache, updated);
            }
            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Reads the tables again, past the memory copy (to check what a save really stored).</summary>
    public async Task<AuthDocument> ReadStoredAsync(CancellationToken cancellationToken = default) =>
        ToDocument(await _tables.ReadAsync(cancellationToken));

    public void Dispose() => _lock.Dispose();

    internal static AuthDocument ToDocument(AuthRows rows) => new()
    {
        JwtKeyProtected = rows.Values.GetValueOrDefault(JwtKeyName),
        Users = [.. rows.Users.Select(u => new UserAccount
        {
            Id = u.Id,
            Username = u.Username,
            PasswordHash = u.PasswordHash,
            Role = u.Role,
            Enabled = u.Enabled,
            MustChangePassword = u.MustChangePassword,
            SecurityStamp = u.SecurityStamp,
            CreatedUtc = u.CreatedUtc,
            LastLoginUtc = u.LastLoginUtc,
            FailedLogins = u.FailedLogins,
            LockoutEndUtc = u.LockoutEndUtc,
        })],
    };

    internal static AuthRows ToRows(AuthDocument document)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (document.JwtKeyProtected is { } key)
        {
            values[JwtKeyName] = key;
        }
        return new AuthRows([.. document.Users.Select(u => new UserEntity
        {
            Id = u.Id,
            Username = u.Username,
            NormalizedUsername = u.Username.ToUpperInvariant(),
            PasswordHash = u.PasswordHash,
            Role = u.Role,
            Enabled = u.Enabled,
            MustChangePassword = u.MustChangePassword,
            SecurityStamp = u.SecurityStamp,
            CreatedUtc = u.CreatedUtc,
            LastLoginUtc = u.LastLoginUtc,
            FailedLogins = u.FailedLogins,
            LockoutEndUtc = u.LockoutEndUtc,
        })], values);
    }
}

/// <summary>
/// The users file from before 2.4 (<c>appsettings.auth.json</c>), moved into the database once (KUBERNETES-PLAN K-01).
/// On start, when the file is there and the database has no users, its users and token key are stored, read back and
/// compared, and the file is renamed <c>appsettings.auth.json.moved-to-database</c> (kept as a backup, never read again).
/// When the database already has users, the file is left alone and the log says so.
/// </summary>
public static partial class UsersFile
{
    public const string FileName = "appsettings.auth.json";
    public const string MovedSuffix = ".moved-to-database";

    public static string PathIn(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    /// <summary>The file's contents, or null when there's no file. A file that can't be read stops the start.</summary>
    /// <exception cref="global::MeshCore.Hosting.SettingsException">The file isn't valid JSON or has users without the needed fields.</exception>
    public static AuthDocument? Read(string dataDirectory)
    {
        var path = PathIn(dataDirectory);
        if (!File.Exists(path))
        {
            return null;
        }
        AuthDocument document;
        using (var store = new JsonUserStore(path))
        {
            try
            {
                document = store.ReadAsync().GetAwaiter().GetResult();
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new global::MeshCore.Hosting.SettingsException(
                    $"The users file {path} can't be read ({ex.Message}). Fix it, or rename it to start with no users, then start again.", ex);
            }
        }
        if (document.Users.FirstOrDefault(u => string.IsNullOrEmpty(u.Id) || string.IsNullOrEmpty(u.Username) || string.IsNullOrEmpty(u.PasswordHash)
                                               || string.IsNullOrEmpty(u.SecurityStamp)) is { } broken)
        {
            throw new global::MeshCore.Hosting.SettingsException(
                $"The users file {path} has a user without an ID, name, password hash or security stamp ('{broken.Username}'). Fix it, then start again.");
        }
        if (document.Users.GroupBy(u => u.Username, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            throw new global::MeshCore.Hosting.SettingsException($"The users file {path} has the user name '{twice.Key}' more than once. Fix it, then start again.");
        }
        return document;
    }

    /// <summary>Moves the file's users into the database when it has none. Runs once the database is up to date.</summary>
    public static async Task MoveAsync(string dataDirectory, DatabaseUserStore store, ILogger logger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        if (Read(dataDirectory) is not { } file)
        {
            return;
        }
        var path = PathIn(dataDirectory);
        var moved = await store.UpdateAsync(doc =>
        {
            if (doc.Users.Count > 0)
            {
                return (doc, false);
            }
            // The file's token key goes with its users: tokens signed with it stay valid.
            return (new AuthDocument { Users = file.Users, JwtKeyProtected = file.JwtKeyProtected ?? doc.JwtKeyProtected }, true);
        }, cancellationToken);
        if (!moved)
        {
            LogLeftAlone(logger, path);
            return;
        }

        var stored = await store.ReadStoredAsync(cancellationToken);
        if (stored.Users.Count != file.Users.Count || file.Users.Any(u => stored.Users.All(s => s.Id != u.Id || s.PasswordHash != u.PasswordHash)))
        {
            throw new InvalidOperationException($"The users from {path} weren't all stored in the database; the file is kept.");
        }

        var target = path + MovedSuffix;
        if (File.Exists(target))
        {
            target = $"{path}{MovedSuffix}-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        }
        try
        {
            File.Move(path, target);
            LogMoved(logger, file.Users.Count, Path.GetFileName(target));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The users are in the database either way; the file is only ignored from now on.
            LogNotRenamed(logger, file.Users.Count, path, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moved the users from the users file into the database (users: {Count}); the file is kept as {Backup}")]
    private static partial void LogMoved(ILogger logger, int count, string backup);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moved the users from {File} into the database (users: {Count}), but the file couldn't be renamed ({Reason}). It isn't read again: remove it by hand.")]
    private static partial void LogNotRenamed(ILogger logger, int count, string file, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{File} is still here, but the database already has users, so it was not used. Remove or rename it if it's an old copy.")]
    private static partial void LogLeftAlone(ILogger logger, string file);
}
