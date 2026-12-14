using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Postgres;
using Runwick.Postgres.Store;
using Runwick.Workflows;

namespace Runwick.Postgres.Tests;

/// <summary>The store-neutral workflow tests (tests/Runwick.Harness/Workflows) on PostgreSQL.</summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B2")]
public sealed class WorkflowTests : WorkflowTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-ASTRA")]
public sealed class WorkflowSafetyTests : WorkflowSafetyTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-CRASH")]
public sealed class WorkflowFaultTests : WorkflowFaultTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowContractTests : WorkflowContractTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B3")]
public sealed class WorkflowLifecycleTests : WorkflowLifecycleTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B3")]
public sealed class WorkflowControlTests : WorkflowControlTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowRaceTests : WorkflowRaceTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B5")]
public sealed class WorkflowManagementTests : WorkflowManagementTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;

    [Fact]
    [Trait("Case", "WF44")]
    public Task Retention_charges_uncompressed_superseded_JSON_bytes() => SupersededByteBudgetAsync();
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-ANALYSIS")]
public sealed class WorkflowAnalysisTests : WorkflowAnalysisTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-ANALYSIS")]
public sealed class WorkflowQueryBudgetTests : WorkflowQueryBudgetTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Case", "WF42")]
    public async Task A_management_read_restarts_after_a_gate_update_or_times_out_while_the_gate_is_held(bool commit)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await DriverFixture.StartAsync("wf42_" + Guid.NewGuid().ToString("N")[..8], Kind);
        await using var reader = WorkflowSuite.Host(f, new SuiteScripts(), "reader");
        var session = reader.Services.GetRequiredService<IManagementSession>();
        var caller = new ManagementCaller(new ManagementActor("reader", null, "test"), [new ManagementGrant(ManagementPermissions.WorkflowsRead)]);
        var id = (await reader.Services.GetRequiredService<IWorkflowClient>().StartAsync(new SuiteWorkflow("hold"), ct: ct)).RunId.Value;
        async Task<Guid> Read() => Assert.Single((await session.ListWorkflowsAsync(caller, new WorkflowListQuery(), ct)).Items).RunId;
        Assert.Equal(id, await Read());

        await using var conn = new NpgsqlConnection(f.AdminConnectionString);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var update = new NpgsqlCommand("UPDATE runwick.application_controls SET revision = revision + 1 WHERE application = @app", conn, tx);
        update.Parameters.AddWithValue("app", f.Application);
        Assert.Equal(1, await update.ExecuteNonQueryAsync(ct));
        var blocked = Read();
        if (commit)
        {
            await WorkerHost.WaitUntil(() => f.CountAsync("""
                SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND @pid = ANY(pg_blocking_pids(pid))
                """, ("pid", conn.ProcessID)).GetAwaiter().GetResult() > 0, TimeSpan.FromSeconds(5), "reader waiting for G2");
            await tx.CommitAsync(ct);
            Assert.Equal(id, await blocked);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ManagementQueryBudgetException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(10), ct));
            Assert.Equal("query_budget_exceeded", error.Code);
            await tx.RollbackAsync(ct);
        }

        Assert.Equal(id, await Read());
    }
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowResolutionTests : WorkflowResolutionTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

