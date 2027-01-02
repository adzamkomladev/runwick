using Runwick.Protocol;
using Runwick.Serialization;

namespace Runwick.Workflows;

/// <summary>A run to create: a start, a child workflow (parent link set by the store from the wait) or a continuation.</summary>
internal sealed record NewRun(Guid RunId, string Application, string Name, int Version, string Queue, string BusinessId, byte[] Input, byte[] InputDigest,
    TimeSpan? Timeout = null)
{
    /// <summary>Attributes set at start (decision 13), validated against the limits of 24 §2.4.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    /// <summary>The W3C <c>traceparent</c> of the start (18 §2.2, 24 §19.3): every activation of the run links to it. Null when none.</summary>
    public string? TraceParent { get; init; }

    /// <summary>
    /// A management start's command ID (24 §14.1): the store keeps it with the name, business ID and start fingerprint, and refuses
    /// it (<c>command_conflict</c>) for another request. Null for every other start path.
    /// </summary>
    public Guid? CommandId { get; init; }
}

/// <summary>The start receipt rule every store applies (24 §14.1).</summary>
internal static class StartCommand
{
    /// <summary>A stored start command ID resent with another name, business ID or start fingerprint is refused; the same request goes on.</summary>
    public static void Check(NewRun run, string name, string businessId, byte[] digest)
    {
        if (name != run.Name || businessId != run.BusinessId || !digest.AsSpan().SequenceEqual(run.InputDigest))
        {
            throw new WorkflowException(RunwickErrorCodes.CommandConflict, $"Command ID {run.CommandId} was used for another start request.");
        }
    }
}

internal sealed record SavedStep(
    string StepId, int Ordinal, string Kind, string Name, string? Key, int Occurrence, byte[] Digest,
    string State, byte[]? Result, string? ErrorCode, string? ErrorMessage, int Attempts)
{
    /// <summary>The execution generation that produced the step (24 §13.4); inherited steps keep theirs.</summary>
    public int Generation { get; init; } = 1;

    /// <summary>The declared result type's name (the one in the digest), so a supplied result can be bound to it (24 §17.4).</summary>
    public string? ResultType { get; init; }

    /// <summary>Recorded dependencies (24 §19.8): the steps and waits whose results the handler had when it called this step. Null: not recorded.</summary>
    public IReadOnlyList<string>? DependsOn { get; init; }

    /// <summary>
    /// A claim or load carries no step results (24 §2.2): true when the step has a stored result that was left out, which replay reads
    /// with <see cref="IWorkflowStore.ReadValuesAsync"/> when the handler asks for it. Patch markers keep their (one-byte) result.
    /// </summary>
    public bool Deferred { get; init; }
}

/// <summary>
/// A step save as one fenced unit: the step row (null for the tries before a parked retry), its attempt rows and the changed
/// attributes. A caller-transaction step (24 §15.3) writes it inside the user's own transaction.
/// </summary>
internal sealed record StepCheckpoint(Guid RunId, Guid AttemptId, string StepId, SavedStep? Step, IReadOnlyList<StepAttempt> Attempts,
    IReadOnlyDictionary<string, string> Attributes)
{
    /// <summary>
    /// The attribute snapshot's number within its attempt, taken with the snapshot (24 §15.2): a store that keeps it never lets an older
    /// snapshot of the same attempt replace a newer one. 0 when the caller does not order its snapshots.
    /// </summary>
    public long AttributeSeq { get; init; }

    public StepStop? Stop { get; init; }
}

/// <summary>One try of a step. <see cref="Usage"/> is the process-wide resource window of the try (24 §19.4), null when not recorded.</summary>
internal sealed record StepAttempt(int Attempt, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Outcome, string? ErrorCode,
    Management.AttemptResourceUsage? Usage = null);

