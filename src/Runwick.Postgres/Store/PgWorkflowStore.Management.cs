using Npgsql;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Postgres.Store;

/// <summary>
/// Management reads of workflow runs (24 §17): one read transaction each, under the management statement budget (1 s, 16 §2),
/// never a lock. Repeatable read, so a run's head and its pages come from one snapshot (a rerun between them is not mixed in). A timeout is <c>statement_timeout</c>, which the session reports as <c>query_budget_exceeded</c>.
/// </summary>
internal sealed partial class PgWorkflowStore : IWorkflowAlignmentStore
{
    const string HeadColumns = """
        run_id, name, version, queue, business_id, coalesce(prior_state, state), revision, generation, paused_at IS NOT NULL, error_code,
        abandon_reason, cleanup_state, compensation_state, created_at, updated_at, completed_at, deadline_at, detail_expired_at, parent_run_id,
        predecessor_run_id, successor_run_id, source_run_id, source_kind, source_step_id, chain_depth,
        CASE WHEN r.state = 'waiting' THEN (SELECT min(w.due_at) FROM runwick.wf_waits AS w WHERE w.run_id = r.run_id AND w.state = 'open') END
        """;

    static Guid? Id(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetGuid(i);

    static WorkflowRunHead Head(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetString(5),
        r.GetInt64(6), r.GetInt32(7), r.GetBoolean(8), Text(r, 9), Text(r, 10), Text(r, 11), Text(r, 12), r.GetFieldValue<DateTimeOffset>(13),
        r.GetFieldValue<DateTimeOffset>(14), Time(r, 15), Time(r, 16), Time(r, 17), Id(r, 18), Id(r, 19), Id(r, 20), Id(r, 21), Text(r, 22), Text(r, 23),
        r.GetInt32(24)) { DueAt = Time(r, 25) };

    async Task<T> Budgeted<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> body, CancellationToken ct)
    {
        try
        {
            // G1/G2 take shared row locks. A concurrent controls update can
            // invalidate the snapshot before the first workflow query. Restart
            // the entire read with a fresh snapshot, never a partial page.
            var started = time.GetTimestamp();
            for (var attempt = 0; ; attempt++)
            {
                var remaining = 1000 - (int)time.GetElapsedTime(started).TotalMilliseconds;
                if (remaining <= 0)
                {
                    throw new StoreNotAppliedException("statement_timeout");
                }

                try
                {
                    return await InTransaction(body, ct, readTimeoutMs: remaining).ConfigureAwait(false);
                }
                catch (PostgresException ex) when (ex.SqlState is "40P01" or "40001" or "55P03")
                {
                    ct.ThrowIfCancellationRequested();
                    var delay = PgRunner.RetryDelay(attempt);
                    if (time.GetElapsedTime(started) + delay >= TimeSpan.FromSeconds(1))
                    {
                        throw new StoreNotAppliedException("statement_timeout", ex);
                    }

                    if (attempt >= PgRunner.MaxTransientRetries)
                    {
                        throw new StoreNotAppliedException("transient_conflict_exhausted", ex);
                    }

                    await Task.Delay(delay, time, ct).ConfigureAwait(false);
                }
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled && !ct.IsCancellationRequested)
        {
            throw new StoreNotAppliedException("statement_timeout", ex);
        }
        catch (NpgsqlException ex) when (!ct.IsCancellationRequested && ex is not PostgresException)
        {
            throw new StoreNotAppliedException("store_unavailable", ex);
        }
    }

    (string Where, (string, object?)[] Parameters) Filter(WorkflowRunFilter f)
    {
        var where = new List<string> { "r.application = @app" };
        var p = new List<(string, object?)> { ("app", App) };
        void Add(string condition, string name, object? value)
        {
            if (value is not null)
            {
                where.Add(condition);
                p.Add((name, value));
            }
        }

        Add("r.queue = ANY(@queues)", "queues", f.Queues?.ToArray());
        Add("r.queue = @queue", "queue", f.Queue);
        Add("r.name = @name", "name", f.Name);
        Add("r.version = @version", "version", f.Version);
        Add("coalesce(r.prior_state, r.state) = @state", "state", f.State);
        Add("r.error_code = @code", "code", f.AttentionCode);
        Add("r.created_at >= @from", "from", f.From);
        Add("r.created_at <= @to", "to", f.To);
        Add("r.run_id = ANY(@ids)", "ids", f.RunIds?.ToArray());
        Add("EXISTS (SELECT 1 FROM runwick.wf_waits AS w WHERE w.run_id = r.run_id AND w.state = 'open' AND w.kind = @wait)", "wait", f.WaitKind);
        Add("""r.state = 'waiting' AND EXISTS (SELECT 1 FROM runwick.wf_waits AS w WHERE w.run_id = r.run_id AND w.state = 'open' AND w.due_at <= @due)""",
            "due", f.DueBefore);
        // Each attribute pair is a semi-join through wf_attributes (name, value, run_id), as lookup's index (24 §14.4), in the statement
        // that applies the queue scope and the limit.
        foreach (var (i, (name, value)) in (f.Attributes ?? new Dictionary<string, string>()).Index())
        {
            where.Add($"r.run_id IN (SELECT a.run_id FROM runwick.wf_attributes AS a WHERE a.name = @an{i} AND a.value = @av{i})");
            p.Add(("an" + i, name));
            p.Add(("av" + i, value));
        }

        return (string.Join(" AND ", where), [.. p]);
    }

    public Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit,
        CancellationToken ct)
    {
        var (where, p) = Filter(filter);
        var page = after is null ? "" : " AND (r.created_at, r.run_id) < (@after_at, @after_id)";
        return Budgeted<IReadOnlyList<WorkflowRunHead>>(async (conn, tx) => await Rows(conn, tx,
            $"SELECT {HeadColumns} FROM runwick.wf_runs AS r WHERE {where}{page} ORDER BY r.created_at DESC, r.run_id DESC LIMIT @limit", Head, ct,
            [.. p, ("after_at", after?.CreatedAt), ("after_id", after?.RunId), ("limit", limit)]).ConfigureAwait(false), ct);
    }

