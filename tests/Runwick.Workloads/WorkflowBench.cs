using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Runwick.Harness.Timing;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Redis.Store;
using Runwick.Registration;
using Runwick.Worker;
using Runwick.Workflows;

namespace Runwick.Workloads;

/// <summary>
/// The WF22 bench workflow: <see cref="Steps"/> inline steps returning <see cref="ResultBytes"/> bytes (each body optionally sleeping
/// <see cref="BodyMs"/>), then a sleep until <see cref="DueAt"/> when set, then <see cref="Waits"/> event waits ("go1", "go2", …, with
/// an optional timeout), each followed by one marker step. <see cref="Pad"/> matches the ordinary job's input size.
/// </summary>
[WorkflowName("wf22.bench")]
public sealed record WfBenchRun(long Id, int Steps, int ResultBytes, double BodyMs, string Pad, int Waits = 0, double TimeoutSeconds = 0,
    DateTimeOffset? DueAt = null) : IWorkflow<int>
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int FanOut { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ArchiveTail { get; init; }
}

internal sealed class WfBenchHandler(WfProbe probe) : IWorkflowHandler<WfBenchRun, int>
{
    public async Task<int> RunAsync(WfBenchRun input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var run = wf.RunId.Value;
        var result = new string('r', input.ResultBytes);
        Task<string> Part(int i)
        {
            var suffix = i.ToString(CultureInfo.InvariantCulture);
            var keyed = input.FanOut > 1;
            var name = keyed ? "part" : "s" + suffix;
            if (input.ArchiveTail && i == input.Steps - 1)
            {
                // Reruns intentionally repeat just this body with a new key.
                // Reusing a prior generation's key must still fail safety.
                return wf.StepAsync(name, step =>
                {
                    probe.Body(run, "tail:" + step.IdempotencyKey);
                    return Task.FromResult(result);
                });
            }

            return wf.StepAsync(name, async () =>
            {
                probe.Body(run, keyed ? "part:" + suffix : name);
                if (input.BodyMs > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(input.BodyMs), cancellationToken).ConfigureAwait(false);
                }

                return result;
            }, key: keyed ? suffix : null);
        }

        // Keep the handler on the workflow pump; only step bodies leave it.
        for (var i = 0; i < input.Steps; i += Math.Max(1, input.FanOut))
        {
            if (input.FanOut <= 1)
            {
                await Part(i).ConfigureAwait(true);
            }
            else
            {
                var width = Math.Min(input.FanOut, input.Steps - i);
                await Task.WhenAll(Enumerable.Range(i, width).Select(Part)).ConfigureAwait(true);
            }
        }

        if (input.DueAt is { } due)
        {
            await wf.SleepUntilAsync("nap", due).ConfigureAwait(true);
            await Marker(wf, run, 1).ConfigureAwait(true);
        }

        for (var w = 1; w <= input.Waits; w++)
        {
            await wf.WaitForEventAsync<string>("go" + w.ToString(CultureInfo.InvariantCulture),
                input.TimeoutSeconds > 0 ? TimeSpan.FromSeconds(input.TimeoutSeconds) : null).ConfigureAwait(true);
            await Marker(wf, run, w).ConfigureAwait(true);
        }

        probe.Returned[run] = 0; // reached only by the invocation that completes the run
        return input.Steps;
    }

    Task Marker(IWorkflowContext wf, Guid run, int wait) => wf.StepAsync("after" + wait.ToString(CultureInfo.InvariantCulture), () =>
    {
        probe.Body(run, "after" + wait.ToString(CultureInfo.InvariantCulture));
        probe.ResumedAt.TryAdd((run, wait), Stopwatch.GetTimestamp());
        return Task.FromResult(0);
    });
}

/// <summary>
/// In-process observations for WF22: step bodies run, completions (the activation span that ends after the handler returned,
/// i.e. after the completing commit), the engine's workflow instruments (24 §19.1) and span durations. Store times come from the
/// instruments (wake delay, history read); everything else is the local monotonic clock.
/// </summary>
internal sealed class WfProbe : IDisposable
{
    readonly ActivityListener? _spans;
    readonly MeterListener? _meters;
    readonly bool _useSettlement;
    long _completed;

    // Enabled only for a single-offer diagnostic, so the events cannot mix different requests.
    public ConcurrentQueue<(long At, string Event, double? DurationMs)>? Trace { get; init; }

    public void Mark(string name, double? durationMs = null) => Trace?.Enqueue((Stopwatch.GetTimestamp(), name, durationMs));

