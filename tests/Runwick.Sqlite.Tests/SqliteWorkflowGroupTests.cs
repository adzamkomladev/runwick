using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Faults;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Protocol;
using Runwick.Sqlite.Store;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Sqlite.Tests;

/// <summary>
/// Settlement-lane workflow writes of different calls share one commit on SQLite (24 §15.2, WF22 B): each keeps its own savepoint,
/// fence and answer, nobody is answered before the commit, an unknown commit outcome is reported per write under its attempt (a step
/// checkpoint resolves it by checking for itself), and a running owner's abandon poll takes no writer slot.
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF22")]
public sealed class SqliteWorkflowGroupTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly Dictionary<string, string> None = [];

    static SavedStep Step(string id) => new(id, 0, "step", "charge", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);

    static StepAttempt[] Attempts => [new(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded", null)];

    static Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);

    /// <summary>Starts a run and reserves its start activation as a worker would (the host's engine is not started).</summary>
    static async Task<(Guid Run, Guid Job, Guid Attempt)> TakeAsync(DriverFixture f, WorkerHost w, TestClient c, int n, WorkflowStartOptions? options = null)
    {
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never", n), options)).RunId;
        var taken = await WorkflowLeases.TakeActivationAsync(c, w, TimeSpan.FromMinutes(2));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND activation_job = @j",
            ("r", run.Value), ("j", taken.Handle.JobId)));
        return (run.Value, taken.Handle.JobId, taken.Handle.AttemptId);
    }

    static async Task<(Guid Run, Guid Job, Guid Attempt)> ClaimedAsync(DriverFixture f, WorkerHost w, TestClient c, int n, WorkflowStartOptions? options = null)
    {
        var r = await TakeAsync(f, w, c, n, options);
        Assert.NotNull(await Store(w).ClaimAsync(r.Run, 1, null, r.Job, r.Attempt, (_, _) => true, Ct));
        return r;
    }

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    /// <summary>
    /// Holds the writer thread until <paramref name="queue"/> has run, so every call it makes waits in the writer queue. Each store
    /// call reaches the queue before it returns its task (the store is ready and the settlement lane has permits), so the writer then
    /// takes them, in call order, as one group.
    /// </summary>
    static async Task<T> QueueBehindWriterAsync<T>(WorkerHost w, Func<T> queue)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var held = w.Services.GetRequiredService<SqExecutor>().WriteAsync(SqLane.Renewal, _ =>
        {
            entered.SetResult();
            release.Wait(TimeSpan.FromSeconds(30));
            return true;
        }, Ct);
        T queued;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            queued = queue();
        }
        finally
        {
            release.Set();
        }

        Assert.True(await held);
        return queued;
    }

    static Task<long> Steps(DriverFixture f, Guid run) => f.CountAsync("SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r", ("r", run));

    static Task<long> Revision(DriverFixture f, Guid run) => f.CountAsync("SELECT revision FROM runwick.wf_runs WHERE run_id = @r", ("r", run));

    static FaultHandle CountWrites(DriverFixture f, Guid attempt) =>
        f.ArmFault(FaultPoint.BeforeFirstMutation, FaultSpec.Sleep(TimeSpan.Zero), FaultTarget.Command(attempt), times: 100);

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-ISOLATION")]
    public async Task Each_write_of_a_group_rolls_back_alone_and_nobody_is_answered_before_the_commit()
    {
        await using var f = await Start("wf_group_iso");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var runner = w.Services.GetRequiredService<SqRunner>();
        var r = new List<(Guid Run, Guid Job, Guid Attempt)>();
        for (var i = 0; i < 5; i++)
        {
            r.Add(await ClaimedAsync(f, w, c, i));
        }

        var revisions = new List<long>();
        foreach (var x in r)
        {
            revisions.Add(await Revision(f, x.Run));
        }

        var jobs = await f.CountAsync("SELECT count(*) FROM runwick.jobs");
        var status = new Dictionary<string, string> { ["status"] = "x" };

        // r1 fails after its fence and step insert succeeded; r2 is not the owner; r3 parks, staging its timer activation, and then
        // fails to stage its completion (no attempt runs here); r4 is held at its fence until the earlier writes have all run.
        f.ArmFault(FaultPoint.AfterMutation, FaultSpec.Throw(), new FaultTarget { CommandId = r[1].Attempt, Step = 2 });
        var hold = f.ArmFault(FaultPoint.AfterMutation, FaultSpec.Barrier, new FaultTarget { CommandId = r[4].Attempt, Step = 1 });
        var commits = runner.Commits;
        var calls = await QueueBehindWriterAsync(w, () => new Task[]
        {
            store.SaveStepAsync(r[0].Run, r[0].Attempt, "s1", Step("s1"), Attempts, status, Ct),
            store.SaveStepAsync(r[1].Run, r[1].Attempt, "s1", Step("s1"), Attempts, status, Ct),
            store.SaveStepAsync(r[2].Run, Guid.NewGuid(), "s1", Step("s1"), Attempts, status, Ct),
            store.ParkAsync(r[3].Run, r[3].Attempt, [new WaitRecord("nap", "sleep", null, DateTimeOffset.UtcNow.AddHours(1), "open", null)], status,
                w.Services, Ct),
            store.SaveStepAsync(r[4].Run, r[4].Attempt, "s1", Step("s1"), Attempts, status, Ct),
        });

        try
        {
            await DriverFixture.WaitAtBarrier(hold);
            Assert.All(calls, call => Assert.False(call.IsCompleted)); // the earlier writes ran, but none is answered yet
            Assert.Equal(0, await Steps(f, r[0].Run)); // and nothing is visible outside the transaction
        }
        finally
        {
            DriverFixture.ReleaseBarrier(hold);
        }

        await calls[0];
        await Assert.ThrowsAsync<InjectedFaultException>(() => calls[1]);
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, (await Assert.ThrowsAsync<WorkflowException>(() => calls[2])).Code);
        await Assert.ThrowsAnyAsync<Exception>(() => calls[3]);
        await calls[4];
        Assert.Equal(commits + 1, runner.Commits);

        // The committed writes are there; every effect of the failed ones is gone, staged jobs included.
        foreach (var i in new[] { 0, 4 })
        {
            Assert.Equal(1, await Steps(f, r[i].Run));
            Assert.Equal(revisions[i] + 1, await Revision(f, r[i].Run));
        }

        foreach (var i in new[] { 1, 2, 3 })
        {
            Assert.Equal(0, await Steps(f, r[i].Run));
            Assert.Equal(revisions[i], await Revision(f, r[i].Run));
            Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.wf_attributes WHERE run_id = @r", ("r", r[i].Run)));
        }

        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.wf_waits WHERE run_id = @r", ("r", r[3].Run)));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND state = 'running'", ("r", r[3].Run)));
        Assert.Equal(jobs, await f.CountAsync("SELECT count(*) FROM runwick.jobs"));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-LOST-REPLY")]
    public async Task A_checkpoint_whose_reply_was_lost_replays_without_writing_again_and_other_writes_report_their_own_attempt()
    {
        await using var f = await Start("wf_group_lost");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var a = await ClaimedAsync(f, w, c, 0);
        var claim = await TakeAsync(f, w, c, 1); // taken, not yet claimed
        var before = await Revision(f, a.Run);

        // Two parallel steps of one attempt share the group: the first's reply is lost after the commit, and the second sets the
        // attribute last. Resolving the first must not write it again (status would go back to "old") nor move the revision.
        var writes = CountWrites(f, a.Attempt);
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, new FaultTarget { CommandId = a.Attempt, Occurrence = 1 });
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(claim.Attempt));
        var (first, second, claimed) = await QueueBehindWriterAsync(w, () => (
            store.SaveStepAsync(a.Run, a.Attempt, "sA", Step("sA"), Attempts, new Dictionary<string, string> { ["status"] = "old" }, Ct),
            store.SaveStepAsync(a.Run, a.Attempt, "sB", Step("sB"), Attempts, new Dictionary<string, string> { ["status"] = "new" }, Ct),
            store.ClaimAsync(claim.Run, 1, null, claim.Job, claim.Attempt, (_, _) => true, Ct)));

        await first;
        await second;
        Assert.Equal(2, writes.Fired); // the two saves; the resolution only read
        Assert.Equal(2, await Steps(f, a.Run));
        Assert.Equal(before + 2, await Revision(f, a.Run));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_attributes WHERE run_id = @r AND name = 'status' AND value = 'new'",
            ("r", a.Run)));

        // A claim is not resolved in place: its caller gets the unknown outcome under its own attempt, and the same attempt's next
        // claim finds the run it already owns (the retake), with the activation recorded once.
        Assert.Equal(claim.Attempt, (await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => claimed)).CommandId);
        Assert.NotNull(await store.ClaimAsync(claim.Run, 1, null, claim.Job, claim.Attempt, (_, _) => true, Ct));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_activations WHERE run_id = @r", ("r", claim.Run)));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-FAILED-COMMIT")]
    public async Task A_failed_shared_commit_writes_the_checkpoint_once_on_resolution_and_reports_the_other_write_under_its_attempt()
    {
        await using var f = await Start("wf_group_failed");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var a = await ClaimedAsync(f, w, c, 0);
        var x = await ClaimedAsync(f, w, c, 1);
        var before = await Revision(f, a.Run);

        // x's wait breaks the shared COMMIT (a deferred foreign key), so nothing of the group commits.
        await f.ExecAsync("""
            CREATE TABLE group_test_parent (id INTEGER PRIMARY KEY);
            CREATE TABLE group_test_child (id INTEGER REFERENCES group_test_parent (id) DEFERRABLE INITIALLY DEFERRED);
            CREATE TRIGGER group_test_commit AFTER INSERT ON runwick_wf_waits WHEN NEW.wait_id = 'poison'
            BEGIN INSERT INTO group_test_child VALUES (1); END;
            """);
        var writes = CountWrites(f, a.Attempt);
        var (save, wait) = await QueueBehindWriterAsync(w, () => (
            store.SaveStepAsync(a.Run, a.Attempt, "s1", Step("s1"), Attempts, None, Ct),
            store.ResolveWaitAsync(x.Run, x.Attempt, [new WaitRecord("poison", "sleep", "nap", DateTimeOffset.UtcNow, "resolved", null)], Ct)));

        await save; // not found by the check, so written once more, alone
        Assert.Equal(2, writes.Fired);
        Assert.Equal(1, await Steps(f, a.Run));
        Assert.Equal(before + 1, await Revision(f, a.Run));
        Assert.Equal(x.Attempt, (await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => wait)).CommandId);
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.wf_waits WHERE run_id = @r", ("r", x.Run)));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-CHECK-FAILS")]
    public async Task When_the_check_of_a_lost_reply_fails_the_outcome_stays_unknown()
    {
        await using var f = await Start("wf_group_check");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var a = await ClaimedAsync(f, w, c, 0);
        var b = await ClaimedAsync(f, w, c, 1);

        // b's reply waits after the commit while another connection takes the write lock; a's reply is lost, and its check then
        // cannot get the lock. The checkpoint committed, so the answer must stay unknown, never "not applied".
        var hold = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.Barrier, FaultTarget.Command(b.Attempt));
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(a.Attempt));
        var (saveB, saveA) = await QueueBehindWriterAsync(w, () => (
            store.SaveStepAsync(b.Run, b.Attempt, "s1", Step("s1"), Attempts, None, Ct),
            store.SaveStepAsync(a.Run, a.Attempt, "s1", Step("s1"), Attempts, None, Ct)));
        using var other = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False");
        other.Open();
        try
        {
            await DriverFixture.WaitAtBarrier(hold);
            SqFile.Exec(other, "BEGIN IMMEDIATE");
            DriverFixture.ReleaseBarrier(hold);
            await saveB;
            var unknown = await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => saveA.WaitAsync(TimeSpan.FromMinutes(2), Ct));
            Assert.Equal(a.Attempt, unknown.CommandId);
        }
        finally
        {
            DriverFixture.ReleaseBarrier(hold);
            if (SqExecutor.InTransaction(other))
            {
                SqFile.Exec(other, "ROLLBACK");
            }
        }

        Assert.Equal(1, await Steps(f, a.Run));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-IDENTITY")]
    public async Task Every_fenced_write_with_a_lost_reply_reports_its_own_attempt()
    {
        await using var f = await Start("wf_group_identity");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var load = await ClaimedAsync(f, w, c, 0);
        var retire = await ClaimedAsync(f, w, c, 1);
        var resolve = await ClaimedAsync(f, w, c, 2);
        foreach (var r in new[] { load, retire, resolve })
        {
            f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(r.Attempt));
        }

        var calls = await QueueBehindWriterAsync(w, () => new Task[]
        {
            store.LoadAsync(load.Run, load.Attempt, Ct),
            store.RetirePendingAsync(retire.Run, retire.Attempt, "none", Ct),
            store.ResolveWaitAsync(resolve.Run, resolve.Attempt, [new WaitRecord("nap", "sleep", "nap", DateTimeOffset.UtcNow, "resolved", null)], Ct),
        });

        Assert.Equal(load.Attempt, (await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => calls[0])).CommandId);
        Assert.Equal(retire.Attempt, (await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => calls[1])).CommandId);
        Assert.Equal(resolve.Attempt, (await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => calls[2])).CommandId);
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_waits WHERE run_id = @r AND wait_id = 'nap'", ("r", resolve.Run)));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-STAGED")]
    public async Task Concurrent_workflows_settle_their_staged_completions_through_shared_commits()
    {
        await using var f = await Start("wf_group_staged");
        var scripts = new SuiteScripts();
        scripts.Scripts["steps"] = async (_, wf, _) =>
        {
            await wf.StepAsync("a", () => Task.FromResult("a"));
            await wf.StepAsync("b", () => Task.FromResult("b"));
            return "done";
        };
        await using var w = Host(f, scripts, concurrency: 16);
        await w.StartAsync();
        var runs = await Task.WhenAll(Enumerable.Range(0, 48).Select(async i => (await Client(w).StartAsync(new SuiteWorkflow("steps", i))).RunId));
        foreach (var run in runs)
        {
            Assert.Equal(WorkflowOutcomeStatus.Completed, (await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long, Ct)).Status);
        }

        Assert.Equal(96, await f.CountAsync("SELECT count(*) FROM runwick.wf_steps"));
        Assert.Equal(48, await f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE state = 'succeeded'"));
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE state <> 'succeeded'"));
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.storage_commands WHERE result IS NULL"));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-ABANDON-READ")]
    public async Task An_abandon_check_reads_without_the_writer_and_a_due_deadline_is_latched_once()
    {
        await using var f = await Start("wf_abandon_read");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var cancelled = await ClaimedAsync(f, w, c, 0);
        var live = await ClaimedAsync(f, w, c, 1);
        Assert.True(await Client(w).CancelAsync(new WorkflowRunId(cancelled.Run)));

        // With the writer held, the poll of a running owner answers from a reader snapshot: the latched reason, or none.
        var (reason, none) = await QueueBehindWriterAsync(w, () =>
        {
            var polls = (store.AbandonReasonAsync(cancelled.Run, Ct), store.AbandonReasonAsync(live.Run, Ct));
            Task.WaitAll([polls.Item1, polls.Item2], TimeSpan.FromSeconds(10));
            return polls;
        });
        Assert.Equal("cancelled", await reason);
        Assert.Null(await none);

        // Due deadlines: concurrent polls latch timed_out once; with a cancel racing them, exactly one reason wins and every poll that
        // saw a reason saw that one.
        var deadline = new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(3) };
        var due = await ClaimedAsync(f, w, c, 2, deadline);
        var raced = await ClaimedAsync(f, w, c, 3, deadline);
        var before = await Revision(f, due.Run);
        await Task.Delay(TimeSpan.FromSeconds(3.5), Ct);

        var polls = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.AbandonReasonAsync(due.Run, Ct)));
        Assert.All(polls, p => Assert.Equal("timed_out", p));
        Assert.Equal(before + 1, await Revision(f, due.Run));

        var racing = Enumerable.Range(0, 8).Select(_ => store.AbandonReasonAsync(raced.Run, Ct)).ToList();
        var cancel = Client(w).CancelAsync(new WorkflowRunId(raced.Run));
        var seen = await Task.WhenAll(racing);
        await cancel;
        var timedOut = await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND abandon_reason = 'timed_out'", ("r", raced.Run));
        var cancelledToo = await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND abandon_reason = 'cancelled'", ("r", raced.Run));
        Assert.Equal(1, timedOut + cancelledToo);
        var final = timedOut == 1 ? "timed_out" : "cancelled";
        Assert.All(seen, s => Assert.Equal(final, s));

        // A later cancel never replaces the first reason.
        await Client(w).CancelAsync(new WorkflowRunId(due.Run));
        Assert.Equal("timed_out", await store.AbandonReasonAsync(due.Run, Ct));
    }
}
