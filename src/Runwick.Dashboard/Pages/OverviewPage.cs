using System.Text.Json;
using Inertia.Net;
using Runwick.Management;
using P = Runwick.Management.ManagementPermissions;

namespace Runwick.Dashboard.Pages;

/// <summary>
/// Overview (21 §4): <c>/overview?range|from&amp;to</c>. Exact figures over the range (default the last 24 hours; 16 GetJobStats by
/// queue and job name), the six newest failures, queues, every live worker and the scaling events. A prop the caller may not read is null.
/// </summary>
internal sealed class OverviewPage(DashboardRequest request) : DashboardPage
{
    public override string Component => "Overview";

    public override string Permission => P.JobsRead;

    public override IReadOnlyDictionary<string, string> Props { get; } = Pages.Props.Of(("stats", P.JobsRead), ("failed", P.JobsRead),
        ("queues", P.QueuesRead), ("workers", P.CapacityRead), ("events", P.CapacityRead), ("workflows", P.WorkflowsRead), ("workflowOutcomes", P.WorkflowsRead));

    public override IReadOnlySet<string> Optional { get; } = new HashSet<string>(StringComparer.Ordinal) { "workflowOutcomes" };

    // Inertia reloads a deferred group as one partial request. Leave unreadable
    // fields null up front so they never cause a 403 for the whole group.
    protected override InertiaProp Wrap(string prop, Func<CancellationToken, Task<JsonElement>> load) =>
        Optional.Contains(prop) || !request.Has(Props[prop]) ? base.Wrap(prop, load)
            : Pollable(prop, Inertia.Net.Inertia.Defer(load, prop is "stats" or "failed" or "workflows" ? "charts" : "side"));

    protected override async Task<object?> LoadAsync(DashboardRequest r, string prop)
    {
        if (!r.Has(Props[prop]))
        {
            return null;
        }

        var (from, to) = r.Range(TimeSpan.FromDays(1));
        const int Max = ManagementSession.MaxPageSize;
        return prop switch
        {
            "stats" => await JobTypesPage.Stats(r, null, byJobName: true, byQueue: true),
            "failed" => await r.Session.ListJobsAsync(r.Caller, new JobListQuery(State: "failed", From: from, To: to, Limit: 6), r.Ct),
            "queues" => await r.Session.ListQueuesAsync(r.Caller, Max, null, r.Ct),
            "workers" => await QueuePage.Live(r),
            // Counts now, whatever the range: runs in progress, waiting and needing attention (24 §18.7).
            "workflows" => await r.Session.GetWorkflowStatsAsync(r.Caller, new WorkflowStatsQuery(), r.Ct),
            "workflowOutcomes" => await Outcomes(r, from ?? (to ?? DateTimeOffset.UtcNow).AddDays(-1), to ?? DateTimeOffset.UtcNow),
            _ => await r.Session.ListScalingEventsAsync(r.Caller, new ScalingEventQuery(From: from, To: to, Limit: Max), r.Ct),
        };
    }

    /// <summary>Runs created in the range by their state now, in 24 buckets (an exact count from the created-order index, 24 §18.7).</summary>
    static async Task<object> Outcomes(DashboardRequest r, DateTimeOffset from, DateTimeOffset to)
    {
        var bucket = TimeSpan.FromSeconds(Math.Max(1, Math.Ceiling((to - from).TotalSeconds / 24)));
        var stats = await r.Session.GetWorkflowStatsAsync(r.Caller, new WorkflowStatsQuery(From: from, To: to, Bucket: bucket), r.Ct);
        return new { from, to, bucketMs = (long)bucket.TotalMilliseconds, series = stats.Series, total = stats.Total };
    }
}
