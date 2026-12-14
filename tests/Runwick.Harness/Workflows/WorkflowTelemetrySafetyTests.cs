using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Registration;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;
using T = Runwick.Telemetry.Telemetry;

namespace Runwick.Harness.Workflows;

// Step attempts and rejected signals have no workflow-name dimension. Other
// fixtures also run "later", and a throwing listener affects the entire process.
[CollectionDefinition(nameof(WorkflowTelemetryIsolation), DisableParallelization = true)]
public sealed class WorkflowTelemetryIsolation;

/// <summary>A workflow with a unique name, so the process-wide instruments can be counted exactly for it (24 §19).</summary>
[WorkflowName("test.tel8")]
public sealed record TelWorkflow(string Script, string Note = "") : IWorkflow<string>;

[WorkflowName("test.tel8.child")]
public sealed record TelChild(string Note = "") : IWorkflow<string>;

public sealed class TelScripts
{
    public ConcurrentDictionary<string, Func<IWorkflowContext, TelWorkflow, Task<string>>> Scripts { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, int> Counters { get; } = new(StringComparer.Ordinal);

    public int Hit(string name) => Counters.AddOrUpdate(name, 1, (_, n) => n + 1);

    public int Count(string name) => Counters.GetValueOrDefault(name);
}

internal sealed class TelHandler(TelScripts scripts) : IWorkflowHandler<TelWorkflow, string>
{
    public Task<string> RunAsync(TelWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken) => scripts.Scripts[input.Script](wf, input);
}

internal sealed class TelChildHandler : IWorkflowHandler<TelChild, string>
{
    public Task<string> RunAsync(TelChild input, IWorkflowContext wf, CancellationToken cancellationToken) => Task.FromResult("child:" + input.Note);
}

/// <summary>
/// WF19 and WF20 on every store (24 §19, 18 §3 and §6): the telemetry of real runs through success, backoff, replay, cancellation, child
/// work, a lost reply after commit and a failed settlement, against the frozen names, units and links; a secret planted in every
/// business input reaching no metric, span, log or default read; and listeners that throw or block, or a store sample that never returns,
/// changing nothing about a run.
/// </summary>
public abstract class WorkflowTelemetrySafetyTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    const string Name = "test.tel8", ChildName = "test.tel8.child";

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly JsonSerializerOptions Reflection = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    static IManagementSession Session(WorkerHost w) => w.Services.GetRequiredService<IManagementSession>();

