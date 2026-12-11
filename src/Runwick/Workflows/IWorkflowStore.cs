namespace Runwick.Workflows;

internal sealed record NewRun(Guid RunId, string Application, string Name, int Version, string Queue, string BusinessId, byte[] Input, byte[] InputDigest);

internal sealed record SavedStep(
    string StepId, int Ordinal, string Kind, string Name, string? Key, int Occurrence, byte[] Digest,
    string State, byte[]? Result, string? ErrorCode, string? ErrorMessage, int Attempts);

internal sealed record StepAttempt(int Attempt, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Outcome, string? ErrorCode);

/// <summary>A durable wait: kind <c>event</c>, <c>sleep</c> or <c>retry</c>; state <c>open</c>, <c>resolved</c> or <c>timed_out</c>.</summary>
internal sealed record WaitRecord(string WaitId, string Kind, string? EventName, DateTimeOffset? DueAt, string State, string? MessageId);

internal sealed record InboxMessage(long Seq, string EventName, string MessageId, byte[] Payload, string? ConsumedByWait);

/// <summary>What an activation sees after it claimed the run.</summary>
internal sealed record RunSnapshot(
    Guid RunId, string Name, int Version, byte[] Input,
    IReadOnlyList<SavedStep> Steps,
    IReadOnlyDictionary<string, int> AttemptCounts,
    IReadOnlyList<WaitRecord> Waits,
    IReadOnlyList<InboxMessage> Inbox);

internal sealed record RunRow(
    Guid RunId, string Name, int Version, string BusinessId, string State, byte[]? Result, string? ErrorCode, string? ErrorMessage,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? CompletedAt);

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

    /// <summary>Records a wait answered inside the activation; <paramref name="inboxSeq"/> is the message it consumes.</summary>
    Task ResolveWaitAsync(Guid runId, Guid attemptId, WaitRecord wait, long? inboxSeq, CancellationToken ct);

    /// <summary>
    /// Parks: opens the waits, stages a timer activation for each due time and completes the current activation job. Returns
    /// false, without parking, when a message for one of the event waits is already in the inbox (it is consumed instead).
    /// </summary>
    Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct);

    /// <summary>Records <c>completed</c>, <c>failed</c> or <c>needs_attention</c> and completes the current activation job.</summary>
    Task FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
        IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct);

    /// <summary>Stores the message; wakes the run when it is waiting on an open wait for the event. Null when the run does not exist.</summary>
    Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string messageId, byte[] payload, CancellationToken ct);

    Task<RunRow?> GetAsync(Guid runId, CancellationToken ct);
}
