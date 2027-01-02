using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Runwick.Management;

namespace Runwick.Dashboard.Pages;

/// <summary>Short-lived aggregates only. Never cache a run, a result or a request's session.</summary>
internal sealed class WorkflowPatterns : IDisposable
{
    readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 128 });

    // Bound coordination memory even when viewers request many different versions.
    readonly SemaphoreSlim[] _loads = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var gate in _loads)
        {
            gate.Dispose();
        }
    }

    public async Task<object> ReadAsync(DashboardRequest r, string name, int version)
    {
        return await GetAsync((name, version, QueueScope(r.Caller)), () => LoadAsync(r, name, version), r.Ct);
    }

    internal static string QueueScope(ManagementCaller caller)
    {
        var grants = caller.Grants.Where(g => g.Permission == ManagementPermissions.WorkflowsRead).ToArray();
        if (grants.Length == 0)
        {
            throw new ManagementDeniedException(ManagementPermissions.WorkflowsRead);
        }

        // Match the exact set of queues visible to this caller, including the unrestricted case.
        return grants.Any(g => g.Queues is null) ? "*" : JsonSerializer.Serialize(
            grants.SelectMany(g => g.Queues!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), DashboardMount.Json);
    }

    internal async Task<object> GetAsync((string Name, int Version, string Scope) key,
        Func<Task<(object Pattern, int Runs)>> load, CancellationToken ct)
    {
        if (_cache.TryGetValue(key, out object? cached) && cached is not null)
        {
            return cached;
        }

        // A cancelled reader must not cancel the other viewers or share its session.
        var gate = _loads[(uint)key.GetHashCode() % _loads.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out cached) && cached is not null)
            {
                return cached;
            }

            var (pattern, runs) = await load();
            var lifetime = runs == 0 ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(1);
            return _cache.Set(key, pattern, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(lifetime));
        }
        finally
        {
            gate.Release();
        }
    }

    static async Task<(object Pattern, int Runs)> LoadAsync(DashboardRequest r, string name, int version)
    {
        var recent = await r.Session.ListWorkflowsAsync(r.Caller, new WorkflowListQuery(Name: name, Version: version, State: "completed", Limit: 5), r.Ct);
        var samples = new List<IReadOnlyList<WorkflowStepSummary>>();
        foreach (var run in recent.Items.Where(x => !x.DetailExpired))
        {
            try
            {
                var page = await r.Session.ListWorkflowStepsAsync(r.Caller, run.RunId, 100, null, r.Ct);
                if (page.Next is null)
                {
                    samples.Add(page.Items);
                }
            }
            catch (ManagementDetailExpiredException)
            {
                // Retention won the race between the two reads.
            }
            catch (ManagementNotFoundException)
            {
                // A deleted run contributes no observations.
            }
        }

        // A named step contributes one observation per run. Draw only dependencies
        // present for every occurrence, even across branches and keyed fan-outs.
        var observations = samples.SelectMany(items =>
        {
            var names = items.ToDictionary(s => s.StepId, s => (s.Kind, s.Name));
            return items.GroupBy(s => (s.Kind, s.Name)).Select(group => new
            {
                group.Key,
                Step = group.First(),
                After = group.Select(s => (s.DependsOn ?? []).Where(names.ContainsKey).Select(id => names[id])
                    .Where(key => key != group.Key).ToHashSet()).Aggregate((left, right) =>
                    {
                        left.IntersectWith(right);
                        return left;
                    }),
            });
        });
        var steps = observations.GroupBy(o => o.Key)
            .OrderBy(g => g.Average(o => o.Step.Ordinal))
            .Select(g => new
            {
                g.Key.Name, g.Key.Kind, seen = g.Count(),
                after = g.First().After.Where(key => g.All(o => o.After.Contains(key))).Select(key => new { key.Kind, key.Name }).ToArray(),
                usualMs = g.Select(o => (o.Step.CompletedAt - o.Step.CreatedAt).TotalMilliseconds).Order().ElementAt(g.Count() / 2),
            }).ToArray();
        var result = new { name, version, runs = samples.Count, steps };
        return (result, samples.Count);
    }
}
