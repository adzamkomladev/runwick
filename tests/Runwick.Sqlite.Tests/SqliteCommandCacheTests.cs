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
    public async Task A_second_add_of_one_or_100_jobs_and_a_second_claim_and_finish_compile_no_statements()
    {
        await using var f = await DriverFixture.StartAsync("cmd_cache_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        var executor = c.Services.GetRequiredService<SqExecutor>();
        Task<(int Created, string[] Texts)> Writer() => executor.WriteAsync(SqLane.Background, conn =>
        {
            var commands = SqCommands.For(conn);
            return (commands.Created, commands.Texts.ToArray());
        }, Ct);

        Task<int> Compiled() => executor.WriteAsync(SqLane.Background, conn => SqCommands.For(conn).Compiled, Ct);

        // Statements compiled by the second of two identical calls.
        async Task<int> Second(Func<int, Task> call)
        {
            await call(0);
            var before = await Compiled();
            await call(1);
            return await Compiled() - before;
        }

        var one = await Second(async i =>
            Assert.Equal(StoreStatus.Applied, (await c.Driver.DispatchAsync(Command(c, new PingJob("one" + i)), Ct)).Status));
        var hundred = await Second(i => c.Dispatcher.DispatchManyAsync(
            [.. Enumerable.Range(0, 100).Select(k => new BatchDispatchItem(new PingJob($"many{i}-{k}"), null))], cancellationToken: Ct));
        var claimFinish = await Second(async _ =>
        {
            var lease = Assert.Single((await c.ReserveAndBeginAsync(1)).Value!.Outcomes).Begun!.Lease.Handle;
            Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(lease, AttemptOutcome.Succeeded)).Status);
        });
        var texts = await Writer();

        Assert.True(texts.Created > 0);
        Assert.Equal("1 job 0, 100 jobs 0, claim+finish 0", $"1 job {one}, 100 jobs {hundred}, claim+finish {claimFinish}");
        // The queue check binds its list as one JSON array, so no per-call IN (@q0, …) text exists.
        Assert.DoesNotContain(texts.Texts, t => t.Contains("queue IN (@q", StringComparison.Ordinal));
    }

    static StoreCommand<DispatchRequest> Command(TestClient client, IQueueJob job)
    {
        var preparer = client.Services.GetRequiredService<DispatchPreparer>();
        var prepared = preparer.Prepare(client.Runtime.StoreId, job, null);
        var item = new DispatchItem(prepared.Intent, prepared.Scopes, prepared.Digests) { Rates = preparer.RatesFor(prepared.Intent) };
        return client.Command(new DispatchRequest(item, client.Runtime.StoreId, prepared.Digests.Command), prepared.OperationId.Value, prepared.NotAfter);
    }
}
