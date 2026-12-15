using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Redis.Store;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Redis.Tests;

/// <summary>
/// Workflows on Redis (24 §16, layout 4) beyond the shared bodies (WorkflowTestsBase, WorkflowLifecycleTestsBase and
/// WorkflowControlTestsBase run below on Redis too): the first proof and signal race read through the Redis probe, concurrent
/// any-group signals, controls, start intents, and the Redis-only cases (an interrupted commit script, an early signal racing a
/// park, recovery sweeps in real time, drain gates, retention, limits and the layout upgrade).
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B4")]
public sealed class RedisWorkflowTests
{
    static readonly ControlActor Operator = new("ops@example.test", "Operator", "test", "test reason");

    static Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static Task<WorkflowOutcome<string>> Result(WorkerHost w, WorkflowRunId run) => Client(w).WaitForResultAsync<string>(run).WaitAsync(Long);

    [Fact]
    [Trait("Case", "WF09")]
    public async Task Child_repair_limits_each_page_and_wraps_at_the_original_end()
    {
        await using var f = await Start("wf_kids");
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var hash = RedisServer.Key(f.Application, "wf:kids");
        var index = RedisServer.Key(f.Application, "wf:kids:ix");
        // A missing child of an already purged parent needs only link cleanup.
        async Task Seed(int n)
        {
            var id = n.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);
            await db.HashSetAsync(hash, id, $"{Guid.NewGuid():N}|wait");
            await db.SortedSetAddAsync(index, id, 0);
        }

