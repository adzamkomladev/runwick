using Microsoft.Data.Sqlite;
using Runwick.Sqlite.Store;
using Runwick.Workflows;

namespace Runwick.Sqlite;

/// <summary>Caller-transaction steps on SQLite (24 §15.3).</summary>
public static class SqliteWorkflowContextExtensions
{
    /// <summary>
    /// A step whose body writes the application's own rows on <c>transaction</c> (the store's file); Runwick then writes the step
    /// checkpoint in the same transaction and commits it, so both happen or neither does. Do not commit or roll back the transaction.
    /// Only writes made on that transaction are covered; calls to other systems stay at-least-once. The transaction holds the file's
    /// write lock while the body runs, so keep the body short.
    /// </summary>
    /// <exception cref="WorkflowException"><c>workflows_unsupported</c>: the run is not stored in this host's SQLite store.</exception>
    public static Task<T> StepInTransactionAsync<T>(this IWorkflowContext wf, string name, Func<SqliteTransaction, IStepContext, Task<T>> body,
        string? key = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        return wf is WorkflowContext { Store: SqliteWorkflowStore store }
            ? wf.StepAsync<T>(name, s => store.StepInTransactionAsync((WorkflowContext.StepContext)s, body), key)
            : throw new WorkflowException(RunwickErrorCodes.WorkflowsUnsupported, "Caller-transaction steps need a run stored in this host's SQLite store.");
    }
}
