using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Workflows;
using static Runwick.Harness.Store.WorkflowSql;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

/// <summary>
/// The step and wait data the engine's replay checks read back on every store (24 §2.4, §2.5): a parked retry's due time saved with its
/// tries, a compensatable step's pending row and its replacement, and a wait's semantic digest. Each write is followed by a fresh load,
/// as after a worker crash.
/// </summary>
public abstract class WorkflowStoreDataTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    async Task<Guid> ActivationJob(DriverFixture f, WorkflowRunId run) => Guid.Parse(Kind == StoreKind.Redis
        ? (await Probe(f).RunFieldAsync(run, "activation_job"))!
        : (await TextAsync(f, "SELECT activation_job::text FROM runwick.wf_runs WHERE run_id = @r", ("r", run.Value))).Single());

    [Fact]
    [Trait("Case", "WF-REPLAY-DATA")]
    public async Task A_retry_due_time_a_pending_step_and_a_wait_digest_survive_a_reload()
    {
        await using var f = await Start("wf_data");
        await using var w = Host(f, new SuiteScripts());
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2)); // a real, leased attempt (24 §2.3)
        Assert.Equal(await ActivationJob(f, run), taken.Handle.JobId);
        var attempt = taken.Handle.AttemptId;
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, taken.Handle.JobId, attempt, (_, _) => true, CancellationToken.None));
        var none = new Dictionary<string, string>();
        var now = DateTimeOffset.UtcNow;

        // The tries before a parked retry, saved with the retry's due time in the same write (the park never happens: a crash).
        var due = WorkflowValues.CeilMs(now.AddHours(1));
        var retryDigest = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray(); // owner and step intent
        var retry = new WaitRecord("r1", "retry", null, due, "open", null) { DependsOn = ["s0"], Digest = retryDigest };
        await store.SaveStepAsync(run.Value, attempt, "s1", null, [new(1, now, now, "retry", null)], none, CancellationToken.None, retry);

        // A compensatable step saved as pending before its body, then replaced by its result.
        var pending = new SavedStep("s2", 1, "step", "charge", null, 0, new byte[32], "pending", null, null, null, 0) { DependsOn = [] };
        await store.SaveStepAsync(run.Value, attempt, "s2", pending, [], none, CancellationToken.None);
        var reloaded = await store.LoadAsync(run.Value, attempt, CancellationToken.None);
        Assert.Equal("pending", reloaded.Steps.Single(s => s.StepId == "s2").State);
        await store.SaveStepAsync(run.Value, attempt, "s2", pending with { State = "succeeded", Result = "1"u8.ToArray(), Attempts = 1 },
            [new(1, now, now, "succeeded", null)], none, CancellationToken.None);

        // A wait resolved in the invocation is saved with its digest.
        var digest = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        await store.ResolveWaitAsync(run.Value, attempt, [new WaitRecord("w1", "sleep", "nap", now, "resolved", null) { Digest = digest }],
            CancellationToken.None);

        var loaded = await store.LoadAsync(run.Value, attempt, CancellationToken.None);
        var savedRetry = loaded.Waits.Single(x => x.WaitId == "r1");
        Assert.Equal(("retry", "open", (DateTimeOffset?)due), (savedRetry.Kind, savedRetry.State, savedRetry.DueAt));
        Assert.Equal(["s0"], savedRetry.DependsOn!);
        Assert.Equal(retryDigest, savedRetry.Digest);
        Assert.Equal(1, loaded.AttemptCounts["s1"]);
        Assert.Equal(("succeeded", 1), loaded.Steps.Single(s => s.StepId == "s2") is var s2 ? (s2.State, s2.Attempts) : default);
        Assert.Equal(digest, loaded.Waits.Single(x => x.WaitId == "w1").Digest);
    }

    [Fact]
    [Trait("Case", "WF-ATTRIBUTE-ORDER")]
    public async Task An_older_attribute_snapshot_saved_last_never_replaces_a_newer_one()
    {
        await using var f = await Start("wf_attr_order");
        await using var w = Host(f, new SuiteScripts());
        var run = (await Client(w).StartAsync(new SuiteWorkflow("never"))).RunId;
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var taken = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), w, TimeSpan.FromMinutes(2));
        Assert.NotNull(await store.ClaimAsync(run.Value, 1, null, taken.Handle.JobId, taken.Handle.AttemptId, (_, _) => true, CancellationToken.None));
        await AttributeOrder.SnapshotsKeepTheirOrderAsync(store, run.Value, taken.Handle.AttemptId);
    }
}
