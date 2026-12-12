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

        public List<WaitRecord> Retries { get; } = [];

        public Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
            IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null)
        {
            lock (Saved)
            {
                Saved.Add((stepId, step, attempts));
                if (retry is not null)
                {
                    Retries.Add(retry);
                }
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
        Assert.All(store.Saved, s => Assert.True(s.Step!.DependsOn!.Count <= WorkflowValues.MaxDependencies));
        Assert.Equal(WorkflowValues.MaxDependencies, store.Saved.First(s => s.Step!.Name == "next").Step!.DependsOn!.Count);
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
}
