using Microsoft.Extensions.DependencyInjection;
using Runwick.Samples.Workflows;
using Runwick.Testing;

namespace Runwick.Docs.Snippets;

public static class TestingSnippets
{
    public static async Task<OrderResult> HarnessAsync()
    {
        #region TestHarness
        // Register the workflow as usual, with UseWorkflowHarness() in place of a store. No host, no database, no worker.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IPayments, FakePayments>();
        services.AddSingleton<IWarehouse, FakeWarehouse>();
        services.AddRunwick(r =>
        {
            r.UseWorkflowHarness().AddWorkflow<FulfilOrder, FulfilOrderWorkflow>();
            r.AddJob<SendReceipt>();
            r.AddHandler<SendReceipt, SendReceiptHandler>();
        });
        await using var provider = services.BuildServiceProvider();
        var harness = provider.GetRequiredService<WorkflowHarness>();

        harness.FakeStep("charge", _ => "ch-test");   // replace one step's body; the step is still saved and replayed
        harness.CrashAfter("charge");                 // the worker "dies" right after the charge is saved

        var run = await harness.StartAsync(new FulfilOrder(Guid.NewGuid(), 10m, [new("book", 1)], CoolOff: TimeSpan.FromHours(1)));
        await harness.WaitUntilWaitingAsync(run.RunId, "approval");
        await harness.SendEventAsync(run.RunId, "approval", new Approval(Approved: true, By: "test"));
        await harness.WaitUntilWaitingAsync(run.RunId, "cool-off");
        await harness.AdvanceTimeAsync(TimeSpan.FromHours(1));   // the hour passes at once

        var outcome = await harness.ResultAsync<OrderResult>(run.RunId);
        // harness.Steps(run.RunId) is ["charge", "approval", "ship", "cool-off", "receipt"].
        #endregion
        return outcome.Value!;
    }
}
