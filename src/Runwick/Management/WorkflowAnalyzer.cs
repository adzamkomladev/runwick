using Runwick.Workflows;

namespace Runwick.Management;

/// <summary>
/// The run analysis of 24 §19.6, from stored facts only (step attempts, waits, activations) and never from process telemetry:
/// interval unions for totals, and the critical path walked back from the run's end through each join. Pure: the session reads
/// the run (and the child runs the caller may see) and passes them in, so fixed histories can be checked by hand (WF40).
/// </summary>
internal static class WorkflowAnalyzer
{
    /// <summary>Two branches whose ends are this close finished "at once": the join is reported as a tie.</summary>
    static readonly TimeSpan TieWindow = TimeSpan.FromMilliseconds(1);

    /// <summary>Child workflows are expanded this deep; deeper ones count as their parent's blocked interval.</summary>
    public const int MaxChildDepth = 3;

    /// <summary>Waits a workflow intends: visible on the path, never ranked as a performance delay.</summary>
    static bool Intended(string kind) => kind is "wait:sleep" or "wait:event" or "wait:read" or "wait:any" or "wait:all";

    /// <summary>
    /// <paramref name="Op"/>: the step or wait the interval belongs to (its recorded dependencies apply), null for activation queueing.
    /// <paramref name="Child"/>: a child workflow's run ID, whether or not <paramref name="RecordId"/> may name it.
    /// </summary>
    internal sealed record Interval(string Kind, string Label, string? RecordId, DateTimeOffset From, DateTimeOffset To, string? Op = null, Guid? Child = null)
    {
        public double Ms => Math.Max(0, (To - From).TotalMilliseconds);

        public WorkflowDelay Delay => new(Kind, Label, RecordId, Ms, From, To);
    }

    internal sealed record Result(double ElapsedMs, double ActiveMs, IReadOnlyDictionary<string, double> WaitingMs, double BackoffMs, double QueueMs,
        double OtherMs, IReadOnlyList<WorkflowDelay> CriticalPath, IReadOnlyList<WorkflowDelay> Delays, IReadOnlyList<string> Ties,
        IReadOnlyList<string> Gaps, bool Provisional);

    /// <param name="run">The run, read with its detail.</param>
    /// <param name="child">A child run the caller may read with its detail kept, else null.</param>
    /// <param name="visible">Whether the caller may see a child's ID (the ID and the wait kind, <c>job</c> or <c>workflow</c>); a child that is
    /// not, or was not checked, is named by its wait ID instead.</param>
    public static Result Analyze(WorkflowRunRead run, Func<Guid, WorkflowRunRead?> child, Func<Guid, string, bool> visible)
    {
        var h = run.Head;
        var provisional = h.CompletedAt is null;
        var end = h.CompletedAt ?? run.ObservedAt;
        var gaps = new List<string>();
        var intervals = Intervals(run, gaps, visible);
        var elapsed = Math.Max(0, (end - h.CreatedAt).TotalMilliseconds);
        double Union(Func<Interval, bool> pick) => UnionMs(intervals.Where(pick), h.CreatedAt, end);
        var active = Union(i => i.Kind == "step");
        var backoff = Union(i => i.Kind == "backoff");
        var queue = Union(i => i.Kind == "queue");
        var waiting = intervals.Where(i => i.Kind.StartsWith("wait:", StringComparison.Ordinal) || i.Kind == "overdue").Select(i => i.Kind)
            .Distinct(StringComparer.Ordinal).ToDictionary(k => k.StartsWith("wait:", StringComparison.Ordinal) ? k[5..] : k, k => Union(i => i.Kind == k),
                StringComparer.Ordinal);
        var other = Math.Max(0, elapsed - Union(_ => true));
        if (intervals.Where(i => i.Kind == "step").Sum(i => i.Ms) > active + 0.5)
        {
            gaps.Add("parallel_steps_counted_once");
        }

        var ties = new List<string>();
        var path = CriticalPath(intervals, h.CreatedAt, end, ties, gaps, run, child, visible, 0, Edges(run, gaps));
        var complete = !gaps.Any(g => g is "activation_latency_not_recorded" or "unexplained_interval" or "child_interval_mismatch");
        var delays = complete
            ? path.Where(d => !Intended(d.Kind)).OrderByDescending(d => d.Ms).ThenBy(d => d.From).Take(10).ToList()
            : [];
        return new Result(elapsed, active, waiting, backoff, queue, other, path, delays, ties, [.. gaps.Distinct(StringComparer.Ordinal)], provisional);
    }

