using Microsoft.Extensions.DependencyInjection;
using Runwick.Protocol;
using Runwick.Sqlite.Store;
using static Runwick.Sqlite.Tests.SqliteClaimPayloadTests;

namespace Runwick.Sqlite.Tests;

public sealed class QueuedRetentionProbe
{
    [Fact]
    public async Task CancelQueuedBatchThenResume()
    {
        await using var f = await SeedAsync("queued_retention", 1);
        var client = await f.OpenClient(configure: Register);
        var executor = client.Services.GetRequiredService<SqExecutor>();
        var store = (IRetentionStore)client.Services.GetRequiredService<IRunwickStore>();
        Task<CleanupBatchResult> Batch(CancellationToken token) =>
            store.RunCleanupBatchAsync(client.Application, RecordClasses.JobDetailCompleted,
                new CleanupLimits(100, 1 << 20, TimeSpan.FromSeconds(2)), token);
        using var release = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = executor.WriteAsync(SqLane.Background, _ =>
        {
            entered.SetResult();
            return release.Wait(TimeSpan.FromSeconds(20), Ct);
        }, Ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            var pending = Batch(deadline.Token);
            Assert.False(pending.IsCompleted);
            deadline.Cancel();
            var error = await Assert.ThrowsAsync<StoreNotAppliedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), Ct));
            Assert.Equal("store_unavailable", error.Code);
            Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        }
        finally
        {
            release.Set();
            Assert.True(await writer);
        }
        Assert.Equal("done", (await Batch(Ct)).Status);
    }
}
