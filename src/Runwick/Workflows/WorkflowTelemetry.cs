using System.Diagnostics;
using Runwick.Telemetry;
using T = Runwick.Telemetry.Telemetry;

namespace Runwick.Workflows;

/// <summary>
/// Workflow metrics, spans and logs (18 §3.5, 24 §19). Every call is made after the store transition it reports committed (or
/// definitively failed) and outside any store lock; the instruments swallow listener errors, so nothing here changes a decision.
/// Names go through the bounded maps of <see cref="T"/>: registered workflow names, the first 256 step names, fixed reason families.
/// </summary>
internal static class WorkflowTelemetry
{
    /// <summary>How long past its due time an open wait must be before it counts as overdue (the stalled-wake signal).</summary>
    public static readonly TimeSpan OverdueGrace = TimeSpan.FromMinutes(1);

    public const string ActivationSpan = "runwick.workflow.activation", StartSpan = "runwick.workflow.start", StepSpan = "runwick.workflow.step",
        CheckpointSpan = "runwick.workflow.checkpoint", SignalSpan = "runwick.workflow.signal", WakeSpan = "runwick.workflow.wake";

    /// <summary>A fresh run was created (not a reused start): start, child, continuation, fork or edit.</summary>
    public static void Started(string name, string kind) => T.WorkflowStarted.Add(1, T.WorkflowName(name), kind);

    public static void Rerun(string name) => T.WorkflowStarted.Add(1, T.WorkflowName(name), "rerun");

    /// <summary>A terminal transition committed: counter and elapsed time from the run's creation.</summary>
    public static void Ended(RunSnapshot run, string outcome, DateTimeOffset now)
    {
        var name = T.WorkflowName(run.Name);
        T.WorkflowEnded.Add(1, name, outcome);
        if (run.CreatedAt != default)
        {
            T.WorkflowDuration.Record(Math.Max(0, (now - run.CreatedAt).TotalSeconds), name, outcome);
        }
    }

    /// <summary>
    /// A fresh claim committed (24 §19.4): the activation reason, its queue delay (claimed − eligible, both store times) and the
    /// duration of each wait that woke it, recorded once because a claim of one activation sequence happens once.
    /// </summary>
    public static void Claimed(RunSnapshot run)
    {
        if (run.Activation is not { } a)
        {
            return;
        }

        T.WorkflowResumed.Add(1, T.WorkflowName(run.Name), a.Reason);
        T.WorkflowWakeDelay.Record(Math.Max(0, (a.ClaimedAt - a.EligibleAt).TotalSeconds), a.Reason);
        // Exactly the waits the store says made this activation (24 §19.4): a claim of one activation sequence happens once.
        var woke = a.Woke.ToHashSet(StringComparer.Ordinal);
        foreach (var w in run.Waits)
        {
            if (w.Kind != "member" && w.State is "resolved" or "timed_out" && w is { CreatedAt: { } from, ResolvedAt: { } to } && woke.Contains(w.WaitId))
            {
                T.WorkflowWaitDuration.Record(Math.Max(0, (to - from).TotalSeconds), WaitKind(w.Kind), w.State);
            }
        }
    }

    /// <summary>Bounded wait families: single, fifo, any, all, sleep, retry, child.</summary>
    public static string WaitKind(string kind) => kind switch
    {
        "event" => "single",
        "read" => "fifo",
        "any" or "all" or "sleep" or "retry" => kind,
        "job" or "workflow" => "child",
        _ => "other",
    };

    /// <summary>A park committed: the reason is the first wait's family; child runs the park created count as started.</summary>
    public static void Parked(string name, IReadOnlyList<WaitRecord> waits)
    {
        var reason = waits.FirstOrDefault(w => w.Kind != "member") is { } first ? WaitKind(first.Kind) : "other";
        T.WorkflowParked.Add(1, T.WorkflowName(name), reason);
        foreach (var w in waits)
        {
            if (w.Child is NewRun child)
            {
                Started(child.Name, "child");
            }
        }
    }

    public static void Attention(string name, string? code)
    {
        T.WorkflowParked.Add(1, T.WorkflowName(name), "attention");
        if (code == RunwickErrorCodes.WorkflowReplayMismatch)
        {
            T.WorkflowReplayMismatches.Add(1, T.WorkflowName(name));
        }
    }

    /// <summary>The tries of one step save, after it committed; <paramref name="step"/> is null for the tries before a parked retry.</summary>
    public static void StepSaved(string name, string kind, IReadOnlyList<StepAttempt> attempts, SavedStep? step)
    {
        var bounded = T.StepName(name);
        foreach (var a in attempts)
        {
            T.WorkflowStepAttempts.Add(1, bounded, kind, a.Outcome);
            T.WorkflowStepDuration.Record(Math.Max(0, (a.EndedAt - a.StartedAt).TotalSeconds), bounded, kind, a.Outcome);
        }

        if (step is not null)
        {
            Resolved(bounded, "body", step.State, step.Result?.Length);
        }
    }

