using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Workflows;
using static Runwick.Harness.Store.WorkflowSql;

namespace Runwick.Harness.Workflows;

[WorkflowName("test.scripted")]
public sealed record ScriptedWorkflow(string Script, string Note = "") : IWorkflow<string>;

/// <summary>Per-test workflow bodies and counters, shared by every host of one test (the "same code" after a crash).</summary>
public sealed class WorkflowScripts
{
    public ConcurrentDictionary<string, Func<IWorkflowContext, CancellationToken, Task<string>>> Scripts { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, int> Counters { get; } = new(StringComparer.Ordinal);

    public int Hit(string name) => Counters.AddOrUpdate(name, 1, (_, n) => n + 1);

    public int Count(string name) => Counters.GetValueOrDefault(name);
}

internal sealed class ScriptedWorkflowHandler(WorkflowScripts scripts) : IWorkflowHandler<ScriptedWorkflow, string>
{
    public Task<string> RunAsync(ScriptedWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("invoke:" + input.Script);
        return scripts.Scripts[input.Script](wf, cancellationToken);
    }
}

/// <summary>Workflows on every store (24 §6): the first proof, suspension, fence, signal races, timers, replay mismatch and WF03–WF07 parts.</summary>
public abstract class WorkflowTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    static WorkerHost Host(DriverFixture f, WorkflowScripts scripts, string identity = "worker", int concurrency = 1, int maxExecutions = 3,
        string profile = "default") =>
        WorkerHost.Create(f.ClientConnectionString(identity), f.Application, f.Faults, concurrency,
            services: s => s.AddSingleton(scripts),
            options: o =>
            {
                if (profile == "ahead")
                {
                    o.ClaimAhead = 1;
                }
                else if (profile == "buffered")
                {
                    o.UseBufferedFinish(TimeSpan.FromMilliseconds(250));
                }
            },
            configure: r =>
            {
                var activation = r.AddWorkflow<ScriptedWorkflow, ScriptedWorkflowHandler>().ConfigureJob<WorkflowActivation>()
                    .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(maxExecutions);
                if (profile == "rated")
                {
                    activation.RollingWindow(1, TimeSpan.FromSeconds(5));
                }
            });

    static IWorkflowClient Client(WorkerHost w) => w.Services.GetRequiredService<IWorkflowClient>();

    static async Task<string> RunState(DriverFixture f, WorkflowRunId run) =>
        (await TextAsync(f, "SELECT state FROM runwick.wf_runs WHERE run_id = @r", ("r", run.Value))).Single();

    static Task WaitRunState(DriverFixture f, WorkflowRunId run, string state) =>
        WorkerHost.WaitUntil(() => RunState(f, run).GetAwaiter().GetResult() == state, Long, $"run {run} {state}");

    static Task<long> Activations(DriverFixture f) =>
        CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation'");

    static Task<long> UnfinishedActivations(DriverFixture f) =>
        CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation' AND state <> 'succeeded'");

    static Task<List<string>> Text(DriverFixture f, string sql, WorkflowRunId run) => TextAsync(f, sql, ("r", run.Value));

    [Theory]
    [InlineData("default")]
    [InlineData("ahead")]
    [InlineData("buffered")]
    [InlineData("rated")]
    [Trait("Case", "WF-FIRST-PROOF")]
    [Trait("Case", "WF07")]
    public async Task First_proof_charge_survives_a_killed_worker_the_wait_frees_the_slot_and_a_signal_completes_the_run(string profile)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf_first"), Kind);
        if (profile == "rated")
        {
            var admin = await f.OpenClient();
            var rates = admin.Services.GetRequiredService<IRateControlStore>();
            var command = admin.Command(new ActivateCapabilitiesRequest(new Dictionary<string, int> { ["rate_admission"] = 1 },
                new ControlActor("ops", null, "test", "workflow rate admission")));
            Assert.Equal(StoreStatus.Applied, (await rates.ActivateCapabilitiesAsync(command, TestContext.Current.CancellationToken)).Status);
        }
        var scripts = new WorkflowScripts();
        var block = new TaskCompletionSource();
        var killWorkerA = true;
        scripts.Scripts["order"] = async (wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () =>
            {
                scripts.Hit("charge");
                return Task.FromResult("ch-42");
            });
            if (killWorkerA)
            {
                scripts.Hit("killed");
                await block.Task; // worker A dies here: after the charge is saved, before anything else; it ignores cancellation
            }

