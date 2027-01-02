using System.Globalization;
using System.Text.Json.Nodes;
using Runwick.Protocol;
using Runwick.Workflows;
using StackExchange.Redis;

namespace Runwick.Redis.Store;

/// <summary>
/// Operator transitions (24 §13) on Redis. Each command is one commit script call carrying the command's receipt (22 §4.1 step 3):
/// the effect, a history entry and the receipt are written together; a repeated command ID replays the recorded answer before any
/// guard is looked at; a refusal is decided on what was read, checked by the same guards, and writes nothing.
/// </summary>
internal sealed partial class RedisWorkflowStore
{
    // A caller without its own deadline gets this one; the fingerprint then leaves it out, so a resend with the same ID replays.
    static readonly TimeSpan DefaultCommandWindow = TimeSpan.FromMinutes(1);

    public async Task<StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct)
    {
        if (RedisStore.ControlValidateActor(command.Actor) is { } invalid)
        {
            return StoreReply<WorkflowControlResult>.NoEffect(StoreStatus.InvalidRequest, new StoreError("invalid_request", Detail: invalid), time.GetUtcNow());
        }

        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        var notAfter = DateTimeOffset.FromUnixTimeMilliseconds((command.NotAfter ?? time.GetUtcNow() + DefaultCommandWindow).ToUnixTimeMilliseconds());
        var fp = action.Fingerprint(runtime.StoreId, App, command);
        var deferWakes = false;
        for (var attempt = 0; ; attempt++)
        {
            var wx = new Wx(ct) { DeferWakes = deferWakes };
            var decided = await DecideAsync(wx, command, action).ConfigureAwait(false);
            var refusal = decided.Refusal is { } no
                ? RedisStore.Json(new JsonObject { ["status"] = no.Status.ToString(), ["code"] = no.Error!.Code, ["detail"] = no.Error.Detail })
                : null;
            var r = await CommitAsync(wx, new RxOp(App, command.CommandId, action.Kind, notAfter, fp, RxLane.Background, wx.ItemCount > 0 ? 'c' : 'd'), refusal,
                decided.Result is { } result ? RedisStore.Json(WriteResult(result)) : "{}", null).ConfigureAwait(false);
            if (r.Code == "workflow_conflict" && !r.HasValue)
            {
                await BackoffAsync(attempt, ct).ConfigureAwait(false);
                continue;
            }

            // A cancel or wake during drain is kept without its activation, which recovery stages after reopen (24 §11).
            if (r.Code == "application_draining" && !r.HasValue && !deferWakes && action.Kind is WorkflowAction.Cancel or WorkflowAction.Wake)
            {
                deferWakes = true;
                continue;
            }

            if (r.HasValue)
            {
                return StoreReply<WorkflowControlResult>.Applied(r.Replayed ? ReadResult(r.Result!) : decided.Result!, r.Decided, r.Replayed);
            }

            if (r.Code is "intent_too_large" or "intent_too_many_keys" or "intent_too_many_mutations")
            {
                // Refused before any write (22 §4.3): larger than one Redis command may change.
                return StoreReply<WorkflowControlResult>.NoEffect(StoreStatus.InvalidRequest,
                    new StoreError(RunwickErrorCodes.WorkflowLimitExceeded, Detail: r.Code), r.Decided);
            }

            return decided.Refusal is { } refused && r.Code == refused.Error!.Code
                ? StoreReply<WorkflowControlResult>.NoEffect(refused.Status, refused.Error, r.Decided)
                : r.Reject<WorkflowControlResult>();
        }
    }

    static JsonObject WriteResult(WorkflowControlResult r) => new()
    {
        ["runId"] = r.RunId.ToString("D"), ["revision"] = r.Revision, ["generation"] = r.Generation, ["state"] = r.State, ["effect"] = r.Effect,
        ["newRunId"] = r.NewRunId?.ToString("D"),
    };

    static WorkflowControlResult ReadResult(JsonObject o) => new(Guid.Parse((string)o["runId"]!), (long)o["revision"]!, (int)o["generation"]!,
        (string)o["state"]!, (string)o["effect"]!, o["newRunId"] is { } n ? Guid.Parse((string)n!) : null);

    sealed record Decision(WorkflowControlResult? Result, StoreReply<WorkflowControlResult>? Refusal);

    static Decision No(StoreStatus status, string code, string? detail = null, long? actual = null) =>
        new(null, StoreReply<WorkflowControlResult>.NoEffect(status, new StoreError(code, ActualRevision: actual, Detail: detail), default));

    async Task<Decision> DecideAsync(Wx wx, WorkflowCommand c, WorkflowAction a)
    {
        var id = c.RunId;
        // A pause/resume needs only the run header; cancellation and an early
        // wake also need waits. Only a rerun relinks consumed deliveries.
        var parts = a.Kind switch
        {
            WorkflowAction.Cancel or WorkflowAction.Wake => Parts.Waits,
            WorkflowAction.RetryStep or WorkflowAction.SupplyResult or WorkflowAction.Compensate => Parts.Steps | Parts.Superseded,
            WorkflowAction.Rerun => Parts.Steps | Parts.Superseded | Parts.Waits | Parts.Results | Parts.Consumed,
            WorkflowAction.Fork => Parts.Steps | Parts.Waits | Parts.Results | Parts.Attrs | Parts.Input,
            WorkflowAction.EditAndRerun => Parts.Attrs,
            _ => Parts.None,
        };
        if (await ReadRunAsync(wx, id, parts).ConfigureAwait(false) is not { } run || run.Doc.Application != App)
        {
            return No(StoreStatus.NotFound, RunwickErrorCodes.WorkflowNotFound);
        }

        var d = run.Doc;
        if (d.Revision != c.ExpectedRevision || (c.ExpectedGeneration is { } g && g != d.Generation))
        {
            return No(StoreStatus.VersionConflict, "revision_conflict", $"actual={d.Generation}/{d.Revision}", d.Revision);
        }

        // Retention marked the run (24 §17.6): the steps and input a rerun, fork or compensation would use are being deleted.
        if (d.DetailExpiredAt is not null && a.Kind is WorkflowAction.Rerun or WorkflowAction.Fork or WorkflowAction.Compensate)
        {
            return No(StoreStatus.InvalidState, "detail_expired");
        }

        var details = new JsonObject();
        string effect;
        Guid? created = null;
        var closed = Closed(d);
        var canResume = WorkflowAction.CanResume(d.PausedAt is not null, d.StopBefore, closed);
        switch (a.Kind)
        {
            case WorkflowAction.Pause:
                if (closed || canResume)
                {
                    return No(StoreStatus.InvalidState, canResume ? "workflow_paused" : "workflow_run_closed");
                }

                if (a.StepId is { } stopName)
                {
                    d.StopBefore = stopName;
                    details["stopBefore"] = stopName;
                    effect = "stop_requested";
                    break;
                }

                d.PausedAt = wx.Now;
                effect = d.State == "running" ? "pause_requested" : "paused"; // an owned body runs on to its next park or finish
                break;

            case WorkflowAction.Resume:
                if (!canResume)
                {
                    return No(StoreStatus.InvalidState, "workflow_not_paused");
                }

                var release = d.PausedAt is not null;
                d.StopBefore = null;
                d.PausedAt = null;
                if (release && d.State == "ready")
                {
                    Ready(wx, run, bump: true, force: true); // the held wake, once
                }

                effect = "resumed";
                break;

            case WorkflowAction.Cancel:
                if (Closed(d) || d.AbandonReason is not null)
                {
                    return No(StoreStatus.InvalidState, Closed(d) ? "workflow_run_closed" : "workflow_abandoned");
                }

                effect = d.State == "running" ? "cancel_requested" : "cancelled";
                Abandon(wx, run, "cancelled");
                break;

            case WorkflowAction.Wake:
            {
                // Only an open sleep of a waiting run; it resolves as its timer would, and its timer activation then finds it closed.
                if (a.WaitId is null || !run.Waits.TryGetValue(a.WaitId, out var wait) || wait is not { Kind: "sleep", State: "open" } || d.State != "waiting"
                    || d.AbandonReason is not null)
                {
                    return No(StoreStatus.InvalidState, "workflow_wait_not_open", a.WaitId);
                }

                PutWait(wx, run, wait with { State = "resolved", ResolvedAt = wx.Now });
                Woke(run, a.WaitId);
                Ready(wx, run, bump: true);
                details["wait"] = a.WaitId;
                effect = d.PausedAt is not null ? "woken_paused" : "woken";
                break;
            }

            case WorkflowAction.RetryStep or WorkflowAction.SupplyResult:
            {
                if (d.State != "needs_attention" || d.AbandonReason is not null || d.Compensating)
                {
                    return No(StoreStatus.InvalidState, "workflow_not_needs_attention");
                }

                if (!run.Steps.TryGetValue(a.StepId!, out var step) || step.Kind != "step")
                {
                    return No(StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (step.State != "failed")
                {
                    return No(StoreStatus.InvalidState, "workflow_step_not_failed");
                }

                var supply = a.Kind == WorkflowAction.SupplyResult;
                if (supply && !a.CanSupply(step.ResultType, step.Digest))
                {
                    return No(StoreStatus.InvalidRequest, "workflow_result_type_mismatch", $"Step '{step.Name}' was not declared with {a.ResultType}.");
                }

                // The failed row moves to the superseded history; its attempts stay, and the budget counts from there (24 §13.3).
                Supersede(wx, run, c.CommandId, [step]);
                if (supply)
                {
                    PutStep(wx, run, step with
                    {
                        State = "succeeded", Result = a.Value, ErrorCode = null, ErrorMessage = null, Generation = d.Generation, CompletedAt = wx.Now,
                    });
                }

                d.ErrorCode = null;
                d.ErrorMessage = null;
                Ready(wx, run, bump: true);
                details["step"] = a.StepId;
                effect = supply ? "result_supplied" : "retrying";
                break;
            }

            case WorkflowAction.Rerun:
            {
                if (Plan(run, a.StepId!, rerun: true) is not { } plan)
                {
                    return No(StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (plan.Blockers.Count > 0)
                {
                    return No(StoreStatus.InvalidState, "workflow_rerun_blocked", string.Join(",", plan.Blockers));
                }

                // Generation advances in place: the selected step and later work become history; one-shot messages they consumed
                // stay consumed (their link is renamed), so a fresh delivery is needed (24 §13.4).
                Supersede(wx, run, c.CommandId, [.. run.Steps.Values.Where(s => s.Kind == "step" && s.Ordinal >= plan.Ordinal)]);
                foreach (var waitId in plan.Waits)
                {
                    var wait = run.Waits[waitId];
                    wx.HSet(Sub(id, 'x'), c.CommandId.ToString("N") + "|wait|" + waitId,
                        Enc(new WfSuperseded("wait", waitId, d.Generation, null, Enc(wait), wx.Now)));
                    wx.HDel(Sub(id, 'w'), waitId);
                    wx.HDel(Sub(id, 'r'), "w:" + waitId);
                    run.Waits.Remove(waitId);
                }

                foreach (var m in run.Inbox.Values.Where(m => m.ConsumedBy is { } by && plan.Waits.Contains(by)).ToList())
                {
                    m.ConsumedBy += "/" + d.Generation.ToString(CultureInfo.InvariantCulture);
                    PutMessage(wx, run, m);
                }

                details["fromGeneration"] = d.Generation;
                d.Generation++;
                d.StopBefore = null;
                SetRunResult(wx, run, null);
                d.ErrorCode = null;
                d.ErrorMessage = null;
                d.CompletedAt = null;
                d.CompensationState = null; // compensation belonged to the replaced generation
                d.CompensationSteps = null;
                d.CompensationError = null;
                d.PriorState = null;
                Ready(wx, run, bump: true);
                details["step"] = a.StepId;
                details["invalidated"] = plan.Invalidated.Count;
                effect = "rerun";
                break;
            }

            case WorkflowAction.Fork:
            {
                if (Plan(run, a.StepId!, rerun: false) is not { } plan)
                {
                    return No(StoreStatus.NotFound, "workflow_step_not_found");
                }

                if (plan.Blockers.Count > 0)
                {
                    return No(StoreStatus.InvalidState, "workflow_fork_blocked", string.Join(",", plan.Blockers));
                }

                // As PostgreSQL: the authorized queue WorkflowControl proposed, and the start fingerprint (24 §3, §17.1).
                var next = a.NewRun! with { Input = run.Input, InputDigest = WorkflowValues.StartDigest(run.Input, a.NewRun.Version, a.NewRun.Queue, a.NewRun.Timeout) };
                if (await FieldAsync(wx, Bindings, BindField(next.Name, next.BusinessId)).ConfigureAwait(false) is not null)
                {
                    return No(StoreStatus.UniquenessConflict, RunwickErrorCodes.WorkflowStartConflict);
                }

                Bind(wx, next);
                var fork = InsertRun(wx, next, null, null, null, 0, id, "fork", a.StepId);

                // Results before the cut and recorded decisions only, each marked as inherited from the source: never a wait (a timer, a
                // child's result, a timeout, an approval) or a message, which the fork meets afresh, and never the right to undo an
                // inherited effect, which stays the source's (24 §13.5).
                foreach (var s in run.Steps.Values.Where(s => (s.Kind == "step" && s.Ordinal < plan.Ordinal) || (s.Kind == "patch" && s.Ordinal <= plan.Ordinal)))
                {
                    PutStep(wx, fork, s with { Generation = 1, InheritedFrom = s.InheritedFrom ?? id });
                }

                SaveAttributes(wx, fork, run.Attributes);
                details["step"] = a.StepId;
                details["newRunId"] = next.RunId.ToString("D");
                (effect, created) = ("forked", next.RunId);
                break;
            }

            case WorkflowAction.EditAndRerun:
            {
                var next = a.NewRun!;
                if (await FieldAsync(wx, Bindings, BindField(next.Name, next.BusinessId)).ConfigureAwait(false) is not null)
                {
                    return No(StoreStatus.UniquenessConflict, RunwickErrorCodes.WorkflowStartConflict);
                }

                Bind(wx, next);
                var edit = InsertRun(wx, next, null, null, null, 0, id, "edit");
                SaveAttributes(wx, edit, run.Attributes);
                details["newRunId"] = next.RunId.ToString("D");
                (effect, created) = ("edited", next.RunId);
                break;
            }

            case WorkflowAction.Compensate:
            {
                if (d.Compensating || d.State is not ("needs_attention" or "failed" or "completed" or "cancelled" or "timed_out"))
                {
                    return No(StoreStatus.InvalidState, d.Compensating ? "workflow_compensation_in_progress" : "workflow_not_quiescent");
                }

                var targets = run.Steps.Values.Where(s => s.Kind == "step" && a.Steps!.Contains(s.StepId)).OrderByDescending(s => s.Ordinal).ToList();
                if (targets.Count != a.Steps!.Count)
                {
                    return No(StoreStatus.NotFound, "workflow_step_not_found");
                }

                var undone = run.Steps.Values.Where(s => s.Kind == "undone").Select(s => s.Name + "/" + s.Occurrence.ToString(CultureInfo.InvariantCulture)).ToHashSet();
                foreach (var target in targets)
                {
                    if (target.State is not ("succeeded" or "pending")) // a pending effect may have happened: it can be undone (24 §2.5)
                    {
                        return No(StoreStatus.InvalidState, "workflow_step_not_succeeded", target.Name);
                    }

                    if (target.InheritedFrom is not null)
                    {
                        return No(StoreStatus.InvalidState, "workflow_step_inherited", target.Name); // the source's effect: only it may undo it
                    }

                    if (!a.Undoable!.Contains(target.Name))
                    {
                        return No(StoreStatus.InvalidRequest, "workflow_compensation_unregistered", target.Name);
                    }

                    if (undone.Contains(target.StepId + "/" + target.Generation.ToString(CultureInfo.InvariantCulture)))
                    {
                        return No(StoreStatus.InvalidState, "workflow_step_compensated", target.Name);
                    }
                }

                // A failed undo of an earlier request runs again with a fresh budget; finished undo steps replay.
                Supersede(wx, run, c.CommandId, [.. run.Steps.Values.Where(s => s.Kind == "undo" && s.State == "failed")]);
                d.CompensationState = "requested";
                d.CompensationSteps = [.. targets.Select(x => x.StepId)];
                d.CompensationError = null;
                d.PriorState = d.State;
                Ready(wx, run, bump: true);
                details["steps"] = new JsonArray([.. targets.Select(x => JsonValue.Create(x.Name))]);
                effect = "compensation_requested";
                break;
            }

            default:
                return No(StoreStatus.InvalidRequest, "invalid_request", a.Kind);
        }

        d.Revision++;
        d.UpdatedAt = wx.Now;
        Touch(run);
        details["effect"] = effect;
        // Never recreate history on an expired edit source (24 §17.6).
        if (d.DetailExpiredAt is null)
        {
            var field = HistoryField(d.Revision, c.CommandId);
            wx.ZAdd(Sub(id, 'h') + ":ix", field);
            wx.HSet(Sub(id, 'h'), field, RedisStore.Json(new JsonObject
            {
                ["operation"] = a.Kind, ["actorSubject"] = c.Actor.Subject, ["actorDisplay"] = c.Actor.Display, ["actorScheme"] = c.Actor.Scheme,
                ["reason"] = c.Actor.Reason, ["expectedRevision"] = c.ExpectedRevision, ["resultingRevision"] = d.Revision, ["generation"] = d.Generation,
                ["details"] = details, ["occurredAt"] = wx.Now.ToString("O", CultureInfo.InvariantCulture),
            }));
        }

        // The management audit row of the command (24 §17.3), in the same commit: a replay writes neither again.
        wx.Audit(a.Kind, new JsonObject
        {
            ["actor"] = new JsonObject { ["subject"] = c.Actor.Subject, ["display"] = c.Actor.Display, ["scheme"] = c.Actor.Scheme, ["reason"] = c.Actor.Reason },
            ["targetKind"] = "workflow", ["targetId"] = id.ToString("D"), ["expectedRevision"] = c.ExpectedRevision, ["resultingRevision"] = d.Revision,
            ["details"] = WorkflowValues.AuditDetails(details, d.Generation),
        });
        return new Decision(new WorkflowControlResult(id, d.Revision, d.Generation, d.State, effect, created), null);
    }

    /// <summary>Moves step records to the superseded history (24 §13): whole records, keyed by the command that replaced them.</summary>
    void Supersede(Wx wx, WfRun run, Guid command, IReadOnlyList<WfStep> steps)
    {
        foreach (var s in steps)
        {
            wx.HSet(Sub(run.Id, 'x'), command.ToString("N") + "|step|" + s.StepId, Enc(new WfSuperseded("step", s.StepId, s.Generation, s.Attempts, Enc(s), wx.Now)));
            wx.HDel(Sub(run.Id, 's'), s.StepId);
            wx.HDel(Sub(run.Id, 'r'), s.StepId);
            run.Steps.Remove(s.StepId);
            run.Bases[s.StepId] = Math.Max(run.Bases.GetValueOrDefault(s.StepId), s.Attempts);
            wx.HSet(Sub(run.Id, 'b'), s.StepId, run.Bases[s.StepId].ToString(CultureInfo.InvariantCulture)); // what a claim reads instead of x
        }

        Touch(run);
    }

    /// <summary>A cut at a step (24 §13.4): what is inherited, what is invalidated, and what blocks it.</summary>
    sealed record CutPlan(int Ordinal, DateTimeOffset Completed, List<string> Inherited, List<string> Invalidated, List<string> Waits,
        List<string> FreshInput, List<string> Children, List<string> ChildJobs, List<string> Blockers);

    /// <summary>As <c>PgWorkflowStore.Plan</c>: the steps before the cut are inherited, the rest invalidated, later waits superseded.</summary>
    static CutPlan? Plan(WfRun run, string stepId, bool rerun)
    {
        var d = run.Doc;
        var steps = run.Steps.Values.Where(s => s.Kind == "step").OrderBy(s => s.Ordinal).ToList();
        if (steps.FirstOrDefault(s => s.StepId == stepId) is not { } sel)
        {
            return null;
        }

        var waits = run.Waits.Values.OrderBy(w => w.CreatedAt).ThenBy(w => w.WaitId, StringComparer.Ordinal).ToList();
        var blockers = new List<string>();
        if (rerun)
        {
            if (d.State is "ready" or "running")
            {
                blockers.Add("run_not_quiescent");
            }

            if (d.State == "continued")
            {
                blockers.Add("superseded_chain_member");
            }

            if (d.State is "cancelled" or "timed_out")
            {
                blockers.Add("run_abandoned");
            }
            else if (d.AbandonReason is not null)
            {
                blockers.Add("active_cleanup");
            }

            if (d.Compensating)
            {
                blockers.Add("compensation_in_progress");
            }

            if (waits.Any(w => w.Kind is "job" or "workflow" && w.State == "open"))
            {
                blockers.Add("live_child");
            }

            if (d.ParentRun is not null && Terminal(d.State))
            {
                blockers.Add("result_delivered_to_parent");
            }
        }

        if (steps.Any(s => (s.Ordinal < sel.Ordinal && s.CompletedAt > sel.CompletedAt) || (s.Ordinal > sel.Ordinal && s.CompletedAt < sel.CompletedAt)))
        {
            blockers.Add("ambiguous_parallel_cut");
        }

        if (steps.Any(s => s.Ordinal < sel.Ordinal && s.State == "pending"))
        {
            blockers.Add("pending_step_before_cut"); // as PostgreSQL: a possible effect is reconciled before a cut replays it
        }

        // A fork copies no wait (24 §13.5): it meets every wait of the run again, those before the cut included.
        var later = rerun ? waits.Where(w => w.CreatedAt >= sel.CompletedAt).ToList() : waits;
        if (steps.Any(s => s.Ordinal < sel.Ordinal) && later.Any(w => w.CorrelationId is not null))
        {
            blockers.Add("correlated_request_before_cut");
        }

        return new CutPlan(sel.Ordinal, sel.CompletedAt,
            [.. steps.Where(s => s.Ordinal < sel.Ordinal).Select(s => s.StepId)],
            [.. steps.Where(s => s.Ordinal >= sel.Ordinal).Select(s => s.StepId)],
            [.. later.Select(w => w.WaitId)],
            [.. later.Where(w => w.Kind is "event" or "read" or "member").Select(w => w.EventName!).Distinct()],
            [.. later.Where(w => w.ChildId is not null).Select(w => w.ChildId!.Value.ToString("D"))],
            [.. later.Where(w => w.Kind == "job" && w.ChildId is not null).Select(w => w.ChildId!.Value.ToString("D"))],
            blockers);
    }

    public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork, CancellationToken ct) => Do<RerunPreview?>("WorkflowPreview", async wx =>
    {
        if (await ReadRunAsync(wx, runId, Parts.Steps | Parts.Waits).ConfigureAwait(false) is not { } run || run.Doc.Application != App)
        {
            return null;
        }

        if (run.Doc.DetailExpiredAt is not null)
        {
            return new RerunPreview(runId, run.Doc.Revision, run.Doc.Generation, stepId, [], [], [], [], ["detail_expired"]);
        }

        var plan = Plan(run, stepId, rerun: !fork);
        return plan is null
            ? new RerunPreview(runId, run.Doc.Revision, run.Doc.Generation, stepId, [], [], [], [], ["step_not_found"])
            : new RerunPreview(runId, run.Doc.Revision, run.Doc.Generation, stepId, plan.Inherited, plan.Invalidated, plan.FreshInput, plan.Children, plan.Blockers)
            {
                ChildJobs = plan.ChildJobs,
            };
    }, ct);

    public Task EndCompensationAsync(Guid runId, Guid attemptId, string? error, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
        CancellationToken ct) => Do("WorkflowEndCompensation", async wx =>
    {
        var run = Fence(wx, await ReadRunAsync(wx, runId, Parts.Attrs | Parts.Waits).ConfigureAwait(false), runId, attemptId);
        var d = run.Doc;
        var prior = d.PriorState ?? "failed";
        SaveAttributes(wx, run, attributes);

        // The run gets its earlier state and outcome back. A reason latched (or a deadline passed) meanwhile on a run that was not
        // terminal wakes it for its cleanup now (24 §8).
        var wake = !Terminal(prior) && (d.AbandonReason is not null || Due(wx, d));
        d.State = prior;
        d.PriorState = null;
        d.CompensationSteps = null;
        d.OwnerAttempt = null;
        d.OwnerJob = null;
        d.CompensationState = error is null ? "completed" : "failed";
        d.CompensationError = error;
        d.AbandonReason ??= wake ? "timed_out" : null;
        d.Revision++;
        d.UpdatedAt = wx.Now;
        if (wake)
        {
            RetireWaits(wx, run); // the waits left open while the compensation ran
            Ready(wx, run, bump: true, force: true);
        }

        wx.Finish = true;
        return true;
    }, ct, attemptScope, RxLane.Settlement);

    /// <summary>Bound on the index entries one filter call examines (as the management reads, 22 §10).</summary>
    const int MaxExamined = 5000;

    public async Task<IReadOnlyList<Guid>> FindByAttributesAsync(IReadOnlyDictionary<string, string> attributes, IReadOnlyList<string>? queues, int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        if (attributes.Count is < 1 or > WorkflowValues.MaxAttributes)
        {
            throw new ArgumentException($"Filter by 1 to {WorkflowValues.MaxAttributes} attributes.", nameof(attributes));
        }

        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);

        // The first attribute drives the index, newest run first, a page at a time; every attribute and the queue are checked again on each
        // candidate at the page's revision (24 §14.4). A budget that stops the walk before the answer is complete is statement_timeout,
        // never a short answer.
        var pairs = attributes.ToList();
        var wx = new Wx(ct);
        var prefix = AttrPrefix(pairs[0].Key, pairs[0].Value);
        var take = Math.Clamp(limit, 1, 200);
        var found = new List<Guid>();
        var hi = "[" + prefix + "g"; // members are the prefix and 32 lowercase hex digits, all below 'g'
        for (var examined = 0; found.Count < take;)
        {
            if (examined >= MaxExamined)
            {
                throw new StoreNotAppliedException("statement_timeout");
            }

            var members = (RedisResult[])(await ReadAsync(wx, [("W", AttrIndex, Lex("[" + prefix, hi), "100")]).ConfigureAwait(false))[0]!;
            if (members.Length == 0)
            {
                break;
            }

            examined += members.Length;
            hi = "(" + (string)members[^1]!;
            var ids = members.Select(m => Guid.ParseExact(((string)m!)[prefix.Length..], "N")).ToList();
            var a = await ReadAsync(wx, [.. ids.SelectMany(id => new[] { ("H", Sub(id, 'a'), "", ""), ("G", RunKey(id), "queue", "") })]).ConfigureAwait(false);
            for (var i = 0; i < ids.Count && found.Count < take; i++)
            {
                var have = Hash(a[2 * i]);
                var queue = (string?)a[(2 * i) + 1];
                if ((queues is null || (queue is not null && queues.Contains(queue, StringComparer.Ordinal)))
                    && pairs.All(p => have.TryGetValue(p.Key, out var v) && (string?)v == p.Value))
                {
                    found.Add(ids[i]);
                }
            }
        }

        return found;
    }
}
