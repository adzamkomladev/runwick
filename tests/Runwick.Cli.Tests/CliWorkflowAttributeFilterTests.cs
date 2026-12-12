using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;

namespace Runwick.Cli.Tests;

/// <summary>
/// WF44 through the CLI: <c>workflows list|stats|compare --attr name=value</c> (once or twice) on every store, sent as the routes'
/// POST forms so no attribute value reaches a URL, for a caller who reads the queue and one scoped to another queue.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class CliWorkflowAttributeFilterTests
{
    const string Elsewhere = "elsewhere";

    /// <summary>A request's path and query without the cursor's value: a sealed cursor is random text that may contain any letters.</summary>
    static string WithoutCursor(string path) => System.Text.RegularExpressions.Regex.Replace(path, "cursor=[^&]*", "cursor=");

    static void Ok(CliRun r) => Assert.True(r.Exit == 0, $"exit {r.Exit}\n{r.Out}\n{r.Error}");

    static Guid[] Ids(CliRun r) => [.. r.Result!["items"]!.AsArray().Select(i => Guid.Parse(i!["runId"]!.GetValue<string>())).Order()];

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF44")]
    public async Task List_stats_and_compare_filter_by_one_and_two_attr_options_in_the_body_over_the_callers_queues(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync("wfcliattr_" + Guid.NewGuid().ToString("N")[..8], kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<CliWorkflow, CliWorkflowHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        h.Grants[Elsewhere] = [new ManagementGrant(ManagementPermissions.WorkflowsRead, new HashSet<string>(StringComparer.Ordinal) { "elsewhere-queue" })];
        await h.SaveContextAsync(CliHost.Scoped);
        await h.SaveContextAsync(Elsewhere);
        await h.SaveContextAsync(CliHost.Admin); // the current context again

        var session = h.App.Services.GetRequiredService<IManagementSession>();
        var admin = new ManagementCaller(new ManagementActor("seed", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        var ct = TestContext.Current.CancellationToken;
        async Task<Guid> Start(string tenant, string region)
        {
            var run = (await session.StartWorkflowAsync(admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.cli", JsonNode.Parse("""{"order":"1"}"""),
                Attributes: new Dictionary<string, string> { ["tenant"] = tenant, ["region"] = region }), ct)).RunId;
            await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(admin, run, ct).GetAwaiter().GetResult().Run.State == "waiting", TimeSpan.FromSeconds(120),
                "run waiting");
            return run;
        }

        var eu = await Start("acme-tenant", "eu-region");
        var us = await Start("acme-tenant", "us-region");
        await Start("other-tenant", "eu-region");
        string[] one = ["--attr", "tenant=acme-tenant"];
        string[] two = ["--attr", "tenant=acme-tenant", "--attr", "region=eu-region"];
        h.Fault = _ => { }; // records every request's path and query

        foreach (var (context, oneRuns, twoRuns) in new (string, Guid[], Guid[])[] { (CliHost.Admin, [eu, us], [eu]), (CliHost.Scoped, [eu, us], [eu]), (Elsewhere, [], []) })
        {
            foreach (var (filter, runs) in new[] { (one, oneRuns), (two, twoRuns) })
            {
                var list = await h.RunAsync(["--agent", "--context", context, "workflows", "list", .. filter]);
                Ok(list);
                Assert.Equal(runs.Order(), Ids(list));
                Assert.Contains(h.LastFault!.Paths, p => p.Contains("/workflows:list", StringComparison.Ordinal));
                var stats = await h.RunAsync(["--agent", "--context", context, "workflows", "stats", .. filter]);
                Ok(stats);
                Assert.Equal(runs.Length, stats.Result!["total"]!.GetValue<long>());
                var compare = await h.RunAsync(["--agent", "--context", context, "workflows", "compare", "--name", "test.cli", "--a-version", "1", "--b-version", "1",
                    .. filter]);
                Ok(compare);
                Assert.Equal((runs.Length, runs.Length), (compare.Result!["a"]!["runs"]!.GetValue<long>(), compare.Result["b"]!["runs"]!.GetValue<long>()));
                Assert.All(h.LastFault!.Paths, p => Assert.DoesNotContain("acme-tenant", WithoutCursor(p), StringComparison.Ordinal));
            }
        }

        // Paging: one run per page, the cursor in the query and the filter in every page's body.
        var first = await h.AgentAsync(["workflows", "list", "--limit", "1", .. one]);
        Ok(first);
        var next = first.Result!["next"]!.GetValue<string>();
        var second = await h.AgentAsync(["workflows", "list", "--limit", "1", "--cursor", next, .. one]);
        Ok(second);
        Assert.Equal(new[] { eu, us }.Order(), Ids(first).Concat(Ids(second)).Order());
        Assert.All(h.LastFault!.Paths, p => Assert.DoesNotContain("acme-tenant", WithoutCursor(p), StringComparison.Ordinal));

        // Without --attr the GET routes still answer with every run.
        var all = await h.AgentAsync("workflows", "stats");
        Ok(all);
        Assert.Equal(3, all.Result!["total"]!.GetValue<long>());

        // Usage errors before anything is sent; an oversized value is the server's invalid_request.
        string[][] usage = [["--attr", "a=1", "--attr", "b=2", "--attr", "c=3"], ["--attr", "no-equals"], ["--attr", "a=1", "--attr", "a=2"]];
        foreach (var bad in usage)
        {
            var refused = await h.AgentAsync(["workflows", "list", .. bad]);
            Assert.Equal(2, refused.Exit);
        }

        var tooLong = await h.AgentAsync("workflows", "stats", "--attr", "tenant=" + new string('v', 257));
        Assert.Equal("invalid_request", tooLong.Code);
    }
}
