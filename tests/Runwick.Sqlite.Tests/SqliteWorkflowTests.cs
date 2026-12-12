using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Sqlite;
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
[Trait("Item", "WF-B5")]
public sealed class SqliteWorkflowManagementTests : WorkflowManagementTestsBase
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
    [Trait("Case", "WF-B4")]
    public async Task A_revision_4_store_upgrades_in_place_and_keeps_its_jobs()
    {
        await using var f = await DriverFixture.StartAsync("sqwfupg_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var path = Path.Combine(f.DatabaseName, "rev4.db");
        var cs = $"Data Source={path};Pooling=False";
        var baseline = await Task.Run(() => Runwick.Sqlite.Migrations.SqliteMigrator.Run(cs, Ct, through: 4), Ct);
        Assert.Equal(4, baseline.SchemaRevision);
        Assert.Equal(0L, SqliteSnapshotReader.Count(path, "SELECT count(*) FROM sqlite_schema WHERE name LIKE 'runwick_wf%'"));

        // A row written at revision 4 stays as it was (0005 only adds tables).
        SqliteSnapshotReader.Exec(path, "INSERT INTO runwick_application_controls (application, created_at, updated_at) VALUES ('legacy', 1, 1)");

        // Audit IDs are never reused (16 §3): the newest row was pruned, so the sequence is ahead of every kept row.
        foreach (var n in new[] { 1, 2, 3 })
        {
            SqliteSnapshotReader.Exec(path, $"INSERT INTO runwick_management_audit (application, command_id, operation, target_kind, target_id, actor_subject, actor_scheme, occurred_at) VALUES ('legacy', randomblob(16), 'Cancel', 'job', 'j{n}', 'ops', 'test', {n})");
        }

        SqliteSnapshotReader.Exec(path, "DELETE FROM runwick_management_audit WHERE audit_id = 3");

        var upgrade = await RunwickSqliteMigrations.MigrateAsync(cs, Ct);
        Assert.Equal(["0005_workflows:expand", "0005_workflows:validate", "0005_workflows:activate"], upgrade.AppliedPhases);
        Assert.Equal(5, upgrade.SchemaRevision);
        Assert.Equal(baseline.StoreId, upgrade.StoreId);
        Assert.Equal(1L, SqliteSnapshotReader.Count(path, "SELECT count(*) FROM runwick_application_controls WHERE application = 'legacy'"));
        Assert.Equal(3L, SqliteSnapshotReader.Count(path, "SELECT seq FROM sqlite_sequence WHERE name = 'runwick_management_audit'"));
        Assert.Equal(11L, SqliteSnapshotReader.Count(path, "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name LIKE 'runwick_wf%'"));
        Assert.Empty((await RunwickSqliteMigrations.MigrateAsync(cs, Ct)).AppliedPhases);
    }
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B7")]
public sealed class SqliteWorkflowTelemetryTests : WorkflowTelemetryTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class SqliteWorkflowStoreDataTests : WorkflowStoreDataTestsBase
{
    protected override StoreKind Kind => StoreKind.Sqlite;
}
