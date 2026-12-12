using Runwick.Samples.Workflows;

namespace Runwick.Docs.Snippets.Readme;

// The README's example, compiled here so it cannot drift. Copy it into README.md by hand.
#region ReadmeWorkflow
[WorkflowName("order.fulfil", Version = 1)]
public sealed record FulfilOrder(Guid OrderId, decimal Amount) : IWorkflow<string>;

public sealed class FulfilOrderWorkflow(IPayments payments) : IWorkflowHandler<FulfilOrder, string>
{
    public async Task<string> RunAsync(FulfilOrder input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        var charge = await wf.StepAsync("charge", step => payments.ChargeAsync(input.OrderId, input.Amount, step.IdempotencyKey, step.CancellationToken));
        var decision = await wf.WaitForEventAsync<Approval>("approval", timeout: TimeSpan.FromDays(1));   // parks the run
        return decision.TimedOut ? "expired" : charge;
    }
}
#endregion
