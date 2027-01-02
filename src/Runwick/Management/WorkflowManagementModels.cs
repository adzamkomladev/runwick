using System.Text.Json.Nodes;

namespace Runwick.Management;

// Workflow management (24 §17): the session's request and response shapes. No input, result, error text or reason appears in a
// read model; those come only through an audited reveal.

/// <summary>A workflow name and version: registered here, stored, or both.</summary>
public sealed record WorkflowTypeSummary(string Name, int Version, string? Queue, bool Registered, bool NewestRegistered, long ActiveRuns, long Runs,
    IReadOnlyList<string> Actions, IReadOnlyList<string> Undoable);

/// <summary><see cref="Attributes"/>: one or two name/value pairs a run must all carry (24 §14.4), filtered through the attribute index.</summary>
public sealed record WorkflowListQuery(
    string? Queue = null, string? Name = null, int? Version = null, string? State = null, string? WaitKind = null, string? AttentionCode = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, int? Limit = null, string? Cursor = null, bool Overdue = false,
    IReadOnlyDictionary<string, string>? Attributes = null);

public sealed record WorkflowSummary(
    Guid RunId, string Name, int Version, string Queue, string State, long Revision, int Generation, bool Paused, string? AttentionCode,
    string? AbandonReason, string? CleanupState, string? CompensationState, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? CompletedAt,
    bool DetailExpired, DateTimeOffset? DueAt = null);

/// <summary>
/// <see cref="Bucket"/> (with <see cref="From"/> and <see cref="To"/>, at most 200 buckets) adds <see cref="WorkflowStats.Series"/>.
/// <see cref="Attributes"/>: one or two name/value pairs, as <see cref="WorkflowListQuery.Attributes"/>.
/// </summary>
public sealed record WorkflowStatsQuery(string? Queue = null, string? Name = null, int? Version = null, DateTimeOffset? From = null, DateTimeOffset? To = null,
    TimeSpan? Bucket = null, IReadOnlyDictionary<string, string>? Attributes = null);

/// <summary>Runs per name, version, queue, state and attention code, with the age of the oldest.</summary>
public sealed record WorkflowStatsCell(string Name, int Version, string Queue, string State, string? AttentionCode, long Runs, double OldestAgeSeconds);

/// <summary>Runs created in the bucket starting at <see cref="At"/> that are now in <see cref="State"/>.</summary>
public sealed record WorkflowStatsBucket(DateTimeOffset At, string State, long Runs);

/// <summary>
/// <see cref="Overdue"/>: waiting runs whose earliest open wait is more than a minute past due, from the gauges' indexed sample
/// (24 §19.2); null when the query filters by name, version, window or attributes (the sample cannot). <see cref="Series"/>: per bucket, when asked.
/// </summary>
public sealed record WorkflowStats(IReadOnlyList<WorkflowStatsCell> Cells, long Total, DateTimeOffset ObservedAt, long? Overdue = null,
    IReadOnlyList<WorkflowStatsBucket>? Series = null);

/// <summary>One side of a comparison: a pinned version and/or a creation window.</summary>
public sealed record WorkflowCompareSide(int? Version = null, DateTimeOffset? From = null, DateTimeOffset? To = null);

/// <summary><see cref="Attributes"/>: one or two name/value pairs both sides' runs must carry, as <see cref="WorkflowListQuery.Attributes"/>.</summary>
public sealed record WorkflowCompareQuery(string Name, WorkflowCompareSide A, WorkflowCompareSide B, string? Queue = null, string? State = null,
    IReadOnlyDictionary<string, string>? Attributes = null);

/// <summary>
/// One side's figures: <see cref="Runs"/> is the matching population, <see cref="Sampled"/> the newest runs read for
/// durations (<see cref="Coverage"/> = sampled / runs); durations are completed runs' created-to-finished times, nearest-rank
/// percentiles over the raw sample (never an average of percentiles), withheld (null) below <see cref="Durations"/> = 5.
/// <see cref="Live"/> runs are not finished and count in no duration (24 §19.6).
/// </summary>
public sealed record WorkflowCompareFigures(long Runs, int Sampled, double Coverage, IReadOnlyDictionary<string, long> States,
    IReadOnlyDictionary<string, long> AttentionCodes, double? CompletionRate, double? DurationP50Ms, double? DurationP95Ms, WorkflowListQuery DrillDown,
    long Live = 0, int Durations = 0);

