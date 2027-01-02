using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Inertia.Net;
using Microsoft.AspNetCore.Http;
using Runwick.Management;
using P = Runwick.Management.ManagementPermissions;

namespace Runwick.Dashboard.Pages;

// Workflows (24 §18): pages over the workflow session reads (24 §17.2) and controls that call the same session commands as the HTTP
// API, with this mount's antiforgery, command ID and 303 pipeline. No input, result, error text or reason is ever a prop: those
// travel only in a reveal, a plain JSON answer the client keeps in component state.

/// <summary>
/// Workflows (24 §18.2): <c>/workflows?queue&amp;name&amp;version&amp;state&amp;waitKind&amp;attentionCode&amp;range|from&amp;to&amp;cursor</c>. The list, the counts
/// by state with the age of the oldest, the registered and stored types for the start action, a business-ID lookup (<c>POST
/// /workflows:lookup</c>, in the body), start and bulk.
/// </summary>
internal sealed class WorkflowsPage : DashboardPage
{
    public override string Component => "Workflows";

    public override string Permission => P.WorkflowsRead;

    public override IReadOnlyDictionary<string, string> Props { get; } =
        Pages.Props.Of(("workflows", P.WorkflowsRead), ("workflowRows", P.WorkflowsRead), ("stats", P.WorkflowsRead), ("types", P.WorkflowsRead), ("query", P.WorkflowsRead));

    public override IReadOnlySet<string> Optional { get; } = new HashSet<string>(StringComparer.Ordinal) { "workflowRows" };

    protected override InertiaProp Wrap(string prop, Func<CancellationToken, Task<JsonElement>> load)
    {
        var value = base.Wrap(prop, load);
        return prop == "workflowRows" ? value.SendChangedRows() : value;
    }

    // Per request. Live polls split off the rows so a fresh observation time or protected
    // cursor cannot invalidate their fingerprint. Both props use the same authorized read.
    DateTimeOffset? cursorFrom;
    Task<ManagementPage<WorkflowSummary>>? snapshot;
    Task<ManagementPage<WorkflowSummary>> SnapshotAsync(DashboardRequest r) => snapshot ??= r.ListAsync(cursor =>
    {
        var (from, to) = r.Range();
        // A preset moves on each poll, but the management cursor seals this exact instant.
        cursorFrom = r.Q("range") is null ? null : from;
        return r.Session.ListWorkflowsAsync(r.Caller, new WorkflowListQuery(r.Q("queue"), r.Q("name"), r.QInt("version"), r.Q("state"), r.Q("waitKind"),
            r.Q("attentionCode"), from, to, r.QInt("limit"), cursor, r.Q("overdue") is "1" or "true"), r.Ct);
    });

    async Task<object> ListAsync(DashboardRequest r)
    {
        var page = await SnapshotAsync(r);
        if (r.Partial(Component)?.Contains("workflowRows") == true
            && !r.Http.Request.Headers.GetCommaSeparatedValues(InertiaHeaders.PartialExcept).Contains("workflowRows", StringComparer.Ordinal))
        {
            return new WorkflowCursor(page.ObservedAt, page.Next, cursorFrom);
        }

        return cursorFrom is null ? page : new WorkflowListPage(page.Items, page.ObservedAt, page.Next, cursorFrom.Value);
    }

    protected override async Task<object?> LoadAsync(DashboardRequest r, string prop) => prop switch
    {
        "workflows" => await ListAsync(r),
        "workflowRows" => (await SnapshotAsync(r)).Items,
        "stats" => await Stats(r),
        "types" => await r.Session.ListWorkflowTypesAsync(r.Caller, r.Ct),
        _ => new WorkflowQuery(r.Q("queue"), r.Q("name"), r.Q("version"), r.Q("state"), r.Q("waitKind"), r.Q("attentionCode"), r.Q("range"), r.Q("from"), r.Q("to"), r.Q("overdue")),
    };

