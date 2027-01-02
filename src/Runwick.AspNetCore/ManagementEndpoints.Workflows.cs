using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Runwick.Management;

namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Workflow routes (24 §17.5) under <c>{prefix}/v1</c>. Run and step IDs are the only identifiers in paths; business IDs,
/// keys, reasons, inputs and selections travel in bodies.
/// </summary>
public static partial class RunwickManagementEndpointRouteBuilderExtensions
{
    // A workflow input or supplied result may be 256 KiB once serialized (24 §2.4): these routes take that plus envelope.
    const int WorkflowMaxBody = 256 * 1024 + 16 * 1024;

    static bool WorkflowValueRoute(string path) => path.EndsWith("/workflows:start", StringComparison.Ordinal)
        || path.EndsWith("/edit-and-rerun", StringComparison.Ordinal) || path.EndsWith("/supply-result", StringComparison.Ordinal);

    static bool ReadOnlyPost(string path) =>
        path.EndsWith("/workflows:lookup", StringComparison.Ordinal) || path.EndsWith("/workflows:preview", StringComparison.Ordinal)
        || path.EndsWith("/workflows:list", StringComparison.Ordinal) || path.EndsWith("/workflows:stats", StringComparison.Ordinal)
        || path.EndsWith("/workflows:compare", StringComparison.Ordinal);

    // List, stats and compare: the GET routes' query parameters; the POST forms (workflows:list, :stats, :compare) take the same
    // parameters plus an attribute filter in the body, so no attribute value reaches a URL (24 §17.5).
    static WorkflowListQuery ListQuery(HttpContext ctx, IReadOnlyDictionary<string, string>? attributes) =>
        new(Q(ctx, "queue"), Q(ctx, "name"), QInt(ctx, "version"), Q(ctx, "state"), Q(ctx, "waitKind"), Q(ctx, "attentionCode"),
            QTime(ctx, "from"), QTime(ctx, "to"), QInt(ctx, "limit"), Q(ctx, "cursor"), Q(ctx, "overdue") is "true" or "1", attributes);

    static WorkflowStatsQuery StatsQuery(HttpContext ctx, IReadOnlyDictionary<string, string>? attributes) =>
        new(Q(ctx, "queue"), Q(ctx, "name"), QInt(ctx, "version"), QTime(ctx, "from"), QTime(ctx, "to"),
            QInt(ctx, "bucketSeconds") is { } b ? TimeSpan.FromSeconds(b) : null, attributes);

    static WorkflowCompareQuery CompareQuery(HttpContext ctx, IReadOnlyDictionary<string, string>? attributes) =>
        new(Q(ctx, "name") ?? "", new WorkflowCompareSide(QInt(ctx, "aVersion"), QTime(ctx, "aFrom"), QTime(ctx, "aTo")),
            new WorkflowCompareSide(QInt(ctx, "bVersion"), QTime(ctx, "bFrom"), QTime(ctx, "bTo")), Q(ctx, "queue"), Q(ctx, "state"), attributes);