/// <summary>
/// A durable wait (24 §2.2, §7): kind <c>event</c>, <c>read</c>, <c>sleep</c>, <c>retry</c>, <c>any</c>, <c>all</c>, <c>member</c>
/// (of the group <see cref="GroupId"/>), <c>job</c> or <c>workflow</c> (a child: <see cref="ChildId"/>, and its outcome in
/// <see cref="Result"/> or <see cref="ErrorCode"/>); state <c>open</c>, <c>resolved</c>, <c>timed_out</c> or <c>retired</c>.
/// <see cref="Seq"/> is the inbox message a resolution consumes and <see cref="Child"/> the job or run a park creates (not stored).
/// </summary>
internal sealed record WaitRecord(string WaitId, string Kind, string? EventName, DateTimeOffset? DueAt, string State, string? MessageId,
    string? CorrelationId = null, string? GroupId = null, Guid? ChildId = null, byte[]? Result = null, string? ErrorCode = null,
    string? ErrorMessage = null, long? Seq = null, object? Child = null)
{
    /// <summary>Store times of the wait (24 §19.4), filled when a run is loaded; null on a wait not yet stored.</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>The declared payload type's full name of an event, read or member wait, stored with the open wait (24 §17.4).</summary>
    public string? EventType { get; init; }

    /// <summary>Null for the handler, "cleanup" for cleanup, or "undo/" plus the target marker ID.</summary>
    public string? ReplayScope { get; init; }

    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>Recorded dependencies (24 §19.8) of an event, read, sleep, group, child or retry wait. Null: not recorded.</summary>
    public IReadOnlyList<string>? DependsOn { get; init; }

    /// <summary>Replay intent (24 §2.4, WF27). A retry carries its owner digest followed by the step digest (legacy: owner only). Null: none.</summary>
    public byte[]? Digest { get; init; }

    /// <summary>A loaded wait carries no child result: true when it has one, read on demand like a step's (<see cref="SavedStep.Deferred"/>).</summary>
    public bool Deferred { get; init; }
}

internal sealed record InboxMessage(long Seq, string EventName, string MessageId, byte[] Payload, string? ConsumedByWait,
    string? CorrelationId = null, DateTimeOffset AcceptedAt = default);

/// <summary>
/// What an activation sees after it claimed the run. <see cref="AbandonReason"/> set means cleanup mode (24 §8). Bounded metadata only
/// (24 §2.2): steps and waits without their results (<see cref="SavedStep.Deferred"/>) and only the inbox messages not yet consumed.
/// </summary>
internal sealed record RunSnapshot(
    Guid RunId, string Name, int Version, byte[] Input,
    IReadOnlyList<SavedStep> Steps,
    IReadOnlyDictionary<string, int> AttemptCounts,
    IReadOnlyList<WaitRecord> Waits,
    IReadOnlyList<InboxMessage> Inbox)
{
    public string? StopBefore { get; init; }

    public string? AbandonReason { get; init; }

    public DateTimeOffset? DeadlineAt { get; init; }

    public int ChainDepth { get; init; }

    /// <summary>The execution generation (24 §13): a rerun advances it, and with it every new step's idempotency key.</summary>
    public int Generation { get; init; } = 1;

    /// <summary>Stored attributes: the limit counts them, and setting a stored value the activation did not change writes nothing.</summary>
    public IReadOnlyDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>();

    /// <summary>Per step, the tries spent before its last operator retry or rerun: the attempt budget counts from there.</summary>
    public IReadOnlyDictionary<string, int> AttemptBase { get; init; } = new Dictionary<string, int>();

    /// <summary>Set while an operator compensation is requested (24 §13.6): the steps to undo, in order.</summary>
    public IReadOnlyList<SavedStep>? Compensation { get; init; }

    /// <summary>The application: part of every idempotency key.</summary>
    public string Application { get; init; } = "";

    public DateTimeOffset CreatedAt { get; init; }

    public string? Queue { get; init; }

    /// <summary>The start's stored <c>traceparent</c> (24 §19.3); null when none was stored.</summary>
    public string? TraceParent { get; init; }

    /// <summary>
    /// Set by a fresh claim (not a retake, not a reload): when the run became eligible (a wake's store time or a timer's due time)
    /// and when the claim committed, both store times, and the reason (<c>start</c>, <c>wake</c>, <c>timer</c>). 24 §19.4.
    /// </summary>
    public ActivationTiming? Activation { get; init; }

    /// <summary>The store time the snapshot was read at (the claim's commit time for a claim).</summary>
    public DateTimeOffset LoadedAt { get; init; }
}

/// <summary>
/// One activation's store times (24 §19.4): queue delay is <see cref="ClaimedAt"/> − <see cref="EligibleAt"/>. <see cref="Woke"/> are the
/// waits whose resolution outside an activation (a message, a child, a timer, a wake command) made this activation: exactly those
/// record a wait duration.
/// </summary>
internal sealed record ActivationTiming(long Seq, DateTimeOffset EligibleAt, DateTimeOffset ClaimedAt, string Reason)
{
    public IReadOnlyList<string> Woke { get; init; } = [];
}