/// <summary>
/// B − A. Percentage deltas are null for a zero or missing baseline. <see cref="Notes"/> names what limits the comparison:
/// <c>a_insufficient_samples</c>, <c>b_insufficient_samples</c>, <c>unequal_coverage</c>; a version comparison never claims a cause.
/// </summary>
public sealed record WorkflowComparison(string Name, WorkflowCompareFigures A, WorkflowCompareFigures B, double? CompletionRateDelta,
    double? DurationP50DeltaMs, double? DurationP95DeltaMs, DateTimeOffset ObservedAt, double? DurationP50DeltaPercent = null,
    double? DurationP95DeltaPercent = null, IReadOnlyList<string>? Notes = null, IReadOnlyList<WorkflowStepAlignment>? Steps = null);

/// <summary>
/// One step aligned by its stable logical path (kind and name; repeated keys grouped, never shown) across the newest completed runs
/// read on each side: in how many it appears, the median duration, and <see cref="Change"/> <c>same</c>, <c>new</c> (only in B),
/// <c>removed</c> (only in A) or <c>contract_changed</c> (its result type differs).
/// </summary>
public sealed record WorkflowStepAlignment(string Kind, string Name, int ARuns, int BRuns, double? AP50Ms, double? BP50Ms, string Change);

public sealed record WorkflowLineage(Guid? ParentRunId, Guid? PredecessorRunId, Guid? SuccessorRunId, Guid? SourceRunId, string? SourceKind,
    string? SourceStepId, int ChainDepth);

/// <summary>An open wait; for an <c>any</c> or <c>all</c> group, how many members it has and how many have received their message.</summary>
public sealed record WorkflowOpenWait(string WaitId, string Kind, string? EventName, DateTimeOffset? DueAt, DateTimeOffset CreatedAt, int? Members = null,
    int? Received = null)
{
    /// <summary>Recorded predecessor steps, or null when the history predates dependency recording.</summary>
    public IReadOnlyList<string>? DependsOn { get; init; }
}

/// <summary>A run as an operator sees it (24 §17.2): identity, position, lineage the caller may read, and the actions it may try.</summary>
public sealed record WorkflowDetail(
    WorkflowSummary Run, string BusinessId, DateTimeOffset? DeadlineAt, DateTimeOffset? DetailExpiredAt, double ElapsedMs, double ActiveMs, int Steps,
    int FailedSteps, IReadOnlyList<WorkflowOpenWait> OpenWaits, IReadOnlyDictionary<string, string> Attributes, WorkflowLineage Lineage,
    bool HasResult, bool HasError, IReadOnlyList<string> AllowedActions, DateTimeOffset ObservedAt)
{
    /// <summary>Completed waits and their immediate edges for a bounded run diagram. Null when only the step graph is available.</summary>
    public WorkflowWaitHistory? WaitHistory { get; init; }

    /// <summary>First failed step in map order when the run needs attention, even if it is beyond the current page.</summary>
    public WorkflowFailedStep? FirstFailedStep { get; init; }

    /// <summary>Up to eight step IDs and names observed at the most recent live lease renewal.</summary>
    public IReadOnlyDictionary<string, string> RunningSteps { get; init; } = System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty;

    /// <summary>The named step at which this run should pause.</summary>
    public string? StopBefore { get; init; }

    /// <summary>The stop target has a saved normal step or was observed at a live renewal, regardless of the visible step page.</summary>
    public bool StopTargetStarted { get; init; }

    /// <summary>A closed run has a saved step with the requested name and no active stop. This does not confirm an external effect.</summary>
    public string? StopTargetAtClose { get; init; }
}

/// <summary>Enough to link to a failure without disclosing the step key, message or result.</summary>
public sealed record WorkflowFailedStep(string StepId, int Ordinal, string Name, bool Keyed, string? ErrorCode, int Attempts);

/// <summary>Direct dependencies for nodes that follow a closed wait. The ordinary step list still links steps through waits.</summary>
public sealed record WorkflowWaitHistory(IReadOnlyList<WorkflowClosedWait> Waits, IReadOnlyDictionary<string, IReadOnlyList<string>> Dependencies);

/// <summary>Timing and status only. Child IDs, correlation IDs, messages and values stay out of the diagram.</summary>
public sealed record WorkflowClosedWait(string WaitId, string Kind, string? EventName, string State, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt,
    IReadOnlyList<string>? DependsOn);

