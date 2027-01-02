using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Workflows;
using Runwick.Protocol;
using Runwick.Testing;
using Runwick.Workflows;

namespace Runwick.Core.Tests;

[WorkflowName("test.harness-order")]
public sealed record HarnessOrder(Guid OrderId) : IWorkflow<HarnessOrderResult>;

public sealed record HarnessCharge(string Id, IReadOnlyList<string> Items);

public sealed record HarnessApproval(bool Approved, string ApprovedBy);

public sealed record HarnessOrderResult(int Parcels);

[JobName("test.harness-receipt")]
public sealed record HarnessReceipt(Guid OrderId) : IQueueJob;

[JobName("test.harness-child")]
public sealed record HarnessChildJob(string Kind) : IQueueJob;

/// <summary>The proposal's example workflow (durable-workflows.md "Writing a workflow"), with inline steps.</summary>
public sealed class HarnessOrderWorkflow(SuiteScripts scripts) : IWorkflowHandler<HarnessOrder, HarnessOrderResult>
{
    public async Task<HarnessOrderResult> RunAsync(HarnessOrder input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var charge = await wf.StepAsync("payment.charge", () => Task.FromResult(new HarnessCharge("real", ["a", "b", "c"])));
        var decision = await wf.WaitForEventAsync<HarnessApproval>("order-decision", timeout: TimeSpan.FromDays(3));
        if (decision.TimedOut || !decision.Value!.Approved)
        {
            await wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("refund")));
            return new HarnessOrderResult(0);
        }

        var parcels = await Task.WhenAll(charge.Items.Select(item => wf.StepAsync("ship", () => Task.FromResult(scripts.Hit("ship:" + item)), key: item)));
        await wf.SleepAsync("cool-off", TimeSpan.FromHours(1));
        await wf.RunJobAsync("receipt", new HarnessReceipt(input.OrderId));
        return new HarnessOrderResult(parcels.Length);
    }
}

public sealed class HarnessReceiptHandler(SuiteScripts scripts) : IJobHandler<HarnessReceipt>
{
    public Task HandleAsync(HarnessReceipt job, CancellationToken cancellationToken)
    {
        scripts.Hit("receipt");
        return Task.CompletedTask;
    }
}

[WorkflowName("test.harness-versioned", Version = 1)]
public sealed record HarnessVersionedV1(string Note) : IWorkflow<string>;

[WorkflowName("test.harness-versioned", Version = 2)]
public sealed record HarnessVersionedV2(string Note) : IWorkflow<string>;

