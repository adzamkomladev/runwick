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
}
