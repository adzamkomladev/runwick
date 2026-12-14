using Npgsql;
using NpgsqlTypes;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Postgres.Store;

/// <summary>
/// Workflow storage on PostgreSQL (24 §2.2, §5). Each transition that ends or creates an activation is one local transaction
/// with the store's staged paths: <see cref="IPostgresJobDispatcher.StageAsync{TJob}"/> for the next activation and
/// <see cref="IPostgresJobCompletion.CompleteInTransactionAsync"/> for the current one. Park and signal lock the run row.
/// </summary>
internal sealed partial class PgWorkflowStore(PgDataSources sources, IPostgresJobDispatcher dispatcher, Hosting.RunwickRuntime runtime, PgRunner runner,
    PgStore store, TimeProvider time) : IWorkflowStore
{
    async Task<T> InTransaction<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, CancellationToken ct,
        int? readTimeoutMs = null)
    {
        // The producer lane's gate keeps workflow calls inside the work pool's budget (04 §9.1), like every producer call.
        // Ready first: the handshake needs a producer permit itself, so taking it under the gate could deadlock.
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var gate = sources.Gate(PgLane.Producer);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunInTransaction(body, readTimeoutMs, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    async Task<T> RunInTransaction<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, int? readTimeoutMs, CancellationToken ct)
    {
        var conn = await sources.For(PgLane.Producer).OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            var isolation = readTimeoutMs is null ? System.Data.IsolationLevel.ReadCommitted : System.Data.IsolationLevel.RepeatableRead;
            var tx = await conn.BeginTransactionAsync(isolation, ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                await Gate(conn, tx, ct, readTimeoutMs).ConfigureAwait(false);
                var result = await body(conn, tx).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
        }
    }

    /// <summary>The store and application gates (03 §10.1) in this transaction, before any workflow lock: maintenance refuses every write.</summary>
    async Task Gate(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct, int? readTimeoutMs = null)
    {
        if (await runner.WorkflowGateAsync(conn, tx, App, ct, readTimeoutMs).ConfigureAwait(false) is { } refused)
        {
            throw new WorkflowException(refused, $"The store refused the workflow change ({refused}).");
        }
    }

    static NpgsqlCommand Cmd(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.Add(value switch
            {
                null => new NpgsqlParameter { ParameterName = name, Value = DBNull.Value }, // untyped: the server infers the column type
                DateTimeOffset d => new NpgsqlParameter(name, NpgsqlDbType.TimestampTz) { Value = d.ToUniversalTime() },
                _ => new NpgsqlParameter(name, value),
            });
        }

        return cmd;
    }

    static async Task<int> Exec(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, CancellationToken ct, params (string, object?)[] parameters)
    {
        using var cmd = Cmd(conn, tx, sql, parameters);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    static async Task<List<T>> Rows<T>(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct,
        params (string, object?)[] parameters)
    {
        using var cmd = Cmd(conn, tx, sql, parameters);
        var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            var list = new List<T>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(map(reader));
            }

            return list;
        }
    }

    static string? Text(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    static DateTimeOffset? Time(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);

    static bool Terminal(string state) => state is "completed" or "failed" or "cancelled" or "timed_out" or "continued";

    /// <summary>Terminal, or compensating a terminal run (24 §13.6): no signal, cancel or deadline acts on it.</summary>
    static bool Closed(RunRef run) => Terminal(run.State) || (run.Compensating && run.PriorState is { } prior && Terminal(prior));

    /// <summary>
    /// The run row under the caller's lock (or the fence): what transitions and staging need. <see cref="Now"/> is the decision time,
    /// the store clock sampled after the lock was granted (not the transaction's start), and <see cref="Due"/> is decided on it (24 §8).
    /// </summary>
    sealed record RunRef(string Application, string Name, int Version, string Queue, string State, long Seq, Guid? OwnerJob, Guid? ActivationJob,
        string BusinessId, string? AbandonReason, bool Due, Guid? ParentRun, string? ParentWait, int ChainDepth, long Revision, int Generation,
        bool Paused, bool Compensating, string? PriorState, DateTimeOffset Now)
    {
        /// <summary>Retention marked the run (24 §17.6): its detail is going, so nothing may act on it again.</summary>
        public bool DetailExpired { get; init; }

        public DateTimeOffset UpdatedAt { get; init; }

        public string? WokeWaits { get; init; }
    }

    const string RunRefColumns = """
        application, name, version, queue, state, activation_seq, owner_job, activation_job, business_id, abandon_reason,
        deadline_at, parent_run_id, parent_wait_id, chain_depth, revision, generation, paused_at IS NOT NULL,
        compensation_state IS NOT DISTINCT FROM 'requested', prior_state, clock_timestamp(), detail_expired_at IS NOT NULL, updated_at, woke_waits
        """;

    static RunRef ReadRef(NpgsqlDataReader r)
    {
        var now = r.GetFieldValue<DateTimeOffset>(19);
        var run = new RunRef(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetInt64(5),
            r.IsDBNull(6) ? null : r.GetGuid(6), r.IsDBNull(7) ? null : r.GetGuid(7), r.GetString(8), Text(r, 9), Time(r, 10) <= now,
            r.IsDBNull(11) ? null : r.GetGuid(11), Text(r, 12), r.GetInt32(13), r.GetInt64(14), r.GetInt32(15), r.GetBoolean(16), r.GetBoolean(17), Text(r, 18),
            now) { DetailExpired = r.GetBoolean(20), UpdatedAt = r.GetFieldValue<DateTimeOffset>(21), WokeWaits = Text(r, 22) };
        return run.Due && Closed(run) ? run with { Due = false } : run; // a deadline never acts on a closed run (24 §8, §13.5)
    }

    string App => runtime.Registry.Application;

    /// <summary>
    /// Locks one of this application's runs: a run ID of another application is unknown here. The row lock is taken in the inner
    /// query, so the outer projection (and its clock) is evaluated only after the lock was granted.
    /// </summary>
    async Task<RunRef?> Lock(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, CancellationToken ct) =>
        (await Rows(conn, tx, $"SELECT {RunRefColumns} FROM (SELECT * FROM runwick.wf_runs WHERE run_id = @run AND application = @app FOR UPDATE) AS r",
            ReadRef, ct, ("run", runId), ("app", App)).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>
    /// The backing job still belongs to this attempt (24 §2.3): running, this attempt current and its lease unexpired at the store clock.
    /// Checked by every claim and fence, so an attempt whose lease expired can neither take the run nor write for it.
    /// </summary>
    const string LiveJob = """
        SELECT 1 FROM runwick.jobs AS j WHERE j.application = @app AND j.job_id = @job AND j.state = 'running' AND j.current_attempt_id = @attempt
            AND j.lease_expires_at > clock_timestamp()
        """;

    /// <summary>Stages an activation whose payload version is the workflow version's capability number (24 §10).</summary>
    async Task<Guid> Stage(NpgsqlTransaction tx, Guid runId, long seq, string queue, string name, int version, string? waitId, DateTimeOffset? notBefore,
        CancellationToken ct, bool deadline = false) =>
        (await dispatcher.StageAsync(new WorkflowActivation(runId, seq, waitId, deadline) { Capability = WorkflowValues.Capability(name, version) }, tx,
            new DispatchOptions { Queue = queue, NotBefore = notBefore }, ct).ConfigureAwait(false)).JobId.Value;

    /// <summary>
    /// Makes the run ready with a new activation (a wake, an abandonment or a repair; <paramref name="bump"/> fences older jobs).
    /// A paused run is made ready without an activation, which resume stages (24 §13.1), unless <paramref name="force"/>
    /// (a latched abandon reason or the resume itself).
    /// </summary>
    async Task Ready(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, RunRef run, bool bump, CancellationToken ct, bool force = false)
    {
        var seq = bump ? run.Seq + 1 : run.Seq;
        if (run.Paused && run.AbandonReason is null && !force)
        {
            await Exec(conn, tx, """
                UPDATE runwick.wf_runs SET state = 'ready', activation_seq = @seq, owner_attempt = NULL, owner_job = NULL, activation_job = NULL,
                    revision = revision + 1, updated_at = now()
                WHERE run_id = @run
                """, ct, ("run", runId), ("seq", seq)).ConfigureAwait(false);
            return;
        }

        var job = await Stage(tx, runId, seq, run.Queue, run.Name, run.Version, null, null, ct).ConfigureAwait(false);
        await Exec(conn, tx, """
            UPDATE runwick.wf_runs SET state = 'ready', activation_seq = @seq, owner_attempt = NULL, owner_job = NULL, activation_job = @job,
                revision = revision + 1, updated_at = now()
            WHERE run_id = @run
            """, ct, ("run", runId), ("seq", seq), ("job", job)).ConfigureAwait(false);
    }

    /// <summary>Inserts a run with its first activation and, when it has a deadline, the deadline activation (24 §8).</summary>
    async Task InsertRun(NpgsqlConnection conn, NpgsqlTransaction tx, NewRun run, Guid? parentRun, string? parentWait, Guid? predecessor, int depth,
        CancellationToken ct, Guid? source = null, string? sourceKind = null, string? sourceStep = null)
    {
        var job = await Stage(tx, run.RunId, 1, run.Queue, run.Name, run.Version, null, null, ct).ConfigureAwait(false);
        var deadline = (await Rows(conn, tx, """
            INSERT INTO runwick.wf_runs (run_id, application, name, version, queue, business_id, state, revision, activation_seq, activation_job, input,
                created_at, updated_at, deadline_at, parent_run_id, parent_wait_id, predecessor_run_id, chain_depth, generation,
                source_run_id, source_kind, source_step_id, trace_parent)
            SELECT @run, @app, @name, @version, @queue, @business, 'ready', 1, 1, @job, @input, c.t, c.t, c.t + @timeout::interval,
                @parent::uuid, @parentWait::text, @predecessor::uuid, @depth, 1, @source::uuid, @sourceKind::text, @sourceStep::text, @trace::text
            FROM (SELECT clock_timestamp() AS t) AS c -- the store clock now, not the (possibly long) caller transaction's start
            RETURNING deadline_at
            """, r => Time(r, 0), ct, ("run", run.RunId), ("app", run.Application), ("name", run.Name), ("version", run.Version), ("queue", run.Queue),
            ("business", run.BusinessId), ("job", job), ("input", run.Input), ("timeout", run.Timeout), ("parent", parentRun), ("parentWait", parentWait),
            ("predecessor", predecessor), ("depth", depth), ("source", source), ("sourceKind", sourceKind), ("sourceStep", sourceStep),
            ("trace", run.TraceParent)).ConfigureAwait(false)).Single();
        await SaveAttributes(conn, tx, run.RunId, run.Attributes ?? new Dictionary<string, string>(), ct).ConfigureAwait(false);
        if (deadline is not null)
        {
            await Stage(tx, run.RunId, 0, run.Queue, run.Name, run.Version, null, deadline, ct, deadline: true).ConfigureAwait(false);
        }
    }

    public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct) => InTransaction((conn, tx) => Start(conn, tx, run, ct), ct);

    /// <summary>A start inside the caller's transaction (24 §14), in a savepoint so a refusal leaves that transaction as it was.</summary>
    public async Task<WorkflowStart> StartInTransactionAsync(NewRun run, NpgsqlTransaction tx, CancellationToken ct)
    {
        var conn = tx.Connection ?? throw new InvalidOperationException("The transaction is completed or has no connection.");
        await tx.SaveAsync("runwick_wf_start", ct).ConfigureAwait(false);
        try
        {
            await Gate(conn, tx, ct).ConfigureAwait(false); // before the binding is read or written: maintenance refuses an identical start too
            var start = await Start(conn, tx, run, ct).ConfigureAwait(false);
            await tx.ReleaseAsync("runwick_wf_start", ct).ConfigureAwait(false);
            return start;
        }
        catch
        {
            // Never the caller's token: a cancelled one would skip the rollback and leave a binding without its run (Npgsql checks it first).
            await tx.RollbackAsync("runwick_wf_start", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    async Task<WorkflowStart> Start(NpgsqlConnection conn, NpgsqlTransaction tx, NewRun run, CancellationToken ct)
    {
        if (run.CommandId is { } command && await Exec(conn, tx, """
            INSERT INTO runwick.wf_start_commands (application, command_id, name, business_id, input_digest, created_at)
            VALUES (@app, @command, @name, @business, @digest, now()) ON CONFLICT DO NOTHING
            """, ct, ("app", run.Application), ("command", command), ("name", run.Name), ("business", run.BusinessId), ("digest", run.InputDigest))
            .ConfigureAwait(false) == 0)
        {
            var (name, business, digest) = (await Rows(conn, tx, """
                SELECT name, business_id, input_digest FROM runwick.wf_start_commands WHERE application = @app AND command_id = @command
                """, r => (r.GetString(0), r.GetString(1), (byte[])r[2]), ct, ("app", run.Application), ("command", command)).ConfigureAwait(false)).Single();
            StartCommand.Check(run, name, business, digest);
        }

        var bound = await Exec(conn, tx, """
            INSERT INTO runwick.wf_bindings (application, name, business_id, run_id, input_digest, created_at)
            VALUES (@app, @name, @business, @run, @digest, now()) ON CONFLICT DO NOTHING
            """, ct, ("app", run.Application), ("name", run.Name), ("business", run.BusinessId), ("run", run.RunId), ("digest", run.InputDigest))
            .ConfigureAwait(false);
        if (bound == 0)
        {
            var (existing, digest) = (await Rows(conn, tx, """
                SELECT run_id, input_digest FROM runwick.wf_bindings WHERE application = @app AND name = @name AND business_id = @business
                """, r => (r.GetGuid(0), (byte[])r[1]), ct, ("app", run.Application), ("name", run.Name), ("business", run.BusinessId))
                .ConfigureAwait(false)).Single();
            return digest.AsSpan().SequenceEqual(run.InputDigest)
                ? new WorkflowStart(new WorkflowRunId(existing), false)
                : throw new WorkflowException(RunwickErrorCodes.WorkflowStartConflict,
                    $"Business ID '{run.BusinessId}' of workflow {run.Name} is bound to run {existing} with a different input.");
        }

        await InsertRun(conn, tx, run, null, null, null, 0, ct).ConfigureAwait(false);
        return new WorkflowStart(new WorkflowRunId(run.RunId), true);
    }

    /// <summary>
    /// Records that a wait was resolved outside an activation (a message, a child's outcome, a wake command): the next fresh claim reports
    /// it as one that woke the run, exactly once (24 §19.4), however often the run is paused, resumed or re-staged before that.
    /// </summary>
    static Task Woke(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, string waitId, CancellationToken ct) =>
        Exec(conn, tx, "UPDATE runwick.wf_runs SET woke_waits = CASE WHEN woke_waits IS NULL THEN @wait ELSE woke_waits || ',' || @wait END WHERE run_id = @run",
            ct, ("run", runId), ("wait", waitId));

    public Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
        Func<string, int, bool> supported, CancellationToken ct) => InTransaction<RunSnapshot?>(async (conn, tx) =>
    {
        var row = await Lock(conn, tx, runId, ct).ConfigureAwait(false);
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
        if (await Rows(conn, tx, LiveJob, r => 1, ct, ("app", row.Application), ("job", jobId), ("attempt", attemptId)).ConfigureAwait(false) is not [_])
        {
            return null;
        }

        // When the run became eligible (24 §19.4): a wake's store time (the ready transition's updated_at) or a timer's due time.
        var eligible = row.UpdatedAt;
        if (!retake && waitId is not null)
        {
            if (row.State != "waiting")
            {
                return null;
            }

            var fired = await Rows(conn, tx, """
                UPDATE runwick.wf_waits SET state = CASE WHEN kind IN ('sleep', 'retry') THEN 'resolved' ELSE 'timed_out' END, resolved_at = now()
                WHERE run_id = @run AND wait_id = @wait AND state = 'open'
                RETURNING coalesce(due_at, now())
                """, r => r.GetFieldValue<DateTimeOffset>(0), ct, ("run", runId), ("wait", waitId)).ConfigureAwait(false);
            if (fired.Count == 0)
            {
                return null;
            }

            eligible = fired[0];

            // A group that timed out retires its open members: later deliveries to them are refused (24 §7.2).
            await Exec(conn, tx, "UPDATE runwick.wf_waits SET state = 'retired', resolved_at = now() WHERE run_id = @run AND group_id = @wait AND state = 'open'",
                ct, ("run", runId), ("wait", waitId)).ConfigureAwait(false);
        }

        // A due whole-run deadline is latched here, before the snapshot: the activation runs the cleanup, never new effects (24 §8).
        var latch = row.AbandonReason is null && row.Due;
        if (latch && !row.Compensating) // a compensation's own waits stay open: it finishes first (EndCompensation retires the rest)
        {
            await RetireWaits(conn, tx, runId, ct).ConfigureAwait(false);
        }

        if (latch)
        {
            row = row with { AbandonReason = "timed_out" };
        }

        if (!supported(row.Name, row.Version))
        {
            throw new WorkflowException(RunwickErrorCodes.WorkflowVersionUnsupported,
                $"This worker has no handler for workflow {row.Name} version {row.Version}.");
        }

        if (row.Paused && row.AbandonReason is null && !retake)
        {
            // Paused (24 §13.1): the wake or due timer is held as a ready run without an activation; resume stages one. A timer that fired
            // is kept as a wait that woke the run, so the claim after resume reports it (24 §19.4).
            if (waitId is not null)
            {
                await Woke(conn, tx, runId, waitId, ct).ConfigureAwait(false);
            }

            await Exec(conn, tx, """
                UPDATE runwick.wf_runs SET state = 'ready', activation_job = NULL, owner_attempt = NULL, owner_job = NULL, revision = revision + 1,
                    updated_at = now()
                WHERE run_id = @run
                """, ct, ("run", runId)).ConfigureAwait(false);
            return null;
        }

        // A fresh claim takes the waits resolved outside an activation since the last one (24 §19.4); a retake leaves them for none.
        var woke = row.WokeWaits;
        await Exec(conn, tx, """
            UPDATE runwick.wf_runs SET state = 'running', owner_attempt = @attempt, owner_job = @job, revision = revision + 1, updated_at = now(),
                abandon_reason = CASE WHEN @latch THEN 'timed_out' ELSE abandon_reason END, woke_waits = CASE WHEN @retake THEN woke_waits END
            WHERE run_id = @run
            """, ct, ("run", runId), ("attempt", attemptId), ("job", jobId), ("latch", latch), ("retake", retake)).ConfigureAwait(false);
        var snapshot = await Load(conn, tx, runId, ct).ConfigureAwait(false);
        if (retake)
        {
            return snapshot;
        }

        var reason = waitId is not null ? "timer" : activationSeq == 1 ? "start" : "wake";
        await Exec(conn, tx, """
            INSERT INTO runwick.wf_activations (run_id, seq, eligible_at, claimed_at, reason, wait_id) VALUES (@run, @seq, @eligible, now(), @reason, @wait::text)
            ON CONFLICT DO NOTHING
            """, ct, ("run", runId), ("seq", activationSeq), ("eligible", eligible), ("reason", reason), ("wait", waitId)).ConfigureAwait(false);
        return snapshot with
        {
            Activation = new ActivationTiming(activationSeq, eligible, snapshot.LoadedAt, reason)
            {
                Woke = [.. (WorkflowValues.SplitDepends(woke) ?? []).Concat(waitId is null ? [] : [waitId]).Distinct(StringComparer.Ordinal)],
            },
        };
    }, ct);

    public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        return await Load(conn, tx, runId, ct).ConfigureAwait(false);
    }, ct);

    public Task<IReadOnlyDictionary<string, byte[]>> ReadValuesAsync(Guid runId, Guid attemptId, string source, IReadOnlyCollection<string> ids,
        CancellationToken ct) => InTransaction<IReadOnlyDictionary<string, byte[]>>(async (conn, tx) =>
    {
        // The owner reads (24 §2.2): the run row is shared-locked so no transition of another party moves it while the values are read, and
        // the job lease is checked after the lock, as the write fence does: an attempt whose lease expired reads nothing more.
        await Own(conn, tx, runId, attemptId, "FOR SHARE", ct).ConfigureAwait(false);

        var sql = source switch
        {
            "step" => "SELECT step_id, result FROM runwick.wf_steps WHERE run_id = @run AND step_id = ANY(@ids) AND result IS NOT NULL",
            "wait" => "SELECT wait_id, result FROM runwick.wf_waits WHERE run_id = @run AND wait_id = ANY(@ids) AND result IS NOT NULL",
            "message" => "SELECT consumed_by_wait, payload FROM runwick.wf_inbox WHERE run_id = @run AND consumed_by_wait = ANY(@ids)",
            _ => throw new ArgumentOutOfRangeException(nameof(source)),
        };
        return (await Rows(conn, tx, sql, r => (r.GetString(0), (byte[])r[1]), ct, ("run", runId), ("ids", ids.ToArray())).ConfigureAwait(false))
            .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
    }, ct);

    static async Task<RunSnapshot> Load(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, CancellationToken ct)
    {
        // The claim or load already holds the run lock. Send the seven bounded
        // metadata queries together; result payloads still use fenced read-ahead.
        using var cmd = Cmd(conn, tx, """
            SELECT name, version, input, abandon_reason, deadline_at, chain_depth, generation, application,
                   CASE WHEN compensation_state = 'requested' THEN compensation_steps END, created_at, queue, trace_parent, now()
            FROM runwick.wf_runs WHERE run_id = @run;
            SELECT step_id, ordinal, kind, name, key, occurrence, digest, state, CASE WHEN kind = 'patch' THEN result END, error_code, error_message,
                   attempts, generation, depends_on, result IS NOT NULL AND kind <> 'patch'
            FROM runwick.wf_steps WHERE run_id = @run;
            SELECT record_id, max((data->>'attempts')::integer) FROM runwick.wf_superseded WHERE run_id = @run AND record_kind = 'step' GROUP BY record_id;
            SELECT name, value FROM runwick.wf_attributes WHERE run_id = @run;
            SELECT step_id, max(attempt) FROM runwick.wf_step_attempts WHERE run_id = @run GROUP BY step_id;
            SELECT wait_id, kind, event_name, due_at, state, message_id, correlation_id, group_id, child_id, result IS NOT NULL, error_code, error_message,
                   created_at, resolved_at, depends_on, digest, replay_scope
            FROM runwick.wf_waits WHERE run_id = @run;
            SELECT seq, event_name, message_id, payload, consumed_by_wait, correlation_id, accepted_at FROM runwick.wf_inbox
            WHERE run_id = @run AND consumed_by_wait IS NULL ORDER BY seq
            """, ("run", runId));
        var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using var lifetime = reader.ConfigureAwait(false);
        async Task<List<T>> Next<T>(Func<NpgsqlDataReader, T> map)
        {
            if (!await reader.NextResultAsync(ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Incomplete workflow snapshot.");
            }

            var rows = new List<T>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(map(reader));
            }

            return rows;
        }

        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Missing locked workflow run.");
        }

        var name = reader.GetString(0);
        var version = reader.GetInt32(1);
        var input = (byte[])reader[2];
        var reason = Text(reader, 3);
        var deadline = Time(reader, 4);
        var depth = reader.GetInt32(5);
        var generation = reader.GetInt32(6);
        var app = reader.GetString(7);
        var compensation = await reader.IsDBNullAsync(8, ct).ConfigureAwait(false) ? null : await reader.GetFieldValueAsync<string[]>(8, ct).ConfigureAwait(false);
        var created = await reader.GetFieldValueAsync<DateTimeOffset>(9, ct).ConfigureAwait(false);
        var queue = reader.GetString(10);
        var trace = Text(reader, 11);
        var now = await reader.GetFieldValueAsync<DateTimeOffset>(12, ct).ConfigureAwait(false);
        var steps = await Next(r => new SavedStep(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), Text(r, 4), r.GetInt32(5), (byte[])r[6],
            r.GetString(7), r.IsDBNull(8) ? null : (byte[])r[8], Text(r, 9), Text(r, 10), r.GetInt32(11))
            { Generation = r.GetInt32(12), DependsOn = WorkflowValues.SplitDepends(Text(r, 13)), Deferred = r.GetBoolean(14) }).ConfigureAwait(false);
        var bases = await Next(r => (r.GetString(0), r.GetInt32(1))).ConfigureAwait(false);
        var attributes = await Next(r => (r.GetString(0), r.GetString(1))).ConfigureAwait(false);
        var attempts = await Next(r => (r.GetString(0), r.GetInt32(1))).ConfigureAwait(false);
        var waits = await Next(r => new WaitRecord(r.GetString(0), r.GetString(1), Text(r, 2), Time(r, 3), r.GetString(4), Text(r, 5), Text(r, 6), Text(r, 7),
            r.IsDBNull(8) ? null : r.GetGuid(8), null, Text(r, 10), Text(r, 11))
            {
                CreatedAt = r.GetFieldValue<DateTimeOffset>(12), ResolvedAt = Time(r, 13), DependsOn = WorkflowValues.SplitDepends(Text(r, 14)),
                Digest = r.IsDBNull(15) ? null : (byte[])r[15], ReplayScope = Text(r, 16), Deferred = r.GetBoolean(9),
            }).ConfigureAwait(false);
        var inbox = await Next(r => new InboxMessage(r.GetInt64(0), r.GetString(1), r.GetString(2), (byte[])r[3], Text(r, 4), Text(r, 5),
            r.GetFieldValue<DateTimeOffset>(6))).ConfigureAwait(false);
        return new RunSnapshot(runId, name, version, input, steps, attempts.ToDictionary(a => a.Item1, a => a.Item2, StringComparer.Ordinal), waits, inbox)
        {
            AbandonReason = reason,
            DeadlineAt = deadline,
            ChainDepth = depth,
            Generation = generation,
            Application = app,
            AttemptBase = bases.ToDictionary(b => b.Item1, b => b.Item2, StringComparer.Ordinal),
            Attributes = attributes.ToDictionary(a => a.Item1, a => a.Item2, StringComparer.Ordinal),
            Compensation = compensation?.Select(id => steps.Single(st => st.StepId == id && st.Kind == "step")).ToList(),
            CreatedAt = created,
            Queue = queue,
            TraceParent = trace,
            LoadedAt = now,
        };
    }

    /// <summary>The ownership fence (24 §2.3): locks the run row and checks this attempt still owns it and still holds its job's lease.</summary>
    /// <remarks>
    /// The run lock is taken first and the job lease checked after it in a statement of its own (as the claim does): a predicate
    /// evaluated before waiting for the lock could have seen a lease that expired while this attempt waited.
    /// </remarks>
    static async Task<RunRef> Fence(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, Guid attemptId, CancellationToken ct,
        StepCheckpoint? checkpoint = null)
    {
        var owner = await LockOwner(conn, tx, runId, attemptId, "FOR UPDATE", ct).ConfigureAwait(false);
        // The second statement has a post-lock snapshot. Check the live job as
        // part of the revision write, never as a predicate of the locking read.
        // Advance the attribute watermark even for an empty checkpoint snapshot.
        var advance = checkpoint is not null && (owner.AttributeSeq is null || owner.AttributeSeq <= checkpoint.AttributeSeq);
        var attributes = advance ? ", attr_attempt = @attempt, attr_seq = @seq" : "";
        var rows = await Rows(conn, tx, $"""
            UPDATE runwick.wf_runs SET revision = revision + 1, updated_at = now(){attributes}
            WHERE run_id = @run AND EXISTS ({LiveJob}) RETURNING {RunRefColumns}
            """, ReadRef, ct, ("run", runId), ("app", owner.App), ("job", owner.Job), ("attempt", attemptId),
            ("seq", checkpoint?.AttributeSeq ?? 0L)).ConfigureAwait(false);
        if (rows is not [var run])
        {
            throw LostOwnership(runId, attemptId);
        }

        if (advance)
        {
            await SaveAttributes(conn, tx, runId, checkpoint!.Attributes, ct).ConfigureAwait(false);
        }

        return run;
    }

    static WorkflowException LostOwnership(Guid runId, Guid attemptId) =>
        new(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attemptId} no longer owns workflow run {runId}.");

    static async Task<(string App, Guid Job, long? AttributeSeq)> LockOwner(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid runId, Guid attemptId, string lockClause, CancellationToken ct)
    {
        var locked = await Rows(conn, tx, $"""
            SELECT application, owner_job, CASE WHEN attr_attempt = @attempt THEN attr_seq END
            FROM runwick.wf_runs WHERE run_id = @run AND owner_attempt = @attempt AND state = 'running' {lockClause}
            """, r => (r.GetString(0), r.GetGuid(1), r.IsDBNull(2) ? (long?)null : r.GetInt64(2)), ct,
            ("run", runId), ("attempt", attemptId)).ConfigureAwait(false);
        return locked is [var owner] ? owner : throw LostOwnership(runId, attemptId);
    }

    /// <summary>
    /// Locks the run row (<paramref name="lockClause"/>) and checks this attempt still owns it and its job's lease, else throws
    /// <c>workflow_ownership_lost</c>: the check of the write fence, of the owner's value reads and of a commit verification (24 §2.3).
    /// </summary>
    static async Task Own(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, Guid attemptId, string lockClause, CancellationToken ct)
    {
        var owner = await LockOwner(conn, tx, runId, attemptId, lockClause, ct).ConfigureAwait(false);
        if (await Rows(conn, tx, LiveJob, r => 1, ct, ("app", owner.App), ("job", owner.Job), ("attempt", attemptId)).ConfigureAwait(false) is not [_])
        {
            throw LostOwnership(runId, attemptId);
        }
    }

    static async Task SaveAttributes(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, IReadOnlyDictionary<string, string> attributes, CancellationToken ct)
    {
        foreach (var (name, value) in attributes)
        {
            await Exec(conn, tx, """
                INSERT INTO runwick.wf_attributes (run_id, name, value) VALUES (@run, @name, @value)
                ON CONFLICT (run_id, name) DO UPDATE SET value = EXCLUDED.value
                """, ct, ("run", runId), ("name", name), ("value", value)).ConfigureAwait(false);
        }
    }

    public async Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
        IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null, long attributeSeq = 0)
    {
        var checkpoint = new StepCheckpoint(runId, attemptId, stepId, step, attempts, attributes) { AttributeSeq = attributeSeq };
        var committing = false;
        try
        {
            await InTransaction(async (conn, tx) =>
            {
                await SaveCheckpoint(conn, tx, checkpoint, retry, ct).ConfigureAwait(false);
                committing = true;
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (Exception unknown) when (committing && unknown is not PostgresException && !ct.IsCancellationRequested)
        {
            // The producer permit and broken connection have been released. The original
            // transaction held the run lock until commit, so the fenced read below is final.
            try
            {
                await InTransaction(async (conn, tx) =>
                {
                    await Own(conn, tx, runId, attemptId, "FOR UPDATE", ct).ConfigureAwait(false);
                    if (!await CheckpointSaved(conn, tx, checkpoint, retry, ct).ConfigureAwait(false))
                    {
                        await SaveCheckpoint(conn, tx, checkpoint, retry, ct).ConfigureAwait(false);
                    }

                    return true;
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not WorkflowException { Code: RunwickErrorCodes.WorkflowOwnershipLost }
                && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                // Never turn an unresolved save into a handler failure on the last execution.
                throw new StoreOutcomeUnknownException("commit_outcome_unknown", attemptId, "WorkflowStep", unknown);
            }
        }
    }

    static async Task SaveCheckpoint(NpgsqlConnection conn, NpgsqlTransaction tx, StepCheckpoint c, WaitRecord? retry, CancellationToken ct)
    {
        var run = await SaveStep(conn, tx, c, ct).ConfigureAwait(false);
        if (retry is not null)
        {
            // The parked retry's due time, with its tries (24 §2.5); the park stages its timer.
            await Exec(conn, tx, """
                INSERT INTO runwick.wf_waits (run_id, wait_id, kind, due_at, state, created_at, resolved_at, depends_on, digest)
                VALUES (@run, @wait, 'retry', @due, CASE WHEN @retire THEN 'retired' ELSE 'open' END, now(),
                    CASE WHEN @retire THEN now() END, @depends::text, @digest::bytea) ON CONFLICT DO NOTHING
                """, ct, ("run", c.RunId), ("wait", retry.WaitId), ("due", retry.DueAt!.Value), ("depends", WorkflowValues.JoinDepends(retry.DependsOn)),
                ("digest", retry.Digest), ("retire", WorkflowContext.RetireHandlerRetry(retry, run.AbandonReason)))
                .ConfigureAwait(false);
        }
    }

    static async Task<bool> CheckpointSaved(NpgsqlConnection conn, NpgsqlTransaction tx, StepCheckpoint c, WaitRecord? retry, CancellationToken ct)
    {
        if (c.Step is null && c.Attempts.Count == 0 && retry is null)
        {
            throw new InvalidOperationException("The checkpoint holds nothing that identifies it.");
        }

        if (c.Step is { } step && await Rows(conn, tx, """
            SELECT 1 FROM runwick.wf_steps WHERE run_id = @run AND step_id = @step AND state = @state AND attempts = @attempts
              AND result IS NOT DISTINCT FROM @result::bytea AND error_code IS NOT DISTINCT FROM @code::text
              AND error_message IS NOT DISTINCT FROM @message::text
            """, r => 1, ct, ("run", c.RunId), ("step", c.StepId), ("state", step.State), ("attempts", step.Attempts),
            ("result", step.Result), ("code", step.ErrorCode), ("message", step.ErrorMessage)).ConfigureAwait(false) is not [_])
        {
            return false;
        }

        foreach (var a in c.Attempts)
        {
            if (await Rows(conn, tx, """
                SELECT 1 FROM runwick.wf_step_attempts WHERE run_id = @run AND step_id = @step AND attempt = @attempt
                  AND started_at = @started AND ended_at = @ended AND outcome = @outcome
                """, r => 1, ct, ("run", c.RunId), ("step", c.StepId), ("attempt", a.Attempt), ("started", a.StartedAt),
                ("ended", a.EndedAt), ("outcome", a.Outcome)).ConfigureAwait(false) is not [_])
            {
                return false;
            }
        }

        return retry is null || await Rows(conn, tx,
            "SELECT 1 FROM runwick.wf_waits WHERE run_id = @run AND wait_id = @wait AND kind = 'retry' AND due_at = @due",
            r => 1, ct, ("run", c.RunId), ("wait", retry.WaitId), ("due", retry.DueAt!.Value)).ConfigureAwait(false) is [_];
    }

    public Task RetirePendingAsync(Guid runId, Guid attemptId, string stepId, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        await Exec(conn, tx, "DELETE FROM runwick.wf_steps WHERE run_id = @run AND step_id = @step AND state = 'pending'", ct, ("run", runId), ("step", stepId))
            .ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>
    /// A step and its attempt rows, fenced; also the checkpoint of a caller-transaction step (24 §15.3), which is
    /// <paramref name="exclusive"/>: a step row that already exists refuses it, so the user's rows roll back with it.
    /// </summary>
    static async Task<RunRef> SaveStep(NpgsqlConnection conn, NpgsqlTransaction tx, StepCheckpoint c, CancellationToken ct, bool exclusive = false)
    {
        var (runId, stepId, step, attempts) = (c.RunId, c.StepId, c.Step, c.Attempts);
        var run = await Fence(conn, tx, runId, c.AttemptId, ct, c).ConfigureAwait(false);
        if (step is not null)
        {
            var inserted = await Exec(conn, tx, """
                INSERT INTO runwick.wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, error_code,
                    error_message, attempts, generation, created_at, completed_at, result_type, depends_on)
                VALUES (@run, @step, @ordinal, @kind, @name, @key, @occurrence, @digest, @state, @result, @code, @message, @attempts, @generation,
                    coalesce(@created::timestamptz, now()), now(), @type::text, @depends::text)
                ON CONFLICT (run_id, step_id) DO UPDATE SET state = EXCLUDED.state, result = EXCLUDED.result, error_code = EXCLUDED.error_code,
                    error_message = EXCLUDED.error_message, attempts = EXCLUDED.attempts, completed_at = now()
                WHERE runwick.wf_steps.state = 'pending'
                """, ct, ("run", runId), ("step", stepId), ("ordinal", step.Ordinal), ("kind", step.Kind), ("name", step.Name), ("key", step.Key),
                ("occurrence", step.Occurrence), ("digest", step.Digest), ("state", step.State),
                ("result", step.Result), ("type", step.ResultType), ("depends", WorkflowValues.JoinDepends(step.DependsOn)),
                ("code", step.ErrorCode), ("message", step.ErrorMessage), ("attempts", step.Attempts), ("generation", run.Generation),
                ("created", attempts.Count > 0 ? attempts[0].StartedAt : null)).ConfigureAwait(false);
            if (exclusive && inserted != 1)
            {
                throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Step {stepId} of workflow run {runId} was already saved by another attempt.");
            }
        }

        foreach (var a in attempts)
        {
            await Exec(conn, tx, """
                INSERT INTO runwick.wf_step_attempts (run_id, step_id, attempt, started_at, ended_at, outcome, error_code, usage)
                VALUES (@run, @step, @attempt, @started, @ended, @outcome, @code, @usage::text) ON CONFLICT DO NOTHING
                """, ct, ("run", runId), ("step", stepId), ("attempt", a.Attempt), ("started", a.StartedAt), ("ended", a.EndedAt),
                ("outcome", a.Outcome), ("code", a.ErrorCode), ("usage", a.Usage is { } u ? Worker.ResourceUsageJson.Write(u) : null)).ConfigureAwait(false);
        }

        return run;
    }

    /// <summary>Writes a closed wait (inserting it, or closing it while open) and consumes its inbox message.</summary>
    static Task<int> ResolveWait(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, WaitRecord wait, CancellationToken ct) =>
        Exec(conn, tx, """
            WITH w AS (
                INSERT INTO runwick.wf_waits (run_id, wait_id, kind, event_name, due_at, state, message_id, correlation_id, group_id, created_at, resolved_at,
                    depends_on, digest, replay_scope)
                VALUES (@run, @wait, @kind, @event, @due::timestamptz, @state, @message, @correlation::text, @group::text, now(), now(), @depends::text,
                    @digest::bytea, @scope::text)
                ON CONFLICT (run_id, wait_id) DO UPDATE SET state = EXCLUDED.state, message_id = EXCLUDED.message_id, resolved_at = now()
                WHERE runwick.wf_waits.state = 'open')
            UPDATE runwick.wf_inbox SET consumed_by_wait = @wait WHERE run_id = @run AND seq = @seq AND consumed_by_wait IS NULL
            """, ct, ("run", runId), ("wait", wait.WaitId), ("kind", wait.Kind), ("event", wait.EventName), ("due", wait.DueAt), ("state", wait.State),
            ("message", wait.MessageId), ("correlation", wait.CorrelationId), ("group", wait.GroupId), ("seq", wait.Seq ?? -1L),
            ("depends", WorkflowValues.JoinDepends(wait.DependsOn)), ("digest", wait.Digest), ("scope", wait.ReplayScope));

    public Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        foreach (var wait in waits)
        {
            await ResolveWait(conn, tx, runId, wait, ct).ConfigureAwait(false);
        }

        return true;
    }, ct);

    public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false) => InTransaction(async (conn, tx) =>
    {
        var run = await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        if (!cleanup && (run.AbandonReason is not null || await LatchIfDue(conn, tx, runId, run, ct).ConfigureAwait(false)))
        {
            return false; // abandoned (or due) while running: the activation reloads and runs the cleanup instead of parking (24 §8)
        }

        await SaveAttributes(conn, tx, runId, attributes, ct).ConfigureAwait(false);

        // Answered while the run was running (24 §2.2): a wait closed by a finished child, or a message for an open address.
        // Nothing is parked; the activation calls the handler again, where the wait replays.
        var open = waits.Where(w => w.State == "open").ToList();
        if (await Rows(conn, tx, "SELECT 1 FROM runwick.wf_waits WHERE run_id = @run AND wait_id = ANY(@ids) AND state <> 'open' LIMIT 1",
            r => 1, ct, ("run", runId), ("ids", open.Select(w => w.WaitId).ToArray())).ConfigureAwait(false) is [_])
        {
            return false;
        }

        var consuming = waits.Where(w => w.Seq is not null).Select(w => w.Seq!.Value).ToArray();
        foreach (var wait in open.Where(w => w.Kind is "event" or "read" or "member"))
        {
            if (await Rows(conn, tx, """
                SELECT 1 FROM runwick.wf_inbox
                WHERE run_id = @run AND event_name = @event AND correlation_id IS NOT DISTINCT FROM @correlation::text AND consumed_by_wait IS NULL
                  AND seq <> ALL(@consuming) AND (@due::timestamptz IS NULL OR accepted_at < @due::timestamptz)
                LIMIT 1
                """, r => 1, ct, ("run", runId), ("event", wait.EventName), ("correlation", wait.CorrelationId), ("consuming", consuming),
                ("due", wait.DueAt)).ConfigureAwait(false) is [_])
            {
                return false;
            }
        }

        foreach (var wait in waits)
        {
            if (wait.State != "open")
            {
                await ResolveWait(conn, tx, runId, wait, ct).ConfigureAwait(false); // an all-group member matched before the park
                continue;
            }

            var inserted = await Exec(conn, tx, """
                INSERT INTO runwick.wf_waits (run_id, wait_id, kind, event_name, due_at, state, correlation_id, group_id, created_at, event_type, depends_on,
                    digest, replay_scope)
                VALUES (@run, @wait, @kind, @event, @due::timestamptz, 'open', @correlation::text, @group::text, now(), @type::text, @depends::text,
                    @digest::bytea, @scope::text)
                ON CONFLICT DO NOTHING
                """, ct, ("run", runId), ("wait", wait.WaitId), ("kind", wait.Kind), ("event", wait.EventName), ("due", wait.DueAt),
                ("correlation", wait.CorrelationId), ("group", wait.GroupId), ("type", wait.EventType),
                ("depends", WorkflowValues.JoinDepends(wait.DependsOn)), ("digest", wait.Digest), ("scope", wait.ReplayScope)).ConfigureAwait(false);
            if (inserted == 0 || wait.Child is null)
            {
                continue;
            }

            // The child is created with its link in this transaction (24 §9): exactly one child per wait.
            Guid child;
            if (wait.Child is NewRun childRun)
            {
                await Exec(conn, tx, """
                    INSERT INTO runwick.wf_bindings (application, name, business_id, run_id, input_digest, created_at)
                    VALUES (@app, @name, @business, @run, @digest, now())
                    """, ct, ("app", childRun.Application), ("name", childRun.Name), ("business", childRun.BusinessId), ("run", childRun.RunId),
                    ("digest", childRun.InputDigest)).ConfigureAwait(false);
                await InsertRun(conn, tx, childRun, runId, wait.WaitId, null, 0, ct).ConfigureAwait(false);
                child = childRun.RunId;
            }
            else
            {
                child = (await dispatcher.StageAsync((IQueueJob)wait.Child, tx, null, ct).ConfigureAwait(false)).JobId.Value;
                await Exec(conn, tx, """
                    INSERT INTO runwick.wf_child_jobs (application, job_id, run_id, wait_id, created_at) VALUES (@app, @job, @run, @wait, now())
                    """, ct, ("app", run.Application), ("job", child), ("run", runId), ("wait", wait.WaitId)).ConfigureAwait(false);
            }

            await Exec(conn, tx, "UPDATE runwick.wf_waits SET child_id = @child WHERE run_id = @run AND wait_id = @wait",
                ct, ("run", runId), ("wait", wait.WaitId), ("child", child)).ConfigureAwait(false);
        }

        await Exec(conn, tx, """
            UPDATE runwick.wf_runs SET state = 'waiting', activation_seq = activation_seq + 1, owner_attempt = NULL, owner_job = NULL
            WHERE run_id = @run
            """, ct, ("run", runId)).ConfigureAwait(false);
        foreach (var wait in open.Where(w => w.DueAt is not null && w.Kind != "member"))
        {
            await StageTimer(conn, tx, runId, run.Seq + 1, run, wait.WaitId, wait.DueAt!.Value, ct).ConfigureAwait(false);
        }

        await Complete(attemptScope, tx, ct).ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>Stages a wait's timer activation and records its job on the wait, so recovery can tell a lost timer (24 §11).</summary>
    async Task StageTimer(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, long seq, RunRef run, string waitId, DateTimeOffset due,
        CancellationToken ct)
    {
        var job = await Stage(tx, runId, seq, run.Queue, run.Name, run.Version, waitId, due, ct).ConfigureAwait(false);
        await Exec(conn, tx, "UPDATE runwick.wf_waits SET timer_job = @job WHERE run_id = @run AND wait_id = @wait", ct,
            ("run", runId), ("wait", waitId), ("job", job)).ConfigureAwait(false);
    }

    /// <summary>
    /// Retires every open wait when a run is abandoned (24 §8): its normal waits never answer again, so a later message reaches only
    /// the cleanup's own waits, and their timers end as no-ops.
    /// </summary>
    static Task<int> RetireWaits(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, CancellationToken ct) =>
        Exec(conn, tx, "UPDATE runwick.wf_waits SET state = 'retired', resolved_at = now() WHERE run_id = @run AND state = 'open'", ct, ("run", runId));

    static Task Complete(IServiceProvider attemptScope, NpgsqlTransaction tx, CancellationToken ct) =>
        ((IPostgresJobCompletion)attemptScope.GetService(typeof(IPostgresJobCompletion))!).CompleteInTransactionAsync(tx, ct);

    /// <summary>Answers a parent's child wait and wakes the parent when it is parked (24 §9). Locks the parent after the child.</summary>
    async Task AnswerParent(NpgsqlConnection conn, NpgsqlTransaction tx, Guid parentRun, string waitId, byte[]? result, string? code, string? message,
        CancellationToken ct)
    {
        if (await Lock(conn, tx, parentRun, ct).ConfigureAwait(false) is not { } parent)
        {
            return;
        }

        var answered = await Exec(conn, tx, """
            UPDATE runwick.wf_waits SET state = 'resolved', result = @result, error_code = @code::text, error_message = @message::text, resolved_at = now()
            WHERE run_id = @run AND wait_id = @wait AND state = 'open'
            """, ct, ("run", parentRun), ("wait", waitId), ("result", result), ("code", code), ("message", message)).ConfigureAwait(false);
        if (answered == 1)
        {
            await Woke(conn, tx, parentRun, waitId, ct).ConfigureAwait(false);
        }

        if (answered == 1 && parent.State == "waiting")
        {
            await Ready(conn, tx, parentRun, parent, bump: false, ct).ConfigureAwait(false);
        }
    }

    public Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
        IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct,
        string? cleanupState = null, string? cleanupError = null) => InTransaction(async (conn, tx) =>
    {
        var run = await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        if (await LatchIfDue(conn, tx, runId, run, ct).ConfigureAwait(false))
        {
            return false; // a due deadline wins over a result that arrives after it (24 §8)
        }

        if (run.AbandonReason is not null && state != run.AbandonReason)
        {
            // Cancelled or timed out meanwhile: a late result cannot replace the reason (24 §8). The caller runs the cleanup.
            return false;
        }

        using (var cmd = Cmd(conn, tx, """
            UPDATE runwick.wf_runs SET state = @state, result = @result, error_code = @code, error_message = @message, owner_attempt = NULL,
                owner_job = NULL, completed_at = CASE WHEN @state <> 'needs_attention' THEN now() END,
                cleanup_state = @cleanup::text, cleanup_error = @cleanupError::text
            WHERE run_id = @run
            """, ("run", runId), ("state", state), ("result", result), ("code", errorCode), ("message", errorMessage),
            ("cleanup", cleanupState), ("cleanupError", cleanupError)))
        {
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await SaveAttributes(conn, tx, runId, attributes, ct).ConfigureAwait(false);
        if (Terminal(state) && run.ParentRun is { } parent)
        {
            await AnswerParent(conn, tx, parent, run.ParentWait!, state == "completed" ? result : null,
                state == "completed" ? null : errorCode, state == "completed" ? null : $"Child run {runId} ended {state}: {errorMessage}", ct).ConfigureAwait(false);
        }

        await Complete(attemptScope, tx, ct).ConfigureAwait(false);
        return true;
    }, ct);

    public Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        var run = await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        if (run.AbandonReason is not null || await LatchIfDue(conn, tx, runId, run, ct).ConfigureAwait(false))
        {
            return false;
        }

        // The successor keeps the business ID and the parent link; the binding moves; unconsumed messages move once, in order.
        var successor = next with { BusinessId = run.BusinessId };
        await InsertRun(conn, tx, successor, run.ParentRun, run.ParentWait, runId, run.ChainDepth + 1, ct).ConfigureAwait(false);
        await Exec(conn, tx, "UPDATE runwick.wf_bindings SET run_id = @next WHERE application = @app AND name = @name AND run_id = @run",
            ct, ("app", run.Application), ("name", run.Name), ("run", runId), ("next", successor.RunId)).ConfigureAwait(false);
        await Exec(conn, tx, """
            INSERT INTO runwick.wf_inbox (run_id, seq, message_id, event_name, correlation_id, payload, accepted_at)
            SELECT @next, row_number() OVER (ORDER BY seq), message_id, event_name, correlation_id, payload, accepted_at
            FROM runwick.wf_inbox WHERE run_id = @run AND consumed_by_wait IS NULL
            """, ct, ("run", runId), ("next", successor.RunId)).ConfigureAwait(false);
        await Exec(conn, tx, "UPDATE runwick.wf_inbox SET consumed_by_wait = 'continued' WHERE run_id = @run AND consumed_by_wait IS NULL",
            ct, ("run", runId)).ConfigureAwait(false);
        await SaveAttributes(conn, tx, runId, attributes, ct).ConfigureAwait(false);
        await Exec(conn, tx, "INSERT INTO runwick.wf_attributes (run_id, name, value) SELECT @next, name, value FROM runwick.wf_attributes WHERE run_id = @run",
            ct, ("run", runId), ("next", successor.RunId)).ConfigureAwait(false);
        await Exec(conn, tx, """
            UPDATE runwick.wf_runs SET state = 'continued', successor_run_id = @next, owner_attempt = NULL, owner_job = NULL, completed_at = now()
            WHERE run_id = @run
            """, ct, ("run", runId), ("next", successor.RunId)).ConfigureAwait(false);
        await Complete(attemptScope, tx, ct).ConfigureAwait(false);
        return true;
    }, ct);

    public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload, CancellationToken ct,
        string? waitId = null, long? expectedRevision = null, Func<string, bool>? accepts = null) =>
        InTransaction<SignalDisposition?>(async (conn, tx) =>
    {
        if (await Lock(conn, tx, runId, ct).ConfigureAwait(false) is not { } run)
        {
            return null;
        }

        // A message ID is a duplicate across the whole continuation chain (24 §9): every member keeps the business ID, and a
        // consumed message stays in its member's inbox, so a resend after a lost reply is not delivered to the successor again.
        // Checked first, so the resend of a stored message gets the same answer after its run closed.
        if (await Rows(conn, tx, """
            SELECT 1 FROM runwick.wf_inbox
            WHERE message_id = @message AND run_id IN (SELECT run_id FROM runwick.wf_runs WHERE application = @app AND name = @name AND business_id = @business)
            LIMIT 1
            """, r => 1, ct, ("message", messageId), ("app", run.Application), ("name", run.Name), ("business", run.BusinessId)).ConfigureAwait(false) is [_])
        {
            return SignalDisposition.Duplicate;
        }

        if (Closed(run))
        {
            return SignalDisposition.RunClosed;
        }

        // Bound to a wait (24 §17.4): under the run lock, the run is waiting (only then is the named wait resolved here; a buffered message
        // keeps no binding), at the revision the caller saw, and that wait is open at this address.
        if (waitId is not null && (run.State != "waiting" || (expectedRevision is { } rev && rev != run.Revision) || await Rows(conn, tx, """
            SELECT 1 FROM runwick.wf_waits
            WHERE run_id = @run AND wait_id = @wait AND state = 'open' AND kind IN ('event', 'read', 'member') AND event_name = @event
              AND correlation_id IS NOT DISTINCT FROM @correlation::text AND (due_at IS NULL OR due_at > @now)
            """, r => 1, ct, ("run", runId), ("wait", waitId), ("event", eventName), ("correlation", correlationId), ("now", run.Now)).ConfigureAwait(false) is []))
        {
            throw new WorkflowException(IWorkflowStore.StaleWait, "The wait is no longer open at that address, or the run is not waiting.");
        }

        // A closed group member or correlated wait retires its address unless a new wait reopened it (24 §7.3).
        var (open, retired, pending) = (await Rows(conn, tx, """
            SELECT coalesce(bool_or(state = 'open'), false), coalesce(bool_or(state <> 'open' AND (kind = 'member' OR correlation_id IS NOT NULL)), false),
                   (SELECT count(*) FROM runwick.wf_inbox WHERE run_id = @run AND consumed_by_wait IS NULL)
            FROM runwick.wf_waits
            WHERE run_id = @run AND kind IN ('event', 'read', 'member') AND event_name = @event AND correlation_id IS NOT DISTINCT FROM @correlation::text
            """, r => (r.GetBoolean(0), r.GetBoolean(1), r.GetInt64(2)), ct, ("run", runId), ("event", eventName), ("correlation", correlationId)).ConfigureAwait(false)).Single();
        if (retired && !open)
        {
            return SignalDisposition.Retired;
        }

        // The oldest open wait for the address that is not yet due; at the cutoff instant the timeout wins. Its contract is checked here.
        var wait = (await Rows(conn, tx, """
            SELECT wait_id, kind, group_id, event_type FROM runwick.wf_waits
            WHERE run_id = @run AND state = 'open' AND kind IN ('event', 'read', 'member') AND event_name = @event
              AND correlation_id IS NOT DISTINCT FROM @correlation::text AND (due_at IS NULL OR due_at > @now) AND (@wait::text IS NULL OR wait_id = @wait::text)
            ORDER BY created_at, wait_id LIMIT 1
            """, r => (Id: r.GetString(0), Kind: r.GetString(1), Group: Text(r, 2), Type: Text(r, 3)), ct, ("run", runId), ("event", eventName),
            ("correlation", correlationId), ("now", run.Now), ("wait", waitId)).ConfigureAwait(false)).SingleOrDefault();
        if (accepts is not null && wait.Type is { } type && !accepts(type))
        {
            throw new WorkflowException(IWorkflowStore.SignalTypeMismatch, $"The payload does not bind to the declared type of event '{eventName}'.");
        }

        if ((run.State != "waiting" || wait.Id is null) && pending >= WorkflowValues.MaxPendingSignals)
        {
            return SignalDisposition.InboxFull;
        }

        var seq = (await Rows(conn, tx, """
            INSERT INTO runwick.wf_inbox (run_id, seq, message_id, event_name, correlation_id, payload, accepted_at)
            SELECT @run, coalesce(max(seq), 0) + 1, @message, @event, @correlation::text, @payload, @now FROM runwick.wf_inbox WHERE run_id = @run
            ON CONFLICT (run_id, message_id) DO NOTHING
            RETURNING seq
            """, r => r.GetInt64(0), ct, ("run", runId), ("message", messageId), ("event", eventName), ("correlation", correlationId), ("payload", payload),
            ("now", run.Now))
            .ConfigureAwait(false)).Cast<long?>().SingleOrDefault();
        if (seq is null)
        {
            return SignalDisposition.Duplicate;
        }

        if (run.State != "waiting" || wait.Id is null)
        {
            return SignalDisposition.Accepted; // a running owner consumes it before it parks; a ready run reads it on replay
        }

        await ResolveWait(conn, tx, runId, new WaitRecord(wait.Id, wait.Kind, eventName, null, "resolved", messageId, correlationId, wait.Group, Seq: seq),
            ct).ConfigureAwait(false);
        if (wait.Group is { } group)
        {
            // Any resolves on its first member and retires the rest; all resolves only when no member is open (no partial wake).
            var resolved = await Exec(conn, tx, """
                UPDATE runwick.wf_waits AS g SET state = 'resolved', resolved_at = now()
                WHERE g.run_id = @run AND g.wait_id = @group AND g.state = 'open'
                  AND (g.kind = 'any' OR NOT EXISTS (
                      SELECT 1 FROM runwick.wf_waits AS m WHERE m.run_id = @run AND m.group_id = @group AND m.state = 'open'))
                """, ct, ("run", runId), ("group", group)).ConfigureAwait(false);
            if (resolved == 0)
            {
                return SignalDisposition.Accepted;
            }

            await Exec(conn, tx, "UPDATE runwick.wf_waits SET state = 'retired', resolved_at = now() WHERE run_id = @run AND group_id = @group AND state = 'open'",
                ct, ("run", runId), ("group", group)).ConfigureAwait(false);
        }

        await Woke(conn, tx, runId, wait.Group ?? wait.Id, ct).ConfigureAwait(false);

        await Ready(conn, tx, runId, run, bump: false, ct).ConfigureAwait(false);
        return SignalDisposition.Accepted;
    }, ct);

    public Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct) => InTransaction<bool?>(async (conn, tx) =>
    {
        if (await Lock(conn, tx, runId, ct).ConfigureAwait(false) is not { } run)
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

        await Abandon(conn, tx, runId, run, reason, ct).ConfigureAwait(false);
        return true;
    }, ct);

    /// <summary>Latches <c>timed_out</c> when the store clock has passed the deadline and no reason is latched yet.</summary>
    async Task<bool> LatchIfDue(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, RunRef run, CancellationToken ct)
    {
        if (run.AbandonReason is not null || !run.Due)
        {
            return false;
        }

        await Abandon(conn, tx, runId, run, "timed_out", ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Latches the reason; a parked run is woken for its cleanup, a running owner finds it when it polls.</summary>
    async Task Abandon(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, RunRef run, string reason, CancellationToken ct)
    {
        await Exec(conn, tx, "UPDATE runwick.wf_runs SET abandon_reason = @reason, revision = revision + 1, updated_at = now() WHERE run_id = @run",
            ct, ("run", runId), ("reason", reason)).ConfigureAwait(false);
        if (!run.Compensating)
        {
            await RetireWaits(conn, tx, runId, ct).ConfigureAwait(false); // during a compensation EndCompensation retires them (24 §8, §13.5)
        }

        if (run.State is "waiting" or "needs_attention" || (run.State == "ready" && run.Paused))
        {
            await Ready(conn, tx, runId, run, bump: run.State != "waiting", ct, force: true).ConfigureAwait(false); // only park already advanced the sequence
        }
    }

    public Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        if (await Lock(conn, tx, runId, ct).ConfigureAwait(false) is not { State: "running" } run)
        {
            return null;
        }

        if (run.AbandonReason is null && run.Due)
        {
            await Abandon(conn, tx, runId, run, "timed_out", ct).ConfigureAwait(false);
            return "timed_out";
        }

        return run.AbandonReason;
    }, ct);

    // Each cursor walks one sweep up to the end key captured when the sweep began, so keys created during a sweep wait for the next
    // one instead of extending this one forever (24 §11).
    Guid _sweep, _kids;

    Guid? _sweepEnd, _kidsEnd;

    (DateTimeOffset At, Guid Run, string Wait, DateTimeOffset End)? _timers;

    static bool JobEnded(string? state) => state is null or "succeeded" or "failed" or "cancelled";

    /// <summary>
    /// One bounded recovery pass (24 §11). Every read is one indexed page from its own cursor (child links by job ID, active runs by
    /// run ID, overdue timers by due time) or the due-deadline index, so the pass never walks finished history; each repair rechecks
    /// its condition under the run lock.
    /// </summary>
    public async Task<int> RepairAsync(int page, CancellationToken ct)
    {
        var repaired = 0;

        // Child job links (24 §9): a finished or missing job's outcome goes to the parent once; the link is consumed with the delivery.
        var kids = _kids;
        if (kids == Guid.Empty)
        {
            _kidsEnd = await InTransaction(async (conn, tx) => (await Rows(conn, tx,
                "SELECT job_id FROM runwick.wf_child_jobs WHERE application = @app ORDER BY job_id DESC LIMIT 1", r => r.GetGuid(0), ct, ("app", App))
                .ConfigureAwait(false)).Cast<Guid?>().SingleOrDefault(), ct).ConfigureAwait(false);
        }

        var links = _kidsEnd is not { } kidsEnd ? [] : await InTransaction((conn, tx) => Rows(conn, tx, """
            SELECT c.job_id, c.run_id, c.wait_id, j.state
            FROM (SELECT job_id, run_id, wait_id FROM runwick.wf_child_jobs WHERE application = @app AND job_id > @cursor AND job_id <= @end
                  ORDER BY job_id LIMIT @page) AS c
            LEFT JOIN runwick.jobs AS j ON j.application = @app AND j.job_id = c.job_id
            ORDER BY c.job_id
            """, r => (Job: r.GetGuid(0), Run: r.GetGuid(1), Wait: r.GetString(2), State: Text(r, 3)), ct,
            ("page", page), ("app", App), ("cursor", kids), ("end", kidsEnd)), ct).ConfigureAwait(false);
        _kids = links.Count == page ? links[^1].Job : Guid.Empty; // past the last page the next pass starts a new sweep
        foreach (var c in links.Where(l => JobEnded(l.State)))
        {
            repaired += await InTransaction(async (conn, tx) =>
            {
                // The outcome is read again, locked, in the delivering transaction: a child retried meanwhile is not finished.
                var job = (await Rows(conn, tx, "SELECT state, terminal_reason FROM runwick.jobs WHERE application = @app AND job_id = @job FOR SHARE",
                    r => (State: r.GetString(0), Reason: Text(r, 1)), ct, ("app", App), ("job", c.Job)).ConfigureAwait(false)).SingleOrDefault();
                // A different scanner may already have answered this wait, and a
                // deduplicated job may since have been linked to another parent.
                if (!JobEnded(job.State) || await Exec(conn, tx, """
                    DELETE FROM runwick.wf_child_jobs WHERE application = @app AND job_id = @job AND run_id = @run AND wait_id = @wait
                    """, ct, ("app", App), ("job", c.Job), ("run", c.Run), ("wait", c.Wait)).ConfigureAwait(false) == 0)
                {
                    return 0;
                }

                await AnswerParent(conn, tx, c.Run, c.Wait, null, job.State == "succeeded" ? null : RunwickErrorCodes.WorkflowChildFailed,
                    job.State == "succeeded" ? null : $"Child job {c.Job} ended {job.State ?? "missing"} ({job.Reason ?? "pruned"}).", ct).ConfigureAwait(false);
                return 1;
            }, ct).ConfigureAwait(false);
        }

        // Due deadlines nobody latched (their own index), and one page of active runs in key order: a ready/running run whose
        // activation job is gone, finished or was never staged.
        var cursor = _sweep;
        if (cursor == Guid.Empty)
        {
            _sweepEnd = await InTransaction(async (conn, tx) => (await Rows(conn, tx, """
                SELECT run_id FROM runwick.wf_runs WHERE application = @app AND state IN ('ready', 'running', 'waiting', 'needs_attention')
                ORDER BY run_id DESC LIMIT 1
                """, r => r.GetGuid(0), ct, ("app", App)).ConfigureAwait(false)).Cast<Guid?>().SingleOrDefault(), ct).ConfigureAwait(false);
        }

        var sweepEnd = _sweepEnd ?? Guid.Empty; // no active run: the page below is empty
        // Candidates against the transaction's fixed now() (an index range bound); each repair rechecks the deadline under the run lock.
        var (due, runs) = await InTransaction(async (conn, tx) => (
            await Rows(conn, tx, """
                SELECT run_id FROM runwick.wf_runs
                WHERE application = @app AND abandon_reason IS NULL AND deadline_at IS NOT NULL AND deadline_at <= now()
                  AND state IN ('ready', 'running', 'waiting', 'needs_attention')
                  AND NOT (compensation_state IS NOT DISTINCT FROM 'requested' AND prior_state IN ('completed', 'failed', 'cancelled', 'timed_out', 'continued'))
                ORDER BY deadline_at LIMIT @page
                """, r => r.GetGuid(0), ct, ("page", page), ("app", App)).ConfigureAwait(false),
            await Rows(conn, tx, """
                SELECT r.run_id, (r.state IN ('ready', 'running') AND (j.job_id IS NULL OR j.state IN ('succeeded', 'failed', 'cancelled'))
                    AND NOT (r.state = 'ready' AND r.paused_at IS NOT NULL AND r.abandon_reason IS NULL))
                FROM (SELECT run_id, application, state, abandon_reason, activation_job, owner_job, paused_at FROM runwick.wf_runs
                      WHERE application = @app AND state IN ('ready', 'running', 'waiting', 'needs_attention') AND run_id > @cursor AND run_id <= @end
                      ORDER BY run_id LIMIT @page) AS r
                LEFT JOIN runwick.jobs AS j
                  ON j.application = r.application AND j.job_id = CASE WHEN r.state = 'ready' THEN r.activation_job ELSE r.owner_job END
                ORDER BY r.run_id
                """, r => (Run: r.GetGuid(0), Orphan: r.GetBoolean(1)), ct, ("cursor", cursor), ("end", sweepEnd), ("page", page), ("app", App))
                .ConfigureAwait(false)), ct)
            .ConfigureAwait(false);
        _sweep = runs.Count == page ? runs[^1].Run : Guid.Empty;
        foreach (var id in due.Concat(runs.Where(r => r.Orphan).Select(r => r.Run)).Distinct())
        {
            repaired += await InTransaction(async (conn, tx) =>
            {
                // A compensation of a finished run is active work (24 §13.6): only a genuinely terminal run is past repair.
                if (await Lock(conn, tx, id, ct).ConfigureAwait(false) is not { } run || Terminal(run.State))
                {
                    return 0;
                }

                if (!Closed(run) && run.AbandonReason is null && run.Due)
                {
                    await Abandon(conn, tx, id, run, "timed_out", ct).ConfigureAwait(false);
                    return 1;
                }

                var job = run.State switch { "ready" => run.ActivationJob, "running" => run.OwnerJob, _ => null };
                if (run.State is not ("ready" or "running") || (run.State == "ready" && run.Paused && run.AbandonReason is null) || (job is { } j && await Rows(conn, tx, """
                    SELECT 1 FROM runwick.jobs WHERE application = @app AND job_id = @job AND state NOT IN ('succeeded', 'failed', 'cancelled')
                    """, r => 1, ct, ("app", run.Application), ("job", j)).ConfigureAwait(false) is [_]))
                {
                    return 0;
                }

                await Ready(conn, tx, id, run, bump: true, ct).ConfigureAwait(false);
                return 1;
            }, ct).ConfigureAwait(false);
        }

        // Lost timers (24 §11): an open, due wait of a waiting run whose timer job is gone or finished gets a new timer activation. Group
        // members (no timer of their own) are left out before the limit, and the cursor is the whole index key (due time, run, wait):
        // waits that share a due time and run are each reached. The first page and the later ones are separate index range scans.
        var timers = _timers;
        var after = timers is null ? "" : "AND (due_at, run_id, wait_id) > (@cursorAt, @cursorRun, @cursorWait)";
        // The sweep's end time is fixed when it begins: timers falling due during it wait for the next sweep, so a steady stream of new
        // due timers cannot keep the cursor from wrapping back to an earlier lost one.
        var (overdue, end) = await InTransaction(async (conn, tx) =>
        {
            var end = timers?.End ?? (await Rows(conn, tx, "SELECT now()", r => r.GetFieldValue<DateTimeOffset>(0), ct).ConfigureAwait(false)).Single();
            return (await Rows(conn, tx, $"""
                SELECT w.run_id, w.wait_id, w.due_at, (r.application = @app AND r.state = 'waiting' AND (j.job_id IS NULL OR j.state IN ('succeeded', 'failed', 'cancelled')))
                FROM (SELECT run_id, wait_id, due_at, timer_job FROM runwick.wf_waits
                      WHERE state = 'open' AND due_at IS NOT NULL AND kind <> 'member' AND due_at <= @end {after}
                      ORDER BY due_at, run_id, wait_id LIMIT @page) AS w
                JOIN runwick.wf_runs AS r ON r.run_id = w.run_id
                LEFT JOIN runwick.jobs AS j ON j.application = r.application AND j.job_id = w.timer_job
                ORDER BY w.due_at, w.run_id, w.wait_id
                """, r => (Run: r.GetGuid(0), Wait: r.GetString(1), Due: r.GetFieldValue<DateTimeOffset>(2), Lost: r.GetBoolean(3)), ct,
                ("page", page), ("app", App), ("end", end), ("cursorAt", timers?.At ?? default), ("cursorRun", timers?.Run ?? default),
                ("cursorWait", timers?.Wait ?? "")).ConfigureAwait(false), end);
        }, ct).ConfigureAwait(false);
        _timers = overdue.Count == page ? (overdue[^1].Due, overdue[^1].Run, overdue[^1].Wait, end) : null;
        foreach (var t in overdue.Where(t => t.Lost))
        {
            repaired += await InTransaction(async (conn, tx) =>
            {
                if (await Lock(conn, tx, t.Run, ct).ConfigureAwait(false) is not { State: "waiting" } run || await Rows(conn, tx, """
                    SELECT 1 FROM runwick.wf_waits AS w LEFT JOIN runwick.jobs AS j ON j.application = @app AND j.job_id = w.timer_job
                    WHERE w.run_id = @run AND w.wait_id = @wait AND w.state = 'open'
                      AND (j.job_id IS NULL OR j.state IN ('succeeded', 'failed', 'cancelled'))
                    """, r => 1, ct, ("app", run.Application), ("run", t.Run), ("wait", t.Wait)).ConfigureAwait(false) is not [_])
                {
                    return 0;
                }

                await StageTimer(conn, tx, t.Run, run.Seq, run, t.Wait, t.Due, ct).ConfigureAwait(false);
                return 1;
            }, ct).ConfigureAwait(false);
        }

        return repaired;
    }

    public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct) => InTransaction(async (conn, tx) =>
        (await Rows(conn, tx, """
            SELECT name, version, business_id, coalesce(prior_state, state), result, error_code, error_message, created_at, updated_at, completed_at,
                   cleanup_state, successor_run_id, revision, generation, paused_at IS NOT NULL, compensation_state, detail_expired_at
            FROM runwick.wf_runs WHERE run_id = @run AND application = @app
            """, r => new RunRow(runId, r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : (byte[])r[4],
            Text(r, 5), Text(r, 6), r.GetFieldValue<DateTimeOffset>(7), r.GetFieldValue<DateTimeOffset>(8), Time(r, 9), Text(r, 10),
            r.IsDBNull(11) ? null : r.GetGuid(11))
            {
                Revision = r.GetInt64(12), Generation = r.GetInt32(13), Paused = r.GetBoolean(14), CompensationState = Text(r, 15),
                DetailExpiredAt = Time(r, 16),
            }, ct, ("run", runId), ("app", App))
            .ConfigureAwait(false)).SingleOrDefault(), ct);
}