    public WfProbe(bool useSettlement, bool listen)
    {
        _useSettlement = useSettlement;
        if (!listen)
        {
            return;
        }

        _spans = new ActivityListener
        {
            ShouldListenTo = s => s.Name == RunwickTelemetryName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = Stopped,
        };
        ActivitySource.AddActivityListener(_spans);
        _meters = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == RunwickTelemetryName && instrument.Name.StartsWith("runwick.workflow.", StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meters.SetMeasurementEventCallback<long>((i, v, tags, _) => Measured(i, v, tags));
        _meters.SetMeasurementEventCallback<double>((i, v, tags, _) => Measured(i, v, tags));
        _meters.SetMeasurementEventCallback<int>((i, v, tags, _) => Measured(i, v, tags));
        _meters.Start();
    }

    const string RunwickTelemetryName = "Runwick";

    public bool Listening => _meters is not null;

    /// <summary>Prefix for latency reservoirs, so a scenario can split phases (cold/warm, seed/due).</summary>
    public string Phase { get; set; } = "";

    public Metrics Counts { get; } = new();

    public ConcurrentDictionary<string, LatencyReservoir> Latencies { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<(Guid Run, string Step), int> Bodies { get; } = new();

    public ConcurrentDictionary<Guid, byte> Returned { get; } = new();

    public ConcurrentDictionary<Guid, long> CompletedAt { get; } = new();

    public ConcurrentDictionary<(Guid Run, int Wait), long> ResumedAt { get; } = new();

    /// <summary>Ordinary jobs: confirmed finish per job ID (worker hooks).</summary>
    public ConcurrentDictionary<Guid, long> JobFinishedAt { get; } = new();

    public long Completed => Interlocked.Read(ref _completed);

    public void Body(Guid run, string step) => Bodies.AddOrUpdate((run, step), 1, (_, n) => n + 1);

    public void Observe(string name, double value) => Latencies.GetOrAdd(name, _ => new LatencyReservoir()).Add(value);

    public void Hook(WorkerEngine engine) => engine.Hooks.Event = (name, entry) =>
    {
        if (entry is not null)
        {
            Mark(name);
        }

        if (name.StartsWith("lost:", StringComparison.Ordinal))
        {
            Counts.Count("authorityLost");
            Counts.Count(name);
        }
        else if (name == "renewed")
        {
            Counts.Count("renewed");
        }

        if ((name is "finished" or "finishReplayed" || (_useSettlement && name == "completionCommitted")) && entry is not null)
        {
            var at = Stopwatch.GetTimestamp();
            if (!JobFinishedAt.TryAdd(entry.Reserved.Position.JobId, at))
            {
                if (_useSettlement)
                {
                    Counts.Count("completionSeenTwice");
                }

                return;
            }

            Counts.Count("jobsFinished");
            if (entry.Reserved.Contract.Name != WorkflowActivation.Name)
            {
                Interlocked.Increment(ref _completed);
            }
            else if (_useSettlement)
            {
                // C and F have one activation per run. Use the same confirmed job
                // settlement clock with and without telemetry listeners.
                using var payload = System.Text.Json.JsonDocument.Parse(entry.Reserved.PayloadUtf8);
                var run = payload.RootElement.GetProperty("runId").GetGuid();
                if (Returned.ContainsKey(run))
                {
                    Complete(run, at);
                }
            }
        }
    };

    void Complete(Guid run, long at)
    {
        if (CompletedAt.TryAdd(run, at))
        {
            Interlocked.Increment(ref _completed);
        }
        else
        {
            Counts.Count("completionSeenTwice");
        }
    }

    void Stopped(Activity span)
    {
        var name = span.OperationName.StartsWith("process ", StringComparison.Ordinal) ? "process" : span.OperationName;
        Counts.Count("spans:" + name);
        var ms = span.Duration.TotalMilliseconds;
        if (name is WorkflowTelemetry.StartSpan or WorkflowTelemetry.StepSpan or WorkflowTelemetry.CheckpointSpan
            or WorkflowTelemetry.WakeSpan or WorkflowTelemetry.ActivationSpan)
        {
            Mark(name, ms);
        }
        switch (name)
        {
            case WorkflowTelemetry.CheckpointSpan:
                Observe(Phase + "checkpointMs", ms);
                break;
            case WorkflowTelemetry.WakeSpan:
                Observe(Phase + "claimMs", ms);
                break;
            case WorkflowTelemetry.ActivationSpan:
                Observe(Phase + "activationMs", ms);
                if (!_useSettlement && span.Status != ActivityStatusCode.Error && span.GetTagItem("runwick.workflow.run_id") is string id && Guid.TryParse(id, out var run)
                    && Returned.ContainsKey(run))
                {
                    Complete(run, Stopwatch.GetTimestamp());
                }

                break;
        }
    }

    void Measured<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        where T : struct
    {
        string? label = null;
        foreach (var t in tags)
        {
            if (t.Key is "runwick.reason" or "runwick.outcome" or "runwick.workflow.reader" or "runwick.result" or "runwick.settlement.result")
            {
                label = label is null ? t.Value as string : label + "," + t.Value;
            }
        }

        var name = instrument.Name["runwick.workflow.".Length..] + (label is null ? "" : ":" + label);
        var v = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (instrument is Histogram<T>)
        {
            if (name == "history.read.size:activation,ok")
            {
                Counts.Count(Phase + "historyReads");
                Counts.Count(Phase + "historyBytes", (long)v);
            }

            // seconds become ms; byte sizes stay bytes
            Observe(Phase + name, instrument.Unit == "s" ? v * 1000 : v);
        }
        else
        {
            Counts.Count(name, (long)v);
        }
    }

    public JsonObject LatenciesJson(string? prefix = null)
    {
        var o = new JsonObject();
        foreach (var (k, r) in Latencies.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (prefix is not null && !k.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            o[k] = Summary(r);
        }

        return o;
    }

    public static JsonObject Summary(LatencyReservoir r)
    {
        var s = r.Summarize();
        return new JsonObject
        {
            ["count"] = s.Count, ["p50"] = Math.Round(s.P50Ms, 3), ["p95"] = Math.Round(s.P95Ms, 3), ["p99"] = Math.Round(s.P99Ms, 3),
            ["max"] = Math.Round(s.MaxMs, 3), ["mean"] = Math.Round(r.Mean, 3),
        };
    }

    public void Dispose()
    {
        _spans?.Dispose();
        _meters?.Dispose();
    }
}

/// <summary>
/// <c>wf</c>: WF22 workflow benchmarks (docs/plans/durable-workflows-test-plan.md "Workload budgets"), driven by
/// <c>eng/bench-compare/wf22.sh</c>. One process, a fresh store per run (Stage2Mode.BuildAsync), queue <c>load</c> served by
/// <c>--slots</c> slots; workflow activations go to the same queue so a workflow arm and a job arm share the pool.
/// <list type="bullet">
/// <item><c>--scenario b --arm job|wf [--steps k] --n N</c>: drain N preloaded jobs or N preloaded runs of k steps with 128-byte results.</item>
/// <item><c>--scenario f --n N [--viewers 20 --poll-s 5]</c>: two versions with optional operators, comparisons and statistics.</item>
/// <item><c>--scenario c --arm job|wf|mixed --rate r --seconds s [--warmup-s w] [--body-ms 0|10]</c>: open-loop offers on a fixed schedule;
/// latency is from the scheduled offer to the confirmed completion; offers are reconciled by identity.</item>
/// <item><c>--scenario d --parked N [--due 100] [--lead-s 20] [--early-signals k]</c>: N parked runs (event wait with a 24 h timeout),
/// then the same number of runs due at one instant; timer due to activation claim (store times).</item>
/// <item><c>--scenario e --checkpoints k --runs m [--fan-out width]</c>: m runs park after k steps; a fresh host resumes them (cold),
/// then they park again and resume in the same host (warm).</item>
/// <item><c>--scenario g --rate r [--overload 1.5] [--overload-s 60] [--recover-s 120] [--kill-at-s 30]</c>: two worker child
/// processes; offers at 150% then 100% of r; one worker is killed (SIGKILL) and replaced; drain and reconcile.</item>
/// <item><c>--scenario soak --out FILE</c>: mixed P2 durability exercise with restarts, stale controls, listener outages and cleanup.</item>
/// <item><c>--scenario worker</c>: a worker child for g or soak (<c>--store-reuse</c>).</item>
/// </list>
/// Every run ends with the safety checks (<see cref="SafetyAsync"/>). Writes one JSON object to <c>--out</c>.
/// </summary>
internal static partial class WorkflowBench
{
    public static void Register(RunwickBuilder r) =>
        r.AddWorkflow<WfBenchRun, WfBenchHandler>().ConfigureJob<WorkflowActivation>().ToQueue(LoadRegistration.Queue);

    static readonly ManagementCaller Reader = new(new ManagementActor("svc:wf22", null, "host"),
        [new ManagementGrant(ManagementPermissions.WorkflowsRead), new ManagementGrant(ManagementPermissions.JobsRead)]);

    static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    public static async Task<int> RunAsync(Args a)
    {
        var scenario = a.OptStr("scenario") ?? "b";
        var store = a.OptStr("store") ?? "postgres";
        var result = new JsonObject
        {
            ["system"] = "runwick", ["scenario"] = scenario, ["arm"] = a.OptStr("arm") ?? "wf", ["store"] = store,
            ["runtime"] = Environment.Version.ToString(),
            ["slots"] = a.Int("slots", 16), ["startedUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["args"] = string.Join(' ', a.Raw.Select((arg, i) => i > 0 && a.Raw[i - 1] is "--conn" or "--redis" ? "<redacted>" : arg)),
        };
        var traceOne = a.Has("trace-one");
        using var probe = new WfProbe(scenario is "f" or "c", !a.Has("listeners-off"))
        {
            Trace = traceOne ? new() : null,
        };
        int code;
        try
        {
            if (traceOne && (scenario != "c" || (a.OptStr("arm") ?? "wf") == "mixed"
                || a.Double("rate", 100) * a.Double("seconds", 60) != 1 || a.Double("warmup-s", 0) != 0))
            {
                throw new ArgumentException("--trace-one requires scenario C with one job or workflow offer and no warm-up.");
            }

            if (!probe.Listening && scenario != "f")
            {
                throw new ArgumentException("--listeners-off requires scenario F.");
            }

            code = scenario switch
            {
                "b" or "f" => await DrainAsync(a, store, probe, result).ConfigureAwait(false),
                "c" => await SteadyAsync(a, store, probe, result).ConfigureAwait(false),
                "d" => await ParkedAsync(a, store, probe, result).ConfigureAwait(false),
                "e" => await ResumeAsync(a, store, probe, result).ConfigureAwait(false),
                "g" => await OverloadAsync(a, store, probe, result).ConfigureAwait(false),
                "soak" => await SoakAsync(a, store, probe, result).ConfigureAwait(false),
                "worker" => await WorkerChildAsync(a, store, probe).ConfigureAwait(false),
                _ => 2,
            };
        }
        catch (Exception ex)
        {
            result["error"] = ex.ToString();
            // The final ID reconciliation can fail after aggregate counts have passed.
            if (result["safety"] is JsonObject incomplete)
            {
                incomplete["pass"] = false;
            }

            Console.Error.WriteLine(ex);
            code = 1;
        }

        if (scenario == "worker")
        {
            return code;
        }

        result["counters"] = probe.Counts.CountersJson();
        result["exitCode"] = code;
        if (result["safety"] is JsonObject s && s["pass"]?.GetValue<bool>() == false && code == 0)
        {
            code = 3;
            result["exitCode"] = code;
        }

        var json = result.ToJsonString(Json.Indented);
        if (a.OptStr("out") is { } outFile)
        {
            await File.WriteAllTextAsync(outFile, json).ConfigureAwait(false);
        }

        Console.WriteLine(json);
        return code;
    }

    static Task<Stage2Mode.Setup> SetupAsync(Args a, string store, WfProbe probe, bool withWorker = true,
        Action<string>? onJobReturned = null) =>
        Stage2Mode.BuildAsync(a, store, o =>
            {
                if (a.OptStr("lease-seconds") is not null)
                {
                    o.LeaseDuration = TimeSpan.FromSeconds(a.Double("lease-seconds", 60));
                    o.RenewalInterval = o.LeaseDuration / 4;
                    o.RenewalJitter = TimeSpan.FromTicks(Math.Min(o.RenewalJitter.Ticks, o.RenewalInterval.Ticks / 5));
                }
            }, a.Int("slots", 16), withWorker,
            services: sc =>
            {
                sc.AddSingleton(probe);
                sc.AddSingleton(new LoadBehaviour(TimeSpan.FromMilliseconds(a.Double("body-ms", 0))) { OnReturned = onJobReturned });
            },
            configure: r =>
            {
                Register(r);
                if (a.OptStr("scenario") == "soak" || a.Has("soak-worker"))
                {
                    r.AddWorkflow<SoakCanary, SoakCanaryHandler>();
                }

                if (a.OptStr("scenario") == "f")
                {
                    r.AddWorkflow<ViewerRun, ViewerHandler>();
                }
            });

    static WfBenchRun Input(Args a, long id, int? steps = null) =>
        new(id, steps ?? a.Int("steps", 1), a.Int("result-bytes", 128), a.Double("body-ms", 0), LoadJob.Create(id, a.Int("payload", 1024)).Pad);

    // Fixture creation is closed-loop. Do not have the seeder queue behind
    // its own producer permits. Measured offers and signals keep their own clocks.
    static int SeedCallers(Args a, JsonObject result, int limit)
    {
        var calls = a.Int("producer-calls", 2);
        var callers = a.Int("seed-callers", Math.Min(limit, calls));
        if (callers < 1 || callers > Math.Min(limit, calls))
        {
            throw new ArgumentOutOfRangeException(nameof(a), "Seed concurrency must fit the producer and seeder limits.");
        }
        result["producerCalls"] = calls;
        result["seedCallers"] = callers;
        return callers;
    }

    static async Task ParallelAsync(int n, int callers, Func<int, Task> body)
    {
        var next = -1;
        await Task.WhenAll(Enumerable.Range(0, callers).Select(async _ =>
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < n)
            {
                await body(i).ConfigureAwait(false);
            }
        })).ConfigureAwait(false);
    }

    static async Task<bool> WaitUntilAsync(Func<bool> done, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed > timeout)
            {
                return false;
            }

            await Task.Delay(10).ConfigureAwait(false);
        }

        return true;
    }

    static List<IHostedService> Hosted(IServiceProvider sp) => [.. sp.GetServices<IHostedService>()];

