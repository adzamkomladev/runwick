using System.Text.Json;
using Inertia.Net;
using Microsoft.AspNetCore.Http;
using Runwick.Management;
using P = Runwick.Management.ManagementPermissions;

namespace Runwick.Dashboard.Pages;

/// <summary>
/// One page (21 §4): its component, the permission to read it, and its props with the permission each needs. A partial reload
/// naming a prop the page does not have, or one the caller may not read, is 403 before anything is read (sp-023 gap 5).
/// </summary>
internal abstract class DashboardPage
{
    static readonly HashSet<string> Shared = new(StringComparer.Ordinal) { "base", "title", "user", "userDetail", "can", "signOut", "notifications", "notice", "outcome", "errors" };

    /// <summary>Page and action names to the permission each needs: the <c>can</c> map and the navigation (a display hint only).</summary>
    public static readonly IReadOnlyDictionary<string, string> Abilities = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["overview"] = P.JobsRead, ["runs"] = P.JobsRead, ["jobs"] = P.JobsRead, ["queues"] = P.QueuesRead, ["workers"] = P.CapacityRead, ["schedules"] = P.SchedulesRead,
        ["scaling"] = P.CapacityRead, ["pools"] = P.CapacityRead, ["settings"] = P.SettingsRead, ["store"] = P.SettingsRead, ["retention"] = P.SettingsRead, ["audit"] = P.AuditRead,
        ["cancel"] = P.JobsCancel, ["retry"] = P.JobsRetry, ["rerun"] = P.JobsRerun, ["revealPayload"] = P.JobsReadPayload,
        ["revealError"] = P.JobsReadError, ["queueControl"] = P.QueuesControl, ["capacityEdit"] = P.CapacityEdit,
        ["scheduleControl"] = P.SchedulesControl, ["scheduleTrigger"] = P.SchedulesTrigger, ["scheduleEdit"] = P.SchedulesEdit,
        ["retentionManage"] = P.RetentionManage, ["dispatch"] = P.JobsDispatch,
        // Workflows (24 §18): the pages need Read; each control its own grant. A display hint; the session decides.
        ["workflows"] = P.WorkflowsRead, ["workflowDefinitions"] = P.WorkflowsRead, ["workflowCompare"] = P.WorkflowsRead,
        ["wfStart"] = P.WorkflowsStart, ["wfSignal"] = P.WorkflowsSignal, ["wfWake"] = P.WorkflowsWake, ["wfPause"] = P.WorkflowsPause,
        ["wfResume"] = P.WorkflowsResume, ["wfCancel"] = P.WorkflowsCancel, ["wfRetry"] = P.WorkflowsRetry, ["wfSupplyResult"] = P.WorkflowsSupplyResult,
        ["wfRerun"] = P.WorkflowsRerun, ["wfFork"] = P.WorkflowsFork, ["wfEditAndRerun"] = P.WorkflowsEditAndRerun, ["wfCompensate"] = P.WorkflowsCompensate,
        ["wfBulk"] = P.WorkflowsBulk, ["wfRevealPayload"] = P.WorkflowsReadPayload, ["wfRevealError"] = P.WorkflowsReadError,
    };

    protected virtual bool SupportsNotifications => true;

    public abstract string Component { get; }

    /// <summary>The permission to read the page at all.</summary>
    public abstract string Permission { get; }

    /// <summary>Data props and the permission each needs.</summary>
    public abstract IReadOnlyDictionary<string, string> Props { get; }

    /// <summary>Props sent only when a partial reload asks for them.</summary>
    public virtual IReadOnlySet<string> Optional { get; } = new HashSet<string>();

    protected abstract Task<object?> LoadAsync(DashboardRequest r, string prop);

    protected static JsonElement AbilityMap(Func<string, bool> has) =>
        DashboardRequest.Element(Abilities.ToDictionary(a => a.Key, a => has(a.Value)));

    protected virtual Task<JsonElement> CanAsync(DashboardRequest r) => Task.FromResult(AbilityMap(r.Has));

    /// <summary>
    /// How a prop travels (Inertia.Net factories; 21 §4.3): by default with the page, or only on a partial reload when it is in
    /// <see cref="Optional"/>. Pages override this for deferred, once and merge props.
    /// </summary>
    protected virtual InertiaProp Wrap(string prop, Func<CancellationToken, Task<JsonElement>> load) =>
        Optional.Contains(prop) ? Inertia.Net.Inertia.Optional(load) : Pollable(prop, Inertia.Net.Inertia.Prop(load));

    // Only plain top-level lists can use row deltas. Workers itself returns a paginated object.
    // Merge, once and optional props keep their own delivery rules.
    protected InertiaProp Pollable(string prop, InertiaProp value) =>
        prop switch
        {
            "workers" when Component != "Workers" => value.SendChangedRows(),
            "workflowGaps" or "types" => value.SendChangedRows(),
            "pattern" when Component == "WorkflowDefinitions" => value.SkipUnchanged(),
            "run" when Component == "WorkflowRun" => value.SkipUnchanged(),
            "job" or "queue" or "counts" or "fleet" or "worker" or "schedule" => value.SkipUnchanged(),
            // Paged reads and time-window stats include a fresh observation time on each poll.
            _ => value,
        };

    public async Task RenderAsync(DashboardRequest r)
    {
        var partial = r.Partial(Component);
        if (partial is not null && partial.Any(name => !Shared.Contains(name) && (!Props.TryGetValue(name, out var permission) || !r.Has(permission))))
        {
            await DashboardMount.WriteErrorAsync(r.Http, 403, "forbidden", "The caller may not read this prop.");
            return;
        }

        if (Permission.Length > 0 && !r.Has(Permission))
        {
            throw new ManagementDeniedException(Permission);
        }

        var props = new InertiaProps
        {
            ["base"] = r.Base,
            ["title"] = r.Mount.Title,
            ["user"] = r.Caller.Actor.Display ?? r.Caller.Actor.Subject,
            // The account menu's second line: the subject under a display name, else how the caller signed in.
            ["userDetail"] = r.Caller.Actor.Display is { } shown && shown != r.Caller.Actor.Subject ? r.Caller.Actor.Subject : r.Caller.Actor.Scheme,
            // Recompute grants for each requested poll. The client can hold the
            // display map, but the server still authorizes each prop and command.
            ["can"] = Inertia.Net.Inertia.Prop(_ => CanAsync(r)).SkipUnchanged(),
            ["signOut"] = r.Mount.SignOutPath,
            // The sidebar's notifications: loaded after the page, then kept by the client for a minute (21 §4.4).
            ["notifications"] = !SupportsNotifications ? null : Inertia.Net.Inertia.Defer(async _ => DashboardRequest.Element(await Notifications.LoadAsync(r)), "notifications")
                .Once("runwick-notifications", TimeSpan.FromMinutes(1))
                // A bell that cannot load must not hold or fail the page: after 10 s it is left out and named in rescuedProps (Inertia.Net 1.9.11+).
                .Timeout(TimeSpan.FromSeconds(10)).Rescue(),
        };
        foreach (var prop in Props.Keys)
        {
            props[prop] = Wrap(prop, async _ => DashboardRequest.Element(await LoadAsync(r, prop)));
        }

        // Lazy and after the page props: Inertia.Net resolves props in order, and a list load sets the notice (a rejected cursor).
        props["notice"] = Inertia.Net.Inertia.Prop(_ => Task.FromResult(DashboardRequest.Element(r.Notice)));
        props["outcome"] = r.Outcome is null ? null : DashboardRequest.Element(r.Outcome);
        await Inertia.Net.Inertia.Render(Component, props).ExecuteAsync(r.Http);
    }
}

