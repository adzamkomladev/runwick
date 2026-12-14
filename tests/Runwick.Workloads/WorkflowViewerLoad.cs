using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Workloads;

// Scenario F alternates versions without changing the amount of handler work.
[WorkflowName("wf22.bench", Version = 2)]
public sealed record ViewerRun(WfBenchRun Input) : IWorkflow<int>;

internal sealed class ViewerHandler(WfProbe probe) : IWorkflowHandler<ViewerRun, int>
{
    public Task<int> RunAsync(ViewerRun input, IWorkflowContext wf, CancellationToken cancellationToken) =>
        new WfBenchHandler(probe).RunAsync(input.Input, wf, cancellationToken);
}

/// <summary>Staggered operators plus independent statistics and version-comparison loops.
/// A slow comparison must not suppress the ordinary list/detail load.</summary>
internal sealed class WorkflowViewerLoad(IManagementSession session, int viewers, TimeSpan interval, Guid[] runs, int steps, WfProbe probe)
{
    readonly ConcurrentDictionary<string, LatencyReservoir> _calls = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, long> _errors = new(StringComparer.Ordinal);
    int _active;

    public bool Complete => _errors.IsEmpty && _active == viewers && ReadErrors == 0
        && _calls.ContainsKey("compare") && _calls.ContainsKey("stats") && _calls.ContainsKey("timeline")
        && (steps == 1 || _calls.ContainsKey("nextPage"));

    long ReadErrors => probe.Latencies.TryGetValue("history.read.duration:management,error", out var errors) ? errors.Count : 0;

    public JsonObject Json() => new()
    {
        ["viewers"] = viewers,
        ["active"] = _active,
        ["readErrors"] = probe.Listening ? ReadErrors : null,
        ["complete"] = Complete,
        ["calls"] = new JsonObject([.. _calls.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)WfProbe.Summary(kv.Value)))]),
        ["errors"] = new JsonObject([.. _errors.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
    };

    static ManagementCaller Caller(string name) => new(new ManagementActor("svc:wf22-" + name, null, "host"),
        [new ManagementGrant(ManagementPermissions.WorkflowsRead)]);

    public Task StartAsync(CancellationToken stopPolling, CancellationToken ct)
    {
        var collector = Caller("collector");
        var compare = Caller("compare");
        var tasks = Enumerable.Range(0, viewers).Select(i => ViewerAsync(i, stopPolling, ct)).ToList();
        tasks.Add(PollAsync(TimeSpan.Zero, () => MeasureAsync("stats", async () =>
        {
            var stats = await session.GetWorkflowStatsAsync(collector, new WorkflowStatsQuery(), ct).ConfigureAwait(false);
            return stats.Total == runs.Length;
        }), stopPolling));
        tasks.Add(PollAsync(TimeSpan.Zero, () => MeasureAsync("compare", async () =>
        {
            var result = await session.CompareWorkflowsAsync(compare, new WorkflowCompareQuery("wf22.bench", new(1), new(2)), ct).ConfigureAwait(false);
            return result.A.Runs == (runs.Length + 1) / 2 && result.B.Runs == runs.Length / 2;
        }), stopPolling));
        return Task.WhenAll(tasks);
    }

    Task ViewerAsync(int index, CancellationToken stopPolling, CancellationToken ct)
    {
        var caller = Caller($"viewer-{index}");
        var random = new Random(index);
        var active = false;
        return PollAsync(interval * index / viewers, async () =>
        {
            await MeasureAsync("list", async () =>
                (await session.ListWorkflowsAsync(caller, new WorkflowListQuery(Limit: 50), ct).ConfigureAwait(false)).Items.Count == Math.Min(50, runs.Length))
                .ConfigureAwait(false);
            var run = runs[random.Next(runs.Length)];
            await MeasureAsync("detail", async () =>
                (await session.GetWorkflowAsync(caller, run, ct).ConfigureAwait(false)).Run.RunId == run).ConfigureAwait(false);
            if (!active)
            {
                Interlocked.Increment(ref _active);
                active = true;
            }

            // Page a settled run so progress during the read cannot change the expected timeline.
            if (probe.CompletedAt.ContainsKey(run))
            {
                var ids = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                do
                {
                    var after = cursor;
                    cursor = null;
                    await MeasureAsync(after is null ? "timeline" : "nextPage", async () =>
                    {
                        var page = await session.ListWorkflowStepsAsync(caller, run, 1, after, ct).ConfigureAwait(false);
                        if (page.Items.Count != 1 || !ids.Add(page.Items[0].StepId) || (page.Next is null) != (ids.Count == steps))
                        {
                            return false;
                        }

                        cursor = page.Next;
                        return true;
                    }).ConfigureAwait(false);
                }
                while (cursor is not null);
            }
        }, stopPolling);
    }

    async Task PollAsync(TimeSpan delay, Func<Task> poll, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(interval);
            do
            {
                await poll().ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested && ex.CancellationToken == ct)
        {
        }
    }

    async Task MeasureAsync(string name, Func<Task<bool>> call)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (!await call().ConfigureAwait(false))
            {
                _errors.AddOrUpdate(name + ":incomplete", 1, (_, v) => v + 1);
                return;
            }

            _calls.GetOrAdd(name, _ => new LatencyReservoir()).Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _errors.AddOrUpdate(name + ":" + ex.GetType().Name, 1, (_, v) => v + 1);
        }
    }
}