    /// <summary>The run's recorded intervals in its current generation, clipped to [created, end].</summary>
    static List<Interval> Intervals(WorkflowRunRead run, List<string> gaps, Func<Guid, string, bool> visible)
    {
        var h = run.Head;
        var end = h.CompletedAt ?? run.ObservedAt;
        var steps = run.Steps.ToDictionary(s => s.StepId, StringComparer.Ordinal);
        var list = new List<Interval>();
        if (run.Steps.Any(s => s.Generation < h.Generation))
        {
            gaps.Add("inherited_steps_timed_in_source_generation"); // their bodies ran in an earlier generation: no fresh cost here
        }

        foreach (var g in run.Attempts.Where(a => !steps.TryGetValue(a.StepId, out var s) || s.Generation >= h.Generation).GroupBy(a => a.StepId))
        {
            var label = steps.TryGetValue(g.Key, out var step) ? step.Name : g.Key;
            var ordered = g.OrderBy(a => a.Attempt).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                list.Add(new Interval("step", label, g.Key, ordered[i].StartedAt, ordered[i].EndedAt, g.Key));
                if (i > 0 && ordered[i].StartedAt > ordered[i - 1].EndedAt)
                {
                    list.Add(new Interval("backoff", label, g.Key, ordered[i - 1].EndedAt, ordered[i].StartedAt, g.Key));
                }
            }
        }

        foreach (var w in run.Waits.Where(w => w.State != "retired" && w.Kind is not ("member" or "retry")))
        {
            var to = w.ResolvedAt ?? (w.State == "open" ? end : w.CreatedAt);
            var kind = w.Kind is "job" or "workflow" ? "child" : "wait:" + w.Kind;
            if (w.DueAt is { } due && due < to && w.Kind is not ("job" or "workflow"))
            {
                // The intended part ends at the due time; the rest is a late wake (an activation's queue delay when recorded).
                list.Add(new Interval(kind, w.EventName ?? w.Kind, w.WaitId, w.CreatedAt, due, w.WaitId));
                if (w.State == "open")
                {
                    list.Add(new Interval("overdue", w.EventName ?? w.Kind, w.WaitId, due, to, w.WaitId));
                }
            }
            else
            {
                var record = w.ChildId is { } c && visible(c, w.Kind) ? c.ToString("D") : w.WaitId;
                list.Add(new Interval(kind, kind == "child" ? w.Kind : w.EventName ?? w.Kind, record, w.CreatedAt, to, w.WaitId, w.Kind == "workflow" ? w.ChildId : null));
            }
        }

        if (run.Activations.Count == 0)
        {
            gaps.Add("activation_latency_not_recorded");
        }

        foreach (var a in run.Activations)
        {
            list.Add(new Interval("queue", a.Reason, a.Seq.ToString(System.Globalization.CultureInfo.InvariantCulture), a.EligibleAt, a.ClaimedAt));
        }

