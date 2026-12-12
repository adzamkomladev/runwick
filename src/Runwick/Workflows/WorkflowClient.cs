using Runwick.Registration;

namespace Runwick.Workflows;

internal sealed class WorkflowClient(WorkflowRegistry workflows, JobRegistry jobs, IServiceProvider services, TimeProvider time) : IWorkflowClient
{
    // Resolved on first use: a store without workflows fails at start-up with workflows_unsupported, not here.
    IWorkflowStore Store => (IWorkflowStore?)services.GetService(typeof(IWorkflowStore))
        ?? throw new WorkflowException(RunwickErrorCodes.WorkflowsUnsupported, "Workflows are not supported by this store yet.");

    public Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, WorkflowStartOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        return Store.StartAsync(workflows.NewRun(input, jobs, options?.BusinessId, options?.Timeout, options?.Attributes).Run, ct);
    }

    public async Task<SignalReceipt> SignalAsync<T>(WorkflowRunId runId, string eventName, T payload, string messageId, string? correlationId = null,
        CancellationToken ct = default)
    {
        if (correlationId is not null && !Identifiers.IsKey(correlationId))
        {
            throw new ArgumentException("A correlation ID is 1–512 UTF-8 bytes without control characters.", nameof(correlationId));
        }

        if (!Identifiers.IsName(eventName))
        {
            throw new ArgumentException("Event names follow the name grammar (1–128 of A-Z a-z 0-9 . _ -).", nameof(eventName));
        }

        if (!Identifiers.IsKey(messageId))
        {
            throw new ArgumentException("A message ID is 1–512 UTF-8 bytes without control characters.", nameof(messageId));
        }

        var bytes = WorkflowValues.Serialize(payload, typeof(T), WorkflowValues.MaxSignalBytes, "signal payload");
        var disposition = await Store.SignalAsync(runId.Value, eventName, correlationId, messageId, bytes, ct).ConfigureAwait(false)
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.");
        return new SignalReceipt(runId, messageId, disposition);
    }

    public async Task<bool> CancelAsync(WorkflowRunId runId, CancellationToken ct = default) =>
        await Store.AbandonAsync(runId.Value, "cancelled", whenDue: false, ct).ConfigureAwait(false)
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.");

    public async Task<WorkflowStatus?> GetAsync(WorkflowRunId runId, CancellationToken ct = default) =>
        await Store.GetAsync(runId.Value, ct).ConfigureAwait(false) is { } r
            ? new WorkflowStatus(runId, r.Name, r.Version, r.BusinessId, r.State, r.ErrorCode, r.ErrorMessage, r.CreatedAt, r.UpdatedAt, r.CompletedAt,
                r.CleanupState, r.SuccessorRunId is { } next ? new WorkflowRunId(next) : null)
            : null;

    public async Task<WorkflowOutcome<TResult>> WaitForResultAsync<TResult>(WorkflowRunId runId, CancellationToken ct = default)
    {
        var delay = TimeSpan.FromMilliseconds(20);
        while (true)
        {
            var run = await Store.GetAsync(runId.Value, ct).ConfigureAwait(false)
                ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.");
            switch (run.State)
            {
                case "completed":
                    return new(WorkflowOutcomeStatus.Completed, run.Result is null ? default : WorkflowValues.Deserialize<TResult>(run.Result), null);
                case "failed" or "cancelled" or "timed_out":
                    var status = run.State switch { "failed" => WorkflowOutcomeStatus.Failed, "cancelled" => WorkflowOutcomeStatus.Cancelled, _ => WorkflowOutcomeStatus.TimedOut };
                    return new(status, default, new WorkflowError(run.ErrorCode ?? "",
                        (run.ErrorMessage ?? "") + (run.CleanupState is { } c ? $" Cleanup {c}." : "")));
                case "continued":
                    runId = new WorkflowRunId(run.SuccessorRunId!.Value); // the logical result is the chain's (24 §9)
                    continue;
            }

            // shortcut: polls (20 ms doubling to 1 s); use a completion notification when the result wait matters for latency.
            await Task.Delay(delay, time, ct).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.TicksPerSecond));
        }
    }
}