    static void MapWorkflowRoutes(RouteGroupBuilder g)
    {
        g.MapGet("workflowtypes", async (HttpContext ctx, CancellationToken _) =>
            Ok(new WorkflowTypesResponse(await Session(ctx).ListWorkflowTypesAsync(Caller(ctx), ctx.RequestAborted))));
        g.MapGet("workflows", async (HttpContext ctx, CancellationToken _) =>
            Ok(await Session(ctx).ListWorkflowsAsync(Caller(ctx), ListQuery(ctx, null), ctx.RequestAborted)));
        g.MapGet("workflows/stats", async (HttpContext ctx, CancellationToken _) =>
            Ok(await Session(ctx).GetWorkflowStatsAsync(Caller(ctx), StatsQuery(ctx, null), ctx.RequestAborted)));
        g.MapGet("workflows/compare", async (HttpContext ctx, CancellationToken _) =>
            Ok(await Session(ctx).CompareWorkflowsAsync(Caller(ctx), CompareQuery(ctx, null), ctx.RequestAborted)));
        g.MapPost("workflows:list", async (HttpContext ctx, CancellationToken _) =>
            Ok(await Session(ctx).ListWorkflowsAsync(Caller(ctx), ListQuery(ctx, (await Body<AttributesBody>(ctx)).Attributes), ctx.RequestAborted)));
        g.MapPost("workflows:stats", async (HttpContext ctx, CancellationToken _) =>
            Ok(await Session(ctx).GetWorkflowStatsAsync(Caller(ctx), StatsQuery(ctx, (await Body<AttributesBody>(ctx)).Attributes), ctx.RequestAborted)));
        g.MapPost("workflows:compare", async (HttpContext ctx, CancellationToken _) =>
            Ok(await Session(ctx).CompareWorkflowsAsync(Caller(ctx), CompareQuery(ctx, (await Body<AttributesBody>(ctx)).Attributes), ctx.RequestAborted)));
        g.MapPost("workflows:lookup", async (HttpContext ctx, CancellationToken _) =>
        {
            var b = await Body<LookupBody>(ctx);
            return Ok(await Session(ctx).LookupWorkflowsAsync(Caller(ctx), new WorkflowLookupRequest(b.Name, b.BusinessId, b.Attributes, b.Limit),
                ctx.RequestAborted));
        });
        g.MapGet("workflows/{id:guid}", async (HttpContext ctx, Guid id) => Ok(await Session(ctx).GetWorkflowAsync(Caller(ctx), id, ctx.RequestAborted)));
        g.MapGet("workflows/{id:guid}/analysis", async (HttpContext ctx, Guid id) =>
            Ok(await Session(ctx).AnalyzeWorkflowAsync(Caller(ctx), id, QBool(ctx, "baseline"), ctx.RequestAborted)));
        g.MapGet("workflows/{id:guid}/steps", async (HttpContext ctx, Guid id) =>
            Ok(await Session(ctx).ListWorkflowStepsAsync(Caller(ctx), id, QInt(ctx, "limit"), Q(ctx, "cursor"), ctx.RequestAborted)));
        g.MapGet("workflows/{id:guid}/steps/{stepId}", async (HttpContext ctx, Guid id, string stepId) =>
            Ok(await Session(ctx).GetWorkflowStepAsync(Caller(ctx), id, stepId, ctx.RequestAborted)));
        g.MapGet("workflows/{id:guid}/history", async (HttpContext ctx, Guid id) =>
            Ok(await Session(ctx).ListWorkflowHistoryAsync(Caller(ctx), id, QInt(ctx, "limit"), Q(ctx, "cursor"), ctx.RequestAborted)));
        g.MapGet("workflows/{id:guid}/steps/{stepId}/rerun-preview", async (HttpContext ctx, Guid id, string stepId) =>
            Ok(await Session(ctx).PreviewWorkflowRerunAsync(Caller(ctx), id, stepId, ctx.RequestAborted)));

        g.MapPost("workflows:start", async (HttpContext ctx, CancellationToken _) =>
        {
            var b = await Body<StartBody>(ctx);
            var r = await Session(ctx).StartWorkflowAsync(Caller(ctx), new WorkflowStartRequest(b.CommandId, b.Name ?? "", b.Input, b.Version, b.BusinessId,
                b.Attributes), ctx.RequestAborted);
            return Results.Json(new StartResponse(r.RunId, r.Disposition, r.Revision, r.Queue, b.CommandId), ManagementJson.Default, statusCode: r.Disposition == "created" ? 201 : 200);
        });
        g.MapPost("workflows/{id:guid}/signal", (HttpContext ctx, Guid id) => SignalAsync(ctx, id));
        g.MapPost("workflows:signal", (HttpContext ctx, CancellationToken _) => SignalAsync(ctx, null));
        foreach (var action in (string[])["wake", "pause", "resume", "cancel", "edit-and-rerun", "compensate"])
        {
            g.MapPost("workflows/{id:guid}/" + action, (HttpContext ctx, Guid id) => WorkflowAsync(ctx, id, action, null));
        }

        foreach (var action in (string[])["retry", "supply-result", "rerun", "fork"])
        {
            g.MapPost("workflows/{id:guid}/steps/{stepId}/" + action, (HttpContext ctx, Guid id, string stepId) => WorkflowAsync(ctx, id, action, stepId));
        }

        g.MapPost("workflows:bulk", async (HttpContext ctx, CancellationToken _) =>
        {
            // Validate the envelope and every item before dispatch. Ignoring stopBefore would immediately pause a run.
            var b = await Body<WorkflowBulkBody>(ctx, StrictBody);
            return Ok(new BulkWorkflowResponse(await Session(ctx).BulkWorkflowsAsync(Caller(ctx), b.Items ?? [], b.Reason, ctx.RequestAborted)));
        });
        g.MapPost("workflows:preview", async (HttpContext ctx, CancellationToken _) =>
        {
            var b = await Body<PreviewBody>(ctx, StrictBody);
            return Ok(await Session(ctx).PreviewWorkflowAsync(Caller(ctx), new WorkflowPreviewRequest(b.Action ?? "", b.RunId, b.StepId, b.Steps, b.Items),
                ctx.RequestAborted));
        });
        g.MapPost("workflows/{id:guid}/payload:reveal", (HttpContext ctx, Guid id) => RevealAsync(ctx, id, error: false));
        g.MapPost("workflows/{id:guid}/error:reveal", (HttpContext ctx, Guid id) => RevealAsync(ctx, id, error: true));
    }

