using System.Text.Json.Nodes;
using Npgsql;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Postgres.Store;

/// <summary>
/// Operator transitions (24 §13). Each command runs through the store's receipt protocol (<see cref="PgRunner"/>, the
/// <c>storage_commands</c> receipt of every revisioned control): the effect, a <c>wf_history</c> row and the receipt commit
/// together; a repeated command ID replays the recorded answer and writes nothing; a refusal rolls back with no receipt.
/// </summary>
internal sealed partial class PgWorkflowStore
{
    // A caller without its own deadline gets this one; the fingerprint then leaves it out, so a resend with the same ID replays.
    static readonly TimeSpan DefaultCommandWindow = TimeSpan.FromMinutes(1);

    public async Task<StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct)
    {
        if (PgStore.ValidateActor(command.Actor) is { } invalid)
        {
            return StoreReply<WorkflowControlResult>.NoEffect(StoreStatus.InvalidRequest, new StoreError("invalid_request", Detail: invalid), time.GetUtcNow());
        }

        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var storeId = await store.EnsureStoreIdAsync(App, ct).ConfigureAwait(false);
        var notAfter = PgTime.Floor(command.NotAfter ?? time.GetUtcNow() + DefaultCommandWindow);
        var fp = action.Fingerprint(storeId, App, command);
        return await runner.ExecuteAsync(new PgOp(App, command.CommandId, action.Kind, notAfter, fp, PgLane.Background, null),
            tx => DecideAsync(tx, command, action),
            (_, row) => Task.FromResult(StoreReply<WorkflowControlResult>.Applied(ReadResult(row.Result!), row.DecidedAt!.Value, replayed: true)),
            ct).ConfigureAwait(false);
    }

    static JsonObject WriteResult(WorkflowControlResult r) => new()
    {
        ["runId"] = r.RunId.ToString("D"), ["revision"] = r.Revision, ["generation"] = r.Generation, ["state"] = r.State, ["effect"] = r.Effect,
        ["newRunId"] = r.NewRunId?.ToString("D"),
    };

    static WorkflowControlResult ReadResult(JsonObject o) => new(Guid.Parse((string)o["runId"]!), (long)o["revision"]!, (int)o["generation"]!,
        (string)o["state"]!, (string)o["effect"]!, o["newRunId"] is { } n ? Guid.Parse((string)n!) : null);

    static PgOutcome<WorkflowControlResult> No(PgTx tx, StoreStatus status, string code, string? detail = null) =>
        new PgOutcome<WorkflowControlResult>.Rollback(tx.Reject<WorkflowControlResult>(status, code, detail: detail));

    async Task<PgOutcome<WorkflowControlResult>> DecideAsync(PgTx tx, WorkflowCommand c, WorkflowAction a)
    {
        var (conn, t, ct) = (tx.Connection, tx.Transaction, tx.Ct);
        var run = await Lock(conn, t, c.RunId, ct).ConfigureAwait(false);
        if (!await tx.DecideAsync().ConfigureAwait(false))
        {
            return No(tx, StoreStatus.CommandExpired, "command_expired");
        }

        if (run is null)
        {
            return No(tx, StoreStatus.NotFound, RunwickErrorCodes.WorkflowNotFound);
        }

        if (run.Revision != c.ExpectedRevision || (c.ExpectedGeneration is { } g && g != run.Generation))
        {
            return new PgOutcome<WorkflowControlResult>.Rollback(StoreReply<WorkflowControlResult>.NoEffect(StoreStatus.VersionConflict,
                new StoreError("revision_conflict", ActualRevision: run.Revision, Detail: $"actual={run.Generation}/{run.Revision}"), tx.Now));
        }

        // Retention marked the run (24 §17.6): the steps and input a rerun, fork or compensation would use are being deleted.
        if (run.DetailExpired && a.Kind is WorkflowAction.Rerun or WorkflowAction.Fork or WorkflowAction.Compensate)
        {
            return No(tx, StoreStatus.InvalidState, "detail_expired");
        }

        var id = c.RunId;
        var details = new JsonObject();
        string effect;
        Guid? created = null;
        var closed = Closed(run);
        var canResume = WorkflowAction.CanResume(run.Paused, run.StopBefore, closed);
        switch (a.Kind)
        {
            case WorkflowAction.Pause:
                if (closed || canResume)
                {
                    return No(tx, StoreStatus.InvalidState, canResume ? "workflow_paused" : "workflow_run_closed");
                }

                if (a.StepId is { } stopName)
                {
                    await Exec(conn, t, "UPDATE runwick.wf_runs SET stop_before = @stopName WHERE run_id = @run", ct, ("run", id), ("stopName", stopName)).ConfigureAwait(false);
                    details["stopBefore"] = stopName;
                    effect = "stop_requested";
                    break;
                }

                await Exec(conn, t, "UPDATE runwick.wf_runs SET paused_at = now() WHERE run_id = @run", ct, ("run", id)).ConfigureAwait(false);
                effect = run.State == "running" ? "pause_requested" : "paused"; // an owned body runs on to its next park or finish
                break;

            case WorkflowAction.Resume:
                if (!canResume)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_not_paused");
                }

                await Exec(conn, t, "UPDATE runwick.wf_runs SET paused_at = NULL, stop_before = NULL WHERE run_id = @run", ct, ("run", id)).ConfigureAwait(false);
                if (run.Paused && run.State == "ready")
                {
                    await Ready(conn, t, id, run, bump: true, ct, force: true).ConfigureAwait(false); // the held wake, once
                }

                effect = "resumed";
                break;

            case WorkflowAction.Cancel:
                if (Closed(run) || run.AbandonReason is not null)
                {
                    return No(tx, StoreStatus.InvalidState, Closed(run) ? "workflow_run_closed" : "workflow_abandoned");
                }

                await Abandon(conn, t, id, run, "cancelled", ct).ConfigureAwait(false);
                effect = run.State == "running" ? "cancel_requested" : "cancelled";
                break;

            case WorkflowAction.Wake:
            {
                // Only an open sleep of a waiting run; it resolves as its timer would, and its timer activation then finds it closed.
                var kind = (await Rows(conn, t, "SELECT kind FROM runwick.wf_waits WHERE run_id = @run AND wait_id = @wait AND state = 'open'",
                    r => r.GetString(0), ct, ("run", id), ("wait", a.WaitId)).ConfigureAwait(false)).SingleOrDefault();
                if (kind != "sleep" || run.State != "waiting" || run.AbandonReason is not null)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_wait_not_open", a.WaitId);
                }

                await Exec(conn, t, "UPDATE runwick.wf_waits SET state = 'resolved', resolved_at = now() WHERE run_id = @run AND wait_id = @wait", ct,
                    ("run", id), ("wait", a.WaitId)).ConfigureAwait(false);
                await Woke(conn, t, id, a.WaitId!, ct).ConfigureAwait(false);
                await Ready(conn, t, id, run, bump: true, ct).ConfigureAwait(false);
                details["wait"] = a.WaitId;
                effect = run.Paused ? "woken_paused" : "woken";
                break;
            }

            case WorkflowAction.RetryStep or WorkflowAction.SupplyResult:
            {
                if (run.State != "needs_attention" || run.AbandonReason is not null || run.Compensating)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_not_needs_attention");
                }

                var step = (await Rows(conn, t, """
                    SELECT kind, name, key, occurrence, digest, state, attempts, created_at, ordinal, result_type, depends_on
                    FROM runwick.wf_steps WHERE run_id = @run AND step_id = @step AND kind = 'step'
                    """, r => (Kind: r.GetString(0), Name: r.GetString(1), Key: Text(r, 2), Occurrence: r.GetInt32(3), Digest: (byte[])r[4],
                    State: r.GetString(5), Attempts: r.GetInt32(6), Created: r.GetFieldValue<DateTimeOffset>(7), Ordinal: r.GetInt32(8),
                    Type: Text(r, 9), Depends: Text(r, 10)), ct,
                    ("run", id), ("step", a.StepId)).ConfigureAwait(false)).SingleOrDefault();
                if (step.Name is null)
                {
                    return No(tx, StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (step.State != "failed")
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_step_not_failed");
                }

                var supply = a.Kind == WorkflowAction.SupplyResult;
                if (supply && !a.CanSupply(step.Type, step.Digest))
                {
                    return No(tx, StoreStatus.InvalidRequest, "workflow_result_type_mismatch", $"Step '{step.Name}' was not declared with {a.ResultType}.");
                }

                // The failed row moves to the superseded history; its attempts stay, and the budget counts from there (24 §13.3).
                await SupersedeSteps(conn, t, id, c.CommandId, "step_id = @step", ct, ("step", a.StepId)).ConfigureAwait(false);
                if (supply)
                {
                    await Exec(conn, t, """
                        INSERT INTO runwick.wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, attempts, generation,
                            created_at, completed_at, result_type, depends_on)
                        VALUES (@run, @step, @ordinal, @kind, @name, @key, @occurrence, @digest, 'succeeded', @result, @attempts, @generation, @created, now(),
                            @type::text, @depends::text)
                        """, ct, ("run", id), ("step", a.StepId), ("ordinal", step.Ordinal), ("kind", step.Kind), ("name", step.Name), ("key", step.Key),
                        ("occurrence", step.Occurrence), ("digest", step.Digest), ("result", a.Value), ("attempts", step.Attempts),
                        ("generation", run.Generation), ("created", step.Created), ("type", step.Type), ("depends", step.Depends)).ConfigureAwait(false);
                }

                await Exec(conn, t, "UPDATE runwick.wf_runs SET error_code = NULL, error_message = NULL WHERE run_id = @run", ct, ("run", id)).ConfigureAwait(false);
                await Ready(conn, t, id, run, bump: true, ct).ConfigureAwait(false);
                details["step"] = a.StepId;
                effect = supply ? "result_supplied" : "retrying";
                break;
            }

            case WorkflowAction.Rerun:
            {
                if (await Plan(conn, t, id, run, a.StepId!, rerun: true, ct).ConfigureAwait(false) is not { } plan)
                {
                    return No(tx, StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (plan.Blockers.Count > 0)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_rerun_blocked", string.Join(",", plan.Blockers));
                }

                // Generation advances in place: the selected step and later work become history; one-shot messages they consumed
                // stay consumed (their link is renamed), so a fresh delivery is needed (24 §13.4).
                await SupersedeSteps(conn, t, id, c.CommandId, "kind = 'step' AND ordinal >= @ordinal", ct, ("ordinal", plan.Ordinal)).ConfigureAwait(false);
                await Exec(conn, t, """
                    WITH moved AS (DELETE FROM runwick.wf_waits WHERE run_id = @run AND wait_id = ANY(@waits) RETURNING *)
                    INSERT INTO runwick.wf_superseded (run_id, command_id, record_kind, record_id, generation, data, superseded_at)
                    SELECT m.run_id, @command, 'wait', m.wait_id, @generation, to_jsonb(m), now() FROM moved AS m
                    """, ct, ("run", id), ("waits", plan.Waits.ToArray()), ("command", c.CommandId), ("generation", run.Generation)).ConfigureAwait(false);
                await Exec(conn, t, """
                    UPDATE runwick.wf_inbox SET consumed_by_wait = consumed_by_wait || '/' || @generation::text
                    WHERE run_id = @run AND consumed_by_wait = ANY(@waits)
                    """, ct, ("run", id), ("waits", plan.Waits.ToArray()), ("generation", run.Generation)).ConfigureAwait(false);
                await Exec(conn, t, """
                    UPDATE runwick.wf_runs SET stop_before = NULL, generation = generation + 1, result = NULL, error_code = NULL, error_message = NULL, completed_at = NULL,
                        compensation_state = NULL, compensation_steps = NULL, compensation_error = NULL, prior_state = NULL
                    WHERE run_id = @run
                    """, ct, ("run", id)).ConfigureAwait(false);
                await Ready(conn, t, id, run, bump: true, ct).ConfigureAwait(false);
                details["step"] = a.StepId;
                details["fromGeneration"] = run.Generation;
                details["invalidated"] = plan.Invalidated.Count;
                effect = "rerun";
                break;
            }

            case WorkflowAction.Fork:
            {
                if (await Plan(conn, t, id, run, a.StepId!, rerun: false, ct).ConfigureAwait(false) is not { } plan)
                {
                    return No(tx, StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (plan.Blockers.Count > 0)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_fork_blocked", string.Join(",", plan.Blockers));
                }

                var input = (await Rows(conn, t, "SELECT input FROM runwick.wf_runs WHERE run_id = @run", r => (byte[])r[0], ct, ("run", id))
                    .ConfigureAwait(false)).Single();
                // The queue is the one WorkflowControl proposed and management authorized Start on (24 §17.1), never the source's; the
                // binding carries the start fingerprint an identical later start computes (24 §3).
                var next = a.NewRun! with { Input = input, InputDigest = WorkflowValues.StartDigest(input, a.NewRun.Version, a.NewRun.Queue, a.NewRun.Timeout) };
                if (!await Bind(conn, t, next, ct).ConfigureAwait(false))
                {
                    return No(tx, StoreStatus.UniquenessConflict, RunwickErrorCodes.WorkflowStartConflict);
                }

                await InsertRun(conn, t, next, null, null, null, 0, ct, id, "fork", a.StepId).ConfigureAwait(false);

                // Results before the cut and recorded decisions only, each marked as inherited from the source: never a wait (a timer, a
                // child's result, a timeout, an approval) or a message, which the fork meets afresh, and never the right to undo an
                // inherited effect, which stays the source's (24 §13.5).
                await Exec(conn, t, """
                    INSERT INTO runwick.wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, error_code, error_message,
                        attempts, generation, created_at, completed_at, result_type, depends_on, inherited_from)
                    SELECT @next, step_id, ordinal, kind, name, key, occurrence, digest, state, result, error_code, error_message, attempts, 1,
                        created_at, completed_at, result_type, depends_on, coalesce(inherited_from, @run)
                    FROM runwick.wf_steps WHERE run_id = @run AND ((kind = 'step' AND ordinal < @ordinal) OR (kind = 'patch' AND ordinal <= @ordinal))
                    """, ct, ("run", id), ("next", next.RunId), ("ordinal", plan.Ordinal)).ConfigureAwait(false);
                await CopyAttributes(conn, t, id, next.RunId, ct).ConfigureAwait(false);
                details["step"] = a.StepId;
                details["newRunId"] = next.RunId.ToString("D");
                (effect, created) = ("forked", next.RunId);
                break;
            }

            case WorkflowAction.EditAndRerun:
            {
                var next = a.NewRun!;
                if (!await Bind(conn, t, next, ct).ConfigureAwait(false))
                {
                    return No(tx, StoreStatus.UniquenessConflict, RunwickErrorCodes.WorkflowStartConflict);
                }

                await InsertRun(conn, t, next, null, null, null, 0, ct, id, "edit").ConfigureAwait(false);
                await CopyAttributes(conn, t, id, next.RunId, ct).ConfigureAwait(false);
                details["newRunId"] = next.RunId.ToString("D");
                (effect, created) = ("edited", next.RunId);
                break;
            }

            case WorkflowAction.Compensate:
            {
                if (run.Compensating || run.State is not ("needs_attention" or "failed" or "completed" or "cancelled" or "timed_out"))
                {
                    return No(tx, StoreStatus.InvalidState, run.Compensating ? "workflow_compensation_in_progress" : "workflow_not_quiescent");
                }

                var targets = await Rows(conn, t, """
                    SELECT step_id, ordinal, name, state, generation, inherited_from IS NOT NULL FROM runwick.wf_steps
                    WHERE run_id = @run AND kind = 'step' AND step_id = ANY(@steps)
                    ORDER BY ordinal DESC
                    """, r => (Id: r.GetString(0), Ordinal: r.GetInt32(1), Name: r.GetString(2), State: r.GetString(3), Generation: r.GetInt32(4),
                        Inherited: r.GetBoolean(5)), ct,
                    ("run", id), ("steps", a.Steps!.ToArray())).ConfigureAwait(false);
                if (targets.Count != a.Steps!.Count)
                {
                    return No(tx, StoreStatus.NotFound, "workflow_step_not_found");
                }

                var undone = await Rows(conn, t, "SELECT name || '/' || occurrence FROM runwick.wf_steps WHERE run_id = @run AND kind = 'undone'",
                    r => r.GetString(0), ct, ("run", id)).ConfigureAwait(false);
                foreach (var target in targets)
                {
                    if (target.State is not ("succeeded" or "pending")) // a pending effect may have happened: it can be undone (24 §2.5)
                    {
                        return No(tx, StoreStatus.InvalidState, "workflow_step_not_succeeded", target.Name);
                    }

                    if (target.Inherited)
                    {
                        return No(tx, StoreStatus.InvalidState, "workflow_step_inherited", target.Name); // the source's effect: only it may undo it
                    }

                    if (!a.Undoable!.Contains(target.Name))
                    {
                        return No(tx, StoreStatus.InvalidRequest, "workflow_compensation_unregistered", target.Name);
                    }

                    if (undone.Contains(target.Id + "/" + target.Generation))
                    {
                        return No(tx, StoreStatus.InvalidState, "workflow_step_compensated", target.Name);
                    }
                }

                // A failed undo of an earlier request runs again with a fresh budget; finished undo steps replay.
                await SupersedeSteps(conn, t, id, c.CommandId, "kind = 'undo' AND state = 'failed'", ct).ConfigureAwait(false);
                await Exec(conn, t, """
                    UPDATE runwick.wf_runs SET compensation_state = 'requested', compensation_steps = @steps, compensation_error = NULL, prior_state = state
                    WHERE run_id = @run
                    """, ct, ("run", id), ("steps", targets.Select(x => x.Id).ToArray())).ConfigureAwait(false);
                await Ready(conn, t, id, run, bump: true, ct).ConfigureAwait(false);
                details["steps"] = new JsonArray([.. targets.Select(x => JsonValue.Create(x.Name))]);
                effect = "compensation_requested";
                break;
            }

            default:
                return No(tx, StoreStatus.InvalidRequest, "invalid_request", a.Kind);
        }

        var after = (await Rows(conn, t, """
            UPDATE runwick.wf_runs SET revision = revision + 1, updated_at = now() WHERE run_id = @run RETURNING revision, generation, state
            """, r => (Revision: r.GetInt64(0), Generation: r.GetInt32(1), State: r.GetString(2)), ct, ("run", id)).ConfigureAwait(false)).Single();
        details["effect"] = effect;
        // Edit with replacement input remains available after expiry. Only
        // the audit and receipt survive on the source (24 §17.6).
        if (!run.DetailExpired)
        {
            await Exec(conn, t, """
                INSERT INTO runwick.wf_history (run_id, command_id, operation, actor_subject, actor_display, actor_scheme, reason, expected_revision,
                    resulting_revision, generation, details, occurred_at)
                VALUES (@run, @command, @operation, @subject, @display::text, @scheme, @reason::text, @expected, @resulting, @generation, @details::jsonb, now())
                """, ct, ("run", id), ("command", c.CommandId), ("operation", a.Kind), ("subject", c.Actor.Subject), ("display", c.Actor.Display),
                ("scheme", c.Actor.Scheme), ("reason", c.Actor.Reason), ("expected", c.ExpectedRevision), ("resulting", after.Revision),
                ("generation", after.Generation), ("details", details.ToJsonString())).ConfigureAwait(false);
        }

        // The management audit row of the command (24 §17.3), in the same transaction: a replay writes neither again.
        await Exec(conn, t, """
            INSERT INTO runwick.management_audit (application, command_id, operation, target_kind, target_id, actor_subject, actor_display, actor_scheme,
                reason, expected_revision, resulting_revision, details, occurred_at)
            VALUES (@app, @command, @operation, 'workflow', @target, @subject, @display::text, @scheme, @reason::text, @expected, @resulting, @details::jsonb, now())
            """, ct, ("app", App), ("command", c.CommandId), ("operation", a.Kind), ("target", id.ToString("D")), ("subject", c.Actor.Subject),
            ("display", c.Actor.Display), ("scheme", c.Actor.Scheme), ("reason", c.Actor.Reason), ("expected", c.ExpectedRevision),
            ("resulting", after.Revision), ("details", WorkflowValues.AuditDetails(details, after.Generation).ToJsonString())).ConfigureAwait(false);
        var result = new WorkflowControlResult(id, after.Revision, after.Generation, after.State, effect, created);
        return new PgOutcome<WorkflowControlResult>.Commit(StoreReply<WorkflowControlResult>.Applied(result, tx.Now), WriteResult(result));
    }

    /// <summary>Moves step rows to the superseded history (24 §13): whole rows, keyed by the command that replaced them.</summary>
    static Task<int> SupersedeSteps(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, Guid command, string where, CancellationToken ct,
        params (string, object?)[] parameters) =>
        Exec(conn, tx, $"""
            WITH moved AS (DELETE FROM runwick.wf_steps WHERE run_id = @run AND {where} RETURNING *)
            INSERT INTO runwick.wf_superseded (run_id, command_id, record_kind, record_id, generation, data, superseded_at)
            SELECT m.run_id, @command, 'step', m.step_id, m.generation, to_jsonb(m), now() FROM moved AS m
            """, ct, [("run", runId), ("command", command), .. parameters]);

    static async Task<bool> Bind(NpgsqlConnection conn, NpgsqlTransaction tx, NewRun run, CancellationToken ct) =>
        await Exec(conn, tx, """
            INSERT INTO runwick.wf_bindings (application, name, business_id, run_id, input_digest, created_at)
            VALUES (@app, @name, @business, @run, @digest, now()) ON CONFLICT DO NOTHING
            """, ct, ("app", run.Application), ("name", run.Name), ("business", run.BusinessId), ("run", run.RunId), ("digest", run.InputDigest))
            .ConfigureAwait(false) == 1;

    static Task<int> CopyAttributes(NpgsqlConnection conn, NpgsqlTransaction tx, Guid from, Guid to, CancellationToken ct) =>
        Exec(conn, tx, "INSERT INTO runwick.wf_attributes (run_id, name, value) SELECT @to, name, value FROM runwick.wf_attributes WHERE run_id = @from",
            ct, ("from", from), ("to", to));

    /// <summary>A cut at a step (24 §13.4): what is inherited, what is invalidated, and what blocks it.</summary>
    sealed record CutPlan(int Ordinal, DateTimeOffset Completed, List<string> Inherited, List<string> Invalidated, List<string> Waits,
        List<string> FreshInput, List<string> Children, List<string> ChildJobs, List<string> Blockers);

    /// <summary>
    /// The cut at <paramref name="stepId"/>: steps before it (call order) are inherited, it and later steps are invalidated, and waits
    /// created after it finished are superseded. A cut is ambiguous when call order and completion order disagree across it (parallel
    /// steps). <paramref name="rerun"/> adds the in-place blockers: a run that is not quiescent, a live child, an active cleanup or
    /// compensation, a continued run and a child run whose result its parent already has.
    /// </summary>
    static async Task<CutPlan?> Plan(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId, RunRef run, string stepId, bool rerun, CancellationToken ct)
    {
        var steps = await Rows(conn, tx, "SELECT step_id, ordinal, completed_at, state FROM runwick.wf_steps WHERE run_id = @run AND kind = 'step' ORDER BY ordinal",
            r => (Id: r.GetString(0), Ordinal: r.GetInt32(1), Completed: r.GetFieldValue<DateTimeOffset>(2), State: r.GetString(3)), ct, ("run", runId))
            .ConfigureAwait(false);
        if (steps.FirstOrDefault(s => s.Id == stepId) is not { Id: not null } sel)
        {
            return null;
        }

        var waits = await Rows(conn, tx, "SELECT wait_id, kind, event_name, state, child_id, created_at, correlation_id IS NOT NULL FROM runwick.wf_waits WHERE run_id = @run",
            r => (Id: r.GetString(0), Kind: r.GetString(1), Event: Text(r, 2), State: r.GetString(3), Child: r.IsDBNull(4) ? (Guid?)null : r.GetGuid(4),
                Created: r.GetFieldValue<DateTimeOffset>(5), Correlated: r.GetBoolean(6)), ct, ("run", runId)).ConfigureAwait(false);
        var blockers = new List<string>();
        if (rerun)
        {
            if (run.State is "ready" or "running")
            {
                blockers.Add("run_not_quiescent");
            }

            if (run.State == "continued")
            {
                blockers.Add("superseded_chain_member");
            }

            if (run.State is "cancelled" or "timed_out")
            {
                blockers.Add("run_abandoned");
            }
            else if (run.AbandonReason is not null)
            {
                blockers.Add("active_cleanup");
            }

            if (run.Compensating)
            {
                blockers.Add("compensation_in_progress");
            }

            if (waits.Any(w => w.Kind is "job" or "workflow" && w.State == "open"))
            {
                blockers.Add("live_child");
            }

            if (run.ParentRun is not null && Terminal(run.State))
            {
                blockers.Add("result_delivered_to_parent");
            }
        }

        if (steps.Any(s => (s.Ordinal < sel.Ordinal && s.Completed > sel.Completed) || (s.Ordinal > sel.Ordinal && s.Completed < sel.Completed)))
        {
            blockers.Add("ambiguous_parallel_cut");
        }

        // A pending step before the cut may have taken effect without its result: replayed past the cut (under a fork's new identity)
        // it could happen twice. Its outcome is reconciled first (24 §13.4, §13.5).
        if (steps.Any(s => s.Ordinal < sel.Ordinal && s.State == "pending"))
        {
            blockers.Add("pending_step_before_cut");
        }

        // A fork copies no wait (24 §13.5): it meets every wait of the run again, those before the cut included.
        var later = rerun ? waits.Where(w => w.Created >= sel.Completed).ToList() : waits;
        // The workflow cannot prove which earlier step sent the request.
        // Do not reopen its reply address while retaining a potential sender.
        if (steps.Any(s => s.Ordinal < sel.Ordinal) && later.Any(w => w.Correlated))
        {
            blockers.Add("correlated_request_before_cut");
        }

        return new CutPlan(sel.Ordinal, sel.Completed,
            [.. steps.Where(s => s.Ordinal < sel.Ordinal).Select(s => s.Id)],
            [.. steps.Where(s => s.Ordinal >= sel.Ordinal).Select(s => s.Id)],
            [.. later.Select(w => w.Id)],
            [.. later.Where(w => w.Kind is "event" or "read" or "member").Select(w => w.Event!).Distinct()],
            [.. later.Where(w => w.Child is not null).Select(w => w.Child!.Value.ToString("D"))],
            [.. later.Where(w => w.Kind == "job" && w.Child is not null).Select(w => w.Child!.Value.ToString("D"))],
            blockers);
    }

    public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork, CancellationToken ct) => Budgeted<RerunPreview?>(async (conn, tx) =>
    {
        if ((await Rows(conn, tx, $"SELECT {RunRefColumns} FROM runwick.wf_runs WHERE run_id = @run AND application = @app", ReadRef, ct,
            ("run", runId), ("app", App)).ConfigureAwait(false)).SingleOrDefault() is not { } run)
        {
            return null;
        }

        if (run.DetailExpired)
        {
            return new RerunPreview(runId, run.Revision, run.Generation, stepId, [], [], [], [], ["detail_expired"]);
        }

        var plan = await Plan(conn, tx, runId, run, stepId, rerun: !fork, ct).ConfigureAwait(false);
        return plan is null
            ? new RerunPreview(runId, run.Revision, run.Generation, stepId, [], [], [], [], ["step_not_found"])
            : new RerunPreview(runId, run.Revision, run.Generation, stepId, plan.Inherited, plan.Invalidated, plan.FreshInput, plan.Children, plan.Blockers)
            {
                ChildJobs = plan.ChildJobs,
            };
    }, ct);

    public Task EndCompensationAsync(Guid runId, Guid attemptId, string? error, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => InTransaction(async (conn, tx) =>
    {
        var run = await Fence(conn, tx, runId, attemptId, ct).ConfigureAwait(false);
        var prior = run.PriorState ?? "failed";
        await SaveAttributes(conn, tx, runId, attributes, ct).ConfigureAwait(false);

        // The run gets its earlier state and outcome back. A reason latched (or a deadline passed) meanwhile on a run that was not
        // terminal wakes it for its cleanup now (24 §8).
        var wake = !Terminal(prior) && (run.AbandonReason is not null || run.Due);
        await Exec(conn, tx, """
            UPDATE runwick.wf_runs SET state = @prior, prior_state = NULL, compensation_steps = NULL, owner_attempt = NULL, owner_job = NULL,
                compensation_state = CASE WHEN @error::text IS NULL THEN 'completed' ELSE 'failed' END, compensation_error = @error::text,
                abandon_reason = coalesce(abandon_reason, CASE WHEN @wake THEN 'timed_out' END), revision = revision + 1, updated_at = now()
            WHERE run_id = @run
            """, ct, ("run", runId), ("prior", prior), ("error", error), ("wake", wake)).ConfigureAwait(false);
        if (wake)
        {
            // The waits left open while the compensation ran (an abandonment never retires a compensation's waits) are retired now.
            await RetireWaits(conn, tx, runId, ct).ConfigureAwait(false);
            await Ready(conn, tx, runId, run, bump: true, ct, force: true).ConfigureAwait(false);
        }

        await Complete(attemptScope, tx, ct).ConfigureAwait(false);
        return true;
    }, ct);

    public Task<IReadOnlyList<Guid>> FindByAttributesAsync(IReadOnlyDictionary<string, string> attributes, IReadOnlyList<string>? queues, int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        if (attributes.Count is < 1 or > WorkflowValues.MaxAttributes)
        {
            throw new ArgumentException($"Filter by 1 to {WorkflowValues.MaxAttributes} attributes.", nameof(attributes));
        }

        // The first attribute drives the (name, value, run_id) index in run order; the others are checked through the primary key.
        var pairs = attributes.ToList();
        var more = string.Concat(pairs.Skip(1).Select((_, i) =>
            $" AND EXISTS (SELECT 1 FROM runwick.wf_attributes AS b{i} WHERE b{i}.run_id = a.run_id AND b{i}.name = @n{i + 1} AND b{i}.value = @v{i + 1})"));
        var parameters = new List<(string, object?)> { ("app", App), ("limit", Math.Clamp(limit, 1, 200)), ("queues", queues?.ToArray()) };
        for (var i = 0; i < pairs.Count; i++)
        {
            parameters.Add(("n" + i, pairs[i].Key));
            parameters.Add(("v" + i, pairs[i].Value));
        }

        return InTransaction<IReadOnlyList<Guid>>(async (conn, tx) => await Rows(conn, tx, $"""
            SELECT a.run_id FROM runwick.wf_attributes AS a JOIN runwick.wf_runs AS r ON r.run_id = a.run_id AND r.application = @app
            WHERE a.name = @n0 AND a.value = @v0{more}{(queues is null ? "" : " AND r.queue = ANY(@queues)")}
            ORDER BY a.run_id DESC LIMIT @limit
            """, r => r.GetGuid(0), ct, [.. parameters]).ConfigureAwait(false), ct);
    }
}
