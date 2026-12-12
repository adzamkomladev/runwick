using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Cli.Tests;

/// <summary>WF44 through the CLI: <c>workflows lookup --filter -</c> with an attributes body (the CLI has no attribute filter on list, stats or compare either).</summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class CliWorkflowAttributeLookupTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF44")]
    public async Task Lookup_filter_with_attributes_finds_the_runs_by_one_or_two_attributes(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync("wfcliattr_" + Guid.NewGuid().ToString("N")[..8], kind);
        var scripts = new SuiteScripts();
        scripts.Scripts["hold"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = WorkflowSuite.Host(f, scripts);
        await w.StartAsync();
        var client = WorkflowSuite.Client(w);
        async Task<string> Start(string business, params (string, string)[] attributes) => (await client.StartAsync(new SuiteWorkflow("hold"),
            new WorkflowStartOptions { BusinessId = business, Attributes = attributes.ToDictionary(a => a.Item1, a => a.Item2) }, Ct)).RunId.Value.ToString();

        var r1 = await Start("r1", ("tenant", "acme"), ("region", "eu"));
        var r2 = await Start("r2", ("tenant", "acme"), ("region", "us"));
        await Start("r3", ("tenant", "other"), ("region", "eu"));

        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<CliWorkflow, CliWorkflowHandler>());
        async Task<string[]> Find(string filter)
        {
            var run = await h.RunAsync(["--agent", "workflows", "lookup", "--filter", "-"], stdin: filter);
            Assert.True(run.Exit == 0, $"exit {run.Exit}\n{run.Out}\n{run.Error}");
            return [.. run.Lines.Where(l => l["stream"]?.GetValue<string>() == "item").Select(l => l["result"]!["runId"]!.GetValue<string>()).Order(StringComparer.Ordinal)];
        }

        Assert.Equal(new[] { r1, r2 }.Order(StringComparer.Ordinal), await Find("""{"attributes":{"tenant":"acme"}}"""));
        Assert.Equal([r1], await Find("""{"attributes":{"tenant":"acme","region":"eu"}}"""));
        Assert.Empty(await Find("""{"attributes":{"tenant":"acme","region":"asia"}}"""));
        await h.SaveContextAsync(CliHost.Scoped); // the runs are on the scoped user's queue
        Assert.Equal(2, (await Find("""{"attributes":{"tenant":"acme"}}""")).Length);
    }
}
