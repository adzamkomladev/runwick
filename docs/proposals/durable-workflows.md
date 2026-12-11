# Proposal: durable workflows

> **Design discussed on 17 November 2026 with adzamkomla. Revised for planning on 7 December 2026.** The [delivery plan](../plans/durable-workflows-plan.md) records the worker and store review, proposed refinements, ownership and handoff. See the [qualification cases](../plans/durable-workflows-test-plan.md). Workflows remain unimplemented. Only `docs/spec/` is normative.

The [source review](../reports/prior-art-durable-workflows.md) compares Laravel Rust, Laravel Go, Hatchet, Temporal and Wolverine. Its [recovery and replay rules](../plans/durable-workflows-plan.md#recovery-rules-for-the-first-vertical-slice) refine this sketch. The async syntax depends on passing the C# suspension prototype.

The [first release includes PostgreSQL, SQLite and Redis together](../plans/durable-workflows-plan.md#three-provider-release). Shared behavior is tested on all three. Only PostgreSQL and SQLite can enlist workflow checkpoints in a local business transaction.

## What this is

A workflow is a piece of work made of several steps that must all happen, even if the process crashes, a deploy happens, or the work has to wait three days for a person to click "approve". Examples: fulfilling an order, onboarding a customer, paying out a seller.

A workflow has one stable run ID. A job invokes the handler each time the run has work to do. Write plain C# and wrap each side effect in a named step. On resume the handler starts at the top and finished steps return their saved results. A durable wait lets the current job settle and releases its slot.

There is one rule to learn: **side effects go inside a step.** Code between steps runs again on every resume, so it must not send emails, charge cards or write to a database.

## Why this shape

| Goal | How this design meets it |
|---|---|
| Speed | Keep inline steps in one activation, resume from bounded checkpoint reads and index due work. The [performance gates](../plans/durable-workflows-test-plan.md#workload-budgets) cover sustained traffic, tail latency, storage cost and ordinary-job overhead on all three stores. |
| Ease of use | Plain C#, `async`/`await`, typed outcomes and bounded `Task.WhenAll`. Save changing values such as the current time in a step if they influence replay. |
| Hosting | No new service or process. Workflows run on the same workers and queues, on PostgreSQL, SQLite and Redis. |
| Reliability | Reuses what is already qualified: retries, leases, uniqueness, the outbox and same-transaction completion. |

The [authoring decision](../plans/durable-workflows-plan.md#workflow-authoring) keeps the base focused on imperative C#.

- **Event-history replay** (the Temporal and Durable Functions style). It forces deterministic-code rules on every user and replays a growing history on each resume.
- **Declarative authoring** is deferred. A future builder could translate a declared graph into the same durable operations. The base dashboard displays the steps and dependencies observed during execution.

## Writing a workflow

```csharp
[WorkflowName("order.fulfil", Version = 2)]
[WorkflowTimeout(Days = 30)]
public sealed record FulfilOrder(Guid OrderId) : IWorkflow<OrderResult>;

public sealed class FulfilOrderWorkflow(IPayments payments, IWarehouse warehouse)
    : IWorkflowHandler<FulfilOrder, OrderResult>
{
    public async Task<OrderResult> RunAsync(FulfilOrder input, IWorkflowContext wf, CancellationToken ct)
    {
        // Reuse the saved charge on resume. The payment service must deduplicate attempts.
        var charge = await wf.StepAsync(new ChargeCard(input.OrderId));

        // Frees the worker slot. Nothing is held in memory while it waits.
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

        // An existing job as a step. It runs on its own queue with its own retries and rate limits.
        await wf.RunJobAsync("receipt", new SendReceiptEmail(input.OrderId));

        return new OrderResult(parcels.Length);
    }
}
```

The handler is built by dependency injection, like a job handler. Step failures are handled with results, not `try`/`catch` (see "Step results").

### Three ways to define a step

They mix freely in one workflow.

```csharp
// 1. Inline: any normal function or injected service method.
var quote = await wf.StepAsync("quote", () => pricing.GetQuoteAsync(input.OrderId, ct));

// 2. Defined elsewhere and reusable. Same record-plus-handler pattern as jobs, built by dependency injection.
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

// 3. An existing job, on its own queue.
await wf.RunJobAsync("receipt", new SendReceiptEmail(input.OrderId));
```

- Inline and reusable steps run inside the workflow's worker. This is the fast path: one row per step.
- `RunJobAsync` and `RunWorkflowAsync` (a child workflow) go through a queue. They are slower, and they get queue concurrency, rate limits and their own retries.
- Every step takes options, for example `o => o.Timeout(TimeSpan.FromSeconds(30))` and a retry policy that reuses the job retry settings.
- A repeated step is `name` plus `key`, never a name built from data. This keeps metric names bounded and lets the dashboard group the repeats.

## Step results

Steps use the result pattern on both sides: what the step's own code returns, and what the workflow gets back.

**Inside a step.** A step returns a `StepResult<T>`. The names match the existing `JobExecutionResult`.

| The step returns | What happens |
|---|---|
| `StepResult.Succeeded(value)` | The value is saved. |
| `StepResult.Failed(code, message)` | A final answer. It is saved and never retried. |
| `StepResult.Retry(reason, delay)` | Another attempt under the step's retry policy. |
| a plain value (for example `Charge`) | Same as `Succeeded`. Inline steps and simple steps stay simple. |
| a thrown exception | An unexpected failure. It is retried, so nobody is forced to wrap everything. |

The step author says directly whether a failure is final or worth retrying. Runwick does not have to guess from an exception type.

**In the workflow.** Choose per call:

```csharp
// Value or stop: a failure parks the run in "needs attention" for an operator.
var charge = await wf.StepAsync(new ChargeCard(input.OrderId));

// Result: the failure comes back to your code.
var shipped = await wf.TryStepAsync(new ShipParcel(input.OrderId));
if (shipped.Failed)                       // shipped.Error.Code, shipped.Error.Message
{
    await wf.StepAsync("refund", () => payments.RefundOnceAsync(charge.Id, ct));
    return OrderResult.ShippingFailed;
}
var parcel = shipped.Value;
```

`RunJobAsync` and `RunWorkflowAsync` have the same `Try` twins.

Rules:

- **Step failures never reach workflow code as exceptions.** They arrive as a result or they park the run. An exception type does not survive a restart, so a `catch` would behave differently before and after a crash. An error code behaves the same both times.
- **Error codes are the contract.** Show stable, safe codes on the dashboard. Only bounded, allowlisted categories may become metric attributes.
- **Compensation** (undoing earlier steps when a later one fails) is `TryStepAsync` followed by the undo steps.
- **Cancellation and timeout** still go through the `CancellationToken` and `OnAbandonedAsync`.
- **Callers get the same shape.** `WaitForResultAsync` returns an outcome with `Completed`, `Failed`, `Cancelled` or `TimedOut`, plus the value or the error. It does not throw for a failed run.

## Registering and triggering

```csharp
runwick.AddWorkflow<FulfilOrder, FulfilOrderWorkflow>();   // next to AddHandler
runwick.AddStep<ChargeCard, ChargeCardStep>();

// IWorkflowClient from dependency injection
var run = await workflows.StartAsync(new FulfilOrder(orderId), o => o.Id($"order-{orderId}"));

// After authorizing the actor, reuse the same delivery ID when retrying this signal.
await workflows.SignalAsync(run.Id, "order-decision", new Approval(Approved: true, ApprovedBy: "ama"), messageId: deliveryId);
var status = await workflows.GetAsync(run.Id);                                    // state and current step
var outcome = await workflows.WaitForResultAsync<OrderResult>(run.Id, ct);        // outcome.Status, .Value, .Error
// To request cancellation instead of waiting, call workflows.CancelAsync(run.Id).
```

- **Start identity.** A matching start with the same scoped business ID returns the existing run while the binding is retained. Different intent conflicts.
- **Starting together with your own data.** A staged start can share the local database transaction. An outbox commits the start intent with the business data, then delivers it to the destination.
- **Starting on a timer.** Existing schedules start workflows. There is no cron inside a workflow.

## Generic waits and signals

Use the [seven generic primitives](../plans/durable-workflows-plan.md#generic-waits-and-signals) for single events, any/all groups, FIFO reads, relative and absolute sleeps, and signal delivery. Human decisions are ordinary typed messages. Assignment, authorization of the business decision, reminders and notifications belong to the application.

## Proposed behavior after review

| Topic | Decision |
|---|---|
| A step fails for good (`Failed`, or retries run out) | With `StepAsync` the run stops in a **needs attention** state. It does not fail. An operator retries the step, supplies a typed result or explicitly skips a void step. With `TryStepAsync` the failure is returned to the workflow code instead. |
| Events | A live run can accept an early event on a declared address. FIFO reads consume one message each. A timeout consumes none. Use a fresh correlation ID for replacement requests. The application interprets the response. |
| Fan-out | A per-workflow limit on steps running in parallel. Large fan-outs go through `RunJobAsync` so queue concurrency applies. |
| Step result size | A size cap with a clear error. Larger results are returned as a reference (a file path or row ID). |
| Whole-run timeout | `[WorkflowTimeout]` or an option at start. |
| Cleanup | Cancellation or whole-run timeout starts one logical cleanup. Its optional `OnAbandonedAsync` handler can re-enter after a crash. Checkpoint its steps and deduplicate external calls. |
| Rerun from a step | Preview the retained prefix and work to repeat. Confirm against the same revision. Preserve old generations and require fresh approvals in the repeated portion. External effects may repeat. |

```csharp
public Task OnAbandonedAsync(FulfilOrder input, IWorkflowContext wf, AbandonReason reason, CancellationToken ct)
    => wf.StepAsync("refund", () => payments.RefundIfChargedAsync(input.OrderId, ct));
```

## Runs that live for months

- **Version pinning.** A run stays on the version it started on. The old handler stays registered until its runs drain. The dashboard shows how many runs are still on each version.
- **Small changes in place.** `if (wf.Patched("fraud-check")) { ... }` is true for new runs and false for runs that already passed that point.
- **Endless workflows.** `wf.ContinueAsNewAsync(...)` starts a fresh run with a clean step history. A per-run step cap forces this.
- **Retention.** An active run's steps are never pruned.
- **Mismatch.** If deployed code renames or reorders steps without a new version or a patch, the affected runs stop in needs attention with a clear error code. Runwick does not guess.

## Proposed delivery guarantees

- A step’s **body** may run more than once. Its **result** is saved once per step generation.
- The planned PostgreSQL and SQLite staged checkpoint can guarantee exactly-once effects only for writes enlisted with that checkpoint in the same database transaction. The body can still execute again.
- Redis and any future remote store cannot join that transaction. Give outside calls a stable idempotency key on every store.
- Code between steps runs again on every resume.

## Dashboard

A run page has three views. They are built from the saved step rows, so they need no tracing backend.

```text
order.fulfil  order-8841   v2   Waiting for event "order-decision"        2d 4h
payment.charge   ████                          412 ms   1 attempt
order-decision       ░░░░░░░░░░░░░░░░░░░░░░░   2d 4h    waiting
```

- **Waterfall.** One bar per step, with attempts nested inside and waits drawn hollow.
- **Flow graph.** Show observed steps and recorded dependencies. Clearly separate any comparison with another run of this version from the current history.
- **Step detail.** Show attempts, timings and resources. Require separate audited workflow permissions to reveal serialized inputs and results or error details.

The [approved base controls](../plans/durable-workflows-plan.md#approved-base-controls) cover retry, rerun with a preview, fork from a historical checkpoint, typed result override, edit and rerun, developer-defined compensation, pause/resume and bulk operations. Editing input always starts a new run. The dashboard, management API and CLI share permissions and audit. Start, signal, wake, cancel and protected reveals remain available.

## Metrics and tracing

The [base observability decision](../plans/durable-workflows-plan.md#approved-observability-scope) includes historical and version comparisons, automatic bottleneck identification and interactive navigation between the graph, waterfall and child executions. The dashboard uses stored history even when telemetry export is disabled.

- **Stored history** includes attempts, duration, wait time, result size and optional process usage.
- **Resource figures** cover the worker process during an attempt. Show concurrent work and sampling limitations. These values cannot identify the exact cost of one overlapping step.
- **OpenTelemetry.** Link short activation traces across resumes. Record spans for actual attempts and separate execution from settlement. Bound workflow and step names, and exclude raw keys and user data from metrics.

## Testing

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

- Build these in-memory helpers in `Runwick.Testing` and check their behavior against real stores.
- Arm `CrashAfter` before starting the workflow to exercise re-entry after a saved result.

## Runwick Cloud (post-base candidates)

The [complete core feature set remains open source](../plans/durable-workflows-plan.md#open-source-and-cloud-scope). The following proposals apply only to the hosted service. Self-hosted applications can expose their own webhook handlers using the same signal API.

- **Storage commands.** Saving a step, parking a run, sending an event and loading saved steps become named storage commands. The Cloud driver forwards them like the rest, so the engine does not fork.
- **Concurrency.** A parked run (sleeping or waiting for an event) holds no concurrency slot.
- **Billing proposal.** Evaluate a cheaper unit per saved step, counted from durable records. Measure starts and queued child jobs separately. Define deduplication and rerun treatment before setting prices.
- **Hosted extra.** A webhook URL that sends an event to a run.
- **Retention.** Step history falls under the plan's retention tier. Active runs are exempt.

## Out of scope for the base release

- A visual builder or designer.
- A declarative graph definition.
- Temporal-style queries and updates against a running workflow.

## Delivery and remaining evidence

The [delivery plan](../plans/durable-workflows-plan.md#implementation-sequence) replaces the November build order. The base includes management, dashboard, CLI, telemetry, testing and all three providers. The first prototypes must prove safe C# suspension, checkpoint and activation settlement across a crash, Redis early delivery under interrupted writes, and the cost of bounded resumption. The [test plan](../plans/durable-workflows-test-plan.md) defines the evidence required before release.
