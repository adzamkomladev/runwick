using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Runwick.Dashboard.Pages;
using Runwick.Management;

namespace Runwick.Dashboard;

internal sealed record DashboardError(string Code, string Message);

internal sealed record ExpiredJobError(string Code, string Message, Guid JobId);

internal sealed record ControlFailure(string? Code, Guid CommandId, long? ActualRevision);

internal sealed record ControlError(string Code, Guid CommandId);

internal sealed record FailedJobNotice(Guid JobId, string JobName, string Queue, DateTimeOffset At);

internal sealed record ScalingNotice(Guid EventId, string Pool, int OldTarget, int NewTarget, string Reason, DateTimeOffset At);

internal sealed record PausedQueueNotice(string Name, long Revision);

internal sealed record WorkflowNotice(Guid RunId, string Name, string Queue, string? AttentionCode, string? CleanupState, DateTimeOffset At);

internal sealed record DashboardNotifications(IEnumerable<FailedJobNotice>? Failed, IEnumerable<ScalingNotice>? Scaling,
    IEnumerable<PausedQueueNotice>? Paused, IEnumerable<WorkflowNotice>? Attention);

internal sealed record DashboardProblem(int Status, string Code, string Message, string? Permission, string? Path);

internal sealed record QueueQuery(string Name, string? Range, string? From, string? To);

internal sealed record PoolQuery(string Name);

internal sealed record FleetSummary(int Live, int Hosts, long Target, long InFlight, long WorkingSetBytes, double? CpuPercent,
    long MemoryTotalBytes, long MemoryAvailableBytes, BusiestWorker? Busiest);

internal sealed record BusiestWorker(string HostName, Guid InstanceId, long InFlight);

internal sealed record RangeQuery(string? Range, string? From, string? To);

internal sealed record JobTypeQuery(string Name, string? Queue, string? State, string? Range, string? From, string? To);

internal sealed record BulkLimitError(string Code, Guid CommandId, int Limit);

internal sealed record JobOutcome(Guid JobId, string Status, string? Code);

internal sealed record JobBulkOutcome(Guid CommandId, string Operation, long? Expected, List<JobOutcome> Items);

internal sealed record QueueCounts(int Total, int Paused);

internal sealed record ExpiredQuery(bool Expired);

internal sealed record WorkflowGap(string Name, int Version, long ActiveRuns);

internal sealed record ScalingQuery(string? Instance, string? Pool, string? Range, string? From, string? To);

internal sealed record AuditFilter(string? TargetKind, string? TargetId, string? Range, string? From, string? To);

internal sealed record GrantSummary(string Permission, List<string>? Queues);

internal sealed record RetentionSummary(Dictionary<string, int?> Policy, long Revision, IReadOnlyList<RetentionClassProgress> Classes,
    DateTimeOffset ObservedAt);

internal sealed record WorkflowTotals(DateTimeOffset From, DateTimeOffset To, long BucketMs, IReadOnlyList<WorkflowStatsBucket>? Series, long Total);

internal sealed record RunsQuery(string? Queue, string? State, string? JobName, string? Range, string? From, string? To, string? Activations);

internal sealed record JobOutcomes(IEnumerable<JobOutcome> Items);

internal sealed record WorkflowQuery(string? Queue, string? Name, string? Version, string? State, string? WaitKind, string? AttentionCode,
    string? Range, string? From, string? To, string? Overdue);

internal sealed record WorkflowList(ManagementPage<WorkflowSummary> Workflows, WorkflowStats Stats, long? MatchingTotal, DateTimeOffset? CursorFrom);

internal sealed record WorkflowCursor(DateTimeOffset ObservedAt, string? Next, DateTimeOffset? CursorFrom);

internal sealed record WorkflowListPage(IReadOnlyList<WorkflowSummary> Items, DateTimeOffset ObservedAt, string? Next, DateTimeOffset CursorFrom);

internal sealed record WorkflowHead(string ReadScope, WorkflowSummary Run, string BusinessId, DateTimeOffset? DeadlineAt, DateTimeOffset? DetailExpiredAt,
    double ActiveMs, int Steps, int FailedSteps, WorkflowFailedStep? FirstFailedStep, IReadOnlyList<WorkflowOpenWait> OpenWaits,
    IReadOnlyDictionary<string, string> Attributes, WorkflowLineage Lineage, bool HasResult, bool HasError, IReadOnlyList<string> AllowedActions,
    WorkflowWaitHistory? WaitHistory, IReadOnlyDictionary<string, string> RunningSteps, string? StopBefore, bool StopTargetStarted, string? StopTargetAtClose);

