using Runwick.Dashboard.Pages;

namespace Runwick.Dashboard.Tests;

public sealed class WorkflowPatternTests
{
    [Fact]
    public async Task Twenty_viewers_share_one_history_read_only_inside_the_same_visibility_scope()
    {
        using var patterns = new WorkflowPatterns();
        var ct = TestContext.Current.CancellationToken;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        async Task<(object, int)> Load()
        {
            Interlocked.Increment(ref reads);
            await ready.Task.WaitAsync(ct);
            return (new object(), 1);
        }

        var requests = Enumerable.Range(0, 20).Select(_ => patterns.GetAsync(("order", 1, "*"), Load, ct)).ToArray();
        ready.SetResult();
        var results = await Task.WhenAll(requests);
        Assert.All(results, result => Assert.Same(results[0], result));
        Assert.Equal(1, reads);
        Assert.NotSame(results[0], await patterns.GetAsync(("order", 1, "restricted"), Load, ct));
        Assert.NotSame(results[0], await patterns.GetAsync(("order", 2, "*"), Load, ct));
        Assert.Equal(3, reads);
    }

    [Fact]
    public async Task A_cancelled_history_read_leaves_no_failed_cache_entry()
    {
        using var patterns = new WorkflowPatterns();
        var ct = TestContext.Current.CancellationToken;
        var key = ("order", 1, "*");
        await Assert.ThrowsAsync<OperationCanceledException>(() => patterns.GetAsync(key, () => throw new OperationCanceledException(), ct));
        var result = new object();
        Assert.Same(result, await patterns.GetAsync(key, () => Task.FromResult((result, 1)), ct));
    }
}
