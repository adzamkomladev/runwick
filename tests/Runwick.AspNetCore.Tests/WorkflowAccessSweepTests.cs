using System.Net;
using System.Text.Json.Nodes;
using Runwick.Harness.Store;
using Runwick.Management;
using P = Runwick.Management.ManagementPermissions;

namespace Runwick.AspNetCore.Tests;

/// <summary>
/// WF14 for the workflow routes of the management API, on every store: a sweep driven from the routes the host really mapped. A
/// route the table below does not name fails the sweep, so a new route cannot ship unchecked.
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowAccessSweepTests
{
    /// <summary>What a route needs: each permission on the run's queue, or on the queue a new run lands on (<see cref="Dest"/>).</summary>
    internal enum Scope { Run, Dest }

    /// <summary>How a route answers: run-bound (404 outside the queue), listing (never names another queue's run), start (the host's destination queue), or one of the two bulk shapes.</summary>
    internal enum Shape { Run, List, Start, Bulk, BulkPreview }

    internal sealed record Route(Shape Shape, (string Permission, Scope Scope)[] Needs, Func<ApiRun, (string Path, object? Body)> Build);

    static (string, Scope) Run(string p) => (p, Scope.Run);

    static (string, Scope) Dest(string p) => (p, Scope.Dest);

    static object Command(ApiRun r, string? stepId = null) => new
    {
        commandId = Guid.CreateVersion7(), expectedRevision = 999_999L, expectedGeneration = 999, reason = "sweep", acknowledge = true, waitId = r.WaitId,
        value = "x", input = new { order = "1" }, steps = new[] { r.StepId }, businessId = (string?)null,
    };

    /// <summary>The routes the host maps, each with what it needs and a request that is valid in every other way, so a refusal is the grant's and an allowed call reaches the store with a stale position (nothing applies).</summary>
    internal static readonly Dictionary<string, Route> Table = BuildTable();

    static Dictionary<string, Route> BuildTable()
    {
        var t = new Dictionary<string, Route>(StringComparer.Ordinal);
        void Add(string key, Shape shape, (string, Scope)[] needs, Func<ApiRun, (string, object?)> build) => t[key] = new Route(shape, needs, r => build(r));
        Add("GET workflowtypes", Shape.List, [Run(P.WorkflowsRead)], _ => ("workflowtypes", null));
        Add("GET workflows", Shape.List, [Run(P.WorkflowsRead)], _ => ("workflows", null));
        Add("GET workflows/stats", Shape.List, [Run(P.WorkflowsRead)], _ => ("workflows/stats", null));
        Add("GET workflows/compare", Shape.List, [Run(P.WorkflowsRead)], _ => ("workflows/compare?name=test.api", null));
        Add("POST workflows:lookup", Shape.List, [Run(P.WorkflowsRead)], r => ("workflows:lookup", new { name = "test.api", businessId = r.BusinessId }));
        Add("POST workflows:list", Shape.List, [Run(P.WorkflowsRead)], _ => ("workflows:list", new { attributes = new { tenant = "sweep" } }));
        Add("POST workflows:stats", Shape.List, [Run(P.WorkflowsRead)], _ => ("workflows:stats", new { attributes = new { tenant = "sweep" } }));
        Add("POST workflows:compare", Shape.List, [Run(P.WorkflowsRead)], _ => ("workflows:compare?name=test.api", new { attributes = new { tenant = "sweep" } }));
        Add("GET workflows/{id:guid}", Shape.Run, [Run(P.WorkflowsRead)], r => ($"workflows/{r.Id}", null));
        Add("GET workflows/{id:guid}/analysis", Shape.Run, [Run(P.WorkflowsRead)], r => ($"workflows/{r.Id}/analysis", null));
        Add("GET workflows/{id:guid}/steps", Shape.Run, [Run(P.WorkflowsRead)], r => ($"workflows/{r.Id}/steps", null));
        Add("GET workflows/{id:guid}/steps/{stepId}", Shape.Run, [Run(P.WorkflowsRead)], r => ($"workflows/{r.Id}/steps/{r.StepId}", null));
        Add("GET workflows/{id:guid}/history", Shape.Run, [Run(P.WorkflowsRead)], r => ($"workflows/{r.Id}/history", null));
        Add("GET workflows/{id:guid}/steps/{stepId}/rerun-preview", Shape.Run, [Run(P.WorkflowsRead), Run(P.WorkflowsRerun)],
            r => ($"workflows/{r.Id}/steps/{r.StepId}/rerun-preview", null));
        Add("POST workflows:start", Shape.Start, [Dest(P.WorkflowsStart)], r => ("workflows:start", new
        {
            commandId = Guid.CreateVersion7(), name = "test.api", input = new { order = "s" }, businessId = "sweep-" + Guid.NewGuid().ToString("N"),
        }));
        Add("POST workflows/{id:guid}/signal", Shape.Run, [Run(P.WorkflowsRead), Run(P.WorkflowsSignal)], r => ($"workflows/{r.Id}/signal",
            new { eventName = "approval", messageId = "m-" + Guid.NewGuid().ToString("N")[..8], payload = "no", correlationId = "other", waitId = r.WaitId }));
        Add("POST workflows:signal", Shape.Run, [Run(P.WorkflowsRead), Run(P.WorkflowsSignal)], r => ("workflows:signal", new
        {
            name = "test.api", businessId = r.BusinessId, eventName = "approval", messageId = "m-" + Guid.NewGuid().ToString("N")[..8], payload = "no", correlationId = "other",
            waitId = r.WaitId,
        }));
        foreach (var (action, permission) in new[] { ("wake", P.WorkflowsWake), ("pause", P.WorkflowsPause), ("resume", P.WorkflowsResume), ("cancel", P.WorkflowsCancel),
            ("compensate", P.WorkflowsCompensate) })
        {
            Add($"POST workflows/{{id:guid}}/{action}", Shape.Run, [Run(P.WorkflowsRead), Run(permission)], r => ($"workflows/{r.Id}/{action}", Command(r)));
        }

        Add("POST workflows/{id:guid}/edit-and-rerun", Shape.Run, [Run(P.WorkflowsRead), Run(P.WorkflowsEditAndRerun), Dest(P.WorkflowsStart)],
            r => ($"workflows/{r.Id}/edit-and-rerun", Command(r)));
        foreach (var (action, permission) in new[] { ("retry", P.WorkflowsRetry), ("supply-result", P.WorkflowsSupplyResult), ("rerun", P.WorkflowsRerun), ("fork", P.WorkflowsFork) })
        {
            (string, Scope)[] needs = action == "fork" ? [Run(P.WorkflowsRead), Run(permission), Dest(P.WorkflowsStart)] : [Run(P.WorkflowsRead), Run(permission)];
            Add($"POST workflows/{{id:guid}}/steps/{{stepId}}/{action}", Shape.Run, needs, r => ($"workflows/{r.Id}/steps/{r.StepId}/{action}", Command(r)));
        }

        Add("POST workflows:bulk", Shape.Bulk, [Run(P.WorkflowsRead), Run(P.WorkflowsPause), Run(P.WorkflowsBulk)], r => ("workflows:bulk", new
        {
            reason = "sweep", items = new[] { new { runId = r.Id, action = "pause", commandId = Guid.CreateVersion7(), expectedRevision = 999_999L } },
        }));
        Add("POST workflows:preview", Shape.BulkPreview, [Run(P.WorkflowsRead), Run(P.WorkflowsPause), Run(P.WorkflowsBulk)], r => ("workflows:preview", new
        {
            action = "bulk", items = new[] { new { runId = r.Id, action = "pause", commandId = Guid.CreateVersion7(), expectedRevision = 999_999L } },
        }));
        Add("POST workflows/{id:guid}/payload:reveal", Shape.Run, [Run(P.WorkflowsRead), Run(P.WorkflowsReadPayload)],
            r => ($"workflows/{r.Id}/payload:reveal", new { target = "input", reason = "sweep" }));
        Add("POST workflows/{id:guid}/error:reveal", Shape.Run, [Run(P.WorkflowsRead), Run(P.WorkflowsReadError)],
            r => ($"workflows/{r.Id}/error:reveal", new { target = "error", reason = "sweep" }));
        return t;
    }

    internal sealed record Who(string Name, IReadOnlyList<ManagementGrant> Grants)
    {
        public bool Holds(string permission) => Grants.Any(g => g.Permission == permission);

        public bool Covers(string permission, string queue) => Grants.Any(g => g.Permission == permission && (g.Queues is null || g.Queues.Contains(queue)));
    }

    internal static ManagementGrant Grant(string permission, string? queue = null) =>
        new(permission, queue is null ? null : new HashSet<string>(StringComparer.Ordinal) { queue });

    internal static IEnumerable<Who> Callers()
    {
        var workflow = P.Workflows.Order(StringComparer.Ordinal).ToArray();
        var jobs = P.All.Where(p => !P.Workflows.Contains(p)).Select(p => Grant(p)).ToArray();
        yield return new Who("none", []);
        yield return new Who("read", [Grant(P.WorkflowsRead)]);
        foreach (var p in workflow.Where(p => p != P.WorkflowsRead))
        {
            yield return new Who("only-" + p, [Grant(p)]);
            yield return new Who("read+" + p, [Grant(P.WorkflowsRead), Grant(p)]);
        }

        yield return new Who("all", [.. workflow.Select(p => Grant(p))]);
        yield return new Who("scoped-default", [.. workflow.Select(p => Grant(p, "default"))]);
        yield return new Who("scoped-b", [.. workflow.Select(p => Grant(p, ApiWorld.BQueue))]);
        // Every other grant there is, on every queue: jobs, queues, schedules, capacity, audit; a child grant that is not a workflow's.
        yield return new Who("jobs-only", jobs);
        yield return new Who("child", [.. jobs, Grant(P.WorkflowsRead, ApiWorld.BQueue)]);
        // The presets are job presets: they must not widen into any workflow permission.
        yield return new Who("preset-viewer", ManagementRoles.Viewer);
        yield return new Who("preset-operator", ManagementRoles.Operator);
        yield return new Who("preset-admin", ManagementRoles.Administrator);
    }

    static string? Code(JsonNode? body) => body?["code"]?.GetValue<string>();

    /// <summary>The answer a caller must get, as (status, code) or null when it is allowed (anything except 401, 403 and a hidden-run 404).</summary>
    static (HttpStatusCode Status, string Code)? Expected(Route route, Who who, ApiRun run, string destination, bool standalone)
    {
        var forbidden = (HttpStatusCode.Forbidden, "forbidden");
        var hidden = (HttpStatusCode.NotFound, "workflow_not_found");
        var noWorkflows = (HttpStatusCode.BadRequest, "workflow_not_registered");
        switch (route.Shape)
        {
            case Shape.Start:
                return standalone ? noWorkflows : who.Covers(P.WorkflowsStart, destination) ? null : forbidden;
            case Shape.List:
                return who.Holds(P.WorkflowsRead) ? null : forbidden;
            case Shape.Bulk or Shape.BulkPreview:
                return who.Holds(P.WorkflowsBulk) && (route.Shape == Shape.Bulk || who.Holds(P.WorkflowsRead)) ? null : forbidden;
        }

        if (!who.Holds(P.WorkflowsRead))
        {
            return forbidden;
        }

        if (!who.Covers(P.WorkflowsRead, run.Queue))
        {
            return hidden;
        }

        foreach (var (permission, scope) in route.Needs.Where(n => n.Scope == Scope.Run))
        {
            if (!who.Covers(permission, run.Queue))
            {
                return forbidden;
            }
        }

        // A fork or edit-and-rerun lands on the serving host's activation queue; a host with none cannot take it, whoever asks.
        if (route.Needs.Any(n => n.Scope == Scope.Dest))
        {
            return standalone ? noWorkflows : route.Needs.Where(n => n.Scope == Scope.Dest).Any(n => !who.Covers(n.Permission, destination)) ? forbidden : null;
        }

        return null;
    }

    /// <summary>The per-item answer of the two bulk shapes (the request itself was allowed).</summary>
    static string ItemStatus(Route route, Who who, ApiRun run)
    {
        if (route.Shape == Shape.Bulk && !who.Holds(P.WorkflowsRead))
        {
            return "forbidden";
        }

        if (!who.Covers(P.WorkflowsRead, run.Queue))
        {
            return "not_found";
        }

        return who.Covers(P.WorkflowsPause, run.Queue) && who.Covers(P.WorkflowsBulk, run.Queue) ? route.Shape == Shape.Bulk ? "rejected" : "visible" : "forbidden";
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF14")]
    public async Task Every_workflow_route_answers_401_403_or_404_by_grant_queue_and_host_and_applies_nothing(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfsweep", standalone: true);
        var admin = Callers().ToArray();
        foreach (var host in w.Hosts)
        {
            foreach (var who in admin)
            {
                host.Grants[who.Name] = who.Grants;
            }
        }

        // The mapped table is the source of truth: every route of every host is named above.
        foreach (var host in w.Hosts)
        {
            Assert.Equal([.. Table.Keys.Order(StringComparer.Ordinal)], ApiWorld.WorkflowRoutes(host));
        }

        var before = await Task.WhenAll(w.Runs.Select(r => w.PositionAsync(r)));
        var bad = new List<string>();
        var checks = 0;
        foreach (var (host, name, destination, standalone) in new[] { (w.A, "A", "default", false), (w.B!, "B", ApiWorld.BQueue, false), (w.C!, "C", "", true) })
        {
            foreach (var (key, route) in Table)
            {
                var method = key.StartsWith("GET", StringComparison.Ordinal) ? HttpMethod.Get : HttpMethod.Post;
                foreach (var run in w.Runs)
                {
                    var (path, body) = route.Build(run);
                    var anonymous = await host.SendAsync(host.Request(method, path, null, body));
                    if (anonymous.Status != HttpStatusCode.Unauthorized || Code(anonymous.Body) != "unauthenticated")
                    {
                        bad.Add($"{name} {key} {run.Queue} anonymous: {(int)anonymous.Status} {Code(anonymous.Body)}");
                    }

                    foreach (var who in admin)
                    {
                        (path, body) = route.Build(run);
                        checks++;
                        var answer = await host.SendAsync(host.Request(method, path, who.Name, body));
                        var expected = Expected(route, who, run, destination, standalone);
                        var ok = expected is { } e
                            ? answer.Status == e.Status && Code(answer.Body) == e.Code
                            : answer.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) && Code(answer.Body) != "workflow_not_found"
                                && Code(answer.Body) != "forbidden" && Code(answer.Body) != "unauthenticated"
                                && !(standalone && Code(answer.Body) == "workflow_not_registered");
                        if (ok && expected is null && route.Shape is Shape.Bulk or Shape.BulkPreview)
                        {
                            var item = answer.Body!["items"]![0]!["status"]!.GetValue<string>();
                            ok = item == ItemStatus(route, who, run);
                            if (!ok)
                            {
                                bad.Add($"{name} {key} {run.Queue} {who.Name}: item {item}, expected {ItemStatus(route, who, run)}");
                                continue;
                            }
                        }

                        if (!ok)
                        {
                            bad.Add($"{name} {key} {run.Queue} {who.Name}: {(int)answer.Status} {Code(answer.Body)}, expected {(expected is { } x ? $"{(int)x.Status} {x.Code}" : "allowed")}");
                        }
                    }
                }
            }
        }

        Assert.Empty(bad);
        Assert.True(checks > 1_500, "the sweep ran " + checks + " checks");

        // Nothing applied: a stale position never moves a run, whoever was allowed to try.
        Assert.Equal(before, await Task.WhenAll(w.Runs.Select(r => w.PositionAsync(r))));
    }

    [Theory]
    [MemberData(nameof(StoreKinds.All), MemberType = typeof(StoreKinds))]
    [Trait("Case", "WF14")]
    public async Task Lists_counts_lookups_and_offered_actions_cover_only_the_callers_queues(StoreKind kind)
    {
        await using var w = await ApiWorld.StartAsync(kind, "wfscope");
        var callers = new[]
        {
            new Who("read-all", [Grant(P.WorkflowsRead)]), new Who("read-default", [Grant(P.WorkflowsRead, "default")]),
            new Who("read-b", [Grant(P.WorkflowsRead, ApiWorld.BQueue)]), new Who("pause-default", [Grant(P.WorkflowsRead), Grant(P.WorkflowsPause, "default"), Grant(P.WorkflowsCancel, ApiWorld.BQueue)]),
        };
        foreach (var who in callers)
        {
            w.A.Grants[who.Name] = who.Grants;
        }

        var bad = new List<string>();
        foreach (var who in callers)
        {
            var visible = w.Runs.Where(r => who.Covers(P.WorkflowsRead, r.Queue)).Select(r => r.Id).Order().ToArray();
            var list = (await w.A.GetAsync("workflows", who.Name)).Body!["items"]!.AsArray().Select(i => Guid.Parse(i!["runId"]!.GetValue<string>())).Order().ToArray();
            if (!list.SequenceEqual(visible))
            {
                bad.Add($"{who.Name}: list {list.Length}, expected {visible.Length}");
            }

            var total = (await w.A.GetAsync("workflows/stats", who.Name)).Body!["total"]!.GetValue<long>();
            if (total != visible.Length)
            {
                bad.Add($"{who.Name}: stats total {total}, expected {visible.Length}");
            }

            foreach (var run in w.Runs)
            {
                var found = (await w.A.PostAsync("workflows:lookup", who.Name, new { name = "test.api", businessId = run.BusinessId })).Body!["items"]!.AsArray().Count;
                if (found != (who.Covers(P.WorkflowsRead, run.Queue) ? 1 : 0))
                {
                    bad.Add($"{who.Name}: lookup of {run.BusinessId} found {found}");
                }

                var read = await w.A.GetAsync($"workflows/{run.Id}", who.Name);
                if (who.Covers(P.WorkflowsRead, run.Queue))
                {
                    // The actions offered are the ones the caller's grants cover on this run's queue, no more.
                    var offered = read.Body!["allowedActions"]!.AsArray().Select(x => x!.GetValue<string>()).Order().ToArray();
                    var granted = new[] { "pause", "cancel" }.Where(a => who.Covers(a == "pause" ? P.WorkflowsPause : P.WorkflowsCancel, run.Queue)).Order().ToArray();
                    if (!offered.SequenceEqual(granted))
                    {
                        bad.Add($"{who.Name}: run on {run.Queue} offers [{string.Join(',', offered)}], grants cover [{string.Join(',', granted)}]");
                    }
                }
                else if (read.Status != HttpStatusCode.NotFound)
                {
                    bad.Add($"{who.Name}: hidden run answered {(int)read.Status}");
                }
            }
        }

        Assert.Empty(bad);
    }
}
