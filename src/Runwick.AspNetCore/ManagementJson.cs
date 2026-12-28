using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Runwick.Management;

namespace Microsoft.AspNetCore.Builder;

public static partial class RunwickManagementEndpointRouteBuilderExtensions
{
    sealed record ExpiredRunResponse(string Code, string Message, Guid RunId);

    sealed record ExpiredJobResponse(string Code, string Message, Guid JobId);

    sealed record AntiforgeryResponse(string? Token, string HeaderName);

    sealed record CancelResponse(IReadOnlyList<BulkCancelResult> Items);

    sealed record RetryResponse(IReadOnlyList<BulkRetryResult> Items);

    sealed record JobTypesResponse(IReadOnlyList<JobTypeSummary> Items);

    sealed record CapacityResponse(string ScopeKind, string ScopeKey, int? Capacity, long? PolicyRevision, int? LivePermits, bool Replayed, Guid CommandId);

    sealed record RetentionResponse(JsonObject Policy, long Revision, IReadOnlyList<RetentionClassProgress> Classes, DateTimeOffset ObservedAt);

    sealed record PolicyResponse(long? Revision, JsonObject Policy, bool Replayed, Guid CommandId);

    sealed record JobResponse(Guid JobId, string? Effect, int? Generation, long? Revision, string? State, bool Replayed, Guid CommandId);

    sealed record QueueResponse(string Queue, bool? Paused, long? Revision, bool Replayed, Guid CommandId);

    sealed record ScheduleResponse(string Key, bool? Paused, bool? NeedsReview, long? DefinitionRevision, long? ControlRevision,
        Guid? JobId, bool Replayed, Guid CommandId);

    sealed record WorkflowTypesResponse(IReadOnlyList<WorkflowTypeSummary> Items);

    sealed record StartResponse(Guid RunId, string Disposition, long? Revision, string Queue, Guid CommandId);

    sealed record BulkWorkflowResponse(IReadOnlyList<WorkflowBulkResult> Items);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(AntiforgeryResponse))]
    [JsonSerializable(typeof(AttributesBody))]
    [JsonSerializable(typeof(AuditStats))]
    [JsonSerializable(typeof(BulkBody<BulkCancelItem>))]
    [JsonSerializable(typeof(BulkBody<BulkRetryItem>))]
    [JsonSerializable(typeof(BulkBody<WorkflowBulkTarget>))]
    [JsonSerializable(typeof(BulkWorkflowResponse))]
    [JsonSerializable(typeof(CancelResponse))]
    [JsonSerializable(typeof(CapacityBody))]
    [JsonSerializable(typeof(CapacityResponse))]
    [JsonSerializable(typeof(DispatchBody))]
    [JsonSerializable(typeof(ErrorBody))]
    [JsonSerializable(typeof(EventsPage))]
    [JsonSerializable(typeof(ExpiredJobResponse))]
    [JsonSerializable(typeof(ExpiredRunResponse))]
    [JsonSerializable(typeof(IReadOnlyList<BulkCancelResult>))]
    [JsonSerializable(typeof(IReadOnlyList<BulkRetryResult>))]
    [JsonSerializable(typeof(IReadOnlyList<JobTypeSummary>))]
    [JsonSerializable(typeof(IReadOnlyList<WorkflowBulkResult>))]
    [JsonSerializable(typeof(IReadOnlyList<WorkflowTypeSummary>))]
    [JsonSerializable(typeof(JobBody))]
    [JsonSerializable(typeof(JobDetail))]
    [JsonSerializable(typeof(JobResponse))]
    [JsonSerializable(typeof(JobStats))]
    [JsonSerializable(typeof(JobTypesResponse))]
    [JsonSerializable(typeof(LookupBody))]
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
    [JsonSerializable(typeof(PolicyResponse))]
    [JsonSerializable(typeof(PreviewBody))]
    [JsonSerializable(typeof(QueueBody))]
    [JsonSerializable(typeof(QueueResponse))]
    [JsonSerializable(typeof(ReasonBody))]
    [JsonSerializable(typeof(RetentionBody))]
    [JsonSerializable(typeof(RetentionResponse))]
    [JsonSerializable(typeof(RetryResponse))]
    [JsonSerializable(typeof(RevealBody))]
    [JsonSerializable(typeof(RevealedError))]
    [JsonSerializable(typeof(RevealedPayload))]
    [JsonSerializable(typeof(RevealedWorkflowValue))]
    [JsonSerializable(typeof(ScheduleBody))]
    [JsonSerializable(typeof(ScheduleDetail))]
    [JsonSerializable(typeof(ScheduleResponse))]
    [JsonSerializable(typeof(ScheduleStats))]
    [JsonSerializable(typeof(SignalBody))]
    [JsonSerializable(typeof(StartBody))]
    [JsonSerializable(typeof(StartResponse))]
    [JsonSerializable(typeof(WorkflowAnalysis))]
    [JsonSerializable(typeof(WorkflowBody))]
    [JsonSerializable(typeof(WorkflowCommandResult))]
    [JsonSerializable(typeof(WorkflowComparison))]
    [JsonSerializable(typeof(WorkflowDetail))]
    [JsonSerializable(typeof(WorkflowPreview))]
    [JsonSerializable(typeof(WorkflowRerunPreview))]
    [JsonSerializable(typeof(WorkflowSignalResult))]
    [JsonSerializable(typeof(WorkflowStats))]
    [JsonSerializable(typeof(WorkflowStepDetail))]
    [JsonSerializable(typeof(WorkflowTypesResponse))]
    sealed partial class ManagementJson : JsonSerializerContext;
}
