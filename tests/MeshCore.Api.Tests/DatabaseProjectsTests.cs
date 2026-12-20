using MeshCore.Api.Hosting;
using MeshCore.Data;
using MeshCore.Data.MySql;
using MeshCore.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Api.Tests;

/// <summary>
/// The data model has no database provider; each database has its own project with its migrations
/// (docs/DATABASE-PLAN.md, section 3).
/// </summary>
public sealed class DatabaseProjectsTests
{
    /// <summary>The SQLite migrations as 2.0 to 2.2 applied them. Their IDs are how EF knows an existing database is up to date.</summary>
    private static readonly string[] SqliteMigrations =
    [
        "20261104203230_Initial", "20261104212409_ReadMarkers", "20261107104848_BatteryHistory",
        "20261109131036_BatteryTemperature", "20261112110654_ChatMute", "20261212192126_HeardNodes",
        "20261212193335_MessageRoutes", "20261214152948_UsersInDatabase", "20261214180010_KeysInDatabase",
        "20261220085641_PlatformSettings",
    ];

    [Fact]
    public void The_data_model_has_no_database_provider()
    {
        var references = typeof(MeshDbContext).Assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(references, r => r.StartsWith("Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal)
            || r.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal) || r.Contains("MySql", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(MeshDbContext).Assembly.GetTypes(), t => t.IsSubclassOf(typeof(Microsoft.EntityFrameworkCore.Migrations.Migration)));
    }

    [Fact]
    public async Task Sqlite_keeps_its_migration_ids_and_matches_the_model()
    {
        await using var db = await TestDb.CreateSqliteAsync();
        await using var ctx = db.CreateDbContext();

        Assert.Equal(SqliteMigrations, ctx.Database.GetMigrations());
        Assert.Equal(SqliteMigrations, await ctx.Database.GetAppliedMigrationsAsync());
        Assert.False(ctx.Database.HasPendingModelChanges(), "The model changed without a SQLite migration: run ./build/add-migration.ps1 <Name>.");
    }

    [Fact]
    public async Task Mysql_has_its_own_migrations_and_they_match_the_model()
    {
        // No server needed: the migrations and the model are compared in memory.
        await using var ctx = new MeshDbContext(new DbContextOptionsBuilder<MeshDbContext>().UseMeshMySql("Server=localhost;Database=none;User=none").Options);

        var migrations = ctx.Database.GetMigrations().ToList();
        Assert.NotEmpty(migrations);
        Assert.EndsWith("_Initial", migrations[0], StringComparison.Ordinal);
        Assert.False(ctx.Database.HasPendingModelChanges(), "The model changed without a MySQL migration: run ./build/add-migration.ps1 <Name>.");
        Assert.Contains(typeof(MySqlMeshDatabase).Assembly.GetTypes(), t => t.Name.EndsWith("_Initial", StringComparison.Ordinal) || t.Name == "Initial");
    }

    [Fact]
    public void Every_provider_in_the_settings_enum_has_a_database()
    {
        Assert.Equal(Enum.GetValues<DatabaseProvider>(), MeshDatabases.All.Select(d => d.Provider));
    }

    [Fact]
    public void The_settings_print_where_the_data_is_but_never_the_password()
    {
        var settings = new DatabaseSettings(DatabaseProvider.Sqlite, "Data Source=x.db", "not-a-real-one", SqliteMeshDatabase.Instance);

        Assert.Equal("SQLite (x.db)", settings.ToString());
    }
}