        await Seed(2);
        await Seed(3);
        Assert.Equal(1, await store.RepairAsync(1, Ct));
        await Seed(1);
        await Seed(4);
        Assert.Equal(1, await store.RepairAsync(1, Ct));
        Assert.Equal(0, await store.RepairAsync(1, Ct)); // end of the original sweep
        Assert.Equal(2, await db.HashLengthAsync(hash));
        Assert.Equal(2, await db.SortedSetLengthAsync(index));
        Assert.Equal(2, await store.RepairAsync(2, Ct));
        Assert.Equal(0, await db.HashLengthAsync(hash));
        Assert.Equal(0, await db.SortedSetLengthAsync(index));
    }

    [Fact]
    [Trait("Case", "WF-FIRST-PROOF")]
    public async Task First_proof_charge_survives_a_killed_worker_the_wait_frees_the_slot_and_a_signal_completes_the_run()
    {
        await using var f = await Start("wf_first");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        var block = new TaskCompletionSource();
        var killWorkerA = true;
        scripts.Scripts["order"] = async (_, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () =>
            {
                scripts.Hit("charge");
                return Task.FromResult("ch-42");
            });
            if (killWorkerA)
            {
                scripts.Hit("killed");
                await block.Task;
            }

            var approval = await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("ship", () =>
            {
                scripts.Hit("ship");
                return Task.CompletedTask;
            });
            return charge + ":" + approval.Value;
        };

        var a = Host(f, scripts, "worker-a");
        var run = (await Client(a).StartAsync(new SuiteWorkflow("order"), new WorkflowStartOptions { BusinessId = "order-42" })).RunId;
        await a.StartAsync();
        await WorkerHost.WaitUntil(() => scripts.Count("killed") == 1, Long, "worker A after the charge");
        Assert.Equal(["charge|succeeded|1"], await p.StepsAsync(run));

        killWorkerA = false;
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            await Record.ExceptionAsync(() => a.StopAsync(stop.Token));
        }

        await using var b = Host(f, scripts, "worker-b");
        await b.StartAsync();
        await WaitRunState(p, run, "waiting");
        Assert.Equal((1, 0), (scripts.Count("charge"), scripts.Count("ship")));

        // One execution slot: an unrelated job runs while the run waits.
        await b.DispatchAsync("unrelated");
        await WorkerHost.WaitUntil(() => b.Script.Completed.ContainsKey("unrelated"), Long, "unrelated job");
        Assert.Equal("waiting", await p.RunStateAsync(run));

        Assert.Equal(SignalDisposition.Accepted, (await Client(b).SignalAsync(run, "approval", "approved", "msg-1")).Disposition);
        var outcome = await Result(b, run);
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ch-42:approved"), (outcome.Status, outcome.Value));
        Assert.Equal((1, 1), (scripts.Count("charge"), scripts.Count("ship")));
        Assert.Equal(["charge|succeeded|1", "ship|succeeded|1"], await p.StepsAsync(run));
        Assert.Equal(["charge|1|succeeded", "ship|1|succeeded"], await p.AttemptsAsync(run));
        Assert.Equal(["event|resolved"], await p.WaitsAsync(run));
        Assert.Equal((1, 1), await p.InboxAsync(run));
        Assert.Equal((1, 1), await p.CountsAsync());
        Assert.Equal(2, await p.ActivationsAsync());
        await WorkerHost.WaitUntil(() => p.ActivationsAsync(unfinishedOnly: true).GetAwaiter().GetResult() == 0, Long, "settled activations");
        block.SetResult();
        await a.DisposeAsync();
    }

    [Fact]
    [Trait("Case", "WF-SIGNAL-RACE")]
    public async Task A_signal_while_running_is_consumed_in_the_same_activation_and_one_while_waiting_creates_one_activation()
    {
        await using var f = await Start("wf_signal");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        var gate = new TaskCompletionSource();
        scripts.Scripts["running"] = async (_, wf, _) =>
        {
            await wf.StepAsync("hold", async () =>
            {
                scripts.Hit("hold");
                await gate.Task;
            });
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        scripts.Scripts["waiting"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        var running = (await client.StartAsync(new SuiteWorkflow("running"))).RunId;
        await WorkerHost.WaitUntil(() => scripts.Count("hold") == 1, Long, "step body running");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(running, "go", "early", "r-1")).Disposition);
        gate.SetResult();
        Assert.Equal("early", (await Result(w, running)).Value);
        Assert.Equal(1, await p.ActivationsAsync());
        Assert.DoesNotContain("event|open", await p.WaitsAsync(running));

        var waiting = (await client.StartAsync(new SuiteWorkflow("waiting"))).RunId;
        await WaitRunState(p, waiting, "waiting");
        Assert.Equal(2, await p.ActivationsAsync());
        await w.StopAsync();
        await using var again = Host(f, scripts);
        client = Client(again);
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(waiting, "go", "first", "w-1")).Disposition);
        Assert.Equal("ready", await p.RunStateAsync(waiting));
        Assert.Equal(3, await p.ActivationsAsync());
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(waiting, "go", "changed body", "w-1")).Disposition);
        Assert.Equal(3, await p.ActivationsAsync());
        Assert.Equal((1, 1), await p.InboxAsync(waiting)); // the wake consumed it

        await again.StartAsync();
        Assert.Equal("first", (await Result(again, waiting)).Value);
        Assert.Equal(3, await p.ActivationsAsync());
        Assert.Equal(SignalDisposition.RunClosed, (await Client(again).SignalAsync(waiting, "go", "late", "w-2")).Disposition);
        await Assert.ThrowsAsync<WorkflowException>(() => Client(again).SignalAsync(new WorkflowRunId(Guid.NewGuid()), "go", "x", "u-1"));
    }

    [Fact]
    [Trait("Case", "WF36")]
    public async Task An_any_group_takes_the_first_member_once_and_an_all_group_resolves_only_when_complete()
    {
        await using var f = await Start("wf36");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["any"] = async (_, wf, _) =>
            (await wf.WaitForAnyAsync("pay", [EventSpec.For<string>("paid"), EventSpec.For<string>("declined")])).Value!.Member.EventName;
        scripts.Scripts["all"] = async (_, wf, _) =>
            (await wf.WaitForAllAsync("both", [EventSpec.For<string>("a"), EventSpec.For<string>("b")])).TimedOut ? "late" : "both";
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        var any = (await client.StartAsync(new SuiteWorkflow("any"))).RunId;
        await WaitRunState(p, any, "waiting");
        await Task.WhenAll(client.SignalAsync(any, "declined", "no", "d-1"), client.SignalAsync(any, "paid", "yes", "p-1"));
        Assert.Contains((await Result(w, any)).Value, new[] { "paid", "declined" });
        Assert.Equal(2, await p.ActivationsAsync());

        var all = (await client.StartAsync(new SuiteWorkflow("all"))).RunId;
        await WaitRunState(p, all, "waiting");
        await client.SignalAsync(all, "a", "1", "a-1");
        await Task.Delay(300);
        Assert.Equal("waiting", await p.RunStateAsync(all)); // no partial wake
        await client.SignalAsync(all, "b", "2", "b-1");
        Assert.Equal("both", (await Result(w, all)).Value);
        Assert.Equal(4, await p.ActivationsAsync());
    }

    [Fact]
    [Trait("Case", "WF35")]
    public async Task Controls_pause_resume_retry_and_cancel_with_receipt_replay_and_revision_checks()
    {
        await using var f = await Start("wfctl");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["pause"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        scripts.Scripts["flaky"] = async (_, wf, _) =>
            await wf.StepAsync("charge", () => scripts.Hit("charge") <= 3 ? throw new InvalidOperationException("down") : Task.FromResult("ok"));
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var control = w.Services.GetRequiredService<IWorkflowControl>();
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        async Task<WorkflowCommand> Cmd(WorkflowRunId run)
        {
            var row = (await store.GetAsync(run.Value, CancellationToken.None))!;
            return new WorkflowCommand(Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation);
        }

        var run = (await Client(w).StartAsync(new SuiteWorkflow("pause"))).RunId;
        await WaitRunState(p, run, "waiting");
        var pause = await Cmd(run);
        // A separate operator host has no concurrent worker reads. Even with
        // substantial history a pause must not fetch any of the record hashes.
        await using var op = Host(f, scripts, "operator");
        var client = op.Services.GetRequiredService<RedisStore>().Runner.Client;
        var keys = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var prefix = "wf:" + run.Value.ToString("N");
        client.Traced = (script, args, _) =>
        {
            if (script.Name == "wf_read")
            {
                foreach (var arg in args)
                {
                    if ((string?)arg is { } key && key.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        keys.Enqueue(key);
                    }
                }
            }
        };
        var applied = await op.Services.GetRequiredService<IWorkflowControl>().PauseAsync(pause);
        client.Traced = null;
        Assert.Equal([prefix], keys.Distinct());
        Assert.True(applied is { Status: StoreStatus.Applied, Value.Effect: "paused" }, applied.ToString());
        var replay = await control.PauseAsync(pause);
        Assert.True(replay is { Status: StoreStatus.Applied, Replayed: true } && replay.Value!.Revision == applied.Value!.Revision, replay.ToString());
        var stale = await control.PauseAsync(pause with { CommandId = Guid.CreateVersion7() });
        Assert.Equal((StoreStatus.VersionConflict, "revision_conflict"), (stale.Status, stale.Error!.Code));
        var again = await control.PauseAsync(await Cmd(run));
        Assert.Equal((StoreStatus.InvalidState, "workflow_paused"), (again.Status, again.Error!.Code));

        // A signal while paused is held: the run is ready with no activation until resume.
        Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(run, "go", "hi", "g-1")).Disposition);
        Assert.Equal(("ready", null), (await p.RunStateAsync(run), await p.RunFieldAsync(run, "activation_job")));
        Assert.Equal(StoreStatus.Applied, (await control.ResumeAsync(await Cmd(run))).Status);
        Assert.Equal("hi", (await Result(w, run)).Value);
        Assert.Equal(["WorkflowPause", "WorkflowResume"], await p.HistoryAsync(run));
        var commands = await RedisWorkflowIndexTests.MonitorAsync(async () =>
        {
            var first = Assert.Single((await store.ReadHistoryAsync(run.Value, null, 1, Ct))!.History);
            Assert.Equal(pause.CommandId, first.CommandId);
            var second = Assert.Single((await store.ReadHistoryAsync(run.Value, (first.ResultingRevision, first.CommandId), 1, Ct))!.History);
            Assert.Equal(WorkflowAction.Resume, second.Operation);
            Assert.Empty((await store.ReadHistoryAsync(run.Value, (second.ResultingRevision, second.CommandId), 1, Ct))!.History);
        });
        var historyReads = commands.Where(c => c.Contains(" lua]", StringComparison.Ordinal) && c.Contains(prefix + ":h\"", StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(historyReads, c => c.Contains("HGETALL", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, historyReads.Count(c => c.Contains("HGET", StringComparison.OrdinalIgnoreCase)));
        var closed = await control.CancelAsync(await Cmd(run));
        Assert.Equal((StoreStatus.InvalidState, "workflow_run_closed"), (closed.Status, closed.Error!.Code));

        // Retry after exhausted tries: a fresh budget, one more activation.
        var flaky = (await Client(w).StartAsync(new SuiteWorkflow("flaky"))).RunId;
        await WaitRunState(p, flaky, "needs_attention");
        var stepId = await p.StepIdAsync(flaky, "charge");
        var retry = await Cmd(flaky);
        Assert.Equal("retrying", (await control.RetryStepAsync(retry, stepId)).Value!.Effect);
        Assert.True((await control.RetryStepAsync(retry, stepId)).Replayed);
        Assert.Equal("ok", (await Result(w, flaky)).Value);
        Assert.Equal(["WorkflowRetryStep"], await p.HistoryAsync(flaky));
    }

    [Fact]
    [Trait("Case", "WF12")]
    public async Task A_start_intent_job_starts_one_run_per_business_id_and_refuses_a_changed_input()
    {
        await using var f = await Start("wfintent");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["quick"] = (input, _, _) => Task.FromResult("q" + input.N);
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var dispatcher = w.Services.GetRequiredService<IJobDispatcher>();
        await dispatcher.DispatchAsync(WorkflowStartIntent.For(new SuiteWorkflow("quick", 1), "same"));
        await dispatcher.DispatchAsync(WorkflowStartIntent.For(new SuiteWorkflow("quick", 1), "same"));
        await dispatcher.DispatchAsync(WorkflowStartIntent.For(new SuiteWorkflow("quick", 2)));
        await dispatcher.DispatchAsync(WorkflowStartIntent.For(new SuiteWorkflow("quick", 3), "same"));
        await WorkerHost.WaitUntil(() => p.CountsAsync().GetAwaiter().GetResult().Runs == 2
            && p.ActivationsAsync(unfinishedOnly: true).GetAwaiter().GetResult() == 0, Long, "two runs");
        await Task.Delay(500);
        Assert.Equal(2, (await p.CountsAsync()).Runs);
    }

    [Fact]
    [Trait("Case", "WF12")]
    [Trait("Case", "WF30")]
    public async Task A_caller_transaction_is_refused_on_redis_with_workflows_unsupported_and_nothing_is_saved()
    {
        // 24 §15.3: Redis has no caller transaction. Both SQL stores' step and start APIs refuse a Redis run by name, before the
        // body runs, and leave no step, no checkpoint and no job behind.
        await using var f = await Start("wf_notx");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["tx"] = async (_, wf, _) =>
        {
            var codes = new List<string>();
            try
            {
                await Runwick.Postgres.PostgresWorkflowContextExtensions.StepInTransactionAsync(wf, "pg-step", (_, _) => Task.FromResult(scripts.Hit("pg-body")));
            }
            catch (WorkflowException e)
            {
                codes.Add(e.Code);
            }

            try
            {
                await Runwick.Sqlite.SqliteWorkflowContextExtensions.StepInTransactionAsync(wf, "sq-step", (_, _) => Task.FromResult(scripts.Hit("sq-body")));
            }
            catch (WorkflowException e)
            {
                codes.Add(e.Code);
            }

            return string.Join(",", codes);
        };

        await using var w = Host(f, scripts);
        Assert.Null(w.Services.GetService<Runwick.Postgres.IPostgresWorkflowStarter>());
        Assert.Null(w.Services.GetService<Runwick.Sqlite.ISqliteWorkflowStarter>());
        Assert.Throws<InvalidOperationException>(() => w.Services.GetRequiredService<Runwick.Postgres.IPostgresWorkflowStarter>());
        Assert.Throws<InvalidOperationException>(() => w.Services.GetRequiredService<Runwick.Sqlite.ISqliteWorkflowStarter>());
        var run = (await Client(w).StartAsync(new SuiteWorkflow("tx"))).RunId;
        await w.StartAsync();
        Assert.Equal(RunwickErrorCodes.WorkflowsUnsupported + "," + RunwickErrorCodes.WorkflowsUnsupported, (await Result(w, run)).Value);
        Assert.Equal(0, scripts.Count("pg-body") + scripts.Count("sq-body"));
        Assert.Empty(await p.StepsAsync(run));
        Assert.Equal(1, (await p.CountsAsync()).Runs);
    }

    [Fact]
    [Trait("Case", "WF-REDIS-RACE")]
    public async Task An_early_signal_racing_a_park_is_consumed_once_and_wakes_at_most_one_activation()
    {
        // 24 §2.2 on Redis: the signal and the park are separate scripts that check the run's cas; whichever commits second reads
        // again. Each run either consumes the message before parking (one activation) or parks and is woken once (two).
        await using var f = await Start("wf_race");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["race"] = async (input, wf, _) =>
        {
            await wf.StepAsync("before", () => Task.FromResult(scripts.Hit("before:" + input.N)));
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        await using var w = Host(f, scripts, concurrency: 8);
        await w.StartAsync();
        var client = Client(w);
        var runs = new List<WorkflowRunId>();
        for (var i = 0; i < 24; i++)
        {
            runs.Add((await client.StartAsync(new SuiteWorkflow("race", i))).RunId);
        }

        // Signals land while the activations run, at varied moments before, during and after each park.
        await Task.WhenAll(runs.Select(async (run, i) =>
        {
            await Task.Delay(i * 7 % 60);
            Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "go", "v" + i, "m-" + i)).Disposition);
        }));
        foreach (var (run, i) in runs.Select((r, i) => (r, i)))
        {
            Assert.Equal("v" + i, (await Result(w, run)).Value);
            Assert.Equal((1, 1), await p.InboxAsync(run));
            Assert.Equal(1, scripts.Count("before:" + i));
        }

        await WorkerHost.WaitUntil(() => p.ActivationsAsync(unfinishedOnly: true).GetAwaiter().GetResult() == 0, Long, "settled");
        var activations = await p.ActivationsAsync();
        Assert.InRange(activations, runs.Count, 2 * runs.Count);
        // One activation per start and one per park (each park is woken once): no duplicate or stale wake.
        var parks = 0;
        foreach (var run in runs)
        {
            parks += int.Parse((await p.RunFieldAsync(run, "activation_seq"))!, System.Globalization.CultureInfo.InvariantCulture) - 1;
        }

        Assert.Equal(runs.Count + parks, activations);
    }

    [Fact]
    [Trait("Case", "WF-REDIS-INTERRUPT")]
    public async Task A_signal_commit_interrupted_after_each_write_is_finished_by_recovery_and_the_resend_is_a_duplicate()
    {
        await using var f = await Start("wf_intr");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;

        // No worker: each run is parked by a worker host first, then signalled with the store interrupted after write n.
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var runs = new List<WorkflowRunId>();
        for (var i = 0; i < 12; i++)
        {
            runs.Add((await client.StartAsync(new SuiteWorkflow("wait", i))).RunId);
        }

        foreach (var run in runs)
        {
            await WaitRunState(p, run, "waiting");
        }

        await w.StopAsync();
        await using var producer = Host(f, scripts, "producer");
        var redis = producer.Services.GetRequiredService<RedisStore>();
        var pclient = Client(producer);
        var interrupted = 0;
        var n = 1;
        foreach (var run in runs)
        {
            redis.Runner.Client.FailAfter = n++;
            try
            {
                await pclient.SignalAsync(run, "go", "x", "m-" + run.Value.ToString("N"));
            }
            catch (Exception ex) when (ex is StoreOutcomeUnknownException or WorkflowException)
            {
                interrupted++;
            }
            finally
            {
                redis.Runner.Client.FailAfter = 0;
            }

            // The resend (after recovery finished the stored intent) finds the message: exactly one message, one wake.
            var resend = await pclient.SignalAsync(run, "go", "x", "m-" + run.Value.ToString("N"));
            Assert.Contains(resend.Disposition, new[] { SignalDisposition.Duplicate, SignalDisposition.Accepted });
            Assert.Equal((1, 1), await p.InboxAsync(run));
            Assert.Equal("ready", await p.RunStateAsync(run));
        }

        Assert.True(interrupted > 0, "no call was interrupted");
        Assert.Equal(runs.Count * 2, await p.ActivationsAsync());
        await using var again = Host(f, scripts, "worker-2");
        await again.StartAsync();
        foreach (var run in runs)
        {
            Assert.Equal("x", (await Result(again, run)).Value);
        }

        Assert.Equal(runs.Count * 2, scripts.Count("invoke:wait"));
    }

    static async Task LoseJobAsync(DriverFixture f, string job) =>
        await (await RedisServer.AdminAsync()).GetDatabase().HashSetAsync(RedisServer.Key(f.Application, "job:" + Guid.Parse(job).ToString("N")), "state", "cancelled");

    [Fact]
    [Trait("Case", "WF-RECOVERY-TIMER")]
    public async Task Recovery_pages_equal_due_waits_within_one_run_and_advances_past_healthy_timers()
    {
        await using var f = await Start("wf_tiedwaits");
        var scripts = new SuiteScripts();
        var due = DateTimeOffset.UtcNow.AddHours(1);
        scripts.Scripts["three"] = async (_, wf, _) =>
        {
            await wf.SleepUntilAsync("a", due);
            return "awake";
        };
        WorkflowRunId run;
        // The handler suspends at its first sleep. Exercise the store's
        // multi-wait park directly, with three distinct real timer jobs.
        await using (var worker = WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1,
            services: s => s.AddSingleton(scripts), configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>(),
            overrides: s =>
            {
                var inner = s.Last(d => d.ServiceType == typeof(IWorkflowStore));
                s.Add(ServiceDescriptor.Singleton<IWorkflowStore>(sp => new CountingStore(
                    inner.ImplementationFactory is { } make ? (IWorkflowStore)make(sp) : (IWorkflowStore)inner.ImplementationInstance!, new())
                {
                    ParkWaits = waits => [waits.Single(), waits[0] with { WaitId = "b" }, waits[0] with { WaitId = "c" }],
                }));
            }))
        {
            await worker.StartAsync();
            run = (await Client(worker).StartAsync(new SuiteWorkflow("three"))).RunId;
            await WaitRunState(Probe(f), run, "waiting");
        }

        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var waits = RedisServer.Key(f.Application, $"wf:{run.Value:N}:w");
        var index = RedisServer.Key(f.Application, "wf:ix:timers");
        async Task<string[]> Timers() => [.. (await db.HashGetAllAsync(waits)).OrderBy(e => (string)e.Name!, StringComparer.Ordinal)
            .Select(e => (string)JsonNode.Parse((string)e.Value!)!["TimerJob"]!)];
        var original = await Timers();
        Assert.Equal(3, original.Length);
        await LoseJobAsync(f, original[1]);
        await LoseJobAsync(f, original[2]);
        await RedisWorkflowRows.UpdateDueAsync(f.Application, "UPDATE runwick.wf_waits SET due_at = @due WHERE due_at IS NOT NULL",
            [("due", DateTimeOffset.UtcNow.AddMinutes(-1))]);

        await using var scanner = Host(f, scripts, "scanner");
        var store = scanner.Services.GetRequiredService<IWorkflowStore>();
        Assert.Equal(0, await store.RepairAsync(1, Ct)); // only the healthy timer fits
        Assert.Equal(original, await Timers());
        Assert.Equal(1, await store.RepairAsync(1, Ct));
        var second = await Timers();
        Assert.NotEqual(original[1], second[1]);
        Assert.Equal(original[2], second[2]);
        Assert.Equal(1, await store.RepairAsync(1, Ct));
        Assert.NotEqual(original[2], (await Timers())[2]);
        Assert.Equal(3L, await db.SortedSetLengthAsync(index));

        var row = (await store.GetAsync(run.Value, Ct))!;
        var control = scanner.Services.GetRequiredService<IWorkflowControl>();
        var cancel = await control.CancelAsync(new WorkflowCommand(Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation));
        Assert.Equal(StoreStatus.Applied, cancel.Status);
        Assert.Equal(0L, await db.SortedSetLengthAsync(index));
    }

    [Fact]
    [Trait("Case", "WF-RECOVERY-TIMER")]
    public async Task Recovery_wraps_back_to_an_earlier_lost_timer_while_later_timers_keep_falling_due()
    {
        await using var f = await Start("wf_recwrap");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["long"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("a", TimeSpan.FromHours(1))).Value ?? "-";
        var runs = new List<WorkflowRunId>();
        await using (var w = Host(f, scripts))
        {
            await w.StartAsync();
            for (var i = 0; i < 5; i++)
            {
                runs.Add((await Client(w).StartAsync(new SuiteWorkflow("long", i))).RunId);
            }

            foreach (var run in runs)
            {
                await WaitRunState(p, run, "waiting");
            }
        }

        // No worker from here: each timer job stays pending, so a due wait's timer is healthy until it is lost.
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        async Task<JsonObject> Wait(WorkflowRunId run) => (await db.HashGetAllAsync(RedisServer.Key(f.Application, "wf:" + run.Value.ToString("N") + ":w")))
            .Select(e => JsonNode.Parse((string)e.Value!)!.AsObject()).Single(x => x["DueAt"] is not null);
        async Task FallDue(WorkflowRunId run)
        {
            // Schedule each crossing only after the preceding page. Under
            // load all five original deadlines could precede the first scan.
            await RedisWorkflowRows.UpdateDueAsync(f.Application,
                "UPDATE runwick.wf_waits SET due_at = now() - @ago WHERE run_id = @r AND due_at IS NOT NULL",
                [("ago", TimeSpan.FromMilliseconds(-100)), ("r", run.Value)]);
            var wait = await Wait(run);
            Assert.Equal("open", (string?)wait["State"]);
            var due = DateTimeOffset.Parse((string)wait["DueAt"]!, System.Globalization.CultureInfo.InvariantCulture);
            var server = db.Multiplexer.GetServer(db.Multiplexer.GetEndPoints()[0]);
            while (await server.TimeAsync() < due.UtcDateTime)
            {
                await Task.Delay(20, Ct);
            }
        }

        await using var producer = Host(f, scripts, "producer");
        var store = producer.Services.GetRequiredService<IWorkflowStore>();

        // r3-redis B2: a page of one passes the first due wait while its timer is healthy; then that timer is lost while one more wait
        // falls due before every pass. A sweep whose cutoff moved with each pass would follow them and never come back.
        await FallDue(runs[0]);
        Assert.Equal(0, await store.RepairAsync(1, CancellationToken.None));
        await LoseJobAsync(f, (string)(await Wait(runs[0]))["TimerJob"]!);
        var repaired = 0;
        foreach (var run in runs.Skip(1))
        {
            await FallDue(run);
            repaired += await store.RepairAsync(1, CancellationToken.None);
        }

        Assert.Equal(1, repaired);
    }

    [Fact]
    [Trait("Case", "WF-RECOVERY")]
    public async Task Recovery_wraps_back_to_an_earlier_run_without_an_activation_while_newer_runs_keep_arriving()
    {
        await using var f = await Start("wf_recsweep");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;

        // No worker: each started run is ready with a pending activation job, and run IDs grow with time.
        await using var producer = Host(f, scripts, "producer");
        var store = producer.Services.GetRequiredService<IWorkflowStore>();
        var first = (await Client(producer).StartAsync(new SuiteWorkflow("wait"))).RunId;
        Assert.Equal(0, await store.RepairAsync(1, CancellationToken.None));

        // r3-redis B2: the first run's activation is lost after a page of one passed it, while a newer active run arrives before every
        // pass. A sweep without a fixed end would follow the newer runs and never come back to it.
        await LoseJobAsync(f, (await p.RunFieldAsync(first, "activation_job"))!);
        var repaired = 0;
        for (var i = 1; i <= 4; i++)
        {
            await Client(producer).StartAsync(new SuiteWorkflow("wait", i));
            repaired += await store.RepairAsync(1, CancellationToken.None);
        }

        Assert.Equal(1, repaired);
    }

    [Fact]
    [Trait("Case", "WF-REDIS-GATES")]
    public async Task A_signal_during_drain_keeps_its_wake_for_reopen_maintenance_refuses_reads_and_a_profile_failure_refuses_every_creation()
    {
        await using var f = await Start("wf_gates");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        WorkflowRunId run;
        await using (var w = Host(f, scripts))
        {
            await w.StartAsync();
            run = (await Client(w).StartAsync(new SuiteWorkflow("wait"))).RunId;
            await WaitRunState(p, run, "waiting");
        }

        await using var producer = Host(f, scripts, "producer");
        var store = producer.Services.GetRequiredService<IWorkflowStore>();
        var activations = await p.ActivationsAsync();
        Assert.Equal("waiting", (await store.GetAsync(run.Value, CancellationToken.None))!.State); // the host's handshake, before the drain

        // Drain: the message and the wake are kept, the activation is not dispatched; recovery stages it once admission reopens.
        await RunwickRedisMigrations.SetAdmissionModeAsync(RedisServer.Configuration, f.Application, "drain", "ops", Ct);
        Assert.Equal(SignalDisposition.Accepted, (await Client(producer).SignalAsync(run, "go", "kept", "d-1")).Disposition);
        Assert.Equal("ready", await p.RunStateAsync(run));
        Assert.Equal((1, 1), await p.InboxAsync(run));
        Assert.Equal(activations, await p.ActivationsAsync());

        // Maintenance: workflow reads are refused as the management reads are.
        await RunwickRedisMigrations.SetAdmissionModeAsync(RedisServer.Configuration, f.Application, "maintenance", "ops", Ct);
        var closed = await Assert.ThrowsAsync<StoreNotAppliedException>(() => store.GetAsync(run.Value, CancellationToken.None));
        Assert.Equal("application_maintenance", closed.Code);

        await RunwickRedisMigrations.SetAdmissionModeAsync(RedisServer.Configuration, f.Application, "open", "ops", Ct);
        Assert.True(await store.RepairAsync(100, CancellationToken.None) >= 1);
        Assert.Equal(activations + 1, await p.ActivationsAsync());
        await using var again = Host(f, scripts, "worker-2");
        await again.StartAsync();
        Assert.Equal("kept", (await Result(again, run)).Value);

        // A runtime profile failure refuses creation on every lane: a resume (background lane) that would stage an activation too.
        var paused = (await Client(producer).StartAsync(new SuiteWorkflow("wait", 1))).RunId;
        await WaitRunState(p, paused, "waiting");
        var control = producer.Services.GetRequiredService<IWorkflowControl>();
        async Task<WorkflowCommand> Cmd(WorkflowRunId id)
        {
            var row = (await store.GetAsync(id.Value, CancellationToken.None))!;
            return new WorkflowCommand(Guid.CreateVersion7(), id.Value, row.Revision, Operator, row.Generation);
        }

        await again.StopAsync();
        Assert.Equal(StoreStatus.Applied, (await control.PauseAsync(await Cmd(paused))).Status);
        Assert.Equal(SignalDisposition.Accepted, (await Client(producer).SignalAsync(paused, "go", "late", "p-1")).Disposition);
        var runner = producer.Services.GetRequiredService<RedisStore>().Runner;
        runner.ProfileFailure = "appendfsync=everysec";
        try
        {
            var resume = await Cmd(paused);
            var refused = await Assert.ThrowsAsync<StoreNotAppliedException>(() => control.ResumeAsync(resume));
            Assert.Equal("store_profile_mismatch", refused.Code);
        }
        finally
        {
            runner.ProfileFailure = null;
        }

        Assert.Equal(StoreStatus.Applied, (await control.ResumeAsync(await Cmd(paused))).Status);
    }

    [Fact]
    [Trait("Case", "WF-REDIS-GATES")]
    public async Task During_drain_a_childs_finish_and_an_operator_cancel_commit_and_keep_their_wakes_for_reopen()
    {
        await using var f = await Start("wf_drainwake");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["parent"] = async (_, wf, _) => await wf.RunWorkflowAsync("child", new SuiteWorkflow("child"));
        scripts.Scripts["child"] = async (_, wf, _) => await wf.StepAsync("work", () =>
        {
            entered.TrySetResult();
            return release.Task;
        });
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts, concurrency: 2);
        await w.StartAsync();
        var parent = (await Client(w).StartAsync(new SuiteWorkflow("parent"))).RunId;
        var waiting = (await Client(w).StartAsync(new SuiteWorkflow("wait"))).RunId;
        await entered.Task.WaitAsync(Long);
        await WaitRunState(p, parent, "waiting");
        await WaitRunState(p, waiting, "waiting");
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var control = w.Services.GetRequiredService<IWorkflowControl>();
        var row = (await store.GetAsync(waiting.Value, CancellationToken.None))!;
        var activations = await p.ActivationsAsync();

        // Drain: the child's finish commits (its outcome and the parent's wake, without the parent's activation), and so does an
        // operator cancel of a waiting run; neither dispatches anything until admission reopens (24 §11).
        await RunwickRedisMigrations.SetAdmissionModeAsync(RedisServer.Configuration, f.Application, "drain", "ops", Ct);
        release.SetResult("done");
        await WorkerHost.WaitUntil(() => p.WaitsAsync(parent).GetAwaiter().GetResult().SequenceEqual(["workflow|resolved"]), Long, "child answered");
        Assert.Equal("ready", await p.RunStateAsync(parent));
        var cancel = await control.CancelAsync(new WorkflowCommand(Guid.CreateVersion7(), waiting.Value, row.Revision, Operator, row.Generation));
        Assert.Equal((StoreStatus.Applied, "cancelled"), (cancel.Status, cancel.Value?.Effect));
        Assert.Equal("ready", await p.RunStateAsync(waiting));
        Assert.Equal(activations, await p.ActivationsAsync());

        await RunwickRedisMigrations.SetAdmissionModeAsync(RedisServer.Configuration, f.Application, "open", "ops", Ct);
        Assert.True(await store.RepairAsync(100, CancellationToken.None) >= 2);
        Assert.Equal("done", (await Result(w, parent)).Value);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await Result(w, waiting)).Status);
        Assert.Equal(1, scripts.Count("invoke:child"));
    }

    [Fact]
    [Trait("Case", "WF-REDIS-RETENTION")]
    public async Task Workflow_detail_expiry_counts_every_record_byte_and_an_interrupted_batch_keeps_its_count()
    {
        await using var f = await Start("wf_retain");
        var scripts = new SuiteScripts();
        var big = new string('x', 40 * 1024);
        scripts.Scripts["big"] = async (_, wf, _) =>
        {
            await wf.StepAsync("load", () => Task.FromResult(big));
            return "ok";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var runs = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var run = (await Client(w).StartAsync(new SuiteWorkflow("big", i))).RunId;
            Assert.Equal("ok", (await Result(w, run)).Value);
            runs.Add(run.Value);
        }

        await AgeAsync(f, runs, TimeSpan.FromDays(30));
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        var workflows = (RedisWorkflowStore)w.Services.GetRequiredService<IWorkflowStore>();
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        async Task<int> Expired()
        {
            var n = 0;
            foreach (var id in runs)
            {
                var doc = JsonNode.Parse((string)(await db.HashGetAsync(RedisServer.Key(f.Application, "wf:" + id.ToString("N")), "doc"))!)!;
                n += doc["DetailExpiredAt"] is not null ? 1 : 0;
            }

            return n;
        }

        // The second head fits, but its 40 KiB step result must wait for another batch.
        var first = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10)), Ct);
        Assert.Equal(("done", 2), (first.Status, first.Rows));
        Assert.Equal(2, await Expired());
        Assert.Equal(0L, await db.HashLengthAsync(RedisServer.Key(f.Application, $"wf:{runs[0]:N}:r")));
        Assert.Equal(1L, await db.HashLengthAsync(RedisServer.Key(f.Application, $"wf:{runs[1]:N}:r")));

        // The workflow phase commits and the process dies before the cleanup script: the next batch still counts that run.
        var lost = await workflows.ExpireDetailAsync(true, 500, 64 * 1024, true, Ct);
        Assert.Equal(1, lost.Expired);
        Assert.Equal(3, await Expired());
        var next = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10)), Ct);
        Assert.Equal(2, next.Rows); // the interrupted run's expiry and this batch's own
        Assert.Equal(4, await Expired());
        await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10)), Ct);
        foreach (var run in runs)
        {
            Assert.Equal(0, await WorkflowManagementTestsBase.RecordsLeftAsync(f, run));
        }
    }

    [Fact]
    [Trait("Case", "WF44")]
    public async Task Purge_reads_only_field_names_and_lengths_even_when_a_page_exceeds_the_byte_budget()
    {
        await using var f = await Start("wf_purgesizes");
        await using var w = Host(f, new SuiteScripts());
        // The internal cleanup entry assumes a registered application.
        Assert.Null(await Client(w).GetAsync(new WorkflowRunId(Guid.CreateVersion7())));
        var workflows = (RedisWorkflowStore)w.Services.GetRequiredService<IWorkflowStore>();
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var id = Guid.CreateVersion7().ToString("N");
        var part = "wf:" + id + ":r";
        var key = RedisServer.Key(f.Application, part);
        var payload = new byte[32 * 1024];
        await db.HashSetAsync(key, [.. Enumerable.Range(0, 201).Select(i => new StackExchange.Redis.HashEntry("step" +
            i.ToString(System.Globalization.CultureInfo.InvariantCulture), payload))]);
        await db.SortedSetAddAsync(RedisServer.Key(f.Application, "wf:ix:purge"), id, 0);
        var client = w.Services.GetRequiredService<RedisStore>().Runner.Client;
        var sizes = new List<StackExchange.Redis.RedisResult>();
        client.Traced = (script, args, reply) =>
        {
            if (script.Name == "wf_read" && args.Contains((StackExchange.Redis.RedisValue)part) && args.Contains((StackExchange.Redis.RedisValue)"S"))
            {
                var page = (StackExchange.Redis.RedisResult[])reply[^1]!;
                var items = (StackExchange.Redis.RedisResult[])page[1]!;
                sizes.AddRange(items.Where((_, i) => i % 2 == 1));
            }
        };
        var batch = await workflows.ExpireDetailAsync(true, 500, 64 * 1024, true, Ct);
        client.Traced = null;
        Assert.Equal((2, 64L * 1024, false), (batch.Rows, batch.Bytes, batch.Complete));
        Assert.Equal(199L, await db.HashLengthAsync(key));
        Assert.InRange(sizes.Count, 2, 200);
        Assert.True(sizes.All(size => (string?)size == "32768"), "A purge page transferred values instead of lengths.");
    }

    [Theory]
    [Trait("Case", "WF11")]
    [Trait("Case", "WF-REDIS-RETENTION")]
    [InlineData("WorkflowExpireDetail")]
    [InlineData("WorkflowPurgeDetail")]
    [InlineData("WorkflowPurgeDone")]
    public async Task An_interrupted_expiry_or_purge_recovers_all_records_and_counts_once(string operation)
    {
        await using var f = await Start("wf_purge");
        var scripts = new SuiteScripts();
        scripts.Scripts["purge"] = async (_, wf, _) =>
        {
            wf.SetAttribute("tenant", "kept");
            await wf.WaitForEventAsync<string>("go", correlationId: "purge-me");
            return await wf.StepAsync("load", () => Task.FromResult("saved"));
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("purge"), ct: Ct)).RunId;
        await WaitRunState(Probe(f), run, "waiting");
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var control = w.Services.GetRequiredService<IWorkflowControl>();
        var row = (await store.GetAsync(run.Value, Ct))!;
        var pause = new WorkflowCommand(Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation);
        var paused = await control.PauseAsync(pause, Ct);
        Assert.Equal(StoreStatus.Applied, paused.Status);
        Assert.Equal(StoreStatus.Applied, (await control.ResumeAsync(pause with { CommandId = Guid.CreateVersion7(), ExpectedRevision = paused.Value!.Revision }, Ct)).Status);
        await Client(w).SignalAsync(run, "go", "ok", "go-1", correlationId: "purge-me", ct: Ct);
        Assert.Equal("saved", (await Result(w, run)).Value);
        await w.StopAsync();
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var key = "wf:" + run.Value.ToString("N");
        Assert.Equal(1L, await db.SortedSetLengthAsync(RedisServer.Key(f.Application, key + ":w:signal")));
        await AgeAsync(f, [run.Value], TimeSpan.FromDays(30));

        await using var cleaner = Host(f, scripts, "cleaner");
        var workflows = (RedisWorkflowStore)cleaner.Services.GetRequiredService<IWorkflowStore>();
        var client = cleaner.Services.GetRequiredService<RedisStore>().Runner.Client;
        client.FailAfterOperation = operation;
        client.FailAfter = 1;
        try
        {
            await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => workflows.ExpireDetailAsync(true, 500, 65536, true, Ct));
        }
        finally
        {
            client.FailAfter = 0;
            client.FailAfterOperation = null;
        }

        await using var recovery = Host(f, scripts, "recovery");
        var retention = (IRetentionStore)recovery.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(500, 65536, TimeSpan.FromSeconds(10));
        foreach (var expected in new[] { 1, 0 })
        {
            var batch = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct);
            Assert.Equal(("done", expected), (batch.Status, batch.Rows));
        }

        var doc = JsonNode.Parse((string)(await db.HashGetAsync(RedisServer.Key(f.Application, key), "doc"))!)!;
        Assert.NotNull(doc["DetailExpiredAt"]);
        Assert.Null(doc["Result"]);
        Assert.False(await db.HashExistsAsync(RedisServer.Key(f.Application, key), "result"));
        Assert.Equal(0L, await db.SortedSetLengthAsync(RedisServer.Key(f.Application, "wf:ix:purge")));
        var attributes = RedisServer.Key(f.Application, key + ":a");
        Assert.Equal("kept", (string?)await db.HashGetAsync(attributes, "tenant"));
        await foreach (var remaining in (await RedisServer.AdminAsync()).GetServers()[0].KeysAsync(pattern: RedisServer.Key(f.Application, key + ":*")))
        {
            Assert.Equal(attributes.ToString(), remaining.ToString());
        }
    }

    [Fact]
    [Trait("Case", "WF-REDIS-RETENTION")]
    public async Task A_batch_that_finishes_an_earlier_purge_gives_the_jobs_no_first_item_exception()
    {
        await using var f = await Start("wf_retbudget");
        var scripts = new SuiteScripts();
        var big = new string('x', 40 * 1024);
        scripts.Scripts["two"] = async (_, wf, _) =>
        {
            await wf.RunJobAsync("payload", new WorkJob(big)); // a finished job with a 40 KiB payload
            await wf.StepAsync("a", () => Task.FromResult(big));
            await wf.StepAsync("b", () => Task.FromResult(big));
            return "ok";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("two"))).RunId;
        Assert.Equal("ok", (await Result(w, run)).Value);
        await AgeAsync(f, [run.Value], TimeSpan.FromDays(30));
        var mux = await RedisServer.AdminAsync();
        var db = mux.GetDatabase();
        var server = mux.GetServers()[0];
        await foreach (var key in server.KeysAsync(pattern: RedisServer.Key(f.Application, "job:*")))
        {
            if (await db.KeyTypeAsync(key) == StackExchange.Redis.RedisType.Hash && (string?)await db.HashGetAsync(key, "terminalat") is { } at)
            {
                var ms = long.Parse(at, System.Globalization.CultureInfo.InvariantCulture) - (long)TimeSpan.FromDays(30).TotalMilliseconds;
                await db.HashSetAsync(key, "terminalat", ms.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        async Task<bool> BigPayloadKept()
        {
            await foreach (var key in server.KeysAsync(pattern: RedisServer.Key(f.Application, "pay:*")))
            {
                if (await db.StringLengthAsync(key) >= big.Length)
                {
                    return true;
                }
            }

            return false;
        }

        // Batch 1 marks the run and deletes one step result (the second does not fit in 64 KiB); the job payload waits too.
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10));
        Assert.Equal("done", (await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).Status);
        Assert.True(await BigPayloadKept());

        // Batch 2 takes the run's last 40 KiB result as its one oversized first item: 24 KiB are left, so the 40 KiB payload waits.
        Assert.Equal("done", (await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).Status);
        Assert.True(await BigPayloadKept(), "the job batch took a second first-item exception");
        Assert.Equal(0L, await db.HashLengthAsync(RedisServer.Key(f.Application, "wf:" + run.Value.ToString("N") + ":r")));
    }

    [Fact]
    [Trait("Case", "WF-REDIS-RETENTION")]
    public async Task Failure_rolls_over_progress_without_losing_pending_workflow_expiries()
    {
        await using var f = await Start("wf_retfailed");
        await using var w = Host(f, new SuiteScripts());
        Assert.Null(await Client(w).GetAsync(new WorkflowRunId(Guid.CreateVersion7())));
        var store = (RedisStore)w.Services.GetRequiredService<IRunwickStore>();
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var today = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 86_400_000;
        var sweep = RedisServer.Key(f.Application, "wf:ix:sweep");
        const string recordClass = RecordClasses.JobDetailCompleted;
        await db.HashSetAsync(RedisServer.Key(f.Application, "retention"), "p:" + recordClass,
            new JsonObject { ["day"] = today - 1, ["dr"] = 5, ["tr"] = 5, ["db"] = 2, ["df"] = 3 }.ToJsonString());
        await db.HashSetAsync(sweep, $"n:completed:{today - 1}", 2);
        await db.HashSetAsync(sweep, $"n:completed:{today}", 4);
        var reply = await store.Runner.WriteAsync(
            new RxOp(f.Application, Guid.CreateVersion7(), Operations.CleanupBatch, DateTimeOffset.UtcNow.AddSeconds(30), null, RxLane.Background, 'n'),
            RxScript.Write("cleanup"), [recordClass, "fail", 0, 0, "store_unavailable", RedisStore.RetDefaultHours], Ct);
        Assert.True(reply.HasValue);
        async Task<RetentionClassProgress> Read() =>
            (await store.GetRetentionAsync(f.Application, Ct)).Value.Classes.Single(p => p.RecordClass == recordClass);
        var failed = await Read();
        Assert.Equal((0L, 0, 1), (failed.TodayRows, failed.TodayBatches, failed.TodayFailures));
        Assert.Null(failed.LastBatchAt);
        var limits = new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10));
        Assert.Equal("done", (await store.RunCleanupBatchAsync(f.Application, recordClass, limits, Ct)).Status);
        var recovered = await Read();
        Assert.Equal((11L, 4L, 1, 1), (recovered.TotalRows, recovered.TodayRows, recovered.TodayBatches, recovered.TodayFailures));
        var session = w.Services.GetRequiredService<IManagementSession>();
        var admin = new ManagementCaller(new ManagementActor("ops@example.test", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        var audit = await session.ListAuditAsync(admin, new AuditQuery("application", recordClass), Ct);
        var summary = Assert.Single(audit.Items, e => e.Operation == "RetentionSummary");
        Assert.Equal(7, (int)summary.Details["rows"]!);
        Assert.Equal(3, (int)summary.Details["failures"]!);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(16)]
    [Trait("Case", "WF-REDIS-RETENTION")]
    public async Task A_workflow_expiry_left_over_midnight_counts_in_the_summary_of_its_own_day(int days)
    {
        await using var f = await Start("wf_retday");
        await using var w = Host(f, new SuiteScripts());
        // Register without starting the background cleanup loop. A concurrent
        // batch between backdating progress and planting the interrupted
        // expiry fields would close the same synthetic day twice.
        Assert.Null(await Client(w).GetAsync(new WorkflowRunId(Guid.CreateVersion7())));
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10));
        Assert.Equal("done", (await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).Status);

        // The last batch counted five rows. Expiry commits can survive a
        // crash before cleanup resumes, even on several successive days.
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var today = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 86_400_000;
        var progressKey = RedisServer.Key(f.Application, "retention");
        var progress = JsonNode.Parse((string)(await db.HashGetAsync(progressKey, "p:job_detail_completed"))!)!.AsObject();
        (progress["day"], progress["dr"], progress["tr"]) = (today - days, 5, 5);
        await db.HashSetAsync(progressKey, "p:job_detail_completed", progress.ToJsonString());
        var sweep = RedisServer.Key(f.Application, "wf:ix:sweep");
        for (var age = 0; age <= days; age++)
        {
            await db.HashSetAsync(sweep, "n:completed:" + (today - age).ToString(System.Globalization.CultureInfo.InvariantCulture), age + 1);
        }

        Assert.Equal("done", (await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).Status);
        Assert.Equal(Math.Max(0, days - 14), (await db.HashGetAllAsync(sweep)).Count(e => ((string)e.Name!).StartsWith("n:", StringComparison.Ordinal)));
        Assert.Equal("done", (await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).Status);
        var session = w.Services.GetRequiredService<IManagementSession>();
        var admin = new ManagementCaller(new ManagementActor("ops@example.test", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        var summaries = (await session.ListAuditAsync(admin, new AuditQuery("application", RecordClasses.JobDetailCompleted), Ct)).Items
            .Where(e => e.Operation == "RetentionSummary").ToDictionary(e => (string)e.Details["day"]!, StringComparer.Ordinal);
        Assert.Equal(days, summaries.Count);
        for (var age = 1; age <= days; age++)
        {
            var day = DateTimeOffset.UnixEpoch.AddDays(today - age).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(age + 1 + (age == days ? 5 : 0), (int)summaries[day].Details["rows"]!);
        }

        var classes = (await retention.GetRetentionAsync(f.Application, Ct)).Value.Classes;
        var completed = classes.Single(c => c.RecordClass == RecordClasses.JobDetailCompleted);
        Assert.Equal(1, completed.TodayRows);
        Assert.Equal(5 + Enumerable.Range(1, days + 1).Sum(), completed.TotalRows);
        Assert.DoesNotContain(await db.HashGetAllAsync(sweep), e => ((string)e.Name!).StartsWith("n:", StringComparison.Ordinal));
    }

    /// <summary>Moves runs' finish times (doc and retention index) into the past.</summary>
    static async Task AgeAsync(DriverFixture f, IReadOnlyList<Guid> runs, TimeSpan by)
    {
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var done = RedisServer.Key(f.Application, "wf:ix:done");
        foreach (var run in runs)
        {
            var key = RedisServer.Key(f.Application, "wf:" + run.ToString("N"));
            var doc = JsonNode.Parse((string)(await db.HashGetAsync(key, "doc"))!)!.AsObject();
            foreach (var field in new[] { "CreatedAt", "CompletedAt" })
            {
                doc[field] = DateTimeOffset.Parse(doc[field]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).Subtract(by);
            }

            await db.HashSetAsync(key, "doc", doc.ToJsonString());
            foreach (var member in (await db.SortedSetRangeByValueAsync(done)).Where(m => ((string)m!).EndsWith("|" + run.ToString("N"), StringComparison.Ordinal)))
            {
                var ticks = long.Parse(((string)member!)[..19], System.Globalization.CultureInfo.InvariantCulture) - by.Ticks;
                await db.SortedSetRemoveAsync(done, member);
                await db.SortedSetAddAsync(done, ticks.ToString("D19", System.Globalization.CultureInfo.InvariantCulture) + "|" + run.ToString("N"), 0);
            }
        }
    }

    [Fact]
    [Trait("Case", "WF03")]
    public async Task A_start_retry_is_refused_after_a_workflow_read_observed_a_newer_history()
    {
        await using var f = await Start("wf_history");
        await using var w = Host(f, new SuiteScripts());
        var client = Client(w);
        var input = new SuiteWorkflow("never");
        var options = new WorkflowStartOptions { BusinessId = "order-1" };
        var first = await client.StartAsync(input, options, Ct);
        Assert.True(first.Created);
        // A matching retry reads the binding at the post-start revision. No
        // worker or ordinary job read is needed to witness this high-water mark.
        Assert.Equal(new WorkflowStart(first.RunId, false), await client.StartAsync(input, options, Ct));
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        await db.HashSetAsync(RxClient.Meta(f.Application), "rev", "0");
        var store = w.Services.GetRequiredService<RedisStore>();
        await store.CheckHistoryAsync();
        Assert.Equal("history_discontinuity", store.Runner.HistoryFailure);
        var refused = await Assert.ThrowsAsync<StoreIncompatibleException>(() => client.StartAsync(input, options, Ct));
        Assert.Contains("history_discontinuity", refused.Message, StringComparison.Ordinal);
        Assert.Equal((1, 1), await Probe(f).CountsAsync());
    }

    [Fact]
    [Trait("Case", "WF06")]
    public async Task Signals_read_open_waits_and_one_retirement_witness_not_closed_history()
    {
        await using var f = await Start("wf_address");
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId.Value;
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        var attempt = taken.Handle.AttemptId;
        Assert.NotNull(await store.ClaimAsync(run, 1, null, taken.Handle.JobId, attempt, (_, _) => true, Ct));
        const string name = "év:|", correlation = "δ:|";
        await store.ResolveWaitAsync(run, attempt, [.. Enumerable.Range(0, 100).Select(i =>
            new WaitRecord($"old:{i}", "event", name, null, "resolved", null, correlation))], Ct);
        var commands = await RedisWorkflowIndexTests.MonitorAsync(async () =>
        {
            Assert.Equal(SignalDisposition.Retired, await store.SignalAsync(run, name, correlation, "id", "1"u8.ToArray(), Ct));
            Assert.Equal(SignalDisposition.Accepted, await store.SignalAsync(run, name, correlation + "x", "id", "1"u8.ToArray(), Ct));
            Assert.Equal(SignalDisposition.Duplicate, await store.SignalAsync(run, name, correlation, "id", "1"u8.ToArray(), Ct));
        });
        var reads = commands.Where(c => c.Contains(" lua]", StringComparison.Ordinal)
            && c.Contains($"wf:{run:N}:w\"", StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(reads, c => c.Contains("\"HGETALL\"", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(reads.Count(c => c.Contains("\"HGET\"", StringComparison.OrdinalIgnoreCase)), 1, 2);
    }

    [Fact]
    [Trait("Case", "WF22")]
    public async Task Cancellation_reads_only_the_open_retry_and_preserves_closed_wait_history()
    {
        await using var f = await Start("wf_open_only");
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId.Value;
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        var attempt = taken.Handle.AttemptId;
        Assert.NotNull(await store.ClaimAsync(run, 1, null, taken.Handle.JobId, attempt, (_, _) => true, Ct));
        await store.ResolveWaitAsync(run, attempt, [.. Enumerable.Range(0, 100).Select(i =>
            new WaitRecord($"old:{i}", "event", "approval", null, "resolved", null, "corr"))], Ct);
        var retry = new WaitRecord("retry", "retry", null, DateTimeOffset.UtcNow.AddMinutes(1), "open", null);
        var commands = await RedisWorkflowIndexTests.MonitorAsync(async () =>
        {
            await store.SaveStepAsync(run, attempt, "one", null, [], new Dictionary<string, string>(), Ct, retry);
            Assert.True(await store.AbandonAsync(run, "cancelled", false, Ct));
            await store.SaveStepAsync(run, attempt, "one", null, [], new Dictionary<string, string>(), Ct, retry with { DueAt = retry.DueAt!.Value.AddHours(1) });
        });
        var reads = commands.Where(c => c.Contains(" lua]", StringComparison.Ordinal)
            && c.Contains($"wf:{run:N}:w\"", StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(reads, c => c.Contains("\"HGETALL\"", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(reads, c => c.Contains("\"HGET\"", StringComparison.OrdinalIgnoreCase) && c.Contains("\"retry\"", StringComparison.Ordinal));
        Assert.DoesNotContain(reads, c => c.Contains("\"old:", StringComparison.Ordinal));
        var waits = (await store.ReadRunAsync(run, Ct))!.Waits;
        Assert.Equal(100, waits.Count(x => x.State == "resolved"));
        var retired = Assert.Single(waits, x => x.WaitId == "retry");
        Assert.Equal("retired", retired.State);
        Assert.Equal(retry.DueAt, retired.DueAt);
    }

    [Fact]
    [Trait("Case", "WF22")]
    public async Task Completed_run_metadata_omits_result_bytes_but_full_reads_and_the_client_keep_them()
    {
        await using var f = await Start("wf_result");
        var scripts = new SuiteScripts();
        var value = new string('z', 96 * 1024);
        scripts.Scripts["large"] = (_, _, _) => Task.FromResult(value);
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("large"), ct: Ct)).RunId;
        Assert.Equal(value, (await Result(w, run)).Value);
        await w.StopAsync();

        await using var reader = Host(f, scripts, "reader");
        var store = reader.Services.GetRequiredService<IWorkflowStore>();
        var client = reader.Services.GetRequiredService<RedisStore>().Runner.Client;
        var sizes = new List<int>();
        client.Traced = (script, args, reply) =>
        {
            if (script.Name == "wf_read" && args.Contains((StackExchange.Redis.RedisValue)$"wf:{run.Value:N}"))
            {
                sizes.Add(((byte[])reply[3]!).Length);
            }
        };
        var metadata = await store.ReadRunMetadataAsync(run.Value, Ct);
        client.Traced = null;
        Assert.Empty(metadata!.Result!);
        Assert.InRange(Assert.Single(sizes), 1, 4096);
        var full = await store.ReadRunAsync(run.Value, Ct);
        Assert.Equal(value, WorkflowValues.Deserialize<string>(full!.Result!));
        Assert.Equal(value, (await Result(reader, run)).Value);
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var key = RedisServer.Key(f.Application, $"wf:{run.Value:N}");
        Assert.Equal(full.Result, (byte[]?)await db.HashGetAsync(key, "result"));
        await db.HashDeleteAsync(key, "result");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetAsync(run.Value, Ct));
    }

    [Fact]
    [Trait("Case", "WF22")]
    public async Task Checkpoint_signal_and_status_reads_leave_the_workflow_input_on_the_server()
    {
        await using var f = await Start("wf_input");
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never", Note: new string('p', 32 * 1024)))).RunId.Value;
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        var (job, attempt) = (taken.Handle.JobId, taken.Handle.AttemptId);
        var original = (await store.ClaimAsync(run, 1, null, job, attempt, (_, _) => true, Ct))!;
        Assert.True(original.Input.Length >= 32 * 1024);
        var client = w.Services.GetRequiredService<RedisStore>().Runner.Client;
        var headSizes = new List<int>();
        client.Traced = (script, args, reply) =>
        {
            if (script.Name == "wf_read" && args.Contains((StackExchange.Redis.RedisValue)$"wf:{run:N}"))
            {
                var head = (StackExchange.Redis.RedisResult[])reply[3]!;
                headSizes.Add(head.Sum(v => ((byte[]?)v)?.Length ?? 0));
            }
        };
        await store.SaveStepAsync(run, attempt, "one", null, [new StepAttempt(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "failed", "transient")],
            new Dictionary<string, string>(), Ct);
        Assert.Equal(SignalDisposition.Accepted, await store.SignalAsync(run, "go", null, "one", "1"u8.ToArray(), Ct));
        Assert.Equal("running", (await store.GetAsync(run, Ct))!.State);
        client.Traced = null;
        Assert.Equal(3, headSizes.Count);
        Assert.All(headSizes, size => Assert.InRange(size, 1, 4096));
        Assert.Equal(original.Input, (await store.ClaimAsync(run, 1, null, job, attempt, (_, _) => true, Ct))!.Input);
    }

    [Fact]
    [Trait("Case", "WF22")]
    public async Task Claim_reads_the_activation_lease_and_run_in_one_script_and_rechecks_ownership_at_commit()
    {
        await using var f = await Start("wf_claim_read");
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId.Value;
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        var (job, attempt) = (taken.Handle.JobId, taken.Handle.AttemptId);
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var key = RedisServer.Key(f.Application, $"job:{job:N}");
        var next = Guid.NewGuid();
        Assert.Null(await store.ClaimAsync(run, 1, null, job, attempt, (_, _) =>
        {
            // Replace the owner after the claim read but before its commit.
            db.HashSet(key, "attempt", next.ToString("N"));
            return true;
        }, Ct));
        Assert.Equal("ready", (await store.GetAsync(run, Ct))!.State);
        Assert.Empty((await store.ReadRunAsync(run, Ct))!.Activations);
        var client = w.Services.GetRequiredService<RedisStore>().Runner.Client;
        var reads = 0;
        client.Traced = (script, _, _) =>
        {
            if (script.Name == "wf_read")
            {
                reads++;
            }
        };
        Assert.Null(await store.ClaimAsync(run, 1, null, job, attempt, (_, _) => true, Ct));
        Assert.Equal(1, reads);
        reads = 0;
        Assert.NotNull(await store.ClaimAsync(run, 1, null, job, next, (_, _) => true, Ct));
        Assert.Equal(1, reads);
        reads = 0;
        Assert.NotNull(await store.ClaimAsync(run, 1, null, job, next, (_, _) => true, Ct));
        client.Traced = null;
        Assert.Equal(1, reads);
        Assert.Single((await store.ReadRunAsync(run, Ct))!.Activations);
    }

    [Fact]
    [Trait("Case", "WF22")]
    public async Task Reclaim_recovers_attempt_maxima_without_reading_attempt_documents()
    {
        await using var f = await Start("wf_maxima");
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId.Value;
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        var (job, attempt) = (taken.Handle.JobId, taken.Handle.AttemptId);
        Assert.NotNull(await store.ClaimAsync(run, 1, null, job, attempt, (_, _) => true, Ct));
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, count) in new[] { ("one|two", 12), ("one", 3) })
        {
            await store.SaveStepAsync(run, attempt, id, null,
                [.. Enumerable.Range(1, count).Select(i => new StepAttempt(i, now, now, "failed", "transient"))],
                new Dictionary<string, string>(), Ct);
        }

        var client = w.Services.GetRequiredService<RedisStore>().Runner.Client;
        var reads = new List<string>();
        client.Traced = (script, args, _) =>
        {
            if (script.Name == "wf_read")
            {
                for (var i = 1; i < args.Length; i++)
                {
                    if ((string?)args[i] == $"wf:{run:N}:t")
                    {
                        reads.Add((string)args[i - 1]!);
                    }
                }
            }
        };
        var snapshot = await store.ClaimAsync(run, 1, null, job, attempt, (_, _) => true, Ct);
        client.Traced = null;
        Assert.NotNull(snapshot);
        Assert.Equal(12, snapshot.AttemptCounts["one|two"]);
        Assert.Equal(3, snapshot.AttemptCounts["one"]);
        Assert.Equal(["K"], reads);
        Assert.Equal(15, (await store.ReadRunAsync(run, Ct))!.Attempts.Count);
    }

    [Fact]
    [Trait("Case", "WF22")]
    public async Task Batched_replay_keeps_missing_fields_in_position_and_checks_ownership()
    {
        await using var f = await Start("wf_sparse");
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId.Value;
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        var attempt = taken.Handle.AttemptId;
        Assert.NotNull(await store.ClaimAsync(run, 1, null, taken.Handle.JobId, attempt, (_, _) => true, Ct));
        var ids = Enumerable.Range(0, 35).Select(i => "s" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        int[] present = [1, 14, 16, 31, 33];
        foreach (var i in present)
        {
            var step = new SavedStep(ids[i], i, "step", ids[i], null, 0, new byte[32], "succeeded", [(byte)i], null, null, 1);
            await store.SaveStepAsync(run, attempt, ids[i], step, [], new Dictionary<string, string>(), Ct);
        }

        var values = await store.ReadValuesAsync(run, attempt, "step", ids, Ct);
        Assert.Equal(present.Length, values.Count);
        Assert.All(present, i => Assert.Equal((byte)i, Assert.Single(values[ids[i]])));
        var stale = await Assert.ThrowsAsync<WorkflowException>(() => store.ReadValuesAsync(run, Guid.NewGuid(), "step", ids, Ct));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, stale.Code);
    }

    [Fact]
    [Trait("Case", "WF-REDIS-LIMIT")]
    public async Task A_fork_larger_than_one_script_may_write_is_refused_with_the_limit_code_and_writes_nothing()
    {
        await using var f = await Start("wf_limit");
        var p = Probe(f);
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId;
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2)); // a real, leased attempt
        var (job, attempt) = (taken.Handle.JobId, taken.Handle.AttemptId);
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, job, attempt, (_, _) => true, CancellationToken.None));
        var result = new byte[4096]; // 1,100 copied steps of 4 KiB: more than the 4 MiB one Redis command may write (22 §4.3)
        for (var i = 0; i < 1100; i++)
        {
            var id = "s" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await store.SaveStepAsync(run.Value, attempt, id, new SavedStep(id, i, "step", id, null, 0, new byte[32], "succeeded", result, null, null, 1),
                [], new Dictionary<string, string>(), CancellationToken.None);
        }

        var before = await p.CountsAsync();
        var row = (await store.GetAsync(run.Value, CancellationToken.None))!;
        var fork = await w.Services.GetRequiredService<IWorkflowControl>()
            .ForkAsync(new WorkflowCommand(Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation), "s1099", "fork-1");
        Assert.Equal((StoreStatus.InvalidRequest, RunwickErrorCodes.WorkflowLimitExceeded), (fork.Status, fork.Error!.Code));
        Assert.Equal(before, await p.CountsAsync());
        Assert.Equal(row.Revision, (await store.GetAsync(run.Value, CancellationToken.None))!.Revision);
    }

    [Fact]
    [Trait("Case", "WF-REDIS-UPGRADE")]
    public async Task A_layout_3_store_upgrades_in_place_to_layout_4_and_then_runs_workflows()
    {
        // Its own database of the test server: rw:store is shared by every application of a database.
        var config = RedisServer.Configuration + ",defaultDatabase=9";
        var mux = await RedisServer.AdminAsync();
        await mux.GetServer(mux.GetEndPoints()[0]).FlushDatabaseAsync(9);
        var db = mux.GetDatabase(9);
        try
        {
            var created = await RunwickRedisMigrations.MigrateAsync(config);
            var app = "wfupg_" + Guid.NewGuid().ToString("N")[..8];
            var scripts = new SuiteScripts();
            scripts.Scripts["quick"] = (input, _, _) => Task.FromResult("q" + input.N);
            static WorkerHost Open(string config, string app, SuiteScripts scripts) =>
                WorkerHost.Create(RedisServer.Prefix + config, app, new Runwick.Harness.Faults.HarnessFaultInjector(), 1,
                    services: s => s.AddSingleton(scripts), configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>());
            await using (var first = Open(config, app, scripts))
            {
                await first.StartAsync();
                await first.DispatchAsync("before-upgrade");
                await WorkerHost.WaitUntil(() => first.Script.Completed.ContainsKey("before-upgrade"), Long, "job before the upgrade");
            }

            // Back to exactly what a layout 3 binary left: layout 4 only adds keys, so the stamps are the whole difference.
            var meta = RxClient.Meta(app);
            var three = Convert.ToHexStringLower(Migrations.RedisMigrator.Manifest(3).Digest);
            await db.HashSetAsync("rw:store", [new("layout", 3), new("digest", three), new("manifest", Migrations.RedisMigrator.Manifest(3).Json.ToJsonString())]);
            await db.HashSetAsync(meta, [new("layout", 3), new("digest", three)]);
            var keys = (await mux.GetServer(mux.GetEndPoints()[0]).KeysAsync(9, "*").ToListAsync()).Count;

            // A pending intent blocks the upgrade with nothing changed; once it is gone, the upgrade stamps layout 4 and keeps all data.
            await db.HashSetAsync(meta, "intent", "x");
            var blocked = await Assert.ThrowsAsync<RedisMigrationException>(() => RunwickRedisMigrations.MigrateAsync(config));
            Assert.Equal("intent_pending", blocked.Code);
            Assert.Equal("3", (string?)await db.HashGetAsync("rw:store", "layout"));
            await db.HashDeleteAsync(meta, "intent");

            var upgraded = await RunwickRedisMigrations.MigrateAsync(config);
            Assert.Equal((created.StoreId, 4L, "layout-4"), (upgraded.StoreId, upgraded.LayoutRevision, string.Join(",", upgraded.AppliedPhases)));
            Assert.Equal(("4", "4"), ((string?)await db.HashGetAsync("rw:store", "layout"), (string?)await db.HashGetAsync(meta, "layout")));
            Assert.Equal(keys, (await mux.GetServer(mux.GetEndPoints()[0]).KeysAsync(9, "*").ToListAsync()).Count);
            Assert.Empty((await RunwickRedisMigrations.MigrateAsync(config)).AppliedPhases); // a second run finds nothing to do

            await using var second = Open(config, app, scripts);
            await second.StartAsync();
            var run = (await Client(second).StartAsync(new SuiteWorkflow("quick", 4))).RunId;
            Assert.Equal("q4", (await Result(second, run)).Value);
        }
        finally
        {
            await mux.GetServer(mux.GetEndPoints()[0]).FlushDatabaseAsync(9);
        }
    }
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class RedisWorkflowBasicTests : WorkflowTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

