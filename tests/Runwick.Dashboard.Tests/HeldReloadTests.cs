using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Inertia.Net;
using Inertia.Net.Testing;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Workflows;
using static Runwick.Dashboard.Tests.Support;

namespace Runwick.Dashboard.Tests;

public sealed class HeldReloadTests
{
    [Fact]
    public async Task Bulk_command_pages_force_encrypted_history_and_bypass_held_props_even_if_mount_defaults_change()
    {
        await using var fixture = await DriverFixture.StartAsync(Ns("privatebulk"), StoreKind.Sqlite);
        await using var host = await DashHost.StartAsync(fixture, services: b =>
            b.Services.PostConfigure<InertiaOptions>(DashboardMount.InertiaName("default"), o => o.EncryptHistory = false));
        var browser = host.Browser(Users.Admin);
        await browser.LoadAsync("/runwick/runs");
        var ct = TestContext.Current.CancellationToken;
        using var visit = await browser.VisitAsync("/runwick/runs", r => r.Headers.Add(InertiaHeaders.HeldProps, "none"));
        await visit.AssertInertiaAsync(p => p.Component("Runs").NoStore().EncryptsHistory(false), ct);
        Assert.True(visit.Headers.Contains(InertiaHeaders.PropTags));

        var item = new { jobId = Guid.NewGuid(), commandId = Guid.NewGuid(), expectedGeneration = 1, expectedRevision = 1 };
        using var response = await browser.PostAsync("/runwick/runs:cancel", new { items = new[] { item } },
            configure: r => r.Headers.Add(InertiaHeaders.HeldProps, "none"));
        await response.AssertInertiaAsync(p => p.Component("Runs").NoStore().EncryptsHistory(), ct);
        Assert.True(response.Headers.CacheControl!.Private);
        Assert.False(response.Headers.Contains(InertiaHeaders.PropTags));
    }

    [Fact]
    public async Task Changed_workflow_rows_round_trip_through_the_adapter_and_become_the_next_poll_base()
    {
        await using var fixture = await DriverFixture.StartAsync(Ns("heldrows"), StoreKind.Sqlite);
        await using var host = await DashHost.StartAsync(fixture, workflows: true);
        var workflows = host.App.Services.GetRequiredService<IWorkflowClient>();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 16; i++)
        {
            await workflows.StartAsync(new SuiteWorkflow("order", i), new WorkflowStartOptions { BusinessId = $"order-{i}" }, ct);
        }

        using var client = host.Browser().Client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Users.Admin}:pw-{Users.Admin}")));
        const string Url = "/runwick/workflows?limit=20";
        using var response = await client.GetAsync(Url, ct);
        var page = await response.AssertInertiaAsync(p => p.NoStore().EncryptsHistory(), ct);
        // A reset that excludes the separate row prop must still receive a complete list.
        var reset = await page.AssertReloadAsync(client, only: ["workflowRows", "types"], reset: ["workflows"],
            except: ["workflowRows", "types"], cancellationToken: ct);
        Assert.False(reset.HasProp("workflowRows"));
        Assert.False(reset.HasProp("types"));
        Assert.Equal(16, Assert.IsType<JsonArray>(reset.Props["workflows"]?["items"]).Count);

        string[] fields = ["workflows", "workflowRows"];
        var first = await page.ReloadHeldAsync(client, fields);
        Assert.Equal(16, first.Restored.Props["workflowRows"]!.AsArray().Count);

        var unchanged = await first.Restored.ReloadHeldAsync(client, fields);
        Assert.False(unchanged.Wire.HasProp("workflowRows"));
        Assert.True(JsonNode.DeepEquals(first.Restored.Props["workflowRows"], unchanged.Restored.Props["workflowRows"]));

        await workflows.StartAsync(new SuiteWorkflow("order", 16), new WorkflowStartOptions { BusinessId = "order-16" }, ct);
        var changed = await unchanged.Restored.ReloadHeldAsync(client, fields);
        Assert.Single(changed.Wire.Props["workflowRows"]!["rows"]!.AsArray());
        using var fullResponse = await client.GetAsync(Url, ct);
        var full = await InertiaPage.ParseAsync(fullResponse, ct);
        Assert.True(JsonNode.DeepEquals(full.Props["workflows"]!["items"], changed.Restored.Props["workflowRows"]));

        var next = await changed.Restored.ReloadHeldAsync(client, fields);
        Assert.False(next.Wire.HasProp("workflowRows"));
        Assert.Equal(17, next.Restored.Props["workflowRows"]!.AsArray().Count);

        var fresh = await full.ReloadHeldAsync(client, fields);
        Assert.True(changed.Wire.PageJsonBytes < fresh.Wire.PageJsonBytes);
        Assert.True(next.Wire.PageJsonBytes < changed.Wire.PageJsonBytes);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"17 workflows, page JSON bytes. Full {fresh.Wire.PageJsonBytes}, one new row {changed.Wire.PageJsonBytes}, unchanged {next.Wire.PageJsonBytes}.");
    }
}
