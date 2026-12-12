using Microsoft.Extensions.Logging;
using Runwick;

namespace Runwick.Samples.Workflows;

public sealed record OrderLine(string Sku, int Quantity);

public sealed record OrderResult(string Outcome, IReadOnlyList<string> Parcels);

public sealed record Approval(bool Approved, string By);

[JobName("order.receipt")]
public sealed record SendReceipt(Guid OrderId) : IQueueJob;

public interface IPayments
{
    Task<string> ChargeAsync(Guid orderId, decimal amount, string idempotencyKey, CancellationToken ct);

    Task RefundAsync(string chargeId, string idempotencyKey, CancellationToken ct);
}

public interface IWarehouse
{
    Task<string> ShipAsync(Guid orderId, OrderLine line, string idempotencyKey, CancellationToken ct);
}

#region FulfilOrderWorkflow
// The stored name and version. CLR type names are never stored, so you can rename the type later.
[WorkflowName("order.fulfil", Version = 1)]
[WorkflowTimeout(Days = 7)]
public sealed record FulfilOrder(Guid OrderId, decimal Amount, IReadOnlyList<OrderLine> Lines, TimeSpan CoolOff) : IWorkflow<OrderResult>;

// Charge, wait for a person, ship every line in parallel, sleep, then hand the receipt to an ordinary job.
public sealed class FulfilOrderWorkflow(IPayments payments, IWarehouse warehouse) : IWorkflowHandler<FulfilOrder, OrderResult>
{
    public async Task<OrderResult> RunAsync(FulfilOrder input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        // A step saves its result. If the worker dies before the save, the body runs again, so pass the idempotency key to the provider.
        // The key stays the same on every retry and replay.
        var chargeId = await wf.StepAsync("charge",
            step => payments.ChargeAsync(input.OrderId, input.Amount, step.IdempotencyKey, step.CancellationToken));

        // The run parks here. It holds no worker slot and no memory until the event arrives or the time runs out.
        var decision = await wf.WaitForEventAsync<Approval>("approval", timeout: TimeSpan.FromDays(1));
        if (decision.TimedOut || decision.Value is not { Approved: true })
        {
            await wf.StepAsync("refund", step => payments.RefundAsync(chargeId, step.IdempotencyKey, step.CancellationToken));
            return new OrderResult(decision.TimedOut ? "expired" : "rejected", []);
        }

        // One step per line. The key names each one, so completion order does not matter.
        var parcels = await Task.WhenAll(input.Lines.Select(line =>
            wf.StepAsync("ship", step => warehouse.ShipAsync(input.OrderId, line, step.IdempotencyKey, step.CancellationToken), key: line.Sku)));

        await wf.SleepAsync("cool-off", input.CoolOff);
        await wf.RunJobAsync("receipt", new SendReceipt(input.OrderId));

        return new OrderResult("shipped", parcels);
    }
}

#endregion

// Stand-ins for a payment provider and a warehouse. They remember idempotency keys, as a real provider does.
public sealed class FakePayments : IPayments
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _charges = new();

    public int Charges => _charges.Count;

    public Task<string> ChargeAsync(Guid orderId, decimal amount, string idempotencyKey, CancellationToken ct)
    {
        return Task.FromResult(_charges.GetOrAdd(idempotencyKey, _ => $"ch_{_charges.Count + 1}"));
    }

    public Task RefundAsync(string chargeId, string idempotencyKey, CancellationToken ct) => Task.CompletedTask;
}

public sealed class FakeWarehouse : IWarehouse
{
    public Task<string> ShipAsync(Guid orderId, OrderLine line, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult($"parcel-{line.Sku}x{line.Quantity}");
}

public sealed class SendReceiptHandler(ILogger<SendReceiptHandler> log) : IJobHandler<SendReceipt>
{
    public Task HandleAsync(SendReceipt job, CancellationToken cancellationToken)
    {
        log.LogWarning("Receipt sent for order {OrderId}.", job.OrderId);
        return Task.CompletedTask;
    }
}
