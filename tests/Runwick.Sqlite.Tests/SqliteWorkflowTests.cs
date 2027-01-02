using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Sqlite;
using Runwick.Protocol;
using Runwick.Sqlite.Store;
using Runwick.Workflows;

namespace Runwick.Sqlite.Tests;

/// <summary>The store-neutral workflow tests (tests/Runwick.Harness/Workflows) on SQLite (24 §15).</summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B4")]
public sealed class SqliteWorkflowBasicTests : WorkflowTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-ASTRA")]
public sealed class SqliteWorkflowSafetyTests : WorkflowSafetyTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-CRASH")]
public sealed class SqliteWorkflowFaultTests : WorkflowFaultTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class SqliteWorkflowContractTests : WorkflowContractTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B4")]
public sealed class SqliteWorkflowLifecycleTests : WorkflowLifecycleTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B4")]
public sealed class SqliteWorkflowControlTests : WorkflowControlTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class SqliteWorkflowRaceTests : WorkflowRaceTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B5")]
public sealed class SqliteWorkflowManagementTests : WorkflowManagementTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;

    [Fact]
    [Trait("Case", "WF44")]
    public Task Retention_charges_UTF8_superseded_JSON_bytes() => SupersededByteBudgetAsync();
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-ANALYSIS")]
public sealed class SqliteWorkflowAnalysisTests : WorkflowAnalysisTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF42")]
public sealed class SqliteWorkflowQueryBudgetTests : WorkflowQueryBudgetTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class SqliteWorkflowResolutionTests : WorkflowResolutionTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

