using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Sqlite.Store;

/// <summary>
/// Management reads of workflow runs (24 §17), as PgWorkflowStore.Management: one reader snapshot each under the 1 s management
/// budget (an interrupt is <c>statement_timeout</c>), never the writer. The disclosure audit is a writer transaction.
/// </summary>
internal sealed partial class SqliteWorkflowStore
{
    static readonly TimeSpan ManagementBudget = TimeSpan.FromSeconds(1);

    const string HeadColumns = """
        r.run_id, r.name, r.version, r.queue, r.business_id, coalesce(r.prior_state, r.state), r.revision, r.generation, r.paused_at IS NOT NULL,
        r.error_code, r.abandon_reason, r.cleanup_state, r.compensation_state, r.created_at, r.updated_at, r.completed_at, r.deadline_at,
        r.detail_expired_at, r.parent_run_id, r.predecessor_run_id, r.successor_run_id, r.source_run_id, r.source_kind, r.source_step_id, r.chain_depth,
        CASE WHEN r.state = 'waiting' THEN (SELECT min(w.due_at) FROM runwick_wf_waits AS w WHERE w.run_id = r.run_id AND w.state = 'open') END
        """;

    static WorkflowRunHead Head(SqliteDataReader r) => new(r.Uuid(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetString(5),
        r.GetInt64(6), r.GetInt32(7), r.Bool(8), r.StrN(9), r.StrN(10), r.StrN(11), r.StrN(12), r.Time(13), r.Time(14), r.TimeN(15), r.TimeN(16),
        r.TimeN(17), r.UuidN(18), r.UuidN(19), r.UuidN(20), r.UuidN(21), r.StrN(22), r.StrN(23), r.GetInt32(24)) { DueAt = r.TimeN(25) };

    Task<T> Budgeted<T>(Func<SqTx, T> body, CancellationToken ct) =>
        runner.ReadAsync(conn => body(NewTx(conn, null, Op(SqLane.Background, "WorkflowManagement"), ct)), ManagementBudget, ct);

    static string Filter(SqliteCommand cmd, WorkflowRunFilter f)
    {
        var where = "r.application = @application";
        void Add(string condition, string name, object? value)
        {
            if (value is not null)
            {
                where += " AND " + condition;
                cmd.P(name, value);
            }
        }

        if (f.Queues is { } queues)
        {
            where += " AND r.queue IN (SELECT value FROM json_each(@queues))";
            cmd.Arr("queues", queues);
        }

        if (f.RunIds is { } ids)
        {
            where += " AND r.run_id IN " + cmd.In("id", ids);
        }

        Add("r.queue = @queue", "queue", f.Queue);
        Add("r.name = @name", "name", f.Name);
        Add("r.version = @version", "version", f.Version);
        Add("coalesce(r.prior_state, r.state) = @state", "state", f.State);
        Add("r.error_code = @code", "code", f.AttentionCode);
        Add("r.created_at >= @from", "from", f.From);
        Add("r.created_at <= @to", "to", f.To);
        Add("EXISTS (SELECT 1 FROM runwick_wf_waits AS w WHERE w.run_id = r.run_id AND w.state = 'open' AND w.kind = @wait)", "wait", f.WaitKind);
        Add("r.state = 'waiting' AND EXISTS (SELECT 1 FROM runwick_wf_waits AS w WHERE w.run_id = r.run_id AND w.state = 'open' AND w.due_at <= @due)", "due",
            f.DueBefore);
        // Each attribute pair goes through runwick_wf_attributes_value (name, value, run_id), as lookup does (24 §14.4).
        foreach (var (i, (name, value)) in (f.Attributes ?? new Dictionary<string, string>()).Index())
        {
            where += $" AND r.run_id IN (SELECT a.run_id FROM runwick_wf_attributes AS a WHERE a.name = @an{i} AND a.value = @av{i})";
            cmd.P("an" + i, name).P("av" + i, value);
        }

        return where;
    }

    public Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit,
        CancellationToken ct) => Budgeted<IReadOnlyList<WorkflowRunHead>>(tx =>
    {
        const string order = "ORDER BY r.created_at DESC, r.run_id DESC LIMIT @limit";
        SqliteCommand Page(out string where)
        {
            var cmd = tx.SqlUncached("");
            where = Filter(cmd, filter);
            if (after is { } a)
            {
                where += " AND (r.created_at, r.run_id) < (@after_at, @after_id)";
                cmd.P("after_at", a.CreatedAt).P("after_id", a.RunId);
            }

            return cmd.P("limit", limit);
        }

        var cmd = Page(out var where);
        if (filter is not { State: "completed", RunIds: null, WaitKind: null, DueBefore: null } || filter.Attributes is { Count: > 0 })
        {
            cmd.CommandText = $"SELECT {HeadColumns} FROM runwick_wf_runs AS r WHERE {where} {order}";
            return tx.Query(cmd, Head);
        }

        // The creation index has no state. Bound the ordered scan so a sparse completed page
        // cannot open all 100,000 parked runs. A missing lower bound also falls through.
        var cursor = after.HasValue ? "AND (created_at, run_id) < (@after_at, @after_id)" : "";
        cmd.CommandText = $"""
            SELECT {HeadColumns} FROM runwick_wf_runs AS r WHERE {where}
            AND (r.created_at, r.run_id) >= (
                SELECT created_at, run_id FROM runwick_wf_runs WHERE application = @application {cursor}
                ORDER BY created_at DESC, run_id DESC LIMIT 1 OFFSET 2047
            ) {order}
            """;
        var recent = tx.Query(cmd, Head);
        if (recent.Count == limit)
        {
            return recent;
        }

        // In the same snapshot, select the entire page through the covering statistics
        // index and open only matching heads. Replace the partial page to avoid duplicates.
        cmd = Page(out where);
        cmd.CommandText = $"""
            WITH page AS MATERIALIZED (
                SELECT r.run_id FROM runwick_wf_runs AS r INDEXED BY runwick_wf_runs_stats
                WHERE {where} {order}
            )
            SELECT {HeadColumns} FROM page CROSS JOIN runwick_wf_runs AS r
            WHERE r.run_id = page.run_id ORDER BY r.created_at DESC, r.run_id DESC
            """;
        return tx.Query(cmd, Head);
    }, ct);

