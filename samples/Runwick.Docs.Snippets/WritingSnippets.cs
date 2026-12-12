using Runwick.Samples.Workflows;

namespace Runwick.Docs.Snippets;

[WorkflowName("docs.rule", Version = 1)]
public sealed record RuleInput(Guid OrderId) : IWorkflow<string>;

public sealed class SideEffectRule(IEmails emails) : IWorkflowHandler<RuleInput, string>
{
    public async Task<string> RunAsync(RuleInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        #region SideEffectWrong
        // Wrong: the handler runs again from the top every time the run wakes up, so this email goes out again each time.
        await emails.SendAsync(input.OrderId, "confirmation", cancellationToken);
        #endregion

        #region SideEffectRight
        // Right: the step saves its result. On every later wake-up the saved result comes back and the body does not run.
        await wf.StepAsync("send-confirmation", step => emails.SendAsync(input.OrderId, "confirmation", step.CancellationToken));
        #endregion
        return "done";
    }
}

[WorkflowName("docs.steps", Version = 1)]
public sealed record StepsInput(Guid OrderId, decimal Amount) : IWorkflow<string>;

public sealed class StepForms(IPricing pricing, IEmails emails, IPayments payments, IShippingApi shipping) : IWorkflowHandler<StepsInput, string>
{
    public async Task<string> RunAsync(StepsInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        #region StepForms
        // A step with a value. The value is saved and comes back unchanged on every replay.
        var quote = await wf.StepAsync("quote", () => pricing.QuoteAsync(input.OrderId));

        // A step with no value.
        await wf.StepAsync("notify", () => emails.SendAsync(input.OrderId, "quoted", cancellationToken));

        // A step that asks for its context: the idempotency key, the try number and a token that stops when the run is abandoned.
        var chargeId = await wf.StepAsync("charge",
            step => payments.ChargeAsync(input.OrderId, input.Amount, step.IdempotencyKey, step.CancellationToken));
        #endregion

        #region TryStep
        // TryStepAsync hands a failure back to your code. StepAsync would park the run in "needs attention" instead.
        var shipped = await wf.TryStepAsync("ship", async step =>
        {
            var response = await shipping.ShipAsync(input.OrderId, step.IdempotencyKey, step.CancellationToken);
            if (response.OutOfStock)
            {
                return StepResult<string>.Failed("out_of_stock", "The warehouse has no stock.");   // final: saved, never retried
            }

            if (response.RateLimited)
            {
                return StepResult<string>.Retry("rate_limited", response.RetryAfter);              // try again, up to 3 tries in all
            }

            return StepResult<string>.Succeeded(response.ParcelId);
        });

        if (!shipped.Succeeded)
        {
            await wf.StepAsync("apologise", () => emails.SendAsync(input.OrderId, shipped.Error!.Code, cancellationToken));
            return "backordered";
        }
        #endregion

        return shipped.Value!;
    }
}

public sealed class PermanentFailure(IShippingApi shipping)
{
    public Task<string> BadAddressAsync(IWorkflowContext wf, Guid orderId) =>
        #region PermanentFailure
        wf.StepAsync("ship", async step =>
        {
            var response = await shipping.ShipAsync(orderId, step.IdempotencyKey, step.CancellationToken);
            return response.ParcelId.Length == 0
                ? throw new PermanentJobFailureException("bad_address", "The address cannot be delivered to.")   // no further tries
                : response.ParcelId;
        });
        #endregion
}

[WorkflowName("docs.waits", Version = 1)]
public sealed record WaitsInput(Guid OrderId) : IWorkflow<string>;

public sealed class WaitForms : IWorkflowHandler<WaitsInput, string>
{
    public async Task<string> RunAsync(WaitsInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        #region WaitForEvent
        // Park until an application sends "approval", or three days pass. Both outcomes are explicit.
        var decision = await wf.WaitForEventAsync<Approval>("approval", timeout: TimeSpan.FromDays(3));
        if (decision.TimedOut)
        {
            return "expired";
        }

        var approvedBy = decision.Value!.By;
        #endregion

        #region Sleeps
        await wf.SleepAsync("cool-off", TimeSpan.FromHours(1));                       // a delay
        await wf.SleepUntilAsync("ship-date", new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero));   // a moment
        #endregion

        #region WaitForAny
        // The first of several events. The others are retired: a late "cancelled" is answered Retired and stores nothing.
        var first = await wf.WaitForAnyAsync("delivery-or-cancel",
            [EventSpec.For<Delivered>("delivered"), EventSpec.For<Cancelled>("cancelled")],
            timeout: TimeSpan.FromDays(14));

