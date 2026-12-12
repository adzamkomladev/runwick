using Microsoft.Data.Sqlite;
using Runwick.Workflows;

namespace Runwick.Sqlite.Store;

#pragma warning disable CA1849 // Microsoft.Data.Sqlite runs its async methods synchronously; the sync calls say so

/// <summary>Caller-transaction steps (24 §15.3, WF12): the user's rows and the step checkpoint commit in one local transaction.</summary>
internal sealed partial class SqliteWorkflowStore
{
    /// <summary>
    /// Opens a store-profile connection, begins an immediate transaction, runs <paramref name="body"/> on it, writes the fenced checkpoint
    /// in it and commits. A lost fence throws <c>workflow_ownership_lost</c> and rolls everything back; a commit whose outcome is
    /// unknown is resolved by reading the step row before the step returns.
    /// </summary>
    public async Task<T> StepInTransactionAsync<T>(WorkflowContext.StepContext step, Func<SqliteTransaction, IStepContext, Task<T>> body)
    {
        var ct = step.CancellationToken;
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        using var conn = SqFile.Open(executor.ConnectionString, (int)options.WriterBusyTimeout.TotalMilliseconds, executor.Persistence);
        using var transaction = conn.BeginTransaction(deferred: false);
        var value = await body(transaction, step).ConfigureAwait(false);
        if (transaction.Connection is null)
        {
            throw new InvalidOperationException("A caller-transaction step must not commit or roll back its transaction; Runwick commits it.");
        }

        var checkpoint = step.Checkpoint!(value, typeof(T));
        SaveStep(NewTx(conn, transaction, Op(SqLane.Settlement), ct), checkpoint);
        try
        {
            transaction.Commit();
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            // Ambiguous commit: the step row exists exactly when the commit (and the user's rows with it) took effect.
            if (!await CommittedAsync(checkpoint, ct).ConfigureAwait(false))
            {
                throw;
            }
        }

        step.Saved = true;
        return value;
    }

    Task<bool> CommittedAsync(StepCheckpoint c, CancellationToken ct) => Read(tx =>
        tx.Count(Q(tx, "SELECT count(*) FROM runwick_wf_steps WHERE run_id = @run AND step_id = @step").P("run", c.RunId).P("step", c.StepId)) > 0, ct);
}
