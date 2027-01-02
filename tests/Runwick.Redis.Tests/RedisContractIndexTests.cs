using Microsoft.Extensions.DependencyInjection;
using Runwick.Management;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Redis.Store;
using StackExchange.Redis;

namespace Runwick.Redis.Tests;

/// <summary>
/// Stage 5 L3: the per-contract ready set is written in the same dispatch as the lane's ready set, with the same members and scores,
/// and under the tuple the claim reads (name, payload version, profile, profile version).
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "S5-L3")]
[Collection(nameof(RedisServerState))]
public sealed class RedisContractIndexTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_dispatch_adds_the_job_to_its_contracts_ready_set_with_the_lane_score()
    {
        await RedisServer.EnsureMigratedAsync();
        var application = "cidx_" + Guid.NewGuid().ToString("N")[..8];
        var services = new ServiceCollection();
        services.AddRunwick(r =>
        {
            r.Application(application);
            TestJobs.Register(r);
            r.UseRedis(RedisServer.Configuration);
        });
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<Hosting.RunwickRuntime>().EnsureReadyAsync(Ct);
        try
        {
            var dispatcher = provider.GetRequiredService<IPreparedJobDispatcher>();
            for (var i = 0; i < 5; i++)
            {
                await dispatcher.DispatchAsync(dispatcher.Prepare(new PingJob("cidx" + i)), Ct);
            }

            await using var mux = await ConnectionMultiplexer.ConnectAsync(RedisServer.Configuration);
            var db = mux.GetDatabase();
            var prefix = RedisServer.Key(application, "");
            var server = mux.GetServers()[0];
            var lanes = server.Keys(db.Database, prefix + "ready:*").Select(k => (string)k!).ToArray();
            var lane = Assert.Single(lanes);
            var indexes = server.Keys(db.Database, prefix + "cand:*").Select(k => (string)k!).ToArray();
            var index = Assert.Single(indexes);
            var laneEntries = (await db.SortedSetRangeByRankWithScoresAsync(lane)).Select(e => (e.Element.ToString(), e.Score)).ToArray();
            var indexEntries = (await db.SortedSetRangeByRankWithScoresAsync(index)).Select(e => (e.Element.ToString(), e.Score)).ToArray();
            Assert.Equal(5, laneEntries.Length);
            Assert.Equal(laneEntries, indexEntries);
            Assert.StartsWith(prefix + "cand:" + lane[(prefix + "ready:").Length..] + ":", index, StringComparison.Ordinal);
        }
        finally
        {
            await RedisServer.DropApplicationAsync(application);
        }
    }


    /// <summary>The given jobs in the order the lane's ready set serves them (score, then id).</summary>
    static async Task<List<Guid>> PingsInReadyOrderAsync(string application, IReadOnlyCollection<Guid> jobs)
    {
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var lane = await db.SortedSetRangeByRankAsync(RedisServer.Key(application, "ready:default:medium"));
        var wanted = jobs.Select(j => j.ToString("N")).ToHashSet();
        return [.. lane.Select(e => e.ToString()).Where(wanted.Contains).Select(Guid.Parse)];
    }

    [Fact]
    public async Task Every_write_prefix_of_a_dispatch_and_of_an_indexed_claim_recovers_with_the_index_whole()
    {
        var (f, c) = await OpenAsync("cidx6");
        await using var _ = f;
        var store = c.Services.GetRequiredService<RedisStore>();
        await using var pingOnly = await f.OpenClient(configure: r => r.AddJob<PingJob>().Named("test.ping").ToQueue("default"));
        var interrupted = 0;
        for (var n = 1; n <= 20; n++)
        {
            var prepared = c.Prepared.Prepare(new PingJob("w" + n));
            store.Runner.Client.FailAfter = n;
            try
            {
                await c.Prepared.DispatchAsync(prepared, Ct);
            }
            catch (DispatchOutcomeUnknownException)
            {
                interrupted++;
            }
            finally
            {
                store.Runner.Client.FailAfter = 0;
            }

            // The resend recovers a pending intent first and then answers from the receipt.
            var receipt = await c.Prepared.DispatchAsync(prepared, Ct);
            Assert.NotEqual(Guid.Empty, receipt.JobId.Value);
            await AssertIndexEqualsReadyAsync(c.Application);

            var command = Guid.CreateVersion7();
            var notAfter = DateTimeOffset.UtcNow.AddSeconds(30);
            store.Runner.Client.FailAfter = n;
            try
            {
                await pingOnly.ReserveAndBeginAsync(1, commandId: command, notAfter: notAfter);
            }
            catch (StoreOutcomeUnknownException)
            {
                interrupted++;
            }
            finally
            {
                store.Runner.Client.FailAfter = 0;
            }

            var again = await pingOnly.ReserveAndBeginAsync(1, commandId: command, notAfter: notAfter);
            Assert.Equal(StoreStatus.Applied, again.Status);
            await AssertIndexEqualsReadyAsync(c.Application);
        }

        Assert.True(interrupted > 10, $"only {interrupted} interrupted calls");
    }

    sealed class Tag<T>;

    sealed class Root;

    sealed record LimitJob<T>(string Id) : IQueueJob;

    /// <summary>
    /// One 100-item batch over 50 job types: before the contract index was grouped per contract it touched 309 keys, past the
    /// 256-key limit, and was refused. Types are made from one generic job nested to a different depth each (no library change).
    /// </summary>
    [Fact]
    public async Task A_batch_of_100_items_over_50_job_types_is_accepted_and_the_index_matches_the_ready_set()
    {
        var types = new Type[50];
        var tag = typeof(Root);
        for (var i = 0; i < types.Length; i++)
        {
            types[i] = typeof(LimitJob<>).MakeGenericType(tag);
            tag = typeof(Tag<>).MakeGenericType(tag);
        }

        var f = await DriverFixture.StartAsync("cidx50_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        await using var _ = f;
        await using var c = await f.OpenClient(configure: r =>
        {
            for (var i = 0; i < types.Length; i++)
            {
                var builder = typeof(RunwickBuilder).GetMethod(nameof(RunwickBuilder.AddJob))!.MakeGenericMethod(types[i]).Invoke(r, null)!;
                builder = builder.GetType().GetMethod("Named")!.Invoke(builder, ["limit." + i])!;
                builder.GetType().GetMethod("ToQueue")!.Invoke(builder, ["default"]);
            }
        });
        var items = Enumerable.Range(0, 100)
            .Select(n => new BatchDispatchItem((IQueueJob)Activator.CreateInstance(types[n % types.Length], "b" + n)!))
            .ToArray();
        var receipt = await c.Dispatcher.DispatchManyAsync(items, cancellationToken: Ct);
        Assert.Equal(100, receipt.Items.Count);
        Assert.All(receipt.Items, item => Assert.NotNull(item.Receipt));
        await AssertIndexEqualsReadyAsync(c.Application);
    }

    // ---- the index follows the ready set through every transition

    static readonly ControlActor Actor = new("user:42", "Ada", "host", "test");

    static async Task<(DriverFixture F, TestClient C)> OpenAsync(string name)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        return (f, await f.OpenClient(configure: r => TestJobs.Register(r)));
    }

    /// <summary>Every lane's ready set equals the union of its contract sets, member for member and score for score, and each member sits under its own job's contract.</summary>
    static async Task AssertIndexEqualsReadyAsync(string application)
    {
        var mux = await RedisServer.AdminAsync();
        var db = mux.GetDatabase();
        var server = mux.GetServer(mux.GetEndPoints()[0]);
        var prefix = RxClient.KeyPrefix(application);
        var lanes = new Dictionary<string, SortedSetEntry[]>();
        await foreach (var k in server.KeysAsync(0, prefix + "ready:*"))
        {
            lanes[((string)k!)[(prefix + "ready:").Length..]] = await db.SortedSetRangeByRankWithScoresAsync(k);
        }

        var union = new Dictionary<string, List<(string, double)>>();
        await foreach (var k in server.KeysAsync(0, prefix + "cand:*"))
        {
            var parts = ((string)k!)[(prefix + "cand:").Length..].Split(':', 3);
            var lane = parts[0] + ":" + parts[1];
            var members = await db.SortedSetRangeByRankWithScoresAsync(k);
            Assert.NotEmpty(members); // Redis drops an empty set, so an empty one means a write was left half done
            foreach (var m in members)
            {
                var job = await db.HashGetAsync(prefix + "job:" + m.Element, new RedisValue[] { "name", "pver", "profile", "profver", "queue", "priority", "state" });
                Assert.Equal(parts[2], $"{job[0].ToString().Length}:{job[0]}:{job[1]}:{job[2].ToString().Length}:{job[2]}:{job[3]}"); // printable and length-prefixed: no NUL byte in a key name
                Assert.Equal(lane, $"{job[4]}:{job[5]}");
                Assert.Contains((string?)job[6], new[] { "pending", "retrying" });
            }

            if (!union.TryGetValue(lane, out var list))
            {
                union[lane] = list = [];
            }

            list.AddRange(members.Select(e => (e.Element.ToString(), e.Score)));
        }

        Assert.Equal(lanes.Where(l => l.Value.Length > 0).Select(l => l.Key).Order(), union.Keys.Order());
        foreach (var (lane, entries) in lanes.Where(l => l.Value.Length > 0))
        {
            Assert.Equal(entries.Select(e => (e.Element.ToString(), e.Score)).Order(), union[lane].Order());
        }
    }

    [Fact]
    public async Task The_index_equals_the_ready_set_after_every_kind_of_transition()
    {
        var (f, c) = await OpenAsync("cidx2");
        await using var _ = f;
        var app = c.Application;
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add((await c.Dispatcher.DispatchAsync(new PingJob("p" + i), cancellationToken: Ct)).JobId.Value);
        }

        var keyed = (await c.Dispatcher.DispatchAsync(new KeyedJob("k", "key-1"), cancellationToken: Ct)).JobId.Value;
        await AssertIndexEqualsReadyAsync(app);

        // Lean claim: two jobs leave the ready set and the index together.
        var lean = await c.ReserveAndBeginAsync(2);
        Assert.Equal(StoreStatus.Applied, lean.Status);
        await AssertIndexEqualsReadyAsync(app);

        // Generic claim, then release: the job goes back, with both entries.
        var reserved = await c.ReserveAsync();
        await AssertIndexEqualsReadyAsync(app);
        Assert.Equal(StoreStatus.Applied, (await c.ReleaseAsync(reserved.Value!.Lease.Handle)).Status);
        await AssertIndexEqualsReadyAsync(app);

        // A retryable failure puts the job back as retrying, with a later score.
        var running = lean.Value!.Outcomes[0].Begun is not null ? lean.Value.Outcomes[0] : lean.Value.Outcomes[1];
        Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(running.Reserved!.Lease.Handle, AttemptOutcome.RetryableFailure)).Status);
        await AssertIndexEqualsReadyAsync(app);

        // Success leaves nothing behind.
        var other = lean.Value.Outcomes.Single(o => o.JobId != running.JobId);
        Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(other.Reserved!.Lease.Handle, AttemptOutcome.Succeeded)).Status);
        await AssertIndexEqualsReadyAsync(app);

        // Cancelling a waiting job removes it from both.
        var position = (await c.Services.GetRequiredService<IManagementQueryStore>().GetJobAsync(app, keyed, Ct)).Value!.Job;
        Assert.Equal(StoreStatus.Applied, (await c.Services.GetRequiredService<IJobControlStore>().CancelAsync(c.Command(new CancelRequest(keyed, position.Generation, position.Revision, Actor)), Ct)).Status);
        await AssertIndexEqualsReadyAsync(app);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 12)]
    public async Task Claim_probe_counts_only_pending_jobs_actually_read_outside_the_worker_contracts(bool multiple, int skipped)
    {
        var (f, all) = await OpenAsync("cidx_probe");
        await using var _ = f;
        for (var i = 0; i < 12; i++)
        {
            await all.Dispatcher.DispatchAsync(new KeyedJob("k" + i, "key-" + i), cancellationToken: Ct);
        }

        await using var worker = await f.OpenClient(configure: r =>
        {
            r.AddJob<PingJob>().Named("test.ping").ToQueue("default");
            if (multiple)
            {
                r.AddJob<ResourceJob>().Named("test.resource").ToQueue("default");
            }
        });
        var client = worker.Services.GetRequiredService<RedisStore>().Runner.Client;
        var samples = new List<(int Matched, int Skipped)>();
        client.Timed = (_, _, _, _, _) => { };
        client.Traced = (script, _, reply) =>
        {
            if (script.Name == "reserve_and_begin" && reply.Length >= 16 && (string?)reply[^3] == "scan")
            {
                samples.Add(((int)reply[^2], (int)reply[^1]));
            }
        };

        Assert.Equal(StoreStatus.NoWork, (await worker.ReserveAndBeginAsync(1)).Status);
        var wanted = await all.Dispatcher.DispatchAsync(new PingJob("wanted"), cancellationToken: Ct);
        Assert.Equal(wanted.JobId.Value, Assert.Single((await worker.ReserveAndBeginAsync(1)).Value!.Outcomes).JobId);
        Assert.Equal([(0, skipped), (1, skipped)], samples);
        await AssertIndexEqualsReadyAsync(all.Application);
    }

    [Fact]
    public async Task A_single_contract_claim_takes_the_same_jobs_in_the_same_order_as_a_claim_over_every_contract()
    {
        var (f, all) = await OpenAsync("cidx3");
        await using var _ = f;
        // Waiting jobs of two contracts interleaved, so a claim for one has to pass the other's.
        var pings = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            await all.Dispatcher.DispatchAsync(new KeyedJob("k" + i, "key-" + i), cancellationToken: Ct);
            pings.Add((await all.Dispatcher.DispatchAsync(new PingJob("p" + i), cancellationToken: Ct)).JobId.Value);
        }

        await using var pingOnly = await f.OpenClient(configure: r => r.AddJob<PingJob>().Named("test.ping").ToQueue("default"));
        var order = await PingsInReadyOrderAsync(all.Application, pings); // before anything is claimed
        var mine = await pingOnly.ReserveAndBeginAsync(4);
        Assert.Equal(StoreStatus.Applied, mine.Status);
        var claimed = mine.Value!.Outcomes.Select(o => o.JobId).ToArray();
        Assert.Equal(order.Take(4), claimed);
        await AssertIndexEqualsReadyAsync(all.Application);

        // The generic path, first visit, one contract: the next ping.
        var generic = await pingOnly.ReserveAsync();
        Assert.Equal(order[4], generic.Value!.Position.JobId);
        await AssertIndexEqualsReadyAsync(all.Application);
    }

    [Fact]
    public async Task A_lost_reply_to_an_indexed_claim_resends_to_the_same_jobs_and_the_index_stays_whole()
    {
        var (f, c) = await OpenAsync("cidx4");
        await using var _ = f;
        for (var i = 0; i < 4; i++)
        {
            await c.Dispatcher.DispatchAsync(new PingJob("p" + i), cancellationToken: Ct);
        }

        await using var pingOnly = await f.OpenClient(configure: r => r.AddJob<PingJob>().Named("test.ping").ToQueue("default"));
        var command = Guid.CreateVersion7();
        var notAfter = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30); // a resend carries the same deadline, or it is a different command
        var first = await pingOnly.ReserveAndBeginAsync(3, commandId: command, notAfter: notAfter);
        var again = await pingOnly.ReserveAndBeginAsync(3, commandId: command, notAfter: notAfter);
        Assert.Equal(first.Value!.Outcomes.Select(o => o.JobId), again.Value!.Outcomes.Select(o => o.JobId));
        Assert.True(again.Replayed);
        await AssertIndexEqualsReadyAsync(c.Application);
    }

    [Fact]
    public async Task A_store_at_the_layout_before_the_index_is_refused_rather_than_read()
    {
        var mux = await RedisServer.AdminAsync();
        var server = mux.GetServer(mux.GetEndPoints()[0]);
        const int database = 11;
        await server.FlushDatabaseAsync(database);
        try
        {
            var configuration = RedisServer.Configuration + ",defaultDatabase=" + database;
            await RunwickRedisMigrations.MigrateAsync(configuration);
            await mux.GetDatabase(database).HashSetAsync("rw:store", "layout", "2");
            var refused = await Assert.ThrowsAsync<RedisMigrationException>(() => RunwickRedisMigrations.MigrateAsync(configuration));
            Assert.Equal("schema_validation_failed", refused.Code);
        }
        finally
        {
            await server.FlushDatabaseAsync(database);
        }
    }

    [Fact]
    public async Task A_single_contract_claim_stops_where_the_old_paging_loop_stopped()
    {
        var (f, all) = await OpenAsync("cidx5");
        await using var _ = f;
        // 10 wanted jobs first, then 5,100 of another contract, then 20 more wanted ones past the ~5,000 entries a claim examines.
        var inside = new List<Guid>();
        for (var i = 0; i < 10; i++)
        {
            inside.Add((await all.Dispatcher.DispatchAsync(new PingJob("in" + i), cancellationToken: Ct)).JobId.Value);
        }

        for (var done = 0; done < 5100; done += 100)
        {
            var batch = await all.Dispatcher.DispatchManyAsync(
                [.. Enumerable.Range(done, 100).Select(i => new BatchDispatchItem(new KeyedJob("k" + i, "key-" + i)))], cancellationToken: Ct);
            Assert.Equal(100, batch.Items.Count);
            Assert.All(batch.Items, i => Assert.NotNull(i.Receipt));
        }

        for (var i = 0; i < 20; i++)
        {
            await all.Dispatcher.DispatchAsync(new PingJob("past" + i), cancellationToken: Ct);
        }

        await using var pingOnly = await f.OpenClient(configure: r => r.AddJob<PingJob>().Named("test.ping").ToQueue("default"));
        // Inside the window: the first eight, then the remaining two, in the ready set's order (two dispatches in one millisecond tie on score and order by id).
        var order = await PingsInReadyOrderAsync(all.Application, inside);
        Assert.Equal(order.Take(8), (await pingOnly.ReserveAndBeginAsync(8)).Value!.Outcomes.Select(o => o.JobId));
        Assert.Equal(order.Skip(8), (await pingOnly.ReserveAndBeginAsync(8)).Value!.Outcomes.Select(o => o.JobId));
        // Past the window: the old loop never reaches them, so neither does the index.
        Assert.Equal(StoreStatus.NoWork, (await pingOnly.ReserveAndBeginAsync(8)).Status);
        Assert.Equal(StoreStatus.NoWork, (await pingOnly.ReserveAsync()).Status);
        await AssertIndexEqualsReadyAsync(all.Application);
    }

    [Fact]
    public async Task A_tie_on_the_fence_score_is_cut_by_rank_exactly_as_the_old_loop_cut_it()
    {
        var (f, all) = await OpenAsync("cidx7");
        await using var _ = f;
        // 5,005 other-contract jobs, 20 wanted ones, then 100 more other-contract jobs. A claim of eight examines the first 5,012 entries of the lane,
        // so the window ends inside the run of wanted jobs; seven of them (ranks 5,005 to 5,011) are inside it.
        async Task Dispatch(int from, int count)
        {
            for (var done = 0; done < count; done += 100)
            {
                var n = Math.Min(100, count - done);
                var batch = await all.Dispatcher.DispatchManyAsync(
                    [.. Enumerable.Range(from + done, n).Select(i => new BatchDispatchItem(new KeyedJob("k" + i, "key-" + i)))], cancellationToken: Ct);
                Assert.Equal(n, batch.Items.Count);
                Assert.All(batch.Items, i => Assert.NotNull(i.Receipt));
            }
        }

        await Dispatch(0, 5005);
        var wanted = new List<Guid>();
        for (var i = 0; i < 20; i++)
        {
            wanted.Add((await all.Dispatcher.DispatchAsync(new PingJob("w" + i), cancellationToken: Ct)).JobId.Value);
        }

        await Dispatch(5005, 100);

        // Give every entry of the lane and of the contract sets the same score, so the cut falls on a tie and only the member order decides it.
        var mux = await RedisServer.AdminAsync();
        var db = mux.GetDatabase();
        var server = mux.GetServer(mux.GetEndPoints()[0]);
        var prefix = RxClient.KeyPrefix(all.Application);
        var keys = new List<RedisKey>();
        await foreach (var k in server.KeysAsync(0, prefix + "ready:*"))
        {
            keys.Add(k);
        }

        await foreach (var k in server.KeysAsync(0, prefix + "cand:*"))
        {
            keys.Add(k);
        }

        foreach (var key in keys)
        {
            var members = await db.SortedSetRangeByRankAsync(key);
            foreach (var chunk in members.Chunk(500))
            {
                await db.SortedSetAddAsync(key, [.. chunk.Select(m => new SortedSetEntry(m, 1000))]);
            }
        }

        var lane = await db.SortedSetRangeByRankAsync(prefix + "ready:default:medium");
        var wantedIds = wanted.Select(w => w.ToString("N")).ToHashSet();
        var expected = lane.Take(5012).Select(e => e.ToString()).Where(wantedIds.Contains).Select(Guid.Parse).ToArray();
        Assert.Equal(7, expected.Length);

        await using var pingOnly = await f.OpenClient(configure: r => r.AddJob<PingJob>().Named("test.ping").ToQueue("default"));
        var claimed = await pingOnly.ReserveAndBeginAsync(8);
        Assert.Equal(StoreStatus.Applied, claimed.Status);
        Assert.Equal(expected, claimed.Value!.Outcomes.Select(o => o.JobId));
        await AssertIndexEqualsReadyAsync(all.Application);
    }

    [Fact]
    public async Task A_lease_that_expires_is_reclaimed_back_into_the_ready_set_and_the_index_with_the_new_score()
    {
        var (f, c) = await OpenAsync("cidx8");
        await using var _ = f;
        var job = (await c.Dispatcher.DispatchAsync(new PingJob("lease"), cancellationToken: Ct)).JobId.Value;
        var claimed = await c.ReserveAndBeginAsync(1, lease: TimeSpan.FromSeconds(1));
        Assert.Equal(StoreStatus.Applied, claimed.Status);
        await AssertIndexEqualsReadyAsync(c.Application); // claimed: in neither set

        await Task.Delay(2300, Ct);
        var expired = Assert.Single(await c.Driver.ListExpiredLeasesAsync(c.Application, 10, Ct));
        Assert.Equal(job, expired.JobId);
        Assert.Equal(StoreStatus.Applied, (await c.RecoverAsync(expired)).Status);
        await AssertIndexEqualsReadyAsync(c.Application);

        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var lane = await db.SortedSetRangeByRankWithScoresAsync(RedisServer.Key(c.Application, "ready:default:medium"));
        Assert.Equal(job.ToString("N"), Assert.Single(lane).Element.ToString()); // back in the ready set, and the index equals it (asserted above)
    }
}
