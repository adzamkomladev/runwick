using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Faults;
using Runwick.Harness.Peer;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Harness.Workflows;

/// <summary>
/// Crash and fault injection on every store (B8 coverage batch 1). WF05: a real process kill (Harness.Peer, SIGKILL) at each kill
/// point, with a fake external service that keeps an append-only invocation log and an effects ledger. WF11: a reply lost after the
/// store committed (the workflow store behind the fault injector, <see cref="WorkflowStoreFaults"/>) on start, step save, park,
/// finish, signal and the operator controls, then the same command again. The recovery drill (test plan "Two end-to-end drills",
/// steps 1–4 at one slot with two peers run one after the other; step 5 is the WF05 theory's before-checkpoint rows).
/// </summary>
public abstract class WorkflowFaultTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static readonly ControlActor Operator = new("ops@example.test", "Operator", "test", "test reason");

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static IWorkflowClient Client(WorkerHost w) => w.Services.GetRequiredService<IWorkflowClient>();

    static IWorkflowStore Store(WorkerHost w) => w.Services.GetRequiredService<IWorkflowStore>();

    static IWorkflowControl Control(WorkerHost w) => w.Services.GetRequiredService<IWorkflowControl>();

    static IManagementSession Session(WorkerHost w) => w.Services.GetRequiredService<IManagementSession>();

    static async Task<WorkflowRunRead> Read(WorkerHost w, WorkflowRunId run) => (await Store(w).ReadRunAsync(run.Value, Ct))!;

    static Task WaitState(WorkerHost w, WorkflowRunId run, string state) =>
        WorkerHost.WaitUntil(() => Read(w, run).GetAwaiter().GetResult().Head.State == state, Long, $"run {run} {state}");

    static List<string> Steps(WorkflowRunRead r) =>
        [.. r.Steps.OrderBy(s => s.Ordinal).Select(s => s.Name + (string.IsNullOrEmpty(s.Key) ? "" : "[" + s.Key + "]") + "|" + s.State + "|" + s.Attempts)];

    /// <summary>The activation jobs of a run with their attempts, through the management session (every store).</summary>
    static async Task<List<JobDetail>> Activations(WorkerHost w, WorkflowRunId run)
    {
        var page = await Session(w).ListJobsAsync(Admin, new JobListQuery(JobName: WorkflowActivation.Name, Limit: 500), Ct);
        var details = await Task.WhenAll(page.Items.Select(j => Session(w).GetJobAsync(Admin, j.JobId, Ct)));
        return [.. details.Where(d => d.WorkflowRunId == run.Value)];
    }

    static async Task<WorkflowCommand> Cmd(WorkerHost w, WorkflowRunId run, Guid? id = null)
    {
        var row = (await Store(w).GetAsync(run.Value, CancellationToken.None))!;
        return new WorkflowCommand(id ?? Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation);
    }

    // ------------------------------------------------------------------ WF05: real process kills

    /// <summary>A host in the test process that never runs work: it starts runs, sends signals, dispatches jobs and reads.</summary>
    static WorkerHost Reader(DriverFixture f, string dir) => DrillHosts.Create(f.ClientConnectionString("reader"), f.Application, f.Faults,
        new DrillOptions { Directory = dir });

    /// <summary>A peer process hosting the drill workflow at one slot; <paramref name="killAt"/> is a handler point where it stops.</summary>
    static async Task<PeerClient> PeerWorker(DriverFixture f, string identity, string dir, string? killAt = null)
    {
        var peer = await f.StartPeer(identity);
        await peer.SendAsync("startWorkflowWorker", new JsonObject
        {
            ["cs"] = f.Kind == StoreKind.Sqlite ? null : f.ClientConnectionString(identity),
            ["app"] = f.Application,
            ["dir"] = dir,
            ["killAt"] = killAt,
        });
        return peer;
    }

    /// <summary>Store kill points: the workflow store call and where (KillProcess at that fault point of the peer).</summary>
    static (string Point, string Operation)? StorePoint(string point) => point switch
    {
        "after-checkpoint-before-reply" => (nameof(FaultPoint.AfterCommitBeforeReply), WorkflowStoreFaults.SaveStep),
        "settlement-before-commit" => (nameof(FaultPoint.BeforeCommit), WorkflowStoreFaults.Finish),
        "settlement-after-commit" => (nameof(FaultPoint.AfterCommitBeforeReply), WorkflowStoreFaults.Finish),
        _ => null,
    };

    public static TheoryData<string, bool> KillPoints => new()
    {
        { DrillOptions.BeforeBody, false },
        { DrillOptions.AfterEffectBeforeCheckpoint, false },
        { DrillOptions.AfterEffectBeforeCheckpoint, true },
        { "after-checkpoint-before-reply", false },
        { "after-checkpoint-before-reply", true },
        { DrillOptions.BeforeNextStep, false },
        { "settlement-before-commit", false },
        { "settlement-after-commit", false },
    };

    /// <summary>
    /// WF05 (and drill step 5): peer A is SIGKILLed at the point; peer B takes the run after A's lease expires. Confirmed work never
    /// repeats; work done but not checkpointed is called again with the same idempotency key, so the idempotent service makes one effect
    /// and the run keeps one durable result. The non-idempotent probe shows the documented risk: two effects for one step, made visible by
    /// the activation's second attempt and the repeated key in the invocation log, never silently.
    /// </summary>
    [Theory]
    [MemberData(nameof(KillPoints))]
    [Trait("Case", "WF05")]
    public async Task A_worker_process_killed_at_each_point_repeats_only_unconfirmed_work_with_the_same_key(string point, bool probe)
    {
        await using var f = await Start("wf_kill");
        var dir = Directory.CreateTempSubdirectory("runwick-wf05-").FullName;
        await using var reader = Reader(f, dir);
        var store = StorePoint(point);
        var a = await PeerWorker(f, "peer-a", dir, store is null ? point : null);
        if (store is { } s)
        {
            await a.SendAsync("armFault", new JsonObject { ["point"] = s.Point, ["action"] = "KillProcess", ["operation"] = s.Operation });
        }

        // Drill step 1: two starts with one business ID make one run.
        var order = new DrillOrder("o-1", probe);
        var first = await Client(reader).StartAsync(order, new WorkflowStartOptions { BusinessId = "order-1" }, Ct);
        var again = await Client(reader).StartAsync(order, new WorkflowStartOptions { BusinessId = "order-1" }, Ct);
        Assert.True(first.Created);
        Assert.Equal((first.RunId, false), (again.RunId, again.Created));
        var run = first.RunId;

        await a.WaitForEventAsync("atBarrier", e => e.Body["action"]?.GetValue<string>() == "KillProcess", Long);
        a.Kill();
        var callsAtKill = FakeService.Invocations(dir).Count(l => l.StartsWith("charge|", StringComparison.Ordinal));

        _ = await PeerWorker(f, "peer-b", dir); // disposed with the fixture
        var outcome = await Client(reader).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);
        Assert.True(outcome.Status == WorkflowOutcomeStatus.Completed, outcome.Error?.ToString());
        var (charge, ship) = (outcome.Value!.Split(':')[0], outcome.Value.Split(':')[2]);

        var calls = FakeService.Invocations(dir);
        var chargeCalls = calls.Where(l => l.StartsWith("charge|", StringComparison.Ordinal)).ToList();
        var unconfirmed = point == DrillOptions.AfterEffectBeforeCheckpoint;
        Assert.Equal(unconfirmed ? 1 : point == DrillOptions.BeforeBody ? 0 : 1, callsAtKill);
        Assert.Equal(unconfirmed ? 2 : 1, chargeCalls.Count); // confirmed work never repeats
        Assert.Single(chargeCalls.Distinct()); // every call of the step carries the same idempotency key
        Assert.Single(calls, l => l.StartsWith("ship|", StringComparison.Ordinal));

        // One durable result per step, one attempt row each: the crash wrote nothing for the step (24 §2.2).
        var read = await Read(reader, run);
        Assert.Equal(["charge|succeeded|1", "ship|succeeded|1"], Steps(read));
        var names = read.Steps.ToDictionary(st => st.StepId, st => st.Name);
        Assert.Equal(["charge|1|succeeded", "ship|1|succeeded"], read.Attempts.Select(x => names[x.StepId] + "|" + x.Attempt + "|" + x.Outcome).Order(StringComparer.Ordinal));

        if (probe)
        {
            // The probe makes an effect per call: the result is the last call's effect; the repeat is not silent.
            var effects = FakeService.ProbeEffects(dir).Where(l => l.StartsWith("charge|", StringComparison.Ordinal)).ToList();
            Assert.Equal(chargeCalls.Count, effects.Count);
            Assert.EndsWith("|" + charge, effects[^1], StringComparison.Ordinal);
        }
        else
        {
            // Exactly one external effect per step at the idempotent service, and it is the durable result.
            var effects = FakeService.Effects(dir);
            Assert.Equal(2, effects.Count);
            Assert.Equal("charge", effects.Single(e => e.StartsWith("charge|", StringComparison.Ordinal)).Split('|')[0]);
            Assert.EndsWith("|" + charge, effects.Single(e => e.StartsWith("charge|", StringComparison.Ordinal)), StringComparison.Ordinal);
            Assert.EndsWith("|" + ship, effects.Single(e => e.StartsWith("ship|", StringComparison.Ordinal)), StringComparison.Ordinal);
        }

        // The crash is visible: the killed activation has a second attempt (or, when A committed the finish, nothing was left to retry).
        // Nothing is left behind: every activation finished, the run is completed with one binding.
        var activations = await Activations(reader, run);
        Assert.All(activations, j => Assert.Equal("succeeded", j.Job.State));
        Assert.Equal(point == "settlement-after-commit" ? 1 : 2, Assert.Single(activations).Attempts.Count);
        Assert.Equal(run.Value, await Store(reader).FindByBusinessIdAsync("drill.order", "order-1", Ct));
    }

    /// <summary>
    /// Recovery drill steps 1–4 at one slot, two peers one after the other: kill after the charge checkpoint; the second peer re-enters,
    /// the charge body ran once, the approval wait is visible and an ordinary job completes on the same slot. The same approval twice
    /// with the first acknowledgment lost resumes once; two keyed shipments (one retried) and a queued receipt child finish at one slot;
    /// nothing is left pending.
    /// </summary>
    [Fact]
    [Trait("Case", "WF05")]
    [Trait("Case", "DRILL-1")]
    public async Task Recovery_drill_at_one_slot_with_two_peers_survives_a_kill_and_a_lost_approval_acknowledgment()
    {
        await using var f = await Start("wf_drill");
        var dir = Directory.CreateTempSubdirectory("runwick-drill-").FullName;
        await using var reader = Reader(f, dir);
        var a = await PeerWorker(f, "peer-a", dir);
        await a.SendAsync("armFault", new JsonObject
        {
            ["point"] = nameof(FaultPoint.AfterCommitBeforeReply), ["action"] = "KillProcess", ["operation"] = WorkflowStoreFaults.SaveStep,
        });
        var order = new DrillOrder("o-7", Full: true);
        var run = (await Client(reader).StartAsync(order, new WorkflowStartOptions { BusinessId = "order-7" }, Ct)).RunId;
        Assert.False((await Client(reader).StartAsync(order, new WorkflowStartOptions { BusinessId = "order-7" }, Ct)).Created);
        await a.WaitForEventAsync("atBarrier", e => e.Body["action"]?.GetValue<string>() == "KillProcess", Long);
        a.Kill();

        // Step 2: the second peer re-enters; the charge body was called once; the approval wait is visible; an ordinary job completes.
        _ = await PeerWorker(f, "peer-b", dir); // disposed with the fixture
        await WaitState(reader, run, "waiting");
        Assert.Single(FakeService.Invocations(dir), l => l.StartsWith("charge|", StringComparison.Ordinal));
        Assert.Contains((await Read(reader, run)).Waits, w => w is { Kind: "event", EventName: "approval", State: "open" });
        var job = (await reader.DispatchAsync("unrelated-7")).JobId.Value;
        await WorkerHost.WaitUntil(() => Session(reader).GetJobAsync(Admin, job, Ct).GetAwaiter().GetResult().Job.State == "succeeded", Long, "ordinary job");
        Assert.Equal("waiting", (await Read(reader, run)).Head.State);

        // Step 3: the same approval twice, the first acknowledgment lost after the store accepted it: one message, one resume.
        var lost = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Op(WorkflowStoreFaults.Signal));
        await Assert.ThrowsAnyAsync<Exception>(() => Client(reader).SignalAsync(run, "approval", "yes", "approval-7", ct: Ct));
        Assert.Equal(1, lost.Fired);
        Assert.Equal(SignalDisposition.Duplicate, (await Client(reader).SignalAsync(run, "approval", "yes", "approval-7", ct: Ct)).Disposition);

        // Step 4: the shipments and the receipt child finish at one slot; the order completes; nothing is pending.
        var outcome = await Client(reader).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);
        Assert.True(outcome.Status == WorkflowOutcomeStatus.Completed, outcome.Error?.ToString());
        Assert.StartsWith("yes+shipment-", outcome.Value!.Split(':')[1], StringComparison.Ordinal);
        var calls = FakeService.Invocations(dir);
        Assert.Equal((1, 2, 1), (calls.Count(l => l.StartsWith("charge|", StringComparison.Ordinal)),
            calls.Count(l => l.StartsWith("shipment|", StringComparison.Ordinal)), calls.Count(l => l.StartsWith("ship|", StringComparison.Ordinal))));
        Assert.Equal(4, FakeService.Effects(dir).Count);

        var read = await Read(reader, run);
        Assert.Equal(["charge|succeeded|1", "shipment[a]|succeeded|1", "shipment[b]|succeeded|2", "ship|succeeded|1"],
            Steps(read).Where(s => !s.StartsWith("receipt", StringComparison.Ordinal)));
        Assert.All(read.Waits, w => Assert.Equal("resolved", w.State));
        Assert.Contains(read.Waits, w => w.Kind == "job");
        Assert.NotNull(Assert.Single(read.Inbox).ConsumedByWait);

        // Start, the approval's wake and the receipt's wake: three activations, all finished; the receipt job and the ordinary job succeeded.
        var activations = await Activations(reader, run);
        Assert.Equal(3, activations.Count);
        Assert.All(activations, j => Assert.Equal("succeeded", j.Job.State));
        var jobs = await Session(reader).ListJobsAsync(Admin, new JobListQuery(Limit: 500), Ct);
        Assert.All(jobs.Items, j => Assert.Equal("succeeded", j.State));
        Assert.Equal(2 + 3, jobs.Items.Count); // unrelated-7, receipt-o-7 and the three activations
    }

    [Fact]
    [Trait("Case", "WF25")]
    public async Task An_approval_after_the_charge_but_before_the_wait_is_consumed_once_after_a_process_kill()
    {
        await using var f = await Start("wf_early");
        var dir = Directory.CreateTempSubdirectory("runwick-wf25-").FullName;
        await using var reader = Reader(f, dir);
        var client = Client(reader);
        var a = await PeerWorker(f, "peer-a", dir, DrillOptions.BeforeNextStep);
        var run = (await client.StartAsync(new DrillOrder("early", Full: true, CorrelateApproval: true), ct: Ct)).RunId;
        await a.WaitForEventAsync("atBarrier", e => e.Body["action"]?.GetValue<string>() == "KillProcess", Long);
        var before = await Read(reader, run);
        Assert.Equal(["charge|succeeded|1"], Steps(before));
        Assert.Empty(before.Waits);
        // The service has issued the charge ID, but the workflow has not yet
        // declared its one-shot wait. Persist the approval in that interval.
        var address = Assert.Single(FakeService.Effects(dir)).Split('|')[^1];
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "approval", "yes", "early-1", address, Ct)).Disposition);
        Assert.Null(Assert.Single((await Read(reader, run)).Inbox).ConsumedByWait);
        a.Kill();
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(run, "approval", "no", "early-1", address, Ct)).Disposition);
        _ = await PeerWorker(f, "peer-b", dir);
        var outcome = await client.WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);
        Assert.Equal(WorkflowOutcomeStatus.Completed, outcome.Status);
        Assert.StartsWith(address + ":yes+shipment-", outcome.Value, StringComparison.Ordinal);
        var saved = await Read(reader, run);
        var wait = Assert.Single(saved.Waits, w => w.Kind == "event");
        Assert.Equal("resolved", wait.State);
        Assert.Equal(wait.WaitId, Assert.Single(saved.Inbox).ConsumedByWait);
        Assert.Single(FakeService.Invocations(dir), s => s.StartsWith("charge|", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Case", "WF34")]
    public async Task A_kill_after_external_refund_before_its_checkpoint_retries_with_the_same_undo_key()
    {
        await using var f = await Start("wf_refund");
        var dir = Directory.CreateTempSubdirectory("runwick-wf34-").FullName;
        await using var reader = Reader(f, dir);
        var first = await PeerWorker(f, "peer-a", dir, DrillOptions.AfterRefund);
        var run = (await Client(reader).StartAsync(new RefundOrder("o-1"), ct: Ct)).RunId;
        var original = await Client(reader).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);
        Assert.Equal(WorkflowOutcomeStatus.Completed, original.Status);
        var charge = Assert.Single((await Read(reader, run)).Steps);
        var command = await Cmd(reader, run);
        var reply = await Control(reader).CompensateAsync(command, [charge.StepId], Ct);
        Assert.Equal(StoreStatus.Applied, reply.Status);
        await first.WaitForEventAsync("atBarrier", e => e.Body["point"]?.GetValue<string>() == DrillOptions.AfterRefund, Long);
        first.Kill();
        var refund = Assert.Single(FakeService.Effects(dir), line => line.StartsWith("refund|", StringComparison.Ordinal));
        Assert.DoesNotContain((await Read(reader, run)).Steps, s => s.Kind is "undo" or "undone");

        _ = await PeerWorker(f, "peer-b", dir);
        await WorkerHost.WaitUntil(() => Read(reader, run).GetAwaiter().GetResult().Head.CompensationState == "completed", Long, "recovered refund");
        var saved = await Read(reader, run);
        Assert.Equal("completed", saved.Head.State);
        Assert.Equal(original.Value, (await Client(reader).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
        Assert.Single(saved.Steps, s => s.Kind == "undone" && s.Name == charge.StepId);
        Assert.Single(saved.Steps, s => s.Kind == "undo" && s.Name == "refund" && s.State == "succeeded");
        Assert.True((await Control(reader).CompensateAsync(command, [charge.StepId], Ct)).Replayed);
        var calls = FakeService.Invocations(dir);
        var key = refund.Split('|')[1];
        Assert.NotEqual(Assert.Single(calls, line => line.StartsWith("charge|", StringComparison.Ordinal)).Split('|')[1], key);
        Assert.Equal(["refund|" + key, "refund|" + key], calls.Where(line => line.StartsWith("refund|", StringComparison.Ordinal)));
        Assert.Equal(refund, Assert.Single(FakeService.Effects(dir), line => line.StartsWith("refund|", StringComparison.Ordinal)));
    }

    // ------------------------------------------------------------------ WF11: reply lost after commit, then the same command

    static WorkerHost Host(DriverFixture f, SuiteScripts scripts, string identity = "worker") =>
        WorkerHost.Create(f.ClientConnectionString(identity), f.Application, f.Faults, 1,
            services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>().ConfigureJob<WorkflowActivation>()
                .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(5),
            overrides: WorkflowStoreFaults.Install);

    [Fact]
    [Trait("Case", "WF42")]
    public async Task Starting_a_run_before_the_comparison_sample_cannot_raise_coverage_above_one()
    {
        await using var f = await Start("wfcompare");
        await using var w = Host(f, new SuiteScripts());
        // A producer-only host keeps both starts ready while the reader
        // crosses the boundary between the old count and its duration sample.
        await Client(w).StartAsync(new SuiteWorkflow("one"), ct: Ct);
        var side = new WorkflowCompareSide(Version: 1);
        var gate = f.ArmFault(FaultPoint.BeforeCommit, FaultSpec.Barrier, FaultTarget.Op("wf.ListRuns"));
        var comparison = Session(w).CompareWorkflowsAsync(Admin, new WorkflowCompareQuery("test.suite", side, side), Ct);
        try
        {
            await gate.Barrier.WaitReachedAsync(Long);
            await Client(w).StartAsync(new SuiteWorkflow("two"), ct: Ct);
        }
        finally
        {
            gate.Barrier.Release();
        }

        var result = await comparison;
        Assert.Equal(1d, result.A.Coverage);
        Assert.Equal((2L, 2, 2L), (result.A.Runs, result.A.Sampled, result.A.States["ready"]));
        Assert.Equal(["a_insufficient_samples", "b_insufficient_samples"], result.Notes!);
    }

    [Fact]
    [Trait("Case", "WF26")]
    [Trait("Case", "DRILL-1")]
    public async Task A_lost_approval_reply_retried_beside_the_due_timer_releases_one_wake()
    {
        await using var f = await Start("wf_ack_timer");
        var scripts = new SuiteScripts();
        scripts.Scripts["approve"] = async (_, wf, _) =>
        {
            var answer = await wf.WaitForEventAsync<string>("approval", TimeSpan.FromSeconds(15));
            return await wf.StepAsync("ship", () =>
            {
                scripts.Hit("ship");
                return Task.FromResult(answer.Value ?? "timed out");
            });
        };
        await using var w = Host(f, scripts);
        await using var sender = Host(f, scripts, "sender");
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("approve"), ct: Ct)).RunId;
        await WaitState(w, run, "waiting");
        Assert.Equal(StoreStatus.Applied, (await Control(w).PauseAsync(await Cmd(w, run), Ct)).Status);
        // While paused, only the pre-existing timer can reach Claim. Hold
        // both calls just before store entry, not at an estimated wall time.
        var timer = f.ArmFault(FaultPoint.BeforeCommit, FaultSpec.Barrier, FaultTarget.Op(WorkflowStoreFaults.Claim));
        try
        {
            var lost = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Op(WorkflowStoreFaults.Signal));
            await Assert.ThrowsAnyAsync<Exception>(() => Client(sender).SignalAsync(run, "approval", "yes", "same", ct: Ct));
            Assert.Equal(1, lost.Fired);
            var held = await Read(w, run);
            Assert.True(held.Head.Paused);
            Assert.Equal("ready", held.Head.State);
            Assert.Equal("resolved", Assert.Single(held.Waits).State);
            await timer.Barrier.WaitReachedAsync(Long);
            var resend = f.ArmFault(FaultPoint.BeforeCommit, FaultSpec.Barrier, FaultTarget.Op(WorkflowStoreFaults.Signal));
            var retry = Client(sender).SignalAsync(run, "approval", "no", "same", ct: Ct);
            try
            {
                await resend.Barrier.WaitReachedAsync(Long);
            }
            finally
            {
                timer.Barrier.Release();
                resend.Barrier.Release();
            }

            Assert.Equal(SignalDisposition.Duplicate, (await retry).Disposition);
        }
        finally
        {
            timer.Barrier.Release();
        }

        await WorkerHost.WaitUntil(() => Activations(w, run).GetAwaiter().GetResult().Count(j => j.Job.State == "succeeded") == 2,
            Long, "initial activation and obsolete approval timer settled");
        Assert.Equal(1, scripts.Count("invoke:approve"));
        Assert.Equal(StoreStatus.Applied, (await Control(w).ResumeAsync(await Cmd(w, run), Ct)).Status);
        Assert.Equal("yes", (await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
        var done = await Read(w, run);
        Assert.Equal(Assert.Single(done.Waits).WaitId, Assert.Single(done.Inbox).ConsumedByWait);
        Assert.Equal((2, 1, 2), (scripts.Count("invoke:approve"), scripts.Count("ship"), done.Activations.Count));
        Assert.Equal(3, (await Activations(w, run)).Count);
    }

    public static TheoryData<string> Transitions =>
        [WorkflowStoreFaults.Start, WorkflowStoreFaults.SaveStep, WorkflowStoreFaults.Park, WorkflowStoreFaults.Finish, WorkflowStoreFaults.Signal];

    [Fact]
    [Trait("Case", "WF10")]
    [Trait("Case", "WF11")]
    public async Task A_lost_continuation_reply_leaves_one_successor_and_one_delivery_after_client_restart()
    {
        await using var f = await Start("wf_contlost");
        var scripts = new SuiteScripts();
        scripts.Scripts["first"] = async (_, wf, _) =>
        {
            await wf.ContinueAsNewAsync(new SuiteWorkflow("next"));
            return "unreachable";
        };
        scripts.Scripts["next"] = async (_, wf, _) =>
        {
            var item = await wf.ReadEventAsync<string>("item");
            var saved = await wf.StepAsync("process", () =>
            {
                scripts.Hit("process");
                return Task.FromResult(item.Value!);
            });
            return saved + ":" + (await wf.WaitForEventAsync<string>("end")).Value;
        };
        WorkflowRunId first, next;
        await using (var original = Host(f, scripts))
        {
            var client = Client(original);
            first = (await client.StartAsync(new SuiteWorkflow("first"), new WorkflowStartOptions { BusinessId = "chain" }, Ct)).RunId;
            Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(first, "item", "a", "m1", ct: Ct)).Disposition);
            var lost = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Op(WorkflowStoreFaults.Continue));
            await original.StartAsync();
            await WorkerHost.WaitUntil(() => lost.Fired > 0, Long, "lost continuation reply");
            Assert.Equal(1, lost.Fired);
            var head = (await Read(original, first)).Head;
            Assert.Equal("continued", head.State);
            next = new WorkflowRunId(head.SuccessorRunId!.Value);
            await WaitState(original, next, "waiting");
            await original.StopAsync();
        }

        await using var replacement = Host(f, scripts, "replacement");
        Assert.Equal(next.Value, await Store(replacement).FindByBusinessIdAsync("test.suite", "chain", Ct));
        foreach (var address in new[] { first, next })
        {
            Assert.Equal(SignalDisposition.Duplicate, (await Client(replacement).SignalAsync(address, "item", "b", "m1", ct: Ct)).Disposition);
        }
        Assert.Equal(SignalDisposition.Accepted, (await Client(replacement).SignalAsync(next, "end", "done", "m2", ct: Ct)).Disposition);
        await replacement.StartAsync();
        Assert.Equal("a:done", (await Client(replacement).WaitForResultAsync<string>(first, Ct).WaitAsync(Long, Ct)).Value);
        var tail = await Read(replacement, next);
        Assert.Equal(first.Value, tail.Head.PredecessorRunId);
        Assert.Null(tail.Head.SuccessorRunId);
        Assert.Equal(2, (await Session(replacement).ListWorkflowsAsync(Admin, new WorkflowListQuery(), Ct)).Items.Count);
        Assert.Equal(["m1", "m2"], tail.Inbox.OrderBy(m => m.Seq).Select(m => m.MessageId));
        Assert.All(tail.Inbox, m => Assert.NotNull(m.ConsumedByWait));
        Assert.Equal(1, scripts.Count("process"));
    }

    [Theory]
    [InlineData(WorkflowStoreFaults.Park)]
    [InlineData(WorkflowStoreFaults.Finish)]
    [Trait("Case", "WF09")]
    public async Task Child_dispatch_and_completion_survive_lost_replies_with_a_separate_job_queue(string transition)
    {
        await using var f = await Start("wf_kids");
        var scripts = new SuiteScripts();
        scripts.Scripts["parent"] = async (_, wf, _) =>
        {
            await wf.RunJobAsync("receipt", new WorkJob("receipt"));
            return await wf.RunWorkflowAsync("invoice", new SuiteWorkflow("invoice"));
        };
        scripts.Scripts["invoice"] = (_, _, _) => Task.FromResult("paid");
        await using var w = WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1,
            queue: "children", worker: b => b.Pool("activations", p => p.Queues("default").FixedConcurrency(1)),
            services: s => s.AddSingleton(scripts), configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>(),
            overrides: WorkflowStoreFaults.Install);
        // The first park dispatches the job. The invoice is the only workflow
        // that can finish before the parent receives its result.
        var lost = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Op(transition));
        var run = (await Client(w).StartAsync(new SuiteWorkflow("parent"), ct: Ct)).RunId;
        await w.StartAsync();
        Assert.Equal("paid", (await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
        Assert.Equal(1, lost.Fired);
        Assert.Equal(1, w.Script.InvocationsOf("receipt"));
        Assert.Equal(1, scripts.Count("invoke:invoice"));
        var waits = (await Read(w, run)).Waits;
        Assert.Equal(2, waits.Count);
        Assert.All(waits, x => Assert.Equal("resolved", x.State));
        var job = Assert.Single(waits, x => x.Kind == "job");
        var invoice = Assert.Single(waits, x => x.Kind == "workflow");
        var jobs = await Session(w).ListJobsAsync(Admin, new JobListQuery(JobName: "test.work"), Ct);
        var receipt = Assert.Single(jobs.Items);
        Assert.Equal(job.ChildId, receipt.JobId);
        Assert.Equal(("children", "succeeded"), (receipt.Queue, receipt.State));
        var runs = (await Session(w).ListWorkflowsAsync(Admin, new WorkflowListQuery(), Ct)).Items;
        Assert.Equal(2, runs.Count);
        Assert.Contains(runs, r => r.RunId == invoice.ChildId);
        Assert.Single(await Activations(w, new WorkflowRunId(invoice.ChildId!.Value)));
        var parent = await Activations(w, run);
        Assert.Equal(3, parent.Count);
        Assert.All(parent, a => Assert.Equal(("default", "succeeded"), (a.Job.Queue, a.Job.State)));
    }

    /// <summary>
    /// WF11: the store commits the transition and its answer is lost. A start or a signal is sent again unchanged (same business ID,
    /// same message ID) and returns the original receipt; a lost step save, park or finish ends the activation and the next one
    /// replays. Either way every effect happens once: one run and binding, one charge, one message, two activations, one result.
    /// </summary>
    [Theory]
    [MemberData(nameof(Transitions))]
    [Trait("Case", "WF11")]
    public async Task A_reply_lost_after_each_workflow_transition_committed_applies_nothing_twice(string transition)
    {
        await using var f = await Start("wf_lost");
        var scripts = new SuiteScripts();
        scripts.Scripts["order"] = async (_, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () =>
            {
                scripts.Hit("charge");
                return Task.FromResult("ch");
            });
            var approval = await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("ship", () =>
            {
                scripts.Hit("ship");
                return Task.CompletedTask;
            });
            return charge + ":" + approval.Value;
        };
        await using var w = Host(f, scripts);
        var lost = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Op(transition));
        var input = new SuiteWorkflow("order");
        var options = new WorkflowStartOptions { BusinessId = "lost-1" };
        WorkflowRunId run;
        if (transition == WorkflowStoreFaults.Start)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Client(w).StartAsync(input, options, Ct));
            var resend = await Client(w).StartAsync(input, options, Ct);
            Assert.False(resend.Created); // the lost start had made the run
            run = resend.RunId;
        }
        else
        {
            run = (await Client(w).StartAsync(input, options, Ct)).RunId;
        }

        await w.StartAsync();
        await WaitState(w, run, "waiting");
        if (transition == WorkflowStoreFaults.Signal)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => Client(w).SignalAsync(run, "approval", "yes", "m-1", ct: Ct));
            Assert.Equal(SignalDisposition.Duplicate, (await Client(w).SignalAsync(run, "approval", "yes", "m-1", ct: Ct)).Disposition);
        }
        else
        {
            Assert.Equal(SignalDisposition.Accepted, (await Client(w).SignalAsync(run, "approval", "yes", "m-1", ct: Ct)).Disposition);
        }

        var outcome = await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ch:yes"), (outcome.Status, outcome.Value));
        // A reader can see the committed finish before the worker gets back
        // from the store to the after-commit fault hook.
        await WorkerHost.WaitUntil(() => lost.Fired > 0, Long, $"lost reply for {transition}");
        Assert.Equal(1, lost.Fired);
        Assert.Equal((1, 1), (scripts.Count("charge"), scripts.Count("ship")));

        var read = await Read(w, run);
        Assert.Equal(["charge|succeeded|1", "ship|succeeded|1"], Steps(read));
        Assert.Equal(2, read.Attempts.Count);
        Assert.Single(read.Inbox);
        Assert.Single(read.Waits, x => x.Kind == "event" && x.State == "resolved");
        Assert.Equal(run.Value, await Store(w).FindByBusinessIdAsync("test.suite", "lost-1", Ct));
        var activations = await Activations(w, run);
        Assert.Equal(2, activations.Count); // the start and the approval's wake: a lost answer staged no second activation
        Assert.All(activations, j => Assert.Equal("succeeded", j.Job.State));
    }

    // Both SQL providers append the audit after the effect and history. Fail
    // there, inside the writer transaction. The database is private to this test.
    internal static async Task RollbackControlAsync(DriverFixture f, WorkflowCommand command, Func<Task> send)
    {
        var pg = f.Kind == StoreKind.Postgres;
        await WorkflowSql.TextAsync(f, pg ? """
            CREATE FUNCTION runwick.abort_control() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected workflow audit failure'; END $$;
            CREATE TRIGGER abort_control AFTER INSERT ON runwick.management_audit
            FOR EACH ROW WHEN (NEW.target_kind = 'workflow') EXECUTE FUNCTION runwick.abort_control()
            """ : """
            CREATE TRIGGER abort_control AFTER INSERT ON runwick_management_audit
            WHEN NEW.target_kind = 'workflow' BEGIN SELECT RAISE(ABORT, 'injected workflow audit failure'); END
            """);
        try
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(send);
            Assert.Contains("injected workflow audit failure", failure.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await WorkflowSql.TextAsync(f, pg
                ? "DROP TRIGGER abort_control ON runwick.management_audit; DROP FUNCTION runwick.abort_control()"
                : "DROP TRIGGER abort_control");
        }

        Assert.Equal(command.ExpectedRevision, await WorkflowSql.CountAsync(f, "SELECT revision FROM runwick.wf_runs WHERE run_id = @id", ("id", command.RunId)));
        foreach (var table in new[] { "wf_history", "management_audit", "storage_commands" })
        {
            Assert.Equal(0L, await WorkflowSql.CountAsync(f, $"SELECT count(*) FROM runwick.{table} WHERE command_id = @id", ("id", command.CommandId)));
        }
    }

    /// <summary>
    /// WF11: interrupt before entering the store, roll back the SQL write, then lose the committed answer. Replay from a new
    /// service provider with the original ID and revision. Redis write-prefix interruptions have a separate fixture.
    /// </summary>
    [Fact]
    [Trait("Case", "WF11")]
    public async Task Every_operator_control_whose_reply_was_lost_replays_its_receipt_and_applies_once()
    {
        await using var f = await Start("wf_lostctl");
        var scripts = new SuiteScripts();
        scripts.Scripts["ctl"] = async (_, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => Task.FromResult("ch"));
            var flaky = await wf.StepAsync("flaky", () =>
            {
                scripts.Hit("flaky");
                return Task.FromException<string>(new InvalidOperationException("down"));
            });
            var approval = await wf.WaitForEventAsync<string>("approval");
            return charge + ":" + flaky + ":" + approval.Value;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var run = (await Client(w).StartAsync(new SuiteWorkflow("ctl"), ct: Ct)).RunId;
        await WaitState(w, run, "needs_attention");
        var flakyId = (await Read(w, run)).Steps.Single(s => s.Name == "flaky").StepId;
        var tries = scripts.Count("flaky");

        async Task<WorkflowControlResult> LoseThenReplay(WorkflowCommand cmd,
            Func<IWorkflowControl, WorkflowCommand, Task<StoreReply<WorkflowControlResult>>> send, string effect)
        {
            var target = FaultTarget.Op(WorkflowStoreFaults.Control);
            await using (var sender = Host(f, scripts, "sender"))
            {
                var control = Control(sender);
                var interrupted = f.ArmFault(FaultPoint.BeforeCommit, FaultSpec.Throw(), target);
                await Assert.ThrowsAnyAsync<Exception>(() => send(control, cmd));
                Assert.Equal(1, interrupted.Fired);
                var unchanged = (await Store(w).ReadRunAsync(cmd.RunId, Ct))!;
                Assert.Equal(cmd.ExpectedRevision, unchanged.Head.Revision);
                Assert.DoesNotContain(unchanged.History, h => h.CommandId == cmd.CommandId);

                if (Kind != StoreKind.Redis)
                {
                    await RollbackControlAsync(f, cmd, () => send(control, cmd));
                }

                var lost = f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, target);
                await Assert.ThrowsAnyAsync<Exception>(() => send(control, cmd));
                Assert.Equal(1, lost.Fired);
            }

            await using var replacement = Host(f, scripts, "replacement");
            var replay = await send(Control(replacement), cmd);
            Assert.True(replay is { Status: StoreStatus.Applied, Replayed: true }, replay.ToString());
            Assert.Equal(effect, replay.Value!.Effect);
            Assert.Single((await Store(w).ReadRunAsync(cmd.RunId, Ct))!.History, h => h.CommandId == cmd.CommandId);
            return replay.Value;
        }

        var retried = await LoseThenReplay(await Cmd(w, run), (o, c) => o.RetryStepAsync(c, flakyId, Ct), "retrying");
        await WaitState(w, run, "needs_attention");
        Assert.Equal(2 * tries, scripts.Count("flaky")); // one fresh budget, not two
        Assert.True((await Store(w).GetAsync(run.Value, Ct))!.Revision > retried.Revision);

        await LoseThenReplay(await Cmd(w, run), (o, c) => o.SupplyResultAsync(c, flakyId, "\"supplied\"", Ct), "result_supplied");
        await WaitState(w, run, "waiting");
        await LoseThenReplay(await Cmd(w, run), (o, c) => o.PauseAsync(c, Ct), "paused");
        await LoseThenReplay(await Cmd(w, run), (o, c) => o.ResumeAsync(c, Ct), "resumed");
        await WaitState(w, run, "waiting");
        var fork = await LoseThenReplay(await Cmd(w, run), (o, c) => o.ForkAsync(c, flakyId, ct: Ct), "forked");
        Assert.NotNull(fork.NewRunId);
        await LoseThenReplay(await Cmd(w, run), (o, c) => o.CancelAsync(c, Ct), "cancelled");
        await WaitState(w, run, "cancelled");

        var history = (await Read(w, run)).History;
        Assert.Equal(6, history.Count);
        Assert.Equal(6, history.Select(h => h.CommandId).Distinct().Count());

        // One forked run, whatever the lost answer: the replay named the run the first call created.
        var forks = await Session(w).ListWorkflowsAsync(Admin, new WorkflowListQuery(Name: "test.suite", Limit: 100), Ct);
        Assert.Equal(2, forks.Items.Count);
        Assert.Contains(forks.Items, r => r.RunId == fork.NewRunId);

        scripts.Scripts["publish"] = async (_, wf, _) =>
        {
            await wf.SleepAsync("hold", TimeSpan.FromHours(1));
            return await wf.StepAsync("publish", () =>
            {
                scripts.Hit("publish");
                return Task.FromResult("published");
            });
        };
        var edit = await LoseThenReplay(await Cmd(w, run), (o, c) => o.EditAndRerunAsync(c, new SuiteWorkflow("publish"), "edited", Ct), "edited");
        var copy = new WorkflowRunId(edit.NewRunId!.Value);
        await WaitState(w, copy, "waiting");
        var sleep = Assert.Single((await Read(w, copy)).Waits);
        await LoseThenReplay(await Cmd(w, copy), (o, c) => o.WakeAsync(c, sleep.WaitId, Ct), "woken");
        await WaitState(w, copy, "completed");
        var publish = Assert.Single((await Read(w, copy)).Steps);
        await LoseThenReplay(await Cmd(w, copy), (o, c) => o.RerunAsync(c, publish.StepId, Ct), "rerun");
        await WaitState(w, copy, "completed");
        var final = await Read(w, copy);
        Assert.Equal(2, final.Head.Generation);
        Assert.Equal(2, final.History.Count);
        Assert.Equal(2, scripts.Count("publish"));
        Assert.Equal(7, (await Read(w, run)).History.Count);
        Assert.Equal(3, (await Session(w).ListWorkflowsAsync(Admin, new WorkflowListQuery(Name: "test.suite"), Ct)).Items.Count);
    }
}
