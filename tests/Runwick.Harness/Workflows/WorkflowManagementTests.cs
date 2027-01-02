using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Dispatching;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

// The control suite's workflow (WorkflowControlTests.cs), here because this file is compiled on every store.
[WorkflowName("test.control")]
public sealed record CtlWorkflow(string Script, int N = 0) : IWorkflow<string>;

/// <summary>A signal payload whose constructor runs a hook once (a payload type whose binding runs application code).</summary>
public sealed class ReentrantSignal
{
    public static Action? Hook { get; set; }

    public ReentrantSignal(string value)
    {
        Value = value;
        var hook = Hook;
        Hook = null;
        hook?.Invoke();
    }

    public string Value { get; }
}

/// <summary>Per-test bodies, undo operations, counters and seen idempotency keys shared by every host of one test.</summary>
public sealed class CtlScripts
{
    public ConcurrentDictionary<string, Func<CtlWorkflow, IWorkflowContext, CancellationToken, Task<string>>> Scripts { get; } = new(StringComparer.Ordinal);

    public Func<CompensationTarget, IWorkflowContext, Task> Undo { get; set; } = (_, _) => Task.CompletedTask;

    public ConcurrentDictionary<string, int> Counters { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> Keys { get; } = new();

    public int Hit(string name) => Counters.AddOrUpdate(name, 1, (_, n) => n + 1);

    public int Count(string name) => Counters.GetValueOrDefault(name);
}

[Compensates("charge")]
internal sealed class CtlHandler(CtlScripts scripts) : IWorkflowHandler<CtlWorkflow, string>, IWorkflowCompensation<CtlWorkflow>
{
    public Task<string> RunAsync(CtlWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("invoke:" + input.Script);
        return scripts.Scripts[input.Script](input, wf, cancellationToken);
    }

    public Task CompensateAsync(CtlWorkflow input, CompensationTarget target, IWorkflowContext wf, CancellationToken cancellationToken) =>
        scripts.Undo(target, wf);
}

/// <summary>
/// Workflows B5 on every store (24 §17): the management session's workflow reads, commands with audit, the activation-job refusal,
/// explicit workflow grants, audited reveals and detail retention (410).
/// </summary>
public abstract class WorkflowManagementTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    // Every job permission, no workflow permission: job grants never reach workflows.
    static readonly ManagementCaller JobsOnly = new(new ManagementActor("jobs@example.test", null, "test"),
        [.. ManagementPermissions.All.Where(p => p.StartsWith("Jobs.", StringComparison.Ordinal)).Select(p => new ManagementGrant(p))]);

