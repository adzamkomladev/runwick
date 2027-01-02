using System.Collections.Concurrent;

namespace Runwick.Harness.Timing;

/// <summary>Pairs the dispatch start reported by a receipt with its confirmed finish, in either callback order.</summary>
public sealed class DispatchTimings(Action<long, long> observe)
{
    readonly ConcurrentDictionary<Guid, (long Ticks, bool Finish)> _pending = new();

    public void Receipt(Guid id, long started) => Record(id, started, finish: false);

    public void Finish(Guid id, long done) => Record(id, done, finish: true);

    void Record(Guid id, long ticks, bool finish)
    {
        // Publish the first event atomically. With separate maps both callbacks could
        // miss each other and leave an accepted job without a latency sample.
        var first = _pending.GetOrAdd(id, (ticks, finish));
        if (first.Finish != finish && _pending.TryRemove(id, out _))
        {
            observe(finish ? first.Ticks : ticks, finish ? ticks : first.Ticks);
        }
    }
}