/// <summary>
/// SQLite-only workflow paths (24 §15): the staged start in the caller's transaction, caller-transaction steps (WF12) and the
/// in-place upgrade from revision 4.
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B4")]
public sealed class SqliteWorkflowTransactionTests
{
    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static WorkerHost Host(DriverFixture f, WorkflowScripts scripts) =>
        WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1, services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<ScriptedWorkflow, ScriptedWorkflowHandler>());

    static IWorkflowClient Client(WorkerHost w) => w.Services.GetRequiredService<IWorkflowClient>();

    static async Task<DriverFixture> Start(string name)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        await f.ExecAsync("CREATE TABLE biz (id INTEGER PRIMARY KEY)");
        return f;
    }

    /// <summary>A business connection with the store's profile (WAL, foreign keys, synchronous FULL).</summary>
    static SqliteConnection Business(DriverFixture f)
    {
        var conn = new SqliteConnection($"Data Source={f.SqlitePath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA synchronous = FULL; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
        return conn;
    }

    static int Insert(SqliteTransaction tx, int id)
    {
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO biz VALUES ($id)";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery();
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_staged_start_commits_or_rolls_back_with_the_business_write_and_a_refusal_leaves_the_transaction_usable()
    {
        await using var f = await Start("sqwfstage");
        var scripts = new WorkflowScripts();
        scripts.Scripts["quick"] = (_, _) => Task.FromResult("q");
        await using var w = Host(f, scripts);
        var starter = w.Services.GetRequiredService<ISqliteWorkflowStarter>();
        await w.StartAsync(); // the store handshake writes, so it must happen before a caller transaction holds the write lock
        var options = new WorkflowStartOptions { BusinessId = "order-1", Attributes = new Dictionary<string, string> { ["tenant"] = "acme" } };

        using (var conn = Business(f))
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            Insert(tx, 1);
            Assert.True((await starter.StartAsync(new ScriptedWorkflow("quick"), tx, options, Ct)).Created);
            tx.Rollback();
        }

        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick_wf_runs"));
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick_jobs"));

        WorkflowRunId run;
        using (var conn = Business(f))
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            Insert(tx, 1);
            run = (await starter.StartAsync(new ScriptedWorkflow("quick"), tx, options, Ct)).RunId;
            var again = await starter.StartAsync(new ScriptedWorkflow("quick"), tx, options, Ct);
            Assert.Equal((run, false), (again.RunId, again.Created));
            var conflict = await Assert.ThrowsAsync<WorkflowException>(() => starter.StartAsync(new ScriptedWorkflow("quick", "other"), tx, options, Ct));
            Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, conflict.Code);
            Insert(tx, 2);
            tx.Commit();
        }

        Assert.Equal("q", (await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long)).Value);
        Assert.Equal(["tenant=acme"], await WorkflowSql.TextAsync(f, "SELECT name || '=' || value FROM runwick.wf_attributes WHERE run_id = @r", ("r", run.Value)));
        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM biz"));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick_wf_runs"));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_start_intent_job_starts_one_run_per_business_id_or_per_job_and_refuses_a_changed_input()
    {
        await using var f = await Start("sqwfintent");
        var scripts = new WorkflowScripts();
        scripts.Scripts["quick"] = (_, _) => Task.FromResult("q");
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var dispatcher = w.Services.GetRequiredService<IJobDispatcher>();

        // Two deliveries with one business ID (a producer retry): one run. Without a business ID, each job is its own start.
        await dispatcher.DispatchAsync(WorkflowStartIntent.For(new ScriptedWorkflow("quick", "1"), "same", new Dictionary<string, string> { ["src"] = "outbox" }));
        await dispatcher.DispatchAsync(WorkflowStartIntent.For(new ScriptedWorkflow("quick", "1"), "same"));
        await dispatcher.DispatchAsync(WorkflowStartIntent.For(new ScriptedWorkflow("quick", "2")));
        await dispatcher.DispatchAsync(WorkflowStartIntent.For(new ScriptedWorkflow("quick", "3"), "same")); // changed intent: refused
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick_jobs WHERE job_name = 'runwick.workflow.start' AND state IN ('succeeded', 'failed')")
            .GetAwaiter().GetResult() == 4, Long, "four start jobs settled");
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick_wf_runs WHERE state = 'completed'").GetAwaiter().GetResult() == 2, Long, "two runs");
        await Task.Delay(500);

        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM runwick_wf_runs"));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick_wf_runs WHERE business_id = 'same'"));
        Assert.Equal(["src=outbox"], await WorkflowSql.TextAsync(f,
            "SELECT a.name || '=' || a.value FROM runwick.wf_attributes a JOIN runwick.wf_runs r USING (run_id) WHERE r.business_id = 'same'"));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick_jobs WHERE job_name = 'runwick.workflow.start' AND state = 'failed'"));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_step_commits_its_business_write_with_its_checkpoint_and_a_failed_try_rolls_both_back()
    {
        await using var f = await Start("sqwftxstep");
        var scripts = new WorkflowScripts();
        scripts.Scripts["pay"] = async (wf, _) =>
        {
            var paid = await wf.StepInTransactionAsync("pay", (tx, s) =>
            {
                Insert(tx, s.Attempt);
                if (scripts.Hit("pay") == 1)
                {
                    throw new InvalidOperationException("first try fails after its write"); // rolled back with the write
                }

                return Task.FromResult("paid-" + s.Attempt);
            });
            var again = await wf.StepInTransactionAsync("pay-again", (_, _) => Task.FromResult("never twice"));
            return paid + "/" + again;
        };

        await using var w = Host(f, scripts);
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("pay"))).RunId;
        await w.StartAsync();
        Assert.Equal("paid-2/never twice", (await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long)).Value);
        Assert.Equal(["2"], await WorkflowSql.TextAsync(f, "SELECT id FROM biz"));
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
        await using var f = await Start("sqwftx3");
        var scripts = new WorkflowScripts();
        scripts.Scripts["triple"] = async (wf, _) =>
        {
            var paid = await wf.StepInTransactionAsync("pay", (tx, _) =>
            {
                Insert(tx, 1);
                scripts.Hit("pay-body");
                return Task.FromResult("paid");
            });
            scripts.Hit("replayed");
            await wf.WaitForEventAsync<string>("a");
            await wf.WaitForEventAsync<string>("b");
            return paid;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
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
        Assert.Equal(["1"], await WorkflowSql.TextAsync(f, "SELECT id FROM biz"));
        Assert.Equal(["pay|succeeded"], await WorkflowSql.TextAsync(f, "SELECT name || '|' || state FROM runwick.wf_steps WHERE run_id = @r", ("r", run.Value)));
        Assert.Equal(["succeeded"], await WorkflowSql.TextAsync(f, "SELECT outcome FROM runwick.wf_step_attempts WHERE run_id = @r", ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF30")]
    public async Task A_void_step_leaves_its_checkpoint_and_no_business_write_and_is_not_run_again_on_replay()
    {
        await using var f = await Start("sqwftxvoid");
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
        var client = Client(w);
        var run = (await client.StartAsync(new ScriptedWorkflow("void"))).RunId;
        await WorkerHost.WaitUntil(() => client.GetAsync(run).GetAwaiter().GetResult()!.State == "waiting", Long, "parked");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "go", "now", "m-1")).Disposition);
        Assert.Equal("now", (await client.WaitForResultAsync<string>(run).WaitAsync(Long)).Value);

        Assert.Equal(1, scripts.Count("check-body")); // the replay on the signal read the checkpoint
        Assert.Equal(2, scripts.Count("invoke:void"));
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM biz"));
        Assert.Equal(["check|succeeded"], await WorkflowSql.TextAsync(f, "SELECT name || '|' || state FROM runwick.wf_steps WHERE run_id = @r", ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_stale_owner_rolls_back_the_business_write_with_its_checkpoint()
    {
        await using var f = await Start("sqwftxfence");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<SqliteWorkflowStore>();
        var (_, stale, current) = await WorkflowLeases.StaleAndCurrentAsync(f, w, run); // a real attempt whose lease expired, then the next attempt

        var step = new SavedStep("s1", 0, "step", "pay", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        var context = new WorkflowContext.StepContext("key", 1, CancellationToken.None)
        {
            Checkpoint = (_, _) => new StepCheckpoint(run.Value, stale, "s1", step, [], new Dictionary<string, string>()),
        };
        var lost = await Assert.ThrowsAsync<WorkflowException>(() => store.StepInTransactionAsync(context, (tx, _) => Task.FromResult(Insert(tx, 1))));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, lost.Code);
        Assert.False(context.Saved);
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM biz"));
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM runwick_wf_steps"));

        // The owner's checkpoint already exists (an earlier try committed): the insert refuses, so this try's rows roll back too.
        await store.SaveStepAsync(run.Value, current, "s1", step, [], new Dictionary<string, string>(), CancellationToken.None);
        var again = new WorkflowContext.StepContext("key", 2, CancellationToken.None)
        {
            Checkpoint = (_, _) => new StepCheckpoint(run.Value, current, "s1", step, [], new Dictionary<string, string>()),
        };
        var exists = await Assert.ThrowsAsync<WorkflowException>(() => store.StepInTransactionAsync(again, (tx, _) => Task.FromResult(Insert(tx, 2))));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, exists.Code);
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM biz"));
        Assert.Equal(1L, await f.CountAsync("SELECT count(*) FROM runwick_wf_steps"));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_commit_that_rolled_back_is_not_taken_for_committed_because_a_pending_checkpoint_exists()
    {
        await using var f = await Start("sqwftxpend");
        await f.ExecAsync("CREATE TABLE parent (id INTEGER PRIMARY KEY); CREATE TABLE payment (pid INTEGER REFERENCES parent (id) DEFERRABLE INITIALLY DEFERRED)");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<SqliteWorkflowStore>();
        var (_, _, current) = await WorkflowLeases.StaleAndCurrentAsync(f, w, run);

        // A compensatable step is saved pending before its body; the body's commit then fails at COMMIT (a deferred foreign key).
        var pending = new SavedStep("s1", 0, "step", "charge", null, 0, new byte[32], "pending", null, null, null, 0);
        await store.SaveStepAsync(run.Value, current, "s1", pending, [], new Dictionary<string, string>(), CancellationToken.None);
        var context = new WorkflowContext.StepContext("key", 1, CancellationToken.None)
        {
            Checkpoint = (_, _) => new StepCheckpoint(run.Value, current, "s1", pending with { State = "succeeded", Result = "1"u8.ToArray(), Attempts = 1 }, [],
                new Dictionary<string, string>()),
        };
        await Assert.ThrowsAnyAsync<SqliteException>(() => store.StepInTransactionAsync(context, (tx, _) =>
        {
            using var cmd = tx.Connection!.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO payment VALUES (42)";
            return Task.FromResult(cmd.ExecuteNonQuery());
        }));
        Assert.False(context.Saved); // an ordinary failed try: the body may run again
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM payment"));
        Assert.Equal(["pending"], await WorkflowSql.TextAsync(f, "SELECT state FROM runwick.wf_steps WHERE run_id = @r", ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_staged_start_during_maintenance_is_refused_before_the_binding_is_read_and_the_transaction_stays_usable()
    {
        await using var f = await Start("sqwfgate");
        var scripts = new WorkflowScripts();
        scripts.Scripts["quick"] = (_, _) => Task.FromResult("q");
        await using var w = Host(f, scripts);
        var starter = w.Services.GetRequiredService<ISqliteWorkflowStarter>();
        await w.StartAsync();
        var options = new WorkflowStartOptions { BusinessId = "order-1" };
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("quick"), options)).RunId;
        await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long);
        await f.ExecAsync($"UPDATE runwick_application_controls SET admission_mode = 'maintenance' WHERE application = '{f.Application}'");

        using (var conn = Business(f))
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            // An identical start (which would only read the binding) and a new one are both refused by the gate (03 §10.1).
            await Assert.ThrowsAsync<WorkflowException>(() => starter.StartAsync(new ScriptedWorkflow("quick"), tx, options, Ct));
            await Assert.ThrowsAsync<WorkflowException>(() => starter.StartAsync(new ScriptedWorkflow("quick"), tx,
                new WorkflowStartOptions { BusinessId = "order-2" }, Ct));
            Insert(tx, 1);
            tx.Commit();
        }

        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM biz"));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick_wf_runs"));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick_wf_bindings"));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_step_whose_body_holds_the_writer_past_the_lease_cannot_checkpoint()
    {
        await using var f = await Start("sqwftxclock");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<SqliteWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromSeconds(2));
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, taken.Handle.JobId, taken.Handle.AttemptId, (_, _) => true, CancellationToken.None));

        var step = new SavedStep("s1", 0, "step", "pay", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        var context = new WorkflowContext.StepContext("key", 1, CancellationToken.None)
        {
            Checkpoint = (_, _) => new StepCheckpoint(run.Value, taken.Handle.AttemptId, "s1", step, [], new Dictionary<string, string>()),
        };

        // The body starts with the lease live and ends after it expired, holding the writer all along (no renewal can land).
        var lost = await Assert.ThrowsAsync<WorkflowException>(() => store.StepInTransactionAsync(context, async (tx, _) =>
        {
            Insert(tx, 1);
            await Task.Delay(taken.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(300));
            return 1;
        }));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, lost.Code);
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM biz"));
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM runwick_wf_steps"));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task An_unknown_commit_is_not_taken_for_committed_from_a_try_another_attempt_saved()
    {
        await using var f = await Start("sqwftxother");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<SqliteWorkflowStore>();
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
    [Trait("Case", "WF12")]
    public async Task An_unknown_commit_is_not_verified_once_the_lease_expired_before_any_takeover()
    {
        await using var f = await Start("sqwftxexpired");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<SqliteWorkflowStore>();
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
    public async Task A_step_whose_result_serializes_past_the_lease_cannot_checkpoint()
    {
        await using var f = await Start("sqwftxser");
        await using var w = Host(f, new WorkflowScripts());
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<SqliteWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromSeconds(2));
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, taken.Handle.JobId, taken.Handle.AttemptId, (_, _) => true, CancellationToken.None));

        // The body returns at once; serializing its result (application converters) then runs past the lease while holding the writer.
        var step = new SavedStep("s1", 0, "step", "pay", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        var context = new WorkflowContext.StepContext("key", 1, CancellationToken.None)
        {
            Checkpoint = (_, _) =>
            {
                Thread.Sleep(taken.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(300));
                return new StepCheckpoint(run.Value, taken.Handle.AttemptId, "s1", step, [], new Dictionary<string, string>());
            },
        };
        var lost = await Assert.ThrowsAsync<WorkflowException>(() => store.StepInTransactionAsync(context, (tx, _) => Task.FromResult(Insert(tx, 1))));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, lost.Code);
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM biz"));
        Assert.Equal(0L, await f.CountAsync("SELECT count(*) FROM runwick_wf_steps"));
    }

    [Fact]
    [Trait("Case", "WF-B4")]
    public async Task A_control_behind_a_held_write_lock_answers_command_expired_within_its_deadline()
    {
        await using var f = await Start("sqwfbusy");
        await using var w = Host(f, new WorkflowScripts()); // not started: no worker polls queue behind the held lock on the one writer thread
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<SqliteWorkflowStore>();
        var row = (await store.GetAsync(run.Value, CancellationToken.None))!;
        var command = new WorkflowCommand(Guid.CreateVersion7(), run.Value, row.Revision, new ControlActor("ops@example.test", null, "test", "test"))
        {
            NotAfter = DateTimeOffset.UtcNow.AddMilliseconds(800),
        };

        using var conn = Business(f);
        using var held = conn.BeginTransaction(deferred: false); // another process holds the write lock past the command's deadline
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var refused = await Assert.ThrowsAsync<StoreNotAppliedException>(() =>
            store.ControlAsync(command, new WorkflowAction(WorkflowAction.Pause), CancellationToken.None));
        Assert.Equal("command_expired", refused.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"answered after {clock.Elapsed}"); // never a full busy wait per retry
        held.Rollback();
    }

    [Fact]
    [Trait("Case", "WF06")]
    public async Task Inbox_capacity_and_message_replay_use_their_own_indexes_after_ten_thousand_consumptions()
    {
        await using var f = await Start("sqwfinbox");
        using var conn = Business(f);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH RECURSIVE messages(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM messages WHERE n < 10256)
            INSERT INTO runwick_wf_inbox(run_id, seq, message_id, event_name, payload, accepted_at, consumed_by_wait)
            SELECT zeroblob(16), n, 'm'||n, 'reply', zeroblob(128), n, CASE WHEN n <= 10000 THEN 'w'||n END FROM messages;
            ANALYZE runwick_wf_inbox;
            """;
        cmd.ExecuteNonQuery();
        void Check(string sql, string index, int rows)
        {
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            using (var plan = cmd.ExecuteReader())
            {
                Assert.True(plan.Read());
                Assert.Contains(index, plan.GetString(3), StringComparison.Ordinal);
            }

            cmd.CommandText = sql;
            Assert.Equal((long)rows, cmd.ExecuteScalar());
        }

        Check("SELECT count(*) FROM runwick_wf_inbox WHERE run_id = zeroblob(16) AND consumed_by_wait IS NULL",
            "runwick_wf_inbox_pending", 256);
        Check("""
            SELECT count(payload) FROM runwick_wf_inbox WHERE run_id = zeroblob(16)
              AND consumed_by_wait IN ('w1','w5000','w10000') AND payload IS NOT NULL
            """, "runwick_wf_inbox_consumed", 3);
    }

    [Fact]
    [Trait("Case", "PLAN-04")]
    public async Task Steps_and_history_pages_read_their_rows_in_index_order_without_a_sort()
    {
        await using var f = await Start("sqwfplan");
        using var conn = Business(f);
        foreach (var sql in new[]
        {
            "SELECT step_id FROM runwick_wf_steps WHERE run_id = x'00' ORDER BY ordinal, step_id LIMIT 51",
            "SELECT step_id FROM runwick_wf_steps WHERE run_id = x'00' AND (ordinal, step_id) > (3, 'a') ORDER BY ordinal, step_id LIMIT 51",
            "SELECT step_id, state, attempts FROM runwick_wf_steps WHERE run_id = x'00' ORDER BY ordinal, step_id",
            "SELECT step_id, attempt, outcome, usage FROM runwick_wf_step_attempts WHERE run_id = x'00' ORDER BY started_at, step_id, attempt",
            "SELECT step_id, max(attempt) FROM runwick_wf_step_attempts WHERE run_id = x'00' GROUP BY step_id",
            "SELECT command_id FROM runwick_wf_history WHERE run_id = x'00' ORDER BY resulting_revision, command_id LIMIT 101",
            "SELECT command_id FROM runwick_wf_history WHERE run_id = x'00' AND (resulting_revision, command_id) > (3, x'00') ORDER BY resulting_revision, command_id LIMIT 101",
        })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            using var r = cmd.ExecuteReader();
            var plan = new List<string>();
            while (r.Read())
            {
                plan.Add(r.GetString(3));
            }

            Assert.DoesNotContain(plan, p => p.Contains("TEMP B-TREE", StringComparison.Ordinal));
        }
    }

    [Theory]
    [Trait("Case", "WF-B4")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_revision_4_store_upgrades_in_place_and_keeps_its_jobs(bool allAuditsDeleted)
    {
        await using var f = await DriverFixture.StartAsync("sqwfupg_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var path = Path.Combine(f.DatabaseName, "rev4.db");
        var cs = $"Data Source={path};Pooling=False";
        var baseline = await Task.Run(() => Runwick.Sqlite.Migrations.SqliteMigrator.Run(cs, Ct, through: 4), Ct);
        Assert.Equal(4, baseline.SchemaRevision);
        Assert.Equal(0L, SqliteSnapshotReader.Count(path, "SELECT count(*) FROM sqlite_schema WHERE name LIKE 'runwick_wf%'"));

        // The current producer refuses revision 4. Copy a real pending dispatch
        // using the revision 4 job columns, including the payload and policy snapshot.
        Guid pending;
        await using (var producer = WorkerHost.Create(f.ClientConnectionString("producer"), "legacy", f.Faults))
        {
            pending = (await producer.DispatchAsync("before-workflows")).JobId.Value;
        }

        SqliteSnapshotReader.Exec(path, "INSERT INTO runwick_application_controls (application, created_at, updated_at) VALUES ('legacy', 1, 1)");
        SqliteSnapshotReader.Exec(path, """
            ATTACH DATABASE @source AS seed;
            BEGIN;
            INSERT INTO main.runwick_jobs
            SELECT application, job_id, job_name, payload_version, serializer_profile_id, serializer_profile_version,
                queue, priority, state, eligible_at, created_at, updated_at, generation, revision, reservation_count,
                execution_count, current_attempt_id, worker_instance_id, ownership_token, lease_expires_at,
                cancel_requested_at, cancel_reason, cancel_requested_by, terminal_at, terminal_reason,
                active_unique_key, payload_retained, detail_expired_at
            FROM seed.runwick_jobs WHERE job_id = @job;
            INSERT INTO main.runwick_job_generations SELECT * FROM seed.runwick_job_generations WHERE job_id = @job;
            INSERT INTO main.runwick_job_payloads SELECT * FROM seed.runwick_job_payloads WHERE job_id = @job;
            COMMIT;
            DETACH DATABASE seed;
            """, ("source", f.SqlitePath), ("job", pending));
        long JobsIn(string state) => SqliteSnapshotReader.Count(path,
            "SELECT count(*) FROM runwick_jobs WHERE application = 'legacy' AND job_id = @job AND state = @state", ("job", pending), ("state", state));
        Assert.Equal(1, JobsIn("pending"));
        SqliteSnapshotReader.Exec(path, """
            INSERT INTO runwick_storage_commands (application, retention_class, command_id, operation, operation_version, protocol_epoch, fingerprint,
                fingerprint_version, not_after, receipt_codec_version, retain_until, status, result, decided_at)
            VALUES ('legacy', 'durable', randomblob(16), 'Dispatch', 1, 1, randomblob(32), 1, 1, 1, 86400001, 'Applied', '{}', 1)
            """);

        // Audit IDs are never reused (16 §3): the newest row (or every row) was pruned, so the sequence is ahead of every kept row.
        foreach (var n in new[] { 1, 2, 3 })
        {
            SqliteSnapshotReader.Exec(path, $"INSERT INTO runwick_management_audit (application, command_id, operation, target_kind, target_id, actor_subject, actor_scheme, occurred_at) VALUES ('legacy', randomblob(16), 'Cancel', 'job', 'j{n}', 'ops', 'test', {n})");
        }

        SqliteSnapshotReader.Exec(path, allAuditsDeleted ? "DELETE FROM runwick_management_audit" : "DELETE FROM runwick_management_audit WHERE audit_id = 3");

        var upgrade = await RunwickSqliteMigrations.MigrateAsync(cs, Ct);
        Assert.Equal(["0005_workflows:expand", "0005_workflows:validate", "0005_workflows:activate",
            "0006_workflow_activity:expand", "0006_workflow_activity:validate", "0006_workflow_activity:activate"], upgrade.AppliedPhases);
        Assert.Equal(6, upgrade.SchemaRevision);
        Assert.Equal(baseline.StoreId, upgrade.StoreId);
        Assert.Equal(1L, SqliteSnapshotReader.Count(path, "SELECT count(*) FROM runwick_application_controls WHERE application = 'legacy'"));
        Assert.Equal(1L, SqliteSnapshotReader.Count(path, "SELECT count(*) FROM runwick_storage_commands WHERE application = 'legacy' AND status = 'Applied'"));
        Assert.Equal(allAuditsDeleted ? 0L : 2L, SqliteSnapshotReader.Count(path, "SELECT count(*) FROM runwick_management_audit"));
        Assert.Equal(3L, SqliteSnapshotReader.Count(path, "SELECT seq FROM sqlite_sequence WHERE name = 'runwick_management_audit'"));
        Assert.Equal(12L, SqliteSnapshotReader.Count(path, "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name LIKE 'runwick_wf%'"));
        Assert.Empty((await RunwickSqliteMigrations.MigrateAsync(cs, Ct)).AppliedPhases);
        Assert.Equal(1, JobsIn("pending"));
        await using var worker = WorkerHost.Create(cs, "legacy", f.Faults);
        await worker.StartAsync();
        await WorkerHost.WaitUntil(() => JobsIn("succeeded") == 1, Long, "upgraded pending job");
        Assert.Equal(1, worker.Services.GetRequiredService<HandlerScript>().InvocationsOf("before-workflows"));
    }
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B7")]
[Collection(nameof(WorkflowTelemetryIsolation))]
public sealed class SqliteWorkflowTelemetryTests : WorkflowTelemetryTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class SqliteWorkflowStoreDataTests : WorkflowStoreDataTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;

    [Fact]
    public async Task Whole_run_projections_order_steps_by_ordinal_then_id_even_when_storage_order_differs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await DriverFixture.StartAsync("sq_step_order", Kind);
        await using var w = WorkflowSuite.Host(f, new SuiteScripts());
        var run = (await WorkflowSuite.Client(w).StartAsync(new SuiteWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        var attempt = taken.Handle.AttemptId;
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, taken.Handle.JobId, attempt, (_, _) => true, ct));
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, ordinal) in new[] { ("z", 0), ("b", 1), ("a", 1), ("c", 2) })
        {
            var step = new SavedStep(id, ordinal, "step", id, null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
            await store.SaveStepAsync(run.Value, attempt, id, step, [new(1, now, now, "succeeded", null)], new Dictionary<string, string>(), ct);
        }

        // A different physical sort key must not turn a repeated identity into a new row.
        var later = now.AddSeconds(1);
        var duplicate = new SavedStep("z", 3, "step", "z", null, 0, new byte[32], "succeeded", "2"u8.ToArray(), null, null, 1);
        await store.SaveStepAsync(run.Value, attempt, "z", duplicate, [new(1, later, later, "succeeded", null)], new Dictionary<string, string>(), ct);

        foreach (var projection in Enum.GetValues<WorkflowProjection>())
        {
            var read = await store.ReadRunAsync(run.Value, projection, ct);
            Assert.NotNull(read);
            Assert.Equal(["z", "a", "b", "c"], read.Steps.Select(s => s.StepId));
            Assert.Equal(0, read.Steps[0].Ordinal);
            Assert.Equal(["a", "b", "c", "z"], read.Attempts.Select(a => a.StepId));
            Assert.Equal(now.ToUnixTimeMilliseconds(), read.Attempts[^1].StartedAt.ToUnixTimeMilliseconds());
        }
    }
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
[Collection(nameof(WorkflowTelemetryIsolation))]
public sealed class SqliteWorkflowTelemetrySafetyTests : WorkflowTelemetrySafetyTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}
