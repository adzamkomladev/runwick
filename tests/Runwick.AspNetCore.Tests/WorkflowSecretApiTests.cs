using System.Net;
using System.Text.Json.Nodes;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;

namespace Runwick.AspNetCore.Tests;

/// <summary>
/// WF20 on the workflow routes of the management API, on every store: a secret planted in a run's business key, input, step result,
/// signal payload, attribute and in the pause and cancel reasons is in no list, detail, step, history, analysis, stats, comparison or
/// lookup answer without a reveal. Allowed by the spec: the business ID and attributes on the run detail (identity, 24 §17.2) and the
/// operator's own reasons in the audit feed (24 §17.3).
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowSecretApiTests
{
    static readonly (string Where, string Value)[] Secrets =
    [
        ("business key", "sx-biz-4f1d92"), ("input and step result", "sx-input-4f1d92"), ("signal payload", "sx-signal-4f1d92"),
        ("pause reason", "sx-pause-4f1d92"), ("cancel reason", "sx-cancel-4f1d92"), ("attribute", "sx-attr-4f1d92"),
    ];

    static string Secret(string where) => Secrets.Single(s => s.Where == where).Value;

    static void Scan(List<string> leaks, string surface, JsonNode? body, params string[] allowed)
    {
        var text = body?.ToJsonString() ?? "";
        leaks.AddRange(Secrets.Where(s => !allowed.Contains(s.Where) && text.Contains(s.Value, StringComparison.OrdinalIgnoreCase))
            .Select(s => $"{surface}: the {s.Where} ({s.Value})"));
    }

    static async Task<JsonNode> Get(MgmtHost h, string path)
    {
        var answer = await h.GetAsync(path, Users.Admin);
        Assert.True(answer.Status == HttpStatusCode.OK, $"{path}: {answer.Status}");
        return answer.Body!;
    }

    static Task WaitState(MgmtHost h, Guid run, string state) => WorkerHost.WaitUntil(
        () => h.GetAsync($"workflows/{run}", Users.Admin).GetAwaiter().GetResult().Body?["run"]?["state"]?.GetValue<string>() == state,
        TimeSpan.FromSeconds(120), $"run {run} {state}");

    static async Task<(long Revision, int Generation)> Position(MgmtHost h, Guid run)
    {
        var r = (await Get(h, $"workflows/{run}"))["run"]!;
        return (r["revision"]!.GetValue<long>(), r["generation"]!.GetValue<int>());
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF20")]
    public async Task A_secret_planted_in_a_run_is_in_no_workflow_route_answer_without_a_reveal(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfsecapi", both: false);
        var h = w.A;
        var created = await h.PostAsync("workflows:start", Users.Admin, new
        {
            commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = Secret("input and step result") }, businessId = Secret("business key"),
            attributes = new { tenant = Secret("attribute") },
        });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var run = Guid.Parse(created.Body!["runId"]!.GetValue<string>());
        await WaitState(h, run, "waiting");
        var (revision, generation) = await Position(h, run);
        Assert.True((await h.PostAsync($"workflows/{run}/pause", Users.Admin,
            new { commandId = Guid.CreateVersion7(), expectedRevision = revision, expectedGeneration = generation, reason = Secret("pause reason") })).Status
            is HttpStatusCode.OK or HttpStatusCode.Accepted);
        (revision, generation) = await Position(h, run);
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"workflows/{run}/resume", Users.Admin,
            new { commandId = Guid.CreateVersion7(), expectedRevision = revision, expectedGeneration = generation })).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync($"workflows/{run}/signal", Users.Admin,
            new { eventName = "approval", messageId = "m-secret", payload = Secret("signal payload") })).Status);
        await WaitState(h, run, "completed");

        // A second run, cancelled with the cancel reason.
        var parked = await h.PostAsync("workflows:start", Users.Admin, new { commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "plain" }, businessId = "plain-2" });
        var cancelled = Guid.Parse(parked.Body!["runId"]!.GetValue<string>());
        await WaitState(h, cancelled, "waiting");
        (revision, generation) = await Position(h, cancelled);
        Assert.True((await h.PostAsync($"workflows/{cancelled}/cancel", Users.Admin,
            new { commandId = Guid.CreateVersion7(), expectedRevision = revision, expectedGeneration = generation, reason = Secret("cancel reason"), acknowledge = true })).Status
            is HttpStatusCode.OK or HttpStatusCode.Accepted);
        await WaitState(h, cancelled, "cancelled");

        // The planting worked: the audited reveal returns the secrets, so the scans below mean something.
        var reveal = await h.PostAsync($"workflows/{run}/payload:reveal", Users.Admin, new { target = "result", reason = "support" });
        Assert.Contains(Secret("input and step result"), reveal.Body!.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(Secret("signal payload"), reveal.Body!.ToJsonString(), StringComparison.Ordinal);

        var leaks = new List<string>();
        foreach (var id in new[] { run, cancelled })
        {
            Scan(leaks, "detail " + id, await Get(h, $"workflows/{id}"), "business key", "attribute");
            var steps = await Get(h, $"workflows/{id}/steps");
            Scan(leaks, "steps " + id, steps);
            foreach (var step in steps["items"]!.AsArray())
            {
                Scan(leaks, "step " + id, await Get(h, $"workflows/{id}/steps/{Uri.EscapeDataString(step!["stepId"]!.GetValue<string>())}"));
            }

            Scan(leaks, "history " + id, await Get(h, $"workflows/{id}/history"));
            Scan(leaks, "analysis " + id, await Get(h, $"workflows/{id}/analysis?baseline=true"));
        }

        foreach (var path in new[] { "workflowtypes", "workflows?name=test.api", "workflows/stats", "workflows/compare?name=test.api" })
        {
            Scan(leaks, path, await Get(h, path));
        }

        var lookup = await h.PostAsync("workflows:lookup", Users.Admin, new { name = "test.api", businessId = Secret("business key") });
        Assert.Equal(run.ToString(), lookup.Body!["items"]![0]!["runId"]!.GetValue<string>());
        Scan(leaks, "lookup", lookup.Body);
        var audit = await Get(h, "audit?targetKind=workflow");
        Assert.Contains(audit["items"]!.AsArray(), a => a!["operation"]!.GetValue<string>() == "WorkflowPause");
        Scan(leaks, "audit feed", audit, "pause reason", "cancel reason");
        Scan(leaks, "audit stats", await Get(h, "audit/stats"));
        Assert.Empty(leaks);
    }
}
