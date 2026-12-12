using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Workflows;
using static Runwick.Harness.Store.WorkflowSql;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

/// <summary>
/// Stuck-run races on every store (B8 coverage batch 3, plan WF07, WF08, WF09, WF26): wakes with every notification dropped and no
/// worker running, competing recovery scanners and signals, an obsolete timer delivered after a newer wait of the same name opened,
/// drain and reopen, a worker killed during cleanup, a paused queue, and parallel step bodies at the per-activation limit.
/// </summary>
public abstract class WorkflowRaceTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    static Task<WorkflowOutcome<string>> Result(WorkerHost w, WorkflowRunId run) => Client(w).WaitForResultAsync<string>(run).WaitAsync(Long);

    static async Task<string> State(DriverFixture f, WorkflowRunId run) =>
        (await TextAsync(f, "SELECT state FROM runwick.wf_runs WHERE run_id = @r", ("r", run.Value))).Single();

    static Task WaitState(DriverFixture f, WorkflowRunId run, string state) =>
        WorkerHost.WaitUntil(() => State(f, run).GetAwaiter().GetResult() == state, Long, $"run {run} {state}");

    static Task<long> Activations(DriverFixture f) =>
        CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation'");

    static Task<long> Unfinished(DriverFixture f) =>
        CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation' AND state <> 'succeeded'");

    static Task<List<string>> Waits(DriverFixture f, WorkflowRunId run) =>
        TextAsync(f, "SELECT kind || '|' || coalesce(event_name, '') || '|' || state FROM runwick.wf_waits WHERE run_id = @r ORDER BY state", ("r", run.Value));

    /// <summary>Drops every wake notification and local wake of the host, so it finds work by polling alone (as OBS-01 does).</summary>
    static WorkerHost Deaf(WorkerHost w)
    {
        w.Engine.NotificationsSuppressed = true;
        foreach (var pool in w.Engine.Pools)
        {
            pool.Wake.Suppressed = true;
        }

        return w;
    }

    Task SetAdmission(DriverFixture f, string mode) => Kind switch
    {
        StoreKind.Redis => Runwick.RunwickRedisMigrations.SetAdmissionModeAsync(RedisServer.Configuration, f.Application, mode, "ops"),
        StoreKind.Sqlite => Runwick.RunwickSqliteMigrations.SetAdmissionModeAsync(f.AdminConnectionString, f.Application, mode, "ops"),
        _ => Runwick.Postgres.Migrations.RunwickPostgresMigrations.SetAdmissionModeAsync(f.AdminConnectionString, f.Application, mode, "ops"),
    };

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    /// <summary>Pauses or resumes the default queue through the management session (any store kind).</summary>
    static async Task PauseQueue(DriverFixture f, WorkerHost w, bool paused)
    {
        var session = w.Services.GetRequiredService<IManagementSession>();
        var queue = (await session.ListQueuesAsync(Admin)).Items.Single(q => q.Name == "default");
        var result = paused
            ? await session.PauseQueueAsync(Admin, "default", Guid.CreateVersion7(), queue.Revision)
            : await session.ResumeQueueAsync(Admin, "default", Guid.CreateVersion7(), queue.Revision);
        Assert.True(result.Succeeded, result.Code);
    }

    /// <summary>Cancels the pending jobs the query names (<c>job_id::text || '|' || generation || '|' || revision</c>), as an operator would.</summary>
    static async Task LoseJobs(DriverFixture f, WorkerHost w, string sql, WorkflowRunId run)
    {
        var control = w.Services.GetRequiredService<IJobControl>();
        foreach (var row in await TextAsync(f, sql, ("r", run.Value)))
        {
            var parts = row.Split('|');
            Assert.Equal("cancelled", (await control.CancelAsync(new JobTarget(new JobId(Guid.Parse(parts[0])), int.Parse(parts[1], CultureInfo.InvariantCulture),
                long.Parse(parts[2], CultureInfo.InvariantCulture)), new ManagementActor("test", null, "test"), "test")).Effect);
        }
    }

    [Fact]
    [Trait("Case", "WF26")]
    [Trait("Case", "WF07")]
    public async Task A_signal_committed_with_no_worker_running_and_every_wake_dropped_wakes_the_run_once_by_polling()
    {
        await using var f = await Start("wfr_deaf");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!; // indefinite: no due time
        WorkflowRunId run;
        await using (var a = Deaf(Host(f, scripts, "worker-a")))
        {
            await a.StartAsync();
            run = (await Client(a).StartAsync(new SuiteWorkflow("wait"))).RunId;
            await WaitState(f, run, "waiting");
        }

        // The empty worker interval: no worker runs when the signal commits; its wake is the stored activation, nothing else.
        await using var producer = Host(f, scripts, "producer");
        Assert.Equal(SignalDisposition.Accepted, (await Client(producer).SignalAsync(run, "go", "polled", "m-1")).Disposition);
        Assert.Equal("ready", await State(f, run));
        Assert.Equal(2, await Activations(f));

        // A restarted worker hears no notification at all and still finds the one activation.
        await using var b = Deaf(Host(f, scripts, "worker-b"));
        await b.StartAsync();
        Assert.Equal("polled", (await Result(b, run)).Value);
        Assert.Equal(1, scripts.Count("invoke:wait") - 1); // the start, then exactly one wake
        Assert.Equal(2, await Activations(f));
        await WorkerHost.WaitUntil(() => Unfinished(f).GetAwaiter().GetResult() == 0, Long, "settled activations");
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_inbox WHERE run_id = @r AND consumed_by_wait IS NOT NULL", ("r", run.Value)));
        Assert.Equal(0, await Store(b).RepairAsync(100, CancellationToken.None)); // nothing left for recovery
    }

    [Fact]
    [Trait("Case", "WF26")]
    public async Task Two_recovery_scanners_racing_over_a_lost_activation_and_a_lost_timer_stage_one_of_each()
    {
        await using var f = await Start("wfr_scan");
        var scripts = new SuiteScripts();
        scripts.Scripts["quick"] = (_, _, _) => Task.FromResult("done");
        scripts.Scripts["timer"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never", TimeSpan.FromSeconds(1))).Value ?? "timed out";
        WorkflowRunId timer;
        await using (var w = Host(f, scripts))
        {
            await w.StartAsync();
            timer = (await Client(w).StartAsync(new SuiteWorkflow("timer"))).RunId;
            await WaitState(f, timer, "waiting");
        }

        // No worker: a ready run whose only activation an operator cancelled, and a parked run whose timer job is gone.
        await using var s1 = Host(f, scripts, "scanner-1");
        await using var s2 = Host(f, scripts, "scanner-2");
        var orphan = (await Client(s1).StartAsync(new SuiteWorkflow("quick"))).RunId;
        await LoseJobs(f, s1, """
            SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j JOIN runwick.wf_runs r ON r.activation_job = j.job_id
            WHERE r.run_id = @r
            """, orphan);
        await LoseJobs(f, s1, """
            SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j
            WHERE j.state = 'pending' AND j.job_id IN (SELECT timer_job FROM runwick.wf_waits WHERE run_id = @r)
            """, timer);
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        var before = await Activations(f);

        // Two scanners (two hosts, each with its own cursors) run their passes at the same moments.
        var repaired = 0;
        for (var i = 0; i < 4; i++)
        {
            var passes = await Task.WhenAll(Store(s1).RepairAsync(100, CancellationToken.None), Store(s2).RepairAsync(100, CancellationToken.None));
            repaired += passes.Sum();
        }

        Assert.Equal(2, repaired);
        Assert.Equal(before + 2, await Activations(f));
        Assert.Equal(0, (await Task.WhenAll(Store(s1).RepairAsync(100, CancellationToken.None), Store(s2).RepairAsync(100, CancellationToken.None))).Sum());

        await s1.StartAsync();
        Assert.Equal("done", (await Result(s1, orphan)).Value);
        Assert.Equal("timed out", (await Result(s1, timer)).Value);
        Assert.Equal((1, 2), (scripts.Count("invoke:quick"), scripts.Count("invoke:timer")));
    }

    [Fact]
    [Trait("Case", "WF07")]
    [Trait("Case", "WF26")]
    public async Task Two_signals_racing_from_two_processes_wake_the_waiting_run_once_and_the_loser_stays_buffered()
    {
        await using var f = await Start("wfr_wakers");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) =>
        {
            var first = await wf.ReadEventAsync<string>("go");
            await wf.WaitForEventAsync<string>("finish");
            return first.Value!;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var runs = new List<WorkflowRunId>();
        for (var i = 0; i < 6; i++)
        {
            runs.Add((await Client(w).StartAsync(new SuiteWorkflow("wait", i))).RunId);
        }

        foreach (var run in runs)
        {
            await WaitState(f, run, "waiting");
        }

        await w.StopAsync(); // no worker: each race leaves exactly what it stored
        await using var p1 = Host(f, scripts, "producer-1");
        await using var p2 = Host(f, scripts, "producer-2");
        var before = await Activations(f);
        foreach (var run in runs)
        {
            var both = await Task.WhenAll(Client(p1).SignalAsync(run, "go", "one", "a-" + run.Value), Client(p2).SignalAsync(run, "go", "two", "b-" + run.Value));
            Assert.All(both, r => Assert.Equal(SignalDisposition.Accepted, r.Disposition));
        }

        // One activation per run, whichever signal won; both messages stored, one consumed by the read.
        Assert.Equal(before + runs.Count, await Activations(f));
        foreach (var run in runs)
        {
            Assert.Equal("ready", await State(f, run));
            Assert.Equal(["0", "1"], await TextAsync(f,
                "SELECT (consumed_by_wait IS NOT NULL)::int FROM runwick.wf_inbox WHERE run_id = @r ORDER BY (consumed_by_wait IS NOT NULL)::int", ("r", run.Value)));
        }

        await using var again = Host(f, scripts, "worker-2");
        await again.StartAsync();
        foreach (var run in runs)
        {
            await WaitState(f, run, "waiting"); // on finish
            await Client(again).SignalAsync(run, "finish", "", "f-" + run.Value);
            Assert.Contains((await Result(again, run)).Value, new[] { "one", "two" });
        }

        Assert.Equal(before + 2 * runs.Count, await Activations(f));
        Assert.Equal(runs.Count * 3, scripts.Count("invoke:wait")); // start, the one wake, the finish
    }

    [Fact]
    [Trait("Case", "WF26")]
    public async Task An_obsolete_timer_delivered_after_a_newer_wait_of_the_same_name_opened_closes_nothing()
    {
        await using var f = await Start("wfr_obsolete");
        var scripts = new SuiteScripts();
        scripts.Scripts["three"] = async (_, wf, _) =>
        {
            var first = await wf.WaitForEventAsync<string>("go", TimeSpan.FromSeconds(4)); // answered early: its timer stays queued
            var second = await wf.WaitForEventAsync<string>("go", TimeSpan.FromMilliseconds(500)); // its timer fires first
            var third = await wf.WaitForEventAsync<string>("go", TimeSpan.FromMinutes(10)); // open when the first timer fires
            return $"{first.Value}|{(second.TimedOut ? "timed out" : second.Value)}|{(third.TimedOut ? "timed out" : third.Value)}";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("three"))).RunId;
        await WaitState(f, run, "waiting");
        var start = DateTimeOffset.UtcNow;
        await Client(w).SignalAsync(run, "go", "a", "m-1");

        // The newer wait's timer ran first (reverse of creation order) and the third wait is open.
        await WorkerHost.WaitUntil(() => Waits(f, run).GetAwaiter().GetResult().Count == 3 && State(f, run).GetAwaiter().GetResult() == "waiting", Long,
            "the third wait");
        Assert.Equal(["event|go|open", "event|go|resolved", "event|go|timed_out"], await Waits(f, run));

        // Then the first wait's timer falls due and runs: it must be a no-op on the open wait of the same name.
        var due = start + TimeSpan.FromSeconds(4.5) - DateTimeOffset.UtcNow;
        if (due > TimeSpan.Zero)
        {
            await Task.Delay(due);
        }

        await WorkerHost.WaitUntil(() => Unfinished(f).GetAwaiter().GetResult() == 1, Long, "every timer but the third's settled");
        Assert.Equal(["event|go|open", "event|go|resolved", "event|go|timed_out"], await Waits(f, run));
        Assert.Equal("waiting", await State(f, run));
        await Client(w).SignalAsync(run, "go", "c", "m-2");
        Assert.Equal("a|timed out|c", (await Result(w, run)).Value);
    }

    [Fact]
    [Trait("Case", "WF26")]
    [Trait("Case", "WF07")]
    public async Task A_signal_during_drain_keeps_its_fact_admits_nothing_and_the_run_wakes_once_after_reopen()
    {
        await using var f = await Start("wfr_drain");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("wait"))).RunId;
        await WaitState(f, run, "waiting");
        var before = await Activations(f); // the running worker signals: its handshake happened before the drain

        await SetAdmission(f, "drain");
        var refused = await Record.ExceptionAsync(() => Client(w).SignalAsync(run, "go", "kept", "d-1"));
        await Task.Delay(TimeSpan.FromSeconds(2.5)); // the worker keeps polling; drain admits nothing
        Assert.Equal(1, scripts.Count("invoke:wait"));
        Assert.Equal(before, await Activations(f));
        if (Kind == StoreKind.Redis)
        {
            // Redis keeps the fact and the wake without an activation job (24 §11): the run is ready until admission reopens.
            Assert.Null(refused);
            Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_inbox WHERE run_id = @r", ("r", run.Value)));
            Assert.Equal("ready", await State(f, run));
        }
        else
        {
            // PostgreSQL and SQLite cannot stage the activation job in drain, so the whole signal rolls back and the caller is told:
            // nothing stored, the run still waits, never a silent loss.
            Assert.IsType<AdmissionClosedException>(refused);
            Assert.Equal(0L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_inbox WHERE run_id = @r", ("r", run.Value)));
            Assert.Equal("waiting", await State(f, run));
        }

        await SetAdmission(f, "open");
        if (refused is not null)
        {
            Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(run, "go", "kept", "d-1")).Disposition);
        }

        WorkflowOutcome<string> outcome;
        try
        {
            outcome = await Result(w, run);
        }
        catch (TimeoutException ex)
        {
            // A stuck run explains itself: its state, inbox and activation jobs, and whether the worker still claims.
            var inbox = await TextAsync(f, "SELECT message_id || '|' || event_name || '|' || coalesce(consumed_by_wait, '') FROM runwick.wf_inbox WHERE run_id = @r ORDER BY seq",
                ("r", run.Value));
            var jobs = await TextAsync(f, "SELECT job_id::text || '|' || state || '|' || eligible_at::text FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation' ORDER BY created_at");
            throw new TimeoutException($"run {run} is {await State(f, run)}; inbox [{string.Join("; ", inbox)}]; activations [{string.Join("; ", jobs)}]; "
                + $"worker admission open {w.Engine.AdmissionOpen}, closed reason '{w.Engine.ClosedReason}'", ex);
        }

        Assert.Equal("kept", outcome.Value);
        Assert.Equal(2, scripts.Count("invoke:wait"));
        Assert.Equal(before + 1, await Activations(f));
        await WorkerHost.WaitUntil(() => Unfinished(f).GetAwaiter().GetResult() == 0, Long, "settled activations");
        Assert.Equal(0L, await CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE state = 'failed'")); // no false failure
    }

    [Fact]
    [Trait("Case", "WF08")]
    public async Task A_worker_killed_during_cleanup_after_its_refund_checkpoint_resumes_the_cleanup_without_refunding_twice()
    {
        await using var f = await Start("wfr_cleankill");
        var scripts = new SuiteScripts();
        var block = new TaskCompletionSource();
        var killed = true;
        scripts.Scripts["parked"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult(scripts.Hit("charge")));
            return (await wf.WaitForEventAsync<string>("approval")).Value!;
        };
        scripts.Cleanups["parked"] = async (wf, reason) =>
        {
            await wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("refund:" + reason)));
            if (killed)
            {
                scripts.Hit("dying");
                await block.Task; // worker A dies here: the refund is saved, the cleanup is not finished; it ignores cancellation
            }

            await wf.StepAsync("notify", () => Task.FromResult(scripts.Hit("notify")));
        };

        var a = Host(f, scripts, "worker-a");
        await a.StartAsync();
        var run = (await Client(a).StartAsync(new SuiteWorkflow("parked"))).RunId;
        await WaitState(f, run, "waiting");
        Assert.True(await Client(a).CancelAsync(run));
        await WorkerHost.WaitUntil(() => scripts.Count("dying") == 1, Long, "cleanup after the refund");
        Assert.Equal(["refund|succeeded"], await TextAsync(f, "SELECT name || '|' || state FROM runwick.wf_steps WHERE run_id = @r AND kind = 'cleanup'", ("r", run.Value)));

        killed = false;
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            await Record.ExceptionAsync(() => a.StopAsync(stop.Token));
        }

        await using var b = Host(f, scripts, "worker-b");
        await b.StartAsync();
        var outcome = await Result(b, run);
        Assert.Equal((WorkflowOutcomeStatus.Cancelled, RunwickErrorCodes.WorkflowCancelled), (outcome.Status, outcome.Error!.Code));
        Assert.Equal((1, 1, 1), (scripts.Count("charge"), scripts.Count("refund:Cancelled"), scripts.Count("notify")));
        Assert.Equal(["completed|cancelled"], await TextAsync(f, "SELECT cleanup_state || '|' || abandon_reason FROM runwick.wf_runs WHERE run_id = @r", ("r", run.Value)));
        Assert.Equal(["notify|succeeded", "refund|succeeded"], await TextAsync(f,
            "SELECT name || '|' || state FROM runwick.wf_steps WHERE run_id = @r AND kind = 'cleanup' ORDER BY name", ("r", run.Value)));
        block.SetResult();
        await a.DisposeAsync();
    }

    [Fact]
    [Trait("Case", "WF07")]
    public async Task A_wake_on_a_paused_queue_waits_for_resume_while_the_run_holds_one_activation()
    {
        await using var f = await Start("wfr_qpause");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("wait"))).RunId;
        await WaitState(f, run, "waiting");
        var before = await Activations(f);

        await PauseQueue(f, w, true);
        Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(run, "go", "held", "q-1")).Disposition);
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Equal("ready", await State(f, run)); // queued under normal admission: the activation exists but is not claimed
        Assert.Equal(before + 1, await Activations(f));
        Assert.Equal(1, scripts.Count("invoke:wait"));

        await PauseQueue(f, w, false);
        Assert.Equal("held", (await Result(w, run)).Value);
        Assert.Equal(before + 1, await Activations(f));
        Assert.Equal(2, scripts.Count("invoke:wait"));
    }

    [Theory]
    [Trait("Case", "WF09")]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    public async Task Parallel_step_bodies_at_the_limit_minus_one_at_and_plus_one_never_run_more_than_32_at_once_and_each_runs_once(int width)
    {
        await using var f = await Start("wfr_fan" + width);
        var scripts = new SuiteScripts();
        var running = 0;
        var peak = 0;
        var started = 0;
        var gate = new object();
        scripts.Scripts["fan"] = async (input, wf, _) =>
        {
            var results = await Task.WhenAll(Enumerable.Range(0, input.N).Select(i => wf.StepAsync("part", async () =>
            {
                lock (gate)
                {
                    running++;
                    peak = Math.Max(peak, running);
                    started++;
                }

                scripts.Hit("body:" + i);

                // Hold each body until as many as the limit allows have started (or a bound passes), so a limit that is not enforced shows.
                var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                while (Volatile.Read(ref started) < Math.Min(input.N, 32) && DateTime.UtcNow < until)
                {
                    await Task.Delay(10);
                }

                await Task.Delay(50);
                lock (gate)
                {
                    running--;
                }

                return i;
            }, key: i.ToString(CultureInfo.InvariantCulture))));
            return results.Sum().ToString(CultureInfo.InvariantCulture);
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("fan", width))).RunId;
        Assert.Equal((width * (width - 1) / 2).ToString(CultureInfo.InvariantCulture), (await Result(w, run)).Value);
        Assert.Equal(Math.Min(width, 32), peak);
        Assert.All(Enumerable.Range(0, width), i => Assert.Equal(1, scripts.Count("body:" + i)));
        Assert.Equal((long)width, await CountAsync(f, "SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r AND state = 'succeeded'", ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF10")]
    public async Task The_step_cap_refuses_the_next_step_across_activations_and_a_continuation_at_the_cap_starts_a_fresh_run()
    {
        await using var f = await Start("wfr_cap");
        var scripts = new SuiteScripts();
        const int Cap = 10_000;
        scripts.Scripts["cap"] = async (input, wf, _) =>
        {
            if (input.N == 1)
            {
                return "successor:" + await wf.StepAsync("after", () => Task.FromResult(scripts.Hit("after")));
            }

            // 10,000 steps in batches of 32 parallel keyed bodies, then a park, so a fresh activation replays and counts them.
            for (var from = 0; from < Cap; from += 32)
            {
                await Task.WhenAll(Enumerable.Range(from, Math.Min(32, Cap - from)).Select(i =>
                    wf.StepAsync("s", () => Task.FromResult(scripts.Hit("ran")), key: i.ToString(CultureInfo.InvariantCulture))));
            }

            await wf.SleepAsync("park", TimeSpan.FromMilliseconds(100));
            try
            {
                await wf.StepAsync("one-too-many", () => Task.FromResult(scripts.Hit("over")));
            }
            catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowLimitExceeded)
            {
                scripts.Hit("refused");
            }

            await wf.ContinueAsNewAsync(new SuiteWorkflow("cap", 1));
            return "unreachable";
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("cap"))).RunId;

        // 10,000 sequential store writes, then a replay of them all: volume, not timing, so the wait is long.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await Client(w).WaitForResultAsync<string>(run).WaitAsync(TimeSpan.FromMinutes(15));
        TestContext.Current.SendDiagnosticMessage($"step cap run on {Kind}: {clock.Elapsed}");
        Assert.Equal("successor:1", outcome.Value);
        Assert.Equal((Cap, 0, 1, 1), (scripts.Count("ran"), scripts.Count("over"), scripts.Count("refused"), scripts.Count("after")));
        Assert.Equal(["continued"], await TextAsync(f, "SELECT state FROM runwick.wf_runs WHERE run_id = @r", ("r", run.Value)));
        Assert.Equal((long)Cap, await CountAsync(f, "SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r AND kind = 'step'", ("r", run.Value)));
        Assert.Equal(["1|completed|1"], await TextAsync(f, """
            SELECT b.chain_depth || '|' || b.state || '|' || (SELECT count(*) FROM runwick.wf_steps s WHERE s.run_id = b.run_id)
            FROM runwick.wf_runs a JOIN runwick.wf_runs b ON b.run_id = a.successor_run_id WHERE a.run_id = @r
            """, ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF07")]
    public async Task A_worker_shut_down_during_a_woken_activation_hands_the_wake_to_the_next_worker_under_the_same_key_and_one_activation()
    {
        await using var f = await Start("wfr_shutwake");
        var scripts = new SuiteScripts();
        var keys = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["wake"] = async (_, wf, _) =>
        {
            var go = await wf.WaitForEventAsync<string>("go");
            return await wf.StepAsync("ship", async s =>
            {
                keys.Enqueue(s.IdempotencyKey);
                if (scripts.Hit("ship") == 1)
                {
                    entered.SetResult();
                    await Task.Delay(Timeout.Infinite, s.CancellationToken); // shutdown cancels the body; its try is not saved
                }

                return "shipped " + go.Value;
            });
        };

        // Two executions per activation: a shutdown is not a failure, so it must not use up the budget either.
        var a = Host(f, scripts, "worker-a", maxExecutions: 2);
        await a.StartAsync();
        var run = (await Client(a).StartAsync(new SuiteWorkflow("wake"))).RunId;
        await WaitState(f, run, "waiting");
        await Client(a).SignalAsync(run, "go", "now", "g-1");
        await entered.Task.WaitAsync(Long);
        await a.StopAsync(); // graceful shutdown during the woken activation
        await a.DisposeAsync();

        await using var b = Host(f, scripts, "worker-b", maxExecutions: 2);
        await b.StartAsync();
        Assert.Equal("shipped now", (await Result(b, run)).Value);
        Assert.Equal(2, scripts.Count("ship"));
        Assert.Single(keys.Distinct());
        Assert.Equal(2, await Activations(f)); // the start and the one wake; the shutdown retook the same job
        await WorkerHost.WaitUntil(() => Unfinished(f).GetAwaiter().GetResult() == 0, Long, "settled activations");
        Assert.Equal(0L, await CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE state = 'failed'"));
    }
}
