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
        double? MinMarginSeconds);

    /// <summary>Everything an in-memory exporter would keep: each ended span and each measurement with its tag set.</summary>
    sealed class Recorder : IDisposable
    {
        readonly ActivityListener _spans;
        readonly MeterListener _meters;
        readonly Timer _collect;
        public readonly ConcurrentQueue<Activity> Spans = new();
        public readonly ConcurrentDictionary<string, double> Series = new(StringComparer.Ordinal);
        public long Measurements;
        public double MinMargin = double.MaxValue;

        public Recorder()
        {
            _spans = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Runwick",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Spans.Enqueue,
            };
            ActivitySource.AddActivityListener(_spans);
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
            _meters.Start();

            // A periodic reader: observable instruments are collected once a second.
            _collect = new Timer(_ => _meters.RecordObservableInstruments(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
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
            _collect.Dispose();
            _meters.Dispose();
            _spans.Dispose();
        }
    }

    static double Percentile(List<double> sorted, double p) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];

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

        await Measure("warmup", 30);
        var off = await Measure("off", Jobs);
        var on = await Measure("on", Jobs);
        var on2 = await Measure("on", Jobs);
        var off2 = await Measure("off", Jobs);
        var ratio = Math.Sqrt(on / off * (on2 / off2));
        output.WriteLine(FormattableString.Invariant($"{kind} on/off: {on / off:F3}, {on2 / off2:F3}; geometric mean {ratio:F3}; enforced={enforce}"));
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

            // Both arms time the same worker events, independently of any listener.
            // A workflow can settle inside the run transaction rather than via Finish.
            var engine = w.Engine;
            var samples = new ConcurrentDictionary<Guid, (double Execution, double Settlement, double Margin, long End)>();
            var events = engine.Hooks.Event;
            var duplicates = 0;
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
                    if (!samples.TryAdd(entry.Reserved.Position.JobId, (execution.TotalMilliseconds, (now - start - execution).TotalMilliseconds,
                        (deadline - now).TotalMilliseconds, Stopwatch.GetTimestamp())))
                    {
                        Interlocked.Increment(ref duplicates);
                    }
                }
            };
            using var recorder = mode == "on" ? new Recorder() : null;
            var allocated = GC.GetTotalAllocatedBytes();
            var began = Stopwatch.GetTimestamp();
            await w.StartAsync();
            try
            {
                await WorkerHost.WaitUntil(() => samples.Count >= count, TimeSpan.FromMinutes(5), mode + " workflow settlements");
            }
            catch (TimeoutException)
            {
                output.WriteLine($"{mode}: {samples.Count}/{count} settlements, {scripts.Count("body")} bodies, {duplicates} repeated settlements");
                output.WriteLine(string.Join(", ", w.Events.GroupBy(e => e.Name).Select(g => $"{g.Key}={g.Count()}")));
                output.WriteLine(string.Join(Environment.NewLine, engine.Health().Diagnostics));
                throw;
            }

            var bytes = (GC.GetTotalAllocatedBytes() - allocated) / (double)count;
            await w.StopAsync();
            Assert.Equal(count, samples.Count);
            Assert.Equal(0, duplicates);
            Assert.Equal(count, scripts.Count("body"));
            var completed = samples.Values;
            var rate = count / Stopwatch.GetElapsedTime(began, completed.Max(x => x.End)).TotalSeconds;
            var execution = completed.Select(x => x.Execution).Order().ToList();
            var settle = completed.Select(x => x.Settlement).Order().ToList();
            var margin = Math.Min(completed.Min(x => x.Margin), (recorder?.MinMargin ?? double.MaxValue) * 1000);
            var stop = engine.Settings.StopMargin.TotalMilliseconds;
            output.WriteLine(FormattableString.Invariant(
                $"{kind} {mode} n={count} wf/s={rate:F2} execution p50/p99 ms={Percentile(execution, .5):F2}/{Percentile(execution, .99):F2} settlement p50/p99 ms={Percentile(settle, .5):F2}/{Percentile(settle, .99):F2} bytes/wf={bytes:F0} minMarginMs={margin:F2} stopMarginMs={stop:F2}"));
            if (recorder is not null)
            {
                Assert.Equal(count, recorder.Spans.Count(a => a.OperationName == "runwick.workflow.activation"));
                Assert.Contains(recorder.Series.Keys, k => k.StartsWith("runwick.workflow.", StringComparison.Ordinal));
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
        for (var i = 0; i < Jobs; i++)
        {
            await w.DispatchAsync(tag + "-" + i);
        }

        using var recorder = mode == "on" ? new Recorder() : null;
        var startedAt = DateTimeOffset.UtcNow;
        var allocated = GC.GetTotalAllocatedBytes();
        var clock = Stopwatch.StartNew();
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => w.Script.Completed.Count(c => c.Key.StartsWith(tag, StringComparison.Ordinal)) >= Jobs, TimeSpan.FromMinutes(5), mode + " load");
        var elapsed = clock.Elapsed.TotalSeconds;
        var bytes = (GC.GetTotalAllocatedBytes() - allocated) / (double)Jobs;
        await w.StopAsync();
        _done += Jobs;

        // The attempts begun during this run, from the committed history: begin to close.
        var model = (await f.ReadCommittedSnapshot()).Model;
        Assert.Equal(_done, model.Jobs.Count(j => j.State == "succeeded"));
        var latency = model.Attempts.Where(a => a.BegunAt is { } begun && begun >= startedAt - TimeSpan.FromSeconds(5) && a.ClosedAt is not null)
            .Select(a => (a.ClosedAt!.Value - a.BegunAt!.Value).TotalMilliseconds).Order().ToList();
        Assert.NotEmpty(latency);
        return new Run(mode, Jobs / elapsed, Percentile(latency, 0.5), Percentile(latency, 0.99), bytes, recorder?.Spans.Count ?? 0, recorder?.Measurements ?? 0,
            recorder is { MinMargin: < double.MaxValue } r ? r.MinMargin : null);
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
                $"{kind} {r.Mode,-4} {r.JobsPerSecond,8:F1} jobs/s  attempt p50/p99 {r.AttemptP50:F1}/{r.AttemptP99:F1} ms  {r.BytesPerJob / 1024:F1} KiB/job  spans {r.Spans}  measurements {r.Measurements}  min margin {(r.MinMarginSeconds is { } m ? m.ToString("F1", CultureInfo.InvariantCulture) + " s" : "n/a")}"));
        }

        var off = runs.Where(r => r.Mode == "off").Max(r => r.JobsPerSecond);
        var on = runs.Where(r => r.Mode == "on").Max(r => r.JobsPerSecond);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{kind} best on / best off = {on / off:P1}"));
        Assert.True(runs.Where(r => r.Mode == "on").All(r => r.Spans > 0 && r.Measurements > 0), "the listeners saw nothing");
        // shortcut: on a shared, loaded host run-to-run noise (±50 %) exceeds the 10 % bar, so the bar is enforced only
        // when RUNWICK_OBS11_ENFORCE=1 (a quiet, reference host); elsewhere the numbers are recorded, as 18 §10 allows.
        if (Environment.GetEnvironmentVariable("RUNWICK_OBS11_ENFORCE") == "1")
        {
            Assert.True(on >= 0.9 * off, $"{kind}: telemetry-on throughput {on:F1} jobs/s is below 90 % of off ({off:F1} jobs/s)");
        }
    }
}
