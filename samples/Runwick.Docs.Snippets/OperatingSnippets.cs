using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Runwick.Management;
using Runwick.Outbox;
using Runwick.Outbox.Postgres;
using Runwick.Postgres;
using Runwick.Sqlite;
using Runwick.Samples.Workflows;
using Runwick.Sqlite.Migrations;

namespace Runwick.Docs.Snippets;

public static class Registration
{
    public static void Register(IServiceCollection services, string postgres, string sqlite, string redis)
    {
        #region RegisterPostgres
        services.AddRunwick(runwick =>
        {
            runwick.Application("orders").UsePostgres(postgres);
            runwick.AddWorkflow<FulfilOrder, FulfilOrderWorkflow>();           // the workflow
            runwick.AddJob<SendReceipt>();                                      // jobs its steps run
            runwick.AddHandler<SendReceipt, SendReceiptHandler>();
            runwick.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(8)));
        });
        #endregion
    }

    public static void RegisterSqliteAndRedis(IServiceCollection services, string sqlite, string redis)
    {
        #region RegisterOtherStores
        // Only the store call changes. The workflow code is the same on all three.
        services.AddRunwick(runwick => runwick.Application("orders").UseSqlite(sqlite));
        services.AddRunwick(runwick => runwick.Application("orders").UseRedis(redis));
        #endregion
    }

    public static IReadOnlyList<ManagementGrant> Grants()
    {
        #region Grants
        // No preset role includes a workflow permission. Grant them one by one.
        return
        [
            .. ManagementRoles.Operator,
            new(ManagementPermissions.WorkflowsRead),
            new(ManagementPermissions.WorkflowsPause),
            new(ManagementPermissions.WorkflowsResume),
            new(ManagementPermissions.WorkflowsSignal, new HashSet<string> { "orders" }),   // only runs on the "orders" queue
        ];
        #endregion
    }
}

public sealed class CallerTransactions(NpgsqlDataSource db, IPostgresWorkflowStarter starter, IPostgresOutbox outbox)
{
    public async Task PlaceOrderAsync(FulfilOrder order, CancellationToken cancellationToken)
    {
        #region StartInTransaction
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);

        // ... insert the order row on `tx` ...
        await starter.StartAsync(order, tx, new WorkflowStartOptions { BusinessId = $"order-{order.OrderId}" }, cancellationToken);

        await tx.CommitAsync(cancellationToken);   // the order row and the run commit together, or neither does
        #endregion
    }

    public async Task PlaceOrderThroughOutboxAsync(FulfilOrder order, NpgsqlTransaction tx, CancellationToken cancellationToken)
    {
        #region StartThroughOutbox
        // For a destination that cannot join your transaction (Redis, or another database): stage a start request.
        // The business ID is how the destination refuses a second run for the same order.
        await outbox.StageAsync(WorkflowStartIntent.For(order, businessId: $"order-{order.OrderId}"), tx, cancellationToken: cancellationToken);
        #endregion
    }
}

public static class Schedules
{
    public static void Register(RunwickBuilder runwick)
    {
        #region StartOnSchedule
        // Each occurrence is one job, and that job's ID is the run's business ID, so one occurrence starts one run.
        runwick.AddSchedule("monthly-close", WorkflowStartIntent.For(new MonthlyInput(Month: 1)))
            .Cron("0 6 1 * *", timeZone: "Europe/Berlin");
        #endregion
    }
}

[WorkflowName("docs.ledger", Version = 1)]
public sealed record LedgerInput(Guid OrderId, decimal Amount) : IWorkflow<int>;

public sealed class LedgerWorkflow : IWorkflowHandler<LedgerInput, int>
{
    public async Task<int> RunAsync(LedgerInput input, IWorkflowContext wf, CancellationToken cancellationToken)
    {
        #region StepInTransaction
        // The rows written on `tx` and the step's saved result commit together, or neither does.
        // A retry cannot write the row twice. Do not commit or roll back `tx` yourself.
        var entries = await wf.StepInTransactionAsync("post-to-ledger", async (tx, step) =>
        {
            await using var command = new NpgsqlCommand("INSERT INTO ledger (order_id, amount) VALUES (@id, @amount)", tx.Connection, tx);
            command.Parameters.AddWithValue("id", input.OrderId);
            command.Parameters.AddWithValue("amount", input.Amount);
            return await command.ExecuteNonQueryAsync(step.CancellationToken);
        });
        #endregion
        return entries;
    }
}

public static class WorkflowTestHost
{
    #region TestHost
    // A real worker on a throwaway SQLite file. Nothing to install and nothing shared between tests.
    public static async Task<(IHost Host, string Path)> StartAsync(Action<RunwickBuilder> workflows, Action<IServiceCollection>? services = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"runwick-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path}";
        await RunwickSqliteMigrations.MigrateAsync(connection);

        var builder = Host.CreateApplicationBuilder();
        services?.Invoke(builder.Services);
        builder.Services.AddRunwick(runwick =>
        {
            runwick.Application("tests").UseSqlite(connection);
            workflows(runwick);
            runwick.AddWorker(w => w.Pool("main", p => p.Queues("default").FixedConcurrency(4)));
        });

        var host = builder.Build();
        await host.StartAsync();
        return (host, path);
    }
    #endregion

    public static async Task<string> RunOrderAsync()
    {
        #region TestOrder
        var (host, path) = await StartAsync(r =>
        {
            r.AddWorkflow<FulfilOrder, FulfilOrderWorkflow>();
            r.AddJob<SendReceipt>();
            r.AddHandler<SendReceipt, SendReceiptHandler>();
        }, services =>
        {
            services.AddSingleton<IPayments, FakePayments>();     // your fakes
            services.AddSingleton<IWarehouse, FakeWarehouse>();
        });

        try
        {
            var client = host.Services.GetRequiredService<IWorkflowClient>();
            var order = new FulfilOrder(Guid.NewGuid(), 10m, [new("book", 1)], CoolOff: TimeSpan.FromMilliseconds(50));
            var run = (await client.StartAsync(order)).RunId;

            await client.SignalAsync(run, "approval", new Approval(true, "test"), messageId: "approve-1");

            var outcome = await client.WaitForResultAsync<OrderResult>(run).WaitAsync(TimeSpan.FromSeconds(30));
            // Assert outcome.Status is Completed and outcome.Value.Outcome is "shipped" with your test framework.
            return outcome.Value!.Outcome;
        }
        finally
        {
            await host.StopAsync();
            host.Dispose();
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }
        #endregion
    }
}
