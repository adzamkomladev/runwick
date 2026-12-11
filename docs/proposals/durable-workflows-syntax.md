# Runwick durable workflows: syntax reference

> **Proposed syntax, 17 November 2026, revised 7 December 2026.** These are sketches for .NET 10, pending compile tests and contract decisions. See the [design](durable-workflows.md), [delivery and ownership plan](../plans/durable-workflows-plan.md) and [test plan](../plans/durable-workflows-test-plan.md).

The [base authoring model](../plans/durable-workflows-plan.md#workflow-authoring) is imperative C#. Write the workflow as a registered handler. Runwick records the execution graph as the handler runs.

The [source review](../reports/prior-art-durable-workflows.md) motivates the suspension and parallelism tests in B0. The `Task.WhenAll` form below is provisional. If the runtime cannot track it safely, the base API will use an explicit join.

A workflow is a durable run invoked by ordinary worker jobs. Keep its ID across resumes. Each side effect goes inside a named step. If the process dies, the handler runs again from the top and finished steps return their saved result.

## 1. Define a workflow

```csharp
[WorkflowName("order.fulfil", Version = 2)]      // the stored name; CLR type names are never stored
[WorkflowTimeout(Days = 30)]                      // optional whole-run deadline
public sealed record FulfilOrder(Guid OrderId) : IWorkflow<OrderResult>;

public sealed class FulfilOrderWorkflow(IPayments payments, IWarehouse warehouse)   // dependency injection
    : IWorkflowHandler<FulfilOrder, OrderResult>
{
    public async Task<OrderResult> RunAsync(FulfilOrder input, IWorkflowContext wf, CancellationToken ct)
    {
        var charge = await wf.StepAsync(new ChargeCard(input.OrderId));

        // Approval is an application-defined event. The application checks who may send it.
        var decision = await wf.WaitForEventAsync<Approval>("order-decision", timeout: TimeSpan.FromDays(3));
        if (decision.TimedOut || !decision.Value.Approved)
        {
            await wf.StepAsync("refund", () => payments.RefundOnceAsync(charge.Id, ct));
            return decision.TimedOut ? OrderResult.Expired : OrderResult.Rejected;
        }

        var parcels = await Task.WhenAll(charge.Items.Select(item =>
            wf.StepAsync("ship", key: item.LineId, body: () => warehouse.ShipOnceAsync(input.OrderId, item, ct))));

        await wf.SleepAsync("cool-off", TimeSpan.FromHours(1));
        await wf.RunJobAsync("receipt", new SendReceiptEmail(input.OrderId));

        return new OrderResult(parcels.Length);
    }

    // Optional cleanup can re-enter after a crash. Refund only an existing, unrefunded charge.
    public Task OnAbandonedAsync(FulfilOrder input, IWorkflowContext wf, AbandonReason reason, CancellationToken ct)
        => wf.StepAsync("refund", () => payments.RefundIfChargedAsync(input.OrderId, ct));
}
```

## 2. Define steps

```csharp
// A. Inline: any function or injected service method.
var quote = await wf.StepAsync("quote", () => pricing.GetQuoteAsync(input.OrderId, ct));

// B. Reusable, defined elsewhere, built by dependency injection.
[StepName("payment.charge")]
public sealed record ChargeCard(Guid OrderId) : IStep<Charge>;

public sealed class ChargeCardStep(IPayments payments) : IStepHandler<ChargeCard, Charge>
{
    public async Task<StepResult<Charge>> RunAsync(ChargeCard input, IStepContext step, CancellationToken ct)
    {
        var response = await payments.ChargeAsync(input.OrderId, step.IdempotencyKey, ct);

        if (response.Declined)    return StepResult.Failed("card_declined", response.Reason);     // final, no retry
        if (response.RateLimited) return StepResult.Retry("rate_limited", response.RetryAfter);   // try again later
        return StepResult.Succeeded(new Charge(response.Id, response.Items));
    }
}

var charge = await wf.StepAsync(new ChargeCard(input.OrderId));

// C. An existing job or another workflow, through a queue.
await wf.RunJobAsync("receipt", new SendReceiptEmail(input.OrderId));
var child = await wf.RunWorkflowAsync("invoice", new CreateInvoice(input.OrderId));
```

| A step returns | What happens |
|---|---|
| `StepResult.Succeeded(value)` or a plain value | The value is saved. |
| `StepResult.Failed(code, message)` | Final. Saved and never retried. |
| `StepResult.Retry(reason, delay)` | Another attempt under the retry policy. |
| a thrown exception | Unexpected failure. Retried. |

## 3. The workflow context

```csharp
// A final failure parks the run in "needs attention" unless the caller uses a Try form.
Task    StepAsync(string name, Func<Task> body, Action<StepOptions>? options = null);
Task    StepAsync(string name, Func<IStepContext, CancellationToken, Task> body, Action<StepOptions>? options = null);
Task<T> StepAsync<T>(string name, Func<Task<T>> body, Action<StepOptions>? options = null);
Task<T> StepAsync<T>(string name, Func<IStepContext, CancellationToken, Task<T>> body, Action<StepOptions>? options = null);
Task<T> StepAsync<T>(string name, string key, Func<Task<T>> body, Action<StepOptions>? options = null);
Task<T> StepAsync<T>(IStep<T> step, Action<StepOptions>? options = null);
Task    RunJobAsync(string name, IQueueJob job);
Task<T> RunWorkflowAsync<T>(string name, IWorkflow<T> workflow);

// Same calls returning a result, so the workflow handles the failure itself.
Task<StepOutcome<T>> TryStepAsync<T>(...);        // .Failed, .Value, .Error.Code, .Error.Message
Task<StepOutcome>    TryRunJobAsync(...);
Task<StepOutcome<T>> TryRunWorkflowAsync<T>(...);

// Durable waits free the worker slot. All timeouts have an explicit outcome.
Task     SleepAsync(string name, TimeSpan duration);
Task     SleepUntilAsync(string name, DateTimeOffset instant);
Task<WaitOutcome<T>> WaitForEventAsync<T>(string eventName, TimeSpan? timeout = null, string? correlationId = null);
Task<WaitOutcome<EventMatch>> WaitForAnyAsync(string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout = null);
Task<WaitOutcome<EventMatches>> WaitForAllAsync(string name, IReadOnlyList<EventSpec> members, TimeSpan? timeout = null);
Task<WaitOutcome<T>> ReadEventAsync<T>(string eventName, TimeSpan? timeout = null);  // FIFO stream

// Long-lived runs.
bool Patched(string changeName);                  // true for new runs, false for runs already past this point
Task ContinueAsNewAsync<T>(IWorkflow<T> next);    // fresh run, clean step history
```

Step options: `o => o.Timeout(TimeSpan.FromSeconds(30))` and a retry policy (same settings as job retries).

Handling a failure in code:

```csharp
var shipped = await wf.TryStepAsync(new ShipParcel(input.OrderId));
if (shipped.Failed)
{
    await wf.StepAsync("refund", () => payments.RefundOnceAsync(charge.Id, ct));
    return OrderResult.ShippingFailed;
}
var parcel = shipped.Value;
```

### Generic event groups

`Approval` above is application data. Runwick provides [generic waits and signals](../plans/durable-workflows-plan.md#generic-waits-and-signals). The application handles people, roles, reminders, escalation and notifications.

```csharp
var reply = await wf.WaitForAnyAsync("payment-status",
    [EventSpec.For<Paid>("paid"), EventSpec.For<Declined>("declined")],
    timeout: TimeSpan.FromMinutes(15));

var documents = await wf.WaitForAllAsync("documents",
    [EventSpec.For<Invoice>("invoice"), EventSpec.For<Receipt>("receipt")],
    timeout: TimeSpan.FromDays(1));

var update = await wf.ReadEventAsync<ShipmentUpdate>("tracking");
await wf.SleepUntilAsync("release", input.ReleaseAt);
```

These are independent examples. Check `TimedOut` before reading a value. Any returns the winning member and its typed payload. All returns values keyed by member. Use a FIFO inbox for repeated messages. Use a correlated one-shot address for a specific replacement request.

## 4. Register

```csharp
builder.Services.AddRunwick(runwick =>
{
    runwick.Application("my-app").UsePostgres(connectionString);   // or UseSqlite / UseRedis
    runwick.AddWorkflow<FulfilOrder, FulfilOrderWorkflow>();
    runwick.AddStep<ChargeCard, ChargeCardStep>();
    runwick.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(4)));
});
```

## 5. Trigger and control

```csharp
// IWorkflowClient from dependency injection
var run = await workflows.StartAsync(new FulfilOrder(orderId), o => o.Id($"order-{orderId}"));   // same scoped ID and intent while retained

// After authorizing the actor, reuse the same delivery ID when retrying this signal.
await workflows.SignalAsync(run.Id, "order-decision", new Approval(Approved: true, ApprovedBy: "ama"), messageId: deliveryId);
var status  = await workflows.GetAsync(run.Id);                                   // state and current step
var outcome = await workflows.WaitForResultAsync<OrderResult>(run.Id, ct);        // never throws for a failed run
// outcome.Status: Completed | Failed | Cancelled | TimedOut;  outcome.Value;  outcome.Error
// To request cancellation instead of waiting, call workflows.CancelAsync(run.Id).
```

A schedule can request a start. A staged start can share a local SQL transaction with business data. An outbox commits the start intent with that data and delivers it separately.

## 6. Test

```csharp
harness.FakeStep<ChargeCard, Charge>(_ => chargeWithOneItem);
harness.CrashAfter("payment.charge");
var run = await harness.StartAsync(new FulfilOrder(orderId));

await harness.WaitUntilWaitingAsync(run.Id, "order-decision");
await harness.SendEventAsync(run.Id, "order-decision", new Approval(Approved: true, ApprovedBy: "ama"));
await harness.WaitUntilWaitingAsync(run.Id, "cool-off");
await harness.AdvanceTimeAsync(TimeSpan.FromHours(1));

var outcome = await harness.ResultAsync<OrderResult>(run.Id);
harness.Steps(run.Id).Should().Equal("payment.charge", "order-decision", "ship", "cool-off", "receipt");
```

## 7. Rules for code that uses this

- Side effects go inside a step. Code between steps runs again on every resume. Save time, randomness and external decisions used for branching.
- A step’s body may run more than once. Its result is saved once per step generation. Give outside calls an idempotency key.
- Step failures never arrive as exceptions in workflow code. Use `TryStepAsync` and check `Error.Code`.
- A repeated step is `name` plus `key`. Never build the name from data.
- Step results are stored and size-capped. Return a reference (a file path or row ID) for large data.
- A live run can accept early delivery on a declared address. A timed-out FIFO read consumes no message. Use a fresh correlation ID for each replacement request.
- A fan-out has a per-workflow parallel limit. Use `RunJobAsync` for large fan-outs.
- Changing step names or order needs a new `Version` or a `Patched` check. Keep the old handler registered until its runs drain.

## 8. Operations (dashboard, management API, `runwick workflows ...`)

The [approved base controls](../plans/durable-workflows-plan.md#approved-base-controls) cover retry, rerun with a preview, fork from a historical checkpoint, typed result override, edit and rerun, developer-defined compensation, pause/resume and bulk operations. Editing input always starts a new run. The dashboard, management API and CLI share permissions and audit. Start, signal, wake, cancel and protected reveals remain available.
