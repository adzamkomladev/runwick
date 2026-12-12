using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Management;
using Runwick.Protocol;
using Runwick.Workflows;
using static Runwick.Harness.Workflows.WorkflowSuite;

namespace Runwick.Harness.Workflows;

/// <summary>
/// Workflows B7 on every store (24 §19): metrics and spans of a real run (no IDs as labels, activations linked to the stored start
/// context, nothing open across a wait), the stored observations (activation timings, wait and attempt times, per-try usage),
/// the gauges' sample, the analysis rules, and no workflow store call on the ordinary job path.
/// </summary>
public abstract class WorkflowTelemetryTestsBase
{
    /// <summary>The store this run of the shared bodies uses.</summary>
    protected abstract StoreKind Kind { get; }

    static readonly ManagementCaller Admin = new(new ManagementActor("ops@example.test", "Operator", "test"),
        [.. ManagementPermissions.All.Select(p => new ManagementGrant(p))]);

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    Task<DriverFixture> Start(string name) => DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], Kind);

    /// <summary>Every Runwick span and measurement (instruments and spans are process-wide: assertions filter by run ID or are "at least").</summary>
    sealed class Capture : IDisposable
    {
        readonly ActivityListener _spans;
        readonly MeterListener _meters;

        public ConcurrentQueue<Activity> Spans { get; } = new();

        public ConcurrentQueue<(string Name, double Value, Dictionary<string, string?> Tags)> Points { get; } = new();

        public Capture()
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
                    if (i.Meter.Name == "Runwick" && i.Name.StartsWith("runwick.workflow.", StringComparison.Ordinal))
                    {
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

        public bool Has(string name, params (string Key, string Value)[] tags) =>
            Points.Any(p => p.Name == name && tags.All(t => p.Tags.GetValueOrDefault(t.Key) == t.Value));

        public void Dispose()
        {
            _meters.Dispose();
            _spans.Dispose();
        }
    }

    [Fact]
    [Trait("Case", "WF-TEL-01")]
    public async Task A_run_emits_bounded_metrics_linked_spans_and_stored_timings()
    {
        await using var f = await Start("wftel");
        var scripts = new SuiteScripts();
        scripts.Scripts["tel"] = async (input, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => scripts.Hit("charge") < 2 ? throw new InvalidOperationException("boom") : Task.FromResult("ok"));
            var approval = await wf.WaitForEventAsync<string>("approval");
            return charge + ":" + approval.Value;
        };
        scripts.Scripts["nap"] = async (_, wf, _) =>
        {
            await wf.SleepAsync("nap", TimeSpan.FromMinutes(10));
            return "awake";
        };
        using var capture = new Capture();
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var session = w.Services.GetRequiredService<IManagementSession>();
        var store = w.Services.GetRequiredService<IWorkflowStore>();

        // Started under a caller span: the run stores that context and every activation links to it.
        using var source = new ActivitySource("wf-tel-caller");
        using var callerListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "wf-tel-caller",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(callerListener);
        WorkflowRunId run;
        ActivityTraceId callerTrace;
        using (var caller = source.StartActivity("caller")!)
        {
            callerTrace = caller.TraceId;
            run = (await Client(w).StartAsync(new SuiteWorkflow("tel", 1))).RunId;
        }

        var nap = (await Client(w).StartAsync(new SuiteWorkflow("nap"))).RunId;
        await WorkerHost.WaitUntil(() => store.GetAsync(run.Value, Ct).GetAwaiter().GetResult()?.State == "waiting", Long, "tel waiting");
        await WorkerHost.WaitUntil(() => store.GetAsync(nap.Value, Ct).GetAwaiter().GetResult()?.State == "waiting", Long, "nap waiting");

        // While parked the analysis is provisional; the sample counts both waiting runs, and the nap is "overdue" only past its due time.
        Assert.True((await session.AnalyzeWorkflowAsync(Admin, run.Value, cancellationToken: Ct)).Provisional);
        var sample = await store.SampleAsync(TimeSpan.FromMinutes(1), Ct);
        Assert.Contains(sample.Runs, r => r.State == "waiting" && r.Runs == 2);
        Assert.Empty(sample.Overdue);
        var ahead = await store.SampleAsync(TimeSpan.FromHours(-1), Ct); // a cutoff an hour ahead: the nap's 10-minute due time is behind it
        Assert.Equal(1, Assert.Single(ahead.Overdue).Runs);

        await Client(w).SignalAsync(run, "approval", "yes", "m-1");
        await WorkerHost.WaitUntil(() => store.GetAsync(run.Value, Ct).GetAwaiter().GetResult()?.State == "completed", Long, "tel completed");
        await WorkerHost.WaitUntil(() => capture.Has("runwick.workflow.ended", ("runwick.workflow.name", "test.suite"), ("runwick.outcome", "completed")),
            Long, "ended counted");

        // Metrics: the frozen instruments with bounded labels; no run ID in any label.
        Assert.True(capture.Has("runwick.workflow.started", ("runwick.workflow.name", "test.suite"), ("runwick.workflow.start_kind", "start")));
        Assert.True(capture.Has("runwick.workflow.resumed", ("runwick.reason", "start")));
        Assert.True(capture.Has("runwick.workflow.resumed", ("runwick.reason", "wake")));
        Assert.True(capture.Has("runwick.workflow.parked", ("runwick.reason", "single")));
        Assert.True(capture.Has("runwick.workflow.step.attempts", ("runwick.workflow.step", "charge"), ("runwick.outcome", "exception")));
        Assert.True(capture.Has("runwick.workflow.step.attempts", ("runwick.workflow.step", "charge"), ("runwick.outcome", "succeeded")));
        Assert.True(capture.Has("runwick.workflow.wait.duration", ("runwick.workflow.wait_kind", "single"), ("runwick.result", "resolved")));
        Assert.True(capture.Has("runwick.workflow.wake.delay", ("runwick.reason", "wake")));
        Assert.True(capture.Has("runwick.workflow.signals", ("runwick.result", "accepted")));
        Assert.True(capture.Has("runwick.workflow.duration", ("runwick.outcome", "completed")));
        Assert.True(capture.Has("runwick.workflow.settlement", ("runwick.settlement.result", "confirmed")));
        foreach (var id in new[] { run.Value, nap.Value })
        {
            Assert.DoesNotContain(capture.Points, p => p.Tags.Values.Any(v => v is not null && (v.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase)
                || v.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase))));
        }

        // Spans: one activation span per activation, each linked to the caller's trace and none open across the wait.
        var activations = capture.Spans.Where(s => s.OperationName == WorkflowTelemetry.ActivationSpan
            && (string?)s.GetTagItem("runwick.workflow.run_id") == run.Value.ToString("D")).ToList();
        Assert.True(activations.Count >= 2, $"{activations.Count} activation spans");
        Assert.All(activations, a => Assert.Contains(a.Links, l => l.Context.TraceId == callerTrace));
        Assert.All(activations, a => Assert.NotEqual(callerTrace, a.TraceId));
        Assert.Contains(capture.Spans, s => s.OperationName == WorkflowTelemetry.StepSpan && (string?)s.GetTagItem("runwick.workflow.step") == "charge");
        Assert.Contains(capture.Spans, s => s.OperationName == WorkflowTelemetry.SignalSpan && s.Baggage.Any() == false);

        // Stored observations: activation timings, wait and attempt times, per-try usage labelled process-wide.
        var read = (await store.ReadRunAsync(run.Value, Ct))!;
        Assert.Equal(["start", "wake"], read.Activations.Select(a => a.Reason));
        Assert.All(read.Activations, a => Assert.True(a.EligibleAt <= a.ClaimedAt, $"{a.EligibleAt:O} > {a.ClaimedAt:O}"));
        var wait = Assert.Single(read.Waits, x => x.Kind == "event");
        Assert.True(wait.ResolvedAt >= wait.CreatedAt);
        Assert.Equal(2, read.Attempts.Count);
        Assert.All(read.Attempts, a => Assert.NotNull(a.Usage));
        var tries = (await session.GetWorkflowStepAsync(Admin, run.Value, read.Steps.Single(s => s.Name == "charge").StepId, Ct)).Attempts;
        Assert.All(tries, a => Assert.NotNull(a.Usage));

        // Analysis: finished, a critical path back to the start, the activation queue delay counted.
        var analysis = await session.AnalyzeWorkflowAsync(Admin, run.Value, cancellationToken: Ct);
        Assert.False(analysis.Provisional);
        Assert.True(analysis.ActiveMs >= 0 && analysis.QueueMs >= 0); // SQLite store times have millisecond resolution: an instant step can be 0 ms
        Assert.True(analysis.ActiveMs > 0 && analysis.QueueMs >= 0);
        Assert.DoesNotContain("activation_latency_not_recorded", analysis.Gaps);
        Assert.True(analysis.WaitingMs.ContainsKey("event"));
    }

    [Fact]
    [Trait("Case", "WF-EDGES")]
    public async Task A_fan_out_and_join_records_its_dependency_edges_and_the_critical_path_follows_them()
    {
        await using var f = await Start("wfedges");
        var scripts = new SuiteScripts();
        scripts.Scripts["fan"] = async (_, wf, _) =>
        {
            // Bodies take a little time, so each has an interval even at the millisecond resolution of SQLite store times.
            static async Task<string> Work(string value, int ms)
            {
                await Task.Delay(ms, CancellationToken.None);
                return value;
            }

            var charge = await wf.StepAsync("charge", () => Work("ch", 20));
            var packed = await Task.WhenAll(new[] { "a", "b", "c" }.Select((k, i) => wf.StepAsync("pack", () => Work(k, 20 * (i + 1)), key: k)));
            var approval = await wf.WaitForEventAsync<string>("approval");
            var shipped = await wf.StepAsync("ship", () => Work(string.Join("", packed), 20));
            return $"{charge}:{shipped}:{approval.Value}";
        };
        await using var w = Host(f, scripts);
        await w.StartAsync();
        var client = w.Services.GetRequiredService<IWorkflowClient>();
        var session = w.Services.GetRequiredService<IManagementSession>();
        var store = w.Services.GetRequiredService<IWorkflowStore>();
        var run = (await client.StartAsync(new SuiteWorkflow("fan"), ct: Ct)).RunId;
        await WorkerHost.WaitUntil(() => store.ReadRunAsync(run.Value, Ct).GetAwaiter().GetResult()!.Waits.Any(x => x.Kind == "event"),
            TimeSpan.FromSeconds(60), "approval wait");
        await client.SignalAsync(run, "approval", "ok", "a-1", ct: Ct); // the join after the park replays the saved edges
        Assert.Equal("ch:abc:ok", (await client.WaitForResultAsync<string>(run, Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct)).Value);

        var read = (await store.ReadRunAsync(run.Value, Ct))!;
        string Id(string name, string? key = null) => read.Steps.Single(s => s.Name == name && s.Key == key).StepId;
        static string[] Set(IReadOnlyList<string>? ids) => [.. ids!.Order(StringComparer.Ordinal)];
        string[] packs = [.. new[] { "a", "b", "c" }.Select(k => Id("pack", k)).Order(StringComparer.Ordinal)];
        var approvalWait = read.Waits.Single(x => x.Kind == "event");
        Assert.Empty(read.Steps.Single(s => s.Name == "charge").DependsOn!);
        Assert.All(read.Steps.Where(s => s.Name == "pack"), s => Assert.Equal([Id("charge")], s.DependsOn!));
        Assert.Equal(packs, Set(approvalWait.DependsOn));
        Assert.Equal([approvalWait.WaitId], read.Steps.Single(s => s.Name == "ship").DependsOn!);

        // The steps read follows the wait through to the steps before it; the analysis uses the edges (no timing-only flag).
        var steps = (await session.ListWorkflowStepsAsync(Admin, run.Value, cancellationToken: Ct)).Items;
        Assert.Equal(packs, Set(steps.Single(s => s.Name == "ship").DependsOn));
        Assert.Equal([Id("charge")], steps.Single(s => s.StepId == Id("pack", "a")).DependsOn!);
        var analysis = await session.AnalyzeWorkflowAsync(Admin, run.Value, cancellationToken: Ct);
        Assert.DoesNotContain("dependencies_not_recorded", analysis.Gaps);
        var path = analysis.CriticalPath!.Select(d => d.Kind + ":" + d.Label).ToList();
        Assert.Contains("step:ship", path);
        Assert.Contains("wait:event:approval", path);
        Assert.Single(path, p => p == "step:pack");
        Assert.Contains("step:charge", path);
    }

    [Fact]
    [Trait("Case", "WF-TEL-02")]
    public async Task Registered_but_unused_workflows_add_no_store_calls_to_ordinary_jobs()
    {
        await using var f = await Start("wfidle");
        var calls = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        await using var w = WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 4,
            services: s => s.AddSingleton(new SuiteScripts()),
            configure: r => r.AddWorkflow<SuiteWorkflow, SuiteHandler>(),
            overrides: s =>
            {
                var inner = s.Last(d => d.ServiceType == typeof(IWorkflowStore));
                s.Add(ServiceDescriptor.Singleton<IWorkflowStore>(sp => new CountingStore(
                    inner.ImplementationFactory is { } make ? (IWorkflowStore)make(sp) : (IWorkflowStore)inner.ImplementationInstance!, calls)));
            });
        const int Jobs = 200;
        for (var i = 0; i < Jobs; i++)
        {
            await w.DispatchAsync("idle-" + i);
        }

        var clock = Stopwatch.StartNew();
        await w.StartAsync();
        await WorkerHost.WaitUntil(() => w.Script.Completed.Count >= Jobs, Long, "jobs done");
        var seconds = clock.Elapsed.TotalSeconds;
        await w.StopAsync();

        // Only the once-a-second recovery pass reads workflow state; nothing scales with the number of jobs.
        Assert.All(calls.Keys, k => Assert.Equal("RepairAsync", k));
        Assert.True(calls.GetValueOrDefault("RepairAsync") <= (seconds * 1.2) + 2, $"{calls.GetValueOrDefault("RepairAsync")} repair passes in {seconds:F1} s");
    }

    /// <summary>Counts every workflow store call by method, then forwards it.</summary>
    sealed class CountingStore(IWorkflowStore inner, ConcurrentDictionary<string, int> calls) : IWorkflowStore
    {
        T C<T>(T value, [System.Runtime.CompilerServices.CallerMemberName] string name = "")
        {
            calls.AddOrUpdate(name, 1, (_, n) => n + 1);
            return value;
        }

        public Task<WorkflowStart> StartAsync(NewRun run, CancellationToken ct) => C(inner.StartAsync(run, ct));

        public Task<RunSnapshot?> ClaimAsync(Guid runId, long activationSeq, string? waitId, Guid jobId, Guid attemptId, Func<string, int, bool> supported,
            CancellationToken ct) => C(inner.ClaimAsync(runId, activationSeq, waitId, jobId, attemptId, supported, ct));

        public Task<RunSnapshot> LoadAsync(Guid runId, Guid attemptId, CancellationToken ct) => C(inner.LoadAsync(runId, attemptId, ct));

        public Task SaveStepAsync(Guid runId, Guid attemptId, string stepId, SavedStep? step, IReadOnlyList<StepAttempt> attempts,
            IReadOnlyDictionary<string, string> attributes, CancellationToken ct, WaitRecord? retry = null) =>
            C(inner.SaveStepAsync(runId, attemptId, stepId, step, attempts, attributes, ct, retry));

        public Task ResolveWaitAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, CancellationToken ct) =>
            C(inner.ResolveWaitAsync(runId, attemptId, waits, ct));

        public Task<bool> ParkAsync(Guid runId, Guid attemptId, IReadOnlyList<WaitRecord> waits, IReadOnlyDictionary<string, string> attributes,
            IServiceProvider attemptScope, CancellationToken ct, bool cleanup = false) => C(inner.ParkAsync(runId, attemptId, waits, attributes, attemptScope, ct, cleanup));

        public Task<bool> FinishAsync(Guid runId, Guid attemptId, string state, byte[]? result, string? errorCode, string? errorMessage,
            IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope, CancellationToken ct, string? cleanupState = null,
            string? cleanupError = null) =>
            C(inner.FinishAsync(runId, attemptId, state, result, errorCode, errorMessage, attributes, attemptScope, ct, cleanupState, cleanupError));

        public Task<bool> ContinueAsync(Guid runId, Guid attemptId, NewRun next, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
            CancellationToken ct) => C(inner.ContinueAsync(runId, attemptId, next, attributes, attemptScope, ct));

        public Task<SignalDisposition?> SignalAsync(Guid runId, string eventName, string? correlationId, string messageId, byte[] payload, CancellationToken ct) =>
            C(inner.SignalAsync(runId, eventName, correlationId, messageId, payload, ct));

        public Task<bool?> AbandonAsync(Guid runId, string reason, bool whenDue, CancellationToken ct) => C(inner.AbandonAsync(runId, reason, whenDue, ct));

        public Task<string?> AbandonReasonAsync(Guid runId, CancellationToken ct) => C(inner.AbandonReasonAsync(runId, ct));

        public Task<int> RepairAsync(int page, CancellationToken ct) => C(inner.RepairAsync(page, ct));

        public Task<RunRow?> GetAsync(Guid runId, CancellationToken ct) => C(inner.GetAsync(runId, ct));

        public Task<StoreReply<WorkflowControlResult>> ControlAsync(WorkflowCommand command, WorkflowAction action, CancellationToken ct) =>
            C(inner.ControlAsync(command, action, ct));

        public Task<RerunPreview?> PreviewRerunAsync(Guid runId, string stepId, bool fork, CancellationToken ct) => C(inner.PreviewRerunAsync(runId, stepId, fork, ct));

        public Task EndCompensationAsync(Guid runId, Guid attemptId, string? error, IReadOnlyDictionary<string, string> attributes, IServiceProvider attemptScope,
            CancellationToken ct) => C(inner.EndCompensationAsync(runId, attemptId, error, attributes, attemptScope, ct));

        public Task<WorkflowSample> SampleAsync(TimeSpan overdueAfter, CancellationToken ct) => C(inner.SampleAsync(overdueAfter, ct));

        public Task<IReadOnlyList<Guid>> FindByAttributesAsync(IReadOnlyDictionary<string, string> attributes, IReadOnlyList<string>? queues, int limit,
            CancellationToken ct) =>
            C(inner.FindByAttributesAsync(attributes, queues, limit, ct));

        public Task<IReadOnlyList<WorkflowRunHead>> ListRunsAsync(WorkflowRunFilter filter, (DateTimeOffset CreatedAt, Guid RunId)? after, int limit,
            CancellationToken ct) => C(inner.ListRunsAsync(filter, after, limit, ct));

        public Task<IReadOnlyList<WorkflowCountCell>> CountRunsAsync(WorkflowRunFilter filter, CancellationToken ct) => C(inner.CountRunsAsync(filter, ct));

        public Task<IReadOnlyList<(int Bucket, string State, long Runs)>> CountBucketsAsync(WorkflowRunFilter filter, TimeSpan bucket, CancellationToken ct) =>
            C(inner.CountBucketsAsync(filter, bucket, ct));

        public Task<WorkflowRunRead?> ReadRunAsync(Guid runId, CancellationToken ct) => C(inner.ReadRunAsync(runId, ct));

        public Task<Guid?> FindByBusinessIdAsync(string name, string businessId, CancellationToken ct) => C(inner.FindByBusinessIdAsync(name, businessId, ct));

        public Task<string> AuditDisclosureAsync(Guid commandId, Guid runId, string operation, string target, ControlActor actor, CancellationToken ct) =>
            C(inner.AuditDisclosureAsync(commandId, runId, operation, target, actor, ct));
    }
}