    public Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct) => Budgeted<IReadOnlyList<WorkflowCountCell>>(tx =>
    {
        var cmd = tx.SqlUncached("");
        cmd.CommandText = $"""
            SELECT r.name, r.version, r.queue, coalesce(r.prior_state, r.state), r.error_code, count(*), min(r.created_at)
            FROM runwick_wf_runs AS r WHERE {Filter(cmd, filter)} GROUP BY 1, 2, 3, 4, 5
            """;
        return tx.Query(cmd, r => new WorkflowCountCell(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.StrN(4), r.GetInt64(5), r.Time(6)));
    }, ct);

    public Task<IReadOnlyList<(int Bucket, string State, long Runs)>> CountBucketsAsync(WorkflowRunFilter filter, TimeSpan bucket, CancellationToken ct) =>
        Budgeted<IReadOnlyList<(int, string, long)>>(tx =>
        {
            var cmd = tx.SqlUncached("");
            cmd.CommandText = $"""
                SELECT (r.created_at - @from) / @step, coalesce(r.prior_state, r.state), count(*)
                FROM runwick_wf_runs AS r WHERE {Filter(cmd, filter with { WaitKind = null, DueBefore = null, RunIds = null })} GROUP BY 1, 2
                """;
            return tx.Query(cmd.P("step", (long)bucket.TotalMilliseconds), r => (r.GetInt32(0), r.GetString(1), r.GetInt64(2)));
        }, ct);

    static WorkflowRunHead? PageHead(SqTx tx, Guid runId) =>
        tx.One(Q(tx, $"SELECT {HeadColumns} FROM runwick_wf_runs AS r WHERE r.run_id = @run AND r.application = @application").P("run", runId), Head);

    /// <summary>A steps page (24 §17.2) in SQL, as PgWorkflowStore: the page's rows without results, identities only for dependencies.</summary>
    public Task<WorkflowStepPage?> ReadStepsAsync(Guid runId, (int Ordinal, string StepId)? after, int limit, CancellationToken ct) => Budgeted(tx =>
    {
        if (PageHead(tx, runId) is not { } head)
        {
            return null;
        }

        if (head.DetailExpiredAt is not null)
        {
            return new WorkflowStepPage(head, [], [], new Dictionary<string, IReadOnlyList<string>?>(), tx.Now);
        }

        var steps = tx.Query(Q(tx, $"""
            SELECT step_id, ordinal, kind, name, key, occurrence, state, result IS NOT NULL, error_code, error_message, attempts, generation, created_at,
                   completed_at, result_type, depends_on, inherited_from
            FROM runwick_wf_steps WHERE run_id = @run{(after is null ? "" : " AND (ordinal, step_id) > (@after_ordinal, @after_id)")}
            ORDER BY ordinal, step_id LIMIT @limit
            """).P("run", runId).P("after_ordinal", after?.Ordinal ?? 0).P("after_id", after?.StepId).P("limit", limit),
            r => new WorkflowStepRow(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.StrN(4), r.GetInt32(5), r.GetString(6), null, r.StrN(8),
                r.StrN(9), r.GetInt32(10), r.GetInt32(11), r.Time(12), r.Time(13), r.StrN(14))
            { DependsOn = WorkflowValues.SplitDepends(r.StrN(15)), InheritedFrom = r.UuidN(16), HasResult = r.GetInt64(7) != 0 });
        var dependencies = new WorkflowStepPage.Dependencies(steps);
        if (dependencies.Roots.Length != 0)
        {
            // JoinDepends stores comma-separated hex IDs. Drive point lookups
            // from the frontier, not the run. UNION visits each ID only once.
            var edges = tx.Query(Q(tx, """
                WITH RECURSIVE edge(id) AS (
                    SELECT value FROM json_each(@roots)
                    UNION
                    SELECT j.value FROM edge e CROSS JOIN runwick_wf_waits w
                    CROSS JOIN json_each('["' || replace(w.depends_on, ',', '","') || '"]') j
                    WHERE w.run_id = @run AND w.wait_id = e.id AND w.depends_on <> ''
                )
                SELECT e.id, s.step_id IS NOT NULL, w.depends_on FROM edge e
                LEFT JOIN runwick_wf_steps s ON s.run_id = @run AND s.step_id = e.id
                LEFT JOIN runwick_wf_waits w ON w.run_id = @run AND w.wait_id = e.id
                WHERE s.step_id IS NOT NULL OR w.wait_id IS NOT NULL
                """).P("run", runId).Arr("roots", dependencies.Roots), r => (Id: r.GetString(0), Step: r.Bool(1), Depends: r.StrN(2)));
            dependencies.Add(edges);
        }

        return (WorkflowStepPage?)new WorkflowStepPage(head, steps, dependencies.Ids, dependencies.Waits, tx.Now);
    }, ct);

    /// <summary>A history page (24 §17.2) in SQL.</summary>
    public Task<WorkflowHistoryPage?> ReadHistoryAsync(Guid runId, (long Revision, Guid CommandId)? after, int limit, CancellationToken ct) => Budgeted(tx =>
    {
        if (PageHead(tx, runId) is not { } head)
        {
            return null;
        }

        if (head.DetailExpiredAt is not null)
        {
            return new WorkflowHistoryPage(head, [], tx.Now);
        }

        var history = tx.Query(Q(tx, $"""
            SELECT command_id, operation, actor_subject, actor_display, actor_scheme, reason, expected_revision, resulting_revision, generation, details,
                   occurred_at
            FROM runwick_wf_history WHERE run_id = @run{(after is null ? "" : " AND (resulting_revision, command_id) > (@after_revision, @after_id)")}
            ORDER BY resulting_revision, command_id LIMIT @limit
            """).P("run", runId).P("after_revision", after?.Revision ?? 0L).P("after_id", after?.CommandId).P("limit", limit),
            r => new WorkflowHistoryRow(r.Uuid(0), r.GetString(1), r.GetString(2), r.StrN(3), r.GetString(4), r.StrN(5), r.GetInt64(6),
                r.GetInt64(7), r.GetInt32(8), r.GetString(9), r.Time(10)));
        return (WorkflowHistoryPage?)new WorkflowHistoryPage(head, history, tx.Now);
    }, ct);

    public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct) => ReadRunAsync(runId, WorkflowProjection.Full, ct);

    public Task<WorkflowRunRead?> ReadRunMetadataAsync(Guid runId, CancellationToken ct) => ReadRunAsync(runId, WorkflowProjection.Metadata, ct);

    public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, WorkflowProjection projection, CancellationToken ct) => Budgeted(tx =>
    {
        var values = projection == WorkflowProjection.Full;
        var analysis = projection is WorkflowProjection.Comparison or WorkflowProjection.CriticalPath;
        // Without values a stored input or result reads as empty bytes (present, not read) and step and wait results as null.
        var (input, result, stepResult, waitResult) = values ? ("r.input", "r.result", "result", "result")
            : ("x''", "CASE WHEN r.result IS NULL THEN NULL ELSE x'' END", "NULL", "NULL");
        var head = tx.One(Q(tx, $"""
            SELECT {HeadColumns}, {input}, {result}, r.error_message, r.cleanup_error, r.compensation_error,
                CASE WHEN r.state = 'running' THEN (
                    SELECT j.workflow_steps FROM runwick_jobs j WHERE j.application = r.application AND j.job_id = r.owner_job
                      AND j.state = 'running' AND j.current_attempt_id = r.owner_attempt AND j.workflow_step_attempt = r.owner_attempt
                      AND j.lease_expires_at > @now) END, r.stop_before
            FROM runwick_wf_runs AS r WHERE r.run_id = @run AND r.application = @application
            """).P("run", runId).P("now", tx.Now), r => (Head: Head(r), Input: r.Blob(26), Result: r.IsDBNull(27) ? null : r.Blob(27), Error: r.StrN(28), Cleanup: r.StrN(29),
            Compensation: r.StrN(30), Running: r.StrN(31), Stop: r.StrN(32)));
        if (head.Head is null)
        {
            return null;
        }

        var attributes = analysis ? [] : tx.Query(Q(tx, "SELECT name, value FROM runwick_wf_attributes WHERE run_id = @run").P("run", runId), r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(x => x.Item1, x => x.Item2, StringComparer.Ordinal);
        if (!values && head.Head.DetailExpiredAt is not null)
        {
            return new WorkflowRunRead(head.Head, [], null, null, null, null, attributes, [], [], [], [], [], [], tx.Now);
        }

        // The WITHOUT ROWID table stores each run in (ordinal, step_id) order.
        var steps = tx.Query(Q(tx, $"""
            SELECT step_id, ordinal, kind, name, key, occurrence, state, {stepResult}, error_code, error_message, attempts, generation, created_at, completed_at,
                   result_type, depends_on, inherited_from, result IS NOT NULL, CASE WHEN state = 'failed' THEN digest END
            FROM runwick_wf_steps WHERE run_id = @run ORDER BY ordinal, step_id
            """).P("run", runId), r => new WorkflowStepRow(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.StrN(4), r.GetInt32(5),
            r.GetString(6), r.IsDBNull(7) ? null : r.Blob(7), r.StrN(8), r.StrN(9), r.GetInt32(10), r.GetInt32(11), r.Time(12), r.Time(13), r.StrN(14))
            {
                DependsOn = WorkflowValues.SplitDepends(r.StrN(15)), InheritedFrom = r.UuidN(16), HasResult = r.GetInt64(17) != 0,
                FailedDigest = r.IsDBNull(18) ? null : r.Blob(18),
            });
        var attempts = tx.Query(Q(tx, """
            SELECT step_id, attempt, started_at, ended_at, outcome, error_code, usage FROM runwick_wf_step_attempts WHERE run_id = @run
            ORDER BY started_at, step_id, attempt
            """).P("run", runId), r => new WorkflowAttemptRow(r.GetString(0), r.GetInt32(1), r.Time(2), r.Time(3), r.GetString(4), r.StrN(5),
            Worker.ResourceUsageJson.Read(r.StrN(6))));
        var activations = !values && projection != WorkflowProjection.CriticalPath ? [] : tx.Query(Q(tx, """
            SELECT seq, eligible_at, claimed_at, reason, wait_id FROM runwick_wf_activations WHERE run_id = @run ORDER BY seq
            """).P("run", runId), r => new WorkflowActivationRow(r.GetInt64(0), r.Time(1), r.Time(2), r.GetString(3), r.StrN(4)));
        var waits = projection == WorkflowProjection.Comparison ? [] : tx.Query(Q(tx, $"""
            SELECT wait_id, kind, event_name, due_at, state, child_id, {waitResult}, error_code, error_message, created_at, resolved_at, group_id, event_type,
                   depends_on, correlation_id
            FROM runwick_wf_waits WHERE run_id = @run ORDER BY created_at, wait_id
            """).P("run", runId), r => new WorkflowWaitRow(r.GetString(0), r.GetString(1), r.StrN(2), r.TimeN(3), r.GetString(4), r.UuidN(5),
            r.IsDBNull(6) ? null : r.Blob(6), r.StrN(7), r.StrN(8), r.Time(9), r.TimeN(10), r.StrN(11))
            { EventType = r.StrN(12), DependsOn = WorkflowValues.SplitDepends(r.StrN(13)), CorrelationId = r.StrN(14) });
        var inbox = !values ? [] : tx.Query(Q(tx, """
            SELECT seq, event_name, message_id, payload, accepted_at, consumed_by_wait FROM runwick_wf_inbox WHERE run_id = @run ORDER BY seq
            """).P("run", runId), r => new WorkflowInboxRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.Blob(3), r.Time(4), r.StrN(5)));
        var superseded = !values && projection != WorkflowProjection.StepDetail ? [] : tx.Query(Q(tx, """
            SELECT command_id, record_kind, record_id, generation, json_extract(data, '$.name'), json_extract(data, '$.state'),
                   json_extract(data, '$.attempts'), superseded_at
            FROM runwick_wf_superseded WHERE run_id = @run ORDER BY superseded_at, record_kind, record_id
            """).P("run", runId), r => new WorkflowSupersededRow(r.Uuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.StrN(4), r.StrN(5), r.IntN(6),
            r.Time(7)));
        var history = !values ? [] : tx.Query(Q(tx, """
            SELECT command_id, operation, actor_subject, actor_display, actor_scheme, reason, expected_revision, resulting_revision, generation, details,
                   occurred_at
            FROM runwick_wf_history WHERE run_id = @run ORDER BY resulting_revision, command_id
            """).P("run", runId), r => new WorkflowHistoryRow(r.Uuid(0), r.GetString(1), r.GetString(2), r.StrN(3), r.GetString(4), r.StrN(5), r.GetInt64(6),
            r.GetInt64(7), r.GetInt32(8), r.GetString(9), r.Time(10)));
        return new WorkflowRunRead(head.Head, head.Input, head.Result, head.Error, head.Cleanup, head.Compensation, attributes, steps, attempts, waits, inbox,
            superseded, history, tx.Now) { Activations = activations, RunningStepsJson = head.Running, StopBefore = head.Stop };
    }, ct);

    /// <summary>The workflow gauges' snapshot (24 §19.2) on the partial indexes <c>runwick_wf_runs_active</c> and <c>runwick_wf_waits_due</c>.</summary>
    public Task<WorkflowSample> SampleAsync(TimeSpan overdueAfter, CancellationToken ct) => Budgeted(tx =>
    {
        const string Active = "r.state IN ('ready', 'running', 'waiting', 'needs_attention')";
        var runs = tx.Query(Q(tx, $"""
            SELECT queue, state, count(*) FROM (SELECT r.queue, r.state FROM runwick_wf_runs AS r WHERE r.application = @application AND {Active} LIMIT @cap)
            GROUP BY 1, 2
            """).P("cap", WorkflowSample.MaxCount), r => (r.GetString(0), r.GetString(1), r.GetInt64(2)));
        var oldest = tx.Query(Q(tx, $"""
            SELECT r.queue, r.state, min(r.updated_at) FROM runwick_wf_runs AS r
            WHERE r.application = @application AND {Active} AND r.state IN ('ready', 'needs_attention') GROUP BY 1, 2
            """), r => (r.GetString(0), r.GetString(1), r.Time(2)));
        // SQLite preserves CROSS JOIN loop order. Start from the capped due
        // index, not every run in the application when nothing is overdue.
        var overdue = tx.Query(Q(tx, """
            SELECT r.queue, count(DISTINCT r.run_id) FROM (SELECT run_id FROM runwick_wf_waits WHERE state = 'open' AND due_at IS NOT NULL AND kind <> 'member' AND due_at <= @cutoff LIMIT @cap) AS w
            CROSS JOIN runwick_wf_runs AS r ON r.run_id = w.run_id AND r.application = @application AND r.state = 'waiting' GROUP BY 1
            """).P("cutoff", tx.Now - overdueAfter).P("cap", WorkflowSample.MaxCount), r => (r.GetString(0), r.GetInt64(1)));
        return new WorkflowSample(runs, oldest, overdue, tx.Now);
    }, ct);

    public Task<Guid?> FindByBusinessIdAsync(string name, string businessId, CancellationToken ct) => Budgeted(tx =>
        tx.One(Q(tx, "SELECT run_id FROM runwick_wf_bindings WHERE application = @application AND name = @name AND business_id = @business")
            .P("name", name).P("business", businessId), r => (Guid?)r.Uuid(0)), ct);

    public Task<string> AuditDisclosureAsync(Guid commandId, Guid runId, string operation, string target, ControlActor actor, CancellationToken ct)
    {
        if (SqliteStore.ValidateActor(actor) is { } invalid)
        {
            throw new ArgumentException(invalid, nameof(actor));
        }

        return InTransaction(tx =>
        {
            var expired = tx.One(Q(tx, "SELECT detail_expired_at IS NOT NULL FROM runwick_wf_runs WHERE run_id = @run AND application = @application")
                .P("run", runId), r => (bool?)r.Bool(0));
            if (expired is not false)
            {
                return expired is null ? "not_found" : "detail_expired";
            }

            tx.Exec(Q(tx, """
                INSERT INTO runwick_management_audit (application, command_id, operation, target_kind, target_id, actor_subject, actor_display, actor_scheme,
                    reason, details, occurred_at)
                VALUES (@application, @command, @operation, 'workflow', @target, @subject, @display, @scheme, @reason, @details, @now)
                ON CONFLICT DO NOTHING
                """).P("command", commandId).P("operation", operation).P("target", runId.ToString("D")).P("subject", actor.Subject)
                .P("display", actor.Display).P("scheme", actor.Scheme).P("reason", actor.Reason).P("details", new JsonObject { ["target"] = target })
                .P("now", tx.Now));
            return "disclosed";
        }, ct, SqLane.Background);
    }
}
