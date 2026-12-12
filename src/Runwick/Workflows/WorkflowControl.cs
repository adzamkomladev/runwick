using System.Text.Json;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Serialization;

namespace Runwick.Workflows;

/// <summary>One item of a bulk command (24 §13.7): its own command, and the step for a retry.</summary>
internal sealed record WorkflowBulkItem(string Action, WorkflowCommand Command, string? StepId = null);

/// <summary>
/// Operator transitions on workflow runs (24 §13), for the management session (B5). Every command carries a command ID, expected
/// revision (and generation where the action needs it), actor and reason, and is applied atomically with a receipt and a history
/// row: a repeated command ID replays the original answer and changes nothing. This service only validates and shapes the
/// request; the store decides under the run lock.
/// </summary>
internal interface IWorkflowControl
{
    Task<StoreReply<WorkflowControlResult>> PauseAsync(WorkflowCommand command, CancellationToken ct = default);

    Task<StoreReply<WorkflowControlResult>> ResumeAsync(WorkflowCommand command, CancellationToken ct = default);

    Task<StoreReply<WorkflowControlResult>> CancelAsync(WorkflowCommand command, CancellationToken ct = default);

    /// <summary>Retries the failed step of a <c>needs_attention</c> run with a fresh attempt budget and the same idempotency key.</summary>
    Task<StoreReply<WorkflowControlResult>> RetryStepAsync(WorkflowCommand command, string stepId, CancellationToken ct = default);

    /// <summary>
    /// Satisfies the failed step with <paramref name="value"/>. <paramref name="resultType"/> is the step's declared result type
    /// (null for a void step, which records an explicit empty success); a type the step was not declared with is refused.
    /// </summary>
    Task<StoreReply<WorkflowControlResult>> SupplyResultAsync(WorkflowCommand command, string stepId, object? value, Type? resultType,
        CancellationToken ct = default);

    Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, CancellationToken ct = default);

    /// <summary>Reruns from a step in place: a new generation; the step and later work are superseded (kept as history).</summary>
    Task<StoreReply<WorkflowControlResult>> RerunAsync(WorkflowCommand command, string stepId, CancellationToken ct = default);

    /// <summary>A new independent run that inherits the results before <paramref name="stepId"/>, with the source's input and version.</summary>
    Task<StoreReply<WorkflowControlResult>> ForkAsync(WorkflowCommand command, string stepId, string? businessId = null, CancellationToken ct = default);

    /// <summary>A new run of the source's workflow version with a replacement input; it reuses nothing.</summary>
    Task<StoreReply<WorkflowControlResult>> EditAndRerunAsync(WorkflowCommand command, object input, string? businessId = null, CancellationToken ct = default);

    /// <summary>Runs the developer-registered undo of each given succeeded step, latest first (24 §13.6).</summary>
    Task<StoreReply<WorkflowControlResult>> CompensateAsync(WorkflowCommand command, IReadOnlyList<string> stepIds, CancellationToken ct = default);

    /// <summary>Pause, resume, cancel or retry over an explicit list; one command, receipt and outcome per item, in order.</summary>
    Task<IReadOnlyList<StoreReply<WorkflowControlResult>>> BulkAsync(IReadOnlyList<WorkflowBulkItem> items, CancellationToken ct = default);
}

internal sealed class WorkflowControl(WorkflowRegistry registry, JobRegistry jobs, IServiceProvider services, TimeProvider time) : IWorkflowControl
{
    IWorkflowStore Store => (IWorkflowStore?)services.GetService(typeof(IWorkflowStore))
        ?? throw new WorkflowException(RunwickErrorCodes.WorkflowsUnsupported, "No workflow store is registered: configure a PostgreSQL, SQLite or Redis store.");

    Task<StoreReply<WorkflowControlResult>> Apply(WorkflowCommand command, WorkflowAction action, CancellationToken ct) =>
        Store.ControlAsync(command, action, ct);

    StoreReply<WorkflowControlResult> Refuse(StoreStatus status, string code, string? detail = null) =>
        StoreReply<WorkflowControlResult>.NoEffect(status, new StoreError(code, Detail: detail), time.GetUtcNow());

    public Task<StoreReply<WorkflowControlResult>> PauseAsync(WorkflowCommand command, CancellationToken ct = default) =>
        Apply(command, new WorkflowAction(WorkflowAction.Pause), ct);

