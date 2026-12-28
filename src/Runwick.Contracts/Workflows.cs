namespace Runwick;

/// <summary>Marker for a workflow input contract whose run produces <typeparamref name="TResult"/> (24 §3).</summary>
#pragma warning disable CA1040 // Marker interface by design, like IQueueJob.
public interface IWorkflow<TResult>;
#pragma warning restore CA1040

/// <summary>Runs one workflow. Called from the top on every activation; saved steps return their saved results.</summary>
public interface IWorkflowHandler<in TInput, TResult> where TInput : class, IWorkflow<TResult>
{
    Task<TResult> RunAsync(TInput input, IWorkflowContext wf, CancellationToken cancellationToken);

    // Every implemented handler interface closes this adapter over its own input and result, including value types.
    internal static async Task<object?> InvokeAsync(object handler, object input, IWorkflowContext wf, CancellationToken cancellationToken) =>
        await ((IWorkflowHandler<TInput, TResult>)handler).RunAsync((TInput)input, wf, cancellationToken).ConfigureAwait(false);
}

/// <summary>
/// A reusable step, normally injected into the workflow handler. Each try receives a fresh copy of the
/// declared input. Use the context's idempotency key for external effects and its token for cancellation.
/// </summary>
public interface IWorkflowStep<TInput, TResult>
{
    Task<StepResult<TResult>> RunAsync(TInput input, IStepContext context);
}

/// <summary>The stable workflow name and version a run is pinned to at start.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class WorkflowNameAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public int Version { get; set; } = 1;
}

/// <summary>A whole-run deadline (24 §8): once due the run is abandoned with reason <see cref="AbandonReason.TimedOut"/>.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class WorkflowTimeoutAttribute : Attribute
{
    public int Days { get; set; }

    public int Hours { get; set; }

    public int Minutes { get; set; }

    public int Seconds { get; set; }

    public TimeSpan Timeout => new(Days, Hours, Minutes, Seconds);
}

public enum AbandonReason
{
    Cancelled,
    TimedOut,
}

/// <summary>
/// Optional cleanup for a cancelled or timed-out run (24 §8). Implemented by the workflow handler. It runs with checkpointed
/// steps under their own budget and can run again after a crash, so it must be safe to repeat.
/// </summary>
public interface IWorkflowCleanup<in TInput> where TInput : class
{
    Task OnAbandonedAsync(TInput input, IWorkflowContext wf, AbandonReason reason, CancellationToken cancellationToken);
}

/// <summary>One member of an event group: an event name and an optional correlation ID, with the payload type to read.</summary>
public sealed record EventSpec(string EventName, Type PayloadType, string? CorrelationId = null)
{
    public static EventSpec For<T>(string eventName, string? correlationId = null) => new(eventName, typeof(T), correlationId);
}

/// <summary>A matched group member and its payload, deserialized as <see cref="EventSpec.PayloadType"/>.</summary>
public sealed record EventMatch(EventSpec Member, object? Value)
{
    public T? Get<T>() => (T?)Value;
}

/// <summary>The members an all-group matched (every member, unless the group timed out).</summary>
public sealed record EventMatches(IReadOnlyList<EventMatch> Matches)
{
    public T? Get<T>(string eventName, string? correlationId = null) =>
        (T?)Matches.Single(m => m.Member.EventName == eventName && m.Member.CorrelationId == correlationId).Value;
}

/// <summary>Durable operations of one workflow invocation (24 §2.1). A wait that cannot be answered now never completes.</summary>
public interface IWorkflowContext
{
    WorkflowRunId RunId { get; }

    Task<T> StepAsync<T>(string name, Func<Task<T>> body, string? key = null);

