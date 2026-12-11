using Npgsql;
using NpgsqlTypes;
using Runwick.Workflows;

namespace Runwick.Postgres.Store;

/// <summary>
/// Workflow storage on PostgreSQL (24 §2.2, §5). Each transition that ends or creates an activation is one local transaction
/// with the store's staged paths: <see cref="IPostgresJobDispatcher.StageAsync{TJob}"/> for the next activation and
/// <see cref="IPostgresJobCompletion.CompleteInTransactionAsync"/> for the current one. Park and signal lock the run row.
/// </summary>
internal sealed class PgWorkflowStore(PgDataSources sources, IPostgresJobDispatcher dispatcher, Hosting.RunwickRuntime runtime) : IWorkflowStore
{
    async Task<T> InTransaction<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, CancellationToken ct)
    {
        // The producer lane's gate keeps workflow calls inside the work pool's budget (04 §9.1), like every producer call.
        // Ready first: the handshake needs a producer permit itself, so taking it under the gate could deadlock.
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var gate = sources.Gate(PgLane.Producer);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RunInTransaction(body, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    async Task<T> RunInTransaction<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, CancellationToken ct)
    {
        var conn = await sources.For(PgLane.Producer).OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                var result = await body(conn, tx).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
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

    Task Stage(NpgsqlTransaction tx, Guid runId, long seq, string queue, string? waitId, DateTimeOffset? notBefore, CancellationToken ct) =>
        dispatcher.StageAsync(new WorkflowActivation(runId, seq, waitId), tx, new DispatchOptions { Queue = queue, NotBefore = notBefore }, ct);

    public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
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

        await Exec(conn, tx, """
            INSERT INTO runwick.wf_runs (run_id, application, name, version, queue, business_id, state, revision, activation_seq, input, created_at, updated_at)
            VALUES (@run, @app, @name, @version, @queue, @business, 'ready', 1, 1, @input, now(), now())
            """, ct, ("run", run.RunId), ("app", run.Application), ("name", run.Name), ("version", run.Version), ("queue", run.Queue),
            ("business", run.BusinessId), ("input", run.Input)).ConfigureAwait(false);
        await Stage(tx, run.RunId, 1, run.Queue, null, null, ct).ConfigureAwait(false);
        return new WorkflowStart(new WorkflowRunId(run.RunId), true);
    }, ct);

    public Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId,
        Func<string, int, bool> supported, CancellationToken ct) => InTransaction<RunSnapshot?>(async (conn, tx) =>
    {
        var row = (await Rows(conn, tx, "SELECT name, version, state, activation_seq, owner_job FROM runwick.wf_runs WHERE run_id = @run FOR UPDATE",
            r => (Name: r.GetString(0), Version: r.GetInt32(1), State: r.GetString(2), Seq: r.GetInt64(3), OwnerJob: r.IsDBNull(4) ? (Guid?)null : r.GetGuid(4)),
            ct, ("run", runId)).ConfigureAwait(false)).SingleOrDefault();
        if (row.Name is null || row.Seq != activationSeq)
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

        if (!retake && waitId is not null)
        {
            if (row.State != "waiting")
            {
                return null;
            }

            var fired = await Exec(conn, tx, """
                UPDATE runwick.wf_waits SET state = CASE kind WHEN 'event' THEN 'timed_out' ELSE 'resolved' END, resolved_at = now()
                WHERE run_id = @run AND wait_id = @wait AND state = 'open'
                """, ct, ("run", runId), ("wait", waitId)).ConfigureAwait(false);
            if (fired == 0)
            {
                return null;
            }
        }

        if (!supported(row.Name, row.Version))
        {
            // Thrown before any write commits: the run keeps its state for a worker that registered this version.
            throw new WorkflowException(RunwickErrorCodes.WorkflowVersionUnsupported,
                $"This worker has no handler for workflow {row.Name} version {row.Version}.");
        }

        await Exec(conn, tx, """
            UPDATE runwick.wf_runs SET state = 'running', owner_attempt = @attempt, owner_job = @job, revision = revision + 1, updated_at = now()
            WHERE run_id = @run
            """, ct, ("run", runId), ("attempt", attemptId), ("job", jobId)).ConfigureAwait(false);
        return await Load(conn, tx, runId, ct).ConfigureAwait(false);
    }, ct);

    public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        return await Load(conn, tx, runId, ct).ConfigureAwait(false);
    }, ct);

    static async Task<RunSnapshot> Load(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, CancellationToken ct)
    {
        var (name, version, input) = (await Rows(conn, tx, "SELECT name, version, input FROM runwick.wf_runs WHERE run_id = @run",
            r => (r.GetString(0), r.GetInt32(1), (byte[])r[2]), ct, ("run", runId)).ConfigureAwait(false)).Single();
        var steps = await Rows(conn, tx, """
            SELECT step_id, ordinal, kind, name, key, occurrence, digest, state, result, error_code, error_message, attempts
            FROM runwick.wf_steps WHERE run_id = @run
            """, r => new SavedStep(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), Text(r, 4), r.GetInt32(5), (byte[])r[6],
            r.GetString(7), r.IsDBNull(8) ? null : (byte[])r[8], Text(r, 9), Text(r, 10), r.GetInt32(11)), ct, ("run", runId)).ConfigureAwait(false);
        var attempts = await Rows(conn, tx, "SELECT step_id, max(attempt) FROM runwick.wf_step_attempts WHERE run_id = @run GROUP BY step_id",
            r => (r.GetString(0), r.GetInt32(1)), ct, ("run", runId)).ConfigureAwait(false);
        var waits = await Rows(conn, tx, "SELECT wait_id, kind, event_name, due_at, state, message_id FROM runwick.wf_waits WHERE run_id = @run",
            r => new WaitRecord(r.GetString(0), r.GetString(1), Text(r, 2), Time(r, 3), r.GetString(4), Text(r, 5)), ct, ("run", runId)).ConfigureAwait(false);
        var inbox = await Rows(conn, tx, "SELECT seq, event_name, message_id, payload, consumed_by_wait FROM runwick.wf_inbox WHERE run_id = @run ORDER BY seq",
            r => new InboxMessage(r.GetInt64(0), r.GetString(1), r.GetString(2), (byte[])r[3], Text(r, 4)), ct, ("run", runId)).ConfigureAwait(false);
        return new RunSnapshot(runId, name, version, input, steps, attempts.ToDictionary(a => a.Item1, a => a.Item2, StringComparer.Ordinal), waits, inbox);
    }

    /// <summary>The ownership fence (24 §2.3): locks the run row and checks this attempt still owns it.</summary>
    static async Task<(long Seq, string Queue)> Fence(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, Guid attemptId, CancellationToken ct)
    {
        var rows = await Rows(conn, tx, """
            UPDATE runwick.wf_runs SET revision = revision + 1, updated_at = now()
            WHERE run_id = @run AND owner_attempt = @attempt AND state = 'running'
            RETURNING activation_seq, queue
            """, r => (r.GetInt64(0), r.GetString(1)), ct, ("run", runId), ("attempt", attemptId)).ConfigureAwait(false);
        return rows.Count == 1 ? rows[0]
            : throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {attemptId} no longer owns workflow run {runId}.");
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

    public Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
        IReadOnlyDictionary<string, string> attributes, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        if (step is not null)
        {
            await Exec(conn, tx, """
                INSERT INTO runwick.wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, error_code,
                    error_message, attempts, created_at, completed_at)
                VALUES (@run, @step, @ordinal, @kind, @name, @key, @occurrence, @digest, @state, @result, @code, @message, @attempts, @created, now())
                ON CONFLICT DO NOTHING
                """, ct, ("run", runId), ("step", stepId), ("ordinal", step.Ordinal), ("kind", step.Kind), ("name", step.Name), ("key", step.Key),
                ("occurrence", step.Occurrence), ("digest", step.Digest), ("state", step.State),
                ("result", step.Result),
                ("code", step.ErrorCode), ("message", step.ErrorMessage), ("attempts", step.Attempts), ("created", attempts[0].StartedAt)).ConfigureAwait(false);
        }

        foreach (var a in attempts)
        {
            await Exec(conn, tx, """
                INSERT INTO runwick.wf_step_attempts (run_id, step_id, attempt, started_at, ended_at, outcome, error_code)
                VALUES (@run, @step, @attempt, @started, @ended, @outcome, @code) ON CONFLICT DO NOTHING
                """, ct, ("run", runId), ("step", stepId), ("attempt", a.Attempt), ("started", a.StartedAt), ("ended", a.EndedAt),
                ("outcome", a.Outcome), ("code", a.ErrorCode)).ConfigureAwait(false);
        }

        await SaveAttributes(conn, tx, runId, attributes, ct).ConfigureAwait(false);
        return true;
    }, ct);

    static Task<int> ResolveWait(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, WaitRecord wait, long? inboxSeq, CancellationToken ct) =>
        Exec(conn, tx, """
            WITH w AS (
                INSERT INTO runwick.wf_waits (run_id, wait_id, kind, event_name, due_at, state, message_id, created_at, resolved_at)
                VALUES (@run, @wait, @kind, @event, @due, @state, @message, now(), now())
                ON CONFLICT (run_id, wait_id) DO UPDATE SET state = EXCLUDED.state, message_id = EXCLUDED.message_id, resolved_at = now()
                WHERE runwick.wf_waits.state = 'open')
            UPDATE runwick.wf_inbox SET consumed_by_wait = @wait WHERE run_id = @run AND seq = @seq AND consumed_by_wait IS NULL
            """, ct, ("run", runId), ("wait", wait.WaitId), ("kind", wait.Kind), ("event", wait.EventName), ("due", wait.DueAt), ("state", wait.State),
            ("message", wait.MessageId), ("seq", inboxSeq ?? -1L));

    public Task ResolveWaitAsync(Guid runId, Guid attemptId, WaitRecord wait, long? inboxSeq, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        return await ResolveWait(conn, tx, runId, wait, inboxSeq, ct).ConfigureAwait(false);
    }, ct);

    public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
        IServiceProvider attemptScope, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        var (seq, queue) = await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        await SaveAttributes(conn, tx, runId, attributes, ct).ConfigureAwait(false);

        // A signal committed while the run was running only stored its message: find it before parking (24 §2.2).
        foreach (var wait in waits.Where(w => w.Kind == "event"))
        {
            var message = (await Rows(conn, tx, """
                SELECT seq, message_id FROM runwick.wf_inbox WHERE run_id = @run AND event_name = @event AND consumed_by_wait IS NULL
                ORDER BY seq LIMIT 1
                """, r => (Seq: r.GetInt64(0), Id: r.GetString(1)), ct, ("run", runId), ("event", wait.EventName)).ConfigureAwait(false)).SingleOrDefault();
            if (message.Id is not null)
            {
                await ResolveWait(conn, tx, runId, wait with { State = "resolved", MessageId = message.Id }, message.Seq, ct).ConfigureAwait(false);
                return false;
            }
        }

        foreach (var wait in waits)
        {
            await Exec(conn, tx, """
                INSERT INTO runwick.wf_waits (run_id, wait_id, kind, event_name, due_at, state, created_at)
                VALUES (@run, @wait, @kind, @event, @due, 'open', now()) ON CONFLICT DO NOTHING
                """, ct, ("run", runId), ("wait", wait.WaitId), ("kind", wait.Kind), ("event", wait.EventName), ("due", wait.DueAt)).ConfigureAwait(false);
        }

        await Exec(conn, tx, """
            UPDATE runwick.wf_runs SET state = 'waiting', activation_seq = activation_seq + 1, owner_attempt = NULL, owner_job = NULL
            WHERE run_id = @run
            """, ct, ("run", runId)).ConfigureAwait(false);
        foreach (var wait in waits.Where(w => w.DueAt is not null))
        {
            await Stage(tx, runId, seq + 1, queue, wait.WaitId, wait.DueAt, ct).ConfigureAwait(false);
        }

        await Complete(attemptScope, tx, ct).ConfigureAwait(false);
        return true;
    }, ct);

    static Task Complete(IServiceProvider attemptScope, NpgsqlTransaction tx, CancellationToken ct) =>
        ((IPostgresJobCompletion)attemptScope.GetService(typeof(IPostgresJobCompletion))!).CompleteInTransactionAsync(tx, ct);

    public Task FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
        IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        using (var cmd = Cmd(conn, tx, """
            UPDATE runwick.wf_runs SET state = @state, result = @result, error_code = @code, error_message = @message, owner_attempt = NULL,
                owner_job = NULL, completed_at = CASE WHEN @state IN ('completed', 'failed') THEN now() END
            WHERE run_id = @run
            """, ("run", runId), ("state", state), ("result", result), ("code", errorCode), ("message", errorMessage)))
        {
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await SaveAttributes(conn, tx, runId, attributes, ct).ConfigureAwait(false);
        await Complete(attemptScope, tx, ct).ConfigureAwait(false);
        return true;
    }, ct);

    public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string messageId, byte[] payload, CancellationToken ct) =>
        InTransaction<SignalDisposition?>(async (conn, tx) =>
    {
        var run = (await Rows(conn, tx, "SELECT state, activation_seq, queue FROM runwick.wf_runs WHERE run_id = @run FOR UPDATE",
            r => (State: r.GetString(0), Seq: r.GetInt64(1), Queue: r.GetString(2)), ct, ("run", runId)).ConfigureAwait(false)).SingleOrDefault();
        if (run.State is null)
        {
            return null;
        }

        if (run.State is "completed" or "failed")
        {
            return SignalDisposition.RunClosed;
        }

        var seq = (await Rows(conn, tx, """
            INSERT INTO runwick.wf_inbox (run_id, seq, message_id, event_name, payload, accepted_at)
            SELECT @run, coalesce(max(seq), 0) + 1, @message, @event, @payload, now() FROM runwick.wf_inbox WHERE run_id = @run
            ON CONFLICT (run_id, message_id) DO NOTHING
            RETURNING seq
            """, r => r.GetInt64(0), ct, ("run", runId), ("message", messageId), ("event", eventName), ("payload", payload)).ConfigureAwait(false))
            .Cast<long?>().SingleOrDefault();
        if (seq is null)
        {
            return SignalDisposition.Duplicate;
        }

        if (run.State != "waiting")
        {
            return SignalDisposition.Accepted; // a running owner consumes it before it parks; a ready run reads it on replay
        }

        // At the cutoff instant the timeout wins (plan, state transitions).
        var waitId = (await Rows(conn, tx, """
            SELECT wait_id FROM runwick.wf_waits
            WHERE run_id = @run AND state = 'open' AND kind = 'event' AND event_name = @event AND (due_at IS NULL OR due_at > now())
            ORDER BY created_at, wait_id LIMIT 1
            """, r => r.GetString(0), ct, ("run", runId), ("event", eventName)).ConfigureAwait(false)).SingleOrDefault();
        if (waitId is not null)
        {
            await ResolveWait(conn, tx, runId, new WaitRecord(waitId, "event", eventName, null, "resolved", messageId), seq, ct).ConfigureAwait(false);
            await Exec(conn, tx, "UPDATE runwick.wf_runs SET state = 'ready', revision = revision + 1, updated_at = now() WHERE run_id = @run",
                ct, ("run", runId)).ConfigureAwait(false);
            await Stage(tx, runId, run.Seq, run.Queue, null, null, ct).ConfigureAwait(false);
        }

        return SignalDisposition.Accepted;
    }, ct);

    public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct) => InTransaction(async (conn, tx) =>
        (await Rows(conn, tx, """
            SELECT name, version, business_id, state, result, error_code, error_message, created_at, updated_at, completed_at
            FROM runwick.wf_runs WHERE run_id = @run
            """, r => new RunRow(runId, r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : (byte[])r[4],
            Text(r, 5), Text(r, 6), r.GetFieldValue<DateTimeOffset>(7), r.GetFieldValue<DateTimeOffset>(8), Time(r, 9)), ct, ("run", runId))
            .ConfigureAwait(false)).SingleOrDefault(), ct);
}
