using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Runwick;
using Runwick.Samples.Workflows;
using Runwick.Sqlite.Migrations;

// Usage: Runwick.Samples.Workflows [--db <path>]
// Runs the whole order flow on a SQLite file: charge, wait for approval, ship in parallel, sleep, send the receipt.
// No server and no account are needed. Exit code 0 means the order shipped.
var requestedPath = ArgValue(args, "--db");
var path = requestedPath ?? Path.Combine(Path.GetTempPath(), $"runwick-orders-{Guid.NewGuid():N}.db");
var connection = $"Data Source={path}";
await RunwickSqliteMigrations.MigrateAsync(connection);

var payments = new FakePayments();
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton<IPayments>(payments);
builder.Services.AddSingleton<IWarehouse, FakeWarehouse>();
builder.Services.AddRunwick(runwick =>
{
    runwick.Application("orders").UseSqlite(connection);
    runwick.AddWorkflow<FulfilOrder, FulfilOrderWorkflow>();
    runwick.AddJob<SendReceipt>();
    runwick.AddHandler<SendReceipt, SendReceiptHandler>();
    runwick.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(4)));
});

using var host = builder.Build();
await host.StartAsync();
var client = host.Services.GetRequiredService<IWorkflowClient>();

#region StartAndSignal
var order = new FulfilOrder(Guid.NewGuid(), 42.50m, [new("book", 1), new("pen", 3)], CoolOff: TimeSpan.FromSeconds(2));
var start = await client.StartAsync(order, new WorkflowStartOptions { BusinessId = $"order-{order.OrderId}" });
Console.WriteLine($"started run {start.RunId} (new: {start.Created})");

await WaitForStateAsync(client, start.RunId, "waiting");
Console.WriteLine("charged; the run is parked and waiting for approval");

// In a real app this is an HTTP endpoint or a job that checks who may approve. The message ID makes a resend harmless.
var receipt = await client.SignalAsync(start.RunId, "approval", new Approval(true, "alice"), messageId: $"approve-{order.OrderId}");
Console.WriteLine($"approval signal: {receipt.Disposition}");

var outcome = await client.WaitForResultAsync<OrderResult>(start.RunId).WaitAsync(TimeSpan.FromSeconds(60));
#endregion
Console.WriteLine($"{outcome.Status}: {outcome.Value?.Outcome}, parcels [{string.Join(", ", outcome.Value?.Parcels ?? [])}]");
Console.WriteLine($"payment provider saw {payments.Charges} charge");

await host.StopAsync();
if (requestedPath is null)
{
    foreach (var file in new[] { path, path + "-wal", path + "-shm" })
    {
        File.Delete(file);
    }
}

return outcome.Status == WorkflowOutcomeStatus.Completed && outcome.Value?.Outcome == "shipped" && payments.Charges == 1 ? 0 : 1;

static async Task WaitForStateAsync(IWorkflowClient client, WorkflowRunId run, string state)
{
    for (var i = 0; i < 300; i++)
    {
        if ((await client.GetAsync(run))?.State == state)
        {
            return;
        }

        await Task.Delay(100);
    }

    throw new TimeoutException($"Run {run} never reached {state}.");
}

static string? ArgValue(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
