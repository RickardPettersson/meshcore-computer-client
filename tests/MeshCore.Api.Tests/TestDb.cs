using MeshCore.Data;
using MeshCore.Data.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Api.Tests;

/// <summary>
/// A throwaway SQLite database with the real migrations applied, deleted on dispose. Like the app, every context opens
/// its own connection: one shared connection breaks when the radio writes in the background while a test reads
/// ("unable to delete/modify user-function due to active statements").
/// </summary>
internal sealed class TestDb : IDbContextFactory<MeshDbContext>, IAsyncDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"meshcore-test-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;
    private readonly DbContextOptions<MeshDbContext> _options;

    private TestDb()
    {
        // Pooled, as in the app: opening the file afresh for every context is slow on CI runners. The pool still gives
        // each open context a connection of its own.
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _path }.ToString();
        _options = new DbContextOptionsBuilder<MeshDbContext>().UseMeshSqlite(_connectionString).Options;
    }

    public static async Task<TestDb> CreateAsync()
    {
        var db = new TestDb();
        await using var ctx = db.CreateDbContext();
        await ctx.Database.MigrateAsync();
        return db;
    }

    public MeshDbContext CreateDbContext() => new(_options);

    public ValueTask DisposeAsync()
    {
        using (var connection = new SqliteConnection(_connectionString))
        {
            SqliteConnection.ClearPool(connection); // pooled connections keep the file open
        }
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm", _path + "-journal" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // A background task still had it open; the temp folder is cleaned up eventually.
            }
        }
        return ValueTask.CompletedTask;
    }
}
