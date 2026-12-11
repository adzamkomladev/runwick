namespace Runwick;

/// <summary>Marker for a workflow input contract whose run produces <typeparamref name="TResult"/> (24 §3).</summary>
#pragma warning disable CA1040 // Marker interface by design, like IQueueJob.
public interface IWorkflow<TResult>;
#pragma warning restore CA1040

/// <summary>Runs one workflow. Called from the top on every activation; saved steps return their saved results.</summary>
public interface IWorkflowHandler<in TInput, TResult> where TInput : class, IWorkflow<TResult>
{
    Task<TResult> RunAsync(TInput input, IWorkflowContext wf, CancellationToken cancellationToken);
}

/// <summary>The stable workflow name and version a run is pinned to at start.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class WorkflowNameAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public int Version { get; set; } = 1;
}

/// <summary>Durable operations of one workflow invocation (24 §2.1). A wait that cannot be answered now never completes.</summary>
public interface IWorkflowContext
{
    WorkflowRunId RunId { get; }

    Task<T> StepAsync<T>(string name, Func<Task<T>> body, string? key = null);

    Task StepAsync(string name, Func<Task> body, string? key = null);

    Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<Task<StepResult<T>>> body, string? key = null);

    Task<EventOutcome<T>> WaitForEventAsync<T>(string eventName, TimeSpan? timeout = null);

    Task SleepAsync(string name, TimeSpan delay);

    Task SleepUntilAsync(string name, DateTimeOffset until);

    void SetAttribute(string name, string value);
}

/// <summary>Starts, signals and reads workflow runs.</summary>
public interface IWorkflowClient
{
    Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, WorkflowStartOptions? options = null, CancellationToken ct = default);

    Task<SignalReceipt> SignalAsync<T>(WorkflowRunId runId, string eventName, T payload, string messageId, CancellationToken ct = default);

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

/// <summary>The result of <see cref="IWorkflowContext.TryStepAsync{T}"/>: a value or the step's final error.</summary>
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
}

/// <summary><see cref="Created"/> is false when an earlier start with the same business ID and input already made the run.</summary>
public sealed record WorkflowStart(WorkflowRunId RunId, bool Created);

public enum SignalDisposition
{
    Accepted,
    Duplicate,

    /// <summary>The run is terminal; the message was not stored.</summary>
    RunClosed,
}

public sealed record SignalReceipt(WorkflowRunId RunId, string MessageId, SignalDisposition Disposition);

/// <summary>A run's stored state: <c>ready</c>, <c>running</c>, <c>waiting</c>, <c>completed</c>, <c>failed</c> or <c>needs_attention</c>.</summary>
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
    DateTimeOffset? CompletedAt);

/// <summary>A workflow call was refused (<c>workflow_start_conflict</c>, <c>workflow_not_found</c>, <c>workflow_limit_exceeded</c>, …).</summary>
public sealed class WorkflowException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
