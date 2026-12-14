using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Core.Tests;

/// <summary>WF40 (24 §19.6): the analysis rules on a fixed history whose answer is worked out by hand.</summary>
[Trait("Category", "Pure")]
[Trait("Item", "WF-B7")]
public sealed class WorkflowAnalyzerTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    static DateTimeOffset Ms(int ms) => T0.AddMilliseconds(ms);

    static WorkflowRunRead Run(int bEnd, DateTimeOffset? completed = null)
    {
        var head = new WorkflowRunHead(Guid.NewGuid(), "w", 1, "default", "b", completed is null ? "running" : "completed", 1, 1, false, null, null, null, null,
            T0, Ms(7000), completed, null, null, null, null, null, null, null, null, 0);
        WorkflowStepRow Step(string id) => new(id, 0, "step", id, null, 0, "succeeded", null, null, null, 1, 1, T0, T0, null);
        return new WorkflowRunRead(head, [], null, null, null, null, new Dictionary<string, string>(), [Step("a"), Step("b"), Step("c")],
            [
                new("a", 1, Ms(100), Ms(600), "succeeded", null),
                new("b", 1, Ms(100), Ms(bEnd), "succeeded", null),
                new("c", 1, Ms(5700), Ms(5800), "exception", null),
                new("c", 2, Ms(6800), Ms(6900), "succeeded", null),
            ],
            [new("w1", "event", "approval", null, "resolved", null, null, null, null, Ms(600), Ms(5600), null)], [], [], [], Ms(8000))
        {
            Activations = [new(1, T0, Ms(100), "start", null), new(2, Ms(5600), Ms(5700), "wake", null)],
        };
    }

    [Fact]
    public void Totals_are_unions_and_the_critical_path_walks_back_through_the_join()
    {
        var a = WorkflowAnalyzer.Analyze(Run(400, Ms(7000)), _ => null, (_, _) => true);

        // Steps a and b overlap: active time counts their union once (500 ms), plus c's two tries.
        Assert.Equal((7000d, 700d, 1000d, 200d), (a.ElapsedMs, a.ActiveMs, a.BackoffMs, a.QueueMs));
        Assert.Equal(5000d, a.WaitingMs["event"]);
        Assert.Equal(100d, a.OtherMs); // 6900 → 7000: the final commit, which no record covers
        Assert.False(a.Provisional);
        Assert.Contains("parallel_steps_counted_once", a.Gaps);

        // Latest first: commit gap, c try 2, back-off, c try 1, wake queue, the event wait, a (it ended after b), start queue.
        Assert.Equal(["unrecorded", "step:c", "backoff:c", "step:c", "queue:wake", "wait:event:approval", "step:a", "queue:start"],
            a.CriticalPath.Select(d => d.Kind + ":" + d.Label).Select(s => s.Replace("unrecorded:unrecorded", "unrecorded", StringComparison.Ordinal)));
        Assert.Empty(a.Ties);

        // Ranked delays never include the intended event wait; the back-off is the largest.
        Assert.DoesNotContain(a.Delays, d => d.Kind.StartsWith("wait:", StringComparison.Ordinal));
        Assert.Equal("backoff", a.Delays[0].Kind);
    }

    [Fact]
    public void A_join_whose_branches_end_together_is_a_tie_and_an_open_run_is_provisional()
    {
        var a = WorkflowAnalyzer.Analyze(Run(600), _ => null, (_, _) => true);
        Assert.Equal("a,b", Assert.Single(a.Ties));
        Assert.True(a.Provisional);
        Assert.Equal(8000d, a.ElapsedMs);
    }

    [Fact]
    public void Without_activation_timings_no_delay_is_ranked()
    {
        var a = WorkflowAnalyzer.Analyze(Run(400, Ms(7000)) with { Activations = [] }, _ => null, (_, _) => true);
        Assert.Contains("activation_latency_not_recorded", a.Gaps);
        Assert.Empty(a.Delays);
        Assert.NotEmpty(a.CriticalPath);
    }

    [Fact]
    public void Recorded_dependencies_keep_the_path_on_what_the_step_waited_for_and_timing_alone_is_flagged()
    {
        // d was called after the handler had b's result only; a (a sibling it never awaited) happened to end later.
        var head = new WorkflowRunHead(Guid.NewGuid(), "w", 1, "default", "b", "completed", 1, 1, false, null, null, null, null,
            T0, Ms(800), Ms(800), null, null, null, null, null, null, null, null, 0);
        WorkflowStepRow Step(string id, params string[] dependsOn) => new(id, 0, "step", id, null, 0, "succeeded", null, null, null, 1, 1, T0, T0, null)
        {
            DependsOn = dependsOn,
        };
        var run = new WorkflowRunRead(head, [], null, null, null, null, new Dictionary<string, string>(), [Step("a"), Step("b"), Step("d", "b")],
            [
                new("a", 1, Ms(100), Ms(600), "succeeded", null),
                new("b", 1, Ms(100), Ms(400), "succeeded", null),
                new("d", 1, Ms(700), Ms(800), "succeeded", null),
            ], [], [], [], [], Ms(900))
        {
            Activations = [new(1, T0, Ms(100), "start", null)],
        };
        static string[] Path(WorkflowAnalyzer.Result r) => [.. r.CriticalPath.Select(d => d.Kind + ":" + d.Label)];

        var recorded = WorkflowAnalyzer.Analyze(run, _ => null, (_, _) => true);
        Assert.Equal(["step:d", "unrecorded:unrecorded", "step:b", "queue:start"], Path(recorded));
        Assert.DoesNotContain("dependencies_not_recorded", recorded.Gaps);

        var timed = WorkflowAnalyzer.Analyze(run with { Steps = [.. run.Steps.Select(st => st with { DependsOn = null })] }, _ => null, (_, _) => true);
        Assert.Equal(["step:d", "unrecorded:unrecorded", "step:a", "queue:start"], Path(timed));
        Assert.Contains("dependencies_not_recorded", timed.Gaps);
    }

    [Fact]
    public void The_path_follows_dependencies_through_an_instant_wait()
    {
        // a -> approval (already in the inbox: created and resolved at once) -> d; x is a sibling nothing waited for that ended later.
        var head = new WorkflowRunHead(Guid.NewGuid(), "w", 1, "default", "b", "completed", 1, 1, false, null, null, null, null,
            T0, Ms(800), Ms(800), null, null, null, null, null, null, null, null, 0);
        WorkflowStepRow Step(string id, params string[] dependsOn) => new(id, 0, "step", id, null, 0, "succeeded", null, null, null, 1, 1, T0, T0, null)
        {
            DependsOn = dependsOn,
        };
        var run = new WorkflowRunRead(head, [], null, null, null, null, new Dictionary<string, string>(), [Step("a"), Step("x"), Step("d", "w1")],
            [
                new("a", 1, Ms(100), Ms(400), "succeeded", null),
                new("x", 1, Ms(100), Ms(600), "succeeded", null),
                new("d", 1, Ms(700), Ms(800), "succeeded", null),
            ],
            [new("w1", "event", "approval", null, "resolved", null, null, null, null, Ms(400), Ms(400), null) { DependsOn = ["a"] }], [], [], [], Ms(900))
        {
            Activations = [new(1, T0, Ms(100), "start", null)],
        };

        var path = WorkflowAnalyzer.Analyze(run, _ => null, (_, _) => true).CriticalPath.Select(d => d.Kind + ":" + d.Label).ToList();
        Assert.Contains("step:a", path);
        Assert.DoesNotContain("step:x", path);
    }

    [Fact]
    public void A_child_the_caller_may_not_see_is_named_by_its_wait_on_the_path_and_in_ties()
    {
        var (seen, hidden, job) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var head = new WorkflowRunHead(Guid.NewGuid(), "w", 1, "default", "b", "completed", 1, 1, false, null, null, null, null,
            T0, Ms(5000), Ms(5000), null, null, null, null, null, null, null, null, 0);
        WorkflowWaitRow Child(string id, string kind, Guid child) => new(id, kind, null, null, "resolved", child, null, null, null, Ms(100), Ms(5000), null);
        var run = new WorkflowRunRead(head, [], null, null, null, null, new Dictionary<string, string>(), [], [],
            [Child("w-seen", "workflow", seen), Child("w-hidden", "workflow", hidden), Child("w-job", "job", job)], [], [], [], Ms(5000))
        {
            Activations = [new(1, T0, Ms(100), "start", null)],
        };

        // Only the first child run is visible; the hidden run and the job (no Jobs.Read everywhere) are their waits.
        var a = WorkflowAnalyzer.Analyze(run, _ => null, (id, kind) => kind == "workflow" && id == seen);
        var text = string.Join("|", a.CriticalPath.Concat(a.Delays).Select(d => d.RecordId).Concat(a.Ties));
        Assert.Contains(seen.ToString("D"), text, StringComparison.Ordinal);
        Assert.DoesNotContain(hidden.ToString("D"), text, StringComparison.Ordinal);
        Assert.DoesNotContain(job.ToString("D"), text, StringComparison.Ordinal);
        Assert.Contains("w-hidden", Assert.Single(a.Ties), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-3000, -1000)]
    [InlineData(8000, 9000)]
    public void A_child_snapshot_outside_the_blocked_interval_cannot_extend_the_parent_path(int created, int completed)
    {
        var parent = Run(400, Ms(7000));
        var id = Guid.NewGuid();
        parent = parent with
        {
            Steps = [],
            Attempts = [],
            Activations = [new(1, T0, Ms(1000), "start", null)],
            Waits = [new("child", "workflow", null, null, "resolved", id, null, null, null, Ms(1000), Ms(7000), null)],
        };
        var child = parent with
        {
            Head = parent.Head with { RunId = id, CreatedAt = Ms(created), CompletedAt = Ms(completed) },
            Activations = [new(1, Ms(created), Ms(completed), "start", null)],
            Waits = [],
        };
        var a = WorkflowAnalyzer.Analyze(parent, _ => child, (_, _) => true);
        Assert.Equal(a.ElapsedMs, a.CriticalPath.Sum(d => d.Ms));
        Assert.Equal([6000d, 1000d], a.CriticalPath.Select(d => d.Ms));
        Assert.Equal((Ms(1000), Ms(7000)), (a.CriticalPath[0].From, a.CriticalPath[0].To));
        Assert.Contains("child_interval_mismatch", a.Gaps);
        Assert.Empty(a.Delays);

        // A wider snapshot still explains just the six seconds inside the wait.
        var wider = child with
        {
            Head = child.Head with { CreatedAt = T0, CompletedAt = Ms(9000) },
            Activations = [new(1, T0, Ms(9000), "start", null)],
        };
        var clipped = WorkflowAnalyzer.Analyze(parent, _ => wider, (_, _) => true);
        Assert.DoesNotContain("child_interval_mismatch", clipped.Gaps);
        Assert.Equal(("child:start", 6000d), (clipped.Delays[0].Label, clipped.Delays[0].Ms));
        Assert.Equal(clipped.ElapsedMs, clipped.CriticalPath.Sum(d => d.Ms));
    }

    [Fact]
    public void Percentiles_use_the_raw_sample_and_need_five_values()
    {
        Assert.Null(WorkflowAnalyzer.Percentile([1, 2, 3, 4], 0.5));
        Assert.Equal(3, WorkflowAnalyzer.Percentile([1, 2, 3, 4, 5], 0.5));
        Assert.Equal(5, WorkflowAnalyzer.Percentile([1, 2, 3, 4, 5], 0.95));
    }
}
