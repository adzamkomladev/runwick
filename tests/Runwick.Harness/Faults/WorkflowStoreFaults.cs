using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Harness.Faults;

/// <summary>
/// Puts every workflow store call of a host through its fault injector (test code only, WF05/WF11). The stores' own workflow
/// transactions (PostgreSQL <c>InTransaction</c>, SQLite <c>Workflow</c> writes, Redis scripts) have no AfterCommitBeforeReply point,
/// so this wraps the registered <see cref="IWorkflowStore"/>: before the call it fires <see cref="FaultPoint.BeforeCommit"/> and after
/// the store answered (the transaction committed) <see cref="FaultPoint.AfterCommitBeforeReply"/>, both with the operation
/// <c>wf.&lt;Method&gt;</c> (<c>wf.Start</c>, <c>wf.SaveStep</c>, <c>wf.Park</c>, <c>wf.Finish</c>, <c>wf.Signal</c>, <c>wf.Control</c>...).
/// DropReply there is a real committed change whose answer the caller never sees; KillProcess (peers) is a process death at that point.
/// </summary>
internal static class WorkflowStoreFaults
{
    public const string Start = "wf.Start", SaveStep = "wf.SaveStep", Park = "wf.Park", Finish = "wf.Finish", Signal = "wf.Signal",
        Control = "wf.Control", Claim = "wf.Claim", Continue = "wf.Continue";

    /// <summary>Call after AddRunwick (WorkerHost <c>overrides</c>): replaces the workflow store registration with the faulting wrapper.</summary>
    public static void Install(IServiceCollection services)
    {
        var inner = services.Last(d => d.ServiceType == typeof(IWorkflowStore));
        services.Remove(inner);
        services.AddSingleton(sp =>
        {
            var store = (IWorkflowStore)(inner.ImplementationFactory?.Invoke(sp) ?? inner.ImplementationInstance
                ?? ActivatorUtilities.CreateInstance(sp, inner.ImplementationType!));
            var proxy = DispatchProxy.Create<IWorkflowStore, FaultingWorkflowStore>();
            ((FaultingWorkflowStore)(object)proxy).Init(store, sp.GetRequiredService<IFaultInjector>(), sp.GetService<RedisInterrupt>());
            return proxy;
        });
    }

    /// <summary>The operation name of a store method: <c>wf.</c> plus the method name without <c>Async</c>.</summary>
    public static string Operation(MethodInfo method) =>
        "wf." + (method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name);
}

/// <summary>
/// Redis faults aimed at one workflow transition (22 §12). Before the named store call the host's Redis client is set either to stop
/// after <c>writes</c> writes (the write-prefix seam, <c>RxClient.FailAfter</c>) or to lose the reply of its first write script after
/// the script fully ran (<see cref="SetLoseReply"/>); both are reset after the call. Register it as a singleton next to
/// <see cref="WorkflowStoreFaults.Install"/> and set the two seams from the host's <c>RedisStore</c>.
/// </summary>
internal sealed class RedisInterrupt
{
    readonly object _gate = new();
    string? _operation;
    int _writes;

    /// <summary>The write-prefix seam (<c>RxClient.FailAfter</c>); 0 turns it off.</summary>
    public Action<int>? SetFailAfter { get; set; }

    /// <summary>Turns on (or off) the loss of the next write script's reply after it ran.</summary>
    public Action<bool>? SetLoseReply { get; set; }

    TaskCompletionSource<Exception?>? _observation;

    public int RepliesLost;

    /// <summary>The store call (<c>wf.SaveStep</c>...) the seams are armed for while it runs; the host aims them at its scripts only.</summary>
    public string? Target { get; private set; }

    /// <summary>Arms the next call of <paramref name="operation"/>: stop after <paramref name="writes"/> writes, or, with 0, lose its final reply.</summary>
    public Task<Exception?> Arm(string operation, int writes)
    {
        lock (_gate)
        {
            if (_observation is not null)
            {
                throw new InvalidOperationException("The previous Redis fault has not settled.");
            }

            (_operation, _writes) = (operation, writes);
            _observation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _observation.Task;
        }
    }

    internal bool TryEnter(string operation)
    {
        lock (_gate)
        {
            if (_operation != operation)
            {
                return false;
            }

            _operation = null;
            Target = operation;
            if (_writes > 0)
            {
                SetFailAfter?.Invoke(_writes);
            }
            else
            {
                SetLoseReply?.Invoke(true);
            }

            return true;
        }
    }

    internal void Exit(Exception? failure)
    {
        lock (_gate)
        {
            SetFailAfter?.Invoke(0);
            SetLoseReply?.Invoke(false);
            Target = null;
            _observation!.SetResult(failure);
            _observation = null;
        }
    }
}

/// <summary>The <see cref="DispatchProxy"/> behind <see cref="WorkflowStoreFaults"/>; every interface method goes through <see cref="Invoke"/>.</summary>
public class FaultingWorkflowStore : DispatchProxy
{
    object _inner = null!;
    object _faults = null!;
    object? _redis;

    internal void Init(IWorkflowStore inner, IFaultInjector faults, RedisInterrupt? redis) => (_inner, _faults, _redis) = (inner, faults, redis);

    static readonly MethodInfo Typed = typeof(FaultingWorkflowStore).GetMethod(nameof(RunTyped), BindingFlags.NonPublic | BindingFlags.Instance)!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var method = targetMethod!;
        if (!typeof(Task).IsAssignableFrom(method.ReturnType))
        {
            return Call(method, args);
        }

        var operation = WorkflowStoreFaults.Operation(method);
        return method.ReturnType.IsGenericType
            ? Typed.MakeGenericMethod(method.ReturnType.GetGenericArguments()[0]).Invoke(this, [method, args, operation])
            : RunUntyped(method, args, operation);
    }

    object? Call(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    async Task RunUntyped(MethodInfo method, object?[]? args, string operation)
    {
        await Before(operation).ConfigureAwait(false);
        var redis = _redis is RedisInterrupt r && r.TryEnter(operation) ? r : null;
        Exception? failure = null;
        try
        {
            await ((Task)Call(method, args)!).ConfigureAwait(false);
        }
        catch (Exception ex) when (redis is not null)
        {
            failure = ex;
            throw;
        }
        finally
        {
            redis?.Exit(failure);
        }

        await After(operation).ConfigureAwait(false);
    }

    async Task<T> RunTyped<T>(MethodInfo method, object?[]? args, string operation)
    {
        await Before(operation).ConfigureAwait(false);
        var redis = _redis is RedisInterrupt r && r.TryEnter(operation) ? r : null;
        Exception? failure = null;
        T result;
        try
        {
            result = await ((Task<T>)Call(method, args)!).ConfigureAwait(false);
        }
        catch (Exception ex) when (redis is not null)
        {
            failure = ex;
            throw;
        }
        finally
        {
            redis?.Exit(failure);
        }

        await After(operation).ConfigureAwait(false);
        return result;
    }

    ValueTask Before(string operation) =>
        ((IFaultInjector)_faults).OnAsync(new FaultContext(FaultPoint.BeforeCommit, operation, Guid.Empty, ""), CancellationToken.None);

    ValueTask After(string operation) =>
        ((IFaultInjector)_faults).OnAsync(new FaultContext(FaultPoint.AfterCommitBeforeReply, operation, Guid.Empty, ""), CancellationToken.None);
}
