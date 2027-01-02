using System.Text.Json.Nodes;
using Runwick.Harness.Engine;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Cli.Tests;

[WorkflowName("test.cli")]
public sealed record CliWorkflow(string Order) : IWorkflow<string>;

internal sealed class CliWorkflowHandler : IWorkflowHandler<CliWorkflow, string>
{
    public async Task<string> RunAsync(CliWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var charge = await wf.StepAsync("charge", () => Task.FromResult("ch-" + input.Order));
        return charge + ":" + (await wf.WaitForEventAsync<string>("approval")).Value;
    }
}

/// <summary><c>runwick workflows …</c> (24 §17.5, 19 §7): the same results as the API, stdin for values, command-ID reuse, confirmation.</summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B5")]
public sealed class CliWorkflowTests
{
    static string Ns(string name) => name + "_" + Guid.NewGuid().ToString("N")[..8];

    static void Ok(CliRun r) => Assert.True(r.Exit == 0, $"exit {r.Exit}\n{r.Out}\n{r.Error}");

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_baseline_analysis_over_cli(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbaseline"), kind);
        await using var h = await CliHost.StartAsync(f);
        await WorkflowAnalysisTestsBase.CheckBaselineAsync(f, async run =>
        {
            var response = await h.AgentAsync("workflows", "analyze", run.ToString("D"), "--baseline");
            Ok(response);
            return response.Result!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_version_comparison_over_cli(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfversion"), kind);
        await using var h = await CliHost.StartAsync(f);
        await WorkflowAnalysisTestsBase.CheckVersionsAsync(f, async () =>
        {
            var response = await h.AgentAsync("workflows", "compare", "--name", "test.analysis", "--a-version", "1", "--b-version", "2");
            Ok(response);
            return response.Result!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF39")]
    public async Task Workflow_period_comparison_over_cli(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfperiod"), kind);
        await using var h = await CliHost.StartAsync(f);
        await WorkflowAnalysisTestsBase.CheckPeriodsAsync(f, async (a, b, c, d) =>
        {
            var response = await h.AgentAsync("workflows", "compare", "--name", "test.analysis", "--a-from", a, "--a-to", b, "--b-from", c, "--b-to", d);
            Ok(response);
            return response.Result!;
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF38")]
    public async Task Workflow_group_progress_over_cli(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfprogress"), kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<RepairWorkflow, RepairHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        var caller = new ManagementCaller(new ManagementActor("seed", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        await WorkflowBranchScenario.GroupAsync(h.App.Services.GetRequiredService<IManagementSession>(), caller, async run =>
        {
            var response = await h.AgentAsync("workflows", "get", run.ToString());
            Ok(response);
            return response.Result!;
        }, async (run, reason) =>
        {
            var response = await h.AgentAsync("workflows", "reveal", run.ToString(), "--target", "result", "--reason", reason);
            Ok(response);
            return response.Result!;
        }, async (run, message, duplicate) =>
        {
            var response = await h.RunAsync(["--agent", "workflows", "signal", "--run", run.ToString(), "--event", message.EventName,
                "--message-id", message.MessageId, "--payload", "-", "--command-id", message.MessageId], stdin: message.Payload!.ToJsonString());
            Ok(response);
            Assert.Equal(duplicate ? "duplicate" : "accepted", (string?)response.Result!["disposition"]);
            Assert.Equal(message.MessageId, (string?)response.Result["messageId"]);
        }, async (request, replay) =>
        {
            var response = await h.RunAsync(["--agent", "workflows", "start", request.Name, "--input", "-", "--command-id",
                request.CommandId.ToString()], stdin: request.Input!.ToJsonString());
            Ok(response);
            Assert.Equal(replay ? "reused" : "created", (string?)response.Result!["disposition"]);
            return Guid.Parse(response.Result["runId"]!.GetValue<string>());
        });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF16")]
    [Trait("Case", "WF28")]
    [Trait("Case", "WF34")]
    public async Task Workflow_repair_replays_and_audits_each_action_over_cli(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfrepair"), kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<RepairWorkflow, RepairHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        var caller = new ManagementCaller(new ManagementActor("seed", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        await WorkflowBranchScenario.RepairAsync(f, h.App.Services.GetRequiredService<IManagementSession>(), caller,
            async (run, action, cmd, replay) =>
            {
                string[] target = action switch
                {
                    "wake" => ["--wait", cmd.WaitId!],
                    "supply-result" => [cmd.StepId!, "--value", "-"],
                    "rerun" => [cmd.StepId!, "--confirm"],
                    "compensate" => ["--steps", Assert.Single(cmd.Steps!), "--confirm"],
                    _ => [cmd.StepId!],
                };
                var answer = await h.RunAsync(["--agent", "workflows", action, run.ToString(), .. target,
                    "--expected-revision", cmd.ExpectedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--expected-generation", cmd.ExpectedGeneration!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--command-id", cmd.CommandId.ToString(), "--reason", cmd.Reason!], stdin: cmd.Value?.ToJsonString() ?? "null");
                Ok(answer);
                Assert.Equal(replay, answer.Result!["replayed"]!.GetValue<bool>());
            });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF35")]
    public async Task Workflow_bulk_rejects_repeated_run_ids_before_submitting_any_action(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfdup"), kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<CliWorkflow, CliWorkflowHandler>());
        var client = h.App.Services.GetRequiredService<IWorkflowClient>();
        var id = (await client.StartAsync(new CliWorkflow("nine"))).RunId.Value;
        var before = await h.AgentAsync("workflows", "get", id.ToString());
        Ok(before);
        var revision = before.Result!["run"]!["revision"]!.GetValue<long>();
        var pause = $$"""{"runId":"{{id:D}}","action":"pause","expectedRevision":{{revision}}}""";
        var cancel = $$"""{"runId":"{{id:N}}","action":"cancel","expectedRevision":{{revision}}}""";
        string[] args = ["--agent", "workflows", "bulk", "--file", "-", "--confirm", "--command-id", Guid.NewGuid().ToString()];
        var refused = await h.RunAsync(args, stdin: pause + "\n" + cancel);
        var after = await h.AgentAsync("workflows", "get", id.ToString());
        Ok(after);
        Assert.Equal(revision, after.Result!["run"]!["revision"]!.GetValue<long>());
        Assert.Equal(2, refused.Exit);
        var corrected = await h.RunAsync(args, stdin: pause);
        Ok(corrected);
        Assert.Equal("applied", Assert.Single(corrected.Result!["items"]!.AsArray())!["status"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF35")]
    public async Task Workflow_bulk_rejects_named_stops_before_submitting_any_action(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfstop"), kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<CliWorkflow, CliWorkflowHandler>());
        var client = h.App.Services.GetRequiredService<IWorkflowClient>();
        var id = (await client.StartAsync(new CliWorkflow("nine"))).RunId.Value;
        var before = await h.AgentAsync("workflows", "get", id.ToString());
        Ok(before);
        var revision = before.Result!["run"]!["revision"]!.GetValue<long>();
        var pause = $$"""{"runId":"{{id:D}}","action":"pause","expectedRevision":{{revision}}}""";
        string[] args = ["--agent", "workflows", "bulk", "--file", "-", "--confirm", "--command-id", Guid.NewGuid().ToString()];
        h.Fault = _ => { }; // Count requests even when validation fails on a later line.
        foreach (var key in new[] { "stopBefore", "StopBefore", "sToPBeFoRe", "stop_before" })
        {
            var named = $$"""{"runId":"{{Guid.NewGuid():D}}","action":"pause","expectedRevision":1,"{{key}}":"charge"}""";
            var refused = await h.RunAsync(args, stdin: pause + "\n" + named);
            Assert.Equal(2, refused.Exit);
            Assert.Equal("usage_error", refused.Code);
            Assert.Equal(0, h.LastFault!.Requests);
        }

        var accepted = await h.RunAsync(args, stdin: pause);
        Ok(accepted);
        Assert.Equal("applied", Assert.Single(accepted.Result!["items"]!.AsArray())!["status"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF35")]
    public async Task Workflow_bulk_replays_an_interrupted_list_over_cli(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbulk"), kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<RepairWorkflow, RepairHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        var caller = new ManagementCaller(new ManagementActor("seed", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        await WorkflowBranchScenario.BulkAsync(f, h.App.Services.GetRequiredService<IManagementSession>(), caller, async (id, items) =>
        {
            var input = string.Join("\n", items.Select(i => new JsonObject
            {
                ["runId"] = i.RunId.ToString(), ["action"] = i.Action, ["expectedRevision"] = i.ExpectedRevision,
                ["expectedGeneration"] = i.ExpectedGeneration, ["stepId"] = i.StepId,
            }.ToJsonString()));
            var result = await h.RunAsync(["--agent", "workflows", "bulk", "--file", "-", "--confirm", "--command-id", id.ToString(),
                "--reason", "bulk drill"], stdin: input);
            Ok(result);
            return result.Result!["items"]!.AsArray();
        });
    }

    static Task<long> Audits(DriverFixture f, Guid commandId) =>
        f.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE command_id = @c", ("c", commandId));

    /// <summary>Removes what changes between two reads of the same state: the read instant and durations measured up to it.</summary>
    static JsonNode? Strip(JsonNode? n)
    {
        if (n is JsonObject o)
        {
            foreach (var key in o.Select(kv => kv.Key).Where(k => k == "observedAt" || k.EndsWith("Ms", StringComparison.Ordinal)
                || k.EndsWith("Seconds", StringComparison.Ordinal)).ToList())
            {
                o.Remove(key);
            }

            foreach (var (_, v) in o)
            {
                Strip(v);
            }
        }
        else if (n is JsonArray a)
        {
            foreach (var v in a)
            {
                Strip(v);
            }
        }

        return n;
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF-CLI-01")]
    [Trait("Case", "WF15")]
    [Trait("Case", "WF16")]
    public async Task Workflow_commands_match_the_api_and_keep_values_out_of_argv(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfcli"), kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<CliWorkflow, CliWorkflowHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));

        // Start from stdin; the same command ID reuses the run.
        var command = Guid.CreateVersion7().ToString();
        var start = await h.RunAsync(["--agent", "workflows", "start", "test.cli", "--input", "-", "--business-id", "order-9", "--command-id", command],
            stdin: """{"order":"9"}""");
        Ok(start);
        var run = start.Result!["runId"]!.GetValue<string>();
        var again = await h.RunAsync(["--agent", "workflows", "start", "test.cli", "--input", "-", "--business-id", "order-9", "--command-id", command],
            stdin: """{"order":"9"}""");
        Ok(again);
        Assert.Equal((run, "reused"), (again.Result!["runId"]!.GetValue<string>(), again.Result!["disposition"]!.GetValue<string>()));
        Assert.Equal(2, (await h.RunAsync(["--agent", "workflows", "start", "test.cli", "--input", """{"order":"9"}"""])).Exit); // never inline

        JsonNode detail = null!;
        await WorkerHost.WaitUntil(() =>
        {
            detail = h.AgentAsync("workflows", "get", run).GetAwaiter().GetResult().Result!;
            return detail["run"]!["state"]!.GetValue<string>() == "waiting";
        }, TimeSpan.FromSeconds(120), "run waiting");

        // Reads: agent and json modes return the API's body.
        foreach (var read in new string[][]
        {
            ["workflows", "types"], ["workflows", "list", "--name", "test.cli"], ["workflows", "stats"], ["workflows", "get", run], ["workflows", "steps", run],
            ["workflows", "history", run], ["workflows", "compare", "--name", "test.cli"],
        })
        {
            var agent = await h.AgentAsync(read);
            Ok(agent);
            var json = await h.RunAsync(["--output", "json", .. read]);
            Ok(json);
            Assert.True(JsonNode.DeepEquals(Strip(agent.Result!.DeepClone()), Strip(JsonNode.Parse(json.Out))), string.Join(' ', read));
        }

        // Analysis measures an open wait up to the read instant, so two reads differ; both modes still answer for the run.
        var analysis = await h.AgentAsync("workflows", "analyze", run);
        Ok(analysis);
        Assert.Equal(run, analysis.Result!["runId"]!.GetValue<string>());

        // --agent needs the expected position; pause with it, resend the same command ID: replayed, one audit row.
        Assert.Equal(2, (await h.AgentAsync("workflows", "pause", run)).Exit);
        var (revision, generation) = (detail["run"]!["revision"]!.ToJsonString(), detail["run"]!["generation"]!.ToJsonString());
        var pauseId = Guid.CreateVersion7().ToString();
        string[] pause = ["workflows", "pause", run, "--expected-revision", revision, "--expected-generation", generation, "--command-id", pauseId, "--reason", "ops"];
        Ok(await h.AgentAsync(pause));
        var replay = await h.AgentAsync(pause);
        Ok(replay);
        Assert.True(replay.Result!["replayed"]!.GetValue<bool>());
        Assert.Equal(1, await Audits(f, Guid.Parse(pauseId)));

        // Human mode reads the position itself; cancel without --confirm is a usage error.
        var resumed = await h.RunAsync(["workflows", "resume", run]);
        Ok(resumed);
        Assert.Contains("note: --expected-revision", resumed.Error, StringComparison.Ordinal);
        Assert.Equal(2, (await h.AgentAsync("workflows", "cancel", run, "--expected-revision", "1", "--expected-generation", "1")).Exit);

        // Signal with the payload on stdin, then the audited reveal.
        Ok(await h.RunAsync(["--agent", "workflows", "signal", "--name", "test.cli", "--business-id", "order-9", "--event", "approval", "--message-id", "m-1",
            "--payload", "-"], stdin: "\"yes\""));
        await WorkerHost.WaitUntil(() => h.AgentAsync("workflows", "get", run).GetAwaiter().GetResult().Result!["run"]!["state"]!.GetValue<string>() == "completed",
            TimeSpan.FromSeconds(120), "run completed");
        var reveal = await h.AgentAsync("workflows", "reveal", run, "--target", "result", "--reason", "support");
        Ok(reveal);
        Assert.Equal("ch-9:yes", reveal.Result!["value"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF32")]
    [Trait("Case", "WF33")]
    public async Task Workflow_branches_replay_one_command_and_audit_once_over_cli(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfbranch"), kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<CliWorkflow, CliWorkflowHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        var caller = new ManagementCaller(new ManagementActor("seed", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        await WorkflowBranchScenario.CheckAsync(f, h.App.Services.GetRequiredService<IManagementSession>(), caller,
            "test.cli", """{"order":"1"}""", """{"order":"2"}""", async (run, action, cmd) =>
            {
                string[] target = cmd.StepId is null ? ["--input", "-"] : [cmd.StepId];
                var response = await h.RunAsync(["--agent", "workflows", action, run.ToString(), .. target,
                    "--expected-revision", cmd.ExpectedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--expected-generation", cmd.ExpectedGeneration!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--command-id", cmd.CommandId.ToString(), "--business-id", cmd.BusinessId!, "--reason", cmd.Reason!, "--confirm"],
                    stdin: cmd.Input?.ToJsonString() ?? "");
                if (response.Exit != 0)
                {
                    return (null, response.Code);
                }
                return (Guid.Parse(response.Result!["newRunId"]!.GetValue<string>()), null);
            });
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF16")]
    [Trait("Case", "WF28")]
    public async Task The_same_pause_resume_cancel_scenario_through_the_session_and_the_cli_leaves_the_same_history_and_a_stale_tab_changes_nothing(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync(Ns("wfcli16"), kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<CliWorkflow, CliWorkflowHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));
        var session = h.App.Services.GetRequiredService<IManagementSession>();
        var admin = new ManagementCaller(new ManagementActor("seed", null, "test"), [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);
        var ct = TestContext.Current.CancellationToken;

        var viaSession = (await session.StartWorkflowAsync(admin, new WorkflowStartRequest(Guid.CreateVersion7(), "test.cli",
            JsonNode.Parse("""{"order":"1"}"""), BusinessId: "s-1"), ct)).RunId;
        var started = await h.RunAsync(["--agent", "workflows", "start", "test.cli", "--input", "-", "--business-id", "c-1", "--command-id", Guid.CreateVersion7().ToString()],
            stdin: """{"order":"1"}""");
        Ok(started);
        var viaCli = Guid.Parse(started.Result!["runId"]!.GetValue<string>());
        foreach (var run in new[] { viaSession, viaCli })
        {
            await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(admin, run, ct).GetAwaiter().GetResult().Run.State == "waiting", TimeSpan.FromSeconds(120), "waiting");
        }

        async Task<(long Revision, int Generation)> PositionOf(Guid run)
        {
            var d = (await session.GetWorkflowAsync(admin, run, ct)).Run;
            return (d.Revision, d.Generation);
        }

        // Each action reads the position it sends, as a tab would; "cancel" at a stale revision is the tab that read before the pause.
        async Task<(bool Ok, string? Code)> Act(Guid run, bool cli, string action, long staleBy = 0)
        {
            var (revision, generation) = await PositionOf(run);
            revision -= staleBy;
            if (cli)
            {
                string[] args = ["workflows", action, run.ToString(), "--expected-revision", revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--expected-generation", generation.ToString(System.Globalization.CultureInfo.InvariantCulture), "--command-id", Guid.CreateVersion7().ToString(),
                    "--reason", "drill", .. action == "cancel" ? new[] { "--confirm" } : []];
                var r = await h.AgentAsync(args);
                return (r.Exit == 0, r.Exit == 0 ? null : r.Code);
            }

            var result = await session.ControlWorkflowAsync(admin, run, action, new WorkflowControlRequest(Guid.CreateVersion7(), revision, generation, "drill"), ct);
            return (result.Succeeded, result.Code);
        }

        var seen = new Dictionary<bool, List<(bool Ok, string? Code)>> { [false] = [], [true] = [] };
        foreach (var cli in new[] { false, true })
        {
            var run = cli ? viaCli : viaSession;
            seen[cli].Add(await Act(run, cli, "pause"));
            seen[cli].Add(await Act(run, cli, "cancel", staleBy: 1));
            seen[cli].Add(await Act(run, cli, "resume"));
            seen[cli].Add(await Act(run, cli, "cancel"));
        }

        Assert.Equal(seen[false], seen[true]);
        Assert.Equal([true, false, true, true], seen[true].Select(x => x.Ok));
        Assert.Equal("stale_revision", seen[true][1].Code);
        foreach (var run in new[] { viaSession, viaCli })
        {
            await WorkerHost.WaitUntil(() => session.GetWorkflowAsync(admin, run, ct).GetAwaiter().GetResult().Run.State == "cancelled", TimeSpan.FromSeconds(120), "cancelled");
        }

        static List<string> Normalize(IEnumerable<(string Operation, string? Effect, long Expected, long Resulting, int Generation)> items)
        {
            var rows = items.OrderBy(i => i.Resulting).ToList();
            var origin = rows.Count == 0 ? 0 : rows[0].Expected;
            return [.. rows.Select(i => $"{i.Operation}|{i.Effect}|g{i.Generation}|{i.Expected - origin}>{i.Resulting - origin}")];
        }

        var sessionHistory = Normalize((await session.ListWorkflowHistoryAsync(admin, viaSession, cancellationToken: ct)).Items
            .Select(i => (i.Operation, i.Effect, i.ExpectedRevision, i.ResultingRevision, i.Generation)));
        var history = await h.AgentAsync("workflows", "history", viaCli.ToString());
        Ok(history);
        var cliHistory = Normalize(history.Result!["items"]!.AsArray().Select(i => (i!["operation"]!.GetValue<string>(), i["effect"]?.GetValue<string>(),
            i["expectedRevision"]!.GetValue<long>(), i["resultingRevision"]!.GetValue<long>(), i["generation"]!.GetValue<int>())));
        Assert.Equal(sessionHistory, cliHistory);
        Assert.Equal(3, cliHistory.Count); // pause, resume, cancel: the refused cancel left no entry
        foreach (var run in new[] { viaSession, viaCli })
        {
            foreach (var operation in new[] { "WorkflowPause", "WorkflowResume", "WorkflowCancel" })
            {
                Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.management_audit WHERE operation = @o AND target_kind = 'workflow' AND target_id = @t",
                    ("o", operation), ("t", run.ToString("D"))));
            }
        }
    }
}