internal sealed record RunRow(
    Guid RunId, string Name, int Version, string BusinessId, string State, byte[]? Result, string? ErrorCode, string? ErrorMessage,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? CompletedAt, string? CleanupState = null, Guid? SuccessorRunId = null)
{
    public long Revision { get; init; }

    public int Generation { get; init; }

    public bool Paused { get; init; }

    public string? CompensationState { get; init; }

    /// <summary>Set when retention removed the run's values (24 §17.6): its result is gone, never a default value.</summary>
    public DateTimeOffset? DetailExpiredAt { get; init; }
}

/// <summary>
/// An operator command on one run (24 §13): command ID, expected revision (and generation where the action needs it), actor and reason.
/// A repeated command ID replays the original answer; a stale revision or generation is a <c>VersionConflict</c>.
/// </summary>
internal sealed record WorkflowCommand(Guid CommandId, Guid RunId, long ExpectedRevision, ControlActor Actor, int? ExpectedGeneration = null)
{
    public DateTimeOffset? NotAfter { get; init; }
}

/// <summary>What an operator command does (24 §13). Fields beyond <see cref="Kind"/> are set by the control service per action.</summary>
internal sealed record WorkflowAction(string Kind)
{
    public const string Pause = "WorkflowPause", Resume = "WorkflowResume", Cancel = "WorkflowCancel", RetryStep = "WorkflowRetryStep",
        SupplyResult = "WorkflowSupplyResult", Rerun = "WorkflowRerun", Fork = "WorkflowFork", EditAndRerun = "WorkflowEditAndRerun",
        Compensate = "WorkflowCompensate", Wake = "WorkflowWake";

    /// <summary>Every operator command kind: the management audit operations of workflow commands (24 §17.3).</summary>
    public static readonly string[] All = [Pause, Resume, Cancel, RetryStep, SupplyResult, Rerun, Fork, EditAndRerun, Compensate, Wake];

    /// <summary>A branch can finish without ever reaching its named stop. Only an actual pause survives closure.</summary>
    public static bool CanResume(bool paused, string? stopBefore, bool closed) => paused || (!closed && stopBefore is not null);

    /// <summary>Wake: the open sleep to end early.</summary>
    public string? WaitId { get; init; }

    public string? StepId { get; init; }

    /// <summary>Supply-result: the serialized value and its contract type name (<c>void</c> for a void step).</summary>
    public byte[]? Value { get; init; }

    public string? ResultType { get; init; }

    // The failed step read during binding. Like ResultType this is a write
    // precondition, not part of the caller's receipt fingerprint.
    public byte[]? ExpectedStepDigest { get; init; }

    public bool CanSupply(string? storedType, byte[] digest) =>
        Value is not null && ResultType is not null && ResultType == storedType
        && ExpectedStepDigest is { Length: 32 } expected && expected.AsSpan().SequenceEqual(digest);

    /// <summary>The caller's canonical JSON digest, independent of the currently loaded step contract.</summary>
    public string? SuppliedDigest { get; init; }

    /// <summary>Fork and edit-and-rerun: the business ID the caller asked for (null: the new run's ID).</summary>
    public string? BusinessId { get; init; }

    /// <summary>Fork and edit-and-rerun: the new run (its ID is fresh per call and not part of the command's intent).</summary>
    public NewRun? NewRun { get; init; }

    /// <summary>Compensate: the step IDs to undo.</summary>
    public IReadOnlyList<string>? Steps { get; init; }

    /// <summary>Compensate: the step names the handler registered undo operations for.</summary>
    public IReadOnlyCollection<string>? Undoable { get; init; }

    /// <summary>Only caller choices belong to a receipt. A generated run ID or a type read from mutable history does not.</summary>
    public byte[] Fingerprint(Guid storeId, string application, WorkflowCommand command) =>
        CommandEnvelopes.Fingerprint(storeId, application, Kind, command.CommandId, command.NotAfter ?? DateTimeOffset.UnixEpoch, CanonicalValue.Object()
            .Add("actor", CommandEnvelopes.Actor(command.Actor))
            .Add("businessId", BusinessId)
            .Add("expectedGeneration", command.ExpectedGeneration ?? 0)
            .Add("expectedRevision", command.ExpectedRevision)
            .Add("input", NewRun is { Input.Length: > 0 } run ? Convert.ToHexStringLower(run.InputDigest) : null)
            .Add("resultType", (string?)null)
            .Add("run", Fingerprints.Uuid(command.RunId))
            .Add("step", StepId)
            .Add("steps", Steps is null ? null : string.Join(",", Steps))
            .Add("value", SuppliedDigest)
            .Add("wait", WaitId)
            .Build());
}

