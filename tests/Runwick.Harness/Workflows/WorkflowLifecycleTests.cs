using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Workflows;
using static Runwick.Harness.Store.WorkflowSql;

namespace Runwick.Harness.Workflows;

[WorkflowName("test.life")]
public sealed record LifeWorkflow(string Script, int N = 0) : IWorkflow<string>;

[WorkflowName("test.versioned", Version = 1)]
public sealed record VersionedV1(string Script) : IWorkflow<string>;

[WorkflowName("test.versioned", Version = 2)]
public sealed record VersionedV2(string Script) : IWorkflow<string>;

/// <summary>Per-test bodies and cleanups shared by every host of one test.</summary>
public sealed class LifeScripts
{
    public ConcurrentDictionary<string, Func<LifeWorkflow, IWorkflowContext, CancellationToken, Task<string>>> Scripts { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, Func<IWorkflowContext, AbandonReason, Task>> Cleanups { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, int> Counters { get; } = new(StringComparer.Ordinal);

    public int Hit(string name) => Counters.AddOrUpdate(name, 1, (_, n) => n + 1);

    public int Count(string name) => Counters.GetValueOrDefault(name);
}

internal sealed class LifeHandler(LifeScripts scripts) : IWorkflowHandler<LifeWorkflow, string>, IWorkflowCleanup<LifeWorkflow>
{
    public Task<string> RunAsync(LifeWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("invoke:" + input.Script);
        return scripts.Scripts[input.Script](input, wf, cancellationToken);
    }

    public Task OnAbandonedAsync(LifeWorkflow input, IWorkflowContext wf, AbandonReason reason, CancellationToken cancellationToken)
    {
        scripts.Hit("cleanup:" + input.Script);
        return scripts.Cleanups.TryGetValue(input.Script, out var cleanup) ? cleanup(wf, reason) : Task.CompletedTask;
    }
}

internal sealed class VersionedHandler(LifeScripts scripts) : IWorkflowHandler<VersionedV1, string>, IWorkflowHandler<VersionedV2, string>
{
    public Task<string> RunAsync(VersionedV1 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("v1:" + input.Script);
        return Task.FromResult("v1");
    }

    public Task<string> RunAsync(VersionedV2 input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("v2:" + input.Script);
        return Task.FromResult("v2");
    }
}

/// <summary>
/// Workflows B3 part 1 on every store (24 §7–§11): event groups, FIFO reads and correlation (WF36–WF38), cancellation and
/// deadlines with cleanup (WF08), child jobs and workflows (WF09), versions, patches and continuation (WF10), recovery.
/// </summary>
public abstract class WorkflowLifecycleTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    static WorkerHost Host(DriverFixture f, LifeScripts scripts, int concurrency = 1, int maxExecutions = 3, Action<RunwickBuilder>? more = null) =>
        WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, concurrency,
            services: s => s.AddSingleton(scripts),
            configure: r =>
            {
                r.AddWorkflow<LifeWorkflow, LifeHandler>().ConfigureJob<WorkflowActivation>()
                    .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(maxExecutions);
                more?.Invoke(r);
            });

    static IWorkflowClient Client(WorkerHost w) => w.Services.GetRequiredService<IWorkflowClient>();

    static async Task<string> State(DriverFixture f, WorkflowRunId run) =>
        (await TextAsync(f, "SELECT state FROM runwick.wf_runs WHERE run_id = @r", ("r", run.Value))).Single();

    static Task WaitState(DriverFixture f, WorkflowRunId run, string state) =>
        WorkerHost.WaitUntil(() => State(f, run).GetAwaiter().GetResult() == state, Long, $"run {run} {state}");

    static Task<long> Activations(DriverFixture f) =>
        CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation'");

    static Task<List<string>> Text(DriverFixture f, string sql, WorkflowRunId run) => TextAsync(f, sql, ("r", run.Value));

    static Task<WorkflowOutcome<string>> Result(WorkerHost w, WorkflowRunId run) => Client(w).WaitForResultAsync<string>(run).WaitAsync(Long);

    static EventSpec Paid => EventSpec.For<string>("paid");

    static EventSpec Declined => EventSpec.For<string>("declined");

