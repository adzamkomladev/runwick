using System.Collections.Concurrent;
using Runwick.Harness.Timing;

namespace Runwick.Core.Tests;

public sealed class DispatchTimingsTests
{
    [Fact]
    public void Both_callback_orders_match_by_job_even_when_the_clock_ticks_are_equal()
    {
        List<(long, long)> samples = [];
        var timings = new DispatchTimings((start, end) => samples.Add((start, end)));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        timings.Finish(a, 20);
        timings.Receipt(b, 15);
        Assert.Empty(samples);
        timings.Receipt(a, 10);
        timings.Finish(b, 15);
        Assert.Equal([(10L, 20L), (15L, 15L)], samples);
    }

    [Fact]
    public void Concurrent_receipts_and_finishes_observe_every_pair_once()
    {
        var samples = new ConcurrentBag<(long, long)>();
        var timings = new DispatchTimings((start, end) => samples.Add((start, end)));
        var ids = Enumerable.Range(0, 10_000).Select(_ => Guid.NewGuid()).ToArray();
        Parallel.Invoke(new ParallelOptions { CancellationToken = TestContext.Current.CancellationToken },
            () => { for (var i = 0; i < ids.Length; i++) timings.Receipt(ids[i], i); },
            () => { for (var i = 0; i < ids.Length; i++) timings.Finish(ids[i], i + 10); });
        Assert.Equal(Enumerable.Range(0, ids.Length).Select(i => ((long)i, i + 10L)), samples.Order());
    }
}
