using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
using Runwick.Harness.Workflows;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Outbox.Tests;

[WorkflowName("test.outbox-start")]
public sealed record OutboxStartWorkflow(string Order) : IWorkflow<string>;

internal sealed class OutboxStartHandler : IWorkflowHandler<OutboxStartWorkflow, string>
{
    public Task<string> RunAsync(OutboxStartWorkflow input, IWorkflowContext wf, CancellationToken cancellationToken) =>
        wf.StepAsync("ship", () => Task.FromResult("shipped " + input.Order));
}

/// <summary>Starting a workflow from the outbox (24 §14): the staged start intent is delivered as a job and deduplicated at the destination.</summary>
[Trait("Category", "Contract")]
[Trait("Item", "WF-B3")]
public sealed class WorkflowOutboxTests
{
    [Theory]
    [MemberData(nameof(OutboxData.Sources), MemberType = typeof(OutboxData))]
    [Trait("Case", "WF12")]
    public async Task A_start_staged_twice_in_the_outbox_starts_one_run(SourceKind kind)
    {
        await using var o = await OutboxFixture.StartAsync("wfoutbox", kind);
        static void Register(RunwickBuilder r) => r.AddWorkflow<OutboxStartWorkflow, OutboxStartHandler>();
        var relay = await o.OpenHost(configure: Register);

        // A producer that retried its own transaction stages the same start twice: two messages, two jobs, one run.
        var intent = WorkflowStartIntent.For(new OutboxStartWorkflow("o-1"), "order-1");
        var a = await o.StageAsync(relay, intent);
        var b = await o.StageAsync(relay, intent);
        await o.WaitStateAsync(a.MessageId, "delivered", TimeSpan.FromSeconds(40));
        await o.WaitStateAsync(b.MessageId, "delivered", TimeSpan.FromSeconds(40));

        var f = o.Destination;
        await using var worker = WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1, configure: Register);
        await worker.StartAsync();
        await WorkerHost.WaitUntil(() => f.CountAsync("SELECT count(*) FROM runwick.jobs WHERE job_name = 'runwick.workflow.start' AND state = 'succeeded'")
            .GetAwaiter().GetResult() == 2, TimeSpan.FromSeconds(60), "both start jobs ran");
        await using var read = new Npgsql.NpgsqlConnection(f.AdminConnectionString);
        await read.OpenAsync();
        await using var query = new Npgsql.NpgsqlCommand("SELECT run_id FROM runwick.wf_runs WHERE business_id = 'order-1'", read);
        var run = new WorkflowRunId((Guid)(await query.ExecuteScalarAsync())!);
        var outcome = await worker.Services.GetRequiredService<IWorkflowClient>().WaitForResultAsync<string>(run).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("shipped o-1", outcome.Value);
        Assert.Equal(1, await f.CountAsync("SELECT count(*) FROM runwick.wf_runs"));
    }

    static async Task<long> Runs(DriverFixture f) => f.Kind == StoreKind.Redis
        ? (await WorkflowSuite.Probe(f).CountsAsync()).Runs
        : await f.CountAsync("SELECT count(*) FROM runwick.wf_runs");

    /// <summary>A destination store whose first replies are lost after the command applied (the relay resends the same command).</summary>
    sealed class LossyDestination(IOutboxDestinationStore inner) : IOutboxDestinationStore
    {
        int _calls;

        public volatile int Losses;

        public TaskCompletionSource<Guid> Applied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls => Volatile.Read(ref _calls);

        public async Task<StoreReply<OutboxDelivery>> ReceiveOutboxAsync(StoreCommand<ReceiveOutboxRequest> command, CancellationToken ct)
        {
            var reply = await inner.ReceiveOutboxAsync(command, ct);
            if (reply.Value is { } delivery)
            {
                Applied.TrySetResult(delivery.JobId);
            }

            if (Interlocked.Increment(ref _calls) <= Losses)
            {
                throw new StoreOutcomeUnknownException("commit_outcome_unknown", command.CommandId, OutboxOperations.ReceiveOutbox, new IOException("Injected loss of the delivery reply."));
            }

            return reply;
        }

        public Task<OutboxLookup> FindDeliveryAsync(string application, OutboxSourceIdentity source, byte[] deliveryFingerprint, CancellationToken ct) =>
            inner.FindDeliveryAsync(application, source, deliveryFingerprint, ct);
    }

    [Theory]
    [MemberData(nameof(OutboxData.SourcesAndStores), MemberType = typeof(OutboxData))]
    [Trait("Case", "WF13")]
    public async Task Outbox_retries_during_workflow_pruning_keep_the_original_delivery_and_binding(SourceKind kind, StoreKind store)
    {
        await using var o = await OutboxFixture.StartAsync("wfoutboxprune", kind, store: store);
        static void Register(RunwickBuilder r) => r.AddWorkflow<OutboxStartWorkflow, OutboxStartHandler>();
        var ct = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(90);
        LossyDestination? lossy = null;
        var relay = await o.OpenHost(configure: Register, wrapAnyDestination: inner => lossy = new LossyDestination(inner) { Losses = int.MaxValue });
        var input = new OutboxStartWorkflow("o-3");
        var staged = await o.StageAsync(relay, WorkflowStartIntent.For(input, "order-3"));
        var job = await lossy!.Applied.Task.WaitAsync(timeout, ct);
        var f = o.Destination;
        await using var worker = WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1, configure: Register);
        await worker.StartAsync();
        await WorkerHost.WaitUntil(() => Runs(f).GetAwaiter().GetResult() == 1, timeout, "outbox workflow start");
        var workflows = worker.Services.GetRequiredService<IWorkflowStore>();
        var run = (await workflows.FindByBusinessIdAsync("test.outbox-start", "order-3", ct))!.Value;
        var client = worker.Services.GetRequiredService<IWorkflowClient>();
        Assert.Equal("shipped o-3", (await client.WaitForResultAsync<string>(new WorkflowRunId(run), ct).WaitAsync(timeout, ct)).Value);
        await worker.StopAsync();

        // Keep losing acknowledgments while the consumer is offline and detail is pruned.
        await WorkflowSuite.AgeRunsAsync(f, [run], TimeSpan.FromDays(30));
        await using var reader = WorkerHost.Create(f.ClientConnectionString("cleaner"), f.Application, f.Faults, 1, configure: Register);
        var storeReader = reader.Services.GetRequiredService<IWorkflowStore>();
        Assert.Null((await storeReader.GetAsync(run, ct))!.DetailExpiredAt);
        var cleanup = (IRetentionStore)reader.Services.GetRequiredService<IRunwickStore>();
        var calls = lossy.Calls;
        for (var i = 0; i < 100; i++)
        {
            var batch = await cleanup.RunCleanupBatchAsync(f.Application, RecordClasses.JobDetailCompleted,
                new CleanupLimits(500, 1 << 20, TimeSpan.FromSeconds(10)), ct);
            Assert.Equal("done", batch.Status);
            if (batch.PassComplete)
            {
                break;
            }
        }

        Assert.NotNull((await storeReader.GetAsync(run, ct))!.DetailExpiredAt);
        await WorkerHost.WaitUntil(() => lossy.Calls > calls, timeout, "relay resend during retention");
        lossy.Losses = 0;
        await o.WaitStateAsync(staged.MessageId, "delivered", timeout);
        Assert.Equal(job, await o.DeliveredJobAsync(staged.MessageId));
        var again = await reader.Services.GetRequiredService<IWorkflowClient>().StartAsync(input, new WorkflowStartOptions { BusinessId = "order-3" }, ct);
        Assert.Equal(new WorkflowStart(new WorkflowRunId(run), false), again);
        Assert.Equal(1, await Runs(f));
        Assert.NotNull((await storeReader.GetAsync(run, ct))!.DetailExpiredAt);
    }

    [Theory]
    [MemberData(nameof(OutboxData.SourcesAndStores), MemberType = typeof(OutboxData))]
    [Trait("Case", "WF12")]
    public async Task A_start_staged_twice_with_a_lost_delivery_reply_starts_one_run_on_every_destination_store(SourceKind kind, StoreKind store)
    {
        await using var o = await OutboxFixture.StartAsync("wfoutbox2", kind, store: store);
        static void Register(RunwickBuilder r) => r.AddWorkflow<OutboxStartWorkflow, OutboxStartHandler>();
        LossyDestination? lossy = null;
        var relay = await o.OpenHost(configure: Register, wrapAnyDestination: inner => lossy = new LossyDestination(inner) { Losses = 2 });

        // The producer retried its transaction and staged the same start twice; the first two replies are lost after the destination applied them.
        var intent = WorkflowStartIntent.For(new OutboxStartWorkflow("o-2"), "order-2");
        var a = await o.StageAsync(relay, intent);
        var b = await o.StageAsync(relay, intent);
        await o.WaitStateAsync(a.MessageId, "delivered", TimeSpan.FromSeconds(60));
        await o.WaitStateAsync(b.MessageId, "delivered", TimeSpan.FromSeconds(60));
        Assert.True(lossy!.Calls >= 3, "the lost replies were not resent");

        var f = o.Destination;
        await using var worker = WorkerHost.Create(f.ClientConnectionString("worker"), f.Application, f.Faults, 1, configure: Register);
        await worker.StartAsync();
        await WorkerHost.WaitUntil(() => Runs(f).GetAwaiter().GetResult() == 1, TimeSpan.FromSeconds(60), "the run");
        var client = worker.Services.GetRequiredService<IWorkflowClient>();

        // The business ID is bound to the run the outbox started: an identical start finds it instead of creating another.
        var start = await client.StartAsync(new OutboxStartWorkflow("o-2"), new WorkflowStartOptions { BusinessId = "order-2" });
        Assert.False(start.Created);
        Assert.Equal("shipped o-2", (await client.WaitForResultAsync<string>(start.RunId).WaitAsync(TimeSpan.FromSeconds(60))).Value);
        Assert.Equal(1, await Runs(f));
    }
}
