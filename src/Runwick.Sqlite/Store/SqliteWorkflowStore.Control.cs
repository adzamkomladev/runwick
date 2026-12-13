using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Runwick.Protocol;
using Runwick.Serialization;
using Runwick.Workflows;

namespace Runwick.Sqlite.Store;

/// <summary>
/// Operator transitions (24 §13), as PgWorkflowStore.Control: each command runs the store's receipt protocol
/// (<see cref="SqRunner.ExecuteIn{T}"/>) inside one writer transaction: the effect, a <c>runwick_wf_history</c> row and the receipt
/// commit together; a repeated command ID replays the recorded answer; a refusal rolls back with no receipt.
/// </summary>
internal sealed partial class SqliteWorkflowStore
{
    static readonly TimeSpan DefaultCommandWindow = TimeSpan.FromMinutes(1);

    public async Task<StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct)
    {
        if (SqliteStore.ValidateActor(command.Actor) is { } invalid)
        {
            return StoreReply<WorkflowControlResult>.NoEffect(StoreStatus.InvalidRequest, new StoreError("invalid_request", Detail: invalid), time.GetUtcNow());
        }

        var storeId = (await runtime.EnsureReadyAsync(ct).ConfigureAwait(false)).StoreId;
        var notAfter = SqTime.Floor(command.NotAfter ?? time.GetUtcNow() + DefaultCommandWindow);
        var fp = CommandEnvelopes.Fingerprint(storeId, App, action.Kind, command.CommandId, command.NotAfter ?? DateTimeOffset.UnixEpoch, Intent(command, action));
        var op = new SqOp(App, command.CommandId, action.Kind, notAfter, fp, SqLane.Background, storeId);
        return await InTransaction(op, tx => runner.ExecuteIn(tx, t => Decide(t, command, action),
            (_, row) => StoreReply<WorkflowControlResult>.Applied(ReadResult(row.Result!), row.DecidedAt!.Value, replayed: true)), ct).ConfigureAwait(false);
    }

    /// <summary>The command's intent: everything the caller chose, nothing generated per call (the new run's ID).</summary>
    static CanonicalValue Intent(WorkflowCommand c, WorkflowAction a) => CanonicalValue.Object()
        .Add("actor", CommandEnvelopes.Actor(c.Actor))
        .Add("businessId", a.BusinessId)
        .Add("expectedGeneration", c.ExpectedGeneration ?? 0)
        .Add("expectedRevision", c.ExpectedRevision)
        .Add("input", a.NewRun is { Input.Length: > 0 } run ? Convert.ToHexStringLower(run.InputDigest) : null)
        .Add("resultType", a.ResultType)
        .Add("run", Fingerprints.Uuid(c.RunId))
        .Add("step", a.StepId)
        .Add("steps", a.Steps is null ? null : string.Join(",", a.Steps))
        .Add("value", a.Value is null ? null : Convert.ToHexStringLower(SHA256.HashData(a.Value)))
        .Add("wait", a.WaitId)
        .Build();

    static JsonObject WriteResult(WorkflowControlResult r) => new()
    {
        ["runId"] = r.RunId.ToString("D"), ["revision"] = r.Revision, ["generation"] = r.Generation, ["state"] = r.State, ["effect"] = r.Effect,
        ["newRunId"] = r.NewRunId?.ToString("D"),
    };

    static WorkflowControlResult ReadResult(JsonObject o) => new(Guid.Parse((string)o["runId"]!), (long)o["revision"]!, (int)o["generation"]!,
        (string)o["state"]!, (string)o["effect"]!, o["newRunId"] is { } n ? Guid.Parse((string)n!) : null);

    static SqOutcome<WorkflowControlResult> No(SqTx tx, StoreStatus status, string code, string? detail = null) =>
        new SqOutcome<WorkflowControlResult>.Rollback(tx.Reject<WorkflowControlResult>(status, code, detail: detail));

    SqOutcome<WorkflowControlResult> Decide(SqTx tx, WorkflowCommand c, WorkflowAction a)
    {
        var run = Lock(tx, c.RunId);
        if (!tx.Decide())
        {
            return No(tx, StoreStatus.CommandExpired, "command_expired");
        }

        if (run is null)
        {
            return No(tx, StoreStatus.NotFound, RunwickErrorCodes.WorkflowNotFound);
        }

        if (run.Revision != c.ExpectedRevision || (c.ExpectedGeneration is { } g && g != run.Generation))
        {
            return new SqOutcome<WorkflowControlResult>.Rollback(StoreReply<WorkflowControlResult>.NoEffect(StoreStatus.VersionConflict,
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
        switch (a.Kind)
        {
            case WorkflowAction.Pause:
                if (Closed(run) || run.Paused)
                {
                    return No(tx, StoreStatus.InvalidState, run.Paused ? "workflow_paused" : "workflow_run_closed");
                }

                tx.Exec(Q(tx, "UPDATE runwick_wf_runs SET paused_at = @now WHERE run_id = @run").P("run", id).P("now", tx.Now));
                effect = run.State == "running" ? "pause_requested" : "paused"; // an owned body runs on to its next park or finish
                break;

            case WorkflowAction.Resume:
                if (!run.Paused)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_not_paused");
                }

                tx.Exec(Q(tx, "UPDATE runwick_wf_runs SET paused_at = NULL WHERE run_id = @run").P("run", id));
                if (run.State == "ready")
                {
                    Ready(tx, id, run, bump: true, force: true); // the held wake, once
                }

                effect = "resumed";
                break;

            case WorkflowAction.Cancel:
                if (Closed(run) || run.AbandonReason is not null)
                {
                    return No(tx, StoreStatus.InvalidState, Closed(run) ? "workflow_run_closed" : "workflow_abandoned");
                }

                Abandon(tx, id, run, "cancelled");
                effect = run.State == "running" ? "cancel_requested" : "cancelled";
                break;

            case WorkflowAction.Wake:
            {
                // Only an open sleep of a waiting run; it resolves as its timer would, and its timer activation then finds it closed.
                var kind = tx.One(Q(tx, "SELECT kind FROM runwick_wf_waits WHERE run_id = @run AND wait_id = @wait AND state = 'open'")
                    .P("run", id).P("wait", a.WaitId), r => r.GetString(0));
                if (kind != "sleep" || run.State != "waiting" || run.AbandonReason is not null)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_wait_not_open", a.WaitId);
                }

                tx.Exec(Q(tx, "UPDATE runwick_wf_waits SET state = 'resolved', resolved_at = @now WHERE run_id = @run AND wait_id = @wait")
                    .P("run", id).P("wait", a.WaitId).P("now", tx.Now));
                Woke(tx, id, a.WaitId!);
                Ready(tx, id, run, bump: true);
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

                var step = tx.One(Q(tx, """
                    SELECT kind, name, key, occurrence, digest, state, attempts, created_at, ordinal, result_type, depends_on
                    FROM runwick_wf_steps WHERE run_id = @run AND step_id = @step AND kind = 'step'
                    """).P("run", id).P("step", a.StepId), r => (Kind: r.GetString(0), Name: r.GetString(1), Key: r.StrN(2), Occurrence: r.GetInt32(3),
                    Digest: r.Blob(4), State: r.GetString(5), Attempts: r.GetInt32(6), Created: r.Time(7), Ordinal: r.GetInt32(8), Type: r.StrN(9),
                    Depends: r.StrN(10)));
                if (step.Name is null)
                {
                    return No(tx, StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (step.State != "failed")
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_step_not_failed");
                }

                var supply = a.Kind == WorkflowAction.SupplyResult;
                if (supply && !WorkflowValues.StepDigest(step.Kind, step.Name, step.Key, step.Occurrence, a.ResultType!).AsSpan().SequenceEqual(step.Digest))
                {
                    return No(tx, StoreStatus.InvalidRequest, "workflow_result_type_mismatch", $"Step '{step.Name}' was not declared with {a.ResultType}.");
                }

                // The failed row moves to the superseded history; its attempts stay, and the budget counts from there (24 §13.3).
                SupersedeSteps(tx, id, c.CommandId, "step_id = @step", cmd => cmd.P("step", a.StepId));
                if (supply)
                {
                    tx.Exec(Q(tx, """
                        INSERT INTO runwick_wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, attempts, generation,
                            created_at, completed_at, result_type, depends_on)
                        VALUES (@run, @step, @ordinal, @kind, @name, @key, @occurrence, @digest, 'succeeded', @result, @attempts, @generation, @created, @now,
                            @type, @depends)
                        """).P("run", id).P("step", a.StepId).P("ordinal", step.Ordinal).P("kind", step.Kind).P("name", step.Name).P("key", step.Key)
                        .P("type", step.Type).P("depends", step.Depends)
                        .P("occurrence", step.Occurrence).P("digest", step.Digest).P("result", a.Value).P("attempts", step.Attempts)
                        .P("generation", run.Generation).P("created", step.Created).P("now", tx.Now));
                }

                tx.Exec(Q(tx, "UPDATE runwick_wf_runs SET error_code = NULL, error_message = NULL WHERE run_id = @run").P("run", id));
                Ready(tx, id, run, bump: true);
                details["step"] = a.StepId;
                effect = supply ? "result_supplied" : "retrying";
                break;
            }

            case WorkflowAction.Rerun:
            {
                if (Plan(tx, id, run, a.StepId!, rerun: true) is not { } plan)
                {
                    return No(tx, StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (plan.Blockers.Count > 0)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_rerun_blocked", string.Join(",", plan.Blockers));
                }

                // Generation advances in place: the selected step and later work become history; one-shot messages they consumed
                // stay consumed (their link is renamed), so a fresh delivery is needed (24 §13.4).
                SupersedeSteps(tx, id, c.CommandId, "kind = 'step' AND ordinal >= @ordinal", cmd => cmd.P("ordinal", plan.Ordinal));
                tx.Exec(Q(tx, """
                    INSERT INTO runwick_wf_superseded (run_id, command_id, record_kind, record_id, generation, data, superseded_at)
                    SELECT run_id, @command, 'wait', wait_id, @generation, json_object('wait_id', wait_id, 'kind', kind, 'event_name', event_name,
                        'due_at', due_at, 'state', state, 'message_id', message_id, 'correlation_id', correlation_id, 'group_id', group_id,
                        'child_id', iif(child_id IS NULL, NULL, hex(child_id)), 'result', iif(result IS NULL, NULL, hex(result)), 'error_code', error_code,
                        'error_message', error_message, 'created_at', created_at, 'resolved_at', resolved_at), @now
                    FROM runwick_wf_waits WHERE run_id = @run AND wait_id IN (SELECT value FROM json_each(@waits))
                    """).P("run", id).Arr("waits", plan.Waits).P("command", c.CommandId).P("generation", run.Generation).P("now", tx.Now));
                tx.Exec(Q(tx, "DELETE FROM runwick_wf_waits WHERE run_id = @run AND wait_id IN (SELECT value FROM json_each(@waits))")
                    .P("run", id).Arr("waits", plan.Waits));
                tx.Exec(Q(tx, """
                    UPDATE runwick_wf_inbox SET consumed_by_wait = consumed_by_wait || '/' || @generation
                    WHERE run_id = @run AND consumed_by_wait IN (SELECT value FROM json_each(@waits))
                    """).P("run", id).Arr("waits", plan.Waits).P("generation", run.Generation));
                tx.Exec(Q(tx, """
                    UPDATE runwick_wf_runs SET generation = generation + 1, result = NULL, error_code = NULL, error_message = NULL, completed_at = NULL,
                        compensation_state = NULL, compensation_steps = NULL, compensation_error = NULL, prior_state = NULL
                    WHERE run_id = @run
                    """).P("run", id));
                Ready(tx, id, run, bump: true);
                details["step"] = a.StepId;
                details["fromGeneration"] = run.Generation;
                details["invalidated"] = plan.Invalidated.Count;
                effect = "rerun";
                break;
            }

            case WorkflowAction.Fork:
            {
                if (Plan(tx, id, run, a.StepId!, rerun: false) is not { } plan)
                {
                    return No(tx, StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (plan.Blockers.Count > 0)
                {
                    return No(tx, StoreStatus.InvalidState, "workflow_fork_blocked", string.Join(",", plan.Blockers));
                }

                var input = tx.One(Q(tx, "SELECT input FROM runwick_wf_runs WHERE run_id = @run").P("run", id), r => r.Blob(0))!;
                // As PostgreSQL: the queue is the one WorkflowControl proposed and management authorized Start on (24 §17.1), never the source's; the
                // binding carries the start fingerprint an identical later start computes (24 §3).
                var next = a.NewRun! with { Input = input, InputDigest = WorkflowValues.StartDigest(input, a.NewRun.Version, a.NewRun.Queue, a.NewRun.Timeout) };
                if (!Bind(tx, next))
                {
                    return No(tx, StoreStatus.UniquenessConflict, RunwickErrorCodes.WorkflowStartConflict);
                }

                InsertRun(tx, next, null, null, null, 0, id, "fork", a.StepId);

                // Results before the cut and recorded decisions only, each marked as inherited from the source: never a wait (a timer, a
                // child's result, a timeout, an approval) or a message, which the fork meets afresh, and never the right to undo an
                // inherited effect, which stays the source's (24 §13.5).
                tx.Exec(Q(tx, """
                    INSERT INTO runwick_wf_steps (run_id, step_id, ordinal, kind, name, key, occurrence, digest, state, result, error_code, error_message,
                        attempts, generation, created_at, completed_at, result_type, depends_on, inherited_from)
                    SELECT @next, step_id, ordinal, kind, name, key, occurrence, digest, state, result, error_code, error_message, attempts, 1,
                        created_at, completed_at, result_type, depends_on, coalesce(inherited_from, @run)
                    FROM runwick_wf_steps WHERE run_id = @run AND ((kind = 'step' AND ordinal < @ordinal) OR (kind = 'patch' AND ordinal <= @ordinal))
                    """).P("run", id).P("next", next.RunId).P("ordinal", plan.Ordinal));
                CopyAttributes(tx, id, next.RunId);
                details["step"] = a.StepId;
                details["newRunId"] = next.RunId.ToString("D");
                (effect, created) = ("forked", next.RunId);
                break;
            }

            case WorkflowAction.EditAndRerun:
            {
                var next = a.NewRun!;
                if (!Bind(tx, next))
                {
                    return No(tx, StoreStatus.UniquenessConflict, RunwickErrorCodes.WorkflowStartConflict);
                }

                InsertRun(tx, next, null, null, null, 0, id, "edit");
                CopyAttributes(tx, id, next.RunId);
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

                var targets = tx.Query(Q(tx, """
                    SELECT step_id, ordinal, name, state, generation, inherited_from IS NOT NULL FROM runwick_wf_steps
                    WHERE run_id = @run AND kind = 'step' AND step_id IN (SELECT value FROM json_each(@steps))
                    ORDER BY ordinal DESC
                    """).P("run", id).Arr("steps", a.Steps!), r => (Id: r.GetString(0), Ordinal: r.GetInt32(1), Name: r.GetString(2), State: r.GetString(3),
                    Generation: r.GetInt32(4), Inherited: r.Bool(5)));
                if (targets.Count != a.Steps!.Count)
                {
                    return No(tx, StoreStatus.NotFound, "workflow_step_not_found");
                }

                var undone = tx.Query(Q(tx, "SELECT name || '/' || occurrence FROM runwick_wf_steps WHERE run_id = @run AND kind = 'undone'").P("run", id),
                    r => r.GetString(0));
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
                SupersedeSteps(tx, id, c.CommandId, "kind = 'undo' AND state = 'failed'", _ => { });
                tx.Exec(Q(tx, """
                    UPDATE runwick_wf_runs SET compensation_state = 'requested', compensation_steps = @steps, compensation_error = NULL, prior_state = state
                    WHERE run_id = @run
                    """).P("run", id).P("steps", new JsonArray([.. targets.Select(x => JsonValue.Create(x.Id))])));
                Ready(tx, id, run, bump: true);
                details["steps"] = new JsonArray([.. targets.Select(x => JsonValue.Create(x.Name))]);
                effect = "compensation_requested";
                break;
            }

            default:
                return No(tx, StoreStatus.InvalidRequest, "invalid_request", a.Kind);
        }

        var after = tx.One(Q(tx, """
            UPDATE runwick_wf_runs SET revision = revision + 1, updated_at = @now WHERE run_id = @run RETURNING revision, generation, state
            """).P("run", id).P("now", tx.Now), r => (Revision: r.GetInt64(0), Generation: r.GetInt32(1), State: r.GetString(2)), mutation: true);
        details["effect"] = effect;
        tx.Exec(Q(tx, """
            INSERT INTO runwick_wf_history (run_id, command_id, operation, actor_subject, actor_display, actor_scheme, reason, expected_revision,
                resulting_revision, generation, details, occurred_at)
            VALUES (@run, @command, @operation, @subject, @display, @scheme, @reason, @expected, @resulting, @generation, @details, @now)
            """).P("run", id).P("command", c.CommandId).P("operation", a.Kind).P("subject", c.Actor.Subject).P("display", c.Actor.Display)
            .P("scheme", c.Actor.Scheme).P("reason", c.Actor.Reason).P("expected", c.ExpectedRevision).P("resulting", after.Revision)
            .P("generation", after.Generation).P("details", details).P("now", tx.Now));

        // The management audit row of the command (24 §17.3), in the same transaction: a replay writes neither again.
        tx.Exec(Q(tx, """
            INSERT INTO runwick_management_audit (application, command_id, operation, target_kind, target_id, actor_subject, actor_display, actor_scheme,
                reason, expected_revision, resulting_revision, details, occurred_at)
            VALUES (@application, @command, @operation, 'workflow', @target, @subject, @display, @scheme, @reason, @expected, @resulting, @details, @now)
            """).P("command", c.CommandId).P("operation", a.Kind).P("target", id.ToString("D")).P("subject", c.Actor.Subject)
            .P("display", c.Actor.Display).P("scheme", c.Actor.Scheme).P("reason", c.Actor.Reason).P("expected", c.ExpectedRevision)
            .P("resulting", after.Revision).P("details", WorkflowValues.AuditDetails(details, after.Generation)).P("now", tx.Now));
        var result = new WorkflowControlResult(id, after.Revision, after.Generation, after.State, effect, created);
        return new SqOutcome<WorkflowControlResult>.Commit(StoreReply<WorkflowControlResult>.Applied(result, tx.Now), WriteResult(result));
    }

    /// <summary>Moves step rows to the superseded history (24 §13): whole rows as JSON, keyed by the command that replaced them.</summary>
    static void SupersedeSteps(SqTx tx, Guid runId, Guid command, string where, Action<Microsoft.Data.Sqlite.SqliteCommand> bind)
    {
        var copy = tx.SqlUncached($"""
            INSERT INTO runwick_wf_superseded (run_id, command_id, record_kind, record_id, generation, data, superseded_at)
            SELECT run_id, @command, 'step', step_id, generation, json_object('step_id', step_id, 'ordinal', ordinal, 'kind', kind, 'name', name,
                'key', key, 'occurrence', occurrence, 'digest', hex(digest), 'state', state, 'result', iif(result IS NULL, NULL, hex(result)),
                'error_code', error_code, 'error_message', error_message, 'attempts', attempts, 'generation', generation, 'created_at', created_at,
                'completed_at', completed_at), @now
            FROM runwick_wf_steps WHERE run_id = @run AND {where}
            """).P("run", runId).P("command", command).P("now", tx.Now);
        bind(copy);
        tx.Exec(copy);
        var delete = tx.SqlUncached($"DELETE FROM runwick_wf_steps WHERE run_id = @run AND {where}").P("run", runId);
        bind(delete);
        tx.Exec(delete);
    }

    /// <summary>A cut at a step (24 §13.4): what is inherited, what is invalidated, and what blocks it.</summary>
    sealed record CutPlan(int Ordinal, DateTimeOffset Completed, List<string> Inherited, List<string> Invalidated, List<string> Waits,
        List<string> FreshInput, List<string> Children, List<string> ChildJobs, List<string> Blockers);

    /// <summary>The cut at <paramref name="stepId"/>, with the in-place blockers when <paramref name="rerun"/> (as PgWorkflowStore.Plan).</summary>
    static CutPlan? Plan(SqTx tx, Guid runId, RunRef run, string stepId, bool rerun)
    {
        var steps = tx.Query(Q(tx, "SELECT step_id, ordinal, completed_at, state FROM runwick_wf_steps WHERE run_id = @run AND kind = 'step' ORDER BY ordinal")
            .P("run", runId), r => (Id: r.GetString(0), Ordinal: r.GetInt32(1), Completed: r.Time(2), State: r.GetString(3)));
        if (steps.FirstOrDefault(s => s.Id == stepId) is not { Id: not null } sel)
        {
            return null;
        }

        var waits = tx.Query(Q(tx, "SELECT wait_id, kind, event_name, state, child_id, created_at FROM runwick_wf_waits WHERE run_id = @run").P("run", runId),
            r => (Id: r.GetString(0), Kind: r.GetString(1), Event: r.StrN(2), State: r.GetString(3), Child: r.UuidN(4), Created: r.Time(5)));
        var blockers = new List<string>();
        if (run.DetailExpired)
        {
            blockers.Add("detail_expired");
        }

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

        if (steps.Any(s => s.Ordinal < sel.Ordinal && s.State == "pending"))
        {
            blockers.Add("pending_step_before_cut"); // as PostgreSQL: a possible effect is reconciled before a cut replays it
        }

        // A fork copies no wait (24 §13.5): it meets every wait of the run again, those before the cut included.
        var later = rerun ? waits.Where(w => w.Created >= sel.Completed).ToList() : waits;
        return new CutPlan(sel.Ordinal, sel.Completed,
            [.. steps.Where(s => s.Ordinal < sel.Ordinal).Select(s => s.Id)],
            [.. steps.Where(s => s.Ordinal >= sel.Ordinal).Select(s => s.Id)],
            [.. later.Select(w => w.Id)],
            [.. later.Where(w => w.Kind is "event" or "read" or "member").Select(w => w.Event!).Distinct()],
            [.. later.Where(w => w.Child is not null).Select(w => w.Child!.Value.ToString("D"))],
            [.. later.Where(w => w.Kind == "job" && w.Child is not null).Select(w => w.Child!.Value.ToString("D"))],
            blockers);
    }

    public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork, CancellationToken ct) => Read<RerunPreview?>(tx =>
    {
        if (Lock(tx, runId) is not { } run)
        {
            return null;
        }

        var plan = Plan(tx, runId, run, stepId, rerun: !fork);
        return plan is null
            ? new RerunPreview(runId, run.Revision, run.Generation, stepId, [], [], [], [], ["step_not_found"])
            : new RerunPreview(runId, run.Revision, run.Generation, stepId, plan.Inherited, plan.Invalidated, plan.FreshInput, plan.Children, plan.Blockers)
            {
                ChildJobs = plan.ChildJobs,
            };
    }, ct);

    public Task EndCompensationAsync(Guid runId, Guid attemptId, string? error, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => Settle(attemptId, tx =>
    {
        var run = Fence(tx, runId, attemptId);
        var prior = run.PriorState ?? "failed";
        SaveAttributes(tx, runId, attributes);

        // The run gets its earlier state back; a reason latched (or a deadline passed) meanwhile on an open run wakes its cleanup (24 §8).
        var wake = !Terminal(prior) && (run.AbandonReason is not null || run.Due);
        tx.Exec(Q(tx, """
            UPDATE runwick_wf_runs SET state = @prior, prior_state = NULL, compensation_steps = NULL, owner_attempt = NULL, owner_job = NULL,
                compensation_state = CASE WHEN @error IS NULL THEN 'completed' ELSE 'failed' END, compensation_error = @error,
                abandon_reason = coalesce(abandon_reason, CASE WHEN @wake THEN 'timed_out' END), revision = revision + 1, updated_at = @now
            WHERE run_id = @run
            """).P("run", runId).P("prior", prior).P("error", error).P("wake", wake).P("now", tx.Now));
        if (wake)
        {
            RetireWaits(tx, runId); // the waits left open while the compensation ran
            Ready(tx, runId, run, bump: true, force: true);
        }

        Complete(attemptScope, tx);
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
            $" AND EXISTS (SELECT 1 FROM runwick_wf_attributes AS b{i} WHERE b{i}.run_id = a.run_id AND b{i}.name = @n{i + 1} AND b{i}.value = @v{i + 1})"));
        return Read<IReadOnlyList<Guid>>(tx =>
        {
            var cmd = tx.SqlUncached($"""
                SELECT a.run_id FROM runwick_wf_attributes AS a JOIN runwick_wf_runs AS r ON r.run_id = a.run_id AND r.application = @application
                WHERE a.name = @n0 AND a.value = @v0{more}{(queues is null ? "" : " AND r.queue IN (SELECT value FROM json_each(@queues))")}
                ORDER BY a.run_id DESC LIMIT @limit
                """).P("limit", Math.Clamp(limit, 1, 200));
            if (queues is not null)
            {
                cmd.Arr("queues", queues);
            }

            for (var i = 0; i < pairs.Count; i++)
            {
                cmd.P("n" + i, pairs[i].Key).P("v" + i, pairs[i].Value);
            }

            return tx.Query(cmd, r => r.Uuid(0));
        }, ct);
    }
}
