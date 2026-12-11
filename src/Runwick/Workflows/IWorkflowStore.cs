namespace Runwick.Workflows;

/// <summary>A run to create: a start, a child workflow (parent link set by the store from the wait) or a continuation.</summary>
internal sealed record NewRun(Guid RunId, string Application, string Name, int Version, string Queue, string BusinessId, byte[] Input, byte[] InputDigest,
    TimeSpan? Timeout = null);

internal sealed record SavedStep(
    string StepId, int Ordinal, string Kind, string Name, string? Key, int Occurrence, byte[] Digest,
    string State, byte[]? Result, string? ErrorCode, string? ErrorMessage, int Attempts);

internal sealed record StepAttempt(int Attempt, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Outcome, string? ErrorCode);

/// <summary>
/// A durable wait (24 §2.2, §7): kind <c>event</c>, <c>read</c>, <c>sleep</c>, <c>retry</c>, <c>any</c>, <c>all</c>, <c>member</c>
/// (of the group <see cref="GroupId"/>), <c>job</c> or <c>workflow</c> (a child: <see cref="ChildId"/>, and its outcome in
/// <see cref="Result"/> or <see cref="ErrorCode"/>); state <c>open</c>, <c>resolved</c>, <c>timed_out</c> or <c>retired</c>.
/// <see cref="Seq"/> is the inbox message a resolution consumes and <see cref="Child"/> the job or run a park creates (not stored).
/// </summary>
internal sealed record WaitRecord(string WaitId, string Kind, string? EventName, DateTimeOffset? DueAt, string State, string? MessageId,
    string? CorrelationId = null, string? GroupId = null, Guid? ChildId = null, byte[]? Result = null, string? ErrorCode = null,
    string? ErrorMessage = null, long? Seq = null, object? Child = null);

internal sealed record InboxMessage(long Seq, string EventName, string MessageId, byte[] Payload, string? ConsumedByWait,
    string? CorrelationId = null, DateTimeOffset AcceptedAt = default);

/// <summary>What an activation sees after it claimed the run. <see cref="AbandonReason"/> set means cleanup mode (24 §8).</summary>
internal sealed record RunSnapshot(
    Guid RunId, string Name, int Version, byte[] Input,
    IReadOnlyList<SavedStep> Steps,
    IReadOnlyDictionary<string, int> AttemptCounts,
    IReadOnlyList<WaitRecord> Waits,
    IReadOnlyList<InboxMessage> Inbox)
{
    public string? AbandonReason { get; init; }

    public DateTimeOffset? DeadlineAt { get; init; }

    public int ChainDepth { get; init; }
}

internal sealed record RunRow(
    Guid RunId, string Name, int Version, string BusinessId, string State, byte[]? Result, string? ErrorCode, string? ErrorMessage,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? CompletedAt, string? CleanupState = null, Guid? SuccessorRunId = null);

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

    /// <summary>A finished step (or, with <paramref name="step"/> null, only the tries before a parked retry) and its attempt rows.</summary>
    Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
        IReadOnlyDictionary<string, string> attributes, CancellationToken ct);

    /// <summary>Records waits answered inside the activation (a group with its members), consuming each record's inbox <c>Seq</c>.</summary>
    Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct);

    /// <summary>
    /// Parks: opens the waits, creates child jobs and runs, stages a timer activation for each due time and completes the
    /// current activation job. Returns false, without parking, when one of the waits was answered meanwhile (a message in
    /// the inbox, a finished child); the activation then calls the handler again.
    /// </summary>
    /// <remarks>Outside a cleanup (<paramref name="cleanup"/> false) a latched abandon reason also returns false.</remarks>
    Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false);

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

    /// <summary>Stores the message; wakes the run when it is waiting on an open wait for the address. Null when the run does not exist.</summary>
    Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload, CancellationToken ct);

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
}
