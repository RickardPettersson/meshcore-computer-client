using MeshCore.Data;
using MeshCore.Data.MySql;
using MeshCore.Data.Sqlite;

namespace MeshCore.Api.Hosting;

/// <summary>The databases this program can store its data in: one project each (docs/DATABASE-PLAN.md §3).</summary>
public static class MeshDatabases
{
    public static IReadOnlyList<IMeshDatabase> All { get; } = [SqliteMeshDatabase.Instance, MySqlMeshDatabase.Instance];
}