    /// <summary>Exact counts by name, version, queue, state and attention code over the page's filters (24 §17.2).</summary>
    internal static Task<WorkflowStats> Stats(DashboardRequest r, bool filtered = true)
    {
        var (from, to) = filtered ? r.Range() : (null, null);
        return r.StatsAsync(() => r.Session.GetWorkflowStatsAsync(r.Caller,
                filtered ? new WorkflowStatsQuery(r.Q("queue"), r.Q("name"), r.QInt("version"), from, to) : new WorkflowStatsQuery(), r.Ct),
            () => new WorkflowStats([], 0, DateTimeOffset.UtcNow));
    }

    /// <summary><c>POST /workflows:lookup</c>: the name and business ID (or attributes) in the body, never a URL. Plain JSON, no prop.</summary>
    public static async Task LookupAsync(DashboardRequest r)
    {
        if (await DashboardControls.ReadAsync<LookupBody>(r, commandId: false) is not { } read)
        {
            return;
        }

        var b = read.Body;
        var page = await r.Session.LookupWorkflowsAsync(r.Caller, new WorkflowLookupRequest(b.Name, b.BusinessId, b.Attributes, b.Limit), r.Ct);
        r.Http.Response.StatusCode = StatusCodes.Status200OK;
        await r.Http.Response.WriteAsJsonAsync(page, DashboardJson.Default.Object, cancellationToken: r.Ct);
    }

    /// <summary>
    /// <c>POST /workflows:filter</c>: the list and the counts under the page's query filters plus an attribute filter (one or two
    /// pairs) and the list cursor, both in the body, so no attribute value reaches a URL (24 §18.2). Plain JSON, no prop.
    /// </summary>
    public static async Task FilterAsync(DashboardRequest r)
    {
        if (await DashboardControls.ReadAsync<FilterBody>(r, commandId: false) is not { } read)
        {
            return;
        }

        var b = read.Body;
        var (from, to) = r.Range();
        // A relative range moves on each new search. Load more echoes the
        // exact lower bound sealed into the cursor, including fractional ticks.
        var preset = r.Q("range") is not null;
        if (preset && b.Cursor is not null && b.CursorFrom is { } bound)
        {
            from = bound;
        }

        var query = new WorkflowListQuery(r.Q("queue"), r.Q("name"), r.QInt("version"), r.Q("state"), r.Q("waitKind"), r.Q("attentionCode"),
            from, to, b.Limit ?? r.QInt("limit"), b.Cursor, r.Q("overdue") is "1" or "true", b.Attributes);
        var workflows = await r.Session.ListWorkflowsAsync(r.Caller, query, r.Ct);
        var stats = await r.Session.GetWorkflowStatsAsync(r.Caller, new WorkflowStatsQuery(query.Queue, query.Name, query.Version, from, to, Attributes: b.Attributes), r.Ct);
        // Stats group by state and attention code. Open wait kind and due time
        // aren't dimensions, so in those views report just the rows loaded.
        long? matchingTotal = query.WaitKind is not null || query.Overdue ? null : stats.Cells
            .Where(c => (query.State is null || query.State == c.State) && (query.AttentionCode is null || query.AttentionCode == c.AttentionCode))
            .Sum(c => c.Runs);
        r.Http.Response.StatusCode = StatusCodes.Status200OK;
        await r.Http.Response.WriteAsJsonAsync(new WorkflowList(workflows, stats, matchingTotal, preset ? from : null), DashboardJson.Default.Object, cancellationToken: r.Ct);
    }

    /// <summary><c>POST /workflows:preview</c>: the read-only impact of fork, edit-and-rerun, rerun, compensate or bulk. Plain JSON.</summary>
    public static async Task PreviewAsync(DashboardRequest r)
    {
        if (await DashboardControls.ReadAsync<PreviewBody>(r, commandId: false, strict: true) is not { } read)
        {
            return;
        }

        var b = read.Body;
        // The dashboard's own bulk cap holds for the preview too, so a preview never promises what the submit refuses.
        if (b.Items is { Count: > ManagementSession.MaxBulkItems })
        {
            await DashboardMount.WriteErrorAsync(r.Http, 400, "invalid_request", "A bulk request carries 1-100 items.");
            return;
        }

        var preview = await r.Session.PreviewWorkflowAsync(r.Caller, new WorkflowPreviewRequest(b.Action ?? "", b.RunId, b.StepId, b.Steps, b.Items), r.Ct);
        r.Http.Response.StatusCode = StatusCodes.Status200OK;
        await r.Http.Response.WriteAsJsonAsync(preview, DashboardJson.Default.Object, cancellationToken: r.Ct);
    }

