using Microsoft.Extensions.Time.Testing;
using Runwick.Dispatching;

namespace Runwick.Core.Tests;

public sealed class LocalAdmissionTests
{
    [Fact]
    public async Task Refusals_distinguish_a_full_queue_from_a_timeout_and_exclude_caller_cancellation()
    {
        var clock = new FakeTimeProvider();
        using var admission = new LocalAdmission(1, 1, TimeSpan.FromSeconds(1), clock);
        var ct = TestContext.Current.CancellationToken;
        using var busy = await admission.TryEnterAsync(ct);
        var pending = admission.TryEnterAsync(ct);
        Assert.Null(await admission.TryEnterAsync(ct));
        Assert.Equal(1, admission.QueueFull);
        Assert.Equal(0, admission.WaitExpired);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await pending);
        Assert.Equal(1, admission.WaitExpired);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = admission.TryEnterAsync(caller.Token);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(0, admission.Waiting);
        Assert.Equal(1, admission.QueueFull);
        Assert.Equal(1, admission.WaitExpired);
    }
}
