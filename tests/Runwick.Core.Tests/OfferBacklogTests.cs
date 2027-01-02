using Runwick.Harness.Timing;

namespace Runwick.Core.Tests;

public sealed class OfferBacklogTests
{
    [Fact]
    public void Uses_scheduled_arrival_and_includes_exact_cutoff_settlements()
    {
        var backlog = new OfferBacklog(5, 1000);
        backlog.Add(0, 1000);
        backlog.Add(1000, 3001);
        backlog.Add(1250, 2001);
        backlog.Add(3000, 4000);
        backlog.Add(4500, null);
        backlog.Add(5000, null);
        Assert.Equal([0, 2, 1, 0, 1], backlog.Counts());
        Assert.Equal([0d, 1000, 2000, 0, 500], backlog.OldestMs);
    }

    [Fact]
    public void Counts_and_oldest_ages_match_each_cutoff_with_out_of_order_completions()
    {
        const int seconds = 100;
        const int frequency = 10000;
        var backlog = new OfferBacklog(seconds, frequency);
        var random = new Random(7);
        var offers = Enumerable.Range(0, 5000).Select(i => (Due: i * 200, End: i * 200 + random.Next(50000))).ToArray();
        foreach (var (due, end) in offers)
        {
            backlog.Add(due, end);
        }

        var counts = backlog.Counts().ToArray();
        for (var i = 0; i < seconds; i++)
        {
            var cutoff = (i + 1) * frequency;
            var open = offers.Where(o => o.Due < cutoff && o.End > cutoff).ToArray();
            Assert.Equal(open.Length, counts[i]);
            Assert.Equal(open.Length == 0 ? 0 : (cutoff - open[0].Due) * 1000d / frequency, backlog.OldestMs[i]);
        }
    }

    [Fact]
    public void Cannot_reorder_the_schedule_or_finish_before_the_due_time()
    {
        var backlog = new OfferBacklog(5, 1000);
        backlog.Add(40, 1000);
        Assert.Throws<ArgumentOutOfRangeException>(() => backlog.Add(39, 2000));
        Assert.Throws<ArgumentOutOfRangeException>(() => backlog.Add(41, 40));
    }
}
