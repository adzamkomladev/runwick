using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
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

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_baseline_analysis_over_http(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbaseline"), kind);
        await using var h = await MgmtHost.StartAsync(f);
        Users.Seed(h);
        await WorkflowAnalysisTestsBase.CheckBaselineAsync(f, async run =>
        {
            var response = await h.GetAsync($"workflows/{run}/analysis?baseline=true", Users.Admin);
            Assert.Equal(HttpStatusCode.OK, response.Status);
            return response.Body!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_version_comparison_over_http(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfversion"), kind);
        await using var h = await MgmtHost.StartAsync(f);
        Users.Seed(h);
        await WorkflowAnalysisTestsBase.CheckVersionsAsync(f, async () =>
        {
            var response = await h.GetAsync("workflows/compare?name=test.analysis&aVersion=1&bVersion=2", Users.Admin);
            Assert.Equal(HttpStatusCode.OK, response.Status);
            return response.Body!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_period_comparison_over_http(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfperiod"), kind);
        await using var h = await MgmtHost.StartAsync(f);
        Users.Seed(h);
        await WorkflowAnalysisTestsBase.CheckPeriodsAsync(f, async (a, b, c, d) =>
        {
            var response = await h.GetAsync($"workflows/compare?name=test.analysis&aFrom={a}&aTo={b}&bFrom={c}&bTo={d}", Users.Admin);
            Assert.Equal(HttpStatusCode.OK, response.Status);
            return response.Body!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF38")]
    public async Task Workflow_group_progress_over_http(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfprogress"), kind);
        await using var h = await MgmtHost.StartAsync(f, register: r => r.AddWorkflow<RepairWorkflow, RepairHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        Users.Seed(h);
        var caller = new ManagementCaller(new ManagementActor("seed", null, "test"), Users.All);
        await WorkflowBranchScenario.GroupAsync(h.App.Services.GetRequiredService<IManagementSession>(), caller, async run =>
        {
            var response = await h.GetAsync($"workflows/{run}", Users.Admin);
            Assert.Equal(HttpStatusCode.OK, response.Status);
            return response.Body!;
        }, async (run, reason) =>
        {
            var response = await h.PostAsync($"workflows/{run}/payload:reveal", Users.Admin, new { target = "result", reason });
            Assert.Equal(HttpStatusCode.OK, response.Status);
            Assert.True(response.Response.Headers.CacheControl?.NoStore);
            Assert.True(response.Response.Headers.CacheControl?.Private);
            return response.Body!;
        }, async (run, message, duplicate) =>
        {
            var response = await h.PostAsync($"workflows/{run}/signal", Users.Admin, message);
            Assert.Equal(duplicate ? HttpStatusCode.OK : HttpStatusCode.Accepted, response.Status);
            Assert.Equal(duplicate ? "duplicate" : "accepted", (string?)response.Body!["disposition"]);
            Assert.Equal(message.MessageId, (string?)response.Body["messageId"]);
        }, async (request, replay) =>
        {
            var response = await h.PostAsync("workflows:start", Users.Admin, request);
            Assert.Equal(replay ? HttpStatusCode.OK : HttpStatusCode.Created, response.Status);
            Assert.Equal(replay ? "reused" : "created", (string?)response.Body!["disposition"]);
            Assert.Equal(request.CommandId.ToString(), (string?)response.Body["commandId"]);
            return Guid.Parse(response.Body["runId"]!.GetValue<string>());
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF16")]
    [Trait("Case", "WF28")]
    [Trait("Case", "WF34")]
    public async Task Workflow_repair_replays_and_audits_each_action_over_http(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfrepair"), kind);
        await using var h = await MgmtHost.StartAsync(f, register: r => r.AddWorkflow<RepairWorkflow, RepairHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        Users.Seed(h);
        var caller = new ManagementCaller(new ManagementActor("seed", null, "test"), Users.All);
        await WorkflowBranchScenario.RepairAsync(f, h.App.Services.GetRequiredService<IManagementSession>(), caller,
            async (run, action, cmd, replay) =>
            {
                var path = cmd.StepId is null ? $"workflows/{run}" : $"workflows/{run}/steps/{Uri.EscapeDataString(cmd.StepId)}";
                var response = await h.PostAsync($"{path}/{action}", Users.Admin, new
                {
                    cmd.CommandId, cmd.ExpectedRevision, cmd.ExpectedGeneration, cmd.Reason, cmd.WaitId, cmd.Value, cmd.Steps, cmd.Acknowledge,
                });
                Assert.True(response.Status == HttpStatusCode.OK, response.Body?.ToString());
                Assert.Equal(replay, response.Body!["replayed"]!.GetValue<bool>());
            });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF35")]
    public async Task Named_stop_is_a_single_pause_and_never_partly_applies_a_bulk_request(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfnamed"), kind);
        await using var h = await MgmtHost.StartAsync(f, register: Register);
        Users.Seed(h);
        var start = await h.PostAsync("workflows:start", Users.Admin, new
        {
            commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "7" }, businessId = "named-stop",
        });
        var run = Guid.Parse(start.Body!["runId"]!.GetValue<string>());
        await WaitState(h, run, "waiting");
        var before = (await h.GetAsync($"workflows/{run}", Users.Admin)).Body!["run"]!;
        var expectedRevision = before["revision"]!.GetValue<long>();
        var pause = new { runId = run, action = "pause", commandId = Guid.CreateVersion7(), expectedRevision };
        var typo = await h.PostAsync($"workflows/{run}/pause", Users.Admin, new { pause.commandId, expectedRevision, stop_before = "ship" });
        Assert.Equal(HttpStatusCode.BadRequest, typo.Status);
        Assert.Equal("invalid_request", (string?)typo.Body!["code"]);
        var targeted = new { runId = Guid.NewGuid(), action = "pause", commandId = Guid.CreateVersion7(), expectedRevision, StopBefore = "ship" };
        var preview = await h.PostAsync("workflows:preview", Users.Admin, new { action = "bulk", items = new[] { targeted } });
        Assert.Equal(HttpStatusCode.BadRequest, preview.Status);
        foreach (var body in new object[] { new { items = new[] { pause }, stopBefore = "ship" }, new { items = new object[] { pause, targeted } } })
        {
            var refused = await h.PostAsync("workflows:bulk", Users.Admin, body);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Equal("invalid_request", (string?)refused.Body!["code"]);
        }

        Assert.Equal(0, await Audits(f, "WorkflowPause", run));
        var armed = await h.PostAsync($"workflows/{run}/pause", Users.Admin, new { pause.commandId, expectedRevision, stopBefore = "ship" });
        Assert.Equal((HttpStatusCode.Accepted, "stop_requested"), (armed.Status, armed.Body!["effect"]!.GetValue<string>()));
        var detail = (await h.GetAsync($"workflows/{run}", Users.Admin)).Body!;
        Assert.Equal("ship", detail["stopBefore"]!.GetValue<string>());
        Assert.False(detail["run"]!["paused"]!.GetValue<bool>());
        Assert.Equal(1, await Audits(f, "WorkflowPause", run));
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF35")]
    public async Task Workflow_bulk_replays_an_interrupted_list_over_http(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbulk"), kind);
        await using var h = await MgmtHost.StartAsync(f, register: r => r.AddWorkflow<RepairWorkflow, RepairHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        Users.Seed(h);
        var caller = new ManagementCaller(new ManagementActor("seed", null, "test"), Users.All);
        await WorkflowBranchScenario.BulkAsync(f, h.App.Services.GetRequiredService<IManagementSession>(), caller, async (_, items) =>
        {
            var response = await h.PostAsync("workflows:bulk", Users.Admin, new { items, reason = "bulk drill" });
            Assert.True(response.Status == HttpStatusCode.OK, response.Body?.ToString());
            return response.Body!["items"]!.AsArray();
        });
    }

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

    /// <summary>One run's history as every surface must report it: operation, effect, generation and revisions relative to the first command.</summary>
    static List<string> Normalize(IEnumerable<(string Operation, string? Effect, long Expected, long Resulting, int Generation)> items)
    {
        var rows = items.OrderBy(i => i.Resulting).ToList();
        var origin = rows.Count == 0 ? 0 : rows[0].Expected;
        return [.. rows.Select(i => $"{i.Operation}|{i.Effect}|g{i.Generation}|{i.Expected - origin}>{i.Resulting - origin}")];
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF32")]
    [Trait("Case", "WF33")]
    public async Task Workflow_branches_replay_one_command_and_audit_once_over_http(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbranch"), kind);
        await using var h = await MgmtHost.StartAsync(f, register: Register);
        Users.Seed(h);
        var caller = new ManagementCaller(new ManagementActor("seed", null, "test"), Users.All);
        await WorkflowBranchScenario.CheckAsync(f, h.App.Services.GetRequiredService<IManagementSession>(), caller,
            "test.api", """{"order":"1"}""", """{"order":"2"}""", async (run, action, cmd) =>
            {
                var path = cmd.StepId is null ? $"workflows/{run}" : $"workflows/{run}/steps/{Uri.EscapeDataString(cmd.StepId)}";
                var response = await h.PostAsync($"{path}/{action}", Users.Admin, new
                {
                    cmd.CommandId, cmd.ExpectedRevision, cmd.ExpectedGeneration, cmd.Reason, cmd.BusinessId, cmd.Input, cmd.Acknowledge,
                });
                if (response.Status is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
                {
                    return (null, response.Body!["code"]!.GetValue<string>());
                }
                Assert.True(response.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, response.Body?.ToString());
                return (Guid.Parse(response.Body!["newRunId"]!.GetValue<string>()), null);
            });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF16")]
    [Trait("Case", "WF28")]
    public async Task The_same_pause_resume_cancel_scenario_through_the_session_and_http_leaves_the_same_history_and_a_stale_tab_changes_nothing(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wf16"), kind);
        await using var h = await MgmtHost.StartAsync(f, register: Register);
        Users.Seed(h);
        var session = h.App.Services.GetRequiredService<IManagementSession>();
        var admin = new ManagementCaller(new ManagementActor("seed", null, "test"), Users.All);
        var ct = TestContext.Current.CancellationToken;

        // Two fresh runs of the same workflow, one driven through the session and one through HTTP, each against its own fixture state.
        var viaSession = (await session.StartWorkflowAsync(admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.api",
            System.Text.Json.Nodes.JsonNode.Parse("""{"order":"1"}"""), BusinessId: "s-1"), ct)).RunId;
        var created = await h.PostAsync("workflows:start", Users.Admin, new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "1" }, businessId = "h-1" });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var viaHttp = Guid.Parse(created.Body!["runId"]!.GetValue<string>());
        await WaitState(h, viaSession, "waiting");
        await WaitState(h, viaHttp, "waiting");

        async Task<(long Revision, int Generation)> PositionOf(Guid run, bool http)
        {
            if (http)
            {
                var r = (await h.GetAsync($"workflows/{run}", Users.Admin)).Body!["run"]!;
                return (r["revision"]!.GetValue<long>(), r["generation"]!.GetValue<int>());
            }

            var d = (await session.GetWorkflowAsync(admin, run, ct)).Run;
            return (d.Revision, d.Generation);
        }

        async Task<(bool Ok, string? Code, string? Effect)> Act(Guid run, bool http, string action, long? revision = null)
        {
            var (rev, gen) = await PositionOf(run, http);
            var command = Guid.CreateVersion7();
            if (http)
            {
                var reply = await h.PostAsync($"workflows/{run}/{action}", Users.Admin, new { commandId = command, expectedRevision = revision ?? rev, expectedGeneration = gen, reason = "drill" });
                var ok = reply.Status is HttpStatusCode.OK or HttpStatusCode.Accepted;
                return (ok, ok ? null : reply.Body!["code"]!.GetValue<string>(), ok ? reply.Body?["effect"]?.GetValue<string>() : null);
            }

            var result = await session.ControlWorkflowAsync(admin, run, action, new WorkflowControlRequest(command, revision ?? rev, gen, "drill"), ct);
            return (result.Succeeded, result.Code, result.Effect);
        }

        var seen = new Dictionary<bool, List<(bool Ok, string? Code, string? Effect)>> { [false] = [], [true] = [] };
        foreach (var http in new[] { false, true })
        {
            var run = http ? viaHttp : viaSession;
            seen[http].Add(await Act(run, http, "pause"));
            // A tab that read the run before the pause submits a cancel at the old revision: refused, nothing stored.
            var (current, _) = await PositionOf(run, http);
            seen[http].Add(await Act(run, http, "cancel", revision: current - 1));
            seen[http].Add(await Act(run, http, "resume"));
            seen[http].Add(await Act(run, http, "cancel"));
        }

        Assert.Equal(seen[false], seen[true]); // both surfaces answer each step alike, refusal included
        Assert.Equal([true, false, true, true], seen[true].Select(x => x.Ok));
        Assert.Equal("stale_revision", seen[true][1].Code);
        await WaitState(h, viaSession, "cancelled");
        await WaitState(h, viaHttp, "cancelled");

        var sessionHistory = Normalize((await session.ListWorkflowHistoryAsync(admin, viaSession, cancellationToken: ct)).Items
            .Select(i => (i.Operation, i.Effect, i.ExpectedRevision, i.ResultingRevision, i.Generation)));
        var httpHistory = Normalize((await h.GetAsync($"workflows/{viaHttp}/history", Users.Admin)).Body!["items"]!.AsArray()
            .Select(i => (i!["operation"]!.GetValue<string>(), i["effect"]?.GetValue<string>(), i["expectedRevision"]!.GetValue<long>(),
                i["resultingRevision"]!.GetValue<long>(), i["generation"]!.GetValue<int>())));
        Assert.Equal(sessionHistory, httpHistory);
        Assert.Equal(3, httpHistory.Count); // pause, resume, cancel: the refused cancel left no entry

        // One audit row per accepted command on each run, and none for the refused one.
        foreach (var run in new[] { viaSession, viaHttp })
        {
            foreach (var operation in new[] { "WorkflowPause", "WorkflowResume", "WorkflowCancel" })
            {
                Assert.Equal(1, await Audits(f, operation, run));
            }
        }
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF01")]
    public async Task Start_runs_only_registered_code_and_refuses_a_submitted_definition_or_an_unknown_name(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfdef"), kind);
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
        Assert.Empty((await h.GetAsync("workflows", Users.Admin)).Body!["items"]!.AsArray());

        // The registered name alone starts the registered handler's run, with its own steps.
        var started = await h.PostAsync("workflows:start", Users.Admin,
            new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "8" }, businessId = "order-8" });
        Assert.Equal(HttpStatusCode.Created, started.Status);
        var run = Guid.Parse(started.Body!["runId"]!.GetValue<string>());
        await WaitState(h, run, "waiting");
        var steps = (await h.GetAsync($"workflows/{run}/steps", Users.Admin)).Body!["items"]!.AsArray();
        Assert.Equal(["charge"], steps.Select(s => s!["name"]!.GetValue<string>()));
        var only = Assert.Single((await h.GetAsync("workflows", Users.Admin)).Body!["items"]!.AsArray());
        Assert.Equal(run, Guid.Parse(only!["runId"]!.GetValue<string>()));
    }
}
