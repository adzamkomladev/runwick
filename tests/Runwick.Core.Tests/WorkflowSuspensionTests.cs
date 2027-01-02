using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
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

        public List<WaitRecord> Retries { get; } = [];

        /// <summary>Runs before a save is recorded: a fault or a delay injected into the store.</summary>
        public Func<string, SavedStep?, Task>? OnSave { get; init; }

        /// <summary>A stop armed after the claim and first seen at a checkpoint.</summary>
        public string? StopAtCheckpoint { get; init; }

        public async Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
            IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null, long attributeSeq = 0, StepStop? stop = null)
        {
            if (OnSave is { } hook)
            {
                await hook(stepId, step);
            }

            lock (Saved)
            {
                Saved.Add((stepId, step, attempts));
                if (StopAtCheckpoint is not null)
                {
                    stop?.Observe(Saved.Count, StopAtCheckpoint);
                }

                if (retry is not null)
                {
                    Retries.Add(retry);
                }
            }
        }

        /// <summary>Pending rows retired because their body never started (24 §8).</summary>
        public List<string> Retired { get; } = [];

        public Task RetirePendingAsync(Guid runId, Guid attemptId, string stepId, CancellationToken ct)
        {
            lock (Saved)
            {
                Retired.Add(stepId);
            }

            return Task.CompletedTask;
        }

        /// <summary>Answers value reads (24 §2.2): the source and IDs asked for.</summary>
        public Func<string, IReadOnlyCollection<string>, Task<IReadOnlyDictionary<string, byte[]>>>? OnRead { get; init; }

        public ConcurrentQueue<(string Source, string[] Ids)> Reads { get; } = new();

        /// <summary>Runs before a resolution is recorded: a delay injected into the store.</summary>
        public Func<IReadOnlyList<WaitRecord>, Task>? OnResolve { get; init; }

        public async Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct)
        {
            if (OnResolve is { } hook)
            {
                await hook(waits).ConfigureAwait(false); // as a store does: the resolution completes off the handler's context
            }

            Resolved.AddRange(waits.Select(w => (w, w.Seq)));
        }

        public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct) => throw new NotSupportedException();

        public Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
            Func<string, int, bool> supported, CancellationToken ct) => throw new NotSupportedException();

        public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<string, byte[]>> ReadValuesAsync(Guid runId, Guid attemptId, string source, IReadOnlyCollection<string> ids,
            CancellationToken ct)
        {
            Reads.Enqueue((source, [.. ids]));
            return OnRead is { } read ? read(source, ids) : throw new NotSupportedException();
        }

        public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
            IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false, string? stopBefore = null) => throw new NotSupportedException();

        public Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
            IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct, string? cleanupState = null,
            string? cleanupError = null) => throw new NotSupportedException();

        public Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes,
            IServiceProvider attemptScope, CancellationToken ct) => throw new NotSupportedException();

        public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload,
            CancellationToken ct, string? waitId = null, long? expectedRevision = null, Func<string, bool>? accepts = null) => throw new NotSupportedException();

        public Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> RepairAsync(int page, CancellationToken ct) => throw new NotSupportedException();

        public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct) => throw new NotSupportedException();

        public Runwick.Protocol.StoreReply<WorkflowControlResult>? ControlReply { get; set; }

        public Task<Runwick.Protocol.StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct) =>
            ControlReply is { } reply ? Task.FromResult(reply) : throw new NotSupportedException();

        public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork, CancellationToken ct) => throw new NotSupportedException();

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

    /// <summary>What the next activation loads: every saved step of the store (the last save of each), and the given waits.</summary>
    static RunSnapshot Saved(MemoryStore store, IReadOnlyList<WaitRecord>? waits = null, IReadOnlyList<InboxMessage>? inbox = null,
        Func<SavedStep, bool>? keep = null) =>
        Snapshot(waits, inbox, [.. store.Saved.Where(s => s.Step is not null && (keep?.Invoke(s.Step) ?? true)).GroupBy(s => s.StepId).Select(g => g.Last().Step!)]);

    static string ApprovalWaitId => WorkflowValues.Id("event", "approval", null, 0);

    static byte[] Json(string value) => JsonSerializer.SerializeToUtf8Bytes(value);

    sealed record MutableJob(int[] Values) : IQueueJob;

    [Fact]
    public void Named_stop_observed_late_accounts_for_claimed_history_and_ignores_stale_targets()
    {
        var charge = new SavedStep("charge", 0, "step", "charge", null, 0, new byte[32], "succeeded", Json("paid"), null, null, 1);
        var stop = new StepStop(Snapshot(steps: [charge]));
        stop.Observe(7, "charge");
        Assert.Equal("charge", stop.Before("ship"));
        stop.Observe(9, null);
        stop.Observe(8, "charge");
        Assert.Null(stop.Before("ship"));
        stop.Observe(10, "future");
        Assert.Null(stop.Before("ship"));
        Assert.Equal("future", stop.Before("future"));
    }

    [Fact]
    public void Named_stop_seen_by_a_sibling_holds_the_next_body_before_the_target_has_saved()
    {
        var stop = new StepStop(Snapshot());
        Assert.Null(stop.Before("charge"));
        Assert.Null(stop.Before("pack"));
        // The pack checkpoint reports a new stop while charge is still in flight.
        stop.Observe(7, "charge");
        Assert.Equal("charge", stop.Before("ship"));
    }

    [Fact]
    public async Task Named_stop_seen_on_the_pending_write_retires_the_unstarted_effect()
    {
        var store = new MemoryStore { StopAtCheckpoint = "charge" };
        var entered = 0;
        var context = new WorkflowContext(Snapshot(), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensatable: ["charge"]);
        var outcome = await context.RunAsync(async (wf, _) => await wf.StepAsync("charge", () => Task.FromResult(++entered)));

        Assert.Equal(InvocationKind.Park, outcome.Kind);
        Assert.Equal("charge", outcome.StopBefore);
        Assert.Equal(0, entered);
        var pending = Assert.Single(store.Saved);
        Assert.Equal("pending", pending.Step!.State);
        Assert.Equal([pending.StepId], store.Retired);
    }

    [Fact]
    public void Named_stop_holds_queued_siblings_after_the_target_releases_its_body_slot()
    {
        var stop = new StepStop(Snapshot() with { StopBefore = "ship" });
        Assert.Null(stop.Before("pack"));
        Assert.Equal("ship", stop.Before("ship"));
        // The target parks without saving a result. The next queued body
        // must see the stop even before any running sibling checkpoints.
        Assert.Equal("ship", stop.Before("invoice"));
        stop.Observe(7, "ship");
        Assert.Equal("ship", stop.Before("notify"));
        stop.Observe(8, null);
        Assert.Null(stop.Before("invoice"));
    }

    [Fact]
    public async Task Named_stop_after_takeover_replays_the_completed_target_and_holds_the_next_body()
    {
        var store = new MemoryStore();
        var charged = 0;
        var shipped = 0;
        async Task<string> Order(IWorkflowContext wf)
        {
            await wf.StepAsync("charge", () => Task.FromResult(++charged));
            await wf.StepAsync("ship", () => Task.FromResult(++shipped));
            return "done";
        }

        // Recreate a crash just after charge committed, before the next body.
        var first = await Invoke(Snapshot() with { StopBefore = "ship" }, store, Order);
        Assert.Equal("ship", first.StopBefore);
        var recovered = await Invoke(Saved(store) with { StopBefore = "charge" }, store, Order);
        Assert.Equal(InvocationKind.Park, recovered.Kind);
        Assert.Equal("charge", recovered.StopBefore);
        Assert.Empty(recovered.Waits);
        Assert.Equal((1, 0), (charged, shipped));
        Assert.Equal(InvocationKind.Completed, (await Invoke(Saved(store), store, Order)).Kind);
        Assert.Equal((1, 1), (charged, shipped));
    }

    [Fact]
    public async Task Named_stop_drains_parallel_bodies_and_keeps_real_waits_without_a_synthetic_timer()
    {
        var store = new MemoryStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocation = Invoke(Snapshot() with { StopBefore = "ship" }, store, async wf =>
        {
            var sibling = wf.StepAsync("pack", async () =>
            {
                entered.TrySetResult();
                await release.Task;
                return 1;
            });
            await entered.Task;
            var ship = wf.StepAsync("ship", () => Task.FromResult(2));
            var approval = wf.WaitForEventAsync<string>("approval");
            await Task.WhenAll(sibling, approval, ship);
            return "done";
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(invocation.IsCompleted);
        release.SetResult();
        var parked = await invocation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ship", parked.StopBefore);
        Assert.Equal("pack", Assert.Single(store.Saved).Step!.Name);
        Assert.Equal(ApprovalWaitId, Assert.Single(parked.Waits).WaitId);
    }

    [Fact]
    public async Task A_child_job_uses_the_payload_that_was_hashed_even_if_the_parent_mutates_it_before_park()
    {
        var job = new MutableJob([7]);
        var parked = await Invoke(Snapshot(), new MemoryStore(), async wf =>
        {
            var pending = wf.RunJobAsync("send", job);
            job.Values[0] = 42;
            await pending;
            return "sent";
        });
        Assert.Equal(InvocationKind.Park, parked.Kind);
        Assert.Equal(7, Assert.IsType<MutableJob>(Assert.Single(parked.Waits).Child).Values[0]);
    }

    [Fact]
    [Trait("Case", "WF38")]
    public async Task Only_future_sleeps_round_up_to_the_next_store_millisecond()
    {
        var now = DateTimeOffset.UnixEpoch.AddTicks(5000);
        var context = new WorkflowContext(Snapshot(), new MemoryStore(), Guid.NewGuid(), new FakeTimeProvider(now), CancellationToken.None);
        var reachedFuture = false;
        var result = await context.RunAsync(async (wf, _) =>
        {
            await wf.SleepUntilAsync("past", now.AddTicks(-1));
            await wf.SleepUntilAsync("now", now);
            await wf.SleepAsync("zero", TimeSpan.Zero);
            reachedFuture = true;
            await wf.SleepUntilAsync("future", now.AddTicks(1));
            return "done";
        });

        Assert.True(reachedFuture);
        Assert.Equal(InvocationKind.Park, result.Kind);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMilliseconds(1), Assert.Single(result.Waits).DueAt);
    }

    [Fact]
    [Trait("Case", "WF06")]
    public async Task Zero_timeouts_consume_only_earlier_messages_without_parking_between_store_milliseconds()
    {
        var now = DateTimeOffset.UnixEpoch.AddTicks(5000);
        var run = Snapshot(inbox: [
            new(1, "stream", "first", Json("eligible"), null, AcceptedAt: now.AddTicks(-1)),
            new(2, "stream", "second", Json("equal"), null, AcceptedAt: now),
            new(3, "left", "third", Json("partial"), null, AcceptedAt: now.AddTicks(-1)),
            new(4, "right", "fourth", Json("late"), null, AcceptedAt: now),
        ]);
        var store = new MemoryStore();
        var context = new WorkflowContext(run, store, Guid.NewGuid(), new FakeTimeProvider(now), CancellationToken.None);
        var result = await context.RunAsync(async (wf, _) =>
        {
            Assert.Equal("eligible", (await wf.ReadEventAsync<string>("stream", TimeSpan.Zero)).Value);
            Assert.True((await wf.ReadEventAsync<string>("stream", TimeSpan.Zero)).TimedOut);
            Assert.Equal("equal", (await wf.ReadEventAsync<string>("stream")).Value);
            Assert.True((await wf.WaitForEventAsync<string>("empty", TimeSpan.Zero)).TimedOut);
            Assert.True((await wf.WaitForAnyAsync("either", [EventSpec.For<string>("missing")], TimeSpan.Zero)).TimedOut);
            var all = await wf.WaitForAllAsync("both", [EventSpec.For<string>("left"), EventSpec.For<string>("right")], TimeSpan.Zero);
            Assert.True(all.TimedOut);
            Assert.Equal("partial", Assert.Single(all.Value!.Matches).Get<string>());
            return "done";
        });

        Assert.Equal(InvocationKind.Completed, result.Kind);
        Assert.Equal(4, store.Resolved.Count(row => row.Wait.State == "timed_out"));
    }

    [Fact]
    public async Task Negative_event_timeouts_cannot_alias_an_unbounded_wait()
    {
        var timeout = TimeSpan.FromTicks(-1);
        var result = await Invoke(Snapshot(), new MemoryStore(), async wf =>
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => wf.WaitForEventAsync<int>("one", timeout));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => wf.WaitForAnyAsync("group", [EventSpec.For<int>("one")], timeout));
            return "done";
        });
        Assert.Equal(InvocationKind.Completed, result.Kind);
    }

    [Fact]
    public async Task A_patch_reserves_one_history_row_even_when_consulted_twice()
    {
        var run = Snapshot(steps: [.. Enumerable.Range(1, WorkflowValues.MaxStepsPerRun - 1).Select(i =>
            new SavedStep($"old-{i}", i, "patch", "old", null, 0, new byte[32], "succeeded", null, null, null, 0))]);
        var store = new MemoryStore();
        var result = await Invoke(run, store, wf =>
        {
            Assert.True(wf.Patched("current"));
            Assert.True(wf.Patched("current"));
            Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, Assert.Throws<WorkflowException>(() => wf.Patched("extra")).Code);
            return Task.FromResult("done");
        });
        Assert.Equal(InvocationKind.Completed, result.Kind);
        Assert.Equal("current", Assert.Single(store.Saved).Step!.Name);
    }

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

    // ------------------------------------------------------------------ Astra review fixes (2026-12-12)

    [Fact]
    public async Task A_handler_that_returns_after_a_wait_suspended_it_parks_instead_of_faulting()
    {
        var outcome = await Invoke(Snapshot(), new MemoryStore(), wf =>
        {
            _ = wf.WaitForEventAsync<string>("approval"); // a forgotten await: the handler still returns
            return Task.FromResult("returned");
        });

        Assert.Equal(InvocationKind.Park, outcome.Kind);
        Assert.Equal("approval", Assert.Single(outcome.Waits).EventName);
    }

    [Fact]
    public async Task A_throwing_callback_on_the_handler_context_faults_the_invocation_and_does_not_stop_the_pump()
    {
        var outcome = await Invoke(Snapshot(), new MemoryStore(), async wf =>
        {
            SynchronizationContext.Current!.Post(_ => throw new InvalidOperationException("bad callback"), null);
            await Task.Yield();
            return "after";
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(InvocationKind.Faulted, outcome.Kind);
        Assert.Equal("bad callback", outcome.Error!.Message);
    }

    [Fact]
    public async Task A_cancellation_registration_on_the_handler_context_runs_when_the_run_is_abandoned()
    {
        var store = new MemoryStore();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new WorkflowContext(Snapshot(), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None);
        var invocation = context.RunAsync(async (wf, ct) =>
        {
            using var registration = ct.Register(() => gate.TrySetResult(1), useSynchronizationContext: true);
            return await wf.StepAsync("hold", () =>
            {
                started.SetResult();
                return gate.Task; // released only by the registration
            });
        });

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        context.Abandon();
        var outcome = await invocation.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(InvocationKind.Abandoned, outcome.Kind);
        Assert.Equal("succeeded", Assert.Single(store.Saved).Step!.State); // the running body drained and was saved
    }

    [Fact]
    public async Task Queued_step_bodies_never_start_after_the_run_is_abandoned()
    {
        var store = new MemoryStore();
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var context = new WorkflowContext(Snapshot(), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None);
        var invocation = context.RunAsync(async (wf, _) =>
        {
            await Task.WhenAll(Enumerable.Range(0, WorkflowValues.MaxParallelBodies + 8).Select(i => wf.StepAsync("pay", () =>
            {
                Interlocked.Increment(ref starts);
                return gate.Task;
            }, key: i.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            return "paid";
        });

        for (var until = DateTime.UtcNow.AddSeconds(10); Volatile.Read(ref starts) < WorkflowValues.MaxParallelBodies; await Task.Delay(5))
        {
            Assert.True(DateTime.UtcNow < until, "bodies did not start");
        }

        context.Abandon();
        gate.SetResult(1);
        var outcome = await invocation.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(InvocationKind.Abandoned, outcome.Kind);
        Assert.Equal(WorkflowValues.MaxParallelBodies, starts); // the 8 queued behind the running ones never began
    }

    [Fact]
    public async Task Unchanged_parallel_branches_replay_without_a_mismatch_whatever_order_they_resume_in()
    {
        static async Task<string> Handler(IWorkflowContext wf)
        {
            async Task<int> Branch(string first, string second)
            {
                var x = await wf.StepAsync(first, async () =>
                {
                    await Task.Yield();
                    return 1;
                });
                return x + await wf.StepAsync(second, () => Task.FromResult(1));
            }

            var both = await Task.WhenAll(Branch("a", "c"), Branch("b", "d"));
            return both.Sum().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var live = new MemoryStore();
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(), live, Handler)).Kind);
        for (var i = 0; i < 500; i++)
        {
            // The crash came after a, b and c were saved, before d.
            var outcome = await Invoke(Saved(live, keep: s => s.Name != "d"), new MemoryStore(), Handler);
            Assert.True(outcome.Kind == InvocationKind.Completed, $"replay {i}: {outcome.Kind} {outcome.Message} "
                + string.Join("; ", live.Saved.Select(s => s.Step!.Name + "=" + s.StepId + "<-" + string.Join(",", s.Step.DependsOn!))));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reordered_recovery_does_not_restore_replaced_ancestors_or_cut_a_single_dependency(bool deferred)
    {
        var chain = Ids[..(WorkflowValues.MaxDependencies + 2)];
        var live = new MemoryStore();
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(), live, async wf =>
        {
            foreach (var key in chain)
            {
                await wf.StepAsync("part", () => Task.FromResult(1), key: key);
            }

            return "done";
        })).Kind);

        // The latest result already represents every earlier link. Handing
        // those links over afterwards must not turn a sequence into a wide join.
        var recovered = new MemoryStore { OnRead = From(live) };
        var outcome = await Invoke(deferred ? Deferred(live) : Saved(live), recovered, async wf =>
        {
            foreach (var key in chain.Reverse())
            {
                await wf.StepAsync<int>("part", () => throw new InvalidOperationException("repeated body"), key: key);
            }

            return await wf.StepAsync("publish", () => Task.FromResult("done"));
        });
        Assert.Equal(InvocationKind.Completed, outcome.Kind);
        Assert.Equal([live.Saved[^1].StepId], Assert.Single(recovered.Saved).Step!.DependsOn!);
    }

    [Fact]
    public async Task A_removed_saved_step_or_wait_is_a_replay_mismatch_and_no_new_effect_starts()
    {
        var live = new MemoryStore();
        var inbox = new InboxMessage(1, "approval", "m1", Json("ok"), null);
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(inbox: [inbox]), live, async wf =>
        {
            await wf.StepAsync("reserve", () => Task.FromResult(1));
            await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("book", () => Task.FromResult(2));
            return "done";
        })).Kind);
        var approval = Assert.Single(live.Resolved).Wait;

        // The step 'reserve' is gone from the code: the handler returns with saved history it never replayed.
        var removedStep = await Invoke(Saved(live, [approval], [inbox with { ConsumedByWait = approval.WaitId }]), new MemoryStore(), async wf =>
        {
            await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("book", () => Task.FromResult(2));
            return "done";
        });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (removedStep.Kind, removedStep.Code));

        // The approval is gone: 'book' replays, but the new effect after it does not start, since its recorded prerequisite was skipped.
        var shipped = 0;
        var removedWait = await Invoke(Saved(live, [approval], [inbox with { ConsumedByWait = approval.WaitId }]), new MemoryStore(), async wf =>
        {
            await wf.StepAsync("reserve", () => Task.FromResult(1));
            await wf.StepAsync("book", () => Task.FromResult(2));
            await wf.StepAsync("ship", () => Task.FromResult(++shipped));
            return "done";
        });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (removedWait.Kind, removedWait.Code));
        Assert.Equal(0, shipped);
    }

    [Fact]
    public async Task A_saved_failed_step_beside_a_new_wait_always_sets_needs_attention()
    {
        var live = new MemoryStore();
        await Invoke(Snapshot(), live, async wf =>
        {
            await wf.StepAsync("a", () => Task.FromResult(1));
            await wf.StepAsync<int>("pay", () => throw new PermanentJobFailureException("card_declined", "Declined."));
            return "never";
        });
        Assert.Equal("failed", live.Saved.Single(s => s.Step!.Name == "pay").Step!.State);

        for (var i = 0; i < 200; i++)
        {
            var outcome = await Invoke(Saved(live), new MemoryStore(), async wf =>
            {
                await wf.StepAsync("a", () => Task.FromResult(1));
                await Task.WhenAll(wf.StepAsync<int>("pay", () => Task.FromResult(0)), wf.WaitForEventAsync<string>("go"));
                return "never";
            });
            Assert.True((outcome.Kind, outcome.Code) == (InvocationKind.NeedsAttention, "card_declined"), $"try {i}: {outcome.Kind}");
        }
    }

    [Fact]
    public async Task Attempt_rows_keep_only_a_failed_tries_code_never_retry_reasons_or_exception_text()
    {
        var store = new MemoryStore();
        var tries = 0;
        var outcome = await Invoke(Snapshot(), store, async wf => await wf.StepAsync("call", () =>
            ++tries == 1 ? throw new InvalidOperationException("password=hunter2") : Task.FromResult("ok")));

        Assert.Equal(InvocationKind.Completed, outcome.Kind);
        var attempts = Assert.Single(store.Saved).Attempts;
        Assert.Equal([("exception", (string?)null), ("succeeded", null)], attempts.Select(a => (a.Outcome, a.ErrorCode)));
    }

    [Fact]
    public async Task A_parked_retry_saves_its_due_time_and_dependencies_with_its_tries()
    {
        var store = new MemoryStore();
        var outcome = await Invoke(Snapshot(), store, async wf =>
        {
            await wf.StepAsync("first", () => Task.FromResult(1));
            return (await wf.TryStepAsync<string>("later", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromHours(1))))).Value!;
        });

        Assert.Equal(InvocationKind.Park, outcome.Kind);
        var retry = Assert.Single(store.Retries);
        Assert.Equal(("retry", "open"), (retry.Kind, retry.State));
        Assert.Equal(retry.DueAt, Assert.Single(outcome.Waits).DueAt);
        Assert.Equal([store.Saved[0].StepId], retry.DependsOn!); // the step's own dependencies, kept for the try after the delay
        Assert.Null(store.Saved[^1].Step); // saved in the same write as the tries
    }

    [Fact]
    public async Task A_compensatable_step_is_saved_pending_before_its_body_runs()
    {
        var store = new MemoryStore();
        var savedBeforeBody = -1;
        var context = new WorkflowContext(Snapshot(), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensatable: ["charge"]);
        var outcome = await context.RunAsync(async (wf, _) => await wf.StepAsync("charge", () =>
        {
            savedBeforeBody = store.Saved.Count;
            return Task.FromResult<object?>("ch-1");
        }));

        Assert.Equal(InvocationKind.Completed, outcome.Kind);
        Assert.Equal(1, savedBeforeBody);
        Assert.Equal(["pending", "succeeded"], store.Saved.Select(s => s.Step!.State));
        Assert.Equal(store.Saved[0].StepId, store.Saved[1].StepId);
    }

    [Fact]
    public async Task A_changed_sleep_or_event_type_is_a_replay_mismatch()
    {
        var first = await Invoke(Snapshot(), new MemoryStore(), async wf =>
        {
            await wf.SleepAsync("nap", TimeSpan.FromHours(1));
            return "x";
        });
        var nap = Assert.Single(first.Waits);
        var longer = await Invoke(Snapshot([nap]), new MemoryStore(), async wf =>
        {
            await wf.SleepAsync("nap", TimeSpan.FromHours(2));
            return "x";
        });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (longer.Kind, longer.Code));

        var waiting = await Invoke(Snapshot(), new MemoryStore(), async wf => (await wf.WaitForEventAsync<string>("approval")).Value!);
        var retyped = await Invoke(Snapshot([Assert.Single(waiting.Waits)]), new MemoryStore(), async wf =>
            (await wf.WaitForEventAsync<int>("approval")).Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (retyped.Kind, retyped.Code));
        var same = await Invoke(Snapshot([Assert.Single(waiting.Waits)]), new MemoryStore(), async wf => (await wf.WaitForEventAsync<string>("approval")).Value!);
        Assert.Equal(InvocationKind.Park, same.Kind);
    }

    [Fact]
    public async Task A_wide_fan_out_records_at_most_the_dependency_limit_per_call()
    {
        var store = new MemoryStore();
        var outcome = await Invoke(Snapshot(), store, async wf =>
        {
            await Task.WhenAll(Enumerable.Range(0, 100).Select(i => wf.StepAsync("part", () => Task.FromResult(i), key: i.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            await Task.WhenAll(Enumerable.Range(0, 100).Select(i => wf.StepAsync("next", () => Task.FromResult(i), key: i.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            return "done";
        });

        Assert.Equal(InvocationKind.Completed, outcome.Kind);
        // A cut frontier keeps one more than the limit, so a stored list says whether it was cut (24 §19.8).
        Assert.All(store.Saved, s => Assert.True(s.Step!.DependsOn!.Count <= WorkflowValues.MaxDependencies + 1));
        Assert.Equal(WorkflowValues.MaxDependencies + 1, store.Saved.First(s => s.Step!.Name == "next").Step!.DependsOn!.Count);
    }

    [Fact]
    public async Task A_committed_rerun_is_reported_applied_when_the_telemetry_read_fails()
    {
        var store = new MemoryStore // its GetAsync throws, as a store that fails right after the command committed
        {
            ControlReply = Runwick.Protocol.StoreReply<WorkflowControlResult>.Applied(new(Run, 2, 2, "ready", "rerun"), DateTimeOffset.UtcNow),
        };
        var services = new ServiceCollection().AddSingleton<IWorkflowStore>(store).BuildServiceProvider();
        var control = new WorkflowControl(null!, null!, services, TimeProvider.System);
        var reply = await control.RerunAsync(new WorkflowCommand(Guid.NewGuid(), Run, 1, new Runwick.Protocol.ControlActor("ops@example.test", "Ops", "test", "r"), 1), "s1");
        Assert.Equal((Runwick.Protocol.StoreStatus.Applied, "rerun"), (reply.Status, reply.Value!.Effect));
    }

    [Fact]
    public void The_serializer_stops_at_its_limit_without_building_the_whole_value()
    {
        var big = Enumerable.Range(0, 2000).Select(i => new string('x', 10_000)).ToArray(); // about 20 MB of JSON
        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<WorkflowException>(() => WorkflowValues.Serialize(big, big.GetType(), 64 * 1024, "test value"));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, error.Code);
        Assert.True(allocated < 4 * 1024 * 1024, $"allocated {allocated:N0} bytes");
    }

    // ------------------------------------------------------------------ Astra re-check (2026-12-12)

    [JobName("test.suspension-big")]
    public sealed record BigJob(string Data) : IQueueJob;

    static readonly string[] Ids = [.. Enumerable.Range(0, 64).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unresolved_commit_wins_over_an_ordinary_fault_whichever_arrives_first(bool ordinaryFirst)
    {
        var ordinary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unknown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new MemoryStore
        {
            OnSave = async (_, step) =>
            {
                if (step?.Name == "save-fails")
                {
                    if (!ordinaryFirst)
                    {
                        await unknown.Task;
                    }

                    ordinary.TrySetResult();
                    throw new InvalidOperationException("the store is down");
                }
            },
        };
        var outcome = await Invoke(Snapshot(), store, async wf =>
        {
            await Task.WhenAll(
                wf.StepAsync("save-fails", () => Task.FromResult(1)),
                wf.StepAsync<int>("commit-unknown", async () =>
                {
                    if (ordinaryFirst)
                    {
                        await ordinary.Task;
                    }

                    unknown.TrySetResult();
                    throw new Runwick.Protocol.StoreOutcomeUnknownException("commit_outcome_unknown", Guid.NewGuid(), "WorkflowStep");
                }));
            return "never";
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(InvocationKind.Faulted, outcome.Kind);
        Assert.IsType<Runwick.Protocol.StoreOutcomeUnknownException>(outcome.Error); // the activation ends unsettled, even on its last execution
    }

    [Fact]
    public async Task A_crash_before_a_slow_sibling_saved_replays_unchanged_code_without_a_mismatch()
    {
        static async Task<string> Handler(IWorkflowContext wf)
        {
            async Task<int> Branch()
            {
                var a = await wf.StepAsync("a", () => Task.FromResult(1));
                return a + await wf.StepAsync("c", () => Task.FromResult(1));
            }

            var both = await Task.WhenAll(Branch(), wf.StepAsync("b", async () =>
            {
                await Task.Delay(50);
                return 1;
            }));
            return both.Sum().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var live = new MemoryStore();
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(), live, Handler)).Kind);
        Assert.Equal(["a"], live.Saved.Single(s => s.Step!.Name == "c").Step!.DependsOn!.Select(d => live.Saved.Single(s => s.StepId == d).Step!.Name));
        for (var i = 0; i < 100; i++)
        {
            // The worker died after a and c were saved, before the slow b.
            var outcome = await Invoke(Saved(live, keep: s => s.Name != "b"), new MemoryStore(), Handler);
            Assert.True(outcome.Kind == InvocationKind.Completed, $"replay {i}: {outcome.Kind} {outcome.Message}");
        }
    }

    [Fact]
    public async Task A_removed_wait_does_not_let_replacement_code_start_a_child_or_return_past_a_wide_join()
    {
        // A removed approval, then a new child job: the park that would create it is refused.
        var live = new MemoryStore();
        var inbox = new InboxMessage(1, "approval", "m1", Json("ok"), null);
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(inbox: [inbox]), live, async wf =>
        {
            await wf.StepAsync("reserve", () => Task.FromResult(1));
            await wf.WaitForEventAsync<string>("approval");
            await wf.StepAsync("book", () => Task.FromResult(2));
            return "done";
        })).Kind);
        var approval = Assert.Single(live.Resolved).Wait;
        var child = await Invoke(Saved(live, [approval], [inbox with { ConsumedByWait = approval.WaitId }]), new MemoryStore(), async wf =>
        {
            await wf.StepAsync("reserve", () => Task.FromResult(1));
            await wf.StepAsync("book", () => Task.FromResult(2));
            await wf.RunJobAsync("ship", new BigJob("parcel"));
            return "done";
        });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (child.Kind, child.Code));

        // A wait after a 16-way join (a complete list of the limit's length) is removed: the return is refused.
        var wide = new MemoryStore();
        var parked = await Invoke(Snapshot(), wide, async wf =>
        {
            await Task.WhenAll(Ids[..WorkflowValues.MaxDependencies].Select(k => wf.StepAsync("part", () => Task.FromResult(1), key: k)));
            await wf.WaitForEventAsync<string>("approval");
            return "done";
        });
        var wait = Assert.Single(parked.Waits);
        Assert.Equal(WorkflowValues.MaxDependencies, wait.DependsOn!.Count);
        var returned = await Invoke(Saved(wide, [wait]), new MemoryStore(), async wf =>
        {
            await Task.WhenAll(Ids[..WorkflowValues.MaxDependencies].Select(k => wf.StepAsync("part", () => Task.FromResult(1), key: k)));
            return "done";
        });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (returned.Kind, returned.Code));
    }

    [Fact]
    public async Task Compensatable_bodies_queued_at_abandonment_save_no_pending_row()
    {
        var store = new MemoryStore();
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var context = new WorkflowContext(Snapshot(), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensatable: ["charge"]);
        var invocation = context.RunAsync(async (wf, _) =>
        {
            await Task.WhenAll(Enumerable.Range(0, WorkflowValues.MaxParallelBodies + 8).Select(i => wf.StepAsync("charge", () =>
            {
                Interlocked.Increment(ref starts);
                return gate.Task;
            }, key: Ids[i])));
            return null;
        });

        for (var until = DateTime.UtcNow.AddSeconds(10); Volatile.Read(ref starts) < WorkflowValues.MaxParallelBodies; await Task.Delay(5))
        {
            Assert.True(DateTime.UtcNow < until, "bodies did not start");
        }

        context.Abandon();
        gate.SetResult(1);
        Assert.Equal(InvocationKind.Abandoned, (await invocation.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        Assert.Equal(WorkflowValues.MaxParallelBodies, starts);
        Assert.Equal(starts, store.Saved.Count(s => s.Step!.State == "pending")); // a pending row only for a body that entered
    }

    [Fact]
    public async Task A_pending_effect_that_was_compensated_or_left_by_an_earlier_generation_does_not_run_again()
    {
        // The worker died while the charge ran: its row stays pending.
        var chargeId = WorkflowValues.Id("step", "charge", null, 0);
        var pending = new SavedStep(chargeId, 0, "step", "charge", null, 0, WorkflowValues.StepDigest("step", "charge", null, 0, typeof(object).FullName!),
            "pending", null, null, null, 0) { DependsOn = [] };
        var undone = new SavedStep(WorkflowValues.Id("undone", pending.StepId, null, 1), -1, "undone", pending.StepId, null, 1, new byte[32], "succeeded",
            null, null, null, 0);

        var charged = 0;
        async Task<InvocationOutcome> Replay(RunSnapshot run) =>
            await new WorkflowContext(run, new MemoryStore(), Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensatable: ["charge"])
                .RunAsync(async (wf, _) => await wf.StepAsync<object?>("charge", () => Task.FromResult<object?>(++charged)));

        var compensated = await Replay(Snapshot(steps: [pending, undone]));
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowEffectUnresolved), (compensated.Kind, compensated.Code));
        var rerun = await Replay(Snapshot(steps: [pending]) with { Generation = 2 });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowEffectUnresolved), (rerun.Kind, rerun.Code));
        Assert.Equal(0, charged);
        Assert.Equal(InvocationKind.Completed, (await Replay(Snapshot(steps: [pending]))).Kind); // an ordinary crash: the same key runs again
        Assert.Equal(1, charged);
    }

    [Fact]
    public async Task An_undo_marker_is_saved_only_after_the_undos_own_steps_finished()
    {
        var store = new MemoryStore();
        var refunded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var markerBeforeRefund = false;
        var target = new SavedStep("t1", 0, "step", "charge", null, 0, new byte[32], "succeeded", Json("ch-1"), null, null, 1);
        var context = new WorkflowContext(Snapshot(steps: [target]), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensate: true);
        var outcome = await context.RunAsync(async (wf, ct) =>
        {
            await context.UndoAsync(target, t =>
            {
                Assert.Equal(WorkflowValues.IdempotencyKey("", Run, target.StepId, target.Generation), t.OriginalIdempotencyKey);
                Assert.NotEqual(t.OriginalIdempotencyKey, t.IdempotencyKey);
                _ = wf.StepAsync("refund", async () =>
                {
                    lock (store.Saved)
                    {
                        markerBeforeRefund = store.Saved.Any(s => s.Step!.Kind == "undone");
                    }

                    await Task.Delay(50);
                    refunded.SetResult();
                    return 1;
                }); // not awaited: the callback returns at once
                return Task.CompletedTask;
            }).ConfigureAwait(true);
            return null;
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(InvocationKind.Completed, outcome.Kind);
        Assert.True(refunded.Task.IsCompleted);
        Assert.False(markerBeforeRefund);
        Assert.Equal(["undo", "undone"], store.Saved.Select(s => s.Step!.Kind));
    }

    sealed class SingleSerialization
    {
        int _reads;
        public string Value => ++_reads == 1 ? "committed" : throw new InvalidOperationException("serialized after commit");
    }

    [Fact]
    [Trait("Case", "WF30")]
    public async Task A_caller_transaction_result_is_not_serialized_again_after_its_success_was_committed()
    {
        var store = new MemoryStore();
        var outcome = await Invoke(Snapshot(), store, async wf =>
        {
            await wf.StepAsync("pay", s =>
            {
                var context = Assert.IsType<WorkflowContext.StepContext>(s);
                var value = new SingleSerialization();
                var checkpoint = context.Checkpoint!(value, typeof(SingleSerialization));
                store.Saved.Add((checkpoint.StepId, checkpoint.Step, checkpoint.Attempts));
                context.Saved = true;
                return Task.FromResult(value);
            });
            return "done";
        });
        Assert.Equal(InvocationKind.Completed, outcome.Kind);
        Assert.Equal("succeeded", Assert.Single(store.Saved).Step!.State);
    }

    sealed class BrokenClock(Exception failure) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw failure;
    }

    [Fact]
    [Trait("Case", "WF24")]
    public async Task A_clock_failure_while_checking_a_parked_retry_faults_the_activation_without_stranding_the_drain()
    {
        var live = new MemoryStore();
        var parked = await Invoke(Snapshot(), live, async wf =>
            (await wf.TryStepAsync<string>("call", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromHours(1))))).Value!);
        Assert.Equal(InvocationKind.Park, parked.Kind);
        var id = Assert.Single(live.Saved).StepId;
        var run = Saved(live, [Assert.Single(live.Retries)]) with { AttemptCounts = new Dictionary<string, int> { [id] = 1 } };
        var failure = new InvalidOperationException("clock unavailable");
        var store = new MemoryStore();
        var context = new WorkflowContext(run, store, Guid.NewGuid(), new BrokenClock(failure), CancellationToken.None);
        var calls = 0;
        var outcome = await context.RunAsync(async (wf, _) => await wf.TryStepAsync<string>("call", () =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(StepResult<string>.Succeeded("unexpected"));
        })).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(InvocationKind.Faulted, outcome.Kind);
        Assert.Same(failure, outcome.Error);
        Assert.Equal(0, calls);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task A_renamed_step_with_a_parked_retry_does_not_skip_the_saved_delay()
    {
        var store = new MemoryStore();
        var parked = await Invoke(Snapshot(), store, async wf =>
        {
            await wf.StepAsync("first", () => Task.FromResult(1));
            return (await wf.TryStepAsync<string>("call", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromHours(1))))).Value!;
        });
        Assert.Equal(InvocationKind.Park, parked.Kind);
        var retry = Assert.Single(store.Retries);
        var callId = store.Saved.Single(s => s.Step is null).StepId;

        // The worker died before the park: the retry wait and the tries are saved, the step row is not.
        var run = Saved(store, [retry]) with { AttemptCounts = new Dictionary<string, int> { [callId] = 1 } };
        var calls = 0;
        var renamed = await Invoke(run, new MemoryStore(), async wf =>
        {
            await wf.StepAsync("first", () => Task.FromResult(1));
            return await wf.StepAsync("call-renamed", () => Task.FromResult((++calls).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (renamed.Kind, renamed.Code));
        Assert.Equal(0, calls);

        var unchanged = await Invoke(run, new MemoryStore(), async wf =>
        {
            await wf.StepAsync("first", () => Task.FromResult(1));
            return (await wf.TryStepAsync<string>("call", () => Task.FromResult(StepResult<string>.Succeeded("ok")))).Value!;
        });
        Assert.Equal(InvocationKind.Park, unchanged.Kind); // still waits for the saved due time
    }

    [Fact]
    public async Task A_group_whose_payload_types_moved_between_members_is_a_replay_mismatch()
    {
        var first = await Invoke(Snapshot(), new MemoryStore(), async wf =>
        {
            await wf.WaitForAnyAsync("pick", [EventSpec.For<int>("a"), EventSpec.For<long>("b")]);
            return "x";
        });
        var swapped = await Invoke(Snapshot(first.Waits), new MemoryStore(), async wf =>
        {
            await wf.WaitForAnyAsync("pick", [EventSpec.For<long>("a"), EventSpec.For<int>("b")]);
            return "x";
        });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (swapped.Kind, swapped.Code));
        var reordered = await Invoke(Snapshot(first.Waits), new MemoryStore(), async wf =>
        {
            await wf.WaitForAnyAsync("pick", [EventSpec.For<long>("b"), EventSpec.For<int>("a")]);
            return "x";
        });
        Assert.Equal(InvocationKind.Park, reordered.Kind); // the same members in another order are the same intent
    }

    [Fact]
    public async Task A_callback_posted_just_before_the_handler_returns_still_faults_the_invocation()
    {
        for (var i = 0; i < 100; i++)
        {
            var outcome = await Invoke(Snapshot(), new MemoryStore(), wf =>
            {
                SynchronizationContext.Current!.Post(_ => throw new InvalidOperationException("bad callback"), null);
                return Task.FromResult("done");
            }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(outcome.Kind == InvocationKind.Faulted, $"try {i}: {outcome.Kind}");
        }
    }

    [Fact]
    public async Task A_child_input_is_digested_under_its_limit_and_equal_inputs_digest_equally_in_any_property_order()
    {
        var big = await Invoke(Snapshot(), new MemoryStore(), async wf =>
        {
            await wf.RunJobAsync("ship", new BigJob(new string('x', 2 * 1024 * 1024)));
            return "never";
        });
        Assert.Equal(InvocationKind.Faulted, big.Kind);
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded, Assert.IsType<WorkflowException>(big.Error).Code);
        Assert.Equal(RunwickErrorCodes.WorkflowLimitExceeded,
            Assert.Throws<WorkflowException>(() => WorkflowStartIntent.For(new SuspensionWorkflow(new string('x', 300 * 1024)))).Code);

        Dictionary<string, int> ab = new() { ["a"] = 1, ["b"] = 2 }, ba = new() { ["b"] = 2, ["a"] = 1 };
        byte[] Bytes(object v) => WorkflowValues.Serialize(v, v.GetType(), WorkflowValues.MaxInputBytes, "input");
        Assert.NotEqual(Bytes(ab), Bytes(ba));
        Assert.Equal(WorkflowValues.StartDigest(Bytes(ab), 1, "q", null), WorkflowValues.StartDigest(Bytes(ba), 1, "q", null));
        Assert.Equal(WorkflowValues.InputDigest(Bytes(ab)), WorkflowValues.InputDigest(Bytes(ba)));
    }

    [Fact]
    public void A_child_or_successor_whose_newest_version_returns_another_type_is_refused()
    {
        static Task<object?> Run(IServiceProvider s, object i, IWorkflowContext w, CancellationToken c) => Task.FromResult<object?>(null);
        var registry = new WorkflowRegistry([
            new WorkflowDefinition("test.suspension", 1, typeof(SuspensionWorkflow), typeof(string), typeof(SuspensionHandler), Run),
            new WorkflowDefinition("test.suspension", 2, typeof(Dictionary<string, int>), typeof(int), typeof(SuspensionHandler), Run),
        ]);
        var refused = Assert.Throws<ArgumentException>(() => registry.NewRun(new SuspensionWorkflow("x"), null!, null, null, newestOfName: true, result: typeof(string)));
        Assert.Contains("returns Int32", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_harness_store_retires_waits_on_abandonment_and_keeps_message_ids_across_a_continuation()
    {
        var time = TimeProvider.System;
        var store = new Runwick.Testing.MemoryWorkflowStore(time, "app");
        NewRun New(string business) => new(Guid.CreateVersion7(), "app", "test.suspension", 1, "default", business, Json("x"), new byte[32]);
        var first = New("order-1");
        await store.StartAsync(first, CancellationToken.None);
        var attempt = Guid.NewGuid();
        Assert.NotNull(await store.ClaimAsync(first.RunId, 1, null, Guid.NewGuid(), attempt, (_, _) => true, CancellationToken.None));
        Assert.Equal(SignalDisposition.Accepted, await store.SignalAsync(first.RunId, "go", null, "m1", Json("1"), CancellationToken.None));
        var run = await store.LoadAsync(first.RunId, attempt, CancellationToken.None);
        var wait = WorkflowValues.Id("event", "go", null, 0);
        await store.ResolveWaitAsync(first.RunId, attempt, [new WaitRecord(wait, "event", "go", null, "resolved", "m1", Seq: run.Inbox[0].Seq)], CancellationToken.None);
        var next = New("order-1");
        Assert.True(await store.ContinueAsync(first.RunId, attempt, next, new Dictionary<string, string>(), null!, CancellationToken.None));
        Assert.Equal(SignalDisposition.Duplicate, await store.SignalAsync(next.RunId, "go", null, "m1", Json("1"), CancellationToken.None));

        // A parked wait is retired when the run is cancelled, so the cleanup's wait on the same address gets the next message.
        var second = New("order-2");
        await store.StartAsync(second, CancellationToken.None);
        var owner = Guid.NewGuid();
        await store.ClaimAsync(second.RunId, 1, null, Guid.NewGuid(), owner, (_, _) => true, CancellationToken.None);
        Assert.True(await store.ParkAsync(second.RunId, owner, [new WaitRecord(wait, "event", "go", null, "open", null)], new Dictionary<string, string>(),
            null!, CancellationToken.None));
        Assert.True(await store.AbandonAsync(second.RunId, "cancelled", whenDue: false, CancellationToken.None));
        Assert.Equal("retired", (await store.ReadRunAsync(second.RunId, CancellationToken.None))!.Waits.Single(w => w.WaitId == wait).State);
    }

    // ------------------------------------------------------------------ Astra final-check fixes (engine)

    /// <summary>A store whose saved results are left out of the snapshot (24 §2.2) and read through <see cref="MemoryStore.OnRead"/>.</summary>
    static RunSnapshot Deferred(MemoryStore live, IReadOnlyList<WaitRecord>? waits = null) =>
        Saved(live, waits) is var run ? run with { Steps = [.. run.Steps.Select(s => s with { Result = null, Deferred = true })] } : null!;

    static Func<string, IReadOnlyCollection<string>, Task<IReadOnlyDictionary<string, byte[]>>> From(MemoryStore live, TimeSpan delay = default) =>
        async (_, ids) =>
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay);
            }

            var saved = live.Saved.Where(s => s.Step?.Result is not null).GroupBy(s => s.StepId).ToDictionary(g => g.Key, g => g.Last().Step!.Result!);
            return ids.Where(saved.ContainsKey).ToDictionary(i => i, i => saved[i]);
        };

    [Fact]
    public async Task A_deferred_read_still_running_when_a_sibling_wait_parks_is_drained_and_its_fault_ends_the_activation()
    {
        var live = new MemoryStore();
        Assert.Equal(InvocationKind.Park, (await Invoke(Snapshot(), live, async wf =>
        {
            await Task.WhenAll(wf.StepAsync("a", () => Task.FromResult(1)), wf.WaitForEventAsync<string>("go"));
            return "x";
        })).Kind);

        // The saved result is gone by the time the slow read answers; the wait parked meanwhile.
        var store = new MemoryStore
        {
            OnRead = async (_, _) =>
            {
                await Task.Delay(200);
                return new Dictionary<string, byte[]>();
            },
        };
        var outcome = await Invoke(Deferred(live), store, async wf =>
        {
            await Task.WhenAll(wf.StepAsync("a", () => Task.FromResult(1)), wf.WaitForEventAsync<string>("go"));
            return "x";
        }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(InvocationKind.Faulted, outcome.Kind);
        Assert.IsType<InvalidOperationException>(outcome.Error);
    }

    [Fact]
    public async Task A_successful_saved_step_without_a_stored_result_is_a_store_fault_not_a_default_value()
    {
        var live = new MemoryStore();
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(), live, async wf => (await wf.StepAsync("a", () => Task.FromResult(7))).ToString(
            System.Globalization.CultureInfo.InvariantCulture))).Kind);
        var run = Saved(live) with { Steps = [.. Saved(live).Steps.Select(s => s with { Result = null, Deferred = false })] };
        var outcome = await Invoke(run, new MemoryStore(), async wf => (await wf.StepAsync("a", () => Task.FromResult(7))).ToString(
            System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(InvocationKind.Faulted, outcome.Kind);
        Assert.IsType<InvalidOperationException>(outcome.Error);
    }

    [Fact]
    public async Task Parallel_replay_shares_its_reads_and_reordered_replay_holds_at_most_one_page_of_results()
    {
        var live = new MemoryStore();
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(), live, async wf =>
        {
            await Task.WhenAll(Ids.Select(k => wf.StepAsync("part", () => Task.FromResult(k), key: k)));
            return "x";
        })).Kind);

        // 64 saved steps replayed at once: four reads of sixteen, every value read once.
        var parallel = new MemoryStore { OnRead = From(live, TimeSpan.FromMilliseconds(20)) };
        Assert.Equal(InvocationKind.Completed, (await Invoke(Deferred(live), parallel, async wf =>
        {
            await Task.WhenAll(Ids.Select(k => wf.StepAsync("part", () => Task.FromResult(k), key: k)));
            return "x";
        })).Kind);
        Assert.Equal(4, parallel.Reads.Count);
        Assert.Equal(64, parallel.Reads.SelectMany(r => r.Ids).Distinct().Count());

        // Large results replayed out of call order: what is read ahead and not yet handed over stays within one page at the limit.
        var big = new MemoryStore();
        var value = new string('v', 200_000);
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(), big, async wf =>
        {
            foreach (var k in Ids)
            {
                await wf.StepAsync("big", () => Task.FromResult(value), key: k);
            }

            return "x";
        })).Kind);
        var reads = new MemoryStore { OnRead = From(big) };
        var context = new WorkflowContext(Deferred(big), reads, Guid.NewGuid(), TimeProvider.System, CancellationToken.None);
        long held = 0;
        var order = Ids.Where((_, i) => i % 16 == 0).Concat(Ids.Where((_, i) => i % 16 != 0)).ToList();
        var outcome = await context.RunAsync(async (wf, _) =>
        {
            foreach (var k in order)
            {
                Assert.Equal(value, await wf.StepAsync("big", () => Task.FromResult(""), key: k));
                held = Math.Max(held, context.ReadAheadHeld);
            }

            return "x";
        });
        Assert.Equal(InvocationKind.Completed, outcome.Kind);
        Assert.InRange(held, 1, 16L * WorkflowValues.MaxResultBytes);
        Assert.Equal(0, context.ReadAheadHeld);
    }

    [Fact]
    public async Task A_removed_approval_after_a_join_of_the_limit_or_a_cut_join_admits_no_new_step_or_child()
    {
        foreach (var width in new[] { WorkflowValues.MaxDependencies, WorkflowValues.MaxDependencies + 1, 40 })
        {
            var live = new MemoryStore();
            var parked = await Invoke(Snapshot(), live, async wf =>
            {
                await Task.WhenAll(Ids[..width].Select(k => wf.StepAsync("part", () => Task.FromResult(1), key: k)));
                await wf.WaitForEventAsync<string>("approval");
                return "done";
            });
            var wait = Assert.Single(parked.Waits);
            Assert.Equal(width > WorkflowValues.MaxDependencies, wait.DependsOn!.Count > WorkflowValues.MaxDependencies); // a cut list says so

            // Unchanged code parks on the approval again.
            Assert.Equal(InvocationKind.Park, (await Invoke(Saved(live, [wait]), new MemoryStore(), async wf =>
            {
                await Task.WhenAll(Ids[..width].Select(k => wf.StepAsync("part", () => Task.FromResult(1), key: k)));
                await wf.WaitForEventAsync<string>("approval");
                return "done";
            })).Kind);

            var calls = 0;
            var step = await Invoke(Saved(live, [wait]), new MemoryStore(), async wf =>
            {
                await Task.WhenAll(Ids[..width].Select(k => wf.StepAsync("part", () => Task.FromResult(1), key: k)));
                return (await wf.StepAsync("ship", () => Task.FromResult(++calls))).ToString(System.Globalization.CultureInfo.InvariantCulture);
            });
            Assert.True(step.Code == RunwickErrorCodes.WorkflowReplayMismatch, $"{width}: {step.Kind}");
            Assert.Equal(0, calls);

            var child = await Invoke(Saved(live, [wait]), new MemoryStore(), async wf =>
            {
                await Task.WhenAll(Ids[..width].Select(k => wf.StepAsync("part", () => Task.FromResult(1), key: k)));
                await wf.RunJobAsync("ship", new BigJob("parcel"));
                return "done";
            });
            Assert.True(child.Code == RunwickErrorCodes.WorkflowReplayMismatch, $"{width}: {child.Kind}");
        }
    }

    [Fact]
    public async Task A_compensatable_step_abandoned_while_its_pending_row_is_saved_leaves_no_compensation_target()
    {
        WorkflowContext? context = null;
        var store = new MemoryStore
        {
            OnSave = (_, step) =>
            {
                if (step?.State == "pending")
                {
                    context!.Abandon(); // the cancellation arrives while the pending row is being saved
                }

                return Task.CompletedTask;
            },
        };
        var entered = 0;
        context = new WorkflowContext(Snapshot(), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensatable: ["charge"]);
        var outcome = await context.RunAsync(async (wf, _) => await wf.StepAsync("charge", () => Task.FromResult(++entered)));
        Assert.Equal(InvocationKind.Abandoned, outcome.Kind);
        Assert.Equal(0, entered);
        var pending = Assert.Single(store.Saved, s => s.Step?.State == "pending").StepId;
        Assert.Equal([pending], store.Retired);
    }

    [Fact]
    public async Task A_renamed_step_whose_retry_its_timer_already_resolved_is_still_skipped_history()
    {
        var store = new MemoryStore();
        var parked = await Invoke(Snapshot(), store, async wf =>
        {
            await wf.StepAsync("first", () => Task.FromResult(1));
            return (await wf.TryStepAsync<string>("call", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromSeconds(5))))).Value!;
        });
        Assert.Equal(InvocationKind.Park, parked.Kind);
        var callId = store.Saved.Single(s => s.Step is null).StepId;

        // The timer claim resolved the retry before the handler ran again: the step still has saved tries and no row.
        var run = Saved(store, [Assert.Single(store.Retries) with { State = "resolved" }]) with { AttemptCounts = new Dictionary<string, int> { [callId] = 1 } };
        var calls = 0;
        var renamed = await Invoke(run, new MemoryStore(), async wf =>
        {
            await wf.StepAsync("first", () => Task.FromResult(1));
            return await wf.StepAsync("call-renamed", () => Task.FromResult((++calls).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        });
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (renamed.Kind, renamed.Code));
        Assert.Equal(0, calls);

        var unchanged = await Invoke(run, new MemoryStore(), async wf =>
        {
            await wf.StepAsync("first", () => Task.FromResult(1));
            return (await wf.TryStepAsync<string>("call", () => Task.FromResult(StepResult<string>.Succeeded("ok")))).Value!;
        });
        Assert.Equal((InvocationKind.Completed, "ok"), (unchanged.Kind, unchanged.Result));
    }

    [Fact]
    public async Task A_step_a_posted_callback_starts_is_saved_before_the_outcome_is_read()
    {
        for (var i = 0; i < 20; i++)
        {
            var store = new MemoryStore();
            var outcome = await Invoke(Snapshot(), store, wf =>
            {
                SynchronizationContext.Current!.Post(_ => _ = wf.StepAsync("late", async () =>
                {
                    await Task.Delay(30);
                    return 1;
                }), null);
                return Task.FromResult("done");
            }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(InvocationKind.Completed, outcome.Kind);
            Assert.True(store.Saved.Any(s => s.Step?.Name == "late"), $"try {i}: the late step's body was not saved before the outcome");
        }
    }

    [Fact]
    public async Task A_deferred_value_read_is_measured_as_an_activation_history_read()
    {
        var value = new string('m', 12_345); // a size no other test reads
        var live = new MemoryStore();
        Assert.Equal(InvocationKind.Completed, (await Invoke(Snapshot(), live, async wf => await wf.StepAsync("a", () => Task.FromResult(value)))).Kind);
        var sizes = new ConcurrentQueue<double>();
        using var listener = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = (i, l) =>
            {
                if (i.Name == "runwick.workflow.history.read.size")
                {
                    l.EnableMeasurementEvents(i);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>((_, v, tags, _) =>
        {
            foreach (var t in tags)
            {
                if (t.Key == "runwick.workflow.reader" && Equals(t.Value, "activation"))
                {
                    sizes.Enqueue(v);
                }
            }
        });
        listener.Start();
        Assert.Equal(InvocationKind.Completed, (await Invoke(Deferred(live), new MemoryStore { OnRead = From(live) }, async wf =>
            await wf.StepAsync("a", () => Task.FromResult("")))).Kind);
        Assert.Contains(12_347d, sizes); // the JSON string with its quotes
    }

    // ------------------------------------------------------------------ Astra round 3 blockers (engine)

    [Fact]
    public async Task A_removed_approval_stops_a_new_step_started_beside_saved_steps_whose_reads_are_still_outstanding()
    {
        foreach (var width in new[] { 1, WorkflowValues.MaxDependencies, WorkflowValues.MaxDependencies + 1, 40 })
        {
            var live = new MemoryStore();
            var parked = await Invoke(Snapshot(), live, async wf =>
            {
                await Task.WhenAll(Ids[..width].Select(k => wf.StepAsync("part", () => Task.FromResult(1), key: k)));
                await wf.WaitForEventAsync<string>("approval");
                return "done";
            });
            var wait = Assert.Single(parked.Waits);

            // The approval is gone and shipping starts together with the saved parts, whose replay reads are held back.
            var calls = 0;
            var outcome = await Invoke(Deferred(live, [wait]), new MemoryStore { OnRead = From(live, TimeSpan.FromMilliseconds(100)) }, async wf =>
            {
                await Task.WhenAll([.. Ids[..width].Select(k => wf.StepAsync("part", () => Task.FromResult(1), key: k)),
                    wf.StepAsync("ship", () => Task.FromResult(++calls))]);
                return "done";
            }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(outcome.Code == RunwickErrorCodes.WorkflowReplayMismatch, $"{width}: {outcome.Kind} {outcome.Code}");
            Assert.Equal(0, calls);
        }
    }

    [Fact]
    public async Task A_callback_that_a_running_callback_queues_behind_the_drains_check_still_faults_the_invocation()
    {
        // A race: the old drain missed it in a few percent of tries, so the test makes enough of them to see it.
        for (var i = 0; i < 300; i++)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var context = new WorkflowContext(Snapshot(), new MemoryStore(), Guid.NewGuid(), TimeProvider.System, CancellationToken.None);
            var outcome = await context.RunAsync(async (wf, _) =>
            {
                SynchronizationContext.Current!.Post(_ =>
                {
                    var pump = (HandlerPump)SynchronizationContext.Current!;
                    started.SetResult();

                    // Still running when the drain looks: the drain's check is queued, then this callback queues another behind it.
                    SpinWait.SpinUntil(() => pump.Queued > 0, TimeSpan.FromSeconds(5));
                    pump.Post(_ =>
                    {
                        Thread.Sleep(20); // still running when an outcome read too early would happen
                        throw new InvalidOperationException("nested callback");
                    }, null);
                }, null);
                await started.Task.ConfigureAwait(false); // the handler returns off its context while the callback runs
                return "done";
            }).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(outcome.Kind == InvocationKind.Faulted, $"try {i}: {outcome.Kind}");
        }
    }

    [Fact]
    public async Task An_undo_marker_waits_for_a_refund_that_a_callback_the_undo_posted_starts()
    {
        var store = new MemoryStore();
        var target = new SavedStep("t1", 0, "step", "charge", null, 0, new byte[32], "succeeded", Json("ch-1"), null, null, 1);
        var context = new WorkflowContext(Snapshot(steps: [target]), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensate: true);
        var outcome = await context.RunAsync(async (wf, _) =>
        {
            await context.UndoAsync(target, _ =>
            {
                // The undo returns at once; the callback it posted starts the refund later.
                SynchronizationContext.Current!.Post(_ => _ = wf.StepAsync("refund", async () =>
                {
                    await Task.Delay(50);
                    return 1;
                }), null);
                return Task.CompletedTask;
            }).ConfigureAwait(true);
            return null;
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(InvocationKind.Completed, outcome.Kind);
        Assert.Equal(["undo", "undone"], store.Saved.Select(s => s.Step!.Kind));
    }

    [Fact]
    public async Task A_renamed_cleanup_step_whose_retry_its_timer_resolved_is_skipped_history_of_the_cleanup_only()
    {
        static Task<InvocationOutcome> Run(RunSnapshot run, bool cleanup, Func<IWorkflowContext, Task<object?>> body) =>
            new WorkflowContext(run, new MemoryStore(), Guid.NewGuid(), TimeProvider.System, CancellationToken.None, cleanup).RunAsync((wf, _) => body(wf));

        var store = new MemoryStore();
        var parked = await new WorkflowContext(Snapshot(), store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, cleanup: true)
            .RunAsync(async (wf, _) => (await wf.TryStepAsync<string>("refund", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromSeconds(5))))).Value);
        Assert.Equal(InvocationKind.Park, parked.Kind);
        var callId = store.Saved.Single(s => s.Step is null).StepId;

        // The timer resolved the cleanup's retry; the step has saved tries and no row.
        var run = Saved(store, [Assert.Single(store.Retries) with { State = "resolved" }]) with { AttemptCounts = new Dictionary<string, int> { [callId] = 1 } };
        var calls = 0;
        var renamed = await Run(run, cleanup: true, async wf => await wf.StepAsync("refund-renamed", () => Task.FromResult(++calls)));
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (renamed.Kind, renamed.Code));
        Assert.Equal(0, calls);

        var unchanged = await Run(run, cleanup: true, async wf =>
            (await wf.TryStepAsync<string>("refund", () => Task.FromResult(StepResult<string>.Succeeded("ok")))).Value);
        Assert.Equal((InvocationKind.Completed, (object?)"ok"), (unchanged.Kind, unchanged.Result));

        // The handler's own replay does not count the cleanup's retry as its history.
        var handler = await Run(run, cleanup: false, async wf => await wf.StepAsync("ship", () => Task.FromResult(1)));
        Assert.Equal(InvocationKind.Completed, handler.Kind);
    }

    // ------------------------------------------------------------------ Astra round 4 blockers (engine)

    [Fact]
    public async Task A_removed_approval_stops_a_new_step_started_beside_a_saved_step_whose_result_is_handed_over_at_once()
    {
        var live = new MemoryStore();
        var parked = await Invoke(Snapshot(), live, async wf =>
        {
            await wf.StepAsync("part", () => Task.FromResult(1));
            await wf.WaitForEventAsync<string>("approval");
            return "done";
        });
        var wait = Assert.Single(parked.Waits);

        // r4 engine 1: the approval is gone; shipping and the saved part start together, in either order, and the part's value is in the
        // claim or read at once. Shipping is judged only once the part's result counts as handed over.
        foreach (var deferred in new[] { false, true })
        {
            foreach (var shipFirst in new[] { true, false })
            {
                for (var i = 0; i < 300; i++)
                {
                    var calls = 0;
                    var store = new MemoryStore { OnRead = From(live) };
                    var outcome = await Invoke(deferred ? Deferred(live, [wait]) : Saved(live, [wait]), store, async wf =>
                    {
                        Task Ship() => wf.StepAsync("ship", () => Task.FromResult(Interlocked.Increment(ref calls)));
                        Task Part() => wf.StepAsync("part", () => Task.FromResult(1));
                        await (shipFirst ? Task.WhenAll(Ship(), Part()) : Task.WhenAll(Part(), Ship()));
                        return "done";
                    }).WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.True(outcome.Code == RunwickErrorCodes.WorkflowReplayMismatch && calls == 0 && store.Saved.Count == 0,
                        $"deferred {deferred}, ship first {shipFirst}, try {i}: {outcome.Kind} {outcome.Code}, {calls} shipping calls");
                }
            }
        }
    }

    // ------------------------------------------------------------------ Astra round 5 blocker (engine)

    /// <summary>A payload whose construction (the value handed to the handler) is seen by <see cref="Held"/>.</summary>
    public sealed class Probe
    {
        internal static Action? Made;

        public Probe(string v)
        {
            V = v;
            Made?.Invoke();
        }

        public string V { get; }
    }

    static byte[] ProbeJson => """{"v":"x"}"""u8.ToArray();

    static string GoWaitId => WorkflowValues.Id("event", "go", null, 0);

    /// <summary>
    /// Runs <paramref name="start"/> (it starts a chain and returns) with every handover queued off the pump held at publication: the
    /// publishing thread waits until the pump has run the handover, before the call that waits on it could attach if it attached late
    /// (r5 engine 1). Each hold asserts the interleaving happened (the pump ran the handover while the thread was held) and that the
    /// handover resumed the waiting code in that same item: the delivered <see cref="Probe"/> was already built.
    /// </summary>
    static async Task<InvocationOutcome> Held(RunSnapshot run, MemoryStore store, Func<WorkflowContext, IWorkflowContext, Task> start, bool compensate = false)
    {
        HandlerPump? pump = null;
        var made = 0;
        var holds = new ConcurrentQueue<(bool Ran, bool Resumed)>();
        Probe.Made = () => Interlocked.Increment(ref made);
        var context = new WorkflowContext(run, store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensate: compensate)
        {
            Published = () =>
            {
                if (SynchronizationContext.Current is HandlerPump)
                {
                    return; // queued by an item on the pump: nothing else runs before that item ends
                }

                var ran = new ManualResetEventSlim();
                var resumed = false;
                pump!.Post(_ =>
                {
                    resumed = Volatile.Read(ref made) > 0;
                    ran.Set();
                }, null);
                holds.Enqueue((ran.Wait(TimeSpan.FromSeconds(5)), resumed));
            },
        };
        var outcome = await context.RunAsync(async (wf, _) =>
        {
            pump = (HandlerPump)SynchronizationContext.Current!;
            await start(context, wf).ConfigureAwait(true);
            return "done";
        }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEmpty(holds);
        Assert.All(holds, h => Assert.True(h is { Ran: true, Resumed: true }, $"held handover: ran on the pump {h.Ran}, resumed its caller {h.Resumed}"));
        return outcome;
    }

    // The calling pump item must return (and attach its continuations) before the store can reply.
    static Task AfterPumpItem()
    {
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.IsType<HandlerPump>(SynchronizationContext.Current).Post(_ => reply.SetResult(), null);
        return reply.Task;
    }

    /// <summary>Resolutions and reads that finish off the handler's pump, as a store's do.</summary>
    static MemoryStore OffPump(IReadOnlyDictionary<string, byte[]>? values = null) => new()
    {
        OnResolve = _ => AfterPumpItem(),
        OnRead = async (_, ids) =>
        {
            await AfterPumpItem().ConfigureAwait(false);
            return values ?? new Dictionary<string, byte[]>();
        },
    };

    [Fact]
    public async Task A_follow_up_step_of_an_event_resolved_off_the_pump_is_not_lost_when_the_handover_runs_before_its_caller_attaches()
    {
        // r5 engine 1, ordinary handler: the handler starts the chain and returns, so the drain decides while the event is handed over.
        var follow = 0;
        var outcome = await Held(Snapshot(inbox: [new InboxMessage(1, "go", "m-1", ProbeJson, null)]), OffPump(), (context, wf) =>
        {
            _ = FollowAsync();
            return Task.CompletedTask;

            async Task FollowAsync()
            {
                await wf.WaitForEventAsync<Probe>("go");
                await wf.StepAsync("follow", () => Task.FromResult(Interlocked.Increment(ref follow)));
            }
        });
        Assert.True(outcome.Kind == InvocationKind.Completed && follow == 1, $"{outcome.Kind} {outcome.Code}, {follow} follow-up calls");
    }

    [Fact]
    public async Task An_undo_marker_waits_for_a_refund_after_an_event_whose_handover_runs_before_its_caller_attaches()
    {
        // r5 engine 1, compensation: the undo starts the chain and returns; the marker is saved only after the refund.
        var refunds = 0;
        var target = new SavedStep("t1", 0, "step", "charge", null, 0, new byte[32], "succeeded", Json("ch-1"), null, null, 1);
        var store = OffPump();
        var outcome = await Held(Snapshot(steps: [target], inbox: [new InboxMessage(1, "go", "m-1", ProbeJson, null)]) with { Compensation = [target] },
            store, (context, wf) => context.UndoAsync(target, undone =>
            {
                _ = RefundAsync(wf);
                return Task.CompletedTask;
            }), compensate: true);
        Assert.True(outcome.Kind == InvocationKind.Completed && refunds == 1, $"{outcome.Kind} {outcome.Code}, {refunds} refund calls");
        Assert.Equal(["undo", "undone"], store.Saved.Select(s => s.Step!.Kind));

        async Task RefundAsync(IWorkflowContext wf)
        {
            await wf.WaitForEventAsync<Probe>("go");
            await wf.StepAsync("refund", () => Task.FromResult(Interlocked.Increment(ref refunds)));
        }
    }

    [Fact]
    public async Task An_unchanged_replay_keeps_its_approval_when_the_read_events_handover_runs_before_its_caller_attaches()
    {
        static Func<WorkflowContext, IWorkflowContext, Task> Chain() => (context, wf) =>
        {
            _ = ApproveAsync();
            return Task.CompletedTask;

            async Task ApproveAsync()
            {
                await wf.WaitForEventAsync<Probe>("go");
                await wf.WaitForEventAsync<string>("approval");
            }
        };

        var live = OffPump();
        var parked = await Held(Snapshot(inbox: [new InboxMessage(1, "go", "m-1", ProbeJson, null)]), live, Chain());
        Assert.Equal(InvocationKind.Park, parked.Kind);
        var approval = Assert.Single(parked.Waits);
        var go = Assert.Single(live.Resolved).Wait;

        // r5 engine 1, replay: the consumed payload is left out of the claim and read off the pump; the code is unchanged, so the
        // continuation reaches the approval again and the run parks instead of reporting a mismatch.
        var replay = await Held(Snapshot([go, approval]), OffPump(new Dictionary<string, byte[]> { [GoWaitId] = ProbeJson }), Chain());
        Assert.True(replay.Kind == InvocationKind.Park, $"{replay.Kind} {replay.Code}: {replay.Message}");
    }

    static Task<InvocationOutcome> Compensate(RunSnapshot run, MemoryStore store, SavedStep target, Func<IWorkflowContext, Task> undo)
    {
        var context = new WorkflowContext(run, store, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, compensate: true);
        return context.RunAsync(async (wf, _) =>
        {
            await context.UndoAsync(target, _ => undo(wf)).ConfigureAwait(true);
            return null;
        });
    }

    [Theory]
    [Trait("Case", "WF34")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_undo_cannot_skip_a_saved_refund_or_approval_after_a_restart(bool approval)
    {
        var target = new SavedStep("t1", 0, "step", "charge", null, 0, new byte[32], "succeeded", Json("ch"), null, null, 1);
        var live = new MemoryStore();
        var first = await Compensate(Snapshot(steps: [target]) with { Compensation = [target] }, live, target, async wf =>
        {
            if (approval)
            {
                await wf.WaitForEventAsync<string>("approval");
            }
            else
            {
                await wf.StepAsync("refund", () => Task.FromResult(1));
                throw new InvalidOperationException("stopped before the marker");
            }
        });
        Assert.Equal(approval ? InvocationKind.Park : InvocationKind.Faulted, first.Kind);
        var run = Snapshot(first.Waits, steps: [target, .. live.Saved.Select(s => s.Step!)]) with { Compensation = [target] };
        var replay = new MemoryStore();
        var skipped = await Compensate(run, replay, target, _ => Task.CompletedTask);
        Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (skipped.Kind, skipped.Code));
        Assert.Empty(replay.Saved);
    }

    [Fact]
    public async Task A_removed_refund_whose_retry_is_saved_leaves_the_undo_marker_unsaved()
    {
        var target = new SavedStep("t1", 0, "step", "charge", null, 0, new byte[32], "succeeded", Json("ch-1"), null, null, 1);
        var first = new MemoryStore();
        var parked = await Compensate(Snapshot(steps: [target]) with { Compensation = [target] }, first, target,
            wf => wf.TryStepAsync<string>("refund", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromSeconds(5)))));
        Assert.Equal(InvocationKind.Park, parked.Kind);
        var callId = first.Saved.Single(s => s.Step is null).StepId;
        var retry = Assert.Single(first.Retries);

        // r4 engine 3, stores 4: the refund's retry is open or its timer resolved it, and the new undo code no longer refunds.
        foreach (var state in new[] { "open", "resolved" })
        {
            var run = Snapshot([retry with { State = state }], steps: [target]) with
            {
                Compensation = [target], AttemptCounts = new Dictionary<string, int> { [callId] = 1 },
            };
            var store = new MemoryStore();
            var removed = await Compensate(run, store, target, _ => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (removed.Kind, removed.Code));
            Assert.Empty(store.Saved);
        }

        var unchanged = new MemoryStore();
        Assert.Equal(InvocationKind.Completed, (await Compensate(Snapshot([retry with { State = "resolved" }], steps: [target]) with
        {
            Compensation = [target], AttemptCounts = new Dictionary<string, int> { [callId] = 1 },
        }, unchanged, target, wf => wf.TryStepAsync<string>("refund", () => Task.FromResult(StepResult<string>.Succeeded("ok"))))).Kind);
        Assert.Equal(["undo", "undone"], unchanged.Saved.Select(s => s.Step!.Kind));
    }

    [Fact]
    public async Task A_retry_saved_without_an_owner_digest_is_history_of_every_phase()
    {
        var first = new MemoryStore();
        Assert.Equal(InvocationKind.Park, (await Invoke(Snapshot(), first, async wf =>
            (await wf.TryStepAsync<string>("charge", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromSeconds(5))))).Value ?? "")).Kind);
        var callId = first.Saved.Single(s => s.Step is null).StepId;
        var retry = Assert.Single(first.Retries) with { Digest = null }; // saved before retries carried their owner

        // r4 engine 4: a renamed step does not run beside the old step's retry, open or resolved by its timer.
        foreach (var state in new[] { "open", "resolved" })
        {
            var calls = 0;
            var run = Saved(first, [retry with { State = state }]) with { AttemptCounts = new Dictionary<string, int> { [callId] = 1 } };
            var renamed = await Invoke(run, new MemoryStore(), async wf => await wf.StepAsync("charge-renamed", () => Task.FromResult(++calls)) + "")
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (renamed.Kind, renamed.Code));
            Assert.Equal(0, calls);
        }

        // The same for the cleanup: its renamed step does not run beside its own digest-less retry.
        var cleanup = new MemoryStore();
        Assert.Equal(InvocationKind.Park, (await new WorkflowContext(Snapshot(), cleanup, Guid.NewGuid(), TimeProvider.System, CancellationToken.None, cleanup: true)
            .RunAsync(async (wf, _) => (await wf.TryStepAsync<string>("refund", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromSeconds(5))))).Value)).Kind);
        var cleanupCall = cleanup.Saved.Single(s => s.Step is null).StepId;
        var cleanupRetry = Assert.Single(cleanup.Retries) with { Digest = null };
        foreach (var state in new[] { "open", "resolved" })
        {
            var calls = 0;
            var run = Saved(cleanup, [cleanupRetry with { State = state }]) with { AttemptCounts = new Dictionary<string, int> { [cleanupCall] = 1 } };
            var renamed = await new WorkflowContext(run, new MemoryStore(), Guid.NewGuid(), TimeProvider.System, CancellationToken.None, cleanup: true)
                .RunAsync(async (wf, _) => await wf.StepAsync("refund-renamed", () => Task.FromResult(++calls))).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (renamed.Kind, renamed.Code));
            Assert.Equal(0, calls);
        }

        // And for a compensation: an undo that no longer refunds beside its digest-less retry leaves the marker unsaved.
        var target = new SavedStep("t1", 0, "step", "charge", null, 0, new byte[32], "succeeded", Json("ch-1"), null, null, 1);
        var undo = new MemoryStore();
        Assert.Equal(InvocationKind.Park, (await Compensate(Snapshot(steps: [target]) with { Compensation = [target] }, undo, target,
            wf => wf.TryStepAsync<string>("refund", () => Task.FromResult(StepResult<string>.Retry("busy", TimeSpan.FromSeconds(5)))))).Kind);
        var undoCall = undo.Saved.Single(s => s.Step is null).StepId;
        var undoRetry = Assert.Single(undo.Retries) with { Digest = null };
        foreach (var state in new[] { "open", "resolved" })
        {
            var run = Snapshot([undoRetry with { State = state }], steps: [target]) with
            {
                Compensation = [target], AttemptCounts = new Dictionary<string, int> { [undoCall] = 1 },
            };
            var store = new MemoryStore();
            var removed = await Compensate(run, store, target, _ => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal((InvocationKind.NeedsAttention, RunwickErrorCodes.WorkflowReplayMismatch), (removed.Kind, removed.Code));
            Assert.Empty(store.Saved);
        }
    }
}