public sealed class HarnessVersionedHandler : IWorkflowHandler<HarnessVersionedV1, string>, IWorkflowHandler<HarnessVersionedV2, string>
{
    public Task<string> RunAsync(HarnessVersionedV1 input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("v1:" + input.Note);

    public Task<string> RunAsync(HarnessVersionedV2 input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("v2:" + input.Note);
}

public sealed class HarnessChildJobHandler(SuiteScripts scripts) : IJobHandler<HarnessChildJob>
{
    public Task HandleAsync(HarnessChildJob job, CancellationToken cancellationToken)
    {
        scripts.Hit("job:" + job.Kind);
        return job.Kind == "bad" ? throw new PermanentJobFailureException("label_rejected", "No label.") : Task.CompletedTask;
    }
}

public sealed class HarnessSuiteHandler(SuiteScripts scripts) : IWorkflowHandler<SuiteWorkflow, string>, IWorkflowCleanup<SuiteWorkflow>
{
    public Task<string> RunAsync(SuiteWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        scripts.Hit("invoke:" + input.Script);
        return scripts.Scripts[input.Script](input, wf, cancellationToken);
    }

    public Task OnAbandonedAsync(SuiteWorkflow input, IWorkflowContext wf, AbandonReason reason, CancellationToken cancellationToken)
    {
        scripts.Hit("cleanup:" + input.Script);
        return scripts.Cleanups.TryGetValue(input.Script, out var cleanup) ? cleanup(wf, reason) : Task.CompletedTask;
    }
}

/// <summary>
/// The public test helper (24 §20): its API on the proposal's example, and the shared workflow bodies of tests/Runwick.Harness/Workflows
/// run on its in-memory store with the production engine. Each in-memory body keeps the shared body's case trait and script; only the
/// stored-state reads (SQL or Redis there, the in-memory store here) and the waits on real time (the harness clock here) differ.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8-TESTING")]
public sealed class WorkflowHarnessTests
{
    sealed class Fixture(ServiceProvider provider, SuiteScripts scripts) : IAsyncDisposable
    {
        public WorkflowHarness H { get; } = provider.GetRequiredService<WorkflowHarness>();

        public SuiteScripts Scripts => scripts;

        public IServiceProvider Services => provider;

        public IWorkflowClient Client => H.Client;

        public MemoryWorkflowStore Store => H.Store;

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    static Fixture Start(SuiteScripts? scripts = null, int maxExecutions = 3, Action<RunwickBuilder>? more = null)
    {
        scripts ??= new SuiteScripts();
        var services = new ServiceCollection();
        services.AddSingleton(scripts);
        services.AddRunwick(r =>
        {
            r.UseWorkflowHarness().AddWorkflow<SuiteWorkflow, HarnessSuiteHandler>().ConfigureJob<WorkflowActivation>().WithMaxExecutions(maxExecutions);
            more?.Invoke(r);
        });
        return new Fixture(services.BuildServiceProvider(), scripts);
    }

    static async Task Until(Func<bool> condition, string what)
    {
        for (var until = DateTime.UtcNow.AddSeconds(30); !condition(); await Task.Delay(5))
        {
            Assert.True(DateTime.UtcNow < until, "timed out waiting for " + what);
        }
    }

    static string State(Fixture f, WorkflowRunId run) => f.Store.Inspect(run.Value)!.Value.State;

    static Task WaitState(Fixture f, WorkflowRunId run, string state) => Until(() => State(f, run) == state, $"run {run} {state}");

    static async Task<WorkflowRunRead> Read(Fixture f, WorkflowRunId run) => (await f.Store.ReadRunAsync(run.Value, CancellationToken.None))!;

    static async Task<List<string>> Steps(Fixture f, WorkflowRunId run) =>
        [.. (await Read(f, run)).Steps.Where(s => s.Kind == "step").Select(s => $"{s.Name}|{s.State}|{s.Attempts}")];

    static async Task<List<string>> Attempts(Fixture f, WorkflowRunId run)
    {
        var read = await Read(f, run);
        var names = read.Steps.ToDictionary(s => s.StepId, s => s.Name, StringComparer.Ordinal);
        return [.. read.Attempts.Select(a => (Name: names.GetValueOrDefault(a.StepId, a.StepId), a.Attempt, a.Outcome))
            .OrderBy(a => a.Name, StringComparer.Ordinal).ThenBy(a => a.Attempt).Select(a => $"{a.Name}|{a.Attempt}|{a.Outcome}")];
    }

    static async Task<List<string>> Waits(Fixture f, WorkflowRunId run, string? kind = null) =>
        [.. (await Read(f, run)).Waits.Where(w => kind is null || w.Kind == kind).Select(w => $"{w.Kind}|{w.State}").Order(StringComparer.Ordinal)];

    static async Task<string> Result(Fixture f, WorkflowRunId run) => (await f.H.ResultAsync<string>(run)).Value!;

    static async Task<WorkflowCommand> Cmd(Fixture f, WorkflowRunId run, Guid? id = null)
    {
        var row = (await f.Store.GetAsync(run.Value, CancellationToken.None))!;
        return new WorkflowCommand(id ?? Guid.CreateVersion7(), run.Value, row.Revision, new ControlActor("ops@example.test", "Operator", "test", "test reason"));
    }

    [Fact]
    [Trait("Case", "WF06")]
    public async Task A_full_inbox_still_resolves_a_wait_and_releases_capacity_after_consumption()
    {
        await using var f = Start();
        f.Scripts.Scripts["buffer"] = async (_, wf, _) =>
        {
            await wf.WaitForEventAsync<string>("go");
            var first = await wf.ReadEventAsync<int>("tick");
            await wf.WaitForEventAsync<string>("finish");
            return "tick:" + first.Value;
        };
        var run = (await f.H.StartAsync(new SuiteWorkflow("buffer"))).RunId;
        await f.H.WaitUntilWaitingAsync(run, "go");
        for (var i = 0; i < 256; i++)
        {
            Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(run, "tick", i, "id-" + i)).Disposition);
        }

        Assert.Equal(SignalDisposition.InboxFull, (await f.Client.SignalAsync(run, "tick", 256, "retry")).Disposition);
        Assert.Equal(SignalDisposition.Duplicate, (await f.Client.SignalAsync(run, "tick", 0, "id-0")).Disposition);
        await f.H.SendEventAsync(run, "go", "", "go");
        await f.H.WaitUntilWaitingAsync(run, "finish");
        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(run, "tick", 256, "retry")).Disposition);
        await f.H.SendEventAsync(run, "finish", "", "finish");
        Assert.Equal("tick:0", await Result(f, run));
        Assert.Equal(256, (await Read(f, run)).Inbox.Count(m => m.ConsumedByWait is null));
    }

    // ------------------------------------------------------------------ the helper's API

    [Fact]
    [Trait("Case", "WF-TESTING-PROPOSAL")]
    public async Task The_proposal_example_runs_with_a_fake_a_crash_an_event_and_time_travel()
    {
        var scripts = new SuiteScripts();
        var services = new ServiceCollection();
        services.AddSingleton(scripts);
        services.AddRunwick(r =>
        {
            r.UseWorkflowHarness().AddWorkflow<HarnessOrder, HarnessOrderWorkflow>();
            r.AddJob<HarnessReceipt>();
            r.AddHandler<HarnessReceipt, HarnessReceiptHandler>();
        });
        await using var provider = services.BuildServiceProvider();
        var harness = provider.GetRequiredService<WorkflowHarness>();
        var chargeWithOneItem = new HarnessCharge("ch-1", ["book"]);
        var charges = 0;

        harness.FakeStep("payment.charge", _ =>
        {
            Interlocked.Increment(ref charges);
            return chargeWithOneItem;
        });
        harness.CrashAfter("payment.charge");
        var run = await harness.StartAsync(new HarnessOrder(Guid.NewGuid()));

        await harness.WaitUntilWaitingAsync(run.RunId, "order-decision");
        await harness.SendEventAsync(run.RunId, "order-decision", new HarnessApproval(Approved: true, ApprovedBy: "ama"));
        await harness.WaitUntilWaitingAsync(run.RunId, "cool-off");
        await harness.AdvanceTimeAsync(TimeSpan.FromHours(1));

        var outcome = await harness.ResultAsync<HarnessOrderResult>(run.RunId);
        Assert.Equal(["payment.charge", "order-decision", "ship", "cool-off", "receipt"], harness.Steps(run.RunId));
        Assert.Equal((WorkflowOutcomeStatus.Completed, 1), (outcome.Status, outcome.Value!.Parcels));

        // The crash came after the faked charge was saved: the fresh attempt replayed it instead of charging again.
        Assert.Equal(1, charges);
        Assert.Equal((1, 1), (scripts.Count("ship:book"), scripts.Count("receipt")));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.Zero), harness.Now);
    }

    [Fact]
    [Trait("Case", "WF-BOUNDED-CLAIM")]
    public async Task A_claim_reads_metadata_only_and_replay_reads_each_value_it_needs_once_in_memory()
    {
        var scripts = new SuiteScripts();
        BoundedReads.Script(scripts);
        CountingStore? counting = null;
        var services = new ServiceCollection();
        services.AddSingleton(scripts);
        services.AddRunwick(r => r.UseWorkflowHarness().AddWorkflow<SuiteWorkflow, HarnessSuiteHandler>());
        services.AddSingleton<IWorkflowStore>(sp => counting = new CountingStore(sp.GetRequiredService<MemoryWorkflowStore>(),
            new ConcurrentDictionary<string, int>(StringComparer.Ordinal)));
        await using var provider = services.BuildServiceProvider();
        var h = provider.GetRequiredService<WorkflowHarness>();
        var run = (await h.StartAsync(new SuiteWorkflow("bounded"))).RunId;
        await h.WaitUntilWaitingAsync(run, "go");
        await h.SendEventAsync(run, "go", BoundedReads.GoPayload, "m-go");
        await h.WaitUntilWaitingAsync(run, "again");
        await h.SendEventAsync(run, "again", "x", "m-again");
        Assert.Equal(BoundedReads.Expected, (await h.ResultAsync<string>(run)).Value);
        BoundedReads.Check(counting!, run.Value, (await h.Store.ReadRunAsync(run.Value, CancellationToken.None))!);
    }

    [Fact]
    [Trait("Case", "WF-WOKE-PAUSED")]
    public async Task A_timer_that_fires_while_paused_is_reported_by_the_claim_after_resume_in_memory()
    {
        var scripts = new SuiteScripts();
        scripts.Scripts["nap"] = async (_, wf, _) =>
        {
            await wf.SleepAsync("nap", TimeSpan.FromMilliseconds(300));
            return "done";
        };
        CountingStore? counting = null;
        var services = new ServiceCollection();
        services.AddSingleton(scripts);
        services.AddRunwick(r => r.UseWorkflowHarness().AddWorkflow<SuiteWorkflow, HarnessSuiteHandler>());
        services.AddSingleton<IWorkflowStore>(sp => counting = new CountingStore(sp.GetRequiredService<MemoryWorkflowStore>(),
            new ConcurrentDictionary<string, int>(StringComparer.Ordinal)));
        await using var provider = services.BuildServiceProvider();
        var h = provider.GetRequiredService<WorkflowHarness>();
        var control = provider.GetRequiredService<IWorkflowControl>();
        async Task<WorkflowCommand> Cmd(WorkflowRunId r) => new(Guid.CreateVersion7(), r.Value, (await h.Store.GetAsync(r.Value, CancellationToken.None))!.Revision,
            new ControlActor("ops@example.test", "Operator", "test", "test reason"));
        var run = (await h.StartAsync(new SuiteWorkflow("nap"))).RunId;
        await h.WaitUntilWaitingAsync(run, "nap");
        Assert.Equal(StoreStatus.Applied, (await control.PauseAsync(await Cmd(run))).Status);
        await h.AdvanceTimeAsync(TimeSpan.FromMilliseconds(300)); // fires while paused: held
        Assert.Equal(StoreStatus.Applied, (await control.ResumeAsync(await Cmd(run))).Status);
        Assert.Equal("done", (await h.ResultAsync<string>(run)).Value);
        var nap = (await h.Store.ReadRunAsync(run.Value, CancellationToken.None))!.Waits.Single(w => w.Kind == "sleep").WaitId;
        Assert.Equal([[], [nap]], counting!.Claims.Where(c => c.Snapshot.Activation is not null).Select(c => c.Snapshot.Activation!.Woke.ToArray()));
    }

    [Fact]
    [Trait("Case", "WF-ATTRIBUTE-ORDER")]
    public async Task An_older_attribute_snapshot_saved_last_never_replaces_a_newer_one()
    {
        await using var f = Start();
        var run = (await f.Client.StartAsync(new SuiteWorkflow("never"))).RunId;
        var attempt = Guid.NewGuid();
        Assert.NotNull(await f.Store.ClaimAsync(run.Value, 1, null, f.Store.Jobs.Single().JobId, attempt, (_, _) => true, CancellationToken.None));
        await AttributeOrder.SnapshotsKeepTheirOrderAsync(f.Store, run.Value, attempt);
    }

    [Fact]
    [Trait("Case", "WF-FENCE-READ")]
    public async Task A_crashed_attempt_cannot_read_saved_values_before_another_attempt_claims_the_run()
    {
        await using var f = Start();
        var run = (await f.Client.StartAsync(new SuiteWorkflow("never"))).RunId;
        var attempt = Guid.NewGuid();
        Assert.NotNull(await f.Store.ClaimAsync(run.Value, 1, null, f.Store.Jobs.Single().JobId, attempt, (_, _) => true, CancellationToken.None));
        var step = new SavedStep("s1", 0, "step", "charge", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        await f.Store.SaveStepAsync(run.Value, attempt, "s1", step, [], new Dictionary<string, string>(), CancellationToken.None);
        Assert.Equal("1"u8.ToArray(), (await f.Store.ReadValuesAsync(run.Value, attempt, "step", ["s1"], CancellationToken.None))["s1"]);

        // Its lease is lost (the worker died): it reads nothing more, as it writes nothing more, though no attempt has taken the run yet.
        f.Store.Kill(attempt);
        var read = await Assert.ThrowsAsync<WorkflowException>(() => f.Store.ReadValuesAsync(run.Value, attempt, "step", ["s1"], CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, read.Code);
    }

    [Fact]
    [Trait("Case", "WF-TESTING-API")]
    public async Task Waits_explain_themselves_and_controls_retry_supply_pause_and_cancel_through_the_production_service()
    {
        await using var f = Start();
        var tries = 0;
        f.Scripts.Scripts["quote"] = async (_, wf, _) =>
        {
            var quote = await wf.StepAsync("quote", () => Task.FromResult(1));
            var tax = await wf.StepAsync("tax", () => Task.FromResult(++tries < 99 ? throw new PermanentJobFailureException("no_tax", "down") : 0));
            await wf.WaitForEventAsync<string>("go");
            return $"{quote}+{tax}";
        };
        f.H.FakeStep<int>("quote", _ => throw new PermanentJobFailureException("no_quote", "The pricing service is down."));

        var run = (await f.H.StartAsync(new SuiteWorkflow("quote"))).RunId;
        var wrong = await Assert.ThrowsAsync<InvalidOperationException>(() => f.H.WaitUntilWaitingAsync(run, "go"));
        Assert.Contains("needs_attention", wrong.Message, StringComparison.Ordinal);
        Assert.Equal(["quote"], f.H.Steps(run));

        await f.H.SupplyResultAsync(run, "quote", 40);
        await WaitState(f, run, "needs_attention"); // now on tax
        await f.H.RetryStepAsync(run, "tax");
        await WaitState(f, run, "needs_attention");
        Assert.Equal(["quote|succeeded|1", "tax|failed|2"], await Steps(f, run));
        await f.H.SupplyResultAsync(run, "tax", 2);
        await f.H.WaitUntilWaitingAsync(run, "go");

        await f.H.PauseAsync(run);
        await f.H.SendEventAsync(run, "go", "x");
        await f.H.AdvanceTimeAsync(TimeSpan.Zero);
        Assert.Equal("ready", State(f, run)); // the wake is held while paused
        await f.H.ResumeAsync(run);
        Assert.Equal("40+2", await Result(f, run));
        var closed = await Assert.ThrowsAsync<WorkflowException>(() => f.H.CancelAsync(run));
        Assert.Equal("workflow_run_closed", closed.Code);

        f.Scripts.Scripts["idle"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never")).Value!;
        var idle = (await f.H.StartAsync(new SuiteWorkflow("idle"))).RunId;
        await f.H.WaitUntilWaitingAsync(idle, "never");
        await f.H.CancelAsync(idle);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await f.H.ResultAsync<string>(idle)).Status);
    }

    [Fact]
    [Trait("Case", "WF-EDGES")]
    public async Task A_fan_out_and_join_records_its_dependency_edges_in_memory()
    {
        await using var f = Start();
        f.Scripts.Scripts["fan"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult("ch"));
            var packed = await Task.WhenAll(new[] { "a", "b", "c" }.Select(k => wf.StepAsync("pack", () => Task.FromResult(k), key: k)));
            await wf.WaitForEventAsync<string>("approval");
            return await wf.StepAsync("ship", () => Task.FromResult(string.Join("", packed)));
        };
        f.H.CrashAfter("pack"); // the fan-out's other members run in a fresh activation, beside the first member's replayed result
        var run = (await f.H.StartAsync(new SuiteWorkflow("fan"))).RunId;
        await f.H.WaitUntilWaitingAsync(run, "approval");
        await f.H.SendEventAsync(run, "approval", "ok");
        Assert.Equal("abc", await Result(f, run));

        var read = await Read(f, run);
        string Id(string name, string? key = null) => read.Steps.Single(s => s.Name == name && s.Key == key).StepId;
        var approval = read.Waits.Single(w => w.Kind == "event");
        Assert.Empty(read.Steps.Single(s => s.Name == "charge").DependsOn!);
        Assert.Equal([Id("charge")], read.Steps.Single(s => s.Key == "a").DependsOn!);
        Assert.Equal([Id("pack", "a"), Id("pack", "b"), Id("pack", "c")], approval.DependsOn!.Order(StringComparer.Ordinal)
            .Select(id => read.Steps.Single(s => s.StepId == id)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => s.StepId));
        Assert.Equal([approval.WaitId], read.Steps.Single(s => s.Name == "ship").DependsOn!);
    }

    // ------------------------------------------------------------------ shared bodies in memory: WorkflowTests

    [Fact]
    [Trait("Case", "WF-FIRST-PROOF")]
    public async Task First_proof_charge_survives_a_crash_after_its_save_and_a_signal_completes_the_run()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        scripts.Scripts["order"] = async (_, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () =>
            {
                scripts.Hit("charge");
                return Task.FromResult("ch-42");
            });
            var approval = await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("ship", () =>
            {
                scripts.Hit("ship");
                return Task.CompletedTask;
            });
            return charge + ":" + approval.Value;
        };

        f.H.CrashAfter("charge"); // in place of the killed worker A
        var run = (await f.H.StartAsync(new SuiteWorkflow("order"), new WorkflowStartOptions { BusinessId = "order-42" })).RunId;
        await f.H.WaitUntilWaitingAsync(run, "approval");
        Assert.Equal((1, 0, 2), (scripts.Count("charge"), scripts.Count("ship"), scripts.Count("invoke:order")));

        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(run, "approval", "approved", "msg-1")).Disposition);
        var outcome = await f.H.ResultAsync<string>(run);
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ch-42:approved"), (outcome.Status, outcome.Value));
        Assert.Equal((1, 1), (scripts.Count("charge"), scripts.Count("ship")));
        Assert.Equal(["charge|succeeded|1", "ship|succeeded|1"], await Steps(f, run));
        Assert.Equal(["charge|1|succeeded", "ship|1|succeeded"], await Attempts(f, run));
        var read = await Read(f, run);
        Assert.Equal("event|approval|resolved", Assert.Single(read.Waits.Select(w => $"{w.Kind}|{w.EventName}|{w.State}")));
        Assert.Equal(1, read.Inbox.Count(m => m.ConsumedByWait is not null));
        Assert.False((await f.Client.StartAsync(new SuiteWorkflow("order"), new WorkflowStartOptions { BusinessId = "order-42" })).Created);
    }

    [Fact]
    [Trait("Case", "WF-SUSPEND")]
    public async Task Suspension_cases_catch_all_finally_and_parallel_bodies()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        scripts.Scripts["s"] = async (_, wf, _) =>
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

        var run = (await f.H.StartAsync(new SuiteWorkflow("s"))).RunId;
        await f.H.WaitUntilWaitingAsync(run, "go");
        Assert.Equal((1, 1, 0, 0), (scripts.Count("a"), scripts.Count("b"), scripts.Count("caught"), scripts.Count("finally")));
        Assert.Equal(2, (await Steps(f, run)).Count);

        await f.Client.SignalAsync(run, "go", "go!", "m1");
        Assert.Equal("a,b,go!", await Result(f, run));
        Assert.Equal((1, 1, 0, 1), (scripts.Count("a"), scripts.Count("b"), scripts.Count("caught"), scripts.Count("finally")));
    }

    [Fact]
    [Trait("Case", "WF12-UNKNOWN")]
    public async Task A_step_whose_commit_outcome_is_unknown_ends_the_activation_instead_of_running_its_body_again()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        scripts.Scripts["pay"] = async (_, wf, _) => await wf.StepAsync("pay", () =>
        {
            // A caller-transaction step whose commit reply and verification both failed (24 §15.3): the body may have committed.
            return scripts.Hit("pay") == 1
                ? throw new StoreOutcomeUnknownException("commit_outcome_unknown", Guid.NewGuid(), "WorkflowStep")
                : Task.FromResult("paid");
        });

        var run = (await f.H.StartAsync(new SuiteWorkflow("pay"))).RunId;
        Assert.Equal("paid", await Result(f, run));

        // No retry inside the activation: the activation ended, the next one replayed and ran the step as its first attempt.
        Assert.Equal((2, 2), (scripts.Count("pay"), scripts.Count("invoke:pay")));
        Assert.Equal(["pay|1|succeeded"], await Attempts(f, run));
    }

    [Fact]
    [Trait("Case", "WF-FENCE")]
    public async Task A_stale_attempt_cannot_save_a_step_or_park_after_another_attempt_claimed_the_run()
    {
        await using var f = Start();
        var run = (await f.Client.StartAsync(new SuiteWorkflow("never"))).RunId; // the client alone: nothing runs it
        var job = f.Store.Jobs.Single().JobId;
        var (stale, current) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.NotNull(await f.Store.ClaimAsync(run.Value, 1, null, job, stale, (_, _) => true, CancellationToken.None));
        Assert.NotNull(await f.Store.ClaimAsync(run.Value, 1, null, job, current, (_, _) => true, CancellationToken.None)); // lease-loss retake

        var step = new SavedStep("s1", 0, "step", "charge", null, 0, new byte[32], "succeeded", "1"u8.ToArray(), null, null, 1);
        StepAttempt[] attempts = [new(1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "succeeded", null)];
        var save = await Assert.ThrowsAsync<WorkflowException>(() =>
            f.Store.SaveStepAsync(run.Value, stale, "s1", step, attempts, new Dictionary<string, string>(), CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, save.Code);
        var park = await Assert.ThrowsAsync<WorkflowException>(() => f.Store.ParkAsync(run.Value, stale,
            [new WaitRecord("w1", "event", "go", null, "open", null)], new Dictionary<string, string>(), f.Services, CancellationToken.None));
        Assert.Equal(RunwickErrorCodes.WorkflowOwnershipLost, park.Code);
        Assert.Empty((await Read(f, run)).Steps);
        Assert.Empty((await Read(f, run)).Waits);

        await f.Store.SaveStepAsync(run.Value, current, "s1", step, attempts, new Dictionary<string, string>(), CancellationToken.None);
        Assert.Equal("running", State(f, run));
        Assert.Single((await Read(f, run)).Steps);
        Assert.Null(await f.Store.ClaimAsync(run.Value, 1, null, Guid.NewGuid(), Guid.NewGuid(), (_, _) => true, CancellationToken.None));
    }

    [Fact]
    [Trait("Case", "WF-SIGNAL-RACE")]
    public async Task A_signal_while_running_is_consumed_in_the_same_activation_and_a_duplicate_creates_nothing()
    {
        await using var f = Start();
        var scripts = f.Scripts;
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

        var running = (await f.H.StartAsync(new SuiteWorkflow("running"))).RunId;
        await Until(() => scripts.Count("hold") == 1, "step body running");
        Assert.Equal("running", State(f, running));
        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(running, "go", "early", "r-1")).Disposition);
        gate.SetResult();
        Assert.Equal("early", await Result(f, running));
        Assert.Equal((2, 1), (scripts.Count("invoke:running"), scripts.Count("hold"))); // one activation: the answered park replays in place
        Assert.DoesNotContain(await Waits(f, running), w => w.EndsWith("|open", StringComparison.Ordinal));

        var waiting = (await f.H.StartAsync(new SuiteWorkflow("waiting"))).RunId;
        await f.H.WaitUntilWaitingAsync(waiting, "go");
        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(waiting, "go", "first", "w-1")).Disposition);
        Assert.Equal(SignalDisposition.Duplicate, (await f.Client.SignalAsync(waiting, "go", "changed body", "w-1")).Disposition);
        Assert.Equal("first", await Result(f, waiting));
        Assert.Equal(2, scripts.Count("invoke:waiting"));
        Assert.Single((await Read(f, waiting)).Inbox);
        Assert.Equal(SignalDisposition.RunClosed, (await f.Client.SignalAsync(waiting, "go", "late", "w-2")).Disposition);
        await Assert.ThrowsAsync<WorkflowException>(() => f.Client.SignalAsync(new WorkflowRunId(Guid.NewGuid()), "go", "x", "u-1"));
    }

    [Fact]
    [Trait("Case", "WF-TIMER")]
    public async Task A_wait_times_out_and_an_early_event_leaves_a_stale_timer_that_finishes_as_a_no_op()
    {
        await using var f = Start();
        var scripts = f.Scripts;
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

        var timeout = (await f.H.StartAsync(new SuiteWorkflow("timeout"))).RunId;
        await f.H.WaitUntilWaitingAsync(timeout, "never");
        await f.H.AdvanceTimeAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("timed out", await Result(f, timeout));
        Assert.Equal(["event|timed_out"], await Waits(f, timeout));

        var early = (await f.H.StartAsync(new SuiteWorkflow("early"))).RunId;
        await f.H.WaitUntilWaitingAsync(early, "go");
        await f.Client.SignalAsync(early, "go", "on time", "e-1");
        await f.H.WaitUntilWaitingAsync(early, "pause");
        await f.H.AdvanceTimeAsync(TimeSpan.FromSeconds(4)); // the sleep's timer, then the stale go-timer as a no-op
        Assert.Equal("on time", await Result(f, early));
        Assert.Empty(f.Store.Jobs);
        Assert.Equal(["event|resolved", "sleep|resolved"], await Waits(f, early));
        Assert.Equal(3, scripts.Count("invoke:early")); // start, wake, sleep timer: the stale timer never ran the handler
    }

    [Fact]
    [Trait("Case", "WF-MISMATCH")]
    public async Task Renaming_a_step_between_activations_parks_in_needs_attention()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        var stepName = "reserve";
        scripts.Scripts["m"] = async (_, wf, _) =>
        {
            var name = stepName;
            await wf.StepAsync(name, () =>
            {
                scripts.Hit("body:" + name);
                return Task.FromResult(1);
            });
            return (await wf.WaitForEventAsync<string>("go")).Value!;
        };

        var run = (await f.H.StartAsync(new SuiteWorkflow("m"))).RunId;
        await f.H.WaitUntilWaitingAsync(run, "go");
        stepName = "reserve-renamed";
        await f.H.SendEventAsync(run, "go", "x", "m-1");
        await WaitState(f, run, "needs_attention");
        Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, (await f.Client.GetAsync(run))!.ErrorCode);
        Assert.Equal(0, scripts.Count("body:reserve-renamed"));
    }

    [Fact]
    [Trait("Case", "WF03")]
    public async Task Concurrent_identical_starts_make_one_run_and_a_changed_input_conflicts()
    {
        await using var f = Start();
        var starts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ =>
            Task.Run(() => f.Client.StartAsync(new SuiteWorkflow("idle", Note: "same"), new WorkflowStartOptions { BusinessId = "b-1" }))));
        Assert.Single(starts.Select(s => s.RunId).Distinct());
        Assert.Single(starts, s => s.Created);
        Assert.Single(f.Store.Jobs);

        var conflict = await Assert.ThrowsAsync<WorkflowException>(() =>
            f.Client.StartAsync(new SuiteWorkflow("idle", Note: "different"), new WorkflowStartOptions { BusinessId = "b-1" }));
        Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, conflict.Code);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Client.WaitForResultAsync<string>(starts[0].RunId, cts.Token));
        Assert.Equal("ready", State(f, starts[0].RunId));
    }

    sealed class Price<T>(SuiteScripts scripts) : IWorkflowStep<T, int>
    {
        public Task<StepResult<int>> RunAsync(T input, IStepContext context)
        {
            scripts.Hit("price");
            return Task.FromResult(scripts.Count("busy") > 0
                ? StepResult<int>.Retry("busy", TimeSpan.Zero)
                : StepResult<int>.Succeeded(42));
        }
    }

    [Fact]
    [Trait("Case", "WF04")]
    [Trait("Case", "WF27")]
    public async Task Reusable_input_is_bounded_before_admission_and_equal_JSON_cannot_change_contract()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        scripts.Scripts["price"] = async (_, wf, _) =>
        {
            try
            {
                await wf.StepAsync("price", new Price<string>(scripts), new string('x', 256 * 1024 - 1));
            }
            catch (WorkflowException e) when (e.Code == RunwickErrorCodes.WorkflowLimitExceeded)
            {
                scripts.Hit("oversize");
            }

            try
            {
                await wf.TryStepAsync("price", new Price<Type>(scripts), typeof(int));
            }
            catch (NotSupportedException)
            {
                scripts.Hit("unsupported");
            }

            var price = scripts.Count("changed") == 0
                ? await wf.StepAsync("price", new Price<int>(scripts), 7)
                : await wf.StepAsync("price", new Price<long>(scripts), 7L);
            await wf.WaitForEventAsync<string>("go");
            return $"{price}";
        };
        var run = (await f.H.StartAsync(new SuiteWorkflow("price"))).RunId;
        await WaitState(f, run, "waiting");
        Assert.Equal((1, 1, 1), (scripts.Count("oversize"), scripts.Count("unsupported"), scripts.Count("price")));
        Assert.Equal(0, Assert.Single((await Read(f, run)).Steps).Occurrence);
        scripts.Hit("changed");
        await f.Client.SignalAsync(run, "go", "go", "m1");
        await WaitState(f, run, "needs_attention");
        Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, (await Read(f, run)).Head.ErrorCode);
        Assert.Equal(1, scripts.Count("price"));
    }

    [Fact]
    [Trait("Case", "WF04")]
    public async Task Exhausting_a_reusable_step_parks_without_spending_another_invocation()
    {
        await using var f = Start(maxExecutions: 2);
        var scripts = f.Scripts;
        scripts.Hit("busy");
        scripts.Scripts["order"] = async (_, wf, _) =>
        {
            var price = await wf.StepAsync("price", new Price<int>(scripts), 7);
            return $"price {price}";
        };
        var run = (await f.H.StartAsync(new SuiteWorkflow("order"))).RunId;
        await WaitState(f, run, "needs_attention");
        Assert.Equal(RunwickErrorCodes.WorkflowStepRetriesExhausted, (await Read(f, run)).Head.ErrorCode);
        Assert.Equal((3, 1), (scripts.Count("price"), scripts.Count("invoke:order")));
        var failed = Assert.Single((await Read(f, run)).Steps);
        Assert.Equal(3, failed.Attempts);
        var control = f.Services.GetRequiredService<IWorkflowControl>();
        Applied(await control.SupplyResultAsync(await Cmd(f, run), failed.StepId, "19"), "result_supplied");
        Assert.Equal("price 19", await Result(f, run));
        Assert.Equal(3, scripts.Count("price"));
    }

    sealed class DelayedQuote(SuiteScripts scripts) : IWorkflowStep<Dictionary<string, int>, int>
    {
        public Task<StepResult<int>> RunAsync(Dictionary<string, int> input, IStepContext context)
        {
            scripts.Hit("real");
            return Task.FromResult(context.Attempt == 1
                ? StepResult<int>.Retry("busy", TimeSpan.FromMinutes(1))
                : StepResult<int>.Succeeded(input["units"] * input["price"]));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Case", "WF04")]
    [Trait("Case", "WF27")]
    public async Task A_reusable_step_binds_its_input_during_backoff_but_ignores_property_order(bool changed)
    {
        await using var f = Start();
        var quote = new DelayedQuote(f.Scripts);
        var input = new Dictionary<string, int> { ["units"] = 2, ["price"] = 7 };
        f.Scripts.Scripts["order"] = async (_, wf, _) =>
        {
            var price = await wf.StepAsync("quote", quote, input);
            var fake = await wf.TryStepAsync("discount", quote, input, "vip");
            return $"{price}:{fake.Error?.Code}";
        };
        f.H.FakeStep("discount", key => StepResult<int>.Failed(key!, "unavailable"));
        var run = (await f.H.StartAsync(new SuiteWorkflow("order"))).RunId;
        await WaitState(f, run, "waiting");
        Assert.Equal(["retry|open"], await Waits(f, run));
        input = new Dictionary<string, int> { ["price"] = 7, ["units"] = changed ? 3 : 2 };
        await f.H.AdvanceTimeAsync(TimeSpan.FromMinutes(2));
        if (changed)
        {
            await WaitState(f, run, "needs_attention");
            Assert.Equal(RunwickErrorCodes.WorkflowReplayMismatch, (await Read(f, run)).Head.ErrorCode);
            Assert.Equal(1, f.Scripts.Count("real"));
        }
        else
        {
            Assert.Equal("14:vip", await Result(f, run));
            Assert.Equal(2, f.Scripts.Count("real"));
            Assert.Equal(["discount|1|failed", "quote|1|retry", "quote|2|succeeded"], await Attempts(f, run));
        }
    }

    [Fact]
    [Trait("Case", "WF04")]
    public async Task Step_results_retries_and_failures_follow_the_attempt_budget()
    {
        await using var f = Start(maxExecutions: 2);
        var scripts = f.Scripts;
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
        scripts.Scripts["failed"] = async (_, wf, _) =>
        {
            await wf.StepAsync<int>("ship", () => throw new PermanentJobFailureException("shipment_rejected", "The carrier rejected the shipment."));
            return "unreachable";
        };
        scripts.Scripts["throws"] = (_, _, _) => throw new InvalidOperationException("orchestration bug");

        var mixed = (await f.H.StartAsync(new SuiteWorkflow("mixed"))).RunId;
        await f.H.AdvanceTimeAsync(TimeSpan.FromSeconds(5)); // the parked retry, then the sleep
        Assert.Equal("ok|done|card_declined", await Result(f, mixed));
        Assert.Equal(1, scripts.Count("declined"));
        Assert.Equal(["declined|1|failed", "flaky|1|exception", "flaky|2|exception", "flaky|3|succeeded", "later|1|retry", "later|2|succeeded"],
            await Attempts(f, mixed));
        Assert.Equal(["retry|resolved", "sleep|resolved"], await Waits(f, mixed));

        var unhandled = (await f.H.StartAsync(new SuiteWorkflow("unhandled"))).RunId;
        await WaitState(f, unhandled, "needs_attention");
        Assert.Equal((RunwickErrorCodes.WorkflowStepRetriesExhausted, 3), ((await Read(f, unhandled)).Head.ErrorCode, (await Read(f, unhandled)).Steps.Single().Attempts));

        var failed = (await f.H.StartAsync(new SuiteWorkflow("failed"))).RunId;
        await WaitState(f, failed, "needs_attention");
        Assert.Equal(("shipment_rejected", 1), ((await Read(f, failed)).Head.ErrorCode, (await Read(f, failed)).Steps.Single().Attempts));

        var throws = (await f.H.StartAsync(new SuiteWorkflow("throws"))).RunId;
        var outcome = await f.H.ResultAsync<string>(throws);
        Assert.Equal((WorkflowOutcomeStatus.Failed, RunwickErrorCodes.WorkflowHandlerFailed), (outcome.Status, outcome.Error!.Code));
        Assert.Equal(2, scripts.Count("invoke:throws"));
    }

    // ------------------------------------------------------------------ shared bodies in memory: WorkflowLifecycleTests

    static EventSpec Paid => EventSpec.For<string>("paid");

    static EventSpec Declined => EventSpec.For<string>("declined");

    [Fact]
    [Trait("Case", "WF36")]
    public async Task An_any_group_takes_the_earliest_accepted_member_once_and_retires_the_losers()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        scripts.Scripts["early"] = async (_, wf, _) =>
        {
            await wf.WaitForEventAsync<string>("go");
            var any = await wf.WaitForAnyAsync("payment", [Paid, Declined]);
            await wf.WaitForEventAsync<string>("finish");
            return any.Value!.Member.EventName + ":" + any.Value.Get<string>();
        };
        scripts.Scripts["live"] = async (_, wf, _) => (await wf.WaitForAnyAsync("payment", [Paid, Declined])).Value!.Member.EventName;
        scripts.Scripts["timeout"] = async (_, wf, _) =>
            (await wf.WaitForAnyAsync("payment", [Paid, Declined], TimeSpan.FromSeconds(1))).TimedOut ? "timed out" : "matched";

        var early = (await f.H.StartAsync(new SuiteWorkflow("early"))).RunId;
        await f.H.WaitUntilWaitingAsync(early, "go");
        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(early, "declined", "no", "d-1")).Disposition);
        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(early, "paid", "yes", "p-1")).Disposition);
        await f.H.SendEventAsync(early, "go", "", "g-1");
        await f.H.WaitUntilWaitingAsync(early, "finish");
        Assert.Equal(["any|resolved"], await Waits(f, early, "any"));
        var read = await Read(f, early);
        Assert.Equal(["declined|resolved|d-1", "paid|retired|"], [.. read.Waits.Where(w => w.Kind == "member")
            .Select(w => $"{w.EventName}|{w.State}|{MessageOf(read, w.WaitId)}").Order(StringComparer.Ordinal)]);
        Assert.Equal(SignalDisposition.Retired, (await f.Client.SignalAsync(early, "paid", "late", "p-2")).Disposition);
        Assert.Equal(["d-1|1", "g-1|1", "p-1|0"], [.. (await Read(f, early)).Inbox
            .Select(m => $"{m.MessageId}|{(m.ConsumedByWait is null ? 0 : 1)}").Order(StringComparer.Ordinal)]);
        await f.H.SendEventAsync(early, "finish", "", "f-1");
        Assert.Equal("declined:no", await Result(f, early));

        var live = (await f.H.StartAsync(new SuiteWorkflow("live"))).RunId;
        await f.H.WaitUntilWaitingAsync(live, "payment");
        await f.Client.SignalAsync(live, "paid", "yes", "p-1");
        await f.Client.SignalAsync(live, "declined", "no", "d-1");
        Assert.Equal("paid", await Result(f, live));
        Assert.Equal(2, scripts.Count("invoke:live")); // one continuation for the group

        var timeout = (await f.H.StartAsync(new SuiteWorkflow("timeout"))).RunId;
        await f.H.WaitUntilWaitingAsync(timeout, "payment");
        await f.H.AdvanceTimeAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("timed out", await Result(f, timeout));
        Assert.Equal(["any|timed_out", "member|retired", "member|retired"], await Waits(f, timeout));
    }

    static string MessageOf(WorkflowRunRead run, string waitId) => run.Inbox.FirstOrDefault(m => m.ConsumedByWait == waitId)?.MessageId ?? "";

    [Fact]
    [Trait("Case", "WF37")]
    public async Task An_all_group_records_partial_progress_without_waking_and_resolves_once()
    {
        await using var f = Start();
        var scripts = f.Scripts;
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

        var run = (await f.H.StartAsync(new SuiteWorkflow("docs"))).RunId;
        await f.H.WaitUntilWaitingAsync(run, "documents");
        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(run, "receipt", 7, "r-1")).Disposition);
        Assert.Equal(SignalDisposition.Duplicate, (await f.Client.SignalAsync(run, "receipt", 8, "r-1")).Disposition);
        Assert.Equal(SignalDisposition.Retired, (await f.Client.SignalAsync(run, "receipt", 9, "r-2")).Disposition);
        Assert.Equal("waiting", State(f, run));
        Assert.Equal(["invoice|open", "receipt|resolved"], [.. (await Read(f, run)).Waits.Where(w => w.Kind == "member")
            .Select(w => $"{w.EventName}|{w.State}").Order(StringComparer.Ordinal)]);
        await f.Client.SignalAsync(run, "invoice", "inv-1", "i-1");
        Assert.Equal("inv-1:7", await Result(f, run));
        Assert.Equal(2, scripts.Count("invoke:docs"));

        var partial = (await f.H.StartAsync(new SuiteWorkflow("partial"))).RunId;
        await f.H.WaitUntilWaitingAsync(partial, "documents");
        await f.Client.SignalAsync(partial, "invoice", "inv-2", "i-2");
        await f.H.AdvanceTimeAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("True:invoice", await Result(f, partial));
        Assert.Equal(["invoice|resolved", "receipt|retired"], [.. (await Read(f, partial)).Waits.Where(w => w.Kind == "member")
            .Select(w => $"{w.EventName}|{w.State}").Order(StringComparer.Ordinal)]);

        var invalid = (await f.H.StartAsync(new SuiteWorkflow("invalid"))).RunId;
        Assert.Equal("ok", await Result(f, invalid));
        Assert.Equal((1, 1), (scripts.Count("duplicate refused"), scripts.Count("cap refused")));
        Assert.Empty((await Read(f, invalid)).Waits);

        var changed = (await f.H.StartAsync(new SuiteWorkflow("changed"))).RunId;
        await f.H.WaitUntilWaitingAsync(changed, "documents");
        members = [EventSpec.For<string>("invoice"), EventSpec.For<int>("credit-note")];
        await f.H.AdvanceTimeAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(("needs_attention", RunwickErrorCodes.WorkflowReplayMismatch), (State(f, changed), (await Read(f, changed)).Head.ErrorCode));
    }

    [Fact]
    [Trait("Case", "WF38")]
    public async Task Fifo_reads_keep_order_a_timed_out_read_consumes_nothing_and_a_correlated_address_retires()
    {
        await using var f = Start();
        var scripts = f.Scripts;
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

        var stream = (await f.H.StartAsync(new SuiteWorkflow("stream"))).RunId;
        await f.H.WaitUntilWaitingAsync(stream, "tick");
        await f.H.AdvanceTimeAsync(TimeSpan.FromMilliseconds(500));
        await f.H.WaitUntilWaitingAsync(stream, "go");
        await f.Client.SignalAsync(stream, "tick", "a", "t-1");
        await f.Client.SignalAsync(stream, "tick", "b", "t-2");
        await f.Client.SignalAsync(stream, "go", "", "g-1");
        Assert.Equal("True|a|b", await Result(f, stream));
        var reads = await Read(f, stream);
        Assert.Equal(["read|resolved|t-1", "read|resolved|t-2", "read|timed_out|"], [.. reads.Waits.Where(w => w.Kind == "read")
            .Select(w => $"{w.Kind}|{w.State}|{MessageOf(reads, w.WaitId)}").Order(StringComparer.Ordinal)]);

        var reply = (await f.H.StartAsync(new SuiteWorkflow("reply"))).RunId;
        await f.H.WaitUntilWaitingAsync(reply, "reply");
        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(reply, "reply", "other", "x-1", correlationId: "req-2")).Disposition);
        Assert.Equal("waiting", State(f, reply));
        await f.H.SendEventAsync(reply, "reply", "mine", "x-2", correlationId: "req-1");
        await f.H.WaitUntilWaitingAsync(reply, "finish");
        Assert.Equal(SignalDisposition.Retired, (await f.Client.SignalAsync(reply, "reply", "again", "x-3", correlationId: "req-1")).Disposition);
        await f.Client.SignalAsync(reply, "finish", "", "f-1");
        Assert.Equal("mine", await Result(f, reply));
    }

    [Fact]
    [Trait("Case", "WF08")]
    public async Task Cancellation_runs_the_checkpointed_cleanup_once_and_a_running_handler_is_cancelled_after_its_body_drains()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        var release = new TaskCompletionSource();
        scripts.Scripts["parked"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult(scripts.Hit("charge")));
            await wf.WaitForEventAsync<string>("approval");
            return "approved";
        };
        scripts.Cleanups["parked"] = (wf, reason) => wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("refund:" + reason)));
        scripts.Scripts["running"] = async (_, wf, _) =>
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

        var parked = (await f.H.StartAsync(new SuiteWorkflow("parked"), new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(3) })).RunId;
        await f.H.WaitUntilWaitingAsync(parked, "approval");
        Assert.True(await f.Client.CancelAsync(parked));
        var outcome = await f.H.ResultAsync<string>(parked);
        Assert.Equal((WorkflowOutcomeStatus.Cancelled, RunwickErrorCodes.WorkflowCancelled), (outcome.Status, outcome.Error!.Code));
        Assert.Equal(("completed", 1, 1), ((await f.Client.GetAsync(parked))!.CleanupState, scripts.Count("charge"), scripts.Count("refund:Cancelled")));
        Assert.Equal(["cleanup|refund", "step|charge"], [.. (await Read(f, parked)).Steps.Select(s => s.Kind + "|" + s.Name).Order(StringComparer.Ordinal)]);
        Assert.False(await f.Client.CancelAsync(parked));
        Assert.Equal(SignalDisposition.RunClosed, (await f.Client.SignalAsync(parked, "approval", "late", "a-1")).Disposition);
        await f.H.AdvanceTimeAsync(TimeSpan.FromSeconds(3.5)); // the deadline job finds the run terminal
        Assert.Equal("cancelled", State(f, parked));

        var running = (await f.H.StartAsync(new SuiteWorkflow("running"))).RunId;
        await Until(() => scripts.Count("slow started") == 1, "slow body");
        Assert.True(await f.Client.CancelAsync(running));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.Equal("running", State(f, running));
        release.SetResult();
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await f.H.ResultAsync<string>(running)).Status);
        Assert.Equal((1, 0), (scripts.Count("slow"), scripts.Count("after")));
        Assert.Equal(["slow|succeeded|1"], await Steps(f, running));

        var exhausted = (await f.H.StartAsync(new SuiteWorkflow("exhausted"))).RunId;
        await f.H.WaitUntilWaitingAsync(exhausted, "never");
        await f.Client.CancelAsync(exhausted);
        var failed = await f.H.ResultAsync<string>(exhausted);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, failed.Status);
        Assert.Contains("Cleanup failed", failed.Error!.Message, StringComparison.Ordinal);
        var read = await Read(f, exhausted);
        Assert.Equal("failed", read.Head.CleanupState);
        Assert.StartsWith(RunwickErrorCodes.WorkflowStepRetriesExhausted, read.CleanupError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Case", "WF08-DEADLINE")]
    public async Task A_due_deadline_times_out_a_parked_a_running_and_a_needs_attention_run()
    {
        await using var f = Start();
        var scripts = f.Scripts;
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

        var options = new WorkflowStartOptions { Timeout = TimeSpan.FromSeconds(1.5) };
        var parked = (await f.H.StartAsync(new SuiteWorkflow("parked"), options)).RunId;
        await f.H.WaitUntilWaitingAsync(parked, "never");
        var attention = (await f.H.StartAsync(new SuiteWorkflow("attention"), options)).RunId;
        await WaitState(f, attention, "needs_attention");
        var running = (await f.H.StartAsync(new SuiteWorkflow("running"), options)).RunId;
        await WaitState(f, running, "running");

        // The running activation holds the harness's one slot: the clock still moves to its deadline, and its watcher latches it.
        await f.H.AdvanceTimeAsync(TimeSpan.FromSeconds(1.5));
        foreach (var run in new[] { parked, running, attention })
        {
            var outcome = await f.H.ResultAsync<string>(run);
            Assert.Equal((WorkflowOutcomeStatus.TimedOut, RunwickErrorCodes.WorkflowTimedOut), (outcome.Status, outcome.Error!.Code));
        }

        Assert.Equal(1, scripts.Count("notify:TimedOut"));
        Assert.Equal(1, scripts.Count("cleanup:running"));
    }

    [Fact]
    [Trait("Case", "WF09")]
    public async Task Child_jobs_and_workflows_run_while_the_parent_waits_and_finish_once()
    {
        await using var f = Start(maxExecutions: 2, more: r =>
        {
            r.AddJob<HarnessChildJob>();
            r.AddHandler<HarnessChildJob, HarnessChildJobHandler>();
        });
        var scripts = f.Scripts;
        scripts.Scripts["parent"] = async (_, wf, _) =>
        {
            await wf.RunJobAsync("receipt", new HarnessChildJob("ok"));
            var failed = await wf.TryRunJobAsync("label", new HarnessChildJob("bad"));
            var invoice = await wf.RunWorkflowAsync("invoice", new SuiteWorkflow("child", 41));
            var broken = await wf.TryRunWorkflowAsync("broken", new SuiteWorkflow("child-throws"));
            return $"{failed.Error!.Code}|{invoice}|{broken.Error!.Code}";
        };
        scripts.Scripts["child"] = async (input, wf, _) => (await wf.StepAsync("compute", () => Task.FromResult(input.N + 1))).ToString();
        scripts.Scripts["child-throws"] = (_, _, _) => throw new InvalidOperationException("child bug");
        scripts.Scripts["fan"] = async (_, wf, _) =>
        {
            var children = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => wf.RunWorkflowAsync("part-" + i, new SuiteWorkflow("child", i * 10))));
            return string.Join(",", children);
        };

        var parent = (await f.H.StartAsync(new SuiteWorkflow("parent"))).RunId;
        var outcome = await f.H.ResultAsync<string>(parent);
        Assert.Equal((WorkflowOutcomeStatus.Completed, $"{RunwickErrorCodes.WorkflowChildFailed}|42|{RunwickErrorCodes.WorkflowHandlerFailed}"),
            (outcome.Status, outcome.Value));
        Assert.Equal((1, 1), (scripts.Count("job:ok"), scripts.Count("invoke:child")));
        Assert.Equal(1, scripts.Count("job:bad")); // a permanent failure thrown before the handler returns its task is not retried
        Assert.Equal(["job|resolved", "job|resolved", "workflow|resolved", "workflow|resolved"],
            [.. (await Read(f, parent)).Waits.Where(w => w.ChildId is not null).Select(w => $"{w.Kind}|{w.State}").Order(StringComparer.Ordinal)]);
        Assert.Equal(["receipt", "label", "invoice", "broken"], f.H.Steps(parent));

        var fan = (await f.H.StartAsync(new SuiteWorkflow("fan"))).RunId;
        Assert.Equal("1,11,21", await Result(f, fan));
        Assert.Equal(3, (await Read(f, fan)).Waits.Count(w => w.Kind == "workflow"));
    }

    [Fact]
    [Trait("Case", "WF10-PATCH")]
    public async Task Patched_is_false_for_a_run_already_past_the_point_true_for_a_new_run_and_the_decision_repeats()
    {
        await using var f = Start();
        var scripts = f.Scripts;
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

        var old = (await f.H.StartAsync(new SuiteWorkflow("p"))).RunId;
        await f.H.WaitUntilWaitingAsync(old, "go");
        deployed = true;
        var fresh = (await f.H.StartAsync(new SuiteWorkflow("p"))).RunId;
        await f.H.WaitUntilWaitingAsync(fresh, "go");
        await f.Client.SignalAsync(old, "go", "", "g-1");
        await f.Client.SignalAsync(fresh, "go", "", "g-2");
        Assert.Equal("old", await Result(f, old));
        Assert.Equal("new", await Result(f, fresh));
        Assert.Equal(1, scripts.Count("fraud"));
        static string Patch(WorkflowRunRead r) => System.Text.Encoding.UTF8.GetString(r.Steps.Single(s => s.Kind == "patch").Result!);
        Assert.Equal(("false", "true"), (Patch(await Read(f, old)), Patch(await Read(f, fresh))));
    }

    [Fact]
    [Trait("Case", "WF10-CONTINUE")]
    public async Task Continue_as_new_links_both_runs_moves_the_binding_and_pending_messages_once_and_the_result_follows_the_chain()
    {
        await using var f = Start();
        f.Scripts.Scripts["loop"] = async (input, wf, _) =>
        {
            var tick = await wf.ReadEventAsync<string>("tick");
            if (input.N < 2)
            {
                await wf.ContinueAsNewAsync(new SuiteWorkflow("loop", input.N + 1));
            }

            return $"{input.N}:{tick.Value}";
        };

        // Through the client alone, nothing runs until the harness is asked for the result: the four messages are all early.
        var first = (await f.Client.StartAsync(new SuiteWorkflow("loop"), new WorkflowStartOptions { BusinessId = "order-7" })).RunId;
        foreach (var (body, id) in new[] { ("a", "t-1"), ("b", "t-2"), ("c", "t-3"), ("d", "t-4") })
        {
            await f.Client.SignalAsync(first, "tick", body, id);
        }

        Assert.Equal("2:c", await Result(f, first));
        var second = new WorkflowRunId(f.Store.Inspect(first.Value)!.Value.Successor!.Value);
        var last = new WorkflowRunId(f.Store.Inspect(second.Value)!.Value.Successor!.Value);
        Assert.Equal(("continued", "continued", "completed"), (State(f, first), State(f, second), State(f, last)));
        Assert.Equal((first.Value, 2), ((await Read(f, second)).Head.PredecessorRunId!.Value, (await Read(f, last)).Head.ChainDepth));
        Assert.Equal(last, (await f.Client.StartAsync(new SuiteWorkflow("loop"), new WorkflowStartOptions { BusinessId = "order-7" })).RunId);
        Assert.Equal(["t-4"], (await Read(f, last)).Inbox.Where(m => m.ConsumedByWait is null).Select(m => m.MessageId));
        Assert.Equal(SignalDisposition.Duplicate, (await f.Client.SignalAsync(last, "tick", "d again", "t-4")).Disposition);
        Assert.Equal(SignalDisposition.RunClosed, (await f.Client.SignalAsync(first, "tick", "e", "t-5")).Disposition);
        Assert.Equal(second, (await f.Client.GetAsync(first))!.SuccessorRunId);
    }

    // ------------------------------------------------------------------ shared bodies in memory: WorkflowControlTests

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
    public async Task Named_stop_expires_when_the_run_finishes_without_the_target()
    {
        await using var f = Start();
        var control = f.Services.GetRequiredService<IWorkflowControl>();
        f.Scripts.Scripts["skip"] = (_, _, _) => Task.FromResult("done");
        var run = (await f.Client.StartAsync(new SuiteWorkflow("skip"))).RunId;
        Applied(await control.StopBeforeAsync(await Cmd(f, run), "charge"), "stop_requested");
        Assert.Equal("done", await Result(f, run));
        Refused(await control.ResumeAsync(await Cmd(f, run)), StoreStatus.InvalidState, "workflow_not_paused");
        Refused(await control.PauseAsync(await Cmd(f, run)), StoreStatus.InvalidState, "workflow_run_closed");
    }

    [Fact]
    [Trait("Case", "WF35")]
    public async Task Pause_holds_a_signal_and_a_due_timer_and_resume_releases_each_once_with_receipt_replay()
    {
        await using var f = Start();
        var control = f.Services.GetRequiredService<IWorkflowControl>();
        f.Scripts.Scripts["pause"] = async (_, wf, _) =>
        {
            var go = await wf.WaitForEventAsync<string>("go");
            await wf.SleepAsync("nap", TimeSpan.FromMilliseconds(300));
            return go.Value!;
        };
        var run = (await f.H.StartAsync(new SuiteWorkflow("pause"))).RunId;
        await f.H.WaitUntilWaitingAsync(run, "go");

        var pause = await Cmd(f, run);
        Applied(await control.PauseAsync(pause), "paused");
        var replay = await control.PauseAsync(pause);
        Assert.True(replay is { Status: StoreStatus.Applied, Replayed: true }, replay.ToString());
        Refused(await control.PauseAsync(pause with { CommandId = Guid.CreateVersion7() }), StoreStatus.VersionConflict, "revision_conflict");

        Assert.Equal(SignalDisposition.Accepted, (await f.Client.SignalAsync(run, "go", "hi", "g-1")).Disposition);
        await f.H.AdvanceTimeAsync(TimeSpan.Zero);
        Assert.Equal(("ready", 0), (State(f, run), f.Store.Jobs.Count)); // held: ready with no activation
        Assert.Equal(1, f.Scripts.Count("invoke:pause"));

        Applied(await control.ResumeAsync(await Cmd(f, run)), "resumed");
        await f.H.WaitUntilWaitingAsync(run, "nap");
        Applied(await control.PauseAsync(await Cmd(f, run)), "paused");
        await f.H.AdvanceTimeAsync(TimeSpan.FromMilliseconds(300)); // the due timer fires while paused: its fact is held
        Assert.Equal(["event|resolved", "sleep|resolved"], await Waits(f, run));
        Assert.Equal(("ready", 0), (State(f, run), f.Store.Jobs.Count));
        var invocations = f.Scripts.Count("invoke:pause");
        Refused(await control.ResumeAsync((await Cmd(f, run)) with { ExpectedRevision = 1 }), StoreStatus.VersionConflict, "revision_conflict");
        Applied(await control.ResumeAsync(await Cmd(f, run)), "resumed");
        Assert.Equal("hi", await Result(f, run));
        Assert.Equal(invocations + 1, f.Scripts.Count("invoke:pause"));
        Refused(await control.PauseAsync(await Cmd(f, run)), StoreStatus.InvalidState, "workflow_run_closed");
    }

    [Fact]
    [Trait("Case", "WF-B3-RETRY")]
    public async Task Retry_gives_a_fresh_budget_with_the_same_key_and_supplied_results_are_typed()
    {
        await using var f = Start();
        var control = f.Services.GetRequiredService<IWorkflowControl>();
        var scripts = f.Scripts;
        var tries = new ConcurrentQueue<int>();
        var keys = new ConcurrentQueue<string>();
        scripts.Scripts["flaky"] = async (_, wf, _) => await wf.StepAsync("charge", s =>
        {
            keys.Enqueue(s.IdempotencyKey);
            tries.Enqueue(s.Attempt);
            return scripts.Hit("charge") <= 3 ? throw new InvalidOperationException("down") : Task.FromResult("ok");
        });
        scripts.Scripts["supply"] = async (_, wf, _) =>
        {
            var quote = await wf.StepAsync<int>("quote", () => throw new PermanentJobFailureException("no_quote", "no quote"));
            await wf.StepAsync("notify", () => throw new PermanentJobFailureException("no_mail", "no mail"));
            return "quote " + quote;
        };

        var run = (await f.H.StartAsync(new SuiteWorkflow("flaky"))).RunId;
        await WaitState(f, run, "needs_attention");
        Assert.Equal("workflow_step_retries_exhausted", (await Read(f, run)).Head.ErrorCode);
        var charge = (await Read(f, run)).Steps.Single().StepId;
        Refused(await control.RetryStepAsync(await Cmd(f, run), "nope"), StoreStatus.NotFound, "workflow_step_not_found");
        var retry = await Cmd(f, run);
        Applied(await control.RetryStepAsync(retry, charge), "retrying");
        Assert.True((await control.RetryStepAsync(retry, charge)).Replayed);
        Assert.Equal("ok", await Result(f, run));
        Assert.Equal([1, 2, 3, 4], tries.ToArray());
        Assert.Single(keys.Distinct());
        Assert.Equal(["charge|1|exception", "charge|2|exception", "charge|3|exception", "charge|4|succeeded"], await Attempts(f, run));
        Refused(await control.RetryStepAsync(await Cmd(f, run), charge), StoreStatus.InvalidState, "workflow_not_needs_attention");

        var other = (await f.H.StartAsync(new SuiteWorkflow("supply"))).RunId;
        await WaitState(f, other, "needs_attention");
        var quote = (await Read(f, other)).Steps.Single().StepId;
        Refused(await control.SupplyResultAsync(await Cmd(f, other), quote, "\"42\""), StoreStatus.InvalidRequest, "workflow_result_type_mismatch");
        Refused(await control.SupplyResultAsync(await Cmd(f, other), quote, "\"" + new string('x', 300_000) + "\""), StoreStatus.InvalidRequest,
            RunwickErrorCodes.WorkflowLimitExceeded);
        Applied(await control.SupplyResultAsync(await Cmd(f, other), quote, "42"), "result_supplied");
        await WaitState(f, other, "needs_attention");
        var notify = (await Read(f, other)).Steps.Single(s => s.Name == "notify").StepId;
        Applied(await control.SupplyResultAsync(await Cmd(f, other), notify, "null"), "result_supplied");
        Assert.Equal("quote 42", await Result(f, other));
        Assert.Equal(["notify|succeeded|null", "quote|succeeded|42"], [.. (await Read(f, other)).Steps
            .Select(s => $"{s.Name}|{s.State}|{System.Text.Encoding.UTF8.GetString(s.Result!)}").Order(StringComparer.Ordinal)]);
    }

    // ------------------------------------------------------------------ Astra review fixes (2026-12-12)

    [Fact]
    [Trait("Case", "WF08")]
    public async Task Cleanup_steps_use_the_harness_fakes_and_a_cleanup_that_continues_as_new_fails_once()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        scripts.Scripts["wait"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never")).Value!;
        scripts.Cleanups["wait"] = async (wf, _) =>
        {
            await wf.StepAsync("refund", () => Task.FromResult(scripts.Hit("real refund")));
            await wf.WaitForEventAsync<string>("refund-confirmed");
        };
        f.H.FakeStep("refund", _ => scripts.Hit("fake refund"));
        var run = (await f.H.StartAsync(new SuiteWorkflow("wait"))).RunId;
        await f.H.WaitUntilWaitingAsync(run, "never");
        await f.H.CancelAsync(run);
        await f.H.WaitUntilWaitingAsync(run, "refund-confirmed"); // the cleanup's wait is named in the harness too
        Assert.Equal((1, 0), (scripts.Count("fake refund"), scripts.Count("real refund")));

        scripts.Scripts["loop"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never")).Value!;
        scripts.Cleanups["loop"] = (wf, _) => wf.ContinueAsNewAsync(new SuiteWorkflow("loop"));
        var loop = (await f.H.StartAsync(new SuiteWorkflow("loop"))).RunId;
        await f.H.WaitUntilWaitingAsync(loop, "never");
        await f.H.CancelAsync(loop);
        Assert.Equal(WorkflowOutcomeStatus.Cancelled, (await f.H.ResultAsync<string>(loop)).Status);
        Assert.Equal(("failed", 1), ((await f.Client.GetAsync(loop))!.CleanupState, scripts.Count("cleanup:loop")));
    }

    [Fact]
    [Trait("Case", "WF04")]
    public async Task A_permanent_failure_thrown_by_the_handler_fails_the_run_without_more_executions()
    {
        await using var f = Start(maxExecutions: 3);
        f.Scripts.Scripts["broken"] = (_, _, _) => throw new PermanentJobFailureException("bad_input", "The order is malformed.");
        var run = (await f.H.StartAsync(new SuiteWorkflow("broken"))).RunId;
        var outcome = await f.H.ResultAsync<string>(run);
        Assert.Equal((WorkflowOutcomeStatus.Failed, "bad_input"), (outcome.Status, outcome.Error!.Code));
        Assert.Equal(1, f.Scripts.Count("invoke:broken"));
    }

    [Fact]
    [Trait("Case", "WF03")]
    public async Task A_start_under_the_same_business_id_with_another_timeout_conflicts()
    {
        await using var f = Start();
        await f.Client.StartAsync(new SuiteWorkflow("idle"), new WorkflowStartOptions { BusinessId = "t-1", Timeout = TimeSpan.FromHours(1) });
        Assert.False((await f.Client.StartAsync(new SuiteWorkflow("idle"), new WorkflowStartOptions { BusinessId = "t-1", Timeout = TimeSpan.FromHours(1) })).Created);
        var conflict = await Assert.ThrowsAsync<WorkflowException>(() =>
            f.Client.StartAsync(new SuiteWorkflow("idle"), new WorkflowStartOptions { BusinessId = "t-1", Timeout = TimeSpan.FromHours(2) }));
        Assert.Equal(RunwickErrorCodes.WorkflowStartConflict, conflict.Code);
    }

    [Fact]
    [Trait("Case", "WF09")]
    public async Task A_child_given_an_older_versions_input_runs_the_newest_version()
    {
        await using var f = Start(more: r =>
        {
            r.AddWorkflow<HarnessVersionedV1, HarnessVersionedHandler>();
            r.AddWorkflow<HarnessVersionedV2, HarnessVersionedHandler>();
        });
        f.Scripts.Scripts["parent"] = (_, wf, _) => wf.RunWorkflowAsync("child", new HarnessVersionedV1("x"));
        var run = (await f.H.StartAsync(new SuiteWorkflow("parent"))).RunId;
        Assert.Equal("v2:x", await Result(f, run));
    }

    [Fact]
    [Trait("Case", "WF08-DEADLINE")]
    public async Task An_activation_claimed_after_the_deadline_runs_the_cleanup_and_no_new_effect()
    {
        await using var f = Start();
        var scripts = f.Scripts;
        scripts.Scripts["late"] = async (_, wf, _) =>
        {
            var go = await wf.WaitForEventAsync<string>("go");
            await wf.StepAsync("ship", () => Task.FromResult(scripts.Hit("ship")));
            return go.Value!;
        };
        var run = (await f.H.StartAsync(new SuiteWorkflow("late"), new WorkflowStartOptions { Timeout = TimeSpan.FromHours(1) })).RunId;
        await f.H.WaitUntilWaitingAsync(run, "go");

        // The deadline passes with no timer run yet; the signal's activation is the first to see the run past it.
        f.H.Clock.Set(f.H.Now + TimeSpan.FromHours(2));
        await f.Client.SignalAsync(run, "go", "now", "g-1");
        var outcome = await f.H.ResultAsync<string>(run);
        Assert.Equal(WorkflowOutcomeStatus.TimedOut, outcome.Status);
        Assert.Equal((0, 1), (scripts.Count("ship"), scripts.Count("cleanup:late")));
    }
}
