using Microsoft.Data.Sqlite;
using Runwick.Samples.Workflows;
using Runwick.Sqlite;

namespace Runwick.Docs.Snippets;

public sealed class SqliteCallerTransactions(ISqliteWorkflowStarter starter)
{
    public Task StartAsync(FulfilOrder order, SqliteTransaction tx, CancellationToken cancellationToken) =>
        #region StartInSqliteTransaction
        starter.StartAsync(order, tx, new WorkflowStartOptions { BusinessId = $"order-{order.OrderId}" }, cancellationToken);
        #endregion
}

[WorkflowName("docs.sqlite-ledger", Version = 1)]
public sealed record SqliteLedgerInput(Guid OrderId, decimal Amount) : IWorkflow<int>;

public sealed class SqliteLedgerWorkflow : IWorkflowHandler<SqliteLedgerInput, int>
{
    public Task<int> RunAsync(SqliteLedgerInput input, IWorkflowContext wf, CancellationToken cancellationToken) =>
        #region StepInSqliteTransaction
        // On SQLite the transaction holds the file's write lock while the body runs. Keep the body short.
        wf.StepInTransactionAsync("post-to-ledger", async (tx, step) =>
        {
            await using var command = tx.Connection!.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "INSERT INTO ledger (order_id, amount) VALUES ($id, $amount)";
            command.Parameters.AddWithValue("$id", input.OrderId.ToString());
            command.Parameters.AddWithValue("$amount", (double)input.Amount);
            return await command.ExecuteNonQueryAsync(step.CancellationToken);
        });
        #endregion
}