    static async Task<IResult> SignalAsync(HttpContext ctx, Guid? id)
    {
        var b = await Body<SignalBody>(ctx);
        var r = await Session(ctx).SignalWorkflowAsync(Caller(ctx), id, new WorkflowSignalRequest(b.EventName ?? "", b.MessageId ?? "", b.Payload,
            b.CorrelationId, b.Name, b.BusinessId, b.WaitId, b.ExpectedRevision), ctx.RequestAborted);
        return Results.Json(r, ManagementJson.Default, statusCode: r.Disposition == "accepted" ? 202 : 200);
    }

    static async Task<IResult> WorkflowAsync(HttpContext ctx, Guid id, string action, string? stepId)
    {
        // A misspelled stopBefore would turn a targeted stop into an immediate pause.
        var b = await Body<WorkflowBody>(ctx, action == "pause" ? StrictBody : ManagementJson.Default);
        var r = await Session(ctx).ControlWorkflowAsync(Caller(ctx), id, action, new WorkflowControlRequest(b.CommandId, b.ExpectedRevision,
            b.ExpectedGeneration, b.Reason)
        {
            StepId = stepId, StopBefore = b.StopBefore, WaitId = b.WaitId, Value = b.Value, Input = b.Input, BusinessId = b.BusinessId, Steps = b.Steps, Acknowledge = b.Acknowledge,
        }, ctx.RequestAborted);
        // A pending cooperative request (the body still runs to its next checkpoint) is 202; it does not claim the body stopped.
        return r.Succeeded
            ? Results.Json(r, ManagementJson.Default, statusCode: r.Effect is "cancel_requested" or "pause_requested" or "stop_requested" ? 202 : 200)
            : Error(409, r.Code!, "The workflow command was rejected.", b.CommandId, r.Revision);
    }

    static async Task<IResult> RevealAsync(HttpContext ctx, Guid id, bool error)
    {
        var b = await Body<RevealBody>(ctx);
        return Ok(await Session(ctx).RevealWorkflowAsync(Caller(ctx), id, error, new WorkflowRevealRequest(b.Target ?? "", b.StepId, b.WaitId, b.Seq, b.Reason),
            ctx.RequestAborted));
    }

    // Request bodies: only these fields are read; an actor or grant in a body is ignored.
    sealed class AttributesBody
    {
        public Dictionary<string, string>? Attributes { get; set; }
    }

    sealed class LookupBody
    {
        public string? Name { get; set; }

        public string? BusinessId { get; set; }

        public Dictionary<string, string>? Attributes { get; set; }

        public int? Limit { get; set; }
    }

    // The start body is strict (24 §17.3): an unknown field, such as a submitted definition, is 400 invalid_request, never ignored.
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    sealed class StartBody
    {
        public Guid CommandId { get; set; }

        public string? Name { get; set; }

        public int? Version { get; set; }

        public JsonNode? Input { get; set; }

        public string? BusinessId { get; set; }

        public Dictionary<string, string>? Attributes { get; set; }
    }

    sealed class SignalBody
    {
        public string? Name { get; set; }

        public string? BusinessId { get; set; }

        public string? EventName { get; set; }

        public string? MessageId { get; set; }

        public string? CorrelationId { get; set; }

        public JsonNode? Payload { get; set; }

        /// <summary>The open wait the sender saw (24 §17.4): refused as 409 <c>stale_wait</c> unless still open at this address.</summary>
        public string? WaitId { get; set; }

        public long? ExpectedRevision { get; set; }
    }

    sealed class WorkflowBody
    {
        public string? StopBefore { get; set; }

        public Guid CommandId { get; set; }

        public long ExpectedRevision { get; set; }

        public int? ExpectedGeneration { get; set; }

        public string? Reason { get; set; }

        public string? WaitId { get; set; }

        public JsonNode? Value { get; set; }

        public JsonNode? Input { get; set; }

        public string? BusinessId { get; set; }

        public List<string>? Steps { get; set; }

        public bool Acknowledge { get; set; }
    }

    sealed class WorkflowBulkBody : BulkBody<WorkflowBulkTarget>
    {
        // The CLI sends its batch ID as well as the per-item command IDs used for replay.
        public Guid? CommandId { get; set; }
    }

    sealed class PreviewBody
    {
        public string? Action { get; set; }

        public Guid? RunId { get; set; }

        public string? StepId { get; set; }

        public List<string>? Steps { get; set; }

        public List<WorkflowBulkTarget>? Items { get; set; }
    }

    sealed class RevealBody
    {
        public string? Target { get; set; }

        public string? StepId { get; set; }

        public string? WaitId { get; set; }

        public long? Seq { get; set; }

        public string? Reason { get; set; }
    }
}
