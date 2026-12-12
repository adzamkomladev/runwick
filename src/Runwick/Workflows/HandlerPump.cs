using System.Threading.Channels;

namespace Runwick.Workflows;

/// <summary>
/// The handler's own synchronization context for one invocation (24 §19.8): the handler and every continuation it awaits run one at
/// a time, and an operation's result is handed over as its own item. A run of handler code between two awaits therefore never sees a
/// result arrive half-way, so the dependencies an operation records are the same live and on replay. Step bodies run off it.
/// </summary>
internal sealed class HandlerPump : SynchronizationContext
{
    readonly Channel<(SendOrPostCallback Callback, object? State)> _items =
        Channel.CreateUnbounded<(SendOrPostCallback, object?)>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>Queues an item; after <see cref="Complete"/> it is dropped (the invocation is over, as for a parked handler).</summary>
    public override void Post(SendOrPostCallback d, object? state) => _items.Writer.TryWrite((d, state));

    public override void Send(SendOrPostCallback d, object? state) =>
        throw new NotSupportedException("A workflow handler cannot block on its own context.");

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>Runs <paramref name="action"/> on the pump; the task completes there, right after it.</summary>
    public Task Run(Action action)
    {
        var done = new TaskCompletionSource();
        Post(_ =>
        {
            action();
            done.SetResult();
        }, null);
        return done.Task;
    }

    /// <summary>Runs queued items until <see cref="Complete"/>.</summary>
    public async Task PumpAsync()
    {
        await foreach (var (callback, state) in _items.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                callback(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }

    public void Complete() => _items.Writer.TryComplete();
}
