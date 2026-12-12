using System.Runtime.ExceptionServices;
using Runwick.Registration;

namespace Runwick.Workflows;

/// <summary>
/// Handles one activation (24 §1, §4): claim the run, call the handler from the top, then complete or park the run in the
/// same store transaction that completes this job. A stale activation finishes as a no-op. A run with a latched abandon
/// reason runs its cleanup instead (24 §8); a running handler that learns of one is cancelled and the cleanup follows in
/// the same activation.
/// </summary>
internal sealed class WorkflowActivationHandler(
    WorkflowRegistry registry, JobRegistry jobs, IWorkflowStore store, IJobContext job, IServiceProvider scope, TimeProvider time)
    : IJobHandler<WorkflowActivation>
{
    /// <summary>How often a running activation looks for a cancellation request (24 §8).</summary>
    internal static TimeSpan AbandonPoll { get; set; } = TimeSpan.FromSeconds(1);

    public async Task HandleAsync(WorkflowActivation activation, CancellationToken cancellationToken)
    {
        if (activation.Deadline)
        {
            // Latch timed_out and wake the run; a store clock still short of the deadline retries this job (24 §8).
            await store.AbandonAsync(activation.RunId, "timed_out", whenDue: true, cancellationToken).ConfigureAwait(false);
            return;
        }

        var attempt = job.AttemptId.Value;
        var run = await store.ClaimAsync(activation.RunId, activation.ActivationSeq, activation.WaitId, job.JobId.Value, attempt,
            registry.Supports, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return;
        }

        var definition = registry.Find(run.Name, run.Version)!;
        NewRun NewRun(object input, string? businessId) => registry.NewRun(input, jobs, businessId, null).Run;
        while (true)
        {
            // An operator compensation runs before anything else (24 §13.6); the run's own reason, if any, is handled after it.
            var compensating = run.Compensation is not null;
            var reason = compensating ? null : run.AbandonReason;
            var cleanup = reason is not null;
            var context = new WorkflowContext(run, store, attempt, time, cancellationToken, cleanup, NewRun, compensating);
            var input = WorkflowValues.Deserialize(run.Input, definition.InputType)!;
            InvocationOutcome outcome;
            if (compensating)
            {
                outcome = definition.Compensate is not { } undo
                    ? new InvocationOutcome(InvocationKind.NeedsAttention, null, null, RunwickErrorCodes.WorkflowNotRegistered,
                        "This version of the handler registers no compensation.", [], new Dictionary<string, string>())
                    : await context.RunAsync(async (wf, ct) =>
                    {
                        foreach (var target in run.Compensation!)
                        {
                            await context.UndoAsync(target, t => undo(scope, input, t, wf, ct)).ConfigureAwait(false);
                        }

                        return null;
                    }).ConfigureAwait(false);
            }
            else if (!cleanup)
            {
                using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var watcher = WatchAsync(run, context, watch.Token);
                outcome = await context.RunAsync((wf, ct) => definition.Invoke(scope, input, wf, ct)).ConfigureAwait(false);
                await watch.CancelAsync().ConfigureAwait(false);
                await watcher.ConfigureAwait(false);
            }
            else if (definition.Cleanup is { } clean)
            {
                var why = reason == "cancelled" ? AbandonReason.Cancelled : AbandonReason.TimedOut;
                outcome = await context.RunAsync(async (wf, ct) =>
                {
                    await clean(scope, input, wf, why, ct).ConfigureAwait(false);
                    return null;
                }).ConfigureAwait(false);
            }
            else
            {
                outcome = new InvocationOutcome(InvocationKind.Completed, null, null, null, null, [], new Dictionary<string, string>());
            }

            var done = compensating ? outcome.Kind switch
            {
                InvocationKind.Completed => Compensated(null, outcome.Attributes),
                InvocationKind.NeedsAttention => Compensated(outcome.Code + ": " + outcome.Message, outcome.Attributes),
                InvocationKind.Park => store.ParkAsync(run.RunId, attempt, outcome.Waits, outcome.Attributes, scope, cancellationToken, cleanup: true),
                InvocationKind.ContinueAsNew => Compensated("A compensation cannot continue as new.", outcome.Attributes),
                _ => Fault(outcome),
            } : outcome.Kind switch
            {
                InvocationKind.Completed when cleanup => Abandoned(definition.Cleanup is null ? null : "completed", null, outcome.Attributes),
                InvocationKind.Completed => Complete(outcome),
                InvocationKind.NeedsAttention when cleanup => Abandoned("failed", outcome.Code + ": " + outcome.Message, outcome.Attributes),
                InvocationKind.NeedsAttention => Finish("needs_attention", null, outcome.Code, outcome.Message, outcome.Attributes),
                InvocationKind.ContinueAsNew => store.ContinueAsync(run.RunId, attempt, outcome.Next!, outcome.Attributes, scope, cancellationToken),
                InvocationKind.Park => store.ParkAsync(run.RunId, attempt, outcome.Waits, outcome.Attributes, scope, cancellationToken, cleanup),
                InvocationKind.Abandoned => Task.FromResult(false),
                _ => Fault(outcome),
            };
            if (await done.ConfigureAwait(false))
            {
                return;
            }

            // Not settled: a wait was answered while the run was running (a message, a finished child), or the run was
            // abandoned (24 §8). Reload and continue in this activation; a latched reason switches to the cleanup.
            run = await store.LoadAsync(run.RunId, attempt, cancellationToken).ConfigureAwait(false);
            continue;

            async Task<bool> Complete(InvocationOutcome o)
            {
                byte[] result;
                try
                {
                    result = WorkflowValues.Serialize(o.Result, definition.ResultType, WorkflowValues.MaxResultBytes, "workflow result");
                }
                catch (WorkflowException ex)
                {
                    return await Finish("failed", null, ex.Code, ex.Message, o.Attributes).ConfigureAwait(false);
                }

                return await Finish("completed", result, null, null, o.Attributes).ConfigureAwait(false);
            }

            Task<bool> Fault(InvocationOutcome o)
            {
                // An orchestration fault retries under the activation job's own policy; the last execution fails the run
                // (or, for a cleanup, records the cleanup as failed under the original reason).
                if (o.Error is WorkflowException { Code: RunwickErrorCodes.WorkflowOwnershipLost } or OperationCanceledException
                    || job.ExecutionNumber < job.MaxExecutions)
                {
                    ExceptionDispatchInfo.Throw(o.Error!);
                }

                var message = o.Error!.GetType().Name + ": " + o.Error.Message;
                return compensating ? Compensated(RunwickErrorCodes.WorkflowHandlerFailed + ": " + message, o.Attributes)
                    : cleanup
                    ? Abandoned("failed", RunwickErrorCodes.WorkflowHandlerFailed + ": " + message, o.Attributes)
                    : Finish("failed", null, RunwickErrorCodes.WorkflowHandlerFailed, message, o.Attributes);
            }

            Task<bool> Finish(string state, byte[]? value, string? code, string? message, IReadOnlyDictionary<string, string> attributes) =>
                store.FinishAsync(run.RunId, attempt, state, value, code, message, attributes, scope, cancellationToken);

            async Task<bool> Compensated(string? error, IReadOnlyDictionary<string, string> attributes)
            {
                await store.EndCompensationAsync(run.RunId, attempt, error, attributes, scope, cancellationToken).ConfigureAwait(false);
                return true;
            }

            // cancelled or timed_out, with the cleanup's status when one ran (24 §8).
            Task<bool> Abandoned(string? cleanupState, string? cleanupError, IReadOnlyDictionary<string, string> attributes) =>
                store.FinishAsync(run.RunId, attempt, reason!, null,
                    reason == "cancelled" ? RunwickErrorCodes.WorkflowCancelled : RunwickErrorCodes.WorkflowTimedOut,
                    reason == "cancelled" ? "The run was cancelled." : "The run passed its deadline.",
                    attributes, scope, cancellationToken, cleanupState, cleanupError);
        }
    }

    /// <summary>
    /// Cooperative abandonment of a running invocation: wakes at the deadline or every <see cref="AbandonPoll"/>, reads the
    /// latched reason (latching <c>timed_out</c> once due) and abandons the invocation when there is one.
    /// </summary>
    async Task WatchAsync(RunSnapshot run, WorkflowContext context, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = AbandonPoll;
            if (run.DeadlineAt is { } deadline && deadline - time.GetUtcNow() < wait)
            {
                wait = TimeSpan.FromTicks(Math.Max((deadline - time.GetUtcNow()).Ticks, TimeSpan.TicksPerMillisecond * 20));
            }

            try
            {
                await Task.Delay(wait, time, ct).ConfigureAwait(false);
                if (await store.AbandonReasonAsync(run.RunId, ct).ConfigureAwait(false) is not null)
                {
                    context.Abandon();
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return; // the invocation ended
            }
#pragma warning disable CA1031 // A failing poll only delays the abandonment; the next poll or activation still sees the reason.
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }
}
