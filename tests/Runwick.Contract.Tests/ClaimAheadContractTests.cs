using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Redis.Store;
using Runwick.Sqlite.Store;
using static Runwick.Contract.Tests.Cx;

namespace Runwick.Contract.Tests;

/// <summary>
/// Claim ahead (05 §9.8) on the real stores: a pool claims beyond its concurrency but never runs more handlers than its concurrency, every
/// job runs once, a lost claim reply replays, and the jobs a worker holds waiting are recovered when it dies and never start once fenced.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "PF2-CA")]
[Collection(nameof(RedisServerWideCollection))]
public sealed class ClaimAheadContractTests
{
    public static TheoryData<StoreKind> Kinds => CoreContractTests.Kinds;

    /// <summary>The fault cases need a double in front of the store, which exists for SQLite and Redis.</summary>
    public static TheoryData<StoreKind> DoubleKinds => new() { StoreKind.Sqlite, StoreKind.Redis };

    static WorkerHost Host(DriverFixture f, int concurrency, Action<WorkerOptions>? options, Action<BatchStoreDouble>? made = null) =>
        WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, concurrency, options: options, overrides: made is null ? null : (Action<IServiceCollection>)(
            s => s.AddSingleton<IRunwickStore>(sp =>
            {
                var store = new BatchStoreDouble(f.Kind == StoreKind.Sqlite ? sp.GetRequiredService<SqliteStore>() : sp.GetRequiredService<RedisStore>());
                made(store);
                return store;
            })));

    static Task DispatchAsync(WorkerHost w, int jobs) =>
        w.Dispatcher.DispatchManyAsync([.. Enumerable.Range(0, jobs).Select(n => new BatchDispatchItem(new WorkJob("j" + n)))]);

    static async Task<int> SucceededAsync(DriverFixture f) => (await Model(f)).Jobs.Count(j => j.State == "succeeded");

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "CA-01")]
    public async Task Claims_beyond_concurrency_but_never_runs_more_handlers_than_it(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("caa"), kind);
        await using var w = Host(f, 4, o => o.ClaimAhead = 4);
        int running = 0, maxRunning = 0, maxHeld = 0;
        w.Script.Default = async (_, _, _) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref maxRunning, now);
            await Task.Delay(20, CancellationToken.None);
            Interlocked.Decrement(ref running);
        };
        w.Engine.Pools.Single().Gate.OutstandingChanged += n => InterlockedMax(ref maxHeld, n);
        await DispatchAsync(w, 60);
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => SucceededAsync(f).Result == 60, TimeSpan.FromSeconds(120), "all 60 jobs settled");

        Assert.InRange(maxRunning, 1, 4);
        Assert.InRange(maxHeld, 5, 8);
        Assert.Equal(60, w.Script.Invocations.Count);
        Assert.All(w.Script.Invocations.GroupBy(i => i.JobKey), g => Assert.Single(g));
        Assert.Empty(await History(f));
        await w.StopAsync();
        Assert.Equal(0, w.Engine.Pools.Single().Gate.Outstanding);
    }

    [Theory]
    [MemberData(nameof(DoubleKinds))]
    [Trait("Case", "CA-02")]
    public async Task A_lost_claim_reply_replays_and_every_job_runs_once(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("cab"), kind);
        BatchStoreDouble? store = null;
        await using var w = Host(f, 2, o => o.ClaimAhead = 4, s =>
        {
            store = s;
            s.LoseNextReserveAndBegin();
        });
        await DispatchAsync(w, 24);
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => SucceededAsync(f).Result == 24, TimeSpan.FromSeconds(120), "all 24 jobs settled");

        Assert.Equal(1, store!.RepliesLost);
        Assert.Equal(24, w.Script.Invocations.Count);
        Assert.All(w.Script.Invocations.GroupBy(i => i.JobKey), g => Assert.Single(g));
        var model = await Model(f);
        Assert.All(model.Jobs, j => Assert.Single(model.AttemptsOf(j.JobId)));
        Assert.Empty(await History(f));
    }

    [Theory]
    [MemberData(nameof(DoubleKinds))]
    [Trait("Case", "CA-03")]
    public async Task Waiting_jobs_of_a_dead_worker_are_recovered_and_never_start_once_fenced(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("cac"), kind);
        BatchStoreDouble? store = null;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = 6;
        await using var dead = Host(f, 2, o => o.ClaimAhead = 4, s => store = s);
        dead.Script.Default = (_, _, _) => release.Task;
        await DispatchAsync(dead, jobs);
        await dead.StartAsync();

        // Two handlers run and four claimed jobs wait for a run slot; then the worker is cut off from the store, as if it had died.
        var pool = dead.Engine.Pools.Single();
        await WorkerHost.WaitUntil(() => pool.Gate.Outstanding == jobs && dead.Script.Invocations.Count == 2, TimeSpan.FromSeconds(60), "2 running, 4 waiting");
        store!.Frozen = true;
        store.HoldFinishes = true;

        // Another worker finds every lease expired, the waiting ones included, recovers the jobs and runs them.
        await using var survivor = Host(f, 4, null);
        await survivor.StartAsync();
        await WorkerHost.WaitUntil(() => SucceededAsync(f).Result == jobs, TimeSpan.FromSeconds(180), "every job recovered and settled");
        Assert.Equal(jobs, survivor.Script.Invocations.Count);

        // The dead worker comes back: by now every entry of it has lost authority (its renewals never answered). Its running handlers
        // return, and its waiting jobs never start although run slots are now free; nothing it sends changes the settled jobs (fenced).
        store.Frozen = false;
        store.HoldFinishes = false;
        release.SetResult();
        await WorkerHost.WaitUntil(() => pool.Gate.Outstanding == 0, TimeSpan.FromSeconds(60), "the dead worker retired every entry");
        Assert.Equal(2, dead.Script.Invocations.Count);
        Assert.Equal(jobs, await SucceededAsync(f));
        var model = await Model(f);
        Assert.All(model.Jobs, j => Assert.True(model.AttemptsOf(j.JobId).Count() >= 2, "the dead worker's attempt was never finished"));
        Assert.Empty(await History(f));
    }

    /// <summary>Cancels a job through the store's control command, at its current position.</summary>
    static async Task CancelAsync(DriverFixture f, TestClient c, Guid jobId)
    {
        var row = (await Model(f)).Job(jobId);
        var reply = await ((IJobControlStore)c.Driver).CancelAsync(c.Command(new CancelRequest(jobId, row.Generation, row.Revision, ControlContractTests.Actor)),
            CancellationToken.None);
        Assert.Equal(StoreStatus.Applied, reply.Status);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "CA-04")]
    public async Task A_job_cancelled_while_it_waits_for_a_run_slot_never_starts_and_settles_cancelled(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("cad"), kind);
        var c = await f.OpenClient();
        await using var w = Host(f, 1, o => o.ClaimAhead = 2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.Script.Default = (_, _, _) => release.Task;
        var ids = new Dictionary<string, Guid>();
        foreach (var key in new[] { "j0", "j1", "j2" })
        {
            ids[key] = (await w.DispatchAsync(key)).JobId.Value;
        }

        // One handler runs; the other two jobs are claimed, begun and wait in the worker for its single run slot.
        var pool = w.Engine.Pools.Single();
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => w.Script.Invocations.Count == 1 && Model(f).Result.Jobs.All(j => j.State == "running"), TimeSpan.FromSeconds(60),
            "1 running, 2 waiting");
        await Task.Delay(500);
        var running = w.Script.Invocations.Single().JobKey;
        var waiting = ids.Keys.Where(k => k != running).ToList();
        foreach (var key in waiting)
        {
            await CancelAsync(f, c, ids[key]);
        }

        // The slot frees well before any scheduled renewal would report the cancels.
        release.SetResult();
        await WorkerHost.WaitUntil(() => Model(f).Result.Jobs.All(j => j.State is "succeeded" or "cancelled"), TimeSpan.FromSeconds(60), "all settled");

        Assert.Equal([running], w.Script.Invocations.Select(i => i.JobKey));
        var model = await Model(f);
        Assert.Equal("succeeded", model.Job(ids[running]).State);
        Assert.All(waiting, k => Assert.Equal("cancelled", model.Job(ids[k]).State));
        Assert.Empty(await History(f));
        await w.StopAsync();
        Assert.Equal(0, pool.Gate.Outstanding);
        Assert.Equal(1, pool.Run!.CurrentCount);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Case", "CA-05")]
    public async Task A_cancel_racing_a_freed_run_slot_never_ends_in_success(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("cae"), kind);
        var c = await f.OpenClient();
        await using var w = Host(f, 1, o => o.ClaimAhead = 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenCancelled = false;
        var started = 0;
        w.Script.Default = async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref started) == 1)
            {
                await release.Task;
                return;
            }

            // Only its token ends the second handler: an invocation must be stopped by the cancel, never succeed.
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                tokenCancelled = ct.IsCancellationRequested;
            }
        };
        var ids = new[] { (await w.DispatchAsync("a")).JobId.Value, (await w.DispatchAsync("b")).JobId.Value };
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => w.Script.Invocations.Count == 1 && Model(f).Result.Jobs.All(j => j.State == "running"), TimeSpan.FromSeconds(60),
            "first running, second waiting");
        var secondKey = w.Script.Invocations.Single().JobKey == "a" ? "b" : "a";
        var second = ids[secondKey == "a" ? 0 : 1];
        await Task.Delay(500);

        // The slot frees and the cancel lands at the same moment.
        release.SetResult();
        await CancelAsync(f, c, second);
        await WorkerHost.WaitUntil(() => Model(f).Result.Job(second).State is "cancelled" or "succeeded" or "failed", TimeSpan.FromSeconds(120), "second settled");

        Assert.Equal("cancelled", (await Model(f)).Job(second).State);
        Assert.True(w.Script.InvocationsOf(secondKey) == 0 || tokenCancelled, "the handler started and was not stopped by its token");
        Assert.Empty(await History(f));
        await w.StopAsync();
        Assert.Equal(1, w.Engine.Pools.Single().Run!.CurrentCount);
    }

    static void InterlockedMax(ref int target, int value)
    {
        for (var seen = Volatile.Read(ref target); value > seen; seen = Volatile.Read(ref target))
        {
            if (Interlocked.CompareExchange(ref target, value, seen) == seen)
            {
                return;
            }
        }
    }
}
