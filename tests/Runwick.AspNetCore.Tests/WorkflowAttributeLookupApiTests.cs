using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.AspNetCore.Tests;

/// <summary>
/// WF44 over HTTP: <c>POST workflows:lookup</c> with attribute filters. The product has no attribute filter on list, stats or compare (24 §14.4
/// offers attributes on lookup only), so lookup is the one surface to prove here: one attribute, two, none matching, and a caller without access.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowAttributeLookupApiTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF44")]
    public async Task Lookup_by_one_or_two_attributes_finds_the_matching_runs_for_an_authorized_caller_only(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync("wfattr_" + Guid.NewGuid().ToString("N")[..8], kind);
        await using var h = await MgmtHost.StartAsync(f, register: r => r.AddWorkflow<ApiWorkflow, ApiWorkflowHandler>());
        Users.Seed(h);
        async Task<Guid> Start(string business, object attributes)
        {
            var r = await h.PostAsync("workflows:start", Users.Admin,
                new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = business }, businessId = business, attributes });
            Assert.Equal(HttpStatusCode.Created, r.Status);
            return Guid.Parse(r.Body!["runId"]!.GetValue<string>());
        }

        var r1 = await Start("r1", new { tenant = "acme", region = "eu" });
        var r2 = await Start("r2", new { tenant = "acme", region = "us" });
        var r3 = await Start("r3", new { tenant = "other", region = "eu" });

        async Task<List<Guid>> Find(string user, object attributes)
        {
            var r = await h.PostAsync("workflows:lookup", user, new { attributes });
            Assert.Equal(HttpStatusCode.OK, r.Status);
            return [.. r.Body!["items"]!.AsArray().Select(i => Guid.Parse(i!["runId"]!.GetValue<string>())).Order()];
        }

        Assert.Equal(new[] { r1, r2 }.Order(), await Find(Users.Admin, new { tenant = "acme" }));
        Assert.Equal([r1], await Find(Users.Admin, new { tenant = "acme", region = "eu" }));
        Assert.Equal(new[] { r1, r3 }.Order(), await Find(Users.Admin, new { region = "eu" }));
        Assert.Empty(await Find(Users.Admin, new { tenant = "acme", region = "asia" }));
        Assert.Equal(new[] { r1, r2 }.Order(), await Find(Users.Scoped, new { tenant = "acme" })); // the runs are on the scoped user's queue

        // A caller with no workflow grant is refused, and the body names no run.
        var denied = await h.PostAsync("workflows:lookup", Users.Nobody, new { attributes = new { tenant = "acme" } });
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.DoesNotContain(r1.ToString(), denied.Body?.ToJsonString() ?? "", StringComparison.Ordinal);
    }
}