    [Fact]
    [Trait("Case", "WF36")]
    public async Task An_any_group_takes_the_earliest_accepted_member_once_and_retires_the_losers()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf36"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["early"] = async (_, wf, _) =>
        {
            await wf.WaitForEventAsync<string>("go");
            var any = await wf.WaitForAnyAsync("payment", [Paid, Declined]);
            await wf.WaitForEventAsync<string>("finish");
            return any.Value!.Member.EventName + ":" + any.Value.Get<string>();
        };
        scripts.Scripts["live"] = async (_, wf, _) =>
        {
            var any = await wf.WaitForAnyAsync("payment", [Paid, Declined]);
            return any.Value!.Member.EventName;
        };
        scripts.Scripts["timeout"] = async (_, wf, _) =>
            (await wf.WaitForAnyAsync("payment", [Paid, Declined], TimeSpan.FromSeconds(1))).TimedOut ? "timed out" : "matched";

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        // Early deliveries in reverse order: acceptance sequence picks the winner, not the member order.
        var early = (await client.StartAsync(new LifeWorkflow("early"))).RunId;
        await WaitState(f, early, "waiting");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(early, "declined", "no", "d-1")).Disposition);
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(early, "paid", "yes", "p-1")).Disposition);
        await client.SignalAsync(early, "go", "", "g-1");
        await WorkerHost.WaitUntil(() => Text(f, "SELECT state FROM runwick.wf_waits WHERE run_id = @r AND kind = 'any'", early).GetAwaiter().GetResult()
            is ["resolved"], Long, "group resolved");
        await WaitState(f, early, "waiting");
        Assert.Equal(["declined|resolved|d-1", "paid|retired|"], await Text(f,
            "SELECT event_name || '|' || state || '|' || coalesce(message_id, '') FROM runwick.wf_waits WHERE run_id = @r AND kind = 'member' ORDER BY event_name", early));

        // A late delivery to the retired loser is refused and stores nothing; the early loser message stays unconsumed.
        Assert.Equal(SignalDisposition.Retired, (await client.SignalAsync(early, "paid", "late", "p-2")).Disposition);
        Assert.Equal(["d-1|1", "g-1|1", "p-1|0"], await Text(f,
            "SELECT message_id || '|' || (consumed_by_wait IS NOT NULL)::int FROM runwick.wf_inbox WHERE run_id = @r ORDER BY message_id", early));
        await client.SignalAsync(early, "finish", "", "f-1");
        Assert.Equal("declined:no", (await Result(w, early)).Value);

        // Delivered while parked: one continuation for the group.
        var live = (await client.StartAsync(new LifeWorkflow("live"))).RunId;
        await WaitState(f, live, "waiting");
        var before = await Activations(f);
        await client.SignalAsync(live, "paid", "yes", "p-1");
        await client.SignalAsync(live, "declined", "no", "d-1");
        Assert.Equal("paid", (await Result(w, live)).Value);
        Assert.Equal(before + 1, await Activations(f));

        // An incomplete group returns an explicit timeout and retires its members.
        var timeout = (await client.StartAsync(new LifeWorkflow("timeout"))).RunId;
        Assert.Equal("timed out", (await Result(w, timeout)).Value);
        Assert.Equal(["any|timed_out", "member|retired", "member|retired"], await Text(f,
            "SELECT kind || '|' || state FROM runwick.wf_waits WHERE run_id = @r ORDER BY kind", timeout));
    }

    [Fact]
    [Trait("Case", "WF37")]
    public async Task An_all_group_records_partial_progress_across_a_restart_without_waking_and_resolves_once()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf37"), Kind);
        var scripts = new LifeScripts();
        EventSpec[] docs = [EventSpec.For<string>("invoice"), EventSpec.For<int>("receipt")];
        scripts.Scripts["docs"] = async (_, wf, _) =>
        {
            var all = await wf.WaitForAllAsync("documents", docs);
            return all.Value!.Get<string>("invoice") + ":" + all.Value.Get<int>("receipt");
        };
        scripts.Scripts["partial"] = async (_, wf, _) =>
        {
            var all = await wf.WaitForAllAsync("documents", docs, TimeSpan.FromSeconds(1));
            return all.TimedOut + ":" + string.Join(",", all.Value!.Matches.Select(m => m.Member.EventName));
        };
        scripts.Scripts["invalid"] = async (_, wf, _) =>
        {
            try
            {
                await wf.WaitForAllAsync("twice", [EventSpec.For<string>("a"), EventSpec.For<string>("a")]);
            }
            catch (ArgumentException)
            {
                scripts.Hit("duplicate refused");
            }

            try
            {
                await wf.WaitForAnyAsync("huge", [.. Enumerable.Range(0, 17).Select(i => EventSpec.For<string>("e" + i))]);
            }
            catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowLimitExceeded)
            {
                scripts.Hit("cap refused");
            }

            return "ok";
        };
        var members = docs;
        scripts.Scripts["changed"] = async (_, wf, _) => (await wf.WaitForAllAsync("documents", members, TimeSpan.FromSeconds(1))).TimedOut.ToString();

        var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var run = (await client.StartAsync(new LifeWorkflow("docs"))).RunId;
        await WaitState(f, run, "waiting");
        var activations = await Activations(f);

        // A partial match records progress and wakes nothing; a second delivery to the matched member is refused.
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "receipt", 7, "r-1")).Disposition);
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(run, "receipt", 8, "r-1")).Disposition);
        Assert.Equal(SignalDisposition.Retired, (await client.SignalAsync(run, "receipt", 9, "r-2")).Disposition);
        Assert.Equal("waiting", await State(f, run));
        Assert.Equal(activations, await Activations(f));
        Assert.Equal(["invoice|open", "receipt|resolved"], await Text(f,
            "SELECT event_name || '|' || state FROM runwick.wf_waits WHERE run_id = @r AND kind = 'member' ORDER BY event_name", run));

        // Restart: the missing member survives, the last one resolves the group with one continuation.
        await w.DisposeAsync();
        await using var again = Host(f, scripts);
        await again.StartAsync();
        client = Client(again);
        await client.SignalAsync(run, "invoice", "inv-1", "i-1");
        Assert.Equal("inv-1:7", (await Result(again, run)).Value);
        Assert.Equal(activations + 1, await Activations(f));

        var partial = (await client.StartAsync(new LifeWorkflow("partial"))).RunId;
        await WaitState(f, partial, "waiting");
        await client.SignalAsync(partial, "invoice", "inv-2", "i-2");
        Assert.Equal("True:invoice", (await Result(again, partial)).Value);
        Assert.Equal(["invoice|resolved", "receipt|retired"], await Text(f,
            "SELECT event_name || '|' || state FROM runwick.wf_waits WHERE run_id = @r AND kind = 'member' ORDER BY event_name", partial));

        var invalid = (await client.StartAsync(new LifeWorkflow("invalid"))).RunId;
        Assert.Equal("ok", (await Result(again, invalid)).Value);
        Assert.Equal((1, 1), (scripts.Count("duplicate refused"), scripts.Count("cap refused")));
        Assert.Equal(0L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_waits WHERE run_id = @r", ("r", invalid.Value)));

        // Changed membership on replay parks before anything else happens.
        var changed = (await client.StartAsync(new LifeWorkflow("changed"))).RunId;
        await WaitState(f, changed, "waiting");
        members = [EventSpec.For<string>("invoice"), EventSpec.For<int>("credit-note")];
        await WaitState(f, changed, "needs_attention");
        Assert.Equal([RunwickErrorCodes.WorkflowReplayMismatch], await Text(f, "SELECT error_code FROM runwick.wf_runs WHERE run_id = @r", changed));
    }

    [Fact]
    [Trait("Case", "WF38")]
    public async Task Fifo_reads_keep_order_a_timed_out_read_consumes_nothing_and_a_correlated_address_retires()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf38"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["stream"] = async (_, wf, _) =>
        {
            var first = await wf.ReadEventAsync<string>("tick", TimeSpan.FromMilliseconds(500));
            await wf.WaitForEventAsync<string>("go");
            var a = await wf.ReadEventAsync<string>("tick");
            var b = await wf.ReadEventAsync<string>("tick");
            return $"{first.TimedOut}|{a.Value}|{b.Value}";
        };
        scripts.Scripts["reply"] = async (_, wf, _) =>
        {
            var reply = await wf.WaitForEventAsync<string>("reply", correlationId: "req-1");
            await wf.WaitForEventAsync<string>("finish");
            return reply.Value!;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        var stream = (await client.StartAsync(new LifeWorkflow("stream"))).RunId;
        await WorkerHost.WaitUntil(() => Text(f, "SELECT state FROM runwick.wf_waits WHERE run_id = @r AND kind = 'event'", stream).GetAwaiter().GetResult()
            is ["open"], Long, "after the first read");
        await client.SignalAsync(stream, "tick", "a", "t-1");
        await client.SignalAsync(stream, "tick", "b", "t-2");
        await client.SignalAsync(stream, "go", "", "g-1");
        Assert.Equal("True|a|b", (await Result(w, stream)).Value);
        Assert.Equal(["read|timed_out|", "read|resolved|t-1", "read|resolved|t-2"], await Text(f,
            "SELECT kind || '|' || state || '|' || coalesce(message_id, '') FROM runwick.wf_waits WHERE run_id = @r AND kind = 'read' ORDER BY state DESC, message_id", stream));

        // A reply to another request does not answer this wait; the matching one does, and afterwards its address is retired.
        var reply = (await client.StartAsync(new LifeWorkflow("reply"))).RunId;
        await WaitState(f, reply, "waiting");
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(reply, "reply", "other", "x-1", correlationId: "req-2")).Disposition);
        Assert.Equal("waiting", await State(f, reply));
        await client.SignalAsync(reply, "reply", "mine", "x-2", correlationId: "req-1");
        await WorkerHost.WaitUntil(() => Text(f, "SELECT state FROM runwick.wf_waits WHERE run_id = @r AND event_name = 'finish'", reply).GetAwaiter().GetResult()
            is ["open"], Long, "the finish wait");
        Assert.Equal(SignalDisposition.Retired, (await client.SignalAsync(reply, "reply", "again", "x-3", correlationId: "req-1")).Disposition);
        await client.SignalAsync(reply, "finish", "", "f-1");
        Assert.Equal("mine", (await Result(w, reply)).Value);
    }

    [Fact]
    [Trait("Case", "WF08")]
    public async Task Cancellation_runs_the_checkpointed_cleanup_once_and_a_running_handler_is_cancelled_after_its_body_drains()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf08"), Kind);
        var scripts = new LifeScripts();
        var release = new TaskCompletionSource();
        scripts.Scripts["parked"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult(scripts.Hit("charge")));
            await wf.WaitForEventAsync<string>("approval");
            return "approved";
        };
        scripts.Cleanups["parked"] = (wf, reason) => wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("refund:" + reason)));
        scripts.Scripts["running"] = async (_, wf, ct) =>
        {
            await wf.StepAsync("slow", async () =>
            {
                scripts.Hit("slow started");
                await release.Task; // ignores cancellation
                return scripts.Hit("slow");
            });
            await wf.StepAsync("after", () => Task.FromResult(scripts.Hit("after")));
            return "done";
        };
        scripts.Scripts["exhausted"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never")).Value!;
        scripts.Cleanups["exhausted"] = (wf, _) => wf.StepAsync<int>("refund", () => throw new InvalidOperationException("refund service down"));

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);

        var parked = (await client.StartAsync(new LifeWorkflow("parked"), new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(3) })).RunId;
        await WaitState(f, parked, "waiting");
        Assert.True(await client.CancelAsync(parked));
        var outcome = await Result(w, parked);
        Assert.Equal((WorkflowOutcomeStatus.Cancelled, RunwickErrorCodes.WorkflowCancelled), (outcome.Status, outcome.Error!.Code));
        Assert.Equal(("completed", 1, 1), ((await client.GetAsync(parked))!.CleanupState, scripts.Count("charge"), scripts.Count("refund:Cancelled")));
        Assert.Equal(["cleanup|refund", "step|charge"], await Text(f, "SELECT kind || '|' || name FROM runwick.wf_steps WHERE run_id = @r ORDER BY kind", parked));
        Assert.False(await client.CancelAsync(parked));
        Assert.Equal(SignalDisposition.RunClosed, (await client.SignalAsync(parked, "approval", "late", "a-1")).Disposition);

        // The deadline job fires later and finds the run terminal: the cancelled outcome stands.
        await Task.Delay(TimeSpan.FromSeconds(3.5));
        await WorkerHost.WaitUntil(() => CountAsync(f, "SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation' AND state <> 'succeeded'")
            .GetAwaiter().GetResult() == 0, Long, "deadline job settled");
        Assert.Equal("cancelled", await State(f, parked));

        // A running body that ignores cancellation drains and is saved; no later step starts; the slot is held until then.
        var running = (await client.StartAsync(new LifeWorkflow("running"))).RunId;
        await WorkerHost.WaitUntil(() => scripts.Count("slow started") == 1, Long, "slow body");
        Assert.True(await client.CancelAsync(running));
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal("running", await State(f, running));
        release.SetResult();
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await Result(w, running)).Status);
        Assert.Equal((1, 0), (scripts.Count("slow"), scripts.Count("after")));
        Assert.Equal(["slow|succeeded"], await Text(f, "SELECT name || '|' || state FROM runwick.wf_steps WHERE run_id = @r", running));

        // Exhausted cleanup stays visible next to the original reason.
        var exhausted = (await client.StartAsync(new LifeWorkflow("exhausted"))).RunId;
        await WaitState(f, exhausted, "waiting");
        await client.CancelAsync(exhausted);
        var failed = await Result(w, exhausted);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, failed.Status);
        Assert.Contains("Cleanup failed", failed.Error!.Message, StringComparison.Ordinal);
        Assert.Equal(["failed"], await Text(f, "SELECT cleanup_state FROM runwick.wf_runs WHERE run_id = @r", exhausted));
        Assert.StartsWith(RunwickErrorCodes.WorkflowStepRetriesExhausted, (await Text(f, "SELECT cleanup_error FROM runwick.wf_runs WHERE run_id = @r", exhausted)).Single(),
            StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Case", "WF08-DEADLINE")]
    public async Task A_due_deadline_times_out_a_parked_a_running_and_a_needs_attention_run()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf08d"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["parked"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never")).Value!;
        scripts.Scripts["running"] = async (_, wf, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct); // cooperative: the deadline cancels the token
            return "never";
        };
        scripts.Scripts["attention"] = async (_, wf, _) =>
        {
            await wf.StepAsync<int>("ship", () => throw new PermanentJobFailureException("rejected", "The carrier rejected it."));
            return "never";
        };
        scripts.Cleanups["parked"] = (wf, reason) => wf.StepAsync("notify", () => Task.FromResult(scripts.Hit("notify:" + reason)));

        await using var w = Host(f, scripts, concurrency: 2);
        await w.StartAsync();
        var client = Client(w);
        var options = new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(1.5) };
        var parked = (await client.StartAsync(new LifeWorkflow("parked"), options)).RunId;
        var running = (await client.StartAsync(new LifeWorkflow("running"), options)).RunId;
        var attention = (await client.StartAsync(new LifeWorkflow("attention"), options)).RunId;
        await WaitState(f, attention, "needs_attention");

        foreach (var run in new[] { parked, running, attention })
        {
            var outcome = await Result(w, run);
            Assert.Equal((WorkflowOutcomeStatus.TimedOut, RunwickErrorCodes.WorkflowTimedOut), (outcome.Status, outcome.Error!.Code));
        }

        Assert.Equal(1, scripts.Count("notify:TimedOut"));
        Assert.Equal(1, scripts.Count("cleanup:running"));
    }

    [Fact]
    [Trait("Case", "WF09")]
    public async Task Child_jobs_and_workflows_run_while_the_parent_holds_no_slot_and_finish_once()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf09"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["parent"] = async (_, wf, _) =>
        {
            await wf.RunJobAsync("receipt", new WorkJob("child-ok"));
            var failed = await wf.TryRunJobAsync("label", new WorkJob("child-bad"));
            var invoice = await wf.RunWorkflowAsync("invoice", new LifeWorkflow("child", 41));
            var broken = await wf.TryRunWorkflowAsync("broken", new LifeWorkflow("child-throws"));
            return $"{failed.Error!.Code}|{invoice}|{broken.Error!.Code}";
        };
        scripts.Scripts["child"] = async (input, wf, _) => (await wf.StepAsync("compute", () => Task.FromResult(input.N + 1))).ToString();
        scripts.Scripts["child-throws"] = (_, _, _) => throw new InvalidOperationException("child bug");
        scripts.Scripts["fan"] = async (_, wf, _) =>
        {
            var children = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => wf.RunWorkflowAsync("part-" + i, new LifeWorkflow("child", i * 10))));
            return string.Join(",", children);
        };

        // One execution slot: the parent parks for each child, so the child can run in the same slot.
        await using var w = Host(f, scripts, concurrency: 1, maxExecutions: 2);
        w.Script.On("child-bad", (_, _, _) => throw new PermanentJobFailureException("label_rejected", "No label."));
        await w.StartAsync();
        var client = Client(w);
        var parent = (await client.StartAsync(new LifeWorkflow("parent"))).RunId;
        var outcome = await Result(w, parent);
        Assert.Equal((WorkflowOutcomeStatus.Completed, $"{RunwickErrorCodes.WorkflowChildFailed}|42|{RunwickErrorCodes.WorkflowHandlerFailed}"),
            (outcome.Status, outcome.Value));
        Assert.Equal(1, w.Script.InvocationsOf("child-ok"));
        Assert.Equal(1, scripts.Count("invoke:child"));
        Assert.Equal(["job|resolved", "job|resolved", "workflow|resolved", "workflow|resolved"], await Text(f,
            "SELECT kind || '|' || state FROM runwick.wf_waits WHERE run_id = @r AND child_id IS NOT NULL ORDER BY kind", parent));
        Assert.Equal(0L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_child_jobs"));
        Assert.Equal(2L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_runs WHERE parent_run_id = @r", ("r", parent.Value)));

        // Parallel children: one child per logical request, joined in order.
        var fan = (await client.StartAsync(new LifeWorkflow("fan"))).RunId;
        Assert.Equal("1,11,21", (await Result(w, fan)).Value);
        Assert.Equal(3L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_runs WHERE parent_run_id = @r", ("r", fan.Value)));
    }

    [Fact]
    [Trait("Case", "WF10")]
    public async Task A_worker_never_claims_an_unregistered_version_and_the_run_waits_visibly_for_one_that_has_it()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf10v"), Kind);
        var scripts = new LifeScripts();
        WorkerHost Versioned(bool v1, bool v2) => Host(f, scripts, more: r =>
        {
            if (v1)
            {
                r.AddWorkflow<VersionedV1, VersionedHandler>();
            }

            if (v2)
            {
                r.AddWorkflow<VersionedV2, VersionedHandler>();
            }
        });

        await using var producer = Versioned(v1: true, v2: false);
        var run = (await Client(producer).StartAsync(new VersionedV1("old"))).RunId;
        await using (var newOnly = Versioned(v1: false, v2: true))
        {
            await newOnly.StartAsync();
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal("ready", await State(f, run));
            Assert.Equal(0L, await CountAsync(f, """
                SELECT count(*) FROM runwick.job_attempts a JOIN runwick.jobs j USING (application, job_id)
                WHERE j.job_name = 'runwick.workflow.activation'
                """));
            Assert.Equal(["pending"], await TextAsync(f, "SELECT state FROM runwick.jobs WHERE job_name = 'runwick.workflow.activation'"));
        }

        await producer.StartAsync();
        Assert.Equal("v1", (await Result(producer, run)).Value);
        Assert.Equal(0, scripts.Count("v2:old"));
    }

    [Fact]
    [Trait("Case", "WF10-PATCH")]
    public async Task Patched_is_false_for_a_run_already_past_the_point_true_for_a_new_run_and_the_decision_repeats()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf10p"), Kind);
        var scripts = new LifeScripts();
        var deployed = false;
        scripts.Scripts["p"] = async (_, wf, _) =>
        {
            await wf.StepAsync("reserve", () => Task.FromResult(1));
            var path = "old";
            if (deployed && wf.Patched("fraud-check"))
            {
                await wf.StepAsync("fraud", () => Task.FromResult(scripts.Hit("fraud")));
                path = "new";
            }

            await wf.WaitForEventAsync<string>("go");
            return path;
        };

        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = Client(w);
        var old = (await client.StartAsync(new LifeWorkflow("p"))).RunId;
        await WaitState(f, old, "waiting");

        deployed = true;
        var fresh = (await client.StartAsync(new LifeWorkflow("p"))).RunId;
        await WaitState(f, fresh, "waiting");
        await client.SignalAsync(old, "go", "", "g-1");
        await client.SignalAsync(fresh, "go", "", "g-2");
        Assert.Equal("old", (await Result(w, old)).Value);
        Assert.Equal("new", (await Result(w, fresh)).Value);
        Assert.Equal(1, scripts.Count("fraud")); // replayed, not run again
        Assert.Equal(["false"], await Text(f, "SELECT convert_from(result, 'UTF8') FROM runwick.wf_steps WHERE run_id = @r AND kind = 'patch'", old));
        Assert.Equal(["true"], await Text(f, "SELECT convert_from(result, 'UTF8') FROM runwick.wf_steps WHERE run_id = @r AND kind = 'patch'", fresh));
    }

    [Fact]
    [Trait("Case", "WF10-CONTINUE")]
    public async Task Continue_as_new_links_both_runs_moves_the_binding_and_pending_messages_once_and_the_result_follows_the_chain()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf10c"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["loop"] = async (input, wf, _) =>
        {
            var tick = await wf.ReadEventAsync<string>("tick");
            if (input.N < 2)
            {
                await wf.ContinueAsNewAsync(new LifeWorkflow("loop", input.N + 1));
            }

            return $"{input.N}:{tick.Value}";
        };

        var w = Host(f, scripts);
        var client = Client(w);
        var first = (await client.StartAsync(new LifeWorkflow("loop"), new WorkflowStartOptions { BusinessId = "order-7" })).RunId;
        foreach (var (body, id) in new[] { ("a", "t-1"), ("b", "t-2"), ("c", "t-3"), ("d", "t-4") })
        {
            await client.SignalAsync(first, "tick", body, id);
        }

        await w.StartAsync();
        Assert.Equal("2:c", (await Result(w, first)).Value);
        var chain = await TextAsync(f, "SELECT run_id::text || '|' || state || '|' || chain_depth FROM runwick.wf_runs ORDER BY chain_depth");
        Assert.Equal(3, chain.Count);
        Assert.Equal(["continued", "continued", "completed"], chain.Select(c => c.Split('|')[1]));
        var last = new WorkflowRunId(Guid.Parse(chain[2].Split('|')[0]));
        Assert.Equal([last.Value.ToString()], await TextAsync(f, "SELECT run_id::text FROM runwick.wf_bindings WHERE business_id = 'order-7'"));
        Assert.Equal(1L, await CountAsync(f, """
            SELECT count(*) FROM runwick.wf_runs a JOIN runwick.wf_runs b ON b.run_id = a.successor_run_id AND b.predecessor_run_id = a.run_id
            WHERE a.run_id = @r
            """, ("r", first.Value)));

        // Each message was consumed once across the chain; the unread one moved to the last run.
        Assert.Equal(["t-4"], await Text(f, "SELECT message_id FROM runwick.wf_inbox WHERE run_id = @r AND consumed_by_wait IS NULL", last));
        Assert.Equal(3L, await CountAsync(f, "SELECT count(*) FROM runwick.wf_inbox WHERE consumed_by_wait IS NOT NULL AND consumed_by_wait <> 'continued'"));
        // A stored message ID is a duplicate before the closed check: a resend after a lost reply reads as applied (24 §7.3).
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(last, "tick", "d again", "t-4")).Disposition);
        Assert.Equal(SignalDisposition.RunClosed, (await client.SignalAsync(first, "tick", "e", "t-5")).Disposition);
        Assert.Equal(new WorkflowRunId(Guid.Parse(chain[1].Split('|')[0])), (await client.GetAsync(first))!.SuccessorRunId);
        await w.DisposeAsync();
    }

    [Fact]
    [Trait("Case", "WF-RECOVERY-TIMER")]
    public async Task Recovery_restages_a_lost_timer_of_a_parked_run_and_the_timeout_then_fires()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfrectimer"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["timer"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never", TimeSpan.FromSeconds(1))).Value ?? "timed out";
        WorkflowRunId run;
        await using (var w = Host(f, scripts))
        {
            await w.StartAsync();
            run = (await Client(w).StartAsync(new LifeWorkflow("timer"))).RunId;
            await WaitState(f, run, "waiting");
        }

        // The timer's job is gone (an operator cancelled it): the parked run would wait forever.
        await using var w2 = Host(f, scripts);
        var store = w2.Services.GetRequiredService<IWorkflowStore>();
        var control = w2.Services.GetRequiredService<IJobControl>();
        var timers = await Text(f, """
            SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j
            WHERE j.state = 'pending' AND j.job_id = (SELECT timer_job FROM runwick.wf_waits WHERE run_id = @r)
            """, run);
        var parts = Assert.Single(timers).Split('|');
        Assert.Equal("cancelled", (await control.CancelAsync(new JobTarget(new JobId(Guid.Parse(parts[0])), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
            long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)), new ManagementActor("test", null, "test"), "test")).Effect);

        await Task.Delay(TimeSpan.FromSeconds(1.2));
        var repaired = 0;
        for (var i = 0; i < 3; i++)
        {
            repaired += await store.RepairAsync(100, CancellationToken.None);
        }

        Assert.Equal(1, repaired);
        await w2.StartAsync();
        Assert.Equal("timed out", (await Result(w2, run)).Value);
    }

    [Fact]
    [Trait("Case", "WF-RECOVERY-TIMER")]
    public async Task Recovery_pages_lost_timers_by_the_whole_key_so_runs_sharing_a_due_time_are_each_reached()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfrecpage"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["one"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("a", TimeSpan.FromSeconds(1))).Value ?? "-";
        WorkflowRunId first, second;
        await using (var w = Host(f, scripts))
        {
            await w.StartAsync();
            first = (await Client(w).StartAsync(new LifeWorkflow("one"))).RunId;
            second = (await Client(w).StartAsync(new LifeWorkflow("one"))).RunId;
            await WaitState(f, first, "waiting");
            await WaitState(f, second, "waiting");
        }

        // Both timers are lost and both waits fall due at the same instant: keys apart only by the run ID.
        await using var w2 = Host(f, scripts);
        var store = w2.Services.GetRequiredService<IWorkflowStore>();
        var control = w2.Services.GetRequiredService<IJobControl>();
        foreach (var run in new[] { first, second })
        {
            foreach (var row in await Text(f, """
                SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j
                WHERE j.state = 'pending' AND j.job_id IN (SELECT timer_job FROM runwick.wf_waits WHERE run_id = @r)
                """, run))
            {
                var parts = row.Split('|');
                Assert.Equal("cancelled", (await control.CancelAsync(new JobTarget(new JobId(Guid.Parse(parts[0])), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                    long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)), new ManagementActor("test", null, "test"), "test")).Effect);
            }
        }

        await Text(f, "UPDATE runwick.wf_waits SET due_at = (SELECT min(due_at) FROM runwick.wf_waits WHERE due_at IS NOT NULL) WHERE due_at IS NOT NULL", first);
        Assert.Equal(["1"], await Text(f, "SELECT count(DISTINCT due_at) FROM runwick.wf_waits WHERE due_at IS NOT NULL AND run_id <> @r", new WorkflowRunId(Guid.Empty)));
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        // Pages of one: the second page continues after the first wait's full key instead of skipping the tied one.
        var repaired = 0;
        for (var i = 0; i < 3; i++)
        {
            repaired += await store.RepairAsync(1, CancellationToken.None);
        }

        Assert.Equal(2, repaired);
        await w2.StartAsync();
        Assert.Equal("-", (await Result(w2, first)).Value);
        Assert.Equal("-", (await Result(w2, second)).Value);
    }

    [Fact]
    [Trait("Case", "WF-RECOVERY-TIMER")]
    public async Task Recovery_wraps_back_to_an_earlier_lost_timer_while_later_timers_keep_falling_due()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfrecwrap"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["long"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("a", TimeSpan.FromHours(1))).Value ?? "-";
        var runs = new List<WorkflowRunId>();
        await using (var w = Host(f, scripts))
        {
            await w.StartAsync();
            for (var i = 0; i < 5; i++)
            {
                runs.Add((await Client(w).StartAsync(new LifeWorkflow("long", i))).RunId);
            }

            foreach (var run in runs)
            {
                await WaitState(f, run, "waiting");
            }
        }

        // A wait falls due as time passes (its timer job keeps its own time, so it stays healthy).
        Task Due(WorkflowRunId run, TimeSpan ago) => f.Kind == StoreKind.Sqlite
            ? TextAsync(f, "UPDATE runwick.wf_waits SET due_at = @d WHERE run_id = @r AND due_at IS NOT NULL",
                ("d", (DateTimeOffset.UtcNow - ago).ToUnixTimeMilliseconds()), ("r", run.Value))
            : TextAsync(f, "UPDATE runwick.wf_waits SET due_at = now() - @ago WHERE run_id = @r AND due_at IS NOT NULL", ("ago", ago), ("r", run.Value));

        await using var w2 = Host(f, scripts);
        var store = w2.Services.GetRequiredService<IWorkflowStore>();
        var control = w2.Services.GetRequiredService<IJobControl>();

        // The first wait is due and its timer healthy when a page of one passes it.
        await Due(runs[0], TimeSpan.FromMinutes(1));
        Assert.Equal(0, await store.RepairAsync(1, CancellationToken.None));

        // Then its timer job is lost, while one more wait falls due before every pass: each would fill the next page, and a sweep
        // without a fixed end would follow them forever and never come back to the lost timer.
        foreach (var row in await Text(f, """
            SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j
            WHERE j.state = 'pending' AND j.job_id = (SELECT timer_job FROM runwick.wf_waits WHERE run_id = @r)
            """, runs[0]))
        {
            var parts = row.Split('|');
            Assert.Equal("cancelled", (await control.CancelAsync(new JobTarget(new JobId(Guid.Parse(parts[0])), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)), new ManagementActor("test", null, "test"), "test")).Effect);
        }

        var repaired = 0;
        foreach (var run in runs.Skip(1))
        {
            await Task.Delay(20);
            await Due(run, TimeSpan.Zero);
            await Task.Delay(20);
            repaired += await store.RepairAsync(1, CancellationToken.None);
        }

        Assert.Equal(1, repaired);
    }

    [Fact]
    [Trait("Case", "WF-RECOVERY")]
    public async Task Recovery_repairs_a_ready_run_without_an_activation_and_an_unlatched_deadline_and_a_second_pass_finds_nothing()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfrec"), Kind);
        var scripts = new LifeScripts();
        scripts.Scripts["quick"] = (_, _, _) => Task.FromResult("done");
        scripts.Scripts["slow"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never")).Value!;

        await using var w = Host(f, scripts);
        var client = Client(w);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var control = w.Services.GetRequiredService<IJobControl>();
        var actor = new ManagementActor("test", null, "test");
        async Task Cancel(string sql, Guid run)
        {
            foreach (var row in await TextAsync(f, sql, ("r", run)))
            {
                var parts = row.Split('|');
                var result = await control.CancelAsync(new JobTarget(new JobId(Guid.Parse(parts[0])), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
                    long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)), actor, "test");
                Assert.Equal("cancelled", result.Effect);
            }
        }

        // An operator cancelled the only activation of a ready run; another run's deadline job is gone.
        var orphan = (await client.StartAsync(new LifeWorkflow("quick"))).RunId;
        await Cancel("""
            SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j JOIN runwick.wf_runs r ON r.activation_job = j.job_id
            WHERE r.run_id = @r
            """, orphan.Value);
        var overdue = (await client.StartAsync(new LifeWorkflow("slow"), new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(1) })).RunId;
        await Cancel("""
            SELECT j.job_id::text || '|' || j.generation || '|' || j.revision FROM runwick.jobs j
            WHERE j.job_name = 'runwick.workflow.activation' AND j.state = 'pending'
              AND j.job_id <> (SELECT activation_job FROM runwick.wf_runs WHERE run_id = @r) AND j.eligible_at > j.created_at
            """, overdue.Value);
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        async Task<int> Pass()
        {
            var total = 0;
            for (var i = 0; i < 3; i++)
            {
                total += await store.RepairAsync(100, CancellationToken.None);
            }

            return total;
        }

        Assert.Equal(2, await Pass());
        Assert.Equal(0, await Pass());
        Assert.Equal(["timed_out"], await Text(f, "SELECT abandon_reason FROM runwick.wf_runs WHERE run_id = @r", overdue));

        await w.StartAsync();
        Assert.Equal("done", (await Result(w, orphan)).Value);
        Assert.Equal(WorkflowOutcomeStatus.TimedOut, (await Result(w, overdue)).Status);
        Assert.Equal(0, await Pass());
    }
}
