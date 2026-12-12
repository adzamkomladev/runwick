using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Registration;
using Runwick.Workflows;

namespace Runwick.Core.Tests;

[WorkflowName("test.suspension")]
public sealed record SuspensionWorkflow(string Id) : IWorkflow<string>;

public sealed class SuspensionHandler : IWorkflowHandler<SuspensionWorkflow, string>
{
    public Task<string> RunAsync(SuspensionWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult(input.Id);
}

/// <summary>Suspension rules of 24 §2.1 against an in-memory store: nothing is thrown into user code and bodies drain before parking.</summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B1")]
public sealed class WorkflowSuspensionTests
{
    sealed class MemoryStore : IWorkflowStore
    {
        public List<(string StepId, SavedStep? Step, IReadOnlyList<StepAttempt> Attempts)> Saved { get; } = [];

        public List<(WaitRecord Wait, long? Seq)> Resolved { get; } = [];

        public Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
            IReadOnlyDictionary<string, string> attributes, CancellationToken ct)
        {
            lock (Saved)
            {
                Saved.Add((stepId, step, attempts));
            }

            return Task.CompletedTask;
        }

        public Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct)
        {
            Resolved.AddRange(waits.Select(w => (w, w.Seq)));
            return Task.CompletedTask;
        }

        public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct) => throw new NotSupportedException();

        public Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
            Func<string, int, bool> supported, CancellationToken ct) => throw new NotSupportedException();

        public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
            IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false) => throw new NotSupportedException();

        public Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
            IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct, string? cleanupState = null,
            string? cleanupError = null) => throw new NotSupportedException();

        public Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes,
            IServiceProvider attemptScope, CancellationToken ct) => throw new NotSupportedException();

        public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RepairAsync(int page, CancellationToken ct) => throw new NotSupportedException();

        public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Runwick.Protocol.StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, CancellationToken ct) => throw new NotSupportedException();

        public Task EndCompensationAsync(Guid runId, Guid attemptId, string? error, IReadOnlyDictionary<string, string> attributes,
            IServiceProvider scope, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> FindByAttributesAsync(IReadOnlyDictionary<string, string> attributes, IReadOnlyList<string>? queues, int limit,
            CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<(int Bucket, string State, long Runs)>> CountBucketsAsync(WorkflowRunFilter filter, TimeSpan bucket, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Guid?> FindByBusinessIdAsync(string name, string businessId, CancellationToken ct) => throw new NotSupportedException();

        public Task<WorkflowSample> SampleAsync(TimeSpan overdueAfter, CancellationToken ct) => throw new NotSupportedException();

        public Task<string> AuditDisclosureAsync(Guid commandId, Guid runId, string operation, string target, Runwick.Protocol.ControlActor actor, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    static readonly Guid Run = Guid.NewGuid();

    static RunSnapshot Snapshot(IReadOnlyList<WaitRecord>? waits = null, IReadOnlyList<InboxMessage>? inbox = null, IReadOnlyList<SavedStep>? steps = null) =>
        new(Run, "test.suspension", 1, [], steps ?? [], new Dictionary<string, int>(), waits ?? [], inbox ?? []);

    static Task<InvocationOutcome> Invoke(RunSnapshot run, MemoryStore store, Func<IWorkflowContext, Task<string>> handler) =>
        new WorkflowContext(run, store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None)
            .RunAsync(async (wf, _) => await handler(wf));

    static string ApprovalWaitId => WorkflowValues.Id("event", "approval", null, 0);

    static byte[] Json(string value) => JsonSerializer.SerializeToUtf8Bytes(value);

    [Fact]
    public async Task A_catch_all_around_a_wait_cannot_swallow_the_suspension()
    {
        var store = new MemoryStore();
        var caught = false;
        var outcome = await Invoke(Snapshot(), store, async wf =>
        {
            try
            {
                await wf.WaitForEventAsync<string>("approval");
            }
#pragma warning disable CA1031 // The point of the test: user code catching everything.
            catch (Exception)
#pragma warning restore CA1031
            {
                caught = true;
            }

            return "finished";
        });

        Assert.Equal(InvocationKind.Park, outcome.Kind);
        Assert.False(caught);
        var wait = Assert.Single(outcome.Waits);
        Assert.Equal(("event", "approval", "open", (DateTimeOffset?)null), (wait.Kind, wait.EventName, wait.State, wait.DueAt));
    }

    [Fact]
    public async Task A_finally_after_a_suspended_wait_does_not_run_in_that_invocation()
    {
        var store = new MemoryStore();
        var finallyRan = false;
        var outcome = await Invoke(Snapshot(), store, async wf =>
        {
            try
            {
                await wf.WaitForEventAsync<string>("approval", TimeSpan.FromMinutes(5));
            }
            finally
            {
                finallyRan = true;
            }

            return "finished";
        });

        Assert.Equal(InvocationKind.Park, outcome.Kind);
        Assert.False(finallyRan);
        Assert.NotNull(Assert.Single(outcome.Waits).DueAt);
    }

    [Fact]
    public async Task Parallel_bodies_drain_and_save_before_a_sibling_wait_parks()
    {
        var store = new MemoryStore();
        var gateA = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateB = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocation = Invoke(Snapshot(), store, async wf =>
        {
            var results = await Task.WhenAll(
                wf.StepAsync("a", () => gateA.Task),
                wf.StepAsync("b", () => gateB.Task),
                wf.WaitForEventAsync<string>("approval").ContinueWith(t => t.Result.Value!.Length, TaskScheduler.Default));
            return string.Join(",", results);
        });

        await Task.Delay(100);
        Assert.False(invocation.IsCompleted); // the latch is set, but two bodies are still running
        gateA.SetResult(1);
        await Task.Delay(50);
        Assert.False(invocation.IsCompleted);
        gateB.SetResult(2);
        var outcome = await invocation.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(InvocationKind.Park, outcome.Kind);
        Assert.Equal("approval", Assert.Single(outcome.Waits).EventName);
        Assert.Equal(["a", "b"], store.Saved.Select(s => s.Step!.Name).Order());
        Assert.All(store.Saved, s => Assert.Equal(("succeeded", 1), (s.Step!.State, s.Attempts.Count)));
    }

    [Fact]
    public async Task Calls_after_the_latch_start_no_effect()
    {
        var store = new MemoryStore();
        var ran = false;
        var outcome = await Invoke(Snapshot(), store, async wf =>
        {
            _ = wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("late", () =>
            {
                ran = true;
                return Task.FromResult(1);
            });
            return "finished";
        });

        Assert.Equal(InvocationKind.Park, outcome.Kind);
        Assert.False(ran);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task An_event_already_in_the_inbox_completes_in_the_same_invocation()
    {
        var store = new MemoryStore();
        var invocations = 0;
        var outcome = await Invoke(Snapshot(inbox: [new InboxMessage(1, "approval", "m1", Json("yes"), null)]), store, async wf =>
        {
            invocations++;
            var e = await wf.WaitForEventAsync<string>("approval");
            return e.TimedOut ? "timeout" : e.Value!;
        });

        Assert.Equal((InvocationKind.Completed, "yes"), (outcome.Kind, (string?)outcome.Result));
        Assert.Equal(1, invocations);
        var (wait, seq) = Assert.Single(store.Resolved);
        Assert.Equal((ApprovalWaitId, "resolved", "m1", 1L), (wait.WaitId, wait.State, wait.MessageId, seq!.Value));
    }

    [Fact]
    public async Task A_delayed_event_parks_first_and_completes_on_the_next_activation()
    {
        var store = new MemoryStore();
        static async Task<string> Handler(IWorkflowContext wf)
        {
            var charged = await wf.StepAsync("charge", () => Task.FromResult("ch-1"));
            var e = await wf.WaitForEventAsync<string>("approval");
            return charged + ":" + e.Value;
        }

        var first = await Invoke(Snapshot(), store, Handler);
        Assert.Equal(InvocationKind.Park, first.Kind);
        var charge = Assert.Single(store.Saved).Step!;

        // What the next activation loads after the signal resolved the wait.
        var wait = first.Waits.Single() with { State = "resolved", MessageId = "m1" };
        var bodies = 0;
        var second = await Invoke(Snapshot([wait], [new InboxMessage(1, "approval", "m1", Json("ok"), wait.WaitId)], [charge]), store, async wf =>
        {
            var charged = await wf.StepAsync("charge", () =>
            {
                bodies++;
                return Task.FromResult("again");
            });
            var e = await wf.WaitForEventAsync<string>("approval");
            return charged + ":" + e.Value;
        });

        Assert.Equal((InvocationKind.Completed, "ch-1:ok"), (second.Kind, (string?)second.Result));
        Assert.Equal(0, bodies);
        Assert.Single(store.Saved);
    }
}
