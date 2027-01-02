using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Faults;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Sqlite.Store;
using Runwick.Workflows;
using static Runwick.Harness.Store.WorkflowSql;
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

    /// <summary>Thrown by <see cref="FakeAttemptScope"/> when it refuses a completion.</summary>
    sealed class CompletionRefusedException() : Exception("The test refused the staged completion.");

    /// <summary>
    /// The attempt scope a park, continue or end of compensation stages its completion through, for store-level calls with no worker
    /// attempt: it stages nothing and answers, or refuses after the write's own staged jobs.
    /// </summary>
    sealed class FakeAttemptScope(bool refuse) : IServiceProvider, ISqliteJobCompletion
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ISqliteJobCompletion) ? this : null;

        public Task<StagedCompletion> CompleteInTransactionAsync(SqliteTransaction transaction, CancellationToken cancellationToken = default) =>
            refuse ? throw new CompletionRefusedException() : Task.FromResult<StagedCompletion>(null!);
    }

    /// <summary>A wait named <c>poison</c> breaks the COMMIT of the transaction that inserts it (a deferred foreign key), nothing else.</summary>
    static Task PoisonWaitsAsync(DriverFixture f) => f.ExecAsync("""
        CREATE TABLE group_test_parent (id INTEGER PRIMARY KEY);
        CREATE TABLE group_test_child (id INTEGER REFERENCES group_test_parent (id) DEFERRABLE INITIALLY DEFERRED);
        CREATE TRIGGER group_test_commit AFTER INSERT ON runwick_wf_waits WHEN NEW.wait_id = 'poison'
        BEGIN INSERT INTO group_test_child VALUES (1); END;
        """);

    static Task ResolvePoisonAsync(IWorkflowStore store, (Guid Run, Guid Job, Guid Attempt) x) =>
        store.ResolveWaitAsync(x.Run, x.Attempt, [new WaitRecord("poison", "sleep", "nap", DateTimeOffset.UtcNow, "resolved", null)], Ct);

    /// <summary>1 when the run's <c>status</c> attribute is <paramref name="value"/>.</summary>
    static Task<long> StatusIs(DriverFixture f, Guid run, string value) =>
        f.CountAsync("SELECT count(*) FROM runwick.wf_attributes WHERE run_id = @r AND name = 'status' AND value = @v", ("r", run), ("v", value));

    static Dictionary<string, string> Status(string value) => new() { ["status"] = value };

    /// <summary>
    /// Counts the workflow store's commits from now on (its post-COMMIT seam). Every workflow-store transaction commits through
    /// CommitWrite, standalone ones as well as groups, so this counts all of them; job-side commits under load, such as lease
    /// renewals, are not counted.
    /// </summary>
    static System.Runtime.CompilerServices.StrongBox<int> CountWorkflowCommits(WorkerHost w)
    {
        var commits = new System.Runtime.CompilerServices.StrongBox<int>();
        w.Services.GetRequiredService<SqliteWorkflowStore>().AfterCommitTest = () => Interlocked.Increment(ref commits.Value);
        return commits;
    }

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
        // its completion is refused (a real staged completion rolled back: see the worker tests below); r4 is held at its fence until the earlier writes have all run.
        f.ArmFault(FaultPoint.AfterMutation, FaultSpec.Throw(), new FaultTarget { CommandId = r[1].Attempt, Step = 2 });
        var hold = f.ArmFault(FaultPoint.AfterMutation, FaultSpec.Barrier, new FaultTarget { CommandId = r[4].Attempt, Step = 1 });
        var commits = CountWorkflowCommits(w);
        var calls = await QueueBehindWriterAsync(w, () => new Task[]
        {
            store.SaveStepAsync(r[0].Run, r[0].Attempt, "s1", Step("s1"), Attempts, status, Ct),
            store.SaveStepAsync(r[1].Run, r[1].Attempt, "s1", Step("s1"), Attempts, status, Ct),
            store.SaveStepAsync(r[2].Run, Guid.NewGuid(), "s1", Step("s1"), Attempts, status, Ct),
            store.ParkAsync(r[3].Run, r[3].Attempt, [new WaitRecord("nap", "sleep", null, DateTimeOffset.UtcNow.AddHours(1), "open", null)], status,
                new FakeAttemptScope(refuse: true), Ct),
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
        await Assert.ThrowsAsync<CompletionRefusedException>(() => calls[3]); // after its timer activation was staged
        await calls[4];
        Assert.Equal(1, commits.Value);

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
    [Trait("Case", "WF22-SQLITE-CLAIM")]
    public async Task Claim_checks_the_live_attempt_and_preserves_pre_claim_eligibility()
    {
        await using var f = await Start("wf_claim");
        await using var w = Host(f, new SuiteScripts());
        var claim = await TakeAsync(f, w, await f.OpenClient(), 0);
        var store = Store(w);
        var before = await Revision(f, claim.Run);
        var eligible = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds();
        await f.ExecAsync("UPDATE runwick_wf_runs SET updated_at = @t WHERE run_id = @r", ("t", eligible), ("r", claim.Run));

        Task<RunSnapshot?> Claim(long seq, Guid attempt) => store.ClaimAsync(claim.Run, seq, null, claim.Job, attempt, (_, _) => true, Ct);
        Assert.Null(await Claim(2, claim.Attempt));
        Assert.Null(await Claim(1, Guid.NewGuid()));
        Assert.Equal(before, await Revision(f, claim.Run));
        var snapshot = await Claim(1, claim.Attempt);
        Assert.NotNull(snapshot?.Activation);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(eligible), snapshot.Activation.EligibleAt);

        await f.ExecAsync("UPDATE runwick_jobs SET lease_expires_at = @t WHERE job_id = @j", ("t", eligible), ("j", claim.Job));
        Assert.Null(await Claim(1, claim.Attempt));
        Assert.Equal(before + 1, await Revision(f, claim.Run));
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
            store.SaveStepAsync(a.Run, a.Attempt, "sA", Step("sA"), Attempts, Status("old"), Ct, attributeSeq: 1),
            store.SaveStepAsync(a.Run, a.Attempt, "sB", Step("sB"), Attempts, Status("new"), Ct, attributeSeq: 2),
            store.ClaimAsync(claim.Run, 1, null, claim.Job, claim.Attempt, (_, _) => true, Ct)));

        await first;
        await second;
        Assert.Equal(2, writes.Fired); // the two saves; the resolution only read
        Assert.Equal(2, await Steps(f, a.Run));
        Assert.Equal(before + 2, await Revision(f, a.Run));
        Assert.Equal(1, await StatusIs(f, a.Run, "new"));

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

        // x's wait breaks the shared COMMIT, so nothing of the group commits.
        await PoisonWaitsAsync(f);
        var writes = CountWrites(f, a.Attempt);
        var (save, wait) = await QueueBehindWriterAsync(w, () => (
            store.SaveStepAsync(a.Run, a.Attempt, "s1", Step("s1"), Attempts, None, Ct),
            ResolvePoisonAsync(store, x)));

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
        var park = await ClaimedAsync(f, w, c, 3);
        var proceed = await ClaimedAsync(f, w, c, 4);
        var compensate = await ClaimedAsync(f, w, c, 5);
        var check = await ClaimedAsync(f, w, c, 6);
        var checkpoint = new StepCheckpoint(check.Run, check.Attempt, "s1", Step("s1"), Attempts, None);
        await store.SaveStepAsync(check.Run, check.Attempt, "s1", Step("s1"), Attempts, None, Ct);
        var successor = w.Services.GetRequiredService<WorkflowRegistry>()
            .NewRun(new SuiteWorkflow("never", 99), w.Services.GetRequiredService<JobRegistry>(), null, null, newestOfName: true).Run;
        (Guid Run, Guid Job, Guid Attempt)[] all = [load, retire, resolve, park, proceed, compensate, check];
        foreach (var r in all)
        {
            f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(r.Attempt));
        }

        var scope = new FakeAttemptScope(refuse: false);
        var calls = await QueueBehindWriterAsync(w, () => new Task[]
        {
            store.LoadAsync(load.Run, load.Attempt, Ct),
            store.RetirePendingAsync(retire.Run, retire.Attempt, "none", Ct),
            store.ResolveWaitAsync(resolve.Run, resolve.Attempt, [new WaitRecord("nap", "sleep", "nap", DateTimeOffset.UtcNow, "resolved", null)], Ct),
            store.ParkAsync(park.Run, park.Attempt, [new WaitRecord("go", "event", "go", null, "open", null)], None, scope, Ct),
            store.ContinueAsync(proceed.Run, proceed.Attempt, successor, None, scope, Ct),
            store.EndCompensationAsync(compensate.Run, compensate.Attempt, null, None, scope, Ct),
            w.Services.GetRequiredService<SqliteWorkflowStore>().CommittedAsync(checkpoint, Ct),
        });

        for (var i = 0; i < all.Length; i++)
        {
            Assert.Equal(all[i].Attempt, (await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => calls[i])).CommandId);
        }

        // Each committed: the reply was lost after the commit.
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_waits WHERE run_id = @r AND wait_id = 'nap'", ("r", resolve.Run)));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND state = 'waiting'", ("r", park.Run)));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND state = 'continued'", ("r", proceed.Run)));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND owner_attempt IS NULL", ("r", compensate.Run)));
    }

    /// <summary>
    /// Starts <paramref name="count"/> workflows whose handlers wait on <paramref name="gate"/>, and waits until every handler runs (each
    /// activation claimed by the host's worker).
    /// </summary>
    static async Task<WorkflowRunId[]> StartGatedAsync(WorkerHost w, SuiteScripts scripts, TaskCompletionSource gate, int count)
    {
        scripts.Scripts["gated"] = async (_, _, _) =>
        {
            await gate.Task;
            return "done";
        };
        await w.StartAsync();
        var runs = await Task.WhenAll(Enumerable.Range(0, count).Select(async i => (await Client(w).StartAsync(new SuiteWorkflow("gated", i))).RunId));
        await WorkerHost.WaitUntil(() => scripts.Count("invoke:gated") == count, Long, "every handler running");
        return runs;
    }

    /// <summary>The suite's worker host (8 slots), with <paramref name="overrides"/> applied after the store's own registrations.</summary>
    static WorkerHost GroupHost(DriverFixture f, SuiteScripts scripts, Action<IServiceCollection> overrides) =>
        WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 8,
            services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>().ConfigureJob<WorkflowActivation>()
                .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(3),
            overrides: overrides);

    /// <summary>Opens the gate while the writer is held and waits until every finish waits in the writer queue.</summary>
    static Task ReleaseFinishesBehindWriterAsync(WorkerHost w, TaskCompletionSource gate, int count) =>
        QueueBehindWriterAsync(w, () =>
        {
            var executor = w.Services.GetRequiredService<SqExecutor>();
            gate.TrySetResult();
            Assert.True(SpinWait.SpinUntil(() => executor.QueuedSharedWrites >= count, TimeSpan.FromSeconds(30)), "the finishes did not queue");
            return true;
        });

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-STAGED")]
    public async Task Finishes_of_several_runs_share_one_commit_and_a_lost_finish_reply_is_settled_by_its_receipt()
    {
        await using var f = await Start("wf_group_staged");
        var scripts = new SuiteScripts();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CountingStore? counting = null;
        await using var w = GroupHost(f, scripts, s =>
        {
            var inner = s.Last(d => d.ServiceType == typeof(IWorkflowStore));
            s.Add(ServiceDescriptor.Singleton<IWorkflowStore>(sp => counting = new CountingStore((IWorkflowStore)inner.ImplementationFactory!(sp), new())));
        });
        var runs = await StartGatedAsync(w, scripts, gate, 4);
        var observed = Interlocked.Read(ref w.Engine.StagedCompletionsObserved);

        // The first reply of the group waits (all four finishes are then durable, or they did not share the commit); the second
        // finish's reply is lost, so its handler fails with an unknown outcome and the worker settles it from the staged receipt.
        var first = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.Barrier, FaultTarget.Op(SqRunner.WorkflowWrite));
        var lost = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Op(SqRunner.WorkflowWrite));
        var commits = CountWorkflowCommits(w);
        await ReleaseFinishesBehindWriterAsync(w, gate, 4);
        try
        {
            await DriverFixture.WaitAtBarrier(first);
            Assert.Equal(1, commits.Value);
            Assert.Equal(4, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE state = 'completed'"));
            Assert.Equal(4, await f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE state = 'succeeded'"));
        }
        finally
        {
            DriverFixture.ReleaseBarrier(first);
        }

        foreach (var run in runs)
        {
            Assert.Equal(WorkflowOutcomeStatus.Completed, (await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long, Ct)).Status);
        }

        // A result read can see all four committed rows before the writer delivers
        // the second reply. Wait for the worker to observe every receipt first.
        await WorkerHost.WaitUntil(() => Interlocked.Read(ref w.Engine.StagedCompletionsObserved) == observed + 4, Long, "staged receipts observed");
        Assert.Equal(1, lost.Fired);

        // The lost reply reached exactly its own attempt as the unknown outcome, carrying that attempt (the write's identity is the
        // activation's attempt); the worker found the receipt applied and kept the late exception as that attempt's diagnostic,
        // published after the observed count moves, so it is waited for.
        var target = Assert.Single(lost.Contexts).CommandId;
        var (caller, error) = Assert.Single(counting!.FinishErrors);
        Assert.Equal(target, caller);
        Assert.Equal(target, Assert.IsType<StoreOutcomeUnknownException>(error).CommandId);
        static bool Late(string d) => d.Contains(nameof(StoreOutcomeUnknownException), StringComparison.Ordinal);
        await WorkerHost.WaitUntil(() => w.Engine.Health().Diagnostics.Any(Late), Long, "the late exception's diagnostic");
        var late = Assert.Single(w.Engine.Health().Diagnostics, Late);
        Assert.Contains($"/{target} ", late, StringComparison.Ordinal);
        Assert.EndsWith("handler threw after a committed staged completion: " + nameof(StoreOutcomeUnknownException), late, StringComparison.Ordinal);
        Assert.Equal(4, scripts.Count("invoke:gated")); // no activation ran again, the lost one included
        Assert.Equal(4, await f.CountAsync("SELECT count(*) FROM runwick.job_attempts WHERE outcome = 'succeeded'"));
        Assert.Equal(4, await f.CountAsync("SELECT count(*) FROM runwick.job_attempts"));
        Assert.Equal(4, await f.CountAsync("SELECT count(*) FROM runwick.storage_commands WHERE operation = 'Finish' AND status = 'Applied'"));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-STAGED-ROLLBACK")]
    public async Task Staged_completions_roll_back_with_a_failed_shared_commit_and_the_activations_run_again()
    {
        await using var f = await Start("wf_group_staged_rb");
        var scripts = new SuiteScripts();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var w = Host(f, scripts, concurrency: 8);
        var runs = await StartGatedAsync(w, scripts, gate, 2);

        // The first run's finish by its current attempt breaks the shared COMMIT (a deferred foreign key); its retry's finish does not.
        await f.ExecAsync("""
            CREATE TABLE group_test_parent (id INTEGER PRIMARY KEY);
            CREATE TABLE group_test_child (id INTEGER REFERENCES group_test_parent (id) DEFERRABLE INITIALLY DEFERRED);
            CREATE TABLE group_test_target (attempt BLOB);
            CREATE TRIGGER group_test_commit AFTER UPDATE ON runwick_wf_runs
            WHEN NEW.state = 'completed' AND OLD.owner_attempt IN (SELECT attempt FROM group_test_target)
            BEGIN INSERT INTO group_test_child VALUES (1); END;
            """);
        await f.ExecAsync("INSERT INTO group_test_target SELECT owner_attempt FROM runwick_wf_runs WHERE run_id = @r", ("r", runs[0].Value));
        await ReleaseFinishesBehindWriterAsync(w, gate, 2);

        // Both finishes had staged their completions; the failed commit rolled them back, so each handler failed with the unknown
        // outcome, the worker found no receipt, and the activation ran again and finished.
        foreach (var run in runs)
        {
            Assert.Equal(WorkflowOutcomeStatus.Completed, (await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long, Ct)).Status);
        }

        Assert.Equal(4, scripts.Count("invoke:gated"));
        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM runwick.job_attempts WHERE outcome = 'retryable_failure'"));
        Assert.Equal(2, await f.CountAsync("""
            SELECT count(*) FROM runwick.job_attempts
            WHERE outcome = 'retryable_failure' AND (error LIKE '%StoreOutcomeUnknownException%' OR error LIKE '%commit_outcome_unknown%')
            """));
        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM runwick.job_attempts WHERE outcome = 'succeeded'"));
        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE state = 'completed'"));
    }

    /// <summary>What <see cref="RefuseFirstAfterStaging"/> saw: its calls and the staged Finish command it refused.</summary>
    sealed class Refusals
    {
        public int Calls;
        public Guid Refused;

        /// <summary>The transactions the first two stagings ran in: the same one when they shared a group.</summary>
        public readonly SqliteTransaction?[] Transactions = new SqliteTransaction?[2];
    }

    /// <summary>The real staged completion of the attempt; the first one staged is then refused, after its Finish was applied in the transaction.</summary>
    sealed class RefuseFirstAfterStaging(ISqliteJobCompletion inner, Refusals refusals) : ISqliteJobCompletion
    {
        public async Task<StagedCompletion> CompleteInTransactionAsync(SqliteTransaction transaction, CancellationToken cancellationToken = default)
        {
            var staged = await inner.CompleteInTransactionAsync(transaction, cancellationToken);
            var call = Interlocked.Increment(ref refusals.Calls);
            if (call <= 2)
            {
                refusals.Transactions[call - 1] = transaction;
            }

            if (call == 1)
            {
                refusals.Refused = staged.CommandId;
                throw new CompletionRefusedException();
            }

            return staged;
        }
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-STAGED-SAVEPOINT")]
    public async Task A_finish_rolled_back_after_staging_its_completion_undoes_it_alone_while_its_sibling_commits()
    {
        await using var f = await Start("wf_group_staged_sp");
        var scripts = new SuiteScripts();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refusals = new Refusals();
        await using var w = GroupHost(f, scripts, s => s.AddScoped<ISqliteJobCompletion>(sp =>
            new RefuseFirstAfterStaging(ActivatorUtilities.CreateInstance<SqliteJobCompletion>(sp, sp), refusals)));
        var runs = await StartGatedAsync(w, scripts, gate, 2);

        // Both finishes share one group. The first stages its real completion (the job's Finish applied in the transaction) and is then
        // refused: its savepoint undoes the run's end and the Finish together, and the sibling's finish commits in the same transaction.
        var first = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.Barrier, FaultTarget.Op(SqRunner.WorkflowWrite));
        var commits = CountWorkflowCommits(w);
        await ReleaseFinishesBehindWriterAsync(w, gate, 2);
        try
        {
            await DriverFixture.WaitAtBarrier(first);
            Assert.Equal(1, commits.Value);
            Assert.Equal(2, w.EventCount("completionStaged"));
            Assert.NotNull(refusals.Transactions[0]);
            Assert.Same(refusals.Transactions[0], refusals.Transactions[1]); // one shared transaction: the refusal rolled back a savepoint only
            Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE state = 'completed'"));
            Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE state = 'succeeded'"));
            Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.storage_commands WHERE operation = 'Finish' AND status = 'Applied'"));
        }
        finally
        {
            DriverFixture.ReleaseBarrier(first);
        }

        // The refused attempt found no receipt, failed with the refusal, and its activation ran again and finished.
        foreach (var run in runs)
        {
            Assert.Equal(WorkflowOutcomeStatus.Completed, (await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long, Ct)).Status);
        }

        Assert.Equal(3, refusals.Calls); // two stagings in the group, then the retry's
        Assert.Equal(3, scripts.Count("invoke:gated"));
        Assert.Equal(1, await f.CountAsync("""
            SELECT count(*) FROM runwick.job_attempts WHERE outcome = 'retryable_failure' AND error LIKE '%CompletionRefusedException%'
            """));
        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM runwick.job_attempts WHERE outcome = 'succeeded'"));

        // Three applied Finish receipts: the sibling's success, the refused attempt's ordinary retryable-failure Finish and the retry's
        // success (two receipts share one outcome, the failure's differs); the refused staged command left no receipt at all.
        var outcomes = await TextAsync(f, """
            SELECT json_extract(result, '$.attemptOutcome') FROM runwick.storage_commands WHERE operation = 'Finish' AND status = 'Applied'
            """);
        Assert.Equal(["retryable_failure", "succeeded", "succeeded"], outcomes.Order(StringComparer.Ordinal).ToArray());
        Assert.NotEqual(Guid.Empty, refusals.Refused);
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.storage_commands WHERE command_id = @c", ("c", refusals.Refused)));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-ATTRIBUTE-ORDER")]
    public async Task A_checkpoint_resolved_after_a_failed_commit_never_replaces_a_newer_attribute_snapshot()
    {
        await using var f = await Start("wf_group_order");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var a = await ClaimedAsync(f, w, c, 0);
        var x = await ClaimedAsync(f, w, c, 1);
        await PoisonWaitsAsync(f);

        // Step A (snapshot 1, status=old) shares a commit that will fail. While that group runs, parallel step B (snapshot 2,
        // status=new) is called and queues ahead of A's check, so B commits first; A's check then finds A missing and writes its
        // rows, but not its older attributes.
        var hold = f.ArmFault(FaultPoint.AfterMutation, FaultSpec.Barrier, new FaultTarget { CommandId = x.Attempt, Step = 1 });
        var (stepA, poison) = await QueueBehindWriterAsync(w, () => (
            store.SaveStepAsync(a.Run, a.Attempt, "sA", Step("sA"), Attempts, Status("old"), Ct, attributeSeq: 1),
            ResolvePoisonAsync(store, x)));
        Task stepB;
        try
        {
            await DriverFixture.WaitAtBarrier(hold);
            stepB = store.SaveStepAsync(a.Run, a.Attempt, "sB", Step("sB"), Attempts, Status("new"), Ct, attributeSeq: 2);
            Assert.Equal(1, w.Services.GetRequiredService<SqExecutor>().QueuedSharedWrites);
        }
        finally
        {
            DriverFixture.ReleaseBarrier(hold);
        }

        await stepA;
        await stepB;
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => poison);
        Assert.Equal(2, await Steps(f, a.Run));
        Assert.Equal(1, await StatusIs(f, a.Run, "new"));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-ATTRIBUTE-ORDER")]
    public async Task A_newer_snapshot_rolled_back_to_its_savepoint_does_not_hide_an_older_recovered_one()
    {
        await using var f = await Start("wf_group_order_rb");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var executor = w.Services.GetRequiredService<SqExecutor>();
        var a = await ClaimedAsync(f, w, c, 0);
        var x = await ClaimedAsync(f, w, c, 1);
        await PoisonWaitsAsync(f);

        // B's attribute row fails after B has marked its snapshot on the run row, so B rolls back to its savepoint, mark included.
        await f.ExecAsync("""
            CREATE TRIGGER group_test_refuse BEFORE INSERT ON runwick_wf_attributes WHEN NEW.value = 'new'
            BEGIN SELECT RAISE(ABORT, 'group test refuses status=new'); END;
            """);

        // A (snapshot 1) shares a commit that fails. B (snapshot 2) queues while that group runs, and a renewal-lane write then holds
        // the writer until A's check has queued too, so B and A's check share the next group, B first.
        var hold = f.ArmFault(FaultPoint.AfterMutation, FaultSpec.Barrier, new FaultTarget { CommandId = x.Attempt, Step = 1 });
        var (stepA, poison) = await QueueBehindWriterAsync(w, () => (
            store.SaveStepAsync(a.Run, a.Attempt, "sA", Step("sA"), Attempts, Status("old"), Ct, attributeSeq: 1),
            ResolvePoisonAsync(store, x)));
        Task stepB;
        Task<bool> paired;
        try
        {
            await DriverFixture.WaitAtBarrier(hold);
            stepB = store.SaveStepAsync(a.Run, a.Attempt, "sB", Step("sB"), Attempts, Status("new"), Ct, attributeSeq: 2);
            paired = executor.WriteAsync(SqLane.Renewal, _ => SpinWait.SpinUntil(() => executor.QueuedSharedWrites >= 2, TimeSpan.FromSeconds(30)), Ct);
        }
        finally
        {
            DriverFixture.ReleaseBarrier(hold);
        }

        Assert.True(await paired, "A's check did not queue behind B");
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => poison);
        await Assert.ThrowsAsync<SqliteException>(() => stepB);
        await stepA;
        Assert.Equal(1, await Steps(f, a.Run));
        Assert.Equal(1, await StatusIs(f, a.Run, "old"));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-ATTRIBUTE-ORDER")]
    public async Task A_snapshot_taken_first_but_saved_after_a_newer_one_keeps_the_newer_attributes()
    {
        await using var f = await Start("wf_group_order_late");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var a = await ClaimedAsync(f, w, c, 0);

        // A took snapshot 1 and was delayed before it reached the store; B took snapshot 2 and committed first.
        await store.SaveStepAsync(a.Run, a.Attempt, "sB", Step("sB"), Attempts, Status("new"), Ct, attributeSeq: 2);
        await store.SaveStepAsync(a.Run, a.Attempt, "sA", Step("sA"), Attempts, Status("old"), Ct, attributeSeq: 1);
        Assert.Equal(2, await Steps(f, a.Run));
        Assert.Equal(1, await StatusIs(f, a.Run, "new"));

        // A newer snapshot of the same attempt is still written.
        await store.SaveStepAsync(a.Run, a.Attempt, "sC", Step("sC"), Attempts, Status("newest"), Ct, attributeSeq: 3);
        Assert.Equal(1, await StatusIs(f, a.Run, "newest"));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-ATTRIBUTE-ORDER")]
    public async Task A_commit_that_applied_and_then_failed_keeps_the_newer_attributes_through_the_older_recovery()
    {
        await using var f = await Start("wf_group_order_applied");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var a = await ClaimedAsync(f, w, c, 0);
        var x = await ClaimedAsync(f, w, c, 1);
        await PoisonWaitsAsync(f);

        // A (snapshot 1) shares a commit that fails and is held before its recovery is queued. B (snapshot 2) then commits alone; its
        // COMMIT applies and fails right after, before any reply or after-commit callback (the seam), and B's own check finds it.
        // Only then is A released: its recovery finds A missing and writes A's rows, but B's newer attributes stay.
        var sqlite = w.Services.GetRequiredService<SqliteWorkflowStore>();
        var aHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sqlite.BeforeCheckpointRecovery = checkpoint => checkpoint.StepId == "sA" ? HoldA() : Task.CompletedTask;
        async Task HoldA()
        {
            aHeld.TrySetResult();
            await releaseA.Task;
        }

        var armed = 0;
        sqlite.AfterCommitTest = () =>
        {
            if (Interlocked.Exchange(ref armed, 0) == 1)
            {
                throw new InvalidOperationException("injected: the COMMIT applied, then failed");
            }
        };
        try
        {
            var (stepA, poison) = await QueueBehindWriterAsync(w, () => (
                store.SaveStepAsync(a.Run, a.Attempt, "sA", Step("sA"), Attempts, Status("old"), Ct, attributeSeq: 1),
                ResolvePoisonAsync(store, x)));
            await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => poison);
            await aHeld.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            Interlocked.Exchange(ref armed, 1);
            await store.SaveStepAsync(a.Run, a.Attempt, "sB", Step("sB"), Attempts, Status("new"), Ct, attributeSeq: 2); // resolved by its check
            Assert.Equal(0, armed); // the seam fired on B's COMMIT
            Assert.False(stepA.IsCompleted);
            Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r AND step_id = 'sA'", ("r", a.Run)));
            Assert.Equal(1, await StatusIs(f, a.Run, "new"));

            releaseA.TrySetResult();
            await stepA;
        }
        finally
        {
            releaseA.TrySetResult();
        }

        Assert.Equal(2, await Steps(f, a.Run));
        Assert.Equal(1, await StatusIs(f, a.Run, "new"));
    }

    [Fact]
    [Trait("Case", "WF22-SQLITE-GROUP-CANCEL")]
    public async Task A_cancel_during_a_writes_last_statement_rolls_it_back_and_its_sibling_commits()
    {
        await using var f = await Start("wf_group_cancel");
        await using var w = Host(f, new SuiteScripts());
        var c = await f.OpenClient();
        var store = Store(w);
        var a = await ClaimedAsync(f, w, c, 0);
        var b = await ClaimedAsync(f, w, c, 1);
        var before = await Revision(f, a.Run);

        // The save's last statement (fence and watermark 1, step 2, attempt 3; no attributes) waits while its caller cancels.
        var hold = f.ArmFault(FaultPoint.AfterMutation, FaultSpec.Barrier, new FaultTarget { CommandId = a.Attempt, Step = 3 });
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (saveA, saveB) = await QueueBehindWriterAsync(w, () => (
            store.SaveStepAsync(a.Run, a.Attempt, "s1", Step("s1"), Attempts, None, cancel.Token),
            store.SaveStepAsync(b.Run, b.Attempt, "s1", Step("s1"), Attempts, None, Ct)));
        try
        {
            await DriverFixture.WaitAtBarrier(hold);
            await cancel.CancelAsync();
        }
        finally
        {
            DriverFixture.ReleaseBarrier(hold);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => saveA);
        await saveB;
        Assert.Equal(0, await Steps(f, a.Run));
        Assert.Equal(before, await Revision(f, a.Run));
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.wf_step_attempts WHERE run_id = @r", ("r", a.Run)));
        Assert.Equal(1, await Steps(f, b.Run));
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
            Assert.True(Task.WaitAll([polls.Item1, polls.Item2], TimeSpan.FromSeconds(10)), "a poll waited for the held writer");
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

        var racedBefore = await Revision(f, raced.Run);
        var racing = Enumerable.Range(0, 8).Select(_ => store.AbandonReasonAsync(raced.Run, Ct)).ToList();
        var cancel = Client(w).CancelAsync(new WorkflowRunId(raced.Run));
        var seen = await Task.WhenAll(racing);
        await cancel;
        var timedOut = await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND abandon_reason = 'timed_out'", ("r", raced.Run));
        var cancelledToo = await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND abandon_reason = 'cancelled'", ("r", raced.Run));
        Assert.Equal(1, timedOut + cancelledToo);
        var final = timedOut == 1 ? "timed_out" : "cancelled";
        Assert.All(seen, s => Assert.Equal(final, s));
        Assert.Equal(racedBefore + 1, await Revision(f, raced.Run)); // one reason latched, once

        // A later cancel never replaces the first reason.
        await Client(w).CancelAsync(new WorkflowRunId(due.Run));
        Assert.Equal("timed_out", await store.AbandonReasonAsync(due.Run, Ct));
    }
}