/// <summary>The answer to an operator command; <see cref="Effect"/> names what happened (e.g. <c>paused</c>, <c>pause_requested</c>).</summary>
internal sealed record WorkflowControlResult(Guid RunId, long Revision, int Generation, string State, string Effect, Guid? NewRunId = null);

/// <summary>A read-only rerun preview (24 §13.4). Empty <see cref="Blockers"/> means the rerun would be accepted at this revision.</summary>
internal sealed record RerunPreview(Guid RunId, long Revision, int Generation, string StepId, IReadOnlyList<string> Inherited,
    IReadOnlyList<string> Invalidated, IReadOnlyList<string> FreshInput, IReadOnlyList<string> ImpactedChildren, IReadOnlyList<string> Blockers)
{
    /// <summary>The child jobs among <see cref="ImpactedChildren"/> (the rest are child runs).</summary>
    public IReadOnlyList<string> ChildJobs { get; init; } = [];
}

/// <summary>One current step's contribution to comparison. Never includes keys, results, errors or usage records.</summary>
internal sealed record WorkflowAlignmentSample(Guid RunId, string Kind, string Name, string? ResultType, double AttemptMs)
{
    public static IEnumerable<WorkflowAlignmentSample> From(WorkflowRunRead run)
    {
        var times = run.Attempts.ToLookup(a => a.StepId, StringComparer.Ordinal);
        foreach (var step in run.Steps)
        {
            yield return new WorkflowAlignmentSample(run.Head.RunId, step.Kind, step.Name, step.ResultType,
                times[step.StepId].Sum(a => Math.Max(0, (a.EndedAt - a.StartedAt).TotalMilliseconds)));
        }
    }
}

/// <summary>Stores that can project one bounded side of Compare in a single snapshot (24 §18.4).</summary>
internal interface IWorkflowAlignmentStore
{
    Task<IReadOnlyList<WorkflowAlignmentSample>> ReadAlignmentAsync(Guid[] runIds, CancellationToken ct);
}