internal sealed record WorkflowClock(DateTimeOffset ObservedAt, double ElapsedMs);

internal sealed record WorkflowPanel(WorkflowStepSummary Step, IReadOnlyList<WorkflowStepAttempt> Attempts, IReadOnlyList<WorkflowSupersededRecord> Superseded);

internal sealed record WorkflowStepsPage(IReadOnlyList<WorkflowStepSummary> Items, string? Next);

internal sealed record WorkflowPattern(string Name, int Version, int Runs, WorkflowPatternStep[] Steps);

internal sealed record WorkflowPatternStep(string Name, string Kind, int Seen, WorkflowDependency[] After, double UsualMs);

internal sealed record WorkflowDependency(string Kind, string Name);

internal sealed record WorkflowOutcomes(IEnumerable<WorkflowOutcomeRow> Items);

internal sealed record WorkflowOutcomeRow(Guid RunId, string Status, string? Code);

internal sealed record WorkerCapabilities(Guid InstanceId, string HostName, string Status, JsonNode? Workflows);

internal sealed record ComparisonQuery(string? Name, string? Queue, string? State, string? AVersion, string? AFrom, string? ATo,
    string? BVersion, string? BFrom, string? BTo);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AuditFilter))]
[JsonSerializable(typeof(AuditStats))]
[JsonSerializable(typeof(BulkLimitError))]
[JsonSerializable(typeof(BusiestWorker))]
[JsonSerializable(typeof(CapacityControlResult))]
[JsonSerializable(typeof(ComparisonQuery))]
[JsonSerializable(typeof(ControlError))]
[JsonSerializable(typeof(ControlFailure))]
[JsonSerializable(typeof(DashboardError))]
[JsonSerializable(typeof(DashboardNotifications))]
[JsonSerializable(typeof(DashboardProblem))]
[JsonSerializable(typeof(Dictionary<Guid, Guid>))]
[JsonSerializable(typeof(Dictionary<string, bool>))]
[JsonSerializable(typeof(ExpiredJobError))]
[JsonSerializable(typeof(ExpiredQuery))]
[JsonSerializable(typeof(FailedJobNotice))]
[JsonSerializable(typeof(FleetSummary))]
[JsonSerializable(typeof(GrantSummary))]
[JsonSerializable(typeof(IReadOnlyList<BulkCancelResult>))]
[JsonSerializable(typeof(IReadOnlyList<BulkRetryResult>))]
[JsonSerializable(typeof(IReadOnlyList<JobTypeSummary>))]
[JsonSerializable(typeof(IReadOnlyList<WorkflowBulkResult>))]
[JsonSerializable(typeof(IReadOnlyList<WorkflowTypeSummary>))]
[JsonSerializable(typeof(JobBulkOutcome))]
[JsonSerializable(typeof(JobControlResult))]
[JsonSerializable(typeof(JobDetail))]
[JsonSerializable(typeof(JobOutcome))]
[JsonSerializable(typeof(JobOutcomes))]
[JsonSerializable(typeof(JobStats))]
[JsonSerializable(typeof(JobTypePage.Body))]
[JsonSerializable(typeof(JobTypeQuery))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(List<GrantSummary>))]
[JsonSerializable(typeof(List<JobTypeSummary>))]
[JsonSerializable(typeof(List<QueueSummary>))]
[JsonSerializable(typeof(List<ScheduleSummary>))]
[JsonSerializable(typeof(List<ScopeSummary>))]
[JsonSerializable(typeof(List<WorkerCapabilities>))]
[JsonSerializable(typeof(List<WorkerSummary>))]
[JsonSerializable(typeof(List<WorkflowGap>))]
[JsonSerializable(typeof(List<WorkflowTypeSummary>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(ManagementDispatchResult))]
[JsonSerializable(typeof(ManagementPage<AuditEntry>))]
[JsonSerializable(typeof(ManagementPage<JobSummary>))]
[JsonSerializable(typeof(ManagementPage<QueueSummary>))]
[JsonSerializable(typeof(ManagementPage<ScalingEventSummary>))]
[JsonSerializable(typeof(ManagementPage<ScheduleSummary>))]
[JsonSerializable(typeof(ManagementPage<ScopeSummary>))]
[JsonSerializable(typeof(ManagementPage<WorkerSummary>))]
[JsonSerializable(typeof(ManagementPage<WorkflowHistoryEntry>))]
[JsonSerializable(typeof(ManagementPage<WorkflowStepSummary>))]
[JsonSerializable(typeof(ManagementPage<WorkflowSummary>))]
[JsonSerializable(typeof(ManagementSettings))]
[JsonSerializable(typeof(ManagementStoreSnapshot))]
[JsonSerializable(typeof(PausedQueueNotice))]
[JsonSerializable(typeof(PoolQuery))]
[JsonSerializable(typeof(QueueControlResult))]
[JsonSerializable(typeof(QueueCounts))]
[JsonSerializable(typeof(QueueQuery))]
[JsonSerializable(typeof(RangeQuery))]
[JsonSerializable(typeof(ReasonBody))]
[JsonSerializable(typeof(RetentionPage.PolicyBody))]
[JsonSerializable(typeof(RetentionPolicyResult))]
[JsonSerializable(typeof(RetentionSummary))]
[JsonSerializable(typeof(RetentionView))]
[JsonSerializable(typeof(RevealedError))]
[JsonSerializable(typeof(RevealedPayload))]
[JsonSerializable(typeof(RevealedWorkflowValue))]
[JsonSerializable(typeof(RevisionBody))]
[JsonSerializable(typeof(RunPage.JobBody))]
[JsonSerializable(typeof(RunsPage.BulkBody))]
[JsonSerializable(typeof(RunsQuery))]
[JsonSerializable(typeof(ScalingNotice))]
[JsonSerializable(typeof(ScalingQuery))]
[JsonSerializable(typeof(ScheduleControlResult))]
[JsonSerializable(typeof(ScheduleDetail))]
[JsonSerializable(typeof(ScheduleStats))]
[JsonSerializable(typeof(WorkerCapabilities))]
[JsonSerializable(typeof(WorkersPage.CapacityBody))]
[JsonSerializable(typeof(WorkflowAnalysis))]
[JsonSerializable(typeof(WorkflowCommandResult))]
[JsonSerializable(typeof(WorkflowComparison))]
[JsonSerializable(typeof(WorkflowControls.ControlBody))]
[JsonSerializable(typeof(WorkflowDetail))]
[JsonSerializable(typeof(WorkflowGap))]
[JsonSerializable(typeof(WorkflowList))]
[JsonSerializable(typeof(WorkflowListPage))]
[JsonSerializable(typeof(WorkflowCursor))]
[JsonSerializable(typeof(WorkflowHead))]
[JsonSerializable(typeof(WorkflowClock))]
[JsonSerializable(typeof(WorkflowPanel))]
[JsonSerializable(typeof(WorkflowStepsPage))]
[JsonSerializable(typeof(WorkflowPattern))]
[JsonSerializable(typeof(List<WorkflowSummary>))]
[JsonSerializable(typeof(WorkflowSummary[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(WorkflowNotice))]
[JsonSerializable(typeof(WorkflowOutcomeRow))]
[JsonSerializable(typeof(WorkflowOutcomes))]
[JsonSerializable(typeof(WorkflowPreview))]
[JsonSerializable(typeof(WorkflowQuery))]
[JsonSerializable(typeof(WorkflowRunPage.RevealBody))]
[JsonSerializable(typeof(WorkflowRunPage.SignalBody))]
[JsonSerializable(typeof(WorkflowSignalResult))]
[JsonSerializable(typeof(WorkflowStartResult))]
[JsonSerializable(typeof(WorkflowStats))]
[JsonSerializable(typeof(WorkflowStepDetail))]
[JsonSerializable(typeof(WorkflowTotals))]
[JsonSerializable(typeof(WorkflowsPage.AttributesBody))]
[JsonSerializable(typeof(WorkflowsPage.BulkBody), TypeInfoPropertyName = "WorkflowBulkBody")]
[JsonSerializable(typeof(WorkflowsPage.FilterBody))]
[JsonSerializable(typeof(WorkflowsPage.LookupBody))]
[JsonSerializable(typeof(WorkflowsPage.PreviewBody))]
[JsonSerializable(typeof(WorkflowsPage.StartBody))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
internal sealed partial class DashboardJson : JsonSerializerContext;
