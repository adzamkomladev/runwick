using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Serialization;

namespace Runwick.Workflows;

internal enum InvocationKind
{
    Completed,
    Faulted,
    NeedsAttention,
    Park,
    Abandoned,
    ContinueAsNew,
}

internal sealed record InvocationOutcome(
    InvocationKind Kind, object? Result, Exception? Error, string? Code, string? Message,
    IReadOnlyList<WaitRecord> Waits, IReadOnlyDictionary<string, string> Attributes, NewRun? Next = null, string? StopBefore = null);

/// <summary>
/// One invocation of a workflow handler (24 §2.1). Saved steps replay; a wait that cannot be answered now sets the latch
/// and returns a task that never completes, so nothing is thrown into user code. After the latch every call returns a
/// never-completing task; step bodies already started are drained and saved before the run parks.
/// </summary>
#pragma warning disable CA1001 // _bodies never allocates a wait handle; abandoned handler tasks may still reference it.
internal sealed class WorkflowContext : IWorkflowContext
#pragma warning restore CA1001
{
    internal WorkflowCodec Codec { get; init; } = WorkflowCodec.Default;

    readonly RunSnapshot _run;
    readonly StepStop _stop;
    string? _stoppedBefore;
    readonly IWorkflowStore _store;
    readonly Guid _attempt;
    readonly TimeProvider _time;
    readonly CancellationToken _ct;
    readonly Lock _lock = new();
    readonly TaskCompletionSource _latch = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Dictionary<string, SavedStep> _saved;
    readonly Dictionary<string, WaitRecord> _waits;
    readonly HashSet<string> _unvisited = new(StringComparer.Ordinal); // saved history this invocation has not called yet (24 §2.4)
    readonly HashSet<string> _delivered = new(StringComparer.Ordinal); // results handed to the handler in this invocation
    readonly HashSet<long> _consumed = [];
    readonly Dictionary<(string Kind, string Name, string? Key), int> _occurrences = [];
    readonly List<Task> _inflight = [];
    readonly List<WaitRecord> _pending = [];
    readonly Dictionary<string, string> _attributes = new(StringComparer.Ordinal); // names this activation set to a new value, with their latest value
    readonly SemaphoreSlim _bodies = new(WorkflowValues.MaxParallelBodies, WorkflowValues.MaxParallelBodies);
    readonly CancellationTokenSource _user;
    readonly string _stepKind;
    readonly string _prefix;
    readonly Func<object, string?, Type?, NewRun>? _newRun;
    readonly IReadOnlyCollection<string> _compensatable;
    readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    readonly Dictionary<string, bool> _decisions = new(StringComparer.Ordinal);
    readonly List<SavedStep> _markers = [];
    readonly List<string> _frontier = []; // results the handler has been given that no later result already depended on (24 §19.8)
    readonly HashSet<string> _replacedBeforeDelivery = new(StringComparer.Ordinal);
    readonly HandlerPump _pump;
    readonly Dictionary<string, byte[]?> _values = new(StringComparer.Ordinal); // step results read ahead, dropped once handed over
    readonly Dictionary<string, Task<IReadOnlyDictionary<string, byte[]>?>> _reading = new(StringComparer.Ordinal); // values a read is fetching
    readonly HashSet<string> _taken = new(StringComparer.Ordinal); // values already asked for: never read ahead into the cache again
    readonly SemaphoreSlim _reads = new(MaxParallelReads, MaxParallelReads);
    readonly List<Task> _replays = []; // replay reads and resolutions, and every handover until it counts as delivered: the cut-list judgement waits for them
    List<SavedStep>? _readAhead;
    long _valueBytes; // bytes held in _values
    bool _closed; // the outcome is being read: no body is admitted any more
    Task _markerSave = Task.CompletedTask;
    string _scope = ""; // an undo's target: its steps and waits have identities of their own per target (24 §13.5)
    int _ordinal;
    int _newSteps;
    (string Code, string Message)? _attention;
    Exception? _fatal;
    bool _abandoned;
    NewRun? _continue;

    /// <summary>Bytes of step results read ahead and not yet handed over (at most <see cref="ReadAheadBytes"/>).</summary>
    internal long ReadAheadHeld
    {
        get
        {
            lock (_lock)
            {
                return _valueBytes;
            }
        }
    }

    /// <summary>Measure each step try's process-wide resource window (the worker's <c>RecordResourceUsage</c>, 24 §19.4).</summary>
    public bool RecordUsage { get; init; }

    internal Worker.WorkflowActivity? Activity { get; init; }

    /// <summary>
    /// Numbers each checkpoint's attribute snapshot in capture order, taken under the lock that copies it (24 §15.2). One counter per
    /// attempt: every context an activation creates for it (after a reload, for the cleanup) shares it, so numbers never restart.
    /// </summary>
    public System.Runtime.CompilerServices.StrongBox<long> AttributeSeq { get; init; } = new();

    // cleanup: runs OnAbandonedAsync, whose steps and waits have identities of their own (24 §8).
    // newRun: builds a child or successor run from a workflow input, an optional business ID and the result type read (null: this run's).
    // compensate: runs operator undo operations, whose steps and waits have identities of their own too (24 §13.6).
    // compensatable: the step names the handler registered undo operations for; they are saved as pending before their body runs.
    public WorkflowContext(RunSnapshot run, IWorkflowStore store, Guid attempt, TimeProvider time, CancellationToken ct, bool cleanup = false,
        Func<object, string?, Type?, NewRun>? newRun = null, bool compensate = false, IReadOnlyCollection<string>? compensatable = null)
    {
        _compensatable = !cleanup && !compensate ? compensatable ?? [] : [];
        _run = run;
        _store = store;
        _stop = new StepStop(run);
        _attempt = attempt;
        _time = time;
        _ct = ct;
        _newRun = newRun;
        _stepKind = compensate ? "undo" : cleanup ? "cleanup" : "step";
        _prefix = compensate ? "undo." : cleanup ? "cleanup." : "";
        _user = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _saved = run.Steps.ToDictionary(s => s.StepId, StringComparer.Ordinal);
        _waits = run.Waits.ToDictionary(w => w.WaitId, StringComparer.Ordinal);
        if (!compensate)
        {
            TrackHistory();
        }

        _pump = new HandlerPump(Fatal);
    }

    string? ReplayScope => _stepKind == "step" ? null : _stepKind + _scope;

    // The marker for a completed undo lets replay skip that entire target. Only
    // the current target's own calls may be required before its next effect.
    void TrackHistory()
    {
        _unvisited.Clear();
        _unvisited.UnionWith(_run.Steps.Where(s => s.Kind == _stepKind
            && (_stepKind != "undo" || s.StepId == WorkflowValues.Id(_stepKind + _scope, s.Name, s.Key, s.Occurrence))).Select(s => s.StepId));

        // A step's latest retry stands for it while the step has saved tries and no row yet, open or already resolved by its timer: the
        // step is called again, or the code no longer makes it (24 §2.5). A retry's digest names the phase (and undo target) that owns it;
        // one saved without that digest is owned by every phase, so it is never ignored.
        var latest = _run.AttemptCounts.Where(a => !_saved.ContainsKey(a.Key)).Select(a => RetryWaitId(a.Key, a.Value)).ToHashSet(StringComparer.Ordinal);
        var owner = RetryOwner(_stepKind + _scope);
        var scope = ReplayScope;
        _unvisited.UnionWith(_run.Waits.Where(w => w.Kind == "retry"
            ? (w.State == "open" || latest.Contains(w.WaitId)) && Owned(w, owner)
            : w.Kind != "member" && w.ReplayScope == scope).Select(w => w.WaitId));
    }

    /// <summary>The identity kind of a wait or marker: cleanup and undo code have their own namespaces, so they never replay the main history.</summary>
    string K(string kind) => _prefix + kind + _scope;

    /// <summary>Marks an operation as called in this invocation. Call under the lock.</summary>
    void Visit(string id)
    {
        _seen.Add(id);
        _unvisited.Remove(id);
    }

    public WorkflowRunId RunId => new(_run.RunId);

    bool Latched => _latch.Task.IsCompleted;

    DateTimeOffset Now => _time.GetUtcNow();

    static Task<T> Never<T>() => new TaskCompletionSource<T>().Task;

    /// <summary>
    /// The recorded dependencies of an operation being called (24 §19.8): the frontier of results the handler has been given so far. A
    /// frontier over <see cref="WorkflowValues.MaxDependencies"/> is cut to its one more most recent results, so a list longer than the limit
    /// says it was cut and one of exactly the limit is complete. Call under the lock.
    /// </summary>
    string[] Observed() => [.. _frontier.Count <= WorkflowValues.MaxDependencies ? _frontier : _frontier[^(WorkflowValues.MaxDependencies + 1)..]];

    static bool Cut(IReadOnlyList<string> dependsOn) => dependsOn.Count > WorkflowValues.MaxDependencies;

    /// <summary>
    /// An operation's result reaches the handler as its own item on the handler's pump, never in the middle of handler code: it replaces
    /// the results it depended on in the frontier. The returned task completes on the pump right after, so the handler resumes there.
    /// <paramref name="reset"/> starts a new frontier (an undo target's scope). The result counts as delivered for the replay check only
    /// once the handler code it resumed has run: until then that code may still be about to call what depended on it (24 §2.4), so the
    /// handover is outstanding replay work until then. <paramref name="delivered"/>: the task the caller already waits on (24 §2.1).
    /// </summary>
    Task Deliver(string id, IReadOnlyList<string>? dependsOn, bool reset = false, TaskCompletionSource<bool>? delivered = null)
    {
        var counted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _replays.Add(counted.Task);
        }

        return _pump.Run(() => Handed(id, dependsOn, reset), delivered ?? new(), () =>
        {
            lock (_lock)
            {
                _delivered.Add(id);
            }

            counted.SetResult();
        });
    }

    /// <summary>The result <paramref name="id"/> replaces the results it depended on in the frontier. Call on the pump.</summary>
    void Handed(string id, IReadOnlyList<string>? dependsOn, bool reset)
    {
        lock (_lock)
        {
            if (reset)
            {
                _frontier.Clear();
                _replacedBeforeDelivery.Clear();
            }
            else if (dependsOn is { Count: > 0 })
            {
                // Replay may deliver a descendant before its recorded prerequisites.
                // Retire its incoming edges even when the descendant itself was
                // already replaced, so a reversed chain still has a single tip.
                foreach (var dependency in dependsOn)
                {
                    if (!_delivered.Contains(dependency))
                    {
                        _replacedBeforeDelivery.Add(dependency);
                    }
                }

                if (dependsOn.Count == 1)
                {
                    _frontier.Remove(dependsOn[0]);
                }
                else
                {
                    var replaced = dependsOn.ToHashSet(StringComparer.Ordinal);
                    _frontier.RemoveAll(replaced.Contains);
                }
            }

            if (!_replacedBeforeDelivery.Remove(id))
            {
                _frontier.Remove(id);
                _frontier.Add(id);
            }
        }
    }

    /// <summary>
    /// Replay check before a new effect (24 §2.4): a saved operation this invocation has not called although every result it recorded as a
    /// dependency was already given to the handler means the code no longer makes that call. Runs as a pump item, so the handler code
    /// those results resumed has finished. Until the replay is <paramref name="settled"/> (nothing outstanding that could still hand over a
    /// dependency: the handler returned, the drain, or an admission that waited for it) <paramref name="undecided"/> says one could not be
    /// judged yet: one whose dependency list was cut (§19.8), or one with a dependency this invocation already called whose result is still
    /// on its way (a replay read, its handover). Call under the lock.
    /// </summary>
    string? Overdue(bool settled, out bool undecided)
    {
        undecided = false;
        foreach (var id in _unvisited)
        {
            var (name, deps) = _saved.TryGetValue(id, out var s) ? (s.Name, s.DependsOn) : (_waits[id].EventName ?? _waits[id].Kind, _waits[id].DependsOn);
            if (deps is null)
            {
                continue;
            }

            if (!deps.All(_delivered.Contains))
            {
                undecided |= !settled && deps.Any(d => !_delivered.Contains(d) && _seen.Contains(d));
                continue;
            }

            if (!settled && Cut(deps))
            {
                undecided = true;
                continue;
            }

            return s is null && _waits[id].Kind == "retry"
                ? "A step with a parked retry was not called again although everything it depended on was replayed."
                : $"The saved {(s is null ? "wait" : "step")} '{name}' was not called again although everything it depended on was replayed.";
        }

        return null;
    }

    /// <summary>Saved history a handler that returns has not replayed (24 §2.4): every saved step, and every overdue wait. Call under the lock.</summary>
    string? Unfinished()
    {
        if (_stepKind == "undo")
        {
            return null; // targets already undone are skipped, so their undo steps are not called again
        }

        return _unvisited.FirstOrDefault(_saved.ContainsKey) is { } id
            ? $"The saved step '{_saved[id].Name}' was not called again before the handler returned."
            : Overdue(settled: true, out _);
    }

    /// <summary>Runs the handler until it returns or the latch is set, then drains in-flight step bodies.</summary>
    public async Task<InvocationOutcome> RunAsync(Func<IWorkflowContext, CancellationToken, Task<object?>> handler)
    {
        // The handler runs on its own pump (24 §19.8); the pump stops with the invocation, dropping what a parked handler left behind.
        _ = _pump.PumpAsync(); // ends when the pump completes below; nothing awaits it
        var started = new TaskCompletionSource<Task<object?>>();
        _pump.Post(_ =>
        {
            try
            {
                started.SetResult(handler(this, _user.Token));
            }
            catch (Exception ex)
            {
                started.SetResult(Task.FromException<object?>(ex));
            }
        }, null);
        var task = await started.Task.ConfigureAwait(false);
        try
        {
            await Task.WhenAny(task, _latch.Task).ConfigureAwait(false);
            return await DrainAsync(task).ConfigureAwait(false);
        }
        finally
        {
            _pump.Complete();
        }
    }

    /// <summary>Waits for in-flight step bodies, reads, resolutions and pending markers, then reads what the invocation came to.</summary>
    async Task<InvocationOutcome> DrainAsync(Task<object?> task)
    {
        // The outcome is read once nothing is queued or in flight; a body called after that is not admitted (24 §2.1).
        await QuiesceAsync(close: true).ConfigureAwait(false);
        try
        {
            await FlushMarkers().ConfigureAwait(false); // patch decisions are saved before the run parks or finishes
        }
        catch (Exception ex)
        {
            Fatal(ex);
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

            if (_abandoned)
            {
                return new(InvocationKind.Abandoned, null, null, null, null, [], attributes);
            }

            if (_attention is { } a)
            {
                return new(InvocationKind.NeedsAttention, null, null, a.Code, a.Message, [], attributes);
            }

            if (_stoppedBefore is not null && !task.IsFaulted && !task.IsCanceled)
            {
                return new(InvocationKind.Park, null, null, null, null, [.. _pending], attributes, StopBefore: _stoppedBefore);
            }

            // Finishing or continuing with saved history left unreplayed would skip recorded work (24 §2.4).
            if ((_continue is not null || (task.IsCompletedSuccessfully && _pending.Count == 0)) && Unfinished() is { } unfinished)
            {
                return new(InvocationKind.NeedsAttention, null, null, RunwickErrorCodes.WorkflowReplayMismatch, unfinished, [], attributes);
            }

            // A park that creates a child is a new effect: like a step, it does not start beside skipped saved history (24 §2.4).
            if (_pending.Any(w => w.Child is not null) && Overdue(settled: true, out _) is { } skipped)
            {
                return new(InvocationKind.NeedsAttention, null, null, RunwickErrorCodes.WorkflowReplayMismatch, skipped, [], attributes);
            }

            if (_continue is not null)
            {
                return new(InvocationKind.ContinueAsNew, null, null, null, null, [], attributes, _continue);
            }

            // Once a wait suspended this invocation, a handler that still returns (a non-durable await) does not complete the run: it parks.
            if (task.IsCompletedSuccessfully && _pending.Count == 0)
            {
                return new(InvocationKind.Completed, value, null, null, null, [], attributes);
            }

            if (task.IsFaulted || task.IsCanceled)
            {
                var error = task.IsFaulted ? task.Exception!.InnerException! : new OperationCanceledException(_ct);
                return new(InvocationKind.Faulted, null, error, null, null, [], attributes);
            }

            return new(InvocationKind.Park, null, null, null, null, [.. _pending], attributes);
        }
    }

    /// <summary>
    /// Waits until the handler's work has run out: items the handler queued (a posted callback, a delivery's continuation, a callback a
    /// callback posted) have run, so a throwing callback faults the invocation and every delivered result counts for the replay check, and
    /// the work they started is drained in turn. Decided by an item on the pump, where no other item runs: nothing else queued and nothing
    /// in flight. <paramref name="close"/> ends admission in the same step (24 §2.1, §19.8).
    /// </summary>
    async Task QuiesceAsync(bool close)
    {
        while (true)
        {
            await DrainBodiesAsync().ConfigureAwait(false);
            var quiet = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pump.Post(_ =>
            {
                lock (_lock)
                {
                    // In flight first: a handover queues its result before it stops counting as in flight, so one that finishes while
                    // this looks is seen either still in flight or queued.
                    var done = _inflight.All(t => t.IsCompleted) && _pump.Queued == 0;
                    _closed |= done && close;
                    quiet.SetResult(done);
                }
            }, null);
            if (await quiet.Task.ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>Waits until every step called so far has been admitted, run and saved (or refused), and every read or resolution handed over.</summary>
    async Task DrainBodiesAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_lock)
            {
                running = [.. _inflight.Where(t => !t.IsCompleted)];
            }

            if (running.Length == 0)
            {
                return;
            }

            await Task.WhenAll(running).ConfigureAwait(false); // handovers never throw: failures are recorded
        }
    }

    void Suspend(params WaitRecord[] waits)
    {
        lock (_lock)
        {
            foreach (var wait in waits)
            {
                if (_pending.All(p => p.WaitId != wait.WaitId))
                {
                    _pending.Add(wait);
                }
            }
        }

        _latch.TrySetResult();
    }

    /// <summary>
    /// Cancellation or the deadline reached a running invocation (24 §8): no new effects, the handler's token is cancelled,
    /// bodies already running drain and are saved, then the activation runs the cleanup.
    /// </summary>
    public void Abandon()
    {
        lock (_lock)
        {
            _abandoned = true;
        }

        _latch.TrySetResult();
        try
        {
            _user.Cancel();
        }
        catch (AggregateException)
        {
            // A throwing registration in user code must not stop the abandonment.
        }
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
            // An unresolved commit or lost ownership must end the activation as it is, never settle the run: it wins over an ordinary
            // fault a parallel step reported first.
            if (_fatal is null || (Unresolved(ex) && !Unresolved(_fatal)))
            {
                _fatal = ex;
            }
        }

        _latch.TrySetResult();
    }

    static bool Unresolved(Exception ex) =>
        ex is StoreOutcomeUnknownException or JobOwnershipLostException or WorkflowException { Code: RunwickErrorCodes.WorkflowOwnershipLost };

    int Next(string kind, string name, string? key)
    {
        var occurrence = _occurrences.GetValueOrDefault((kind, name, key));
        _occurrences[(kind, name, key)] = occurrence + 1;
        return occurrence;
    }

    static string TypeName(Type type) => type.FullName ?? type.Name;

    // ------------------------------------------------------------------ steps

    public Task<T> StepAsync<T>(string name, Func<Task<T>> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return StepAsync<T>(name, _ => body(), key);
    }

    public Task StepAsync(string name, Func<Task> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return StepAsync(name, _ => body(), key);
    }

    public Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<Task<StepResult<T>>> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return TryStepAsync<T>(name, _ => body(), key);
    }

    public async Task<T> StepAsync<T>(string name, Func<IStepContext, Task<T>> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        // A failure never reaches the handler: Step parks the run in needs_attention (24 §4).
        var outcome = await Step(name, key, TypeName(typeof(T)), attention: true, async s => StepResult<T>.Succeeded(await body(s).ConfigureAwait(false)))
            .ConfigureAwait(false);
        return outcome.Value!;
    }

    public async Task StepAsync(string name, Func<IStepContext, Task> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        await Step<object?>(name, key, "void", attention: true, async s =>
        {
            await body(s).ConfigureAwait(false);
            return StepResult<object?>.Succeeded(null);
        }).ConfigureAwait(false);
    }

    public Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<IStepContext, Task<StepResult<T>>> body, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Step(name, key, TypeName(typeof(T)), attention: false, body);
    }

    public async Task<TResult> StepAsync<TInput, TResult>(string name, IWorkflowStep<TInput, TResult> step, TInput input, string? key = null)
    {
        var outcome = await Reusable(name, step, input, key, attention: true).ConfigureAwait(false);
        return outcome.Value!;
    }

    public Task<StepOutcome<TResult>> TryStepAsync<TInput, TResult>(string name, IWorkflowStep<TInput, TResult> step, TInput input, string? key = null) =>
        Reusable(name, step, input, key, attention: false);

    Task<StepOutcome<TResult>> Reusable<TInput, TResult>(string name, IWorkflowStep<TInput, TResult> step, TInput input, string? key, bool attention)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (Latched)
        {
            return Never<StepOutcome<TResult>>();
        }

        var bytes = Codec.Serialize(input, typeof(TInput), WorkflowValues.MaxInputBytes, "step input");
        var intent = (TypeName(typeof(TInput)), Convert.ToHexStringLower(WorkflowValues.InputDigest(bytes)));
        return Step(name, key, TypeName(typeof(TResult)), attention,
            context => step.RunAsync(Codec.Deserialize<TInput>(bytes)!, context), intent);
    }

    /// <summary>
    /// A try's context. <see cref="Checkpoint"/> builds the fenced save of a success (step row, every try's attempt row, attributes) for a
    /// caller-transaction step (24 §15.3), which writes it in the user's transaction and sets <see cref="Saved"/> once that commit is known.
    /// </summary>
    internal sealed record StepContext(string IdempotencyKey, int Attempt, CancellationToken CancellationToken) : IStepContext
    {
        public Func<object?, Type, StepCheckpoint>? Checkpoint { get; init; }

        public bool Saved { get; set; }
    }

    /// <summary>The store this run lives in: provider extensions (caller-transaction steps) check it is theirs.</summary>
    internal IWorkflowStore Store => _store;

    /// <summary>
    /// One step call. <paramref name="attention"/> (<c>StepAsync</c>): a failure, saved or fresh, sets needs_attention at once, before its
    /// result is handed over, so a sibling wait cannot park the run first and no new effect starts beside it (24 §4).
    /// </summary>
    Task<StepOutcome<T>> Step<T>(string name, string? key, string resultType, bool attention, Func<IStepContext, Task<StepResult<T>>> body,
        (string Type, string Digest)? input = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (Latched)
        {
            return Never<StepOutcome<T>>();
        }

        string id;
        byte[] digest;
        int ordinal, occurrence;
        SavedStep? saved;
        WaitRecord? retry;
        string[] observed;
        lock (_lock)
        {
            observed = Observed();
            occurrence = Next(_stepKind, name, key);
            ordinal = _ordinal++;
            id = WorkflowValues.Id(_stepKind + _scope, name, key, occurrence);
            digest = WorkflowValues.StepDigest(_stepKind + _scope, name, key, occurrence, resultType, input);
            Visit(id);
            var retryId = RetryWaitId(id, _run.AttemptCounts.GetValueOrDefault(id));
            Visit(retryId);
            _waits.TryGetValue(retryId, out retry);
            if (!_saved.TryGetValue(id, out saved))
            {
                ReserveStep();
            }
        }

        if ((saved is not null && !saved.Digest.AsSpan().SequenceEqual(digest))
            || (saved is null && retry?.Digest is { Length: 64 } prior && !prior.AsSpan(32).SequenceEqual(digest)))
        {
            // Stop before any new effect: the code no longer matches the saved history (24 §2.4).
            var change = saved is not null && saved.ResultType != resultType ? "result type" : "declared intent";
            Attention(RunwickErrorCodes.WorkflowReplayMismatch,
                $"Step call '{name}' (occurrence {occurrence}) does not match the saved step '{name}': its {change} changed.");
            return Never<StepOutcome<T>>();
        }

        if (saved is { State: "pending" } && (saved.Generation != _run.Generation
            || _saved.ContainsKey(WorkflowValues.Id("undone", id, null, saved.Generation))))
        {
            // A pending effect may have happened. Running it again under another key (a later generation) or after an operator undid it
            // could make it happen twice: an operator settles it first, by a rerun from it (24 §2.5).
            Attention(RunwickErrorCodes.WorkflowEffectUnresolved, saved.Generation != _run.Generation
                ? $"Step '{name}' was left pending by generation {saved.Generation}; rerun from it to run it again."
                : $"Step '{name}' was left pending and has been compensated; rerun from it to run it again.");
            return Never<StepOutcome<T>>();
        }

        if (saved is { State: not "pending" })
        {
            if (attention && saved.State != "succeeded")
            {
                Attention(saved.ErrorCode ?? "", saved.ErrorMessage ?? "");
                return Never<StepOutcome<T>>();
            }

            return saved.State == "succeeded"
                ? ReplayedValue<T>(id, saved.DependsOn ?? observed, saved)
                : Replayed(id, saved.DependsOn ?? observed, new StepOutcome<T>(default, new StepError(saved.ErrorCode ?? "", saved.ErrorMessage ?? "")));
        }

        // A parked retry keeps the dependencies of the first call (24 §19.8); a pending row (a compensatable effect) keeps its own.
        var depends = saved?.DependsOn ?? retry?.DependsOn ?? observed;
        var shape = new SavedStep(id, ordinal, _stepKind, name, key, occurrence, digest, "", null, null, null, 0) { ResultType = resultType, DependsOn = depends };
        var admitted = new TaskCompletionSource<StepOutcome<T>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        StepOutcome<T>? outcome = null;
        // The drain waits for it from the call on, before the body is scheduled.
        var handover = Handover(async () => (outcome = await admitted.Task.ConfigureAwait(false)) is not null && !Latched, id, depends, body: true);

        // Admitted as a pump item after the handler code that called it, so the replay check sees what that code went on to call.
        _pump.Post(_ => Admit(id, shape, attention, body, admitted), null);
        return After(handover, () => outcome!);
    }

    /// <summary>
    /// Starts a new step body, or not: nothing new starts once the run is abandoned, needs attention or failed, or when saved history the
    /// code should already have called again was skipped (a replay mismatch, 24 §2.4). The body runs off the handler's pump (24 §19.8).
    /// </summary>
    void Admit<T>(string id, SavedStep shape, bool attention, Func<IStepContext, Task<StepResult<T>>> body, TaskCompletionSource<StepOutcome<T>?> admitted,
        bool requeued = false)
    {
        string? overdue;
        lock (_lock)
        {
            if (_abandoned || _attention is not null || _fatal is not null || _closed)
            {
                admitted.SetResult(null);
                return;
            }

            overdue = Overdue(settled: false, out var undecided);
            if (overdue is null && undecided)
            {
                // A saved operation may have been skipped, but its dependencies are still being handed over or its list was cut: the body
                // waits until the replay has nothing left to hand over (no read or resolution outstanding, and the handler code queued
                // before it ran), then it is judged (24 §2.4).
                Task[] outstanding = [.. _replays.Where(t => !t.IsCompleted)];
                if (outstanding.Length > 0)
                {
                    _ = Task.WhenAll(outstanding).ContinueWith(_ => _pump.Post(_ => Admit(id, shape, attention, body, admitted), null), CancellationToken.None,
                        TaskContinuationOptions.None, TaskScheduler.Default);
                    return;
                }

                if (!requeued && _pump.Queued > 0)
                {
                    _pump.Post(_ => Admit(id, shape, attention, body, admitted, requeued: true), null);
                    return;
                }

                overdue = Overdue(settled: true, out _);
            }
        }

        if (overdue is not null)
        {
            Attention(RunwickErrorCodes.WorkflowReplayMismatch, overdue);
            admitted.SetResult(null);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var outcome = await RunBodyAsync(id, shape, body).ConfigureAwait(false);
                if (attention && outcome?.Error is { } e)
                {
                    Attention(e.Code, e.Message);
                }

                admitted.SetResult(outcome);
            }
            catch (Exception ex)
            {
                // Even a failure before the body starts (e.g. reading the retry clock)
                // must reach Handover, which faults the activation and releases the drain.
                admitted.SetException(ex);
            }
        });
    }

    /// <summary>
    /// Store work a call waits on before its result is handed over (a body, a replay read, a wait's resolution), then the handover queued
    /// (24 §2.1): tracked by the drain until the handover is queued or the work gave up (it then set the latch, or stopped), so the outcome
    /// is never read while it is outstanding. The store work of every handover but a new body's (<paramref name="body"/>) is also replay
    /// work the cut-list judgement waits for (a body's handover itself is, through <see cref="Deliver"/>). The returned task (false: the
    /// work gave up) exists before the work starts and the pump completes it, so the caller's continuation is attached before the handover
    /// can run and is resumed inside it: a delivery never finishes, nor counts as delivered, before the handler code it resumes is queued
    /// (24 §19.8).
    /// </summary>
    Task<bool> Handover(Func<Task<bool>> work, string id, IReadOnlyList<string>? dependsOn, bool reset = false, bool body = false)
    {
        var delivered = new TaskCompletionSource<bool>();
        var done = Core();
        lock (_lock)
        {
            _inflight.Add(done);
            if (!body)
            {
                _replays.Add(done);
            }
        }

        return delivered.Task;

        async Task Core()
        {
            bool ok;
            try
            {
                ok = await work().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fatal(ex);
                ok = false;
            }

            if (!ok)
            {
                delivered.SetResult(false);
                return;
            }

            _ = Deliver(id, dependsOn, reset, delivered); // the caller waits on delivered
            Published?.Invoke();
        }
    }

    /// <summary>Test hook: runs right after a handover is queued, on the thread that finished its store work.</summary>
    internal Action? Published { get; init; }

    /// <summary>The value once its handover ran on the pump; a call whose work gave up never returns.</summary>
    static async Task<T> After<T>(Task<bool> delivered, Func<T> value) =>
        await delivered.ConfigureAwait(false) ? value() : await Never<T>().ConfigureAwait(false);

    /// <summary>A saved result, handed over like a fresh one: as its own item on the pump, never inside the handler's current code.</summary>
    async Task<StepOutcome<T>> Replayed<T>(string id, IReadOnlyList<string> dependsOn, StepOutcome<T> outcome)
    {
        await Deliver(id, dependsOn).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>A saved result read from the store when the claim left it out (24 §2.2), then handed over as <see cref="Replayed{T}"/> does.</summary>
    Task<StepOutcome<T>> ReplayedValue<T>(string id, IReadOnlyList<string> dependsOn, SavedStep saved)
    {
        byte[]? bytes = null;
        return After(Handover(async () =>
        {
            bool ok;
            (ok, bytes) = await ValueAsync("step", id, saved.Result, saved.Deferred, required: true).ConfigureAwait(false);
            return ok;
        }, id, dependsOn), () => new StepOutcome<T>(Codec.Deserialize<T>(bytes!), null));
    }

    /// <summary>Step results read ahead with the one asked for, in call order: replay of a long history reads a page per round trip.</summary>
    const int ReadAheadSteps = 16;

    /// <summary>The most bytes of results read ahead and not yet handed over that an activation holds (one page of results at their limit).</summary>
    const long ReadAheadBytes = ReadAheadSteps * (long)WorkflowValues.MaxResultBytes;

    /// <summary>Value reads of one activation in flight at once.</summary>
    const int MaxParallelReads = 4;

    /// <summary>
    /// A value replay needs (24 §2.2): <paramref name="loaded"/> unless the claim left it out (<paramref name="deferred"/>), else read from
    /// the store by the owner, a step result together with the next ones in call order. A read already fetching it is shared; values read
    /// ahead are kept up to <see cref="ReadAheadBytes"/> and never once asked for. A failed read (lost ownership, a store error) ends the
    /// activation; a <paramref name="required"/> value that is missing (left out but gone, or absent from a successful record) is a store
    /// fault too. Not ok: the caller stops (the latch is set).
    /// </summary>
    async Task<(bool Ok, byte[]? Bytes)> ValueAsync(string source, string id, byte[]? loaded, bool deferred, bool required)
    {
        if (!deferred)
        {
            if (loaded is null && required)
            {
                Fatal(new InvalidOperationException($"The stored value of {source} '{id}' of run {_run.RunId} is missing."));
                return (false, null);
            }

            return (true, loaded);
        }

        var key = source + ":" + id;
        IReadOnlyCollection<string> ids = [];
        TaskCompletionSource<IReadOnlyDictionary<string, byte[]>?>? owner = null;
        Task<IReadOnlyDictionary<string, byte[]>?>? read;
        lock (_lock)
        {
            _taken.Add(key);
            if (_values.Remove(key, out var known))
            {
                _valueBytes -= known?.Length ?? 0;
                return (true, known);
            }

            if (!_reading.TryGetValue(key, out read))
            {
                ids = source == "step" ? ReadAhead(id) : [id];
                owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                read = owner.Task;
                foreach (var i in ids)
                {
                    _reading[source + ":" + i] = read;
                }
            }
        }

        // Publish the shared read before calling the store. A synchronous store and
        // its telemetry listeners must run outside the context lock.
        if (owner is not null)
        {
            try
            {
                owner.SetResult(await Read(source, ids, [id]).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                owner.SetException(ex);
            }
        }

        var got = await read.ConfigureAwait(false);
        lock (_lock)
        {
            foreach (var other in ids)
            {
                var k = source + ":" + other;
                _reading.Remove(k);
                if (other != id && got is not null && got.TryGetValue(other, out var b) && !_taken.Contains(k) && _valueBytes + b.Length <= ReadAheadBytes
                    && _values.TryAdd(k, b))
                {
                    _valueBytes += b.Length;
                }
            }
        }

        if (got is null)
        {
            return (false, null); // the read ended the activation
        }

        if (!got.TryGetValue(id, out var bytes))
        {
            Fatal(new InvalidOperationException($"The stored value of {source} '{id}' of run {_run.RunId} was not found."));
            return (false, null);
        }

        return (true, bytes);
    }

    /// <summary>
    /// The step asked for and the next deferred results of its kind not yet called, read or being read, in call order; only the step once
    /// the read-ahead budget is held. Call under the lock.
    /// </summary>
    IReadOnlyCollection<string> ReadAhead(string id)
    {
        _readAhead ??= [.. _run.Steps.Where(s => s.Deferred && s.Kind == _stepKind).OrderBy(s => s.Ordinal).ThenBy(s => s.StepId, StringComparer.Ordinal)];
        var at = _valueBytes >= ReadAheadBytes ? -1 : _readAhead.FindIndex(s => s.StepId == id);
        return at < 0
            ? [id]
            : [id, .. _readAhead.Skip(at + 1).Where(s => !_seen.Contains(s.StepId) && !_taken.Contains("step:" + s.StepId) && !_values.ContainsKey("step:" + s.StepId)
                && !_reading.ContainsKey("step:" + s.StepId)).Take(ReadAheadSteps - 1).Select(s => s.StepId)];
    }

    /// <summary>
    /// One read of stored values by the owner (24 §2.2), at most <see cref="MaxParallelReads"/> at once, measured as an activation history
    /// read (24 §19). A failure, or a <paramref name="required"/> value the store does not have, ends the activation (a store fault): null.
    /// </summary>
    async Task<IReadOnlyDictionary<string, byte[]>?> Read(string source, IReadOnlyCollection<string> ids, IReadOnlyCollection<string> required)
    {
        var started = _time.GetTimestamp();
        try
        {
            await _reads.WaitAsync(_ct).ConfigureAwait(false);
            IReadOnlyDictionary<string, byte[]> got;
            try
            {
                got = await _store.ReadValuesAsync(_run.RunId, _attempt, source, ids, _ct).ConfigureAwait(false);
            }
            finally
            {
                _reads.Release();
            }

            if (required.FirstOrDefault(r => !got.ContainsKey(r)) is { } missing)
            {
                throw new InvalidOperationException($"The stored value of {source} '{missing}' of run {_run.RunId} was not found.");
            }

            WorkflowTelemetry.HistoryRead("activation", "ok", got.Values.Sum(v => (long)v.Length), _time.GetElapsedTime(started));
            return got;
        }
        catch (Exception ex)
        {
            WorkflowTelemetry.HistoryRead("activation", "error", 0, _time.GetElapsedTime(started));
            Fatal(ex);
            return null;
        }
    }

    /// <summary>Runs the body under the step's attempt budget and saves the result. Null when the run must park or stop.</summary>
    async Task<StepOutcome<T>?> RunBodyAsync<T>(string id, SavedStep shape, Func<IStepContext, Task<StepResult<T>>> body)
    {
        var attempts = new List<StepAttempt>();
        var prior = _run.AttemptCounts.GetValueOrDefault(id);
        var budgetBase = _run.AttemptBase.GetValueOrDefault(id); // an operator retry or rerun gives a fresh budget (24 §13.3)
        var effectKey = WorkflowValues.IdempotencyKey(_run.Application, _run.RunId, id, _run.Generation);
        string owner;
        lock (_lock)
        {
            owner = _stepKind + _scope; // an undo target's scope holds until its bodies drained (UndoAsync)
        }

        _waits.TryGetValue(RetryWaitId(id, prior), out var retry);
        if (prior > 0 && retry is { State: "open" } && retry.DueAt > Now)
        {
            Suspend(retry); // woken by something else (or retaken after a crash) before the retry is due
            return null;
        }

        var acquired = false;
        try
        {
            await FlushMarkers().ConfigureAwait(false);
            if (retry is { State: "open" } && !await ResolveAsync(retry with { State = "resolved" }).ConfigureAwait(false))
            {
                return null; // a due retry whose timer never ran (saved with its tries, then the worker died): close it, then try
            }

            await _bodies.WaitAsync(_ct).ConfigureAwait(false);
            acquired = true;
            if (Abandoned())
            {
                return null; // queued behind running bodies when the run was abandoned: never started, so nothing is saved for it (24 §8)
            }

            if (HoldBefore(shape.Name))
            {
                return null;
            }

            var retire = false;
            if (_compensatable.Contains(shape.Name) && !_saved.ContainsKey(id))
            {
                // A registered compensatable effect is saved as pending before its body can run (24 §2.5), so a cancellation or an
                // operator compensation finds it even when the worker dies before its result is saved.
                await SaveAsync(id, shape with { State = "pending" }, []).ConfigureAwait(false);
                // This checkpoint can be the first to report a stop. The body has not
                // entered, so retire only the pending row this invocation just wrote.
                if (HoldBefore(shape.Name))
                {
                    await _store.RetirePendingAsync(_run.RunId, _attempt, id, _ct).ConfigureAwait(false);
                    return null;
                }

                retire = true;
            }

            for (var n = prior + 1; ; n++)
            {
                var started = Now;
                StepResult<T> result;
                var outcome = "exception";
                var tries = attempts.ToList();
                var n1 = n;
                SavedStep? transactionalStep = null;
                var context = new StepContext(effectKey, n, _user.Token)
                {
                    Checkpoint = (value, type) =>
                    {
                        byte[] bytes;
                        try
                        {
                            bytes = Codec.Serialize(value, type, WorkflowValues.MaxResultBytes, $"result of step '{shape.Name}'");
                        }
                        catch (WorkflowException ex)
                        {
                            throw new PermanentJobFailureException(ex.Code, ex.Message); // a failed step, as from the ordinary save path
                        }

                        Dictionary<string, string> attributes;
                        long seq;
                        lock (_lock)
                        {
                            attributes = new(_attributes, StringComparer.Ordinal);
                            seq = Interlocked.Increment(ref AttributeSeq.Value);
                        }

                        transactionalStep = shape with { State = "succeeded", Result = bytes, Attempts = n1 };
                        return new StepCheckpoint(_run.RunId, _attempt, id, transactionalStep,
                            [.. tries, new StepAttempt(n1, started, Now, "succeeded", null)], attributes) { AttributeSeq = seq, Stop = _stop };
                    },
                };
                // One short span and one resource window per try; neither stays open across a save or a wait (24 §19.3).
                var span = WorkflowTelemetry.Scope(WorkflowTelemetry.StepSpan);
                span.Activity?.SetTag("runwick.workflow.step", Telemetry.Telemetry.StepName(shape.Name));
                span.Activity?.SetTag("runwick.workflow.attempt", n);
                var meter = RecordUsage ? Worker.ResourceMeter.StartNested() : null;
                Management.AttemptResourceUsage? usage = null;
                if (Abandoned())
                {
                    // No new try once the run is abandoned (24 §8), checked right before the body: a retry after its delay never starts.
                    // An abandonment after this check reaches the body through its cancelled token; a pending row then stays as it is.
                    meter?.Stop();
                    span.Dispose();
                    if (attempts.Count > 0)
                    {
                        await SaveTriesAsync(id, shape.Name, null, attempts).ConfigureAwait(false);
                    }
                    else if (retire)
                    {
                        // Abandoned while its pending row was being saved: the effect never started, so the row this invocation saved goes,
                        // and no compensation can target it (24 §8). A pending row an earlier invocation left stays: its effect may have run.
                        await _store.RetirePendingAsync(_run.RunId, _attempt, id, _ct).ConfigureAwait(false);
                    }

                    return null;
                }

                Activity?.Begin(id, shape.Name);
                try
                {
                    result = await body(context).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("A step body returned no StepResult.");
                    outcome = result.Kind switch { StepResultKind.Succeeded => "succeeded", StepResultKind.Failed => "failed", _ => "retry" };
                }
                catch (OperationCanceledException) when (_ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowOwnershipLost)
                {
                    throw; // a caller-transaction step lost the fence: its transaction rolled back, and the activation ends
                }
                catch (StoreOutcomeUnknownException)
                {
                    // A caller-transaction step whose commit is unresolved: running the body again could write its rows twice
                    // (24 §15.3). The activation ends; the next one replays and finds the checkpoint, or runs the body if none exists.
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
                finally
                {
                    Activity?.End(id);
                    usage = meter?.Stop();
                    span.Activity?.SetTag("runwick.outcome", outcome);
                    span.Dispose();
                }

                // Only a failed try's own code is kept on the attempt: retry reasons and exception text can hold secrets, and the
                // step's error message (behind the audited reveal) keeps the last one (24 §17.4).
                attempts.Add(new StepAttempt(n, started, Now, outcome, outcome == "failed" ? Truncate(result.Code) : null, usage));
                if (result.Kind == StepResultKind.Succeeded)
                {
                    if (context.Saved)
                    {
                        // Use the bytes that actually committed. A second serialization
                        // could fail or observe a different value after the business write.
                        WorkflowTelemetry.StepSaved(shape.Name, _stepKind, attempts, transactionalStep);
                        return new StepOutcome<T>(result.Value, null);
                    }

                    byte[] bytes;
                    try
                    {
                        bytes = Codec.Serialize(result.Value, typeof(T), WorkflowValues.MaxResultBytes, $"result of step '{shape.Name}'");
                    }
                    catch (WorkflowException ex)
                    {
                        return await SaveFailedAsync<T>(id, shape, attempts, ex.Code, ex.Message).ConfigureAwait(false);
                    }

                    await SaveTriesAsync(id, shape.Name, shape with { State = "succeeded", Result = bytes, Attempts = n }, attempts).ConfigureAwait(false);
                    return new StepOutcome<T>(result.Value, null);
                }

                if (result.Kind == StepResultKind.Failed)
                {
                    return await SaveFailedAsync<T>(id, shape, attempts, result.Code!, result.Message!).ConfigureAwait(false);
                }

                if (n - budgetBase >= WorkflowValues.StepAttemptBudget)
                {
                    return await SaveFailedAsync<T>(id, shape, attempts, RunwickErrorCodes.WorkflowStepRetriesExhausted, result.Message ?? "").ConfigureAwait(false);
                }

                if (result.Delay >= WorkflowValues.ParkedRetryDelay)
                {
                    // The due time is saved with the tries, so a worker that dies before the park still waits for it (24 §2.5).
                    var wait = new WaitRecord(RetryWaitId(id, n), "retry", null, WorkflowValues.CeilMs(Now + result.Delay), "open", null)
                    {
                        // Until the step is saved, the retry is its only durable replay witness.
                        DependsOn = shape.DependsOn, Digest = [.. RetryOwner(owner), .. shape.Digest],
                    };
                    await SaveTriesAsync(id, shape.Name, null, attempts, wait).ConfigureAwait(false);
                    Suspend(wait);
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
        await SaveTriesAsync(id, shape.Name, shape with { State = "failed", ErrorCode = code, ErrorMessage = message, Attempts = attempts[^1].Attempt }, attempts)
            .ConfigureAwait(false);
        return new StepOutcome<T>(default, new StepError(code, message));
    }

    /// <summary>A step's tries (and result) under a checkpoint span; the metrics follow once the save committed.</summary>
    async Task SaveTriesAsync(string id, string name, SavedStep? step, List<StepAttempt> attempts, WaitRecord? retry = null)
    {
        using (WorkflowTelemetry.Scope(WorkflowTelemetry.CheckpointSpan))
        {
            await SaveAsync(id, step, attempts, retry).ConfigureAwait(false);
        }

        WorkflowTelemetry.StepSaved(name, _stepKind, attempts, step);
    }

    Task SaveAsync(string id, SavedStep? step, List<StepAttempt> attempts, WaitRecord? retry = null)
    {
        Dictionary<string, string> attributes;
        long seq;
        lock (_lock)
        {
            attributes = new(_attributes, StringComparer.Ordinal);
            seq = Interlocked.Increment(ref AttributeSeq.Value);
        }

        return _store.SaveStepAsync(_run.RunId, _attempt, id, step, attempts, attributes, _ct, retry, seq, _stop);
    }

    bool HoldBefore(string name)
    {
        if (_stepKind != "step" || _stop.Before(name) is not { } target)
        {
            return false;
        }

        lock (_lock)
        {
            _stoppedBefore ??= target;
        }

        Suspend();
        return true;
    }

    bool Abandoned()
    {
        lock (_lock)
        {
            return _abandoned;
        }
    }

    static string RetryWaitId(string stepId, int attempt) => WorkflowValues.Id("retry", stepId, null, attempt);

    /// <summary>A parked retry's digest: the phase and undo target whose replay check it belongs to (24 §2.5), e.g. <c>cleanup</c>.</summary>
    static byte[] RetryOwner(string scope) => WorkflowValues.WaitDigest("retry", ("owner", CanonicalValue.Str(scope)));

    // Called under the save fence, not before entering the store: cancellation
    // can retire the run's waits while a body is still deciding to retry.
    internal static bool RetireHandlerRetry(WaitRecord retry, string? abandonReason) =>
        abandonReason is not null && Owned(retry, RetryOwner("step"));

    /// <summary>A retry saved without an owner digest belongs to every phase.</summary>
    static bool Owned(WaitRecord retry, byte[] owner) =>
        retry.Digest is not { Length: > 0 } digest || (digest.Length is 32 or 64 && digest.AsSpan(0, 32).SequenceEqual(owner));

    static string? Truncate(string? text) => text is { Length: > 256 } ? text[..256] : text;

    // ------------------------------------------------------------------ waits

    public Task<EventOutcome<T>> WaitForEventAsync<T>(string eventName, TimeSpan? timeout = null, string? correlationId = null) =>
        Event<T>("event", eventName, correlationId, timeout);

    public Task<EventOutcome<T>> ReadEventAsync<T>(string eventName, TimeSpan? timeout = null) => Event<T>("read", eventName, null, timeout);

    static void CheckAddress(string eventName, string? correlationId)
    {
        if (!Identifiers.IsName(eventName))
        {
            throw new ArgumentException("Event names follow the name grammar (1–128 of A-Z a-z 0-9 . _ -).", nameof(eventName));
        }

        if (correlationId is not null && !Identifiers.IsKey(correlationId))
        {
            throw new ArgumentException("A correlation ID is 1–512 UTF-8 bytes without control characters.", nameof(correlationId));
        }
    }

    /// <summary>The oldest unconsumed message for an address that was accepted before the cutoff (equality favours the timeout).</summary>
    InboxMessage? NextMessage(string eventName, string? correlationId, DateTimeOffset? due) =>
        _run.Inbox.FirstOrDefault(m => m.ConsumedByWait is null && m.EventName == eventName && m.CorrelationId == correlationId
            && !_consumed.Contains(m.Seq) && (due is null || m.AcceptedAt < due));

    static long Ticks(TimeSpan? value) => value?.Ticks ?? -1;

    DateTimeOffset? EventCutoff(WaitRecord? saved, TimeSpan? timeout)
    {
        if (saved is not null || timeout is null)
        {
            return saved?.DueAt;
        }

        // A zero timeout inspects this snapshot immediately. Rounding up
        // would both admit messages at equality and park an empty read.
        return timeout.Value == TimeSpan.Zero ? Now : WorkflowValues.CeilMs(Now + timeout.Value);
    }

    /// <summary>
    /// A saved wait whose declared intent changed (payload types, requested timeout or duration, child input or target) is a replay
    /// mismatch (24 §2.4, WF27): the run stops before the changed wait can reuse the old outcome. Waits saved without a digest pass.
    /// </summary>
    bool Changed(WaitRecord? existing, byte[] digest, string name, params string[] categories)
    {
        if (existing?.Digest is not { } saved || saved.AsSpan().SequenceEqual(digest))
        {
            return false;
        }

        Attention(RunwickErrorCodes.WorkflowReplayMismatch,
            $"The wait '{name}' does not match the saved wait: its {WorkflowValues.ChangedCategories(saved, digest, categories)} changed.");
        return true;
    }

    async Task<EventOutcome<T>> Event<T>(string kind, string eventName, string? correlationId, TimeSpan? timeout)
    {
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        CheckAddress(eventName, correlationId);
        if (Latched)
        {
            return await Never<EventOutcome<T>>().ConfigureAwait(false);
        }

        string id;
        WaitRecord? existing;
        InboxMessage? message;
        DateTimeOffset? due;
        string[] observed;
        lock (_lock)
        {
            observed = Observed();
            id = WorkflowValues.Id(K(kind), eventName, correlationId, Next(kind, eventName, correlationId));
            Visit(id);
            _waits.TryGetValue(id, out existing);
            due = EventCutoff(existing, timeout);
            message = existing is { State: "resolved" } ? null : existing is null or { State: "open" } ? NextMessage(eventName, correlationId, due) : null;
            if (existing is not { State: "resolved" } && message is not null)
            {
                _consumed.Add(message.Seq);
            }
        }

        var digest = WorkflowValues.WaitDigest(kind, ("payload type", CanonicalValue.OrNull(typeof(T).FullName)), ("timeout", CanonicalValue.Int(Ticks(timeout))));
        if (Changed(existing, digest, eventName, "payload type", "timeout"))
        {
            return await Never<EventOutcome<T>>().ConfigureAwait(false);
        }

        if (existing is { State: "timed_out" })
        {
            await Deliver(id, existing.DependsOn ?? observed).ConfigureAwait(false);
            return new EventOutcome<T>(true, default);
        }

        if (existing is { State: "resolved" })
        {
            // The consumed message is not in the claim (24 §2.2): its payload is read by the wait that consumed it.
            var consumed = _run.Inbox.FirstOrDefault(m => m.ConsumedByWait == id)?.Payload;
            byte[]? payload = null;
            return await After(Handover(async () =>
            {
                bool ok;
                (ok, payload) = await ValueAsync("message", id, consumed, consumed is null, required: true).ConfigureAwait(false);
                return ok;
            }, id, existing.DependsOn ?? observed), () => new EventOutcome<T>(false, Codec.Deserialize<T>(payload!))).ConfigureAwait(false);
        }

        var wait = existing ?? new WaitRecord(id, kind, eventName, due, "open", null, correlationId)
        {
            EventType = typeof(T).FullName, DependsOn = observed, Digest = digest, ReplayScope = ReplayScope,
        };
        if (message is not null)
        {
            // Already answered: complete in this invocation without parking.
            return await After(Handover(() => ResolveAsync(wait with { State = "resolved", MessageId = message.MessageId, Seq = message.Seq }), id, wait.DependsOn),
                () => new EventOutcome<T>(false, Codec.Deserialize<T>(message.Payload))).ConfigureAwait(false);
        }
        else if (due <= Now)
        {
            return await After(Handover(() => ResolveAsync(wait with { State = "timed_out" }), id, wait.DependsOn), () => new EventOutcome<T>(true, default))
                .ConfigureAwait(false);
        }
        else
        {
            Suspend(wait);
        }

        return await Never<EventOutcome<T>>().ConfigureAwait(false);
    }

    public async Task<EventOutcome<EventMatch>> WaitForAnyAsync(string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout = null)
    {
        var (timedOut, matches) = await Group("any", name, members, timeout).ConfigureAwait(false);
        return new EventOutcome<EventMatch>(timedOut, timedOut ? null : matches[0]);
    }

    public async Task<EventOutcome<EventMatches>> WaitForAllAsync(string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout = null)
    {
        var (timedOut, matches) = await Group("all", name, members, timeout).ConfigureAwait(false);
        return new EventOutcome<EventMatches>(timedOut, new EventMatches(matches));
    }

    /// <summary>
    /// One durable group wait (24 §7.2): a group row plus one member row per address. Inbox messages match in acceptance order;
    /// an any-group resolves on its first match and retires the other members, an all-group records each match and resolves
    /// when every member has one. A closed group returns what it recorded; changed membership on replay is a mismatch.
    /// </summary>
    async Task<(bool TimedOut, List<EventMatch> Matches)> Group(string kind, string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(members);
        if (members.Count is < 1 or > WorkflowValues.MaxGroupMembers)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"A group has 1 to {WorkflowValues.MaxGroupMembers} members.");
        }

        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        foreach (var m in members)
        {
            ArgumentNullException.ThrowIfNull(m?.PayloadType, nameof(members));
            CheckAddress(m.EventName, m.CorrelationId);
        }

        if (members.Select(m => (m.EventName, m.CorrelationId)).Distinct().Count() != members.Count)
        {
            throw new ArgumentException("A group cannot name the same event address twice.", nameof(members));
        }

        if (Latched)
        {
            return await Never<(bool, List<EventMatch>)>().ConfigureAwait(false);
        }

        string groupId;
        WaitRecord? group;
        Dictionary<string, WaitRecord> saved;
        string[] ids;
        string[] observed;
        lock (_lock)
        {
            observed = Observed();
            groupId = WorkflowValues.Id(K(kind), name, null, Next(kind, name, null));
            ids = [.. members.Select(m => WorkflowValues.Id(K("member"), groupId + "/" + m.EventName, m.CorrelationId, 0))];
            Visit(groupId);
            _waits.TryGetValue(groupId, out group);
            saved = _waits.Values.Where(w => w.GroupId == groupId).ToDictionary(w => w.WaitId, StringComparer.Ordinal);
        }

        if (group is not null && (saved.Count != ids.Length || ids.Any(i => !saved.ContainsKey(i))))
        {
            Attention(RunwickErrorCodes.WorkflowReplayMismatch, $"The members of group '{name}' differ from the saved group.");
            return await Never<(bool, List<EventMatch>)>().ConfigureAwait(false);
        }

        // Each member's address with its own payload type, in address order: moving a type to another member is a changed intent.
        var digest = WorkflowValues.WaitDigest(kind, ("timeout", CanonicalValue.Int(Ticks(timeout))),
            ("members", CanonicalValue.Array(members.OrderBy(m => m.EventName, StringComparer.Ordinal).ThenBy(m => m.CorrelationId, StringComparer.Ordinal)
                .Select(m => (CanonicalValue)CanonicalValue.Object().Add("event", m.EventName).Add("correlation", m.CorrelationId)
                    .Add("type", m.PayloadType.FullName).Build()))));
        if (Changed(group, digest, name, "timeout", "members"))
        {
            return await Never<(bool, List<EventMatch>)>().ConfigureAwait(false);
        }

        List<EventMatch> Matches(IEnumerable<(int Index, byte[] Payload)> found) =>
            [.. found.Select(f => new EventMatch(members[f.Index], Codec.Deserialize(f.Payload, members[f.Index].PayloadType)))];

        // The payloads the resolved members consumed, in one read (the claim carries no consumed message, 24 §2.2), the resolution and the
        // handover are one tracked unit (24 §2.1).
        (bool TimedOut, List<(int Index, byte[] Payload)> Found) result = default;
        return await After(Handover(async () =>
        {
            var consumed = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var unread = ids.Where(i => saved.TryGetValue(i, out var w) && w.State == "resolved").ToList();
            foreach (var m in _run.Inbox.Where(m => m.ConsumedByWait is { } by && unread.Contains(by)))
            {
                consumed[m.ConsumedByWait!] = m.Payload;
            }

            if (unread.Where(i => !consumed.ContainsKey(i)).ToList() is { Count: > 0 } missing)
            {
                if (await Read("message", missing, missing).ConfigureAwait(false) is not { } got)
                {
                    return false;
                }

                foreach (var i in missing)
                {
                    consumed[i] = got[i];
                }
            }

            if (group is { State: not "open" })
            {
                result = (group.State == "timed_out", [.. ids.Select((id, i) => (i, id)).Where(x => saved[x.id].State == "resolved").Select(x => (x.i, consumed[x.id]))]);
                return true;
            }

            var due = EventCutoff(group, timeout);
            var records = new WaitRecord[ids.Length];
            var payloads = new byte[]?[ids.Length];
            lock (_lock)
            {
                for (var i = 0; i < ids.Length; i++)
                {
                    records[i] = saved.GetValueOrDefault(ids[i])
                        ?? new WaitRecord(ids[i], "member", members[i].EventName, due, "open", null, members[i].CorrelationId, groupId)
                        {
                            EventType = members[i].PayloadType.FullName,
                        };
                    payloads[i] = records[i].State == "resolved" ? consumed[ids[i]] : null;
                }

                // Any: the earliest eligible message of any member; all: the earliest message of each member still open.
                var candidates = Enumerable.Range(0, ids.Length).Where(i => records[i].State == "open")
                    .Select(i => (Index: i, Message: NextMessage(members[i].EventName, members[i].CorrelationId, due)))
                    .Where(c => c.Message is not null).OrderBy(c => c.Message!.Seq).ToList();
                foreach (var (i, message) in kind == "any" ? candidates.Take(1) : candidates)
                {
                    _consumed.Add(message!.Seq);
                    records[i] = records[i] with { State = "resolved", MessageId = message.MessageId, Seq = message.Seq };
                    payloads[i] = message.Payload;
                }
            }

            var complete = kind == "any" ? records.Any(r => r.State == "resolved") : records.All(r => r.State == "resolved");
            var head = group ?? new WaitRecord(groupId, kind, null, due, "open", null) { DependsOn = observed, Digest = digest, ReplayScope = ReplayScope };
            if (complete || due <= Now)
            {
                var closed = complete ? "resolved" : "timed_out";
                WaitRecord[] rows = [head with { State = closed }, .. records.Select(r => r.State == "open" ? r with { State = "retired" } : r)];
                result = (!complete, [.. Enumerable.Range(0, ids.Length).Where(i => payloads[i] is not null).Select(i => (i, payloads[i]!))]);
                return await ResolveAsync(rows).ConfigureAwait(false);
            }

            Suspend([head, .. records]);
            return false;
        }, groupId, group?.DependsOn ?? observed), () => (result.TimedOut, Matches(result.Found!))).ConfigureAwait(false);
    }

    // The requested duration or absolute instant is the sleep's intent, never the recomputed wake time (WF27).
    public Task SleepAsync(string name, TimeSpan delay) => Sleep(name, () => Now + delay, CanonicalValue.Object().Add("delay", delay.Ticks).Build());

    public Task SleepUntilAsync(string name, DateTimeOffset until) => Sleep(name, () => until, CanonicalValue.Object().Add("until", until.UtcTicks).Build());

    async Task Sleep(string name, Func<DateTimeOffset> until, CanonicalValue intent)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (Latched)
        {
            await Never<bool>().ConfigureAwait(false);
        }

        string id;
        WaitRecord? existing;
        string[] observed;
        lock (_lock)
        {
            observed = Observed();
            id = WorkflowValues.Id(K("sleep"), name, null, Next("sleep", name, null));
            Visit(id);
            _waits.TryGetValue(id, out existing);
        }

        var digest = WorkflowValues.WaitDigest("sleep", ("duration", intent));
        if (Changed(existing, digest, name, "duration"))
        {
            await Never<bool>().ConfigureAwait(false);
        }

        if (existing is { State: not "open" })
        {
            await Deliver(id, existing.DependsOn ?? observed).ConfigureAwait(false);
            return;
        }

        // Compare a new request at clock precision. Rounding first can turn a
        // past instant (or a zero delay) into a future timer. A persisted wait
        // already has its durable, millisecond-rounded deadline.
        var due = existing?.DueAt ?? until();
        if (due <= Now)
        {
            if (existing is null)
            {
                return; // already due at the call: nothing is stored, so nothing can depend on it
            }

            await After(Handover(() => ResolveAsync(existing with { State = "resolved" }), id, existing.DependsOn ?? observed), () => true).ConfigureAwait(false);
            return;
        }
        else
        {
            Suspend(existing ?? new WaitRecord(id, "sleep", null, WorkflowValues.CeilMs(due), "open", null)
            {
                DependsOn = observed, Digest = digest, ReplayScope = ReplayScope,
            });
        }

        await Never<bool>().ConfigureAwait(false);
    }

    async Task<bool> ResolveAsync(params WaitRecord[] waits)
    {
        try
        {
            await FlushMarkers().ConfigureAwait(false);
            await _store.ResolveWaitAsync(_run.RunId, _attempt, waits, _ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            Fatal(ex);
            return false;
        }
    }

    // ------------------------------------------------------------------ children, versioning, continuation

    public async Task RunJobAsync(string name, IQueueJob job) => await Child<bool>("job", name, job, attention: true).ConfigureAwait(false);

    public Task<StepOutcome<bool>> TryRunJobAsync(string name, IQueueJob job) => Child<bool>("job", name, job, attention: false);

    public async Task<T> RunWorkflowAsync<T>(string name, IWorkflow<T> workflow) =>
        (await Child<T>("workflow", name, workflow, attention: true).ConfigureAwait(false)).Value!;

    public Task<StepOutcome<T>> TryRunWorkflowAsync<T>(string name, IWorkflow<T> workflow) => Child<T>("workflow", name, workflow, attention: false);

    /// <summary>
    /// A child job or workflow (24 §9): a wait whose park creates the child in the same transaction. The child's finish
    /// answers the wait with its result or error; <paramref name="attention"/> parks a failure in needs_attention.
    /// </summary>
    async Task<StepOutcome<T>> Child<T>(string kind, string name, object child, bool attention)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(child);
        if (Latched)
        {
            return await Never<StepOutcome<T>>().ConfigureAwait(false);
        }

        string id;
        WaitRecord? existing;
        string[] observed;
        lock (_lock)
        {
            observed = Observed();
            id = WorkflowValues.Id(K(kind), name, null, Next(kind, name, null));
            Visit(id);
            _waits.TryGetValue(id, out existing);
        }

        // The child's target and canonical input are its intent (WF27): a changed input never reuses the old child's outcome. The input is
        // serialized under the limit it must meet anyway (a workflow input, or a job payload), so an oversized one fails here, bounded.
        var type = child.GetType();
        var input = Codec.Serialize(child, type, kind == "workflow" ? WorkflowValues.MaxInputBytes : PayloadBounds.MaxPayloadBytes, "child input");
        var digest = WorkflowValues.WaitDigest(kind, ("target", CanonicalValue.OrNull(type.FullName)),
            ("input", CanonicalValue.Str(Convert.ToHexStringLower(WorkflowValues.InputDigest(input)))));
        if (Changed(existing, digest, name, "target", "input"))
        {
            return await Never<StepOutcome<T>>().ConfigureAwait(false);
        }

        if (existing is { State: "resolved", ErrorCode: { } failed } && attention)
        {
            Attention(failed, existing.ErrorMessage ?? ""); // at once, before anything else can park the run (24 §4)
        }
        else if (existing is { State: "resolved" })
        {
            // A child workflow that succeeded has a result; a child job or a failure has none.
            byte[]? result = null;
            return await After(Handover(async () =>
            {
                bool ok;
                (ok, result) = await ValueAsync("wait", id, existing.Result, existing.Deferred, required: kind == "workflow" && existing.ErrorCode is null)
                    .ConfigureAwait(false);
                return ok;
            }, id, existing.DependsOn ?? observed), () => existing.ErrorCode is { } code
                ? new StepOutcome<T>(default, new StepError(code, existing.ErrorMessage ?? ""))
                : new StepOutcome<T>(kind == "job" ? (T)(object)true : result is null ? default : Codec.Deserialize<T>(result), null)).ConfigureAwait(false);
        }
        else if (existing is not null)
        {
            Suspend(existing);
        }
        else
        {
            // A child workflow is validated here (an error at the call); the business ID binds it to this wait.
            object created = kind == "workflow"
                ? (_newRun ?? throw new InvalidOperationException("Child workflows need the activation's run factory."))(child,
                    _run.Generation == 1 ? $"{_run.RunId:D}/{id}" : $"{_run.RunId:D}/{id}/{_run.Generation}", typeof(T)) // a rerun's child binds anew
                // Park happens after parallel branches drain. Never hand the store
                // a reference the caller can still mutate after this call.
                : Codec.Deserialize(input, type) as IQueueJob
                    ?? throw new InvalidOperationException("The child job payload did not deserialize to a job.");
            Suspend(new WaitRecord(id, kind, null, null, "open", null, Child: created) { DependsOn = observed, Digest = digest, ReplayScope = ReplayScope });
        }

        return await Never<StepOutcome<T>>().ConfigureAwait(false);
    }

    /// <summary>
    /// One logical undo of an operator compensation (24 §13.6): skipped when its marker is saved, otherwise the developer's undo runs
    /// (its own steps are checkpointed) and the marker is saved after it returns, so a crash repeats only the unfinished part.
    /// </summary>
    public async Task UndoAsync(SavedStep target, Func<CompensationTarget, Task> undo)
    {
        var id = WorkflowValues.Id("undone", target.StepId, null, target.Generation); // a rerun's new effect is a new target
        if (Latched || _saved.ContainsKey(id))
        {
            return;
        }

        // The undo's steps and waits are scoped to its target, with their own occurrences and dependencies, so a target skipped on
        // replay (already undone) never lends its saved results to the next one (24 §13.5).
        lock (_lock)
        {
            _scope = "/" + id;
            _occurrences.Clear();
            ReserveStep(); // reserve the completion marker before allowing undo effects
            TrackHistory();
            Visit(id); // the target handover is the first dependency of this undo
        }

        byte[]? result = null;
        if (!await Handover(async () =>
        {
            bool ok;
            (ok, result) = await ValueAsync("step", target.StepId, target.Result, target.Deferred, required: target.State == "succeeded").ConfigureAwait(false);
            return ok;
        }, id, null, reset: true).ConfigureAwait(true))
        {
            return;
        }

        await undo(new CompensationTarget(target.Name, target.Key, target.StepId, result,
            WorkflowValues.IdempotencyKey(_run.Application, _run.RunId, "undo/" + target.StepId, target.Generation))
        {
            OriginalIdempotencyKey = WorkflowValues.IdempotencyKey(_run.Application, _run.RunId, target.StepId, target.Generation),
        }).ConfigureAwait(false);

        // An undo that returned with its steps still queued or running, or with a callback still to start one, is not finished: they
        // finish (and are saved) before the marker, so a crash never closes a target whose refund has not run. Admission stays open for
        // the next target. A failure among them sets the latch and keeps the marker unsaved.
        await QuiesceAsync(close: false).ConfigureAwait(false);
        if (Latched)
        {
            return;
        }

        // The marker must not close a target whose saved steps, approval or
        // parked retry the new undo implementation skipped (24 §2.4).
        bool skipped;
        lock (_lock)
        {
            skipped = _unvisited.Count != 0;
        }

        if (skipped)
        {
            Attention(RunwickErrorCodes.WorkflowReplayMismatch, "A saved step or wait of the undo was not called again before the undo returned.");
            return;
        }

        try
        {
            await SaveAsync(id, new SavedStep(id, -1, "undone", target.StepId, null, target.Generation,
                WorkflowValues.StepDigest("undone", target.StepId, null, target.Generation, "void"),
                "succeeded", null, null, null, 0), []).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Fatal(ex);
        }
    }

    // Called under _lock. Markers occupy the same history budget as ordinary steps.
    void ReserveStep()
    {
        if (_run.Steps.Count + _newSteps >= WorkflowValues.MaxStepsPerRun)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"A run may have at most {WorkflowValues.MaxStepsPerRun} steps.");
        }
        _newSteps++;
    }

    public bool Patched(string changeId)
    {
        ArgumentException.ThrowIfNullOrEmpty(changeId);
        lock (_lock)
        {
            var id = WorkflowValues.Id(K("patch"), changeId, null, 0);
            if (_saved.TryGetValue(id, out var marker))
            {
                return marker.Result is not null && Codec.Deserialize<bool>(marker.Result);
            }

            if (_decisions.TryGetValue(id, out var decided))
            {
                return decided;
            }

            // A run that already recorded history beyond this point ran the old code here: false. Otherwise the change applies.
            var past = _saved.Values.Any(s => s.Kind == _stepKind && !_seen.Contains(s.StepId))
                || _run.AttemptCounts.Keys.Any(k => !_seen.Contains(k))
                || _waits.Values.Any(w => w.Kind is not ("retry" or "member") && !_seen.Contains(w.WaitId));
            ReserveStep();
            _decisions[id] = !past;
            _markers.Add(new SavedStep(id, _ordinal, "patch", changeId, null, 0, WorkflowValues.StepDigest(K("patch"), changeId, null, 0, "bool"),
                "succeeded", Codec.Serialize(!past, typeof(bool), 16, "patch decision"), null, null, 0));
            return !past;
        }
    }

    /// <summary>Saves recorded patch decisions in call order before any later effect of this invocation can be saved.</summary>
    Task FlushMarkers()
    {
        lock (_lock)
        {
            if (_markers.Count > 0)
            {
                List<SavedStep> batch = [.. _markers];
                _markers.Clear();
                _markerSave = SaveMarkersAsync(_markerSave, batch);
            }

            return _markerSave;
        }
    }

    async Task SaveMarkersAsync(Task previous, List<SavedStep> batch)
    {
        await previous.ConfigureAwait(false);
        foreach (var marker in batch)
        {
            await SaveAsync(marker.StepId, marker, []).ConfigureAwait(false);
        }
    }

    public async Task ContinueAsNewAsync<T>(IWorkflow<T> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (!Latched)
        {
            if (_run.ChainDepth + 1 >= WorkflowValues.MaxChainLength)
            {
                throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"A continuation chain has at most {WorkflowValues.MaxChainLength} runs.");
            }

            var successor = (_newRun ?? throw new InvalidOperationException("Continuation needs the activation's run factory."))(next, null, null);
            if (successor.Name != _run.Name)
            {
                throw new ArgumentException($"A run of {_run.Name} continues as {_run.Name}, not {successor.Name}.", nameof(next));
            }

            lock (_lock)
            {
                _continue ??= successor;
            }

            _latch.TrySetResult();
        }

        await Never<bool>().ConfigureAwait(false);
    }

    public void SetAttribute(string name, string value)
    {
        WorkflowValues.CheckAttribute(name, value);

        lock (_lock)
        {
            // The limit counts the stored attributes and the new names of this activation. A value equal to the stored one writes
            // nothing, unless this activation changed the name before: then later snapshots carry it, so it replaces an earlier
            // snapshot's write of that name (24 §15.2).
            if (_run.Attributes.TryGetValue(name, out var stored))
            {
                if (stored == value && !_attributes.ContainsKey(name))
                {
                    return;
                }
            }
            else if (!_attributes.ContainsKey(name)
                && _run.Attributes.Count + _attributes.Keys.Count(k => !_run.Attributes.ContainsKey(k)) >= WorkflowValues.MaxAttributes)
            {
                throw new WorkflowException(RunwickErrorCodes.WorkflowLimitExceeded, $"A run may have at most {WorkflowValues.MaxAttributes} attributes.");
            }

            _attributes[name] = value;
        }
    }
}
