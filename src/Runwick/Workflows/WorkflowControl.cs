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
    /// Satisfies the failed step with the JSON <paramref name="json"/>, bound to the step's recorded result type with the run's
    /// serializer profile (runwick.json v1); JSON that does not bind is <c>workflow_result_type_mismatch</c>. A void step takes
    /// <c>null</c> and records an explicit empty success.
    /// </summary>
    Task<StoreReply<WorkflowControlResult>> SupplyResultAsync(WorkflowCommand command, string stepId, string json, CancellationToken ct = default);

    /// <summary>Ends an open sleep early (24 §17.4): the wait resolves and the run wakes, as when its timer fires.</summary>
    Task<StoreReply<WorkflowControlResult>> WakeAsync(WorkflowCommand command, string waitId, CancellationToken ct = default);

    Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork = false, CancellationToken ct = default);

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

    async Task<StoreReply<WorkflowControlResult>> Apply(WorkflowCommand command, WorkflowAction action, CancellationToken ct)
    {
        var reply = await Store.ControlAsync(command, action, ct).ConfigureAwait(false);
        // After the command's transition committed (or was refused): one decision each, a replay counted as such (24 §19.1).
        var result = reply.Value is null ? "refused" : reply.Replayed ? "replayed" : "applied";
        WorkflowTelemetry.Intervention(command.RunId, action.Kind, result, reply.Error?.Code);
        if (result == "applied")
        {
            switch (action.Kind)
            {
                case WorkflowAction.Fork:
                    WorkflowTelemetry.Started(action.NewRun!.Name, "fork");
                    break;
                case WorkflowAction.EditAndRerun:
                    WorkflowTelemetry.Started(action.NewRun!.Name, "edit");
                    break;
                case WorkflowAction.Rerun when await RunNameAsync(command.RunId).ConfigureAwait(false) is { } name:
                    WorkflowTelemetry.Rerun(name);
                    break;
            }
        }

        return reply;
    }

    /// <summary>The run's name for a metric label, best effort: the command has committed, so a failed read only loses the count.</summary>
    async Task<string?> RunNameAsync(Guid runId)
    {
        try
        {
            return (await Store.GetAsync(runId, CancellationToken.None).ConfigureAwait(false))?.Name;
        }
#pragma warning disable CA1031 // telemetry never replaces a committed command's reply (24 §19)
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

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

    public async Task<StoreReply<WorkflowControlResult>> SupplyResultAsync(WorkflowCommand command, string stepId, string json, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > WorkflowValues.MaxResultBytes)
        {
            return Refuse(StoreStatus.InvalidRequest, RunwickErrorCodes.WorkflowLimitExceeded, "The supplied result is over the result limit.");
        }

        WorkflowAction action;
        try
        {
            action = new WorkflowAction(WorkflowAction.SupplyResult)
            {
                StepId = stepId,
                SuppliedDigest = Convert.ToHexStringLower(WorkflowValues.InputDigest(System.Text.Encoding.UTF8.GetBytes(json))),
            };
        }
        catch (WorkflowException)
        {
            return Refuse(StoreStatus.InvalidRequest, "workflow_result_type_mismatch", "The supplied result is not valid workflow JSON.");
        }

        var read = await Store.ReadRunMetadataAsync(command.RunId, ct).ConfigureAwait(false);
        if (read is null || read.Head.Revision != command.ExpectedRevision
            || (command.ExpectedGeneration is { } generation && generation != read.Head.Generation))
        {
            // A successful supply always advances the revision. Ask the receipt
            // protocol before looking for a step a subsequent rerun may have removed.
            return await Apply(command, action, ct).ConfigureAwait(false);
        }

        var step = read.Steps.FirstOrDefault(s => s.StepId == stepId && s.Kind == "step");
        if (step is null)
        {
            return Refuse(StoreStatus.NotFound, "workflow_step_not_found");
        }

        // The type is the step's own recorded one, never one the caller names (24 §17.4).
        byte[] bytes;
        try
        {
            if (step.ResultType == "void")
            {
                bytes = json.Trim() == "null" ? "null"u8.ToArray() : throw new JsonException("A void step takes null.");
            }
            else
            {
                var type = ResolveType(step.ResultType) ?? throw new JsonException($"The step's result type {step.ResultType ?? "(not recorded)"} is not loaded here.");
                var value = JsonSerializer.Deserialize(json, type, RunwickJsonProfile.V1.Options);
                bytes = WorkflowValues.Serialize(value, type, WorkflowValues.MaxResultBytes, "supplied result");
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return Refuse(StoreStatus.InvalidRequest, "workflow_result_type_mismatch", $"The value does not bind to the result type of step '{step.Name}'.");
        }
        catch (WorkflowException ex)
        {
            return Refuse(StoreStatus.InvalidRequest, ex.Code, ex.Message);
        }

        // A reusable step's digest includes its input, which is not stored
        // separately. Fence the exact digest we bound, not an inline digest
        // reconstructed from the result type alone.
        var reply = await Apply(command, action with { Value = bytes, ResultType = step.ResultType, ExpectedStepDigest = step.FailedDigest }, ct)
            .ConfigureAwait(false);
        if (reply.Value is not null && !reply.Replayed)
        {
            WorkflowTelemetry.Resolved(Telemetry.Telemetry.StepName(step.Name), "operator", "succeeded", bytes.Length);
        }

        return reply;
    }

    /// <summary>A recorded type name (<see cref="Type.FullName"/>) among the loaded assemblies; null when none has it.</summary>
    internal static Type? ResolveType(string? name) => name is null ? null
        : Type.GetType(name, throwOnError: false) ?? AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name, throwOnError: false))
            .FirstOrDefault(t => t is not null);

    public Task<StoreReply<WorkflowControlResult>> WakeAsync(WorkflowCommand command, string waitId, CancellationToken ct = default) =>
        Apply(command, new WorkflowAction(WorkflowAction.Wake) { WaitId = waitId }, ct);

    public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork = false, CancellationToken ct = default) =>
        Store.PreviewRerunAsync(runId, stepId, fork, ct);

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

        // The store copies the source's input; the new run keeps the pinned version and gets a fresh ID and binding. It runs on this
        // host's activation queue, the one management authorized Start on (24 §17.1): a host without one cannot fork.
        if (Queue.Length == 0)
        {
            return Refuse(StoreStatus.InvalidRequest, RunwickErrorCodes.WorkflowNotRegistered, "This host has no workflow activation queue to fork onto.");
        }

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
        // A cancellation part-way stops the list: the items already applied keep their answers and the rest say not_attempted.
        var replies = new List<StoreReply<WorkflowControlResult>>(items.Count);
        foreach (var item in items)
        {
            if (ct.IsCancellationRequested)
            {
                replies.Add(Refuse(StoreStatus.CommandExpired, "not_attempted", "The bulk request was cancelled before this item."));
                continue;
            }

            try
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
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Sent but not answered: resending the same command ID resolves it (its receipt decides).
                replies.Add(Refuse(StoreStatus.CommandExpired, "outcome_unknown", "The bulk request was cancelled while this item was sent."));
            }
        }

        return replies;
    }

    // A management host without workflows has no activation job registered: no queue for a new run.
    string Queue => jobs.ByType(typeof(WorkflowActivation))?.Queue ?? "";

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
            if ((await store.StartAsync(run, cancellationToken).ConfigureAwait(false)).Created)
            {
                WorkflowTelemetry.Started(run.Name, "start");
            }
        }
        catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowStartConflict)
        {
            throw new PermanentJobFailureException(ex.Code, ex.Message, ex);
        }
    }
}