    /// <summary><c>POST /workflows:start</c>: a registered name and version, JSON input and an optional business ID; the answer is the new run's page.</summary>
    public static async Task StartAsync(DashboardRequest r)
    {
        // Every workflow page and POST needs Workflows.Read (24 §18.1): checked before the run is made, not after it on the redirect.
        if (!r.Has(P.WorkflowsRead))
        {
            throw new ManagementDeniedException(P.WorkflowsRead);
        }

        if (await DashboardControls.ReadAsync<StartBody>(r) is not { } read)
        {
            return;
        }

        var b = read.Body;
        WorkflowStartResult? started = null;
        await DashboardControls.RunAsync(r, read.CommandId, async () =>
        {
            started = await r.Session.StartWorkflowAsync(r.Caller, new WorkflowStartRequest(read.CommandId, b.Name ?? "", b.Input, b.Version, b.BusinessId, b.Attributes), r.Ct);
            return (true, null, null);
        }, "/workflows", new WorkflowsPage(), "/workflows", () => ReadableAsync(r, started?.RunId));
    }

    /// <summary><c>POST /workflows:bulk</c>: pause, resume, cancel or retry of an explicit list, each item with its command ID and revision.</summary>
    public static async Task BulkAsync(DashboardRequest r)
    {
        if (await DashboardControls.ReadAsync<BulkBody>(r, commandId: false, strict: true) is not { } read)
        {
            return;
        }

        var items = read.Body.Items ?? [];
        if (items.Count is 0 or > ManagementSession.MaxBulkItems || items.Any(i => i.CommandId == Guid.Empty))
        {
            await DashboardMount.WriteErrorAsync(r.Http, 400, "invalid_request", "A bulk request carries 1-100 items, each with a command ID.");
            return;
        }

        var results = await r.Session.BulkWorkflowsAsync(r.Caller, items, read.Body.Reason, r.Ct);
        // A status other than applied or accepted always carries a code, so the client's per-item summary never misses a refusal.
        r.Outcome = new WorkflowOutcomes(results.Select(x => new WorkflowOutcomeRow(x.RunId, x.Status, x.Code ?? (x.Status is "applied" or "accepted" ? null : x.Status))));
        await DashboardControls.RenderAtAsync(r, new WorkflowsPage(), "/workflows");
    }

    /// <summary>The page of a run the caller can read, else null: a link to a new run is shown only when it can be opened.</summary>
    internal static async Task<string?> ReadableAsync(DashboardRequest r, Guid? runId)
    {
        if (runId is not { } id)
        {
            return null;
        }

        try
        {
            await r.Session.GetWorkflowAsync(r.Caller, id, r.Ct);
            return "/workflows/" + id.ToString("D");
        }
        catch (RunwickException ex) when (ex is ManagementDeniedException or ManagementNotFoundException)
        {
            return null;
        }
    }

    internal sealed class FilterBody
    {
        public Dictionary<string, string>? Attributes { get; set; }

        public string? Cursor { get; set; }

        public DateTimeOffset? CursorFrom { get; set; }

        public int? Limit { get; set; }
    }

    internal sealed class AttributesBody
    {
        public Dictionary<string, string>? Attributes { get; set; }
    }

    internal sealed class LookupBody
    {
        public string? Name { get; set; }

        public string? BusinessId { get; set; }

        public Dictionary<string, string>? Attributes { get; set; }

        public int? Limit { get; set; }
    }

    internal sealed class PreviewBody
    {
        public string? Action { get; set; }

        public Guid? RunId { get; set; }

        public string? StepId { get; set; }

        public List<string>? Steps { get; set; }

        public List<WorkflowBulkTarget>? Items { get; set; }
    }

    internal sealed class StartBody
    {
        public string? Name { get; set; }

        public int? Version { get; set; }

        public JsonNode? Input { get; set; }

        public string? BusinessId { get; set; }

        public Dictionary<string, string>? Attributes { get; set; }
    }

