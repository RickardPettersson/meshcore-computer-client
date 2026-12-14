using MeshCore.Data.MySql;
using MySql.Data.MySqlClient;

namespace MeshCore.Api.Tests;

/// <summary>
/// The data and API tests on MySQL too (docs/DATABASE-PLAN.md, section 5): set <c>MESHCORE_TEST_MYSQL</c> to a
/// connection string for a test server whose user may create and drop databases, e.g.
/// <c>Server=127.0.0.1;Port=3306;User=root;Password=…</c>. Each test gets its own database, dropped afterwards.
/// Unset (the default), everything runs on SQLite.
/// </summary>
internal static class TestMySql
{
    public const string Variable = "MESHCORE_TEST_MYSQL";

    private static readonly string? Server = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))
        ? null : Environment.GetEnvironmentVariable(Variable)!.Trim();

    public static bool Enabled => Server is not null;

    /// <summary>A new database name on the test server: its connection string without the password, and the password.</summary>
    public static (string ConnectionString, string? Password) NewDatabase()
    {
        var builder = new MySqlConnectionStringBuilder(Server ?? throw new InvalidOperationException($"{Variable} isn't set."));
        var password = string.IsNullOrEmpty(builder.Password) ? null : builder.Password;
        builder.Remove("password");
        builder.Database = $"mcc_test_{Guid.NewGuid():N}";
        return (builder.ConnectionString, password);
    }

    /// <summary>The connection string to connect with: the password added.</summary>
    public static string Connect(string connectionString, string? password) => MySqlMeshDatabase.WithPassword(connectionString, password);

    /// <summary>Drops a test database (it may not exist: a test that never started the API).</summary>
    public static void Drop(string connectionString, string? password)
    {
        var builder = new MySqlConnectionStringBuilder(Connect(connectionString, password));
        var name = builder.Database;
        builder.Database = "";
        using var connection = new MySqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
#pragma warning disable CA2100 // the name is ours: mcc_test_ and a GUID
        command.CommandText = $"DROP DATABASE IF EXISTS `{name}`";
#pragma warning restore CA2100
        command.ExecuteNonQuery();
        // Only this database's pool: clearing every pool would break other tests' connections mid-way.
        using var pooled = new MySqlConnection(Connect(connectionString, password));
        MySqlConnection.ClearPool(pooled);
    }
}
