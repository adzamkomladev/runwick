using System.Text;
using Runwick.Registration;

namespace Runwick.Workflows;

internal enum InvocationKind
{
    Completed,
    Faulted,
    NeedsAttention,
    Park,
}

internal sealed record InvocationOutcome(
    InvocationKind Kind, object? Result, Exception? Error, string? Code, string? Message,
    IReadOnlyList<WaitRecord> Waits, IReadOnlyDictionary<string, string> Attributes);

/// <summary>
/// One invocation of a workflow handler (24 §2.1). Saved steps replay; a wait that cannot be answered now sets the latch
/// and returns a task that never completes, so nothing is thrown into user code. After the latch every call returns a
/// never-completing task; step bodies already started are drained and saved before the run parks.
/// </summary>
#pragma warning disable CA1001 // _bodies never allocates a wait handle; abandoned handler tasks may still reference it.
internal sealed class WorkflowContext : IWorkflowContext
#pragma warning restore CA1001
{
    readonly RunSnapshot _run;
    readonly IWorkflowStore _store;
    readonly Guid _attempt;
    readonly TimeProvider _time;
    readonly CancellationToken _ct;
    readonly Lock _lock = new();
    readonly TaskCompletionSource _latch = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Dictionary<string, SavedStep> _saved;
    readonly Dictionary<int, SavedStep> _byOrdinal;
    readonly Dictionary<string, WaitRecord> _waits;
    readonly HashSet<long> _consumed = [];
    readonly Dictionary<(string Kind, string Name, string? Key), int> _occurrences = [];
    readonly List<Task> _inflight = [];
    readonly List<WaitRecord> _pending = [];
    readonly Dictionary<string, string> _attributes = new(StringComparer.Ordinal);
    readonly SemaphoreSlim _bodies = new(WorkflowValues.MaxParallelBodies, WorkflowValues.MaxParallelBodies);
    int _ordinal;
    int _newSteps;
    (string Code, string Message)? _attention;
    Exception? _fatal;

    public WorkflowContext(RunSnapshot run, IWorkflowStore store, Guid attempt, TimeProvider time, CancellationToken ct)
    {
        _run = run;
        _store = store;
        _attempt = attempt;
        _time = time;
        _ct = ct;
        _saved = run.Steps.ToDictionary(s => s.StepId, StringComparer.Ordinal);
        _byOrdinal = run.Steps.ToDictionary(s => s.Ordinal);
        _waits = run.Waits.ToDictionary(w => w.WaitId, StringComparer.Ordinal);
    }

    public WorkflowRunId RunId => new(_run.RunId);

    bool Latched => _latch.Task.IsCompleted;

    DateTimeOffset Now => _time.GetUtcNow();

    static Task<T> Never<T>() => new TaskCompletionSource<T>().Task;

    /// <summary>Runs the handler until it returns or the latch is set, then drains in-flight step bodies.</summary>
    public async Task<InvocationOutcome> RunAsync(Func<IWorkflowContext, CancellationToken, Task<object?>> handler)
    {
        Task<object?> task;
        try
        {
            task = handler(this, _ct);
        }
        catch (Exception ex)
        {
            task = Task.FromException<object?>(ex);
        }

        await Task.WhenAny(task, _latch.Task).ConfigureAwait(false);
        while (true)
        {
            Task[] running;
            lock (_lock)
            {
                running = [.. _inflight.Where(t => !t.IsCompleted)];
            }

            if (running.Length == 0)
            {
                break;
            }

            await Task.WhenAll(running).ConfigureAwait(false); // bodies never throw: failures are recorded
        }

        var value = task.IsCompletedSuccessfully ? await task.ConfigureAwait(false) : null;
        lock (_lock)
        {
            var attributes = new Dictionary<string, string>(_attributes, StringComparer.Ordinal);
            // A store failure or lost ownership is a fault of this activation; the handler decides retry or final failure.
            if (_fatal is not null)
            {
                return new(InvocationKind.Faulted, null, _fatal, null, null, [], attributes);
            }

            if (_attention is { } a)
            {
                return new(InvocationKind.NeedsAttention, null, null, a.Code, a.Message, [], attributes);
            }

            // Once a wait suspended this invocation, a handler that still returns (a non-durable await) does not complete the run.
            if (task.IsCompletedSuccessfully && _pending.Count == 0)
            {
                return new(InvocationKind.Completed, value, null, null, null, [], attributes);
            }

            if (task.IsCompleted)
            {
                var error = task.IsFaulted ? task.Exception!.InnerException! : new OperationCanceledException(_ct);
                return new(InvocationKind.Faulted, null, error, null, null, [], attributes);
            }

            return new(InvocationKind.Park, null, null, null, null, [.. _pending], attributes);
        }
    }

    void Suspend(WaitRecord? wait)
    {
        lock (_lock)
        {
            if (wait is not null && _pending.All(p => p.WaitId != wait.WaitId))
            {
                _pending.Add(wait);
            }
        }

        _latch.TrySetResult();
    }

    void Attention(string code, string message)
    {
        lock (_lock)
        {
            _attention ??= (code, message);
        }

        _latch.TrySetResult();
    }

    void Fatal(Exception ex)
    {
        lock (_lock)
        {
            _fatal ??= ex;
        }

        _latch.TrySetResult();
    }

    int Next(string kind, string name, string? key)
    {
        var occurrence = _occurrences.GetValueOrDefault((kind, name, key));
        _occurrences[(kind, name, key)] = occurrence + 1;
        return occurrence;
    }

    static string TypeName(Type type) => type.FullName ?? type.Name;

    // ------------------------------------------------------------------ steps

    public async Task<T> StepAsync<T>(string name, Func<Task<T>> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        var outcome = await Step(name, key, TypeName(typeof(T)), async () => StepResult<T>.Succeeded(await body().ConfigureAwait(false))).ConfigureAwait(false);
        if (outcome.Error is { } e)
        {
            Attention(e.Code, e.Message);
            return await Never<T>().ConfigureAwait(false);
        }

        return outcome.Value!;
    }

    public async Task StepAsync(string name, Func<Task> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        var outcome = await Step<object?>(name, key, "void", async () =>
        {
            await body().ConfigureAwait(false);
            return StepResult<object?>.Succeeded(null);
        }).ConfigureAwait(false);
        if (outcome.Error is { } e)
        {
            Attention(e.Code, e.Message);
            await Never<bool>().ConfigureAwait(false);
        }
    }

    public Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<Task<StepResult<T>>> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Step(name, key, TypeName(typeof(T)), body);
    }

    Task<StepOutcome<T>> Step<T>(string name, string? key, string resultType, Func<Task<StepResult<T>>> body)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (Latched)
        {
            return Never<StepOutcome<T>>();
        }

        string id;
        byte[] digest;
        int ordinal, occurrence;
        SavedStep? saved, other = null;
        lock (_lock)
        {
            occurrence = Next("step", name, key);
            ordinal = _ordinal++;
            id = WorkflowValues.Id("step", name, key, occurrence);
            digest = WorkflowValues.StepDigest("step", name, key, occurrence, resultType);
            if (!_saved.TryGetValue(id, out saved))
            {
                _byOrdinal.TryGetValue(ordinal, out other);
                if (other is null && _run.Steps.Count + ++_newSteps > WorkflowValues.MaxStepsPerRun)
                {
                    throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"A run may have at most {WorkflowValues.MaxStepsPerRun} steps.");
                }
            }
        }

        if (other is not null || (saved is not null && !saved.Digest.AsSpan().SequenceEqual(digest)))
        {
            // Stop before any new effect: the code no longer matches the saved history (24 §2.4).
            var was = other ?? saved!;
            Attention(RunwickErrorCodes.WorkflowReplayMismatch,
                $"Step call {ordinal} '{name}' does not match the saved step '{was.Name}' (occurrence {was.Occurrence}).");
            return Never<StepOutcome<T>>();
        }

        if (saved is not null)
        {
            return Task.FromResult(saved.State == "succeeded"
                ? new StepOutcome<T>(saved.Result is null ? default : WorkflowValues.Deserialize<T>(saved.Result), null)
                : new StepOutcome<T>(default, new StepError(saved.ErrorCode ?? "", saved.ErrorMessage ?? "")));
        }

        var run = RunBodyAsync(id, new SavedStep(id, ordinal, "step", name, key, occurrence, digest, "", null, null, null, 0), body);
        lock (_lock)
        {
            _inflight.Add(run);
        }

        return Settle(run);
    }

    async Task<StepOutcome<T>> Settle<T>(Task<StepOutcome<T>?> run)
    {
        var outcome = await run.ConfigureAwait(false);
        return outcome is null || Latched ? await Never<StepOutcome<T>>().ConfigureAwait(false) : outcome;
    }

    /// <summary>Runs the body under the step's attempt budget and saves the result. Null when the run must park or stop.</summary>
    async Task<StepOutcome<T>?> RunBodyAsync<T>(string id, SavedStep shape, Func<Task<StepResult<T>>> body)
    {
        var attempts = new List<StepAttempt>();
        var prior = _run.AttemptCounts.GetValueOrDefault(id);
        if (prior > 0 && _waits.TryGetValue(RetryWaitId(id, prior), out var retry) && retry.State == "open" && retry.DueAt > Now)
        {
            Suspend(retry); // woken by something else before the retry is due
            return null;
        }

        var acquired = false;
        try
        {
            await _bodies.WaitAsync(_ct).ConfigureAwait(false);
            acquired = true;
            for (var n = prior + 1; ; n++)
            {
                var started = Now;
                StepResult<T> result;
                var outcome = "exception";
                try
                {
                    result = await body().ConfigureAwait(false) ?? throw new InvalidOperationException("A step body returned no StepResult.");
                    outcome = result.Kind switch { StepResultKind.Succeeded => "succeeded", StepResultKind.Failed => "failed", _ => "retry" };
                }
                catch (OperationCanceledException) when (_ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (PermanentJobFailureException ex)
                {
                    result = StepResult<T>.Failed(ex.Code, ex.Message); // the job contract's "do not retry", as for handlers
                    outcome = "failed";
                }
                catch (Exception ex)
                {
                    result = StepResult<T>.Retry(ex.GetType().Name + ": " + ex.Message, TimeSpan.Zero);
                }

                attempts.Add(new StepAttempt(n, started, Now, outcome, outcome == "succeeded" ? null : Truncate(result.Code)));
                if (result.Kind == StepResultKind.Succeeded)
                {
                    byte[] bytes;
                    try
                    {
                        bytes = WorkflowValues.Serialize(result.Value, typeof(T), WorkflowValues.MaxResultBytes, $"result of step '{shape.Name}'");
                    }
                    catch (WorkflowException ex)
                    {
                        return await SaveFailedAsync<T>(id, shape, attempts, ex.Code, ex.Message).ConfigureAwait(false);
                    }

                    await SaveAsync(id, shape with { State = "succeeded", Result = bytes, Attempts = n }, attempts).ConfigureAwait(false);
                    return new StepOutcome<T>(result.Value, null);
                }

                if (result.Kind == StepResultKind.Failed)
                {
                    return await SaveFailedAsync<T>(id, shape, attempts, result.Code!, result.Message!).ConfigureAwait(false);
                }

                if (n >= WorkflowValues.StepAttemptBudget)
                {
                    return await SaveFailedAsync<T>(id, shape, attempts, RunwickErrorCodes.WorkflowStepRetriesExhausted, result.Message ?? "").ConfigureAwait(false);
                }

                if (result.Delay >= WorkflowValues.ParkedRetryDelay)
                {
                    await SaveAsync(id, null, attempts).ConfigureAwait(false);
                    Suspend(new WaitRecord(RetryWaitId(id, n), "retry", null, WorkflowValues.CeilMs(Now + result.Delay), "open", null));
                    return null;
                }

                if (result.Delay > TimeSpan.Zero)
                {
                    await Task.Delay(result.Delay, _time, _ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            Fatal(ex); // a rejected save (workflow_ownership_lost), a store failure or cancellation ends the activation
            return null;
        }
        finally
        {
            if (acquired)
            {
                _bodies.Release();
            }
        }
    }

    async Task<StepOutcome<T>> SaveFailedAsync<T>(string id, SavedStep shape, List<StepAttempt> attempts, string code, string message)
    {
        await SaveAsync(id, shape with { State = "failed", ErrorCode = code, ErrorMessage = message, Attempts = attempts[^1].Attempt }, attempts).ConfigureAwait(false);
        return new StepOutcome<T>(default, new StepError(code, message));
    }

    Task SaveAsync(string id, SavedStep? step, List<StepAttempt> attempts)
    {
        Dictionary<string, string> attributes;
        lock (_lock)
        {
            attributes = new(_attributes, StringComparer.Ordinal);
        }

        return _store.SaveStepAsync(_run.RunId, _attempt, id, step, attempts, attributes, _ct);
    }

    static string RetryWaitId(string stepId, int attempt) => WorkflowValues.Id("retry", stepId, null, attempt);

    static string? Truncate(string? text) => text is { Length: > 256 } ? text[..256] : text;

    // ------------------------------------------------------------------ waits

    public async Task<EventOutcome<T>> WaitForEventAsync<T>(string eventName, TimeSpan? timeout = null)
    {
        if (!Identifiers.IsName(eventName))
        {
            throw new ArgumentException("Event names follow the name grammar (1–128 of A-Z a-z 0-9 . _ -).", nameof(eventName));
        }

        if (Latched)
        {
            return await Never<EventOutcome<T>>().ConfigureAwait(false);
        }

        string id;
        WaitRecord? existing;
        InboxMessage? message;
        lock (_lock)
        {
            id = WorkflowValues.Id("event", eventName, null, Next("event", eventName, null));
            _waits.TryGetValue(id, out existing);
            message = existing is { State: "resolved" }
                ? _run.Inbox.FirstOrDefault(m => m.ConsumedByWait == id)
                : existing is null or { State: "open" }
                    ? _run.Inbox.FirstOrDefault(m => m.ConsumedByWait is null && m.EventName == eventName && !_consumed.Contains(m.Seq))
                    : null;
            if (existing is not { State: "resolved" } && message is not null)
            {
                _consumed.Add(message.Seq);
            }
        }

        if (existing is { State: "timed_out" })
        {
            return new EventOutcome<T>(true, default);
        }

        if (existing is { State: "resolved" })
        {
            return new EventOutcome<T>(false, WorkflowValues.Deserialize<T>(message!.Payload));
        }

        var due = existing is not null ? existing.DueAt : timeout is { } t ? WorkflowValues.CeilMs(Now + t) : null;
        if (message is not null)
        {
            // Already answered: complete in this invocation without parking.
            if (await ResolveAsync(new WaitRecord(id, "event", eventName, due, "resolved", message.MessageId), message.Seq).ConfigureAwait(false))
            {
                return new EventOutcome<T>(false, WorkflowValues.Deserialize<T>(message.Payload));
            }
        }
        else if (due <= Now)
        {
            if (await ResolveAsync(new WaitRecord(id, "event", eventName, due, "timed_out", null), null).ConfigureAwait(false))
            {
                return new EventOutcome<T>(true, default);
            }
        }
        else
        {
            Suspend(existing ?? new WaitRecord(id, "event", eventName, due, "open", null));
        }

        return await Never<EventOutcome<T>>().ConfigureAwait(false);
    }

    public Task SleepAsync(string name, TimeSpan delay) => Sleep(name, () => Now + delay);

    public Task SleepUntilAsync(string name, DateTimeOffset until) => Sleep(name, () => until);

    async Task Sleep(string name, Func<DateTimeOffset> until)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (Latched)
        {
            await Never<bool>().ConfigureAwait(false);
        }

        string id;
        WaitRecord? existing;
        lock (_lock)
        {
            id = WorkflowValues.Id("sleep", name, null, Next("sleep", name, null));
            _waits.TryGetValue(id, out existing);
        }

        if (existing is { State: not "open" })
        {
            return;
        }

        var due = existing?.DueAt ?? WorkflowValues.CeilMs(until());
        if (due <= Now)
        {
            if (existing is null || await ResolveAsync(existing with { State = "resolved" }, null).ConfigureAwait(false))
            {
                return;
            }
        }
        else
        {
            Suspend(existing ?? new WaitRecord(id, "sleep", null, due, "open", null));
        }

        await Never<bool>().ConfigureAwait(false);
    }

    async Task<bool> ResolveAsync(WaitRecord wait, long? inboxSeq)
    {
        try
        {
            await _store.ResolveWaitAsync(_run.RunId, _attempt, wait, inboxSeq, _ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Fatal(ex);
            return false;
        }
    }

    public void SetAttribute(string name, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        if (Encoding.UTF8.GetByteCount(name) > WorkflowValues.MaxAttributeNameBytes || Encoding.UTF8.GetByteCount(value) > WorkflowValues.MaxAttributeValueBytes)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded,
                $"Attribute names are at most {WorkflowValues.MaxAttributeNameBytes} bytes and values at most {WorkflowValues.MaxAttributeValueBytes} bytes.");
        }

        lock (_lock)
        {
            // shortcut: counts only the attributes set in this activation, not ones saved earlier; count stored rows when B3 reads them back.
            if (!_attributes.ContainsKey(name) && _attributes.Count >= WorkflowValues.MaxAttributes)
            {
                throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"A run may have at most {WorkflowValues.MaxAttributes} attributes.");
            }

            _attributes[name] = value;
        }
    }
}