    internal sealed class BulkBody
    {
        public List<WorkflowBulkTarget>? Items { get; set; }

        public string? Reason { get; set; }
    }
}

/// <summary>
/// Definitions (24 §18.3): <c>/workflows/definitions</c>. Per name and version: live, paused, waiting, attention and cleanup counts with the
/// oldest age, and the live workers that can run it. A pinned version no live worker can run is a warning. Never any code editing.
/// </summary>
internal sealed class WorkflowDefinitionsPage : DashboardPage
{
    public static readonly WorkflowDefinitionsPage Instance = new();

    public override string Component => "WorkflowDefinitions";

    public override string Permission => P.WorkflowsRead;

    public override IReadOnlyDictionary<string, string> Props { get; } =
        Pages.Props.Of(("types", P.WorkflowsRead), ("stats", P.WorkflowsRead), ("workers", P.WorkflowsRead), ("pattern", P.WorkflowsRead));

    protected override async Task<object?> LoadAsync(DashboardRequest r, string prop) => prop switch
    {
        "types" => await r.Session.ListWorkflowTypesAsync(r.Caller, r.Ct),
        // Recheck the selected pattern under the caller's current queue grants on polls.
        "pattern" => r.Q("name") is { } name && r.QInt("version") is { } version
            ? await r.Http.RequestServices.GetRequiredKeyedService<WorkflowPatterns>(r.Mount.MountId).ReadAsync(r, name, version) : null,
        "stats" => await WorkflowsPage.Stats(r, filtered: false),
        // Which live workers can run which version needs Capacity.Read; without it the page says so instead of guessing.
        _ => r.Has(P.CapacityRead) ? (await QueuePage.Live(r)).Select(w => new WorkerCapabilities(w.InstanceId, w.HostName, w.Status, w.Detail?["workflows"])).ToList() : null,
    };
}

/// <summary>Compare (24 §18.4): <c>/workflows/compare?name&amp;aVersion&amp;aFrom&amp;aTo&amp;bVersion&amp;bFrom&amp;bTo&amp;queue&amp;state</c>. Two sides, side by side.</summary>
internal sealed class WorkflowComparePage : DashboardPage
{
    public static readonly WorkflowComparePage Instance = new();

    public override string Component => "WorkflowCompare";

    public override string Permission => P.WorkflowsRead;

    public override IReadOnlyDictionary<string, string> Props { get; } =
        Pages.Props.Of(("comparison", P.WorkflowsRead), ("types", P.WorkflowsRead), ("query", P.WorkflowsRead));

    protected override async Task<object?> LoadAsync(DashboardRequest r, string prop) => prop switch
    {
        "comparison" => r.Q("name") is not { } name ? null : await r.StatsAsync<WorkflowComparison?>(() => Compare(r, name), () => null),
        "types" => await r.Session.ListWorkflowTypesAsync(r.Caller, r.Ct),
        _ => new ComparisonQuery(r.Q("name"), r.Q("queue"), r.Q("state"), r.Q("aVersion"), r.Q("aFrom"), r.Q("aTo"), r.Q("bVersion"), r.Q("bFrom"), r.Q("bTo")),
    };

    static async Task<WorkflowComparison?> Compare(DashboardRequest r, string name, IReadOnlyDictionary<string, string>? attributes = null) =>
        await r.Session.CompareWorkflowsAsync(r.Caller, new WorkflowCompareQuery(name,
            new WorkflowCompareSide(r.QInt("aVersion"), r.QTime("aFrom"), r.QTime("aTo")),
            new WorkflowCompareSide(r.QInt("bVersion"), r.QTime("bFrom"), r.QTime("bTo")), r.Q("queue"), r.Q("state"), attributes), r.Ct);

    /// <summary>
    /// <c>POST /workflows:compare</c>: the comparison the page's query names, narrowed by an attribute filter in the body (one or two
    /// pairs), so no attribute value reaches a URL (24 §18.4). Plain JSON, no prop.
    /// </summary>
    public static async Task CompareAsync(DashboardRequest r)
    {
        if (await DashboardControls.ReadAsync<WorkflowsPage.AttributesBody>(r, commandId: false) is not { } read)
        {
            return;
        }

        var comparison = await Compare(r, r.Q("name") ?? "", read.Body.Attributes);
        r.Http.Response.StatusCode = StatusCodes.Status200OK;
        await r.Http.Response.WriteAsJsonAsync(comparison, DashboardJson.Default.Object, cancellationToken: r.Ct);
    }
}