/// <summary>
/// What the sidebar bell shows (21 §4.4): failed jobs and scaling changes of the last 24 hours (the newest 20 of each) and the
/// queues paused now. A part the caller may not read is null. The unread count is the client's (localStorage).
/// </summary>
internal static class Notifications
{
    const int Newest = 20;

    public static async Task<object> LoadAsync(DashboardRequest r)
    {
        var since = DateTimeOffset.UtcNow.AddHours(-24);
        IEnumerable<FailedJobNotice>? failed = null;
        IEnumerable<ScalingNotice>? scaling = null;
        IEnumerable<PausedQueueNotice>? paused = null;
        IEnumerable<WorkflowNotice>? attention = null;
        if (r.Has(P.JobsRead))
        {
            var page = await r.Session.ListJobsAsync(r.Caller, new JobListQuery(State: "failed", From: since, Limit: Newest), r.Ct);
            failed = page.Items.Select(j => new FailedJobNotice(j.JobId, j.JobName, j.Queue, j.TerminalAt ?? j.UpdatedAt));
        }

        if (r.Has(P.CapacityRead))
        {
            var page = await r.Session.ListScalingEventsAsync(r.Caller, new ScalingEventQuery(From: since, Limit: Newest), r.Ct);
            scaling = page.Items.Select(e => new ScalingNotice(e.EventId, e.Pool, e.OldTarget, e.NewTarget, e.Reason, e.CreatedAt));
        }

        if (r.Has(P.QueuesRead))
        {
            var page = await r.Session.ListQueuesAsync(r.Caller, ManagementSession.MaxPageSize, null, r.Ct);
            paused = page.Items.Where(q => q.Paused).Select(q => new PausedQueueNotice(q.Name, q.Revision));
        }

        if (r.Has(P.WorkflowsRead))
        {
            // Runs that need an operator (a failed step, an abandoned cleanup), newest first.
            var page = await r.Session.ListWorkflowsAsync(r.Caller, new WorkflowListQuery(State: "needs_attention", From: since, Limit: Newest), r.Ct);
            attention = page.Items.Select(w => new WorkflowNotice(w.RunId, w.Name, w.Queue, w.AttentionCode, w.CleanupState, w.CompletedAt ?? w.UpdatedAt));
        }

        return new DashboardNotifications(failed, scaling, paused, attention);
    }
}

