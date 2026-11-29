using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Runwick.Harness.Faults;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Sqlite.Store;
using static Runwick.Sqlite.Tests.SqliteClaimPayloadTests;

namespace Runwick.Sqlite.Tests;

/// <summary>
/// Stage 4 S3: an all-plain-success FinishMany batch closed set-based (SqliteOptions.BulkFinish) gives the same replies, receipts, rows and events
/// (in the same order) as the per-item path, from copies of one database at a fixed command time; any other batch takes the per-item path.
/// </summary>
[Trait("Category", "Contract")]
public sealed class SqliteBulkFinishTests
{
    sealed record Run(DriverFixture F, TestClient C, long[] Statements);

    /// <summary>n claimed jobs (a five-minute lease) in a fresh database; the leases in claim order.</summary>
    static async Task<(DriverFixture Seed, List<LeaseHandle> Leases)> SeedClaimedAsync(string name, int n)
    {
        var seed = await SeedAsync(name, n);
        var c = await seed.OpenClient(configure: Register);
        var claimed = await c.ReserveAndBeginAsync(n, lease: TimeSpan.FromMinutes(5));
        Assert.Equal(n, claimed.Value!.Outcomes.Count(o => o.Status == StoreStatus.Applied));
        return (seed, [.. claimed.Value.Outcomes.Select(o => o.Begun!.Lease.Handle)]);
    }

    static async Task<Run> OpenAsync(DriverFixture seed, bool bulk, DateTimeOffset at)
    {
        var f = await CopyAsync(seed);
        var c = await f.OpenClient(configure: Register, application: seed.Application, time: new FakeTimeProvider(at));
        c.Services.GetRequiredService<SqRunner>().Options.BulkFinish = bulk;
        var statements = new long[1];
        await c.Services.GetRequiredService<SqExecutor>().WriteAsync(SqLane.Background, conn =>
        {
            SQLitePCL.raw.sqlite3_profile(conn.Handle, (SQLitePCL.delegate_profile)((_, _, _) => Interlocked.Increment(ref statements[0])), null);
            return true;
        }, Ct);
        return new Run(f, c, statements);
    }