    Task StepAsync(string name, Func<Task> body, string? key = null);

    Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<Task<StepResult<T>>> body, string? key = null);

    /// <summary>A step whose body receives its <see cref="IStepContext"/>: the stable idempotency key and the attempt (24 §13.5).</summary>
    Task<T> StepAsync<T>(string name, Func<IStepContext, Task<T>> body, string? key = null);

    /// <inheritdoc cref="StepAsync{T}(string, Func{IStepContext, Task{T}}, string?)"/>
    Task StepAsync(string name, Func<IStepContext, Task> body, string? key = null);

    /// <inheritdoc cref="StepAsync{T}(string, Func{IStepContext, Task{T}}, string?)"/>
    Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<IStepContext, Task<StepResult<T>>> body, string? key = null);

    /// <summary>Runs a reusable step. The input contract and canonical input participate in replay validation.</summary>
    Task<TResult> StepAsync<TInput, TResult>(string name, IWorkflowStep<TInput, TResult> step, TInput input, string? key = null);

    /// <summary>Like a reusable step, returning its final error to the workflow instead of parking it for attention.</summary>
    Task<StepOutcome<TResult>> TryStepAsync<TInput, TResult>(string name, IWorkflowStep<TInput, TResult> step, TInput input, string? key = null);

    /// <summary>A one-shot event. With a correlation ID the address is retired once the wait closes: later deliveries are refused.</summary>
    Task<EventOutcome<T>> WaitForEventAsync<T>(string eventName, TimeSpan? timeout = null, string? correlationId = null);

    /// <summary>One durable wait resolved by the first member delivered (store acceptance order). The other members are retired.</summary>
    Task<EventOutcome<EventMatch>> WaitForAnyAsync(string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout = null);

    /// <summary>One durable wait resolved when every member has a value; a timeout returns the members matched so far.</summary>
    Task<EventOutcome<EventMatches>> WaitForAllAsync(string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout = null);

    /// <summary>Reads the next message of an event stream (FIFO). A timeout consumes nothing.</summary>
    Task<EventOutcome<T>> ReadEventAsync<T>(string eventName, TimeSpan? timeout = null);

    Task SleepAsync(string name, TimeSpan delay);

    Task SleepUntilAsync(string name, DateTimeOffset until);

    void SetAttribute(string name, string value);

    /// <summary>Runs a queued job as a child and waits for it without a worker slot. A failed child parks the run in needs_attention.</summary>
    Task RunJobAsync(string name, IQueueJob job);

    /// <summary>As <see cref="RunJobAsync"/>, returning the child's failure instead (<c>Value</c> is true on success).</summary>
    Task<StepOutcome<bool>> TryRunJobAsync(string name, IQueueJob job);

    Task<T> RunWorkflowAsync<T>(string name, IWorkflow<T> workflow);

    Task<StepOutcome<T>> TryRunWorkflowAsync<T>(string name, IWorkflow<T> workflow);

    /// <summary>True for runs that reach this point with the change deployed, false for runs already past it. The decision is recorded.</summary>
    bool Patched(string changeId);

    /// <summary>Ends this run and starts a fresh one of the same workflow with a clean history. Never returns.</summary>
    Task ContinueAsNewAsync<T>(IWorkflow<T> next);
}

/// <summary>Starts, signals and reads workflow runs.</summary>
public interface IWorkflowClient
{
    Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, WorkflowStartOptions? options = null, CancellationToken ct = default);

    Task<SignalReceipt> SignalAsync<T>(WorkflowRunId runId, string eventName, T payload, string messageId, string? correlationId = null,
        CancellationToken ct = default);

    /// <summary>Requests cancellation. False when the run is already terminal. The first accepted reason (cancel or deadline) stands.</summary>
    Task<bool> CancelAsync(WorkflowRunId runId, CancellationToken ct = default);

    Task<WorkflowStatus?> GetAsync(WorkflowRunId runId, CancellationToken ct = default);

    /// <summary>Waits until the run is terminal. Cancelling the wait leaves the run as it is.</summary>
    Task<WorkflowOutcome<TResult>> WaitForResultAsync<TResult>(WorkflowRunId runId, CancellationToken ct = default);
}

/// <summary>What a step body reports. Exceptions thrown by a body are retried like <see cref="Retry"/> with no delay.</summary>
public sealed record StepResult<T>
{
    StepResult(StepResultKind kind, T? value, string? code, string? message, TimeSpan delay)
    {
        Kind = kind;
        Value = value;
        Code = code;
        Message = message;
        Delay = delay;
    }

    public StepResultKind Kind { get; }

    public T? Value { get; }

    public string? Code { get; }

    public string? Message { get; }

    public TimeSpan Delay { get; }

    public static StepResult<T> Succeeded(T value) => new(StepResultKind.Succeeded, value, null, null, TimeSpan.Zero);

    public static StepResult<T> Failed(string code, string message) => new(StepResultKind.Failed, default, code, message, TimeSpan.Zero);

    public static StepResult<T> Retry(string reason, TimeSpan delay) => new(StepResultKind.Retry, default, reason, reason, delay);
}

public enum StepResultKind
{
    Succeeded,
    Failed,
    Retry,
}

public sealed record StepError(string Code, string Message);