    public Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct)
    {
        var (where, p) = Filter(filter);
        return Budgeted<IReadOnlyList<WorkflowCountCell>>(async (conn, tx) => await Rows(conn, tx, $"""
            SELECT r.name, r.version, r.queue, coalesce(r.prior_state, r.state), r.error_code, count(*), min(r.created_at)
            FROM runwick.wf_runs AS r WHERE {where} GROUP BY 1, 2, 3, 4, 5
            """, r => new WorkflowCountCell(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), Text(r, 4), r.GetInt64(5),
            r.GetFieldValue<DateTimeOffset>(6)), ct, p).ConfigureAwait(false), ct);
    }

    public Task<IReadOnlyList<(int Bucket, string State, long Runs)>> CountBucketsAsync(WorkflowRunFilter filter, TimeSpan bucket, CancellationToken ct)
    {
        var (where, p) = Filter(filter with { WaitKind = null, DueBefore = null, RunIds = null });
        return Budgeted<IReadOnlyList<(int, string, long)>>(async (conn, tx) => await Rows(conn, tx, $"""
            SELECT floor(extract(epoch FROM r.created_at - @from) * 1000 / @step)::integer, coalesce(r.prior_state, r.state), count(*)
            FROM runwick.wf_runs AS r WHERE {where} GROUP BY 1, 2
            """, r => (r.GetInt32(0), r.GetString(1), r.GetInt64(2)), ct, [.. p, ("step", (long)bucket.TotalMilliseconds)]).ConfigureAwait(false), ct);
    }

    // The session has already selected at most 20 queue-visible IDs. Recheck
    // completion and expiry in this snapshot: retention or a rerun may have won.
    public Task<IReadOnlyList<WorkflowAlignmentSample>> ReadAlignmentAsync(Guid[] runIds, CancellationToken ct) =>
        Budgeted<IReadOnlyList<WorkflowAlignmentSample>>(async (conn, tx) => await Rows(conn, tx, """
            SELECT s.run_id, s.kind, s.name, s.result_type,
                   coalesce(sum(greatest(0, extract(epoch FROM a.ended_at - a.started_at) * 1000)), 0)::float8
            FROM runwick.wf_runs r JOIN runwick.wf_steps s ON s.run_id = r.run_id
            LEFT JOIN runwick.wf_step_attempts a ON a.run_id = s.run_id AND a.step_id = s.step_id
            WHERE r.application = @app AND r.run_id = ANY(@ids) AND r.detail_expired_at IS NULL
              AND coalesce(r.prior_state, r.state) = 'completed'
            GROUP BY s.run_id, s.kind, s.name, s.result_type
            """, r => new WorkflowAlignmentSample(r.GetGuid(0), r.GetString(1), r.GetString(2), Text(r, 3), r.GetDouble(4)),
            ct, ("app", App), ("ids", runIds)).ConfigureAwait(false), ct);

    public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct) => ReadRunAsync(runId, WorkflowProjection.Full, ct);

    public Task<WorkflowRunRead?> ReadRunMetadataAsync(Guid runId, CancellationToken ct) => ReadRunAsync(runId, WorkflowProjection.Metadata, ct);

    public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, WorkflowProjection projection, CancellationToken ct) => Budgeted<WorkflowRunRead?>(async (conn, tx) =>
    {
        var values = projection == WorkflowProjection.Full;
        var analysis = projection is WorkflowProjection.Comparison or WorkflowProjection.CriticalPath;
        // Without values a stored input or result reads as empty bytes (present, not read) and step and wait results as null.
        var (input, result, stepResult, waitResult) = values ? ("input", "result", "result", "result")
            : ("''::bytea", "CASE WHEN result IS NULL THEN NULL ELSE ''::bytea END", "NULL::bytea", "NULL::bytea");
        var head = (await Rows(conn, tx, $"""
            SELECT {HeadColumns}, {input}, {result}, error_message, cleanup_error, compensation_error, now(),
                CASE WHEN r.state = 'running' THEN (
                    SELECT j.workflow_steps FROM runwick.jobs j WHERE j.application = r.application AND j.job_id = r.owner_job
                      AND j.state = 'running' AND j.current_attempt_id = r.owner_attempt AND j.workflow_step_attempt = r.owner_attempt
                      AND j.lease_expires_at > clock_timestamp()) END, r.stop_before
            FROM runwick.wf_runs AS r WHERE r.run_id = @run AND r.application = @app
            """, r => (Head: Head(r), Input: (byte[])r[26], Result: r.IsDBNull(27) ? null : (byte[])r[27], Error: Text(r, 28), Cleanup: Text(r, 29),
            Compensation: Text(r, 30), Now: r.GetFieldValue<DateTimeOffset>(31), Running: Text(r, 32), Stop: Text(r, 33)), ct, ("run", runId), ("app", App)).ConfigureAwait(false)).SingleOrDefault();
        if (head.Head is null)
        {
            return null;
        }

        if (!values && head.Head.DetailExpiredAt is not null)
        {
            var kept = analysis ? [] : await Rows(conn, tx, "SELECT name, value FROM runwick.wf_attributes WHERE run_id = @run",
                r => (r.GetString(0), r.GetString(1)), ct, ("run", runId)).ConfigureAwait(false);
            return new WorkflowRunRead(head.Head, [], null, null, null, null,
                kept.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal), [], [], [], [], [], [], head.Now);
        }

        // Once the application-scoped head is known, all requested record
        // sets are independent. Send them together on the same snapshot.
        var queries = new List<string>();
        var readers = new List<Action<NpgsqlDataReader>>();
        List<T> Collect<T>(string sql, Func<NpgsqlDataReader, T> map)
        {
            var rows = new List<T>();
            queries.Add(sql);
            readers.Add(r => rows.Add(map(r)));
            return rows;
        }

        var attributes = analysis ? [] : Collect("SELECT name, value FROM runwick.wf_attributes WHERE run_id = @run", r => (r.GetString(0), r.GetString(1)));
        var steps = Collect($"""
            SELECT step_id, ordinal, kind, name, key, occurrence, state, {stepResult}, error_code, error_message, attempts, generation, created_at, completed_at,
                   result_type, depends_on, inherited_from, result IS NOT NULL, CASE WHEN state = 'failed' THEN digest END
            FROM runwick.wf_steps WHERE run_id = @run ORDER BY ordinal, step_id
            """, r => new WorkflowStepRow(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), Text(r, 4), r.GetInt32(5), r.GetString(6),
            r.IsDBNull(7) ? null : (byte[])r[7], Text(r, 8), Text(r, 9), r.GetInt32(10), r.GetInt32(11), r.GetFieldValue<DateTimeOffset>(12),
            r.GetFieldValue<DateTimeOffset>(13), Text(r, 14))
            {
                DependsOn = WorkflowValues.SplitDepends(Text(r, 15)), InheritedFrom = Id(r, 16), HasResult = r.GetBoolean(17),
                FailedDigest = r.IsDBNull(18) ? null : (byte[])r[18],
            });
        var attempts = Collect("""
            SELECT step_id, attempt, started_at, ended_at, outcome, error_code, usage FROM runwick.wf_step_attempts WHERE run_id = @run
            ORDER BY started_at, step_id, attempt
            """, r => new WorkflowAttemptRow(r.GetString(0), r.GetInt32(1), r.GetFieldValue<DateTimeOffset>(2), r.GetFieldValue<DateTimeOffset>(3), r.GetString(4),
            Text(r, 5), Worker.ResourceUsageJson.Read(Text(r, 6))));
        var activations = !values && projection != WorkflowProjection.CriticalPath ? [] : Collect("""
            SELECT seq, eligible_at, claimed_at, reason, wait_id FROM runwick.wf_activations WHERE run_id = @run ORDER BY seq
            """, r => new WorkflowActivationRow(r.GetInt64(0), r.GetFieldValue<DateTimeOffset>(1), r.GetFieldValue<DateTimeOffset>(2), r.GetString(3), Text(r, 4)));
        var waits = projection == WorkflowProjection.Comparison ? [] : Collect($"""
            SELECT wait_id, kind, event_name, due_at, state, child_id, {waitResult}, error_code, error_message, created_at, resolved_at, group_id, event_type,
                   depends_on, correlation_id
            FROM runwick.wf_waits WHERE run_id = @run ORDER BY created_at, wait_id
            """, r => new WorkflowWaitRow(r.GetString(0), r.GetString(1), Text(r, 2), Time(r, 3), r.GetString(4), Id(r, 5), r.IsDBNull(6) ? null : (byte[])r[6],
            Text(r, 7), Text(r, 8), r.GetFieldValue<DateTimeOffset>(9), Time(r, 10), Text(r, 11))
            { EventType = Text(r, 12), DependsOn = WorkflowValues.SplitDepends(Text(r, 13)), CorrelationId = Text(r, 14) });
        var inbox = !values ? [] : Collect("""
            SELECT seq, event_name, message_id, payload, accepted_at, consumed_by_wait FROM runwick.wf_inbox WHERE run_id = @run ORDER BY seq
            """, r => new WorkflowInboxRow(r.GetInt64(0), r.GetString(1), r.GetString(2), (byte[])r[3], r.GetFieldValue<DateTimeOffset>(4), Text(r, 5)));
        var superseded = !values && projection != WorkflowProjection.StepDetail ? [] : Collect("""
            SELECT command_id, record_kind, record_id, generation, data->>'name', data->>'state', (data->>'attempts')::integer, superseded_at
            FROM runwick.wf_superseded WHERE run_id = @run ORDER BY superseded_at, record_kind, record_id
            """, r => new WorkflowSupersededRow(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), Text(r, 4), Text(r, 5),
            r.IsDBNull(6) ? null : r.GetInt32(6), r.GetFieldValue<DateTimeOffset>(7)));
        var history = !values ? [] : Collect("""
            SELECT command_id, operation, actor_subject, actor_display, actor_scheme, reason, expected_revision, resulting_revision, generation, details::text,
                   occurred_at
            FROM runwick.wf_history WHERE run_id = @run ORDER BY resulting_revision, command_id
            """, r => new WorkflowHistoryRow(r.GetGuid(0), r.GetString(1), r.GetString(2), Text(r, 3), r.GetString(4), Text(r, 5), r.GetInt64(6), r.GetInt64(7),
            r.GetInt32(8), r.GetString(9), r.GetFieldValue<DateTimeOffset>(10)));
        using var cmd = Cmd(conn, tx, string.Join(";\n", queries), ("run", runId));
        var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using var lifetime = reader.ConfigureAwait(false);
        for (var i = 0; i < readers.Count; i++)
        {
            if (i > 0 && !await reader.NextResultAsync(ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Incomplete workflow management snapshot.");
            }

            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                readers[i](reader);
            }
        }

        return new WorkflowRunRead(head.Head, head.Input, head.Result, head.Error, head.Cleanup, head.Compensation,
            attributes.ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal), steps, attempts, waits, inbox,
            superseded, history, head.Now) { Activations = activations, RunningStepsJson = head.Running, StopBefore = head.Stop };
    }, ct);

    /// <summary>A run's head for a paged read, with the read time; null when the run is unknown here.</summary>
    async Task<(WorkflowRunHead Head, DateTimeOffset Now)?> PageHeadAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, CancellationToken ct) =>
        (await Rows(conn, tx, $"SELECT {HeadColumns}, now() FROM runwick.wf_runs AS r WHERE r.run_id = @run AND r.application = @app",
            r => ((WorkflowRunHead, DateTimeOffset)?)(Head(r), r.GetFieldValue<DateTimeOffset>(26)), ct, ("run", runId), ("app", App)).ConfigureAwait(false))
            .SingleOrDefault();

    /// <summary>A steps page (24 §17.2) in SQL: the page's rows without results, and identities only for mapping dependencies.</summary>
    public Task<WorkflowStepPage?> ReadStepsAsync(Guid runId, (int Ordinal, string StepId)? after, int limit, CancellationToken ct) =>
        Budgeted<WorkflowStepPage?>(async (conn, tx) =>
        {
            if (await PageHeadAsync(conn, tx, runId, ct).ConfigureAwait(false) is not { } head)
            {
                return null;
            }

            if (head.Head.DetailExpiredAt is not null)
            {
                return new WorkflowStepPage(head.Head, [], [], new Dictionary<string, IReadOnlyList<string>?>(), head.Now);
            }

            var p = ("run", (object?)runId);
            var steps = await Rows(conn, tx, $"""
                SELECT step_id, ordinal, kind, name, key, occurrence, state, result IS NOT NULL, error_code, error_message, attempts, generation, created_at,
                       completed_at, result_type, depends_on, inherited_from
                FROM runwick.wf_steps WHERE run_id = @run{(after is null ? "" : " AND (ordinal, step_id) > (@after_ordinal, @after_id::text)")}
                ORDER BY ordinal, step_id LIMIT @limit
                """, r => new WorkflowStepRow(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), Text(r, 4), r.GetInt32(5), r.GetString(6),
                null, Text(r, 8), Text(r, 9), r.GetInt32(10), r.GetInt32(11), r.GetFieldValue<DateTimeOffset>(12), r.GetFieldValue<DateTimeOffset>(13), Text(r, 14))
                {
                    DependsOn = WorkflowValues.SplitDepends(Text(r, 15)), InheritedFrom = Id(r, 16), HasResult = r.GetBoolean(7),
                }, ct, p, ("after_ordinal", after?.Ordinal ?? 0), ("after_id", after?.StepId), ("limit", limit)).ConfigureAwait(false);
            var dependencies = new WorkflowStepPage.Dependencies(steps);
            if (dependencies.Roots.Length != 0)
            {
                var edges = await Rows(conn, tx, """
                    WITH RECURSIVE edge(id) AS (
                        SELECT unnest(@roots::text[])
                        UNION
                        SELECT unnest(string_to_array(w.depends_on, ',')) FROM edge e
                        JOIN runwick.wf_waits w ON w.run_id = @run AND w.wait_id = e.id
                    )
                    SELECT e.id, s.step_id IS NOT NULL, w.depends_on FROM edge e
                    LEFT JOIN runwick.wf_steps s ON s.run_id = @run AND s.step_id = e.id
                    LEFT JOIN runwick.wf_waits w ON w.run_id = @run AND w.wait_id = e.id
                    WHERE s.step_id IS NOT NULL OR w.wait_id IS NOT NULL
                    """, r => (Id: r.GetString(0), Step: r.GetBoolean(1), Depends: Text(r, 2)), ct, p, ("roots", dependencies.Roots)).ConfigureAwait(false);
                dependencies.Add(edges);
            }

            return new WorkflowStepPage(head.Head, steps, dependencies.Ids, dependencies.Waits, head.Now);
        }, ct);

    /// <summary>A history page (24 §17.2) in SQL.</summary>
    public Task<WorkflowHistoryPage?> ReadHistoryAsync(Guid runId, (long Revision, Guid CommandId)? after, int limit, CancellationToken ct) =>
        Budgeted<WorkflowHistoryPage?>(async (conn, tx) =>
        {
            if (await PageHeadAsync(conn, tx, runId, ct).ConfigureAwait(false) is not { } head)
            {
                return null;
            }

            if (head.Head.DetailExpiredAt is not null)
            {
                return new WorkflowHistoryPage(head.Head, [], head.Now);
            }

            var history = await Rows(conn, tx, $"""
                SELECT command_id, operation, actor_subject, actor_display, actor_scheme, reason, expected_revision, resulting_revision, generation, details::text,
                       occurred_at
                FROM runwick.wf_history WHERE run_id = @run{(after is null ? "" : " AND (resulting_revision, command_id) > (@after_revision, @after_id::uuid)")}
                ORDER BY resulting_revision, command_id LIMIT @limit
                """, r => new WorkflowHistoryRow(r.GetGuid(0), r.GetString(1), r.GetString(2), Text(r, 3), r.GetString(4), Text(r, 5), r.GetInt64(6), r.GetInt64(7),
                r.GetInt32(8), r.GetString(9), r.GetFieldValue<DateTimeOffset>(10)), ct, ("run", runId), ("after_revision", after?.Revision ?? 0L),
                ("after_id", after?.CommandId), ("limit", limit)).ConfigureAwait(false);
            return new WorkflowHistoryPage(head.Head, history, head.Now);
        }, ct);

    /// <summary>
    /// The workflow gauges' snapshot (24 §19.2), three statements on the partial indexes <c>wf_runs_active_ix</c> and <c>wf_waits_due_ix</c>:
    /// only active runs and open due waits are read, never finished history. Counts stop at <see cref="WorkflowSample.MaxCount"/>.
    /// </summary>
    public Task<WorkflowSample> SampleAsync(TimeSpan overdueAfter, CancellationToken ct) => Budgeted(async (conn, tx) =>
    {
        const string Active = "r.state = ANY (ARRAY['ready', 'running', 'waiting', 'needs_attention'])";
        var now = (await Rows(conn, tx, "SELECT now()", r => r.GetFieldValue<DateTimeOffset>(0), ct).ConfigureAwait(false)).Single();
        var runs = await Rows(conn, tx, $"""
            SELECT queue, state, count(*) FROM (SELECT r.queue, r.state FROM runwick.wf_runs AS r WHERE r.application = @app AND {Active} LIMIT @cap) AS a
            GROUP BY 1, 2
            """, r => (r.GetString(0), r.GetString(1), r.GetInt64(2)), ct, ("app", App), ("cap", WorkflowSample.MaxCount)).ConfigureAwait(false);
        var oldest = await Rows(conn, tx, $"""
            SELECT r.queue, r.state, min(r.updated_at) FROM runwick.wf_runs AS r
            WHERE r.application = @app AND {Active} AND r.state IN ('ready', 'needs_attention') GROUP BY 1, 2
            """, r => (r.GetString(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2)), ct, ("app", App)).ConfigureAwait(false);
        var overdue = await Rows(conn, tx, """
            SELECT r.queue, count(DISTINCT r.run_id) FROM (SELECT run_id FROM runwick.wf_waits WHERE state = 'open' AND due_at IS NOT NULL AND kind <> 'member' AND due_at <= @cutoff LIMIT @cap) AS w
            JOIN runwick.wf_runs AS r ON r.run_id = w.run_id AND r.application = @app AND r.state = 'waiting' GROUP BY 1
            """, r => (r.GetString(0), r.GetInt64(1)), ct, ("app", App), ("cutoff", now - overdueAfter), ("cap", WorkflowSample.MaxCount)).ConfigureAwait(false);
        return new WorkflowSample(runs, oldest, overdue, now);
    }, ct);

    public Task<Guid?> FindByBusinessIdAsync(string name, string businessId, CancellationToken ct) => Budgeted<Guid?>(async (conn, tx) =>
        (await Rows(conn, tx, "SELECT run_id FROM runwick.wf_bindings WHERE application = @app AND name = @name AND business_id = @business",
            r => (Guid?)r.GetGuid(0), ct, ("app", App), ("name", name), ("business", businessId)).ConfigureAwait(false)).SingleOrDefault(), ct);

    public async Task<string> AuditDisclosureAsync(Guid commandId, Guid runId, string operation, string target, ControlActor actor, CancellationToken ct)
    {
        if (PgStore.ValidateActor(actor) is { } invalid)
        {
            throw new ArgumentException(invalid, nameof(actor));
        }

        try
        {
            return await InTransaction(async (conn, tx) =>
            {
                // The row is locked against detail expiry until the audit commits; nothing is returned unless it does (MGMT-09).
                var expired = (await Rows(conn, tx, "SELECT detail_expired_at IS NOT NULL FROM runwick.wf_runs WHERE run_id = @run AND application = @app FOR SHARE",
                    r => (bool?)r.GetBoolean(0), ct, ("run", runId), ("app", App)).ConfigureAwait(false)).SingleOrDefault();
                if (expired is not false)
                {
                    return expired is null ? "not_found" : "detail_expired";
                }

                await Exec(conn, tx, """
                    INSERT INTO runwick.management_audit (application, command_id, operation, target_kind, target_id, actor_subject, actor_display, actor_scheme,
                        reason, details, occurred_at)
                    VALUES (@app, @command, @operation, 'workflow', @target, @subject, @display::text, @scheme, @reason::text, @details::jsonb, now())
                    ON CONFLICT ON CONSTRAINT management_audit_command_uq DO NOTHING
                    """, ct, ("app", App), ("command", commandId), ("operation", operation), ("target", runId.ToString("D")), ("subject", actor.Subject),
                    ("display", actor.Display), ("scheme", actor.Scheme), ("reason", actor.Reason),
                    ("details", new System.Text.Json.Nodes.JsonObject { ["target"] = target }.ToJsonString())).ConfigureAwait(false);
                return "disclosed";
            }, ct).ConfigureAwait(false);
        }
        catch (NpgsqlException ex) when (!ct.IsCancellationRequested)
        {
            throw new StoreNotAppliedException("store_unavailable", ex);
        }
    }
}