    static string Json(object? value) => JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), Reflection);

    // ------------------------------------------------------------------ rig

    sealed class Rig
    {
        public ConcurrentDictionary<string, int> Calls { get; } = new(StringComparer.Ordinal);

        public Action<CountingStore>? Prepare { get; set; }
    }

    /// <summary>A host for the unique telemetry workflows whose store is a counting decorator (lost replies, a stalled sample).</summary>
    static WorkerHost Make(DriverFixture f, TelScripts scripts, Rig rig, ILoggerProvider? logs = null, string collector = "tel8", bool collect = true) =>
        WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1,
            services: s =>
            {
                s.AddSingleton(scripts);
                if (logs is not null)
                {
                    s.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
                }
            },
            configure: r =>
            {
                r.AddWorkflow<TelWorkflow, TelHandler>();
                r.AddWorkflow<TelChild, TelChildHandler>();
                r.ConfigureJob<WorkflowActivation>().WithRetryDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)).WithMaxExecutions(3);
                r.Telemetry(t =>
                {
                    t.CollectorName = collector;
                    t.CollectApplicationMetrics = collect;
                    t.ApplicationSamplePeriod = TimeSpan.FromSeconds(5);
                });
            },
            overrides: s =>
            {
                var inner = s.Last(d => d.ServiceType == typeof(IWorkflowStore));
                s.Add(ServiceDescriptor.Singleton<IWorkflowStore>(sp =>
                {
                    var counting = new CountingStore(inner.ImplementationFactory is { } make ? (IWorkflowStore)make(sp) : (IWorkflowStore)inner.ImplementationInstance!,
                        rig.Calls);
                    rig.Prepare?.Invoke(counting);
                    return counting;
                }));
            });

    // ------------------------------------------------------------------ captures

    /// <summary>Every Runwick span and measurement, with the instrument units, and logs when a sink is attached.</summary>
    sealed class Capture : IDisposable
    {
        readonly ActivityListener _spans;
        readonly MeterListener _meters;
        int _started, _stopped;

        public ConcurrentQueue<Activity> Spans { get; } = new();

        public ConcurrentQueue<(string Name, double Value, Dictionary<string, string?> Tags)> Points { get; } = new();

        public ConcurrentDictionary<string, string?> Units { get; } = new(StringComparer.Ordinal);

        public int WorkflowSpansOpen => Volatile.Read(ref _started) - Volatile.Read(ref _stopped);

        public Capture()
        {
            _spans = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Runwick",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = a =>
                {
                    if (a.OperationName.StartsWith("runwick.workflow.", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _started);
                    }
                },
                ActivityStopped = a =>
                {
                    Spans.Enqueue(a);
                    if (a.OperationName.StartsWith("runwick.workflow.", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _stopped);
                    }
                },
            };
            ActivitySource.AddActivityListener(_spans);
            _meters = new MeterListener
            {
                InstrumentPublished = (i, l) =>
                {
                    if (i.Meter.Name == "Runwick")
                    {
                        Units[i.Name] = i.Unit;
                        l.EnableMeasurementEvents(i);
                    }
                },
            };
            _meters.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
            _meters.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
            _meters.Start();
        }

        void Add(Instrument i, double v, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var d = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var t in tags)
            {
                d[t.Key] = t.Value?.ToString();
            }

            Points.Enqueue((i.Name, v, d));
        }

        public void Observe() => _meters.RecordObservableInstruments();

        public double Sum(string name, params (string Key, string Value)[] tags) =>
            Points.Where(p => p.Name == name && tags.All(t => p.Tags.GetValueOrDefault(t.Key) == t.Value)).Sum(p => p.Value);

        public bool Has(string name, params (string Key, string Value)[] tags) => Sum(name, tags) > 0;

        /// <summary>Everything a backend would receive as text: instrument names and units, tag keys and values, span names, tags, events and links.</summary>
        public string Text()
        {
            var sb = new StringBuilder();
            foreach (var p in Points)
            {
                sb.Append(p.Name).Append(' ').Append(Units.GetValueOrDefault(p.Name)).Append(' ');
                foreach (var (k, v) in p.Tags)
                {
                    sb.Append(k).Append('=').Append(v).Append(' ');
                }

                sb.AppendLine();
            }

            foreach (var s in Spans)
            {
                sb.Append(s.OperationName).Append(' ').Append(s.DisplayName).Append(' ').Append(s.StatusDescription).Append(' ');
                foreach (var t in s.TagObjects)
                {
                    sb.Append(t.Key).Append('=').Append(t.Value).Append(' ');
                }

                foreach (var e in s.Events)
                {
                    sb.Append(e.Name).Append(' ');
                    foreach (var t in e.Tags)
                    {
                        sb.Append(t.Key).Append('=').Append(t.Value).Append(' ');
                    }
                }

                foreach (var l in s.Links)
                {
                    sb.Append(l.Context.TraceId).Append(' ');
                    foreach (var t in l.Tags ?? [])
                    {
                        sb.Append(t.Key).Append('=').Append(t.Value).Append(' ');
                    }
                }

                foreach (var b in s.Baggage)
                {
                    sb.Append(b.Key).Append('=').Append(b.Value).Append(' ');
                }

                sb.AppendLine();
            }

            return sb.ToString();
        }

        public void Dispose()
        {
            _meters.Dispose();
            _spans.Dispose();
        }
    }

    /// <summary>Keeps every log line with its structured values and exception.</summary>
    sealed class LogSink : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        // Only Runwick's own categories: a database driver's trace output is not what the scan is about.
        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("Runwick", StringComparison.Ordinal) ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> kv ? string.Join("|", kv.Select(p => p.Key + "=" + p.Value)) : "";
            Lines.Enqueue(eventId.Id + " " + formatter(state, exception) + " " + values + " " + exception);
        }

        public void Dispose()
        {
        }
    }

    /// <summary>A listener on the Runwick source and meter that runs <paramref name="call"/> on every span event and measurement.</summary>
    sealed class Hostile : IDisposable
    {
        readonly ActivityListener _spans;
        readonly MeterListener _meters;

        public Hostile(Action call)
        {
            _spans = new ActivityListener
            {
                ShouldListenTo = s => s.Name == "Runwick",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = _ => call(),
                ActivityStopped = _ => call(),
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
            _meters.SetMeasurementEventCallback<long>((_, _, _, _) => call());
            _meters.SetMeasurementEventCallback<double>((_, _, _, _) => call());
            _meters.Start();
        }

        public void Dispose()
        {
            _meters.Dispose();
            _spans.Dispose();
        }
    }

    static async Task<string> StateAsync(WorkerHost w, Guid run) => (await Session(w).GetWorkflowAsync(Admin, run, Ct)).Run.State;

    static Task WaitState(WorkerHost w, Guid run, string state) =>
        WorkerHost.WaitUntil(() => StateAsync(w, run).GetAwaiter().GetResult() == state, Long, $"run {run} {state}");

    static async Task<Guid> StartRun(WorkerHost w, string script, string note = "", string? business = null, Dictionary<string, string>? attributes = null) =>
        (await Session(w).StartWorkflowAsync(Admin, new WorkflowStartRequest(Guid.CreateVersion7(), Name,
            new JsonObject { ["script"] = script, ["note"] = note }, BusinessId: business, Attributes: attributes), Ct)).RunId;

    static async Task<WorkflowControlRequest> Command(WorkerHost w, Guid run, string? reason = null)
    {
        var d = await Session(w).GetWorkflowAsync(Admin, run, Ct);
        return new WorkflowControlRequest(Guid.CreateVersion7(), d.Run.Revision, d.Run.Generation, reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Case", "WF19")]
    public async Task Parallel_tries_keep_their_process_overlap_across_a_restart_with_recording_toggled(bool record)
    {
        await using var f = await Start("wftelusage");
        var scripts = new SuiteScripts();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scripts.Scripts["parallel"] = async (_, wf, token) =>
        {
            var left = wf.StepAsync("left", async () =>
            {
                scripts.Hit("left");
                entered.TrySetResult();
                await release.Task.WaitAsync(Long, token);
                return "a";
            });
            await entered.Task.WaitAsync(Long, token);
            var right = wf.StepAsync("right", () =>
            {
                scripts.Hit("right");
                release.TrySetResult();
                return Task.FromResult("b");
            });
            var prefix = await Task.WhenAll(left, right);
            await wf.WaitForEventAsync<string>("go");
            var tail = await wf.StepAsync("tail", () => Task.FromResult("c"));
            return string.Concat(prefix) + tail;
        };
        WorkflowRunId run;
        WorkflowRunRead saved;
        await using (var first = Host(f, scripts, options: o => o.RecordResourceUsage = record))
        {
            await first.StartAsync();
            run = (await Client(first).StartAsync(new SuiteWorkflow("parallel"), ct: Ct)).RunId;
            await WaitState(first, run.Value, "waiting");
            saved = (await first.Services.GetRequiredService<IWorkflowStore>().ReadRunAsync(run.Value, Ct))!;
            Assert.Equal(2, saved.Attempts.Count);
        }

        await using var next = Host(f, scripts, "replacement", options: o => o.RecordResourceUsage = !record);
        await Client(next).SignalAsync(run, "go", "ok", "m1", ct: Ct);
        await next.StartAsync();
        Assert.Equal("abc", (await Client(next).WaitForResultAsync<string>(run, Ct).WaitAsync(Long, Ct)).Value);
        Assert.Equal((1, 1), (scripts.Count("left"), scripts.Count("right")));
        var session = Session(next);
        var steps = (await session.ListWorkflowStepsAsync(Admin, run.Value, cancellationToken: Ct)).Items;
        Assert.Equal(["left", "right", "tail"], steps.Select(s => s.Name));
        foreach (var step in steps)
        {
            var attempt = Assert.Single((await session.GetWorkflowStepAsync(Admin, run.Value, step.StepId, Ct)).Attempts);
            var parallel = step.Name != "tail";
            if (parallel)
            {
                Assert.Equal(saved.Attempts.Single(a => a.StepId == step.StepId).Usage, attempt.Usage);
            }

            if (parallel == record)
            {
                var usage = Assert.IsType<AttemptResourceUsage>(attempt.Usage);
                Assert.Equal(parallel ? 1 : 0, usage.OverlappingAttempts);
                Assert.True(usage.WorkingSetPeakBytes >= Math.Max(usage.WorkingSetStartBytes, usage.WorkingSetEndBytes));
            }
            else
            {
                Assert.Null(attempt.Usage);
            }
        }
    }

    [Fact]
    [Trait("Case", "WF37")]
    public async Task An_all_group_records_one_duration_after_partial_delivery_restart_and_a_later_replay()
    {
        await using var f = await Start("wftelgroup");
        var scripts = new TelScripts();
        scripts.Scripts["group"] = async (wf, _) =>
        {
            var group = await wf.WaitForAllAsync("release", [EventSpec.For<string>("left"), EventSpec.For<string>("right")]);
            var end = await wf.WaitForEventAsync<string>("end");
            return group.Value!.Get<string>("left") + group.Value.Get<string>("right") + end.Value;
        };
        using var capture = new Capture();
        Guid run;
        await using (var first = Make(f, scripts, new Rig(), collect: false))
        {
            await first.StartAsync();
            run = await StartRun(first, "group");
            await WaitState(first, run, "waiting");
            var client = Client(first);
            var id = new WorkflowRunId(run);
            Assert.Equal(SignalDisposition.Accepted, (await client.SignalAsync(id, "right", "b", "m2", ct: Ct)).Disposition);
            Assert.Equal(SignalDisposition.Duplicate, (await client.SignalAsync(id, "right", "x", "m2", ct: Ct)).Disposition);
            await first.StopAsync();
        }

        Assert.DoesNotContain(capture.Points, p => p.Name == "runwick.workflow.wait.duration");
        await using var next = Make(f, scripts, new Rig(), collect: false);
        var resumed = Client(next);
        var runId = new WorkflowRunId(run);
        await resumed.SignalAsync(runId, "left", "a", "m1", ct: Ct);
        await next.StartAsync();
        await WaitState(next, run, "waiting");
        await resumed.SignalAsync(runId, "end", "c", "m3", ct: Ct);
        Assert.Equal("abc", (await resumed.WaitForResultAsync<string>(runId, Ct).WaitAsync(Long, Ct)).Value);
        var durations = capture.Points.Where(p => p.Name == "runwick.workflow.wait.duration").ToArray();
        Assert.Equal(["all", "single"], durations.Select(p => p.Tags["runwick.workflow.wait_kind"]));
        Assert.All(durations, p => Assert.Equal("resolved", p.Tags["runwick.result"]));
    }

    [Fact]
    [Trait("Case", "WF19")]
    public async Task A_fresh_listener_after_restart_links_the_wake_without_reemitting_the_saved_attempt()
    {
        await using var f = await Start("wftelrestart");
        var scripts = new TelScripts();
        Standard(scripts);
        Guid run;
        ActivityTraceId trace;
        await using (var first = Make(f, scripts, new Rig(), collect: false))
        {
            await first.StartAsync();
            using (var caller = new Activity("order").SetIdFormat(ActivityIdFormat.W3C).AddBaggage("tenant", "private").Start())
            {
                trace = caller.TraceId;
                run = await StartRun(first, "ok");
            }
            await WaitState(first, run, "waiting");
            await first.StopAsync();
        }

        await using var next = Make(f, scripts, new Rig(), collect: false);
        var id = new WorkflowRunId(run);
        Assert.Equal(SignalDisposition.Accepted, (await Client(next).SignalAsync(id, "go", "yes", "m1", ct: Ct)).Disposition);
        // The observer missed the entire first activation and the offline signal.
        using var capture = new Capture();
        await next.StartAsync();
        Assert.Equal("paid:yes", (await Client(next).WaitForResultAsync<string>(id, Ct).WaitAsync(Long, Ct)).Value);
        var saved = (await next.Services.GetRequiredService<IWorkflowStore>().ReadRunAsync(run, Ct))!;
        await next.StopAsync();
        Assert.Equal(["start", "wake"], saved.Activations.Select(a => a.Reason));
        Assert.Single(saved.Attempts);
        Assert.Equal(1, scripts.Count("pay"));
        Assert.Equal(0, capture.Sum("runwick.workflow.started"));
        Assert.Equal(0, capture.Sum("runwick.workflow.step.attempts"));
        Assert.Equal(1, capture.Sum("runwick.workflow.resumed", ("runwick.reason", "wake")));
        Assert.Equal(1, capture.Sum("runwick.workflow.ended", ("runwick.outcome", "completed")));
        Assert.Equal(0, capture.WorkflowSpansOpen);
        Assert.DoesNotContain(capture.Spans, s => s.OperationName is WorkflowTelemetry.StepSpan or WorkflowTelemetry.CheckpointSpan);
        var wake = Assert.Single(capture.Spans, s => s.OperationName == WorkflowTelemetry.ActivationSpan);
        Assert.Equal(run.ToString("D"), wake.GetTagItem("runwick.workflow.run_id"));
        Assert.Empty(wake.Baggage);
        Assert.NotEqual(trace, wake.TraceId);
        Assert.Contains(wake.Links, link => link.Context.TraceId == trace);
    }

    static void Standard(TelScripts scripts)
    {
        scripts.Scripts["ok"] = async (wf, _) =>
        {
            var paid = await wf.StepAsync("pay", () =>
            {
                scripts.Hit("pay");
                return Task.FromResult("paid");
            });
            var go = await wf.WaitForEventAsync<string>("go");
            return paid + ":" + go.Value;
        };
        scripts.Scripts["retry"] = async (wf, _) =>
        {
            var later = await wf.TryStepAsync("later", () => Task.FromResult(scripts.Hit("later") == 1
                ? StepResult<string>.Retry("busy", TimeSpan.FromSeconds(1)) : StepResult<string>.Succeeded("done")));
            return later.Value ?? "";
        };
        scripts.Scripts["kid"] = (wf, _) => wf.RunWorkflowAsync("kid", new TelChild("x"));
        scripts.Scripts["park"] = async (wf, _) => (await wf.WaitForEventAsync<string>("never")).Value ?? "";
    }

    // ------------------------------------------------------------------ WF20: secrets

    static readonly (string Where, string Value)[] Secrets =
    [
        ("business key", "sx-biz-4f1d92"), ("input", "sx-input-4f1d92"), ("step result", "sx-result-4f1d92"), ("event name", "sx-event-4f1d92"),
        ("signal payload", "sx-signal-4f1d92"), ("pause reason", "sx-pause-4f1d92"), ("cancel reason", "sx-cancel-4f1d92"), ("error message", "sx-error-4f1d92"),
        ("attribute", "sx-attr-4f1d92"), ("step key", "sx-key-4f1d92"),
    ];

    static string Secret(string where) => Secrets.Single(s => s.Where == where).Value;

    static void Scan(List<string> leaks, string surface, string text, params string[] allowedWhere)
    {
        foreach (var (where, value) in Secrets.Where(s => !allowedWhere.Contains(s.Where)))
        {
            if (text.Contains(value, StringComparison.OrdinalIgnoreCase))
            {
                leaks.Add($"{surface}: the {where} ({value})");
            }
        }
    }

    [Fact]
    [Trait("Case", "WF20")]
    [Trait("Case", "WF44")]
    public async Task A_secret_in_every_business_input_reaches_no_metric_span_log_or_default_read()
    {
        await using var f = await Start("wfsecret");
        var scripts = new TelScripts();
        scripts.Scripts["leak"] = async (wf, _) =>
        {
            wf.SetAttribute("customer", Secret("attribute"));
            var paid = await wf.StepAsync("charge", () => Task.FromResult(Secret("step result")), key: Secret("step key"));
            var go = await wf.WaitForEventAsync<string>(Secret("event name"));
            return paid + "|" + go.Value;
        };
        scripts.Scripts["boom"] = async (wf, _) =>
        {
            await wf.StepAsync<string>("explode", () => throw new InvalidOperationException(Secret("error message")));
            return "unreachable";
        };
        scripts.Scripts["park"] = async (wf, _) => (await wf.WaitForEventAsync<string>("sx-nothing")).Value ?? "";
        var logs = new LogSink();
        using var capture = new Capture();
        await using var w = Make(f, scripts, new Rig(), logs, collector: "tel8-secret");
        await w.StartAsync();
        var session = Session(w);

        // Run L: business key, attribute, input, step key and result, event name, pause reason, signal payload, completed result.
        var leaky = await StartRun(w, "leak", Secret("input"), Secret("business key"), new() { ["tenant"] = Secret("attribute") });
        await WaitState(w, leaky, "waiting");
        Assert.True((await session.ControlWorkflowAsync(Admin, leaky, "pause", await Command(w, leaky, Secret("pause reason")), Ct)).Succeeded);
        Assert.True((await session.ControlWorkflowAsync(Admin, leaky, "resume", await Command(w, leaky), Ct)).Succeeded);
        await session.SignalWorkflowAsync(Admin, leaky, new WorkflowSignalRequest(Secret("event name"), "m-secret", JsonValue.Create(Secret("signal payload"))), Ct);
        await WaitState(w, leaky, "completed");

        // Run B: a step that throws the error secret ends in needs_attention.
        var broken = await StartRun(w, "boom", Secret("input"), "ordinary-b");
        await WaitState(w, broken, "needs_attention");

        // Run C: cancelled with the cancel reason.
        var parked = await StartRun(w, "park", Secret("input"), "ordinary-c");
        await WaitState(w, parked, "waiting");
        Assert.True((await session.ControlWorkflowAsync(Admin, parked, "cancel", await Command(w, parked, Secret("cancel reason")), Ct)).Succeeded);
        await WaitState(w, parked, "cancelled");
        await WorkerHost.WaitUntil(() => capture.Has("runwick.workflow.ended", ("runwick.workflow.name", Name), ("runwick.outcome", "cancelled"))
            && capture.Has("runwick.workflow.ended", ("runwick.workflow.name", Name), ("runwick.outcome", "completed")), Long, "both runs counted as ended");

        // The planting worked: the explicit, audited reveal returns the stored secrets.
        var shown = await session.RevealWorkflowAsync(Admin, leaky, false, new WorkflowRevealRequest("result", Reason: "support"), Ct);
        Assert.Contains(Secret("step result"), shown.Value!.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(Secret("signal payload"), shown.Value!.ToJsonString(), StringComparison.Ordinal);
        var input = await session.RevealWorkflowAsync(Admin, leaky, false, new WorkflowRevealRequest("input", Reason: "support"), Ct);
        Assert.Contains(Secret("input"), input.Value!.ToJsonString(), StringComparison.Ordinal);

        var leaks = new List<string>();

        // Metrics (names, units, tags), spans (names, tags, events, links, baggage) and structured logs.
        Scan(leaks, "telemetry", capture.Text());
        Scan(leaks, "logs", string.Join('\n', logs.Lines));

        // Default reads: the session models every route, the CLI and the dashboard serve. Allowed: the business ID, the wait's event name and
        // the run attribute on the detail (identity and contract, 24 §17.2), the event name on the analysis path label, operator reasons in audit.
        foreach (var run in new[] { leaky, broken, parked })
        {
            Scan(leaks, "detail " + run, Json(await session.GetWorkflowAsync(Admin, run, Ct)), "business key", "event name", "attribute");
            var steps = await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct);
            Scan(leaks, "steps " + run, Json(steps));
            foreach (var step in steps.Items)
            {
                Scan(leaks, "step " + step.Name, Json(await session.GetWorkflowStepAsync(Admin, run, step.StepId, Ct)));
            }

            Scan(leaks, "history " + run, Json(await session.ListWorkflowHistoryAsync(Admin, run, cancellationToken: Ct)));
            Scan(leaks, "analysis " + run, Json(await session.AnalyzeWorkflowAsync(Admin, run, cancellationToken: Ct)), "event name");
        }

        Scan(leaks, "types", Json(await session.ListWorkflowTypesAsync(Admin, Ct)));
        Scan(leaks, "list", Json(await session.ListWorkflowsAsync(Admin, new WorkflowListQuery(Name: Name), Ct)));
        Scan(leaks, "stats", Json(await session.GetWorkflowStatsAsync(Admin, new WorkflowStatsQuery(Name: Name), Ct)));
        Scan(leaks, "compare", Json(await session.CompareWorkflowsAsync(Admin, new WorkflowCompareQuery(Name, new WorkflowCompareSide(), new WorkflowCompareSide()), Ct)));
        Scan(leaks, "lookup", Json(await session.LookupWorkflowsAsync(Admin, new WorkflowLookupRequest(Name, Secret("business key")), Ct)));
        var audit = await session.ListAuditAsync(Admin, new AuditQuery("workflow"), Ct);
        Assert.Contains(audit.Items, a => a.Operation.Contains("Pause", StringComparison.OrdinalIgnoreCase));
        Scan(leaks, "audit feed", Json(audit), "pause reason", "cancel reason");
        Scan(leaks, "audit stats", Json(await session.GetAuditStatsAsync(Admin, cancellationToken: Ct)));
        Assert.Empty(leaks);
    }

    // ------------------------------------------------------------------ WF20: listeners and sampling

    [Theory]
    [InlineData("throwing")]
    [InlineData("blocking")]
    [Trait("Case", "WF20")]
    [Trait("Case", "WF19")]
    public async Task A_throwing_or_blocking_listener_neither_breaks_nor_stalls_a_run(string mode)
    {
        await using var f = await Start("wflisten");
        var scripts = new TelScripts();
        Standard(scripts);
        var failures = T.ListenerFailures;
        using var capture = new Capture();
        using var hostile = new Hostile(mode == "throwing" ? () => throw new InvalidOperationException("listener broke") : () => Thread.Sleep(10));
        await using var w = Make(f, scripts, new Rig(), collector: "tel8-listen");
        await w.StartAsync();
        var run = await StartRun(w, "ok");
        await WaitState(w, run, "waiting");
        await Session(w).SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("go", "m-1", JsonValue.Create("yes")), Ct);
        Assert.Equal("paid:yes", (await WorkflowSuite.Client(w).WaitForResultAsync<string>(new WorkflowRunId(run), Ct).WaitAsync(Long, Ct)).Value);

        // Decisions are unchanged: the step ran once, there were two activations, nothing lost ownership, and the store holds one consistent history.
        Assert.Equal(1, scripts.Count("pay"));
        var read = (await w.Services.GetRequiredService<IWorkflowStore>().ReadRunAsync(run, Ct))!;
        Assert.Equal(["start", "wake"], read.Activations.Select(a => a.Reason));
        Assert.Single(read.Attempts);
        Assert.False(capture.Has("runwick.workflow.settlement", ("runwick.settlement.result", "lost")));
        if (mode == "throwing")
        {
            Assert.True(T.ListenerFailures > failures, "the failures were counted, not thrown");
        }
    }

    [Fact]
    [Trait("Case", "WF20")]
    public async Task A_store_sample_that_never_returns_blocks_no_activation_and_no_gauge_callback()
    {
        await using var f = await Start("wfstall");
        var scripts = new TelScripts();
        Standard(scripts);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = new Rig { Prepare = c => c.StallSample = gate };
        const string Collector = "tel8-stall";
        using var capture = new Capture();
        await using var w = Make(f, scripts, rig, collector: Collector);
        try
        {
            await w.StartAsync();
            await WorkerHost.WaitUntil(() => rig.Calls.GetValueOrDefault("SampleAsync") >= 1, Long, "the collector asked the store for a sample");

            // Runs start, park, wake and finish while the sample call is in flight.
            var run = await StartRun(w, "ok");
            await WaitState(w, run, "waiting");
            await Session(w).SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("go", "m-1", JsonValue.Create("yes")), Ct);
            Assert.Equal("paid:yes", (await WorkflowSuite.Client(w).WaitForResultAsync<string>(new WorkflowRunId(run), Ct).WaitAsync(Long, Ct)).Value);

            // The gauges answer at once from what they already hold, and report no workflow run counts: absent, not zero.
            var clock = Stopwatch.StartNew();
            capture.Observe();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"observable callbacks took {clock.Elapsed.TotalMilliseconds} ms");
            Assert.DoesNotContain(capture.Points, p => p.Name == "runwick.workflow.runs" && p.Tags.GetValueOrDefault("runwick.collector") == Collector);
            Assert.Contains(capture.Points, p => p.Name == "runwick.collector.snapshot.age" && p.Tags.GetValueOrDefault("runwick.collector") == Collector);
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    // ------------------------------------------------------------------ WF19: scenarios

    static readonly Dictionary<string, string> Units = new(StringComparer.Ordinal)
    {
        ["runwick.workflow.started"] = "{run}", ["runwick.workflow.ended"] = "{run}", ["runwick.workflow.resumed"] = "{transition}",
        ["runwick.workflow.parked"] = "{transition}", ["runwick.workflow.step.attempts"] = "{attempt}", ["runwick.workflow.step.resolutions"] = "{step}",
        ["runwick.workflow.step.duration"] = "s", ["runwick.workflow.step.result.size"] = "By", ["runwick.workflow.duration"] = "s",
        ["runwick.workflow.wait.duration"] = "s", ["runwick.workflow.wake.delay"] = "s", ["runwick.workflow.signals"] = "{decision}",
        ["runwick.workflow.interventions"] = "{decision}", ["runwick.workflow.settlement"] = "{decision}", ["runwick.workflow.recovery.decisions"] = "{decision}",
        ["runwick.workflow.replay.mismatches"] = "{decision}", ["runwick.workflow.cleanups"] = "{run}", ["runwick.workflow.history.read.size"] = "By",
        ["runwick.workflow.history.read.duration"] = "s", ["runwick.workflow.runs"] = "{run}", ["runwick.workflow.oldest.age"] = "s",
        ["runwick.workflow.overdue"] = "{run}",
    };

    static readonly string[] SpanNames =
    [
        WorkflowTelemetry.StartSpan, WorkflowTelemetry.WakeSpan, WorkflowTelemetry.ActivationSpan, WorkflowTelemetry.StepSpan,
        WorkflowTelemetry.CheckpointSpan, WorkflowTelemetry.SignalSpan,
    ];

    [Fact]
    [Trait("Case", "WF31")]
    public async Task Replayed_and_stale_reruns_record_decisions_without_counting_another_repair()
    {
        await using var f = await Start("wftelrepair");
        var scripts = new TelScripts();
        scripts.Scripts["publish"] = (wf, _) => wf.StepAsync("publish", () =>
            Task.FromResult($"published-{scripts.Hit("publish")}"));
        using var capture = new Capture();
        await using var w = Make(f, scripts, new Rig(), collect: false);
        await w.StartAsync();
        var run = await StartRun(w, "publish");
        await WaitState(w, run, "completed");
        var session = Session(w);
        var step = Assert.Single((await session.ListWorkflowStepsAsync(Admin, run, cancellationToken: Ct)).Items);
        var command = (await Command(w, run, "publish again")) with { StepId = step.StepId, Acknowledge = true };
        Task<WorkflowCommandResult> Submit(WorkflowControlRequest request) =>
            session.ControlWorkflowAsync(Admin, run, "rerun", request, Ct);
        Assert.True((await Submit(command)).Succeeded);
        await WaitState(w, run, "completed");
        Assert.True((await Submit(command)).Replayed);
        var stale = await Submit(command with { CommandId = Guid.CreateVersion7() });
        Assert.False(stale.Succeeded);
        Assert.Equal("stale_generation", stale.Code);
        Assert.Equal(2, scripts.Count("publish"));
        Assert.Single((await session.ListWorkflowHistoryAsync(Admin, run, cancellationToken: Ct)).Items);
        foreach (var decision in new[] { "applied", "replayed", "refused" })
        {
            Assert.Equal(1, capture.Sum("runwick.workflow.interventions",
                ("runwick.management.operation", "WorkflowRerun"), ("runwick.result", decision)));
        }

        Assert.Equal(1, capture.Sum("runwick.workflow.started", ("runwick.workflow.name", Name), ("runwick.workflow.start_kind", "rerun")));
        Assert.Equal(0, capture.Sum("runwick.workflow.recovery.decisions", ("runwick.reason", "repair"), ("runwick.result", "applied")));
    }

    [Fact]
    [Trait("Case", "WF19")]
    public async Task Success_backoff_replay_child_work_and_cancellation_emit_the_frozen_names_units_links_and_counts()
    {
        await using var f = await Start("wftel8");
        var scripts = new TelScripts();
        Standard(scripts);
        using var capture = new Capture();
        await using var w = Make(f, scripts, new Rig(), collector: "tel8-scenarios");
        await w.StartAsync();
        var store = w.Services.GetRequiredService<IWorkflowStore>();

        // Runs started under a caller span: the activations link to it, none of them is its child.
        using var source = new ActivitySource("wf-tel8-caller");
        using var callerListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "wf-tel8-caller",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(callerListener);
        Guid ok, retry, kid, park;
        ActivityTraceId callerTrace;
        using (var caller = source.StartActivity("caller")!)
        {
            callerTrace = caller.TraceId;
            ok = await StartRun(w, "ok");
            retry = await StartRun(w, "retry");
            kid = await StartRun(w, "kid");
            park = await StartRun(w, "park");
        }

        await WaitState(w, ok, "waiting");
        await WaitState(w, park, "waiting");
        var rejected = capture.Sum("runwick.workflow.signals", ("runwick.result", "rejected"));
        var mismatch = await Assert.ThrowsAsync<ManagementValidationException>(() =>
            Session(w).SignalWorkflowAsync(Admin, ok, new WorkflowSignalRequest("go", "m-invalid", JsonValue.Create(42)), Ct));
        Assert.Equal(IWorkflowStore.SignalTypeMismatch, mismatch.Code);
        Assert.Equal(rejected + 1, capture.Sum("runwick.workflow.signals", ("runwick.result", "rejected")));
        await Session(w).SignalWorkflowAsync(Admin, ok, new WorkflowSignalRequest("go", "m-1", JsonValue.Create("yes")), Ct); // replay: the second activation
        Assert.True((await Session(w).ControlWorkflowAsync(Admin, park, "cancel", await Command(w, park, "stop"), Ct)).Succeeded);
        var client = WorkflowSuite.Client(w);
        Assert.Equal("paid:yes", (await client.WaitForResultAsync<string>(new WorkflowRunId(ok), Ct).WaitAsync(Long, Ct)).Value);
        Assert.Equal("done", (await client.WaitForResultAsync<string>(new WorkflowRunId(retry), Ct).WaitAsync(Long, Ct)).Value);
        Assert.Equal("child:x", (await client.WaitForResultAsync<string>(new WorkflowRunId(kid), Ct).WaitAsync(Long, Ct)).Value);
        await WaitState(w, park, "cancelled");
        await WorkerHost.WaitUntil(() => capture.Sum("runwick.workflow.ended", ("runwick.workflow.name", Name)) >= 4
            && capture.Sum("runwick.workflow.ended", ("runwick.workflow.name", ChildName)) >= 1, Long, "every run counted as ended");

        double Count(string metric, string name, params (string, string)[] tags) => capture.Sum(metric, [("runwick.workflow.name", name), .. tags]);

        // Counts: one start per run (the child's start counted when the parent's park committed it), one terminal count per run, none repeated by replay.
        Assert.Equal(4, Count("runwick.workflow.started", Name, ("runwick.workflow.start_kind", "start")));
        Assert.Equal(1, Count("runwick.workflow.started", ChildName, ("runwick.workflow.start_kind", "child")));
        Assert.Equal(3, Count("runwick.workflow.ended", Name, ("runwick.outcome", "completed")));
        Assert.Equal(1, Count("runwick.workflow.ended", Name, ("runwick.outcome", "cancelled")));
        Assert.Equal(1, Count("runwick.workflow.ended", ChildName, ("runwick.outcome", "completed")));
        Assert.Equal(4, Count("runwick.workflow.resumed", Name, ("runwick.reason", "start")));
        Assert.True(Count("runwick.workflow.resumed", Name, ("runwick.reason", "wake")) >= 2, "the signal and the child's end each woke a run");
        Assert.True(Count("runwick.workflow.resumed", Name, ("runwick.reason", "timer")) >= 1, "the backoff timer woke the retry run");
        foreach (var reason in new[] { "single", "retry", "child" })
        {
            Assert.True(Count("runwick.workflow.parked", Name, ("runwick.reason", reason)) >= 1, "parked for " + reason);
        }

        // Replay: two activations ran the step "pay" body once, and the attempt was counted once. Backoff: one try asked to retry, one succeeded.
        Assert.Equal(1, scripts.Count("pay"));
        Assert.Equal(1, capture.Sum("runwick.workflow.step.attempts", ("runwick.workflow.step", "pay"), ("runwick.outcome", "succeeded")));
        Assert.Equal(2, scripts.Count("later"));
        Assert.Equal(2, capture.Sum("runwick.workflow.step.attempts", ("runwick.workflow.step", "later")));
        Assert.Equal(1, capture.Sum("runwick.workflow.step.attempts", ("runwick.workflow.step", "later"), ("runwick.outcome", "succeeded")));
        foreach (var kind in new[] { "single", "retry", "child" })
        {
            Assert.True(capture.Has("runwick.workflow.wait.duration", ("runwick.workflow.wait_kind", kind), ("runwick.result", "resolved")), "wait duration for " + kind);
        }

        Assert.True(capture.Has("runwick.workflow.settlement", ("runwick.settlement.result", "confirmed")));
        Assert.True(capture.Sum("runwick.workflow.interventions") >= 1, "the operator's cancel was counted");

        // Durable versus observed: no run was resumed more often than the store recorded activations for it.
        var durable = 0;
        foreach (var run in new[] { ok, retry, kid, park })
        {
            durable += (await store.ReadRunAsync(run, Ct))!.Activations.Count;
        }

        Assert.True(Count("runwick.workflow.resumed", Name, ("runwick.reason", "start")) + Count("runwick.workflow.resumed", Name, ("runwick.reason", "wake"))
            + Count("runwick.workflow.resumed", Name, ("runwick.reason", "timer")) <= durable, "observed resumes are at most the stored activations");

        // Names, units and bounded labels. Every workflow instrument is a frozen one with its frozen unit; no run, wait or business value is a tag.
        foreach (var name in capture.Points.Select(p => p.Name).Where(n => n.StartsWith("runwick.workflow.", StringComparison.Ordinal)).Distinct())
        {
            Assert.True(Units.TryGetValue(name, out var unit), "unknown instrument " + name);
            Assert.Equal(unit, capture.Units[name]);
        }

        foreach (var id in new[] { ok, retry, kid, park })
        {
            Assert.DoesNotContain(capture.Points, p => p.Tags.Values.Any(v => v is not null
                && (v.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase) || v.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase))));
        }

        // Spans: only the frozen names, short and closed, no baggage, every activation of a caller-started run linked to the caller's trace.
        var workflowSpans = capture.Spans.Where(s => s.OperationName.StartsWith("runwick.workflow.", StringComparison.Ordinal)).ToList();
        Assert.All(workflowSpans, s => Assert.Contains(s.OperationName, SpanNames));
        Assert.All(workflowSpans, s => Assert.Equal(ActivityKind.Internal, s.Kind));
        Assert.All(workflowSpans, s => Assert.Empty(s.Baggage));
        await WorkerHost.WaitUntil(() => capture.WorkflowSpansOpen == 0, Long, "every workflow span closed");
        string Run(Guid id) => id.ToString("D");
        var activations = workflowSpans.Where(s => s.OperationName == WorkflowTelemetry.ActivationSpan).ToList();
        foreach (var run in new[] { ok, retry, kid, park })
        {
            var mine = activations.Where(a => (string?)a.GetTagItem("runwick.workflow.run_id") == Run(run)).ToList();
            Assert.NotEmpty(mine);
            Assert.All(mine, a => Assert.Contains(a.Links, l => l.Context.TraceId == callerTrace));
            Assert.All(mine, a => Assert.NotEqual(callerTrace, a.TraceId));
        }

        Assert.True(activations.Count(a => (string?)a.GetTagItem("runwick.workflow.run_id") == Run(ok)) >= 2, "start and wake activations of the replayed run");

        // The child run's activations link to the parent's activation (its stored start context), not to the caller.
        var parentTraces = activations.Where(a => (string?)a.GetTagItem("runwick.workflow.run_id") == Run(kid)).Select(a => a.TraceId).ToHashSet();
        var childRun = (await Session(w).ListWorkflowsAsync(Admin, new WorkflowListQuery(Name: ChildName), Ct)).Items.Single().RunId;
        var childActivations = activations.Where(a => (string?)a.GetTagItem("runwick.workflow.run_id") == Run(childRun)).ToList();
        Assert.NotEmpty(childActivations);
        Assert.All(childActivations, a => Assert.Contains(a.Links, l => parentTraces.Contains(l.Context.TraceId)));
    }

    [Fact]
    [Trait("Case", "WF19")]
    public async Task A_commit_whose_reply_is_lost_is_counted_once_or_not_at_all_and_never_twice()
    {
        await using var f = await Start("wftel8lost");
        var scripts = new TelScripts();
        Standard(scripts);
        var rig = new Rig();
        using var capture = new Capture();
        await using var w = Make(f, scripts, rig, collector: "tel8-lost");
        await w.StartAsync();
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        double Count(string metric, params (string, string)[] tags) => capture.Sum(metric, [("runwick.workflow.name", Name), .. tags]);

        // Crash between commit and emission: the first park commits and the engine never hears of it. Nothing but the unresolved settlement
        // is counted for it, the run still waits durably, and the next activation replays the saved step without repeating its effect.
        var counting = (CountingStore)store;
        counting.LoseParkReplies = 1;
        var run = await StartRun(w, "ok");
        await WaitState(w, run, "waiting");
        await WorkerHost.WaitUntil(() => capture.Has("runwick.workflow.settlement", ("runwick.settlement.result", "unresolved")), Long, "the lost reply was counted");
        Assert.Equal(0, Count("runwick.workflow.parked"));
        Assert.Equal(1, Count("runwick.workflow.resumed", ("runwick.reason", "start")));
        await Session(w).SignalWorkflowAsync(Admin, run, new WorkflowSignalRequest("go", "m-1", JsonValue.Create("yes")), Ct);
        Assert.Equal("paid:yes", (await WorkflowSuite.Client(w).WaitForResultAsync<string>(new WorkflowRunId(run), Ct).WaitAsync(Long, Ct)).Value);
        await WorkerHost.WaitUntil(() => Count("runwick.workflow.ended", ("runwick.outcome", "completed")) >= 1, Long, "the run counted as ended");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct); // the retried activation job has run by now; a duplicate emission would show
        Assert.Equal(1, scripts.Count("pay"));
        Assert.Equal(1, Count("runwick.workflow.ended", ("runwick.outcome", "completed")));
        Assert.Equal(1, Count("runwick.workflow.resumed", ("runwick.reason", "start")));
        Assert.Equal(1, Count("runwick.workflow.resumed", ("runwick.reason", "wake")));
        Assert.Equal(1, capture.Sum("runwick.workflow.step.attempts", ("runwick.workflow.step", "pay")));
        Assert.Equal(["start", "wake"], (await store.ReadRunAsync(run, Ct))!.Activations.Select(a => a.Reason));

        // A failed settlement: the terminal commit's reply is lost. The run is durably completed, the end is not counted (an observation
        // that never happened is missing, not repeated), and the settlement is reported as unresolved.
        counting.LoseFinishReplies = 1;
        var settled = await StartRun(w, "ok");
        await WaitState(w, settled, "waiting");
        await Session(w).SignalWorkflowAsync(Admin, settled, new WorkflowSignalRequest("go", "m-2", JsonValue.Create("yes")), Ct);
        await WaitState(w, settled, "completed");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(1, Count("runwick.workflow.ended", ("runwick.outcome", "completed")));
        Assert.Equal(2, scripts.Count("pay"));
        Assert.True(capture.Sum("runwick.workflow.settlement", ("runwick.settlement.result", "unresolved")) >= 2);
        Assert.Equal(2, (await Session(w).ListWorkflowsAsync(Admin, new WorkflowListQuery(Name: Name, State: "completed"), Ct)).Items.Count);
    }
}
