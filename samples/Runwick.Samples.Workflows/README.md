# Order-fulfilment workflow sample

A runnable example of a Runwick workflow on SQLite. It needs no server, no account and no network.

The workflow (`OrderFulfilment.cs`) does five things:

1. **Charge** the card in a step. The payment provider gets the step's idempotency key, so a repeat cannot charge twice.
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

The exit code is 0 when the order shipped and the provider saw exactly one charge. Pass `--db <path>` to keep the database file instead of a temporary one.

## Use it as a template

The sample uses only public types: `Runwick`, `Runwick.Sqlite` and the contracts. To try it against the packages instead of the source, copy `OrderFulfilment.cs` and `Program.cs` into a console project that references `Runwick.Sqlite`, `Microsoft.Extensions.Hosting` and `Microsoft.Extensions.Logging.Console`. The docs pages [Workflows](../../docs/Runwick.Docs/content/docs/workflows.mdx) and [Writing workflows](../../docs/Runwick.Docs/content/docs/writing-workflows.mdx) explain every call.