            var approval = await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("ship", () =>
            {
                scripts.Hit("ship");
                return Task.CompletedTask;
            });
            return charge + ":" + approval.Value;
        };

        var a = Host(f, scripts, "worker-a", profile: profile);
        var run = (await Client(a).StartAsync(new ScriptedWorkflow("order"), new WorkflowStartOptions { BusinessId = "order-42" })).RunId;
        await a.StartAsync();
        await WorkerHost.WaitUntil(() => scripts.Count("killed") == 1, Long, "worker A after the charge");
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r AND name = 'charge' AND state = 'succeeded'", ("r", run.Value)));

        // Kill A: its attempt never finishes and stops renewing; the lease expires in storage.
        killWorkerA = false;
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            await Record.ExceptionAsync(() => a.StopAsync(stop.Token));
        }

        await using var b = Host(f, scripts, "worker-b", profile: profile);
        await b.StartAsync();
        await WaitRunState(f, run, "waiting");
        Assert.Equal(1, scripts.Count("charge"));
        Assert.Equal(0, scripts.Count("ship"));

        // One execution slot: an unrelated job runs while the run waits.
        var other = (await b.DispatchAsync("unrelated")).JobId.Value;
        await WorkerHost.WaitUntil(() => b.Script.Completed.ContainsKey("unrelated"), Long, "unrelated job");
        Assert.Equal("waiting", await RunState(f, run));

        var receipt = await Client(b).SignalAsync(run, "approval", "approved", "msg-1");
        Assert.Equal(SignalDisposition.Accepted, receipt.Disposition);
        var outcome = await Client(b).WaitForResultAsync<string>(run).WaitAsync(Long);
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ch-42:approved"), (outcome.Status, outcome.Value));
        Assert.Equal(1, scripts.Count("charge"));
        Assert.Equal(1, scripts.Count("ship"));
        if (profile == "rated")
        {
            Assert.True(Interlocked.Read(ref b.Engine.RateDeferrals) > 0, "the activation was deferred by its rolling window");
        }

        // The stored history explains every step.
        Assert.Equal(["charge|succeeded|1", "ship|succeeded|1"],
            await Text(f, "SELECT name || '|' || state || '|' || attempts FROM runwick.wf_steps WHERE run_id = @r ORDER BY ordinal", run));
        Assert.Equal(["charge|1|succeeded", "ship|1|succeeded"], await Text(f, """
            SELECT s.name || '|' || a.attempt || '|' || a.outcome FROM runwick.wf_step_attempts a JOIN runwick.wf_steps s USING (run_id, step_id)
            WHERE a.run_id = @r ORDER BY s.ordinal, a.attempt
            """, run));
        Assert.Equal(["event|approval|resolved|msg-1"], await Text(f,
            "SELECT kind || '|' || event_name || '|' || state || '|' || message_id FROM runwick.wf_waits WHERE run_id = @r", run));
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_inbox WHERE run_id = @r AND consumed_by_wait IS NOT NULL", ("r", run.Value)));
        Assert.Equal(["order-42"], await Text(f, "SELECT business_id FROM runwick.wf_bindings WHERE run_id = @r", run));

        // Two activations: the start (killed once, then retaken by B) and the signal wake; both finished through staged completion.
        Assert.Equal(2, await Activations(f));
        Assert.Equal(0, await UnfinishedActivations(f));
        Assert.Contains("abandoned_running", await TextAsync(f, """
            SELECT a.outcome FROM runwick.job_attempts a JOIN runwick.jobs j USING (application, job_id)
            WHERE j.job_name = 'runwick.workflow.activation' AND a.outcome IS NOT NULL
            """));
        await WorkerHost.WaitUntil(() => TextAsync(f, "SELECT state FROM runwick.jobs WHERE job_id = @j", ("j", other))
            .GetAwaiter().GetResult().Single() == "succeeded", Long, "the unrelated job's finish settled");
        block.SetResult();
        await a.DisposeAsync();
    }

    [Fact]
    [Trait("Case", "WF-SUSPEND")]
    public async Task Suspension_cases_on_the_real_store_catch_all_finally_and_parallel_bodies()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf_suspend"), Kind);
        var scripts = new WorkflowScripts();
        scripts.Scripts["s"] = async (wf, _) =>
        {
            var parts = new List<string>();
            try
            {
                var results = await Task.WhenAll(
                    wf.StepAsync("a", async () =>
                    {
                        await Task.Delay(300);
                        scripts.Hit("a");
                        return "a";
                    }),
                    wf.StepAsync("b", async () =>
                    {
                        await Task.Delay(300);
                        scripts.Hit("b");
                        return "b";
                    }),
                    wf.WaitForEventAsync<string>("go").ContinueWith(t => t.Result.Value!, TaskScheduler.Default));
                parts.AddRange(results);
            }
#pragma warning disable CA1031 // user code catching everything must not swallow the suspension
            catch (Exception)
#pragma warning restore CA1031
            {
                scripts.Hit("caught");
            }
            finally
            {
                scripts.Hit("finally");
            }

            return string.Join(",", parts);
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("s"))).RunId;
        await WaitRunState(f, run, "waiting");
        Assert.Equal((1, 1, 0, 0), (scripts.Count("a"), scripts.Count("b"), scripts.Count("caught"), scripts.Count("finally")));
        Assert.Equal(2L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r AND state = 'succeeded'", ("r", run.Value)));

        await Client(w).SignalAsync(run, "go", "go!", "m1");
        var outcome = await Client(w).WaitForResultAsync<string>(run).WaitAsync(Long);
        Assert.Equal("a,b,go!", outcome.Value);
        Assert.Equal((1, 1, 0, 1), (scripts.Count("a"), scripts.Count("b"), scripts.Count("caught"), scripts.Count("finally")));
    }

    [Fact]
    [Trait("Case", "WF-FENCE")]
    public async Task A_stale_attempt_cannot_save_a_step_or_park_after_another_attempt_claimed_the_run()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf_fence"), Kind);
        await using var w = Host(f, new WorkflowScripts());
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("never"))).RunId;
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
        Assert.Equal(0L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r", ("r", run.Value)));
        Assert.Equal(0L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_waits WHERE run_id = @r", ("r", run.Value)));

        await store.SaveStepAsync(run.Value, current, "s1", step, attempts, new Dictionary<string, string>(), CancellationToken.None);
        Assert.Equal(["running"], await Text(f, "SELECT state FROM runwick.wf_runs WHERE run_id = @r", run));
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_steps WHERE run_id = @r", ("r", run.Value)));

        // Another job's activation (not the owner) does not take a running run.
        Assert.Null(await store.ClaimAsync(run.Value, 1, null, Guid.NewGuid(), Guid.NewGuid(), (_, _) => true, CancellationToken.None));
    }

    [Fact]
    [Trait("Case", "WF-SIGNAL-RACE")]
    public async Task A_signal_while_running_is_consumed_in_the_same_activation_and_one_while_waiting_creates_one_activation()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf_signal"), Kind);
        var scripts = new WorkflowScripts();
        var gate = new TaskCompletionSource();
        scripts.Scripts["running"] = async (wf, _) =>
        {
            await wf.StepAsync("hold", async () =>
            {
                scripts.Hit("hold");
                await gate.Task;
            });
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        scripts.Scripts["waiting"] = async (wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        // (a) Committed while the run is running: stored only; the owner finds it before parking and continues.
        var running = (await client.StartAsync(new ScriptedWorkflow("running"))).RunId;
        await WorkerHost.WaitUntil(() => scripts.Count("hold") == 1, Long, "step body running");
        Assert.Equal("running", await RunState(f, running));
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(running, "go", "early", "r-1")).Disposition);
        gate.SetResult();
        Assert.Equal("early", (await client.WaitForResultAsync<string>(running).WaitAsync(Long)).Value);
        Assert.Equal(1, await Activations(f));
        Assert.Equal(0L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_waits WHERE run_id = @r AND state = 'open'", ("r", running.Value)));

        // (b) While waiting: exactly one activation; (c) a duplicate message ID is reported and creates nothing.
        var waiting = (await client.StartAsync(new ScriptedWorkflow("waiting"))).RunId;
        await WaitRunState(f, waiting, "waiting");
        Assert.Equal(2, await Activations(f));
        await w.StopAsync(); // no worker: the woken activation stays queued, so the duplicate lands while the run is ready
        await using var again = Host(f, scripts);
        client = Client(again);
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(waiting, "go", "first", "w-1")).Disposition);
        Assert.Equal("ready", await RunState(f, waiting));
        Assert.Equal(3, await Activations(f));
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(waiting, "go", "changed body", "w-1")).Disposition);
        Assert.Equal(3, await Activations(f));
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_inbox WHERE run_id = @r", ("r", waiting.Value)));

        await again.StartAsync();
        Assert.Equal("first", (await Client(again).WaitForResultAsync<string>(waiting).WaitAsync(Long)).Value);
        Assert.Equal(3, await Activations(f));
        Assert.Equal(SignalDisposition.RunClosed, (await Client(again).SignalAsync(waiting, "go", "late", "w-2")).Disposition);
        await Assert.ThrowsAsync<WorkflowException>(() => Client(again).SignalAsync(new WorkflowRunId(Guid.NewGuid()), "go", "x", "u-1"));
    }

    [Fact]
    [Trait("Case", "WF-TIMER")]
    public async Task A_wait_times_out_and_an_early_event_leaves_a_stale_timer_that_finishes_as_a_no_op()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf_timer"), Kind);
        var scripts = new WorkflowScripts();
        scripts.Scripts["timeout"] = async (wf, _) =>
        {
            var e = await wf.WaitForEventAsync<string>("never", TimeSpan.FromSeconds(1));
            return e.TimedOut ? "timed out" : e.Value!;
        };
        scripts.Scripts["early"] = async (wf, _) =>
        {
            var e = await wf.WaitForEventAsync<string>("go", TimeSpan.FromSeconds(4));
            await wf.SleepAsync("pause", TimeSpan.FromMilliseconds(1500));
            return e.TimedOut ? "timed out" : e.Value!;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        var timeout = (await client.StartAsync(new ScriptedWorkflow("timeout"))).RunId;
        Assert.Equal("timed out", (await client.WaitForResultAsync<string>(timeout).WaitAsync(Long)).Value);
        Assert.Equal(["timed_out"], await Text(f, "SELECT state FROM runwick.wf_waits WHERE run_id = @r", timeout));

        var early = (await client.StartAsync(new ScriptedWorkflow("early"))).RunId;
        await WaitRunState(f, early, "waiting");
        await client.SignalAsync(early, "go", "on time", "e-1");
        Assert.Equal("on time", (await client.WaitForResultAsync<string>(early).WaitAsync(Long)).Value);

        // Timed-out run: start + timer. Early run: start, its go-wait timer (stale, runs last as a no-op), the wake and the sleep timer.
        await WorkerHost.WaitUntil(() => UnfinishedActivations(f).GetAwaiter().GetResult() == 0, Long, "the stale timer job");
        Assert.Equal(6, await Activations(f));
        Assert.Equal(["event|resolved", "sleep|resolved"], await Text(f, "SELECT kind || '|' || state FROM runwick.wf_waits WHERE run_id = @r ORDER BY kind", early));
        Assert.Equal("completed", await RunState(f, early));
        Assert.Equal(3, scripts.Count("invoke:early")); // start, wake, sleep timer: the stale timer never ran the handler
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(18)]
    [Trait("Case", "WF02")]
    public async Task A_saved_route_survives_source_changes_and_reversed_keyed_replay(int count)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf_route"), Kind);
        var scripts = new WorkflowScripts();
        var expected = Enumerable.Range(0, count).Select(i => $"item-{i:D2}").ToArray();
        var source = expected;
        scripts.Scripts["route"] = async (wf, _) =>
        {
            var items = await wf.StepAsync("route", () =>
            {
                scripts.Hit("route");
                return Task.FromResult(source);
            });
            var order = scripts.Count("invoke:route") == 1 ? items.AsEnumerable() : items.Reverse();
            var shipped = await Task.WhenAll(order.Select(key => wf.StepAsync("ship", () =>
            {
                scripts.Hit("ship:" + key);
                return Task.FromResult(key);
            }, key: key)));
            await wf.WaitForEventAsync<string>("release");
            return string.Join(",", shipped);
        };
        WorkflowRunId run;
        await using (var before = Host(f, scripts, "before"))
        {
            await before.StartAsync();
            run = (await Client(before).StartAsync(new ScriptedWorkflow("route"))).RunId;
            await WaitRunState(f, run, "waiting");
            await before.StopAsync();
        }

        source = ["new-item"];
        await using var after = Host(f, scripts, "after");
        await Client(after).SignalAsync(run, "release", "ok", "release-1");
        await after.StartAsync();
        var result = await Client(after).WaitForResultAsync<string>(run).WaitAsync(Long);
        Assert.Equal(WorkflowOutcomeStatus.Completed, result.Status);
        Assert.Equal(string.Join(",", expected.Reverse()), result.Value);
        Assert.Equal(1, scripts.Count("route"));
        Assert.Equal(0, scripts.Count("ship:new-item"));
        Assert.All(expected, key => Assert.Equal(1, scripts.Count("ship:" + key)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Case", "WF02")]
    [Trait("Case", "WF-MISMATCH")]
    public async Task Changing_the_step_name_or_result_type_parks_before_another_effect(bool changeType)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf_mismatch"), Kind);
        var scripts = new WorkflowScripts();
        var changed = false;
        scripts.Scripts["m"] = async (wf, _) =>
        {
            if (changed && changeType)
            {
                await wf.StepAsync("reserve", () =>
                {
                    scripts.Hit("changed");
                    return Task.FromResult("1");
                });
            }
            else
            {
                await wf.StepAsync(changed ? "reserve-renamed" : "reserve", () => Task.FromResult(scripts.Hit(changed ? "changed" : "original")));
            }
            var message = await wf.WaitForEventAsync<string>("go");
            await wf.StepAsync("publish", () => Task.FromResult(scripts.Hit("publish")));
            return message.Value!;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new ScriptedWorkflow("m"))).RunId;
        await WaitRunState(f, run, "waiting");

        changed = true; // a deployment changed the code under a waiting run
        await Client(w).SignalAsync(run, "go", "x", "m-1");
        await WaitRunState(f, run, "needs_attention");
        Assert.Equal([RunwickErrorCodes.WorkflowReplayMismatch], await Text(f, "SELECT error_code FROM runwick.wf_runs WHERE run_id = @r", run));
        Assert.Equal(1, scripts.Count("original"));
        Assert.Equal(0, scripts.Count("changed"));
        Assert.Equal(0, scripts.Count("publish"));
        Assert.Equal("needs_attention", (await Client(w).GetAsync(run))!.State);
        await WorkerHost.WaitUntil(() => UnfinishedActivations(f).GetAwaiter().GetResult() == 0, Long, "settled activation");
    }

    [Fact]
    [Trait("Case", "WF03")]
    public async Task Concurrent_identical_starts_make_one_run_and_a_changed_input_conflicts()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf03"), Kind);
        await using var w = Host(f, new WorkflowScripts());
        var client = Client(w);
        var starts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            Task.Run(() => client.StartAsync(new ScriptedWorkflow("idle", "same"), new WorkflowStartOptions { BusinessId = "b-1" }))));
        Assert.Single(starts.Select(s => s.RunId).Distinct());
        Assert.Single(starts, s => s.Created);
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_runs"));
        Assert.Equal(1L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_bindings"));
        Assert.Equal(1, await Activations(f));

        var conflict = await Assert.ThrowsAsync<WorkflowException>(() =>
            client.StartAsync(new ScriptedWorkflow("idle", "different"), new WorkflowStartOptions { BusinessId = "b-1" }));
        Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, conflict.Code);

        // A cancelled result wait leaves the run as it is.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WaitForResultAsync<string>(starts[0].RunId, cts.Token));
        Assert.Equal("ready", await RunState(f, starts[0].RunId));
    }

    [Fact]
    [Trait("Case", "WF04")]
    public async Task Step_results_retries_and_failures_follow_the_attempt_budget()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf04"), Kind);
        var scripts = new WorkflowScripts();
        scripts.Scripts["mixed"] = async (wf, _) =>
        {
            // Throws twice, then succeeds inside one activation (short retries).
            var flaky = await wf.StepAsync("flaky", () => scripts.Hit("flaky") < 3 ? throw new InvalidOperationException("boom") : Task.FromResult("ok"));

            // An explicit retry of 1 s parks the run on a timer, then succeeds.
            var later = await wf.TryStepAsync("later", () => Task.FromResult(scripts.Hit("later") == 1
                ? StepResult<string>.Retry("busy", TimeSpan.FromSeconds(1)) : StepResult<string>.Succeeded("done")));

            // A handled failure returns its code to the handler (and the same code on replay after the wait).
            var declined = await wf.TryStepAsync("declined", () =>
            {
                scripts.Hit("declined");
                return Task.FromResult(StepResult<int>.Failed("card_declined", "Card was declined."));
            });
            await wf.SleepAsync("between", TimeSpan.FromMilliseconds(1200));
            return $"{flaky}|{later.Value}|{declined.Error!.Code}";
        };
        scripts.Scripts["unhandled"] = async (wf, _) =>
        {
            await wf.StepAsync<int>("refund", () => throw new InvalidOperationException("never succeeds"));
            return "unreachable";
        };
        scripts.Scripts["failed"] = async (wf, _) =>
        {
            await wf.StepAsync<int>("ship", () => throw new PermanentJobFailureException("shipment_rejected", "The carrier rejected the shipment."));
            return "unreachable";
        };
        scripts.Scripts["throws"] = (_, _) => throw new InvalidOperationException("orchestration bug");

        await using var w = Host(f, scripts, maxExecutions: 2);
        await w.StartAsync();
        var client = Client(w);

        var mixed = (await client.StartAsync(new ScriptedWorkflow("mixed"))).RunId;
        Assert.Equal("ok|done|card_declined", (await client.WaitForResultAsync<string>(mixed).WaitAsync(Long)).Value);
        Assert.Equal(1, scripts.Count("declined"));
        Assert.Equal(["declined|1|failed", "flaky|1|exception", "flaky|2|exception", "flaky|3|succeeded", "later|1|retry", "later|2|succeeded"], await Text(f, """
            SELECT s.name || '|' || a.attempt || '|' || a.outcome FROM runwick.wf_step_attempts a JOIN runwick.wf_steps s USING (run_id, step_id)
            WHERE a.run_id = @r ORDER BY s.name, a.attempt
            """, mixed));
        Assert.Equal(["retry|resolved", "sleep|resolved"], await Text(f, "SELECT kind || '|' || state FROM runwick.wf_waits WHERE run_id = @r ORDER BY kind", mixed));

        // A step that keeps throwing exhausts its 3 tries and parks the run in needs_attention.
        var unhandled = (await client.StartAsync(new ScriptedWorkflow("unhandled"))).RunId;
        await WaitRunState(f, unhandled, "needs_attention");
        Assert.Equal([RunwickErrorCodes.WorkflowStepRetriesExhausted + "|3"], await Text(f,
            "SELECT r.error_code || '|' || s.attempts FROM runwick.wf_runs r JOIN runwick.wf_steps s USING (run_id) WHERE r.run_id = @r", unhandled));

        // An unhandled permanent step failure parks with the step's code after one try.
        var failed = (await client.StartAsync(new ScriptedWorkflow("failed"))).RunId;
        await WaitRunState(f, failed, "needs_attention");
        Assert.Equal(["shipment_rejected|1"], await Text(f,
            "SELECT r.error_code || '|' || s.attempts FROM runwick.wf_runs r JOIN runwick.wf_steps s USING (run_id) WHERE r.run_id = @r", failed));

        // A handler that throws retries under the activation job's policy; the last execution fails the run.
        var throws = (await client.StartAsync(new ScriptedWorkflow("throws"))).RunId;
        var outcome = await client.WaitForResultAsync<string>(throws).WaitAsync(Long);
        Assert.Equal((WorkflowOutcomeStatus.Failed, RunwickErrorCodes.WorkflowHandlerFailed), (outcome.Status, outcome.Error!.Code));
        Assert.Equal(2, scripts.Count("invoke:throws"));
    }
}
