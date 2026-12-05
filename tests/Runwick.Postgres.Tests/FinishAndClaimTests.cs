using Runwick.Harness.Engine;
using Runwick.Harness.Faults;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Postgres.Store;
using Runwick.Protocol;
using Runwick.ReferenceModel;
using Runwick.Registration;

namespace Runwick.Postgres.Tests;

/// <summary>A job with a window uniqueness key (one minute).</summary>
public sealed record WindowKeyedJob(string Id, string Key) : IQueueJob;

/// <summary>A job with a job-type rate scope (1,000 per minute).</summary>
public sealed record LooseRatedJob(string Id) : IQueueJob;

/// <summary>
/// FinishAndClaim on PostgreSQL (05 §12.7, 04 §5.4): runwick.finish_and_claim_v1 runs finish_many_v3 and then
/// reserve_and_begin_v3 in one transaction. It serves finishes of jobs without uniqueness keys, concurrency scopes or rate
/// limits and declines every other call before any write, so its lock order cannot cycle.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "PF2-F")]
public sealed class FinishAndClaimTests
{
    static readonly ControlActor Actor = new("user:ops", null, "host", "rates");

    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    static async Task<(DriverFixture F, TestClient C)> OpenAsync(string name, bool rates = false)
    {
        var f = await DriverFixture.StartAsync(Ns(name));
        var c = await f.OpenClient(configure: r =>
        {
            TestJobs.Register(r);
            r.AddJob<WindowKeyedJob>().Named("test.window").ToQueue("default").UniqueWithinWindow(j => j.Key, TimeSpan.FromMinutes(1));
            r.AddJob<LooseRatedJob>().Named("test.loose-rated").ToQueue("default").RollingWindow(1_000, TimeSpan.FromMinutes(1));
        });
        if (rates)
        {
            var reply = await c.Store.ActivateCapabilitiesAsync(
                c.Command(new ActivateCapabilitiesRequest(new Dictionary<string, int> { ["rate_admission"] = 1 }, Actor)), CancellationToken.None);
            Assert.Equal(StoreStatus.Applied, reply.Status);
        }

        return (f, c);
    }

    static async Task PendingAsync(TestClient c, params IQueueJob[] jobs)
    {
        foreach (var job in jobs)
        {
            await c.Dispatcher.DispatchAsync((dynamic)job);
            await Task.Delay(2);
        }
    }

    /// <summary>Dispatches the jobs and claims them all with one ReserveAndBegin; returns the begun leases in dispatch order.</summary>
    static async Task<LeaseHandle[]> RunningAsync(TestClient c, params IQueueJob[] jobs)
    {
        await PendingAsync(c, jobs);
        var claimed = await c.ReserveAndBeginAsync(jobs.Length);
        Assert.Equal(StoreStatus.Applied, claimed.Status);
        Assert.All(claimed.Value!.Outcomes, o => Assert.Equal(StoreStatus.Applied, o.Status));
        return [.. claimed.Value.Outcomes.Select(o => o.Begun!.Lease.Handle)];
    }

    static async Task<StoreSnapshot> ModelAsync(DriverFixture f)
    {
        var model = (await f.ReadCommittedSnapshot()).Model;
        Assert.Empty(SnapshotInvariants.Violations(model));
        return model;
    }

    static Task<long> Receipts(DriverFixture f, params Guid[] ids) => DispatchSupport.CommandReceipts(f, ids);

    // The rows holding those receipts: own rows, and the FinishMany/1 batch receipt holding the finishes (04 Changes 2026-12-05, receipts).
    static Task<long> Transactions(DriverFixture f, params Guid[] ids) =>
        f.CountAsync("""
            SELECT count(DISTINCT xmin::text) FROM runwick.storage_commands AS c
            WHERE c.command_id = ANY (@ids)
               OR (c.operation = 'FinishMany' AND EXISTS (SELECT 1 FROM jsonb_object_keys(c.result -> 'items') AS k WHERE k::uuid = ANY (@ids)))
            """, ("ids", ids));

