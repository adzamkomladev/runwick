using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Workflows;
using static Runwick.Dashboard.Tests.Support;

namespace Runwick.Dashboard.Tests;

/// <summary>The Workflows pages (24 §18): server props, permissions, the POST pipeline and what never reaches a prop.</summary>
[Trait("Item", "WF-B6")]
public sealed class WorkflowPageTests
{
    const string Secret = "secret-input-note-7c1f";
    const string ChargeId = "ch-secret-4d9e";

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"), Users.All);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static IManagementSession Session(DashHost h) => h.App.Services.GetRequiredService<IManagementSession>();

    /// <summary>A POST that answers plain JSON (reveal, lookup, preview): no Inertia header, the token in the header.</summary>
    static Task<HttpResponseMessage> PlainAsync(Browser b, string url, object body) =>
        b.SendAsync(HttpMethod.Post, url, inertia: false, body: JsonSerializer.Serialize(body, Browser.RequestJson), configure: r => r.Headers.Add("X-Runwick-Csrf", b.Csrf!));

    static async Task Seed(DriverFixture f, DashHost h, SuiteScripts scripts, params string[] states)
    {
        scripts.Scripts["order"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => Task.FromResult(ChargeId));
            var approval = await wf.WaitForEventAsync<string>("approval");
            return await wf.StepAsync("ship", () => Task.FromResult(charge + ":" + approval.Value));
        };
        scripts.Scripts["fail"] = async (_, wf, _) => "x" + await wf.StepAsync<int>("quote", () => throw new InvalidOperationException("pricing down"));
        await Task.CompletedTask;
    }

    static async Task<(WorkerHost Worker, Guid Order, Guid Failed)> RunAsync(DriverFixture f, DashHost h)
    {
        Seed(f, h, h.Scripts).GetAwaiter().GetResult();
        var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var client = WorkflowSuite.Client(w);
        var order = (await client.StartAsync(new SuiteWorkflow("order", 7, Secret), new WorkflowStartOptions { BusinessId = "order-7" }, Ct)).RunId.Value;
        var failed = (await client.StartAsync(new SuiteWorkflow("fail", 8), new WorkflowStartOptions { BusinessId = "order-8" }, Ct)).RunId.Value;
        await WorkerHost.WaitUntil(() => Session(h).GetWorkflowAsync(Admin, order, Ct).GetAwaiter().GetResult().Run.State == "waiting"
            && Session(h).GetWorkflowAsync(Admin, failed, Ct).GetAwaiter().GetResult().Run.State == "needs_attention", WorkflowSuite.Long, "runs parked");
        return (w, order, failed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("&range=15m")]
    [Trait("Case", "DASH-WF-01")]
    public async Task Workflow_list_polls_keep_the_cursor_and_clock_when_the_browser_holds_the_rows(string range)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwfpoll"), StoreKind.Sqlite);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        var (worker, _, _) = await RunAsync(f, h);
        await using var dispose = worker;
        var admin = h.Browser(Users.Admin);
        var url = "/runwick/workflows?limit=1" + range;
        static Action<HttpRequestMessage> Poll(string held) => request =>
        {
            Partial("Workflows", "workflows,workflowRows,stats")(request);
            request.Headers.Add("X-Inertia-Held-Props", held);
        };

        var (_, _, page) = await admin.LoadAsync(url);
        Assert.False(page.Props().TryGetProperty("workflowRows", out _));
        var items = page.Props().GetProperty("workflows").GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        var first = await admin.VisitAsync(url, Poll("none"));
        var tag = first.Header("X-Inertia-Prop-Tags");
        Assert.NotNull(tag);
        Assert.Contains("workflowRows=", tag, StringComparison.Ordinal);
        var firstProps = (await Browser.JsonAsync(first)).Props();
        Assert.True(JsonElement.DeepEquals(items, firstProps.GetProperty("workflowRows")));
        Assert.False(firstProps.GetProperty("workflows").TryGetProperty("items", out _));

        var next = (await admin.VisitJsonAsync(url, Poll(tag))).Props();
        Assert.False(next.TryGetProperty("workflowRows", out _));
        var paging = next.GetProperty("workflows");
        Assert.False(paging.TryGetProperty("items", out _));
        Assert.False(string.IsNullOrEmpty(paging.GetProperty("next").GetString()));
        Assert.True(paging.GetProperty("observedAt").GetDateTimeOffset() >= firstProps.GetProperty("workflows").GetProperty("observedAt").GetDateTimeOffset());

        var legacy = (await admin.VisitJsonAsync(url, Partial("Workflows", "workflows"))).Props();
        Assert.True(JsonElement.DeepEquals(items, legacy.GetProperty("workflows").GetProperty("items")));
        foreach (var list in new[] { page.Props().GetProperty("workflows"), paging, legacy.GetProperty("workflows") })
        {
            var nextUrl = "/runwick/workflows?limit=1&cursor=" + Uri.EscapeDataString(list.GetProperty("next").GetString()!);
            if (range.Length > 0)
            {
                nextUrl += "&from=" + Uri.EscapeDataString(list.GetProperty("cursorFrom").GetString()!);
            }

            var following = (await admin.VisitJsonAsync(nextUrl)).Props();
            Assert.Equal(JsonValueKind.Null, following.GetProperty("notice").ValueKind);
            var row = Assert.Single(following.GetProperty("workflows").GetProperty("items").EnumerateArray());
            Assert.NotEqual(items[0].GetProperty("runId").GetGuid(), row.GetProperty("runId").GetGuid());
        }

        h.Grants[Users.Admin] = [new ManagementGrant(ManagementPermissions.JobsRead)];
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.VisitAsync(url, Poll(tag))).StatusCode);
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "DASH-WF-01")]
    [Trait("Case", "WF14")]
    public async Task Pages_carry_exact_props_and_no_business_value_reaches_html_or_props(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf01"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        var (w, order, failed) = await RunAsync(f, h);
        await using var _ = w;
        var admin = h.Browser(Users.Admin);

        var (response, html, page) = await admin.LoadAsync("/runwick/workflows");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(page.Props().GetProperty("can").GetProperty("workflows").GetBoolean());
        var props = (await admin.VisitJsonAsync("/runwick/workflows")).Props();
        Assert.Equal(2, props.GetProperty("workflows").GetProperty("items").GetArrayLength());
        Assert.Equal(2, props.GetProperty("stats").GetProperty("total").GetInt64());
        Assert.Contains(props.GetProperty("types").EnumerateArray(), t => t.GetProperty("name").GetString() == "test.suite" && t.GetProperty("registered").GetBoolean());
        var filtered = (await admin.VisitJsonAsync("/runwick/workflows?state=needs_attention")).Props().GetProperty("workflows").GetProperty("items");
        Assert.Equal(failed, filtered.EnumerateArray().Single().GetProperty("runId").GetGuid());

        var runUrl = $"/runwick/workflows/{order}";
        var (_, runHtml, runPage) = await admin.LoadAsync(runUrl);
        var run = runPage.Props().GetProperty("run");
        Assert.Equal("waiting", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("approval", run.GetProperty("openWaits")[0].GetProperty("eventName").GetString());
        Assert.Contains("pause", run.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()));
        static Action<HttpRequestMessage> Poll(string held) => request =>
        {
            Partial("WorkflowRun", "run,runClock,steps")(request);
            request.Headers.Add("X-Inertia-Held-Props", held);
        };
        var firstPoll = await admin.VisitAsync(runUrl, Poll("none"));
        var tag = firstPoll.Header("X-Inertia-Prop-Tags");
        Assert.NotNull(tag);
        Assert.Contains("run=", tag, StringComparison.Ordinal);
        Assert.Contains("steps=", tag, StringComparison.Ordinal);
        var nextPoll = await admin.VisitJsonAsync(runUrl, Poll(tag));
        Assert.False(nextPoll.Props().TryGetProperty("run", out var omitted));
        Assert.False(nextPoll.Props().TryGetProperty("steps", out omitted));
        Assert.True(nextPoll.Props().GetProperty("runClock").GetProperty("elapsedMs").GetDouble() >=
            runPage.Props().GetProperty("runClock").GetProperty("elapsedMs").GetDouble());

        var steps = runPage.Props().GetProperty("steps").GetProperty("items");
        Assert.Equal("charge", steps[0].GetProperty("name").GetString());
        Assert.Contains(run.GetProperty("openWaits")[0].GetProperty("dependsOn").EnumerateArray(),
            id => id.GetString() == steps[0].GetProperty("stepId").GetString());
        var stepUrl = $"{runUrl}/steps/{Uri.EscapeDataString(steps[0].GetProperty("stepId").GetString()!)}";
        var selected = await admin.VisitJsonAsync(stepUrl);
        Assert.Equal("WorkflowRun", selected.GetProperty("component").GetString());
        var step = selected.Props().GetProperty("step");
        Assert.Equal(1, step.GetProperty("attempts").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, runPage.Props().GetProperty("step").ValueKind);
        static Action<HttpRequestMessage> Panel(string held) => request =>
        {
            Partial("WorkflowRun", "step,run,runClock,can")(request);
            request.Headers.Add("X-Inertia-Held-Props", held);
        };

        var panel = await admin.VisitAsync(stepUrl, Panel("none"));
        var heldStep = panel.Header("X-Inertia-Prop-Tags");
        Assert.NotNull(heldStep);
        Assert.Contains("step=", heldStep, StringComparison.Ordinal);
        Assert.Contains("can=", heldStep, StringComparison.Ordinal);
        var panelPoll = (await admin.VisitJsonAsync(stepUrl, Panel(heldStep))).Props();
        Assert.False(panelPoll.TryGetProperty("step", out omitted));
        Assert.False(panelPoll.TryGetProperty("steps", out omitted));
        Assert.False(panelPoll.TryGetProperty("can", out omitted));
        Assert.True(panelPoll.TryGetProperty("runClock", out omitted));
        var grants = h.Grants[Users.Admin];
        var readScope = run.GetProperty("readScope").GetString();
        Assert.False(string.IsNullOrEmpty(readScope));
        // A fork can point to another queue. Reading only the current queue
        // must invalidate that link, even when every button stays available.
        var here = run.GetProperty("run").GetProperty("queue").GetString()!;
        h.Grants[Users.Admin] = [.. grants.Select(g => g.Permission == ManagementPermissions.WorkflowsRead
            ? new ManagementGrant(g.Permission, new HashSet<string>(StringComparer.Ordinal) { here }) : g)];
        var scoped = (await admin.VisitJsonAsync(stepUrl, Panel(heldStep))).Props();
        Assert.NotEqual(readScope, scoped.GetProperty("run").GetProperty("readScope").GetString());
        Assert.False(scoped.TryGetProperty("can", out omitted));
        Assert.False(scoped.TryGetProperty("step", out omitted));

        // The run stays readable. The user still has each grant, but these
        // actions and reveals now cover only a different queue.
        var elsewhere = new HashSet<string>(StringComparer.Ordinal) { "other" };
        h.Grants[Users.Admin] = [.. grants.Select(g => g.Permission is ManagementPermissions.WorkflowsReadPayload
            or ManagementPermissions.WorkflowsReadError or ManagementPermissions.WorkflowsSignal or ManagementPermissions.JobsRead
            ? new ManagementGrant(g.Permission, elsewhere) : g)];
        var narrowed = (await admin.VisitJsonAsync(stepUrl, Panel(heldStep))).Props();
        var can = narrowed.GetProperty("can");
        Assert.False(can.GetProperty("wfRevealPayload").GetBoolean());
        Assert.False(can.GetProperty("wfRevealError").GetBoolean());
        Assert.False(can.GetProperty("wfSignal").GetBoolean());
        Assert.True(can.GetProperty("wfPause").GetBoolean());
        Assert.True(can.GetProperty("runs").GetBoolean());
        // Analysis includes child job IDs only for an unrestricted Jobs.Read.
        Assert.NotEqual(readScope, narrowed.GetProperty("run").GetProperty("readScope").GetString());
        Assert.False(narrowed.TryGetProperty("step", out omitted));

        h.Grants[Users.Admin] = [new ManagementGrant(ManagementPermissions.WorkflowsRead)];
        var revoked = (await admin.VisitJsonAsync(stepUrl, Panel(heldStep))).Props();
        Assert.False(revoked.GetProperty("can").GetProperty("wfRevealPayload").GetBoolean());
        Assert.False(revoked.GetProperty("can").GetProperty("wfPause").GetBoolean());
        Assert.False(revoked.TryGetProperty("step", out omitted));
        h.Grants[Users.Admin] = grants;
        Assert.Equal(HttpStatusCode.NotFound, (await admin.VisitAsync(runUrl + "/steps/gone")).StatusCode);
        var gone = await admin.VisitJsonAsync(runUrl + "/steps/gone", Partial("WorkflowRun", "step,run"));
        Assert.Equal(JsonValueKind.Null, gone.Props().GetProperty("step").ValueKind);

        // No input, result or error text in any page: HTML, props or the partial reloads.
        foreach (var text in new[] { html, runHtml, runPage.GetRawText(), props.GetRawText(), step.GetRawText(),
            (await admin.VisitJsonAsync(runUrl, Partial("WorkflowRun", "analysis,history,audit"))).GetRawText(),
            (await admin.VisitJsonAsync($"/runwick/workflows/{failed}")).GetRawText() })
        {
            Assert.DoesNotContain(Secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain(ChargeId, text, StringComparison.Ordinal);
            Assert.DoesNotContain("pricing down", text, StringComparison.Ordinal);
        }

        var definitions = (await admin.VisitJsonAsync("/runwick/workflows/definitions")).Props();
        Assert.Contains(definitions.GetProperty("types").EnumerateArray(), t => t.GetProperty("activeRuns").GetInt32() == 2);
        Assert.Equal(JsonValueKind.Null, definitions.GetProperty("pattern").ValueKind);
        var compare = (await admin.VisitJsonAsync("/runwick/workflows/compare?name=test.suite&aVersion=1&bVersion=1")).Props();
        Assert.Equal(2, compare.GetProperty("comparison").GetProperty("a").GetProperty("runs").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.VisitAsync($"/runwick/workflows/{Guid.NewGuid()}")).StatusCode);
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "DASH-WF-02")]
    [Trait("Case", "WF15")]
    public async Task Reveal_and_lookup_answer_plain_json_and_a_control_is_applied_once(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf02"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        var (w, order, _) = await RunAsync(f, h);
        await using var _ = w;
        var admin = h.Browser(Users.Admin);
        var runUrl = $"/runwick/workflows/{order}";
        await admin.LoadAsync(runUrl);

        var lookup = await PlainAsync(admin, "/runwick/workflows:lookup", new { name = "test.suite", businessId = "order-7" });
        Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
        Assert.Equal(order, JsonDocument.Parse(await lookup.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("items")[0].GetProperty("runId").GetGuid());

        var audits = await h.AuditsAsync();
        var reveal = await PlainAsync(admin, runUrl + "/payload:reveal", new { target = "input", reason = "support case 12" });
        Assert.Equal(HttpStatusCode.OK, reveal.StatusCode);
        Assert.Contains(Secret, await reveal.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(audits + 1, await h.AuditsAsync()); // the audit row exists for the reveal

        var detail = (await admin.VisitJsonAsync(runUrl)).Props().GetProperty("run");
        var body = new { expectedRevision = detail.GetProperty("run").GetProperty("revision").GetInt64(), expectedGeneration = 1, reason = "maintenance" };
        var command = Guid.NewGuid();
        var typo = await admin.PostAsync(runUrl + "/pause", new { body.expectedRevision, stop_before = "ship" }, command);
        Assert.Equal(HttpStatusCode.BadRequest, typo.StatusCode);
        Assert.Equal(audits + 1, await h.AuditsAsync());
        var paused = await admin.PostAsync(runUrl + "/pause", body, command);
        Assert.True(paused.StatusCode == HttpStatusCode.SeeOther, $"{paused.StatusCode} {await paused.Content.ReadAsStringAsync(Ct)}");
        Assert.Equal(runUrl, paused.Headers.Location!.OriginalString);
        var rows = await h.AuditsAsync();
        Assert.Equal(HttpStatusCode.SeeOther, (await admin.PostAsync(runUrl + "/pause", body, command)).StatusCode); // sent again: the same answer
        Assert.Equal(rows, await h.AuditsAsync());
        Assert.True((await admin.VisitJsonAsync(runUrl)).Props().GetProperty("run").GetProperty("run").GetProperty("paused").GetBoolean());

        // A stale revision is a stable code on the re-rendered page, never a 409 and never a second change.
        var stale = await admin.PostAsync(runUrl + "/resume", new { expectedRevision = 1, expectedGeneration = 1 }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Equal("stale_revision", (await Browser.JsonAsync(stale)).Props().GetProperty("outcome").GetProperty("code").GetString());
        Assert.True((await admin.VisitJsonAsync(runUrl)).Props().GetProperty("run").GetProperty("run").GetProperty("paused").GetBoolean());
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "DASH-WF-03")]
    [Trait("Case", "WF14")]
    public async Task Workflow_permissions_are_explicit_and_audit_hides_workflow_rows_without_read(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf03"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        var (w, order, _) = await RunAsync(f, h);
        await using var _ = w;
        h.Grants["wfviewer"] = [.. ManagementRoles.Viewer, new ManagementGrant(ManagementPermissions.WorkflowsRead)];
        h.Grants["auditor"] = [.. ManagementRoles.Viewer, new ManagementGrant(ManagementPermissions.AuditRead)];
        var admin = h.Browser(Users.Admin);
        var runUrl = $"/runwick/workflows/{order}";
        await admin.LoadAsync(runUrl);
        var detail = (await admin.VisitJsonAsync(runUrl)).Props().GetProperty("run");
        Assert.Equal(HttpStatusCode.SeeOther, (await admin.PostAsync(runUrl + "/pause",
            new { expectedRevision = detail.GetProperty("run").GetProperty("revision").GetInt64(), expectedGeneration = 1 }, Guid.NewGuid())).StatusCode);

        // Job roles reach no workflow page, route or the navigation.
        foreach (var user in new[] { Users.Operator, Users.Administrator, Users.Viewer, "auditor" })
        {
            var b = h.Browser(user);
            var (_, _, page) = await b.LoadAsync("/runwick/overview");
            Assert.False(page.Props().GetProperty("can").GetProperty("workflows").GetBoolean(), user);
            Assert.Equal(HttpStatusCode.Forbidden, (await b.VisitAsync("/runwick/workflows")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await b.VisitAsync(runUrl)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsync(runUrl + "/pause", new { expectedRevision = 1 }, Guid.NewGuid())).StatusCode);
        }

        var auditor = h.Browser("auditor");
        await auditor.LoadAsync("/runwick/audit");
        var hiddenRows = (await auditor.VisitJsonAsync("/runwick/audit?limit=100")).Props().GetProperty("audit").GetProperty("items").EnumerateArray();
        Assert.DoesNotContain(hiddenRows, a => a.GetProperty("targetKind").GetString() == "workflow");
        var seen = (await admin.VisitJsonAsync("/runwick/audit?limit=100")).Props().GetProperty("audit").GetProperty("items").EnumerateArray();
        Assert.Contains(seen, a => a.GetProperty("targetKind").GetString() == "workflow");

        // Read alone shows the run but cannot act or reveal.
        var viewer = h.Browser("wfviewer");
        await viewer.LoadAsync(runUrl);
        var can = (await viewer.VisitJsonAsync(runUrl)).Props().GetProperty("can");
        Assert.True(can.GetProperty("workflows").GetBoolean());
        Assert.False(can.GetProperty("wfPause").GetBoolean());
        Assert.False(can.GetProperty("wfRevealPayload").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync(runUrl + "/resume", new { expectedRevision = 1 }, Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PlainAsync(viewer, runUrl + "/payload:reveal", new { target = "input", reason = "x" })).StatusCode);
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "DASH-WF-04")]
    [Trait("Case", "WF14")]
    public async Task Activation_jobs_are_labelled_hidden_by_default_and_not_pending_work_while_a_run_waits(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf04"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        var (w, order, _) = await RunAsync(f, h);
        await using var _ = w;
        var admin = h.Browser(Users.Admin);
        await admin.LoadAsync("/runwick/runs");
        var hidden = (await admin.VisitJsonAsync("/runwick/runs?limit=100")).Props().GetProperty("jobs").GetProperty("items").EnumerateArray();
        Assert.DoesNotContain(hidden, j => j.GetProperty("jobName").GetString() == "runwick.workflow.activation");
        var shown = (await admin.VisitJsonAsync("/runwick/runs?limit=100&activations=show")).Props().GetProperty("jobs").GetProperty("items").EnumerateArray().ToList();
        var activation = shown.First(j => j.GetProperty("jobName").GetString() == "runwick.workflow.activation");

        // The job read links an activation to its run; the Overview series and overdue tile, and the caller's grants on Settings (24 §18.7).
        var job = (await admin.VisitJsonAsync($"/runwick/runs/{activation.GetProperty("jobId").GetGuid()}")).Props().GetProperty("job");
        Assert.Equal(JsonValueKind.String, job.GetProperty("workflowRunId").ValueKind);
        var overview = (await admin.VisitJsonAsync("/runwick/overview", Partial("Overview", "workflows,workflowOutcomes"))).Props();
        Assert.Equal(2, overview.GetProperty("workflowOutcomes").GetProperty("total").GetInt64());
        Assert.Equal(2, overview.GetProperty("workflowOutcomes").GetProperty("series").EnumerateArray().Sum(b => b.GetProperty("runs").GetInt64()));
        Assert.Equal(0, overview.GetProperty("workflows").GetProperty("overdue").GetInt64());
        var grants = (await admin.VisitJsonAsync("/runwick/settings")).Props().GetProperty("grants").EnumerateArray();
        Assert.Contains(grants, g => g.GetProperty("permission").GetString() == ManagementPermissions.WorkflowsRead);

        // The generic job controls refuse an activation job and name the workflow controls.
        var retry = await admin.PostAsync($"/runwick/runs/{activation.GetProperty("jobId").GetGuid()}/retry",
            new { expectedGeneration = activation.GetProperty("generation").GetInt32(), expectedRevision = activation.GetProperty("revision").GetInt64() }, Guid.NewGuid());
        Assert.NotEqual(HttpStatusCode.SeeOther, retry.StatusCode);

        // A run waiting for an event holds no job: it is parked, so it is not pending work on its queue.
        var queues = (await admin.VisitJsonAsync("/runwick/queues")).Props();
        Assert.Equal(0, queues.GetProperty("stats").GetProperty("now").GetProperty("pending").GetInt64());
        Assert.Equal(2, queues.GetProperty("workflows").GetProperty("total").GetInt64());
        Assert.NotEqual(Guid.Empty, order);
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "DASH-WF-05")]
    [Trait("Case", "WF15")]
    public async Task Start_goes_to_the_new_run_once_and_a_resend_returns_the_same_run(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf05"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        var admin = h.Browser(Users.Admin);
        await admin.LoadAsync("/runwick/workflows");
        var command = Guid.NewGuid();
        var body = new { name = "test.suite", version = 1, input = new { script = "order", n = 3 }, businessId = "b-3" };
        var first = await admin.PostAsync("/runwick/workflows:start", body, command);
        Assert.True(first.StatusCode == HttpStatusCode.SeeOther, $"{first.StatusCode} {await first.Content.ReadAsStringAsync(Ct)}");
        Assert.StartsWith("/runwick/workflows/", first.Headers.Location!.OriginalString, StringComparison.Ordinal);
        var again = await admin.PostAsync("/runwick/workflows:start", body, command);
        Assert.Equal(first.Headers.Location, again.Headers.Location);
        var other = await admin.PostAsync("/runwick/workflows:start", body, Guid.NewGuid());
        Assert.Equal(first.Headers.Location, other.Headers.Location); // the business ID binds to one run
        Assert.Equal(1, (await admin.VisitJsonAsync("/runwick/workflows")).Props().GetProperty("stats").GetProperty("total").GetInt64());
        var unknown = await admin.PostAsync("/runwick/workflows:start", new { name = "no.such", input = new { } }, Guid.NewGuid());
        Assert.NotEqual(HttpStatusCode.SeeOther, unknown.StatusCode); // refused: the page comes back with the outcome and no redirect
        Assert.False(string.IsNullOrEmpty((await Browser.JsonAsync(unknown)).Props().GetProperty("outcome").GetProperty("code").GetString()));
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "DASH-WF-06")]
    [Trait("Case", "WF14")]
    public async Task Start_needs_read_before_it_runs_and_workflow_audit_reasons_never_reach_a_page(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf06"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        var (w, order, _) = await RunAsync(f, h);
        await using var _ = w;
        h.Grants["starter"] = [.. ManagementRoles.Viewer, new ManagementGrant(ManagementPermissions.WorkflowsStart)];

        // Start alone is refused before the run is made, not after it on the redirect (24 §18.1).
        var starter = h.Browser("starter");
        await starter.LoadAsync("/runwick/overview");
        var refused = await starter.PostAsync("/runwick/workflows:start", new { name = "test.suite", version = 1, input = new { script = "order", n = 9 }, businessId = "b-9" },
            Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var admin = h.Browser(Users.Admin);
        await admin.LoadAsync("/runwick/workflows");
        Assert.Equal(2, (await admin.VisitJsonAsync("/runwick/workflows")).Props().GetProperty("stats").GetProperty("total").GetInt64());

        // An operator's reason is kept in the audit row but reaches no page: the run's audit prop, the audit list or its HTML (24 §18.8).
        const string Reason = "customer-secret-reason-5b2e";
        var runUrl = $"/runwick/workflows/{order}";
        var detail = (await admin.VisitJsonAsync(runUrl)).Props().GetProperty("run");
        Assert.Equal(HttpStatusCode.SeeOther, (await admin.PostAsync(runUrl + "/pause",
            new { expectedRevision = detail.GetProperty("run").GetProperty("revision").GetInt64(), expectedGeneration = 1, reason = Reason }, Guid.NewGuid())).StatusCode);
        Assert.Contains((await Session(h).ListAuditAsync(Admin, new AuditQuery("workflow", order.ToString("D")), Ct)).Items, a => a.Reason == Reason);
        var runAudit = await admin.VisitJsonAsync(runUrl, Partial("WorkflowRun", "audit"));
        Assert.Contains("WorkflowPause", runAudit.GetRawText(), StringComparison.Ordinal);
        var (_, auditHtml, _) = await admin.LoadAsync("/runwick/audit?targetKind=workflow");
        foreach (var text in new[] { runAudit.GetRawText(), auditHtml, (await admin.VisitJsonAsync("/runwick/audit?limit=100")).GetRawText() })
        {
            Assert.DoesNotContain(Reason, text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "DASH-WF-07")]
    [Trait("Case", "WF15")]
    public async Task Bulk_preview_keeps_the_dashboard_cap_and_a_signal_goes_only_to_the_wait_at_its_address(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf07"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        var (w, order, _) = await RunAsync(f, h);
        await using var _ = w;
        var admin = h.Browser(Users.Admin);
        var runUrl = $"/runwick/workflows/{order}";
        await admin.LoadAsync(runUrl);

        // The preview refuses what the dashboard's submit would refuse: more than 100 items.
        var detail = (await admin.VisitJsonAsync(runUrl)).Props().GetProperty("run");
        var revision = detail.GetProperty("run").GetProperty("revision").GetInt64();
        var items = Enumerable.Range(0, 101).Select(_ => new { runId = order, action = "pause", commandId = Guid.NewGuid(), expectedRevision = revision }).ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, (await PlainAsync(admin, "/runwick/workflows:preview", new { action = "bulk", items })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PlainAsync(admin, "/runwick/workflows:preview", new { action = "bulk", items = items[..100] })).StatusCode);

        // A named stop in the envelope or in a later row must never turn the first row into an immediate pause.
        var targeted = new { runId = Guid.NewGuid(), action = "pause", commandId = Guid.NewGuid(), expectedRevision = revision, stopBefore = "ship" };
        Assert.Equal(HttpStatusCode.BadRequest, (await PlainAsync(admin, "/runwick/workflows:preview", new { action = "bulk", items = new[] { targeted } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/runwick/workflows:bulk", new { items = items[..1], stopBefore = "ship" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/runwick/workflows:bulk", new { items = new object[] { items[0], targeted } })).StatusCode);
        Assert.Equal(revision, (await admin.VisitJsonAsync(runUrl)).Props().GetProperty("run").GetProperty("run").GetProperty("revision").GetInt64());

        // A direct link recovers page one, while a partial merge must never
        // append a different generation's first page to the existing rows.
        var stale = runUrl + "?cursor=AAAAAAAAAAAAAAAA";
        var direct = (await admin.VisitJsonAsync(stale)).Props();
        Assert.Equal("invalid_cursor", direct.GetProperty("notice").GetString());
        Assert.Equal("charge", direct.GetProperty("steps").GetProperty("items")[0].GetProperty("name").GetString());
        var refused = (await admin.VisitJsonAsync(stale, Partial("WorkflowRun", "steps,run,notice"))).Props();
        Assert.Equal("invalid_cursor", refused.GetProperty("notice").GetString());
        Assert.Empty(refused.GetProperty("steps").GetProperty("items").EnumerateArray());
        var invalid = (await admin.VisitJsonAsync(runUrl + "?limit=0")).Props();
        Assert.Equal("invalid_request", invalid.GetProperty("notice").GetString());
        Assert.Empty(invalid.GetProperty("steps").GetProperty("items").EnumerateArray());

        // A correlation the displayed wait does not have is another address: refused as stale_wait, nothing stored, the run still waits.
        var wait = detail.GetProperty("openWaits")[0].GetProperty("waitId").GetString();
        var wrong = await admin.PostAsync(runUrl + "/signal",
            new { expectedRevision = revision, waitId = wait, eventName = "approval", correlationId = "elsewhere", payload = "yes" }, Guid.NewGuid());
        Assert.Equal("stale_wait", (await Browser.JsonAsync(wrong)).Props().GetProperty("outcome").GetProperty("code").GetString());
        Assert.Equal("waiting", (await Session(h).GetWorkflowAsync(Admin, order, Ct)).Run.State);
        // A revision the run has left is stale too, decided in the store's signal transaction.
        var moved = await admin.PostAsync(runUrl + "/signal",
            new { expectedRevision = revision - 1, waitId = wait, eventName = "approval", payload = "yes" }, Guid.NewGuid());
        Assert.Equal("stale_wait", (await Browser.JsonAsync(moved)).Props().GetProperty("outcome").GetProperty("code").GetString());
        var signal = new { expectedRevision = revision, waitId = wait, eventName = "approval", payload = "yes" };
        var command = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.SeeOther, (await admin.PostAsync(runUrl + "/signal", signal, command)).StatusCode);

        // final-mgmt D: the response was lost and the same command is sent again after the run moved on and closed: still applied.
        await WorkerHost.WaitUntil(() => Session(h).GetWorkflowAsync(Admin, order, Ct).GetAwaiter().GetResult().Run.State == "completed",
            TimeSpan.FromSeconds(120), "run completed");
        Assert.Equal(HttpStatusCode.SeeOther, (await admin.PostAsync(runUrl + "/signal", signal, command)).StatusCode);

        var closed = (await admin.VisitJsonAsync(runUrl, Partial("WorkflowRun", "run"))).Props().GetProperty("run");
        Assert.Empty(closed.GetProperty("openWaits").EnumerateArray());
        var history = closed.GetProperty("waitHistory");
        var approval = Assert.Single(history.GetProperty("waits").EnumerateArray());
        Assert.Equal("approval", approval.GetProperty("eventName").GetString());
        Assert.Equal("resolved", approval.GetProperty("state").GetString());
        Assert.Equal(wait, approval.GetProperty("waitId").GetString());
        Assert.DoesNotContain(Secret, history.GetRawText(), StringComparison.Ordinal);

        const string PatternUrl = "/runwick/workflows/definitions?name=test.suite&version=1";
        var (_, _, selectedDefinition) = await admin.LoadAsync(PatternUrl);
        var pattern = (await admin.VisitJsonAsync(PatternUrl, Partial("WorkflowDefinitions", "pattern"))).Props().GetProperty("pattern");
        Assert.True(JsonElement.DeepEquals(pattern, selectedDefinition.Props().GetProperty("pattern")));
        var definitionPoll = await admin.VisitJsonAsync(PatternUrl, Partial("WorkflowDefinitions", "types,stats,workers"));
        Assert.False(definitionPoll.Props().TryGetProperty("pattern", out var omittedPattern));
        Assert.Equal(1, pattern.GetProperty("runs").GetInt32());
        Assert.Contains(pattern.GetProperty("steps").EnumerateArray(), s => s.GetProperty("name").GetString() == "charge");
        var ship = Assert.Single(pattern.GetProperty("steps").EnumerateArray(), s => s.GetProperty("name").GetString() == "ship");
        Assert.Equal("charge", Assert.Single(ship.GetProperty("after").EnumerateArray()).GetProperty("name").GetString());
        Assert.DoesNotContain(ChargeId, pattern.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, pattern.GetRawText(), StringComparison.Ordinal);
        var other = (await admin.VisitJsonAsync(PatternUrl + "0", Partial("WorkflowDefinitions", "pattern"))).Props().GetProperty("pattern");
        Assert.Equal(0, other.GetProperty("runs").GetInt32());
    }
}
