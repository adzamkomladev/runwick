using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Testing;

/// <summary>A job the harness runs: an activation (<see cref="WorkflowActivation"/>) or a child job, due at <see cref="NotBefore"/>.</summary>
internal sealed record MemoryJob(Guid JobId, object Payload, DateTimeOffset? NotBefore);

/// <summary>
/// The workflow store of <see cref="WorkflowHarness"/>: the PostgreSQL store's transitions (24 §2.2–§13) on objects under one lock,
/// with the activation queue kept here so the harness can run due activations on its clock. It serves the engine (start, claim,
/// steps, waits, park, finish, continue, signal, cancel, deadlines, children) and the controls pause, resume, cancel, wake, retry
/// and supply-result. Rerun, fork, edit-and-rerun, compensation, the recovery pass and the management lists are not here.
/// </summary>
internal sealed class MemoryWorkflowStore(TimeProvider time, string application) : IWorkflowStore
{
    internal sealed class Run
    {
        public required Guid Id { get; init; }
        public required NewRun Start { get; init; }
        public string State { get; set; } = "ready";
        public long Revision { get; set; } = 1;
        public long Seq { get; set; } = 1;
        public Guid? OwnerAttempt { get; set; }
        public Guid? OwnerJob { get; set; }
        public Guid? AttrAttempt { get; set; } // the attempt and number of the attribute snapshot a step checkpoint last wrote (24 §15.2)
        public long AttrSeq { get; set; }
        public string BusinessId { get; set; } = "";
        public byte[]? Result { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset UpdatedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public DateTimeOffset? DeadlineAt { get; init; }
        public string? AbandonReason { get; set; }
        public string? CleanupState { get; set; }
        public string? CleanupError { get; set; }
        public Guid? ParentRun { get; init; }
        public string? ParentWait { get; init; }
        public Guid? PredecessorRun { get; init; }
        public Guid? SuccessorRun { get; set; }
        public int ChainDepth { get; init; }
        public string? StopBefore { get; set; }

        public bool Paused { get; set; }
        public Dictionary<string, (SavedStep Step, DateTimeOffset CreatedAt, DateTimeOffset CompletedAt)> Steps { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string Step, int Attempt), StepAttempt> Attempts { get; } = [];
        public Dictionary<string, WaitRecord> Waits { get; } = new(StringComparer.Ordinal);
        public List<InboxMessage> Inbox { get; } = [];
        public Dictionary<string, string> Attributes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> AttemptBase { get; } = new(StringComparer.Ordinal);

        /// <summary>Waits resolved outside an activation since the last fresh claim, which reports them (24 §19.4).</summary>
        public List<string> Woke { get; } = [];

        /// <summary>Step and wait records in the order they were first written: <c>s:</c> step ID or <c>w:</c> wait ID.</summary>
        public List<string> Recorded { get; } = [];
    }

    readonly Lock _lock = new();
    readonly Dictionary<Guid, Run> _runs = [];
    readonly Dictionary<(string Name, string BusinessId), (Guid Run, byte[] Digest)> _bindings = [];
    readonly Dictionary<Guid, (string Name, string BusinessId, byte[] Digest)> _startCommands = [];
    readonly List<MemoryJob> _jobs = [];
    readonly Dictionary<Guid, (Guid Run, string Wait)> _children = [];
    readonly HashSet<Guid> _dead = [];
    readonly Dictionary<Guid, (byte[] Fingerprint, StoreReply<WorkflowControlResult> Reply)> _receipts = [];
    bool _busy;

    DateTimeOffset Now => time.GetUtcNow();

    /// <summary>Called after a job is queued, so the harness can run it.</summary>
    public Action? Staged { get; set; }

    static bool Terminal(string state) => state is "completed" or "failed" or "cancelled" or "timed_out" or "continued";

    static WorkflowException Unsupported(string what) =>
        new(RunwickErrorCodes.WorkflowsUnsupported, $"The workflow test helper does not support {what}; run it on a real store.");

    // ------------------------------------------------------------------ the harness side

    /// <summary>The next due job (FIFO among due), marking the store busy until <see cref="Done"/>; null when nothing is due.</summary>
    public MemoryJob? TakeDue()
    {
        lock (_lock)
        {
            var job = _jobs.FirstOrDefault(j => j.NotBefore is null || j.NotBefore <= Now);
            if (job is not null)
            {
                _jobs.Remove(job);
                _busy = true;
            }

            return job;
        }
    }

    public void Done()
    {
        lock (_lock)
        {
            _busy = false;
        }
    }

    /// <summary>No job running and none due.</summary>
    public bool Idle
    {
        get
        {
            lock (_lock)
            {
                return !_busy && !_jobs.Any(j => j.NotBefore is null || j.NotBefore <= Now);
            }
        }
    }

    /// <summary>The earliest due time of a queued job after now; null when none.</summary>
    public DateTimeOffset? NextDue()
    {
        lock (_lock)
        {
            return _jobs.Where(j => j.NotBefore > Now).Select(j => j.NotBefore).Min();
        }
    }

