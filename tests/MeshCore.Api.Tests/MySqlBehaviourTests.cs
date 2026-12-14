using Microsoft.EntityFrameworkCore;

namespace MeshCore.Api.Tests;

/// <summary>How MySQL and its driver behave where the app depends on it. Only with <c>MESHCORE_TEST_MYSQL</c> (the CI MySQL job).</summary>
public sealed class MySqlBehaviourTests
{
    /// <summary>
    /// Stopping the API cancels the queries still running. The cancel itself must not throw: an exception there comes out of
    /// the host's <c>StopAsync</c> instead.
    /// </summary>
    [Fact]
    public async Task Cancelling_a_running_query_ends_it_and_the_cancel_itself_doesnt_throw()
    {
        if (!TestMySql.Enabled)
        {
            return;
        }
        await using var db = await TestDb.CreateMySqlAsync();
        await using var ctx = db.CreateDbContext();
        using var cancel = new CancellationTokenSource();

        var query = ctx.Database.SqlQueryRaw<int>("SELECT SLEEP(5) AS Value").ToListAsync(cancel.Token);
        await Task.Delay(500);
        var fromCancel = Record.Exception(cancel.Cancel);
        var fromQuery = await Record.ExceptionAsync(() => query);

        Assert.True(fromCancel is null, $"Cancel threw: {fromCancel}");
        Assert.True(fromQuery is OperationCanceledException or null || fromQuery.GetBaseException() is OperationCanceledException,
            $"The query ended with: {fromQuery}");
    }
}
