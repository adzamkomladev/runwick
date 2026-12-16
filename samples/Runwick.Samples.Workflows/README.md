# Order-fulfilment workflow sample

A runnable example of the **v0.4.0 alpha-stage** workflow API. Use the .NET 10 SDK from the repository root. After package restore the sample runs locally on SQLite, without a server or a payment account. SQLite Workflows are experimental; use PostgreSQL or Redis for longer-running evaluations.

[Compare a crash before and after the charge checkpoint](https://runwick.temtem.dev/docs/workflows#what-survives-a-crash). The animation explores both failure paths; the console sample runs the approved order from start to finish.

The workflow (`OrderFulfilment.cs`) does five things:

1. **Charge** the card in a step. `FakePayments` remembers the step key in memory. A real provider must remember it across process restarts.
2. **Wait for approval.** The run parks and holds no worker until an `approval` event arrives (or a day passes).
3. **Ship** every order line in parallel, one keyed step per line.
4. **Sleep** for a short cool-off.
5. **Run a job** (`SendReceipt`) as a child and wait for it.

`Program.cs` starts the run, waits until it is parked, sends the approval, and waits for the result.

## Run it

```bash
dotnet run --project samples/Runwick.Samples.Workflows
```

Expected output (IDs differ):

```text
started run 01a2684b-... (new: True)
charged; the run is parked and waiting for approval
approval signal: Accepted
warn: Runwick.Samples.Workflows.SendReceiptHandler[0]
      Receipt sent for order ...
Completed: shipped, parcels [parcel-bookx1, parcel-penx3]
payment provider saw 1 charge
```

The exit code is 0 when the order shipped and the provider saw exactly one charge. To inspect the stored run afterwards, choose a local sample database:

```bash
dotnet run --project samples/Runwick.Samples.Workflows -- --db orders-demo.db
```

By default the sample deletes its temporary database on normal exit. With `--db` the file stays on disk. Running again creates a **new order** with a new business ID.

## Trace the decisions

| Watch for | Where it happens |
|---|---|
| `waiting` | [The workflow](OrderFulfilment.cs) parks at `WaitForEventAsync`. No worker slot stays occupied. |
| `Accepted` | [The host](Program.cs) sends `approval` with a message ID. A real app should authorize the approver first. |
| Two parcel IDs | `Task.WhenAll` joins two `ship` steps keyed by SKU. The sample assumes one line per SKU. |
| Receipt log | The timer wakes the workflow after two seconds. `RunJobAsync` waits for the receipt handler. |

Try changing `new Approval(true, "alice")` to `new Approval(false, "alice")`. The workflow takes the refund branch and returns `rejected` without shipping. The fake refund is a no-op, and the sample exits 1 because its success check expects a shipped order.

## What if the worker dies after charging the card?

Suppose the first payment succeeds, the worker stops, and a replacement finishes the order. The provider's request log and the workflow's saved step tell different parts of the story:

| When the worker stops | Payment requests | Card charges | Saved `charge` results |
|---|---:|---:|---:|
| After Runwick saves the charge ID | 1 | 1 | 1 |
| Before saving it, provider remembers the key | 2 | 1 | 1 |
| Before saving it, provider ignores the key | 2 | 2 | 1 |

To investigate a suspected double charge, compare the provider's transaction IDs for the order. One saved result alone can't tell you how many charges went through. Keeping the SQLite file with `--db` preserves workflow history, but `FakePayments` loses its memory when the process exits.

## Use it as a template

Start from [the project file](Runwick.Samples.Workflows.csproj) and keep the source references until you have matching workflow-enabled packages. The docs pages [Workflows](../../docs/Runwick.Docs/content/docs/workflows.mdx) and [Writing workflows](../../docs/Runwick.Docs/content/docs/writing-workflows.mdx) explain every call.