/// <summary>
/// A status page (21 §3.7): a page visit the dashboard cannot serve (403, 404, 503) is drawn in the shell with what happened and
/// where to go, keeping its status code. Polls, partial reloads, controls and API-like requests keep the JSON error body.
/// </summary>
internal sealed class StatusPage(int status, string code, string message, string? permission) : DashboardPage
{
    public override string Component => "Status";

    public override string Permission => "";

    public override IReadOnlyDictionary<string, string> Props { get; } = Pages.Props.Of(("status", ""));

    protected override Task<object?> LoadAsync(DashboardRequest r, string prop) =>
        Task.FromResult<object?>(new DashboardProblem(status, code, message, permission, r.Http.Request.Path.Value));

    /// <summary>Whether this request is a page visit (a full load or an Inertia visit, not a poll or partial reload).</summary>
    public static bool Fits(DashboardRequest r)
    {
        var request = r.Http.Request;
        return (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            // A partial reload is answered as before, except one the Status page itself sends (its shell's notifications poll).
            && (!request.Headers.ContainsKey("X-Inertia-Partial-Data") || request.Headers["X-Inertia-Partial-Component"] == "Status")
            && (request.Headers.ContainsKey("X-Inertia") || request.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal));
    }

    public async Task RenderStatusAsync(DashboardRequest r)
    {
        r.Http.Response.OnStarting(() => { r.Http.Response.StatusCode = status; return Task.CompletedTask; });
        await RenderAsync(r);
    }
}

internal static class Props
{
    public static Dictionary<string, string> Of(params (string Name, string Permission)[] props) =>
        props.ToDictionary(p => p.Name, p => p.Permission, StringComparer.Ordinal);
}
