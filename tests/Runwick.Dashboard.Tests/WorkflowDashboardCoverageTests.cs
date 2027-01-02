using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Runwick.AspNetCore;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using static Runwick.Dashboard.Tests.Support;

namespace Runwick.Dashboard.Tests;

/// <summary>
/// B8 coverage through the dashboard on every store: the WF16 dashboard leg, WF17 (partial reloads, two mounts, an expired session, a
/// stale tab, hostile labels), WF18 (run shapes inside the page budgets, the branch-aware view, many generations) and the WF41 flow.
/// </summary>
[Trait("Item", "WF-B8")]
public sealed class WorkflowDashboardCoverageTests
{
    const string Rtl = "\u202Eredro\u202C \u05E9\u05DC\u05D5\u05DD";
    const string ShortHostile = "</script><img src=x onerror=alert(3)>\u2028";

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"), Users.All);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static IManagementSession Session(DashHost h) => h.App.Services.GetRequiredService<IManagementSession>();

    static Task<WorkflowDetail> Detail(DashHost h, Guid run) => Session(h).GetWorkflowAsync(Admin, run, Ct);

    static Task WaitFor(DashHost h, Guid run, Func<WorkflowDetail, bool> condition, string what) =>
        WorkerHost.WaitUntil(() => condition(Detail(h, run).GetAwaiter().GetResult()), WorkflowSuite.Long, $"run {run} {what}");

    static Task WaitState(DashHost h, Guid run, string state) => WaitFor(h, run, d => d.Run.State == state, state);

    static Task<long> Audits(DriverFixture f, string operation, Guid run) => f.CountAsync(
        "SELECT count(*) FROM runwick.management_audit WHERE operation = @o AND target_kind = 'workflow' AND target_id = @t", ("o", operation), ("t", run.ToString("D")));

    /// <summary>A POST that answers plain JSON (reveal, lookup, preview).</summary>
    static Task<HttpResponseMessage> PlainAsync(Browser b, string url, object body) =>
        b.SendAsync(HttpMethod.Post, url, inertia: false, body: JsonSerializer.Serialize(body, DashboardMount.Json), configure: r => r.Headers.Add("X-Runwick-Csrf", b.Csrf!));

    /// <summary>A browser signed in with the host's cookie (no Basic header), as a person in a real browser is.</summary>
    static async Task<Browser> SignInAsync(DashHost h, string user, string? display = null)
    {
        var b = h.Browser();
        var signedIn = await b.SendAsync(HttpMethod.Get, $"/login/{user}" + (display is null ? "" : "?display=" + Uri.EscapeDataString(display)), inertia: false);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        return b;
    }

    /// <summary>The run's position as the page shows it.</summary>
    static async Task<(long Revision, int Generation)> Position(Browser b, string runUrl)
    {
        var run = (await b.VisitJsonAsync(runUrl, Partial("WorkflowRun", "run"))).Props().GetProperty("run").GetProperty("run");
        return (run.GetProperty("revision").GetInt64(), run.GetProperty("generation").GetInt32());
    }

