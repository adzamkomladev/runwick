using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using static Runwick.Postgres.Tests.DispatchSupport;

namespace Runwick.Postgres.Tests;

/// <summary>
/// Receipt compaction (04 Changes 2026-11-23): there is no command_by_id index, the receipt partitions have fillfactor 70,
/// and every receipt read names its retention class. The same command ID under the other class conflicts, in both directions.
/// </summary>
[Trait("Item", "PF2-PG-AC")]
public sealed class ReceiptByKeyTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    // Under the 60 s cap of the worker operations; a replay reads the receipt before it looks at the deadline.
    static DateTimeOffset NotAfter() => DateTimeOffset.FromUnixTimeMilliseconds((DateTimeOffset.UtcNow + TimeSpan.FromSeconds(50)).ToUnixTimeMilliseconds());

    static Task<long> ByIdIndexes(DriverFixture f) =>
        f.CountAsync("SELECT count(*) FROM pg_class WHERE relname = 'command_by_id' AND relnamespace = 'runwick'::regnamespace");

    static Task<long> FilledTo70(DriverFixture f) =>
        f.CountAsync("""
            SELECT count(*) FROM pg_class WHERE relnamespace = 'runwick'::regnamespace
              AND relname IN ('storage_commands_ownership', 'storage_commands_durable') AND reloptions @> '{fillfactor=70}'
            """);

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Case", "RCPT-02")]
    public async Task The_same_id_under_the_other_retention_class_conflicts_in_both_directions()
    {
        await using var f = await DriverFixture.StartAsync(Ns("rcpt02"));
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        Assert.Equal((0L, 2L), (await ByIdIndexes(f), await FilledTo70(f)));
        var na = NotAfter();

        var p = c.Prepared.Prepare(new PingJob("a"));
        Assert.Equal(StoreStatus.Applied, (await SendAsync(c, p)).Status);
        await c.Dispatcher.DispatchAsync(new PingJob("b"), cancellationToken: Ct);
        var claimId = Guid.CreateVersion7();
        Assert.Equal(StoreStatus.Applied, (await c.ReserveAndBeginAsync(1, commandId: claimId, notAfter: na)).Status);
        var receipts = await f.CountAsync("SELECT count(*) FROM runwick.storage_commands");
        var before = await f.ReadCommittedSnapshot();

        // Durable receipt first, ownership command second.
        var ownership = await c.ReserveAndBeginAsync(1, commandId: p.OperationId.Value, notAfter: na);
        Assert.Equal((StoreStatus.CommandConflict, StoreEffect.ObservedNoEffect), (ownership.Status, ownership.Effect));
        var reserve = await c.ReserveAsync(commandId: p.OperationId.Value, notAfter: na);
        Assert.Equal(StoreStatus.CommandConflict, reserve.Status);

        // Ownership receipt first, durable command second.
        var durable = await SendAsync(c, c.Prepared.Prepare(new PingJob("c")), commandId: claimId, notAfter: na);
        Assert.Equal((StoreStatus.CommandConflict, StoreEffect.ObservedNoEffect), (durable.Status, durable.Effect));

        Assert.Equal(receipts, await f.CountAsync("SELECT count(*) FROM runwick.storage_commands"));
        Assert.Empty(before.DiffTables(await f.ReadCommittedSnapshot()));
    }

    // Rows of the receipt partitions ever updated or deleted, from the server's statistics.
    const string ReceiptRewritesSql = """
        SELECT coalesce(sum(n_tup_upd + n_tup_del), 0)::bigint FROM pg_stat_user_tables
        WHERE schemaname = 'runwick' AND relname IN ('storage_commands_durable', 'storage_commands_ownership')
        """;

    [Fact]
    [Trait("Category", "Contract")]
    [Trait("Case", "RCPT-03")]
    public async Task Adds_claims_and_batch_finishes_write_each_receipt_once_and_never_rewrite_one()
    {
        // 04 Changes (2026-12-05, receipts): R1 is a lock, not a placeholder row, so R4 is the receipt's only write (no
        // insert-then-update, no deferred check), a replayed command writes none, and a FinishMany call writes
        // one receipt for all its finishes.
        await using var f = await DriverFixture.StartAsync(Ns("rcpt03"));
        var c = await f.OpenClient(configure: r => TestJobs.Register(r));
        long before;
        try
        {
            // The client-side registrations (their own runner, which still writes a placeholder) happen before the baseline.
            await c.Dispatcher.DispatchAsync(new PingJob("warm"), cancellationToken: Ct);
            before = await SettledAsync(f, ReceiptRewritesSql, idle: true);

            var p = c.Prepared.Prepare(new PingJob("one"));
            Assert.Equal(StoreStatus.Applied, (await SendAsync(c, p)).Status);
            Assert.True((await SendAsync(c, p)).Replayed);
            await c.Dispatcher.DispatchManyAsync([.. Enumerable.Range(0, 20).Select(n => new BatchDispatchItem(new PingJob("b" + n)))],
                cancellationToken: Ct);
            var claimed = await c.ReserveAndBeginAsync(22);
            Assert.Equal(StoreStatus.Applied, claimed.Status);
            var leases = claimed.Value!.Outcomes.Select(o => o.Begun!.Lease.Handle).ToList();
            Assert.Equal(22, leases.Count);
            var finished = await c.FinishManyAsync([.. leases.Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded))]);
            Assert.All(finished.Value!.Outcomes, o => Assert.Equal(StoreStatus.Applied, o.Status));
        }
        finally
        {
            // The store's backends exit and report their last counters.
            await c.DisposeAsync();
        }

        Assert.Equal(before, await SettledAsync(f, ReceiptRewritesSql));
        Assert.Equal((1L, 0L), (await f.CountAsync("SELECT count(*) FROM runwick.storage_commands WHERE operation = 'FinishMany'"),
            await f.CountAsync("SELECT count(*) FROM runwick.storage_commands WHERE operation = 'Finish'")));
        Assert.Equal(22, await f.CountAsync(FinishReceiptsSql));
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.storage_commands WHERE result IS NULL"));
    }

    /// <summary>The statistic once it stops moving (idle backends flush at most every 10 s).</summary>
    static async Task<long> SettledAsync(DriverFixture f, string sql, bool idle = false)
    {
        if (idle)
        {
            await Task.Delay(TimeSpan.FromSeconds(11), Ct);
        }

        var last = await f.CountAsync(sql);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1500, Ct);
            var now = await f.CountAsync(sql);
            if (now == last)
            {
                return now;
            }

            last = now;
        }

        return last;
    }
}
