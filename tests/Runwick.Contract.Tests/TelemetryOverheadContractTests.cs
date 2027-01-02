using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Workflows;

namespace Runwick.Contract.Tests;

/// <summary>
/// OBS-11 (18 §10) on every driver, ported from Runwick.Postgres.Tests.TelemetryOverheadTests: the same worker load with
/// telemetry off and with listeners that record every span and measurement (standing in for the SDK's in-memory exporter).
/// Numbers are written to the test output; the throughput bar is enforced when RUNWICK_OBS11_ENFORCE=1 (18 §10: numbers are recorded,
/// not promised for other hosts).
/// </summary>
[Trait("Category", "Perf")]
[Trait("Item", "SP-028")]
[Collection(nameof(ProcessUsageCollection))]
public sealed class TelemetryOverheadContractTests(ITestOutputHelper output)
{
    const int Jobs = 300;
    const int Concurrency = 16;

    sealed record Run(string Mode, double JobsPerSecond, double AttemptP50, double AttemptP99, double BytesPerJob, int Spans, long Measurements,
        double MinMarginSeconds, double StopMarginSeconds, double ExecutionP50, double ExecutionP99, double SettlementP50, double SettlementP99);

    /// <summary>Everything an in-memory exporter would keep: each ended span and each measurement with its tag set.</summary>
    sealed class Recorder : IDisposable
    {
        readonly ActivityListener _spans;
        readonly MeterListener _meters;
        readonly Timer? _collect;
        public readonly ConcurrentQueue<Activity> Spans = new();
        public readonly ConcurrentDictionary<string, double> Series = new(StringComparer.Ordinal);
        public long Measurements;
        public double MinMargin = double.MaxValue;

        public Recorder(string mode)
        {
            _spans = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Runwick",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Spans.Enqueue,
            };
            if (mode != "metrics")
            {
                ActivitySource.AddActivityListener(_spans);
            }

            _meters = new MeterListener
            {
                InstrumentPublished = (i, l) =>
                {
                    if (i.Meter.Name == "Runwick")
                    {
                        l.EnableMeasurementEvents(i);
                    }
                },
            };
            _meters.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
            _meters.SetMeasurementEventCallback<double>((i, v, tags, _) =>
            {
                Add(i, v, tags);
                if (i.Name == "runwick.lease.margin")
                {
                    lock (Series)
                    {
                        MinMargin = Math.Min(MinMargin, v);
                    }
                }
            });
            if (mode != "spans")
            {
                _meters.Start();
                // A periodic reader collects observable instruments once a second.
                _collect = new Timer(_ => _meters.RecordObservableInstruments(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
        }

        void Add(Instrument i, double v, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            Interlocked.Increment(ref Measurements);
            var key = i.Name;
            foreach (var t in tags)
            {
                key += "|" + t.Key + "=" + t.Value;
            }

            Series.AddOrUpdate(key, v, (_, s) => s + v);
        }

        public void Dispose()
        {
            _collect?.Dispose();
            _meters.Dispose();
            _spans.Dispose();
        }
    }

    static double Percentile(List<double> sorted, double p) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];

    // Measure both jobs and workflow activations at the same durable boundary.
    // The handler returning is too early and a polling interval adds up to 20 ms.
    sealed class Settlements
    {
        public readonly ConcurrentDictionary<Guid, (double Execution, double Settlement, double Margin, long End)> ByJob = new();
        int _duplicates;
        public int Duplicates => Volatile.Read(ref _duplicates);

        public Settlements(WorkerHost w)
        {
            var engine = w.Engine;
            var events = engine.Hooks.Event;
            engine.Hooks.Event = (name, entry) =>
            {
                events?.Invoke(name, entry);
                if (name is not ("completionCommitted" or "finished" or "finishReplayed") || entry is null)
                {
                    return;
                }

                var now = engine.Clock.Now;
                var finish = name == "completionCommitted" ? entry.Staged?.Command : entry.FinishCommand;
                if (entry.Deadline is { } deadline && entry.ExecutionStartedAt is { } start && finish is not null)
                {
                    var execution = finish.Body.ExecutionElapsed;
                    if (!ByJob.TryAdd(entry.Reserved.Position.JobId, (execution.TotalMilliseconds, (now - start - execution).TotalMilliseconds,
                        (deadline - now).TotalMilliseconds, Stopwatch.GetTimestamp())))
                    {
                        Interlocked.Increment(ref _duplicates);
                    }
                }
            };
        }
    }