/// <summary>
/// Store side of workflows (24 §2.2, §2.3). Every write after the claim is fenced on <c>owner_attempt</c> and throws
/// <see cref="WorkflowException"/> <c>workflow_ownership_lost</c> when another attempt owns the run. Park and finish
/// settle the current activation job in the same transaction through the attempt's scope.
/// </summary>
internal interface IWorkflowStore
{
    /// <summary>Run row, business binding and the first activation in one transaction; an identical earlier start returns its run.</summary>
    Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct);

    /// <summary>
    /// Takes ownership for this activation, or returns null when the activation is stale (finishes as a no-op). A timer
    /// activation (<paramref name="waitId"/> set) claims only while its wait is open and resolves it as timed out or slept.
    /// </summary>
    Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
        Func<string, int, bool> supported, CancellationToken ct);

    /// <summary>Reads the run's history again for an owner that continues in the same activation.</summary>
    Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct);

    /// <summary>
    /// The values replay asks for (24 §2.2), read by the run's owner (else <c>workflow_ownership_lost</c>): step results by step ID
    /// (<paramref name="source"/> <c>step</c>), child results by wait ID (<c>wait</c>) or the payload a wait consumed by wait ID
    /// (<c>message</c>). IDs without a stored value are absent from the answer.
    /// </summary>
    Task<IReadOnlyDictionary<string, byte[]>> ReadValuesAsync(Guid runId, Guid attemptId, string source, IReadOnlyCollection<string> ids, CancellationToken ct);

    /// <summary>
    /// A finished step (or, with <paramref name="step"/> null, only the tries before a parked retry) and its attempt rows. A step in state
    /// <c>pending</c> (a compensatable effect about to run, 24 §2.5) is replaced by its final save; no other saved step is ever replaced.
    /// <paramref name="retry"/>, when set, is the open retry wait of a parked retry, saved with the tries so its due time survives a crash.
    /// <paramref name="attributeSeq"/> is the snapshot's <see cref="StepCheckpoint.AttributeSeq"/>.
    /// </summary>
    Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
        IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null, long attributeSeq = 0, StepStop? stop = null);

    /// <summary>
    /// Deletes the <c>pending</c> row (24 §2.5) this attempt saved for a compensatable step whose body then never started because the run was
    /// abandoned (24 §8), fenced like a save; a row that is no longer pending is kept.
    /// </summary>
    Task RetirePendingAsync(Guid runId, Guid attemptId, string stepId, CancellationToken ct);

    /// <summary>Records waits answered inside the activation (a group with its members), consuming each record's inbox <c>Seq</c>.</summary>
    Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct);

    /// <summary>
    /// Parks: opens the waits, creates child jobs and runs, stages a timer activation for each due time and completes the
    /// current activation job. Returns false, without parking, when one of the waits was answered meanwhile (a message in
    /// the inbox, a finished child); the activation then calls the handler again.
    /// </summary>
    /// <remarks>Outside a cleanup (<paramref name="cleanup"/> false) a latched abandon reason also returns false.</remarks>
    Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false, string? stopBefore = null);

    /// <summary>
    /// Records a terminal state or <c>needs_attention</c> and completes the current activation job; a child run's parent is
    /// answered and woken in the same transaction. <paramref name="cleanupState"/> is set when a cleanup ran. Returns false,
    /// writing nothing, when the run was abandoned meanwhile and <paramref name="state"/> is not that reason (the cleanup runs).
    /// </summary>
    Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
        IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct,
        string? cleanupState = null, string? cleanupError = null);

    /// <summary>Ends the run as <c>continued</c> and creates its successor in one transaction (24 §9). False when abandoned meanwhile.</summary>
    Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct);

    /// <summary>The refusal of a signal bound to a wait that is no longer open at its address (24 §17.4).</summary>
    const string StaleWait = "stale_wait";

    /// <summary>Under the write fence, validate the very same eligible wait that will consume the signal.
    /// A buffered message cannot preserve a binding, and a stale binding takes precedence over retirement.</summary>
    static void CheckSignalBinding(string? waitId, long? expectedRevision, string state, long revision, string? eligibleId)
    {
        if (waitId is not null && (state != "waiting" || (expectedRevision is { } rev && rev != revision) || eligibleId != waitId))
        {
            throw new WorkflowException(StaleWait, "The wait is no longer open at that address, or the run is not waiting.");
        }
    }

    /// <summary>
    /// Stores the message; wakes the run when it is waiting on an open wait for the address. Null when the run does not exist. A message
    /// ID already stored in the chain is <c>Duplicate</c> first, whatever the run's state. With <paramref name="waitId"/> the signal is
    /// bound in the same transaction (24 §17.4): unless the run is <c>waiting</c> (only then can the wait be resolved at once), at
    /// <paramref name="expectedRevision"/> (when given), and that wait is open and not yet due at this event name and correlation, it throws
    /// <see cref="WorkflowException"/> <see cref="StaleWait"/> and stores nothing; else that wait is the one the message resolves. With
    /// <paramref name="accepts"/>, the declared payload type of the wait the message is for (the named wait, else the oldest open one not
    /// yet due at the address) is passed to it in the same transaction, after the duplicate check; false throws
    /// <see cref="SignalTypeMismatch"/> and stores nothing, and an exception it throws stores nothing and reaches the caller. It answers
    /// from what the caller already knows: it runs under the store's lock, so it never binds the payload or calls the store itself.
    /// </summary>
    Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload, CancellationToken ct,
        string? waitId = null, long? expectedRevision = null, Func<string, bool>? accepts = null);

    /// <summary>The refusal of a payload that does not bind to the declared type of the wait it is for (24 §17.4).</summary>
    const string SignalTypeMismatch = "workflow_signal_type_mismatch";

    /// <summary>
    /// Latches an abandon reason (<c>cancelled</c>, or <c>timed_out</c> when <paramref name="whenDue"/> and the deadline is due)
    /// and wakes a parked run for cleanup. Null when the run does not exist, false when it is terminal.
    /// </summary>
    Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct);

    /// <summary>The latched abandon reason, latching <c>timed_out</c> first when the deadline is due. Read by a running owner.</summary>
    Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct);

    /// <summary>One bounded recovery pass (24 §11). Returns the number of repairs.</summary>
    Task<int> RepairAsync(int page, CancellationToken ct);

    Task<RunRow?> GetAsync(Guid runId, CancellationToken ct);

    /// <summary>Applies one operator command atomically with its receipt and history row (24 §13).</summary>
    Task<StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct);

    /// <summary>
    /// The read-only impact of rerunning (or, with <paramref name="fork"/>, forking) from <paramref name="stepId"/>, with the same plan and
    /// blockers the command uses; null for an unknown run.
    /// </summary>
    Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork, CancellationToken ct);

    /// <summary>Ends an operator compensation (24 §13.6) and restores the run's earlier state. Fenced like a finish.</summary>
    Task EndCompensationAsync(Guid runId, Guid attemptId, string? error, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct);

    /// <summary>
    /// The workflow gauges' bounded snapshot (24 §19.2): active runs by queue and state, the oldest ready and needs-attention run by
    /// queue (by the time it entered that state), and open waits due more than <paramref name="overdueAfter"/> ago by queue. Indexed
    /// reads only; counts stop at <see cref="WorkflowSample.MaxCount"/>.
    /// </summary>
    Task<WorkflowSample> SampleAsync(TimeSpan overdueAfter, CancellationToken ct);

    /// <summary>
    /// Runs carrying every given attribute (decision 13) in <paramref name="queues"/> (null: all), newest first, at most <paramref name="limit"/>;
    /// the queue is checked before the limit (24 §17.2).
    /// </summary>
    Task<IReadOnlyList<Guid>> FindByAttributesAsync(IReadOnlyDictionary<string, string> attributes, IReadOnlyList<string>? queues, int limit, CancellationToken ct);

    // ---- management reads (24 §17): bounded, no lock taken, nothing written

    /// <summary>Runs matching the filter, <c>created_at DESC, run_id DESC</c> after <paramref name="after"/>, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit, CancellationToken ct);

    /// <summary>Run counts per name, version, queue and state for the filter (24 §17.2).</summary>
    Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct);

    /// <summary>
    /// Runs created in [<c>From</c>, <c>To</c>] (both set) per bucket of <paramref name="bucket"/> from <c>From</c> and current state,
    /// from the created-order index (24 §18.7); the filter's wait kind, due time and run IDs are not applied.
    /// </summary>
    Task<IReadOnlyList<(int Bucket, string State, long Runs)>> CountBucketsAsync(WorkflowRunFilter filter, TimeSpan bucket, CancellationToken ct);

    /// <summary>One run with its records (steps, attempts, waits, inbox, superseded, history); null when unknown here.</summary>
    Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct);

    /// <summary>Project the snapshot in the store. Test helpers may fall back to reading the full snapshot.</summary>
    Task<WorkflowRunRead?> ReadRunAsync(Guid runId, WorkflowProjection projection, CancellationToken ct) =>
        projection == WorkflowProjection.Metadata ? ReadRunMetadataAsync(runId, ct) : ReadRunAsync(runId, ct);

    /// <summary>
    /// <see cref="ReadRunAsync(Guid, CancellationToken)"/> without values (24 §17.2): what summaries, counts, open waits, signal contracts and allowed actions need.
    /// No input (empty), step or wait result (null; <see cref="WorkflowStepRow.HasResult"/> set), inbox, superseded record, history or activation is read;
    /// a stored run result reads as empty bytes. The default strips a full read (the test helper).
    /// </summary>
    async Task<WorkflowRunRead?> ReadRunMetadataAsync(Guid runId, CancellationToken ct) =>
        await ReadRunAsync(runId, ct).ConfigureAwait(false) is not { } run ? null : run with
        {
            Input = [], Result = run.Result is null ? null : [], Steps = [.. run.Steps.Select(s => s with { Result = null, HasResult = s.Result is not null })],
            Waits = [.. run.Waits.Select(w => w with { Result = null })], Inbox = [], Superseded = [], History = [], Activations = [],
        };

    /// <summary>
    /// One page of a run's steps (24 §17.2) in <c>(ordinal, step_id)</c> order after <paramref name="after"/>, paged in the store and
    /// without results; null when the run is unknown here. The default cuts the page from <see cref="ReadRunAsync(Guid, CancellationToken)"/> (the test helper).
    /// </summary>
    async Task<WorkflowStepPage?> ReadStepsAsync(Guid runId, (int Ordinal, string StepId)? after, int limit, CancellationToken ct)
    {
        var run = await ReadRunAsync(runId, ct).ConfigureAwait(false);
        return run is null ? null : new WorkflowStepPage(run.Head,
            [.. run.Steps.OrderBy(s => s.Ordinal).ThenBy(s => s.StepId, StringComparer.Ordinal)
                .Where(s => after is not { } a || s.Ordinal > a.Ordinal || (s.Ordinal == a.Ordinal && string.CompareOrdinal(s.StepId, a.StepId) > 0))
                .Take(limit).Select(s => s with { Result = null, HasResult = s.Result is not null })],
            [.. run.Steps.Select(s => s.StepId)], run.Waits.ToDictionary(w => w.WaitId, w => w.DependsOn, StringComparer.Ordinal), run.ObservedAt);
    }

    /// <summary>One page of a run's operator history (24 §17.2) in <c>(resulting revision, command ID)</c> order, paged in the store.</summary>
    async Task<WorkflowHistoryPage?> ReadHistoryAsync(Guid runId, (long Revision, Guid CommandId)? after, int limit, CancellationToken ct)
    {
        var run = await ReadRunAsync(runId, ct).ConfigureAwait(false);
        return run is null ? null : new WorkflowHistoryPage(run.Head,
            [.. run.History.OrderBy(h => h.ResultingRevision).ThenBy(h => h.CommandId)
                .Where(h => after is not { } a || h.ResultingRevision > a.Revision || (h.ResultingRevision == a.Revision && h.CommandId.CompareTo(a.CommandId) > 0))
                .Take(limit)], run.ObservedAt);
    }

    /// <summary>The run a business ID is bound to (the current member of a chain); null when none.</summary>
    Task<Guid?> FindByBusinessIdAsync(string name, string businessId, CancellationToken ct);

    /// <summary>
    /// Writes the management audit row of a disclosure (16 §3) when the run exists here and its detail has not expired. Returns
    /// <c>disclosed</c>, <c>not_found</c> or <c>detail_expired</c>; only after <c>disclosed</c> may the caller return the bytes.
    /// </summary>
    Task<string> AuditDisclosureAsync(Guid commandId, Guid runId, string operation, string target, ControlActor actor, CancellationToken ct);
}