        return [.. list.Select(i => i with { From = Max(i.From, h.CreatedAt), To = Min(i.To, end) }).Where(i => i.To > i.From)];
    }

    /// <summary>
    /// The recorded dependencies of the run's steps and waits (24 §19.8), or null when none were recorded: the critical path then
    /// falls back to timing alone and says so (<c>dependencies_not_recorded</c>).
    /// </summary>
    static Dictionary<string, IReadOnlyList<string>?>? Edges(WorkflowRunRead run, List<string> gaps)
    {
        var edges = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
        foreach (var s in run.Steps)
        {
            edges[s.StepId] = s.DependsOn;
        }

        foreach (var w in run.Waits)
        {
            edges[w.WaitId] = w.DependsOn;
        }

        if (edges.Count > 0 && edges.Values.All(d => d is null))
        {
            gaps.Add("dependencies_not_recorded");
            return null;
        }

        return edges;
    }

    /// <summary>
    /// Walks back from <paramref name="end"/>: at each point the interval that finished last (at or before it) determined what came
    /// next, so it joins the path and the walk continues from its start. With recorded dependencies, once the walk is on a step or wait
    /// only that operation and the ones it depended on qualify (activation queueing always does), so a sibling that merely finished
    /// later is never blamed. Time no interval explains is an <c>unrecorded</c> segment. A child workflow's blocked interval is replaced
    /// by the child's own path when the child can be read (never both).
    /// </summary>
    static List<WorkflowDelay> CriticalPath(List<Interval> intervals, DateTimeOffset start, DateTimeOffset end, List<string> ties, List<string> gaps,
        WorkflowRunRead run, Func<Guid, WorkflowRunRead?> child, Func<Guid, string, bool> visible, int depth, Dictionary<string, IReadOnlyList<string>?>? edges)
    {
        var path = new List<WorkflowDelay>();
        var t = end;
        var used = new HashSet<Interval>();
        HashSet<string>? allowed = null; // null: any operation qualifies
        while (t > start)
        {
            var candidates = intervals.Where(i => !used.Contains(i) && i.To <= t && i.From < t
                && (allowed is null || i.Op is null || allowed.Contains(i.Op))).ToList();
            if (candidates.Count == 0)
            {
                path.Add(new WorkflowDelay("unrecorded", "unrecorded", null, (t - start).TotalMilliseconds, start, t));
                gaps.Add("unexplained_interval");
                break;
            }

            var last = candidates.Max(i => i.To);
            var finishing = candidates.Where(i => last - i.To <= TieWindow).OrderBy(i => i.From).ThenBy(i => i.Kind, StringComparer.Ordinal).ToList();
            var pick = finishing[0];
            if (t - last > TieWindow)
            {
                // Between the last recorded interval and the next one: replay, claim or decision time no record covers.
                path.Add(new WorkflowDelay("unrecorded", "unrecorded", null, (t - last).TotalMilliseconds, last, t));
            }

            var rivals = finishing.Skip(1).Where(i => i.Kind == pick.Kind && i.RecordId != pick.RecordId).ToList();
            if (rivals.Count > 0)
            {
                ties.Add(string.Join(",", new[] { pick }.Concat(rivals).Select(i => i.RecordId ?? i.Label)));
            }

            used.Add(pick);
            var sub = depth < MaxChildDepth && pick.Child is { } childId ? child(childId) : null;
            if (sub is not null && Max(sub.Head.CreatedAt, pick.From) > Min(sub.Head.CompletedAt ?? sub.ObservedAt, pick.To))
            {
                // Parent and child are read separately. Never manufacture a start
                // or delivery delay outside the parent's recorded wait.
                gaps.Add("child_interval_mismatch");
                sub = null;
            }

            if (sub is not null)
            {
                // The child's own path inside its blocked interval; the part of the interval outside the child's lifetime stays "child".
                var subGaps = new List<string>();
                var subIntervals = Intervals(sub, subGaps, visible).Select(i => i with { From = Max(i.From, pick.From), To = Min(i.To, pick.To) })
                    .Where(i => i.To > i.From).ToList();
                var subEnd = Min(sub.Head.CompletedAt ?? sub.ObservedAt, pick.To);
                if (pick.To > subEnd)
                {
                    path.Add(new Interval("child", "child_result_delivery", pick.RecordId, subEnd, pick.To).Delay);
                }

                var subStart = Max(sub.Head.CreatedAt, pick.From);
                path.AddRange(CriticalPath(subIntervals, subStart, subEnd, ties, subGaps, sub, child, visible, depth + 1, Edges(sub, subGaps))
                    .Select(d => d with { Label = "child:" + d.Label }));
                if (subStart > pick.From)
                {
                    path.Add(new Interval("child", "child_start", pick.RecordId, pick.From, subStart).Delay);
                }

                gaps.AddRange(subGaps.Where(g => g != "inherited_steps_timed_in_source_generation"));
            }
            else
            {
                path.Add(pick.Delay);
                if (pick.Kind == "child" && pick.Label == "job")
                {
                    gaps.Add("child_job_timings_not_read"); // a child job's own queueing is in the job's attempts, not in workflow records
                }
            }

            if (edges is not null && pick.Op is { } op && edges.GetValueOrDefault(op) is { } dependsOn)
            {
                allowed = [op, .. Through(dependsOn, edges, intervals)];
            }

            t = pick.From;
        }

        return path;
    }

    /// <summary>
    /// The dependencies to follow from an operation: each recorded one, and through one without a surviving interval (an instant wait,
    /// such as an event already in the inbox) the ones it recorded in turn, so the path never loses an earlier step behind it.
    /// </summary>
    static HashSet<string> Through(IReadOnlyList<string> dependsOn, Dictionary<string, IReadOnlyList<string>?> edges, List<Interval> intervals)
    {
        var timed = intervals.Where(i => i.Op is not null).Select(i => i.Op!).ToHashSet(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var todo = new Stack<string>(dependsOn);
        while (todo.TryPop(out var id))
        {
            if (found.Add(id) && !timed.Contains(id) && edges.GetValueOrDefault(id) is { } further)
            {
                foreach (var next in further)
                {
                    todo.Push(next);
                }
            }
        }

        return found;
    }

    /// <summary>Total length of the union of the intervals clipped to [from, to]: overlapping time counts once.</summary>
    public static double UnionMs(IEnumerable<Interval> intervals, DateTimeOffset from, DateTimeOffset to)
    {
        double total = 0;
        DateTimeOffset? curFrom = null, curTo = null;
        foreach (var i in intervals.Select(i => (From: Max(i.From, from), To: Min(i.To, to))).Where(i => i.To > i.From).OrderBy(i => i.From))
        {
            if (curTo is { } ct && i.From <= ct)
            {
                curTo = Max(ct, i.To);
                continue;
            }

            if (curFrom is { } cf)
            {
                total += (curTo!.Value - cf).TotalMilliseconds;
            }

            (curFrom, curTo) = (i.From, i.To);
        }

        return curFrom is { } f ? total + (curTo!.Value - f).TotalMilliseconds : total;
    }

    /// <summary>Nearest-rank percentile of a sorted sample; null below <paramref name="minimum"/> samples (24 §19.6).</summary>
    public static double? Percentile(double[] sorted, double p, int minimum = MinimumSamples) =>
        sorted.Length < Math.Max(1, minimum) ? null : sorted[(int)Math.Min(sorted.Length - 1, Math.Ceiling(p * sorted.Length) - 1)];

    /// <summary>Fewer completed durations than this and a side's percentiles are withheld.</summary>
    public const int MinimumSamples = 5;

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}
