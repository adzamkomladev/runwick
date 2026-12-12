using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Workflows;
using static Runwick.AspNetCore.Tests.StandaloneHostTests;

namespace Runwick.AspNetCore.Tests;

/// <summary>The workflow routes of the management API (24 §17.5, 16 §5): status codes, stable codes, grants, audit and limits.</summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B5")]
public sealed class WorkflowApiTests
{
    static readonly TimeSpan Long = TimeSpan.FromSeconds(120);

    const string JobsUser = "jobs-only";

    // The management host runs no worker by default; this one runs the workflow's activations.
    static void Register(RunwickBuilder r) =>
        r.AddWorkflow<ApiWorkflow, ApiWorkflowHandler>().AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1)));

    static Task<long> Audits(DriverFixture f, string operation, Guid run) => f.CountAsync(
        "SELECT count(*) FROM runwick.management_audit WHERE operation = @o AND target_kind = 'workflow' AND target_id = @t", ("o", operation), ("t", run.ToString("D")));

    static async Task WaitState(MgmtHost h, Guid run, string state) => await WorkerHost.WaitUntil(() =>
        h.GetAsync($"workflows/{run}", Users.Admin).GetAwaiter().GetResult().Body?["run"]?["state"]?.GetValue<string>() == state, Long, $"run {run} {state}");

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF-API-01")]
    [Trait("Case", "WF14")]
    [Trait("Case", "WF15")]
    public async Task Workflow_routes_read_command_reveal_and_refuse_with_stable_codes(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfapi"), kind);
        await using var h = await MgmtHost.StartAsync(f, register: Register);
        Users.Seed(h);
        h.Grants[JobsUser] = [.. ManagementPermissions.All.Where(p => p.StartsWith("Jobs.", StringComparison.Ordinal)).Select(p => new ManagementGrant(p))];

        // Start: 201 then, for the same command ID, 200 with the same run; no-store on every answer.
        var command = Guid.CreateVersion7();
        var body = new { commandId = command, name = "test.api", input = new { order = "7" }, businessId = "order-7" };
        var created = await h.PostAsync("workflows:start", Users.Admin, body);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal("no-store, private", created.Response.Headers.CacheControl!.ToString());
        var run = Guid.Parse(created.Body!["runId"]!.GetValue<string>());
        var again = await h.PostAsync("workflows:start", Users.Admin, body);
        Assert.Equal((HttpStatusCode.OK, run.ToString()), (again.Status, again.Body!["runId"]!.GetValue<string>()));
        await WaitState(h, run, "waiting");

        // Reads.
        foreach (var path in new[] { "workflowtypes", "workflows?name=test.api", "workflows/stats", "workflows/compare?name=test.api", $"workflows/{run}/steps",
            $"workflows/{run}/history", $"workflows/{run}/analysis?baseline=true" })
        {
            var r = await h.GetAsync(path, Users.Admin);
            Assert.True(r.Status == HttpStatusCode.OK, path + " " + r.Status);
        }

        var detail = (await h.GetAsync($"workflows/{run}", Users.Admin)).Body!;
        Assert.DoesNotContain("ch-7", detail.ToJsonString(), StringComparison.Ordinal); // no business values outside a reveal
        var lookup = await h.PostAsync("workflows:lookup", Users.Admin, new { name = "test.api", businessId = "order-7" });
        Assert.Equal(run.ToString(), lookup.Body!["items"]![0]!["runId"]!.GetValue<string>());

        // Job grants never reach workflows (403); an unknown run is 404 with the workflow code.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync($"workflows/{run}", JobsUser)).Status);
        var missing = await h.GetAsync($"workflows/{Guid.NewGuid()}", Users.Admin);
        Assert.Equal((HttpStatusCode.NotFound, "workflow_not_found"), (missing.Status, missing.Body!["code"]!.GetValue<string>()));

        // Commands: a stale revision is 409 stale_revision; pause applies and writes one audit row.
        var revision = detail["run"]!["revision"]!.GetValue<long>();
        var generation = detail["run"]!["generation"]!.GetValue<int>();
        var stale = await h.PostAsync($"workflows/{run}/pause", Users.Admin, new { commandId = Guid.CreateVersion7(), expectedRevision = revision + 5, expectedGeneration = generation });
        Assert.Equal((HttpStatusCode.Conflict, "stale_revision"), (stale.Status, stale.Body!["code"]!.GetValue<string>()));
        var pause = await h.PostAsync($"workflows/{run}/pause", Users.Admin, new { commandId = Guid.CreateVersion7(), expectedRevision = revision, expectedGeneration = generation, reason = "ops" });
        Assert.True(pause.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, pause.Status.ToString());
        Assert.Equal(1, await Audits(f, "WorkflowPause", run));
        detail = (await h.GetAsync($"workflows/{run}", Users.Admin)).Body!;
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"workflows/{run}/resume", Users.Admin,
            new { commandId = Guid.CreateVersion7(), expectedRevision = detail["run"]!["revision"]!.GetValue<long>(), expectedGeneration = generation })).Status);

        // The activation job refuses the generic job controls (409 workflow_activation_job).
        var job = (await h.GetAsync("jobs?jobName=" + WorkflowActivation.Name, Users.Admin)).Body!["items"]![0]!;
        var retry = await h.PostAsync($"jobs/{job["jobId"]!.GetValue<string>()}/retry", Users.Admin, new
        {
            commandId = Guid.CreateVersion7(), expectedGeneration = job["generation"]!.GetValue<int>(), expectedRevision = job["revision"]!.GetValue<long>(),
        });
        Assert.Equal((HttpStatusCode.Conflict, "workflow_activation_job"), (retry.Status, retry.Body!["code"]!.GetValue<string>()));

        // Both signal routes carry the wait the sender saw: another address or a stale revision is 409 stale_wait and stores nothing.
        detail = (await h.GetAsync($"workflows/{run}", Users.Admin)).Body!;
        var waitId = detail["openWaits"]![0]!["waitId"]!.GetValue<string>();
        revision = detail["run"]!["revision"]!.GetValue<long>();
        var other = await h.PostAsync($"workflows/{run}/signal", Users.Admin,
            new { eventName = "approval", messageId = "m-0", payload = "no", correlationId = "other", waitId });
        Assert.Equal((HttpStatusCode.Conflict, "stale_wait"), (other.Status, other.Body!["code"]!.GetValue<string>()));
        var moved = await h.PostAsync("workflows:signal", Users.Admin,
            new { name = "test.api", businessId = "order-7", eventName = "approval", messageId = "m-0", payload = "no", waitId, expectedRevision = revision - 1 });
        Assert.Equal((HttpStatusCode.Conflict, "stale_wait"), (moved.Status, moved.Body!["code"]!.GetValue<string>()));
        Assert.Empty((await h.App.Services.GetRequiredService<IWorkflowStore>().ReadRunAsync(run, TestContext.Current.CancellationToken))!.Inbox);

        // Signal by business ID (202), then an audited reveal of the result.
        var signal = await h.PostAsync("workflows:signal", Users.Admin, new { name = "test.api", businessId = "order-7", eventName = "approval", messageId = "m-1", payload = "yes" });
        Assert.Equal(HttpStatusCode.Accepted, signal.Status);
        await WaitState(h, run, "completed");
        var reveal = await h.PostAsync($"workflows/{run}/payload:reveal", Users.Admin, new { target = "result", reason = "support" });
        Assert.Equal((HttpStatusCode.OK, "ch-7:yes"), (reveal.Status, reveal.Body!["value"]!.GetValue<string>()));
        Assert.Equal(1, await Audits(f, "RevealPayload", run));

        // A start body over the limit is 413 before any work.
        var big = await h.PostAsync("workflows:start", Users.Admin, new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = new string('x', 300_000) } });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.Status);
    }

    [Fact]
    [Trait("Case", "WF01")]
    public async Task Start_runs_only_registered_code_and_refuses_a_submitted_definition_or_an_unknown_name()
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfdef"));
        await using var h = await MgmtHost.StartAsync(f, register: Register);
        Users.Seed(h);
        var definition = new
        {
            steps = new object[] { new { name = "charge", run = "System.IO.File.Delete(\"/etc/passwd\")" }, new { name = "ship", code = "return 1;" } },
            handler = "Evil.Handler, Evil", assembly = Convert.ToBase64String("MZ"u8.ToArray()),
        };

        // A submitted definition is an unknown field of the strict start body (24 §17.3): 400 invalid_request under any name, a registered one
        // too, before the name is looked up; nothing is stored.
        foreach (var name in (string?[])["test.submitted", "test.api", null])
        {
            var refused = await h.PostAsync("workflows:start", Users.Admin, new { commandId = Guid.CreateVersion7(), name, definition, input = new { order = "1" } });
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), (refused.Status, refused.Body!["code"]!.GetValue<string>()));
        }

        var handler = await h.PostAsync("workflows:start", Users.Admin, new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "1" }, handler = "Evil.Handler, Evil" });
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), (handler.Status, handler.Body!["code"]!.GetValue<string>()));

        // A name no host registered, or no name at all, is refused and stores nothing.
        foreach (var name in (string?[])["test.submitted", null])
        {
            var refused = await h.PostAsync("workflows:start", Users.Admin, new { commandId = Guid.CreateVersion7(), name, input = new { order = "1" } });
            Assert.True(refused.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, refused.Status.ToString());
            Assert.Equal(RunwickErrorCodes.WorkflowNotRegistered, refused.Body!["code"]!.GetValue<string>());
        }

        // An unknown version of a registered name is refused the same way.
        var version = await h.PostAsync("workflows:start", Users.Admin, new { commandId = Guid.CreateVersion7(), name = "test.api", version = 9, input = new { order = "1" } });
        Assert.Equal(RunwickErrorCodes.WorkflowNotRegistered, version.Body!["code"]!.GetValue<string>());
        Assert.Equal(0, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs"));

        // The registered name alone starts the registered handler's run, with its own steps.
        var started = await h.PostAsync("workflows:start", Users.Admin,
            new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "8" }, businessId = "order-8" });
        Assert.Equal(HttpStatusCode.Created, started.Status);
        var run = Guid.Parse(started.Body!["runId"]!.GetValue<string>());
        await WaitState(h, run, "waiting");
        var steps = (await h.GetAsync($"workflows/{run}/steps", Users.Admin)).Body!["items"]!.AsArray();
        Assert.Equal(["charge"], steps.Select(s => s!["name"]!.GetValue<string>()));
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs"));
    }
}