    /// <summary>The finish-touched tables, one sorted line per row (event IDs included, so event order is compared too).</summary>
    static string State(Run run)
    {
        using var conn = Open(run.F.SqlitePath);
        var lines = new List<string>();
        foreach (var table in new[]
        {
            "runwick_jobs", "runwick_job_attempts", "runwick_job_generations", "runwick_queue_events", "runwick_storage_commands",
            "runwick_concurrency_permits", "runwick_dispatch_keys",
        })
        {
            using var cmd = conn.CreateCommand();
            // Opening a client writes its own receipts (fresh command IDs per copy); the finish receipts must match byte for byte.
            cmd.CommandText = table == "runwick_storage_commands" ? $"SELECT * FROM {table} WHERE operation = 'Finish'" : $"SELECT * FROM {table}";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                lines.Add(table + ": " + string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i) switch
                {
                    DBNull => "NULL",
                    byte[] b => Convert.ToHexString(b),
                    var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture),
                })));
            }
        }

        return string.Join("\n", lines.Order(StringComparer.Ordinal));
    }

    static string Reply(StoreReply<FinishedMany> reply) => JsonSerializer.Serialize(new
    {
        reply.Status, reply.Effect, reply.DecidedAt,
        Items = reply.Value?.Outcomes.Select(o => new { o.Status, o.Effect, o.Replayed, o.Error?.Code, o.DecidedAt, o.Value }),
    });

    /// <summary>
    /// The same commands on a per-item copy and a bulk copy of <paramref name="seed"/>: the same reply, rows, receipts and events. Returns the
    /// statements each arm spent on the last command.
    /// </summary>
    static async Task<(long Off, long On, StoreReply<FinishedMany> Reply)> CompareAsync(DriverFixture seed, Func<TestClient, Task> before,
        IReadOnlyList<StoreCommand<FinishRequest>> items, DateTimeOffset at)
    {
        var batch = Guid.CreateVersion7();
        var notAfter = items.Max(i => i.NotAfter);
        var runs = new List<Run>();
        var replies = new List<StoreReply<FinishedMany>>();
        var spent = new List<long>();
        foreach (var bulk in new[] { false, true })
        {
            var run = await OpenAsync(seed, bulk, at);
            await before(run.C);
            var start = run.Statements[0];
            replies.Add(await run.C.FinishManyAsync(items, batch, notAfter));
            spent.Add(run.Statements[0] - start);
            runs.Add(run);
        }

        Assert.Equal(Reply(replies[0]), Reply(replies[1]));
        Assert.Equal(State(runs[0]), State(runs[1]));
        foreach (var run in runs)
        {
            await run.F.DisposeAsync();
        }

        return (spent[0], spent[1], replies[1]);
    }

    static AttemptResourceUsage Usage(int i) => new(1000 + i, 2000 + i, 3000, 4000 + i, 5000 + i, 1);

    static List<StoreCommand<FinishRequest>> Succeed(TestClient c, IEnumerable<LeaseHandle> leases, DateTimeOffset notAfter, bool usage = false) =>
    [
        .. leases.Select((l, i) =>
        {
            var cmd = c.FinishCommand(l, AttemptOutcome.Succeeded, TimeSpan.FromMilliseconds(7 + i), commandId: Guid.CreateVersion7(), notAfter: notAfter);
            return usage ? cmd with { Body = cmd.Body with { Usage = Usage(i) } } : cmd;
        }),
    ];

    [Theory]
    [InlineData(1, false)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public async Task An_all_success_batch_matches_the_per_item_path_with_fewer_statements(int n, bool usage)
    {
        var (seed, leases) = await SeedClaimedAsync("s3ok", n);
        await using var _ = seed;
        var at = DateTimeOffset.UtcNow.AddSeconds(1);
        var c = await seed.OpenClient(configure: Register);
        var (off, on, reply) = await CompareAsync(seed, _ => Task.CompletedTask, Succeed(c, leases, at.AddSeconds(30), usage), at);
        Assert.All(reply.Value!.Outcomes, o => Assert.Equal((StoreStatus.Applied, false), (o.Status, o.Replayed)));
        Assert.True(on < off, $"bulk {on} vs per-item {off} statements for {n}");
        TestContext.Current.TestOutputHelper?.WriteLine($"S3 n={n} usage={usage}: per-item {off}, bulk {on} statements");
    }

    [Theory]
    [InlineData("stale", 1)]
    [InlineData("failure", 0)]
    [InlineData("retry", 0)]
    [InlineData("replay", 1)]
    public async Task A_batch_with_one_other_item_takes_the_per_item_path_before_any_write(string kind, int extraRead)
    {
        var (seed, leases) = await SeedClaimedAsync("s3mixed", 8);
        await using var _ = seed;
        var at = DateTimeOffset.UtcNow.AddSeconds(1);
        var c = await seed.OpenClient(configure: Register);
        var items = Succeed(c, leases, at.AddSeconds(30));
        var odd = items[3];
        items[3] = kind switch
        {
            "stale" => odd with { Body = odd.Body with { Lease = odd.Body.Lease with { OwnershipToken = Guid.NewGuid() } } },
            "failure" => odd with { Body = odd.Body with { Outcome = AttemptOutcome.PermanentFailure, Error = new AttemptError("boom", "System.Exception", "it broke", null) } },
            "retry" => odd with { Body = odd.Body with { Outcome = AttemptOutcome.RetryableFailure, RequestedRetryDelay = TimeSpan.FromSeconds(2) } },
            _ => odd,
        };
        Func<TestClient, Task> before = kind == "replay" ? async run => Assert.Equal(StoreStatus.Applied, (await run.FinishAsync(odd)).Status) : _ => Task.CompletedTask;

        var (off, on, reply) = await CompareAsync(seed, before, items, at);
        Assert.Equal(kind == "stale" ? StoreStatus.StaleLease : StoreStatus.Applied, reply.Value!.Outcomes[3].Status);
        Assert.Equal(kind == "replay", reply.Value.Outcomes[3].Replayed);
        Assert.Equal(7, reply.Value.Outcomes.Where((_, i) => i != 3).Count(o => o.Status == StoreStatus.Applied && !o.Replayed));
        // The bulk check adds at most its one read; the batch then went item by item.
        Assert.Equal(off + extraRead, on);
    }

    [Fact]
    public async Task A_replay_after_a_lost_bulk_reply_matches_the_per_item_path()
    {
        var (seed, leases) = await SeedClaimedAsync("s3lost", IFinishManyStore.MaxItems);
        await using var _ = seed;
        var at = DateTimeOffset.UtcNow.AddSeconds(1);
        var c = await seed.OpenClient(configure: Register);
        var items = Succeed(c, leases, at.AddSeconds(30), usage: true);
        var (batch, notAfter) = (Guid.CreateVersion7(), at.AddSeconds(30));

        var control = await OpenAsync(seed, false, at);
        var bulk = await OpenAsync(seed, true, at);
        var fresh = await control.C.FinishManyAsync(items, batch, notAfter);
        bulk.F.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(batch));
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => bulk.C.FinishManyAsync(items, batch, notAfter));
        var viaBulk = await bulk.C.FinishManyAsync(items, batch, notAfter);
        bulk.C.Services.GetRequiredService<SqRunner>().Options.BulkFinish = false;
        var viaEach = await bulk.C.FinishManyAsync(items, batch, notAfter);

        foreach (var replay in new[] { viaBulk, viaEach })
        {
            Assert.All(replay.Value!.Outcomes, o => Assert.True(o.Replayed));
            Assert.Equal(fresh.Value!.Outcomes.Select(o => (o.Status, o.DecidedAt, o.Value)), replay.Value.Outcomes.Select(o => (o.Status, o.DecidedAt, o.Value)));
        }

        Assert.Equal(State(control), State(bulk));
        await control.F.DisposeAsync();
        await bulk.F.DisposeAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_fault_mid_batch_rolls_everything_back_and_a_retry_matches_the_per_item_path(int step)
    {
        var (seed, leases) = await SeedClaimedAsync("s3crash", 8);
        await using var _ = seed;
        var at = DateTimeOffset.UtcNow.AddSeconds(1);
        var c = await seed.OpenClient(configure: Register);
        var items = Succeed(c, leases, at.AddSeconds(30));
        var (batch, notAfter) = (Guid.CreateVersion7(), at.AddSeconds(30));

        var runs = new List<Run>();
        var replies = new List<StoreReply<FinishedMany>>();
        foreach (var bulk in new[] { false, true })
        {
            var run = await OpenAsync(seed, bulk, at);
            var untouched = State(run);
            run.F.ArmFault(FaultPoint.AfterMutation, FaultSpec.Throw(), new FaultTarget { CommandId = batch, Step = step });
            await Assert.ThrowsAsync<StoreNotAppliedException>(() => run.C.FinishManyAsync(items, batch, notAfter));
            Assert.Equal(untouched, State(run));
            replies.Add(await run.C.FinishManyAsync(items, batch, notAfter));
            runs.Add(run);
        }

        Assert.All(replies[1].Value!.Outcomes, o => Assert.Equal((StoreStatus.Applied, false), (o.Status, o.Replayed)));
        Assert.Equal(Reply(replies[0]), Reply(replies[1]));
        Assert.Equal(State(runs[0]), State(runs[1]));
        foreach (var run in runs)
        {
            await run.F.DisposeAsync();
        }
    }
}