    static async Task StartAsync(List<IHostedService> hosted)
    {
        foreach (var s in hosted)
        {
            await s.StartAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    static async Task StopAsync(List<IHostedService> hosted)
    {
        foreach (var s in Enumerable.Reverse(hosted))
        {
            await s.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    static double Num(JsonObject? o, string key) =>
        o?[key] is JsonValue v && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    /// <summary>Store-native command counters around a window: PostgreSQL transactions, Redis commands; SQLite has none.</summary>
    static JsonObject StoreCalls(JsonObject? before, JsonObject? after, double steps, double runs)
    {
        var o = new JsonObject();
        foreach (var key in new[] { "transactions", "commandCalls", "calls:hget", "calls:hmget", "calls:evalsha", "walBytes", "rowsWritten",
            "scriptUsec", "aof_current_size", "aof_delayed_fsync", "total_net_input_bytes", "total_net_output_bytes" })
        {
            if (before?[key] is null || after?[key] is null)
            {
                continue;
            }

            var d = Num(after, key) - Num(before, key);
            o[key] = d;
            if (steps > 0)
            {
                o[key + "PerStep"] = Math.Round(d / steps, 3);
            }

            if (runs > 0)
            {
                o[key + "PerRun"] = Math.Round(d / runs, 3);
            }
        }

        return o;
    }

    // ------------------------------------------------------------------------------------------------------------------- B / F

    static async Task<int> DrainAsync(Args a, string store, WfProbe probe, JsonObject result)
    {
        var arm = a.OptStr("arm") ?? "wf";
        var n = a.Int("n", 20000);
        var steps = a.Int("steps", 1);
        var operators = a.OptStr("scenario") == "f";
        var viewers = a.Int("viewers", 0);
        var interval = TimeSpan.FromSeconds(a.Double("poll-s", 5));
        if (arm is not ("wf" or "job") || n <= 0 || steps <= 0 || viewers < 0 || (viewers > 0 && !operators)
            || (operators && (arm != "wf" || n < 2 || interval < TimeSpan.FromMilliseconds(1))))
        {
            throw new ArgumentException("B requires jobs or workflows; F requires two workflow versions and a positive poll interval.");
        }

        var payload = a.Int("payload", 1024);
        await using var setup = await SetupAsync(a, store, probe).ConfigureAwait(false);
        var sp = setup.Provider;
        probe.Hook(sp.GetRequiredService<WorkerEngine>());
        result["serverVersion"] = setup.ServerVersion;
        result["payloadBytes"] = payload;
        result["resultBytes"] = a.Int("result-bytes", 128);
        result["bodyMs"] = a.Double("body-ms", 0);
        var runs = new Guid[n];
        var seed = Stopwatch.StartNew();
        if (arm == "job")
        {
            var dispatcher = sp.GetRequiredService<IJobDispatcher>();
            await ParallelAsync((n + 99) / 100, SeedCallers(a, result, 4), async c =>
            {
                var start = c * 100;
                var count = Math.Min(100, n - start);
                var batch = await dispatcher.DispatchManyAsync(
                    [.. Enumerable.Range(start, count).Select(i => new BatchDispatchItem(LoadJob.Create(i, payload)))]).ConfigureAwait(false);
                if (batch.Items.Count != count || batch.Items.Any(item => item.Receipt is null))
                {
                    throw new InvalidOperationException("Incomplete ordinary-job seed.");
                }

                for (var i = 0; i < count; i++)
                {
                    runs[start + i] = batch.Items[i].Receipt!.JobId.Value;
                }
            }).ConfigureAwait(false);
        }
        else
        {
            var client = sp.GetRequiredService<IWorkflowClient>();
            await ParallelAsync(n, SeedCallers(a, result, 16), async i =>
            {
                var input = Input(a, i);
                IWorkflow<int> request = operators && i % 2 == 1 ? new ViewerRun(input) : input;
                runs[i] = (await client.StartAsync(request).ConfigureAwait(false)).RunId.Value;
            }).ConfigureAwait(false);
        }

        result["seedSeconds"] = Math.Round(seed.Elapsed.TotalSeconds, 2);
        using var stopViewers = new CancellationTokenSource();
        using var viewerDeadline = new CancellationTokenSource();
        var load = viewers == 0 ? null : new WorkflowViewerLoad(sp.GetRequiredService<IManagementSession>(), viewers, interval, runs, steps, probe);
        RxClient? redis = null;
        if (store == "redis" && a.Has("redis-probe"))
        {
            redis = ((RedisStore)sp.GetRequiredService<IRunwickStore>()).Runner.Client;
            redis.Timed = (lane, operation, wait, held, retries) =>
            {
                var prefix = $"redis:{lane}:{operation}";
                probe.Observe(prefix + ":slotWaitMs", wait.TotalMilliseconds);
                probe.Observe(prefix + ":slotHeldMs", held.TotalMilliseconds);
                probe.Counts.Count(prefix + ":scriptRetries", retries);
            };
            redis.Traced = (script, _, reply) =>
            {
                probe.Counts.Count("redis:answered:" + script.Name);
                if (script.Name == "reserve_and_begin" && reply.Length >= 16 && (string?)reply[^3] == "scan")
                {
                    probe.Counts.Count("redis:leanClaimScans");
                    probe.Counts.Count("redis:supportedCandidates", (int)reply[^2]);
                    probe.Counts.Count("redis:unsupportedCandidates", (int)reply[^1]);
                }

                if (script.Name == "wf_commit" && reply.Length > 4 && (string?)reply[0] == "R" && (string?)reply[4] == "workflow_conflict")
                {
                    probe.Counts.Count("redis:workflowConflicts");
                }
            };
        }

        var before = setup.Counters is null ? null : await setup.Counters().ConfigureAwait(false);
        var hosted = Hosted(sp);
        var t0 = Stopwatch.GetTimestamp();
        await StartAsync(hosted).ConfigureAwait(false);
        var viewerTasks = load?.StartAsync(stopViewers.Token, viewerDeadline.Token) ?? Task.CompletedTask;
        var done = await WaitUntilAsync(() => probe.Completed >= n, TimeSpan.FromSeconds(a.Double("timeout-s", Math.Max(120, n * steps / 20.0)))).ConfigureAwait(false);
        // Concurrent hooks can publish their timestamps out of order.
        var finishes = arm == "job" ? probe.JobFinishedAt : probe.CompletedAt;
        var t1 = done ? finishes.Values.Max() : Stopwatch.GetTimestamp();
        // Stop scheduling polls at drain, but let in-flight reads report their
        // latency and outcome. Cancelling them here hides slow and failed calls.
        viewerDeadline.CancelAfter(TimeSpan.FromSeconds(60));
        await stopViewers.CancelAsync().ConfigureAwait(false);
        await viewerTasks.ConfigureAwait(false);
        if (redis is not null)
        {
            redis.Timed = null;
            redis.Traced = null;
        }

        var after = setup.Counters is null ? null : await setup.Counters().ConfigureAwait(false);
        var seconds = Ms(t1 - t0) / 1000;
        // F's handler returns only after every step checkpoint. Reconcile
        // distinct bodies against returned and settled runs below.
        var committed = operators ? probe.Bodies.LongCount(b => probe.CompletedAt.ContainsKey(b.Key.Run))
            : probe.Counts.Counter("step.attempts:succeeded");
        result["n"] = n;
        result["steps"] = arm == "job" ? 0 : steps;
        result["drained"] = done;
        result["completed"] = probe.Completed;
        result["seconds"] = Math.Round(seconds, 3);
        result["completionsPerSec"] = Math.Round(probe.Completed / seconds, 1);
        result["committedSteps"] = committed;
        result["committedStepsPerSec"] = Math.Round(committed / seconds, 1);
        result["storeCalls"] = StoreCalls(before, after, arm == "job" ? n : committed, probe.Completed);
        result["latencies"] = probe.LatenciesJson();
        if (operators)
        {
            result["listeners"] = probe.Listening;
            result["pollSeconds"] = interval.TotalSeconds;
            result["settledActivations"] = probe.JobFinishedAt.Count;
            result["versions"] = 2;
            result["viewers"] = load?.Json();
        }

        var safety = await SafetyAsync(sp, probe, arm == "job" ? 0 : n, arm == "job" ? 0 : steps, a).ConfigureAwait(false);
        result["safety"] = safety;
        await StopAsync(hosted).ConfigureAwait(false);
        var losses = probe.Counts.Counter("authorityLost");
        safety["authorityLost"] = losses;
        safety["renewed"] = probe.Counts.Counter("renewed");
        var observed = finishes.Keys.ToHashSet();
        var matched = observed.Count == n && observed.SetEquals(runs);
        var accounted = done && probe.Completed == n && losses == 0 && matched;
        if (operators)
        {
            accounted &= probe.JobFinishedAt.Count == n && probe.Returned.Count == n
                && probe.Bodies.Count == committed && probe.Bodies.Keys.GroupBy(b => b.Run).All(g => g.Count() == steps)
                && (!probe.Listening || (probe.Counts.Counter("step.attempts:succeeded") == committed
                    && probe.Counts.Counter("spans:" + WorkflowTelemetry.CheckpointSpan) == committed));
        }

        if (arm == "job")
        {
            safety["ordinaryBodiesReturned"] = LoadHandler.Returned;
            safety["ordinaryJobsFinished"] = probe.JobFinishedAt.Count;
            safety["seededJobIdsMatched"] = matched;
            accounted &= LoadHandler.Returned == n && committed == 0;
        }
        else
        {
            safety["seededWorkflowIdsMatched"] = matched;
            accounted &= Num(safety, "storeCompleted") == n && Num(safety, "sampledRuns") > 0
                && committed == (long)n * steps;
        }

        safety["pass"] = safety["pass"]!.GetValue<bool>() && accounted;

        return done && load is not { Complete: false } ? 0 : 1;
    }

    // ------------------------------------------------------------------------------------------------------------------- C

    // Measure offer-clock lag separately from time spent in the producer.
    // A stalled scheduler can turn an even stream into a burst at admission.
    sealed class ProducerTiming
    {
        readonly LatencyReservoir _lag = new(4096), _accepted = new(4096), _refused = new(4096), _refusedLag = new(4096);
        int _active, _peak;

        public long Begin()
        {
            var active = Interlocked.Increment(ref _active);
            int peak;
            while (active > (peak = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, active, peak) != peak)
            {
            }

            return Stopwatch.GetTimestamp();
        }

        public void End(long due, long start, long end, bool? accepted)
        {
            Interlocked.Decrement(ref _active);
            _lag.Add(Ms(start - due));
            if (accepted is true)
            {
                _accepted.Add(Ms(end - start));
            }
            else if (accepted is false)
            {
                _refused.Add(Ms(end - start));
                _refusedLag.Add(Ms(start - due));
            }
        }

        public JsonObject Summary() => new()
        {
            ["peakConcurrentCalls"] = _peak, ["scheduleLagMs"] = WfProbe.Summary(_lag),
            ["acceptedCallMs"] = WfProbe.Summary(_accepted), ["refusedCallMs"] = WfProbe.Summary(_refused),
            ["refusedScheduleLagMs"] = WfProbe.Summary(_refusedLag),
        };
    }

    /// <summary>Open-loop offers by identity: scheduled time, accept time, accepted ID, refusal or unknown outcome.</summary>
    sealed class Offers
    {
        public ConcurrentDictionary<long, long> Scheduled { get; } = new();

        public ConcurrentDictionary<long, Guid> Accepted { get; } = new();

        public ConcurrentDictionary<string, long> Refused { get; } = new(StringComparer.Ordinal);

        // Keep only the first 20 observed refusals, even during sustained overload.
        public ConcurrentQueue<(long Sequence, string Code, long Start, long End)> RefusalSamples { get; } = new();

        public long RefusalCount;

        public ConcurrentDictionary<string, long> Unknown { get; } = new(StringComparer.Ordinal);

        public LatencyReservoir AcceptMs { get; } = new();

        public LatencyReservoir MeasuredAcceptMs { get; } = new();

        public long SkippedInflightCap;

        public long EarlyCalls;

        public long InFlight;
    }

    /// <summary>Offers on a fixed schedule (one phase after another), never waiting for replies; in-flight calls are capped.</summary>
    static async Task OfferAsync(Offers offers, IReadOnlyList<(double Rate, double Seconds)> phases, Func<long, Task<Guid>> offer, int maxInFlight,
        long t0, Func<long, ProducerTiming>? timing = null, double warmupS = 0)
    {
        long id = 0;
        var phaseStart = t0;
        foreach (var (rate, seconds) in phases)
        {
            var count = (long)(rate * seconds);
            for (long i = 0; i < count; i++)
            {
                var due = phaseStart + (long)(i * Stopwatch.Frequency / rate);
                // A fractional delay can be rounded down by Task.Delay. Never
                // dispatch before the scheduled offer, even at sub-ms spacing.
                double wait;
                while ((wait = Ms(due - Stopwatch.GetTimestamp())) > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait))).ConfigureAwait(false);
                }

                var my = id++;
                offers.Scheduled[my] = due;
                if (Interlocked.Read(ref offers.InFlight) >= maxInFlight)
                {
                    Interlocked.Increment(ref offers.SkippedInflightCap);
                    continue;
                }

                Interlocked.Increment(ref offers.InFlight);
                _ = Task.Run(async () =>
                {
                    var producer = timing?.Invoke(my);
                    var start = producer?.Begin() ?? Stopwatch.GetTimestamp();
                    if (start < due)
                    {
                        Interlocked.Increment(ref offers.EarlyCalls);
                    }
                    try
                    {
                        var key = await offer(my).ConfigureAwait(false);
                        var end = Stopwatch.GetTimestamp();
                        producer?.End(due, start, end, true);
                        offers.Accepted[my] = key;
                        offers.AcceptMs.Add(Ms(end - due));
                        if (Ms(due - t0) / 1000 >= warmupS)
                        {
                            offers.MeasuredAcceptMs.Add(Ms(end - due));
                        }
                    }
                    catch (Exception ex) when (ex is WorkflowException or StoreNotAppliedException or IRunwickError { Disposition: ErrorDisposition.KnownNotApplied })
                    {
                        var refusedAt = Stopwatch.GetTimestamp();
                        producer?.End(due, start, refusedAt, false);
                        // Workflow starts can surface the store protocol directly.
                        // Only the explicit not-applied type proves no commit (§03.9).
                        var code = ex switch
                        {
                            StoreNotAppliedException refused => refused.Code,
                            WorkflowException workflow => workflow.Code,
                            _ => ((IRunwickError)ex).Code,
                        };
                        offers.Refused.AddOrUpdate(code, 1, (_, v) => v + 1);
                        if (producer is not null && Interlocked.Increment(ref offers.RefusalCount) <= 20)
                        {
                            offers.RefusalSamples.Enqueue((my, code, start, refusedAt));
                        }
                    }
                    catch (Exception ex)
                    {
                        producer?.End(due, start, Stopwatch.GetTimestamp(), null);
                        offers.Unknown.AddOrUpdate(ex.GetType().Name, 1, (_, v) => v + 1);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref offers.InFlight);
                    }
                });
            }

            phaseStart += (long)(seconds * Stopwatch.Frequency);
        }

        var end = Ms(phaseStart - Stopwatch.GetTimestamp());
        if (end > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(end)).ConfigureAwait(false);
        }

