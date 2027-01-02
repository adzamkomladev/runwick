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

/// <summary>
/// WF44 on the dashboard: the list page's attribute filter (<c>POST /workflows:filter</c>) and the compare page's
/// (<c>POST /workflows:compare</c>), one and two attributes in the body on every store, for a caller who reads the queue and one
/// scoped to another queue.
/// </summary>
[Trait("Item", "WF-B8")]
public sealed class WorkflowAttributeFilterPageTests
{
    const string Elsewhere = "elsewhere";

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"), Users.All);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static Task<HttpResponseMessage> PlainAsync(Browser b, string url, object body) =>
        b.SendAsync(HttpMethod.Post, url, inertia: false, body: JsonSerializer.Serialize(body, Browser.RequestJson), configure: r => r.Headers.Add("X-Runwick-Csrf", b.Csrf!));

    static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync(Ct);
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{r.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    static Guid[] Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("runId").GetGuid()).Order()];

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF44")]
    public async Task The_list_and_compare_pages_filter_by_one_and_two_attributes_in_the_body_over_the_callers_queues(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("dwfattr"), kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        h.Grants[Elsewhere] = [new ManagementGrant(ManagementPermissions.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { "elsewhere-queue" })];
        h.Scripts.Scripts["order"] = async (_, wf, _) =>
        {
            await wf.StepAsync("charge", () => Task.FromResult("ch"));
            return (await wf.WaitForEventAsync<string>("approval")).Value!;
        };
        await using var w = WorkflowSuite.Host(f, h.Scripts, maxExecutions: 1);
        await w.StartAsync();
        var session = h.App.Services.GetRequiredService<IManagementSession>();
        async Task<Guid> Start(int n, string tenant, string region)
        {
            var run = (await WorkflowSuite.Client(w).StartAsync(new SuiteWorkflow("order", n), new WorkflowStartOptions
            {
                BusinessId = "attr-" + n, Attributes = new Dictionary<string, string> { ["tenant"] = tenant, ["region"] = region },
            }, Ct)).RunId.Value;
            await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(Admin, run, Ct).GetAwaiter().GetResult().Run.State == "waiting", WorkflowSuite.Long, "run waiting");
            return run;
        }

        var eu = await Start(1, "acme", "eu");
        var us = await Start(2, "acme", "us");
        await Start(3, "globex", "eu");
        var one = new Dictionary<string, string> { ["tenant"] = "acme" };
        var two = new Dictionary<string, string> { ["tenant"] = "acme", ["region"] = "eu" };

        (string User, Guid[] One, Guid[] Two)[] cases = [(Users.Admin, [eu, us], [eu]), (Users.Scoped, [eu, us], [eu]), (Elsewhere, [], [])];
        foreach (var (user, oneRuns, twoRuns) in cases)
        {
            var b = h.Browser(user);
            await b.LoadAsync("/runwick/workflows");
            foreach (var (attributes, runs) in new[] { (one, oneRuns), (two, twoRuns) })
            {
                var filtered = await Json(await PlainAsync(b, "/runwick/workflows:filter", new { attributes }));
                Assert.Equal(runs.Order(), Ids(filtered.GetProperty("workflows")));
                Assert.Equal(runs.Length, filtered.GetProperty("stats").GetProperty("total").GetInt64());
                Assert.Equal(runs.Length, filtered.GetProperty("matchingTotal").GetInt64());
                var compared = await Json(await PlainAsync(b, "/runwick/workflows:compare?name=test.suite&aVersion=1&bVersion=1", new { attributes }));
                Assert.Equal((runs.Length, runs.Length), (compared.GetProperty("a").GetProperty("runs").GetInt64(), compared.GetProperty("b").GetProperty("runs").GetInt64()));
            }
        }

        var admin = h.Browser(Users.Admin);
        await admin.LoadAsync("/runwick/workflows");

        // The two matching tenant runs are waiting. Neither needs attention.
        foreach (var filter in new[] { "state=needs_attention", "attentionCode=not_present" })
        {
            var empty = await Json(await PlainAsync(admin, "/runwick/workflows:filter?" + filter, new { attributes = one }));
            Assert.Empty(Ids(empty.GetProperty("workflows")));
            Assert.Equal(0, empty.GetProperty("matchingTotal").GetInt64());
        }

        foreach (var filter in new[] { "waitKind=event", "overdue=1" })
        {
            var limited = await Json(await PlainAsync(admin, "/runwick/workflows:filter?" + filter, new { attributes = one, limit = 1 }));
            Assert.Equal(JsonValueKind.Null, limited.GetProperty("matchingTotal").ValueKind);
        }

        // "Load more": one run per page, the cursor in the body with the filter.
        var first = (await Json(await PlainAsync(admin, "/runwick/workflows:filter", new { attributes = one, limit = 1 }))).GetProperty("workflows");
        var cursor = first.GetProperty("next").GetString();
        var second = (await Json(await PlainAsync(admin, "/runwick/workflows:filter", new { attributes = one, limit = 1, cursor }))).GetProperty("workflows");
        Assert.Equal(new[] { eu, us }.Order(), Ids(first).Concat(Ids(second)).Order());

        // The preset advances between requests. The browser echoes the exact
        // lower bound in the body with its private attribute cursor.
        const string relative = "/runwick/workflows:filter?range=15m&state=waiting&limit=1";
        var start = await Json(await PlainAsync(admin, relative, new { attributes = one }));
        var cursorFrom = start.GetProperty("cursorFrom").GetString();
        Assert.False(string.IsNullOrEmpty(cursorFrom));
        Assert.Equal(2, start.GetProperty("matchingTotal").GetInt64());
        var pageOne = start.GetProperty("workflows");
        cursor = pageOne.GetProperty("next").GetString();
        Assert.False(string.IsNullOrEmpty(cursor));
        var next = await Json(await PlainAsync(admin, relative, new { attributes = one, cursor, cursorFrom }));
        Assert.Equal(cursorFrom, next.GetProperty("cursorFrom").GetString());
        Assert.Equal(new[] { eu, us }.Order(), Ids(pageOne).Concat(Ids(next.GetProperty("workflows"))).Order());

        // Refusals: a job role without Workflows.Read is 403 on both routes, as on every workflow POST (24 §18.1); three pairs is 400
        // invalid_request, never a cut-short answer. (A caller with no grant at all is refused by the mount before any route.)
        var viewer = h.Browser(Users.Viewer);
        await viewer.LoadAsync("/runwick/overview");
        Assert.Equal(HttpStatusCode.Forbidden, (await PlainAsync(viewer, "/runwick/workflows:filter", new { attributes = one })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PlainAsync(viewer, "/runwick/workflows:compare?name=test.suite", new { attributes = one })).StatusCode);
        var three = new Dictionary<string, string> { ["tenant"] = "acme", ["region"] = "eu", ["tier"] = "gold" };
        foreach (var url in new[] { "/runwick/workflows:filter", "/runwick/workflows:compare?name=test.suite" })
        {
            var refused = await PlainAsync(admin, url, new { attributes = three });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("invalid_request", JsonDocument.Parse(await refused.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("code").GetString());
        }

        // The list page's props never carry an attribute value (the filter lives in the client's state and the POST body).
        var page = await admin.VisitJsonAsync("/runwick/workflows");
        Assert.DoesNotContain("acme", page.GetRawText(), StringComparison.Ordinal);
    }
}