/// <summary>
/// A step without its key, result or error message (those are business data, behind a reveal). <see cref="DependsOn"/> lists the step IDs
/// whose results the handler had when it called this step (24 §19.8); a dependency through a wait, timer or child is followed to the steps
/// before it. Null when the run recorded no dependencies.
/// </summary>
public sealed record WorkflowStepSummary(string StepId, int Ordinal, string Kind, string Name, bool Keyed, int Occurrence, string State,
    string? ErrorCode, int Attempts, int Generation, bool Inherited, bool HasResult, string? ResultType, DateTimeOffset CreatedAt, DateTimeOffset CompletedAt,
    IReadOnlyList<string>? DependsOn = null);

/// <summary>One try; <see cref="Usage"/> is the worker process's usage during the try (process-wide, never the step's alone), null when not recorded.</summary>
public sealed record WorkflowStepAttempt(int Attempt, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Outcome, string? ErrorCode,
    AttemptResourceUsage? Usage = null);

public sealed record WorkflowSupersededRecord(Guid CommandId, string Kind, string RecordId, int Generation, string? State, int? Attempts,
    DateTimeOffset SupersededAt);

public sealed record WorkflowStepDetail(WorkflowStepSummary Step, IReadOnlyList<WorkflowStepAttempt> Attempts,
    IReadOnlyList<WorkflowSupersededRecord> Superseded, DateTimeOffset ObservedAt);

/// <summary>One operator command on the run (the reason is in the audit, under <c>Audit.Read</c>).</summary>
public sealed record WorkflowHistoryEntry(Guid CommandId, string Operation, string ActorSubject, string? ActorDisplay, long ExpectedRevision,
    long ResultingRevision, int Generation, string? Effect, Guid? NewRunId, DateTimeOffset OccurredAt);

/// <summary>Lookup in a body, never a URL: a name and business ID, or attribute equality filters (all must match).</summary>
public sealed record WorkflowLookupRequest(string? Name = null, string? BusinessId = null, IReadOnlyDictionary<string, string>? Attributes = null,
    int? Limit = null);

public sealed record WorkflowDelay(string Kind, string Label, string? RecordId, double Ms, DateTimeOffset From, DateTimeOffset To);

/// <summary>
/// Where a run's time went in its current generation (24 §17.2, §19.6). Every total is an interval union (parallel work counts once):
/// active step time, waiting by kind, retry back-off, activation queue delay and the rest. <see cref="CriticalPath"/> is the chain
/// that determined completion, latest first, through each join (a readable child workflow contributes its own path instead of its
/// blocked interval); <see cref="Delays"/> ranks that path's performance delays (never intended sleeps or event waits) and is empty
/// when the evidence is incomplete. <see cref="Ties"/> names joins two branches finished at once; <see cref="Gaps"/> what the stored
/// data cannot say. <see cref="Provisional"/> is true while the run is not finished.
/// </summary>
public sealed record WorkflowAnalysis(Guid RunId, int Generation, double ElapsedMs, double ActiveMs, IReadOnlyDictionary<string, double> WaitingMs,
    double BackoffMs, double OtherMs, IReadOnlyList<WorkflowDelay> Delays, IReadOnlyList<string> Gaps, double? BaselineP50Ms, int BaselineRuns,
    DateTimeOffset ObservedAt, double QueueMs = 0, IReadOnlyList<WorkflowDelay>? CriticalPath = null, IReadOnlyList<string>? Ties = null,
    bool Provisional = false);

public sealed record WorkflowRerunPreview(Guid RunId, long Revision, int Generation, string StepId, IReadOnlyList<string> Inherited,
    IReadOnlyList<string> Invalidated, IReadOnlyList<string> FreshInput, IReadOnlyList<string> ImpactedChildren, IReadOnlyList<string> Blockers);

/// <summary>Starts a registered workflow from JSON input. A missing business ID derives from the command ID, so a resend reuses the run.</summary>
public sealed record WorkflowStartRequest(Guid CommandId, string Name, JsonNode? Input, int? Version = null, string? BusinessId = null,
    IReadOnlyDictionary<string, string>? Attributes = null);

public sealed record WorkflowStartResult(Guid RunId, string Disposition, long? Revision, string Queue);

