using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Runwick.Harness.Workflows;
using Runwick.Redis.Store;

namespace Runwick.Redis.Tests;

/// <summary>Exercise the workflow keys and activation queue through each opt-in Redis profile.</summary>
[Trait("Category", "Contract")]
[Trait("Case", "WF06")]
public sealed class RedisWorkflowProfileTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_second_AOF_reloads_a_parked_workflow_after_process_death()
    {
        await using var node = await RedisNode.StartAsync([.. RedisNode.Profile, "--appendfsync", "everysec"]);
        await RunwickRedisMigrations.MigrateAsync(node.Configuration, RedisPersistence.AofEverySecond, Ct);
        await ResumeAsync(node.Configuration, "wf_everysec", o => o.Persistence = RedisPersistence.AofEverySecond,
            AcknowledgementProfiles.RedisAofEverySecond, node.CrashAndRestartAsync);
    }

    [Fact]
    public async Task Sentinel_resumes_a_parked_workflow_on_a_fresh_host()
    {
        await using var set = await SentinelSet.StartAsync();
        await RunwickRedisMigrations.MigrateAsync(set.Primary, Ct);
        await ResumeAsync(set.Configuration, "wf_sentinel", o => o.Sentinel = new RedisSentinelOptions(),
            AcknowledgementProfiles.RedisAofAlwaysSentinel);
    }

    [Fact]
    public async Task Cluster_resumes_a_parked_workflow_on_a_fresh_host()
    {
        await using var set = await ClusterSet.StartAsync();
        await RunwickRedisMigrations.MigrateClusterAsync(set.Configuration, Ct);
        await ResumeAsync(set.Configuration, ClusterSet.ApplicationOn(1, "wf_"), o => o.Cluster = new RedisClusterOptions(),
            AcknowledgementProfiles.RedisAofAlwaysCluster);
    }

    static async Task ResumeAsync(string configuration, string application, Action<RedisOptions> configure, string profile,
        Func<Task>? restart = null)
    {
        var scripts = new SuiteScripts();
        scripts.Scripts["order"] = async (_, wf, _) =>
        {
            var charge = await wf.StepAsync("charge", () => Task.FromResult(scripts.Hit("charge")));
            var approval = await wf.WaitForEventAsync<string>("approval");
            return $"{charge}:{approval.Value}";
        };

        ServiceProvider Host()
        {
            var services = new ServiceCollection();
            services.AddSingleton(scripts);
            services.AddRunwick(r =>
            {
                r.Application(application);
                r.UseRedis(configuration, configure);
                r.AddWorkflow<SuiteWorkflow, SuiteHandler>();
                r.AddWorker(w => w.Pool("main", p => p.Queue("default", 1).FixedConcurrency(1)));
            });
            return services.BuildServiceProvider();
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(WorkflowSuite.Long);
        var ct = deadline.Token;
        var order = new SuiteWorkflow("order");
        var options = new WorkflowStartOptions { BusinessId = "order-1" };
        WorkflowRunId run;
        await using (var first = Host())
        {
            var worker = first.GetServices<IHostedService>().Single();
            await worker.StartAsync(ct);
            try
            {
                Assert.Equal(profile, first.GetRequiredService<RedisStore>().AcknowledgementProfile);
                var client = first.GetRequiredService<IWorkflowClient>();
                var start = await client.StartAsync(order, options, ct);
                Assert.True(start.Created);
                run = start.RunId;
                while ((await client.GetAsync(run, ct))?.State != "waiting")
                {
                    await Task.Delay(50, ct);
                }
            }
            finally
            {
                await worker.StopAsync(Ct);
            }
        }

        if (restart is not null)
        {
            await restart();
        }

        await using var second = Host();
        var sender = second.GetRequiredService<IWorkflowClient>();
        Assert.Equal(new WorkflowStart(run, false), await sender.StartAsync(order, options, ct));
        Assert.Equal("waiting", (await sender.GetAsync(run, ct))?.State);
        Assert.Equal(SignalDisposition.Accepted, (await sender.SignalAsync(run, "approval", "yes", "msg", ct: ct)).Disposition);
        var replacement = second.GetServices<IHostedService>().Single();
        await replacement.StartAsync(ct);
        try
        {
            var outcome = await sender.WaitForResultAsync<string>(run, ct);
            Assert.Equal((WorkflowOutcomeStatus.Completed, "1:yes"), (outcome.Status, outcome.Value));
            Assert.Equal(SignalDisposition.Duplicate, (await sender.SignalAsync(run, "approval", "no", "msg", ct: ct)).Disposition);
            Assert.Equal(1, scripts.Count("charge"));
        }
        finally
        {
            await replacement.StopAsync(Ct);
        }
    }
}
