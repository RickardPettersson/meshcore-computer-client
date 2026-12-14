using MeshCore.Data;
using MeshCore.Data.MySql;
using MeshCore.Data.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Api.Tests;

/// <summary>
/// A throwaway SQLite database with the real migrations applied, deleted on dispose. Like the app, every context opens
/// its own connection: one shared connection breaks when the radio writes in the background while a test reads
/// ("unable to delete/modify user-function due to active statements"). With <c>MESHCORE_TEST_MYSQL</c> set it's a new
/// MySQL database instead, dropped on dispose (<see cref="TestMySql"/>).
/// </summary>
internal sealed class TestDb : IDbContextFactory<MeshDbContext>, IAsyncDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"meshcore-test-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;
    private readonly DbContextOptions<MeshDbContext> _options;
    private readonly (string ConnectionString, string? Password)? _mysql;

    private TestDb(bool mysql)
    {
        if (mysql)
        {
            _mysql = TestMySql.NewDatabase();
            _connectionString = TestMySql.Connect(_mysql.Value.ConnectionString, _mysql.Value.Password);
            _options = new DbContextOptionsBuilder<MeshDbContext>().UseMeshMySql(_connectionString).Options;
            return;
        }
        // Pooled, as in the app: opening the file afresh for every context is slow on CI runners. The pool still gives
        // each open context a connection of its own.
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _path }.ToString();
        _options = new DbContextOptionsBuilder<MeshDbContext>().UseMeshSqlite(_connectionString).Options;
    }

    /// <summary>Which database the tests run on: MySQL with <c>MESHCORE_TEST_MYSQL</c> set, else SQLite.</summary>
    public static bool OnMySql => TestMySql.Enabled;

    /// <summary>The test database: MySQL with <c>MESHCORE_TEST_MYSQL</c> set, else SQLite.</summary>
    public static Task<TestDb> CreateAsync() => CreateAsync(TestMySql.Enabled);

    /// <summary>Always SQLite, for tests of SQLite itself.</summary>
    public static Task<TestDb> CreateSqliteAsync() => CreateAsync(mysql: false);

    /// <summary>Always MySQL; only with <c>MESHCORE_TEST_MYSQL</c> set.</summary>
    public static Task<TestDb> CreateMySqlAsync() => CreateAsync(mysql: true);

    private static async Task<TestDb> CreateAsync(bool mysql)
    {
        var db = new TestDb(mysql);
        await using var ctx = db.CreateDbContext();
        await ctx.Database.MigrateAsync();
        return db;
    }

    public MeshDbContext CreateDbContext() => new(_options);

    public ValueTask DisposeAsync()
    {
        if (_mysql is { } mysql)
        {
            TestMySql.Drop(mysql.ConnectionString, mysql.Password);
            return ValueTask.CompletedTask;
        }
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