    long _done;

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "OBS-11")]
    [Trait("Case", "WF22")]
    public async Task Workflow_activation_telemetry_overhead_and_lease_margin(StoreKind kind)
    {
        var enforce = Environment.GetEnvironmentVariable("RUNWICK_OBS11_ENFORCE") == "1";
        if (!enforce && Environment.GetEnvironmentVariable("RUNWICK_WF_OBS11") != "1")
        {
            Assert.Skip("set RUNWICK_WF_OBS11=1 for the paired workflow telemetry screen");
        }

        // Longer arms and identical modes diagnose noise on development hosts.
        // Never allow a control to stand in for the reference-host check.
        var mode = Environment.GetEnvironmentVariable("RUNWICK_WF_OBS11_LISTENER") ?? "on";
        Assert.Contains(mode, new[] { "on", "off", "spans", "metrics" });
        if (enforce)
        {
            Assert.Equal("on", mode);
        }

        var size = Environment.GetEnvironmentVariable("RUNWICK_WF_OBS11_COUNT");
        var count = size is null ? Jobs : int.Parse(size, CultureInfo.InvariantCulture);
        Assert.InRange(count, Jobs, 50_000);
        await Measure("warmup", 30);
        var off = await Measure("off", count);
        var on = await Measure(mode, count);
        var on2 = await Measure(mode, count);
        var off2 = await Measure("off", count);
        var ratio = Math.Sqrt(on / off * (on2 / off2));
        output.WriteLine(FormattableString.Invariant($"{kind} {mode}/off: {on / off:F3}, {on2 / off2:F3}; geometric mean {ratio:F3}; enforced={enforce}"));
        if (enforce)
        {
            Assert.True(ratio >= 0.9, $"{kind}: workflow telemetry throughput ratio {ratio:F3}");
        }

        async Task<double> Measure(string mode, int count)
        {
            var ct = TestContext.Current.CancellationToken;
            await using var f = await DriverFixture.StartAsync("wf_obs_" + Guid.NewGuid().ToString("N")[..8], kind);
            var scripts = new SuiteScripts();
            scripts.Scripts["one"] = async (_, wf, _) => await wf.StepAsync("charge", () =>
            {
                scripts.Hit("body");
                return Task.FromResult("paid");
            });
            await using var w = WorkerHost.Create(f.ClientConnectionString("obs11"), f.Application, f.Faults, Concurrency,
                divisor: 1, services: s => s.AddSingleton(scripts), configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>());
            var client = WorkflowSuite.Client(w);
            var ids = new List<WorkflowRunId>();
            for (var i = 0; i < count; i++)
            {
                ids.Add((await client.StartAsync(new SuiteWorkflow("one", i), ct: ct)).RunId);
            }

            var engine = w.Engine;
            var samples = new Settlements(w);
            using var recorder = mode is "on" or "spans" or "metrics" ? new Recorder(mode) : null;
            var allocated = GC.GetTotalAllocatedBytes();
            var began = Stopwatch.GetTimestamp();
            await w.StartAsync();
            try
            {
                await WorkerHost.WaitUntil(() => samples.ByJob.Count >= count, TimeSpan.FromMinutes(5), mode + " workflow settlements");
            }
            catch (TimeoutException)
            {
                output.WriteLine($"{mode}: {samples.ByJob.Count}/{count} settlements, {scripts.Count("body")} bodies, {samples.Duplicates} repeated settlements");
                output.WriteLine(string.Join(", ", w.Events.GroupBy(e => e.Name).Select(g => $"{g.Key}={g.Count()}")));
                output.WriteLine(string.Join(Environment.NewLine, engine.Health().Diagnostics));
                throw;
            }

            var bytes = (GC.GetTotalAllocatedBytes() - allocated) / (double)count;
            await w.StopAsync();
            Assert.Equal(count, samples.ByJob.Count);
            Assert.Equal(0, samples.Duplicates);
            Assert.Equal(count, scripts.Count("body"));
            var completed = samples.ByJob.Values;
            var rate = count / Stopwatch.GetElapsedTime(began, completed.Max(x => x.End)).TotalSeconds;
            var execution = completed.Select(x => x.Execution).Order().ToList();
            var settle = completed.Select(x => x.Settlement).Order().ToList();
            var margin = Math.Min(completed.Min(x => x.Margin), (recorder?.MinMargin ?? double.MaxValue) * 1000);
            var stop = engine.Settings.StopMargin.TotalMilliseconds;
            output.WriteLine(FormattableString.Invariant(
                $"{kind} {mode} n={count} wf/s={rate:F2} execution p50/p99 ms={Percentile(execution, .5):F2}/{Percentile(execution, .99):F2} settlement p50/p99 ms={Percentile(settle, .5):F2}/{Percentile(settle, .99):F2} bytes/wf={bytes:F0} minMarginMs={margin:F2} stopMarginMs={stop:F2}"));
            if (recorder is not null)
            {
                Assert.Equal(mode == "metrics" ? 0 : count, recorder.Spans.Count(a => a.OperationName == "runwick.workflow.activation"));
                Assert.Equal(mode != "spans", recorder.Series.Keys.Any(k => k.StartsWith("runwick.workflow.", StringComparison.Ordinal)));
            }

            if (enforce && mode != "warmup")
            {
                Assert.True(margin >= stop, $"minimum margin {margin} ms below {stop} ms");
            }

            foreach (var id in ids)
            {
                Assert.Equal("paid", (await client.WaitForResultAsync<string>(id, ct).WaitAsync(TimeSpan.FromSeconds(10), ct)).Value);
            }

            return rate;
        }
    }

    async Task<Run> RunAsync(DriverFixture f, string mode)
    {
        var tag = mode + Guid.NewGuid().ToString("N")[..6];
        await using var w = WorkerHost.Create(f.ClientConnectionString("obs11"), f.Application, f.Faults, Concurrency);
        var ids = new HashSet<Guid>();
        for (var i = 0; i < Jobs; i++)
        {
            Assert.True(ids.Add((await w.DispatchAsync(tag + "-" + i)).JobId.Value));
        }

        var samples = new Settlements(w);
        using var recorder = mode == "on" ? new Recorder(mode) : null;
        var allocated = GC.GetTotalAllocatedBytes();
        var began = Stopwatch.GetTimestamp();
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => samples.ByJob.Count >= Jobs, TimeSpan.FromMinutes(5), mode + " settlements");
        var bytes = (GC.GetTotalAllocatedBytes() - allocated) / (double)Jobs;
        await w.StopAsync();
        Assert.Equal(0, samples.Duplicates);
        Assert.True(ids.SetEquals(samples.ByJob.Keys));
        Assert.Equal(Jobs, w.Script.Completed.Count);
        Assert.All(w.Script.Completed.Values, executions => Assert.Equal(1, executions));
        _done += Jobs;

        // The fixture is shared across short arms. A time window can include
        // earlier warm-up or comparison attempts, so match the dispatch IDs.
        var model = (await f.ReadCommittedSnapshot()).Model;
        Assert.Equal(_done, model.Jobs.Count(j => j.State == "succeeded"));
        var latency = model.Attempts.Where(a => ids.Contains(a.JobId) && a.BegunAt is not null && a.ClosedAt is not null)
            .Select(a => (a.ClosedAt!.Value - a.BegunAt!.Value).TotalMilliseconds).Order().ToList();
        Assert.Equal(Jobs, latency.Count);
        var completed = samples.ByJob.Values;
        var elapsed = Stopwatch.GetElapsedTime(began, completed.Max(x => x.End)).TotalSeconds;
        var execution = completed.Select(x => x.Execution).Order().ToList();
        var settle = completed.Select(x => x.Settlement).Order().ToList();
        var margin = Math.Min(completed.Min(x => x.Margin) / 1000, recorder?.MinMargin ?? double.MaxValue);
        return new Run(mode, Jobs / elapsed, Percentile(latency, 0.5), Percentile(latency, 0.99), bytes, recorder?.Spans.Count ?? 0, recorder?.Measurements ?? 0,
            margin, w.Engine.Settings.StopMargin.TotalSeconds, Percentile(execution, .5), Percentile(execution, .99), Percentile(settle, .5), Percentile(settle, .99));
    }

    [Theory]
    [MemberData(nameof(CoreContractTests.Kinds), MemberType = typeof(CoreContractTests))]
    [Trait("Case", "OBS-11")]
    public async Task Telemetry_on_keeps_at_least_ninety_percent_of_the_throughput_of_telemetry_off(StoreKind kind)
    {
        await using var f = await DriverFixture.StartAsync("obs11_" + Guid.NewGuid().ToString("N")[..8], kind);
        await RunAsync(f, "warmup");
        var runs = new List<Run>();
        foreach (var mode in (Environment.GetEnvironmentVariable("RUNWICK_OBS11_MODES") ?? "off,on,off,on").Split(","))
        {
            runs.Add(await RunAsync(f, mode));
        }

        foreach (var r in runs)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{kind} {r.Mode,-4} {r.JobsPerSecond,8:F1} jobs/s  attempt p50/p99 {r.AttemptP50:F1}/{r.AttemptP99:F1} ms  {r.BytesPerJob / 1024:F1} KiB/job  spans {r.Spans}  measurements {r.Measurements}  execution p50/p99 {r.ExecutionP50:F2}/{r.ExecutionP99:F2} ms  settlement p50/p99 {r.SettlementP50:F2}/{r.SettlementP99:F2} ms  min margin {r.MinMarginSeconds:F2} s  stop margin {r.StopMarginSeconds:F2} s"));
        }

        var off = runs.Where(r => r.Mode == "off").Max(r => r.JobsPerSecond);
        var on = runs.Where(r => r.Mode == "on").Max(r => r.JobsPerSecond);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{kind} best on / best off = {on / off:P1}"));
        Assert.True(runs.Where(r => r.Mode == "on").All(r => r.Spans > 0 && r.Measurements > 0), "the listeners saw nothing");
        // shortcut: on a shared, loaded host run-to-run noise (±50 %) exceeds the 10 % bar, so the bar is enforced only
        // when RUNWICK_OBS11_ENFORCE=1 (a quiet, reference host); elsewhere the numbers are recorded, as 18 §10 allows.
        if (Environment.GetEnvironmentVariable("RUNWICK_OBS11_ENFORCE") == "1")
        {
            Assert.All(runs, r => Assert.True(r.MinMarginSeconds >= r.StopMarginSeconds));
            Assert.True(on >= 0.9 * off, $"{kind}: telemetry-on throughput {on:F1} jobs/s is below 90 % of off ({off:F1} jobs/s)");
        }
    }
}
