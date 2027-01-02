using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Serialization;
using Runwick.Workflows;

namespace Runwick.Testing;

public static class WorkflowHarnessBuilderExtensions
{
    /// <summary>
    /// Stores workflows in memory for <see cref="WorkflowHarness"/> instead of a database (24 §20). Use it in place of
    /// <c>UseSqlite</c>, build a service provider (do not start a host) and resolve <see cref="WorkflowHarness"/> from it.
    /// The application name defaults to <c>tests</c>.
    /// </summary>
    public static RunwickBuilder UseWorkflowHarness(this RunwickBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddStoreProvider(new HarnessRegistration(builder));
        return builder;
    }
}

/// <summary>
/// Runs workflows in a test with the production engine (the activation handler, the workflow context and the control service) on an
/// in-memory store and a clock that only moves when the test moves it (24 §20). Activations run one at a time, in the background,
/// in the order they became due; each operation that waits (<see cref="WaitUntilWaitingAsync"/>, <see cref="ResultAsync{TResult}"/>,
/// <see cref="AdvanceTimeAsync"/>) runs everything that is due first. Not a store for an application: nothing survives the process.
/// </summary>
public sealed class WorkflowHarness : IAsyncDisposable
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    static readonly ControlActor Actor = new("test", "Workflow harness", "test", "test");

    readonly IServiceProvider _services;
    readonly ConcurrentDictionary<string, Func<string?, object?>> _fakes = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> _names = new(StringComparer.Ordinal);
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _kick = new(0);
    readonly Lock _lock = new();
    string? _crashAfter;
    TaskCompletionSource? _crash;
    Task? _pump;
    Exception? _fault;

    /// <summary>Built by dependency injection after <see cref="WorkflowHarnessBuilderExtensions.UseWorkflowHarness"/>.</summary>
    public WorkflowHarness(IServiceProvider services) => _services = services;

    // Resolved once: the pump still reads it while the service provider disposes the harness.
    internal MemoryWorkflowStore Store => field ??= _services.GetRequiredService<MemoryWorkflowStore>();

    internal HarnessClock Clock => (HarnessClock)_services.GetRequiredService<TimeProvider>();

    /// <summary>The client the application would use: starts, signals, status and results go through the same store.</summary>
    public IWorkflowClient Client => _services.GetRequiredService<IWorkflowClient>();

    /// <summary>The harness clock. It starts at 2026-01-01T00:00:00Z and moves only with <see cref="AdvanceTimeAsync"/>.</summary>
    public DateTimeOffset Now => Clock.GetUtcNow();

    /// <summary>
    /// Replaces the body of every step named <paramref name="stepName"/> with <paramref name="result"/>, called with the step's key.
    /// The step is still saved and replayed as usual. Throw <see cref="PermanentJobFailureException"/> from it to fail the step,
    /// or any other exception to have it retried. The result type must be the step's.
    /// </summary>
    public void FakeStep<TResult>(string stepName, Func<string?, TResult> result)
    {
        ArgumentException.ThrowIfNullOrEmpty(stepName);
        ArgumentNullException.ThrowIfNull(result);
        _fakes[stepName] = key => result(key);
    }

    /// <summary>
    /// Arms one crash: the next time a step named <paramref name="stepName"/> is saved, its activation stops there, as if the worker
    /// died after the save, and a fresh attempt of the same activation takes the run over. Arm it before the step runs.
    /// </summary>
    public void CrashAfter(string stepName)
    {
        ArgumentException.ThrowIfNullOrEmpty(stepName);
        lock (_lock)
        {
            _crashAfter = stepName;
        }
    }

    public async Task<WorkflowStart> StartAsync<TResult>(IWorkflow<TResult> input, WorkflowStartOptions? options = null)
    {
        EnsurePump();
        var start = await Client.StartAsync(input, options).ConfigureAwait(false);
        Kick();
        return start;
    }

    /// <summary>Sends a signal; the message ID defaults to a new one, so each call is a new message.</summary>
    public async Task<SignalReceipt> SendEventAsync<T>(WorkflowRunId runId, string eventName, T payload, string? messageId = null, string? correlationId = null)
    {
        EnsurePump();
        var receipt = await Client.SignalAsync(runId, eventName, payload, messageId ?? Guid.NewGuid().ToString("N"), correlationId).ConfigureAwait(false);
        Kick();
        return receipt;
    }

    /// <summary>
    /// Runs due activations until the run waits on <paramref name="waitName"/> (an event name, or the name of a sleep, group or child).
    /// Throws when everything due has run and the run waits on something else or has ended.
    /// </summary>
    public Task WaitUntilWaitingAsync(WorkflowRunId runId, string waitName) =>
        UntilAsync(runId, run => run.State == "waiting" && run.Open.Any(w => Name(w.Kind, w.EventName, w.WaitId) == waitName),
            $"waiting on '{waitName}'");

    /// <summary>
    /// Moves the clock forward by <paramref name="by"/>, stopping at each due timer on the way and running what it wakes, so a later
    /// sleep starts from the time its run reached it.
    /// </summary>
    public async Task AdvanceTimeAsync(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        EnsurePump();
        var target = Now + by;
        while (true)
        {
            // A running handler may be waiting for its run's deadline (a cooperative cancellation): the clock moves to it without idling.
            await IdleAsync(() => Store.RunningDeadline() <= target).ConfigureAwait(false);
            if (Store.NextDue() is not { } next || next > target)
            {
                break;
            }

            Clock.Set(next);
            Kick();
        }

        Clock.Set(target);
        Kick();
        await IdleAsync().ConfigureAwait(false);
    }

    /// <summary>Runs due activations until the run (or the last run of its continuation chain) ends, and returns its outcome.</summary>
    public async Task<WorkflowOutcome<TResult>> ResultAsync<TResult>(WorkflowRunId runId)
    {
        var last = runId;
        await UntilAsync(runId, run =>
        {
            while (run.State == "continued" && Store.Inspect(run.Successor!.Value) is { } next)
            {
                (last, run) = (new WorkflowRunId(run.Successor!.Value), next);
            }

            return run.State is "completed" or "failed" or "cancelled" or "timed_out";
        }, "finished").ConfigureAwait(false);
        return await Client.WaitForResultAsync<TResult>(last).ConfigureAwait(false);
    }

    /// <summary>
    /// The run's steps and waits in the order they were first recorded: step names (one per key and occurrence), event names, and the
    /// names of sleeps, groups and children. Retries, group members and patch markers are left out.
    /// </summary>
    public IReadOnlyList<string> Steps(WorkflowRunId runId) =>
        Store.Inspect(runId.Value) is { } run
            ? [.. run.Recorded.Where(r => r.Kind is "step" or "event" or "read" or "sleep" or "any" or "all" or "job" or "workflow")
                .Select(r => Name(r.Kind, r.Name, r.Id))]
            : throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.");

    public Task PauseAsync(WorkflowRunId runId) => ControlAsync(runId, (c, cmd) => c.PauseAsync(cmd));

    public Task ResumeAsync(WorkflowRunId runId) => ControlAsync(runId, (c, cmd) => c.ResumeAsync(cmd));

    /// <summary>The operator cancel (24 §13): the run's cleanup runs, then it ends <c>cancelled</c>.</summary>
    public Task CancelAsync(WorkflowRunId runId) => ControlAsync(runId, (c, cmd) => c.CancelAsync(cmd));

    /// <summary>Retries the failed step of a run in <c>needs_attention</c> with a fresh attempt budget.</summary>
    public async Task RetryStepAsync(WorkflowRunId runId, string stepName, string? key = null)
    {
        var step = await FailedStepAsync(runId, stepName, key).ConfigureAwait(false);
        await ControlAsync(runId, (c, cmd) => c.RetryStepAsync(cmd, step)).ConfigureAwait(false);
    }

    /// <summary>Completes the failed step of a run in <c>needs_attention</c> with <paramref name="value"/> and lets the run go on.</summary>
    public async Task SupplyResultAsync<T>(WorkflowRunId runId, string stepName, T value, string? key = null)
    {
        var step = await FailedStepAsync(runId, stepName, key).ConfigureAwait(false);
        var options = _services.GetRequiredService<WorkflowRegistry>().Codec.Options;
        var json = JsonSerializer.Serialize(value, options.GetTypeInfo(typeof(T)));
        await ControlAsync(runId, (c, cmd) => c.SupplyResultAsync(cmd, step, json)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_pump is not null)
        {
            await _pump.ConfigureAwait(false);
        }

        _stop.Dispose();
        _kick.Dispose();
    }

    // ------------------------------------------------------------------ the decorator's hooks

    /// <summary>The fake for a step name, if any.</summary>
    internal Func<string?, object?>? Fake(string name) => _fakes.GetValueOrDefault(name);

    /// <summary>Records the name behind a wait ID the store keeps without one (sleeps, groups, children).</summary>
    internal void NameWait(string waitId, string name) => _names[waitId] = name;

    /// <summary>After a step returned (it is saved): the armed crash, once. The crashed activation never goes on.</summary>
    internal async Task AfterStepAsync(string name, CancellationToken ct)
    {
        TaskCompletionSource? crash;
        lock (_lock)
        {
            if (_crashAfter != name)
            {
                return;
            }

            (_crashAfter, crash) = (null, _crash);
        }

        crash?.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the activation pump

    string Name(string kind, string? name, string id) => kind is "step" or "event" or "read" or "member" ? name! : _names.GetValueOrDefault(id, kind);

    void Kick() => _kick.Release();

    void EnsurePump()
    {
        lock (_lock)
        {
            if (_pump is null)
            {
                Store.Staged = Kick;
                _pump = Task.Run(PumpAsync);
            }
        }
    }

    async Task PumpAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var job = Store.TakeDue();
            if (job is null)
            {
                try
                {
                    await _kick.WaitAsync(TimeSpan.FromMilliseconds(50), _stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            try
            {
                await RunJobAsync(job).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // a harness fault is reported by the next wait, not lost on a background task
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _fault ??= ex;
            }
            finally
            {
                Store.Done();
            }
        }
    }

    /// <summary>
    /// One job under its execution budget, as a worker would run it: a throwing activation is run again (no retry delay); a crashed
    /// one is left behind with its writes fenced off, and the next attempt of the same job takes the run over (24 §2.3).
    /// </summary>
    async Task RunJobAsync(MemoryJob job)
    {
        var jobs = _services.GetRequiredService<JobRegistry>();
        var compiled = jobs.ByType(job.Payload.GetType());
        var max = compiled?.Policy.MaxExecutions ?? 1;
        if (job.Payload is not WorkflowActivation activation)
        {
            await RunChildAsync(job, compiled, max).ConfigureAwait(false);
            return;
        }

        for (var execution = 1; execution <= max; execution++)
        {
            var context = new HarnessJobContext(jobs.Application, job, Guid.CreateVersion7(), execution, max, compiled, Now);
            var scope = _services.CreateAsyncScope();
            var cancel = new CancellationTokenSource();
            scope.ServiceProvider.GetRequiredService<HarnessJobScope>().Context = context;
            var crash = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _crash = crash;
            }

            // The registered store (the memory store, or a test's decorator of it).
            var handler = new WorkflowActivationHandler(_services.GetRequiredService<WorkflowRegistry>(), jobs, _services.GetRequiredService<IWorkflowStore>(),
                context, scope.ServiceProvider, Clock);
            var work = handler.HandleAsync(activation, cancel.Token);
            if (await Task.WhenAny(work, crash.Task).ConfigureAwait(false) == crash.Task)
            {
                Store.Kill(context.AttemptId.Value);
                await cancel.CancelAsync().ConfigureAwait(false);
                _ = work.ContinueWith(async t =>
                {
                    _ = t.Exception;
                    cancel.Dispose();
                    await scope.DisposeAsync().ConfigureAwait(false);
                }, TaskScheduler.Default);
                continue;
            }

            try
            {
                await work.ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // an activation fault is retried under the job's budget, as on a worker
            catch (Exception) when (execution < max)
#pragma warning restore CA1031
            {
            }
            catch (Exception)
            {
                return; // the last execution: the engine has already failed the run where it could
            }
            finally
            {
                cancel.Dispose();
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// A child job (24 §9) runs its registered handler in a scope of its own, without middleware, and answers the parent's wait.
    /// </summary>
    async Task RunChildAsync(MemoryJob job, CompiledJob? compiled, int max)
    {
        string? error = $"No handler is registered here for {job.Payload.GetType().Name}.";
        for (var execution = 1; compiled?.HandlerType is { } type && execution <= max; execution++)
        {
            var scope = _services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                scope.ServiceProvider.GetRequiredService<HarnessJobScope>().Context =
                    new HarnessJobContext(_services.GetRequiredService<JobRegistry>().Application, job, Guid.CreateVersion7(), execution, max, compiled, Now);
                try
                {
                    var handler = scope.ServiceProvider.GetRequiredService(type);
                    // DoNotWrapExceptions: a handler that throws before returning its task is classified like one that fails it.
                    await ((Task)typeof(IJobHandler<>).MakeGenericType(compiled.PayloadType).GetMethod(nameof(IJobHandler<IQueueJob>.HandleAsync))!
                        .Invoke(handler, System.Reflection.BindingFlags.DoNotWrapExceptions, null, [job.Payload, CancellationToken.None], null)!)
                        .ConfigureAwait(false);
                    error = null;
                    break;
                }
                catch (PermanentJobFailureException ex)
                {
                    error = $"{ex.Code}: {ex.Message}";
                    break;
                }
#pragma warning disable CA1031 // a throwing child is retried under its job's budget, then fails the wait
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                }
            }
        }

        Store.DeliverChild(job.JobId, error is null ? null : RunwickErrorCodes.WorkflowChildFailed,
            error is null ? null : $"Child job {job.JobId} ended failed ({error}).");
    }

    async Task IdleAsync(Func<bool>? orElse = null)
    {
        var until = DateTime.UtcNow + Patience;
        while (!Store.Idle && orElse?.Invoke() != true)
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException($"Activations still running after {Patience.TotalSeconds:0} s; is a step body waiting for the test?");
            }

            await Task.Delay(1).ConfigureAwait(false);
        }

        if (_fault is { } fault)
        {
            throw new InvalidOperationException("The workflow harness failed while running an activation.", fault);
        }
    }

    // shortcut: polls the in-memory store every millisecond; a change notification would be faster if suites grow large.
    async Task UntilAsync(WorkflowRunId runId, Func<(string State, IReadOnlyList<WaitRecord> Open, IReadOnlyList<(string Kind, string? Name, string Id)> Recorded, Guid? Successor), bool> done,
        string what)
    {
        EnsurePump();
        var until = DateTime.UtcNow + Patience;
        while (true)
        {
            var idle = Store.Idle; // read before the run, so a run that settles meanwhile is seen on the next turn
            var run = Store.Inspect(runId.Value) ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.");
            if (done(run))
            {
                return;
            }

            if (_fault is { } fault)
            {
                throw new InvalidOperationException("The workflow harness failed while running an activation.", fault);
            }

            if (idle || DateTime.UtcNow > until)
            {
                var waits = string.Join(", ", run.Open.Where(w => w.Kind is not ("member" or "retry")).Select(w => $"'{Name(w.Kind, w.EventName, w.WaitId)}'"));
                var message = $"Run {runId} is {run.State}{(waits.Length > 0 ? " on " + waits : "")}, not {what}"
                    + (idle ? ": nothing else is due. Send its event or advance the time." : $" after {Patience.TotalSeconds:0} s.");
                throw idle ? new InvalidOperationException(message) : new TimeoutException(message);
            }

            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    async Task<string> FailedStepAsync(WorkflowRunId runId, string stepName, string? key)
    {
        await IdleAsync().ConfigureAwait(false);
        var run = await Store.ReadRunAsync(runId.Value, CancellationToken.None).ConfigureAwait(false)
            ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.");
        return run.Steps.FirstOrDefault(s => s.Kind == "step" && s.Name == stepName && s.Key == key && s.State == "failed")?.StepId
            ?? throw new InvalidOperationException($"Run {runId} has no failed step '{stepName}'{(key is null ? "" : $" with key '{key}'")}.");
    }

    async Task ControlAsync(WorkflowRunId runId, Func<IWorkflowControl, WorkflowCommand, Task<StoreReply<WorkflowControlResult>>> act)
    {
        EnsurePump();
        var control = _services.GetRequiredService<IWorkflowControl>();
        while (true)
        {
            var revision = (await Store.GetAsync(runId.Value, CancellationToken.None).ConfigureAwait(false)
                ?? throw new WorkflowException(RunwickErrorCodes.WorkflowNotFound, $"Workflow run {runId} does not exist.")).Revision;
            var reply = await act(control, new WorkflowCommand(Guid.NewGuid(), runId.Value, revision, Actor)).ConfigureAwait(false);
            if (reply.Status == StoreStatus.VersionConflict)
            {
                continue; // a running activation moved the revision between the read and the command
            }

            Kick();
            if (reply.Value is null)
            {
                throw new WorkflowException(reply.Error!.Code, reply.Error.Detail ?? $"The command was refused: {reply.Error.Code}.");
            }

            return;
        }
    }
}

/// <summary>Registers the harness store, clock and services when the builder's store is chosen (24 §20).</summary>
internal sealed class HarnessRegistration(RunwickBuilder builder) : IStoreProviderRegistration
{
    public string Name => "workflow-harness";

    public void Register(IServiceCollection services)
    {
        if (!builder.ApplicationName.IsSet)
        {
            builder.Application("tests");
        }

        services.AddSingleton<TimeProvider>(new HarnessClock());
        services.AddSingleton(sp => new MemoryWorkflowStore(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<JobRegistry>().Application));
        services.AddSingleton<IWorkflowStore>(sp => sp.GetRequiredService<MemoryWorkflowStore>());
        services.AddSingleton<WorkflowHarness>();
        services.AddScoped<HarnessJobScope>();
        services.TryAddScoped<IJobContext>(sp => sp.GetRequiredService<HarnessJobScope>().Context
            ?? throw new InvalidOperationException("IJobContext is available only inside a job the harness runs."));

        // The production registry, with each handler, cleanup and undo given the harness's view of its context (fakes, crash points,
        // wait names); a cleanup's waits are named in its own identity namespace (24 §8).
        services.AddSingleton(sp => new WorkflowRegistry([.. builder.Workflows.Select(d => d with
        {
            Invoke = (scope, input, wf, ct) => d.Invoke(scope, input, new HarnessWorkflowContext(wf, sp.GetRequiredService<WorkflowHarness>(), ct), ct),
            Cleanup = d.Cleanup is not { } clean ? null : (scope, input, wf, reason, ct) =>
                clean(scope, input, new HarnessWorkflowContext(wf, sp.GetRequiredService<WorkflowHarness>(), ct, "cleanup."), reason, ct),
            Compensate = d.Compensate is not { } undo ? null : (scope, input, target, wf, ct) =>
                undo(scope, input, target, new HarnessWorkflowContext(wf, sp.GetRequiredService<WorkflowHarness>(), ct, null), ct),
        })], sp.GetRequiredService<JobRegistry>().Profile));
    }
}

/// <summary>A clock that moves only when the test moves it. Timers still use real time (short in-activation retry delays).</summary>
internal sealed class HarnessClock : TimeProvider
{
    long _ticks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public void Set(DateTimeOffset now) => Interlocked.Exchange(ref _ticks, Math.Max(now.UtcTicks, Interlocked.Read(ref _ticks)));
}

internal sealed class HarnessJobScope
{
    public IJobContext? Context { get; set; }
}

/// <summary>What a job sees of its execution under the harness.</summary>
internal sealed class HarnessJobContext(string application, MemoryJob job, Guid attempt, int execution, int max, CompiledJob? compiled, DateTimeOffset created)
    : IJobContext
{
    public string Application => application;

    public JobId JobId => new(job.JobId);

    public AttemptId AttemptId => new(attempt);

    public int Generation => 1;

    public int ExecutionNumber => execution;

    public int MaxExecutions => max;

    public string JobName => compiled?.Name ?? job.Payload.GetType().Name;

    public string Queue => compiled?.Queue ?? "default";

    public string Priority => compiled?.Priority ?? "normal";

    public int OriginalPayloadVersion => compiled?.CurrentVersion ?? 1;

    public int CurrentPayloadVersion => compiled?.CurrentVersion ?? 1;

    public string SerializerProfileId => RunwickJsonProfile.ProfileId;

    public int SerializerProfileVersion => 1;

    public DateTimeOffset CreatedAt => created;

    public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

    public JobTraceContext Trace => default;

    public IReadOnlyList<ResourceFence> Fences => [];

    public JobScheduleInfo? Schedule => null;

    public JobCancellationCause CancellationCauses => JobCancellationCause.None;

    public IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();

    public TJob GetPayload<TJob>() where TJob : class, IQueueJob => (TJob)job.Payload;
}

/// <summary>
/// The harness's view of the production <see cref="IWorkflowContext"/>: it swaps faked step bodies, stops at an armed crash point,
/// and records the names of sleeps, groups and children, which the store keeps only as IDs. Everything else is the engine's.
/// </summary>
/// <remarks><paramref name="prefix"/> is the identity namespace of the context's waits: empty for the handler, <c>cleanup.</c> for a cleanup,
/// null for an undo (whose waits are scoped to their target, so they are not named).</remarks>
internal sealed class HarnessWorkflowContext(IWorkflowContext inner, WorkflowHarness harness, CancellationToken ct, string? prefix = "") : IWorkflowContext
{
    readonly Dictionary<(string Kind, string Name), int> _occurrences = [];

    public WorkflowRunId RunId => inner.RunId;

    void Name(string kind, string name)
    {
        // The same identity the context computes (24 §2.4): kind, name, no key, occurrence in call order.
        lock (_occurrences)
        {
            var n = _occurrences.GetValueOrDefault((kind, name));
            _occurrences[(kind, name)] = n + 1;
            if (prefix is not null)
            {
                harness.NameWait(WorkflowValues.Id(prefix + kind, name, null, n), name);
            }
        }
    }

    async Task<T> After<T>(string name, Task<T> step)
    {
        var value = await step.ConfigureAwait(false);
        await harness.AfterStepAsync(name, ct).ConfigureAwait(false);
        return value;
    }

    async Task After(string name, Task step)
    {
        await step.ConfigureAwait(false);
        await harness.AfterStepAsync(name, ct).ConfigureAwait(false);
    }

    public Task<T> StepAsync<T>(string name, Func<Task<T>> body, string? key = null) => StepAsync<T>(name, _ => body(), key);

    public Task StepAsync(string name, Func<Task> body, string? key = null) => StepAsync(name, _ => body(), key);

    public Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<Task<StepResult<T>>> body, string? key = null) => TryStepAsync<T>(name, _ => body(), key);

    // A faked body runs in place of the real one inside the engine's step, so it is saved, retried and replayed like any body.
    public Task<T> StepAsync<T>(string name, Func<IStepContext, Task<T>> body, string? key = null) =>
        After(name, inner.StepAsync(name, harness.Fake(name) is { } fake ? _ => Task.FromResult((T)fake(key)!) : body, key));

    public Task StepAsync(string name, Func<IStepContext, Task> body, string? key = null) =>
        After(name, inner.StepAsync(name, harness.Fake(name) is { } fake ? _ =>
        {
            fake(key);
            return Task.CompletedTask;
        } : body, key));

    /// <summary>A fake of a <c>Try</c> step may return the value or a whole <see cref="StepResult{T}"/>.</summary>
    public Task<StepOutcome<T>> TryStepAsync<T>(string name, Func<IStepContext, Task<StepResult<T>>> body, string? key = null) =>
        After(name, inner.TryStepAsync(name, harness.Fake(name) is { } fake
            ? _ => Task.FromResult(fake(key) switch { StepResult<T> result => result, var value => StepResult<T>.Succeeded((T)value!) }) : body, key));

    sealed class FakeReusable<TInput, TResult>(Func<string?, object?> fake, string? key) : IWorkflowStep<TInput, TResult>
    {
        public Task<StepResult<TResult>> RunAsync(TInput input, IStepContext context) =>
            Task.FromResult(fake(key) switch { StepResult<TResult> result => result, var value => StepResult<TResult>.Succeeded((TResult)value!) });
    }

    public Task<TResult> StepAsync<TInput, TResult>(string name, IWorkflowStep<TInput, TResult> step, TInput input, string? key = null) =>
        After(name, inner.StepAsync(name, harness.Fake(name) is { } fake ? new FakeReusable<TInput, TResult>(fake, key) : step, input, key));

    public Task<StepOutcome<TResult>> TryStepAsync<TInput, TResult>(string name, IWorkflowStep<TInput, TResult> step, TInput input, string? key = null) =>
        After(name, inner.TryStepAsync(name, harness.Fake(name) is { } fake ? new FakeReusable<TInput, TResult>(fake, key) : step, input, key));

    public Task<EventOutcome<T>> WaitForEventAsync<T>(string eventName, TimeSpan? timeout = null, string? correlationId = null) =>
        inner.WaitForEventAsync<T>(eventName, timeout, correlationId);

    public Task<EventOutcome<EventMatch>> WaitForAnyAsync(string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout = null)
    {
        Name("any", name);
        return inner.WaitForAnyAsync(name, members, timeout);
    }

    public Task<EventOutcome<EventMatches>> WaitForAllAsync(string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout = null)
    {
        Name("all", name);
        return inner.WaitForAllAsync(name, members, timeout);
    }

    public Task<EventOutcome<T>> ReadEventAsync<T>(string eventName, TimeSpan? timeout = null) => inner.ReadEventAsync<T>(eventName, timeout);

    public Task SleepAsync(string name, TimeSpan delay)
    {
        Name("sleep", name);
        return inner.SleepAsync(name, delay);
    }

    public Task SleepUntilAsync(string name, DateTimeOffset until)
    {
        Name("sleep", name);
        return inner.SleepUntilAsync(name, until);
    }

    public void SetAttribute(string name, string value) => inner.SetAttribute(name, value);

    public Task RunJobAsync(string name, IQueueJob job)
    {
        Name("job", name);
        return inner.RunJobAsync(name, job);
    }

    public Task<StepOutcome<bool>> TryRunJobAsync(string name, IQueueJob job)
    {
        Name("job", name);
        return inner.TryRunJobAsync(name, job);
    }

    public Task<T> RunWorkflowAsync<T>(string name, IWorkflow<T> workflow)
    {
        Name("workflow", name);
        return inner.RunWorkflowAsync(name, workflow);
    }

    public Task<StepOutcome<T>> TryRunWorkflowAsync<T>(string name, IWorkflow<T> workflow)
    {
        Name("workflow", name);
        return inner.TryRunWorkflowAsync(name, workflow);
    }

    public bool Patched(string changeId) => inner.Patched(changeId);

    public Task ContinueAsNewAsync<T>(IWorkflow<T> next) => inner.ContinueAsNewAsync(next);
}
