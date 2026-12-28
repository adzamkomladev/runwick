using Runwick.Dispatching;
using Runwick.Registration;

namespace Runwick.Workflows;

internal sealed class WorkflowClient(WorkflowRegistry workflows, JobRegistry jobs, IServiceProvider services, TimeProvider time, LocalAdmission admission) : IWorkflowClient
{
    async Task<IDisposable> EnterAsync(CancellationToken ct) =>
        await admission.TryEnterAsync(ct).ConfigureAwait(false) ?? throw new LocalCapacityExceededException();

    IWorkflowStore Store => (IWorkflowStore?)services.GetService(typeof(IWorkflowStore))
        ?? throw new WorkflowException(RunwickErrorCodes.WorkflowsUnsupported, "No workflow store is registered: configure a PostgreSQL, SQLite or Redis store.");

    public async Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, WorkflowStartOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var lease = await EnterAsync(ct).ConfigureAwait(false);
        using var span = WorkflowTelemetry.Scope(WorkflowTelemetry.StartSpan); // the run stores this span's context (24 §19.3)
        var run = workflows.NewRun(input, jobs, options?.BusinessId, options?.Timeout, options?.Attributes).Run;
        span.Activity?.SetTag("runwick.workflow.name", Telemetry.Telemetry.WorkflowName(run.Name));
        var start = await Store.StartAsync(run, ct).ConfigureAwait(false);
        span.Activity?.SetTag("runwick.workflow.run_id", start.RunId.Value.ToString("D"));
        span.Activity?.SetTag("runwick.result", start.Created ? "created" : "reused");
        if (start.Created)
        {
            WorkflowTelemetry.Started(run.Name, "start");
        }

        return start;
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

        using var lease = await EnterAsync(ct).ConfigureAwait(false);
        var bytes = workflows.Codec.Serialize(payload, typeof(T), WorkflowValues.MaxSignalBytes, "signal payload");
        SignalDisposition? disposition;
        using (var span = WorkflowTelemetry.Scope(WorkflowTelemetry.SignalSpan, runId: runId.Value))
        {
            disposition = await Store.SignalAsync(runId.Value, eventName, correlationId, messageId, bytes, ct).ConfigureAwait(false);
            span.Activity?.SetTag("runwick.result", disposition?.ToString() ?? "not_found");
        }

        WorkflowTelemetry.Signal(disposition);
        return new SignalReceipt(runId, messageId, disposition
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist."));
    }

    public async Task<bool> CancelAsync(WorkflowRunId runId, CancellationToken ct = default)
    {
        using var lease = await EnterAsync(ct).ConfigureAwait(false);
        return await Store.AbandonAsync(runId.Value, "cancelled", whenDue: false, ct).ConfigureAwait(false)
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.");
    }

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
                case "completed" when run.DetailExpiredAt is not null:
                    // Retention removed the result (24 §17.6): say so rather than hand out a default value the run never produced.
                    throw new WorkflowException("detail_expired", $"The result of workflow run {runId} expired at {run.DetailExpiredAt:O}.");
                case "completed":
                    return new(WorkflowOutcomeStatus.Completed, run.Result is null ? default : workflows.Codec.Deserialize<TResult>(run.Result), null);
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