/// <summary>What lists, stats and compare filter by (24 §17.2). <see cref="Queues"/> null means every queue.</summary>
internal sealed record WorkflowRunFilter(IReadOnlyList<string>? Queues, string? Queue = null, string? Name = null, int? Version = null, string? State = null,
    string? WaitKind = null, string? AttentionCode = null, DateTimeOffset? From = null, DateTimeOffset? To = null, IReadOnlyList<Guid>? RunIds = null,
    DateTimeOffset? DueBefore = null, IReadOnlyDictionary<string, string>? Attributes = null);

/// <summary>A run's row without its values (24 §5): what lists and the detail page show.</summary>
internal sealed record WorkflowRunHead(Guid RunId, string Name, int Version, string Queue, string BusinessId, string State, long Revision, int Generation,
    bool Paused, string? ErrorCode, string? AbandonReason, string? CleanupState, string? CompensationState, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt, DateTimeOffset? DeadlineAt, DateTimeOffset? DetailExpiredAt, Guid? ParentRunId, Guid? PredecessorRunId,
    Guid? SuccessorRunId, Guid? SourceRunId, string? SourceKind, string? SourceStepId, int ChainDepth)
{
    /// <summary>The earliest due time of the run's open waits while it is waiting; null otherwise.</summary>
    public DateTimeOffset? DueAt { get; init; }
}

