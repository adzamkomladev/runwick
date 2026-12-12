using System.Text.Json.Nodes;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Workflows;

namespace Runwick.Cli.Tests;

/// <summary>
/// WF20 on <c>runwick workflows …</c>, on every store: a secret planted in a run's business key, input, step result, signal payload and in
/// the pause and cancel reasons is in no read command's output (agent, JSON or human) without a reveal. Allowed by the spec: the business
/// ID on the run detail (24 §17.2) and the operator's own reasons in the audit feed (24 §17.3).
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class CliWorkflowSecretTests
{
    static readonly (string Where, string Value)[] Secrets =
    [
        ("business key", "sx-biz-4f1d92"), ("input and step result", "sx-input-4f1d92"), ("signal payload", "sx-signal-4f1d92"),
        ("pause reason", "sx-pause-4f1d92"), ("cancel reason", "sx-cancel-4f1d92"),
    ];

    static string Secret(string where) => Secrets.Single(s => s.Where == where).Value;

    static void Ok(CliRun r) => Assert.True(r.Exit == 0, $"exit {r.Exit}\n{r.Out}\n{r.Error}");

    static void Scan(List<string> leaks, string surface, CliRun run, params string[] allowed) =>
        leaks.AddRange(Secrets.Where(s => !allowed.Contains(s.Where) && (run.Out + run.Error).Contains(s.Value, StringComparison.OrdinalIgnoreCase))
            .Select(s => $"{surface}: the {s.Where} ({s.Value})"));

    static async Task WaitState(CliHost h, string run, string state) => await WorkerHost.WaitUntil(
        () => h.AgentAsync("workflows", "get", run).GetAwaiter().GetResult().Result?["run"]?["state"]?.GetValue<string>() == state,
        TimeSpan.FromSeconds(120), $"run {run} {state}");

    static async Task<(string Revision, string Generation)> Position(CliHost h, string run)
    {
        var d = (await h.AgentAsync("workflows", "get", run)).Result!["run"]!;
        return (d["revision"]!.ToJsonString(), d["generation"]!.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF20")]
    public async Task A_secret_planted_in_a_run_is_in_no_workflow_command_output_without_a_reveal(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync("wfclisec_" + Guid.NewGuid().ToString("N")[..8], kind);
        await using var h = await CliHost.StartAsync(f, register: r => r.AddWorkflow<CliWorkflow, CliWorkflowHandler>()
            .AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(1))));

        var start = await h.RunAsync(["--agent", "workflows", "start", "test.cli", "--input", "-", "--business-id", Secret("business key"), "--command-id", Guid.CreateVersion7().ToString()],
            stdin: $$"""{"order":"{{Secret("input and step result")}}"}""");
        Ok(start);
        var run = start.Result!["runId"]!.GetValue<string>();
        await WaitState(h, run, "waiting");

        var (revision, generation) = await Position(h, run);
        Ok(await h.AgentAsync("workflows", "pause", run, "--expected-revision", revision, "--expected-generation", generation, "--command-id", Guid.CreateVersion7().ToString(), "--reason", Secret("pause reason")));
        (revision, generation) = await Position(h, run);
        Ok(await h.AgentAsync("workflows", "resume", run, "--expected-revision", revision, "--expected-generation", generation, "--command-id", Guid.CreateVersion7().ToString()));
        Ok(await h.RunAsync(["--agent", "workflows", "signal", "--name", "test.cli", "--business-id", Secret("business key"), "--event", "approval",
            "--message-id", "m-1", "--payload", "-", "--command-id", Guid.CreateVersion7().ToString()], stdin: $"\"{Secret("signal payload")}\""));
        await WaitState(h, run, "completed");

        var second = await h.RunAsync(["--agent", "workflows", "start", "test.cli", "--input", "-", "--business-id", "plain-2", "--command-id", Guid.CreateVersion7().ToString()], stdin: """{"order":"plain"}""");
        Ok(second);
        var cancelled = second.Result!["runId"]!.GetValue<string>();
        await WaitState(h, cancelled, "waiting");
        (revision, generation) = await Position(h, cancelled);
        Ok(await h.AgentAsync("workflows", "cancel", cancelled, "--expected-revision", revision, "--expected-generation", generation, "--confirm",
            "--command-id", Guid.CreateVersion7().ToString(), "--reason", Secret("cancel reason")));
        await WaitState(h, cancelled, "cancelled");

        // The planting worked: the audited reveal returns the secret.
        var reveal = await h.AgentAsync("workflows", "reveal", run, "--target", "result", "--command-id", Guid.CreateVersion7().ToString(), "--reason", "support");
        Ok(reveal);
        Assert.Contains(Secret("input and step result"), reveal.Out, StringComparison.Ordinal);

        var leaks = new List<string>();
        foreach (var id in new[] { run, cancelled })
        {
            foreach (var read in new string[][] { ["workflows", "get", id], ["workflows", "steps", id], ["workflows", "history", id], ["workflows", "analyze", id] })
            {
                var allowed = read[1] == "get" ? new[] { "business key" } : [];
                foreach (var mode in new string[][] { ["--agent"], ["--output", "json"], [] })
                {
                    var answer = await h.RunAsync([.. mode, .. read]);
                    Ok(answer);
                    Scan(leaks, $"{string.Join(' ', mode)} {string.Join(' ', read)}", answer, allowed);
                }
            }
        }

        foreach (var read in new string[][] { ["workflows", "types"], ["workflows", "list", "--name", "test.cli"], ["workflows", "stats"], ["workflows", "compare", "--name", "test.cli"] })
        {
            foreach (var mode in new string[][] { ["--agent"], ["--output", "json"], [] })
            {
                var answer = await h.RunAsync([.. mode, .. read]);
                Ok(answer);
                Scan(leaks, $"{string.Join(' ', mode)} {string.Join(' ', read)}", answer);
            }
        }

        var audit = await h.AgentAsync("audit", "list", "--target-kind", "workflow");
        Ok(audit);
        Assert.Contains("WorkflowPause", audit.Out, StringComparison.Ordinal);
        Scan(leaks, "audit", audit, "pause reason", "cancel reason");
        Assert.Empty(leaks);
    }
}