/// <summary>The result of <c>TryStepAsync</c>: a value or the step's final error.</summary>
public sealed record StepOutcome<T>(T? Value, StepError? Error)
{
    public bool Succeeded => Error is null;
}

/// <summary>An event wait's result. <see cref="TimedOut"/> is distinct from a received default value.</summary>
public sealed record EventOutcome<T>(bool TimedOut, T? Value);

public enum WorkflowOutcomeStatus
{
    Completed,
    Failed,
    Cancelled,
    TimedOut,
}

public sealed record WorkflowError(string Code, string Message);

public sealed record WorkflowOutcome<T>(WorkflowOutcomeStatus Status, T? Value, WorkflowError? Error);

public sealed record WorkflowStartOptions
{
    /// <summary>Start deduplication key within the workflow name. A run ID is used when null.</summary>
    public string? BusinessId { get; init; }

    /// <summary>Whole-run deadline; overrides <see cref="WorkflowTimeoutAttribute"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Searchable attributes (decision 13), at most 16, names up to 64 bytes and values up to 256 bytes. Not for secrets.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }
}

/// <summary><see cref="Created"/> is false when an earlier start with the same business ID and input already made the run.</summary>
public sealed record WorkflowStart(WorkflowRunId RunId, bool Created);

public enum SignalDisposition
{
    Accepted,
    Duplicate,

    /// <summary>The run is terminal; the message was not stored.</summary>
    RunClosed,

    /// <summary>The address belonged to a closed group member or correlated wait; the message was not stored.</summary>
    Retired,

    /// <summary>All 256 buffer slots are occupied. Nothing was stored; retry the same message ID after consumption.</summary>
    InboxFull,
}

public sealed record SignalReceipt(WorkflowRunId RunId, string MessageId, SignalDisposition Disposition);

/// <summary>
/// A run's stored state: <c>ready</c>, <c>running</c>, <c>waiting</c>, <c>needs_attention</c>, or terminal <c>completed</c>,
/// <c>failed</c>, <c>cancelled</c>, <c>timed_out</c> or <c>continued</c> (see <see cref="SuccessorRunId"/>).
/// <see cref="CleanupState"/> is <c>completed</c> or <c>failed</c> once a cleanup ran.
/// </summary>
public sealed record WorkflowStatus(
    WorkflowRunId RunId,
    string Name,
    int Version,
    string BusinessId,
    string State,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    string? CleanupState = null,
    WorkflowRunId? SuccessorRunId = null);

/// <summary>A workflow call was refused (<c>workflow_start_conflict</c>, <c>workflow_not_found</c>, <c>workflow_limit_exceeded</c>, …).</summary>
public sealed class WorkflowException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// What a step body can see about its own execution (24 §13.5). <see cref="IdempotencyKey"/> is derived from the application, run,
/// step and execution generation: every try and every operator retry of the step get the same key, a rerun gets a new one. Pass it
/// to an outside system that deduplicates requests. Runwick never promises exactly-once outside effects.
/// </summary>
public interface IStepContext
{
    string IdempotencyKey { get; }

    /// <summary>The try number, from 1, counted across operator retries.</summary>
    int Attempt { get; }

    CancellationToken CancellationToken { get; }
}

/// <summary>
/// Operator compensation (24 §13.6). The handler lists the step names it can undo with <see cref="CompensatesAttribute"/>; an operator
/// picks succeeded steps among them and a worker calls this once per step, latest first. The undo runs with checkpointed steps of its
/// own, so a crash repeats only the unfinished part. Operators cannot submit code.
/// </summary>
public interface IWorkflowCompensation<in TInput> where TInput : class
{
    Task CompensateAsync(TInput input, CompensationTarget target, IWorkflowContext wf, CancellationToken cancellationToken);
}

/// <summary>Names a step that <see cref="IWorkflowCompensation{TInput}"/> can undo. Put it on the handler class, once per step name.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class CompensatesAttribute(string stepName) : Attribute
{
    public string StepName { get; } = stepName;
}

/// <summary>The step being undone: its name, key, saved result (JSON) and the undo's stable idempotency key.</summary>
public sealed record CompensationTarget(string StepName, string? StepKey, string StepId, byte[]? Result, string IdempotencyKey)
{
    /// <summary>The original effect's key, for looking up the operation to reverse. Use <see cref="IdempotencyKey"/> to deduplicate the undo.</summary>
    public string? OriginalIdempotencyKey { get; init; }
}