/// <summary>
/// Run (24 §18.5): <c>/workflows/{id}</c>. Identity, state, waits, lineage and the actions the caller may try (<c>run</c>), the steps
/// (<c>steps</c>, a merge prop: "Load more" appends the next page), where the time went (<c>analysis</c>), the operator history
/// (<c>history</c>) and the audit rows, each loaded only when asked. A run whose detail expired still opens, without them.
/// </summary>
internal sealed class WorkflowRunPage(Guid runId, bool append = false, string? stepId = null) : DashboardPage
{
    const int FirstSteps = 100;

    public override string Component => "WorkflowRun";

    public override string Permission => P.WorkflowsRead;

    public override IReadOnlyDictionary<string, string> Props { get; } =
        Pages.Props.Of(("run", P.WorkflowsRead), ("runClock", P.WorkflowsRead), ("step", P.WorkflowsRead), ("steps", P.WorkflowsRead), ("pattern", P.WorkflowsRead), ("analysis", P.WorkflowsRead), ("history", P.WorkflowsRead), ("audit", P.AuditRead));

    public override IReadOnlySet<string> Optional { get; } = new HashSet<string>(StringComparer.Ordinal) { "analysis", "history", "audit" };

    protected override InertiaProp Wrap(string prop, Func<CancellationToken, Task<JsonElement>> load) => prop switch
    {
        "pattern" => Inertia.Net.Inertia.Defer(load, "pattern").Rescue().SkipUnchanged(),
        // Merge only the cursor response. A first-page poll replaces the list and can
        // omit it entirely when the browser holds the same steps and next cursor.
        "steps" when append => Inertia.Net.Inertia.Merge(load).Append("items", "stepId"),
        "steps" or "step" => Inertia.Net.Inertia.Prop(load).SkipUnchanged(),
        _ => base.Wrap(prop, load),
    };

    // One page instance per request. Keep the advancing clock out of the run fingerprint
    // while taking both props from exactly the same authorized store snapshot.
    Task<WorkflowDetail>? snapshot;
    Task<WorkflowDetail> SnapshotAsync(DashboardRequest r) => snapshot ??= r.Session.GetWorkflowAsync(r.Caller, runId, r.Ct);

    protected override async Task<JsonElement> CanAsync(DashboardRequest r)
    {
        // A grant can disappear for just this run's queue. Invalidate the held
        // action and reveal hints on that change while keeping navigation global.
        var queue = (await SnapshotAsync(r)).Run.Queue;
        return AbilityMap(permission => permission != P.WorkflowsRead && P.Workflows.Contains(permission)
            ? r.Caller.Grants.Any(g => g.Permission == permission && (g.Queues is null || g.Queues.Contains(queue, StringComparer.Ordinal)))
            : r.Has(permission));
    }

    // History and analysis can link to runs on other queues. Analysis may also
    // name child jobs when Jobs.Read covers every queue. A poll must invalidate
    // these views even if the run revision and the action buttons didn't change.
    static string ReadScope(ManagementCaller caller)
    {
        var jobs = caller.Grants.Any(g => g.Permission == P.JobsRead && g.Queues is null);
        var scope = WorkflowPatterns.QueueScope(caller);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{jobs}:{scope}")));
    }

    static WorkflowHead Head(WorkflowDetail d, ManagementCaller caller) => new(
        ReadScope(caller),
        d.Run, d.BusinessId, d.DeadlineAt, d.DetailExpiredAt, d.ActiveMs, d.Steps, d.FailedSteps, d.FirstFailedStep, d.OpenWaits,
        d.Attributes, d.Lineage, d.HasResult, d.HasError, d.AllowedActions, d.WaitHistory, d.RunningSteps, d.StopBefore, d.StopTargetStarted, d.StopTargetAtClose);

