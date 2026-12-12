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
/// Workflows on Redis (24 §16, layout 4): the PostgreSQL workflow cases run through the store-neutral suite (first proof, fence,
/// signal race, timers, mismatch, starts, step budgets, cancellation, deadlines, children, continuation, controls, start intents),
/// plus the Redis-only cases: an interrupted commit script and an early signal racing a park.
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
    [Trait("Case", "WF-FENCE")]
    public async Task A_stale_attempt_cannot_save_a_step_or_park_after_another_attempt_claimed_the_run()
    {
        await using var f = await Start("wf_fence");
        var p = Probe(f);
        await using var w = Host(f, new SuiteScripts());
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var (_, stale, current) = await WorkflowLeases.StaleAndCurrentAsync(f, w, run); // a real attempt whose lease expired, then the job's next attempt

        var step = new SavedStep("s1", 0, "step", "charge", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        StepAttempt[] attempts = [new(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded", null)];
        var save = await Assert.ThrowsAsync<WorkflowException>(() =>
            store.SaveStepAsync(run.Value, stale, "s1", step, attempts, new Dictionary<string, string>(), CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, save.Code);
        var park = await Assert.ThrowsAsync<WorkflowException>(() => store.ParkAsync(run.Value, stale,
            [new WaitRecord("w1", "event", "go", null, "open", null)], new Dictionary<string, string>(), w.Services, CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, park.Code);
        Assert.Empty(await p.StepsAsync(run));
        Assert.Empty(await p.WaitsAsync(run));

        await store.SaveStepAsync(run.Value, current, "s1", step, attempts, new Dictionary<string, string>(), CancellationToken.None);
        Assert.Equal("running", await p.RunStateAsync(run));
        Assert.Single(await p.StepsAsync(run));
        Assert.Null(await store.ClaimAsync(run.Value, 1, null, Guid.NewGuid(), Guid.NewGuid(), (_, _) => true, CancellationToken.None));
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
    [Trait("Case", "WF-TIMER")]
    public async Task A_wait_times_out_and_an_early_event_leaves_a_stale_timer_that_finishes_as_a_no_op()
    {
        await using var f = await Start("wf_timer");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["timeout"] = async (_, wf, _) =>
        {
            var e = await wf.WaitForEventAsync<string>("never", TimeSpan.FromSeconds(1));
            return e.TimedOut ? "timed out" : e.Value!;
        };
        scripts.Scripts["early"] = async (_, wf, _) =>
        {
            var e = await wf.WaitForEventAsync<string>("go", TimeSpan.FromSeconds(4));
            await wf.SleepAsync("pause", TimeSpan.FromMilliseconds(1500));
            return e.TimedOut ? "timed out" : e.Value!;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var timeout = (await client.StartAsync(new SuiteWorkflow("timeout"))).RunId;
        Assert.Equal("timed out", (await Result(w, timeout)).Value);
        Assert.Equal(["event|timed_out"], await p.WaitsAsync(timeout));

        var early = (await client.StartAsync(new SuiteWorkflow("early"))).RunId;
        await WaitRunState(p, early, "waiting");
        await client.SignalAsync(early, "go", "on time", "e-1");
        Assert.Equal("on time", (await Result(w, early)).Value);
        await WorkerHost.WaitUntil(() => p.ActivationsAsync(unfinishedOnly: true).GetAwaiter().GetResult() == 0, Long, "the stale timer job");
        Assert.Equal(6, await p.ActivationsAsync());
        Assert.Equal(["event|resolved", "sleep|resolved"], await p.WaitsAsync(early));
        Assert.Equal(3, scripts.Count("invoke:early"));
    }

    [Fact]
    [Trait("Case", "WF-MISMATCH")]
    public async Task Renaming_a_step_between_activations_parks_in_needs_attention()
    {
        await using var f = await Start("wf_mismatch");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        var stepName = "reserve";
        scripts.Scripts["m"] = async (_, wf, _) =>
        {
            var name = stepName;
            await wf.StepAsync(name, () => Task.FromResult(scripts.Hit("body:" + name)));
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("m"))).RunId;
        await WaitRunState(p, run, "waiting");
        stepName = "reserve-renamed";
        await Client(w).SignalAsync(run, "go", "x", "m-1");
        await WaitRunState(p, run, "needs_attention");
        Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, await p.RunFieldAsync(run, "error_code"));
        Assert.Equal(0, scripts.Count("body:reserve-renamed"));
        Assert.Equal("needs_attention", (await Client(w).GetAsync(run))!.State);
    }

    [Fact]
    [Trait("Case", "WF03")]
    public async Task Concurrent_identical_starts_make_one_run_and_a_changed_input_conflicts()
    {
        await using var f = await Start("wf03");
        var p = Probe(f);
        await using var w = Host(f, new SuiteScripts());
        var client = Client(w);
        var starts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            Task.Run(() => client.StartAsync(new SuiteWorkflow("idle", Note: "same"), new WorkflowStartOptions { BusinessId = "b-1" }))));
        Assert.Single(starts.Select(s => s.RunId).Distinct());
        Assert.Single(starts, s => s.Created);
        Assert.Equal((1, 1), await p.CountsAsync());
        Assert.Equal(1, await p.ActivationsAsync());
        var conflict = await Assert.ThrowsAsync<WorkflowException>(() =>
            client.StartAsync(new SuiteWorkflow("idle", Note: "different"), new WorkflowStartOptions { BusinessId = "b-1" }));
        Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, conflict.Code);
    }

    [Fact]
    [Trait("Case", "WF04")]
    public async Task Step_results_retries_and_failures_follow_the_attempt_budget()
    {
        await using var f = await Start("wf04");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["mixed"] = async (_, wf, _) =>
        {
            var flaky = await wf.StepAsync("flaky", () => scripts.Hit("flaky") < 3 ? throw new InvalidOperationException("boom") : Task.FromResult("ok"));
            var later = await wf.TryStepAsync("later", () => Task.FromResult(scripts.Hit("later") == 1
                ? StepResult<string>.Retry("busy", TimeSpan.FromSeconds(1)) : StepResult<string>.Succeeded("done")));
            var declined = await wf.TryStepAsync("declined", () =>
            {
                scripts.Hit("declined");
                return Task.FromResult(StepResult<int>.Failed("card_declined", "Card was declined."));
            });
            await wf.SleepAsync("between", TimeSpan.FromMilliseconds(1200));
            return $"{flaky}|{later.Value}|{declined.Error!.Code}";
        };
        scripts.Scripts["unhandled"] = async (_, wf, _) =>
        {
            await wf.StepAsync<int>("refund", () => throw new InvalidOperationException("never succeeds"));
            return "unreachable";
        };
        scripts.Scripts["throws"] = (_, _, _) => throw new InvalidOperationException("orchestration bug");

        await using var w = Host(f, scripts, maxExecutions: 2);
        await w.StartAsync();
        var client = Client(w);
        var mixed = (await client.StartAsync(new SuiteWorkflow("mixed"))).RunId;
        Assert.Equal("ok|done|card_declined", (await Result(w, mixed)).Value);
        Assert.Equal(1, scripts.Count("declined"));
        Assert.Equal(["declined|1|failed", "flaky|1|exception", "flaky|2|exception", "flaky|3|succeeded", "later|1|retry", "later|2|succeeded"],
            await p.AttemptsAsync(mixed));
        Assert.Equal(["retry|resolved", "sleep|resolved"], await p.WaitsAsync(mixed));

        var unhandled = (await client.StartAsync(new SuiteWorkflow("unhandled"))).RunId;
        await WaitRunState(p, unhandled, "needs_attention");
        Assert.Equal(RunwickErrorCodes.WorkflowStepRetriesExhausted, await p.RunFieldAsync(unhandled, "error_code"));
        Assert.Equal(["refund|failed|3"], await p.StepsAsync(unhandled));

        var throws = (await client.StartAsync(new SuiteWorkflow("throws"))).RunId;
        var outcome = await Result(w, throws);
        Assert.Equal((WorkflowOutcomeStatus.Failed, RunwickErrorCodes.WorkflowHandlerFailed), (outcome.Status, outcome.Error!.Code));
        Assert.Equal(2, scripts.Count("invoke:throws"));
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
    [Trait("Case", "WF08")]
    public async Task Cancellation_runs_the_checkpointed_cleanup_once_and_a_due_deadline_times_out_a_parked_run()
    {
        await using var f = await Start("wf08");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["parked"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult(scripts.Hit("charge")));
            await wf.WaitForEventAsync<string>("approval");
            return "approved";
        };
        scripts.Cleanups["parked"] = (wf, reason) => wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("refund:" + reason)));
        await using var w = Host(f, scripts, concurrency: 2);
        await w.StartAsync();
        var client = Client(w);

        var parked = (await client.StartAsync(new SuiteWorkflow("parked"), new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(3) })).RunId;
        await WaitRunState(p, parked, "waiting");
        Assert.True(await client.CancelAsync(parked));
        var outcome = await Result(w, parked);
        Assert.Equal((WorkflowOutcomeStatus.Cancelled, RunwickErrorCodes.WorkflowCancelled), (outcome.Status, outcome.Error!.Code));
        Assert.Equal(("completed", 1, 1), ((await client.GetAsync(parked))!.CleanupState, scripts.Count("charge"), scripts.Count("refund:Cancelled")));
        Assert.False(await client.CancelAsync(parked));
        Assert.Equal(SignalDisposition.RunClosed, (await client.SignalAsync(parked, "approval", "late", "a-1")).Disposition);

        var timed = (await client.StartAsync(new SuiteWorkflow("parked", 1), new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(1.5) })).RunId;
        var late = await Result(w, timed);
        Assert.Equal((WorkflowOutcomeStatus.TimedOut, RunwickErrorCodes.WorkflowTimedOut), (late.Status, late.Error!.Code));
        Assert.Equal(1, scripts.Count("refund:TimedOut"));

        // Both deadline jobs settle; the cancelled outcome stands.
        await Task.Delay(TimeSpan.FromSeconds(3.5));
        await WorkerHost.WaitUntil(() => p.ActivationsAsync(unfinishedOnly: true).GetAwaiter().GetResult() == 0, Long, "deadline jobs settled");
        Assert.Equal("cancelled", await p.RunStateAsync(parked));
    }

    [Fact]
    [Trait("Case", "WF09")]
    public async Task Child_jobs_and_workflows_run_while_the_parent_holds_no_slot_and_finish_once()
    {
        await using var f = await Start("wf09");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["parent"] = async (_, wf, _) =>
        {
            await wf.RunJobAsync("receipt", new WorkJob("child-ok"));
            var failed = await wf.TryRunJobAsync("label", new WorkJob("child-bad"));
            var invoice = await wf.RunWorkflowAsync("invoice", new SuiteWorkflow("child", 41));
            var broken = await wf.TryRunWorkflowAsync("broken", new SuiteWorkflow("child-throws"));
            return $"{failed.Error!.Code}|{invoice}|{broken.Error!.Code}";
        };
        scripts.Scripts["child"] = async (input, wf, _) => (await wf.StepAsync("compute", () => Task.FromResult(input.N + 1))).ToString();
        scripts.Scripts["child-throws"] = (_, _, _) => throw new InvalidOperationException("child bug");

        await using var w = Host(f, scripts, concurrency: 1, maxExecutions: 2);
        w.Script.On("child-bad", (_, _, _) => throw new PermanentJobFailureException("label_rejected", "No label."));
        await w.StartAsync();
        var parent = (await Client(w).StartAsync(new SuiteWorkflow("parent"))).RunId;
        var outcome = await Result(w, parent);
        Assert.Equal((WorkflowOutcomeStatus.Completed, $"{RunwickErrorCodes.WorkflowChildFailed}|42|{RunwickErrorCodes.WorkflowHandlerFailed}"),
            (outcome.Status, outcome.Value));
        Assert.Equal(1, w.Script.InvocationsOf("child-ok"));
        Assert.Equal(1, scripts.Count("invoke:child"));
        Assert.Equal(["job|resolved", "job|resolved", "workflow|resolved", "workflow|resolved"], await p.WaitsAsync(parent));
        Assert.Equal(3, (await p.CountsAsync()).Runs);
    }

    [Fact]
    [Trait("Case", "WF10-CONTINUE")]
    public async Task Continue_as_new_moves_the_binding_and_pending_messages_once_and_the_result_follows_the_chain()
    {
        await using var f = await Start("wf10c");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["loop"] = async (input, wf, _) =>
        {
            var tick = await wf.ReadEventAsync<string>("tick");
            if (input.N < 2)
            {
                await wf.ContinueAsNewAsync(new SuiteWorkflow("loop", input.N + 1));
            }

            return $"{input.N}:{tick.Value}";
        };

        await using var w = Host(f, scripts);
        var client = Client(w);
        var first = (await client.StartAsync(new SuiteWorkflow("loop"), new WorkflowStartOptions { BusinessId = "order-7" })).RunId;
        foreach (var (body, id) in new[] { ("a", "t-1"), ("b", "t-2"), ("c", "t-3"), ("d", "t-4") })
        {
            await client.SignalAsync(first, "tick", body, id);
        }

        await w.StartAsync();
        Assert.Equal("2:c", (await Result(w, first)).Value);
        Assert.Equal("continued", await p.RunStateAsync(first));
        var second = new WorkflowRunId(Guid.Parse((await p.RunFieldAsync(first, "successor_run_id"))!));
        var last = new WorkflowRunId(Guid.Parse((await p.RunFieldAsync(second, "successor_run_id"))!));
        Assert.Equal(("completed", "2"), (await p.RunStateAsync(last), await p.RunFieldAsync(last, "chain_depth")));
        Assert.Equal((3, 1), await p.CountsAsync());
        Assert.Equal((2, 1), await p.InboxAsync(last)); // c consumed, d moved on unconsumed
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(last, "tick", "d again", "t-4")).Disposition); // a stored ID first
        Assert.Equal(SignalDisposition.RunClosed, (await client.SignalAsync(first, "tick", "e", "t-5")).Disposition);
        Assert.Equal(second, (await client.GetAsync(first))!.SuccessorRunId);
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
        var applied = await control.PauseAsync(pause);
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
    public async Task Recovery_wraps_back_to_an_earlier_lost_timer_while_later_timers_keep_falling_due()
    {
        await using var f = await Start("wf_recwrap");
        var p = Probe(f);
        var scripts = new SuiteScripts();
        scripts.Scripts["long"] = async (input, wf, _) => (await wf.WaitForEventAsync<string>("a", TimeSpan.FromMilliseconds(1000 + 500 * input.N))).Value ?? "-";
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
        async Task PastDue(WorkflowRunId run)
        {
            var due = DateTimeOffset.Parse((string)(await Wait(run))["DueAt"]!, System.Globalization.CultureInfo.InvariantCulture);
            while (DateTimeOffset.UtcNow < due.AddMilliseconds(50))
            {
                await Task.Delay(20, Ct);
            }
        }

        await using var producer = Host(f, scripts, "producer");
        var store = producer.Services.GetRequiredService<IWorkflowStore>();

        // r3-redis B2: a page of one passes the first due wait while its timer is healthy; then that timer is lost while one more wait
        // falls due before every pass. A sweep whose cutoff moved with each pass would follow them and never come back.
        await PastDue(runs[0]);
        Assert.Equal(0, await store.RepairAsync(1, CancellationToken.None));
        await LoseJobAsync(f, (string)(await Wait(runs[0]))["TimerJob"]!);
        var repaired = 0;
        foreach (var run in runs.Skip(1))
        {
            await PastDue(run);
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
        for (var i = 0; i < 3; i++)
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

        // A 64 KiB budget: the first run's 40 KiB step result goes, the second would pass the budget and waits for the next batch.
        var first = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10)), Ct);
        Assert.Equal(("done", 1), (first.Status, first.Rows));
        Assert.Equal(1, await Expired());

        // The workflow phase commits and the process dies before the cleanup script: the next batch still counts that run.
        var lost = await workflows.ExpireDetailAsync(true, 500, 64 * 1024, true, Ct);
        Assert.Equal(1, lost.Expired);
        Assert.Equal(2, await Expired());
        var next = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10)), Ct);
        Assert.Equal(2, next.Rows); // the interrupted run's expiry and this batch's own
        Assert.Equal(3, await Expired());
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
    public async Task A_workflow_expiry_left_over_midnight_counts_in_the_summary_of_its_own_day()
    {
        await using var f = await Start("wf_retday");
        await using var w = Host(f, new SuiteScripts());
        await w.StartAsync();
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(500, 64 * 1024, TimeSpan.FromSeconds(10));
        Assert.Equal("done", (await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).Status);

        // Yesterday's last batch counted 5; then two runs expired before midnight and one after, all before the next cleanup script.
        var db = (await RedisServer.AdminAsync()).GetDatabase();
        var today = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 86_400_000;
        var progressKey = RedisServer.Key(f.Application, "retention");
        var progress = JsonNode.Parse((string)(await db.HashGetAsync(progressKey, "p:job_detail_completed"))!)!.AsObject();
        (progress["day"], progress["dr"]) = (today - 1, 5);
        await db.HashSetAsync(progressKey, "p:job_detail_completed", progress.ToJsonString());
        var sweep = RedisServer.Key(f.Application, "wf:ix:sweep");
        await db.HashSetAsync(sweep, "n:completed:" + (today - 1).ToString(System.Globalization.CultureInfo.InvariantCulture), 2);
        await db.HashSetAsync(sweep, "n:completed:" + today.ToString(System.Globalization.CultureInfo.InvariantCulture), 1);

        Assert.Equal("done", (await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).Status);
        var session = w.Services.GetRequiredService<IManagementSession>();
        var admin = new ManagementCaller(new ManagementActor("ops@example.test", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        var summary = Assert.Single((await session.ListAuditAsync(admin, new AuditQuery("application", RecordClasses.JobDetailCompleted), Ct)).Items,
            e => e.Operation == "RetentionSummary");
        Assert.Equal(7, (int)summary.Details["rows"]!);
        var classes = (await retention.GetRetentionAsync(f.Application, Ct)).Value.Classes;
        Assert.Equal(1, classes.Single(c => c.RecordClass == RecordClasses.JobDetailCompleted).TodayRows);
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
[Trait("Item", "WF-B5")]
public sealed class RedisWorkflowManagementTests : WorkflowManagementTestsBase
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
[Trait("Item", "WF-B8")]
public sealed class RedisWorkflowContractTests : WorkflowContractTestsBase
{
    protected override StoreKind Kind => StoreKind.Redis;
}

[Trait("Category", "Fault")]
[Trait("Item", "WF-B7")]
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
    }

    /// <summary>The commands the server ran while <paramref name="action"/> ran, from a raw MONITOR connection.</summary>
    static async Task<List<string>> MonitorAsync(Func<Task> action)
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
