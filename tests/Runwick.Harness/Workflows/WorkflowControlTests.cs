using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Faults;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using static Runwick.Harness.Store.WorkflowSql;

namespace Runwick.Harness.Workflows;

/// <summary>
/// Workflows B3 part 2 on every store (24 §13, §14): operator transitions with command receipts and history (pause/resume, retry,
/// supply result, rerun with preview, fork, edit and rerun, compensation, bulk), idempotency keys, run attributes and start paths.
/// </summary>
public abstract class WorkflowControlTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static readonly ControlActor Operator = new("ops@example.test", "Operator", "test", "test reason");

    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    static WorkerHost Host(DriverFixture f, CtlScripts scripts, int maxExecutions = 3, string identity = "worker") =>
        WorkerHost.Create(f.ClientConnectionString(identity), f.Application, f.Faults, 1,
            services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<CtlWorkflow, CtlHandler>().ConfigureJob<WorkflowActivation>()
                .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(maxExecutions));

    static IWorkflowClient Client(WorkerHost w) => w.Services.GetRequiredService<IWorkflowClient>();

    static IWorkflowControl Control(WorkerHost w) => w.Services.GetRequiredService<IWorkflowControl>();

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    static IManagementSession Session(WorkerHost w) => w.Services.GetRequiredService<IManagementSession>();

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    /// <summary>The steps the management preview offers to compensate by default (24 §13.6).</summary>
    static async Task<IReadOnlyList<string>> Offered(WorkerHost w, WorkflowRunId run) =>
        (await Session(w).PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("compensate", run.Value), TestContext.Current.CancellationToken)).Compensation!;

    static async Task<WorkflowCommand> Cmd(WorkerHost w, WorkflowRunId run, Guid? id = null)
    {
        var row = (await Store(w).GetAsync(run.Value, CancellationToken.None))!;
        return new WorkflowCommand(id ?? Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation);
    }

    static async Task<string> State(DriverFixture f, WorkflowRunId run) =>
        (await TextAsync(f, "SELECT state FROM runwick.wf_runs WHERE run_id = @r", ("r", run.Value))).Single();

    static Task WaitState(DriverFixture f, WorkflowRunId run, string state) =>
        WorkerHost.WaitUntil(() => State(f, run).GetAwaiter().GetResult() == state, Long, $"run {run} {state}");

    static Task<List<string>> Text(DriverFixture f, string sql, WorkflowRunId run) => TextAsync(f, sql, ("r", run.Value));

    static async Task<string> StepId(DriverFixture f, WorkflowRunId run, string name) =>
        (await Text(f, "SELECT step_id FROM runwick.wf_steps WHERE run_id = @r AND name = '" + name + "'", run)).Single();

    static Task<WorkflowOutcome<string>> Result(WorkerHost w, WorkflowRunId run) => Client(w).WaitForResultAsync<string>(run).WaitAsync(Long);

    [Theory]
    [Trait("Case", "WF09")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_child_can_outlive_cancellation_but_cannot_answer_a_replacement_wait(bool cancel)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfchildcut"), Kind);
        var scripts = new CtlScripts();
        scripts.Scripts["parent"] = async (_, wf, _) =>
        {
            await wf.StepAsync("prepare", () => Task.FromResult(1));
            var answer = await wf.RunWorkflowAsync("request", new CtlWorkflow("child"));
            return await wf.StepAsync("apply", () =>
            {
                scripts.Hit("apply");
                return Task.FromResult(answer);
            });
        };
        scripts.Scripts["child"] = async (_, wf, _) =>
        {
            await wf.StepAsync("start", () => Task.FromResult(1));
            return (await wf.WaitForEventAsync<string>("reply")).Value!;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var client = Client(w);
        var control = Control(w);
        var parent = (await client.StartAsync(new CtlWorkflow("parent"), ct: ct)).RunId;
        async Task<WorkflowRunId> WaitingChild()
        {
            await WaitState(f, parent, "waiting");
            var read = (await Store(w).ReadRunAsync(parent.Value, ct))!;
            var child = new WorkflowRunId(Assert.Single(read.Waits, x => x.Kind == "workflow" && x.State == "open").ChildId!.Value);
            await WaitState(f, child, "waiting");
            return child;
        }

        var first = await WaitingChild();
        var cut = await StepId(f, parent, "prepare");
        Assert.Contains("live_child", (await control.PreviewRerunAsync(parent.Value, cut))!.Blockers);
        Refused(await control.RerunAsync(await Cmd(w, parent), cut), StoreStatus.InvalidState, "workflow_rerun_blocked");
        if (cancel)
        {
            Assert.True(await client.CancelAsync(parent, ct));
            await WaitState(f, parent, "cancelled");
        }

        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(first, "reply", "old", "one", ct: ct)).Disposition);
        Assert.Equal("old", (await Result(w, first)).Value);
        if (cancel)
        {
            Assert.Equal("cancelled", await State(f, parent));
            Assert.Equal(0, scripts.Count("apply"));
            return;
        }

        Assert.Equal("old", (await Result(w, parent)).Value);
        Applied(await control.RerunAsync(await Cmd(w, parent), cut), "rerun");
        var replacement = await WaitingChild();
        Assert.NotEqual(first, replacement);
        var before = await Cmd(w, parent);
        var childCut = await StepId(f, first, "start");
        Assert.Contains("result_delivered_to_parent", (await control.PreviewRerunAsync(first.Value, childCut))!.Blockers);
        Refused(await control.RerunAsync(await Cmd(w, first), childCut), StoreStatus.InvalidState, "workflow_rerun_blocked");
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(first, "reply", "old", "one", ct: ct)).Disposition);
        Assert.Equal(before.ExpectedRevision, (await Cmd(w, parent)).ExpectedRevision);
        Assert.Equal("waiting", await State(f, parent));
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(replacement, "reply", "new", "two", ct: ct)).Disposition);
        Assert.Equal("new", (await Result(w, parent)).Value);
        Assert.Equal(2, scripts.Count("apply"));
    }

    [Fact]
    public async Task An_unsupported_claim_cannot_consume_a_paused_activation()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfpausedclaim"), Kind);
        await using var w = Host(f, new CtlScripts());
        var run = (await Client(w).StartAsync(new CtlWorkflow("paused"))).RunId;
        var lease = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromSeconds(60));
        Applied(await Control(w).PauseAsync(await Cmd(w, run)), "paused");
        var store = Store(w);
        var before = await store.GetAsync(run.Value, CancellationToken.None);
        var error = await Assert.ThrowsAsync<WorkflowException>(() => store.ClaimAsync(run.Value, 1, null,
            lease.Handle.JobId, lease.Handle.AttemptId, (_, _) => false, CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowVersionUnsupported, error.Code);
        Assert.Equal(before!.Revision, (await store.GetAsync(run.Value, CancellationToken.None))!.Revision);
        Assert.Equal(["ready|0"], await Text(f, "SELECT state || '|' || (activation_job IS NULL)::int FROM runwick.wf_runs WHERE run_id = @r", run));
    }

    [Fact]
    public async Task Cancellation_from_attention_requires_a_fresh_activation_sequence()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfattentionseq"), Kind);
        var scripts = new CtlScripts();
        scripts.Scripts["stop"] = (_, wf, _) => wf.StepAsync<string>("stop", () => throw new PermanentJobFailureException("stop", "stop"));
        WorkflowRunId run;
        await using (var worker = Host(f, scripts))
        {
            await worker.StartAsync();
            run = (await Client(worker).StartAsync(new CtlWorkflow("stop"))).RunId;
            await WaitState(f, run, "needs_attention");
        }

        await using var w = Host(f, scripts, identity: "cleanup");
        Assert.True(await Client(w).CancelAsync(run));
        var lease = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromSeconds(60));
        Task<RunSnapshot?> Claim(long seq) => Store(w).ClaimAsync(run.Value, seq, null, lease.Handle.JobId, lease.Handle.AttemptId,
            (_, _) => true, CancellationToken.None);
        Assert.Null(await Claim(1));
        Assert.Equal("cancelled", (await Claim(2))!.AbandonReason);
    }

    static void Applied(StoreReply<WorkflowControlResult> reply, string effect)
    {
        Assert.True(reply.Status == StoreStatus.Applied, reply.ToString());
        Assert.Equal(effect, reply.Value!.Effect);
    }

    static void Refused(StoreReply<WorkflowControlResult> reply, StoreStatus status, string code)
    {
        Assert.True(reply.Status == status, reply.ToString());
        Assert.Equal(code, reply.Error!.Code);
    }

    [Fact]
    [Trait("Case", "WF38")]
    public async Task A_past_sleep_never_parks_and_an_absolute_sleep_replays_at_an_equivalent_offset_after_early_wake()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfabsolute"), Kind);
        var scripts = new CtlScripts();
        var due = DateTimeOffset.UtcNow.AddDays(2);
        scripts.Scripts["absolute"] = async (_, wf, _) =>
        {
            await wf.SleepUntilAsync("past", DateTimeOffset.UnixEpoch);
            var instant = scripts.Hit("offset") == 1 ? due : due.ToOffset(TimeSpan.FromHours(5.5));
            await wf.SleepUntilAsync("future", instant);
            scripts.Hit("resumed");
            return "awake";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("absolute"))).RunId;
        await WaitState(f, run, "waiting");
        var sleep = Assert.Single((await Store(w).ReadRunAsync(run.Value, CancellationToken.None))!.Waits);
        Assert.Equal(("sleep", "open"), (sleep.Kind, sleep.State));
        Assert.Equal(WorkflowValues.CeilMs(due), sleep.DueAt);
        var command = await Cmd(w, run);
        Applied(await Control(w).WakeAsync(command, sleep.WaitId), "woken");
        Assert.Equal("awake", (await Result(w, run)).Value);
        Assert.True((await Control(w).WakeAsync(command, sleep.WaitId)).Replayed);
        Assert.Equal((2, 1), (scripts.Count("offset"), scripts.Count("resumed")));
        Assert.Equal(["resolved"], await Text(f, "SELECT state FROM runwick.wf_waits WHERE run_id = @r", run));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Named_stop_holds_a_future_body_or_the_next_body_if_already_started(bool started, bool chargeSaved)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfstop"), Kind);
        var scripts = new CtlScripts();
        await using var w = Host(f, scripts);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var charges = 0;
        var packs = 0;
        var ships = 0;
        scripts.Scripts["stop"] = async (_, wf, _) =>
        {
            await wf.WaitForEventAsync<string>("go");
            await wf.StepAsync("charge", async () =>
            {
                Interlocked.Increment(ref charges);
                if (!chargeSaved)
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(Long);
                }
            });
            if (chargeSaved)
            {
                // Arm the stop after charge has committed, while the next body is active.
                // Its checkpoint is the first one that can observe the new request.
                await wf.StepAsync("pack", async () =>
                {
                    Interlocked.Increment(ref packs);
                    entered.TrySetResult();
                    await release.Task.WaitAsync(Long);
                });
            }

            await wf.StepAsync("ship", () => Task.FromResult(Interlocked.Increment(ref ships)));
            return "done";
        };
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("stop"))).RunId;
        await WaitState(f, run, "waiting");
        if (started)
        {
            await Client(w).SignalAsync(run, "go", "yes", "1");
            await entered.Task.WaitAsync(Long);
        }

        try
        {
            var cmd = await Cmd(w, run);
            Applied(await Control(w).StopBeforeAsync(cmd, "charge"), "stop_requested");
            Assert.True((await Control(w).StopBeforeAsync(cmd, "charge")).Replayed);
        }
        finally
        {
            release.TrySetResult();
        }

        if (!started)
        {
            await Client(w).SignalAsync(run, "go", "yes", "1");
        }

        await WorkerHost.WaitUntil(() => Store(w).GetAsync(run.Value, CancellationToken.None).GetAwaiter().GetResult()
            is { State: "ready", Paused: true }, Long, "held at the step boundary");
        Assert.Equal(started ? 1 : 0, charges);
        Assert.Equal(chargeSaved ? 1 : 0, packs);
        Assert.Equal(0, ships);
        Applied(await Control(w).ResumeAsync(await Cmd(w, run)), "resumed");
        Assert.Equal("done", (await Result(w, run)).Value);
        Assert.Equal(1, charges);
        Assert.Equal(chargeSaved ? 1 : 0, packs);
        Assert.Equal(1, ships);
        Assert.Equal(["WorkflowPause", "WorkflowResume"],
            await Text(f, "SELECT operation FROM runwick.wf_history WHERE run_id = @r ORDER BY resulting_revision", run));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Named_stop_on_a_branch_that_finished_without_the_target_cannot_be_resumed_or_mask_a_closed_run(bool resume)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfstopclosed"), Kind);
        var scripts = new CtlScripts();
        scripts.Scripts["skip"] = (_, _, _) => Task.FromResult("done");
        await using var w = Host(f, scripts);
        var run = (await Client(w).StartAsync(new CtlWorkflow("skip"))).RunId;
        var control = Control(w);
        Applied(await control.StopBeforeAsync(await Cmd(w, run), "charge"), "stop_requested");
        await w.StartAsync();
        Assert.Equal("done", (await Result(w, run)).Value);

        var cmd = await Cmd(w, run);
        var reply = resume ? await control.ResumeAsync(cmd) : await control.PauseAsync(cmd);
        Refused(reply, StoreStatus.InvalidState, resume ? "workflow_not_paused" : "workflow_run_closed");
        Assert.Equal(cmd.ExpectedRevision, (await Cmd(w, run)).ExpectedRevision);
        Assert.Equal(["WorkflowPause"], await Text(f, "SELECT operation FROM runwick.wf_history WHERE run_id = @r", run));
    }

    [Fact]
    [Trait("Case", "WF35")]
    public async Task Pause_holds_a_signal_and_a_due_timer_and_resume_releases_each_once_with_receipt_replay()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfpause"), Kind);
        var scripts = new CtlScripts();
        await using var w = Host(f, scripts);
        scripts.Scripts["pause"] = async (_, wf, _) =>
        {
            var go = await wf.WaitForEventAsync<string>("go");
            // Hold dispatch before parking. Otherwise the timer can claim
            // between observing "waiting" and pausing this run.
            await wf.StepAsync("hold-queue", () => WorkflowRaceTestsBase.PauseQueue(w, true));
            await wf.SleepAsync("nap", TimeSpan.FromMilliseconds(300));
            return go.Value!;
        };
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("pause"))).RunId;
        await WaitState(f, run, "waiting");

        var pause = await Cmd(w, run);
        Applied(await Control(w).PauseAsync(pause), "paused");
        var replay = await Control(w).PauseAsync(pause);
        Assert.True(replay is { Status: StoreStatus.Applied, Replayed: true }, replay.ToString());
        Refused(await Control(w).PauseAsync(pause with { CommandId = Guid.CreateVersion7() }), StoreStatus.VersionConflict, "revision_conflict");
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_history WHERE run_id = @r", ("r", run.Value)));

        // A signal while paused is accepted and the wake is held: the run is ready with no activation.
        Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(run, "go", "hi", "g-1")).Disposition);
        Assert.Equal(["ready|1"], await Text(f, "SELECT state || '|' || (activation_job IS NULL)::int FROM runwick.wf_runs WHERE run_id = @r", run));
        await Task.Delay(500);
        Assert.Equal(1, scripts.Count("invoke:pause"));

        Applied(await Control(w).ResumeAsync(await Cmd(w, run)), "resumed");
        await WaitState(f, run, "waiting"); // now on the nap
        Applied(await Control(w).PauseAsync(await Cmd(w, run)), "paused");
        await WorkflowRaceTestsBase.PauseQueue(w, false);

        // The due timer fires while paused: its fact is held (the wait closes, the run is ready, nothing runs).
        await WorkerHost.WaitUntil(() => Text(f, "SELECT state FROM runwick.wf_waits WHERE run_id = @r AND kind = 'sleep'", run)
            .GetAwaiter().GetResult() is ["resolved"], Long, "nap fired");
        Assert.Equal(["ready|1"], await Text(f, "SELECT state || '|' || (activation_job IS NULL)::int FROM runwick.wf_runs WHERE run_id = @r", run));
        var invocations = scripts.Count("invoke:pause");
        Refused(await Control(w).ResumeAsync((await Cmd(w, run)) with { ExpectedRevision = 1 }), StoreStatus.VersionConflict, "revision_conflict");
        Applied(await Control(w).ResumeAsync(await Cmd(w, run)), "resumed");
        Assert.Equal((WorkflowOutcomeStatus.Completed, "hi"), ((await Result(w, run)).Status, (await Result(w, run)).Value));
        Assert.Equal(invocations + 1, scripts.Count("invoke:pause"));
        Assert.Equal(["WorkflowPause", "WorkflowResume", "WorkflowPause", "WorkflowResume"],
            await Text(f, "SELECT operation FROM runwick.wf_history WHERE run_id = @r ORDER BY resulting_revision", run));
        Refused(await Control(w).PauseAsync(await Cmd(w, run)), StoreStatus.InvalidState, "workflow_run_closed");
    }

    [Fact]
    [Trait("Case", "WF-B3-RETRY")]
    public async Task Retry_gives_a_fresh_budget_with_the_same_key_and_supplied_results_are_typed()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfretry"), Kind);
        var scripts = new CtlScripts();
        var tries = new ConcurrentQueue<int>();
        scripts.Scripts["flaky"] = async (_, wf, _) => await wf.StepAsync("charge", s =>
        {
            scripts.Keys.Enqueue(s.IdempotencyKey);
            tries.Enqueue(s.Attempt);
            return scripts.Hit("charge") <= 3 ? throw new InvalidOperationException("down") : Task.FromResult("ok");
        });
        scripts.Scripts["supply"] = async (_, wf, _) =>
        {
            var quote = await wf.StepAsync<int>("quote", () => throw new PermanentJobFailureException("no_quote", "no quote"));
            await wf.StepAsync("notify", () => throw new PermanentJobFailureException("no_mail", "no mail"));
            return "quote " + quote;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();

        var run = (await Client(w).StartAsync(new CtlWorkflow("flaky"))).RunId;
        await WaitState(f, run, "needs_attention");
        Assert.Equal(["workflow_step_retries_exhausted"], await Text(f, "SELECT error_code FROM runwick.wf_runs WHERE run_id = @r", run));
        var charge = await StepId(f, run, "charge");
        Refused(await Control(w).RetryStepAsync(await Cmd(w, run), "nope"), StoreStatus.NotFound, "workflow_step_not_found");
        var retry = await Cmd(w, run);
        Applied(await Control(w).RetryStepAsync(retry, charge), "retrying");
        Assert.True((await Control(w).RetryStepAsync(retry, charge)).Replayed);
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ok"), ((await Result(w, run)).Status, (await Result(w, run)).Value));

        // A fresh budget of three after the retry (try 4 succeeds); the numbering and the idempotency key carry on.
        Assert.Equal([1, 2, 3, 4], tries.ToArray());
        Assert.Single(scripts.Keys.Distinct());
        Assert.Equal(["1|exception", "2|exception", "3|exception", "4|succeeded"],
            await Text(f, "SELECT attempt || '|' || outcome FROM runwick.wf_step_attempts WHERE run_id = @r ORDER BY attempt", run));
        Assert.Equal(["step|failed|3"], await Text(f,
            "SELECT record_kind || '|' || (data->>'state') || '|' || (data->>'attempts') FROM runwick.wf_superseded WHERE run_id = @r", run));
        Assert.Equal(["WorkflowRetryStep"], await Text(f, "SELECT operation FROM runwick.wf_history WHERE run_id = @r", run));
        Refused(await Control(w).RetryStepAsync(await Cmd(w, run), charge), StoreStatus.InvalidState, "workflow_not_needs_attention");

        // Supply result: the declared type is checked against the saved step; a void step records an explicit empty success.
        var other = (await Client(w).StartAsync(new CtlWorkflow("supply"))).RunId;
        await WaitState(f, other, "needs_attention");
        var quote = await StepId(f, other, "quote");
        Refused(await Control(w).SupplyResultAsync(await Cmd(w, other), quote, "\"42\""), StoreStatus.InvalidRequest,
            "workflow_result_type_mismatch");
        Refused(await Control(w).SupplyResultAsync(await Cmd(w, other), quote, "\"" + new string('x', 300_000) + "\""), StoreStatus.InvalidRequest,
            RunwickErrorCodes.WorkflowLimitExceeded);
        var supply = await Cmd(w, other);
        Applied(await Control(w).SupplyResultAsync(supply, quote, "42"), "result_supplied");
        await WorkerHost.WaitUntil(() => Text(f, "SELECT name FROM runwick.wf_steps WHERE run_id = @r AND state = 'failed'", other)
            .GetAwaiter().GetResult() is ["notify"], Long, "notify fails");
        await WaitState(f, other, "needs_attention");
        Applied(await Control(w).SupplyResultAsync(await Cmd(w, other), await StepId(f, other, "notify"), "null"), "result_supplied");
        Assert.Equal("quote 42", (await Result(w, other)).Value);
        Assert.Equal(["notify|succeeded|null", "quote|succeeded|42"], await Text(f,
            "SELECT name || '|' || state || '|' || convert_from(result, 'UTF8') FROM runwick.wf_steps WHERE run_id = @r ORDER BY name", other));

        // The original supply response was lost. A later rerun removed the typed step:
        // resending must still consult the receipt, never supply a value to generation 2.
        await w.StopAsync();
        await using var operatorHost = Host(f, scripts, identity: "operator");
        var control = Control(operatorHost);
        Applied(await control.RerunAsync(await Cmd(operatorHost, other), quote), "rerun");
        Assert.Empty(await Text(f, "SELECT name FROM runwick.wf_steps WHERE run_id = @r", other));
        var replay = await control.SupplyResultAsync(supply, quote, " 42 ");
        Applied(replay, "result_supplied");
        Assert.True(replay.Replayed);
        Assert.Equal(1, replay.Value!.Generation);
        Refused(await control.SupplyResultAsync(supply, quote, "43"), StoreStatus.CommandConflict, RunwickErrorCodes.CommandConflict);
        Assert.Empty(await Text(f, "SELECT name FROM runwick.wf_steps WHERE run_id = @r", other));
    }

    static void Order(CtlScripts scripts)
    {
        scripts.Scripts["order"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", s =>
            {
                scripts.Hit("charge");
                return Task.FromResult("ch" + input.N);
            });
            var approval = await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("ship", s =>
            {
                scripts.Keys.Enqueue(s.IdempotencyKey);
                return scripts.Hit("ship") == 1 ? throw new PermanentJobFailureException("no_stock", "out of stock") : Task.CompletedTask;
            });
            return charge + ":" + approval.Value;
        };
    }

    [Fact]
    [Trait("Case", "WF-B3-RERUN")]
    public async Task Rerun_previews_then_advances_the_generation_keeps_the_prefix_and_needs_fresh_input_after_the_cut()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfrerun"), Kind);
        var scripts = new CtlScripts();
        Order(scripts);
        scripts.Scripts["parallel"] = async (_, wf, _) =>
        {
            await Task.WhenAll(
                wf.StepAsync("slow", async () =>
                {
                    await Task.Delay(400);
                    return 1;
                }),
                wf.StepAsync("fast", () => Task.FromResult(2)));
            await wf.StepAsync("boom", () => throw new PermanentJobFailureException("boom", "boom"));
            return "done";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("order"))).RunId;
        await WaitState(f, run, "waiting");
        await Client(w).SignalAsync(run, "approval", "yes", "a-1");
        await WaitState(f, run, "needs_attention");
        var (charge, ship) = (await StepId(f, run, "charge"), await StepId(f, run, "ship"));

        var fromShip = (await Control(w).PreviewRerunAsync(run.Value, ship))!;
        Assert.Equal([charge], fromShip.Inherited);
        Assert.Equal([ship], fromShip.Invalidated);
        Assert.Empty(fromShip.FreshInput);
        Assert.Empty(fromShip.Blockers);
        var fromCharge = (await Control(w).PreviewRerunAsync(run.Value, charge))!;
        Assert.Empty(fromCharge.Inherited);
        Assert.Equal([charge, ship], fromCharge.Invalidated);
        Assert.Equal(["approval"], fromCharge.FreshInput);

        // Rerun from ship: generation 2, charge and the approval are kept, ship runs again under a new idempotency key.
        Refused(await Control(w).RerunAsync((await Cmd(w, run)) with { ExpectedGeneration = 7 }, ship), StoreStatus.VersionConflict, "revision_conflict");
        var rerun = await Cmd(w, run);
        Applied(await Control(w).RerunAsync(rerun, ship), "rerun");
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ch0:yes"), ((await Result(w, run)).Status, (await Result(w, run)).Value));
        Assert.Equal(2, scripts.Keys.Distinct().Count());
        Assert.Equal((1, 2), (scripts.Count("charge"), scripts.Count("ship")));
        Assert.Equal(["charge|1", "ship|2"], await Text(f, "SELECT name || '|' || generation FROM runwick.wf_steps WHERE run_id = @r ORDER BY ordinal", run));
        Assert.True((await Control(w).RerunAsync(rerun, ship)).Replayed);

        // Rerun a completed run from charge: the consumed approval is not replayed; the old message ID stays a duplicate.
        Applied(await Control(w).RerunAsync(await Cmd(w, run), charge), "rerun");
        await WaitState(f, run, "waiting");
        Assert.Equal(SignalDisposition.Duplicate, (await Client(w).SignalAsync(run, "approval", "yes", "a-1")).Disposition);
        await Client(w).SignalAsync(run, "approval", "again", "a-2");
        Assert.Equal("ch0:again", (await Result(w, run)).Value);
        Assert.Equal((2, 3, 3), (scripts.Count("charge"), scripts.Count("ship"), scripts.Keys.Distinct().Count()));
        Assert.Equal(["3"], await Text(f, "SELECT generation::text FROM runwick.wf_runs WHERE run_id = @r", run));
        Assert.Equal(3L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_superseded WHERE run_id = @r AND record_kind = 'step'", ("r", run.Value)));
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_superseded WHERE run_id = @r AND record_kind = 'wait'", ("r", run.Value)));
        // Run polling never needs the archived records. Step detail still
        // needs them to split the attempt stream at the generation boundary.
        Assert.Empty((await Store(w).ReadRunMetadataAsync(run.Value, TestContext.Current.CancellationToken))!.Superseded);
        var detail = await Session(w).GetWorkflowStepAsync(Admin, run.Value, ship, TestContext.Current.CancellationToken);
        Assert.Equal([1, 2], detail.Superseded.Select(s => s.Generation).Order());
        Assert.Single(detail.Attempts);
        Assert.Equal(3, detail.Step.Generation);
        Assert.Equal(["a-1|0", "a-2|0"], await Text(f,
            "SELECT message_id || '|' || (consumed_by_wait IS NULL)::int FROM runwick.wf_inbox WHERE run_id = @r ORDER BY seq", run));

        // Parallel steps finished out of call order: a cut between them is ambiguous; a cut after both is not.
        var par = (await Client(w).StartAsync(new CtlWorkflow("parallel"))).RunId;
        await WaitState(f, par, "needs_attention");
        var slow = await StepId(f, par, "slow");
        Assert.Contains("ambiguous_parallel_cut", (await Control(w).PreviewRerunAsync(par.Value, slow))!.Blockers);
        Refused(await Control(w).RerunAsync(await Cmd(w, par), slow), StoreStatus.InvalidState, "workflow_rerun_blocked");
        Assert.Empty((await Control(w).PreviewRerunAsync(par.Value, await StepId(f, par, "boom")))!.Blockers);
    }

    [Fact]
    [Trait("Case", "WF32")]
    [Trait("Case", "WF33")]
    public async Task Fork_inherits_the_prefix_without_the_approval_and_edit_and_rerun_starts_over_from_new_input()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wffork"), Kind);
        var scripts = new CtlScripts();
        Order(scripts);
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var source = (await Client(w).StartAsync(new CtlWorkflow("order"), new WorkflowStartOptions
        {
            BusinessId = "order-1", Attributes = new Dictionary<string, string> { ["tenant"] = "acme" },
        })).RunId;
        await WaitState(f, source, "waiting");
        await Client(w).SignalAsync(source, "approval", "yes", "a-1");
        await WaitState(f, source, "needs_attention");
        var ship = await StepId(f, source, "ship");
        var before = (await Store(w).GetAsync(source.Value, CancellationToken.None))!;

        // A fork copies no wait: its preview names the approval received before the cut, which the fork waits for again.
        var preview = (await Control(w).PreviewRerunAsync(source.Value, ship, fork: true))!;
        Assert.Equal(["approval"], preview.FreshInput);
        Assert.Empty(preview.Blockers);
        Assert.Empty((await Control(w).PreviewRerunAsync(source.Value, ship))!.FreshInput);

        var fork = await Cmd(w, source);
        var forked = await Control(w).ForkAsync(fork, ship, "order-1-fork");
        Applied(forked, "forked");
        var copy = new WorkflowRunId(forked.Value!.NewRunId!.Value);
        Assert.Equal(copy.Value, (await Control(w).ForkAsync(fork, ship, "order-1-fork")).Value!.NewRunId); // a lost reply replays the same run
        Refused(await Control(w).ForkAsync(await Cmd(w, source), ship, "order-1"), StoreStatus.UniquenessConflict, RunwickErrorCodes.WorkflowStartConflict);

        // The fork has the charge but not the approval: it waits for its own.
        await WaitState(f, copy, "waiting");
        Assert.Equal(["charge"], await Text(f, "SELECT name FROM runwick.wf_steps WHERE run_id = @r", copy));
        Assert.Equal([source.Value.ToString("D") + "|fork|" + ship + "|tenant=acme"], await Text(f, """
            SELECT r.source_run_id::text || '|' || r.source_kind || '|' || r.source_step_id || '|' || a.name || '=' || a.value
            FROM runwick.wf_runs r JOIN runwick.wf_attributes a USING (run_id) WHERE r.run_id = @r
            """, copy));
        await Client(w).SignalAsync(copy, "approval", "forked", "a-9");
        Assert.Equal("ch0:forked", (await Result(w, copy)).Value);
        Assert.Equal((1, 2), (scripts.Count("charge"), scripts.Count("ship")));

        // The inherited charge is the source's effect: only the source may undo it, never the fork as well (nor is it offered).
        Assert.Empty(await Offered(w, copy));
        Assert.Equal([await StepId(f, source, "charge")], await Offered(w, source));
        Refused(await Control(w).CompensateAsync(await Cmd(w, copy), [await StepId(f, copy, "charge")]), StoreStatus.InvalidState, "workflow_step_inherited");

        // The source is intact: same state, steps and waits; one history row and a revision step.
        var after = (await Store(w).GetAsync(source.Value, CancellationToken.None))!;
        Assert.Equal(("needs_attention", before.Generation, before.Revision + 1), (after.State, after.Generation, after.Revision));
        Assert.Equal(["charge|succeeded", "ship|failed"], await Text(f, "SELECT name || '|' || state FROM runwick.wf_steps WHERE run_id = @r ORDER BY ordinal", source));

        // Edit and rerun: a new run from the beginning with the replacement input; nothing is reused.
        Refused(await Control(w).EditAndRerunAsync(await Cmd(w, source), new LifeWorkflow("x")), StoreStatus.InvalidRequest, "invalid_request");
        var edited = await Control(w).EditAndRerunAsync(await Cmd(w, source), new CtlWorkflow("order", 7));
        Applied(edited, "edited");
        var fresh = new WorkflowRunId(edited.Value!.NewRunId!.Value);
        await WaitState(f, fresh, "waiting");
        Assert.Equal(2, scripts.Count("charge"));
        await Client(w).SignalAsync(fresh, "approval", "edit", "a-1");
        Assert.Equal("ch7:edit", (await Result(w, fresh)).Value);
        Assert.Equal(["edit|acme"], await Text(f, """
            SELECT r.source_kind || '|' || a.value FROM runwick.wf_runs r JOIN runwick.wf_attributes a USING (run_id) WHERE r.run_id = @r
            """, fresh));
        Assert.Equal(["WorkflowFork", "WorkflowEditAndRerun"], await Text(f, "SELECT operation FROM runwick.wf_history WHERE run_id = @r ORDER BY resulting_revision", source));
    }

    [Fact]
    [Trait("Case", "WF34")]
    [Trait("Case", "WF11")]
    public async Task Compensation_runs_one_checkpointed_undo_per_registered_step_and_keeps_the_outcome()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfcomp"), Kind);
        var scripts = new CtlScripts();
        scripts.Scripts["paid"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult("ch-1"));
            await wf.StepAsync("ship", () => Task.CompletedTask);
            return "done";
        };
        scripts.Undo = async (target, wf) =>
        {
            await wf.StepAsync("refund", s =>
            {
                scripts.Hit("refund");
                scripts.Keys.Enqueue(target.IdempotencyKey + "|" + target.StepName);
                return Task.CompletedTask;
            });
            if (scripts.Hit("after-refund") == 1)
            {
                throw new InvalidOperationException("worker lost after the undo, before its acknowledgment");
            }
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("paid"))).RunId;
        Assert.Equal("done", (await Result(w, run)).Value);
        var (charge, ship) = (await StepId(f, run, "charge"), await StepId(f, run, "ship"));

        Refused(await Control(w).CompensateAsync(await Cmd(w, run), [ship]), StoreStatus.InvalidRequest, "workflow_compensation_unregistered");
        var command = await Cmd(w, run);
        await using (var sender = WorkerHost.Create(f.ClientConnectionString("sender"), f.Application, f.Faults, 1,
            services: s => s.AddSingleton(scripts), configure: r => r.AddWorkflow<CtlWorkflow, CtlHandler>(), overrides: WorkflowStoreFaults.Install))
        {
            var target = FaultTarget.Op(WorkflowStoreFaults.Control);
            var interrupted = f.ArmFault(FaultPoint.BeforeCommit, FaultSpec.Throw(), target);
            await Assert.ThrowsAnyAsync<Exception>(() => Control(sender).CompensateAsync(command, [charge]));
            Assert.Equal(1, interrupted.Fired);
            Assert.Equal(command.ExpectedRevision, (await Store(w).GetAsync(run.Value, CancellationToken.None))!.Revision);
            if (Kind != StoreKind.Redis)
            {
                await WorkflowFaultTestsBase.RollbackControlAsync(f, command, () => Control(sender).CompensateAsync(command, [charge]));
            }

            var lost = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, target);
            await Assert.ThrowsAnyAsync<Exception>(() => Control(sender).CompensateAsync(command, [charge]));
            Assert.Equal(1, lost.Fired);
        }

        Assert.Equal("completed", (await Client(w).GetAsync(run))!.State); // the outcome stays visible while the undo runs
        await WorkerHost.WaitUntil(() => Text(f, "SELECT coalesce(compensation_state, '') FROM runwick.wf_runs WHERE run_id = @r", run)
            .GetAwaiter().GetResult() is ["completed"], Long, "compensation completed");

        // A fresh caller after settlement must recover the accepted decision, even though a new request is now refused.
        await using var replacement = Host(f, scripts, identity: "replacement");
        var replay = await Control(replacement).CompensateAsync(command, [charge]);
        Applied(replay, "compensation_requested");
        Assert.True(replay.Replayed);
        Assert.Equal(command.CommandId, Assert.Single((await Store(w).ReadRunAsync(run.Value, CancellationToken.None))!.History).CommandId);

        // The undo step is checkpointed: the fault after it replays it, so the refund ran once, under one stable key.
        Assert.Equal(1, scripts.Count("refund"));
        Assert.Equal(2, scripts.Count("after-refund"));
        Assert.Single(scripts.Keys.Distinct());
        Assert.Equal(["completed|\"done\""], await Text(f, "SELECT state || '|' || convert_from(result, 'UTF8') FROM runwick.wf_runs WHERE run_id = @r", run));
        Assert.Equal(["refund|undo", "undone|" + charge], await Text(f,
            "SELECT CASE kind WHEN 'undone' THEN kind || '|' || name ELSE name || '|' || kind END FROM runwick.wf_steps WHERE run_id = @r AND kind IN ('undo', 'undone') ORDER BY kind", run));
        Refused(await Control(w).CompensateAsync(await Cmd(w, run), [charge]), StoreStatus.InvalidState, "workflow_step_compensated");
        // A finished compensation leaves the action open for steps not undone yet, and the undone charge is no longer offered.
        Assert.Contains("compensate", (await Session(w).GetWorkflowAsync(Admin, run.Value, TestContext.Current.CancellationToken)).AllowedActions);
        Assert.Empty(await Offered(w, run));
        Assert.Equal((WorkflowOutcomeStatus.Completed, "done"), ((await Result(w, run)).Status, (await Result(w, run)).Value));

        // A rerun starts a new generation: the replaced generation's compensation fields do not carry over (B3 review).
        Applied(await Control(w).RerunAsync(await Cmd(w, run), ship), "rerun");
        Assert.Equal(["||"], await Text(f,
            "SELECT coalesce(compensation_state, '') || '|' || coalesce(compensation_error, '') || '|' || coalesce(prior_state, '') FROM runwick.wf_runs WHERE run_id = @r",
            run));
    }

    [Fact]
    [Trait("Case", "WF34")]
    public async Task Compensating_two_targets_runs_each_undo_on_the_handler_context_under_its_own_identity()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfcomp2"), Kind);
        var scripts = new CtlScripts();
        scripts.Scripts["two"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult("a"), key: "a");
            await wf.StepAsync("charge", () => Task.FromResult("b"), key: "b");
            return "done";
        };
        scripts.Undo = async (target, wf) =>
        {
            Assert.Equal("HandlerPump", SynchronizationContext.Current?.GetType().Name); // every undo, not only the first (24 §19.8)
            await wf.StepAsync("refund", s =>
            {
                scripts.Hit("refund:" + target.StepKey);
                scripts.Keys.Enqueue(s.IdempotencyKey);
                return Task.CompletedTask;
            });
            await Task.Yield();
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("two"))).RunId;
        Assert.Equal("done", (await Result(w, run)).Value);
        var charges = await Text(f, "SELECT step_id FROM runwick.wf_steps WHERE run_id = @r AND name = 'charge' ORDER BY key", run);

        Applied(await Control(w).CompensateAsync(await Cmd(w, run), charges), "compensation_requested");
        await WorkerHost.WaitUntil(() => Text(f, "SELECT coalesce(compensation_state, '') FROM runwick.wf_runs WHERE run_id = @r", run)
            .GetAwaiter().GetResult() is ["completed"], Long, "compensation completed");

        // The second target's undo step is its own, not a replay of the first's: both refunds ran, under two keys.
        Assert.Equal((1, 1), (scripts.Count("refund:a"), scripts.Count("refund:b")));
        Assert.Equal(2, scripts.Keys.Distinct().Count());
        Assert.Equal(2L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r AND kind = 'undo'", ("r", run.Value)));
    }

    [Fact]
    [Trait("Case", "WF34-RECOVERY")]
    public async Task Recovery_repairs_a_compensation_whose_activation_is_gone()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfcomprec"), Kind);
        var scripts = new CtlScripts();
        scripts.Scripts["paid"] = async (_, wf, _) => await wf.StepAsync("charge", () => Task.FromResult("ch-1"));
        scripts.Undo = async (_, wf) => await wf.StepAsync("refund", () =>
        {
            scripts.Hit("refund");
            return Task.CompletedTask;
        });
        WorkflowRunId run;
        await using (var w = Host(f, scripts))
        {
            await w.StartAsync();
            run = (await Client(w).StartAsync(new CtlWorkflow("paid"))).RunId;
            Assert.Equal("ch-1", (await Result(w, run)).Value);
        }

        // Compensation requested while no worker runs, and its activation then cancelled by an operator.
        await using var w2 = Host(f, scripts);
        Applied(await Control(w2).CompensateAsync(await Cmd(w2, run), [await StepId(f, run, "charge")]), "compensation_requested");
        var control = w2.Services.GetRequiredService<Runwick.Management.IJobControl>();
        var parts = Assert.Single(await Text(f, """
            SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j JOIN runwick.wf_runs r ON r.activation_job = j.job_id
            WHERE r.run_id = @r
            """, run)).Split('|');
        Assert.Equal("cancelled", (await control.CancelAsync(new Runwick.Management.JobTarget(new JobId(Guid.Parse(parts[0])),
            int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)),
            new Runwick.Management.ManagementActor("test", null, "test"), "test")).Effect);

        var repaired = 0;
        for (var i = 0; i < 3; i++)
        {
            repaired += await Store(w2).RepairAsync(100, CancellationToken.None);
        }

        Assert.Equal(1, repaired);
        await w2.StartAsync();
        await WorkerHost.WaitUntil(() => Text(f, "SELECT coalesce(compensation_state, '') FROM runwick.wf_runs WHERE run_id = @r", run)
            .GetAwaiter().GetResult() is ["completed"], Long, "compensation completed");
        Assert.Equal(1, scripts.Count("refund"));
    }

    [Fact]
    [Trait("Case", "WF35")]
    public async Task Bulk_applies_each_item_with_its_own_receipt_and_reports_outcomes_in_order()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbulk"), Kind);
        var scripts = new CtlScripts();
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var runs = new List<WorkflowRunId>();
        for (var i = 0; i < 3; i++)
        {
            runs.Add((await Client(w).StartAsync(new CtlWorkflow("wait"))).RunId);
        }

        foreach (var r in runs)
        {
            await WaitState(f, r, "waiting");
        }

        List<WorkflowBulkItem> items =
        [
            new(WorkflowAction.Pause, await Cmd(w, runs[0])),
            new(WorkflowAction.Pause, (await Cmd(w, runs[1])) with { ExpectedRevision = 1 }),
            new(WorkflowAction.Cancel, await Cmd(w, runs[2])),
            new(WorkflowAction.Pause, new WorkflowCommand(Guid.CreateVersion7(), Guid.CreateVersion7(), 1, Operator)),
            new(WorkflowAction.Rerun, await Cmd(w, runs[0])),
        ];
        var first = await Control(w).BulkAsync(items);
        Assert.Equal([StoreStatus.Applied, StoreStatus.VersionConflict, StoreStatus.Applied, StoreStatus.NotFound, StoreStatus.InvalidRequest],
            first.Select(r => r.Status).ToArray());
        await WaitState(f, runs[2], "cancelled");

        // Replaying the same items: applied ones replay their answers, nothing is applied twice.
        var again = await Control(w).BulkAsync(items);
        Assert.Equal([true, false, true, false, false], again.Select(r => r.Replayed).ToArray());
        Assert.Equal(2L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_history"));
        Assert.Equal(["paused|waiting", "|waiting", "|cancelled"], await TextAsync(f,
            "SELECT CASE WHEN paused_at IS NULL THEN '' ELSE 'paused' END || '|' || state FROM runwick.wf_runs ORDER BY run_id"));
    }

    [Fact]
    [Trait("Case", "WF44")]
    public async Task Attributes_are_set_at_start_and_in_the_handler_counted_across_activations_and_filterable()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfattr"), Kind);
        var scripts = new CtlScripts();
        scripts.Scripts["tag"] = async (_, wf, _) =>
        {
            wf.SetAttribute("carrier", "dhl");
            await wf.WaitForEventAsync<string>("go");
            wf.SetAttribute("carrier", "dhl"); // unchanged: nothing to write
            wf.SetAttribute("tenant", "globex");
            return "tagged";
        };
        scripts.Scripts["many"] = async (_, wf, _) =>
        {
            await wf.WaitForEventAsync<string>("go");
            wf.SetAttribute("a15", "fits"); // the 16th, counting the 15 stored at start
            wf.SetAttribute("a16", "one too many");
            return "unreachable";
        };
        await using var w = Host(f, scripts, maxExecutions: 1);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("tag"), new WorkflowStartOptions
        {
            Attributes = new Dictionary<string, string> { ["tenant"] = "acme", ["order"] = "8841" },
        })).RunId;
        await WaitState(f, run, "waiting");
        await Client(w).SignalAsync(run, "go", "", "g");
        Assert.Equal("tagged", (await Result(w, run)).Value);
        Assert.Equal(["carrier=dhl", "order=8841", "tenant=globex"],
            await Text(f, "SELECT name || '=' || value FROM runwick.wf_attributes WHERE run_id = @r ORDER BY name", run));

        var store = Store(w);
        Assert.Equal([run.Value], await store.FindByAttributesAsync(new Dictionary<string, string> { ["tenant"] = "globex" }, null, 10, CancellationToken.None));
        Assert.Equal([run.Value], await store.FindByAttributesAsync(new Dictionary<string, string> { ["tenant"] = "globex", ["order"] = "8841" }, null, 10,
            CancellationToken.None));
        Assert.Empty(await store.FindByAttributesAsync(new Dictionary<string, string> { ["tenant"] = "acme" }, null, 10, CancellationToken.None));
        Assert.Empty(await store.FindByAttributesAsync(new Dictionary<string, string> { ["tenant"] = "globex", ["order"] = "1" }, null, 10, CancellationToken.None));

        // Limits: at start (17 attributes, a long value) and across activations (15 stored, two more from the handler).
        var seventeen = Enumerable.Range(0, 17).ToDictionary(i => "a" + i, i => "v");
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, (await Assert.ThrowsAsync<WorkflowException>(() =>
            Client(w).StartAsync(new CtlWorkflow("many"), new WorkflowStartOptions { Attributes = seventeen }))).Code);
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, (await Assert.ThrowsAsync<WorkflowException>(() =>
            Client(w).StartAsync(new CtlWorkflow("many"), new WorkflowStartOptions { Attributes = new Dictionary<string, string> { ["x"] = new string('v', 257) } }))).Code);
        var many = (await Client(w).StartAsync(new CtlWorkflow("many"), new WorkflowStartOptions
        {
            Attributes = Enumerable.Range(0, 15).ToDictionary(i => "a" + i, i => "v"),
        })).RunId;
        await WaitState(f, many, "waiting");
        await Client(w).SignalAsync(many, "go", "", "g");
        var outcome = await Result(w, many);
        Assert.Equal(WorkflowOutcomeStatus.Failed, outcome.Status);
        Assert.Contains("at most 16 attributes", outcome.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(16L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_attributes WHERE run_id = @r", ("r", many.Value))); // a15 fitted
    }

    static Task<List<string>> Attributes(DriverFixture f, WorkflowRunId run) =>
        Text(f, "SELECT name || '=' || value FROM runwick.wf_attributes WHERE run_id = @r ORDER BY name", run);

    [Fact]
    [Trait("Case", "WF44")]
    public async Task An_attribute_set_back_to_its_stored_value_replaces_the_earlier_write_of_the_same_activation()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfattrback"), Kind);
        var scripts = new CtlScripts();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["back"] = async (_, wf, _) =>
        {
            wf.SetAttribute("status", "x");
            await wf.StepAsync("one", () => Task.FromResult("1")); // its checkpoint stores status=x
            wf.SetAttribute("status", "s"); // back to the value stored at start: the next snapshot must still carry it
            await wf.StepAsync("two", () => Task.FromResult("2"));
            await wf.StepAsync("hold", async () =>
            {
                holding.TrySetResult(); // step two's checkpoint is saved; nothing else writes attributes until the test has read them
                await read.Task;
                return "3";
            });
            return "done";
        };
        await using var w = Host(f, scripts, maxExecutions: 1);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("back"), new WorkflowStartOptions
        {
            Attributes = new Dictionary<string, string> { ["status"] = "s" },
        })).RunId;
        await holding.Task.WaitAsync(Long);
        try
        {
            Assert.Equal(["status=s"], await Attributes(f, run));
        }
        finally
        {
            read.TrySetResult();
        }

        Assert.Equal("done", (await Result(w, run)).Value);
    }

    [Fact]
    [Trait("Case", "WF44")]
    public async Task A_checkpoint_after_a_reload_in_the_same_activation_still_writes_its_attributes()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfattrreload"), Kind);
        var scripts = new CtlScripts();
        var inTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["reload"] = async (_, wf, _) =>
        {
            wf.SetAttribute("status", "one");
            await wf.StepAsync("s1", () => Task.FromResult("1"));
            wf.SetAttribute("status", "two");
            await wf.StepAsync("s2", async () =>
            {
                inTwo.TrySetResult(); // the signal arrives while the run is running, so the park below finds it answered
                await signalled.Task;
                return "2";
            });
            await wf.WaitForEventAsync<string>("go"); // the park returns false; the activation reloads and runs the handler again
            wf.SetAttribute("status", "three");
            await wf.StepAsync("s3", () => Task.FromResult("3")); // the reloaded context's first checkpoint
            await wf.StepAsync("hold", async () =>
            {
                holding.TrySetResult(); // s3 is saved; no park or finish has written attributes since
                await read.Task;
                return "4";
            });
            return "done";
        };
        await using var w = Host(f, scripts, maxExecutions: 1);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new CtlWorkflow("reload"))).RunId;
        await inTwo.Task.WaitAsync(Long);
        await Client(w).SignalAsync(run, "go", "", "g");
        signalled.TrySetResult();
        await holding.Task.WaitAsync(Long);
        try
        {
            Assert.Equal(["status=three"], await Attributes(f, run));
        }
        finally
        {
            read.TrySetResult();
        }

        Assert.Equal("done", (await Result(w, run)).Value);
    }
}
