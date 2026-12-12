using Microsoft.Extensions.DependencyInjection;
using Runwick.Harness.Engine;
using Runwick.Harness.Store;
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
}
