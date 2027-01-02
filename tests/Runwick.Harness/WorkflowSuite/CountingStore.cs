using System.Collections.Concurrent;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Harness.Workflows;

/// <summary>Counts every workflow store call by method and records the claims and value reads, then forwards it.</summary>
internal sealed class CountingStore(IWorkflowStore inner, ConcurrentDictionary<string, int> calls) : IWorkflowStore
{
    /// <summary>Every snapshot a claim returned, with the claiming attempt.</summary>
    public ConcurrentQueue<(Guid Attempt, RunSnapshot Snapshot)> Claims { get; } = new();

    /// <summary>Every value read: the attempt, the source, the IDs asked for and the bytes returned.</summary>
    public ConcurrentQueue<(Guid Attempt, string Source, string[] Ids, long Bytes)> Values { get; } = new();

    T C<T>(T value, [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        calls.AddOrUpdate(name, 1, (_, n) => n + 1);
        return value;
    }

    public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct) => C(inner.StartAsync(run, ct));

    /// <summary>Awaited before every claim is forwarded, with the claim's wait ID (a timer's): lets a test hold a timer until it is ready.</summary>
    public Func<string?, Task>? BeforeClaim { get; set; }

    public Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId, Func<string, int, bool> supported,
        CancellationToken ct) => C(Claim(runId, activationSeq, waitId, jobId, attemptId, supported, ct));

    async Task<RunSnapshot?> Claim(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attempt, Func<string, int, bool> supported,
        CancellationToken ct)
    {
        if (BeforeClaim is { } gate)
        {
            await gate(waitId).ConfigureAwait(false);
        }

        if (await inner.ClaimAsync(runId, activationSeq, waitId, jobId, attempt, supported, ct).ConfigureAwait(false) is not { } snapshot)
        {
            return null;
        }

        Claims.Enqueue((attempt, snapshot));
        return snapshot;
    }

    public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct) => C(inner.LoadAsync(runId, attemptId, ct));

    public Task<IReadOnlyDictionary<string, byte[]>> ReadValuesAsync(Guid runId, Guid attemptId, string source, IReadOnlyCollection<string> ids,
        CancellationToken ct) => C(Read(inner.ReadValuesAsync(runId, attemptId, source, ids, ct), attemptId, source, ids));

    async Task<IReadOnlyDictionary<string, byte[]>> Read(Task<IReadOnlyDictionary<string, byte[]>> read, Guid attempt, string source,
        IReadOnlyCollection<string> ids)
    {
        var got = await read.ConfigureAwait(false);
        Values.Enqueue((attempt, source, [.. ids], got.Values.Sum(v => (long)v.Length)));
        return got;
    }

    public Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
        IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null, long attributeSeq = 0, StepStop? stop = null) =>
        C(inner.SaveStepAsync(runId, attemptId, stepId, step, attempts, attributes, ct, retry, attributeSeq, stop));

    public Task RetirePendingAsync(Guid runId, Guid attemptId, string stepId, CancellationToken ct) => C(inner.RetirePendingAsync(runId, attemptId, stepId, ct));

    public Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct) =>
        C(inner.ResolveWaitAsync(runId, attemptId, waits, ct));

    /// <summary>How many park and finish commits still commit and then answer "outcome unknown" (the process died before the reply).</summary>
    public int LoseParkReplies, LoseFinishReplies;

    /// <summary>When set, <see cref="SampleAsync"/> waits for it first: a store sample that never returns until the test lets it.</summary>
    public TaskCompletionSource? StallSample { get; set; }

    static async Task<bool> Lost(Task<bool> commit, string operation, Func<bool> lose)
    {
        var done = await commit.ConfigureAwait(false);
        return done && lose() ? throw new StoreOutcomeUnknownException("reply_lost", Guid.Empty, operation) : done;
    }

    /// <summary>Supply a store-level wait set while retaining the worker's real lease and settlement scope.</summary>
    public Func<IReadOnlyList<WaitRecord>, IReadOnlyList<WaitRecord>>? ParkWaits { get; init; }

    public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false, string? stopBefore = null) =>
        C(Lost(inner.ParkAsync(runId, attemptId, ParkWaits?.Invoke(waits) ?? waits, attributes, attemptScope, ct, cleanup, stopBefore), "park",
            () => Interlocked.Decrement(ref LoseParkReplies) >= 0));

    public Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
        IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct, string? cleanupState = null,
        string? cleanupError = null) =>
        C(Lost(Observed(inner.FinishAsync(runId, attemptId, state, result, errorCode, errorMessage, attributes, attemptScope, ct, cleanupState, cleanupError),
            attemptId), "finish", () => Interlocked.Decrement(ref LoseFinishReplies) >= 0));

    /// <summary>Every exception a finish of the inner store threw, with the attempt that called it.</summary>
    public ConcurrentQueue<(Guid Attempt, Exception Error)> FinishErrors { get; } = new();

    async Task<bool> Observed(Task<bool> finish, Guid attempt)
    {
        try
        {
            return await finish.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FinishErrors.Enqueue((attempt, ex));
            throw;
        }
    }

    public Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => C(inner.ContinueAsync(runId, attemptId, next, attributes, attemptScope, ct));

    public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload, CancellationToken ct,
        string? waitId = null, long? expectedRevision = null, Func<string, bool>? accepts = null) =>
        C(inner.SignalAsync(runId, eventName, correlationId, messageId, payload, ct, waitId, expectedRevision, accepts));

    public Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct) => C(inner.AbandonAsync(runId, reason, whenDue, ct));

    public Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct) => C(inner.AbandonReasonAsync(runId, ct));

    public Task<int> RepairAsync(int page, CancellationToken ct) => C(inner.RepairAsync(page, ct));

    public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct) => C(inner.GetAsync(runId, ct));

    public Task<StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct) =>
        C(inner.ControlAsync(command, action, ct));

    public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork, CancellationToken ct) => C(inner.PreviewRerunAsync(runId, stepId, fork, ct));

    public Task EndCompensationAsync(Guid runId, Guid attemptId, string? error, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => C(inner.EndCompensationAsync(runId, attemptId, error, attributes, attemptScope, ct));

    public Task<WorkflowSample> SampleAsync(TimeSpan overdueAfter, CancellationToken ct) => C(Sample(overdueAfter, ct));

    /// <summary>When set, answers <see cref="SampleAsync"/> instead of the inner store (a store whose sample the test controls).</summary>
    public Func<TimeSpan, CancellationToken, Task<WorkflowSample>>? SampleWith { get; set; }

    async Task<WorkflowSample> Sample(TimeSpan overdueAfter, CancellationToken ct)
    {
        if (SampleWith is { } with)
        {
            return await with(overdueAfter, ct).ConfigureAwait(false);
        }

        if (StallSample is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }

        return await inner.SampleAsync(overdueAfter, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<Guid>> FindByAttributesAsync(IReadOnlyDictionary<string, string> attributes, IReadOnlyList<string>? queues, int limit,
        CancellationToken ct) =>
        C(inner.FindByAttributesAsync(attributes, queues, limit, ct));

    public Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit,
        CancellationToken ct) => C(inner.ListRunsAsync(filter, after, limit, ct));

    public Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct) => C(inner.CountRunsAsync(filter, ct));

    public Task<IReadOnlyList<(int Bucket, string State, long Runs)>> CountBucketsAsync(WorkflowRunFilter filter, TimeSpan bucket, CancellationToken ct) =>
        C(inner.CountBucketsAsync(filter, bucket, ct));

    public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct) => C(inner.ReadRunAsync(runId, ct));

    public Task<WorkflowRunRead?> ReadRunMetadataAsync(Guid runId, CancellationToken ct) => C(inner.ReadRunMetadataAsync(runId, ct));

    public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, WorkflowProjection projection, CancellationToken ct) =>
        C(inner.ReadRunAsync(runId, projection, ct));

    public Task<WorkflowStepPage?> ReadStepsAsync(Guid runId, (int Ordinal, string StepId)? after, int limit, CancellationToken ct) =>
        C(inner.ReadStepsAsync(runId, after, limit, ct));

    public Task<WorkflowHistoryPage?> ReadHistoryAsync(Guid runId, (long Revision, Guid CommandId)? after, int limit, CancellationToken ct) =>
        C(inner.ReadHistoryAsync(runId, after, limit, ct));

    public Task<Guid?> FindByBusinessIdAsync(string name, string businessId, CancellationToken ct) => C(inner.FindByBusinessIdAsync(name, businessId, ct));

    public Task<string> AuditDisclosureAsync(Guid commandId, Guid runId, string operation, string target, ControlActor actor, CancellationToken ct) =>
        C(inner.AuditDisclosureAsync(commandId, runId, operation, target, actor, ct));
}
