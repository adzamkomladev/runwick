using System.Net;
using System.Text.Json;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Workflows;
using static Runwick.Dashboard.Tests.Support;

namespace Runwick.Dashboard.Tests;

/// <summary>WF44 on the dashboard: <c>POST workflows:lookup</c> with attribute filters (the dashboard, like the API, has no attribute filter on list, stats or compare).</summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowAttributeLookupTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF44")]
    public async Task Lookup_by_one_or_two_attributes_answers_plain_json_for_a_caller_with_access_only(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync("wfdashattr_" + Guid.NewGuid().ToString("N")[..8], kind);
        await using var h = await DashHost.StartAsync(f, workflows: true);
        h.Scripts.Scripts["hold"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("go")).Value!;
        await using var w = WorkflowSuite.Host(f, h.Scripts);
        await w.StartAsync();
        var client = WorkflowSuite.Client(w);
        async Task<Guid> Start(string business, params (string, string)[] attributes) => (await client.StartAsync(new SuiteWorkflow("hold"),
            new WorkflowStartOptions { BusinessId = business, Attributes = attributes.ToDictionary(a => a.Item1, a => a.Item2) }, Ct)).RunId.Value;

        var r1 = await Start("r1", ("tenant", "acme"), ("region", "eu"));
        var r2 = await Start("r2", ("tenant", "acme"), ("region", "us"));
        await Start("r3", ("tenant", "other"), ("region", "eu"));

        static Task<HttpResponseMessage> Post(Browser b, object attributes) =>
            b.SendAsync(HttpMethod.Post, "/runwick/workflows:lookup", inertia: false,
                body: JsonSerializer.Serialize(new { attributes }, DashboardMount.Json), configure: r => r.Headers.Add("X-Runwick-Csrf", b.Csrf ?? "none"));
        async Task<List<Guid>> Find(string user, object attributes)
        {
            var b = h.Browser(user);
            await b.LoadAsync("/runwick/workflows");
            var r = await Post(b, attributes);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            return [.. JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("runId").GetGuid()).Order()];
        }

        Assert.Equal(new[] { r1, r2 }.Order(), await Find(Users.Admin, new { tenant = "acme" }));
        Assert.Equal([r1], await Find(Users.Admin, new { tenant = "acme", region = "eu" }));
        Assert.Empty(await Find(Users.Admin, new { tenant = "acme", region = "asia" }));
        Assert.Equal(new[] { r1, r2 }.Order(), await Find(Users.Scoped, new { tenant = "acme" })); // the runs are on the scoped user's queue

        // A user with no grants never gets a 200 with a run in it.
        var nobody = h.Browser(Users.Nobody);
        var denied = await Post(nobody, new { tenant = "acme" });
        Assert.NotEqual(HttpStatusCode.OK, denied.StatusCode);
        Assert.DoesNotContain(r1.ToString(), await denied.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }
}