    [Fact]
    [Trait("Case", "PFC-01")]
    public async Task Each_call_is_one_transaction_holding_every_receipt_and_the_claimed_jobs()
    {
        var (f, c) = await OpenAsync("pfc01");
        await using var _ = f;
        var running = await RunningAsync(c, new PingJob("a"), new PingJob("b"));
        var xmins = new HashSet<string>();
        for (var n = 0; n < 10; n++)
        {
            await PendingAsync(c, new PingJob("n" + n + "a"), new PingJob("n" + n + "b"));
            var finishes = running.Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded)).ToList();
            var claim = c.ClaimCommand(2);
            var reply = await c.FinishAndClaimAsync(finishes, claim);
            Assert.Equal((StoreStatus.Applied, false), (reply.Status, reply.Replayed));
            Assert.All(reply.Value!.Finished!.Outcomes, o => Assert.Equal((StoreStatus.Applied, false), (o.Status, o.Replayed)));
            Assert.Equal(StoreStatus.Applied, reply.Value.Claim.Status);
            running = [.. reply.Value.Claim.Value!.Outcomes.Select(o => o.Begun!.Lease.Handle)];
            Assert.Equal(2, running.Length);

            // The finish receipts, the claim receipt and the claimed jobs were all written by one transaction: one commit.
            var ids = finishes.Select(x => x.CommandId).Append(claim.CommandId).ToArray();
            Assert.Equal((3L, 1L), (await Receipts(f, ids), await Transactions(f, ids)));
            Assert.Equal(1, await f.CountAsync("""
                SELECT count(DISTINCT x) FROM (
                    SELECT xmin::text AS x FROM runwick.storage_commands WHERE command_id = @c
                    UNION ALL SELECT xmin::text FROM runwick.jobs WHERE job_id = ANY (@jobs)) AS t
                """, ("c", claim.CommandId), ("jobs", running.Select(l => l.JobId).ToArray())));
            Assert.True(xmins.Add((await DispatchSupport.TextAsync(f, "SELECT xmin::text FROM runwick.storage_commands WHERE command_id = @c",
                ("c", claim.CommandId))).Single()));
        }

        var model = await ModelAsync(f);
        Assert.Equal(20, model.Jobs.Count(j => j.State == "succeeded"));
        Assert.Equal(2, model.Jobs.Count(j => j.State == "running"));
    }

    [Fact]
    [Trait("Case", "PFC-02")]
    public async Task A_resent_call_replays_the_claim_alone_and_each_command_sent_alone_replays()
    {
        var (f, c) = await OpenAsync("pfc02");
        await using var _ = f;
        var running = await RunningAsync(c, new PingJob("a"), new PingJob("b"));
        await PendingAsync(c, new PingJob("c"), new PingJob("d"));
        var finishes = running.Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded)).ToList();
        var claim = c.ClaimCommand(2);
        var first = await c.FinishAndClaimAsync(finishes, claim);
        Assert.Equal(StoreStatus.Applied, first.Value!.Claim.Status);

        var again = await c.FinishAndClaimAsync(finishes, claim);
        Assert.Equal((StoreStatus.Applied, true), (again.Status, again.Replayed));
        Assert.Null(again.Value!.Finished);
        Assert.True(again.Value.Claim.Replayed);
        Assert.Equal(first.Value.Claim.Value!.Outcomes.Select(o => o.JobId), again.Value.Claim.Value!.Outcomes.Select(o => o.JobId));
        foreach (var finish in finishes)
        {
            var replay = await c.FinishAsync(finish);
            Assert.Equal((StoreStatus.Applied, true), (replay.Status, replay.Replayed));
        }

        var alone = await c.ReserveAndBeginAsync(2, commandId: claim.CommandId, notAfter: claim.NotAfter);
        Assert.Equal((StoreStatus.Applied, true), (alone.Status, alone.Replayed));
        var model = await ModelAsync(f);
        Assert.Equal(["running", "running", "succeeded", "succeeded"], model.Jobs.Select(j => j.State).Order());
    }

    [Fact]
    [Trait("Case", "PFC-03")]
    public async Task With_no_work_or_a_paused_queue_the_finishes_apply_and_no_claim_receipt_is_left()
    {
        var (f, c) = await OpenAsync("pfc03");
        await using var _ = f;
        var running = await RunningAsync(c, new PingJob("a"), new PingJob("b"));
        var second = c.FinishCommand(running[1], AttemptOutcome.Succeeded);

        var noWork = c.ClaimCommand(1);
        var reply = await c.FinishAndClaimAsync([c.FinishCommand(running[0], AttemptOutcome.Succeeded)], noWork);
        Assert.Equal((StoreStatus.Applied, StoreStatus.Applied, StoreStatus.NoWork),
            (reply.Status, reply.Value!.Finished!.Outcomes[0].Status, reply.Value.Claim.Status));
        Assert.Equal(0, await Receipts(f, noWork.CommandId));

        await PendingAsync(c, new PingJob("c"));
        var paused = await c.Store.SetQueueStateAsync(f.Application, "default", true, null, Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30), CancellationToken.None);
        Assert.Equal(StoreStatus.Applied, paused.Status);
        var blocked = c.ClaimCommand(1);
        reply = await c.FinishAndClaimAsync([second], blocked);
        Assert.Equal((StoreStatus.Applied, StoreStatus.QueuePaused), (reply.Value!.Finished!.Outcomes[0].Status, reply.Value.Claim.Status));
        Assert.Equal(0, await Receipts(f, blocked.CommandId));

        // The claim that applied nothing is free to apply later, under the same ID, even when every finish only replays.
        await c.Store.SetQueueStateAsync(f.Application, "default", false, null, Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30), CancellationToken.None);
        reply = await c.FinishAndClaimAsync([second], blocked);
        Assert.True(reply.Value!.Finished!.Outcomes[0].Replayed);
        Assert.Equal(StoreStatus.Applied, reply.Value.Claim.Status);
        Assert.Equal(1, await Receipts(f, blocked.CommandId));
        var model = await ModelAsync(f);
        Assert.Equal(["running", "succeeded", "succeeded"], model.Jobs.Select(j => j.State).Order());
    }

    [Fact]
    [Trait("Case", "PFC-04")]
    public async Task A_finish_half_that_does_not_apply_rolls_back_the_claim_too()
    {
        var (f, c) = await OpenAsync("pfc04");
        await using var _ = f;
        var running = await RunningAsync(c, new PingJob("a"));
        await PendingAsync(c, new PingJob("b"));

        // Every finish is past its NotAfter, so the finish half returns CommandExpired: nothing of the call commits.
        var expired = c.FinishCommand(running[0], AttemptOutcome.Succeeded, notAfter: DateTimeOffset.UtcNow.AddSeconds(-5));
        var claim = c.ClaimCommand(1);
        var reply = await c.FinishAndClaimAsync([expired], claim);
        Assert.Equal((StoreStatus.CommandExpired, StoreEffect.ObservedNoEffect), (reply.Status, reply.Effect));
        Assert.Equal(0, await Receipts(f, expired.CommandId, claim.CommandId));
        Assert.Equal(["pending", "running"], (await ModelAsync(f)).Jobs.Select(j => j.State).Order());

        // The claim's job is still there to claim, by the same command sent alone.
        var alone = await c.ReserveAndBeginAsync(1, commandId: claim.CommandId, notAfter: claim.NotAfter);
        Assert.Equal((StoreStatus.Applied, false), (alone.Status, alone.Replayed));
        Assert.Equal(StoreStatus.Applied, Assert.Single(alone.Value!.Outcomes).Status);
    }

    [Fact]
    [Trait("Category", "Fault")]
    [Trait("Case", "PFC-05")]
    public async Task A_lost_commit_reply_leaves_every_command_to_replay_alone()
    {
        var (f, c) = await OpenAsync("pfc05");
        await using var _ = f;
        var running = await RunningAsync(c, new PingJob("a"), new PingJob("b"));
        await PendingAsync(c, new PingJob("c"));
        var finishes = running.Select(l => c.FinishCommand(l, AttemptOutcome.Succeeded)).ToList();
        var claim = c.ClaimCommand(1);
        var drop = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(claim.CommandId));
        var unknown = await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => c.FinishAndClaimAsync(finishes, claim));
        Assert.Equal(1, drop.Fired);
        Assert.Equal((claim.CommandId, Operations.ReserveAndBegin), (unknown.CommandId, unknown.Operation));

        foreach (var finish in finishes)
        {
            var replay = await c.FinishAsync(finish);
            Assert.Equal((StoreStatus.Applied, true), (replay.Status, replay.Replayed));
        }

        var alone = await c.ReserveAndBeginAsync(1, commandId: claim.CommandId, notAfter: claim.NotAfter);
        Assert.Equal((StoreStatus.Applied, true), (alone.Status, alone.Replayed));
        var model = await ModelAsync(f);
        Assert.Equal(["running", "succeeded", "succeeded"], model.Jobs.Select(j => j.State).Order());
    }

    [Fact]
    [Trait("Category", "Fault")]
    [Trait("Case", "PFC-06")]
    public async Task A_fault_in_the_claim_half_rolls_back_the_finishes_too()
    {
        var (f, c) = await OpenAsync("pfc06");
        await using var _ = f;
        var running = await RunningAsync(c, new PingJob("a"));
        await PendingAsync(c, new PingJob("b"));
        var finish = c.FinishCommand(running[0], AttemptOutcome.Succeeded);
        var claim = c.ClaimCommand(1);

        // The server hook after the claim's first job (AfterMutation step 1) throws: the finish committed nothing either.
        var hook = f.ArmFault(FaultPoint.AfterMutation, FaultSpec.Throw(), new FaultTarget { CommandId = claim.CommandId, Step = 1 });
        await Assert.ThrowsAsync<StoreNotAppliedException>(() => c.FinishAndClaimAsync([finish], claim));
        Assert.Equal(1, hook.Fired);
        Assert.Equal(0, await Receipts(f, finish.CommandId, claim.CommandId));
        Assert.Equal(["pending", "running"], (await ModelAsync(f)).Jobs.Select(j => j.State).Order());

        var again = await c.FinishAndClaimAsync([finish], claim);
        Assert.Equal((StoreStatus.Applied, StoreStatus.Applied), (again.Value!.Finished!.Outcomes[0].Status, again.Value.Claim.Status));
    }

    public static TheoryData<string> Declined => ["scope", "active", "window", "rate"];

    [Theory]
    [MemberData(nameof(Declined))]
    [Trait("Case", "PFC-07")]
    public async Task A_finish_of_a_job_with_a_key_a_scope_or_a_rate_is_declined_and_both_commands_apply_alone(string kind)
    {
        var (f, c) = await OpenAsync("pfc07", rates: kind == "rate");
        await using var _ = f;
        IQueueJob job = kind switch
        {
            "scope" => new ResourceJob("a", "r"),
            "active" => new KeyedJob("a", "k"),
            "window" => new WindowKeyedJob("a", "k"),
            _ => new LooseRatedJob("a"),
        };
        var running = await RunningAsync(c, new PingJob("plain"), job);
        await PendingAsync(c, new PingJob("next"));
        var plain = c.FinishCommand(running[0], AttemptOutcome.Succeeded);
        var finish = c.FinishCommand(running[1], AttemptOutcome.Succeeded);
        var claim = c.ClaimCommand(1);

        // One such job anywhere in the call declines all of it, before any write.
        var reply = await c.FinishAndClaimAsync([plain, finish], claim);
        Assert.Equal((StoreStatus.UnsupportedVersion, StoreEffect.ObservedNoEffect, "combined_call_declined"),
            (reply.Status, reply.Effect, reply.Error!.Code));
        Assert.Equal(0, await Receipts(f, plain.CommandId, finish.CommandId, claim.CommandId));
        Assert.Equal(["pending", "running", "running"], (await ModelAsync(f)).Jobs.Select(j => j.State).Order());

        // What the worker then does: each command alone, and each applies now.
        Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(plain)).Status);
        var alone = await c.FinishAsync(finish);
        Assert.Equal((StoreStatus.Applied, false), (alone.Status, alone.Replayed));
        var claimed = await c.ReserveAndBeginAsync(1, commandId: claim.CommandId, notAfter: claim.NotAfter);
        Assert.Equal((StoreStatus.Applied, false, StoreStatus.Applied), (claimed.Status, claimed.Replayed, Assert.Single(claimed.Value!.Outcomes).Status));
        Assert.Equal(["running", "succeeded", "succeeded"], (await ModelAsync(f)).Jobs.Select(j => j.State).Order());
    }

    [Fact]
    [Trait("Case", "PFC-08")]
    public async Task A_call_that_is_not_valid_is_refused_before_any_write()
    {
        var (f, c) = await OpenAsync("pfc08");
        await using var _ = f;
        var running = await RunningAsync(c, new PingJob("a"));
        await PendingAsync(c, new PingJob("b"));
        var finish = c.FinishCommand(running[0], AttemptOutcome.Succeeded);
        var claim = c.ClaimCommand(1);
        Assert.Equal(StoreStatus.InvalidRequest, (await c.FinishAndClaimAsync([finish, finish], claim)).Status);
        Assert.Equal(StoreStatus.InvalidRequest, (await c.FinishAndClaimAsync([], claim)).Status);
        Assert.Equal(StoreStatus.InvalidRequest, (await c.FinishAndClaimAsync([finish], c.ClaimCommand(1, commandId: finish.CommandId))).Status);
        Assert.Equal(["pending", "running"], (await ModelAsync(f)).Jobs.Select(j => j.State).Order());
    }

    /// <summary>
    /// The lock-order argument of 04 §5.4 under load: two clients finish plain jobs in combined calls whose claims take keyed and
    /// scoped jobs (ranks 6 and 7 after the finished jobs), each claim is resent alone at the same time as the combined call that
    /// carries it (both want the claim receipt after the finished jobs), and a third task pauses and resumes the queue (the
    /// queue-control row, exclusively). A cycle would show as a deadlock the runner retried.
    /// </summary>
    [Fact]
    [Trait("Category", "Fault")]
    [Trait("Case", "PFC-09")]
    public async Task Combined_calls_racing_claim_resends_and_queue_pauses_never_deadlock()
    {
        var (f, c1) = await OpenAsync("pfc09");
        await using var _ = f;
        var c2 = await f.OpenClient(configure: r => TestJobs.Register(r));
        const int plain = 300;
        const int other = 120;
        var jobs = new List<IQueueJob>();
        for (var i = 0; i < plain + other; i++)
        {
            jobs.Add(i < plain ? new PingJob("p" + i) : i % 2 == 0 ? new ResourceJob("s" + i, "r" + (i % 5)) : new KeyedJob("k" + i, "key" + i));
        }

        await c1.Dispatcher.DispatchManyAsync([.. jobs.OrderBy(_ => Random.Shared.Next()).Select(j => new BatchDispatchItem(j))]);
        var deadlocksBefore = await f.CountAsync("SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var done = 0;
        var combined = 0L;

        async Task WorkAsync(TestClient c)
        {
            var held = new List<(LeaseHandle Lease, bool Plain)>();
            var round = 0;
            while (Volatile.Read(ref done) == 0)
            {
                stop.Token.ThrowIfCancellationRequested();
                round++;
                var others = held.Where(h => !h.Plain).ToList();
                await Task.WhenAll(others.Select(async h => Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(h.Lease, AttemptOutcome.Succeeded)).Status)));
                var finishes = held.Where(h => h.Plain).Select(h => c.FinishCommand(h.Lease, AttemptOutcome.Succeeded)).ToList();
                held.Clear();
                var claim = c.ClaimCommand(4);
                var replies = new List<StoreReply<ClaimedJobs>>();
                if (finishes.Count == 0)
                {
                    replies.Add(await c.ReserveAndBeginAsync(4, commandId: claim.CommandId, notAfter: claim.NotAfter));
                }
                else
                {
                    Interlocked.Increment(ref combined);
                    var call = c.FinishAndClaimAsync(finishes, claim);
                    var resend = round % 2 == 0 ? c.ReserveAndBeginAsync(4, commandId: claim.CommandId, notAfter: claim.NotAfter) : null;
                    var reply = await call;
                    Assert.Equal(StoreStatus.Applied, reply.Status);
                    replies.Add(reply.Value!.Claim);
                    if (resend is not null)
                    {
                        replies.Add(await resend);
                    }

                    if (reply.Value.Finished is null)
                    {
                        // The resend won the claim receipt: the finishes resolve alone from their own receipts.
                        foreach (var finish in finishes)
                        {
                            Assert.Equal(StoreStatus.Applied, (await c.FinishAsync(finish)).Status);
                        }
                    }
                    else
                    {
                        Assert.All(reply.Value.Finished.Outcomes, o => Assert.Equal(StoreStatus.Applied, o.Status));
                    }
                }

                held.AddRange(replies.Where(r => r.Status == StoreStatus.Applied)
                    .SelectMany(r => r.Value!.Outcomes).Where(o => o.Begun is not null).DistinctBy(o => o.JobId)
                    .Select(o => (o.Begun!.Lease.Handle, o.Reserved!.Contract.Name == "test.ping")));
            }
        }

        async Task PauseAsync()
        {
            var paused = false;
            while (Volatile.Read(ref done) == 0 && !stop.IsCancellationRequested)
            {
                paused = !paused;
                await c1.Store.SetQueueStateAsync(f.Application, "default", paused, null, Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30), CancellationToken.None);
                await Task.Delay(paused ? 5 : 25);
            }

            await c1.Store.SetQueueStateAsync(f.Application, "default", false, null, Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30), CancellationToken.None);
        }

        async Task WatchAsync()
        {
            while (Volatile.Read(ref done) == 0 && await f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE state <> 'succeeded'") > 0)
            {
                stop.Token.ThrowIfCancellationRequested();
                await Task.Delay(100);
            }

            Volatile.Write(ref done, 1);
        }

        // A failing task ends the others, so a failure is reported instead of a hang.
        async Task EndAllOnFailure(Task t)
        {
            try
            {
                await t;
            }
            catch
            {
                Volatile.Write(ref done, 1);
                throw;
            }
        }

        var workers = new[] { WorkAsync(c1), WorkAsync(c2), PauseAsync(), WatchAsync() }.Select(EndAllOnFailure).ToArray();
        await Task.WhenAll(workers);

        Assert.True(Interlocked.Read(ref combined) > 50, $"only {combined} combined calls");
        Assert.Equal((0L, 0L), (ContractDeadlocks(c1), ContractDeadlocks(c2)));
        Assert.Equal(plain + other, await f.CountAsync(DispatchSupport.FinishReceiptsSql));
        await c1.DisposeAsync(); // closed backends report their statistics
        await c2.DisposeAsync();
        await Task.Delay(500);
        Assert.Equal(deadlocksBefore, await f.CountAsync("SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()"));
        await ModelAsync(f);
    }

    static long ContractDeadlocks(TestClient c) => c.Services.GetService(typeof(PgRunner)) is PgRunner r ? r.Deadlocks : 0;

    /// <summary>
    /// Two workers with the option on, every job with a concurrency scope: the first combined call of each worker is declined,
    /// the worker settles and claims with separate calls from then on, every job settles once and nothing deadlocks.
    /// </summary>
    [Fact]
    [Trait("Category", "Fault")]
    [Trait("Case", "PFC-10")]
    public async Task Two_workers_with_scoped_jobs_and_the_option_on_settle_everything_without_deadlocks()
    {
        await using var f = await DriverFixture.StartAsync(Ns("pfc10"));
        // Buffered finish (on by default for PostgreSQL) gives slots back before the finish, so it leaves none to claim into.
        static void Combined(WorkerOptions o)
        {
            o.UseCombinedFinishClaim();
            o.BufferedFinish = false;
        }

        static void Scoped(JobBuilder<WorkJob> j) => j.PerResource(x => "r" + x.Id[^1], 2);
        await using var w1 = WorkerHost.Create(f.ClientConnectionString("worker1"), f.Application, f.Faults, 8, jobs: Scoped, options: Combined);
        await using var w2 = WorkerHost.Create(f.ClientConnectionString("worker2"), f.Application, f.Faults, 8, jobs: Scoped, options: Combined);
        const int jobs = 2000;
        for (var i = 0; i < jobs; i += 500)
        {
            await w1.Dispatcher.DispatchManyAsync([.. Enumerable.Range(i, 500).Select(n => new BatchDispatchItem(new WorkJob("j" + n)))]);
        }

        var deadlocksBefore = await f.CountAsync("SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()");
        await Task.WhenAll(w1.StartAsync(), w2.StartAsync());
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE state = 'succeeded'").Result == jobs,
            TimeSpan.FromSeconds(240), "every job settled");
        Assert.Equal(jobs, w1.Script.Invocations.Count + w2.Script.Invocations.Count);
        Assert.Equal(jobs, await f.CountAsync(DispatchSupport.FinishReceiptsSql));
        var completions = new[] { w1.Engine.Completion, w2.Engine.Completion };
        Assert.True(completions.Sum(x => Interlocked.Read(ref x.CombinedCalls)) >= 1, "the combined call was never tried");
        Assert.All(completions, x => Assert.Equal(0, Interlocked.Read(ref x.CombinedClaimed)));
        Assert.All(new[] { w1, w2 }, w => Assert.Equal(0, w.Services.GetService(typeof(PgRunner)) is PgRunner r ? r.Deadlocks : 0));
        await w1.DisposeAsync();
        await w2.DisposeAsync();
        await Task.Delay(500);
        Assert.Equal(deadlocksBefore, await f.CountAsync("SELECT deadlocks FROM pg_stat_database WHERE datname = current_database()"));
    }
}
