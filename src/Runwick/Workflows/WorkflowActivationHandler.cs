using System.Runtime.ExceptionServices;

namespace Runwick.Workflows;

/// <summary>
/// Handles one activation (24 §1, §4): claim the run, call the handler from the top, then complete or park the run in the
/// same store transaction that completes this job. A stale activation finishes as a no-op.
/// </summary>
internal sealed class WorkflowActivationHandler(
    WorkflowRegistry registry, IWorkflowStore store, IJobContext job, IServiceProvider scope, TimeProvider time) : IJobHandler<WorkflowActivation>
{
    public async Task HandleAsync(WorkflowActivation activation, CancellationToken cancellationToken)
    {
        var attempt = job.AttemptId.Value;
        var run = await store.ClaimAsync(activation.RunId, activation.ActivationSeq, activation.WaitId, job.JobId.Value, attempt,
            registry.Supports, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return;
        }

        var definition = registry.Find(run.Name, run.Version)!;
        while (true)
        {
            var input = WorkflowValues.Deserialize(run.Input, definition.InputType)!;
            var context = new WorkflowContext(run, store, attempt, time, cancellationToken);
            var outcome = await context.RunAsync((wf, ct) => definition.Invoke(scope, input, wf, ct)).ConfigureAwait(false);
            switch (outcome.Kind)
            {
                case InvocationKind.Completed:
                    byte[] result;
                    try
                    {
                        result = WorkflowValues.Serialize(outcome.Result, definition.ResultType, WorkflowValues.MaxResultBytes, "workflow result");
                    }
                    catch (WorkflowException ex)
                    {
                        await Finish("failed", null, ex.Code, ex.Message).ConfigureAwait(false);
                        return;
                    }

                    await Finish("completed", result, null, null).ConfigureAwait(false);
                    return;
                case InvocationKind.NeedsAttention:
                    await Finish("needs_attention", null, outcome.Code, outcome.Message).ConfigureAwait(false);
                    return;
                case InvocationKind.Park:
                    if (await store.ParkAsync(run.RunId, attempt, outcome.Waits, outcome.Attributes, scope, cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    // A message arrived while the run was running: it is consumed now, so continue in this activation.
                    run = await store.LoadAsync(run.RunId, attempt, cancellationToken).ConfigureAwait(false);
                    continue;
                default:
                    // An orchestration fault retries under the activation job's own policy; the last execution fails the run.
                    if (outcome.Error is WorkflowException { Code: RunwickErrorCodes.WorkflowOwnershipLost } or OperationCanceledException
                        || job.ExecutionNumber < job.MaxExecutions)
                    {
                        ExceptionDispatchInfo.Throw(outcome.Error!);
                    }

                    await Finish("failed", null, RunwickErrorCodes.WorkflowHandlerFailed, outcome.Error!.GetType().Name + ": " + outcome.Error.Message).ConfigureAwait(false);
                    return;
            }

            Task Finish(string state, byte[]? value, string? code, string? message) =>
                store.FinishAsync(run.RunId, attempt, state, value, code, message, outcome.Attributes, scope, cancellationToken);
        }
    }
}