/// <summary>Caller-transaction steps on PostgreSQL (24 §15.3, WF12): the business write and the checkpoint commit or roll back together.</summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B4")]
public sealed class WorkflowTransactionStepTests
{
    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static WorkerHost Host(DriverFixture f, WorkflowScripts scripts) =>
        WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1, services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<ScriptedWorkflow, ScriptedWorkflowHandler>());

    static async Task<int> Insert(NpgsqlTransaction tx, int id)
    {
        await using var cmd = new NpgsqlCommand("INSERT INTO public.biz VALUES (@id)", tx.Connection, tx);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync();
    }

    static async Task<DriverFixture> Start(string name)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8]);
        await f.ExecAsync("CREATE TABLE public.biz (id integer PRIMARY KEY); GRANT ALL ON public.biz TO PUBLIC");
        return f;
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_step_commits_its_business_write_with_its_checkpoint_and_a_failed_try_rolls_both_back()
    {
        await using var f = await Start("wftxstep");
        var scripts = new WorkflowScripts();
        scripts.Scripts["pay"] = async (wf, _) =>
        {
            var paid = await wf.StepInTransactionAsync("pay", async (tx, s) =>
            {
                await Insert(tx, s.Attempt);
                if (scripts.Hit("pay") == 1)
                {
                    throw new InvalidOperationException("first try fails after its write"); // rolled back with the write
                }

                return "paid-" + s.Attempt;
            });
            var again = await wf.StepInTransactionAsync("pay-again", (tx, _) => Task.FromResult("never twice"));
            return paid + "/" + again;
        };

        await using var w = Host(f, scripts);
        var run = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new ScriptedWorkflow("pay"))).RunId;
        await w.StartAsync();
        var outcome = await w.Services.GetRequiredService<IWorkflowClient>().WaitForResultAsync<string>(run).WaitAsync(Long);
        Assert.Equal("paid-2/never twice", outcome.Value);
        Assert.Equal(["2"], await WorkflowSql.TextAsync(f, "SELECT id FROM public.biz"));
        Assert.Equal(["exception", "succeeded"], await WorkflowSql.TextAsync(f, """
            SELECT a.outcome FROM runwick.wf_step_attempts a JOIN runwick.wf_steps s USING (run_id, step_id)
            WHERE a.run_id = @r AND s.name = 'pay' ORDER BY a.attempt
            """, ("r", run.Value)));
        Assert.Equal(2, scripts.Count("pay"));
    }

    [Fact]
    [Trait("Case", "WF30")]
    public async Task A_step_with_a_business_write_replays_from_its_checkpoint_on_every_redelivery_and_the_third_changes_nothing()
    {
        await using var f = await Start("wftx3");
        var scripts = new WorkflowScripts();
        scripts.Scripts["triple"] = async (wf, _) =>
        {
            var paid = await wf.StepInTransactionAsync("pay", async (tx, _) => {
                await Insert(tx, 1);
                scripts.Hit("pay-body");
                return "paid";
            });
            scripts.Hit("replayed");
            await wf.WaitForEventAsync<string>("a");
            await wf.WaitForEventAsync<string>("b");
            return paid;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = w.Services.GetRequiredService<IWorkflowClient>();
        var run = (await client.StartAsync(new ScriptedWorkflow("triple"))).RunId;

        // Three deliveries of the same activation work: the start, then one per signal. Each replays the step from its checkpoint.
        await WorkerHost.WaitUntil(() => scripts.Count("replayed") == 1 && client.GetAsync(run).GetAwaiter().GetResult()!.State == "waiting", Long, "first park");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "a", "x", "m-a")).Disposition);
        await WorkerHost.WaitUntil(() => scripts.Count("replayed") == 2 && client.GetAsync(run).GetAwaiter().GetResult()!.State == "waiting", Long, "second park");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "b", "y", "m-b")).Disposition);
        Assert.Equal("paid", (await client.WaitForResultAsync<string>(run).WaitAsync(Long)).Value);

        // A resend of the last delivery (a lost reply) changes nothing: one body run, one business row, one checkpoint, one attempt.
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(run, "b", "y", "m-b")).Disposition);
        Assert.Equal(3, scripts.Count("replayed"));
        Assert.Equal(1, scripts.Count("pay-body"));
        Assert.Equal(["1"], await WorkflowSql.TextAsync(f, "SELECT id FROM public.biz"));
        Assert.Equal(["pay|succeeded"], await WorkflowSql.TextAsync(f, "SELECT name || '|' || state FROM runwick.wf_steps WHERE run_id = @r", ("r", run.Value)));
        Assert.Equal(["succeeded"], await WorkflowSql.TextAsync(f, "SELECT outcome FROM runwick.wf_step_attempts WHERE run_id = @r", ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF30")]
    public async Task A_void_step_leaves_its_checkpoint_and_no_business_write_and_is_not_run_again_on_replay()
    {
        await using var f = await Start("wftxvoid");
        var scripts = new WorkflowScripts();
        scripts.Scripts["void"] = async (wf, _) =>
        {
            await wf.StepInTransactionAsync("check", (tx, _) =>
            {
                scripts.Hit("check-body");
                return Task.FromResult("ok"); // reads or writes nothing on the transaction
            });
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = w.Services.GetRequiredService<IWorkflowClient>();
        var run = (await client.StartAsync(new ScriptedWorkflow("void"))).RunId;
        await WorkerHost.WaitUntil(() => client.GetAsync(run).GetAwaiter().GetResult()!.State == "waiting", Long, "parked");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "go", "now", "m-1")).Disposition);
        Assert.Equal("now", (await client.WaitForResultAsync<string>(run).WaitAsync(Long)).Value);

        Assert.Equal(1, scripts.Count("check-body")); // the replay on the signal read the checkpoint
        Assert.Equal(2, scripts.Count("invoke:void"));
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM public.biz"));
        Assert.Equal(["check|succeeded"], await WorkflowSql.TextAsync(f, "SELECT name || '|' || state FROM runwick.wf_steps WHERE run_id = @r", ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_stale_owner_rolls_back_the_business_write_with_its_checkpoint()
    {
        await using var f = await Start("wftxfence");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<PgWorkflowStore>();
        var (_, stale, current) = await WorkflowLeases.StaleAndCurrentAsync(f, w, run); // a real attempt whose lease expired, then the next attempt

        var step = new SavedStep("s1", 0, "step", "pay", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        var context = new WorkflowContext.StepContext("key", 1, CancellationToken.None)
        {
            Checkpoint = (_, _) => new StepCheckpoint(run.Value, stale, "s1", step, [], new Dictionary<string, string>()),
        };
        var lost = await Assert.ThrowsAsync<WorkflowException>(() => store.StepInTransactionAsync(context, (tx, _) => Insert(tx, 1)));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, lost.Code);
        Assert.False(context.Saved);
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM public.biz"));
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM runwick.wf_steps"));

        // The owner's checkpoint already exists (an earlier try committed): the insert refuses, so this try's rows roll back too.
        await store.SaveStepAsync(run.Value, current, "s1", step, [], new Dictionary<string, string>(), CancellationToken.None);
        var again = new WorkflowContext.StepContext("key", 2, CancellationToken.None)
        {
            Checkpoint = (_, _) => new StepCheckpoint(run.Value, current, "s1", step, [], new Dictionary<string, string>()),
        };
        var exists = await Assert.ThrowsAsync<WorkflowException>(() => store.StepInTransactionAsync(again, (tx, _) => Insert(tx, 2)));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, exists.Code);
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM public.biz"));
        Assert.Equal(1L, await f.CountAsync("SELECT count(*) FROM runwick.wf_steps"));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_commit_that_rolled_back_is_not_taken_for_committed_because_a_pending_checkpoint_exists()
    {
        await using var f = await Start("wftxpend");
        await f.ExecAsync("""
            CREATE TABLE public.parent (id integer PRIMARY KEY);
            CREATE TABLE public.payment (pid integer REFERENCES public.parent (id) DEFERRABLE INITIALLY DEFERRED);
            GRANT ALL ON public.parent, public.payment TO PUBLIC
            """);
        await using var w = Host(f, new WorkflowScripts());
        var run = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<PgWorkflowStore>();
        var (_, _, current) = await WorkflowLeases.StaleAndCurrentAsync(f, w, run);

        // A compensatable step is saved pending before its body; the body's commit then fails at COMMIT (a deferred foreign key).
        var pending = new SavedStep("s1", 0, "step", "charge", null, 0, new byte[32], "pending", null, null, null, 0);
        await store.SaveStepAsync(run.Value, current, "s1", pending, [], new Dictionary<string, string>(), CancellationToken.None);
        var context = new WorkflowContext.StepContext("key", 1, CancellationToken.None)
        {
            Checkpoint = (_, _) => new StepCheckpoint(run.Value, current, "s1", pending with { State = "succeeded", Result = "1"u8.ToArray(), Attempts = 1 }, [],
                new Dictionary<string, string>()),
        };
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => store.StepInTransactionAsync(context, async (tx, _) =>
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO public.payment VALUES (42)", tx.Connection, tx);
            return await cmd.ExecuteNonQueryAsync();
        }));
        Assert.False(context.Saved); // an ordinary failed try: the body may run again
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM public.payment"));
        Assert.Equal(["pending"], await WorkflowSql.TextAsync(f, "SELECT state FROM runwick.wf_steps WHERE run_id = @r", ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task An_unknown_commit_is_not_taken_for_committed_from_a_try_another_attempt_saved()
    {
        await using var f = await Start("wftxother");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<PgWorkflowStore>();
        var (_, stale, current) = await WorkflowLeases.StaleAndCurrentAsync(f, w, run);

        // The stale attempt's try 1 rolled back at COMMIT; meanwhile the next attempt ran the same step and saved its own try 1.
        var step = new SavedStep("s1", 0, "step", "pay", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        await store.SaveStepAsync(run.Value, current, "s1", step, [], new Dictionary<string, string>(), CancellationToken.None);
        var lost = await Assert.ThrowsAsync<WorkflowException>(() =>
            store.CommittedAsync(new StepCheckpoint(run.Value, stale, "s1", step, [], new Dictionary<string, string>()), CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, lost.Code);
        Assert.True(await store.CommittedAsync(new StepCheckpoint(run.Value, current, "s1", step, [], new Dictionary<string, string>()), CancellationToken.None));
    }

    [Fact]
    [Trait("Case", "WF11")]
    public async Task Child_finish_locks_the_child_before_the_parent_and_publishes_both_together()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await DriverFixture.StartAsync("wf_order_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Postgres);
        var scripts = new SuiteScripts();
        var entered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["parent"] = async (_, wf, _) => await wf.RunWorkflowAsync("invoice", new SuiteWorkflow("child"));
        scripts.Scripts["child"] = async (_, wf, token) =>
        {
            entered.TrySetResult(wf.RunId.Value);
            await release.Task.WaitAsync(token);
            return "paid";
        };
        await using var w = WorkflowSuite.Host(f, scripts);
        await w.StartAsync();
        var client = WorkflowSuite.Client(w);
        var parent = (await client.StartAsync(new SuiteWorkflow("parent"), ct: ct)).RunId;
        var child = await entered.Task.WaitAsync(WorkflowSuite.Long, ct);
        await using var conn = new NpgsqlConnection(f.AdminConnectionString);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var hold = new NpgsqlCommand("SELECT state FROM runwick.wf_runs WHERE run_id = @id FOR UPDATE", conn, tx);
        hold.Parameters.AddWithValue("id", parent.Value);
        Assert.Equal("waiting", await hold.ExecuteScalarAsync(ct));
        release.SetResult();

        // While finish is blocked on the parent, an independent reader must see the
        // old child but cannot lock it. Acquiring the parent first would leave it free.
        await WorkerHost.WaitUntil(() => f.CountAsync("""
            SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND @pid = ANY(pg_blocking_pids(pid))
              AND query LIKE '%wf_runs%FOR UPDATE%'
            """, ("pid", conn.ProcessID)).GetAwaiter().GetResult() > 0, TimeSpan.FromSeconds(15), "child finish waiting for parent");
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @c AND state = 'running'", ("c", child)));
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM (SELECT 1 FROM runwick.wf_runs WHERE run_id = @c FOR UPDATE SKIP LOCKED) s", ("c", child)));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_waits WHERE run_id = @p AND state = 'open'", ("p", parent.Value)));
        await tx.CommitAsync(ct);

        Assert.Equal("paid", (await client.WaitForResultAsync<string>(parent, ct).WaitAsync(WorkflowSuite.Long, ct)).Value);
        Assert.Equal(1, scripts.Count("invoke:child"));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE run_id = @c AND state = 'completed'", ("c", child)));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_waits WHERE run_id = @p AND state = 'resolved'", ("p", parent.Value)));
    }

    [Fact]
    [Trait("Case", "WF-FENCE-LEASE")]
    public async Task Checkpoint_checks_the_live_job_after_locking_and_keeps_the_newest_attribute_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await Start("wffence");
        await using var w = Host(f, new WorkflowScripts());
        var id = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new ScriptedWorkflow("never"))).RunId.Value;
        var store = w.Services.GetRequiredService<PgWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        var (job, attempt) = (taken.Handle.JobId, taken.Handle.AttemptId);
        Assert.NotNull(await store.ClaimAsync(id, 1, null, job, attempt, (_, _) => true, ct));
        Task Save(string step, int seq) => store.SaveStepAsync(id, attempt, step,
            new SavedStep(step, seq, "step", step, null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1),
            [], new Dictionary<string, string> { ["status"] = step }, ct, attributeSeq: seq);
        await Save("newer", 2);
        await Save("older", 1);
        var revision = (await store.GetAsync(id, ct))!.Revision;

        await using var conn = new NpgsqlConnection(f.AdminConnectionString);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var hold = new NpgsqlCommand("SELECT run_id FROM runwick.wf_runs WHERE run_id = @id FOR UPDATE", conn, tx);
        hold.Parameters.AddWithValue("id", id);
        Assert.Equal(id, await hold.ExecuteScalarAsync(ct));
        var blocked = Save("expired", 3);
        await WorkerHost.WaitUntil(() => f.CountAsync("""
            SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND @pid = ANY(pg_blocking_pids(pid))
            """, ("pid", conn.ProcessID)).GetAwaiter().GetResult() > 0, TimeSpan.FromSeconds(15), "checkpoint waiting for the run lock");
        await f.ExecAsync("UPDATE runwick.jobs SET lease_expires_at = runwick.ms_floor(now() - interval '1 second') WHERE job_id = @j", ("j", job));
        await tx.CommitAsync(ct);
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, (await Assert.ThrowsAsync<WorkflowException>(() => blocked)).Code);
        Assert.Equal(revision, (await store.GetAsync(id, ct))!.Revision);
        Assert.Equal(["newer"], await WorkflowSql.TextAsync(f, "SELECT value FROM runwick.wf_attributes WHERE run_id = @id", ("id", id)));
        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM runwick.wf_steps WHERE run_id = @id", ("id", id)));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task An_unknown_commit_is_not_verified_once_the_lease_expired_before_any_takeover()
    {
        await using var f = await Start("wftxexpired");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<PgWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromSeconds(2));
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, taken.Handle.JobId, taken.Handle.AttemptId, (_, _) => true, CancellationToken.None));

        // r3-sql 2: the commit took effect and its acknowledgment was lost; the verification runs after the lease ran out, before any
        // other activation claimed the run. Under the save fence it is ownership lost, not a committed result the expired owner may use.
        var step = new SavedStep("s1", 0, "step", "pay", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        var checkpoint = new StepCheckpoint(run.Value, taken.Handle.AttemptId, "s1", step, [], new Dictionary<string, string>());
        await store.SaveStepAsync(run.Value, taken.Handle.AttemptId, "s1", step, [], new Dictionary<string, string>(), CancellationToken.None);
        Assert.True(await store.CommittedAsync(checkpoint, CancellationToken.None)); // live lease: proven
        await Task.Delay(taken.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(300));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost,
            (await Assert.ThrowsAsync<WorkflowException>(() => store.CommittedAsync(checkpoint, CancellationToken.None))).Code);
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_step_leaves_no_session_state_on_the_pooled_connection()
    {
        await using var f = await Start("wftxreset");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<PgWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, taken.Handle.JobId, taken.Handle.AttemptId, (_, _) => true, CancellationToken.None));

        var step = new SavedStep("s1", 0, "step", "pay", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        var context = new WorkflowContext.StepContext("key", 1, CancellationToken.None)
        {
            Checkpoint = (_, _) => new StepCheckpoint(run.Value, taken.Handle.AttemptId, "s1", step, [], new Dictionary<string, string>()),
        };

        // The user's SQL leaves a temporary table, a session advisory lock and a setting behind.
        await store.StepInTransactionAsync(context, async (tx, _) =>
        {
            await using var cmd = new NpgsqlCommand(
                "CREATE TEMP TABLE leftover_tt (x int); SELECT pg_advisory_lock(4242424242); SET application_name = 'dirty'", tx.Connection, tx);
            await cmd.ExecuteNonQueryAsync();
            return await Insert(tx, 1);
        });
        Assert.True(context.Saved);

        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND objid = (4242424242::bigint & 4294967295)::oid"));
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM pg_class WHERE relname = 'leftover_tt' AND relpersistence = 't'"));
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM pg_stat_activity WHERE application_name = 'dirty'"));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_checkpoint_blocked_by_a_lock_only_transaction_across_lease_expiry_is_refused()
    {
        await using var f = await Start("wffencelock");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<PgWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromSeconds(2));
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, taken.Handle.JobId, taken.Handle.AttemptId, (_, _) => true, CancellationToken.None));

        // Another transaction holds the run row (locks it, changes nothing) while the lease runs out.
        await using var conn = new NpgsqlConnection(f.AdminConnectionString);
        await conn.OpenAsync();
        await using var locker = await conn.BeginTransactionAsync();
        await using (var lockRun = new NpgsqlCommand("SELECT 1 FROM runwick.wf_runs WHERE run_id = @r FOR UPDATE", conn, locker))
        {
            lockRun.Parameters.AddWithValue("r", run.Value);
            await lockRun.ExecuteNonQueryAsync();
        }

        var step = new SavedStep("s1", 0, "step", "pay", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        var save = store.SaveStepAsync(run.Value, taken.Handle.AttemptId, "s1", step, [], new Dictionary<string, string>(), CancellationToken.None);
        await Task.Delay(taken.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(300));
        Assert.False(save.IsCompleted); // still waiting for the run lock
        await locker.CommitAsync();

        var lost = await Assert.ThrowsAsync<WorkflowException>(() => save);
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, lost.Code);
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM runwick.wf_steps"));
    }
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B7")]
[Collection(nameof(WorkflowTelemetryIsolation))]
public sealed class WorkflowTelemetryTests : WorkflowTelemetryTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowStoreDataTests : WorkflowStoreDataTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
[Collection(nameof(WorkflowTelemetryIsolation))]
public sealed class WorkflowTelemetrySafetyTests : WorkflowTelemetrySafetyTestsBase
{
    protected override StoreKind Kind => StoreKind.Postgres;
}