internal sealed record WorkflowCountCell(string Name, int Version, string Queue, string State, string? ErrorCode, long Runs, DateTimeOffset OldestCreatedAt);

internal sealed record WorkflowStepRow(string StepId, int Ordinal, string Kind, string Name, string? Key, int Occurrence, string State, byte[]? Result,
    string? ErrorCode, string? ErrorMessage, int Attempts, int Generation, DateTimeOffset CreatedAt, DateTimeOffset CompletedAt, string? ResultType)
{
    /// <summary>Failed-step binding witness for supply-result; never projected to management callers.</summary>
    public byte[]? FailedDigest { get; init; }

    public IReadOnlyList<string>? DependsOn { get; init; }

    /// <summary>The run a fork copied this record from (24 §13.5): its effect is that run's, never undone here.</summary>
    public Guid? InheritedFrom { get; init; }

    /// <summary>A result is stored. A steps page leaves <see cref="Result"/> out and sets this; a full read sets both.</summary>
    public bool HasResult { get; init; }
}

/// <summary>
/// A steps page (24 §17.2): the run's head, the page's steps without results, and for mapping recorded dependencies to steps the IDs of
/// reachable steps and intervening waits' recorded dependencies (identities only, no values).
/// </summary>
internal sealed record WorkflowStepPage(WorkflowRunHead Head, IReadOnlyList<WorkflowStepRow> Steps, IReadOnlyCollection<string> StepIds,
    IReadOnlyDictionary<string, IReadOnlyList<string>?> WaitDependencies, DateTimeOffset ObservedAt)
{
    // A chain entirely on this page needs no second query. Other edges
    // must be checked against the snapshot: a replaced ID may no longer exist.
    public sealed class Dependencies
    {
        public HashSet<string> Ids { get; }
        public Dictionary<string, IReadOnlyList<string>?> Waits { get; } = new(StringComparer.Ordinal);
        public string[] Roots { get; }

        public Dependencies(IReadOnlyList<WorkflowStepRow> steps)
        {
            var roots = steps.SelectMany(s => s.DependsOn ?? []).ToHashSet(StringComparer.Ordinal);
            Ids = steps.Select(s => s.StepId).Where(roots.Contains).ToHashSet(StringComparer.Ordinal);
            roots.ExceptWith(Ids);
            Roots = [.. roots];
        }

        public void Add(IEnumerable<(string Id, bool Step, string? Depends)> edges)
        {
            foreach (var edge in edges)
            {
                if (edge.Step)
                {
                    Ids.Add(edge.Id);
                }
                else
                {
                    Waits.Add(edge.Id, WorkflowValues.SplitDepends(edge.Depends));
                }
            }
        }
    }
}

