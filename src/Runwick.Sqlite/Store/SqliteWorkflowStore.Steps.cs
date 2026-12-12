using Microsoft.Data.Sqlite;
using Runwick.Protocol;
using Runwick.Workflows;

namespace Runwick.Sqlite.Store;

#pragma warning disable CA1849 // Microsoft.Data.Sqlite runs its async methods synchronously; the sync calls say so

/// <summary>Caller-transaction steps (24 §15.3, WF12): the user's rows and the step checkpoint commit in one local transaction.</summary>
internal sealed partial class SqliteWorkflowStore
{
    /// <summary>
    /// Opens a store-profile connection, begins an immediate transaction, runs <paramref name="body"/> on it, writes the fenced checkpoint
    /// in it and commits. A lost fence, or a checkpoint that already exists, throws <c>workflow_ownership_lost</c> and rolls the user's
    /// rows back with it. A commit whose outcome is unknown is resolved under the write lock after this connection is closed; when even
    /// that read fails, <see cref="StoreOutcomeUnknownException"/> ends the activation, so the body never runs again before the outcome
    /// is known.
    /// </summary>
    public async Task<T> StepInTransactionAsync<T>(WorkflowContext.StepContext step, Func<SqliteTransaction, IStepContext, Task<T>> body)
    {
        var ct = step.CancellationToken;
        await runtime.EnsureReadyAsync(ct).ConfigureAwait(false);
        StepCheckpoint checkpoint;
        T value;
        Exception? unknown = null;
        using (var conn = SqFile.Open(executor.ConnectionString, (int)options.WriterBusyTimeout.TotalMilliseconds, executor.Persistence))
        {
            using var transaction = conn.BeginTransaction(deferred: false);
            var tx = NewTx(conn, transaction, Op(SqLane.Settlement), ct);
            Gate(tx);
            value = await body(transaction, step).ConfigureAwait(false);
            if (transaction.Connection is null)
            {
                throw new InvalidOperationException("A caller-transaction step must not commit or roll back its transaction; Runwick commits it.");
            }

            checkpoint = step.Checkpoint!(value, typeof(T));
            SaveStep(tx, checkpoint, exclusive: true);
            try
            {
                transaction.Commit();
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
                unknown = ex;
            }
        }

        if (unknown is not null)
        {
            // Ambiguous commit: this try's succeeded checkpoint exists exactly when the commit (and the user's rows with it) took effect;
            // a pending row saved before the body (a compensatable step) proves nothing.
            bool committed;
            try
            {
                committed = await CommittedAsync(checkpoint, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw new StoreOutcomeUnknownException("commit_outcome_unknown", checkpoint.AttemptId, "WorkflowStep", unknown);
            }

            if (!committed)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(unknown); // known not applied: an ordinary failed try
            }
        }

        step.Saved = true;
        return value;
    }

    /// <summary>Reads the step under the write lock, so a commit still in flight on the step's connection has ended first.</summary>
    Task<bool> CommittedAsync(StepCheckpoint c, CancellationToken ct) => InTransaction(tx =>
        tx.Count(Q(tx, "SELECT count(*) FROM runwick_wf_steps WHERE run_id = @run AND step_id = @step AND state = 'succeeded' AND attempts = @attempts")
            .P("run", c.RunId).P("step", c.StepId).P("attempts", c.Step!.Attempts)) > 0, ct);
}