    static WorkflowClock Clock(WorkflowDetail d) => new(d.ObservedAt, d.ElapsedMs);

    protected override async Task<object?> LoadAsync(DashboardRequest r, string prop)
    {
        try
        {
            return prop switch
            {
                "run" => Head(await SnapshotAsync(r), r.Caller),
                "runClock" => Clock(await SnapshotAsync(r)),
                "step" => stepId is null ? null : await PanelAsync(r, stepId),
                "steps" => await StepsAsync(r),
                "pattern" => await PatternAsync(r),
                "analysis" => await r.Session.AnalyzeWorkflowAsync(r.Caller, runId, baseline: true, r.Ct),
                "history" => await r.Session.ListWorkflowHistoryAsync(r.Caller, runId, 100, null, r.Ct),
                _ => AuditPage.WithoutWorkflowReasons(await r.Session.ListAuditAsync(r.Caller, new AuditQuery("workflow", runId.ToString("D")), r.Ct)),
            };
        }
        catch (ManagementNotFoundException ex) when (prop == "step" && ex.Code == "workflow_step_not_found"
            && r.Partial(Component)?.Contains("run") == true)
        {
            // Another operator can retry a step while the panel is open. Clear
            // the selection on refresh. A direct visit to a missing step is still a 404.
            return null;
        }
        catch (ManagementDetailExpiredException) when (prop != "run")
        {
            return new ExpiredQuery(true);
        }
    }

    // A deep link and a selection on the map share this page. The panel loads
    // independently of the step cursor and the run clock continues to advance.
    async Task<object> PanelAsync(DashboardRequest r, string id)
    {
        var detail = await r.Session.GetWorkflowStepAsync(r.Caller, runId, id, r.Ct);
        return new WorkflowPanel(detail.Step, detail.Attempts, detail.Superseded);
    }

    async Task<object?> PatternAsync(DashboardRequest r)
    {
        var detail = await SnapshotAsync(r);
        var run = detail.Run;
        return run.CompletedAt is not null || run.DetailExpired ? null :
            await r.Http.RequestServices.GetRequiredKeyedService<WorkflowPatterns>(r.Mount.MountId).ReadAsync(r, run.Name, run.Version);
    }

    /// <summary>
    /// Full visits can fall back to page one. Partial reloads append, so a
    /// refused cursor must return no rows until the client resets the list.
    /// </summary>
    async Task<object> StepsAsync(DashboardRequest r)
    {
        var page = await r.ListAsync(cursor => r.Session.ListWorkflowStepsAsync(r.Caller, runId, r.QInt("limit") ?? FirstSteps, cursor, r.Ct),
            append: r.Partial(Component) is not null);
        return new WorkflowStepsPage(page.Items, page.Next);
    }

    /// <summary><c>POST /workflows/{id}/wake|pause|resume|cancel|edit-and-rerun|compensate</c>.</summary>
    public static Task ControlAsync(DashboardRequest r, Guid runId, string action) => WorkflowControls.RunAsync(r, runId, action, null);

    /// <summary><c>POST /workflows/{id}/signal</c>: an operator signal to an open member, bound to the displayed wait and revision.</summary>
    public static async Task SignalAsync(DashboardRequest r, Guid runId)
    {
        if (await DashboardControls.ReadAsync<SignalBody>(r) is not { } read)
        {
            return;
        }

        var b = read.Body;
        var path = "/workflows/" + runId.ToString("D");
        await DashboardControls.RunAsync(r, read.CommandId, async () =>
        {
            if (b.WaitId is null)
            {
                return (false, "stale_wait", null);
            }

            // The command ID is the message ID. The store answers a resend of a stored message as a duplicate before anything else (a
            // lost response is still applied, even after the run moved on or closed); a new message is bound to the wait and revision the
            // reader saw in the store's signal transaction (409 stale_wait). A closed run or a retired address stored nothing: not applied.
            var sent = await r.Session.SignalWorkflowAsync(r.Caller, runId,
                new WorkflowSignalRequest(b.EventName ?? "", read.CommandId.ToString("D"), b.Payload, b.CorrelationId, WaitId: b.WaitId,
                    ExpectedRevision: b.ExpectedRevision), r.Ct);
            return sent.Disposition is "accepted" or "duplicate" ? (true, null, null) : (false, sent.Disposition, null);
        }, path, new WorkflowRunPage(runId), path);
    }

