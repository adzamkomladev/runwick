using System.Threading.Channels;

namespace Runwick.Workflows;

/// <summary>
/// The handler's own synchronization context for one invocation (24 §19.8): the handler and every continuation it awaits run one at
/// a time, and an operation's result is handed over as its own item. A run of handler code between two awaits therefore never sees a
/// result arrive half-way. Step bodies run off it. A throwing item is reported to <paramref name="faulted"/> and the pump goes on.
/// </summary>
internal sealed class HandlerPump(Action<Exception> faulted) : SynchronizationContext
{
    readonly Channel<(SendOrPostCallback Callback, object? State)> _items =
        Channel.CreateUnbounded<(SendOrPostCallback, object?)>(new UnboundedChannelOptions { SingleReader = true });

    [ThreadStatic]
    static HandlerPump? _running;

    long _queued;
    long _executed;

    /// <summary>Items queued and not yet started.</summary>
    public long Queued => Interlocked.Read(ref _queued);

    /// <summary>Items started so far: the drain compares it around a barrier to see that nothing else ran (24 §19.8).</summary>
    public long Executed => Interlocked.Read(ref _executed);

    bool Enqueue(SendOrPostCallback d, object? state)
    {
        Interlocked.Increment(ref _queued);
        if (_items.Writer.TryWrite((d, state)))
        {
            return true;
        }

        Interlocked.Decrement(ref _queued);
        return false;
    }

    /// <summary>Queues an item; after <see cref="Complete"/> it is dropped (the invocation is over, as for a parked handler).</summary>
    public override void Post(SendOrPostCallback d, object? state) => Enqueue(d, state);

    /// <summary>
    /// Runs <paramref name="d"/> on the pump and waits for it: inline when already on the pump or when the pump has ended, otherwise as
    /// the next items allow. A cancellation callback registered with the handler's context arrives here when the run is abandoned.
    /// </summary>
    public override void Send(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (_running == this)
        {
            d(state);
            return;
        }

        using var done = new ManualResetEventSlim();
        Exception? error = null;
        if (!Enqueue(_ =>
            {
                try
                {
                    d(state);
                }
#pragma warning disable CA1031 // rethrown on the sending thread below
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    error = ex;
                }
                finally
                {
                    done.Set();
                }
            }, null))
        {
            d(state); // the pump has ended: nothing else runs on it any more
            return;
        }

        done.Wait();
        if (error is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        }
    }

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>
    /// Runs <paramref name="action"/> on the pump; the task completes there, right after it. It completes with no context set, so the
    /// engine's own continuations (no captured context) run inline and the handler's continuation is queued in this item: handler code
    /// resumes in the order results were delivered, before anything handler code queues later (24 §19.8). <paramref name="after"/>, when
    /// given, is queued right after that continuation, so it runs once the handler code the result resumed has finished.
    /// </summary>
    public Task Run(Action action, Action? after = null)
    {
        var done = new TaskCompletionSource();
        Post(_ =>
        {
            action();
            SetSynchronizationContext(null); // PumpAsync restores it after the item
            done.SetResult();
            if (after is not null)
            {
                Post(_ => after(), null);
            }
        }, null);
        return done.Task;
    }

    /// <summary>Completes once every item queued before this call has run (the invocation's outcome is read after it).</summary>
    public Task Barrier()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(_ => done.SetResult(), null);
        return done.Task;
    }

    /// <summary>Runs queued items until <see cref="Complete"/>, then the items queued before it.</summary>
    public async Task PumpAsync()
    {
        await foreach (var (callback, state) in _items.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Interlocked.Decrement(ref _queued);
            Interlocked.Increment(ref _executed);
            var previous = Current;
            SetSynchronizationContext(this);
            _running = this;
            try
            {
                callback(state);
            }
#pragma warning disable CA1031 // an item that throws (a callback posted by user code) faults the invocation, not the pump
            catch (Exception ex)
#pragma warning restore CA1031
            {
                faulted(ex);
            }
            finally
            {
                _running = null;
                SetSynchronizationContext(previous);
            }
        }
    }

    public void Complete() => _items.Writer.TryComplete();
}
