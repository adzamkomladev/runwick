using System.Net;
using System.Text.Json.Nodes;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using P = Runwick.Management.ManagementPermissions;

namespace Runwick.AspNetCore.Tests;

/// <summary>
/// WF44 over HTTP: list, stats and compare filtered by one and by two attributes through their POST forms (the filter in the body,
/// never the URL), on every store, for a caller who reads every queue and for callers scoped to one queue or to none.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowAttributeFilterApiTests
{
    static async Task WaitState(MgmtHost h, Guid run, string state) => await WorkerHost.WaitUntil(() =>
        h.GetAsync($"workflows/{run}", Users.Admin).GetAwaiter().GetResult().Body?["run"]?["state"]?.GetValue<string>() == state, ApiWorld.Long,
        $"run {run} {state}");

    static async Task<Guid> Start(MgmtHost h, string business, string tenant, string region)
    {
        var started = await h.PostAsync("workflows:start", Users.Admin, new
        {
            commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "1" }, businessId = business,
            attributes = new Dictionary<string, string> { ["tenant"] = tenant, ["region"] = region },
        });
        Assert.Equal(HttpStatusCode.Created, started.Status);
        var run = Guid.Parse(started.Body!["runId"]!.GetValue<string>());
        await WaitState(h, run, "waiting");
        return run;
    }

    static Guid[] Ids(JsonNode? page) => [.. page!["items"]!.AsArray().Select(i => Guid.Parse(i!["runId"]!.GetValue<string>())).Order()];

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF44")]
    [Trait("Case", "WF14")]
    public async Task List_stats_and_compare_posts_filter_by_one_and_two_attributes_over_the_callers_queues(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfattrapi");
        var a1 = await Start(w.A, "attr-a1", "t1", "eu");
        var a2 = await Start(w.A, "attr-a2", "t1", "us");
        var b1 = await Start(w.B!, "attr-b1", "t1", "eu");
        w.A.Grants["read-default"] = [new ManagementGrant(P.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { "default" })];
        w.A.Grants["read-b"] = [new ManagementGrant(P.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { ApiWorld.BQueue })];
        w.A.Grants["jobs-only"] = [.. P.All.Where(p => p.StartsWith("Jobs.", StringComparison.Ordinal)).Select(p => new ManagementGrant(p))];
        var one = new { attributes = new Dictionary<string, string> { ["tenant"] = "t1" } };
        var two = new { attributes = new Dictionary<string, string> { ["tenant"] = "t1", ["region"] = "eu" } };

        (string Who, Guid[] One, Guid[] Two)[] cases = [(Users.Admin, [a1, a2, b1], [a1, b1]), ("read-default", [a1, a2], [a1]), ("read-b", [b1], [b1])];
        foreach (var (who, oneRuns, twoRuns) in cases)
        {
            foreach (var (body, runs) in new[] { ((object)one, oneRuns), (two, twoRuns) })
            {
                var list = await w.A.PostAsync("workflows:list", who, body);
                Assert.Equal(HttpStatusCode.OK, list.Status);
                Assert.Equal(runs.Order(), Ids(list.Body));
                var stats = await w.A.PostAsync("workflows:stats", who, body);
                Assert.Equal(HttpStatusCode.OK, stats.Status);
                Assert.Equal(runs.Length, stats.Body!["total"]!.GetValue<long>());
                Assert.Null(stats.Body["overdue"]?.GetValue<long?>());
                var compare = await w.A.PostAsync("workflows:compare?name=test.api&aVersion=1&bVersion=1", who, body);
                Assert.Equal(HttpStatusCode.OK, compare.Status);
                Assert.Equal((runs.Length, runs.Length), (compare.Body!["a"]!["runs"]!.GetValue<long>(), compare.Body["b"]!["runs"]!.GetValue<long>()));
            }
        }

        // The filter combines with the query's other filters, and pages through a sealed cursor in the query string.
        Assert.Equal([b1], Ids((await w.A.PostAsync("workflows:list?queue=" + ApiWorld.BQueue, Users.Admin, two)).Body));
        var seen = new List<Guid>();
        string? cursor = null;
        string? firstCursor = null;
        do
        {
            var page = await w.A.PostAsync("workflows:list?limit=1" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), Users.Admin, one);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            seen.AddRange(Ids(page.Body));
            cursor = page.Body!["next"]?.GetValue<string>();
            firstCursor ??= cursor;
        }
        while (cursor is not null);
        Assert.Equal(new[] { a1, a2, b1 }.Order(), seen.Order());

        // The cursor is sealed to the filter in the body (as a hash, never the values): under another filter it is refused.
        var moved = await w.A.PostAsync("workflows:list?limit=1&cursor=" + Uri.EscapeDataString(firstCursor!), Users.Admin, two);
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_cursor"), (moved.Status, moved.Body!["code"]!.GetValue<string>()));

        // The GET routes are unchanged: no filter, every run (the world's own two included).
        Assert.Equal(5, (await w.A.GetAsync("workflows/stats", Users.Admin)).Body!["total"]!.GetValue<long>());

        // Refusals: no Workflows.Read is 403; three pairs or an oversized value is 400 invalid_request, never a cut-short answer.
        foreach (var route in new[] { "workflows:list", "workflows:stats", "workflows:compare?name=test.api" })
        {
            var denied = await w.A.PostAsync(route, "jobs-only", one);
            Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
            foreach (var bad in new[]
            {
                new Dictionary<string, string> { ["tenant"] = "t1", ["region"] = "eu", ["tier"] = "gold" },
                new Dictionary<string, string> { ["tenant"] = new string('v', 257) },
            })
            {
                var refused = await w.A.PostAsync(route, Users.Admin, new { attributes = bad });
                Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), (refused.Status, refused.Body!["code"]!.GetValue<string>()));
            }
        }
    }
}