/// <summary>
/// The shared lifecycle and control bodies watch real-time windows of 300 ms to 1 s (a nap or a short timer) through the Redis copy of the
/// keys, which scans the whole server. Each test already has its own application, but run beside the other workflow classes the one
/// shared server slows each look enough to miss the window, so these two classes run alone.
/// </summary>
[CollectionDefinition(nameof(RedisWorkflowTiming), DisableParallelization = true)]
public sealed class RedisWorkflowTiming;

[Collection(nameof(RedisWorkflowTiming))]
[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class RedisWorkflowLifecycleTests : WorkflowLifecycleTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Collection(nameof(RedisWorkflowTiming))]
[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class RedisWorkflowControlTests : WorkflowControlTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class RedisWorkflowRaceTests : WorkflowRaceTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B5")]
public sealed class RedisWorkflowManagementTests : WorkflowManagementTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Collection(nameof(RedisWorkflowTiming))]
[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-ANALYSIS")]
public sealed class RedisWorkflowAnalysisTests : WorkflowAnalysisTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-ANALYSIS")]
public sealed class RedisWorkflowQueryBudgetTests : WorkflowQueryBudgetTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class RedisWorkflowResolutionTests : WorkflowResolutionTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-ASTRA")]
public sealed class RedisWorkflowSafetyTests : WorkflowSafetyTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-CRASH")]
public sealed class RedisWorkflowCrashTests : WorkflowFaultTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class RedisWorkflowContractTests : WorkflowContractTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B7")]
[Collection(nameof(WorkflowTelemetryIsolation))]
public sealed class RedisWorkflowTelemetryTests : WorkflowTelemetryTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

/// <summary>
/// The Redis run indexes (24 §19.7): past the old 20,000-run scan limit, lists, counts and the gauges' sample are index reads
/// and stay exact; filters are answered by the cell indexes, newest first, with stable paging.
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B7")]
public sealed class RedisWorkflowIndexTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Case", "WF14")]
    public async Task A_name_filtered_run_does_not_disappear_when_it_changes_state_during_listing(bool betweenPages)
    {
        await using var f = await DriverFixture.StartAsync("wfmove_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var scripts = new SuiteScripts();
        scripts.Scripts["quick"] = (_, _, _) => Task.FromResult("done");
        await using var reader = Host(f, scripts, "reader");
        await using var worker = Host(f, scripts);
        async Task Complete(WorkerHost host, WorkflowRunId run)
        {
            await host.StartAsync();
            Assert.Equal("done", (await Client(host).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
        }

        if (betweenPages)
        {
            // Register the destination cell with one run before the listing.
            await using var first = Host(f, scripts, "first");
            await Complete(first, (await Client(reader).StartAsync(new SuiteWorkflow("quick"), ct: Ct)).RunId);
        }

        var id = (await Client(reader).StartAsync(new SuiteWorkflow("quick"), ct: Ct)).RunId;
        var store = reader.Services.GetRequiredService<IWorkflowStore>();
        if (betweenPages)
        {
            // The oldest ready run lies beyond a full 200-member index page.
            for (var i = 0; i < 200; i++)
            {
                await Client(reader).StartAsync(new SuiteWorkflow("quick"), ct: Ct);
            }
        }

        var client = reader.Services.GetRequiredService<RedisStore>().Runner.Client;
        var registry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        client.Traced = (script, args, _) =>
        {
            if (script.Name == "wf_read" && (betweenPages
                    ? args.Any(a => a.ToString().StartsWith("wf:ix:k:", StringComparison.Ordinal))
                    : args.Contains((StackExchange.Redis.RedisValue)"wf:ix:cells")) && registry.TrySetResult())
            {
                release.Wait(Ct);
            }
        };
        var filter = new WorkflowRunFilter(["default"], Name: "test.suite");
        var listing = Task.Run(() => store.ListRunsAsync(filter, null, 250, Ct), Ct);
        try
        {
            await registry.Task.WaitAsync(Long, Ct);
            await Complete(worker, id);
        }
        finally
        {
            client.Traced = null;
            release.Set();
        }

        var rows = await listing;
        Assert.Single(rows, r => r.RunId == id.Value);
        Assert.Equal(betweenPages ? 202 : 1, rows.Count);
        Assert.Equal(rows.Count, rows.Select(r => r.RunId).Distinct().Count());
        Assert.Empty(await store.ListRunsAsync(filter with { Queues = ["hidden"] }, null, 50, Ct));
    }

    [Fact]
    [Trait("Case", "WF22")]
    public async Task The_first_operator_page_reads_once_and_keeps_descending_ID_order_across_a_split_tick()
    {
        await using var f = await DriverFixture.StartAsync("wfpage_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        await using var w = Host(f, new SuiteScripts());
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var all = new WorkflowRunFilter(null);
        Assert.Empty(await store.ListRunsAsync(all, null, 2, Ct));
        var ids = new List<Guid>();
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        for (var i = 0; i < 4; i++)
        {
            var id = (await Client(w).StartAsync(new SuiteWorkflow("hold"), ct: Ct)).RunId.Value;
            ids.Add(id);
            await AnalysisPlant.SetTimesAsync(f, id, at.AddMinutes(i), null);
        }

        var client = w.Services.GetRequiredService<RedisStore>().Runner.Client;
        var reads = 0;
        client.Traced = (script, _, _) =>
        {
            if (script.Name == "wf_read")
            {
                Interlocked.Increment(ref reads);
            }
        };
        var first = await store.ListRunsAsync(all, null, 2, Ct);
        client.Traced = null;
        Assert.Equal([ids[3], ids[2]], first.Select(h => h.RunId));
        Assert.Equal(1, reads);

        foreach (var id in ids)
        {
            await AnalysisPlant.SetTimesAsync(f, id, at, null);
        }

        first = await store.ListRunsAsync(all, null, 2, Ct);
        var next = await store.ListRunsAsync(all, (at, first[^1].RunId), 2, Ct);
        Assert.Equal(ids.OrderDescending(), first.Concat(next).Select(h => h.RunId));
        Assert.Empty(await store.ListRunsAsync(new WorkflowRunFilter(["hidden"]), null, 2, Ct));
    }

    [Fact]
    [Trait("Case", "WF-TEL-REDIS-INDEX")]
    public async Task Lists_counts_and_samples_stay_exact_past_twenty_thousand_runs()
    {
        await using var f = await DriverFixture.StartAsync("wfix_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        await using var w = Host(f, new SuiteScripts()); // not started: the runs stay ready
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var ct = TestContext.Current.CancellationToken;
        const int Runs = 20_050;
        byte[] input = """{"script":"x"}"""u8.ToArray();
        var queue = (await store.StartAsync(new NewRun(Guid.CreateVersion7(), f.Application, "test.suite", 1, "default", "b-first", input,
            WorkflowValues.InputDigest(input)), ct)).RunId.Value;
        foreach (var chunk in Enumerable.Range(1, Runs - 1).Chunk(500))
        {
            await Task.WhenAll(chunk.Select(i => store.StartAsync(new NewRun(Guid.CreateVersion7(), f.Application, i % 2 == 0 ? "test.suite" : "test.other",
                1, "default", "b-" + i, input, WorkflowValues.InputDigest(input)), ct)));
        }

        // Counts per cell are exact at any size (the old scan failed past 20,000 runs).
        var cells = await store.CountRunsAsync(new WorkflowRunFilter(null), ct);
        Assert.Equal(Runs, cells.Sum(c => c.Runs));
        Assert.Equal(Runs / 2, (await store.CountRunsAsync(new WorkflowRunFilter(null, Name: "test.other"), ct)).Sum(c => c.Runs));

        // Lists: newest first, a filtered page and the next page continue without gaps or repeats.
        var first = await store.ListRunsAsync(new WorkflowRunFilter(null, Name: "test.suite", State: "ready"), null, 50, ct);
        Assert.Equal(50, first.Count);
        Assert.All(first, h => Assert.Equal(("test.suite", "ready"), (h.Name, h.State)));
        var next = await store.ListRunsAsync(new WorkflowRunFilter(null, Name: "test.suite", State: "ready"), (first[^1].CreatedAt, first[^1].RunId), 50, ct);
        Assert.Empty(first.Select(h => h.RunId).Intersect(next.Select(h => h.RunId)));
        var both = first.Concat(next).ToList();
        Assert.Equal(both.OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.RunId).Select(h => h.RunId), both.Select(h => h.RunId));
        Assert.Equal(50, (await store.ListRunsAsync(new WorkflowRunFilter(null), null, 50, ct)).Count);

        // The sample is index reads, capped at 10,000 per (queue, state); the oldest ready run is the first one started.
        var sample = await store.SampleAsync(TimeSpan.FromMinutes(1), ct);
        Assert.Equal(WorkflowSample.MaxCount, Assert.Single(sample.Runs).Runs);
        var oldest = Assert.Single(sample.Oldest);
        Assert.Equal(("default", "ready"), (oldest.Queue, oldest.State));
        Assert.Equal((await store.GetAsync(queue, ct))!.UpdatedAt, oldest.Since);
    }

    /// <summary>
    /// final-redis 5 / final-mgmt K: a steps or history page reads the run's head and its records in one read script (one revision), so
    /// a rerun or an expiry between them cannot pass a generation-1 cursor check and return generation-2 or half-deleted records. Counted
    /// with MONITOR: every server command naming this run while one page of each is read (nothing else touches the run).
    /// </summary>
    [Fact]
    [Trait("Case", "WF31")]
    public async Task A_steps_or_history_page_reads_its_head_and_records_in_one_script_call()
    {
        await using var f = await DriverFixture.StartAsync("wf_page_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Redis);
        var scripts = new SuiteScripts();
        scripts.Scripts["two"] = async (_, wf, _) => await wf.StepAsync("a", () => Task.FromResult("a")) + await wf.StepAsync("b", () => Task.FromResult("b"));
        WorkflowRunId run;
        await using (var w = Host(f, scripts))
        {
            await w.StartAsync();
            run = (await Client(w).StartAsync(new SuiteWorkflow("two"))).RunId;
            Assert.Equal("ab", (await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long)).Value);
        }

        await using var reader = Host(f, scripts); // never started: no activation or recovery pass reads the run meanwhile
        var store = reader.Services.GetRequiredService<IWorkflowStore>();
        await store.ReadStepsAsync(run.Value, null, 1, Ct); // warm: readiness and script loading happen before the count
        var hex = run.Value.ToString("N");
        var commands = await MonitorAsync(async () =>
        {
            Assert.Single((await store.ReadStepsAsync(run.Value, null, 1, Ct))!.Steps);
            await store.ReadHistoryAsync(run.Value, null, 10, Ct);
        });
        // The client's calls only: MONITOR also lists the commands a script runs inside the server ("[0 lua]").
        Assert.Equal(2, commands.Count(c => c.Contains(hex, StringComparison.Ordinal) && !c.Contains(" lua]", StringComparison.Ordinal)));
        Assert.DoesNotContain(commands, c => c.Contains(hex, StringComparison.Ordinal) && c.Contains("HGETALL", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The commands the server ran while <paramref name="action"/> ran, from a raw MONITOR connection.</summary>
    internal static async Task<List<string>> MonitorAsync(Func<Task> action)
    {
        var endpoint = RedisServer.Configuration.Split(',')[0].Split(':');
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(endpoint[0], int.Parse(endpoint[1], System.Globalization.CultureInfo.InvariantCulture), Ct);
        var stream = tcp.GetStream();
        using var reader = new StreamReader(stream);
        await stream.WriteAsync("MONITOR\r\n"u8.ToArray(), Ct);
        Assert.Equal("+OK", await reader.ReadLineAsync(Ct));
        var lines = new List<string>();
        var reading = Task.Run(async () =>
        {
            while (await reader.ReadLineAsync(Ct) is { } line)
            {
                lines.Add(line);
            }
        }, Ct);
        await action();
        await Task.Delay(300, Ct); // MONITOR lines arrive after the replies
        tcp.Close();
        try
        {
            await reading;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }

        return lines;
    }
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
public sealed class RedisWorkflowStoreDataTests : WorkflowStoreDataTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B8")]
[Collection(nameof(WorkflowTelemetryIsolation))]
public sealed class RedisWorkflowTelemetrySafetyTests : WorkflowTelemetrySafetyTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}