    /// <summary><c>POST /workflows/{id}/payload:reveal</c> and <c>error:reveal</c>: plain JSON, never a prop; the audit row commits first.</summary>
    public static async Task RevealAsync(DashboardRequest r, Guid runId, bool error)
    {
        if (await DashboardControls.ReadAsync<RevealBody>(r, commandId: false) is not { } read)
        {
            return;
        }

        var b = read.Body;
        var value = await r.Session.RevealWorkflowAsync(r.Caller, runId, error, new WorkflowRevealRequest(b.Target ?? "", b.StepId, b.WaitId, b.Seq, b.Reason), r.Ct);
        r.Http.Response.StatusCode = StatusCodes.Status200OK;
        await r.Http.Response.WriteAsJsonAsync(value, DashboardJson.Default.Object, cancellationToken: r.Ct);
    }

    internal sealed class SignalBody
    {
        public string? EventName { get; set; }

        public string? WaitId { get; set; }

        public long ExpectedRevision { get; set; }

        public JsonNode? Payload { get; set; }

        public string? CorrelationId { get; set; }
    }

    internal sealed class RevealBody
    {
        public string? Target { get; set; }

        public string? StepId { get; set; }

        public string? WaitId { get; set; }

        public long? Seq { get; set; }

        public string? Reason { get; set; }
    }
}

/// <summary>One workflow command (24 §17.3) through the dashboard's POST pipeline: a 303 to the run, its step or the run it created.</summary>
internal static class WorkflowControls
{
    public static async Task RunAsync(DashboardRequest r, Guid runId, string action, string? stepId)
    {
        if (await DashboardControls.ReadAsync<ControlBody>(r, strict: action == "pause") is not { } read)
        {
            return;
        }

        var b = read.Body;
        var run = "/workflows/" + runId.ToString("D");
        var path = stepId is null || action == "fork" ? run : run + "/steps/" + DashboardControls.Escape(stepId);
        var selected = action == "fork" ? null : stepId;
        var page = new WorkflowRunPage(runId, stepId: selected);
        // A retry or rerun removes the selected step until the worker reaches it
        // again (24 §13). Redirect to the run even if a fast worker already
        // recreated the step. A refusal keeps the panel open.
        var done = action is "retry" or "rerun" ? run : path;
        Guid? created = null;
        await DashboardControls.RunAsync(r, read.CommandId, async () =>
        {
            var result = await r.Session.ControlWorkflowAsync(r.Caller, runId, action, new WorkflowControlRequest(read.CommandId, b.ExpectedRevision, b.ExpectedGeneration, b.Reason)
            {
                StepId = stepId, StopBefore = b.StopBefore, WaitId = b.WaitId, Value = b.Value, Input = b.Input, BusinessId = b.BusinessId, Steps = b.Steps, Acknowledge = b.Acknowledge,
            }, r.Ct);
            created = result.NewRunId;
            return (result.Succeeded, result.Code, result.Revision);
        }, done, page, path, () => WorkflowsPage.ReadableAsync(r, created), async () =>
        {
            // A stale tab's step can be gone (another operator's retry moved it to the replaced records): its refusal shows on the run.
            if (selected is null)
            {
                return null;
            }

            try
            {
                await r.Session.GetWorkflowStepAsync(r.Caller, runId, selected, r.Ct);
                return null;
            }
            catch (ManagementNotFoundException ex) when (ex.Code == "workflow_step_not_found")
            {
                return (new WorkflowRunPage(runId), run);
            }
        });
    }

    internal sealed class ControlBody
    {
        public long ExpectedRevision { get; set; }

        public int? ExpectedGeneration { get; set; }

        public string? Reason { get; set; }

        public string? StopBefore { get; set; }

        public string? WaitId { get; set; }

        public JsonNode? Value { get; set; }

        public JsonNode? Input { get; set; }

        public string? BusinessId { get; set; }

        public List<string>? Steps { get; set; }

        public bool Acknowledge { get; set; }
    }
}