        if (!first.TimedOut && first.Value!.Member.EventName == "delivered")
        {
            var signature = first.Value.Get<Delivered>()!.Signature;
        }
        #endregion

        #region WaitForAll
        // Wait for every member. Each arrival is saved without waking the run. The run wakes once, when the last one is in.
        var both = await wf.WaitForAllAsync("sign-off",
            [EventSpec.For<Approval>("approval", correlationId: "finance"), EventSpec.For<Approval>("approval", correlationId: "legal")]);

        var finance = both.Value!.Get<Approval>("approval", "finance");
        #endregion

        #region ReadEvent
        // A stream: each call takes the oldest message nobody has read yet, in the order the messages were accepted.
        for (var i = 0; i < 3; i++)
        {
            var next = await wf.ReadEventAsync<Comment>("comments", timeout: TimeSpan.FromHours(1));
            if (next.TimedOut)
            {
                break;
            }
        }
        #endregion

        #region CorrelatedWait
        // A correlation ID tells apart waits that share an event name. A message only answers the wait with the same address.
        var payment = await wf.WaitForEventAsync<PaymentSettled>("payment", TimeSpan.FromDays(1), correlationId: "invoice-17");
        #endregion
        return approvedBy;
    }
}

public sealed class Signalling(IWorkflowClient client)
{
    public async Task<SignalDisposition> ApproveAsync(WorkflowRunId run, string approver, string requestId)
    {
        #region Signal
        // The message ID makes a resend harmless: the same ID answers Duplicate and stores nothing a second time.
        var receipt = await client.SignalAsync(run, "approval", new Approval(true, approver), messageId: requestId);
        return receipt.Disposition;   // Accepted, Duplicate, RunClosed (the run already ended) or Retired (nothing is waiting any more)
        #endregion
    }

    public Task SignalForReviewerAsync(WorkflowRunId run, string requestId) =>
        #region SignalCorrelated
        client.SignalAsync(run, "approval", new Approval(true, "dana"), messageId: requestId, correlationId: "legal");
        #endregion
}

[WorkflowName("docs.children", Version = 1)]
public sealed record ChildrenInput(Guid OrderId) : IWorkflow<string>;

[WorkflowName("docs.invoice", Version = 1)]
public sealed record CreateInvoice(Guid OrderId) : IWorkflow<string>;

public sealed class ChildForms : IWorkflowHandler<ChildrenInput, string>
{
    public async Task<string> RunAsync(ChildrenInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        #region Children
        // An ordinary job through its queue. The run parks while the job runs and holds no worker slot.
        await wf.RunJobAsync("receipt", new SendReceipt(input.OrderId));

        // The Try form returns a failed child to your code instead of parking the run in "needs attention".
        var mail = await wf.TryRunJobAsync("welcome-pack", new SendReceipt(input.OrderId));

        // Another workflow, with its own run, history and result.
        var invoice = await wf.RunWorkflowAsync("invoice", new CreateInvoice(input.OrderId));
        #endregion
        return invoice;
    }
}

[WorkflowName("docs.parallel", Version = 1)]
public sealed record ParallelInput(Guid OrderId, IReadOnlyList<OrderLine> Lines) : IWorkflow<string[]>;

public sealed class ParallelForms(IWarehouse warehouse) : IWorkflowHandler<ParallelInput, string[]>
{
    public Task<string[]> RunAsync(ParallelInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        #region Parallel
        // The same step name with a different key for each line. The key, not the finishing order, identifies the step on replay.
        return Task.WhenAll(input.Lines.Select(line =>
            wf.StepAsync("ship", step => warehouse.ShipAsync(input.OrderId, line, step.IdempotencyKey, step.CancellationToken), key: line.Sku)));
        #endregion
    }
}

[WorkflowName("docs.cleanup", Version = 1)]
[WorkflowTimeout(Days = 30)]
public sealed record CleanupInput(Guid OrderId) : IWorkflow<string>;

public sealed class CleanupForms(IInventory inventory) : IWorkflowHandler<CleanupInput, string>, IWorkflowCleanup<CleanupInput>
{
    public async Task<string> RunAsync(CleanupInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await wf.StepAsync("reserve", step => inventory.ReserveAsync(input.OrderId, step.IdempotencyKey, step.CancellationToken));
        await wf.WaitForEventAsync<Approval>("approval");
        return "done";
    }

    #region Cleanup
    // Runs when the run is cancelled or its deadline passes. Its steps are saved like any step, so it can survive a crash.
    public Task OnAbandonedAsync(CleanupInput input, IWorkflowContext wf, AbandonReason reason, CancellationToken cancellationToken) =>
        wf.StepAsync("release", step => inventory.ReleaseAsync(input.OrderId, step.IdempotencyKey, step.CancellationToken));
    #endregion
}

