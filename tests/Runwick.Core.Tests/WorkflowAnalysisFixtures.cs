using Runwick.Management;
using Runwick.Workflows;

namespace Runwick.Core.Tests;

/// <summary>
/// WF40 and WF39 (24 §18.4, §19.6): hand-calculated histories for the analysis and the step alignment. Every expected number is worked
/// out in the comment above its test, so a reader can check it without running anything. The analysis is provider-independent: it
/// reads the stored facts (attempts, waits, activations) a store returns, so these fixtures stand for all three stores; the
/// store-facing figures are in tests/Runwick.Harness/Workflows/WorkflowAnalysisTests.cs.
/// </summary>
[Trait("Category", "Pure")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowAnalysisFixtures
{
    static readonly DateTimeOffset T0 = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    static DateTimeOffset Ms(int ms) => T0.AddMilliseconds(ms);

    static WorkflowRunHead Head(Guid id, int createdMs, int? completedMs, int generation = 1) =>
        new(id, "w", 1, "default", "b", completedMs is null ? "running" : "completed", 1, generation, false, null, null, null, null, Ms(createdMs),
            Ms(completedMs ?? createdMs), completedMs is null ? null : Ms(completedMs.Value), null, null, null, null, null, null, null, null, 0);

    // A step with an empty, non-null dependency list: the run "records dependencies", so the path never falls back to timing alone.
    static WorkflowStepRow Step(string id, int generation = 1, string? type = null, params string[] dependsOn) =>
        new(id, 0, "step", id, null, 0, "succeeded", null, null, null, 1, generation, T0, T0, type) { DependsOn = dependsOn };

    static WorkflowRunRead Run(WorkflowRunHead head, WorkflowStepRow[] steps, WorkflowAttemptRow[] attempts, WorkflowWaitRow[] waits,
        WorkflowActivationRow[] activations, int observedMs) =>
        new(head, [], null, null, null, null, new Dictionary<string, string>(), steps, attempts, waits, [], [], [], Ms(observedMs)) { Activations = activations };

    static string[] Path(WorkflowAnalyzer.Result r) => [.. r.CriticalPath.Select(d => d.Kind + ":" + d.Label)];

    /// <summary>
    /// WF40, the plan's literal case. The parent starts two child workflows at 0 s and then, when both are back, does 1 s of work.
    /// Child A finishes at 2 s. Child B runs 8 s: it sat in the queue for 6 s (eligible at 0, claimed at 6 s) and then worked 2 s.
    /// The parent waits for B (the later child) until 8 s and works from 8 s to 9 s.
    ///   elapsed = 9 s (created 0, completed 9 s)         active = 1 s (the parent's own step; children are not its steps)
    ///   path, latest first: the 1 s step, then child B's own path: its 2 s step and its 6 s queue delay. Child A is not on it.
    ///   the three pieces add up to the 9 s (1 + 2 + 6); the largest ranked delay is the 6 s queue.
    /// </summary>
    [Fact]
    [Trait("Case", "WF40")]
    public void Two_overlapping_children_then_one_second_of_work_is_nine_seconds_with_the_six_second_queue_named()
    {
        var (childA, childB) = (Guid.NewGuid(), Guid.NewGuid());
        var a = Run(Head(childA, 0, 2000), [Step("work", dependsOn: [])], [new("work", 1, Ms(0), Ms(2000), "succeeded", null)], [],
            [new(1, Ms(0), Ms(0), "start", null)], 9000);
        var b = Run(Head(childB, 0, 8000), [Step("work", dependsOn: [])], [new("work", 1, Ms(6000), Ms(8000), "succeeded", null)], [],
            [new(1, Ms(0), Ms(6000), "start", null)], 9000); // eligible at 0, claimed at 6 s: 6 s of queueing
        WorkflowWaitRow Child(string id, Guid child, int end) => new(id, "workflow", null, null, "resolved", child, null, null, null, Ms(0), Ms(end), null);
        var parent = Run(Head(Guid.NewGuid(), 0, 9000), [Step("after", dependsOn: ["w1", "w2"])], [new("after", 1, Ms(8000), Ms(9000), "succeeded", null)],
            [Child("w1", childA, 2000), Child("w2", childB, 8000)], [new(1, Ms(0), Ms(0), "start", null), new(2, Ms(8000), Ms(8000), "wake", null)], 9000);

        var r = WorkflowAnalyzer.Analyze(parent, id => id == childA ? a : id == childB ? b : null, (_, _) => true);

        Assert.Equal((9000d, 1000d), (r.ElapsedMs, r.ActiveMs));
        Assert.False(r.Provisional);
        Assert.Equal(["step:after", "step:child:work", "queue:child:start"], Path(r)); // the longer child's path, never A
        Assert.Equal([1000d, 2000d, 6000d], r.CriticalPath.Select(d => d.Ms));
        Assert.Equal(9000d, r.CriticalPath.Sum(d => d.Ms)); // 1 + 2 + 6: nothing counted twice, nothing lost
        Assert.Equal("queue", r.Delays[0].Kind);
        Assert.Equal(6000d, r.Delays[0].Ms);
        Assert.Empty(r.Ties);
        Assert.Empty(r.Gaps);
    }

    /// <summary>
    /// WF40, a planned sleep and a late wake. Step a runs 0 to 1 s, then the run sleeps 60 s (due at 61 s), the wake is eligible at
    /// 61 s but claimed at 61.5 s (500 ms late), and step b works 61.5 s to 62 s.
    ///   elapsed 62 s   active = 1 + 0.5 = 1.5 s   queue = 0.5 s   waiting(sleep) = 60 s   other = 0
    ///   path, latest first: step b, the 0.5 s late-wake queue, the sleep (planned), step a.
    ///   ranked delays leave out the sleep: step a 1 s, then the queue 0.5 s (earlier start wins the tie with step b 0.5 s), step b.
    /// </summary>
    [Fact]
    [Trait("Case", "WF40")]
    public void A_sixty_second_planned_sleep_is_waiting_time_never_a_delay_and_the_late_wake_is()
    {
        var sleep = new WorkflowWaitRow("sw", "sleep", "nap", Ms(61_000), "resolved", null, null, null, null, Ms(1000), Ms(61_000), null) { DependsOn = ["a"] };
        var run = Run(Head(Guid.NewGuid(), 0, 62_000), [Step("a", dependsOn: []), Step("b", dependsOn: ["sw"])],
            [new("a", 1, Ms(0), Ms(1000), "succeeded", null), new("b", 1, Ms(61_500), Ms(62_000), "succeeded", null)], [sleep],
            [new(1, Ms(0), Ms(0), "start", null), new(2, Ms(61_000), Ms(61_500), "wake", "sw")], 62_000);

        var r = WorkflowAnalyzer.Analyze(run, _ => null, (_, _) => true);

        Assert.Equal((62_000d, 1500d, 500d, 0d), (r.ElapsedMs, r.ActiveMs, r.QueueMs, r.OtherMs));
        Assert.Equal(60_000d, r.WaitingMs["sleep"]);
        Assert.Equal(["step:b", "queue:wake", "wait:sleep:nap", "step:a"], Path(r));
        Assert.DoesNotContain(r.Delays, d => d.Kind.StartsWith("wait:", StringComparison.Ordinal)); // intended time is never blamed
        Assert.Equal(["step:a", "queue:wake", "step:b"], r.Delays.Select(d => d.Kind + ":" + d.Label));
        Assert.Equal([1000d, 500d, 500d], r.Delays.Select(d => d.Ms));
    }

    /// <summary>
    /// WF40, nested children. P (0 to 9 s) works 1 s in step "first", then waits for child C until 9 s. C (1 to 9 s) works 1 s in
    /// step "c0" and waits for grandchild G until 9 s. G (2 to 9 s) is queued 4 s (eligible 2 s, claimed 6 s) then works 3 s.
    ///   path, latest first: G's 3 s step, G's 4 s queue, C's 1 s step, P's 1 s step: 3 + 4 + 1 + 1 = 9 s.
    ///   ranked: the 4 s queue, the 3 s step, then the two 1 s steps (earlier start first).
    /// </summary>
    [Fact]
    [Trait("Case", "WF40")]
    public void A_grandchilds_queue_delay_is_found_through_two_levels_of_children()
    {
        var (c, g) = (Guid.NewGuid(), Guid.NewGuid());
        WorkflowWaitRow Child(string id, Guid child, int from) => new(id, "workflow", null, null, "resolved", child, null, null, null, Ms(from), Ms(9000), null);
        var grand = Run(Head(g, 2000, 9000), [Step("g", dependsOn: [])], [new("g", 1, Ms(6000), Ms(9000), "succeeded", null)], [],
            [new(1, Ms(2000), Ms(6000), "start", null)], 9000);
        var child = Run(Head(c, 1000, 9000), [Step("c0", dependsOn: [])], [new("c0", 1, Ms(1000), Ms(2000), "succeeded", null)], [Child("wg", g, 2000)],
            [new(1, Ms(1000), Ms(1000), "start", null)], 9000);
        var parent = Run(Head(Guid.NewGuid(), 0, 9000), [Step("first", dependsOn: [])], [new("first", 1, Ms(0), Ms(1000), "succeeded", null)],
            [Child("wc", c, 1000)], [new(1, Ms(0), Ms(0), "start", null)], 9000);

        var r = WorkflowAnalyzer.Analyze(parent, id => id == c ? child : id == g ? grand : null, (_, _) => true);

        Assert.Equal(["step:child:child:g", "queue:child:child:start", "step:child:c0", "step:first"], Path(r));
        Assert.Equal([3000d, 4000d, 1000d, 1000d], r.CriticalPath.Select(d => d.Ms));
        Assert.Equal(9000d, r.CriticalPath.Sum(d => d.Ms));
        Assert.Equal(["queue", "step", "step", "step"], r.Delays.Select(d => d.Kind));
        Assert.Equal([4000d, 3000d, 1000d, 1000d], r.Delays.Select(d => d.Ms));
        Assert.Empty(r.Gaps);
    }

    /// <summary>
    /// WF39, inherited results: no duplicated replay cost. A fork (generation 2) inherits step a, whose body ran 0 to 1 s in
    /// generation 1; its own step b works 1.5 to 2 s. The activation is eligible at 1 s and claimed at 1.5 s.
    ///   active = 0.5 s (b only, never a's 1 s again)   queue = 0.5 s   the run says a was timed in its source generation.
    /// </summary>
    [Fact]
    [Trait("Case", "WF39")]
    public void An_inherited_step_adds_no_cost_to_the_forks_analysis()
    {
        var run = Run(Head(Guid.NewGuid(), 0, 2000, generation: 2), [Step("a", generation: 1, dependsOn: []), Step("b", generation: 2, dependsOn: [])],
            [new("a", 1, Ms(0), Ms(1000), "succeeded", null), new("b", 1, Ms(1500), Ms(2000), "succeeded", null)], [],
            [new(1, Ms(1000), Ms(1500), "start", null)], 2000);

        var r = WorkflowAnalyzer.Analyze(run, _ => null, (_, _) => true);

        Assert.Equal((500d, 500d), (r.ActiveMs, r.QueueMs));
        Assert.Contains("inherited_steps_timed_in_source_generation", r.Gaps);
        Assert.DoesNotContain(r.CriticalPath, d => d.Label == "a");
    }

    /// <summary>
    /// WF39, the step alignment of a comparison. Side A has five runs, side B five. Every A run has "charge" (a string result) and
    /// "legacy"; every B run has "charge" (now an int) and "notify". Each run's step time is its summed tries.
    ///   charge: in 5 and 5 runs, result types differ                        -> contract_changed
    ///   legacy: in the 5 A runs only                                        -> removed
    ///   notify: in the 5 B runs only                                        -> new
    ///   median of charge in A: tries of 100, 200, 300, 400, 500 ms -> sorted, nearest rank 0.5 of 5 = the 3rd = 300
    ///   median of charge in B: tries of 10, 20, 30, 40, 50 ms      -> 30
    ///   a step with a retry sums its tries: "legacy" in the first A run is 100 + 100 = 200 ms
    ///   a side with fewer than five runs gets no median (withheld, not guessed)
    /// </summary>
    [Fact]
    [Trait("Case", "WF39")]
    public void Alignment_marks_changed_removed_and_new_steps_and_sums_retries_into_a_medians_with_five_samples()
    {
        WorkflowRunRead Sample(bool sideA, int chargeMs)
        {
            WorkflowStepRow[] steps = sideA
                ? [Step("charge", type: "System.String", dependsOn: []), Step("legacy", type: "System.String", dependsOn: [])]
                : [Step("charge", type: "System.Int32", dependsOn: []), Step("notify", type: "System.String", dependsOn: [])];
            var other = sideA ? "legacy" : "notify";
            var tries = new List<WorkflowAttemptRow> { new("charge", 1, Ms(0), Ms(chargeMs), "succeeded", null) };
            tries.Add(new(other, 1, Ms(1000), Ms(1100), "retry", null));
            tries.Add(new(other, 2, Ms(1200), Ms(1300), "succeeded", null)); // 100 + 100 ms
            return Run(Head(Guid.NewGuid(), 0, 2000), steps, [.. tries], [], [new(1, Ms(0), Ms(0), "start", null)], 2000);
        }

        var a = Enumerable.Range(1, 5).Select(i => Sample(true, i * 100)).ToList();
        var b = Enumerable.Range(1, 5).Select(i => Sample(false, i * 10)).ToList();

        var rows = ManagementSession.Align(a.SelectMany(WorkflowAlignmentSample.From), b.SelectMany(WorkflowAlignmentSample.From)).ToDictionary(r => r.Name);

        Assert.Equal(["charge", "legacy", "notify"], rows.Keys.Order(StringComparer.Ordinal));
        static (string, int, int, double?, double?) Row(WorkflowStepAlignment r) => (r.Change, r.ARuns, r.BRuns, r.AP50Ms, r.BP50Ms);
        Assert.Equal(("contract_changed", 5, 5, (double?)300, (double?)30), Row(rows["charge"]));
        Assert.Equal(("removed", 5, 0, (double?)200, (double?)null), Row(rows["legacy"]));
        Assert.Equal(("new", 0, 5, (double?)null, (double?)200), Row(rows["notify"]));

        // Four runs a side: no median is offered for any step.
        var sparse = ManagementSession.Align(a.Take(4).SelectMany(WorkflowAlignmentSample.From), b.Take(4).SelectMany(WorkflowAlignmentSample.From));
        Assert.All(sparse, r => Assert.True(r.AP50Ms is null && r.BP50Ms is null, r.Name));
    }
}
