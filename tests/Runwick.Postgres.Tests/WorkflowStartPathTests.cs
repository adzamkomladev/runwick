using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Scheduling;
using Runwick.Workflows;
using Runwick.Harness.Workflows;
using static Runwick.Postgres.Tests.DispatchSupport;

namespace Runwick.Postgres.Tests;

/// <summary>
/// Workflow starts from other systems on PostgreSQL (24 §14, WF12 parts): a staged start inside the caller's transaction, the
/// start intent job (what the outbox and schedules deliver) deduplicated at the destination, and one start per schedule occurrence.
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B3")]
public sealed class WorkflowStartPathTests
{
    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    static CtlScripts Quick()
    {
        var scripts = new CtlScripts();
        scripts.Scripts["quick"] = (input, _, _) => Task.FromResult("q" + input.N);
        return scripts;
    }

    static WorkerHost Host(DriverFixture f, CtlScripts scripts, Action<RunwickBuilder>? more = null) =>
        WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1,
            services: s => s.AddSingleton(scripts),
            configure: r =>
            {
                r.AddWorkflow<CtlWorkflow, CtlHandler>();
                more?.Invoke(r);
            });

    static async Task<JobId> Dispatch(WorkerHost w, WorkflowStartIntent intent) =>
        (await w.Services.GetRequiredService<IJobDispatcher>().DispatchAsync(intent)).JobId;

    static Task<long> Runs(DriverFixture f) => f.CountAsync("SELECT count(*) FROM runwick.wf_runs");

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_staged_start_commits_or_rolls_back_with_the_business_write_and_a_refusal_leaves_the_transaction_usable()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfstage"));
        await f.ExecAsync("CREATE TABLE public.biz (id integer PRIMARY KEY)");
        await using var w = Host(f, Quick());
        var starter = w.Services.GetRequiredService<IPostgresWorkflowStarter>();
        var options = new WorkflowStartOptions { BusinessId = "order-1", Attributes = new Dictionary<string, string> { ["tenant"] = "acme" } };

        await using (var conn = await OpenBusinessAsync(f))
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await ExecAsync(conn, tx, "INSERT INTO public.biz VALUES (1)");
            Assert.True((await starter.StartAsync(new CtlWorkflow("quick"), tx, options)).Created);
            await tx.RollbackAsync();
        }

        Assert.Equal(0, await Runs(f));
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.jobs"));

        WorkflowRunId run;
        await using (var conn = await OpenBusinessAsync(f))
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await ExecAsync(conn, tx, "INSERT INTO public.biz VALUES (1)");
            run = (await starter.StartAsync(new CtlWorkflow("quick"), tx, options)).RunId;
            Assert.Equal(0, await Runs(f)); // nothing is visible before the caller commits
            await tx.CommitAsync();
        }

        await w.StartAsync();
        Assert.Equal("q0", (await w.Services.GetRequiredService<IWorkflowClient>().WaitForResultAsync<string>(run).WaitAsync(Long)).Value);
        Assert.Equal(["tenant=acme"], await TextAsync(f, "SELECT name || '=' || value FROM runwick.wf_attributes WHERE run_id = @r", ("r", run.Value)));

        // An identical start returns the run; a different input is refused and the caller's transaction still commits its own write.
        await using (var conn = await OpenBusinessAsync(f))
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var again = await starter.StartAsync(new CtlWorkflow("quick"), tx, options);
            Assert.Equal((run, false), (again.RunId, again.Created));
            var conflict = await Assert.ThrowsAsync<WorkflowException>(() => starter.StartAsync(new CtlWorkflow("quick", 1), tx, options));
            Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, conflict.Code);
            await ExecAsync(conn, tx, "INSERT INTO public.biz VALUES (2)");
            await tx.CommitAsync();
        }

        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM public.biz"));
        Assert.Equal(1, await Runs(f));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_staged_start_during_maintenance_is_refused_before_the_binding_is_read_and_the_transaction_stays_usable()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfstagegate"));
        await f.ExecAsync("CREATE TABLE public.biz (id integer PRIMARY KEY)");
        await using var w = Host(f, Quick());
        var starter = w.Services.GetRequiredService<IPostgresWorkflowStarter>();
        var options = new WorkflowStartOptions { BusinessId = "order-1" };
        await using (var conn = await OpenBusinessAsync(f))
        await using (var tx = await conn.BeginTransactionAsync())
        {
            Assert.True((await starter.StartAsync(new CtlWorkflow("quick"), tx, options)).Created);
            await tx.CommitAsync();
        }

        await f.ExecAsync($"UPDATE runwick.application_controls SET admission_mode = 'maintenance' WHERE application = '{f.Application}'");
        await using (var conn = await OpenBusinessAsync(f))
        await using (var tx = await conn.BeginTransactionAsync())
        {
            // An identical start (which would only read the binding) and a new one are both refused by the gate (03 §10.1).
            await Assert.ThrowsAsync<WorkflowException>(() => starter.StartAsync(new CtlWorkflow("quick"), tx, options));
            await Assert.ThrowsAsync<WorkflowException>(() => starter.StartAsync(new CtlWorkflow("quick"), tx, new WorkflowStartOptions { BusinessId = "order-2" }));
            await ExecAsync(conn, tx, "INSERT INTO public.biz VALUES (1)");
            await tx.CommitAsync();
        }

        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM public.biz"));
        Assert.Equal(1, await Runs(f));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_bindings"));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_start_intent_job_starts_one_run_per_business_id_or_per_job_and_refuses_a_changed_input()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfintent"));
        await using var w = Host(f, Quick());
        await w.StartAsync();

        // Two deliveries with one business ID (a producer retry): one run. Without a business ID, each job is its own start.
        await Dispatch(w, WorkflowStartIntent.For(new CtlWorkflow("quick", 1), "same", new Dictionary<string, string> { ["src"] = "outbox" }));
        await Dispatch(w, WorkflowStartIntent.For(new CtlWorkflow("quick", 1), "same"));
        var lone = await Dispatch(w, WorkflowStartIntent.For(new CtlWorkflow("quick", 2)));
        await Dispatch(w, WorkflowStartIntent.For(new CtlWorkflow("quick", 3), "same")); // changed intent: refused
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.start' AND state IN ('succeeded', 'failed')")
            .GetAwaiter().GetResult() == 4, Long, "four start jobs settled");
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE state = 'completed'").GetAwaiter().GetResult() == 2, Long, "two runs");

        Assert.Equal(2, await Runs(f));
        Assert.Equal(["same|src=outbox", lone.Value.ToString("D") + "|"], await TextAsync(f, """
            SELECT r.business_id || '|' || coalesce(a.name || '=' || a.value, '') FROM runwick.wf_runs r LEFT JOIN runwick.wf_attributes a USING (run_id)
            ORDER BY r.created_at
            """));
        Assert.Equal(["permanent_failure|true"], await TextAsync(f, """
            SELECT j.terminal_reason || '|' || (a.error::text LIKE '%workflow_start_conflict%')
            FROM runwick.jobs j JOIN runwick.job_attempts a USING (application, job_id)
            WHERE j.job_name = 'runwick.workflow.start' AND j.state = 'failed'
            """));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_schedule_occurrence_starts_one_run_bound_to_its_job()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfsched"));
        await ScheduleCaseTests.OpenAsync(f); // activates the scheduler capability
        await using var w = Host(f, Quick(), r =>
        {
            r.AddSchedule("starts", WorkflowStartIntent.For(new CtlWorkflow("quick", 5))).Cron("* * * * *");
            r.AddScheduler(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(200);
                o.IdlePollInterval = TimeSpan.FromSeconds(1);
            });
        });
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.schedules").GetAwaiter().GetResult() == 1, Long, "schedule seeded");

        // Ten missed minutes under run-once are one occurrence: one job, one run. A minute boundary during the test may add an
        // ordinary occurrence, so the check is per occurrence: each one's job started exactly one run.
        await ScheduleStoreTests.RewindAsync(f, "starts", 10);
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE state = 'completed'").GetAwaiter().GetResult() >= 1,
            Long, "the occurrence's run");
        await Task.Delay(TimeSpan.FromSeconds(2));
        const string Occurrences = """
            SELECT count(*) FROM runwick.schedule_occurrences o
            JOIN runwick.schedules s ON s.application = o.application AND s.schedule_id = o.schedule_id
            WHERE s.schedule_key = 'starts' AND o.job_id IS NOT NULL
            """;
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE state = 'completed'").GetAwaiter().GetResult()
            == f.CountAsync(Occurrences).GetAwaiter().GetResult(), Long, "a run per occurrence");
        Assert.Equal(await f.CountAsync(Occurrences), await f.CountAsync("""
            SELECT count(*) FROM runwick.wf_runs r JOIN runwick.schedule_occurrences o ON o.job_id::text = r.business_id
            """));
        Assert.True(await Runs(f) is >= 1 and <= 2);
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_manual_trigger_starts_one_run_a_resent_trigger_replays_and_a_second_trigger_for_the_same_business_id_adds_no_run()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wftrig"));
        await ScheduleCaseTests.OpenAsync(f); // activates the scheduler capability
        await using var w = Host(f, Quick(), r =>
        {
            // Leap day only: no ordinary occurrence can interfere with the manual ones.
            r.AddSchedule("starts", WorkflowStartIntent.For(new CtlWorkflow("quick", 5), "trigger-1")).Cron("0 0 29 2 *");
            r.AddScheduler(o =>
            {
                o.PollInterval = TimeSpan.FromMilliseconds(200);
                o.IdlePollInterval = TimeSpan.FromSeconds(1);
            });
        });
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.schedules").GetAwaiter().GetResult() == 1, Long, "schedule seeded");
        var control = w.Services.GetRequiredService<Runwick.Management.IScheduleControl>();
        var actor = new Runwick.Management.ManagementActor("ops@example.test", "Operator", "test");

        var id = Guid.CreateVersion7();
        var first = await control.TriggerAsync("starts", 1, id, actor, "drill");
        Assert.True(first.Succeeded, first.Code);
        Assert.NotNull(first.JobId);
        var resent = await control.TriggerAsync("starts", 1, id, actor, "drill");
        // A resend through this API is a new command with the same trigger ID (Replayed is for the same command ID): the store links the existing occurrence.
        Assert.True(resent.Succeeded, resent.Code);
        Assert.Equal(first.JobId, resent.JobId);
        var second = await control.TriggerAsync("starts", 1, Guid.CreateVersion7(), actor, "again");
        Assert.True(second.Succeeded, second.Code);
        Assert.NotEqual(first.JobId, second.JobId);

        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.start' AND state = 'succeeded'")
            .GetAwaiter().GetResult() == 2, Long, "both trigger jobs ran");
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.wf_runs WHERE state = 'completed'").GetAwaiter().GetResult() == 1, Long, "the run");
        Assert.Equal(1, await Runs(f)); // two manual occurrences, one business ID: one run
        Assert.Equal(2, await f.CountAsync("SELECT count(*) FROM runwick.schedule_occurrences WHERE occurrence_kind = 'manual'"));
    }
}