    /// <summary>The earliest deadline after now of a run whose handler is running (not yet abandoned); null when none.</summary>
    public DateTimeOffset? RunningDeadline()
    {
        lock (_lock)
        {
            return _runs.Values.Where(r => r.State == "running" && r.AbandonReason is null && r.DeadlineAt > Now).Select(r => r.DeadlineAt).Min();
        }
    }

    /// <summary>A crashed attempt: every later write of it is refused, as for a worker whose lease was lost.</summary>
    public void Kill(Guid attempt)
    {
        lock (_lock)
        {
            _dead.Add(attempt);
        }
    }

    public IReadOnlyList<MemoryJob> Jobs
    {
        get
        {
            lock (_lock)
            {
                return [.. _jobs];
            }
        }
    }

    /// <summary>A copy of the run's state, open waits and recorded identities (kind, step or event name, ID), for the harness.</summary>
    public (string State, IReadOnlyList<WaitRecord> Open, IReadOnlyList<(string Kind, string? Name, string Id)> Recorded, Guid? Successor)? Inspect(Guid runId)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run))
            {
                return null;
            }

            List<(string Kind, string? Name, string Id)> recorded = [.. run.Recorded.Select(r => r[0] == 's'
                ? (run.Steps.TryGetValue(r[2..], out var s) ? s.Step.Kind : "step", s.Step?.Name, r[2..])
                : (run.Waits[r[2..]].Kind, run.Waits[r[2..]].EventName, r[2..]))];
            return (run.State, [.. run.Waits.Values.Where(w => w.State == "open")], recorded, run.SuccessorRun);
        }
    }

    /// <summary>A child job ended (24 §9): answers the parent's wait once and wakes the parent when it is parked.</summary>
    public void DeliverChild(Guid jobId, string? errorCode, string? errorMessage)
    {
        lock (_lock)
        {
            if (_children.Remove(jobId, out var link))
            {
                AnswerParent(link.Run, link.Wait, null, errorCode, errorMessage);
            }
        }
    }

    // ------------------------------------------------------------------ helpers (callers hold the lock)

    Guid Stage(object payload, DateTimeOffset? notBefore)
    {
        var job = new MemoryJob(Guid.CreateVersion7(), payload, notBefore);
        _jobs.Add(job);
        Staged?.Invoke();
        return job.JobId;
    }

    Run Find(Guid runId) => _runs[runId];

    void Touch(Run run)
    {
        run.Revision++;
        run.UpdatedAt = Now;
    }

    void Ready(Run run, bool bump, bool force = false)
    {
        run.Seq = bump ? run.Seq + 1 : run.Seq;
        run.State = "ready";
        (run.OwnerAttempt, run.OwnerJob) = (null, null);
        Touch(run);
        if (!run.Paused || run.AbandonReason is not null || force)
        {
            Stage(new WorkflowActivation(run.Id, run.Seq), null); // a paused run is held ready without one; resume stages it
        }
    }

    void Insert(NewRun start, Guid? parentRun, string? parentWait, Guid? predecessor, int depth)
    {
        var run = new Run
        {
            Id = start.RunId, Start = start, BusinessId = start.BusinessId, CreatedAt = Now, UpdatedAt = Now,
            DeadlineAt = start.Timeout is { } t ? Now + t : null, ParentRun = parentRun, ParentWait = parentWait, PredecessorRun = predecessor,
            ChainDepth = depth,
        };
        foreach (var (name, value) in start.Attributes ?? new Dictionary<string, string>())
        {
            run.Attributes[name] = value;
        }

        _runs[run.Id] = run;
        Stage(new WorkflowActivation(run.Id, 1), null);
        if (run.DeadlineAt is { } deadline)
        {
            Stage(new WorkflowActivation(run.Id, 0, null, Deadline: true), deadline);
        }
    }

    Run Fence(Guid runId, Guid attempt)
    {
        var run = Owned(runId, attempt);
        Touch(run);
        return run;
    }

    /// <summary>The ownership predicate of reads and writes: the attempt owns the running run and has not crashed.</summary>
    Run Owned(Guid runId, Guid attempt) =>
        _runs.TryGetValue(runId, out var run) && run.OwnerAttempt == attempt && run.State == "running" && !_dead.Contains(attempt) ? run
            : throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attempt} no longer owns workflow run {runId}.");

    static void SaveAttributes(Run run, IReadOnlyDictionary<string, string> attributes)
    {
        foreach (var (name, value) in attributes)
        {
            run.Attributes[name] = value;
        }
    }

    void ResolveWait(Run run, WaitRecord wait)
    {
        if (run.Waits.TryGetValue(wait.WaitId, out var existing))
        {
            if (existing.State == "open")
            {
                run.Waits[wait.WaitId] = existing with { State = wait.State, MessageId = wait.MessageId, ResolvedAt = Now };
            }
        }
        else
        {
            run.Waits[wait.WaitId] = wait with { Seq = null, Child = null, CreatedAt = Now, ResolvedAt = Now };
            run.Recorded.Add("w:" + wait.WaitId);
        }

        var i = run.Inbox.FindIndex(m => m.Seq == wait.Seq && m.ConsumedByWait is null);
        if (i >= 0)
        {
            run.Inbox[i] = run.Inbox[i] with { ConsumedByWait = wait.WaitId };
        }
    }

    // Bounded metadata as the stores load it (24 §2.2): no result but a patch marker's, no consumed message; replay reads the rest.
    RunSnapshot Load(Run run) => new(run.Id, run.Start.Name, run.Start.Version, run.Start.Input,
        [.. run.Steps.Values.Select(s => s.Step.Kind == "patch" ? s.Step : s.Step with { Result = null, Deferred = s.Step.Result is not null })],
        run.Attempts.Keys.GroupBy(k => k.Step).ToDictionary(g => g.Key, g => g.Max(k => k.Attempt), StringComparer.Ordinal),
        [.. run.Waits.Values.Select(w => w with { Result = null, Deferred = w.Result is not null })], [.. run.Inbox.Where(m => m.ConsumedByWait is null)])
    {
        StopBefore = run.StopBefore, AbandonReason = run.AbandonReason,
        DeadlineAt = run.DeadlineAt,
        ChainDepth = run.ChainDepth,
        Application = application,
        AttemptBase = new Dictionary<string, int>(run.AttemptBase, StringComparer.Ordinal),
        Attributes = new Dictionary<string, string>(run.Attributes, StringComparer.Ordinal),
        CreatedAt = run.CreatedAt,
        Queue = run.Start.Queue,
        TraceParent = run.Start.TraceParent,
        LoadedAt = Now,
    };

    bool Due(Run run) => run.DeadlineAt <= Now;

    void Abandon(Run run, string reason)
    {
        run.AbandonReason = reason;
        Touch(run);
        foreach (var w in run.Waits.Values.Where(w => w.State == "open").ToList())
        {
            run.Waits[w.WaitId] = w with { State = "retired", ResolvedAt = Now }; // as the stores: the cleanup waits afresh (24 §8)
        }

        if (run.State is "waiting" or "needs_attention" || (run.State == "ready" && run.Paused))
        {
            Ready(run, bump: run.State != "waiting", force: true);
        }
    }

    bool LatchIfDue(Run run)
    {
        if (run.AbandonReason is not null || !Due(run))
        {
            return false;
        }

        Abandon(run, "timed_out");
        return true;
    }

    void AnswerParent(Guid parentId, string waitId, byte[]? result, string? code, string? message)
    {
        if (!_runs.TryGetValue(parentId, out var parent) || !parent.Waits.TryGetValue(waitId, out var wait) || wait.State != "open")
        {
            return;
        }

        parent.Waits[waitId] = wait with { State = "resolved", Result = result, ErrorCode = code, ErrorMessage = message, ResolvedAt = Now };
        parent.Woke.Add(waitId);
        if (parent.State == "waiting")
        {
            Ready(parent, bump: false);
        }
    }

    // ------------------------------------------------------------------ IWorkflowStore: the engine

    public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct)
    {
        lock (_lock)
        {
            if (run.CommandId is { } command && _startCommands.TryGetValue(command, out var receipt))
            {
                StartCommand.Check(run, receipt.Name, receipt.BusinessId, receipt.Digest);
            }

            if (_bindings.TryGetValue((run.Name, run.BusinessId), out var bound))
            {
                if (!bound.Digest.AsSpan().SequenceEqual(run.InputDigest))
                {
                    throw new WorkflowException(RunwickErrorCodes.WorkflowStartConflict,
                        $"Business ID '{run.BusinessId}' of workflow {run.Name} is bound to run {bound.Run} with a different input.");
                }

                Receipt(run);
                return Task.FromResult(new WorkflowStart(new WorkflowRunId(bound.Run), false));
            }

            Receipt(run);

            _bindings[(run.Name, run.BusinessId)] = (run.RunId, run.InputDigest);
            Insert(run, null, null, null, 0);
            return Task.FromResult(new WorkflowStart(new WorkflowRunId(run.RunId), true));
        }
    }

    void Receipt(NewRun run)
    {
        if (run.CommandId is { } command)
        {
            _startCommands.TryAdd(command, (run.Name, run.BusinessId, run.InputDigest));
        }
    }

    public Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
        Func<string, int, bool> supported, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run) || run.Seq != activationSeq)
            {
                return Task.FromResult<RunSnapshot?>(null);
            }

            var retake = run.State == "running" && run.OwnerJob == jobId;
            if (!retake && waitId is null && run.State != "ready")
            {
                return Task.FromResult<RunSnapshot?>(null);
            }

            WaitRecord? timer = null;
            if (!retake && waitId is not null && (run.State != "waiting" || !run.Waits.TryGetValue(waitId, out timer) || timer.State != "open"))
            {
                return Task.FromResult<RunSnapshot?>(null);
            }

            if (!supported(run.Start.Name, run.Start.Version))
            {
                throw new WorkflowException(RunwickErrorCodes.WorkflowVersionUnsupported,
                    $"This host has no handler for workflow {run.Start.Name} version {run.Start.Version}.");
            }

            var eligible = run.UpdatedAt;
            if (timer is not null && waitId is not null)
            {
                run.Waits[waitId] = timer with { State = timer.Kind is "sleep" or "retry" ? "resolved" : "timed_out", ResolvedAt = Now };
                eligible = timer.DueAt ?? Now;
                foreach (var member in run.Waits.Values.Where(w => w.GroupId == waitId && w.State == "open").ToList())
                {
                    run.Waits[member.WaitId] = member with { State = "retired", ResolvedAt = Now };
                }
            }

            if (run.Paused && run.AbandonReason is null && !retake)
            {
                if (waitId is not null)
                {
                    run.Woke.Add(waitId); // a timer that fired while paused woke the run: the claim after resume reports it (24 §19.4)
                }

                run.State = "ready";
                (run.OwnerAttempt, run.OwnerJob) = (null, null);
                Touch(run);
                return Task.FromResult<RunSnapshot?>(null);
            }

            (run.State, run.OwnerAttempt, run.OwnerJob) = ("running", attemptId, jobId);
            Touch(run);
            var snapshot = Load(run);
            if (retake)
            {
                return Task.FromResult<RunSnapshot?>(snapshot);
            }

            string[] woke = [.. run.Woke.Concat(waitId is null ? [] : [waitId]).Distinct(StringComparer.Ordinal)];
            run.Woke.Clear();
            return Task.FromResult<RunSnapshot?>(snapshot with
            {
                Activation = new ActivationTiming(activationSeq, eligible, Now, waitId is not null ? "timer" : activationSeq == 1 ? "start" : "wake") { Woke = woke },
            });
        }
    }

    public Task<IReadOnlyDictionary<string, byte[]>> ReadValuesAsync(Guid runId, Guid attemptId, string source, IReadOnlyCollection<string> ids,
        CancellationToken ct)
    {
        lock (_lock)
        {
            var run = Owned(runId, attemptId); // the write fence's predicate, a dead attempt included (24 §2.3)
            var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                var value = source switch
                {
                    "step" => run.Steps.TryGetValue(id, out var s) ? s.Step.Result : null,
                    "wait" => run.Waits.TryGetValue(id, out var w) ? w.Result : null,
                    "message" => run.Inbox.FirstOrDefault(m => m.ConsumedByWait == id)?.Payload,
                    _ => throw new ArgumentOutOfRangeException(nameof(source)),
                };
                if (value is not null)
                {
                    found[id] = value;
                }
            }

            return Task.FromResult<IReadOnlyDictionary<string, byte[]>>(found);
        }
    }

    public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult(Load(Fence(runId, attemptId)));
        }
    }

    public Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
        IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null, long attributeSeq = 0, StepStop? stop = null)
    {
        lock (_lock)
        {
            var run = Fence(runId, attemptId);
            stop?.Observe(run.Revision, run.StopBefore);
            if (retry is not null && !run.Waits.ContainsKey(retry.WaitId))
            {
                run.Waits[retry.WaitId] = WorkflowContext.RetireHandlerRetry(retry, run.AbandonReason)
                    ? retry with { CreatedAt = Now, State = "retired", ResolvedAt = Now }
                    : retry with { CreatedAt = Now };
            }

            if (step is not null && (!run.Steps.TryGetValue(stepId, out var had) || had.Step.State == "pending"))
            {
                run.Steps[stepId] = (step with { Generation = 1 }, attempts.Count > 0 ? attempts[0].StartedAt : Now, Now);
                if (!run.Recorded.Contains("s:" + stepId))
                {
                    run.Recorded.Add("s:" + stepId);
                }
            }

            foreach (var a in attempts)
            {
                run.Attempts.TryAdd((stepId, a.Attempt), a);
            }

            if (run.AttrAttempt != attemptId || run.AttrSeq <= attributeSeq)
            {
                (run.AttrAttempt, run.AttrSeq) = (attemptId, attributeSeq);
                SaveAttributes(run, attributes);
            }

            return Task.CompletedTask;
        }
    }

    public Task RetirePendingAsync(Guid runId, Guid attemptId, string stepId, CancellationToken ct)
    {
        lock (_lock)
        {
            var run = Fence(runId, attemptId);
            if (run.Steps.TryGetValue(stepId, out var s) && s.Step.State == "pending")
            {
                run.Steps.Remove(stepId);
                run.Recorded.Remove("s:" + stepId);
            }

            return Task.CompletedTask;
        }
    }

    public Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct)
    {
        lock (_lock)
        {
            var run = Fence(runId, attemptId);
            foreach (var wait in waits)
            {
                ResolveWait(run, wait);
            }

            return Task.CompletedTask;
        }
    }

    public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false, string? stopBefore = null)
    {
        lock (_lock)
        {
            var run = Fence(runId, attemptId);
            if (stopBefore is not null && run.StopBefore != stopBefore)
            {
                return Task.FromResult(false);
            }

            if (!cleanup && (run.AbandonReason is not null || LatchIfDue(run)))
            {
                return Task.FromResult(false); // abandoned (or due) while running: the activation reloads and runs the cleanup (24 §8)
            }

            SaveAttributes(run, attributes);

            // Answered while running (24 §2.2): a closed wait, or a message for an open address. The activation calls the handler again.
            var open = waits.Where(w => w.State == "open").ToList();
            if (open.Any(w => run.Waits.TryGetValue(w.WaitId, out var stored) && stored.State != "open"))
            {
                return Task.FromResult(false);
            }

            var consuming = waits.Where(w => w.Seq is not null).Select(w => w.Seq!.Value).ToHashSet();
            if (open.Where(w => w.Kind is "event" or "read" or "member").Any(w => run.Inbox.Any(m => m.EventName == w.EventName
                && m.CorrelationId == w.CorrelationId && m.ConsumedByWait is null && !consuming.Contains(m.Seq) && (w.DueAt is null || m.AcceptedAt < w.DueAt))))
            {
                return Task.FromResult(false);
            }

            foreach (var wait in waits)
            {
                if (wait.State != "open")
                {
                    ResolveWait(run, wait); // an all-group member matched before the park
                    continue;
                }

                if (run.Waits.ContainsKey(wait.WaitId))
                {
                    continue;
                }

                Guid? child = wait.Child switch
                {
                    NewRun childRun => StartChild(childRun, runId, wait.WaitId),
                    IQueueJob job => Stage(job, null),
                    _ => null,
                };
                if (wait.Child is IQueueJob)
                {
                    _children[child!.Value] = (runId, wait.WaitId);
                }

                run.Waits[wait.WaitId] = wait with { Seq = null, Child = null, ChildId = child, CreatedAt = Now };
                run.Recorded.Add("w:" + wait.WaitId);
            }

            run.State = stopBefore is null ? "waiting" : "ready";
            run.Paused |= stopBefore is not null;
            run.Seq++;
            (run.OwnerAttempt, run.OwnerJob) = (null, null);
            foreach (var wait in open.Where(w => w.DueAt is not null && w.Kind != "member"))
            {
                Stage(new WorkflowActivation(runId, run.Seq, wait.WaitId), wait.DueAt);
            }

            return Task.FromResult(true);
        }
    }

    Guid StartChild(NewRun child, Guid parent, string wait)
    {
        _bindings[(child.Name, child.BusinessId)] = (child.RunId, child.InputDigest);
        Insert(child, parent, wait, null, 0);
        return child.RunId;
    }

    public Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
        IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct,
        string? cleanupState = null, string? cleanupError = null)
    {
        lock (_lock)
        {
            var run = Fence(runId, attemptId);
            if (LatchIfDue(run) || (run.AbandonReason is not null && state != run.AbandonReason))
            {
                return Task.FromResult(false); // a due deadline or a latched reason wins over a late result (24 §8)
            }

            (run.State, run.Result, run.ErrorCode, run.ErrorMessage, run.OwnerAttempt, run.OwnerJob) = (state, result, errorCode, errorMessage, null, null);
            run.CompletedAt = state != "needs_attention" ? Now : null;
            (run.CleanupState, run.CleanupError) = (cleanupState, cleanupError);
            SaveAttributes(run, attributes);
            if (Terminal(state) && run.ParentRun is { } parent)
            {
                AnswerParent(parent, run.ParentWait!, state == "completed" ? result : null, state == "completed" ? null : errorCode,
                    state == "completed" ? null : $"Child run {runId} ended {state}: {errorMessage}");
            }

            return Task.FromResult(true);
        }
    }

    public Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct)
    {
        lock (_lock)
        {
            var run = Fence(runId, attemptId);
            if (run.AbandonReason is not null || LatchIfDue(run))
            {
                return Task.FromResult(false);
            }

            var successor = next with { BusinessId = run.BusinessId, Attributes = null };
            Insert(successor, run.ParentRun, run.ParentWait, runId, run.ChainDepth + 1);
            _bindings[(run.Start.Name, run.BusinessId)] = (successor.RunId, _bindings[(run.Start.Name, run.BusinessId)].Digest);
            var moved = Find(successor.RunId);
            for (var i = 0; i < run.Inbox.Count; i++)
            {
                if (run.Inbox[i].ConsumedByWait is null)
                {
                    moved.Inbox.Add(run.Inbox[i] with { Seq = moved.Inbox.Count + 1 });
                    run.Inbox[i] = run.Inbox[i] with { ConsumedByWait = "continued" };
                }
            }

            SaveAttributes(run, attributes);
            SaveAttributes(moved, run.Attributes);
            (run.State, run.SuccessorRun, run.OwnerAttempt, run.OwnerJob, run.CompletedAt) = ("continued", successor.RunId, null, null, Now);
            return Task.FromResult(true);
        }
    }

    public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload, CancellationToken ct,
        string? waitId = null, long? expectedRevision = null, Func<string, bool>? accepts = null)
    {
        lock (_lock)
        {
            var now = Now; // one clock reading for the binding check, the stored message and the delivery
            if (!_runs.TryGetValue(runId, out var run))
            {
                return Task.FromResult<SignalDisposition?>(null);
            }

            // A message ID is a duplicate across the whole continuation chain (24 §9), consumed messages included; checked before closed.
            if (_runs.Values.Any(r => r.Start.Name == run.Start.Name && r.BusinessId == run.BusinessId && r.Inbox.Any(m => m.MessageId == messageId)))
            {
                return Task.FromResult<SignalDisposition?>(SignalDisposition.Duplicate);
            }

            if (Terminal(run.State))
            {
                return Task.FromResult<SignalDisposition?>(SignalDisposition.RunClosed);
            }

            // A closed group member or correlated wait retires its address unless a new wait reopened it (24 §7.3).
            var address = run.Waits.Values.Where(w => w.Kind is "event" or "read" or "member" && w.EventName == eventName && w.CorrelationId == correlationId).ToList();
            var wait = address.Where(w => w.State == "open" && (w.DueAt is null || w.DueAt > now) && (waitId is null || w.WaitId == waitId))
                .OrderBy(w => w.CreatedAt).ThenBy(w => w.WaitId, StringComparer.Ordinal).FirstOrDefault();
            IWorkflowStore.CheckSignalBinding(waitId, expectedRevision, run.State, run.Revision, wait?.WaitId);
            if (!address.Any(w => w.State == "open") && address.Any(w => w.Kind == "member" || w.CorrelationId is not null))
            {
                return Task.FromResult<SignalDisposition?>(SignalDisposition.Retired);
            }

            if (accepts is not null && wait?.EventType is { } type && !accepts(type))
            {
                throw new WorkflowException(IWorkflowStore.SignalTypeMismatch, $"The payload does not bind to the declared type of event '{eventName}'.");
            }

            if ((run.State != "waiting" || wait is null) && run.Inbox.Count(m => m.ConsumedByWait is null) >= WorkflowValues.MaxPendingSignals)
            {
                return Task.FromResult<SignalDisposition?>(SignalDisposition.InboxFull);
            }

            var seq = run.Inbox.Count == 0 ? 1 : run.Inbox.Max(m => m.Seq) + 1;
            run.Inbox.Add(new InboxMessage(seq, eventName, messageId, payload, null, correlationId, now));
            if (run.State != "waiting" || wait is null)
            {
                return Task.FromResult<SignalDisposition?>(SignalDisposition.Accepted);
            }

            ResolveWait(run, new WaitRecord(wait.WaitId, wait.Kind, eventName, null, "resolved", messageId, correlationId, wait.GroupId, Seq: seq));
            if (wait.GroupId is { } group)
            {
                // Any resolves on its first member and retires the rest; all resolves only when no member is open.
                var head = run.Waits[group];
                var members = run.Waits.Values.Where(w => w.GroupId == group).ToList();
                if (head.State != "open" || (head.Kind == "all" && members.Any(m => m.State == "open")))
                {
                    return Task.FromResult<SignalDisposition?>(SignalDisposition.Accepted);
                }

                run.Waits[group] = head with { State = "resolved", ResolvedAt = Now };
                foreach (var m in members.Where(m => m.State == "open"))
                {
                    run.Waits[m.WaitId] = m with { State = "retired", ResolvedAt = Now };
                }
            }

            run.Woke.Add(wait.GroupId ?? wait.WaitId);
            Ready(run, bump: false);
            return Task.FromResult<SignalDisposition?>(SignalDisposition.Accepted);
        }
    }

    public Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run))
            {
                return Task.FromResult<bool?>(null);
            }

            if (Terminal(run.State))
            {
                return Task.FromResult<bool?>(false);
            }

            if (run.AbandonReason is null)
            {
                if (whenDue && !Due(run))
                {
                    throw new WorkflowException(RunwickErrorCodes.WorkflowTimedOut, $"The deadline of workflow run {runId} is not due yet.");
                }

                Abandon(run, reason);
            }

            return Task.FromResult<bool?>(true);
        }
    }

    public Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var run) || run.State != "running")
            {
                return Task.FromResult<string?>(null);
            }

            if (run.AbandonReason is null && Due(run))
            {
                Abandon(run, "timed_out");
            }

            return Task.FromResult(run.AbandonReason);
        }
    }

    // shortcut: no recovery pass; the harness never loses an activation or a child job. Use a real store to test recovery.
    public Task<int> RepairAsync(int page, CancellationToken ct) => Task.FromResult(0);

    public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult(_runs.TryGetValue(runId, out var r)
                ? new RunRow(r.Id, r.Start.Name, r.Start.Version, r.BusinessId, r.State, r.Result, r.ErrorCode, r.ErrorMessage, r.CreatedAt, r.UpdatedAt,
                    r.CompletedAt, r.CleanupState, r.SuccessorRun) { Revision = r.Revision, Generation = 1, Paused = r.Paused }
                : null);
        }
    }

    // ------------------------------------------------------------------ controls (24 §13): pause, resume, cancel, wake, retry, supply

    public Task<StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct)
    {
        lock (_lock)
        {
            var fingerprint = action.Fingerprint(Guid.Empty, application, command);
            if (_receipts.TryGetValue(command.CommandId, out var receipt))
            {
                return Task.FromResult(receipt.Fingerprint.AsSpan().SequenceEqual(fingerprint)
                    ? StoreReply<WorkflowControlResult>.Applied(receipt.Reply.Value!, receipt.Reply.DecidedAt, replayed: true)
                    : StoreReply<WorkflowControlResult>.NoEffect(StoreStatus.CommandConflict, new StoreError(RunwickErrorCodes.CommandConflict), Now));
            }

            var reply = Decide(command, action);
            if (reply.Value is not null)
            {
                _receipts[command.CommandId] = (fingerprint, reply);
            }

            return Task.FromResult(reply);
        }
    }

    StoreReply<WorkflowControlResult> Decide(WorkflowCommand c, WorkflowAction a)
    {
        StoreReply<WorkflowControlResult> No(StoreStatus status, string code, string? detail = null) =>
            StoreReply<WorkflowControlResult>.NoEffect(status, new StoreError(code, Detail: detail), Now);

        if (!_runs.TryGetValue(c.RunId, out var run))
        {
            return No(StoreStatus.NotFound, RunwickErrorCodes.WorkflowNotFound);
        }

        if (run.Revision != c.ExpectedRevision || (c.ExpectedGeneration is { } g && g != 1))
        {
            return StoreReply<WorkflowControlResult>.NoEffect(StoreStatus.VersionConflict,
                new StoreError("revision_conflict", ActualRevision: run.Revision), Now);
        }

        string effect;
        var closed = Terminal(run.State);
        var canResume = WorkflowAction.CanResume(run.Paused, run.StopBefore, closed);
        switch (a.Kind)
        {
            case WorkflowAction.Pause:
                if (closed || canResume)
                {
                    return No(StoreStatus.InvalidState, canResume ? "workflow_paused" : "workflow_run_closed");
                }

                if (a.StepId is { } stopName)
                {
                    run.StopBefore = stopName;
                    effect = "stop_requested";
                    break;
                }

                run.Paused = true;
                effect = run.State == "running" ? "pause_requested" : "paused";
                break;

            case WorkflowAction.Resume:
                if (!canResume)
                {
                    return No(StoreStatus.InvalidState, "workflow_not_paused");
                }

                var release = run.Paused;
                run.StopBefore = null;
                run.Paused = false;
                if (release && run.State == "ready")
                {
                    Ready(run, bump: true, force: true); // the held wake, once
                }

                effect = "resumed";
                break;

            case WorkflowAction.Cancel:
                if (Terminal(run.State) || run.AbandonReason is not null)
                {
                    return No(StoreStatus.InvalidState, Terminal(run.State) ? "workflow_run_closed" : "workflow_abandoned");
                }

                effect = run.State == "running" ? "cancel_requested" : "cancelled";
                Abandon(run, "cancelled");
                break;

            case WorkflowAction.Wake:
                if (a.WaitId is null || !run.Waits.TryGetValue(a.WaitId, out var sleep) || sleep is not { Kind: "sleep", State: "open" }
                    || run.State != "waiting" || run.AbandonReason is not null)
                {
                    return No(StoreStatus.InvalidState, "workflow_wait_not_open", a.WaitId);
                }

                run.Waits[a.WaitId] = sleep with { State = "resolved", ResolvedAt = Now };
                run.Woke.Add(a.WaitId);
                Ready(run, bump: true);
                effect = run.Paused ? "woken_paused" : "woken";
                break;

            case WorkflowAction.RetryStep or WorkflowAction.SupplyResult:
            {
                if (run.State != "needs_attention" || run.AbandonReason is not null)
                {
                    return No(StoreStatus.InvalidState, "workflow_not_needs_attention");
                }

                if (a.StepId is null || !run.Steps.TryGetValue(a.StepId, out var found) || found.Step.Kind != "step")
                {
                    return No(StoreStatus.NotFound, "workflow_step_not_found");
                }

                var step = found.Step;
                if (step.State != "failed")
                {
                    return No(StoreStatus.InvalidState, "workflow_step_not_failed");
                }

                var supply = a.Kind == WorkflowAction.SupplyResult;
                if (supply && !a.CanSupply(step.ResultType, step.Digest))
                {
                    return No(StoreStatus.InvalidRequest, "workflow_result_type_mismatch", $"Step '{step.Name}' was not declared with {a.ResultType}.");
                }

                // The failed row is replaced; its attempts stay and the budget counts from them (24 §13.3).
                run.Steps.Remove(a.StepId);
                run.AttemptBase[a.StepId] = Math.Max(run.AttemptBase.GetValueOrDefault(a.StepId), step.Attempts);
                if (supply)
                {
                    run.Steps[a.StepId] = (step with { State = "succeeded", Result = a.Value, ErrorCode = null, ErrorMessage = null }, found.CreatedAt, Now);
                }

                (run.ErrorCode, run.ErrorMessage) = (null, null);
                Ready(run, bump: true);
                effect = supply ? "result_supplied" : "retrying";
                break;
            }

            default:
                return No(StoreStatus.InvalidRequest, RunwickErrorCodes.WorkflowsUnsupported,
                    "The workflow test helper supports pause, resume, cancel, wake, retry and supply-result.");
        }

        Touch(run);
        return StoreReply<WorkflowControlResult>.Applied(new WorkflowControlResult(run.Id, run.Revision, 1, run.State, effect), Now);
    }

    public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out var r))
            {
                return Task.FromResult<WorkflowRunRead?>(null);
            }

            var head = new WorkflowRunHead(r.Id, r.Start.Name, r.Start.Version, r.Start.Queue, r.BusinessId, r.State, r.Revision, 1, r.Paused, r.ErrorCode,
                r.AbandonReason, r.CleanupState, null, r.CreatedAt, r.UpdatedAt, r.CompletedAt, r.DeadlineAt, null, r.ParentRun, r.PredecessorRun,
                r.SuccessorRun, null, null, null, r.ChainDepth);
            return Task.FromResult<WorkflowRunRead?>(new WorkflowRunRead(head, r.Start.Input, r.Result, r.ErrorMessage, r.CleanupError, null,
                new Dictionary<string, string>(r.Attributes, StringComparer.Ordinal),
                [.. r.Steps.Values.OrderBy(s => s.Step.Ordinal).Select(s => new WorkflowStepRow(s.Step.StepId, s.Step.Ordinal, s.Step.Kind, s.Step.Name,
                    s.Step.Key, s.Step.Occurrence, s.Step.State, s.Step.Result, s.Step.ErrorCode, s.Step.ErrorMessage, s.Step.Attempts, 1, s.CreatedAt,
                    s.CompletedAt, s.Step.ResultType) { DependsOn = s.Step.DependsOn, FailedDigest = s.Step.State == "failed" ? s.Step.Digest : null })],
                [.. r.Attempts.Select(x => new WorkflowAttemptRow(x.Key.Step, x.Value.Attempt, x.Value.StartedAt, x.Value.EndedAt, x.Value.Outcome,
                    x.Value.ErrorCode))],
                [.. r.Waits.Values.Select(w => new WorkflowWaitRow(w.WaitId, w.Kind, w.EventName, w.DueAt, w.State, w.ChildId, w.Result, w.ErrorCode,
                    w.ErrorMessage, w.CreatedAt ?? r.CreatedAt, w.ResolvedAt, w.GroupId) { EventType = w.EventType, DependsOn = w.DependsOn, CorrelationId = w.CorrelationId })],
                [.. r.Inbox.Select(m => new WorkflowInboxRow(m.Seq, m.EventName, m.MessageId, m.Payload, m.AcceptedAt, m.ConsumedByWait))],
                [], [], Now) { StopBefore = r.StopBefore });
        }
    }

    // ------------------------------------------------------------------ not in the test helper

    public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork, CancellationToken ct) => throw Unsupported("rerun");

    public Task EndCompensationAsync(Guid runId, Guid attemptId, string? error, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => throw Unsupported("compensation");

    public Task<WorkflowSample> SampleAsync(TimeSpan overdueAfter, CancellationToken ct) => throw Unsupported("workflow gauges");

    public Task<IReadOnlyList<Guid>> FindByAttributesAsync(IReadOnlyDictionary<string, string> attributes, IReadOnlyList<string>? queues, int limit,
        CancellationToken ct) =>
        throw Unsupported("the attribute filter");

    public Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit,
        CancellationToken ct) => throw Unsupported("management lists");

    public Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct) => throw Unsupported("management counts");

    public Task<IReadOnlyList<(int Bucket, string State, long Runs)>> CountBucketsAsync(WorkflowRunFilter filter, TimeSpan bucket, CancellationToken ct) =>
        throw Unsupported("management counts");

    public Task<Guid?> FindByBusinessIdAsync(string name, string businessId, CancellationToken ct) => throw Unsupported("management lookups");

    public Task<string> AuditDisclosureAsync(Guid commandId, Guid runId, string operation, string target, ControlActor actor, CancellationToken ct) =>
        throw Unsupported("reveals");
}