    static readonly ManagementCaller ReadOnly = new(new ManagementActor("viewer@example.test", null, "test"),
        [new ManagementGrant(ManagementPermissions.WorkflowsRead)]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static IManagementSession Session(WorkerHost w) => w.Services.GetRequiredService<IManagementSession>();

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static async Task WaitState(WorkerHost w, Guid run, string state) =>
        await WorkerHost.WaitUntil(() => Session(w).GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().Run.State == state, Long, $"run {run} {state}");

    [Fact]
    public async Task Lease_renewal_reports_only_running_step_names_until_their_checkpoint()
    {
        await using var f = await Start("wf_running");
        var scripts = new SuiteScripts();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["activity"] = async (_, wf, ct) =>
        {
            await wf.StepAsync("fast", () => Task.CompletedTask);
            await Task.WhenAll(
                wf.StepAsync("charge", () => release.Task.WaitAsync(ct), key: "private-token"),
                wf.StepAsync("reserve", () => release.Task.WaitAsync(ct)));
            await wf.WaitForEventAsync<string>("approval");
            return "done";
        };
        await using var w = Host(f, scripts, options: o =>
        {
            o.RenewalInterval = TimeSpan.FromMilliseconds(500);
            o.RenewalJitter = TimeSpan.Zero;
        });
        await w.StartAsync();
        var id = (await Client(w).StartAsync(new SuiteWorkflow("activity"), ct: Ct)).RunId.Value;
        var session = Session(w);
        try
        {
            await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(ReadOnly, id, Ct).GetAwaiter().GetResult().RunningSteps.Count == 2,
                TimeSpan.FromSeconds(30), "active parallel steps at lease renewal");
            var live = await session.GetWorkflowAsync(ReadOnly, id, Ct);
            Assert.Equal(["charge", "reserve"], live.RunningSteps.Values.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(live.RunningSteps.Keys, key => key.Contains("private-token", StringComparison.Ordinal));
            await Assert.ThrowsAsync<ManagementDeniedException>(() => session.GetWorkflowAsync(JobsOnly, id, Ct));
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitState(w, id, "waiting");
        Assert.Empty((await session.GetWorkflowAsync(ReadOnly, id, Ct)).RunningSteps);
    }

    sealed class UnavailablePrice(SuiteScripts scripts) : IWorkflowStep<int, int>
    {
        public Task<StepResult<int>> RunAsync(int input, IStepContext context)
        {
            scripts.Hit("price");
            return Task.FromResult(StepResult<int>.Failed("price_missing", "Reconcile price."));
        }
    }

    [Fact]
    [Trait("Case", "WF04")]
    [Trait("Case", "WF34")]
    public async Task Supply_result_preserves_the_reusable_input_contract_and_replays_after_completion()
    {
        await using var f = await Start("wf_price");
        var scripts = new SuiteScripts();
        scripts.Scripts["price"] = async (_, wf, _) =>
        {
            var price = await wf.StepAsync("quote", new UnavailablePrice(scripts), 7, key: "book");
            return $"price {price}";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var run = (await Client(w).StartAsync(new SuiteWorkflow("price"), ct: Ct)).RunId;
        await WaitState(w, run.Value, "needs_attention");
        var detail = await session.GetWorkflowAsync(Admin, run.Value, Ct);
        var step = Assert.Single((await session.ListWorkflowStepsAsync(Admin, run.Value, cancellationToken: Ct)).Items);
        // A valid typed value bound to a different step intent must not
        // replace this row, even with the current revision and generation.
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var other = new WorkflowAction(WorkflowAction.SupplyResult)
        {
            StepId = step.StepId, ResultType = step.ResultType, Value = "19"u8.ToArray(),
            ExpectedStepDigest = WorkflowValues.StepDigest("step", "quote", "book", step.Occurrence, step.ResultType!),
            SuppliedDigest = Convert.ToHexStringLower(WorkflowValues.InputDigest("19"u8.ToArray())),
        };
        var refused = await store.ControlAsync(new WorkflowCommand(Guid.CreateVersion7(), run.Value, detail.Run.Revision,
            new ControlActor("ops", null, "test", "different intent"), detail.Run.Generation), other, Ct);
        Assert.Equal("workflow_result_type_mismatch", refused.Error?.Code);
        var command = Command(detail, "reconciled") with { StepId = step.StepId, Value = JsonValue.Create(19) };
        var wrong = await Assert.ThrowsAsync<ManagementValidationException>(() => session.ControlWorkflowAsync(Admin, run.Value,
            "supply-result", command with { Value = JsonValue.Create("wrong") }, Ct));
        Assert.Equal("workflow_result_type_mismatch", wrong.Code);
        var applied = await session.ControlWorkflowAsync(Admin, run.Value, "supply-result", command, Ct);
        Assert.True(applied.Succeeded && !applied.Replayed);
        Assert.Equal("price 19", (await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
        Assert.Equal(applied with { Replayed = true }, await session.ControlWorkflowAsync(Admin, run.Value, "supply-result", command, Ct));
        Assert.Equal(1, scripts.Count("price"));
    }

    static WorkflowControlRequest Command(WorkflowDetail d, string? reason = null) =>
        new(Guid.CreateVersion7(), d.Run.Revision, d.Run.Generation, reason);

    [Fact]
    public async Task Named_stop_reports_saved_targets_outside_the_visible_step_page()
    {
        await using var f = await Start("wf_late_stop");
        var scripts = new SuiteScripts();
        scripts.Scripts["order"] = async (_, wf, _) =>
        {
            await wf.StepAsync("quote", () => Task.CompletedTask);
            await wf.StepAsync("charge", () => Task.CompletedTask);
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var id = (await Client(w).StartAsync(new SuiteWorkflow("order"), ct: Ct)).RunId.Value;
        await WaitState(w, id, "waiting");
        var session = Session(w);
        var first = await session.ListWorkflowStepsAsync(ReadOnly, id, 1, null, Ct);
        Assert.Equal("quote", Assert.Single(first.Items).Name);
        var request = Command(await session.GetWorkflowAsync(Admin, id, Ct)) with { StopBefore = "charge" };
        Assert.True((await session.ControlWorkflowAsync(Admin, id, "pause", request, Ct)).Succeeded);
        var detail = await session.GetWorkflowAsync(ReadOnly, id, Ct);
        Assert.True(detail.StopTargetStarted);
        Assert.Equal("charge", detail.StopBefore);
    }

    [Theory]
    [InlineData("charge", "charge")]
    [InlineData("ship", null)]
    public async Task Named_stop_reports_only_a_recorded_final_target_without_reopening_the_run(string target, string? recorded)
    {
        await using var f = await Start("wf_last_stop");
        var scripts = new SuiteScripts();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["last"] = async (_, wf, ct) =>
        {
            await wf.StepAsync("charge", () =>
            {
                entered.TrySetResult();
                return release.Task.WaitAsync(ct);
            });
            return "done";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var id = (await Client(w).StartAsync(new SuiteWorkflow("last"), ct: Ct)).RunId.Value;
        try
        {
            await entered.Task.WaitAsync(Long, Ct);
            var request = Command(await session.GetWorkflowAsync(Admin, id, Ct)) with { StopBefore = target };
            Assert.True((await session.ControlWorkflowAsync(Admin, id, "pause", request, Ct)).Succeeded);
            var armed = await session.GetWorkflowAsync(ReadOnly, id, Ct);
            Assert.Equal(target, armed.StopBefore);
            Assert.Null(armed.StopTargetAtClose);
        }
        finally
        {
            release.TrySetResult();
        }

        await WaitState(w, id, "completed");
        var closed = await session.GetWorkflowAsync(Admin, id, Ct);
        Assert.Equal(recorded, closed.StopTargetAtClose);
        Assert.Null(closed.StopBefore);
        Assert.False(closed.StopTargetStarted);
        Assert.False(closed.Run.Paused);
        Assert.DoesNotContain("resume", closed.AllowedActions);
        Assert.Single((await session.ListWorkflowStepsAsync(ReadOnly, id, 1, null, Ct)).Items);
    }

    [Fact]
    public async Task Named_stop_requires_pause_permission_and_can_be_withdrawn_before_claim()
    {
        await using var f = await Start("wf_stop");
        await using var w = Host(f, new SuiteScripts());
        var id = (await Client(w).StartAsync(new SuiteWorkflow("never"), ct: Ct)).RunId.Value;
        var session = Session(w);
        var request = Command(await session.GetWorkflowAsync(Admin, id, Ct)) with { StopBefore = "charge" };
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.ControlWorkflowAsync(ReadOnly, id, "pause", request, Ct));
        var result = await session.ControlWorkflowAsync(Admin, id, "pause", request, Ct);
        Assert.True(result.Succeeded);
        var armed = await session.GetWorkflowAsync(Admin, id, Ct);
        Assert.Equal("charge", armed.StopBefore);
        Assert.False(armed.StopTargetStarted);
        Assert.False(armed.Run.Paused);
        Assert.Contains("resume", armed.AllowedActions);
        Assert.DoesNotContain("pause", armed.AllowedActions);
        Assert.True((await session.ControlWorkflowAsync(Admin, id, "resume", Command(armed), Ct)).Succeeded);
        Assert.Null((await session.GetWorkflowAsync(Admin, id, Ct)).StopBefore);
    }

    [Fact]
    [Trait("Case", "WF03")]
    public async Task Workflow_mutations_share_producer_admission_and_refusal_leaves_no_effect()
    {
        await using var f = await Start("wf_gate");
        await using var w = Host(f, new SuiteScripts(), more: r => r.Producer(o =>
        {
            o.MaxConcurrentCalls = 1;
            o.MaxWaitingOperations = 0;
        }));
        var client = Client(w);
        var session = Session(w);
        var run = (await client.StartAsync(new SuiteWorkflow("never"), ct: Ct)).RunId;
        var initial = await session.GetWorkflowAsync(Admin, run.Value, Ct);
        var pause = Command(initial);
        var start = new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite", JsonNode.Parse("""{"script":"admin"}"""));
        var signal = new WorkflowSignalRequest("go", "admin", JsonValue.Create("yes"));
        var options = new WorkflowStartOptions { BusinessId = "producer" };
        using (var held = w.Services.GetRequiredService<LocalAdmission>().TryEnterNow())
        {
            Assert.NotNull(held);
            await Assert.ThrowsAsync<LocalCapacityExceededException>(() => client.StartAsync(new SuiteWorkflow("other"), options, Ct));
            await Assert.ThrowsAsync<LocalCapacityExceededException>(() => client.SignalAsync(run, "go", "yes", "client", ct: Ct));
            await Assert.ThrowsAsync<LocalCapacityExceededException>(() => client.CancelAsync(run, Ct));
            await Assert.ThrowsAsync<ManagementUnavailableException>(() => session.StartWorkflowAsync(Admin, start, Ct));
            await Assert.ThrowsAsync<ManagementUnavailableException>(() => session.SignalWorkflowAsync(Admin, run.Value, signal, Ct));
            await Assert.ThrowsAsync<ManagementUnavailableException>(() => session.ControlWorkflowAsync(Admin, run.Value, "pause", pause, Ct));
            Assert.Equal(initial.Run.Revision, (await session.GetWorkflowAsync(Admin, run.Value, Ct)).Run.Revision);
        }

        Assert.True((await session.ControlWorkflowAsync(Admin, run.Value, "pause", pause, Ct)).Succeeded);
        Assert.True((await client.StartAsync(new SuiteWorkflow("other"), options, Ct)).Created);
        Assert.Equal("created", (await session.StartWorkflowAsync(Admin, start, Ct)).Disposition);
        Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(run, "go", "yes", "client", ct: Ct)).Disposition);
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, run.Value, signal, Ct)).Disposition);
    }

    [Fact]
    [Trait("Case", "WF-MGMT-01")]
    public async Task Session_reads_commands_and_reveals_a_run_with_audit_and_explicit_grants()
    {
        await using var f = await Start("wfmgmt");
        var scripts = new SuiteScripts();
        scripts.Scripts["order"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => Task.FromResult("ch-" + input.N));
            var approval = await wf.WaitForEventAsync<string>("approval");
            return charge + ":" + approval.Value;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);

        // Start through the session: the same command ID reuses the run.
        var startId = Guid.CreateVersion7();
        var start = new WorkflowStartRequest(startId, "test.suite", JsonNode.Parse("""{"script":"order","n":7}"""), BusinessId: "order-7");
        var started = await session.StartWorkflowAsync(Admin, start, Ct);
        Assert.Equal("created", started.Disposition);
        Assert.Equal(started.RunId, (await session.StartWorkflowAsync(Admin, start, Ct)).RunId);
        var run = started.RunId;
        await WaitState(w, run, "waiting");

        // Reads: types, list, stats, detail, steps, lookup; no business values in any of them.
        Assert.Contains(await session.ListWorkflowTypesAsync(Admin, Ct), t => t.Name == "test.suite" && t.Registered && t.ActiveRuns == 1);
        Assert.Equal([run], (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Name: "test.suite"), Ct)).Items.Select(i => i.RunId));
        Assert.Equal([run], (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(WaitKind: "event"), Ct)).Items.Select(i => i.RunId));
        Assert.Empty((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "completed"), Ct)).Items);
        Assert.Equal(1, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(Name: "test.suite"), Ct)).Total);
        var detail = await session.GetWorkflowAsync(Admin, run, Ct);
        Assert.Equal(("waiting", "order-7"), (detail.Run.State, detail.BusinessId));
        Assert.Contains("pause", detail.AllowedActions);
        Assert.Equal("event", Assert.Single(detail.OpenWaits).Kind);
        var step = Assert.Single((await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items);
        Assert.Equal(("charge", "succeeded", "System.String"), (step.Name, step.State, step.ResultType));
        Assert.Equal([run], (await session.LookupWorkflowsAsync(Admin, new WorkflowLookupRequest("test.suite", "order-7"), Ct)).Items.Select(i => i.RunId));
        Assert.NotNull(await session.AnalyzeWorkflowAsync(Admin, run, cancellationToken: Ct));

        // Grants: job permissions never reach a workflow; read alone cannot pause; a stale revision is a stable code.
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.GetWorkflowAsync(JobsOnly, run, Ct));
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.ControlWorkflowAsync(ReadOnly, run, "pause", Command(detail), Ct));
        var stale = await session.ControlWorkflowAsync(Admin, run, "pause", Command(detail) with { ExpectedRevision = detail.Run.Revision - 1 }, Ct);
        Assert.Equal((false, "stale_revision"), (stale.Succeeded, stale.Code));

        // Pause then resume: each command writes history and a management audit row with its own command ID.
        var pauseId = Guid.CreateVersion7();
        var paused = await session.ControlWorkflowAsync(Admin, run, "pause", Command(detail, "maintenance") with { CommandId = pauseId }, Ct);
        Assert.True(paused.Succeeded, paused.Code);
        Assert.True((await session.ControlWorkflowAsync(Admin, run, "pause", Command(detail, "maintenance") with { CommandId = pauseId }, Ct)).Replayed);
        detail = await session.GetWorkflowAsync(Admin, run, Ct);
        Assert.True(detail.Run.Paused);
        Assert.True((await session.ControlWorkflowAsync(Admin, run, "resume", Command(detail), Ct)).Succeeded);
        Assert.Equal(["WorkflowPause", "WorkflowResume"],
            (await session.ListWorkflowHistoryAsync(Admin, run, cancellationToken: Ct)).Items.Select(h => h.Operation));
        var audit = (await session.ListAuditAsync(Admin, new AuditQuery("workflow", run.ToString("D")), Ct)).Items;
        var pauseRow = Assert.Single(audit, a => a.Operation == "WorkflowPause");
        Assert.Equal((pauseId, "maintenance"), (pauseRow.CommandId, pauseRow.Reason));
        Assert.Contains(audit, a => a.Operation == "WorkflowResume");

        // The activation job refuses the generic job controls and points at the workflow controls.
        var activation = (await session.ListJobsAsync(Admin, new JobListQuery(JobName: WorkflowActivation.Name), Ct)).Items[0];
        var refused = await session.RetryJobAsync(Admin, activation.JobId,
            new JobControlRequest(Guid.CreateVersion7(), activation.Generation, activation.Revision), Ct);
        Assert.Equal("workflow_activation_job", refused.Code);
        var conflict = await Assert.ThrowsAsync<ManagementConflictException>(() => session.RevealPayloadAsync(Admin, activation.JobId, cancellationToken: Ct));
        Assert.Equal("workflow_activation_job", conflict.Code);

        // Signal, then reveal: the audit row exists before the value comes back; a payload grant does not reveal errors.
        var signal = await session.SignalWorkflowAsync(Admin, null, new WorkflowSignalRequest("approval", "m-1", JsonValue.Create("yes"), Name: "test.suite",
            BusinessId: "order-7"), Ct);
        Assert.Equal(run, signal.RunId);
        await WaitState(w, run, "completed");
        var revealed = await session.RevealWorkflowAsync(Admin, run, false, new WorkflowRevealRequest("result", Reason: "support"), Ct);
        Assert.Equal("ch-7:yes", revealed.Value!.GetValue<string>());
        Assert.Contains((await session.ListAuditAsync(Admin, new AuditQuery("workflow", run.ToString("D")), Ct)).Items,
            a => a.Operation == "RevealPayload" && a.Details["target"]?.GetValue<string>() == "result");
        var payloadOnly = new ManagementCaller(Admin.Actor, [new ManagementGrant(ManagementPermissions.WorkflowsRead), new ManagementGrant(ManagementPermissions.WorkflowsReadPayload)]);
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.RevealWorkflowAsync(payloadOnly, run, true, new WorkflowRevealRequest("error"), Ct));
    }

    [Fact]
    [Trait("Case", "WF-MGMT-02")]
    public async Task Supply_result_binds_to_the_steps_type_and_bulk_returns_what_was_applied()
    {
        await using var f = await Start("wfmgmt_supply");
        var scripts = new SuiteScripts();
        scripts.Scripts["quote"] = async (_, wf, _) =>
        {
            var quote = await wf.StepAsync<int>("quote", () => throw new InvalidOperationException("pricing down"));
            return "quote " + quote;
        };
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts, maxExecutions: 1);
        await w.StartAsync();
        var session = Session(w);
        var run = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"quote"}""")), Ct)).RunId;
        await WaitState(w, run, "needs_attention");
        var detail = await session.GetWorkflowAsync(Admin, run, Ct);
        var quote = Assert.Single((await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items).StepId;

        // The value binds to int (the step's recorded type, runwick.json v1) or the command is rejected; a reason is required.
        await Assert.ThrowsAsync<ManagementValidationException>(() => session.ControlWorkflowAsync(Admin, run, "supply-result",
            Command(detail) with { StepId = quote, Value = JsonValue.Create(42) }, Ct));
        var mismatch = await Assert.ThrowsAsync<ManagementValidationException>(() => session.ControlWorkflowAsync(Admin, run, "supply-result",
            Command(detail, "manual quote") with { StepId = quote, Value = JsonValue.Create("forty-two") }, Ct));
        Assert.Equal("workflow_result_type_mismatch", mismatch.Code);
        Assert.True((await session.ControlWorkflowAsync(Admin, run, "supply-result",
            Command(detail, "manual quote") with { StepId = quote, Value = JsonValue.Create(42) }, Ct)).Succeeded);
        await WaitState(w, run, "completed");

        // Bulk under a cancelled token: nothing is attempted, and the answer still lists every item.
        var waiting = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            waiting.Add((await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
                JsonNode.Parse("""{"script":"wait"}""")), Ct)).RunId);
        }

        foreach (var r in waiting)
        {
            await WaitState(w, r, "waiting");
        }

        var items = new List<WorkflowBulkTarget>();
        foreach (var r in waiting)
        {
            items.Add(new WorkflowBulkTarget(r, "pause", Guid.CreateVersion7(), (await session.GetWorkflowAsync(Admin, r, Ct)).Run.Revision));
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var none = await Registered(w).BulkAsync([.. items.Select(i => new WorkflowBulkItem(i.Action,
            new WorkflowCommand(i.CommandId, i.RunId, i.ExpectedRevision, new ControlActor("ops", null, "test", null))))], cancelled.Token);
        Assert.All(none, r => Assert.Equal("not_attempted", r.Error?.Code));
        var applied = await session.BulkWorkflowsAsync(Admin, items, "drain", Ct);
        Assert.All(applied, r => Assert.Equal("applied", r.Status));
    }

    [Fact]
    [Trait("Case", "WF-MGMT-04")]
    public async Task Dashboard_reads_carry_due_times_group_counts_signal_types_series_step_alignment_and_activation_links()
    {
        await using var f = await Start("wfmgmt_dash");
        var scripts = new SuiteScripts();
        scripts.Scripts["pair"] = async (_, wf, _) =>
        {
            var both = await wf.WaitForAllAsync("pair", [EventSpec.For<string>("left"), EventSpec.For<string>("right")]);
            var count = await wf.WaitForEventAsync<int>("count", TimeSpan.FromDays(1));
            return both.Value!.Get<string>("left") + count.Value;
        };
        scripts.Scripts["quick"] = async (input, wf, _) => await wf.StepAsync("work", () => Task.FromResult("done-" + input.N));
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var run = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"pair"}""")), Ct)).RunId;
        await WaitState(w, run, "waiting");

        // A group wait says how many members it has and how many have their message (24 §18.5).
        var group = Assert.Single((await session.GetWorkflowAsync(Admin, run, Ct)).OpenWaits, x => x.Kind == "all");
        Assert.Equal((2, 0), (group.Members, group.Received));
        await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("left", "m-left", JsonValue.Create("L")), Ct);
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().OpenWaits
            .Any(x => x is { Kind: "all", Received: 1 }), Long, "one member received");

        // The next wait declares int: a payload that does not bind is refused before it is stored, as supply-result is (24 §17.4).
        await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("right", "m-right", JsonValue.Create("R")), Ct);
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().OpenWaits.Any(x => x.EventName == "count"),
            Long, "count wait open");
        var mismatch = await Assert.ThrowsAsync<ManagementValidationException>(() =>
            session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("count", "m-bad", JsonValue.Create("seven")), Ct));
        Assert.Equal("workflow_signal_type_mismatch", mismatch.Code);

        // The waiting run carries its earliest due time; the overdue filter is the store's, by that time (24 §18.2).
        var summary = Assert.Single((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(State: "waiting"), Ct)).Items);
        Assert.True(summary.DueAt > DateTimeOffset.UtcNow.AddHours(23));
        Assert.Empty((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Overdue: true), Ct)).Items);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        Assert.Equal([run], (await store.ListRunsAsync(new WorkflowRunFilter(null, DueBefore: DateTimeOffset.UtcNow.AddDays(2)), null, 10, Ct)).Select(h => h.RunId));
        Assert.Equal(0, (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(), Ct)).Overdue);
        await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("count", "m-good", JsonValue.Create(7)), Ct);
        await WaitState(w, run, "completed");

        // Completed runs for the outcome series and the step alignment.
        for (var i = 0; i < 5; i++)
        {
            var quick = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
                JsonNode.Parse($$"""{"script":"quick","n":{{i}}}""")), Ct)).RunId;
            await WaitState(w, quick, "completed");
        }

        var now = DateTimeOffset.UtcNow;
        var series = (await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(From: now.AddHours(-1), To: now.AddMinutes(1),
            Bucket: TimeSpan.FromMinutes(10)), Ct)).Series!;
        Assert.Equal(6, series.Where(b => b.State == "completed").Sum(b => b.Runs));
        Assert.All(series, b => Assert.InRange(b.At, now.AddHours(-1), now.AddMinutes(1)));
        await Assert.ThrowsAsync<ManagementValidationException>(() => session.GetWorkflowStatsAsync(Admin,
            new WorkflowStatsQuery(From: now.AddDays(-30), To: now, Bucket: TimeSpan.FromMinutes(1)), Ct));
        var compare = await session.CompareWorkflowsAsync(Admin, new WorkflowCompareQuery("test.suite", new WorkflowCompareSide(), new WorkflowCompareSide()), Ct);
        var work = Assert.Single(compare.Steps!, s => s.Name == "work");
        Assert.Equal(("same", 5, 5), (work.Change, work.ARuns, work.BRuns));

        // An activation job links to its run for a caller who can read workflows, and the default job list leaves activations out in the store.
        var activation = (await session.ListJobsAsync(Admin, new JobListQuery(JobName: WorkflowActivation.Name), Ct)).Items[^1];
        Assert.NotNull((await session.GetJobAsync(Admin, activation.JobId, Ct)).WorkflowRunId);
        Assert.Null((await session.GetJobAsync(JobsOnly, activation.JobId, Ct)).WorkflowRunId);
        Assert.DoesNotContain((await session.ListJobsAsync(Admin, new JobListQuery(HideActivations: true), Ct)).Items, j => j.JobName == WorkflowActivation.Name);

        // Audit figures leave workflow rows out (commands and reveals alike) for a caller without Workflows.Read (24 §18.1).
        await session.RevealWorkflowAsync(Admin, run, false, new WorkflowRevealRequest("result", Reason: "check"), Ct);
        var auditor = new ManagementCaller(new ManagementActor("audit@example.test", null, "test"), [new ManagementGrant(ManagementPermissions.AuditRead)]);
        Assert.Contains((await session.GetAuditStatsAsync(Admin, cancellationToken: Ct)).Operations, o => o.Operation == "RevealPayload");
        var hidden = await session.GetAuditStatsAsync(auditor, cancellationToken: Ct);
        Assert.Equal(0, hidden.Total);
        Assert.Empty(hidden.Actors);
    }

    static WorkflowControl Registered(WorkerHost w) => (WorkflowControl)w.Services.GetRequiredService<IWorkflowControl>();

    /// <summary>A caller with the given grants, each on one queue or (null) on all.</summary>
    static ManagementCaller Scoped(string subject, params (string Permission, string? Queue)[] grants) =>
        new(new ManagementActor(subject + "@example.test", null, "test"),
            [.. grants.Select(g => new ManagementGrant(g.Permission, g.Queue is null ? null : new HashSet<string>(StringComparer.Ordinal) { g.Queue }))]);

    [Fact]
    [Trait("Case", "WF14")]
    public async Task Queue_scoped_grants_hold_for_audit_lookup_bulk_previews_and_new_runs_and_workflow_jobs_refuse_job_grants()
    {
        await using var f = await Start("wfmgmt_scope");
        var scripts = new SuiteScripts();
        scripts.Scripts["child"] = async (_, wf, _) =>
        {
            await wf.StepAsync("a", () => Task.FromResult("a"));
            await wf.RunJobAsync("receipt", new WorkJob("child-ok"));
            return "done";
        };
        scripts.Scripts["wait"] = async (_, wf, _) =>
        {
            await wf.StepAsync("s", () => Task.FromResult("s"));
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        scripts.Scripts["boom"] = (_, _, _) => throw new InvalidOperationException("secret-in-the-stack");
        await using var w = Host(f, scripts);
        await w.StartAsync();

        // A second host of the same application whose activation queue is another one: its new runs land there.
        await using var wb = WorkerHost.Create(f.ClientConnectionString("other"), f.Application, f.Faults, 1, queue: "wf-b",
            services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>().ConfigureJob<WorkflowActivation>().ToQueue("wf-b"));
        await wb.StartAsync();
        var session = Session(w);
        var sessionB = Session(wb);
        async Task<Guid> Run(IManagementSession s, string script, string? tenant = null) =>
            (await s.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite", JsonNode.Parse($$"""{"script":"{{script}}"}"""),
                Attributes: tenant is null ? null : new Dictionary<string, string> { ["tenant"] = tenant }), Ct)).RunId;

        var child = await Run(session, "child");
        var waitA = await Run(session, "wait", "t1");
        await WaitState(w, child, "completed");
        await WaitState(w, waitA, "waiting");
        var waitB = await Run(sessionB, "wait", "t1"); // newer than waitA, with the same attribute
        await WaitState(w, waitB, "waiting");
        var qa = (await session.GetWorkflowAsync(Admin, waitA, Ct)).Run.Queue;
        Assert.Equal("wf-b", (await session.GetWorkflowAsync(Admin, waitB, Ct)).Run.Queue);
        Assert.NotEqual("wf-b", qa);

        // Audit (sqlite finding 15): workflow rows count only for runs in the caller's Workflows.Read queues, filtered before the limit.
        foreach (var run in new[] { waitA, waitB })
        {
            var d = await session.GetWorkflowAsync(Admin, run, Ct);
            Assert.True((await session.ControlWorkflowAsync(Admin, run, "pause", Command(d, "reason-" + run.ToString("N")[..6]), Ct)).Succeeded);
        }

        var auditA = Scoped("audit-a", (ManagementPermissions.AuditRead, null), (ManagementPermissions.WorkflowsRead, qa));
        var rows = (await session.ListAuditAsync(auditA, new AuditQuery("workflow"), Ct)).Items;
        Assert.Contains(rows, a => a.TargetId == waitA.ToString("D"));
        Assert.DoesNotContain(rows, a => a.TargetId == waitB.ToString("D"));
        var first = await session.ListAuditAsync(auditA, new AuditQuery("workflow", Limit: 1), Ct);
        Assert.Equal(waitA.ToString("D"), Assert.Single(first.Items).TargetId); // waitB's newer row did not take the only slot
        Assert.Equal(2, (await session.GetAuditStatsAsync(Admin, cancellationToken: Ct)).Operations.Single(o => o.Operation == "WorkflowPause").Count);
        Assert.Equal(1, (await session.GetAuditStatsAsync(auditA, cancellationToken: Ct)).Operations.Single(o => o.Operation == "WorkflowPause").Count);

        // Attribute lookup: the queue predicate runs before the limit, so the newer hidden run does not crowd out the visible one.
        var readA = Scoped("read-a", (ManagementPermissions.WorkflowsRead, qa));
        Assert.Equal([waitA], (await session.LookupWorkflowsAsync(readA, new WorkflowLookupRequest(Attributes: new Dictionary<string, string> { ["tenant"] = "t1" },
            Limit: 1), Ct)).Items.Select(i => i.RunId));

        // Bulk on another queue does not reach this one, in the preview or in the command.
        var bulkB = Scoped("bulk-b", (ManagementPermissions.WorkflowsRead, qa), (ManagementPermissions.WorkflowsResume, qa), (ManagementPermissions.WorkflowsBulk, "wf-b"));
        var revA = (await session.GetWorkflowAsync(Admin, waitA, Ct)).Run.Revision;
        WorkflowBulkTarget[] resume = [new(waitA, "resume", Guid.CreateVersion7(), revA)];
        Assert.Equal("forbidden", Assert.Single((await session.PreviewWorkflowAsync(bulkB, new WorkflowPreviewRequest("bulk", Items: resume), Ct)).Items!).Status);
        Assert.Equal("forbidden", Assert.Single(await session.BulkWorkflowsAsync(bulkB, resume, null, Ct)).Status);
        Assert.True((await session.GetWorkflowAsync(Admin, waitA, Ct)).Run.Paused);

        // Edit and rerun makes its run on the acting host's activation queue: Start must cover that queue, not the source's.
        var startA = Scoped("start-a", (ManagementPermissions.WorkflowsRead, qa), (ManagementPermissions.WorkflowsEditAndRerun, qa), (ManagementPermissions.WorkflowsStart, qa));
        var childRun = await sessionB.GetWorkflowAsync(startA, child, Ct);
        Assert.DoesNotContain("edit-and-rerun", childRun.AllowedActions);
        await Assert.ThrowsAsync<ManagementDeniedException>(() => sessionB.PreviewWorkflowAsync(startA, new WorkflowPreviewRequest("edit-and-rerun", child), Ct));
        await Assert.ThrowsAsync<ManagementDeniedException>(() => sessionB.ControlWorkflowAsync(startA, child, "edit-and-rerun",
            Command(childRun) with { Acknowledge = true, Input = JsonNode.Parse("""{"script":"child"}""") }, Ct));
        Assert.Contains("edit-and-rerun", (await session.GetWorkflowAsync(startA, child, Ct)).AllowedActions);

        // A rerun preview names only the children the caller may see: the child job needs Jobs.Read on its queue.
        var stepA = (await session.ListWorkflowStepsAsync(Admin, child, cancellationToken: Ct)).Items.Single(x => x.Name == "a").StepId;
        Assert.Single((await session.PreviewWorkflowRerunAsync(Admin, child, stepA, Ct)).ImpactedChildren);
        var rerunA = Scoped("rerun-a", (ManagementPermissions.WorkflowsRead, qa), (ManagementPermissions.WorkflowsRerun, qa));
        Assert.Empty((await session.PreviewWorkflowRerunAsync(rerunA, child, stepA, Ct)).ImpactedChildren);

        // A fork leaves its source alone: the in-place blockers of a cancelled run do not block it (24 §13.5).
        var dA = await session.GetWorkflowAsync(Admin, waitA, Ct);
        Assert.True((await session.ControlWorkflowAsync(Admin, waitA, "cancel", Command(dA), Ct)).Succeeded);
        await WaitState(w, waitA, "cancelled");
        var stepS = (await session.ListWorkflowStepsAsync(Admin, waitA, cancellationToken: Ct)).Items.Single(x => x.Name == "s").StepId;
        Assert.Contains("run_abandoned", (await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("rerun", waitA, stepS), Ct)).Blockers);
        Assert.Empty((await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("fork", waitA, stepS), Ct)).Blockers);

        // Engine finding 1: job grants cannot dispatch a start intent (it would start a run without Workflows.Start).
        var dispatch = await Assert.ThrowsAsync<ManagementConflictException>(() => session.DispatchAsync(JobsOnly, new ManagementDispatchRequest(Guid.CreateVersion7(),
            WorkflowStartIntent.Name, JsonNode.Parse("""{"workflow":"test.suite","input":{"script":"wait"}}""")), Ct));
        Assert.Equal("workflow_activation_job", dispatch.Code);

        // An activation attempt's error is the orchestration exception: a job error reveal of it is refused.
        var boom = await Run(session, "boom");
        await WaitState(w, boom, "failed");
        var attempt = (await Task.WhenAll((await session.ListJobsAsync(Admin, new JobListQuery(JobName: WorkflowActivation.Name), Ct)).Items
                .Select(j => session.GetJobAsync(Admin, j.JobId, Ct))))
            .Where(j => j.WorkflowRunId == boom).SelectMany(j => j.Attempts).First(a => a.ErrorCode is not null);
        var reveal = await Assert.ThrowsAsync<ManagementConflictException>(() => session.RevealErrorAsync(Admin, attempt.AttemptId, "support", Ct));
        Assert.Equal("workflow_activation_job", reveal.Code);
    }

    /// <summary>A host of the compensatable control workflow (test.control), on <paramref name="queue"/>.</summary>
    static WorkerHost CtlHost(DriverFixture f, CtlScripts scripts, string identity = "ctl", string queue = "default") =>
        WorkerHost.Create(f.ClientConnectionString(identity), f.Application, f.Faults, 1, queue: queue, services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<CtlWorkflow, CtlHandler>().ConfigureJob<WorkflowActivation>().ToQueue(queue)
                .WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(3));

    static async Task<string> StepOf(IManagementSession s, Guid run, string name) =>
        (await s.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items.Single(x => x.Name == name).StepId;

    [Fact]
    [Trait("Case", "WF14")]
    [Trait("Case", "WF32")]
    public async Task A_fork_lands_on_the_acting_hosts_queue_that_start_was_checked_on_and_binds_the_start_fingerprint()
    {
        await using var f = await Start("wfmgmt_forkq");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) =>
        {
            await wf.StepAsync("s", () => Task.FromResult("s"));
            await wf.StepAsync("t", () => Task.FromResult("t"));
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        await using var wb = WorkerHost.Create(f.ClientConnectionString("other"), f.Application, f.Faults, 1, queue: "wf-b",
            services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>().ConfigureJob<WorkflowActivation>().ToQueue("wf-b"));
        await wb.StartAsync();
        var (session, sessionB) = (Session(w), Session(wb));
        var input = JsonNode.Parse("""{"script":"wait"}""");
        var source = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite", input), Ct)).RunId;
        await WaitState(w, source, "waiting");
        var qa = (await session.GetWorkflowAsync(Admin, source, Ct)).Run.Queue;
        Assert.NotEqual("wf-b", qa);
        var t = await StepOf(session, source, "t");

        // Read and Fork on the source's queue, Start only on wf-b.
        var forker = Scoped("fork-ab", (ManagementPermissions.WorkflowsRead, qa), (ManagementPermissions.WorkflowsFork, qa),
            (ManagementPermissions.WorkflowsStart, "wf-b"), (ManagementPermissions.WorkflowsRead, "wf-b"));
        var d = await session.GetWorkflowAsync(Admin, source, Ct);

        // On the source queue's host the new run would land on that queue, where the caller may not start: refused, nothing made.
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.ControlWorkflowAsync(forker, source, "fork",
            Command(d) with { Acknowledge = true, StepId = t, BusinessId = "fork-1" }, Ct));

        // On wf-b's host it is allowed, and the run and its activation are stored on wf-b, never the source's queue (24 §17.1).
        var forked = await sessionB.ControlWorkflowAsync(forker, source, "fork", Command(d) with { Acknowledge = true, StepId = t, BusinessId = "fork-1" }, Ct);
        Assert.True(forked.Succeeded, forked.Code);
        var copy = forked.NewRunId!.Value;
        Assert.Equal("wf-b", (await session.GetWorkflowAsync(Admin, copy, Ct)).Run.Queue);
        await WaitState(w, copy, "waiting");
        var jobs = await Task.WhenAll((await session.ListJobsAsync(Admin, new JobListQuery(JobName: WorkflowActivation.Name), Ct)).Items
            .Select(j => session.GetJobAsync(Admin, j.JobId, Ct)));
        Assert.Contains(jobs, j => j.WorkflowRunId == copy);
        Assert.All(jobs.Where(j => j.WorkflowRunId == copy), j => Assert.Equal("wf-b", j.Job.Queue));

        // The binding carries the start fingerprint (input, version, queue, timeout): an identical start under the fork's business ID
        // on wf-b gets the fork back instead of workflow_start_conflict (24 §3).
        var again = await sessionB.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite", input, BusinessId: "fork-1"), Ct);
        Assert.Equal((copy, "reused"), (again.RunId, again.Disposition));
    }

    [Fact]
    [Trait("Case", "WF28")]
    public async Task A_cut_cannot_inherit_a_request_and_discard_its_correlated_reply()
    {
        await using var f = await Start("wf_cutreply");
        var scripts = new SuiteScripts();
        scripts.Scripts["request"] = async (_, wf, _) =>
        {
            var address = await wf.StepAsync("send", () => Task.FromResult($"request-{scripts.Hit("sent")}"));
            await wf.StepAsync("record", () => Task.FromResult(scripts.Hit("recorded")));
            var answer = await wf.WaitForEventAsync<string>("reply", correlationId: address);
            return await wf.StepAsync("publish", () => Task.FromResult(answer.Value!));
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var run = (await Client(w).StartAsync(new SuiteWorkflow("request"), ct: Ct)).RunId;
        await WaitState(w, run.Value, "waiting");
        var send = await StepOf(session, run.Value, "send");
        var record = await StepOf(session, run.Value, "record");
        var initial = await session.GetWorkflowAsync(Admin, run.Value, Ct);
        foreach (var action in new[] { "rerun", "fork" })
        {
            var preview = await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest(action, run.Value, record), Ct);
            Assert.Contains("correlated_request_before_cut", preview.Blockers);
            var command = Command(initial, "check cut") with { Acknowledge = true, StepId = record };
            var result = await session.ControlWorkflowAsync(Admin, run.Value, action, command, Ct);
            Assert.Equal((false, $"workflow_{action}_blocked"), (result.Succeeded, result.Code));
            Assert.Empty((await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest(action, run.Value, send), Ct)).Blockers);
        }
        Assert.Equal(initial.Run.Revision, (await session.GetWorkflowAsync(Admin, run.Value, Ct)).Run.Revision);
        Assert.Single((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(), Ct)).Items);
        await Client(w).SignalAsync(run, "reply", "original", "m1", "request-1", Ct);
        Assert.Equal("original", (await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
        // An in-place cut after the reply keeps it. A fork would drop it even here.
        var publish = await StepOf(session, run.Value, "publish");
        var safe = await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("rerun", run.Value, publish), Ct);
        Assert.Empty(safe.Blockers);
        Assert.Empty(safe.Cut!.FreshInput);
        var fork = await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("fork", run.Value, publish), Ct);
        Assert.Contains("correlated_request_before_cut", fork.Blockers);
        Assert.Equal(["reply"], fork.Cut!.FreshInput);
        var rerun = Command(await session.GetWorkflowAsync(Admin, run.Value, Ct), "publish again") with { Acknowledge = true, StepId = publish };
        Assert.True((await session.ControlWorkflowAsync(Admin, run.Value, "rerun", rerun, Ct)).Succeeded);
        Assert.Equal("original", (await Client(w).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
        Assert.Equal((1, 1), (scripts.Count("sent"), scripts.Count("recorded")));
    }

    [Fact]
    [Trait("Case", "WF32")]
    public async Task A_fork_cut_after_a_pending_compensatable_effect_is_blocked_in_the_preview_and_the_command()
    {
        await using var f = await Start("wfmgmt_forkpend");
        var scripts = new CtlScripts();
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["par"] = async (_, wf, _) =>
        {
            // The charge is saved pending before its body runs (24 §2.5); the other step finishes while it is still out.
            var charge = wf.StepAsync("charge", () => release.Task);
            var other = wf.StepAsync("other", () => Task.FromResult("o"));
            await Task.WhenAll(charge, other);
            return await charge;
        };
        await using var w = CtlHost(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var run = (await Client(w).StartAsync(new CtlWorkflow("par"))).RunId.Value;
        await WorkerHost.WaitUntil(() => session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct).GetAwaiter().GetResult().Items
            .Select(x => x.Name + "|" + x.State).Order().SequenceEqual(["charge|pending", "other|succeeded"]), Long, "charge pending, other done");
        var other = await StepOf(session, run, "other");

        // A fork at the later step would run the charge again under its own run ID: blocked until the charge settles.
        Assert.Contains("pending_step_before_cut", (await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("fork", run, other), Ct)).Blockers);
        var d = await session.GetWorkflowAsync(Admin, run, Ct);
        var fork = await session.ControlWorkflowAsync(Admin, run, "fork", Command(d) with { Acknowledge = true, StepId = other, BusinessId = "fork-p" }, Ct);
        Assert.Equal((false, "workflow_fork_blocked"), (fork.Succeeded, fork.Code));
        Assert.Empty((await session.LookupWorkflowsAsync(Admin, new WorkflowLookupRequest("test.control", "fork-p"), Ct)).Items);

        release.SetResult("c");
        await WaitState(w, run, "completed");
        Assert.Equal(1, scripts.Count("invoke:par"));
    }

    [Fact]
    [Trait("Case", "WF34")]
    public async Task A_compensation_keeps_its_waits_across_a_former_deadline_and_a_cancel_and_ends_before_the_cleanup()
    {
        await using var f = await Start("wfmgmt_compwait");
        var scripts = new CtlScripts();
        scripts.Scripts["paid"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult("ch"));
            return "done";
        };
        scripts.Scripts["stuck"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult("ch"));
            await wf.StepAsync("ship", () => Task.FromException<string>(new PermanentJobFailureException("no_stock", "out of stock")));
            return "never";
        };
        // The undo parks on a timer before its refund step.
        scripts.Undo = async (target, wf) =>
        {
            await wf.SleepAsync("pause", TimeSpan.FromSeconds(2));
            await wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("refund:" + target.StepId)));
        };
        await using var w = CtlHost(f, scripts);
        await w.StartAsync();
        var session = Session(w);

        // 1. A run completed before its deadline: compensating it after the deadline passed is no timeout (24 §8, §13.5).
        var paid = (await Client(w).StartAsync(new CtlWorkflow("paid"), new WorkflowStartOptions { Timeout = TimeSpan.FromHours(1) })).RunId.Value;
        await WaitState(w, paid, "completed");
        // Move only the closed run's deadline past completion. No active
        // deadline index member remains, and startup need not beat a 1.5 s timer.
        var completed = (await session.GetWorkflowAsync(Admin, paid, Ct)).Run.CompletedAt!.Value;
        var deadline = completed.AddMilliseconds(1);
        if (Kind == StoreKind.Redis)
        {
            var db = (await RedisServer.AdminAsync()).GetDatabase();
            var key = RedisServer.Key(f.Application, $"wf:{paid:N}");
            var doc = JsonNode.Parse((string)(await db.HashGetAsync(key, "doc"))!)!.AsObject();
            doc["DeadlineAt"] = deadline;
            await db.HashSetAsync(key, "doc", doc.ToJsonString());
        }
        else if (Kind == StoreKind.Sqlite)
        {
            await f.ExecAsync("UPDATE runwick_wf_runs SET deadline_at = @d WHERE run_id = @r", ("d", deadline.ToUnixTimeMilliseconds()), ("r", paid));
        }
        else
        {
            await f.ExecAsync("UPDATE runwick.wf_runs SET deadline_at = @d WHERE run_id = @r", ("d", deadline), ("r", paid));
        }

        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, paid, Ct).GetAwaiter().GetResult().ObservedAt > deadline,
            Long, "former deadline passed");
        var charge = await StepOf(session, paid, "charge");
        var d = await session.GetWorkflowAsync(Admin, paid, Ct);
        Assert.True(d.DeadlineAt > completed && d.DeadlineAt < d.ObservedAt);
        Assert.True((await session.ControlWorkflowAsync(Admin, paid, "compensate", Command(d, "undo the charge") with { Acknowledge = true, Steps = [charge] }, Ct)).Succeeded);
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, paid, Ct).GetAwaiter().GetResult().Run.CompensationState == "completed", Long,
            "compensation completed");
        var after = (await session.GetWorkflowAsync(Admin, paid, Ct)).Run;
        Assert.Equal(("completed", (string?)null), (after.State, after.AbandonReason));
        Assert.Equal(1, scripts.Count("refund:" + charge));
        // The undo marker sorts before ordinal zero. The cursor must resume
        // after that marker, not include it again or skip the original effect.
        var marker = await session.ListWorkflowStepsAsync(Admin, paid, limit: 1, cancellationToken: Ct);
        Assert.Equal("undone", Assert.Single(marker.Items).Kind);
        Assert.NotNull(marker.Next);
        var rest = await session.ListWorkflowStepsAsync(Admin, paid, cursor: marker.Next, cancellationToken: Ct);
        Assert.DoesNotContain(rest.Items, s => s.Kind == "undone");
        Assert.Contains(rest.Items, s => s.StepId == charge);
        Assert.DoesNotContain("active_cleanup", (await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("rerun", paid, charge), Ct)).Blockers);

        // 2. A needs-attention run cancelled while its compensation is parked: the compensation's waits still answer, it finishes,
        //    then the cancellation's cleanup ends the run.
        var stuck = (await Client(w).StartAsync(new CtlWorkflow("stuck"))).RunId.Value;
        await WaitState(w, stuck, "needs_attention");
        var stuckCharge = await StepOf(session, stuck, "charge");
        var before = scripts.Count("refund:" + stuckCharge); // step IDs are per name and position, so part 1's refund may share the key
        d = await session.GetWorkflowAsync(Admin, stuck, Ct);
        Assert.True((await session.ControlWorkflowAsync(Admin, stuck, "compensate", Command(d, "undo the charge") with { Acknowledge = true, Steps = [stuckCharge] }, Ct)).Succeeded);
        await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, stuck, Ct).GetAwaiter().GetResult().OpenWaits.Count == 1, Long, "undo parked");
        d = await session.GetWorkflowAsync(Admin, stuck, Ct);
        Assert.True((await session.ControlWorkflowAsync(Admin, stuck, "cancel", Command(d), Ct)).Succeeded);
        await WaitState(w, stuck, "cancelled");
        var end = (await session.GetWorkflowAsync(Admin, stuck, Ct)).Run;
        Assert.Equal("completed", end.CompensationState);
        Assert.Equal(before + 1, scripts.Count("refund:" + stuckCharge));
    }

    [Fact]
    [Trait("Case", "WF14")]
    public async Task New_run_ids_on_hidden_queues_stay_unconfirmed_and_a_signal_is_bound_to_the_wait_it_names()
    {
        await using var f = await Start("wfmgmt_lineage");
        var scripts = new SuiteScripts();
        scripts.Scripts["done"] = async (_, wf, _) => await wf.StepAsync("a", () => Task.FromResult("a"));
        scripts.Scripts["corr"] = async (_, wf, _) =>
        {
            var go = await wf.WaitForEventAsync<string>("go", correlationId: "c-1");
            return await wf.StepAsync("b", () => Task.FromResult(go.Value!));
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        await using var wb = WorkerHost.Create(f.ClientConnectionString("other"), f.Application, f.Faults, 1, queue: "wf-b",
            services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>().ConfigureJob<WorkflowActivation>().ToQueue("wf-b"));
        await wb.StartAsync();
        var (session, sessionB) = (Session(w), Session(wb));
        async Task<Guid> Run(string script) => (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse($$"""{"script":"{{script}}"}""")), Ct)).RunId;

        // Edit and rerun through the wf-b host: the new run lands on wf-b. A reader of the source's queue only sees the source's history
        // and audit rows, without the new run's ID; a reader of both queues sees it.
        var source = await Run("done");
        await WaitState(w, source, "completed");
        var qa = (await session.GetWorkflowAsync(Admin, source, Ct)).Run.Queue;
        var edited = await sessionB.ControlWorkflowAsync(Admin, source, "edit-and-rerun",
            Command(await session.GetWorkflowAsync(Admin, source, Ct)) with { Acknowledge = true, Input = JsonNode.Parse("""{"script":"done"}""") }, Ct);
        Assert.True(edited.Succeeded);
        Assert.Equal("wf-b", (await session.GetWorkflowAsync(Admin, edited.NewRunId!.Value, Ct)).Run.Queue);
        var readA = Scoped("read-a", (ManagementPermissions.WorkflowsRead, qa), (ManagementPermissions.AuditRead, null));
        Assert.Null(Assert.Single((await session.ListWorkflowHistoryAsync(readA, source, cancellationToken: Ct)).Items).NewRunId);
        Assert.Equal(edited.NewRunId, Assert.Single((await session.ListWorkflowHistoryAsync(Admin, source, cancellationToken: Ct)).Items).NewRunId);
        var rowA = Assert.Single((await session.ListAuditAsync(readA, new AuditQuery("workflow", source.ToString("D")), Ct)).Items);
        Assert.False(rowA.Details.ContainsKey("newRunId"));
        Assert.Equal(edited.NewRunId.Value.ToString("D"),
            (string?)Assert.Single((await session.ListAuditAsync(Admin, new AuditQuery("workflow", source.ToString("D")), Ct)).Items).Details["newRunId"]);

        // Build a publishable baseline using only the other queue. A scoped
        // reader must not learn even the number of hidden peers. Check both
        // directions: the destination reader has four peers, not five.
        await WaitState(wb, edited.NewRunId.Value, "completed");
        for (var i = 0; i < 4; i++)
        {
            var peer = await sessionB.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
                JsonNode.Parse("""{"script":"done"}""")), Ct);
            await WaitState(wb, peer.RunId, "completed");
        }

        var readB = Scoped("read-b", (ManagementPermissions.WorkflowsRead, "wf-b"));
        var lineage = (await session.GetWorkflowAsync(readB, edited.NewRunId.Value, Ct)).Lineage;
        Assert.Null(lineage.SourceRunId);
        Assert.Null(lineage.SourceStepId);
        Assert.Equal(source, (await session.GetWorkflowAsync(Admin, edited.NewRunId.Value, Ct)).Lineage.SourceRunId);
        var all = await session.AnalyzeWorkflowAsync(Admin, source, true, Ct);
        Assert.Equal(5, all.BaselineRuns);
        Assert.NotNull(all.BaselineP50Ms);
        var onlyA = await session.AnalyzeWorkflowAsync(readA, source, true, Ct);
        Assert.Equal(0, onlyA.BaselineRuns);
        Assert.Null(onlyA.BaselineP50Ms);
        var onlyB = await session.AnalyzeWorkflowAsync(readB, edited.NewRunId.Value, true, Ct);
        Assert.Equal(4, onlyB.BaselineRuns);
        Assert.Null(onlyB.BaselineP50Ms);

        // A host that runs no workflows has no queue for a fork's or an edit's new run: refused before anything is written.
        await using var bare = WorkerHost.Create(f.ClientConnectionString("bare"), f.Application, f.Faults, 1, queue: "plain");
        await bare.StartAsync();
        var step = (await session.ListWorkflowStepsAsync(Admin, source, cancellationToken: Ct)).Items.Single().StepId;
        Assert.DoesNotContain("fork", (await Session(bare).GetWorkflowAsync(Admin, source, Ct)).AllowedActions);
        var noQueue = await Assert.ThrowsAsync<ManagementValidationException>(() => Session(bare).PreviewWorkflowAsync(Admin,
            new WorkflowPreviewRequest("fork", source, step), Ct));
        Assert.Equal("workflow_not_registered", noQueue.Code);

        // A signal naming the wait it was meant for: another correlation (a different address) or a closed wait is refused, not buffered.
        var corr = await Run("corr");
        await WaitState(w, corr, "waiting");
        var wait = Assert.Single((await session.GetWorkflowAsync(Admin, corr, Ct)).OpenWaits).WaitId;
        var other = await Assert.ThrowsAsync<ManagementConflictException>(() => session.SignalWorkflowAsync(Admin, corr,
            new WorkflowSignalRequest("go", "m-0", JsonNode.Parse("\"x\""), "c-2", WaitId: wait), Ct));
        Assert.Equal("stale_wait", other.Code);
        var signal = new WorkflowSignalRequest("go", "m-1", JsonNode.Parse("\"yes\""), "c-1", WaitId: wait);
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, corr, signal, Ct)).Disposition);
        await WaitState(w, corr, "completed");
        // A resend of the stored message (a lost response) is a duplicate, the applied answer, even though the run has closed since: never
        // stale_wait or run_closed (final-mgmt D).
        Assert.Equal("duplicate", (await session.SignalWorkflowAsync(Admin, corr, signal, Ct)).Disposition);
        // A new message to the closed run stores nothing: the store answers run_closed before it looks at the wait.
        Assert.Equal("run_closed", (await session.SignalWorkflowAsync(Admin, corr, signal with { MessageId = "m-2" }, Ct)).Disposition);

        // A fork copies no wait, so its preview names the event received before the cut; an in-place rerun keeps it.
        var stepB = (await session.ListWorkflowStepsAsync(Admin, corr, cancellationToken: Ct)).Items.Single(x => x.Name == "b").StepId;
        Assert.Equal(["go"], (await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("fork", corr, stepB), Ct)).Cut!.FreshInput);
        Assert.Empty((await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("rerun", corr, stepB), Ct)).Cut!.FreshInput);
    }

    [Fact]
    [Trait("Case", "WF-MGMT-SIGNAL")]
    public async Task A_signal_is_checked_against_its_own_member_contract_and_bound_to_its_wait_in_the_store()
    {
        await using var f = await Start("wfmgmt_sig");
        var scripts = new SuiteScripts();
        // One group, two members with the same event name: A takes a string, B a number (24 §7.3: distinct addresses, own types).
        scripts.Scripts["group"] = async (_, wf, _) =>
        {
            var m = (await wf.WaitForAnyAsync("decision", [EventSpec.For<string>("decision", "A"), EventSpec.For<int>("decision", "B")])).Value!;
            return m.Member.CorrelationId + "=" + m.Value;
        };
        // Two waits in a row at one address: a message bound to the first must never be left for the second.
        scripts.Scripts["twice"] = async (_, wf, _) =>
            (await wf.WaitForEventAsync<string>("go")).Value + "+" + (await wf.WaitForEventAsync<string>("go")).Value;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        async Task<Guid> Run(string script) => (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse($$"""{"script":"{{script}}"}""")), Ct)).RunId;
        async Task<List<WorkflowWaitRow>> Open(Guid run) => [.. (await store.ReadRunAsync(run, Ct))!.Waits.Where(x => x.State == "open")];
        async Task<int> Inbox(Guid run) => (await store.ReadRunAsync(run, Ct))!.Inbox.Count;

        // final-mgmt B: the payload is checked against the addressed member's type, not the first member with that event name.
        var group = await Run("group");
        await WaitState(w, group, "waiting");
        var b = (await Open(group)).Single(x => x.CorrelationId == "B").WaitId;
        var wrong = await Assert.ThrowsAsync<ManagementValidationException>(() => session.SignalWorkflowAsync(Admin, group,
            new WorkflowSignalRequest("decision", "d-0", JsonNode.Parse("\"text\""), "B", WaitId: b), Ct));
        Assert.Equal("workflow_signal_type_mismatch", wrong.Code);
        Assert.Equal(0, await Inbox(group));
        var a = (await Open(group)).Single(x => x.CorrelationId == "A").WaitId; // and the other way round, whichever member is read first
        Assert.Equal("workflow_signal_type_mismatch", (await Assert.ThrowsAsync<ManagementValidationException>(() => session.SignalWorkflowAsync(Admin, group,
            new WorkflowSignalRequest("decision", "d-00", JsonNode.Parse("5"), "A", WaitId: a), Ct))).Code);
        Assert.Equal(0, await Inbox(group));
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, group, new WorkflowSignalRequest("decision", "d-1", JsonNode.Parse("5"), "B"), Ct)).Disposition);
        Assert.Equal("B=5", (await Client(w).WaitForResultAsync<string>(new WorkflowRunId(group), Ct).WaitAsync(Long)).Value);

        // final-mgmt G: a bulk preview checks the expected generation too, as the command does.
        var head = (await session.GetWorkflowAsync(Admin, group, Ct)).Run;
        var item = Assert.Single((await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("bulk", Items:
            [new WorkflowBulkTarget(group, "cancel", Guid.CreateVersion7(), head.Revision, head.Generation + 1)]), Ct)).Items!);
        Assert.Equal(["stale_generation"], item.Blockers);

        // The binding is decided in the store's signal transaction: a wait closed (or a revision moved) after the caller read it is
        // refused there, so the message is not stored for the next wait at the address.
        var twice = await Run("twice");
        await WaitState(w, twice, "waiting");
        var first = Assert.Single(await Open(twice)).WaitId;
        var revision = (await store.GetAsync(twice, Ct))!.Revision;
        Assert.Equal(SignalDisposition.Accepted, await store.SignalAsync(twice, "go", null, "g-1", "\"one\""u8.ToArray(), Ct)); // a competing delivery
        await WorkerHost.WaitUntil(() => Open(twice).GetAwaiter().GetResult() is [var x] && x.WaitId != first, Long, "second wait");
        var stale = await Assert.ThrowsAsync<WorkflowException>(() => store.SignalAsync(twice, "go", null, "g-2", "\"two\""u8.ToArray(), Ct, first, revision));
        Assert.Equal("stale_wait", stale.Code);
        var second = Assert.Single(await Open(twice)).WaitId;
        revision = (await store.GetAsync(twice, Ct))!.Revision;
        Assert.Equal("stale_wait", (await Assert.ThrowsAsync<WorkflowException>(() =>
            store.SignalAsync(twice, "go", null, "g-2", "\"two\""u8.ToArray(), Ct, second, revision - 1))).Code);
        Assert.Equal(1, await Inbox(twice)); // only the competing delivery was stored
        Assert.Equal(SignalDisposition.Accepted, await store.SignalAsync(twice, "go", null, "g-2", "\"two\""u8.ToArray(), Ct, second, revision));
        Assert.Equal("one+two", (await Client(w).WaitForResultAsync<string>(new WorkflowRunId(twice), Ct).WaitAsync(Long)).Value);
        // A resend of a stored message is a duplicate first, whatever wait it names and though the run has closed.
        Assert.Equal(SignalDisposition.Duplicate, await store.SignalAsync(twice, "go", null, "g-2", "\"two\""u8.ToArray(), Ct, first, revision));
    }

    [Fact]
    [Trait("Case", "WF-MGMT-SIGNAL")]
    public async Task A_bound_signal_is_refused_while_the_run_is_ready_and_never_reaches_a_later_wait()
    {
        await using var f = await Start("wfmgmt_bound");
        var scripts = new SuiteScripts();
        // An event wait beside a step's parked retry: paused, the retry timer fires and leaves the run ready (no activation) with the
        // event wait still open.
        var tries = 0;
        scripts.Scripts["retrygo"] = async (_, wf, _) =>
        {
            var later = wf.TryStepAsync("later", async () =>
            {
                await Task.Delay(200);
                return Interlocked.Increment(ref tries) == 1 ? StepResult<string>.Retry("busy", TimeSpan.FromSeconds(2)) : StepResult<string>.Succeeded("ok");
            });
            var go = await wf.WaitForEventAsync<string>("go");
            await later;
            return go.Value + "+" + (await wf.WaitForEventAsync<string>("go")).Value;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"retrygo"}""")), Ct)).RunId;
        await WaitState(w, run, "waiting");
        Assert.Equal("paused", (await session.ControlWorkflowAsync(Admin, run, "pause", Command(await session.GetWorkflowAsync(Admin, run, Ct)), Ct)).Effect);
        await WorkerHost.WaitUntil(() => store.GetAsync(run, Ct).GetAwaiter().GetResult()!.State == "ready", Long, "retry fired while paused");
        var go = Assert.Single((await store.ReadRunAsync(run, Ct))!.Waits, x => x is { State: "open", Kind: "event" }).WaitId;
        var revision = (await store.GetAsync(run, Ct))!.Revision;

        // r3 (engine 3, sql 1, redis B1, mgmt 1): two senders naming the open wait while the run is ready; a stored message would keep
        // no binding and could answer the next wait at the address, so both are refused and nothing is stored.
        Assert.Equal(IWorkflowStore.StaleWait, (await Assert.ThrowsAsync<WorkflowException>(() =>
            store.SignalAsync(run, "go", null, "b-1", "\"one\""u8.ToArray(), Ct, go, revision))).Code);
        Assert.Equal(IWorkflowStore.StaleWait, (await Assert.ThrowsAsync<ManagementConflictException>(() => session.SignalWorkflowAsync(Admin, run,
            new WorkflowSignalRequest("go", "b-2", JsonNode.Parse("\"two\""), WaitId: go, ExpectedRevision: revision), Ct))).Code);
        Assert.Empty((await store.ReadRunAsync(run, Ct))!.Inbox);

        // Once the run waits again, the bound signal resolves that wait in the same transaction; the next wait takes its own message.
        Assert.Equal("resumed", (await session.ControlWorkflowAsync(Admin, run, "resume", Command(await session.GetWorkflowAsync(Admin, run, Ct)), Ct)).Effect);
        await WaitState(w, run, "waiting");
        revision = (await store.GetAsync(run, Ct))!.Revision;
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, run,
            new WorkflowSignalRequest("go", "b-1", JsonNode.Parse("\"one\""), WaitId: go, ExpectedRevision: revision), Ct)).Disposition);
        await WorkerHost.WaitUntil(() => store.ReadRunAsync(run, Ct).GetAwaiter().GetResult()!.Waits.Any(x => x is { State: "open", Kind: "event" } && x.WaitId != go),
            Long, "second wait");
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("go", "b-3", JsonNode.Parse("\"two\"")), Ct)).Disposition);
        Assert.Equal("one+two", (await Client(w).WaitForResultAsync<string>(new WorkflowRunId(run), Ct).WaitAsync(Long)).Value);
    }

    [Fact]
    [Trait("Case", "WF-MGMT-SIGNAL")]
    public async Task A_signal_resend_is_a_duplicate_before_its_type_is_checked_and_the_store_checks_the_wait_it_resolves()
    {
        await using var f = await Start("wfmgmt_sigtype");
        var scripts = new SuiteScripts();
        // Two waits in a row at one address with different payload types.
        scripts.Scripts["types"] = async (_, wf, _) =>
            (await wf.WaitForEventAsync<string>("go")).Value + (await wf.WaitForEventAsync<int>("go")).Value;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"types"}""")), Ct)).RunId;
        await WaitState(w, run, "waiting");
        var text = new WorkflowSignalRequest("go", "s-1", JsonNode.Parse("\"a\""));
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, run, text, Ct)).Disposition);
        await WorkerHost.WaitUntil(() => store.ReadRunAsync(run, Ct).GetAwaiter().GetResult()!.Waits
            .Any(x => x.State == "open" && x.EventType == typeof(int).FullName), Long, "integer wait");

        // r3 mgmt 2: the resend after a lost response is a duplicate, though the open wait at the address now takes an integer.
        Assert.Equal("duplicate", (await session.SignalWorkflowAsync(Admin, run, text, Ct)).Disposition);
        Assert.Equal("workflow_signal_type_mismatch", (await Assert.ThrowsAsync<ManagementValidationException>(() =>
            session.SignalWorkflowAsync(Admin, run, text with { MessageId = "s-2" }, Ct))).Code);
        // The contract is the wait the store resolves in its own transaction, not one a caller validated earlier.
        Assert.Equal(IWorkflowStore.SignalTypeMismatch, (await Assert.ThrowsAsync<WorkflowException>(() => store.SignalAsync(run, "go", null, "s-3",
            "\"b\""u8.ToArray(), Ct, accepts: type => type == typeof(string).FullName))).Code);
        Assert.Single((await store.ReadRunAsync(run, Ct))!.Inbox);
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("go", "s-4", JsonNode.Parse("5")), Ct)).Disposition);
        Assert.Equal("a5", (await Client(w).WaitForResultAsync<string>(new WorkflowRunId(run), Ct).WaitAsync(Long)).Value);
    }

    [Fact]
    [Trait("Case", "WF-MGMT-SIGNAL")]
    public async Task A_signal_payload_whose_constructor_writes_through_the_store_is_checked_outside_the_signal_transaction()
    {
        await using var f = await Start("wfmgmt_reenter");
        var scripts = new SuiteScripts();
        scripts.Scripts["reenter"] = async (_, wf, _) => (await wf.WaitForEventAsync<ReentrantSignal>("go")).Value!.Value;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"reenter"}""")), Ct)).RunId;
        await WaitState(w, run, "waiting");

        // r4 stores 1: binding the payload runs its constructor, which writes to the same run through the same store. Inside the signal
        // transaction that write would wait for the transaction (SQLite's one writer, PostgreSQL's row lock) and the transaction for it.
        var nested = false;
        ReentrantSignal.Hook = () => nested = store.SignalAsync(run, "side", null, "n-1", "1"u8.ToArray(), Ct).Wait(TimeSpan.FromSeconds(5));
        Assert.Equal("accepted", (await session.SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("go", "r-1", JsonNode.Parse("""{"value":"x"}""")), Ct)
            .WaitAsync(Long)).Disposition);
        Assert.True(nested, "the constructor's write did not finish while the payload was being checked");
        Assert.Equal("x", (await Client(w).WaitForResultAsync<string>(new WorkflowRunId(run), Ct).WaitAsync(Long)).Value);
    }

    [Fact]
    [Trait("Case", "WF-MGMT-03")]
    public async Task Retention_expires_finished_run_detail_and_keeps_open_runs()
    {
        await using var f = await Start("wfmgmt_ret");
        var scripts = new SuiteScripts();
        scripts.Scripts["done"] = async (_, wf, _) => await wf.StepAsync("work", () => Task.FromResult("ok"));
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        async Task<Guid> Run(string script) => (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse($$"""{"script":"{{script}}"}""")), Ct)).RunId;
        var done = await Run("done");
        var open = await Run("wait");
        await WaitState(w, done, "completed");
        await WaitState(w, open, "waiting");

        await AgeRunsAsync(f, [done, open], TimeSpan.FromDays(30));
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        for (var i = 0; i < 20; i++)
        {
            var r = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(500, 1 << 20, TimeSpan.FromSeconds(10)), Ct);
            Assert.Equal("done", r.Status);
            if (r.PassComplete)
            {
                break;
            }
        }

        // The finished run keeps its identity and state; its values and records are gone (410). The open run is untouched.
        var expired = await session.GetWorkflowAsync(Admin, done, Ct);
        Assert.Equal("completed", expired.Run.State);
        Assert.True(expired.Run.DetailExpired);
        var gone = await Assert.ThrowsAsync<WorkflowException>(() => Client(w).WaitForResultAsync<string>(new WorkflowRunId(done), Ct));
        Assert.Equal("detail_expired", gone.Code); // the result is gone: never a default value (24 §17.6)
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() => session.ListWorkflowStepsAsync(Admin, done, cancellationToken: Ct));
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() => session.RevealWorkflowAsync(Admin, done, false, new WorkflowRevealRequest("input"), Ct));
        Assert.False((await session.GetWorkflowAsync(Admin, open, Ct)).Run.DetailExpired);
        await session.ListWorkflowHistoryAsync(Admin, open, cancellationToken: Ct);
    }

    protected async Task SupersededByteBudgetAsync()
    {
        await using var f = await Start("wfsupbytes");
        var scripts = new SuiteScripts();
        scripts.Scripts["done"] = (_, _, _) => Task.FromResult("ok");
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var id = (await w.Services.GetRequiredService<IWorkflowClient>().StartAsync(new SuiteWorkflow("done"), ct: Ct)).RunId.Value;
        await WaitState(w, id, "completed");
        await w.StopAsync();

        // Each document is ~36 KiB in UTF-8 but only ~12K characters and
        // highly compressible. Either wrong size would let both fit in 64 KiB.
        var data = "{\"name\":\"archive\",\"state\":\"succeeded\",\"result\":\"" + new string('界', 12_288) + "\"}";
        for (var i = 0; i < 2; i++)
        {
            await f.ExecAsync(Kind == StoreKind.Postgres ? """
                INSERT INTO runwick.wf_superseded (run_id, command_id, record_kind, record_id, generation, data, superseded_at)
                VALUES (@r, @c, 'step', 'archive', 1, @data::jsonb, now())
                """ : """
                INSERT INTO runwick_wf_superseded (run_id, command_id, record_kind, record_id, generation, data, superseded_at)
                VALUES (@r, @c, 'step', 'archive', 1, @data, 1)
                """, ("r", id), ("c", Guid.CreateVersion7()), ("data", data));
        }

        await AgeRunsAsync(f, [id], TimeSpan.FromDays(30));
        await using var cleaner = Host(f, scripts, "cleaner");
        var retention = (IRetentionStore)cleaner.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(100, 64 * 1024, TimeSpan.FromSeconds(10));
        Task<long> Remaining() => f.CountAsync("SELECT count(*) FROM runwick.wf_superseded WHERE run_id = @r", ("r", id));
        Assert.Equal(2, await Remaining());
        var first = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct);
        Assert.Equal("done", first.Status);
        Assert.Equal(1, await Remaining());
        Assert.False(first.PassComplete);
        await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct);
        Assert.Equal(0, await Remaining());
    }

    [Fact]
    [Trait("Case", "WF-MGMT-03b")]
    public async Task Retention_purges_an_oversized_run_in_chunks_within_each_batch_budget()
    {
        await using var f = await Start("wfmgmt_chunk");
        var scripts = new SuiteScripts();
        scripts.Scripts["big"] = async (_, wf, _) =>
        {
            for (var i = 0; i < 30; i++)
            {
                await wf.StepAsync("big", () => Task.FromResult(new string('b', 32 * 1024)), key: i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            return "ok";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var done = (await session.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite",
            JsonNode.Parse("""{"script":"big"}""")), Ct)).RunId;
        await WaitState(w, done, "completed");
        await AgeRunsAsync(f, [done], TimeSpan.FromDays(30));

        // About 1 MiB of step results under a 100 KiB, 10-record batch: the run is marked by the first batch (its detail is refused at
        // once) and its records go a chunk per batch, never all in one.
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(10, 100 * 1024, TimeSpan.FromSeconds(10));
        var first = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct);
        Assert.Equal("done", first.Status);
        Assert.False(first.PassComplete);
        Assert.True((await session.GetWorkflowAsync(Admin, done, Ct)).Run.DetailExpired);
        var left = (await store.ReadRunAsync(done, Ct))!.Steps.Count;
        Assert.InRange(left, 1, 29);
        var batches = 1;
        for (; batches < 100; batches++)
        {
            var r = await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct);
            Assert.Equal("done", r.Status);
            if (r.PassComplete)
            {
                break;
            }
        }

        Assert.True(batches >= 4, $"{batches} batches"); // 30 results of 32 KiB under 100 KiB each
        var read = (await store.ReadRunAsync(done, Ct))!;
        Assert.Empty(read.Steps);
        Assert.Empty(read.Attempts);
        Assert.Equal("completed", read.Head.State);
    }

    [Fact]
    [Trait("Case", "WF-MGMT-03c")]
    [Trait("Case", "WF13")]
    [Trait("Case", "WF44")]
    public async Task A_run_marked_expired_refuses_rerun_fork_and_compensation_keeps_its_attributes_and_is_purged_even_once_kept_forever()
    {
        await using var f = await Start("wfmgmt_expctl");
        var scripts = new CtlScripts();
        scripts.Scripts["big"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult("ch"));
            for (var i = 0; i < 30; i++)
            {
                await wf.StepAsync("big", () => Task.FromResult(new string('b', 32 * 1024)), key: i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            return "ok";
        };
        await using var w = CtlHost(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var attributes = new Dictionary<string, string> { ["tenant"] = "acme", ["note"] = "line 1\nline 2" };
        var run = (await Client(w).StartAsync(new CtlWorkflow("big"), new WorkflowStartOptions { Attributes = attributes })).RunId.Value;
        await WaitState(w, run, "completed");
        var charge = await StepOf(session, run, "charge");
        async Task FoundByEachAttribute()
        {
            foreach (var (name, value) in attributes)
            {
                Assert.Equal([run], await store.FindByAttributesAsync(new Dictionary<string, string> { [name] = value }, null, 10, Ct));
            }
        }

        await FoundByEachAttribute(); // a value with a newline is a valid attribute and finds its run (24 §14.4)
        await AgeRunsAsync(f, [run], TimeSpan.FromDays(30));

        // The first batch marks the run and deletes part of its records: some steps are still there.
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(10, 100 * 1024, TimeSpan.FromSeconds(10));
        Assert.False((await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).PassComplete);
        var left = (await store.ReadRunAsync(run, Ct))!.Steps.Where(s => s.Kind == "step").Select(s => s.StepId).ToList();
        Assert.NotEmpty(left);
        // Full store reads above can inspect purge progress. Management
        // projections should not transfer any of that shrinking history.
        foreach (var projection in new[] { WorkflowProjection.Metadata, WorkflowProjection.StepDetail, WorkflowProjection.Comparison, WorkflowProjection.CriticalPath })
        {
            var projected = (await store.ReadRunAsync(run, projection, Ct))!;
            Assert.NotNull(projected.Head.DetailExpiredAt);
            Assert.Empty(projected.Steps);
            Assert.Empty(projected.Attempts);
            Assert.Empty(projected.Activations);
            if (projection == WorkflowProjection.Metadata)
            {
                Assert.Equal("acme", projected.Attributes["tenant"]);
            }
        }

        Assert.Empty((await store.ReadStepsAsync(run, null, 10, Ct))!.Steps);

        // Nothing may act on what is being deleted: the store refuses rerun, fork and compensation of the marked run at the revision the
        // operator saw before it expired, the preview says so and the detail offers none of them (24 §17.6).
        var d = await session.GetWorkflowAsync(Admin, run, Ct);
        Assert.True(d.Run.DetailExpired);
        Assert.DoesNotContain(d.AllowedActions, a => a is "rerun" or "fork" or "compensate");
        async Task ExpiredPreviews()
        {
            foreach (var action in new[] { "rerun", "fork" })
            {
                var preview = await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest(action, run, left[^1]), Ct);
                Assert.Equal(["detail_expired"], preview.Blockers);
                var cut = Assert.IsType<WorkflowRerunPreview>(preview.Cut);
                Assert.Empty(cut.Inherited);
                Assert.Empty(cut.Invalidated);
                Assert.Empty(cut.FreshInput);
                Assert.Empty(cut.ImpactedChildren);
            }

            var undo = await session.PreviewWorkflowAsync(Admin, new WorkflowPreviewRequest("compensate", run), Ct);
            Assert.Equal(["detail_expired"], undo.Blockers);
            Assert.Empty(undo.Compensation!);
            var detail = await session.GetWorkflowAsync(Admin, run, Ct);
            Assert.Equal((0, 0, 0d), (detail.Steps, detail.FailedSteps, detail.ActiveMs));
            Assert.Empty(detail.OpenWaits);
        }

        await ExpiredPreviews();
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() =>
            session.ControlWorkflowAsync(Admin, run, "rerun", Command(d, "again") with { Acknowledge = true, StepId = left[^1] }, Ct));
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() =>
            session.ControlWorkflowAsync(Admin, run, "fork", Command(d) with { Acknowledge = true, StepId = left[^1], BusinessId = "fork-expired" }, Ct));
        await Assert.ThrowsAsync<ManagementDetailExpiredException>(() =>
            session.ControlWorkflowAsync(Admin, run, "compensate", Command(d, "undo") with { Acknowledge = true, Steps = [charge] }, Ct));

        // Both detail horizons become forever: nothing new expires, but the run already marked is still purged to the last record.
        var policy = await session.EditRetentionPolicyAsync(Admin, Guid.CreateVersion7(), 0,
            RetentionPolicy.Default with { CompletedDetail = null, FailedDetail = null, JobHistory = null }, "keep everything", Ct);
        Assert.True(policy.Succeeded, policy.Code);
        for (var i = 0; i < 100 && !(await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).PassComplete; i++)
        {
        }

        Assert.Equal(0, await RecordsLeftAsync(f, run));
        await ExpiredPreviews();
        var head = (await session.GetWorkflowAsync(Admin, run, Ct)).Run;
        Assert.Equal(("completed", 1), (head.State, head.Generation));
        Assert.Equal(attributes.OrderBy(a => a.Key), (await store.ReadRunAsync(run, Ct))!.Attributes.OrderBy(a => a.Key)); // kept (24 §17.6)
        await FoundByEachAttribute();
    }

    [Fact]
    [Trait("Case", "WF28")]
    public async Task Edit_after_purge_keeps_the_receipt_and_audit_without_recreating_inaccessible_history()
    {
        await using var f = await Start("wfmgmt_expedit");
        var scripts = new CtlScripts();
        scripts.Scripts["done"] = (_, _, _) => Task.FromResult("ok");
        await using var w = CtlHost(f, scripts);
        await w.StartAsync();
        var session = Session(w);
        var run = (await Client(w).StartAsync(new CtlWorkflow("done"))).RunId.Value;
        await WaitState(w, run, "completed");
        await AgeRunsAsync(f, [run], TimeSpan.FromDays(30));
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        var limits = new CleanupLimits(100, 1024 * 1024, TimeSpan.FromSeconds(10));
        for (var i = 0; i < 10 && !(await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, limits, Ct)).PassComplete; i++)
        {
        }

        var expired = await session.GetWorkflowAsync(Admin, run, Ct);
        Assert.True(expired.Run.DetailExpired);
        Assert.Equal(0, await RecordsLeftAsync(f, run));
        var command = Command(expired) with { Acknowledge = true, Input = JsonNode.Parse("""{"script":"done"}""") };
        var edit = await session.ControlWorkflowAsync(Admin, run, "edit-and-rerun", command, Ct);
        Assert.True(edit.Succeeded);
        await WaitState(w, edit.NewRunId!.Value, "completed");
        Assert.Equal(edit.NewRunId, (await session.ControlWorkflowAsync(Admin, run, "edit-and-rerun", command, Ct)).NewRunId);
        var audit = Assert.Single((await session.ListAuditAsync(Admin, new AuditQuery("workflow", run.ToString("D")), Ct)).Items);
        Assert.Equal(edit.NewRunId.Value.ToString("D"), (string?)audit.Details["newRunId"]);
        Assert.Equal(0, await RecordsLeftAsync(f, run));
    }

    /// <summary>Physical detail records, including a retained head if it still carries payloads or awaits purge.</summary>
    internal static async Task<long> RecordsLeftAsync(DriverFixture f, Guid run)
    {
        if (f.Kind == StoreKind.Redis)
        {
            var db = (await RedisServer.AdminAsync()).GetDatabase();
            var head = await db.HashGetAsync(RedisServer.Key(f.Application, $"wf:{run:N}"), ["doc", "input", "result"]);
            var doc = JsonNode.Parse((string)head[0]!)!;
            var fields = new[] { "Result", "ResultBytes", "ErrorMessage", "CleanupError", "CompensationError", "CompensationSteps" };
            long n = head[1].IsNullOrEmpty && head[2].IsNull && fields.All(field => doc[field] is null) ? 0 : 1;
            foreach (var part in "stwixhvrcb")
            {
                n += await db.HashLengthAsync(RedisServer.Key(f.Application, "wf:" + run.ToString("N") + ":" + part));
            }

            foreach (var index in new[] { "s:ix", "h:ix", "w:signal" })
            {
                n += await db.SortedSetLengthAsync(RedisServer.Key(f.Application, $"wf:{run:N}:{index}"));
            }

            return n + (await db.SortedSetRankAsync(RedisServer.Key(f.Application, "wf:ix:purge"), run.ToString("N")) is null ? 0 : 1);
        }

        var tables = new[] { "wf_steps", "wf_step_attempts", "wf_waits", "wf_inbox", "wf_superseded", "wf_history", "wf_activations" };
        var sql = "SELECT " + string.Join(" + ", tables.Select(t => $"(SELECT count(*) FROM runwick.{t} WHERE run_id = @r)"))
            + """
               + (SELECT count(*) FROM runwick.wf_runs WHERE run_id = @r AND
                  (detail_purge_at IS NOT NULL OR length(input) > 0 OR result IS NOT NULL OR error_message IS NOT NULL
                   OR cleanup_error IS NOT NULL OR compensation_error IS NOT NULL OR compensation_steps IS NOT NULL))
              """;
        return long.Parse((await WorkflowSql.TextAsync(f, sql, ("r", run)))[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static Task AgeRunsAsync(DriverFixture f, IReadOnlyList<Guid> runs, TimeSpan by) => WorkflowSuite.AgeRunsAsync(f, runs, by);

    [Fact]
    [Trait("Case", "WF44")]
    [Trait("Case", "WF14")]
    public async Task List_stats_and_compare_filter_by_one_and_two_attributes_in_the_store_and_only_over_the_callers_queues()
    {
        await using var f = await Start("wfmgmt_attrs");
        var scripts = new SuiteScripts();
        scripts.Scripts["wait"] = async (_, wf, _) =>
        {
            await wf.StepAsync("s", () => Task.FromResult("s"));
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        await using var wb = WorkerHost.Create(f.ClientConnectionString("other"), f.Application, f.Faults, 1, queue: "wf-b",
            services: s => s.AddSingleton(scripts),
            configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>().ConfigureJob<WorkflowActivation>().ToQueue("wf-b"));
        await wb.StartAsync();
        var (session, sessionB) = (Session(w), Session(wb));
        async Task<Guid> Run(IManagementSession s, string? tenant, string? region)
        {
            var attributes = new Dictionary<string, string>();
            if (tenant is not null)
            {
                attributes["tenant"] = tenant;
            }

            if (region is not null)
            {
                attributes["region"] = region;
            }

            var run = (await s.StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.suite", JsonNode.Parse("""{"script":"wait"}"""),
                Attributes: attributes), Ct)).RunId;
            await WaitState(w, run, "waiting");
            return run;
        }

        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var euA = await Run(session, "t1", "eu");
        var usA = await Run(session, "t1", "us");
        var otherA = await Run(session, "t2", "eu");
        var plainA = await Run(session, null, null);
        var euB = await Run(sessionB, "t1", "eu"); // the newest, on the other queue, with both attributes
        var qa = (await session.GetWorkflowAsync(Admin, euA, Ct)).Run.Queue;
        Assert.NotEqual("wf-b", qa);
        Assert.Equal("wf-b", (await session.GetWorkflowAsync(Admin, euB, Ct)).Run.Queue);

        static void Same(Guid[] expected, IEnumerable<Guid> actual) => Assert.Equal(expected.Order(), actual.Order());
        var one = new Dictionary<string, string> { ["tenant"] = "t1" };
        var two = new Dictionary<string, string> { ["tenant"] = "t1", ["region"] = "eu" };
        async Task<HashSet<Guid>> All(ManagementCaller caller, IReadOnlyDictionary<string, string> attributes, string? queue = null)
        {
            var found = new HashSet<Guid>();
            string? cursor = null;
            do
            {
                // One run per page: the filter is applied in the store before the limit, so every page is full until the last.
                var page = await session.ListWorkflowsAsync(caller, new WorkflowListQuery(Queue: queue, Limit: 1, Cursor: cursor, Attributes: attributes), Ct);
                Assert.True(page.Items.Count == 1 || page.Next is null, "a short page before the end");
                found.UnionWith(page.Items.Select(i => i.RunId));
                cursor = page.Next;
            }
            while (cursor is not null);
            return found;
        }

        async Task<long> Total(ManagementCaller caller, IReadOnlyDictionary<string, string> attributes) =>
            (await session.GetWorkflowStatsAsync(caller, new WorkflowStatsQuery(Attributes: attributes), Ct)).Total;

        async Task<(long A, long B)> Compared(ManagementCaller caller, IReadOnlyDictionary<string, string> attributes)
        {
            var c = await session.CompareWorkflowsAsync(caller, new WorkflowCompareQuery("test.suite", new WorkflowCompareSide(Version: 1),
                new WorkflowCompareSide(From: startedAt), Attributes: attributes), Ct);
            Assert.Equal(attributes, c.A.DrillDown.Attributes); // each side's drill-down keeps the filter
            Assert.Equal(attributes, c.B.DrillDown.Attributes);
            return (c.A.Runs, c.B.Runs);
        }

        // A caller who reads every queue: one attribute, then two (a run must carry both).
        Same([euA, usA, euB], await All(Admin, one));
        Same([euA, euB], await All(Admin, two));
        Same([euB], await All(Admin, two, queue: "wf-b"));
        Assert.Equal(3, await Total(Admin, one));
        Assert.Equal(2, await Total(Admin, two));
        Assert.Equal((3L, 3L), await Compared(Admin, one));
        Assert.Equal((2L, 2L), await Compared(Admin, two));
        Same([euA, usA, euB], (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(WaitKind: "event", Attributes: one), Ct)).Items.Select(i => i.RunId));
        Assert.Empty((await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Attributes: new Dictionary<string, string> { ["tenant"] = "t3" }), Ct)).Items);
        Assert.Equal(1, await Total(Admin, new Dictionary<string, string> { ["tenant"] = "t2", ["region"] = "eu" }));
        Assert.DoesNotContain(plainA, await All(Admin, one));
        Assert.Contains(otherA, await All(Admin, new Dictionary<string, string> { ["region"] = "eu" }));

        // Stats with an attribute filter: no overdue figure (the gauges' sample cannot filter), and a bucketed series that adds up.
        var stats = await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(From: startedAt, To: DateTimeOffset.UtcNow.AddMinutes(1),
            Bucket: TimeSpan.FromMinutes(1), Attributes: one), Ct);
        Assert.Null(stats.Overdue);
        Assert.Equal(3, stats.Total);
        Assert.Equal(3, stats.Series!.Sum(b => b.Runs));
        Assert.All(stats.Cells, c => Assert.Equal("waiting", c.State));

        // A caller who reads only the first queue sees only its runs, though the newest match is on the other queue.
        var readA = Scoped("attr-a", (ManagementPermissions.WorkflowsRead, qa));
        Same([euA, usA], await All(readA, one));
        Same([euA], await All(readA, two));
        Assert.Equal(2, await Total(readA, one));
        Assert.Equal(1, await Total(readA, two));
        Assert.Equal((2L, 2L), await Compared(readA, one));
        Assert.Equal((1L, 1L), await Compared(readA, two));
        Assert.Empty((await session.ListWorkflowsAsync(readA, new WorkflowListQuery(Queue: "wf-b", Attributes: two), Ct)).Items);

        // A caller scoped to the other queue sees only that one.
        var readB = Scoped("attr-b", (ManagementPermissions.WorkflowsRead, "wf-b"));
        Same([euB], await All(readB, one));
        Same([euB], await All(readB, two));
        Assert.Equal(1, await Total(readB, two));
        Assert.Equal((1L, 1L), await Compared(readB, two));

        // A caller without Workflows.Read is refused, filter or not.
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.ListWorkflowsAsync(JobsOnly, new WorkflowListQuery(Attributes: one), Ct));
        await Assert.ThrowsAsync<ManagementDeniedException>(() => session.GetWorkflowStatsAsync(JobsOnly, new WorkflowStatsQuery(Attributes: one), Ct));

        // A cursor is sealed to the filter: it does not continue a list filtered by another value.
        var first = await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Limit: 1, Attributes: one), Ct);
        Assert.NotNull(first.Next);
        var moved = await Assert.ThrowsAsync<ManagementValidationException>(() => session.ListWorkflowsAsync(Admin,
            new WorkflowListQuery(Limit: 1, Cursor: first.Next, Attributes: new Dictionary<string, string> { ["tenant"] = "t2" }), Ct));
        Assert.Equal("invalid_cursor", moved.Code);

        // At most two pairs, each within the attribute limits (24 §14.4): refused, never cut short.
        var three = new Dictionary<string, string> { ["tenant"] = "t1", ["region"] = "eu", ["tier"] = "gold" };
        var longName = new Dictionary<string, string> { [new string('n', WorkflowValues.MaxAttributeNameBytes + 1)] = "x" };
        var longValue = new Dictionary<string, string> { ["tenant"] = new string('v', WorkflowValues.MaxAttributeValueBytes + 1) };
        foreach (var bad in new[] { three, longName, longValue })
        {
            Assert.Equal("invalid_request", (await Assert.ThrowsAsync<ManagementValidationException>(() =>
                session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Attributes: bad), Ct))).Code);
            Assert.Equal("invalid_request", (await Assert.ThrowsAsync<ManagementValidationException>(() =>
                session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(Attributes: bad), Ct))).Code);
            Assert.Equal("invalid_request", (await Assert.ThrowsAsync<ManagementValidationException>(() =>
                session.CompareWorkflowsAsync(Admin, new WorkflowCompareQuery("test.suite", new(), new(), Attributes: bad), Ct))).Code);
        }

        // No filter at all still lists every run (an empty filter is none).
        Assert.Equal(5, (await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Attributes: new Dictionary<string, string>()), Ct)).Items.Count);
    }
}
