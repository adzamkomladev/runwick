using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Jobs;
using Runwick.Harness.Store;
using Runwick.Protocol;
using StackExchange.Redis;

namespace Runwick.Redis.Tests;

/// <summary>
/// Stage 5 L3: the per-contract ready set is written in the same dispatch as the lane's ready set, with the same members and scores,
/// and under the tuple the claim reads (name, payload version, profile, profile version).
/// </summary>
[Trait("Category", "Contract")]
[Trait("Item", "S5-L3")]
[Collection(nameof(RedisServerState))]
public sealed class RedisContractIndexTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_dispatch_adds_the_job_to_its_contracts_ready_set_with_the_lane_score()
    {
        await RedisServer.EnsureMigratedAsync();
        var application = "cidx_" + Guid.NewGuid().ToString("N")[..8];
        var services = new ServiceCollection();
        services.AddRunwick(r =>
        {
            r.Application(application);
            TestJobs.Register(r);
            r.UseRedis(RedisServer.Configuration);
        });
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<Hosting.RunwickRuntime>().EnsureReadyAsync(Ct);
        try
        {
            var dispatcher = provider.GetRequiredService<IPreparedJobDispatcher>();
            for (var i = 0; i < 5; i++)
            {
                await dispatcher.DispatchAsync(dispatcher.Prepare(new PingJob("cidx" + i)), Ct);
            }

            await using var mux = await ConnectionMultiplexer.ConnectAsync(RedisServer.Configuration);
            var db = mux.GetDatabase();
            var prefix = RedisServer.Key(application, "");
            var server = mux.GetServers()[0];
            var lanes = server.Keys(db.Database, prefix + "ready:*").Select(k => (string)k!).ToArray();
            var lane = Assert.Single(lanes);
            var indexes = server.Keys(db.Database, prefix + "cand:*").Select(k => (string)k!).ToArray();
            var index = Assert.Single(indexes);
            var laneEntries = (await db.SortedSetRangeByRankWithScoresAsync(lane)).Select(e => (e.Element.ToString(), e.Score)).ToArray();
            var indexEntries = (await db.SortedSetRangeByRankWithScoresAsync(index)).Select(e => (e.Element.ToString(), e.Score)).ToArray();
            Assert.Equal(5, laneEntries.Length);
            Assert.Equal(laneEntries, indexEntries);
            Assert.StartsWith(prefix + "cand:" + lane[(prefix + "ready:").Length..] + ":", index, StringComparison.Ordinal);
        }
        finally
        {
            await RedisServer.DropApplicationAsync(application);
        }
    }
}
