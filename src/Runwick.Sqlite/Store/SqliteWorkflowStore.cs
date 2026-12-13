using Microsoft.Data.Sqlite;
using Runwick.Internal;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Sqlite.Store;

/// <summary>
/// Workflow storage on SQLite (24 §15), the PostgreSQL steps of <c>PgWorkflowStore</c> on the single writer. Each transition that
/// ends or creates an activation is one <c>BEGIN IMMEDIATE</c> transaction on the writer connection that uses the store's staged
/// paths: <see cref="ISqliteJobDispatcher"/> for the next activation and <see cref="ISqliteJobCompletion"/> for the current one.
/// The write lock serializes park and signal (the run lock of PostgreSQL). Store time is the decision time read after the lock.
/// </summary>
internal sealed partial class SqliteWorkflowStore(SqExecutor executor, SqRunner runner, ISqliteJobDispatcher dispatcher,
    Hosting.RunwickRuntime runtime, SqliteOptions options, TimeProvider time) : IWorkflowStore
{
    string App => runtime.Registry.Application;

    SqOp Op(SqLane lane, string operation = SqRunner.WorkflowWrite) => new(App, Guid.Empty, operation, DateTimeOffset.MaxValue, null, lane);

    SqTx NewTx(SqliteConnection conn, SqliteTransaction? transaction, SqOp op, CancellationToken ct)
    {
        var clock = time.GetUtcNow();
        return new SqTx(conn, transaction, op, runner.Faults, ct) { Clock = clock, Now = SqTime.Floor(clock) };
    }

    /// <summary>One producer- or background-lane write on the writer connection; any exception rolls it back and propagates.</summary>
    Task<T> InTransaction<T>(Func<SqTx, T> body, CancellationToken ct, SqLane lane = SqLane.Background) =>
        lane == SqLane.Settlement ? throw new ArgumentOutOfRangeException(nameof(lane), "A settlement write names its attempt.")
            : InTransaction(Op(lane), tx => (body(tx), true), ct);

    /// <summary>
    /// One settlement-lane write, which may share a commit with others (<see cref="RunGroup"/>). <paramref name="identity"/> is the
    /// fenced attempt (the run for an owner's deadline latch): an unknown commit outcome is reported under it (20 §5.1).
    /// </summary>
    Task<T> Settle<T>(Guid identity, Func<SqTx, T> body, CancellationToken ct) =>
        InTransaction(Op(SqLane.Settlement) with { CommandId = identity }, tx => (body(tx), true), ct);

    /// <summary>
    /// As above with the operation given; the body says whether to commit (false rolls back and still returns). Like every store
    /// command (20 §4–5): the lane's admission permit, the store and application gates inside the write lock, and the runner's busy
    /// rules. A busy BEGIN (nothing ran) is retried with the runner's back-off and retry count inside the operation's deadline; a busy COMMIT is retried on the same
    /// transaction, never by running the body again (it may have staged the activation's completion). Past the deadline the answer is
    /// <c>command_expired</c>, after the retries <c>transient_conflict_exhausted</c>, never a raw SQLite error. A settlement-lane write
    /// may share its transaction with the ones queued behind it (<see cref="RunGroup"/>).
    /// </summary>
    async Task<T> InTransaction<T>(SqOp op, Func<SqTx, (T Result, bool Commit)> body, CancellationToken ct)
    {
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false); // the staged paths need it ready; done here, off the writer thread
        var lane = executor.Gate(op.Lane);
        await lane.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    return await (op.Lane == SqLane.Settlement
                        ? executor.WriteAsync(op.Lane, new SharedWrite<T>(this, op, body, ct) { Operation = op.Operation, QueuedAt = PhaseTimings.Start() }, ct)
                        : executor.WriteAsync(op.Lane, conn => Write(conn, op, body, ct), ct, op.Operation)).ConfigureAwait(false);
                }
                catch (SqBusyException ex) when (!ex.Committing && attempt < SqRunner.MaxTransientRetries && Remaining(op) > TimeSpan.Zero && !ct.IsCancellationRequested)
                {
                    await BusyDelay(op, attempt, ct).ConfigureAwait(false);
                }
                catch (SqBusyException ex)
                {
                    throw new StoreNotAppliedException(Remaining(op) <= TimeSpan.Zero ? "command_expired" : "transient_conflict_exhausted", ex.InnerException);
                }
            }
        }
        finally
        {
            lane.Release();
        }
    }

    /// <summary>The runner's busy back-off (20 §4.1), never past the operation's deadline.</summary>
    Task BusyDelay(SqOp op, int attempt, CancellationToken ct)
    {
        var delay = SqRunner.BusyBackoff(attempt);
        return Task.Delay(delay < Remaining(op) ? delay : Remaining(op), time, ct);
    }

    /// <summary>What is left of the operation's deadline; an operation without one has the runner's default budget per wait.</summary>
    TimeSpan Remaining(SqOp op) => op.NotAfter == DateTimeOffset.MaxValue ? TimeSpan.FromSeconds(5) : op.NotAfter - time.GetUtcNow();

    /// <summary>Sets the busy wait of the next BEGIN or COMMIT: the writer busy timeout, never past the operation's deadline.</summary>
    void BusyWait(SqliteConnection conn, SqOp op) =>
        SqFile.SetBusyTimeout(conn, Math.Clamp((long)Math.Min(options.WriterBusyTimeout.TotalMilliseconds, Remaining(op).TotalMilliseconds), 0, 30_000));

    /// <summary>Begins <c>BEGIN IMMEDIATE</c> under the operation's budget; busy is <see cref="SqBusyException"/> (nothing ran).</summary>
    SqliteTransaction BeginWrite(SqliteConnection conn, SqOp op)
    {
        BusyWait(conn, op);
        try
        {
            return conn.BeginTransaction(deferred: false);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 5)
        {
            throw new SqBusyException(ex);
        }
    }

    /// <summary>Commits, retrying a busy COMMIT on the same open transaction while the budget lasts (20 §4.3).</summary>
    void CommitWrite(SqliteConnection conn, SqliteTransaction transaction, SqOp op)
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                transaction.Commit(); // the busy wait set at BEGIN applies (a pragma cannot run inside the open transaction)
                runner.CountCommit();
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 5 && tries < 5 && Remaining(op) > TimeSpan.Zero)
            {
                Thread.Sleep(20);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 5)
            {
                throw new SqBusyException(ex) { Committing = true }; // rolled back when the transaction is disposed: known not applied
            }
        }
    }

    T Write<T>(SqliteConnection conn, SqOp op, Func<SqTx, (T Result, bool Commit)> body, CancellationToken ct)
    {
        using var transaction = BeginWrite(conn, op);
        var tx = NewTx(conn, transaction, op, ct);
        Gate(tx);
        var (result, commit) = body(tx);
        if (!commit)
        {
            transaction.Rollback();
            return result;
        }

        CommitWrite(conn, transaction, op);
        foreach (var after in tx.AfterCommit)
        {
            after();
        }

        return result;
    }

    /// <summary>
    /// Settlement-lane writes of different calls in one transaction (24 §15.2; plan "Performance is a release requirement": coalesce
    /// independent writes only where each keeps its own authority check, durable decision and answer). Each write runs in its own
    /// savepoint with its own gates, decision time, fence and staged jobs; one that throws or declines rolls back to its savepoint
    /// alone. Nothing is answered before the transaction has ended. A refused commit fails every write as not applied; any other commit
    /// failure fails every write as <see cref="StoreOutcomeUnknownException"/> under its own identity, as the dispatch group (20 §5.1).
    /// A failed commit's transaction is rolled back first, and a connection that cannot roll back is replaced, before any caller
    /// hears of it: a staged completion's caller then sees its transaction ended and resolves the receipt.
    /// </summary>
    void RunGroup(SqliteConnection conn, List<SqExecutor.Work> group)
    {
        var items = group.ConvertAll(w => (IGroupedWrite)w);
        var op = items[0].Op;
        using var transaction = BeginWrite(conn, op); // busy: nothing ran, and every caller retries as a single write would
        var commits = false;
        foreach (var item in items)
        {
            commits |= item.Stage(conn, transaction);
        }

        if (!commits)
        {
            transaction.Rollback();
            items.ForEach(item => item.Reply());
            return;
        }

        Func<IGroupedWrite, Exception> failure;
        try
        {
            CommitWrite(conn, transaction, op);
            items.ForEach(item => item.Reply());
            return;
        }
        catch (SqBusyException ex)
        {
            failure = _ => ex; // rolled back below: known not applied, never run again
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            failure = item => new StoreOutcomeUnknownException("commit_outcome_unknown", item.Op.CommandId, item.Op.Operation, ex);
        }

        var rolledBack = true;
        try
        {
            transaction.Dispose(); // rolls back a transaction the failed COMMIT left open
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            rolledBack = false;
        }

        if (!rolledBack || SqExecutor.InTransaction(conn))
        {
            // The connection may still hold the write lock: close it (SQLite rolls back on close) before anyone is answered; the
            // writer loop sees it closed and opens a new one.
            group[0].Broken = true;
            try
            {
                conn.Close();
            }
#pragma warning disable CA1031 // a failing close must not keep the answers back; the connection is replaced either way
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        items.ForEach(item => item.Fail(failure(item)));
    }

    interface IGroupedWrite
    {
        SqOp Op { get; }

        /// <summary>Runs the write in its own savepoint; true when it holds changes for the commit.</summary>
        bool Stage(SqliteConnection conn, SqliteTransaction transaction);

        /// <summary>Answers after the transaction ended: the write's result, or its own error.</summary>
        void Reply();

        void Fail(Exception ex);
    }

    /// <summary>One settlement-lane write in the writer queue; alone it is a group of one.</summary>
    sealed class SharedWrite<T>(SqliteWorkflowStore store, SqOp op, Func<SqTx, (T Result, bool Commit)> body, CancellationToken ct)
        : SqExecutor.Work<T>(static _ => throw new InvalidOperationException("A shared write runs through its group."), ct),
            SqExecutor.ISharedWrite, IGroupedWrite
    {
        readonly CancellationToken _ct = ct;
        T _result = default!;
        Exception? _error;
        SqTx? _committed;

        public SqOp Op => op;

        public object Owner => store;

        public void RunGroup(SqliteConnection conn, List<SqExecutor.Work> group) => store.RunGroup(conn, group);

        public override void Run(SqliteConnection conn) => store.RunGroup(conn, [this]);

        public bool Stage(SqliteConnection conn, SqliteTransaction transaction)
        {
            var tx = store.NewTx(conn, transaction, op, _ct); // this write's own decision time, read under the lock
            tx.Raw("SAVEPOINT runwick_wf_write");
            try
            {
                _ct.ThrowIfCancellationRequested();
                store.Gate(tx);
                (_result, var commit) = body(tx);
                if (!commit)
                {
                    tx.Raw("ROLLBACK TO runwick_wf_write; RELEASE runwick_wf_write");
                    return false;
                }

                _ct.ThrowIfCancellationRequested(); // a cancel that came during the last statement rolls this write back (as SqRunner)
                tx.Raw("RELEASE runwick_wf_write");
                _committed = tx;
                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    tx.Raw("ROLLBACK TO runwick_wf_write; RELEASE runwick_wf_write");
                }
                catch (Exception rollback) when (rollback is SqliteException or InvalidOperationException)
                {
                    throw new SqBrokenConnectionException(rollback); // the group cannot go on: every write fails, none commits
                }

                _error = ex;
                return false;
            }
        }

        public void Reply()
        {
            if (_error is not null)
            {
                Fail(_error);
                return;
            }

            if (_committed is { } tx)
            {
                foreach (var after in tx.AfterCommit)
                {
                    after();
                }

                try
                {
                    tx.Fault(FaultPoint.AfterCommitBeforeReply);
                }
                catch (Exception ex)
                {
                    Fail(new StoreOutcomeUnknownException("commit_outcome_unknown", op.CommandId, op.Operation, ex));
                    return;
                }
            }

            Registration.Dispose();
            Complete(_result);
        }
    }

    /// <summary>The store and application gates (03 §10.1) under the write lock: maintenance refuses every workflow write.</summary>
    void Gate(SqTx tx)
    {
        if (runner.WorkflowGate(tx) is { } refused)
        {
            throw new WorkflowException(refused, $"The store refused the workflow change ({refused}).");
        }
    }

    /// <summary>A read on a reader connection (one snapshot).</summary>
    Task<T> Read<T>(Func<SqTx, T> body, CancellationToken ct) =>
        runner.ReadAsync(conn => body(NewTx(conn, null, Op(SqLane.Background), ct)), ct);

    static SqliteCommand Q(SqTx tx, string sql) => tx.Sql(sql);

    static bool Terminal(string state) => state is "completed" or "failed" or "cancelled" or "timed_out" or "continued";

    /// <summary>Terminal, or compensating a terminal run (24 §13.6): no signal, cancel or deadline acts on it.</summary>
    static bool Closed(RunRef run) => Terminal(run.State) || (run.Compensating && run.PriorState is { } prior && Terminal(prior));

    /// <summary>The run row read under the write lock: what transitions and staging need.</summary>
    sealed record RunRef(string Application, string Name, int Version, string Queue, string State, long Seq, Guid? OwnerJob, Guid? ActivationJob,
        string BusinessId, string? AbandonReason, bool Due, Guid? ParentRun, string? ParentWait, int ChainDepth, long Revision, int Generation,
        bool Paused, bool Compensating, string? PriorState)
    {
        /// <summary>Retention marked the run (24 §17.6): its detail is going, so nothing may act on it again.</summary>
        public bool DetailExpired { get; init; }
    }

    const string RunRefColumns = """
        application, name, version, queue, state, activation_seq, owner_job, activation_job, business_id, abandon_reason,
        coalesce(deadline_at <= @now, 0), parent_run_id, parent_wait_id, chain_depth, revision, generation, paused_at IS NOT NULL,
        compensation_state IS 'requested', prior_state, detail_expired_at IS NOT NULL
        """;

    // Due is never set on a closed run: a deadline no longer acts on a terminal run or on the compensation of one (24 §8, §13.5).
    static RunRef ReadRef(SqliteDataReader r)
    {
        var run = new RunRef(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetInt64(5),
            r.UuidN(6), r.UuidN(7), r.GetString(8), r.StrN(9), r.Bool(10), r.UuidN(11), r.StrN(12), r.GetInt32(13), r.GetInt64(14), r.GetInt32(15),
            r.Bool(16), r.Bool(17), r.StrN(18)) { DetailExpired = r.Bool(19) };
        return run.Due && Closed(run) ? run with { Due = false } : run;
    }

    /// <summary>One of this application's runs: a run ID of another application is unknown here. The write lock is the run lock.</summary>
    static RunRef? Lock(SqTx tx, Guid runId) =>
        tx.One(Q(tx, $"SELECT {RunRefColumns} FROM runwick_wf_runs WHERE run_id = @run AND application = @application")
            .P("run", runId).P("now", tx.Now), ReadRef);

    /// <summary>Stages an activation whose payload version is the workflow version's capability number (24 §10).</summary>
    Guid Stage(SqTx tx, Guid runId, long seq, string queue, string name, int version, string? waitId, DateTimeOffset? notBefore, bool deadline = false) =>
        StageJob(tx, new WorkflowActivation(runId, seq, waitId, deadline) { Capability = WorkflowValues.Capability(name, version) },
            new DispatchOptions { Queue = queue, NotBefore = notBefore });

    /// <summary>Caller-transaction dispatch on this transaction (it is ready already, so the call completes synchronously).</summary>
    Guid StageJob(SqTx tx, IQueueJob job, DispatchOptions? dispatchOptions) =>
        dispatcher.StageAsync(job, tx.Transaction!, dispatchOptions, tx.Ct).GetAwaiter().GetResult().JobId.Value;

    /// <summary>
    /// Makes the run ready with a new activation (a wake, an abandonment or a repair; <paramref name="bump"/> fences older jobs).
    /// A paused run is made ready without an activation, which resume stages (24 §13.1), unless <paramref name="force"/>.
    /// </summary>
    void Ready(SqTx tx, Guid runId, RunRef run, bool bump, bool force = false)
    {
        var seq = bump ? run.Seq + 1 : run.Seq;
        Guid? job = run.Paused && run.AbandonReason is null && !force ? null : Stage(tx, runId, seq, run.Queue, run.Name, run.Version, null, null);
        tx.Exec(Q(tx, """
            UPDATE runwick_wf_runs SET state = 'ready', activation_seq = @seq, owner_attempt = NULL, owner_job = NULL, activation_job = @job,
                revision = revision + 1, updated_at = @now
            WHERE run_id = @run
            """).P("run", runId).P("seq", seq).P("job", job).P("now", tx.Now));
    }

    /// <summary>Inserts a run with its first activation and, when it has a deadline, the deadline activation (24 §8).</summary>
    void InsertRun(SqTx tx, NewRun run, Guid? parentRun, string? parentWait, Guid? predecessor, int depth, Guid? source = null,
        string? sourceKind = null, string? sourceStep = null)
    {
        var job = Stage(tx, run.RunId, 1, run.Queue, run.Name, run.Version, null, null);
        DateTimeOffset? deadline = run.Timeout is { } timeout ? tx.Now + timeout : null;
        tx.Exec(Q(tx, """
            INSERT INTO runwick_wf_runs (run_id, application, name, version, queue, business_id, state, revision, activation_seq, activation_job, input,
                created_at, updated_at, deadline_at, parent_run_id, parent_wait_id, predecessor_run_id, chain_depth, generation,
                source_run_id, source_kind, source_step_id, trace_parent)
            VALUES (@run, @app, @name, @version, @queue, @business, 'ready', 1, 1, @job, @input, @now, @now, @deadline,
                @parent, @parentWait, @predecessor, @depth, 1, @source, @sourceKind, @sourceStep, @trace)
            """).P("run", run.RunId).P("app", run.Application).P("name", run.Name).P("version", run.Version).P("queue", run.Queue)
            .P("business", run.BusinessId).P("job", job).P("input", run.Input).P("now", tx.Now).P("deadline", deadline).P("parent", parentRun)
            .P("parentWait", parentWait).P("predecessor", predecessor).P("depth", depth).P("source", source).P("sourceKind", sourceKind)
            .P("sourceStep", sourceStep).P("trace", run.TraceParent));
        SaveAttributes(tx, run.RunId, run.Attributes ?? new Dictionary<string, string>());
        if (deadline is not null)
        {
            Stage(tx, run.RunId, 0, run.Queue, run.Name, run.Version, null, deadline, deadline: true);
        }
    }

    public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct) => InTransaction(tx => Start(tx, run), ct, SqLane.Producer);

    /// <summary>A start inside the caller's transaction (24 §14), in a savepoint so a refusal leaves that transaction as it was.</summary>
    public WorkflowStart StartInTransaction(NewRun run, SqliteTransaction transaction, CancellationToken ct)
    {
        var conn = transaction.Connection ?? throw new TransactionValidationException(RunwickErrorCodes.TransactionInvalid,
            "The transaction is completed or has no connection.");
        var tx = NewTx(conn, transaction, Op(SqLane.Producer), ct);
        tx.Raw("SAVEPOINT runwick_wf_start");
        try
        {
            Gate(tx); // before the binding is read or written: maintenance refuses an identical start too
            var start = Start(tx, run);
            tx.Raw("RELEASE runwick_wf_start");
            return start;
        }
        catch
        {
            tx.Raw("ROLLBACK TO runwick_wf_start; RELEASE runwick_wf_start");
            throw;
        }
    }

    WorkflowStart Start(SqTx tx, NewRun run)
    {
        if (run.CommandId is { } command && tx.Exec(Q(tx, """
            INSERT INTO runwick_wf_start_commands (application, command_id, name, business_id, input_digest, created_at)
            VALUES (@app, @command, @name, @business, @digest, @now) ON CONFLICT DO NOTHING
            """).P("app", run.Application).P("command", command).P("name", run.Name).P("business", run.BusinessId).P("digest", run.InputDigest)
            .P("now", tx.Now)) == 0)
        {
            var (name, business, digest) = tx.One(Q(tx, """
                SELECT name, business_id, input_digest FROM runwick_wf_start_commands WHERE application = @app AND command_id = @command
                """).P("app", run.Application).P("command", command), r => (r.GetString(0), r.GetString(1), r.Blob(2)));
            StartCommand.Check(run, name, business, digest);
        }

        if (!Bind(tx, run))
        {
            var (existing, digest) = tx.One(Q(tx, """
                SELECT run_id, input_digest FROM runwick_wf_bindings WHERE application = @app AND name = @name AND business_id = @business
                """).P("app", run.Application).P("name", run.Name).P("business", run.BusinessId), r => (r.Uuid(0), r.Blob(1)));
            return digest.AsSpan().SequenceEqual(run.InputDigest)
                ? new WorkflowStart(new WorkflowRunId(existing), false)
                : throw new WorkflowException(RunwickErrorCodes.WorkflowStartConflict,
                    $"Business ID '{run.BusinessId}' of workflow {run.Name} is bound to run {existing} with a different input.");
        }

        InsertRun(tx, run, null, null, null, 0);
        return new WorkflowStart(new WorkflowRunId(run.RunId), true);
    }

    static bool Bind(SqTx tx, NewRun run) =>
        tx.Exec(Q(tx, """
            INSERT INTO runwick_wf_bindings (application, name, business_id, run_id, input_digest, created_at)
            VALUES (@app, @name, @business, @run, @digest, @now) ON CONFLICT DO NOTHING
            """).P("app", run.Application).P("name", run.Name).P("business", run.BusinessId).P("run", run.RunId).P("digest", run.InputDigest)
            .P("now", tx.Now)) == 1;

    public Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
        Func<string, int, bool> supported, CancellationToken ct) => Settle<RunSnapshot?>(attemptId, tx =>
    {
        var row = Lock(tx, runId);
        if (row is null || row.Seq != activationSeq)
        {
            return null;
        }

        // A later attempt of the activation that owns the run takes over (24 §2.3); otherwise only a ready run is claimed,
        // and a timer activation only while its wait is still open.
        var retake = row.State == "running" && row.OwnerJob == jobId;
        if (!retake && waitId is null && row.State != "ready")
        {
            return null;
        }

        // Only the job's current, leased attempt claims: an attempt that stalled past its lease never takes the run back (24 §2.3).
        if (tx.Count(Q(tx, LiveJob).P("job", jobId).P("attempt", attemptId).P("now", tx.Now)) == 0)
        {
            return null;
        }

        // When the run became eligible (24 §19.4): a wake's store time (the ready transition's updated_at) or a timer's due time.
        var eligible = retake ? default : tx.One(Q(tx, "SELECT updated_at FROM runwick_wf_runs WHERE run_id = @run").P("run", runId), r => r.Time(0));
        if (!retake && waitId is not null)
        {
            var due = row.State != "waiting" ? null : tx.Query(Q(tx, """
                UPDATE runwick_wf_waits SET state = CASE WHEN kind IN ('sleep', 'retry') THEN 'resolved' ELSE 'timed_out' END, resolved_at = @now
                WHERE run_id = @run AND wait_id = @wait AND state = 'open'
                RETURNING coalesce(due_at, @now)
                """).P("run", runId).P("wait", waitId).P("now", tx.Now), r => r.Time(0));
            if (due is not [var dueAt])
            {
                return null;
            }

            eligible = dueAt;

            // A group that timed out retires its open members: later deliveries to them are refused (24 §7.2).
            tx.Exec(Q(tx, "UPDATE runwick_wf_waits SET state = 'retired', resolved_at = @now WHERE run_id = @run AND group_id = @wait AND state = 'open'")
                .P("run", runId).P("wait", waitId).P("now", tx.Now));
        }

        // A due whole-run deadline is latched here, before the snapshot: the activation runs the cleanup, never new effects (24 §8).
        var latch = row.AbandonReason is null && row.Due;
        if (latch)
        {
            if (!row.Compensating)
            {
                RetireWaits(tx, runId); // a compensation's own waits stay open: it finishes first (EndCompensation retires the rest)
            }

            row = row with { AbandonReason = "timed_out" };
        }

        if (row.Paused && row.AbandonReason is null && !retake)
        {
            // Paused (24 §13.1): the wake or due timer is held as a ready run without an activation; resume stages one. A timer that fired
            // is kept as a wait that woke the run, so the claim after resume reports it (24 §19.4).
            if (waitId is not null)
            {
                Woke(tx, runId, waitId);
            }

            tx.Exec(Q(tx, """
                UPDATE runwick_wf_runs SET state = 'ready', activation_job = NULL, owner_attempt = NULL, owner_job = NULL, revision = revision + 1,
                    updated_at = @now
                WHERE run_id = @run
                """).P("run", runId).P("now", tx.Now));
            return null;
        }

        if (!supported(row.Name, row.Version))
        {
            // Thrown before the commit: the run keeps its state for a worker that registered this version.
            throw new WorkflowException(RunwickErrorCodes.WorkflowVersionUnsupported,
                $"This worker has no handler for workflow {row.Name} version {row.Version}.");
        }

        // A fresh claim takes the waits resolved outside an activation since the last one (24 §19.4); a retake leaves them for none.
        var woke = tx.One(Q(tx, "SELECT woke_waits FROM runwick_wf_runs WHERE run_id = @run").P("run", runId), r => r.StrN(0));
        tx.Exec(Q(tx, """
            UPDATE runwick_wf_runs SET state = 'running', owner_attempt = @attempt, owner_job = @job, revision = revision + 1, updated_at = @now,
                abandon_reason = CASE WHEN @latch THEN 'timed_out' ELSE abandon_reason END, woke_waits = CASE WHEN @retake THEN woke_waits END
            WHERE run_id = @run
            """).P("run", runId).P("attempt", attemptId).P("job", jobId).P("now", tx.Now).P("latch", latch).P("retake", retake));
        var snapshot = Load(tx, runId);
        if (retake)
        {
            return snapshot;
        }

        var reason = waitId is not null ? "timer" : activationSeq == 1 ? "start" : "wake";
        tx.Exec(Q(tx, """
            INSERT INTO runwick_wf_activations (run_id, seq, eligible_at, claimed_at, reason, wait_id) VALUES (@run, @seq, @eligible, @now, @reason, @wait)
            ON CONFLICT DO NOTHING
            """).P("run", runId).P("seq", activationSeq).P("eligible", eligible).P("now", tx.Now).P("reason", reason).P("wait", waitId));
        return snapshot with
        {
            Activation = new ActivationTiming(activationSeq, eligible, tx.Now, reason)
            {
                Woke = [.. (WorkflowValues.SplitDepends(woke) ?? []).Concat(waitId is null ? [] : [waitId]).Distinct(StringComparer.Ordinal)],
            },
        };
    }, ct);

    public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct) => Settle(attemptId, tx =>
    {
        Fence(tx, runId, attemptId);
        return Load(tx, runId);
    }, ct);

    /// <summary>Values replay asks for (24 §2.2), as PgWorkflowStore: read on a reader snapshot, off the writer, with the owner checked in it.</summary>
    public Task<IReadOnlyDictionary<string, byte[]>> ReadValuesAsync(Guid runId, Guid attemptId, string source, IReadOnlyCollection<string> ids,
        CancellationToken ct) => runner.ReadAsync<IReadOnlyDictionary<string, byte[]>>(conn =>
    {
        var tx = NewTx(conn, null, Op(SqLane.Settlement, "WorkflowValues"), ct);
        // The owner with its job's lease unexpired at the store clock, as the write fence (24 §2.3): an attempt whose lease expired reads nothing more.
        if (tx.Count(Q(tx, LiveOwner).P("run", runId).P("attempt", attemptId).P("now", tx.Now)) != 1)
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attemptId} no longer owns workflow run {runId}.");
        }

        var (table, key, value) = source switch
        {
            "step" => ("runwick_wf_steps", "step_id", "result"),
            "wait" => ("runwick_wf_waits", "wait_id", "result"),
            "message" => ("runwick_wf_inbox", "consumed_by_wait", "payload"),
            _ => throw new ArgumentOutOfRangeException(nameof(source)),
        };
        var cmd = tx.SqlUncached();
        cmd.CommandText = $"SELECT {key}, {value} FROM {table} WHERE run_id = @run AND {key} IN {cmd.In("id", [.. ids])} AND {value} IS NOT NULL";
        return tx.Query(cmd.P("run", runId), r => (r.GetString(0), r.Blob(1))).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
    }, ct);

    static RunSnapshot Load(SqTx tx, Guid runId)
    {
        var (name, version, input, reason, deadline, depth, generation, app, compensation, (created, queue, trace)) = tx.One(Q(tx, """
            SELECT name, version, input, abandon_reason, deadline_at, chain_depth, generation, application,
                   CASE WHEN compensation_state = 'requested' THEN compensation_steps END, created_at, queue, trace_parent
            FROM runwick_wf_runs WHERE run_id = @run
            """).P("run", runId), r => (r.GetString(0), r.GetInt32(1), r.Blob(2), r.StrN(3), r.TimeN(4), r.GetInt32(5), r.GetInt32(6), r.GetString(7),
            r.StrN(8), (r.Time(9), r.GetString(10), r.StrN(11))));
        // Bounded metadata (24 §2.2), as PgWorkflowStore.Load: no result but a patch marker's, no consumed message.
        var steps = tx.Query(Q(tx, """
            SELECT step_id, ordinal, kind, name, key, occurrence, digest, state, CASE WHEN kind = 'patch' THEN result END, error_code, error_message,
                   attempts, generation, depends_on, result IS NOT NULL AND kind <> 'patch'
            FROM runwick_wf_steps WHERE run_id = @run
            """).P("run", runId), r => new SavedStep(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.StrN(4), r.GetInt32(5), r.Blob(6),
            r.GetString(7), r.IsDBNull(8) ? null : r.Blob(8), r.StrN(9), r.StrN(10), r.GetInt32(11))
            { Generation = r.GetInt32(12), DependsOn = WorkflowValues.SplitDepends(r.StrN(13)), Deferred = r.GetInt64(14) != 0 });
        var bases = tx.Query(Q(tx, """
            SELECT record_id, max(data ->> 'attempts') FROM runwick_wf_superseded WHERE run_id = @run AND record_kind = 'step' GROUP BY record_id
            """).P("run", runId), r => (r.GetString(0), r.GetInt32(1)));
        var attributes = tx.Query(Q(tx, "SELECT name, value FROM runwick_wf_attributes WHERE run_id = @run").P("run", runId),
            r => (r.GetString(0), r.GetString(1)));
        var attempts = tx.Query(Q(tx, "SELECT step_id, max(attempt) FROM runwick_wf_step_attempts WHERE run_id = @run GROUP BY step_id").P("run", runId),
            r => (r.GetString(0), r.GetInt32(1)));
        var waits = tx.Query(Q(tx, """
            SELECT wait_id, kind, event_name, due_at, state, message_id, correlation_id, group_id, child_id, result IS NOT NULL, error_code, error_message,
                   created_at, resolved_at, depends_on, digest
            FROM runwick_wf_waits WHERE run_id = @run
            """).P("run", runId), r => new WaitRecord(r.GetString(0), r.GetString(1), r.StrN(2), r.TimeN(3), r.GetString(4), r.StrN(5), r.StrN(6),
            r.StrN(7), r.UuidN(8), null, r.StrN(10), r.StrN(11))
            {
                CreatedAt = r.Time(12), ResolvedAt = r.TimeN(13), DependsOn = WorkflowValues.SplitDepends(r.StrN(14)), Digest = r.IsDBNull(15) ? null : r.Blob(15),
                Deferred = r.GetInt64(9) != 0,
            });
        var inbox = tx.Query(Q(tx, """
            SELECT seq, event_name, message_id, payload, consumed_by_wait, correlation_id, accepted_at FROM runwick_wf_inbox
            WHERE run_id = @run AND consumed_by_wait IS NULL ORDER BY seq
            """).P("run", runId), r => new InboxMessage(r.GetInt64(0), r.GetString(1), r.GetString(2), r.Blob(3), r.StrN(4), r.StrN(5), r.Time(6)));
        return new RunSnapshot(runId, name, version, input, steps, attempts.ToDictionary(a => a.Item1, a => a.Item2, StringComparer.Ordinal), waits, inbox)
        {
            AbandonReason = reason,
            DeadlineAt = deadline,
            ChainDepth = depth,
            Generation = generation,
            Application = app,
            AttemptBase = bases.ToDictionary(b => b.Item1, b => b.Item2, StringComparer.Ordinal),
            Attributes = attributes.ToDictionary(a => a.Item1, a => a.Item2, StringComparer.Ordinal),
            Compensation = compensation is null ? null
                : System.Text.Json.JsonSerializer.Deserialize(compensation, SqliteWorkflowJson.Default.StringArray)!
                    .Select(id => steps.Single(st => st.StepId == id && st.Kind == "step")).ToList(),
            CreatedAt = created,
            Queue = queue,
            TraceParent = trace,
            LoadedAt = tx.Now,
        };
    }

    /// <summary>
    /// The backing job still belongs to this attempt (24 §2.3): running, this attempt current and its lease unexpired at the store clock.
    /// Checked by every claim and fence, so an attempt whose lease expired can neither take the run nor write for it.
    /// </summary>
    const string LiveJob = """
        SELECT count(*) FROM runwick_jobs WHERE application = @application AND job_id = @job AND state = 'running' AND current_attempt_id = @attempt
            AND lease_expires_at > @now
        """;

    /// <summary>
    /// This attempt owns the run and its job's lease is unexpired at the store clock (24 §2.3): the check of the write fence, of the
    /// owner's value reads and of a commit verification.
    /// </summary>
    const string LiveOwner = """
        SELECT count(*) FROM runwick_wf_runs AS r WHERE run_id = @run AND owner_attempt = @attempt AND state = 'running'
          AND EXISTS (SELECT 1 FROM runwick_jobs AS j WHERE j.application = r.application AND j.job_id = r.owner_job AND j.state = 'running'
                      AND j.current_attempt_id = @attempt AND j.lease_expires_at > @now)
        """;

    /// <summary>The ownership fence (24 §2.3): checks under the write lock that this attempt still owns the run and its job's lease.</summary>
    static RunRef Fence(SqTx tx, Guid runId, Guid attemptId)
    {
        var rows = tx.Query(Q(tx, $"""
            UPDATE runwick_wf_runs AS r SET revision = revision + 1, updated_at = @now
            WHERE run_id = @run AND owner_attempt = @attempt AND state = 'running'
              AND EXISTS (SELECT 1 FROM runwick_jobs AS j WHERE j.application = r.application AND j.job_id = r.owner_job AND j.state = 'running'
                          AND j.current_attempt_id = @attempt AND j.lease_expires_at > @now)
            RETURNING {RunRefColumns}
            """).P("run", runId).P("attempt", attemptId).P("now", tx.Now), ReadRef, mutation: true);
        return rows.Count == 1 ? rows[0]
            : throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attemptId} no longer owns workflow run {runId}.");
    }

    static void SaveAttributes(SqTx tx, Guid runId, IReadOnlyDictionary<string, string> attributes)
    {
        foreach (var (name, value) in attributes)
        {
            tx.Exec(Q(tx, """
                INSERT INTO runwick_wf_attributes (run_id, name, value) VALUES (@run, @name, @value)
                ON CONFLICT (run_id, name) DO UPDATE SET value = excluded.value
                """).P("run", runId).P("name", name).P("value", value));
        }
    }

    public Task RetirePendingAsync(Guid runId, Guid attemptId, string stepId, CancellationToken ct) => Settle(attemptId, tx =>
    {
        Fence(tx, runId, attemptId);
        tx.Exec(Q(tx, "DELETE FROM runwick_wf_steps WHERE run_id = @run AND step_id = @step AND state = 'pending'").P("run", runId).P("step", stepId));
        return true;
    }, ct);

    /// <summary>
    /// A step checkpoint (24 §2.5). An unknown commit outcome (its group's reply or commit lost) is resolved under the write lock by
    /// this attempt's fence: the exact checkpoint found means it committed, and it replays without another write (no attribute or
    /// revision change, so a later checkpoint of a parallel step is never overwritten); not found, it is written now. Ownership lost
    /// meanwhile is reported as such; when the check itself fails, or nothing in the checkpoint can be checked, the original unknown
    /// outcome stands and the activation ends unresolved.
    /// </summary>
    public async Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
        IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null)
    {
        var c = new StepCheckpoint(runId, attemptId, stepId, step, attempts, attributes);
        AttributeOrder order;
        long seq;
        lock (_attributeOrder)
        {
            if (!_attributeOrder.TryGetValue(attemptId, out order!))
            {
                _attributeOrder[attemptId] = order = new AttributeOrder();
            }

            seq = ++order.Issued;
            order.InFlight++;
        }

        try
        {
            await SaveStepAsync(c, retry, order, seq, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_attributeOrder)
            {
                if (--order.InFlight == 0)
                {
                    _attributeOrder.Remove(attemptId);
                }
            }
        }
    }

    async Task SaveStepAsync(StepCheckpoint c, WaitRecord? retry, AttributeOrder order, long seq, CancellationToken ct)
    {
        var (runId, attemptId) = (c.RunId, c.AttemptId);
        try
        {
            await Settle(attemptId, tx => SaveCheckpoint(tx, c, retry, order, seq), ct).ConfigureAwait(false);
        }
        catch (StoreOutcomeUnknownException unknown)
        {
            try
            {
                await Settle(attemptId, tx =>
                {
                    if (tx.Count(Q(tx, LiveOwner).P("run", runId).P("attempt", attemptId).P("now", tx.Now)) != 1)
                    {
                        throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attemptId} no longer owns workflow run {runId}.");
                    }

                    return CheckpointSaved(tx, c, retry) || SaveCheckpoint(tx, c, retry, order, seq);
                }, ct).ConfigureAwait(false);
            }
            catch (WorkflowException ex) when (ex.Code == RunwickErrorCodes.WorkflowOwnershipLost)
            {
                throw;
            }
#pragma warning disable CA1031 // any failure of the check leaves the first outcome unknown, never "not applied"
            catch (Exception)
#pragma warning restore CA1031
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(unknown);
            }
        }
    }

    /// <summary>
    /// The call order of one attempt's step checkpoints (parallel steps save concurrently), so that a checkpoint written late, by the
    /// resolution of an unknown outcome, never replaces a newer attribute snapshot (24 §15.2). <see cref="Issued"/> and
    /// <see cref="InFlight"/> change under the store's map lock; the rest only on the writer thread, under this object's lock.
    /// </summary>
    sealed class AttributeOrder
    {
        public long Issued;
        public int InFlight;

        /// <summary>The newest snapshot committed.</summary>
        public long Committed;

        /// <summary>The newest snapshot written in <see cref="PendingIn"/>, the open transaction, not yet committed.</summary>
        public long Pending;

        public SqliteTransaction? PendingIn;
    }

    /// <summary>Attempts with a step checkpoint in flight; an entry goes when its last checkpoint returns.</summary>
    readonly Dictionary<Guid, AttributeOrder> _attributeOrder = [];

    static readonly IReadOnlyDictionary<string, string> NoAttributes = new Dictionary<string, string>();

    static bool SaveCheckpoint(SqTx tx, StepCheckpoint c, WaitRecord? retry, AttributeOrder order, long seq)
    {
        bool newer;
        lock (order)
        {
            newer = Math.Max(order.Committed, ReferenceEquals(order.PendingIn, tx.Transaction) ? order.Pending : 0) > seq;
            if (!newer)
            {
                (order.Pending, order.PendingIn) = (seq, tx.Transaction);
            }
        }

        // A newer snapshot of this attempt is already written: this older one keeps its step rows and leaves the attributes alone.
        SaveStep(tx, newer ? c with { Attributes = NoAttributes } : c);
        if (!newer)
        {
            tx.AfterCommit.Add(() =>
            {
                lock (order)
                {
                    order.Committed = Math.Max(order.Committed, seq);
                }
            });
        }

        if (retry is not null)
        {
            // The parked retry's due time, with its tries (24 §2.5); the park stages its timer.
            tx.Exec(Q(tx, """
                INSERT INTO runwick_wf_waits (run_id, wait_id, kind, due_at, state, created_at, depends_on, digest)
                VALUES (@run, @wait, 'retry', @due, 'open', @now, @depends, @digest) ON CONFLICT DO NOTHING
                """).P("run", c.RunId).P("wait", retry.WaitId).P("due", retry.DueAt).P("now", tx.Now).P("depends", WorkflowValues.JoinDepends(retry.DependsOn))
                .P("digest", retry.Digest));
        }

        return true;
    }

    /// <summary>
    /// Whether this exact checkpoint is stored: its step row with these values, each attempt row and the retry wait. A checkpoint with
    /// none of them cannot be told apart from no checkpoint, so it throws (the caller keeps the unknown outcome).
    /// </summary>
    static bool CheckpointSaved(SqTx tx, StepCheckpoint c, WaitRecord? retry)
    {
        if (c.Step is null && c.Attempts.Count == 0 && retry is null)
        {
            throw new InvalidOperationException("The checkpoint holds nothing that identifies it.");
        }

        if (c.Step is { } step && tx.Count(Q(tx, """
            SELECT count(*) FROM runwick_wf_steps
            WHERE run_id = @run AND step_id = @step AND state = @state AND attempts = @attempts AND result IS @result AND error_code IS @code
              AND error_message IS @message
            """).P("run", c.RunId).P("step", c.StepId).P("state", step.State).P("attempts", step.Attempts).P("result", step.Result)
            .P("code", step.ErrorCode).P("message", step.ErrorMessage)) != 1)
        {
            return false;
        }

        foreach (var a in c.Attempts)
        {
            if (tx.Count(Q(tx, """
                SELECT count(*) FROM runwick_wf_step_attempts
                WHERE run_id = @run AND step_id = @step AND attempt = @attempt AND started_at = @started AND ended_at = @ended AND outcome = @outcome
                """).P("run", c.RunId).P("step", c.StepId).P("attempt", a.Attempt).P("started", a.StartedAt).P("ended", a.EndedAt)
                .P("outcome", a.Outcome)) != 1)
            {
                return false;
            }
        }

        return retry is null || tx.Count(Q(tx, "SELECT count(*) FROM runwick_wf_waits WHERE run_id = @run AND wait_id = @wait AND kind = 'retry' AND due_at IS @due")
            .P("run", c.RunId).P("wait", retry.WaitId).P("due", retry.DueAt)) == 1;
    }

    /// <summary>
    /// A step and its attempt rows, fenced; also the checkpoint of a caller-transaction step (24 §15.3), which is
    /// <paramref name="exclusive"/>: a step row that already exists refuses it, so the user's rows roll back with it.
    /// </summary>
    static void SaveStep(SqTx tx, StepCheckpoint c, bool exclusive = false)
    {
        var run = Fence(tx, c.RunId, c.AttemptId);
        if (c.Step is { } step)
        {
            var inserted = tx.Exec(Q(tx, """
                INSERT INTO runwick_wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, error_code,
                    error_message, attempts, generation, created_at, completed_at, result_type, depends_on)
                VALUES (@run, @step, @ordinal, @kind, @name, @key, @occurrence, @digest, @state, @result, @code, @message, @attempts, @generation,
                    coalesce(@created, @now), @now, @type, @depends)
                ON CONFLICT (run_id, step_id) DO UPDATE SET state = excluded.state, result = excluded.result, error_code = excluded.error_code,
                    error_message = excluded.error_message, attempts = excluded.attempts, completed_at = @now
                WHERE runwick_wf_steps.state = 'pending'
                """).P("run", c.RunId).P("step", c.StepId).P("ordinal", step.Ordinal).P("kind", step.Kind).P("name", step.Name).P("key", step.Key)
                .P("type", step.ResultType).P("depends", WorkflowValues.JoinDepends(step.DependsOn))
                .P("occurrence", step.Occurrence).P("digest", step.Digest).P("state", step.State).P("result", step.Result).P("code", step.ErrorCode)
                .P("message", step.ErrorMessage).P("attempts", step.Attempts).P("generation", run.Generation)
                .P("created", c.Attempts.Count > 0 ? c.Attempts[0].StartedAt : null).P("now", tx.Now));
            if (exclusive && inserted != 1)
            {
                throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Step {c.StepId} of workflow run {c.RunId} was already saved by another attempt.");
            }
        }

        foreach (var a in c.Attempts)
        {
            tx.Exec(Q(tx, """
                INSERT INTO runwick_wf_step_attempts (run_id, step_id, attempt, started_at, ended_at, outcome, error_code, usage)
                VALUES (@run, @step, @attempt, @started, @ended, @outcome, @code, @usage) ON CONFLICT DO NOTHING
                """).P("run", c.RunId).P("step", c.StepId).P("attempt", a.Attempt).P("started", a.StartedAt).P("ended", a.EndedAt)
                .P("outcome", a.Outcome).P("code", a.ErrorCode).P("usage", a.Usage is { } u ? Worker.ResourceUsageJson.Write(u) : null));
        }

        SaveAttributes(tx, c.RunId, c.Attributes);
    }

    /// <summary>Writes a closed wait (inserting it, or closing it while open) and consumes its inbox message.</summary>
    static void ResolveWait(SqTx tx, Guid runId, WaitRecord wait)
    {
        tx.Exec(Q(tx, """
            INSERT INTO runwick_wf_waits (run_id, wait_id, kind, event_name, due_at, state, message_id, correlation_id, group_id, created_at, resolved_at,
                depends_on, digest)
            VALUES (@run, @wait, @kind, @event, @due, @state, @message, @correlation, @group, @now, @now, @depends, @digest)
            ON CONFLICT (run_id, wait_id) DO UPDATE SET state = excluded.state, message_id = excluded.message_id, resolved_at = @now
            WHERE runwick_wf_waits.state = 'open'
            """).P("run", runId).P("wait", wait.WaitId).P("kind", wait.Kind).P("event", wait.EventName).P("due", wait.DueAt).P("state", wait.State)
            .P("message", wait.MessageId).P("correlation", wait.CorrelationId).P("group", wait.GroupId).P("now", tx.Now)
            .P("depends", WorkflowValues.JoinDepends(wait.DependsOn)).P("digest", wait.Digest));
        tx.Exec(Q(tx, "UPDATE runwick_wf_inbox SET consumed_by_wait = @wait WHERE run_id = @run AND seq = @seq AND consumed_by_wait IS NULL")
            .P("run", runId).P("wait", wait.WaitId).P("seq", wait.Seq ?? -1L));
    }

    public Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct) => Settle(attemptId, tx =>
    {
        Fence(tx, runId, attemptId);
        foreach (var wait in waits)
        {
            ResolveWait(tx, runId, wait);
        }

        return true;
    }, ct);

    public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false) => Settle(attemptId, tx =>
    {
        var run = Fence(tx, runId, attemptId);
        if (!cleanup && (run.AbandonReason is not null || LatchIfDue(tx, runId, run)))
        {
            return false; // abandoned (or due) while running: the activation reloads and runs the cleanup instead of parking (24 §8)
        }

        SaveAttributes(tx, runId, attributes);

        // Answered while the run was running (24 §2.2): a wait closed by a finished child, or a message for an open address.
        var open = waits.Where(w => w.State == "open").ToList();
        if (tx.Count(Q(tx, "SELECT count(*) FROM runwick_wf_waits WHERE run_id = @run AND wait_id IN (SELECT value FROM json_each(@ids)) AND state <> 'open'")
            .P("run", runId).Arr("ids", open.Select(w => w.WaitId))) > 0)
        {
            return false;
        }

        var consuming = waits.Where(w => w.Seq is not null).Select(w => w.Seq!.Value).ToList();
        foreach (var wait in open.Where(w => w.Kind is "event" or "read" or "member"))
        {
            if (tx.Count(Q(tx, """
                SELECT count(*) FROM runwick_wf_inbox
                WHERE run_id = @run AND event_name = @event AND correlation_id IS @correlation AND consumed_by_wait IS NULL
                  AND seq NOT IN (SELECT value FROM json_each(@consuming)) AND (@due IS NULL OR accepted_at < @due)
                """).P("run", runId).P("event", wait.EventName).P("correlation", wait.CorrelationId).Arr("consuming", consuming)
                .P("due", wait.DueAt)) > 0)
            {
                return false;
            }
        }

        foreach (var wait in waits)
        {
            if (wait.State != "open")
            {
                ResolveWait(tx, runId, wait); // an all-group member matched before the park
                continue;
            }

            var inserted = tx.Exec(Q(tx, """
                INSERT INTO runwick_wf_waits (run_id, wait_id, kind, event_name, due_at, state, correlation_id, group_id, created_at, event_type, depends_on,
                    digest)
                VALUES (@run, @wait, @kind, @event, @due, 'open', @correlation, @group, @now, @type, @depends, @digest) ON CONFLICT DO NOTHING
                """).P("run", runId).P("wait", wait.WaitId).P("kind", wait.Kind).P("event", wait.EventName).P("due", wait.DueAt)
                .P("correlation", wait.CorrelationId).P("group", wait.GroupId).P("now", tx.Now).P("type", wait.EventType)
                .P("depends", WorkflowValues.JoinDepends(wait.DependsOn)).P("digest", wait.Digest));
            if (inserted == 0 || wait.Child is null)
            {
                continue;
            }

            // The child is created with its link in this transaction (24 §9): exactly one child per wait.
            Guid child;
            if (wait.Child is NewRun childRun)
            {
                if (!Bind(tx, childRun))
                {
                    throw new WorkflowException(RunwickErrorCodes.WorkflowStartConflict, $"Child business ID '{childRun.BusinessId}' is already bound.");
                }

                InsertRun(tx, childRun, runId, wait.WaitId, null, 0);
                child = childRun.RunId;
            }
            else
            {
                child = StageJob(tx, (IQueueJob)wait.Child, null);
                tx.Exec(Q(tx, "INSERT INTO runwick_wf_child_jobs (application, job_id, run_id, wait_id, created_at) VALUES (@app, @job, @run, @wait, @now)")
                    .P("app", run.Application).P("job", child).P("run", runId).P("wait", wait.WaitId).P("now", tx.Now));
            }

            tx.Exec(Q(tx, "UPDATE runwick_wf_waits SET child_id = @child WHERE run_id = @run AND wait_id = @wait")
                .P("run", runId).P("wait", wait.WaitId).P("child", child));
        }

        tx.Exec(Q(tx, """
            UPDATE runwick_wf_runs SET state = 'waiting', activation_seq = activation_seq + 1, owner_attempt = NULL, owner_job = NULL
            WHERE run_id = @run
            """).P("run", runId));
        foreach (var wait in open.Where(w => w.DueAt is not null && w.Kind != "member"))
        {
            StageTimer(tx, runId, run.Seq + 1, run, wait.WaitId, wait.DueAt!.Value);
        }

        Complete(attemptScope, tx);
        return true;
    }, ct);

    /// <summary>Stages a wait's timer activation and records its job on the wait, so recovery can tell a lost timer (24 §11).</summary>
    void StageTimer(SqTx tx, Guid runId, long seq, RunRef run, string waitId, DateTimeOffset due) =>
        tx.Exec(Q(tx, "UPDATE runwick_wf_waits SET timer_job = @job WHERE run_id = @run AND wait_id = @wait")
            .P("run", runId).P("wait", waitId).P("job", Stage(tx, runId, seq, run.Queue, run.Name, run.Version, waitId, due)));

    /// <summary>
    /// Retires every open wait when a run is abandoned (24 §8): its normal waits never answer again, so a later message reaches only
    /// the cleanup's own waits, and their timers end as no-ops.
    /// </summary>
    static void RetireWaits(SqTx tx, Guid runId) =>
        tx.Exec(Q(tx, "UPDATE runwick_wf_waits SET state = 'retired', resolved_at = @now WHERE run_id = @run AND state = 'open'").P("run", runId).P("now", tx.Now));

    static void Complete(IServiceProvider attemptScope, SqTx tx) =>
        ((ISqliteJobCompletion)attemptScope.GetService(typeof(ISqliteJobCompletion))!).CompleteInTransactionAsync(tx.Transaction!, tx.Ct)
            .GetAwaiter().GetResult();

    /// <summary>A wait resolved outside an activation: the next fresh claim reports it once as one that woke the run (24 §19.4).</summary>
    static void Woke(SqTx tx, Guid runId, string waitId) =>
        tx.Exec(Q(tx, "UPDATE runwick_wf_runs SET woke_waits = CASE WHEN woke_waits IS NULL THEN @wait ELSE woke_waits || ',' || @wait END WHERE run_id = @run")
            .P("run", runId).P("wait", waitId));

    /// <summary>Answers a parent's child wait and wakes the parent when it is parked (24 §9).</summary>
    void AnswerParent(SqTx tx, Guid parentRun, string waitId, byte[]? result, string? code, string? message)
    {
        if (Lock(tx, parentRun) is not { } parent)
        {
            return;
        }

        var answered = tx.Exec(Q(tx, """
            UPDATE runwick_wf_waits SET state = 'resolved', result = @result, error_code = @code, error_message = @message, resolved_at = @now
            WHERE run_id = @run AND wait_id = @wait AND state = 'open'
            """).P("run", parentRun).P("wait", waitId).P("result", result).P("code", code).P("message", message).P("now", tx.Now));
        if (answered == 1)
        {
            Woke(tx, parentRun, waitId);
        }

        if (answered == 1 && parent.State == "waiting")
        {
            Ready(tx, parentRun, parent, bump: false);
        }
    }

    public Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
        IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct,
        string? cleanupState = null, string? cleanupError = null) => Settle(attemptId, tx =>
    {
        var run = Fence(tx, runId, attemptId);
        if (LatchIfDue(tx, runId, run))
        {
            return false; // a due deadline wins over a result that arrives after it (24 §8)
        }

        if (run.AbandonReason is not null && state != run.AbandonReason)
        {
            return false; // cancelled or timed out meanwhile: a late result cannot replace the reason (24 §8)
        }

        tx.Exec(Q(tx, """
            UPDATE runwick_wf_runs SET state = @state, result = @result, error_code = @code, error_message = @message, owner_attempt = NULL,
                owner_job = NULL, completed_at = CASE WHEN @state <> 'needs_attention' THEN @now END,
                cleanup_state = @cleanup, cleanup_error = @cleanupError
            WHERE run_id = @run
            """).P("run", runId).P("state", state).P("result", result).P("code", errorCode).P("message", errorMessage)
            .P("cleanup", cleanupState).P("cleanupError", cleanupError).P("now", tx.Now));
        SaveAttributes(tx, runId, attributes);
        if (Terminal(state) && run.ParentRun is { } parent)
        {
            AnswerParent(tx, parent, run.ParentWait!, state == "completed" ? result : null,
                state == "completed" ? null : errorCode, state == "completed" ? null : $"Child run {runId} ended {state}: {errorMessage}");
        }

        Complete(attemptScope, tx);
        return true;
    }, ct);

    public Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => Settle(attemptId, tx =>
    {
        var run = Fence(tx, runId, attemptId);
        if (run.AbandonReason is not null || LatchIfDue(tx, runId, run))
        {
            return false;
        }

        // The successor keeps the business ID and the parent link; the binding moves; unconsumed messages move once, in order.
        var successor = next with { BusinessId = run.BusinessId };
        InsertRun(tx, successor, run.ParentRun, run.ParentWait, runId, run.ChainDepth + 1);
        tx.Exec(Q(tx, "UPDATE runwick_wf_bindings SET run_id = @next WHERE application = @app AND name = @name AND run_id = @run")
            .P("app", run.Application).P("name", run.Name).P("run", runId).P("next", successor.RunId));
        tx.Exec(Q(tx, """
            INSERT INTO runwick_wf_inbox (run_id, seq, message_id, event_name, correlation_id, payload, accepted_at)
            SELECT @next, row_number() OVER (ORDER BY seq), message_id, event_name, correlation_id, payload, accepted_at
            FROM runwick_wf_inbox WHERE run_id = @run AND consumed_by_wait IS NULL
            """).P("run", runId).P("next", successor.RunId));
        tx.Exec(Q(tx, "UPDATE runwick_wf_inbox SET consumed_by_wait = 'continued' WHERE run_id = @run AND consumed_by_wait IS NULL").P("run", runId));
        SaveAttributes(tx, runId, attributes);
        CopyAttributes(tx, runId, successor.RunId);
        tx.Exec(Q(tx, """
            UPDATE runwick_wf_runs SET state = 'continued', successor_run_id = @next, owner_attempt = NULL, owner_job = NULL, completed_at = @now
            WHERE run_id = @run
            """).P("run", runId).P("next", successor.RunId).P("now", tx.Now));
        Complete(attemptScope, tx);
        return true;
    }, ct);

    static void CopyAttributes(SqTx tx, Guid from, Guid to) =>
        tx.Exec(Q(tx, "INSERT INTO runwick_wf_attributes (run_id, name, value) SELECT @to, name, value FROM runwick_wf_attributes WHERE run_id = @from")
            .P("from", from).P("to", to));

    public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload, CancellationToken ct,
        string? waitId = null, long? expectedRevision = null, Func<string, bool>? accepts = null) =>
        InTransaction<SignalDisposition?>(tx =>
    {
        if (Lock(tx, runId) is not { } run)
        {
            return null;
        }

        // A message ID is a duplicate across the whole continuation chain (24 §9): every member keeps the business ID, and a
        // consumed message stays in its member's inbox, so a resend after a lost reply is not delivered to the successor again.
        // Checked first, so the resend of a stored message gets the same answer after its run closed.
        if (tx.Count(Q(tx, """
            SELECT count(*) FROM runwick_wf_inbox
            WHERE message_id = @message AND run_id IN (SELECT run_id FROM runwick_wf_runs WHERE application = @application AND name = @name AND business_id = @business)
            """).P("message", messageId).P("name", run.Name).P("business", run.BusinessId)) > 0)
        {
            return SignalDisposition.Duplicate;
        }

        if (Closed(run))
        {
            return SignalDisposition.RunClosed;
        }

        // Bound to a wait (24 §17.4): under the write lock, the run is waiting (only then is the named wait resolved here; a buffered
        // message keeps no binding), at the revision the caller saw, and that wait is open at this address.
        if (waitId is not null && (run.State != "waiting" || (expectedRevision is { } rev && rev != run.Revision) || tx.Count(Q(tx, """
            SELECT count(*) FROM runwick_wf_waits
            WHERE run_id = @run AND wait_id = @wait AND state = 'open' AND kind IN ('event', 'read', 'member') AND event_name = @event
              AND correlation_id IS @correlation AND (due_at IS NULL OR due_at > @now)
            """).P("run", runId).P("wait", waitId).P("event", eventName).P("correlation", correlationId).P("now", tx.Now)) == 0))
        {
            throw new WorkflowException(IWorkflowStore.StaleWait, "The wait is no longer open at that address, or the run is not waiting.");
        }

        // A closed group member or correlated wait retires its address unless a new wait reopened it (24 §7.3).
        var (open, retired) = tx.One(Q(tx, """
            SELECT coalesce(max(state = 'open'), 0), coalesce(max(state <> 'open' AND (kind = 'member' OR correlation_id IS NOT NULL)), 0)
            FROM runwick_wf_waits
            WHERE run_id = @run AND kind IN ('event', 'read', 'member') AND event_name = @event AND correlation_id IS @correlation
            """).P("run", runId).P("event", eventName).P("correlation", correlationId), r => (r.Bool(0), r.Bool(1)));
        if (retired && !open)
        {
            return SignalDisposition.Retired;
        }

        // The oldest open wait for the address that is not yet due; at the cutoff instant the timeout wins. Its contract is checked here.
        var wait = tx.One(Q(tx, """
            SELECT wait_id, kind, group_id, event_type FROM runwick_wf_waits
            WHERE run_id = @run AND state = 'open' AND kind IN ('event', 'read', 'member') AND event_name = @event
              AND correlation_id IS @correlation AND (due_at IS NULL OR due_at > @now) AND (@wait IS NULL OR wait_id = @wait)
            ORDER BY created_at, wait_id LIMIT 1
            """).P("run", runId).P("event", eventName).P("correlation", correlationId).P("now", tx.Now).P("wait", waitId),
            r => (Id: r.GetString(0), Kind: r.GetString(1), Group: r.StrN(2), Type: r.StrN(3)));
        if (accepts is not null && wait.Type is { } type && !accepts(type))
        {
            throw new WorkflowException(IWorkflowStore.SignalTypeMismatch, $"The payload does not bind to the declared type of event '{eventName}'.");
        }

        var seq = tx.Count(Q(tx, "SELECT coalesce(max(seq), 0) + 1 FROM runwick_wf_inbox WHERE run_id = @run").P("run", runId));
        tx.Exec(Q(tx, """
            INSERT INTO runwick_wf_inbox (run_id, seq, message_id, event_name, correlation_id, payload, accepted_at)
            VALUES (@run, @seq, @message, @event, @correlation, @payload, @now)
            """).P("run", runId).P("seq", seq).P("message", messageId).P("event", eventName).P("correlation", correlationId).P("payload", payload)
            .P("now", tx.Now));
        if (run.State != "waiting" || wait.Id is null)
        {
            return SignalDisposition.Accepted; // a running owner consumes it before it parks; a ready run reads it on replay
        }

        ResolveWait(tx, runId, new WaitRecord(wait.Id, wait.Kind, eventName, null, "resolved", messageId, correlationId, wait.Group, Seq: seq));
        if (wait.Group is { } group)
        {
            // Any resolves on its first member and retires the rest; all resolves only when no member is open (no partial wake).
            var resolved = tx.Exec(Q(tx, """
                UPDATE runwick_wf_waits SET state = 'resolved', resolved_at = @now
                WHERE run_id = @run AND wait_id = @group AND state = 'open'
                  AND (kind = 'any' OR NOT EXISTS (
                      SELECT 1 FROM runwick_wf_waits AS m WHERE m.run_id = @run AND m.group_id = @group AND m.state = 'open'))
                """).P("run", runId).P("group", group).P("now", tx.Now));
            if (resolved == 0)
            {
                return SignalDisposition.Accepted;
            }

            tx.Exec(Q(tx, "UPDATE runwick_wf_waits SET state = 'retired', resolved_at = @now WHERE run_id = @run AND group_id = @group AND state = 'open'")
                .P("run", runId).P("group", group).P("now", tx.Now));
        }

        Woke(tx, runId, wait.Group ?? wait.Id);
        Ready(tx, runId, run, bump: false);
        return SignalDisposition.Accepted;
    }, ct, SqLane.Producer);

    public Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct) => InTransaction<bool?>(tx =>
    {
        if (Lock(tx, runId) is not { } run)
        {
            return null;
        }

        if (Closed(run))
        {
            return false;
        }

        if (run.AbandonReason is not null)
        {
            return true; // the first accepted reason stands
        }

        if (whenDue && !run.Due)
        {
            // The store clock is still short of the deadline: the deadline activation retries.
            throw new WorkflowException(RunwickErrorCodes.WorkflowTimedOut, $"The deadline of workflow run {runId} is not due yet.");
        }

        Abandon(tx, runId, run, reason);
        return true;
    }, ct, SqLane.Producer);

    /// <summary>Latches <c>timed_out</c> when the store clock has passed the deadline and no reason is latched yet.</summary>
    bool LatchIfDue(SqTx tx, Guid runId, RunRef run)
    {
        if (run.AbandonReason is not null || !run.Due)
        {
            return false;
        }

        Abandon(tx, runId, run, "timed_out");
        return true;
    }

    /// <summary>Latches the reason; a parked run is woken for its cleanup, a running owner finds it when it polls.</summary>
    void Abandon(SqTx tx, Guid runId, RunRef run, string reason)
    {
        tx.Exec(Q(tx, "UPDATE runwick_wf_runs SET abandon_reason = @reason, revision = revision + 1, updated_at = @now WHERE run_id = @run")
            .P("run", runId).P("reason", reason).P("now", tx.Now));
        if (!run.Compensating)
        {
            RetireWaits(tx, runId); // during a compensation EndCompensation retires them (24 §8, §13.5)
        }

        if (run.State is "waiting" or "needs_attention" || (run.State == "ready" && run.Paused))
        {
            Ready(tx, runId, run, bump: run.State == "ready", force: true); // a paused run is not held from its cleanup
        }
    }

    /// <summary>
    /// A running owner's poll (24 §8): read on a reader snapshot, so it takes no writer slot. Only a due deadline nobody latched yet goes
    /// to the writer, where it is read again and latched under the lock.
    /// </summary>
    public async Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct)
    {
        var seen = await Read(tx => Lock(tx, runId), ct).ConfigureAwait(false);
        if (seen is not { State: "running" } || seen.AbandonReason is not null || !seen.Due)
        {
            return seen is { State: "running" } ? seen.AbandonReason : null;
        }

        return await Settle<string?>(runId, tx => Lock(tx, runId) is not { State: "running" } run ? null
            : LatchIfDue(tx, runId, run) ? "timed_out" : run.AbandonReason, ct).ConfigureAwait(false);
    }

    // As PostgreSQL: each cursor walks one sweep up to the end key captured when the sweep began (24 §11).
    Guid _sweep, _kids;

    Guid? _sweepEnd, _kidsEnd;

    (DateTimeOffset At, Guid Run, string Wait, DateTimeOffset End)? _timers;

    static bool JobEnded(string? state) => state is null or "succeeded" or "failed" or "cancelled";

    /// <summary>
    /// One bounded recovery pass (24 §11). Every read is one indexed page from its own cursor (child links by job ID, active runs by
    /// run ID, overdue timers by due time) or the due-deadline index, so the pass never walks finished history; each repair rechecks
    /// its condition under the write lock.
    /// </summary>
    public async Task<int> RepairAsync(int page, CancellationToken ct)
    {
        var repaired = 0;

        // Child job links (24 §9): a finished or missing job's outcome goes to the parent once; the link is consumed with the delivery.
        var kids = _kids;
        if (kids == Guid.Empty)
        {
            _kidsEnd = await Read(tx => tx.Query(Q(tx, "SELECT job_id FROM runwick_wf_child_jobs WHERE application = @application ORDER BY job_id DESC LIMIT 1"),
                r => (Guid?)r.Uuid(0)).SingleOrDefault(), ct).ConfigureAwait(false);
        }

        var kidsEnd = _kidsEnd ?? Guid.Empty;
        var links = await Read(tx => tx.Query(Q(tx, """
            SELECT c.job_id, c.run_id, c.wait_id, j.state
            FROM (SELECT application, job_id, run_id, wait_id FROM runwick_wf_child_jobs WHERE application = @application AND job_id > @cursor
                    AND job_id <= @end
                  ORDER BY job_id LIMIT @page) AS c
            LEFT JOIN runwick_jobs AS j ON j.application = c.application AND j.job_id = c.job_id
            ORDER BY c.job_id
            """).P("page", page).P("cursor", kids).P("end", kidsEnd), r => (Job: r.Uuid(0), Run: r.Uuid(1), Wait: r.GetString(2), State: r.StrN(3))), ct)
            .ConfigureAwait(false);
        _kids = links.Count == page ? links[^1].Job : Guid.Empty; // past the last page the next pass starts again
        foreach (var c in links.Where(l => JobEnded(l.State)))
        {
            repaired += await InTransaction(tx =>
            {
                // The outcome is read again under the write lock: a child retried since the page was read is not finished.
                var job = tx.Query(Q(tx, "SELECT state, terminal_reason FROM runwick_jobs WHERE application = @application AND job_id = @job").P("job", c.Job),
                    r => (State: r.GetString(0), Reason: r.StrN(1))).SingleOrDefault();
                if (!JobEnded(job.State) || tx.Exec(Q(tx, "DELETE FROM runwick_wf_child_jobs WHERE application = @application AND job_id = @job").P("job", c.Job)) == 0)
                {
                    return 0;
                }

                AnswerParent(tx, c.Run, c.Wait, null, job.State == "succeeded" ? null : RunwickErrorCodes.WorkflowChildFailed,
                    job.State == "succeeded" ? null : $"Child job {c.Job} ended {job.State ?? "missing"} ({job.Reason ?? "pruned"}).");
                return 1;
            }, ct, SqLane.Background).ConfigureAwait(false);
        }

        // Due deadlines nobody latched (their own index), and one page of active runs in key order: a ready/running run whose
        // activation job is gone, finished or was never staged.
        var cursor = _sweep;
        if (cursor == Guid.Empty)
        {
            _sweepEnd = await Read(tx => tx.Query(Q(tx, """
                SELECT run_id FROM runwick_wf_runs WHERE application = @application AND state IN ('ready', 'running', 'waiting', 'needs_attention')
                ORDER BY run_id DESC LIMIT 1
                """), r => (Guid?)r.Uuid(0)).SingleOrDefault(), ct).ConfigureAwait(false);
        }

        var sweepEnd = _sweepEnd ?? Guid.Empty; // no active run: the page below is empty
        var (due, runs) = await Read(tx => (
            tx.Query(Q(tx, """
                SELECT run_id FROM runwick_wf_runs
                WHERE application = @application AND abandon_reason IS NULL AND deadline_at IS NOT NULL AND deadline_at <= @now
                  AND state IN ('ready', 'running', 'waiting', 'needs_attention')
                  AND NOT (coalesce(compensation_state, '') = 'requested' AND coalesce(prior_state, '') IN ('completed', 'failed', 'cancelled', 'timed_out', 'continued'))
                ORDER BY deadline_at LIMIT @page
                """).P("page", page).P("now", tx.Now), r => r.Uuid(0)),
            tx.Query(Q(tx, """
                SELECT r.run_id, (r.state IN ('ready', 'running') AND (j.job_id IS NULL OR j.state IN ('succeeded', 'failed', 'cancelled'))
                    AND NOT (r.state = 'ready' AND r.paused_at IS NOT NULL AND r.abandon_reason IS NULL))
                FROM (SELECT run_id, application, state, abandon_reason, activation_job, owner_job, paused_at FROM runwick_wf_runs
                      WHERE application = @application AND state IN ('ready', 'running', 'waiting', 'needs_attention') AND run_id > @cursor AND run_id <= @end
                      ORDER BY run_id LIMIT @page) AS r
                LEFT JOIN runwick_jobs AS j
                  ON j.application = r.application AND j.job_id = CASE WHEN r.state = 'ready' THEN r.activation_job ELSE r.owner_job END
                ORDER BY r.run_id
                """).P("cursor", cursor).P("end", sweepEnd).P("page", page), r => (Run: r.Uuid(0), Orphan: r.Bool(1)))), ct).ConfigureAwait(false);
        _sweep = runs.Count == page ? runs[^1].Run : Guid.Empty;
        foreach (var id in due.Concat(runs.Where(r => r.Orphan).Select(r => r.Run)).Distinct())
        {
            repaired += await InTransaction(tx =>
            {
                // A compensation of a finished run is active work (24 §13.6): only a genuinely terminal run is past repair.
                if (Lock(tx, id) is not { } run || Terminal(run.State))
                {
                    return 0;
                }

                if (!Closed(run) && run.AbandonReason is null && run.Due)
                {
                    Abandon(tx, id, run, "timed_out");
                    return 1;
                }

                var job = run.State switch { "ready" => run.ActivationJob, "running" => run.OwnerJob, _ => null };
                if (run.State is not ("ready" or "running") || (run.State == "ready" && run.Paused && run.AbandonReason is null) || (job is { } j && tx.Count(Q(tx, """
                    SELECT count(*) FROM runwick_jobs WHERE application = @app AND job_id = @job AND state NOT IN ('succeeded', 'failed', 'cancelled')
                    """).P("app", run.Application).P("job", j)) > 0))
                {
                    return 0;
                }

                Ready(tx, id, run, bump: true);
                return 1;
            }, ct, SqLane.Background).ConfigureAwait(false);
        }

        // Lost timers (24 §11), as PostgreSQL: members left out before the limit, the whole index key as the cursor, and the first page and
        // the later ones as separate index range scans (an optional cursor predicate would rescan the earlier due entries).
        var timers = _timers;
        var after = timers is null ? "" : "AND (due_at, run_id, wait_id) > (@cursorAt, @cursorRun, @cursorWait)";
        // As PostgreSQL, the sweep's end time is fixed when it begins, so new due timers cannot keep it from wrapping.
        var end = default(DateTimeOffset);
        var overdue = await Read(tx =>
        {
            end = timers?.End ?? tx.Now;
            return tx.Query(Q(tx, $"""
            SELECT w.run_id, w.wait_id, w.due_at, (r.application = @application AND r.state = 'waiting'
                AND (j.job_id IS NULL OR j.state IN ('succeeded', 'failed', 'cancelled')))
            FROM (SELECT run_id, wait_id, due_at, timer_job FROM runwick_wf_waits
                  WHERE state = 'open' AND due_at IS NOT NULL AND kind <> 'member' AND due_at <= @now {after}
                  ORDER BY due_at, run_id, wait_id LIMIT @page) AS w
            JOIN runwick_wf_runs AS r ON r.run_id = w.run_id
            LEFT JOIN runwick_jobs AS j ON j.application = r.application AND j.job_id = w.timer_job
            ORDER BY w.due_at, w.run_id, w.wait_id
            """).P("page", page).P("now", end).P("cursorAt", timers?.At ?? default).P("cursorRun", timers?.Run ?? default).P("cursorWait", timers?.Wait ?? ""),
                r => (Run: r.Uuid(0), Wait: r.GetString(1), Due: r.Time(2), Lost: r.Bool(3)));
        }, ct).ConfigureAwait(false);
        _timers = overdue.Count == page ? (overdue[^1].Due, overdue[^1].Run, overdue[^1].Wait, end) : null;
        foreach (var t in overdue.Where(t => t.Lost))
        {
            repaired += await InTransaction(tx =>
            {
                if (Lock(tx, t.Run) is not { State: "waiting" } run || tx.Count(Q(tx, """
                    SELECT count(*) FROM runwick_wf_waits AS w LEFT JOIN runwick_jobs AS j ON j.application = @app AND j.job_id = w.timer_job
                    WHERE w.run_id = @run AND w.wait_id = @wait AND w.state = 'open'
                      AND (j.job_id IS NULL OR j.state IN ('succeeded', 'failed', 'cancelled'))
                    """).P("app", run.Application).P("run", t.Run).P("wait", t.Wait)) == 0)
                {
                    return 0;
                }

                StageTimer(tx, t.Run, run.Seq, run, t.Wait, t.Due);
                return 1;
            }, ct, SqLane.Background).ConfigureAwait(false);
        }

        return repaired;
    }

    public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct) => Read(tx =>
        tx.One(Q(tx, """
            SELECT name, version, business_id, coalesce(prior_state, state), result, error_code, error_message, created_at, updated_at, completed_at,
                   cleanup_state, successor_run_id, revision, generation, paused_at IS NOT NULL, compensation_state, detail_expired_at
            FROM runwick_wf_runs WHERE run_id = @run AND application = @application
            """).P("run", runId), r => new RunRow(runId, r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.Blob(4),
            r.StrN(5), r.StrN(6), r.Time(7), r.Time(8), r.TimeN(9), r.StrN(10), r.UuidN(11))
        {
            Revision = r.GetInt64(12), Generation = r.GetInt32(13), Paused = r.Bool(14), CompensationState = r.StrN(15), DetailExpiredAt = r.TimeN(16),
        }), ct);
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string[]), TypeInfoPropertyName = "StringArray")]
internal sealed partial class SqliteWorkflowJson : System.Text.Json.Serialization.JsonSerializerContext;