/// <summary>A history page (24 §17.2): the run's head and the page's operator commands.</summary>
internal sealed record WorkflowHistoryPage(WorkflowRunHead Head, IReadOnlyList<WorkflowHistoryRow> History, DateTimeOffset ObservedAt);

internal sealed record WorkflowAttemptRow(string StepId, int Attempt, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Outcome, string? ErrorCode,
    Management.AttemptResourceUsage? Usage = null);

/// <summary>One claimed activation (24 §19.4): eligible and claimed store times; <see cref="WaitId"/> is the timer's wait.</summary>
internal sealed record WorkflowActivationRow(long Seq, DateTimeOffset EligibleAt, DateTimeOffset ClaimedAt, string Reason, string? WaitId);

/// <summary>The gauges' snapshot (24 §19.2). Every list is per queue; a queue with nothing to report is absent.</summary>
internal sealed record WorkflowSample(IReadOnlyList<(string Queue, string State, long Runs)> Runs,
    IReadOnlyList<(string Queue, string State, DateTimeOffset Since)> Oldest, IReadOnlyList<(string Queue, long Runs)> Overdue, DateTimeOffset ObservedAt)
{
    public const int MaxCount = 10_000;

    /// <summary>The states <see cref="Runs"/> counts: every state that is not terminal.</summary>
    public static readonly string[] ActiveStates = ["ready", "running", "waiting", "needs_attention"];
}

internal sealed record WorkflowWaitRow(string WaitId, string Kind, string? EventName, DateTimeOffset? DueAt, string State, Guid? ChildId, byte[]? Result,
    string? ErrorCode, string? ErrorMessage, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt, string? GroupId)
{
    public string? EventType { get; init; }

    public IReadOnlyList<string>? DependsOn { get; init; }

    public string? CorrelationId { get; init; }
}

internal sealed record WorkflowInboxRow(long Seq, string EventName, string MessageId, byte[] Payload, DateTimeOffset AcceptedAt, string? ConsumedByWait);

/// <summary>A superseded step or wait (24 §13): its identity and the fields every store keeps; the full record stays in the store.</summary>
internal sealed record WorkflowSupersededRow(Guid CommandId, string Kind, string RecordId, int Generation, string? Name, string? State, int? Attempts,
    DateTimeOffset SupersededAt);

internal sealed record WorkflowHistoryRow(Guid CommandId, string Operation, string ActorSubject, string? ActorDisplay, string ActorScheme, string? Reason,
    long ExpectedRevision, long ResultingRevision, int Generation, string Details, DateTimeOffset OccurredAt);

/// <summary>Step detail adds superseded records to metadata. Comparison reads current steps and attempts; critical path adds waits and activations.</summary>
internal enum WorkflowProjection { Full, Metadata, StepDetail, Comparison, CriticalPath }

/// <summary>One run, read at one point in time.</summary>
internal sealed record WorkflowRunRead(WorkflowRunHead Head, byte[] Input, byte[]? Result, string? ErrorMessage, string? CleanupError, string? CompensationError,
    IReadOnlyDictionary<string, string> Attributes, IReadOnlyList<WorkflowStepRow> Steps, IReadOnlyList<WorkflowAttemptRow> Attempts,
    IReadOnlyList<WorkflowWaitRow> Waits, IReadOnlyList<WorkflowInboxRow> Inbox, IReadOnlyList<WorkflowSupersededRow> Superseded,
    IReadOnlyList<WorkflowHistoryRow> History, DateTimeOffset ObservedAt)
{
    /// <summary>Claimed activations in order (24 §19.4); empty for a run whose detail expired.</summary>
    public IReadOnlyList<WorkflowActivationRow> Activations { get; init; } = [];

    public string? StopBefore { get; init; }

    /// <summary>Last live renewal of the owning activation. Advisory only, never replay input.</summary>
    public string? RunningStepsJson { get; init; }
}