/// <summary>
/// A signal by run ID, or (route <c>workflows:signal</c>) by <see cref="Name"/> and <see cref="BusinessId"/>. <see cref="WaitId"/>: the open
/// wait the sender saw; the signal is then refused (409 <c>stale_wait</c>) unless, in the store's signal transaction, that wait is still open
/// at this address and the run is at <see cref="ExpectedRevision"/> (when given). A resend of a stored message is a duplicate first.
/// </summary>
public sealed record WorkflowSignalRequest(string EventName, string MessageId, JsonNode? Payload, string? CorrelationId = null, string? Name = null,
    string? BusinessId = null, string? WaitId = null, long? ExpectedRevision = null);

public sealed record WorkflowSignalResult(Guid RunId, string MessageId, string Disposition);

/// <summary>
/// One command on one run (24 §13, §17.3). <see cref="StepId"/>, <see cref="WaitId"/>, <see cref="Value"/>, <see cref="Input"/>,
/// <see cref="BusinessId"/> and <see cref="Steps"/> apply to the actions that take them; rerun, fork, edit-and-rerun and
/// compensate need <see cref="Acknowledge"/>; supply-result, rerun and compensate need a reason.
/// </summary>
public sealed record WorkflowControlRequest(Guid CommandId, long ExpectedRevision, int? ExpectedGeneration = null, string? Reason = null)
{
    public string? StopBefore { get; init; }

    public string? StepId { get; init; }

    public string? WaitId { get; init; }

    public JsonNode? Value { get; init; }

    public JsonNode? Input { get; init; }

    public string? BusinessId { get; init; }

    public IReadOnlyList<string>? Steps { get; init; }

    public bool Acknowledge { get; init; }
}

/// <summary>A command's answer: applied (with <see cref="Effect"/>) or rejected with a stable <see cref="Code"/>.</summary>
public sealed record WorkflowCommandResult(bool Succeeded, string? Code, Guid RunId, Guid CommandId, long? Revision, int? Generation, string? State,
    string? Effect, Guid? NewRunId, bool Replayed);

public sealed record WorkflowBulkTarget(Guid RunId, string Action, Guid CommandId, long ExpectedRevision, int? ExpectedGeneration = null, string? StepId = null);

/// <summary>One bulk item: <c>applied</c>, <c>accepted</c>, <c>rejected</c>, <c>not_found</c>, <c>forbidden</c>, <c>unavailable</c> or <c>not_attempted</c>.</summary>
public sealed record WorkflowBulkResult(Guid RunId, string Status, string? Code, WorkflowCommandResult? Result);

/// <summary>A read-only impact check (route <c>workflows:preview</c>) under the grants the action itself needs.</summary>
public sealed record WorkflowPreviewRequest(string Action, Guid? RunId = null, string? StepId = null, IReadOnlyList<string>? Steps = null,
    IReadOnlyList<WorkflowBulkTarget>? Items = null);

/// <summary>One bulk item's preview; <see cref="StepId"/> is the failed step a retry would take (the item's own, or the run's only failed step).</summary>
public sealed record WorkflowPreviewItem(Guid RunId, string Status, long? Revision, int? Generation, string? State, IReadOnlyList<string> Blockers)
{
    public string? StepId { get; init; }
}

/// <summary>
/// What the action would touch at the run's current revision: the rerun/fork cut, the compensation targets in order, or one entry
/// per bulk item. The command must then carry this revision (and generation) and an acknowledgment.
/// </summary>
public sealed record WorkflowPreview(string Action, Guid? RunId, long? Revision, int? Generation, string? State, IReadOnlyList<string> Blockers,
    WorkflowRerunPreview? Cut, IReadOnlyList<string>? Compensation, IReadOnlyList<WorkflowPreviewItem>? Items, DateTimeOffset ObservedAt);

/// <summary>
/// What to reveal: <c>input</c>, <c>result</c>, <c>step</c> (<see cref="StepId"/>), <c>event</c> (<see cref="Seq"/>) or
/// <c>wait</c> (<see cref="WaitId"/>) for a payload; <c>error</c>, <c>cleanup</c>, <c>compensation</c>, <c>step</c> or <c>wait</c> for an error.
/// </summary>
public sealed record WorkflowRevealRequest(string Target, string? StepId = null, string? WaitId = null, long? Seq = null, string? Reason = null);

public sealed record RevealedWorkflowValue(Guid RunId, string Target, JsonNode? Value, string? Error);