    /// <summary>The page's answer to a control: (true, null) for the 303, else the outcome code of the re-rendered page.</summary>
    static async Task<(bool Ok, string? Code)> Answer(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.SeeOther)
        {
            return (true, null);
        }

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (false, (await Browser.JsonAsync(response)).Props().GetProperty("outcome").GetProperty("code").GetString());
    }

    static IEnumerable<string> PropNames(JsonElement page) => page.Props().EnumerateObject().Select(p => p.Name);

    static List<JsonElement> Items(JsonElement props, string prop) => [.. props.GetProperty(prop).GetProperty("items").EnumerateArray()];

    static List<string> Normalize(IEnumerable<(string Operation, string? Effect, long Expected, long Resulting, int Generation)> items)
    {
        var rows = items.OrderBy(i => i.Resulting).ToList();
        var origin = rows.Count == 0 ? 0 : rows[0].Expected;
        return [.. rows.Select(i => $"{i.Operation}|{i.Effect}|g{i.Generation}|{i.Expected - origin}>{i.Resulting - origin}")];
    }

    static void Order(SuiteScripts scripts) => scripts.Scripts["order"] = async (_, wf, _) =>
    {
        var charge = await wf.StepAsync("charge", () => Task.FromResult("ch-1"));
        var approval = await wf.WaitForEventAsync<string>("approval");
        return charge + ":" + approval.Value;
    };

    static void Fail(SuiteScripts scripts) =>
        scripts.Scripts["fail"] = async (_, wf, _) => "x" + await wf.StepAsync<int>("quote", () => throw new InvalidOperationException("pricing down"));

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF14")]
    [Trait("Case", "WF17")]
    public async Task Expiry_closes_disclosure_on_an_open_dashboard_and_preserves_the_original_audit(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf_expiry"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        const string marker = "private-result-5739";
        h.Scripts.Scripts["private"] = (_, wf, _) => wf.StepAsync("issue", () => Task.FromResult(marker));
        var queues = new HashSet<string>(StringComparer.Ordinal) { "default" };
        var read = new ManagementGrant(ManagementPermissions.WorkflowsRead, queues);
        h.Grants["reader"] = [read];
        h.Grants["controller"] = [read, new(ManagementPermissions.WorkflowsCancel, queues)];
        h.Grants["support"] = [read, new(ManagementPermissions.WorkflowsReadPayload, queues)];
        await using var w = WorkflowSuite.Host(f, h.Scripts);
        await w.StartAsync();
        var run = (await WorkflowSuite.Client(w).StartAsync(new SuiteWorkflow("private"), new WorkflowStartOptions { BusinessId = "issue" }, Ct)).RunId.Value;
        await WaitState(h, run, "completed");
        var url = $"/runwick/workflows/{run}";
        var reader = await SignInAsync(h, "reader");
        var controller = await SignInAsync(h, "controller");
        var support = await SignInAsync(h, "support");
        var tabs = new[] { reader, controller, support };
        Task<HttpResponseMessage> Reveal(Browser tab) => PlainAsync(tab, $"{url}/payload:reveal", new { target = "result", reason = "verify issue" });
        foreach (var tab in tabs)
        {
            var (response, html, page) = await tab.LoadAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain(marker, html);
            Assert.Single(Items(page.Props(), "steps"));
            var reveal = await Reveal(tab);
            if (tab == support)
            {
                Assert.Equal(marker, (await Browser.JsonAsync(reveal)).GetProperty("value").GetString());
            }
            else
            {
                Assert.Equal(HttpStatusCode.Forbidden, reveal.StatusCode);
            }
        }

        Assert.Equal(1, await Audits(f, "RevealPayload", run));
        await WorkflowSuite.AgeRunsAsync(f, [run], TimeSpan.FromDays(30));
        var retention = (IRetentionStore)w.Services.GetRequiredService<IRunwickStore>();
        await retention.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted, new CleanupLimits(100, 1 << 20, TimeSpan.FromSeconds(10)), Ct);
        foreach (var tab in tabs)
        {
            var reveal = await Reveal(tab);
            Assert.Equal(tab == support ? HttpStatusCode.Gone : HttpStatusCode.Forbidden, reveal.StatusCode);
            Assert.DoesNotContain(marker, await reveal.Content.ReadAsStringAsync(Ct));
            var props = (await tab.VisitJsonAsync(url, Partial("WorkflowRun", "run,steps,analysis,history"))).Props();
            Assert.True(props.GetProperty("run").GetProperty("run").GetProperty("detailExpired").GetBoolean());
            Assert.DoesNotContain(marker, props.GetRawText());
            foreach (var part in new[] { "steps", "analysis", "history" })
            {
                Assert.True(props.GetProperty(part).GetProperty("expired").GetBoolean());
                Assert.False(props.GetProperty(part).TryGetProperty("items", out _));
            }
        }

        Assert.Equal(1, await Audits(f, "RevealPayload", run));
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF14")]
    [Trait("Case", "WF17")]
    public async Task Workerless_and_mounted_dashboards_agree_on_history_and_only_registered_hosts_accept_typed_input(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf_hosts"), kind);
        await using var mounted = await DashHost.StartAsync(f, workflows: true, jobs: false,
            register: r => r.AddWorker(w => w.Pool("orders", p => p.Queue("default", 1).FixedConcurrency(1))));
        await using var standalone = await DashHost.StartAsync(f, workflows: true);
        await using var storedOnly = await DashHost.StartAsync(f);
        mounted.Scripts.Scripts["done"] = async (_, wf, _) =>
            await wf.StepAsync("charge", () => Task.FromResult("secret-charge-" + mounted.Scripts.Hit("charge")));
        const string list = "/runwick/workflows";
        var command = Guid.NewGuid();
        var body = new { name = "test.suite", version = 1, input = new { script = "done", note = "secret-input" }, businessId = "host-order" };
        var producer = standalone.Browser(Users.Admin);
        await producer.LoadAsync(list);
        var started = await producer.PostAsync(list + ":start", body, command);
        Assert.Equal(HttpStatusCode.SeeOther, started.StatusCode);
        var url = started.Headers.Location!.OriginalString;
        var run = Guid.Parse(url.Split('/')[^1]);
        await WaitState(mounted, run, "completed");
        var expected = await Detail(mounted, run);
        foreach (var host in new[] { mounted, standalone, storedOnly })
        {
            var registered = host != storedOnly;
            var browser = host.Browser(Users.Admin);
            var (_, html, page) = await browser.LoadAsync(list);
            var type = Assert.Single(page.Props().GetProperty("types").EnumerateArray());
            Assert.Equal("test.suite", type.GetProperty("name").GetString());
            Assert.Equal(registered, type.GetProperty("registered").GetBoolean());
            var actions = type.GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToArray();
            Assert.Equal(registered, actions.Contains("start"));
            Assert.Equal(registered, actions.Contains("edit-and-rerun"));
            var detail = (await browser.VisitJsonAsync(url)).Props();
            var current = detail.GetProperty("run");
            Assert.Equal(expected.Run.Revision, current.GetProperty("run").GetProperty("revision").GetInt64());
            Assert.Equal("completed", current.GetProperty("run").GetProperty("state").GetString());
            Assert.Equal(registered, current.GetProperty("allowedActions").EnumerateArray().Any(a => a.GetString() == "edit-and-rerun"));
            Assert.Equal("charge", Assert.Single(Items(detail, "steps")).GetProperty("name").GetString());
            Assert.DoesNotContain("secret-", html + detail.GetRawText(), StringComparison.Ordinal);
            if (registered)
            {
                var replay = await browser.PostAsync(list + ":start", body, command);
                Assert.Equal(started.Headers.Location, replay.Headers.Location);
            }
            else
            {
                var refused = await browser.PostAsync(list + ":start", body with { businessId = "other" }, Guid.NewGuid());
                Assert.NotEqual(HttpStatusCode.SeeOther, refused.StatusCode);
                var outcome = (await Browser.JsonAsync(refused)).Props().GetProperty("outcome");
                Assert.Equal(RunwickErrorCodes.WorkflowNotRegistered, outcome.GetProperty("code").GetString());
            }
        }

        Assert.Equal(1, mounted.Scripts.Count("charge"));
        Assert.Equal(1, Assert.Single(await Session(standalone).ListWorkflowTypesAsync(Admin, Ct)).Runs);
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_baseline_analysis_over_dashboard(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbaseline"), kind);
        await using var h = await DashHost.StartAsync(f);
        var browser = h.Browser(Users.Admin);
        await WorkflowAnalysisTestsBase.CheckBaselineAsync(f, async run =>
        {
            var url = $"/runwick/workflows/{run}";
            await browser.LoadAsync(url);
            var page = await browser.VisitJsonAsync(url, Partial("WorkflowRun", "analysis"));
            return System.Text.Json.Nodes.JsonNode.Parse(page.Props().GetProperty("analysis").GetRawText())!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_version_comparison_over_dashboard(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfversion"), kind);
        await using var h = await DashHost.StartAsync(f);
        var browser = h.Browser(Users.Admin);
        await browser.LoadAsync("/runwick/workflows/compare");
        await WorkflowAnalysisTestsBase.CheckVersionsAsync(f, async () =>
        {
            var page = await browser.VisitJsonAsync("/runwick/workflows/compare?name=test.analysis&aVersion=1&bVersion=2");
            return System.Text.Json.Nodes.JsonNode.Parse(page.Props().GetProperty("comparison").GetRawText())!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_period_comparison_over_dashboard(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfperiod"), kind);
        await using var h = await DashHost.StartAsync(f);
        var browser = h.Browser(Users.Admin);
        await browser.LoadAsync("/runwick/workflows/compare");
        await WorkflowAnalysisTestsBase.CheckPeriodsAsync(f, async (a, b, c, d) =>
        {
            var page = await browser.VisitJsonAsync($"/runwick/workflows/compare?name=test.analysis&aFrom={a}&aTo={b}&bFrom={c}&bTo={d}");
            return System.Text.Json.Nodes.JsonNode.Parse(page.Props().GetProperty("comparison").GetRawText())!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF38")]
    public async Task Workflow_group_progress_over_dashboard(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfprogress"), kind);
        static void Register(RunwickBuilder r) => r.AddWorkflow<RepairWorkflow, RepairHandler>();
        await using var h = await DashHost.StartAsync(f, register: Register);
        await using var w = WorkflowSuite.Host(f, h.Scripts, more: Register);
        await w.StartAsync();
        var admin = h.Browser(Users.Admin);
        await WorkflowBranchScenario.GroupAsync(Session(h), Admin, async run =>
        {
            var (response, _, page) = await admin.LoadAsync($"/runwick/workflows/{run}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return System.Text.Json.Nodes.JsonNode.Parse(page.Props().GetProperty("run").GetRawText())!;
        }, async (run, reason) =>
        {
            using var response = await PlainAsync(admin, $"/runwick/workflows/{run}/payload:reveal", new { target = "result", reason });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.True(response.Headers.CacheControl?.Private);
            return System.Text.Json.Nodes.JsonNode.Parse((await Browser.JsonAsync(response)).GetRawText())!;
        }, async (run, message, _) =>
        {
            using var response = await admin.PostAsync($"/runwick/workflows/{run}/signal",
                new { message.EventName, message.Payload, message.WaitId, message.ExpectedRevision }, Guid.Parse(message.MessageId));
            Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
            Assert.Equal($"/runwick/workflows/{run}", response.Headers.Location?.OriginalString);
        }, async (request, _) =>
        {
            const string list = "/runwick/workflows";
            await admin.LoadAsync(list);
            using var response = await admin.PostAsync(list + ":start", new { request.Name, request.Input }, request.CommandId);
            Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
            return Guid.Parse(response.Headers.Location!.OriginalString.Split('/')[^1]);
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF16")]
    [Trait("Case", "WF28")]
    [Trait("Case", "WF34")]
    public async Task Workflow_repair_replays_and_audits_each_action_over_dashboard(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfrepair"), kind);
        static void Register(RunwickBuilder r) => r.AddWorkflow<RepairWorkflow, RepairHandler>();
        await using var h = await DashHost.StartAsync(f, register: Register);
        await using var w = WorkflowSuite.Host(f, h.Scripts, more: Register);
        await w.StartAsync();
        var admin = h.Browser(Users.Admin);
        await WorkflowBranchScenario.RepairAsync(f, Session(h), Admin, async (run, action, cmd, _) =>
        {
            var path = $"/runwick/workflows/{run}";
            await admin.LoadAsync(path);
            if (cmd.StepId is not null)
            {
                path += "/steps/" + Uri.EscapeDataString(cmd.StepId);
            }

            var response = await admin.PostAsync($"{path}/{action}", new
            {
                cmd.ExpectedRevision, cmd.ExpectedGeneration, cmd.Reason, cmd.WaitId, cmd.Value, cmd.Steps, cmd.Acknowledge,
            }, cmd.CommandId);
            var answer = await Answer(response);
            Assert.True(answer.Ok, answer.Code);
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF35")]
    public async Task Workflow_bulk_replays_an_interrupted_list_over_dashboard(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbulk"), kind);
        static void Register(RunwickBuilder r) => r.AddWorkflow<RepairWorkflow, RepairHandler>();
        await using var h = await DashHost.StartAsync(f, register: Register);
        await using var w = WorkflowSuite.Host(f, h.Scripts, more: Register);
        await w.StartAsync();
        var admin = h.Browser(Users.Admin);
        await admin.LoadAsync("/runwick/workflows");
        await WorkflowBranchScenario.BulkAsync(f, Session(h), Admin, async (_, items) =>
        {
            var response = await admin.PostAsync("/runwick/workflows:bulk", new { items, reason = "bulk drill" });
            var outcome = (await Browser.JsonAsync(response)).Props().GetProperty("outcome");
            return System.Text.Json.Nodes.JsonNode.Parse(outcome.GetProperty("items").GetRawText())!.AsArray();
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF32")]
    [Trait("Case", "WF33")]
    public async Task Workflow_branches_replay_one_command_and_audit_once_over_dashboard(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbranch"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        h.Scripts.Scripts["order"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => Task.FromResult("ch-" + input.N));
            return charge + ":" + (await wf.WaitForEventAsync<string>("approval")).Value;
        };
        await using var w = WorkflowSuite.Host(f, h.Scripts);
        await w.StartAsync();
        var admin = h.Browser(Users.Admin);
        await WorkflowBranchScenario.CheckAsync(f, Session(h), Admin, "test.suite",
            """{"script":"order","n":1}""", """{"script":"order","n":2}""", async (run, action, cmd) =>
            {
                var path = $"/runwick/workflows/{run}";
                await admin.LoadAsync(path);
                if (cmd.StepId is not null)
                {
                    path += "/steps/" + Uri.EscapeDataString(cmd.StepId);
                }

                var response = await admin.PostAsync($"{path}/{action}", new
                {
                    cmd.ExpectedRevision, cmd.ExpectedGeneration, cmd.Reason, cmd.BusinessId, cmd.Input, cmd.Acknowledge,
                }, cmd.CommandId);
                if (response.StatusCode == HttpStatusCode.BadRequest)
                {
                    Assert.Contains("invalid_input", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                    return (null, "invalid_input");
                }
                var answer = await Answer(response);
                return answer.Ok ? (Guid.Parse(response.Headers.Location!.OriginalString.Split('/')[^1]), null) : (null, answer.Code);
            });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF16")]
    public async Task The_same_pause_resume_cancel_scenario_through_the_session_and_the_dashboard_leaves_the_same_history_and_audit(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf16"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        Order(h.Scripts);
        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var client = WorkflowSuite.Client(w);
        var viaSession = (await client.StartAsync(new SuiteWorkflow("order", 1), new WorkflowStartOptions { BusinessId = "s-1" }, Ct)).RunId.Value;
        var viaDashboard = (await client.StartAsync(new SuiteWorkflow("order", 1), new WorkflowStartOptions { BusinessId = "d-1" }, Ct)).RunId.Value;
        await WaitState(h, viaSession, "waiting");
        await WaitState(h, viaDashboard, "waiting");
        var admin = h.Browser(Users.Admin);
        var runUrl = $"/runwick/workflows/{viaDashboard}";
        await admin.LoadAsync(runUrl);

        // Each action reads the position it sends, as a tab does; "cancel" one revision back is the tab that read before the pause.
        async Task<(bool Ok, string? Code)> Act(bool dashboard, string action, long staleBy = 0)
        {
            if (dashboard)
            {
                var (revision, generation) = await Position(admin, runUrl);
                return await Answer(await admin.PostAsync($"{runUrl}/{action}",
                    new { expectedRevision = revision - staleBy, expectedGeneration = generation, reason = "drill" }, Guid.NewGuid()));
            }

            var d = (await Detail(h, viaSession)).Run;
            var result = await Session(h).ControlWorkflowAsync(Admin, viaSession, action, new WorkflowControlRequest(Guid.CreateVersion7(), d.Revision - staleBy, d.Generation, "drill"), Ct);
            return (result.Succeeded, result.Code);
        }

        var seen = new Dictionary<bool, List<(bool Ok, string? Code)>> { [false] = [], [true] = [] };
        foreach (var dashboard in new[] { false, true })
        {
            seen[dashboard].Add(await Act(dashboard, "pause"));
            seen[dashboard].Add(await Act(dashboard, "cancel", staleBy: 1));
            seen[dashboard].Add(await Act(dashboard, "resume"));
            seen[dashboard].Add(await Act(dashboard, "cancel"));
        }

        Assert.Equal(seen[false], seen[true]); // both surfaces answer each step alike, the refusal included
        Assert.Equal([true, false, true, true], seen[true].Select(x => x.Ok));
        Assert.Equal("stale_revision", seen[true][1].Code);
        await WaitState(h, viaSession, "cancelled");
        await WaitState(h, viaDashboard, "cancelled");

        // The same history through the session and through the run page's history prop: the refused cancel left no entry.
        var sessionHistory = Normalize((await Session(h).ListWorkflowHistoryAsync(Admin, viaSession, cancellationToken: Ct)).Items
            .Select(i => (i.Operation, i.Effect, i.ExpectedRevision, i.ResultingRevision, i.Generation)));
        var page = (await admin.VisitJsonAsync(runUrl, Partial("WorkflowRun", "history,audit"))).Props();
        var dashboardHistory = Normalize(Items(page, "history").Select(i => (i.GetProperty("operation").GetString()!,
            i.GetProperty("effect").ValueKind == JsonValueKind.String ? i.GetProperty("effect").GetString() : null, i.GetProperty("expectedRevision").GetInt64(),
            i.GetProperty("resultingRevision").GetInt64(), i.GetProperty("generation").GetInt32())));
        Assert.Equal(sessionHistory, dashboardHistory);
        Assert.Equal(3, dashboardHistory.Count);
        Assert.All(Items(page, "history"), i => Assert.Equal(Users.Admin, i.GetProperty("actorSubject").GetString()));

        // One audit row per accepted command on each run, none for the refused one; the run's audit prop lists the same three.
        foreach (var run in new[] { viaSession, viaDashboard })
        {
            foreach (var operation in new[] { "WorkflowPause", "WorkflowResume", "WorkflowCancel" })
            {
                Assert.Equal(1, await Audits(f, operation, run));
            }
        }

        Assert.Equal(["WorkflowCancel", "WorkflowPause", "WorkflowResume"], Items(page, "audit").Select(a => a.GetProperty("operation").GetString()).Order(StringComparer.Ordinal));
    }

    /// <summary>Mount <c>a</c>: admin has every permission. Mount <c>b</c>: admin is an Operator, which carries no workflow permission.</summary>
    static void TwoMounts(WebApplicationBuilder b)
    {
        b.Services.AddRunwickDashboard("a", o => o.AuthenticationSchemes(RunwickBasicDefaults.Scheme)
            .MapGrants(p => p.FindFirstValue(ClaimTypes.NameIdentifier) == Users.Admin ? Users.All : []));
        b.Services.AddRunwickDashboard("b", o => o.AuthenticationSchemes(RunwickBasicDefaults.Scheme)
            .MapGrants(p => p.FindFirstValue(ClaimTypes.NameIdentifier) == Users.Admin ? ManagementRoles.Operator : []));
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF17")]
    public async Task A_partial_reload_answers_only_the_asked_props_and_two_mounts_keep_workflow_pages_and_tokens_apart(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf17m"), kind);
        await using var h = await DashHost.StartAsync(f, services: TwoMounts, map: false, workflows: true, before: a =>
        {
            a.MapRunwickDashboard("/ops/a", "a");
            a.MapRunwickDashboard("/ops/b", "b");
        });
        Order(h.Scripts);
        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var run = (await WorkflowSuite.Client(w).StartAsync(new SuiteWorkflow("order", 1), new WorkflowStartOptions { BusinessId = "m-1" }, Ct)).RunId.Value;
        await WaitState(h, run, "waiting");
        var runUrl = $"/ops/a/workflows/{run}";
        var admin = h.Browser(Users.Admin);

        // A full load carries the run and its first steps; analysis, history and audit wait until asked for.
        var (loaded, _, first) = await admin.LoadAsync(runUrl);
        Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
        Assert.Equal("/ops/a", first.Props().GetProperty("base").GetString());
        Assert.Contains("run", PropNames(first));
        Assert.Contains("steps", PropNames(first));
        Assert.DoesNotContain(PropNames(first), n => n is "analysis" or "history" or "audit");

        // A partial reload answers the props it names and no other data prop: the history alone, or a poll's run and steps.
        string[] data = ["run", "steps", "analysis", "history", "audit"];
        foreach (var only in new[] { "history", "analysis", "audit", "run,steps", "steps" })
        {
            var asked = only.Split(',');
            var names = PropNames(await admin.VisitJsonAsync(runUrl, Partial("WorkflowRun", only))).ToList();
            Assert.All(asked, a => Assert.Contains(a, names));
            Assert.Empty(names.Intersect(data.Except(asked)));
        }

        // A prop the page does not have, or one the caller may not read, is refused before anything is read.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.VisitAsync(runUrl, Partial("WorkflowRun", "input"))).StatusCode);

        // Mount b: the same admin holds no workflow permission there, so the page and the control are refused.
        var adminB = h.Browser(Users.Admin);
        await adminB.LoadAsync("/ops/b/overview");
        Assert.False((await adminB.VisitJsonAsync("/ops/b/overview")).Props().GetProperty("can").GetProperty("workflows").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await adminB.VisitAsync($"/ops/b/workflows/{run}")).StatusCode);

        // A's cookies and token sent to b: refused before any session call, no audit row, nothing changed.
        foreach (var (name, value) in admin.Cookies)
        {
            adminB.Cookies[name] = value;
        }

        adminB.Csrf = admin.Csrf;
        var (revision, generation) = await Position(admin, runUrl);
        var body = new { expectedRevision = revision, expectedGeneration = generation };
        Assert.Equal(HttpStatusCode.Forbidden, (await adminB.PostAsync($"/ops/b/workflows/{run}/pause", body, Guid.NewGuid())).StatusCode);
        Assert.Equal(0, await Audits(f, "WorkflowPause", run));
        Assert.False((await Detail(h, run)).Run.Paused);

        // On its own mount the control is applied once and the answer stays under that mount.
        var paused = await admin.PostAsync($"{runUrl}/pause", body, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.SeeOther, paused.StatusCode);
        Assert.Equal(runUrl, paused.Headers.Location!.OriginalString);
        Assert.Equal(1, await Audits(f, "WorkflowPause", run));
        Assert.True((await Detail(h, run)).Run.Paused);
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF17")]
    public async Task An_expired_session_and_a_stale_tab_change_nothing_and_a_retry_wins_over_a_supply_sent_from_an_older_tab(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf17s"), kind);
        // A cookie-only mount whose sign-in lasts 10 s: what an expired session looks like to the dashboard.
        await using var h = await DashHost.StartAsync(f, workflows: true, mount: o => o.AuthenticationSchemes("Cookies"),
            services: b => b.Services.Configure<CookieAuthenticationOptions>("Cookies", o => (o.ExpireTimeSpan, o.SlidingExpiration) = (TimeSpan.FromSeconds(10), false)));
        Fail(h.Scripts);
        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var run = (await WorkflowSuite.Client(w).StartAsync(new SuiteWorkflow("fail", 1), new WorkflowStartOptions { BusinessId = "s-1" }, Ct)).RunId.Value;
        await WaitState(h, run, "needs_attention");
        var runUrl = $"/runwick/workflows/{run}";

        // Expired session: a poll and a control are both sent to sign in again; nothing is read or changed.
        var expiring = await SignInAsync(h, Users.Admin);
        await expiring.LoadAsync(runUrl);
        var (revision, generation) = await Position(expiring, runUrl);
        await Task.Delay(TimeSpan.FromSeconds(11), Ct);
        var poll = await expiring.VisitAsync(runUrl, Partial("WorkflowRun", "run,steps"));
        Assert.Equal(HttpStatusCode.Conflict, poll.StatusCode);
        Assert.StartsWith("https://localhost/login", poll.Header("X-Inertia-Location"), StringComparison.Ordinal);
        Assert.Empty(await poll.Content.ReadAsStringAsync(Ct));
        var pause = Guid.NewGuid();
        var late = await expiring.PostAsync($"{runUrl}/pause", new { expectedRevision = revision, expectedGeneration = generation }, pause);
        Assert.NotEqual(HttpStatusCode.SeeOther, late.StatusCode);
        Assert.DoesNotContain("\"props\"", await late.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(0, await Audits(f, "WorkflowPause", run));
        Assert.False((await Detail(h, run)).Run.Paused);

        // Signed in again, the same command (its answer was never seen) is applied once.
        await expiring.SendAsync(HttpMethod.Get, "/login/admin", inertia: false);
        await expiring.LoadAsync(runUrl);
        Assert.Equal(HttpStatusCode.SeeOther, (await expiring.PostAsync($"{runUrl}/pause", new { expectedRevision = revision, expectedGeneration = generation }, pause)).StatusCode);
        Assert.Equal(HttpStatusCode.SeeOther, (await expiring.PostAsync($"{runUrl}/pause", new { expectedRevision = revision, expectedGeneration = generation }, pause)).StatusCode);
        Assert.Equal(1, await Audits(f, "WorkflowPause", run));
        (revision, generation) = await Position(expiring, runUrl);
        Assert.Equal(HttpStatusCode.SeeOther, (await expiring.PostAsync($"{runUrl}/resume", new { expectedRevision = revision, expectedGeneration = generation }, Guid.NewGuid())).StatusCode);

        // Two tabs at the same revision (drill 2): a retry in one, a supplied result from the other. One decision wins; the other tab is
        // told its page is stale and stores nothing.
        var tabA = await SignInAsync(h, Users.Admin);
        var tabB = await SignInAsync(h, Users.Admin);
        var steps = Items((await tabA.LoadAsync(runUrl)).Page.Props(), "steps");
        var stepUrl = $"{runUrl}/steps/{Uri.EscapeDataString(steps.Single(s => s.GetProperty("name").GetString() == "quote").GetProperty("stepId").GetString()!)}";
        await tabA.LoadAsync(stepUrl);
        await tabB.LoadAsync(stepUrl);
        var (seenA, genA) = await Position(tabA, runUrl);
        var (seenB, genB) = await Position(tabB, runUrl);
        Assert.Equal((seenA, genA), (seenB, genB));
        var retried = await tabA.PostAsync($"{stepUrl}/retry", new { expectedRevision = seenA, expectedGeneration = genA }, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.SeeOther, retried.StatusCode);
        Assert.Equal(runUrl, retried.Headers.Location!.OriginalString); // the step has no record until it runs again
        Assert.Equal((false, "stale_revision"), await Answer(await tabB.PostAsync($"{stepUrl}/supply-result",
            new { expectedRevision = seenB, expectedGeneration = genB, value = 5, reason = "drill" }, Guid.NewGuid())));
        Assert.Equal((1L, 0L), (await Audits(f, "WorkflowRetryStep", run), await Audits(f, "WorkflowSupplyResult", run)));

        // The retry fails again; the older tab refreshes, a result of the wrong type is refused, and a valid one finishes the run.
        await WaitFor(h, run, d => d.Run.State == "needs_attention" && d.Run.Revision > seenA, "failed again");
        tabB = await SignInAsync(h, Users.Admin); // the same person refreshing; a new sign-in so the 10 s session cannot lapse mid-step
        await tabB.LoadAsync(stepUrl);
        var (now, generationNow) = await Position(tabB, runUrl);
        var wrong = await Answer(await tabB.PostAsync($"{stepUrl}/supply-result", new { expectedRevision = now, expectedGeneration = generationNow, value = "five", reason = "drill" },
            Guid.NewGuid()));
        Assert.False(wrong.Ok);
        Assert.False(string.IsNullOrEmpty(wrong.Code));
        Assert.Equal(0, await Audits(f, "WorkflowSupplyResult", run));
        Assert.Equal((true, (string?)null), await Answer(await tabB.PostAsync($"{stepUrl}/supply-result",
            new { expectedRevision = now, expectedGeneration = generationNow, value = 5, reason = "drill" }, Guid.NewGuid())));
        await WaitState(h, run, "completed");
        var reader = await SignInAsync(h, Users.Admin);
        await reader.LoadAsync(runUrl);
        var operations = Items((await reader.VisitJsonAsync(runUrl, Partial("WorkflowRun", "history"))).Props(), "history")
            .Select(i => i.GetProperty("operation").GetString()).ToList();
        Assert.Equal(["WorkflowPause", "WorkflowResume", "WorkflowRetryStep", "WorkflowSupplyResult"], operations.Order(StringComparer.Ordinal));
        Assert.Equal(1, await Audits(f, "WorkflowSupplyResult", run));
        var result = await PlainAsync(reader, $"{runUrl}/payload:reveal", new { target = "result", reason = "drill" });
        Assert.Equal("x5", (await Browser.JsonAsync(result)).GetProperty("value").GetString());
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF17")]
    public async Task Hostile_rtl_and_very_long_workflow_labels_are_text_in_html_and_round_trip_in_props(StoreKind kind)
    {
        var hostileBusiness = DashHost.Hostile + Rtl;
        var longName = Rtl + DashHost.Hostile + new string('w', 1_000);
        await using var f = await DriverFixture.StartAsync(Ns("dwf17h"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        h.Scripts.Scripts["hostile"] = async (_, wf, _) =>
        {
            await wf.StepAsync(longName, () => Task.FromResult(1));
            return "x" + await wf.StepAsync<int>("charge", () => throw new PermanentJobFailureException(ShortHostile, "error-text-secret"));
        };
        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var run = (await WorkflowSuite.Client(w).StartAsync(new SuiteWorkflow("hostile", 1),
            new WorkflowStartOptions { BusinessId = hostileBusiness, Attributes = new Dictionary<string, string> { ["note"] = DashHost.Hostile + Rtl } }, Ct)).RunId.Value;
        await WaitState(h, run, "needs_attention");

        // The operator signs in with a hostile display name and retries the failed step: the history names them.
        var browser = await SignInAsync(h, Users.Admin, display: DashHost.Hostile);
        var runUrl = $"/runwick/workflows/{run}";
        var steps = Items((await browser.LoadAsync(runUrl)).Page.Props(), "steps");
        var failed = steps.Single(s => s.GetProperty("name").GetString() == "charge");
        Assert.Equal(ShortHostile, failed.GetProperty("errorCode").GetString());
        var longStep = steps.Single(s => s.GetProperty("name").GetString() == longName);
        // The failure is beyond page one. The operator must be able to open
        // it directly, even on an initial visit with just one step loaded.
        var firstPage = (await browser.LoadAsync($"{runUrl}?limit=1")).Page.Props();
        Assert.Equal(longName, Assert.Single(Items(firstPage, "steps")).GetProperty("name").GetString());
        var review = firstPage.GetProperty("run").GetProperty("firstFailedStep");
        Assert.Equal(["attempts", "errorCode", "keyed", "name", "ordinal", "stepId"],
            review.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        foreach (var field in review.EnumerateObject())
        {
            Assert.Equal(failed.GetProperty(field.Name).GetRawText(), field.Value.GetRawText());
        }

        var failedUrl = $"{runUrl}/steps/{Uri.EscapeDataString(failed.GetProperty("stepId").GetString()!)}";
        var (revision, generation) = await Position(browser, runUrl);
        Assert.Equal(HttpStatusCode.SeeOther, (await browser.PostAsync($"{failedUrl}/retry", new { expectedRevision = revision, expectedGeneration = generation }, Guid.NewGuid()))
            .StatusCode);
        await WaitFor(h, run, d => d.Run.State == "needs_attention" && d.Run.Revision > revision, "failed again");

        foreach (var path in new[] { "/runwick/workflows", runUrl, failedUrl, $"{runUrl}/steps/{Uri.EscapeDataString(longStep.GetProperty("stepId").GetString()!)}",
                     "/runwick/audit", "/runwick/workflows/definitions", "/runwick/workflows/compare?name=test.suite" })
        {
            var (response, html, page) = await browser.LoadAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode}");
            Assert.DoesNotContain("<script>alert", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
            Assert.DoesNotContain("\u2028", html, StringComparison.Ordinal);
            Assert.Equal(2, html.Split("</script>").Length - 1); // only the entry script and the page script close
            Assert.Equal(DashHost.Hostile, page.Props().GetProperty("user").GetString());
            Assert.DoesNotContain("error-text-secret", html, StringComparison.Ordinal);
        }

        // The values come back unchanged in the props (what the client renders as text), in a full load and in a poll.
        var detail = (await browser.VisitJsonAsync(runUrl, Partial("WorkflowRun", "run,steps,history"))).Props();
        Assert.Equal(hostileBusiness, detail.GetProperty("run").GetProperty("businessId").GetString());
        Assert.Equal(DashHost.Hostile + Rtl, detail.GetProperty("run").GetProperty("attributes").GetProperty("note").GetString());
        Assert.Contains(Items(detail, "steps"), s => s.GetProperty("name").GetString() == longName);
        Assert.Equal(DashHost.Hostile, Items(detail, "history").Single().GetProperty("actorDisplay").GetString());
        var step = (await browser.VisitJsonAsync(failedUrl, Partial("WorkflowRun", "step"))).Props().GetProperty("step");
        Assert.All(step.GetProperty("attempts").EnumerateArray().Where(a => a.GetProperty("errorCode").ValueKind == JsonValueKind.String),
            a => Assert.Equal(ShortHostile, a.GetProperty("errorCode").GetString()));
        var lookup = await PlainAsync(browser, "/runwick/workflows:lookup", new { name = "test.suite", businessId = hostileBusiness });
        Assert.Equal(run, (await Browser.JsonAsync(lookup)).GetProperty("items")[0].GetProperty("runId").GetGuid());
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF18")]
    public async Task No_steps_a_thousand_steps_and_a_hundred_parallel_keys_stay_inside_the_page_budgets(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf18b"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        h.Scripts.Scripts["idle"] = async (_, wf, _) =>
        {
            await wf.SleepAsync("long", TimeSpan.FromDays(3)); // days of waiting, no step
            return "";
        };
        h.Scripts.Scripts["many"] = async (_, wf, _) =>
        {
            for (var i = 0; i < 1_000; i++)
            {
                var n = i;
                await wf.StepAsync($"s{n:D4}", () => Task.FromResult(n));
            }

            return "many";
        };
        h.Scripts.Scripts["fan"] = async (_, wf, _) =>
            (await Task.WhenAll(Enumerable.Range(0, 100).Select(i => wf.StepAsync("ship", () => Task.FromResult(i), key: $"parcel-{i}")))).Sum().ToString();
        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var client = WorkflowSuite.Client(w);
        var idle = (await client.StartAsync(new SuiteWorkflow("idle", 1), new WorkflowStartOptions { BusinessId = "idle" }, Ct)).RunId.Value;
        var many = (await client.StartAsync(new SuiteWorkflow("many", 2), new WorkflowStartOptions { BusinessId = "many" }, Ct)).RunId.Value;
        var fan = (await client.StartAsync(new SuiteWorkflow("fan", 3), new WorkflowStartOptions { BusinessId = "fan" }, Ct)).RunId.Value;
        await WaitState(h, idle, "waiting");
        await WaitState(h, many, "completed");
        await WaitState(h, fan, "completed");
        var admin = h.Browser(Users.Admin);

        // Every run page, whatever its shape, loads within the same bounds: at most the first 100 steps, and a bounded document.
        foreach (var run in new[] { idle, many, fan })
        {
            var url = $"/runwick/workflows/{run}";
            var (response, html, page) = await admin.LoadAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(html.Length < 256 * 1024, $"{run}: {html.Length} bytes");
            Assert.True(Items(page.Props(), "steps").Count <= 100);
            foreach (var only in new[] { "analysis", "history" })
            {
                var part = await admin.VisitAsync(url, Partial("WorkflowRun", only));
                Assert.Equal(HttpStatusCode.OK, part.StatusCode);
                Assert.True((await part.Content.ReadAsStringAsync(Ct)).Length < 1024 * 1024, $"{run} {only}");
            }
        }

        // No steps: an empty list without a next page, the long sleep shown with its due time, and the analysis still answers.
        var idleProps = (await admin.VisitJsonAsync($"/runwick/workflows/{idle}")).Props();
        Assert.Empty(Items(idleProps, "steps"));
        Assert.Equal(JsonValueKind.Null, idleProps.GetProperty("steps").GetProperty("next").ValueKind);
        var sleep = idleProps.GetProperty("run").GetProperty("openWaits").EnumerateArray().Single();
        Assert.Equal("sleep", sleep.GetProperty("kind").GetString());
        Assert.True(sleep.GetProperty("dueAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddDays(2));
        Assert.True((await admin.VisitJsonAsync($"/runwick/workflows/{idle}", Partial("WorkflowRun", "analysis"))).Props().GetProperty("analysis")
            .GetProperty("provisional").GetBoolean());

        // A thousand steps: 100 on the page, then pages of at most 200 (a larger limit is held to it) that add up to every step once.
        var manyUrl = $"/runwick/workflows/{many}";
        var first = (await admin.VisitJsonAsync(manyUrl)).Props().GetProperty("steps");
        Assert.Equal(100, first.GetProperty("items").GetArrayLength());
        var names = first.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToList();
        var next = first.GetProperty("next").GetString();
        while (next is not null)
        {
            var page = (await admin.VisitJsonAsync($"{manyUrl}?cursor={Uri.EscapeDataString(next)}&limit=1000", Partial("WorkflowRun", "steps"))).Props().GetProperty("steps");
            Assert.InRange(page.GetProperty("items").GetArrayLength(), 1, ManagementSession.MaxPageSize);
            names.AddRange(page.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("name").GetString()!));
            next = page.GetProperty("next").ValueKind == JsonValueKind.String ? page.GetProperty("next").GetString() : null;
        }

        Assert.Equal(Enumerable.Range(0, 1_000).Select(i => $"s{i:D4}"), names.Order(StringComparer.Ordinal)); // every step once, none twice
        Assert.Equal(1_000, (await admin.VisitJsonAsync(manyUrl)).Props().GetProperty("run").GetProperty("steps").GetInt32());

        // A hundred parallel keys: one row per key, no key in any prop, and the same recorded dependencies (one fan-out in the graph).
        var fanProps = (await admin.VisitJsonAsync($"/runwick/workflows/{fan}")).Props();
        var ships = Items(fanProps, "steps");
        Assert.Equal(100, ships.Count);
        Assert.All(ships, s => Assert.True(s.GetProperty("name").GetString() == "ship" && s.GetProperty("keyed").GetBoolean()));
        Assert.Equal(100, ships.Select(s => s.GetProperty("stepId").GetString()).Distinct().Count());
        Assert.Single(ships.Select(s => s.GetProperty("dependsOn").GetRawText()).Distinct());
        Assert.DoesNotContain("parcel-", fanProps.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF18")]
    public async Task The_run_view_shows_only_the_branch_each_run_took_before_while_parked_and_after_and_offers_no_graph_editing(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf18g"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        h.Scripts.Scripts["branch"] = async (input, wf, _) =>
        {
            var kindOf = await wf.StepAsync("classify", () => Task.FromResult(input.N % 2 == 0 ? "even" : "odd"));
            await wf.StepAsync(kindOf == "even" ? "ship-standard" : "ship-express", () => Task.FromResult(1));
            await wf.WaitForEventAsync<string>("go");
            await wf.StepAsync("finish", () => Task.FromResult(2));
            return kindOf;
        };
        var admin = h.Browser(Users.Admin);
        await admin.LoadAsync("/runwick/workflows");

        // Before execution: started from the dashboard with no worker running, the run is ready and shows no step at all.
        var started = await admin.PostAsync("/runwick/workflows:start", new { name = "test.suite", version = 1, input = new { script = "branch", n = 2 }, businessId = "even" },
            Guid.NewGuid());
        Assert.Equal(HttpStatusCode.SeeOther, started.StatusCode);
        var evenUrl = started.Headers.Location!.OriginalString;
        var even = Guid.Parse(evenUrl[(evenUrl.LastIndexOf('/') + 1)..]);
        Assert.Equal("ready", (await Detail(h, even)).Run.State);
        Assert.Empty(Items((await admin.VisitJsonAsync(evenUrl)).Props(), "steps"));

        // The set of steps shown (a step's place in the list follows the call order of the activation that saved it).
        static List<string> StepNames(JsonElement props) => [.. Items(props, "steps").Select(s => s.GetProperty("name").GetString()!).Order(StringComparer.Ordinal)];

        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var odd = (await WorkflowSuite.Client(w).StartAsync(new SuiteWorkflow("branch", 1), new WorkflowStartOptions { BusinessId = "odd" }, Ct)).RunId.Value;
        await WaitState(h, even, "waiting");
        await WaitState(h, odd, "waiting");
        var oddUrl = $"/runwick/workflows/{odd}";

        // Parked: each run shows the steps it ran, never the other branch nor the step after the wait.
        Assert.Equal(["classify", "ship-standard"], StepNames((await admin.VisitJsonAsync(evenUrl)).Props()));
        Assert.Equal(["classify", "ship-express"], StepNames((await admin.VisitJsonAsync(oddUrl)).Props()));

        // Completed: the finished run adds its last step, depending through the wait on the branch it took; the other run is unchanged.
        Assert.Equal(SignalDisposition.Accepted, (await WorkflowSuite.Client(w).SignalAsync(new WorkflowRunId(even), "go", "yes", "m-go")).Disposition);
        await WaitState(h, even, "completed");
        var done = Items((await admin.VisitJsonAsync(evenUrl)).Props(), "steps");
        Assert.Equal(["classify", "finish", "ship-standard"], done.Select(s => s.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        var standard = done.Single(s => s.GetProperty("name").GetString() == "ship-standard").GetProperty("stepId").GetString();
        Assert.Contains(standard, done.Single(s => s.GetProperty("name").GetString() == "finish").GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()));
        Assert.Equal(["classify", "ship-express"], StepNames((await admin.VisitJsonAsync(oddUrl)).Props()));

        // The definition view lists types and counts only: no step of either branch is inferred there, and it takes no edit.
        var definitions = await admin.VisitJsonAsync("/runwick/workflows/definitions");
        foreach (var step in new[] { "classify", "ship-standard", "ship-express", "finish" })
        {
            Assert.DoesNotContain(step, definitions.GetRawText(), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await admin.PostAsync("/runwick/workflows/definitions", new { name = "test.suite" }, Guid.NewGuid())).StatusCode);
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF18")]
    public async Task Many_generations_show_one_generation_per_list_and_a_step_page_keeps_the_older_ones_apart(StoreKind kind)
    {
        const int Reruns = 4;
        await using var f = await DriverFixture.StartAsync(Ns("dwf18n"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        h.Scripts.Scripts["gens"] = async (_, wf, _) =>
        {
            await wf.StepAsync("a", () => Task.FromResult(1));
            await wf.StepAsync("b", () => Task.FromResult(h.Scripts.Hit("b")));
            await wf.WaitForEventAsync<string>("go");
            return "";
        };
        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var run = (await WorkflowSuite.Client(w).StartAsync(new SuiteWorkflow("gens", 1), new WorkflowStartOptions { BusinessId = "gens" }, Ct)).RunId.Value;
        await WaitState(h, run, "waiting");
        var admin = h.Browser(Users.Admin);
        var runUrl = $"/runwick/workflows/{run}";
        await admin.LoadAsync(runUrl);

        string StepUrl(JsonElement props, string name) =>
            $"{runUrl}/steps/{Uri.EscapeDataString(Items(props, "steps").Single(s => s.GetProperty("name").GetString() == name).GetProperty("stepId").GetString()!)}";

        for (var g = 2; g <= Reruns + 1; g++)
        {
            var props = (await admin.VisitJsonAsync(runUrl)).Props();
            var head = props.GetProperty("run").GetProperty("run");
            var rerun = await admin.PostAsync($"{StepUrl(props, "b")}/rerun", new
            {
                expectedRevision = head.GetProperty("revision").GetInt64(), expectedGeneration = head.GetProperty("generation").GetInt32(), reason = "drill", acknowledge = true,
            }, Guid.NewGuid());
            Assert.True(rerun.StatusCode == HttpStatusCode.SeeOther, $"rerun {g}: {rerun.StatusCode} {await rerun.Content.ReadAsStringAsync(Ct)}");
            // The cut removes this step until the worker reaches it again.
            Assert.Equal(runUrl, rerun.Headers.Location?.OriginalString);
            var generation = g;
            await WaitFor(h, run, d => d.Run.Generation == generation && d.Run.State == "waiting", $"generation {generation} waiting");
        }

        // The list holds one row per step, all of the current generation (a inherited from the first); b ran once per generation.
        var now = (await admin.VisitJsonAsync(runUrl)).Props();
        var rows = Items(now, "steps").ToDictionary(s => s.GetProperty("name").GetString()!);
        Assert.Equal(["a", "b"], rows.Keys.Order(StringComparer.Ordinal));
        Assert.True(rows["a"].GetProperty("inherited").GetBoolean());
        Assert.Equal((Reruns + 1, false), (rows["b"].GetProperty("generation").GetInt32(), rows["b"].GetProperty("inherited").GetBoolean()));
        Assert.Equal(Reruns + 1, h.Scripts.Count("b"));

        // The step page shows the current generation's attempt and lists each replaced record with its own generation.
        var step = (await admin.VisitJsonAsync(StepUrl(now, "b"))).Props().GetProperty("step");
        Assert.Equal(Reruns + 1, step.GetProperty("step").GetProperty("generation").GetInt32());
        Assert.Equal(1, step.GetProperty("attempts").GetArrayLength());
        var superseded = step.GetProperty("superseded").EnumerateArray().Where(s => s.GetProperty("kind").GetString() == "step").Select(s => s.GetProperty("generation").GetInt32()).Order();
        Assert.Equal(Enumerable.Range(1, Reruns), superseded);

        // The history lists every rerun with the generation it left the run in (as with the resulting revision): 2 to 5.
        var history = Items((await admin.VisitJsonAsync(runUrl, Partial("WorkflowRun", "history"))).Props(), "history");
        Assert.Equal(Enumerable.Repeat("WorkflowRerun", Reruns), history.Select(i => i.GetProperty("operation").GetString()));
        Assert.Equal(Enumerable.Range(2, Reruns), history.Select(i => i.GetProperty("generation").GetInt32()).Order());
    }

    public static TheoryData<StoreKind, bool> UsageProfiles =>
        [.. StoreKinds.Selected.SelectMany(kind => new[] { (kind, false), (kind, true) })];

    [Theory]
    [MemberData(nameof(UsageProfiles))]
    [Trait("Case", "WF41")]
    public async Task From_the_version_comparison_to_the_slow_run_its_highlighted_path_and_its_failed_attempts_with_full_and_restricted_grants(
        StoreKind kind, bool recordUsage)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwf41"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        h.Scripts.Scripts["analysed"] = async (input, wf, _) =>
        {
            await wf.StepAsync("fast", () => Task.FromResult(1));
            // The first try of each run throws; the step retries at once and succeeds.
            await wf.StepAsync("flaky", () => h.Scripts.Hit("flaky:" + input.N) == 1 ? throw new InvalidOperationException("first try") : Task.FromResult(2));
            await wf.StepAsync("slow", async () =>
            {
                await Task.Delay(input.N == 10 ? 3_000 : 20);
                return 3;
            });
            return "ok";
        };
        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1, options: o => o.RecordResourceUsage = recordUsage);
        await w.StartAsync();
        var client = WorkflowSuite.Client(w);

        // Period A: five quick runs. Period B: four quick runs and one whose "slow" step takes 3 s. One at a time, so queueing adds nothing.
        var runs = new Dictionary<int, Guid>();
        var a = DateTimeOffset.UtcNow.AddSeconds(-1);
        DateTimeOffset b = default;
        for (var n = 1; n <= 10; n++)
        {
            if (n == 6)
            {
                await Task.Delay(50, Ct);
                b = DateTimeOffset.UtcNow;
                await Task.Delay(50, Ct);
            }

            runs[n] = (await client.StartAsync(new SuiteWorkflow("analysed", n), new WorkflowStartOptions { BusinessId = $"a-{n}" }, Ct)).RunId.Value;
            await WaitState(h, runs[n], "completed");
        }

        var end = DateTimeOffset.UtcNow.AddSeconds(1);
        h.Grants["wfviewer"] = [.. ManagementRoles.Viewer, new ManagementGrant(ManagementPermissions.WorkflowsRead)];
        foreach (var user in new[] { Users.Admin, "wfviewer" })
        {
            var browser = h.Browser(user);
            static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O"));
            await browser.LoadAsync("/runwick/workflows/compare");

            // The comparison: B is slower at p95, and each side counts its five runs.
            var comparison = (await browser.VisitJsonAsync($"/runwick/workflows/compare?name=test.suite&aVersion=1&aFrom={Iso(a)}&aTo={Iso(b)}&bVersion=1&bFrom={Iso(b)}&bTo={Iso(end)}"))
                .Props().GetProperty("comparison");
            Assert.Equal((5L, 5L), (comparison.GetProperty("a").GetProperty("runs").GetInt64(), comparison.GetProperty("b").GetProperty("runs").GetInt64()));
            Assert.True(comparison.GetProperty("b").GetProperty("durationP95Ms").GetDouble() >= 3_000, user);
            Assert.True(comparison.GetProperty("durationP95DeltaMs").GetDouble() > 0, user);

            // Its drill-down opens B's runs; the slowest of them by its own analysis is the 3 s run.
            var drill = string.Join('&', comparison.GetProperty("b").GetProperty("drillDown").EnumerateObject()
                .Where(p => p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                .Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText())}"));
            var listed = Items((await browser.VisitJsonAsync($"/runwick/workflows?{drill}")).Props(), "workflows").Select(r => r.GetProperty("runId").GetGuid()).ToList();
            Assert.Equal(Enumerable.Range(6, 5).Select(n => runs[n]).Order(), listed.Order());
            var analyses = new Dictionary<Guid, JsonElement>();
            foreach (var id in listed)
            {
                analyses[id] = (await browser.VisitJsonAsync($"/runwick/workflows/{id}", Partial("WorkflowRun", "analysis"))).Props().GetProperty("analysis");
            }

            var slow = analyses.MaxBy(x => x.Value.GetProperty("elapsedMs").GetDouble()).Key;
            Assert.Equal(runs[10], slow);

            // The highlighted path: the longest delay is the "slow" step, and it names the step the waterfall, graph and table show.
            var runUrl = $"/runwick/workflows/{slow}";
            var steps = Items((await browser.VisitJsonAsync(runUrl)).Props(), "steps");
            var longest = analyses[slow].GetProperty("delays").EnumerateArray().MaxBy(d => d.GetProperty("ms").GetDouble());
            Assert.Equal("slow", longest.GetProperty("label").GetString());
            Assert.Equal(steps.Single(s => s.GetProperty("name").GetString() == "slow").GetProperty("stepId").GetString(), longest.GetProperty("recordId").GetString());
            Assert.Contains(analyses[slow].GetProperty("criticalPath").EnumerateArray(), d => d.GetProperty("recordId").GetString() == longest.GetProperty("recordId").GetString());

            // The failed attempt: the flaky step shows two tries, the first not successful, on its own page.
            var flaky = steps.Single(s => s.GetProperty("name").GetString() == "flaky");
            Assert.Equal(2, flaky.GetProperty("attempts").GetInt32());
            var stepId = flaky.GetProperty("stepId").GetString()!;
            var attempts = (await browser.VisitJsonAsync($"{runUrl}/steps/{Uri.EscapeDataString(stepId)}")).Props()
                .GetProperty("step").GetProperty("attempts").EnumerateArray().ToList();
            Assert.Equal(2, attempts.Count);
            Assert.NotEqual("succeeded", attempts[0].GetProperty("outcome").GetString());
            Assert.Equal("succeeded", attempts[1].GetProperty("outcome").GetString());
            var stored = await Session(h).GetWorkflowStepAsync(Admin, slow, stepId, Ct);
            for (var i = 0; i < attempts.Count; i++)
            {
                var usage = stored.Attempts[i].Usage;
                Assert.Equal(recordUsage, usage is not null);
                var present = attempts[i].TryGetProperty("usage", out var panel) && panel.ValueKind != JsonValueKind.Null;
                Assert.Equal(recordUsage, present);
                if (usage is not null)
                {
                    Assert.Equal(usage.ProcessCpuMicroseconds, panel.GetProperty("processCpuMicroseconds").GetInt64());
                    Assert.Equal(usage.ProcessAllocatedBytes, panel.GetProperty("processAllocatedBytes").GetInt64());
                    Assert.Equal(usage.WorkingSetPeakBytes, panel.GetProperty("workingSetPeakBytes").GetInt64());
                    Assert.Equal(usage.OverlappingAttempts, panel.GetProperty("overlappingAttempts").GetInt32());
                }
            }
        }
    }
}