        if (!await WaitUntilAsync(() => Interlocked.Read(ref offers.InFlight) == 0, TimeSpan.FromSeconds(60)).ConfigureAwait(false))
        {
            throw new TimeoutException("Offers are still in flight; the accepted set cannot be reconciled.");
        }
    }

    // Reconstruct outstanding demand at each whole second from the offer clock.
    // Include blocked producers and overdue submissions even if the sampler stalled.
    static OfferBacklog Outstanding(Offers offers, Func<Guid, long?> completedAt, long t0, double seconds)
    {
        var series = new OfferBacklog(checked((int)seconds), Stopwatch.Frequency);
        var count = offers.Scheduled.Count;
        for (long id = 0; id < count; id++)
        {
            var end = offers.Accepted.TryGetValue(id, out var key) ? completedAt(key) : null;
            series.Add(offers.Scheduled[id] - t0, end - t0);
        }

        return series;
    }

    static JsonObject Reconcile(Offers offers, Func<Guid, long?> completedAt, long t0, double warmupS, double windowEndS)
    {
        var latency = new LatencyReservoir();
        long completed = 0, completedInWindow = 0, measured = 0, measuredInWindow = 0;
        foreach (var (id, due) in offers.Scheduled)
        {
            var isMeasured = Ms(due - t0) / 1000 >= warmupS;
            measured += isMeasured ? 1 : 0;
            if (!offers.Accepted.TryGetValue(id, out var key) || completedAt(key) is not { } at)
            {
                continue;
            }

            completed++;
            var inWindow = Ms(at - t0) / 1000 <= windowEndS;
            completedInWindow += inWindow ? 1 : 0;
            if (isMeasured)
            {
                measuredInWindow += inWindow ? 1 : 0;
                latency.Add(Ms(at - due));
            }
        }

        return new JsonObject
        {
            ["offered"] = offers.Scheduled.Count, ["accepted"] = offers.Accepted.Count, ["earlyCalls"] = offers.EarlyCalls,
            ["refused"] = offers.Refused.Values.Sum(), ["refusedByCode"] = new JsonObject([.. offers.Refused.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
            ["unknown"] = offers.Unknown.Values.Sum(), ["unknownByType"] = new JsonObject([.. offers.Unknown.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
            ["skippedInFlightCap"] = offers.SkippedInflightCap, ["completed"] = completed, ["completedInWindow"] = completedInWindow,
            ["remaining"] = offers.Accepted.Count - completed, ["measuredOffers"] = measured,
            ["measuredCompletedInWindow"] = measuredInWindow,
            ["measuredCompletedInWindowPct"] = measured == 0 ? 0 : Math.Round(100.0 * measuredInWindow / measured, 3),
            ["offerToCompletionMs"] = WfProbe.Summary(latency), ["offerToAcceptMs"] = WfProbe.Summary(offers.AcceptMs),
            ["measuredOfferToAcceptMs"] = WfProbe.Summary(offers.MeasuredAcceptMs),
        };
    }

    internal static JsonObject AdmissionSnapshot(IServiceProvider services)
    {
        var gate = services.GetRequiredService<Dispatching.LocalAdmission>();
        var options = services.GetRequiredService<ProducerOptions>();
        return new JsonObject
        {
            ["slots"] = options.MaxConcurrentCalls, ["maxWaiting"] = options.MaxWaitingOperations,
            ["waitMs"] = options.AdmissionWait.TotalMilliseconds, ["queueFull"] = gate.QueueFull,
            ["waitExpired"] = gate.WaitExpired,
        };
    }

    internal sealed class WriterProbe
    {
        readonly PriorityQueue<(long Start, long End, string Operation, int Count), long> _slowest = new();
        readonly Lock _lock = new();
        int _slow;

        public void Record(long start, long end, string operation, int count)
        {
            if (Ms(end - start) < 10)
            {
                return;
            }

            lock (_lock)
            {
                _slow++;
                _slowest.Enqueue((start, end, operation, count), end - start);
                if (_slowest.Count > 128)
                {
                    _slowest.Dequeue();
                }
            }
        }

        public JsonObject Snapshot(long origin)
        {
            lock (_lock)
            {
                return new JsonObject
                {
                    ["minimumMs"] = 10, ["slowGroups"] = _slow,
                    ["longest"] = new JsonArray([.. _slowest.UnorderedItems.Select(x => x.Element).OrderBy(x => x.Start)
                        .Select(x => new JsonObject
                        {
                            ["startMs"] = Ms(x.Start - origin), ["endMs"] = Ms(x.End - origin),
                            ["firstOperation"] = x.Operation, ["groupSize"] = x.Count,
                        })]),
                };
            }
        }
    }

    static async Task<int> SteadyAsync(Args a, string store, WfProbe probe, JsonObject result)
    {
        var arm = a.OptStr("arm") ?? "wf";
        var rate = a.Double("rate", 100);
        var seconds = a.Double("seconds", 60);
        var warmup = a.Double("warmup-s", probe.Trace is null ? Math.Min(10, seconds / 5) : 0);
        if (arm is not ("job" or "wf" or "mixed") || !double.IsFinite(rate * seconds) || rate <= 0 || seconds <= 0
            || !double.IsFinite(warmup) || warmup < 0 || warmup >= seconds || rate * seconds < 1 || a.Int("max-inflight", 2000) <= 0)
        {
            throw new ArgumentException("C needs a job, wf or mixed arm, at least one offer and a positive measurement window.");
        }

        var payload = a.Int("payload", 1024);
        var returns = new ConcurrentDictionary<long, int>();
        void RecordReturn(string sequence) =>
            returns.AddOrUpdate(long.Parse(sequence, System.Globalization.CultureInfo.InvariantCulture), 1, (_, count) => count + 1);
        await using var setup = await SetupAsync(a, store, probe, onJobReturned: RecordReturn).ConfigureAwait(false);
        var sp = setup.Provider;
        probe.Hook(sp.GetRequiredService<WorkerEngine>());
        var hosted = Hosted(sp);
        await StartAsync(hosted).ConfigureAwait(false);
        var dispatcher = sp.GetRequiredService<IJobDispatcher>();
        var client = sp.GetRequiredService<IWorkflowClient>();
        // Alternate on the offer clock, not completion order. Both kinds use
        // the same queue, worker and payload size, including under backpressure.
        bool IsJob(long i) => arm == "job" || (arm == "mixed" && i % 2 == 0);
        async Task<Guid> Offer(long i)
        {
            probe.Mark("call");
            var id = IsJob(i)
                ? (await dispatcher.DispatchAsync(LoadJob.Create(i, payload)).ConfigureAwait(false)).JobId.Value
                : (await client.StartAsync(Input(a, i)).ConfigureAwait(false)).RunId.Value;
            probe.Mark("accepted");
            return id;
        }
        var offers = new Offers();
        var backlog = new JsonArray();
        var rss = new JsonArray();
        WriterProbe? writer = null;
        if (a.Has("sqlite-writer-probe"))
        {
            if (store != "sqlite")
            {
                throw new ArgumentException("--sqlite-writer-probe requires SQLite.");
            }

            writer = new WriterProbe();
            sp.GetRequiredService<Sqlite.Store.SqExecutor>().WriterTiming = writer.Record;
        }

        var t0 = Stopwatch.GetTimestamp();
        using var sampling = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(sampling.Token).ConfigureAwait(false))
            {
                backlog.Add(offers.Accepted.Count - probe.Completed);
                if (arm == "mixed")
                {
                    rss.Add(Environment.WorkingSet / 1048576);
                }
            }
        });
        var jobTiming = new ProducerTiming();
        var workflowTiming = new ProducerTiming();
        await OfferAsync(offers, [(rate, seconds)], Offer, a.Int("max-inflight", 2000), t0,
            i => IsJob(i) ? jobTiming : workflowTiming, warmup).ConfigureAwait(false);
        var accepted = offers.Accepted.Count;
        var drained = await WaitUntilAsync(() => probe.Completed >= accepted, TimeSpan.FromSeconds(a.Double("drain-s", 60))).ConfigureAwait(false);
        var elapsed = Ms(Stopwatch.GetTimestamp() - t0) / 1000;
        await sampling.CancelAsync().ConfigureAwait(false);
        await sampler.ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        var jobs = offers.Accepted.Where(o => IsJob(o.Key)).Select(o => o.Value).ToHashSet();
        long? At(Guid id) => (jobs.Contains(id) ? probe.JobFinishedAt : probe.CompletedAt).TryGetValue(id, out var t) ? t : null;
        var rec = Reconcile(offers, At, t0, warmup, seconds);
        // Use the same monotonic origin as scheduledOutstandingPerSecond.
        // A refusal never acquires an accepted job or workflow ID.
        rec["refusalSamples"] = new JsonArray([.. offers.RefusalSamples.OrderBy(x => x.Sequence).Select(x => new JsonObject
        {
            ["sequence"] = x.Sequence, ["kind"] = IsJob(x.Sequence) ? "job" : "wf", ["code"] = x.Code,
            ["dueMs"] = Ms(offers.Scheduled[x.Sequence] - t0), ["startMs"] = Ms(x.Start - t0), ["endMs"] = Ms(x.End - t0),
        })]);
        result["rate"] = rate;
        result["seconds"] = seconds;
        result["warmupSeconds"] = warmup;
        result["bodyMs"] = a.Double("body-ms", 0);
        result["steps"] = arm == "job" ? 0 : a.Int("steps", 1);
        result["producerCalls"] = a.Int("producer-calls", 2);
        // A separate Linux F_GETLK sampler uses CLOCK_MONOTONIC. Only a fresh
        // directory identifies this run uniquely. Never join samples on wall time.
        if (OperatingSystem.IsLinux() && setup.SqliteDir is { } dir)
        {
            result["sqliteClock"] = new JsonObject
            {
                ["directory"] = Path.GetFileName(dir), ["pid"] = Environment.ProcessId,
                ["startTicks"] = t0, ["ticksPerSecond"] = Stopwatch.Frequency,
            };
        }

        if (writer is not null)
        {
            sp.GetRequiredService<Sqlite.Store.SqExecutor>().WriterTiming = null;
            result["sqliteWriter"] = writer.Snapshot(t0);
        }

        result["completionClock"] = "settlement";
        result["serverVersion"] = setup.ServerVersion;
        result["admission"] = AdmissionSnapshot(sp);
        result["producerTiming"] = new JsonObject { ["job"] = jobTiming.Summary(), ["wf"] = workflowTiming.Summary() };
        result["drained"] = drained;
        result["reconcile"] = rec;
        // The schedule window excludes drain. End-to-end throughput must pay
        // for outstanding producer calls and all remaining completions.
        result["elapsedSeconds"] = elapsed;
        result["windowCompletionsPerSec"] = Num(rec, "completedInWindow") / seconds;
        result["completionsPerSec"] = Num(rec, "completed") / Math.Max(seconds, elapsed);
        result["backlogPerSecond"] = backlog;
        var scheduled = Outstanding(offers, At, t0, seconds);
        result["scheduledOutstandingPerSecond"] = new JsonArray([.. scheduled.Counts().Select(n => (JsonNode?)n)]);
        result["scheduledOldestOutstandingMsPerSecond"] = new JsonArray([.. scheduled.OldestMs.Select(ms => (JsonNode?)ms)]);
        result["latencies"] = probe.LatenciesJson();
        var safety = await SafetyAsync(sp, probe, accepted - jobs.Count, arm == "job" ? 0 : a.Int("steps", 1), a).ConfigureAwait(false);
        result["safety"] = safety;
        var workflows = offers.Accepted.Where(o => !IsJob(o.Key)).Select(o => o.Value).ToHashSet();
        var accounted = drained && accepted > 0 && offers.EarlyCalls == 0 && accepted == jobs.Count + workflows.Count && !jobs.Overlaps(workflows)
            && offers.Unknown.IsEmpty && Num(rec, "remaining") == 0 && Num(rec, "measuredOffers") > 0;
        if (arm != "job" && drained)
        {
            // A matching count can hide a missing ID and an unexpected completion.
            // Page only after drain: the completed set is then stable, and the scan
            // cannot affect measured throughput or claim loss from a moving cursor.
            accounted &= await CompletedIdsMatchAsync(sp, probe, workflows, safety).ConfigureAwait(false);
        }

        if (arm != "wf")
        {
            var finished = jobs.Count(probe.JobFinishedAt.ContainsKey);
            safety["ordinaryJobsAccepted"] = jobs.Count;
            safety["ordinaryJobsFinished"] = finished;
            accounted &= jobs.Count > 0 && finished == jobs.Count;
            if (drained)
            {
                // Finish hooks include activation jobs. Independently enumerate
                // only ordinary jobs and require one execution per accepted ID.
                var session = sp.GetRequiredService<IManagementSession>();
                var missing = new HashSet<Guid>(jobs);
                long unexpected = 0, invalid = 0;
                string? cursor = null;
                do
                {
                    var query = new JobListQuery(Queue: LoadRegistration.Queue, Limit: 500, Cursor: cursor, HideActivations: true);
                    var page = await BenchMode.RetryBudgetAsync(() => session.ListJobsAsync(Reader, query)).ConfigureAwait(false);
                    foreach (var job in page.Items)
                    {
                        if (!missing.Remove(job.JobId))
                        {
                            unexpected++;
                        }

                        if (job is not { State: "succeeded", ExecutionCount: 1 })
                        {
                            invalid++;
                        }
                    }

                    cursor = page.Next;
                }
                while (cursor is not null);

                safety["acceptedJobIdsMissing"] = missing.Count;
                safety["unexpectedOrRepeatedJobIds"] = unexpected;
                safety["invalidJobExecutions"] = invalid;
                accounted &= missing.Count == 0 && unexpected == 0 && invalid == 0;
            }
        }

        if (arm == "mixed")
        {
            result["rssMiBPerSecond"] = rss;
            accounted &= workflows.Count > 0;
        }

        await StopAsync(hosted).ConfigureAwait(false);
        if (probe.Trace is { } events)
        {
            result["trace"] = new JsonArray([.. events.OrderBy(e => e.At).Select(e => new JsonObject
            {
                ["event"] = e.Event, ["atMs"] = Ms(e.At - t0), ["durationMs"] = e.DurationMs,
            })]);
        }

        // Join only after shutdown: a body may return before DispatchAsync
        // supplies the job ID, or after a replacement attempt has settled.
        if (arm != "wf")
        {
            var anomalies = new JsonArray();
            var mismatches = 0;
            foreach (var sequence in offers.Accepted.Keys.Where(IsJob).Union(returns.Keys))
            {
                var known = offers.Accepted.TryGetValue(sequence, out var id) && IsJob(sequence);
                var count = returns.GetValueOrDefault(sequence);
                if (known && count == 1)
                {
                    continue;
                }

                mismatches++;
                if (anomalies.Count < 20)
                {
                    anomalies.Add(new JsonObject
                    {
                        ["sequence"] = sequence, ["jobId"] = known ? id.ToString("D") : null, ["returns"] = count,
                    });
                }
            }

            safety["ordinaryBodiesReturned"] = LoadHandler.Returned;
            safety["ordinaryReturnMismatches"] = mismatches;
            safety["ordinaryReturnSamples"] = anomalies;
            accounted &= mismatches == 0 && LoadHandler.Returned == jobs.Count;
        }

        var losses = probe.Counts.Counter("authorityLost");
        var committed = probe.Counts.Counter("step.attempts:succeeded");
        safety["authorityLost"] = losses;
        safety["committedSteps"] = committed;
        // Preserve the strict mixed-hour gate. A capacity screen can still locate
        // the first refusal if every accepted ID and every offer was reconciled.
        var acceptedWorkSafe = safety["pass"]!.GetValue<bool>() && accounted && losses == 0
            && accepted + offers.Refused.Values.Sum() + offers.SkippedInflightCap == offers.Scheduled.Count
            && committed == (long)workflows.Count * a.Int("steps", 1);
        safety["acceptedWorkSafe"] = acceptedWorkSafe;
        safety["pass"] = acceptedWorkSafe && (arm != "mixed" || accepted == offers.Scheduled.Count);
        return drained ? 0 : 1;
    }

    // ------------------------------------------------------------------------------------------------------------------- D

    static async Task<bool> CompletedIdsMatchAsync(IServiceProvider sp, WfProbe probe, HashSet<Guid> workflows, JsonObject safety)
    {
        var session = sp.GetRequiredService<IManagementSession>();
        var missing = new HashSet<Guid>(workflows);
        long unexpected = 0;
        string? cursor = null;
        do
        {
            var query = new WorkflowListQuery(State: "completed", Limit: 200, Cursor: cursor);
            var page = await BenchMode.RetryBudgetAsync(() => session.ListWorkflowsAsync(Reader, query)).ConfigureAwait(false);
            unexpected += page.Items.Count(run => !missing.Remove(run.RunId));
            cursor = page.Next;
        }
        while (cursor is not null);

        safety["acceptedWorkflowIdsMissing"] = missing.Count;
        safety["unexpectedOrRepeatedWorkflowIds"] = unexpected;
        return missing.Count == 0 && unexpected == 0 && workflows.SetEquals(probe.CompletedAt.Keys)
            && Num(safety, "storeCompleted") == workflows.Count;
    }

    static async Task<int> ParkedAsync(Args a, string store, WfProbe probe, JsonObject result)
    {
        var parked = a.Int("parked", 1000);
        var dueCount = a.Int("due", 100);
        var lead = a.Double("lead-s", 20);
        var early = a.Int("early-signals", 20);
        if (parked < 1 || dueCount < 1 || early < 0 || early > parked || lead <= 0)
        {
            throw new ArgumentException("D requires positive parked, due and lead-s, and 0 <= early-signals <= parked.");
        }

        result["parked"] = parked;
        result["due"] = dueCount;
        result["earlySignals"] = early;
        await using var setup = await SetupAsync(a, store, probe).ConfigureAwait(false);
        result["serverVersion"] = setup.ServerVersion;
        var sp = setup.Provider;
        probe.Hook(sp.GetRequiredService<WorkerEngine>());
        var hosted = Hosted(sp);
        await StartAsync(hosted).ConfigureAwait(false);
        var client = sp.GetRequiredService<IWorkflowClient>();
        var pad = LoadJob.Create(0, a.Int("payload", 1024)).Pad;
        probe.Phase = "seed:";
        var seed = Stopwatch.StartNew();
        var parkedRuns = new Guid[parked];
        var callers = SeedCallers(a, result, 32);
        await ParallelAsync(parked, callers, async i => parkedRuns[i] = (await client.StartAsync(
            new WfBenchRun(i, 0, 0, 0, pad, Waits: 1, TimeoutSeconds: 86400)).ConfigureAwait(false)).RunId.Value).ConfigureAwait(false);
        result["submissionSeconds"] = Math.Round(seed.Elapsed.TotalSeconds, 2);
        var seedBudget = a.Double("seed-timeout-s", Math.Max(120, parked / 50.0));
        result["postSubmissionWaitBudgetSeconds"] = seedBudget;
        var seeded = await WaitUntilAsync(() => probe.Counts.Counter("parked:single") >= parked, TimeSpan.FromSeconds(seedBudget)).ConfigureAwait(false);
        result["seedSeconds"] = Math.Round(seed.Elapsed.TotalSeconds, 2);
        result["seeded"] = seeded;
        result["seedParked"] = probe.Counts.Counter("parked:single");
        if (!seeded)
        {
            // A backlog of initial starts is not a parked population. Preserve
            // the failure and its store counts without launching the wake arm.
            result["safety"] = await SafetyAsync(sp, probe, 0, 0, a).ConfigureAwait(false);
            await StopAsync(hosted).ConfigureAwait(false);
            return 1;
        }

        // The due runs: all sleep until one instant, lead seconds away (enough for them all to park first).
        probe.Phase = "due:";
        var dueAt = DateTimeOffset.UtcNow.AddSeconds(lead);
        var dueTicks = Stopwatch.GetTimestamp() + (long)(lead * Stopwatch.Frequency);
        var dueRuns = new Guid[dueCount];
        await ParallelAsync(dueCount, Math.Min(16, callers), async i => dueRuns[i] = (await client.StartAsync(
            new WfBenchRun(parked + i, 0, 0, 0, pad, DueAt: dueAt)).ConfigureAwait(false)).RunId.Value).ConfigureAwait(false);
        var sleepsParked = await WaitUntilAsync(() => probe.Counts.Counter("parked:sleep") >= dueCount, TimeSpan.FromSeconds(lead)).ConfigureAwait(false)
            && Stopwatch.GetTimestamp() < dueTicks;

        // Random early signals to parked runs, spread from now to a few seconds after the due instant.
        var random = new Random(a.Int("seed", 22));
        var signalled = parkedRuns.OrderBy(_ => random.Next()).Take(early).ToArray();
        var signalAt = new ConcurrentDictionary<Guid, long>();
        var acceptedSignals = 0;
        var window = Math.Max(1, Ms(dueTicks - Stopwatch.GetTimestamp()) + 5000);
        var signals = signalled.Select(async run =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(random.Next((int)window))).ConfigureAwait(false);
            signalAt[run] = Stopwatch.GetTimestamp();
            var reply = await client.SignalAsync(new WorkflowRunId(run), "go1", "x", "early-" + run.ToString("N")).ConfigureAwait(false);
            if (reply.Disposition == SignalDisposition.Accepted)
            {
                Interlocked.Increment(ref acceptedSignals);
            }
        }).ToList();
        await Task.WhenAll(signals).ConfigureAwait(false);
        var woke = await WaitUntilAsync(() => dueRuns.All(r => probe.ResumedAt.ContainsKey((r, 1))) && signalled.All(r => probe.ResumedAt.ContainsKey((r, 1))),
            TimeSpan.FromSeconds(a.Double("timeout-s", lead + 120))).ConfigureAwait(false);
        var dueToResume = new LatencyReservoir();
        foreach (var r in dueRuns)
        {
            if (probe.ResumedAt.TryGetValue((r, 1), out var t))
            {
                dueToResume.Add(Ms(t - dueTicks));
            }
        }

        var signalToResume = new LatencyReservoir();
        foreach (var r in signalled)
        {
            if (probe.ResumedAt.TryGetValue((r, 1), out var t) && signalAt.TryGetValue(r, out var s))
            {
                signalToResume.Add(Ms(t - s));
            }
        }

        result["sleepsParkedBeforeDue"] = sleepsParked;
        result["woke"] = woke;
        // Keep the historical ledger field. The store records timer eligibility to claim, not a separate ready transition.
        result["wakeToReadyMs"] = probe.Latencies.TryGetValue("due:wake.delay:timer", out var w) ? WfProbe.Summary(w) : null;
        result["dueToResumeMs"] = WfProbe.Summary(dueToResume);
        result["signalToResumeMs"] = WfProbe.Summary(signalToResume);
        result["latencies"] = probe.LatenciesJson();
        await WaitUntilAsync(() => probe.Completed >= dueCount + early, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        // Every resumed run commits one marker. Do not equate entering the
        // marker body with durable completion, or let a different ID replace it.
        var safety = await SafetyAsync(sp, probe, dueCount + early, 1, a).ConfigureAwait(false);
        result["safety"] = safety;
        var expected = dueRuns.Concat(signalled).ToHashSet();
        var matched = await CompletedIdsMatchAsync(sp, probe, expected, safety).ConfigureAwait(false);
        await StopAsync(hosted).ConfigureAwait(false);
        safety["earlySignalsAccepted"] = acceptedSignals;
        safety["committedSteps"] = probe.Counts.Counter("step.attempts:succeeded");
        safety["authorityLost"] = probe.Counts.Counter("authorityLost");
        safety["pass"] = safety["pass"]!.GetValue<bool>() && matched && expected.Count == dueCount + early
            && acceptedSignals == early && Num(safety, "committedSteps") == expected.Count && Num(safety, "authorityLost") == 0
            && probe.Counts.Counter("parked:single") == parked && probe.Counts.Counter("parked:sleep") == dueCount
            && w?.Count == dueCount && dueToResume.Count == dueCount && signalToResume.Count == early;
        return sleepsParked && woke && result["wakeToReadyMs"] is not null ? 0 : 1;
    }

    // ------------------------------------------------------------------------------------------------------------------- E

    static async Task ArchiveTailAsync(IServiceProvider sp, WfProbe probe, Guid[] runs, int k, int archives, int callers)
    {
        var session = sp.GetRequiredService<IManagementSession>();
        var operatorCaller = new ManagementCaller(new ManagementActor("svc:wf22", null, "host"),
            [new ManagementGrant(ManagementPermissions.WorkflowsRead), new ManagementGrant(ManagementPermissions.WorkflowsRerun)]);
        var tails = new string[runs.Length];
        await ParallelAsync(runs.Length, callers, async i =>
        {
            var page = await session.ListWorkflowStepsAsync(Reader, runs[i], limit: 100).ConfigureAwait(false);
            tails[i] = page.Items.Single(s => s.Name == "s" + (k - 1).ToString(CultureInfo.InvariantCulture)).StepId;
        }).ConfigureAwait(false);
        for (var generation = 1; generation <= archives; generation++)
        {
            await ParallelAsync(runs.Length, callers, async i =>
            {
                var detail = await session.GetWorkflowAsync(Reader, runs[i]).ConfigureAwait(false);
                if (detail.Run.State != "waiting" || detail.Run.Generation != generation)
                {
                    throw new InvalidOperationException("Archive seeding did not reach the expected generation.");
                }

                var command = new WorkflowControlRequest(Guid.NewGuid(), detail.Run.Revision, generation, "WF22 archived tail")
                    { StepId = tails[i], Acknowledge = true };
                var reply = await session.ControlWorkflowAsync(operatorCaller, runs[i], "rerun", command).ConfigureAwait(false);
                if (!reply.Succeeded)
                {
                    throw new InvalidOperationException("Archive rerun failed: " + reply.Code);
                }
            }).ConfigureAwait(false);
            if (!await WaitUntilAsync(() => probe.Counts.Counter("parked:single") == (generation + 1L) * runs.Length,
                TimeSpan.FromSeconds(120)).ConfigureAwait(false))
            {
                throw new TimeoutException("Rerun did not park after archiving a tail.");
            }
        }

        await ParallelAsync(runs.Length, callers, async i =>
        {
            var tail = await session.GetWorkflowStepAsync(Reader, runs[i], tails[i]).ConfigureAwait(false);
            if (tail.Step.Generation != archives + 1 || tail.Attempts.Count != 1
                || !tail.Superseded.Where(s => s.State == "succeeded").Select(s => s.Generation).Order().SequenceEqual(Enumerable.Range(1, archives)))
            {
                throw new InvalidOperationException("Archived tail generations do not match the requested population.");
            }
        }).ConfigureAwait(false);
    }

    static async Task<int> ResumeAsync(Args a, string store, WfProbe probe, JsonObject result)
    {
        var k = a.Int("checkpoints", 10);
        var m = a.Int("runs", 100);
        var width = a.Int("fan-out", 1);
        var archives = a.Int("archived-tails", 0);
        if (archives is < 0 or > 100 || (archives > 0 && (width != 1 || k > 100 || a.Double("body-ms", 0) != 0)))
        {
            throw new ArgumentException("Archived replay needs 1–100 sequential no-op checkpoints and at most 100 archived tails.");
        }

        if (k is < 1 or > 9998 || m < 1 || width < 1 || width > k)
        {
            throw new ArgumentException("E needs positive runs, 1–9998 checkpoints and a fan-out between 1 and the checkpoint count.");
        }

        using var process = Process.GetCurrentProcess();
        result["fanOut"] = width;
        result["checkpoints"] = k;
        result["runs"] = m;
        await using var setup = await SetupAsync(a, store, probe).ConfigureAwait(false);
        result["serverVersion"] = setup.ServerVersion;
        var first = Hosted(setup.Provider);
        await StartAsync(first).ConfigureAwait(false);
        var client = setup.Provider.GetRequiredService<IWorkflowClient>();
        var pad = LoadJob.Create(0, a.Int("payload", 1024)).Pad;
        probe.Phase = "seed:";
        var runs = new Guid[m];
        var seed = Stopwatch.StartNew();
        var callers = SeedCallers(a, result, 16);
        await ParallelAsync(m, callers, async i => runs[i] = (await client.StartAsync(
            new WfBenchRun(i, k, a.Int("result-bytes", 128), a.Double("body-ms", 0), pad, Waits: 2)
            { FanOut = width == 1 ? 0 : width, ArchiveTail = archives > 0 }).ConfigureAwait(false)).RunId.Value).ConfigureAwait(false);
        var seeded = await WaitUntilAsync(() => probe.Counts.Counter("parked:single") >= m, TimeSpan.FromSeconds(Math.Max(120, m * k / 20.0))).ConfigureAwait(false);
        if (seeded && archives > 0)
        {
            await ArchiveTailAsync(setup.Provider, probe, runs, k, archives, callers).ConfigureAwait(false);
        }

        result["archivedTailsPerRun"] = archives;
        result["seedSeconds"] = Math.Round(seed.Elapsed.TotalSeconds, 2);
        result["seeded"] = seeded;
        await StopAsync(first).ConfigureAwait(false);
        if (!seeded)
        {
            return 1;
        }

        // Cold: a new host (new connections, new engine) on the same store resumes every run.
        await using var cold = setup.Rebuild();
        var hosted = Hosted(cold);
        await StartAsync(hosted).ConfigureAwait(false);
        var coldClient = cold.GetRequiredService<IWorkflowClient>();
        async Task<(LatencyReservoir Latency, JsonObject Calls, bool Done)> Phase(string phase, int wait)
        {
            probe.Phase = phase + ":";
            var before = setup.Counters is null ? null : await setup.Counters().ConfigureAwait(false);
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            var sent = new ConcurrentDictionary<Guid, long>();
            await ParallelAsync(m, 8, async i =>
            {
                sent[runs[i]] = Stopwatch.GetTimestamp();
                await coldClient.SignalAsync(new WorkflowRunId(runs[i]), "go" + wait.ToString(CultureInfo.InvariantCulture), "x", $"{phase}-{i}").ConfigureAwait(false);
            }).ConfigureAwait(false);
            var done = await WaitUntilAsync(() => runs.All(r => probe.ResumedAt.ContainsKey((r, wait))), TimeSpan.FromSeconds(Math.Max(60, m * k / 50.0))).ConfigureAwait(false);
            process.Refresh();
            result[phase + "Resources"] = new JsonObject
            {
                ["processAllocatedBytesPerRun"] = (GC.GetTotalAllocatedBytes(precise: true) - allocated) / (double)m,
                ["processCpuMsPerRun"] = (process.TotalProcessorTime - cpu).TotalMilliseconds / m,
                ["processPeakWorkingSetBytes"] = process.PeakWorkingSet64,
            };
            var after = setup.Counters is null ? null : await setup.Counters().ConfigureAwait(false);
            var latency = new LatencyReservoir();
            foreach (var r in runs)
            {
                if (probe.ResumedAt.TryGetValue((r, wait), out var t))
                {
                    latency.Add(Ms(t - sent[r]));
                }
            }

            return (latency, StoreCalls(before, after, 0, m), done);
        }

        var (coldLatency, coldCalls, coldDone) = await Phase("cold", 1).ConfigureAwait(false);
        var parked = await WaitUntilAsync(() => probe.Counts.Counter("parked:single") == (2L + archives) * m, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        result["parkedBeforeWarm"] = parked;
        if (!coldDone || !parked)
        {
            await StopAsync(hosted).ConfigureAwait(false);
            return 1;
        }

        var (warmLatency, warmCalls, warmDone) = await Phase("warm", 2).ConfigureAwait(false);
        var settled = await WaitUntilAsync(() => probe.Completed >= m, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        result["cold"] = new JsonObject
        {
            ["signalToResumeMs"] = WfProbe.Summary(coldLatency), ["storeCallsPerResume"] = coldCalls,
            ["historyReadsPerRun"] = probe.Counts.Counter("cold:historyReads") / (double)m,
            ["historyBytesPerRun"] = probe.Counts.Counter("cold:historyBytes") / (double)m,
            ["historyBytesDecoded"] = probe.Latencies.Where(kv => kv.Key.StartsWith("cold:history.read.size:activation", StringComparison.Ordinal)).Select(kv => WfProbe.Summary(kv.Value)).FirstOrDefault(),
        };
        result["warm"] = new JsonObject
        {
            ["signalToResumeMs"] = WfProbe.Summary(warmLatency), ["storeCallsPerResume"] = warmCalls,
            ["historyReadsPerRun"] = probe.Counts.Counter("warm:historyReads") / (double)m,
            ["historyBytesPerRun"] = probe.Counts.Counter("warm:historyBytes") / (double)m,
            ["historyBytesDecoded"] = probe.Latencies.Where(kv => kv.Key.StartsWith("warm:history.read.size:activation", StringComparison.Ordinal)).Select(kv => WfProbe.Summary(kv.Value)).FirstOrDefault(),
        };
        result["latencies"] = probe.LatenciesJson();
        result["safety"] = await SafetyAsync(cold, probe, m, k + 2, a).ConfigureAwait(false);
        await StopAsync(hosted).ConfigureAwait(false);
        result["distinctBodies"] = probe.Bodies.Count;
        return warmDone && settled && probe.Bodies.Count == (long)m * (k + archives + 2) ? 0 : 1;
    }

    // ------------------------------------------------------------------------------------------------------------------- G

    static async Task<int> WorkerChildAsync(Args a, string store, WfProbe probe)
    {
        await using var setup = await SetupAsync(a, store, probe).ConfigureAwait(false);
        var hosted = Hosted(setup.Provider);
        await StartAsync(hosted).ConfigureAwait(false);
        Console.WriteLine("ready");
        while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } line && line != "stop")
        {
            if (line == "disconnect" && a.Has("soak-worker"))
            {
                probe.Dispose();
                Console.WriteLine("disconnected");
            }
            else if (line == "prefix" && a.Has("soak-worker"))
            {
                Console.WriteLine($"prefix {probe.Counts.Counter("canaryParts")} spans {probe.Counts.Counter("spans:" + WorkflowTelemetry.CheckpointSpan)}");
            }
        }

        await StopAsync(hosted).ConfigureAwait(false);
        if (a.Has("soak-worker"))
        {
            Console.WriteLine($"canaryParts {probe.Counts.Counter("canaryParts")}");
            Console.WriteLine($"checkpoints {probe.Counts.Counter("spans:" + WorkflowTelemetry.CheckpointSpan)}");
            Console.WriteLine($"ordinary {LoadHandler.Returned}");
        }

        Console.WriteLine($"bodies {probe.Bodies.Count} reexecuted {probe.Bodies.Count(kv => kv.Value > 1)}");
        return 0;
    }

    static async Task<int> OverloadAsync(Args a, string store, WfProbe probe, JsonObject result)
    {
        var rate = a.Double("rate", 100);
        var overload = a.Double("overload", 1.5);
        var overloadS = a.Double("overload-s", 60);
        var recoverS = a.Double("recover-s", 120);
        var killAt = a.Double("kill-at-s", recoverS / 4);
        var slots = a.Int("slots", 16);
        var steps = a.Int("steps", 1);
        var restart = a.Double("restart-after-s", 5);
        if (!(rate > 0 && overload > 1 && overloadS > 0 && recoverS > 0 && killAt >= 0 && killAt < recoverS && restart >= 0)
            || !double.IsFinite(rate * overload * overloadS + rate * recoverS + restart) || rate * overload * overloadS < 1
            || rate * recoverS < 1 || steps <= 0 || slots <= 0 || a.Int("safety-sample", 20) <= 0 || a.Int("max-inflight", 2000) <= 0)
        {
            throw new ArgumentException("G requires two nonempty phases, a kill during recovery, positive capacity and a saved-step sample.");
        }

        await using var setup = await SetupAsync(a, store, probe, withWorker: false).ConfigureAwait(false);
        result["serverVersion"] = setup.ServerVersion;
        var sp = setup.Provider;
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(a.OptStr("out") ?? Path.GetTempFileName())!, "g-children-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        result["producerCalls"] = a.Int("producer-calls", 2);
        string[] ChildArgs() => ["wf", "--scenario", "worker", "--store", store, "--store-reuse", "--slots", slots.ToString(CultureInfo.InvariantCulture),
            "--body-ms", a.Double("body-ms", 0).ToString(CultureInfo.InvariantCulture),
            .. new[] { "conn", "db", "redis", "lease-seconds", "producer-calls" }.Where(f => a.OptStr(f) is not null).SelectMany(f => new[] { "--" + f, a.OptStr(f)! }),
            .. setup.SqliteFile is { } file ? new[] { "--sqlite-file", file } : []];
        var children = new List<ChildProcess>();
        ChildProcess Spawn(string name)
        {
            var c = ChildProcess.Start(name, Path.Combine(dir, name + ".log"), ChildArgs());
            lock (children)
            {
                children.Add(c);
            }

            c.WaitFor("ready", TimeSpan.FromSeconds(120));
            return c;
        }

        try
        {
            var victim = Spawn("worker-1");
            Spawn("worker-2");
            var client = sp.GetRequiredService<IWorkflowClient>();
            var session = sp.GetRequiredService<IManagementSession>();
            var offers = new Offers();
            var samples = new JsonArray();
            var t0 = Stopwatch.GetTimestamp();
            using var sampling = new CancellationTokenSource();
            var drainedSamples = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var drained = false;
            var sampler = Task.Run(async () =>
            {
                var stable = 0;
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(sampling.Token).ConfigureAwait(false))
                {
                    var afterDrain = Volatile.Read(ref drained);
                    var row = new JsonObject { ["t"] = Math.Round(Ms(Stopwatch.GetTimestamp() - t0) / 1000, 1), ["accepted"] = offers.Accepted.Count };
                    row["afterDrain"] = afterDrain;
                    try
                    {
                        var stats = await session.GetWorkflowStatsAsync(Reader, new WorkflowStatsQuery(), sampling.Token).ConfigureAwait(false);
                        foreach (var g in stats.Cells.GroupBy(c => c.State))
                        {
                            row[g.Key] = g.Sum(c => c.Runs);
                        }

                        row["oldestReadyAgeS"] = stats.Cells.Where(c => c.State == "ready").Select(c => c.OldestAgeSeconds).DefaultIfEmpty(0).Max();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        row["statsError"] = ex.GetType().Name;
                    }

                    ChildProcess[] live;
                    lock (children)
                    {
                        live = [.. children.Where(c => !c.HasExited)];
                    }

                    var rss = live.Select(c => RssMb(c.Id)).ToArray();
                    row["childRssMb"] = new JsonArray([.. rss.Select(mb => (JsonNode?)mb)]);
                    samples.Add(row);
                    stable = afterDrain && IsRecovered(row, 0) && Num(row, "running") == 0 && Num(row, "waiting") == 0
                        && Num(row, "completed") == offers.Accepted.Count && rss.Length == 2 && rss.All(mb => mb > 0) ? stable + 1 : 0;
                    if (stable >= RecoverySamples)
                    {
                        drainedSamples.TrySetResult();
                    }
                }
            });
            var killTask = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(overloadS + killAt)).ConfigureAwait(false);
                if (victim.HasExited)
                {
                    throw new InvalidOperationException("The selected worker exited before the scheduled kill.");
                }

                result["killedAtS"] = Math.Round(Ms(Stopwatch.GetTimestamp() - t0) / 1000, 1);
                lock (children)
                {
                    children.Remove(victim);
                }

                await victim.DisposeAsync().ConfigureAwait(false); // SIGKILL, no graceful stop
                await Task.Delay(TimeSpan.FromSeconds(restart)).ConfigureAwait(false);
                Spawn("worker-3");
                result["restartedAtS"] = Math.Round(Ms(Stopwatch.GetTimestamp() - t0) / 1000, 1);
            });
            await Task.WhenAll(killTask, OfferAsync(offers, [(rate * overload, overloadS), (rate, recoverS)],
                async i => (await client.StartAsync(Input(a, i)).ConfigureAwait(false)).RunId.Value, a.Int("max-inflight", 2000), t0)).ConfigureAwait(false);

            // Drain: until every accepted run is terminal (store stats), then reconcile each by identity.
            var drainStart = Stopwatch.StartNew();
            var drainLimit = TimeSpan.FromSeconds(a.Double("drain-s", 300));
            long open;
            do
            {
                await Task.Delay(1000).ConfigureAwait(false);
                var stats = await session.GetWorkflowStatsAsync(Reader, new WorkflowStatsQuery()).ConfigureAwait(false);
                open = stats.Cells.Where(c => c.State is "ready" or "running" or "waiting").Sum(c => c.Runs);
            }
            while (open > 0 && drainStart.Elapsed < drainLimit);
            result["drainSeconds"] = Math.Round(drainStart.Elapsed.TotalSeconds, 1);
            // A busy store may first drop below threshold on the very last drain poll.
            // Keep measuring, without charging the confirmation window to the drain.
            if (open == 0)
            {
                Volatile.Write(ref drained, true);
                await Task.WhenAny(drainedSamples.Task, sampler, Task.Delay(TimeSpan.FromSeconds(15))).ConfigureAwait(false);
            }

            await sampling.CancelAsync().ConfigureAwait(false);
            await sampler.ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);

            var completedAt = new ConcurrentDictionary<Guid, long>();
            var states = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            var accepted = offers.Accepted.ToArray();
            var wallNow = DateTimeOffset.UtcNow;
            var tickNow = Stopwatch.GetTimestamp();
            await ParallelAsync(accepted.Length, 16, async i =>
            {
                var status = await client.GetAsync(new WorkflowRunId(accepted[i].Value)).ConfigureAwait(false);
                states.AddOrUpdate(status?.State ?? "missing", 1, (_, v) => v + 1);
                if (status is { State: "completed", CompletedAt: { } at })
                {
                    // Store completion time mapped onto the local monotonic clock.
                    completedAt[accepted[i].Value] = tickNow - (long)((wallNow - at).TotalSeconds * Stopwatch.Frequency);
                }
            }).ConfigureAwait(false);
            var rec = Reconcile(offers, id => completedAt.TryGetValue(id, out var t) ? t : null, t0, 0, overloadS + recoverS);
            rec["finalStates"] = new JsonObject([.. states.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]);
            result["rate"] = rate;
            result["overloadRate"] = rate * overload;
            result["reconcile"] = rec;
            result["samples"] = samples;
            result["drainConfirmed"] = drainedSamples.Task.IsCompletedSuccessfully;
            result["recoveryAfterOverloadS"] = RecoverySeconds(samples, overloadS, 2.0 * slots);
            result["recoveryAfterKillS"] = result["killedAtS"] is JsonValue k ? RecoverySeconds(samples, k.GetValue<double>(), 2.0 * slots) : null;
            result["oldestReadyAgeMaxS"] = samples.Select(s => Num(s as JsonObject, "oldestReadyAgeS")).DefaultIfEmpty(0).Max();
            // Only child processes execute bodies. Sample persisted steps by
            // reconciled ID, not the producer's empty worker-hook dictionary.
            var safety = await SafetyAsync(sp, probe, completedAt.Count, steps, a, lost: accepted.Length - completedAt.Count,
                reconciled: completedAt.Keys).ConfigureAwait(false);
            result["safety"] = safety;
            result["drained"] = open == 0;
            result["steps"] = steps;
            // Surviving workers report step bodies run more than once (expected only for activations the killed worker held).
            var reexecuted = new JsonObject();
            foreach (var c in children)
            {
                if (c.HasExited || await c.StopAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false) != 0)
                {
                    continue;
                }

                try
                {
                    var fields = c.WaitFor("bodies ", TimeSpan.FromSeconds(5)).Split(' ');
                    if (fields is ["bodies", var total, "reexecuted", var repeats])
                    {
                        reexecuted[c.Name] = new JsonObject
                        {
                            ["bodies"] = int.Parse(total, CultureInfo.InvariantCulture),
                            ["reexecuted"] = int.Parse(repeats, CultureInfo.InvariantCulture),
                        };
                    }
                }
                catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
                {
                    reexecuted[c.Name] = null;
                }
            }

            result["survivorBodies"] = reexecuted;
            var reports = reexecuted.Select(kv => kv.Value).OfType<JsonObject>().ToList();
            safety["survivorReports"] = reports.Count;
            safety["survivorReexecutions"] = reports.Sum(r => r["reexecuted"]!.GetValue<int>());
            safety["pass"] = safety["pass"]!.GetValue<bool>() && reports.Count == 2 && Num(safety, "survivorReexecutions") == 0
                && accepted.Length > 0 && Num(safety, "storeCompleted") == accepted.Length && offers.Unknown.IsEmpty;

            return open == 0 && drainedSamples.Task.IsCompletedSuccessfully
                && result["recoveryAfterOverloadS"] is not null && result["recoveryAfterKillS"] is not null ? 0 : 1;
        }
        finally
        {
            foreach (var c in children)
            {
                await c.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    const int RecoverySamples = 5;

    // A successful stats read omits empty states. A failed read is not evidence of an empty queue.
    static bool IsRecovered(JsonObject row, double threshold) => !row.ContainsKey("statsError") && Num(row, "ready") <= threshold;

    /// <summary>Seconds after <paramref name="fromS"/> until ready runs stay at or under the threshold for five samples in a row.</summary>
    static double? RecoverySeconds(JsonArray samples, double fromS, double threshold)
    {
        var rows = samples.OfType<JsonObject>().Where(s => Num(s, "t") >= fromS).ToList();
        for (var i = 0; i + RecoverySamples <= rows.Count; i++)
        {
            if (rows.Skip(i).Take(RecoverySamples).All(r => IsRecovered(r, threshold)))
            {
                return Math.Round(Num(rows[i], "t") - fromS, 1);
            }
        }

        return null;
    }

    static double RssMb(int pid)
    {
        try
        {
            var line = File.ReadLines($"/proc/{pid}/status").FirstOrDefault(l => l.StartsWith("VmRSS:", StringComparison.Ordinal));
            return line is null ? 0 : Math.Round(double.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture) / 1024, 1);
        }
        catch (IOException)
        {
            return 0;
        }
    }

    // ------------------------------------------------------------------------------------------------------------------- safety

    /// <summary>
    /// The WF22 safety floor after a run, read from the store through the management session (the same reads on every store), after
    /// up to <c>--settle-s</c> (default 30) for in-flight work to finish:
    /// stuck eligible runs (ready or running), orphan activations (activation jobs eligible now and not finished: pending, reserved or
    /// running; future timers do not count), lost committed effects (runs this process saw complete that the store does not hold as
    /// completed, plus a sample of completed runs whose saved steps are fewer than expected) and double resolutions (a step body run
    /// twice, or a run completed twice, with no crash in the run). <paramref name="lost"/> adds accepted runs that never completed (G).
    /// </summary>
    static async Task<JsonObject> SafetyAsync(IServiceProvider sp, WfProbe probe, long expectCompleted, int expectSteps, Args a, long lost = 0,
        ICollection<Guid>? reconciled = null)
    {
        var session = sp.GetRequiredService<IManagementSession>();
        var settle = Stopwatch.StartNew();
        long stuck, orphans;
        ICollection<Guid> observed;
        Dictionary<string, long> runStates;
        Dictionary<string, long> activationJobs;
        do
        {
            // Keys is a snapshot. Only compare completions already observed before the store
            // read, even when workers keep draining through the job read and step sampling.
            observed = reconciled ?? probe.CompletedAt.Keys;
            var stats = await BenchMode.RetryBudgetAsync(() => session.GetWorkflowStatsAsync(Reader, new WorkflowStatsQuery())).ConfigureAwait(false);
            runStates = stats.Cells.GroupBy(c => c.State).ToDictionary(g => g.Key, g => g.Sum(c => c.Runs), StringComparer.Ordinal);
            var jobs = await BenchMode.RetryBudgetAsync(() => session.GetJobStatsAsync(Reader,
                new JobStatsQuery(Buckets: 1, JobName: WorkflowActivation.Name))).ConfigureAwait(false);
            activationJobs = jobs.Now.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            stuck = runStates.GetValueOrDefault("ready") + runStates.GetValueOrDefault("running");
            orphans = activationJobs.GetValueOrDefault("pending") + activationJobs.GetValueOrDefault("reserved") + activationJobs.GetValueOrDefault("running");
            if (stuck == 0 && orphans == 0 && observed.Count >= expectCompleted)
            {
                break;
            }

            await Task.Delay(500).ConfigureAwait(false);
        }
        while (settle.Elapsed < TimeSpan.FromSeconds(a.Double("settle-s", 30)));

        var storeCompleted = runStates.GetValueOrDefault("completed");
        var missingCompleted = Math.Max(0, observed.Count - storeCompleted);
        long shortRuns = 0, sampled = 0;
        if (expectSteps > 0)
        {
            foreach (var run in observed.Take(a.Int("safety-sample", 20)))
            {
                var succeeded = 0;
                string? cursor = null;
                do
                {
                    var page = await BenchMode.RetryBudgetAsync(() => session.ListWorkflowStepsAsync(Reader, run, limit: 200, cursor: cursor)).ConfigureAwait(false);
                    succeeded += page.Items.Count(s => s.State == "succeeded");
                    cursor = page.Next;
                }
                while (cursor is not null && succeeded < expectSteps);

                sampled++;
                if (succeeded < expectSteps)
                {
                    shortRuns++;
                }
            }
        }

        var reexecuted = probe.Bodies.Count(kv => kv.Value > 1);
        var completedTwice = probe.Counts.Counter("completionSeenTwice");
        var lostEffects = missingCompleted + shortRuns + lost;
        return new JsonObject
        {
            ["settleSeconds"] = Math.Round(settle.Elapsed.TotalSeconds, 1),
            ["runStates"] = new JsonObject([.. runStates.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
            ["activationJobsLive"] = new JsonObject([.. activationJobs.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))]),
            ["expectedCompleted"] = expectCompleted, ["observedCompleted"] = observed.Count, ["storeCompleted"] = storeCompleted,
            ["stuckEligibleRuns"] = stuck, ["orphanActivations"] = orphans,
            ["lostCommittedEffects"] = lostEffects, ["sampledRuns"] = sampled, ["sampledRunsShort"] = shortRuns, ["acceptedNeverCompleted"] = lost,
            ["doubleResolutions"] = reexecuted + completedTwice, ["stepBodiesReexecuted"] = reexecuted, ["completionSeenTwice"] = completedTwice,
            ["pass"] = stuck == 0 && orphans == 0 && lostEffects == 0 && reexecuted + completedTwice == 0
                && observed.Count == expectCompleted && storeCompleted == expectCompleted
                && (expectSteps == 0 || expectCompleted == 0 || sampled > 0),
        };
    }
}
