using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Runwick.Dispatching;
using Runwick.Harness.Faults;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using Runwick.Registration;
using Runwick.Sqlite.Store;

namespace Runwick.Sqlite.Tests;

public sealed record EmptyJob : IQueueJob;

/// <summary>Stage 4 S1: the one-read claim payloads (SqliteOptions.OneReadClaimPayloads) give the same ReserveAndBegin reply as the per-job reads.</summary>
[Trait("Category", "Contract")]
public sealed class SqliteClaimPayloadTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>n jobs with payloads cycling through {} (2 bytes), small, 1 KiB and 64 KiB.</summary>
    static async Task<(DriverFixture F, TestClient C, SqliteOptions O)> SeedAsync(string name, int n)
    {
        var f = await DriverFixture.StartAsync(name + "_" + Guid.NewGuid().ToString("N")[..8], StoreKind.Sqlite);
        var c = await f.OpenClient(configure: r =>
        {
            TestJobs.Register(r);
            r.AddJob<EmptyJob>().Named("test.empty").ToQueue("default");
        });
        var sizes = new[] { 0, 10, 1024, 65536 };
        await c.Dispatcher.DispatchManyAsync([.. Enumerable.Range(0, n).Select(i => i % 4 == 0
            ? new BatchDispatchItem(new EmptyJob())
            : new BatchDispatchItem(new PingJob(i + new string('x', sizes[i % 4]))))], cancellationToken: Ct);
        return (f, c, c.Services.GetRequiredService<SqRunner>().Options);
    }

    static string Bytes(StoreReply<ClaimedJobs> reply) => JsonSerializer.Serialize(reply.Value);

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(IReserveAndBeginStore.MaxJobs, false)]
    [InlineData(IReserveAndBeginStore.MaxJobs, true)]
    public async Task Fresh_claim_and_its_replays_match_on_both_paths(int n, bool oneReadFirst)
    {
        var (f, c, o) = await SeedAsync("s1fresh", n);
        await using var _ = f;
        var id = Guid.CreateVersion7();
        var notAfter = DateTimeOffset.UtcNow.AddMinutes(1);

        o.OneReadClaimPayloads = oneReadFirst;
        var fresh = await c.ReserveAndBeginAsync(n, commandId: id, notAfter: notAfter);
        Assert.Equal(n, fresh.Value!.Outcomes.Count(x => x.Status == StoreStatus.Applied));
        Assert.Equal(n > 3, fresh.Value.Outcomes.Any(x => x.Reserved!.PayloadUtf8.Length > 65536));

        foreach (var oneRead in new[] { !oneReadFirst, oneReadFirst })
        {
            o.OneReadClaimPayloads = oneRead;
            var replay = await c.ReserveAndBeginAsync(n, commandId: id, notAfter: notAfter);
            Assert.True(replay.Replayed);
            Assert.Equal(fresh.DecidedAt, replay.DecidedAt);
            Assert.Equal(Bytes(fresh), Bytes(replay));
        }
    }

    [Fact]
    public async Task Replay_after_a_lost_reply_matches_on_both_paths()
    {
        var (f, c, o) = await SeedAsync("s1lost", IReserveAndBeginStore.MaxJobs);
        await using var _ = f;
        var id = Guid.CreateVersion7();
        var notAfter = DateTimeOffset.UtcNow.AddMinutes(1);
        f.ArmFault(FaultPoint.AfterCommitBeforeReply, FaultSpec.DropReply, FaultTarget.Command(id));

        o.OneReadClaimPayloads = true;
        await Assert.ThrowsAsync<StoreOutcomeUnknownException>(() => c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter));
        var viaOne = await c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);
        o.OneReadClaimPayloads = false;
        var viaEach = await c.ReserveAndBeginAsync(32, commandId: id, notAfter: notAfter);

        Assert.True(viaOne.Replayed);
        Assert.True(viaEach.Replayed);
        Assert.Equal(32, viaEach.Value!.Outcomes.Count(x => x.Status == StoreStatus.Applied));
        Assert.Equal(Bytes(viaEach), Bytes(viaOne));
    }
}