[WorkflowName("docs.undo", Version = 1)]
public sealed record UndoInput(Guid OrderId) : IWorkflow<string>;

#region Compensation
[Compensates("reserve")]
public sealed class UndoForms(IInventory inventory) : IWorkflowHandler<UndoInput, string>, IWorkflowCompensation<UndoInput>
{
    public async Task<string> RunAsync(UndoInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await wf.StepAsync("reserve", step => inventory.ReserveAsync(input.OrderId, step.IdempotencyKey, step.CancellationToken));
        return "reserved";
    }

    // An operator chooses which finished steps to undo. Nothing runs that you did not register here.
    public Task CompensateAsync(UndoInput input, CompensationTarget target, IWorkflowContext wf, CancellationToken cancellationToken) =>
        wf.StepAsync("release", step => inventory.ReleaseAsync(input.OrderId, target.IdempotencyKey, step.CancellationToken));
}
#endregion

#region VersionTwo
// Version 2 sits beside version 1. Runs already started stay on version 1. New runs start on version 2.
// Keep version 1's class registered until its last run has finished.
[WorkflowName("order.fulfil", Version = 2)]
public sealed record FulfilOrderV2(Guid OrderId, decimal Amount, IReadOnlyList<OrderLine> Lines, TimeSpan CoolOff) : IWorkflow<OrderResult>;
#endregion

[WorkflowName("docs.patch", Version = 1)]
public sealed record PatchInput(Guid OrderId) : IWorkflow<string>;

public sealed class PatchForms(IEmails emails) : IWorkflowHandler<PatchInput, string>
{
    public async Task<string> RunAsync(PatchInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        await wf.StepAsync("charge", () => Task.CompletedTask);

        #region Patched
        // true for runs that reach this line for the first time after the deploy, false for runs already past it.
        // The answer is saved, so a run gets the same answer on every wake-up.
        if (wf.Patched("fraud-check"))
        {
            await wf.StepAsync("fraud-check", () => emails.SendAsync(input.OrderId, "fraud-review", cancellationToken));
        }
        #endregion
        return "ok";
    }
}

[WorkflowName("docs.monthly", Version = 1)]
public sealed record MonthlyInput(int Month) : IWorkflow<string>;

public sealed class MonthlyForms : IWorkflowHandler<MonthlyInput, string>
{
    public async Task<string> RunAsync(MonthlyInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        #region ContinueAsNew
        // A run that loops for months would grow a long history. End this run and carry on in a fresh one.
        await wf.SleepUntilAsync("next-month", new DateTimeOffset(2027, input.Month % 12 + 1, 1, 0, 0, 0, TimeSpan.Zero));
        await wf.ContinueAsNewAsync(new MonthlyInput(input.Month % 12 + 1));
        #endregion
        return "continued";
    }
}

public sealed class Starting(IWorkflowClient client)
{
    public async Task<WorkflowRunId> StartAsync(Guid orderId, IReadOnlyList<OrderLine> lines, CancellationToken cancellationToken)
    {
        #region Start
        var start = await client.StartAsync(
            new FulfilOrder(orderId, 42.50m, lines, CoolOff: TimeSpan.FromHours(1)),
            new WorkflowStartOptions
            {
                BusinessId = $"order-{orderId}",                                       // a second start with the same ID and input returns the same run
                Timeout = TimeSpan.FromDays(7),                                        // overrides [WorkflowTimeout]
                Attributes = new Dictionary<string, string> { ["tenant"] = "acme" },   // searchable labels, see "Attributes"
            },
            cancellationToken);
        // start.Created is false when the business ID already had an identical run.
        #endregion
        return start.RunId;
    }

    public async Task<bool> CancelAsync(WorkflowRunId run, CancellationToken cancellationToken)
    {
        #region CancelAndStatus
        var cancelled = await client.CancelAsync(run, cancellationToken);   // false when the run had already ended
        var status = await client.GetAsync(run, cancellationToken);         // null when there is no such run
        #endregion
        return cancelled && status is not null;
    }
}

[WorkflowName("docs.attributes", Version = 1)]
public sealed record AttributesInput(Guid OrderId) : IWorkflow<string>;

public sealed class AttributeForms : IWorkflowHandler<AttributesInput, string>
{
    public Task<string> RunAsync(AttributesInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        #region Attributes
        // Up to 16 per run. A name is at most 64 bytes and a value at most 256. Never put personal data in them.
        wf.SetAttribute("stage", "shipping");
        #endregion
        return Task.FromResult("ok");
    }
}
