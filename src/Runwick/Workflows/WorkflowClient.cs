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
        var definition = workflows.ForInput(input.GetType())
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotRegistered, $"No workflow is registered for {input.GetType().Name}.");
        var runId = Guid.CreateVersion7();
        var businessId = options?.BusinessId ?? runId.ToString("D");
        if (!Identifiers.IsKey(businessId))
        {
            throw new ArgumentException("A business ID is 1–512 UTF-8 bytes without control characters.", nameof(options));
        }

        var bytes = WorkflowValues.Serialize(input, definition.InputType, WorkflowValues.MaxInputBytes, "workflow input");
        var queue = jobs.ByType(typeof(WorkflowActivation))!.Queue;
        return Store.StartAsync(new NewRun(runId, jobs.Application, definition.Name, definition.Version, queue, businessId, bytes,
            WorkflowValues.InputDigest(bytes)), ct);
    }

    public async Task<SignalReceipt> SignalAsync<T>(WorkflowRunId runId, string eventName, T payload, string messageId, CancellationToken ct = default)
    {
        if (!Identifiers.IsName(eventName))
        {
            throw new ArgumentException("Event names follow the name grammar (1–128 of A-Z a-z 0-9 . _ -).", nameof(eventName));
        }

        if (!Identifiers.IsKey(messageId))
        {
            throw new ArgumentException("A message ID is 1–512 UTF-8 bytes without control characters.", nameof(messageId));
        }

        var bytes = WorkflowValues.Serialize(payload, typeof(T), WorkflowValues.MaxSignalBytes, "signal payload");
        var disposition = await Store.SignalAsync(runId.Value, eventName, messageId, bytes, ct).ConfigureAwait(false)
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.");
        return new SignalReceipt(runId, messageId, disposition);
    }

    public async Task<WorkflowStatus?> GetAsync(WorkflowRunId runId, CancellationToken ct = default) =>
        await Store.GetAsync(runId.Value, ct).ConfigureAwait(false) is { } r
            ? new WorkflowStatus(runId, r.Name, r.Version, r.BusinessId, r.State, r.ErrorCode, r.ErrorMessage, r.CreatedAt, r.UpdatedAt, r.CompletedAt)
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
                case "failed":
                    return new(WorkflowOutcomeStatus.Failed, default, new WorkflowError(run.ErrorCode ?? "", run.ErrorMessage ?? ""));
            }

            // shortcut: polls (20 ms doubling to 1 s); use a completion notification when the result wait matters for latency.
            await Task.Delay(delay, time, ct).ConfigureAwait(false);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.TicksPerSecond));
        }
    }
}