    public Task<StoreReply<WorkflowControlResult>> ResumeAsync(WorkflowCommand command, CancellationToken ct = default) =>
        Apply(command, new WorkflowAction(WorkflowAction.Resume), ct);

    public Task<StoreReply<WorkflowControlResult>> CancelAsync(WorkflowCommand command, CancellationToken ct = default) =>
        Apply(command, new WorkflowAction(WorkflowAction.Cancel), ct);

    public Task<StoreReply<WorkflowControlResult>> RetryStepAsync(WorkflowCommand command, string stepId, CancellationToken ct = default) =>
        Apply(command, new WorkflowAction(WorkflowAction.RetryStep) { StepId = stepId }, ct);

    public Task<StoreReply<WorkflowControlResult>> SupplyResultAsync(WorkflowCommand command, string stepId, object? value, Type? resultType,
        CancellationToken ct = default)
    {
        byte[] bytes;
        try
        {
            bytes = WorkflowValues.Serialize(value, resultType ?? typeof(object), WorkflowValues.MaxResultBytes, "supplied result");
        }
        catch (WorkflowException ex)
        {
            return Task.FromResult(Refuse(StoreStatus.InvalidRequest, ex.Code, ex.Message));
        }

        // The type name is checked against the saved step's digest, which recorded the declared result type (24 §2.4).
        return Apply(command, new WorkflowAction(WorkflowAction.SupplyResult)
        {
            StepId = stepId, Value = bytes, ResultType = resultType is null ? "void" : resultType.FullName ?? resultType.Name,
        }, ct);
    }