    /// <summary>A step's result first persisted: from its body, or supplied by an operator.</summary>
    public static void Resolved(string boundedStep, string source, string outcome, int? bytes, string kind = "step")
    {
        T.WorkflowStepResolutions.Add(1, boundedStep, source, outcome);
        if (bytes is { } size)
        {
            T.WorkflowStepResultSize.Record(size, boundedStep, kind);
        }
    }

    public static void Signal(SignalDisposition? disposition) => T.WorkflowSignals.Add(1, disposition switch
    {
        null => "not_found",
        SignalDisposition.Accepted => "accepted",
        SignalDisposition.Duplicate => "duplicate",
        SignalDisposition.RunClosed => "run_closed",
        SignalDisposition.Retired => "retired",
        SignalDisposition.InboxFull => "inbox_full",
        _ => "other",
    });

    public static void SignalRejected() => T.WorkflowSignals.Add(1, "rejected");

    public static void Settlement(string result) => T.WorkflowSettlement.Add(1, result);

    public static void Recovery(string cause, string result, long count = 1)
    {
        if (count > 0)
        {
            T.WorkflowRecoveryDecisions.Add(count, cause, result);
        }
    }

    public static void Cleanup(Guid runId, string name, string? cleanupState, string outcome)
    {
        if (cleanupState is null)
        {
            return;
        }

        T.WorkflowCleanups.Add(1, cleanupState);
        if (cleanupState == "failed" && T.Logger is { } log)
        {
            RunwickLog.WorkflowCleanupFailed(log, runId, T.WorkflowName(name), outcome);
        }
    }

    /// <summary>An operator command answered: applied, replayed or refused (with its code in log 1805).</summary>
    public static void Intervention(Guid runId, string operation, string result, string? code = null)
    {
        T.WorkflowInterventions.Add(1, operation, result);
        if (result == "refused" && T.Logger is { } log)
        {
            RunwickLog.WorkflowControlRejected(log, runId, operation, code ?? "refused");
        }
    }

    /// <summary>A bounded history read finished: the activation's claim or load, or a management run read.</summary>
    public static void HistoryRead(string reader, string result, long bytes, TimeSpan elapsed)
    {
        if (result == "ok")
        {
            T.WorkflowHistoryReadSize.Record(bytes, reader, result);
        }

        T.WorkflowHistoryReadDuration.Record(elapsed.TotalSeconds, reader, result);
    }

    /// <summary>Encoded bytes a snapshot carries: input, step results, wait results and inbox payloads.</summary>
    public static long Bytes(RunSnapshot run) =>
        run.Input.Length + run.Steps.Sum(s => (long)(s.Result?.Length ?? 0)) + run.Waits.Sum(w => (long)(w.Result?.Length ?? 0))
        + run.Inbox.Sum(m => (long)m.Payload.Length);

    public static long Bytes(WorkflowRunRead run) =>
        run.Input.Length + (run.Result?.Length ?? 0) + run.Steps.Sum(s => (long)(s.Result?.Length ?? 0)) + run.Waits.Sum(w => (long)(w.Result?.Length ?? 0))
        + run.Inbox.Sum(m => (long)m.Payload.Length);

    public static void OwnershipLost(Guid runId, Guid attemptId)
    {
        Settlement("lost");
        if (T.Logger is { } log)
        {
            RunwickLog.WorkflowOwnershipLost(log, runId, attemptId);
        }
    }

    public static void Mismatch(Guid runId, string name)
    {
        if (T.Logger is { } log)
        {
            RunwickLog.WorkflowReplayMismatch(log, runId, T.WorkflowName(name));
        }
    }

    // ---- spans (18 §2.1): short, under the existing boundaries; none stays open across a durable wait

    /// <summary>The W3C id of the current span, stored with a new run so its activations can link to it; null when none.</summary>
    public static string? CurrentTraceParent() => Activity.Current is { IdFormat: ActivityIdFormat.W3C } a ? a.Id : null;

    /// <summary>The activation span, linked to the start's stored context when it parses (invalid values are ignored, 18 §2.2).</summary>
    public static Activity? StartActivation(RunSnapshot run)
    {
        IEnumerable<ActivityLink>? links = run.TraceParent is { } tp && ActivityContext.TryParse(tp, null, isRemote: true, out var ctx) ? [new ActivityLink(ctx)] : null;
        var span = T.StartActivity(ActivationSpan, ActivityKind.Internal, default, links);
        span?.SetTag("runwick.workflow.name", T.WorkflowName(run.Name));
        span?.SetTag("runwick.workflow.run_id", run.RunId.ToString("D"));
        span?.SetTag("runwick.workflow.generation", run.Generation);
        span?.SetTag("runwick.reason", run.Activation?.Reason ?? "reload");
        return span;
    }

    public static Span Scope(string name, string? workflow = null, Guid? runId = null)
    {
        var span = T.StartActivity(name);
        if (workflow is not null)
        {
            span?.SetTag("runwick.workflow.name", T.WorkflowName(workflow));
        }

        if (runId is { } id)
        {
            span?.SetTag("runwick.workflow.run_id", id.ToString("D"));
        }

        return new Span(span);
    }
}
