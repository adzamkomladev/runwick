using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Runwick.Harness.Engine;
using Runwick.Harness.Workflows;
using Runwick.Hosting;
using Runwick.Protocol;
using Runwick.Telemetry;
using Runwick.Testing;
using Runwick.Workflows;
using T = Runwick.Telemetry.Telemetry;

namespace Runwick.Core.Tests;

/// <summary>
/// WF19 and WF20 in core (24 §19, 18 §3 and §4): the SDK export of a workflow's instruments and spans against the frozen names, units,
/// attribute sets and links; the series cap with a million random workflow and step names; and the collector's workflow gauges with two
/// collectors, a failing sample, a sample that never returns, and three periods of staleness. Runs beside no other engine: the
/// instruments and the names are process-wide.
/// </summary>
[Collection(nameof(TelemetryCollection))]
[Trait("Category", "Pure")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowTelemetrySafetyTests
{
    static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    /// <summary>Step names are admitted per process (18 §3.5): a test that fills the set empties it again.</summary>
    static void ClearStepNames() =>
        ((ConcurrentDictionary<string, byte>)typeof(T).GetField("StepNames", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Clear();

    // ------------------------------------------------------------------ WF20: the series cap

    [Fact]
    [Trait("Case", "WF20")]
    public void A_million_measurements_with_random_workflow_and_step_names_stay_within_the_series_cap()
    {
        ClearStepNames();
        T.WorkflowStarted.ResetForTests();
        T.WorkflowStepAttempts.ResetForTests();
        T.WorkflowDuration.ResetForTests();
        try
        {
            var cap = T.MaxSeries;
            var registered = Enumerable.Range(0, 3_000).Select(i => "wf.cap" + i).ToArray();
            T.RegisterWorkflowNames(registered);
            var random = Enumerable.Range(0, 2_000).Select(_ => "rnd." + Guid.NewGuid().ToString("N")).ToArray();
            var steps = Enumerable.Range(0, 1_000).Select(i => "step-" + i).Concat(["not a step name!", ""]).ToArray();
            var combos = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            long overflow = 0;
            using (var listener = new MeterListener())
            {
                listener.InstrumentPublished = (i, l) =>
                {
                    if (i.Name.StartsWith("runwick.workflow.", StringComparison.Ordinal) || i.Name == "runwick.telemetry.overflow")
                    {
                        l.EnableMeasurementEvents(i);
                    }
                };
                void Seen(Instrument i, ReadOnlySpan<KeyValuePair<string, object?>> tags, long count)
                {
                    if (i.Name == "runwick.telemetry.overflow")
                    {
                        Interlocked.Add(ref overflow, count);
                        return;
                    }

                    var key = string.Join(",", tags.ToArray().Select(t => t.Key + "=" + t.Value));
                    lock (combos)
                    {
                        if (!combos.TryGetValue(i.Name, out var set))
                        {
                            combos[i.Name] = set = new HashSet<string>(StringComparer.Ordinal);
                        }

                        set.Add(key);
                    }
                }

                listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Seen(i, tags, v));
                listener.SetMeasurementEventCallback<double>((i, _, tags, _) => Seen(i, tags, 1));
                listener.Start();
                for (var i = 0; i < 1_000_000; i++)
                {
                    var name = i % 2 == 0 ? registered[(i / 2) % registered.Length] : random[i % random.Length];
                    WorkflowTelemetry.Started(name, "start");
                    T.WorkflowStepAttempts.Add(1, T.StepName(steps[i % steps.Length]), "step", "succeeded");
                    T.WorkflowDuration.Record(1, T.WorkflowName(name), "completed");
                }
            }

            foreach (var instrument in new[] { "runwick.workflow.started", "runwick.workflow.step.attempts", "runwick.workflow.duration" })
            {
                Assert.True(combos[instrument].Count <= cap + 1, $"{instrument}: {combos[instrument].Count} series for a cap of {cap}");
            }

            Assert.True(T.WorkflowStarted.Admitted <= cap && T.WorkflowStepAttempts.Admitted <= cap && T.WorkflowDuration.Admitted <= cap);

            // 3,000 registered names do not fit the cap: the rest share the overflow series. Unregistered names never get a series of their own.
            Assert.Contains("runwick.overflow=True", combos["runwick.workflow.started"]);
            Assert.Contains(combos["runwick.workflow.started"], k => k.Contains("runwick.workflow.name=_other", StringComparison.Ordinal));
            Assert.DoesNotContain(combos["runwick.workflow.started"], k => k.Contains("rnd.", StringComparison.Ordinal));
            Assert.True(overflow > 0);

            // Step names: the first 256 well-formed ones, then _other; a malformed name is _other from the start.
            var stepValues = combos["runwick.workflow.step.attempts"].Select(k => k.Split(',').First(p => p.StartsWith("runwick.workflow.step=", StringComparison.Ordinal))).ToHashSet();
            Assert.Contains("runwick.workflow.step=_other", stepValues);
            Assert.Equal(T.MaxStepNames, stepValues.Count(v => v != "runwick.workflow.step=_other"));
            Assert.DoesNotContain("runwick.workflow.step=not a step name!", stepValues);
        }
        finally
        {
            ClearStepNames();
            T.WorkflowStarted.ResetForTests();
            T.WorkflowStepAttempts.ResetForTests();
            T.WorkflowDuration.ResetForTests();
        }
    }

    // ------------------------------------------------------------------ WF20: collectors and gauges

    sealed class QueueSampler(TimeProvider time) : ITelemetrySampleStore
    {
        public Task<ApplicationSample> SampleAsync(string application, IReadOnlyList<string> queues, CancellationToken ct) =>
            Task.FromResult(new ApplicationSample(time.GetUtcNow(), [], 0, null));
    }

    static WorkflowSample Sample(string queue, DateTimeOffset now) =>
        new([(queue, "waiting", 3L), (queue, "needs_attention", 1L)], [(queue, "ready", now - TimeSpan.FromSeconds(30))], [(queue, 2L)], now);

    static CountingStore WorkflowStore(ConcurrentDictionary<string, int> calls, Func<TimeSpan, CancellationToken, Task<WorkflowSample>> sample) =>
        new(null!, calls) { SampleWith = sample };

    static List<(string Name, double Value, Dictionary<string, string?> Tags)> Observed(TelemetryCapture capture, params string[] collectors)
    {
        capture.Observe();
        return [.. capture.Measurements.Where(m => m.Name.StartsWith("runwick.workflow.", StringComparison.Ordinal) && m.Tags.ContainsKey("runwick.collector")
            && collectors.Contains(m.Tags["runwick.collector"]))];
    }

    [Fact]
    [Trait("Case", "WF20")]
    public async Task Two_collectors_report_the_workflow_gauges_once_each_and_a_failing_sample_goes_absent_after_three_periods()
    {
        await using var e = EngineFixture.Create();
        await e.StartAsync();
        var runtime = e.Services.GetRequiredService<RunwickRuntime>();
        var queue = runtime.Registry.Queues.Order(StringComparer.Ordinal).First();
        var down = false;
        var workflows = WorkflowStore(new ConcurrentDictionary<string, int>(StringComparer.Ordinal),
            (_, _) => down ? throw new StoreUnavailableException("down") : Task.FromResult(Sample(queue, e.Time.GetUtcNow())));
        var period = TimeSpan.FromSeconds(15);
        using var a = new ApplicationMetricsCollector(runtime, new RunwickTelemetryOptions { CollectorName = "wf-a" }, e.Time, NullLogger.Instance,
            new QueueSampler(e.Time), workflows);
        using var b = new ApplicationMetricsCollector(runtime, new RunwickTelemetryOptions { CollectorName = "wf-b" }, e.Time, NullLogger.Instance,
            new QueueSampler(e.Time), workflows);
        await a.StartAsync(CancellationToken.None);
        await b.StartAsync(CancellationToken.None);
        using var capture = new TelemetryCapture();
        await e.RunUntilAsync(() => Observed(capture, "wf-a", "wf-b").Count(m => m.Name == "runwick.workflow.runs") >= 4, Long, "both collectors sampled the workflows");

        // Each collector reports its own series, told apart only by name: the largest of the two is the true value, a sum would double it.
        capture.Measurements.Clear();
        var points = Observed(capture, "wf-a", "wf-b");
        var tag = T.Queue(queue);
        var runs = points.Where(m => m.Name == "runwick.workflow.runs").ToList();
        Assert.Equal(["wf-a", "wf-a", "wf-b", "wf-b"], runs.Select(m => m.Tags["runwick.collector"]!).Order(StringComparer.Ordinal));
        Assert.All(runs.Where(m => m.Tags["runwick.workflow.state"] == "waiting"), m => Assert.Equal(3, m.Value));
        Assert.All(runs.Where(m => m.Tags["runwick.workflow.state"] == "needs_attention"), m => Assert.Equal(1, m.Value));
        Assert.All(runs, m => Assert.Equal(tag, m.Tags["runwick.queue"]));
        var oldest = points.Where(m => m.Name == "runwick.workflow.oldest.age").ToList();
        Assert.Equal(2, oldest.Count);
        Assert.All(oldest, m => Assert.Equal((30d, "ready"), (m.Value, m.Tags["runwick.reason"])));
        var overdue = points.Where(m => m.Name == "runwick.workflow.overdue").ToList();
        Assert.Equal(2, overdue.Count);
        Assert.All(overdue, m => Assert.Equal(2, m.Value));

        // The sample fails: the last values are reported until three periods have passed, then nothing at all (absent, never zero).
        down = true;
        await e.AdvanceAsync(2 * period, TimeSpan.FromSeconds(1));
        capture.Measurements.Clear();
        Assert.NotEmpty(Observed(capture, "wf-a", "wf-b"));
        await e.AdvanceAsync(period + TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
        capture.Measurements.Clear();
        Assert.Empty(Observed(capture, "wf-a", "wf-b"));
        Assert.Equal(2, capture.Measurements.Count(m => m.Name == "runwick.collector.snapshot.age" && m.Tags["runwick.collector"] is "wf-a" or "wf-b"));

        // The store answers again: the series return with the next sample.
        down = false;
        await e.RunUntilAsync(() => Observed(capture, "wf-a", "wf-b").Any(m => m.Name == "runwick.workflow.runs"), Long, "series back after recovery");
        await a.StopAsync(CancellationToken.None);
        await b.StopAsync(CancellationToken.None);
        await e.StopAsync();
    }

    [Fact]
    [Trait("Case", "WF20")]
    public async Task A_workflow_sample_that_never_returns_leaves_the_gauge_callbacks_instant_and_the_series_absent()
    {
        await using var e = EngineFixture.Create();
        await e.StartAsync();
        var runtime = e.Services.GetRequiredService<RunwickRuntime>();
        var queue = runtime.Registry.Queues.Order(StringComparer.Ordinal).First();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var workflows = WorkflowStore(calls, async (_, _) =>
        {
            await gate.Task; // ignores its cancellation token, as a hung driver does
            return Sample(queue, e.Time.GetUtcNow());
        });
        using var collector = new ApplicationMetricsCollector(runtime, new RunwickTelemetryOptions { CollectorName = "wf-stall" }, e.Time, NullLogger.Instance,
            new QueueSampler(e.Time), workflows);
        try
        {
            await collector.StartAsync(CancellationToken.None);
            await e.RunUntilAsync(() => calls.GetValueOrDefault("SampleAsync") >= 1, Long, "the workflow sample was requested");
            await EngineFixture.SettleAsync();
            using var capture = new TelemetryCapture();
            capture.Observe(); // warm-up
            capture.Measurements.Clear();
            var clock = Stopwatch.StartNew();
            var points = Observed(capture, "wf-stall");
            clock.Stop();
            Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(500), $"callbacks took {clock.Elapsed.TotalMilliseconds} ms");
            Assert.Empty(points);
            Assert.Contains(capture.Measurements, m => m.Name == "runwick.collector.snapshot.age" && m.Tags["runwick.collector"] == "wf-stall");
            Assert.Equal(1, calls["SampleAsync"]); // the callbacks asked the store for nothing
        }
        finally
        {
            gate.TrySetResult();
            await collector.StopAsync(CancellationToken.None);
        }
    }

    // ------------------------------------------------------------------ WF19: SDK export

    static readonly Dictionary<string, string> Units = new(StringComparer.Ordinal)
    {
        ["runwick.workflow.started"] = "{run}", ["runwick.workflow.ended"] = "{run}", ["runwick.workflow.resumed"] = "{transition}",
        ["runwick.workflow.parked"] = "{transition}", ["runwick.workflow.step.attempts"] = "{attempt}", ["runwick.workflow.step.resolutions"] = "{step}",
        ["runwick.workflow.step.duration"] = "s", ["runwick.workflow.step.result.size"] = "By", ["runwick.workflow.duration"] = "s",
        ["runwick.workflow.wait.duration"] = "s", ["runwick.workflow.wake.delay"] = "s", ["runwick.workflow.signals"] = "{decision}",
        ["runwick.workflow.interventions"] = "{decision}", ["runwick.workflow.settlement"] = "{decision}", ["runwick.workflow.recovery.decisions"] = "{decision}",
        ["runwick.workflow.replay.mismatches"] = "{decision}", ["runwick.workflow.cleanups"] = "{run}", ["runwick.workflow.history.read.size"] = "By",
        ["runwick.workflow.history.read.duration"] = "s",
    };

    static readonly string[] SpanNames =
    [
        WorkflowTelemetry.StartSpan, WorkflowTelemetry.WakeSpan, WorkflowTelemetry.ActivationSpan, WorkflowTelemetry.StepSpan,
        WorkflowTelemetry.CheckpointSpan, WorkflowTelemetry.SignalSpan,
    ];

    static IEnumerable<KeyValuePair<string, object?>> Tags(OpenTelemetry.Metrics.MetricPoint point)
    {
        foreach (var tag in point.Tags)
        {
            yield return tag;
        }
    }

    static long Sum(List<MetricSnapshot> exported, string name, params (string Key, string Value)[] tags) =>
        exported.Last(m => m.Name == name).MetricPoints
            .Where(p => tags.All(t => Tags(p).Any(x => x.Key == t.Key && (string?)x.Value == t.Value))).Sum(p => p.GetSumLong());

    [Fact]
    [Trait("Case", "WF19")]
    public async Task The_sdk_exports_the_workflow_instruments_and_spans_with_frozen_names_units_attributes_and_links_and_logs_stay_free_of_payloads()
    {
        const string Reason = "sx-refusal-reason-8e21";
        var scripts = new SuiteScripts();
        scripts.Scripts["ok"] = async (_, wf, _) =>
        {
            var paid = await wf.StepAsync("pay", () => Task.FromResult("paid"));
            return paid + ":" + (await wf.WaitForEventAsync<string>("go")).Value;
        };
        scripts.Scripts["retry"] = async (_, wf, _) =>
            (await wf.TryStepAsync("later", () => Task.FromResult(scripts.Hit("later") == 1
                ? StepResult<string>.Retry("busy", TimeSpan.FromSeconds(1)) : StepResult<string>.Succeeded("done")))).Value ?? "";
        scripts.Scripts["kid"] = (_, wf, _) => wf.RunWorkflowAsync("kid", new SuiteWorkflow("leaf"));
        scripts.Scripts["leaf"] = (_, _, _) => Task.FromResult("leaf");
        scripts.Scripts["park"] = async (_, wf, _) => (await wf.WaitForEventAsync<string>("never")).Value ?? "";
        var logs = new LogCapture();
        var exportedMetrics = new List<MetricSnapshot>();
        var exportedSpans = new List<Activity>();
        var services = new ServiceCollection();
        services.AddSingleton(scripts);
        services.AddRunwick(r => r.UseWorkflowHarness().AddWorkflow<SuiteWorkflow, HarnessSuiteHandler>().ConfigureJob<WorkflowActivation>().WithMaxExecutions(3));
        await using var provider = services.BuildServiceProvider();
        var h = provider.GetRequiredService<WorkflowHarness>();
        var prior = T.Logger;
        T.Logger = logs.CreateLogger("Runwick.Telemetry");
        T.RegisterWorkflowNames(["test.suite"]);
        try
        {
            using var meters = Sdk.CreateMeterProviderBuilder().AddRunwickInstrumentation().AddInMemoryExporter(exportedMetrics).Build();
            using var tracer = Sdk.CreateTracerProviderBuilder().AddRunwickInstrumentation().AddInMemoryExporter(exportedSpans).Build();
            using var source = new ActivitySource("wf-b8-caller");
            using var callerListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "wf-b8-caller",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            };
            ActivitySource.AddActivityListener(callerListener);
            WorkflowRunId ok, retry, kid, park;
            ActivityTraceId callerTrace;
            using (var caller = source.StartActivity("caller")!)
            {
                callerTrace = caller.TraceId;
                ok = (await h.StartAsync(new SuiteWorkflow("ok"))).RunId;
                retry = (await h.StartAsync(new SuiteWorkflow("retry"))).RunId;
                kid = (await h.StartAsync(new SuiteWorkflow("kid"))).RunId;
                park = (await h.StartAsync(new SuiteWorkflow("park"))).RunId;
            }

            async Task Until(Func<bool> condition, string what)
            {
                for (var until = DateTime.UtcNow.AddSeconds(30); !condition(); await Task.Delay(5))
                {
                    Assert.True(DateTime.UtcNow < until, "timed out waiting for " + what);
                }
            }

            string State(WorkflowRunId run) => h.Store.Inspect(run.Value)!.Value.State;

            // Success after a wake (the second activation replays the saved step), backoff (a timer wake), a child, and a cancelled wait.
            await h.WaitUntilWaitingAsync(ok, "go");
            await h.SendEventAsync(ok, "go", "yes", "m-1");
            Assert.Equal("paid:yes", (await h.ResultAsync<string>(ok)).Value);
            await Until(() => State(retry) == "waiting", "the retry parked");
            await h.AdvanceTimeAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("done", (await h.ResultAsync<string>(retry)).Value);
            Assert.Equal("leaf", (await h.ResultAsync<string>(kid)).Value);
            await h.WaitUntilWaitingAsync(park, "never");
            await h.CancelAsync(park);
            await Until(() => State(park) == "cancelled", "the cancelled run");

            // A refused operator command (stale revision) logs event 1805 with the operation and code only, never the reason.
            var row = (await h.Store.GetAsync(ok.Value, CancellationToken.None))!;
            await provider.GetRequiredService<IWorkflowControl>().PauseAsync(new WorkflowCommand(Guid.CreateVersion7(), ok.Value, row.Revision + 7,
                new ControlActor("ops@example.test", "Operator", "test", Reason)));

            await Until(() => Ended(meters, exportedMetrics) >= 5, "every run counted as ended");
            tracer.ForceFlush();

            // Instruments: only frozen names with their frozen units, attribute keys inside the frozen set, no identifier as a value.
            var frozen = T.Instruments().ToDictionary(i => i.Name, i => i.Keys.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            foreach (var metric in exportedMetrics.Where(m => m.Name.StartsWith("runwick.workflow.", StringComparison.Ordinal)).GroupBy(m => m.Name).Select(g => g.Last()))
            {
                Assert.True(Units.TryGetValue(metric.Name, out var unit), "unknown instrument " + metric.Name);
                Assert.Equal(unit, metric.Unit);
                foreach (var point in metric.MetricPoints)
                {
                    Assert.All(Tags(point), t => Assert.True(frozen[metric.Name].Contains(t.Key) || t.Key == "runwick.overflow", $"{metric.Name}: attribute {t.Key}"));
                    foreach (var id in new[] { ok, retry, kid, park })
                    {
                        Assert.DoesNotContain(Tags(point), t => t.Value is string s && (s.Contains(id.Value.ToString("D"), StringComparison.OrdinalIgnoreCase)
                            || s.Contains(id.Value.ToString("N"), StringComparison.OrdinalIgnoreCase)));
                    }
                }
            }

            // Counts: five runs started (four by the client, one child), each ended once; the cancelled one is the only cancelled.
            Assert.Equal(5, Sum(exportedMetrics, "runwick.workflow.started"));
            Assert.Equal(5, Sum(exportedMetrics, "runwick.workflow.ended"));
            Assert.Equal(1, Sum(exportedMetrics, "runwick.workflow.ended", ("runwick.outcome", "cancelled")));
            Assert.Equal(4, Sum(exportedMetrics, "runwick.workflow.ended", ("runwick.outcome", "completed")));
            Assert.Equal(1, Sum(exportedMetrics, "runwick.workflow.step.attempts", ("runwick.workflow.step", "pay"))); // the replay did not count it again
            Assert.Equal(2, Sum(exportedMetrics, "runwick.workflow.step.attempts", ("runwick.workflow.step", "later")));
            Assert.True(Sum(exportedMetrics, "runwick.workflow.resumed", ("runwick.reason", "timer")) >= 1);
            Assert.True(Sum(exportedMetrics, "runwick.workflow.resumed", ("runwick.reason", "wake")) >= 1);
            Assert.Contains(exportedMetrics.Last(m => m.Name == "runwick.workflow.wait.duration").MetricPoints, p => Tags(p).Any(t => (string?)t.Value == "retry"));

            // Spans: the six frozen names, internal, no baggage; activations of runs the caller started link to the caller and are not its children.
            var spans = exportedSpans.Where(s => s.OperationName.StartsWith("runwick.workflow.", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(spans);
            Assert.All(spans, s => Assert.Contains(s.OperationName, SpanNames));
            Assert.All(spans, s => Assert.Equal(ActivityKind.Internal, s.Kind));
            Assert.All(spans, s => Assert.Empty(s.Baggage));
            foreach (var run in new[] { ok, retry, kid, park })
            {
                var mine = spans.Where(s => s.OperationName == WorkflowTelemetry.ActivationSpan && (string?)s.GetTagItem("runwick.workflow.run_id") == run.Value.ToString("D")).ToList();
                Assert.NotEmpty(mine);
                Assert.All(mine, s => Assert.Contains(s.Links, l => l.Context.TraceId == callerTrace));
                // Linked, as spec 18 §2.1 says; the harness has no `process` span, so the activation is a child of whatever span the test pump
                // runs under (here the caller's), exactly as production children of `process`. The link is the contract being checked.
            }

            Assert.True(spans.Count(s => s.OperationName == WorkflowTelemetry.ActivationSpan && (string?)s.GetTagItem("runwick.workflow.run_id") == ok.Value.ToString("D")) >= 2);

            // Structured logs: the refused command is event 1805; no line carries the reason or any payload.
            Assert.Contains(logs.Records, r => r.EventId == 1805);
            Assert.DoesNotContain(logs.Records, r => r.Text.Contains(Reason, StringComparison.Ordinal));
        }
        finally
        {
            T.Logger = prior;
        }
    }

    static long Ended(MeterProvider provider, List<MetricSnapshot> exported)
    {
        provider.ForceFlush();
        return exported.LastOrDefault(m => m.Name == "runwick.workflow.ended")?.MetricPoints.Sum(p => p.GetSumLong()) ?? 0;
    }
}