    public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, CancellationToken ct = default) => Store.PreviewRerunAsync(runId, stepId, ct);

    public Task<StoreReply<WorkflowControlResult>> RerunAsync(WorkflowCommand command, string stepId, CancellationToken ct = default) =>
        command.ExpectedGeneration is null
            ? Task.FromResult(Refuse(StoreStatus.InvalidRequest, "invalid_request", "A rerun needs the expected generation."))
            : Apply(command, new WorkflowAction(WorkflowAction.Rerun) { StepId = stepId }, ct);

    public async Task<StoreReply<WorkflowControlResult>> ForkAsync(WorkflowCommand command, string stepId, string? businessId = null,
        CancellationToken ct = default)
    {
        if (command.ExpectedGeneration is null)
        {
            return Refuse(StoreStatus.InvalidRequest, "invalid_request", "A fork needs the expected generation.");
        }

        if (await Store.GetAsync(command.RunId, ct).ConfigureAwait(false) is not { } source)
        {
            return Refuse(StoreStatus.NotFound, RunwickErrorCodes.WorkflowNotFound);
        }

        // The store copies the source's input; the new run keeps the pinned version and gets a fresh ID and binding.
        var runId = Guid.CreateVersion7();
        if (Binding(businessId, runId) is { } invalid)
        {
            return invalid;
        }

        var run = new NewRun(runId, jobs.Application, source.Name, source.Version, Queue, businessId ?? runId.ToString("D"), [], [],
            registry.Find(source.Name, source.Version)?.Timeout);
        return await Apply(command, new WorkflowAction(WorkflowAction.Fork) { StepId = stepId, NewRun = run, BusinessId = businessId }, ct).ConfigureAwait(false);
    }

    public async Task<StoreReply<WorkflowControlResult>> EditAndRerunAsync(WorkflowCommand command, object input, string? businessId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await Store.GetAsync(command.RunId, ct).ConfigureAwait(false) is not { } source)
        {
            return Refuse(StoreStatus.NotFound, RunwickErrorCodes.WorkflowNotFound);
        }

        if (registry.Find(source.Name, source.Version) is not { } definition)
        {
            return Refuse(StoreStatus.InvalidRequest, RunwickErrorCodes.WorkflowNotRegistered, $"{source.Name} version {source.Version} is not registered here.");
        }

        NewRun run;
        try
        {
            run = registry.NewRun(input, jobs, businessId, null, null, definition).Run;
        }
        catch (Exception ex) when (ex is WorkflowException or ArgumentException)
        {
            return Refuse(StoreStatus.InvalidRequest, ex is WorkflowException w ? w.Code : "invalid_request", ex.Message);
        }

        return await Apply(command, new WorkflowAction(WorkflowAction.EditAndRerun) { NewRun = run, BusinessId = businessId }, ct).ConfigureAwait(false);
    }

    public async Task<StoreReply<WorkflowControlResult>> CompensateAsync(WorkflowCommand command, IReadOnlyList<string> stepIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stepIds);
        if (stepIds.Count is 0 or > 100 || stepIds.Distinct(StringComparer.Ordinal).Count() != stepIds.Count)
        {
            return Refuse(StoreStatus.InvalidRequest, "invalid_request", "Name 1 to 100 distinct steps.");
        }

        if (await Store.GetAsync(command.RunId, ct).ConfigureAwait(false) is not { } source)
        {
            return Refuse(StoreStatus.NotFound, RunwickErrorCodes.WorkflowNotFound);
        }

        // Only the steps the registered handler declared undo operations for; the store checks each target's name against them.
        var undoable = registry.Find(source.Name, source.Version)?.Undoable ?? [];
        return await Apply(command, new WorkflowAction(WorkflowAction.Compensate) { Steps = stepIds, Undoable = undoable }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StoreReply<WorkflowControlResult>>> BulkAsync(IReadOnlyList<WorkflowBulkItem> items, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count > 200)
        {
            return [Refuse(StoreStatus.InvalidRequest, "invalid_request", "A bulk command has at most 200 items.")];
        }

        // The target set is the explicit list: nothing is added while it runs. Each item stands alone.
        var replies = new List<StoreReply<WorkflowControlResult>>(items.Count);
        foreach (var item in items)
        {
            replies.Add(item.Action switch
            {
                WorkflowAction.Pause => await PauseAsync(item.Command, ct).ConfigureAwait(false),
                WorkflowAction.Resume => await ResumeAsync(item.Command, ct).ConfigureAwait(false),
                WorkflowAction.Cancel => await CancelAsync(item.Command, ct).ConfigureAwait(false),
                WorkflowAction.RetryStep when item.StepId is { } step => await RetryStepAsync(item.Command, step, ct).ConfigureAwait(false),
                _ => Refuse(StoreStatus.InvalidRequest, "invalid_request", $"Bulk supports pause, resume, cancel and retry, not {item.Action}."),
            });
        }

        return replies;
    }

    string Queue => jobs.ByType(typeof(WorkflowActivation))!.Queue;

    StoreReply<WorkflowControlResult>? Binding(string? businessId, Guid runId) =>
        businessId is null || Identifiers.IsKey(businessId) ? null
            : Refuse(StoreStatus.InvalidRequest, "invalid_request", $"Business ID of run {runId}: 1–512 UTF-8 bytes without control characters.");
}

/// <summary>
/// Starts a workflow from an ordinary job (24 §14): the outbox and schedules deliver this job, and its handler starts the run.
/// The business ID deduplicates at the destination; without one the job ID is used, so retries of one delivery or one schedule
/// occurrence start one run.
/// </summary>
internal sealed class WorkflowStartIntentHandler(WorkflowRegistry registry, JobRegistry jobs, IWorkflowStore store, IJobContext job)
    : IJobHandler<WorkflowStartIntent>
{
    public async Task HandleAsync(WorkflowStartIntent intent, CancellationToken cancellationToken)
    {
        var definition = registry.Newest(intent.Workflow)
            ?? throw new PermanentJobFailureException(RunwickErrorCodes.WorkflowNotRegistered, $"No workflow {intent.Workflow} is registered.");
        NewRun run;
        try
        {
            var input = intent.Input.Deserialize(definition.InputType, RunwickJsonProfile.V1.Options)
                ?? throw new ArgumentException("The start intent has no input.");
            run = registry.NewRun(input, jobs, intent.BusinessId ?? job.JobId.Value.ToString("D"), null, intent.Attributes, definition).Run;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            throw new PermanentJobFailureException("invalid_workflow_input", ex.Message, ex);
        }
        catch (WorkflowException ex)
        {
            throw new PermanentJobFailureException(ex.Code, ex.Message, ex);
        }

        try
        {
            await store.StartAsync(run, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowStartConflict)
        {
            throw new PermanentJobFailureException(ex.Code, ex.Message, ex);
        }
    }
}
