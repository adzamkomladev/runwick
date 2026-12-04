using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Dispatching;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Sqlite.Store;
using SQLitePCL;

namespace Runwick.Sqlite.Tests;

/// <summary>Each constant statement is compiled once per connection; SQL built at run time is not cached.</summary>
[Trait("Category", "Contract")]
public sealed class SqliteCommandCacheTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_reused_command_keeps_its_prepared_statement_across_new_parameters()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        conn.Handle!.enable_sqlite3_next_stmt(true);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT @x + 1";
        cmd.Parameters.AddWithValue("@x", 1L);
        Assert.Equal(2L, cmd.ExecuteScalar());
        var first = raw.sqlite3_next_stmt(conn.Handle, null);

        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("@x", 41L);
        Assert.Equal(42L, cmd.ExecuteScalar());
        var second = raw.sqlite3_next_stmt(conn.Handle, null);

        // One statement on the connection, the same one, stepped twice: no second sqlite3_prepare_v2.
        Assert.Equal(first.DangerousGetHandle(), second.DangerousGetHandle());
        Assert.Null(raw.sqlite3_next_stmt(conn.Handle, second));
        Assert.Equal(2, raw.sqlite3_stmt_status(second, 6 /* SQLITE_STMTSTATUS_RUN */, 0));
    }

    [Fact]
    public async Task A_second_dispatch_creates_no_new_commands_and_the_built_queue_check_stays_uncached()
    {
        await using var f = await DriverFixture.StartAsync("cmd_cache_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        var executor = c.Services.GetRequiredService<SqExecutor>();
        Task<(int Created, string[] Texts)> Writer() => executor.WriteAsync(SqLane.Background, conn =>
        {
            var commands = SqCommands.For(conn);
            return (commands.Created, commands.Texts.ToArray());
        }, Ct);

        Assert.Equal(StoreStatus.Applied, (await c.Driver.DispatchAsync(Command(c, new PingJob("first")), Ct)).Status);
        var first = await Writer();
        Assert.Equal(StoreStatus.Applied, (await c.Driver.DispatchAsync(Command(c, new PingJob("second")), Ct)).Status);
        var second = await Writer();

        Assert.True(first.Created > 0);
        Assert.Equal(first.Created, second.Created);
        Assert.Equal(first.Texts, second.Texts);
        // DispatchCore's queue check is built per call (queue IN (@q0, …)): it runs uncached.
        Assert.DoesNotContain(second.Texts, t => t.Contains("queue IN (@q", StringComparison.Ordinal));
    }

    static StoreCommand<DispatchRequest> Command(TestClient client, IQueueJob job)
    {
        var preparer = client.Services.GetRequiredService<DispatchPreparer>();
        var prepared = preparer.Prepare(client.Runtime.StoreId, job, null);
        var item = new DispatchItem(prepared.Intent, prepared.Scopes, prepared.Digests) { Rates = preparer.RatesFor(prepared.Intent) };
        return client.Command(new DispatchRequest(item, client.Runtime.StoreId, prepared.Digests.Command), prepared.OperationId.Value, prepared.NotAfter);
    }
}
