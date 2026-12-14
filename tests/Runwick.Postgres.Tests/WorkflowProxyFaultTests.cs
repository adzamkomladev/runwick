using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Proxy;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Postgres.Tests;

/// <summary>
/// WF11 on PostgreSQL with a real lost reply (B8 coverage batch 1): the PgFaultProxy forwards the COMMIT of a workflow start, a signal
/// and an operator control, waits for the server to finish it, and closes the client's socket before the reply arrives. The same
/// command again returns the original outcome and applies nothing twice. (The store-neutral WF11 theory covers every transition
/// through the fault injector; this one is the wire-level loss.)
/// </summary>
[Trait("Category", "Fault")]
[Trait("Item", "WF-B8-CRASH")]
public sealed class WorkflowProxyFaultTests
{
    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    static readonly ControlActor Operator = new("ops@example.test", "Operator", "test", "test reason");

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Case", "WF11")]
    public async Task A_lost_checkpoint_commit_reply_does_not_fault_the_invocation_or_save_the_checkpoint_twice()
    {
        await using var f = await DriverFixture.StartAsync("wf_ckpt_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Postgres, StoreProfile.DirectPrimaryViaProxy);
        var scripts = new SuiteScripts();
        // Claim a real lease without starting background services. No worker poll,
        // heartbeat or cancellation watcher can take the drop intended for the save.
        await using var worker = WorkflowSuite.Host(f, scripts, maxExecutions: 1);
        var store = worker.Services.GetRequiredService<IWorkflowStore>();
        var run = (await WorkflowSuite.Client(worker).StartAsync(new SuiteWorkflow("checkpoint"), ct: Ct)).RunId;
        var lease = await WorkflowLeases.TakeActivationAsync(await f.OpenClient(), worker, TimeSpan.FromSeconds(60));
        var snapshot = await store.ClaimAsync(run.Value, 1, null, lease.Handle.JobId, lease.Handle.AttemptId, (_, _) => true, Ct);
        Assert.NotNull(snapshot);
        var revision = (await store.GetAsync(run.Value, Ct))!.Revision;
        var context = new WorkflowContext(snapshot, store, lease.Handle.AttemptId, TimeProvider.System, Ct);
        var dropped = f.Proxy!.ArmCommitReplyDrop(1, PgFaultProxy.Role("work", "worker"));
        var outcome = await context.RunAsync(async (wf, _) =>
        {
            var value = await wf.StepAsync("charge", () =>
            {
                scripts.Hit("charge");
                return Task.FromResult("charged");
            });
            return await wf.StepAsync("ship", () =>
            {
                scripts.Hit("ship");
                return Task.FromResult(value + ":shipped");
            });
        }).WaitAsync(Long, Ct);
        await dropped.WaitAsync(Long, Ct);
        Assert.Equal(["COMMIT"], f.Proxy!.DroppedCommitTags);
        Assert.True(outcome.Kind == InvocationKind.Completed, outcome.Error?.ToString());
        Assert.Equal("charged:shipped", outcome.Result);
        Assert.Equal((1, 1), (scripts.Count("charge"), scripts.Count("ship")));
        Assert.Equal(revision + 2, (await store.GetAsync(run.Value, Ct))!.Revision);
        Assert.Equal(2, (await store.ReadRunAsync(run.Value, Ct))!.Attempts.Count);
    }

    [Fact]
    [Trait("Case", "WF11")]
    public async Task A_start_a_signal_and_a_pause_whose_commit_reply_is_lost_on_the_wire_resolve_to_one_decision()
    {
        await using var f = await DriverFixture.StartAsync("wf_proxy_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Postgres, StoreProfile.DirectPrimaryViaProxy);
        var scripts = new SuiteScripts();
        scripts.Scripts["order"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () =>
            {
                scripts.Hit("charge-" + input.N);
                return Task.FromResult("ch");
            });
            var approval = await wf.WaitForEventAsync<string>("approval");
            return charge + ":" + approval.Value;
        };
        await using var w = WorkflowSuite.Host(f, scripts, "worker");
        await w.StartAsync();
        await using var c = WorkflowSuite.Host(f, scripts, "client"); // never started: its calls are the only ones on rw:client:*
        var client = WorkflowSuite.Client(c);
        var store = c.Services.GetRequiredService<IWorkflowStore>();
        var control = c.Services.GetRequiredService<IWorkflowControl>();
        // Warm-up: the client's handshake, pools and store ID are read before any reply is cut (a refused control writes nothing).
        var warm = await client.StartAsync(new SuiteWorkflow("order", 0), ct: Ct);
        Assert.NotEqual(StoreStatus.Applied, (await control.PauseAsync(new WorkflowCommand(Guid.CreateVersion7(), warm.RunId.Value, 0, Operator, 1), Ct)).Status);
        var onClient = PgFaultProxy.Role("work", "client");

        // Start: the run and its activation commit; the reply is cut; the same start finds the run.
        var input = new SuiteWorkflow("order", 1);
        var options = new WorkflowStartOptions { BusinessId = "proxy-1" };
        var dropped = f.Proxy!.ArmCommitReplyDrop(1, onClient);
        await Assert.ThrowsAnyAsync<Exception>(() => client.StartAsync(input, options, Ct));
        await dropped.WaitAsync(Long, Ct);
        var start = await client.StartAsync(input, options, Ct);
        Assert.False(start.Created);
        var run = start.RunId;
        await WorkerHost.WaitUntil(() => store.GetAsync(run.Value, Ct).GetAwaiter().GetResult()?.State == "waiting", Long, "waiting");

        // Pause: the receipt and history commit; the reply is cut; the same command replays it.
        var row = (await store.GetAsync(run.Value, Ct))!;
        var pause = new WorkflowCommand(Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation);
        dropped = f.Proxy.ArmCommitReplyDrop(1, onClient);
        StoreReply<WorkflowControlResult>? first = null;
        try
        {
            first = await control.PauseAsync(pause, Ct); // the store may resolve the unknown outcome itself from the receipt
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
        }

        await dropped.WaitAsync(Long, Ct);
        var replay = await control.PauseAsync(pause, Ct);
        Assert.True(replay is { Status: StoreStatus.Applied, Replayed: true }, replay.ToString());
        Assert.True(first is null or { Status: StoreStatus.Applied }, first?.ToString());
        row = (await store.GetAsync(run.Value, Ct))!;
        var resume = await control.ResumeAsync(new WorkflowCommand(Guid.CreateVersion7(), run.Value, row.Revision, Operator, row.Generation), Ct);
        Assert.Equal(StoreStatus.Applied, resume.Status);
        await WorkerHost.WaitUntil(() => store.GetAsync(run.Value, Ct).GetAwaiter().GetResult()?.State == "waiting", Long, "waiting again");

        // Signal: the message and the wake commit; the reply is cut; the same message ID is a duplicate.
        dropped = f.Proxy.ArmCommitReplyDrop(1, onClient);
        await Assert.ThrowsAnyAsync<Exception>(() => client.SignalAsync(run, "approval", "yes", "m-1", ct: Ct));
        await dropped.WaitAsync(Long, Ct);
        Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(run, "approval", "yes", "m-1", ct: Ct)).Disposition);

        var outcome = await client.WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct);
        Assert.Equal((WorkflowOutcomeStatus.Completed, "ch:yes"), (outcome.Status, outcome.Value));
        Assert.Equal(1, scripts.Count("charge-1"));
        var read = (await store.ReadRunAsync(run.Value, Ct))!;
        Assert.Single(read.Inbox);
        Assert.Equal(2, read.History.Count); // one pause, one resume
        Assert.Equal(3, f.Proxy.CommitRepliesDropped);
    }
}
