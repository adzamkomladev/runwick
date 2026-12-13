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
        // The settlement lane's admission permit, as every workflow write takes (20 §4.2), before the connection is opened.
        var op = Op(SqLane.Settlement);
        var lane = executor.Gate(op.Lane);
        await lane.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var conn = SqFile.Open(executor.ConnectionString, (int)options.WriterBusyTimeout.TotalMilliseconds, executor.Persistence);
            using var transaction = await BeginStepWriteAsync(conn, op, ct).ConfigureAwait(false);
            Gate(NewTx(conn, transaction, op, ct));
            value = await body(transaction, step).ConfigureAwait(false);
            if (transaction.Connection is null)
            {
                throw new InvalidOperationException("A caller-transaction step must not commit or roll back its transaction; Runwick commits it.");
            }

            // The decision time is sampled now, after the body held the writer and the result was serialized: a lease that expired
            // meanwhile fences the checkpoint.
            checkpoint = step.Checkpoint!(value, typeof(T));
            SaveStep(NewTx(conn, transaction, op, ct), checkpoint, exclusive: true);
            try
            {
                CommitWrite(conn, transaction, op);
            }
            catch (SqBusyException ex)
            {
                // A refused COMMIT rolls back when the transaction is disposed: known not applied, an ordinary failed try (no verification).
                throw new StoreNotAppliedException("transient_conflict_exhausted", ex.InnerException);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
                unknown = ex;
            }
        }
        finally
        {
            lane.Release();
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
            catch (Exception ex) when (ex is not WorkflowException { Code: RunwickErrorCodes.WorkflowOwnershipLost }
                && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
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

    /// <summary>BEGIN IMMEDIATE with the runner's busy retries (20 §4.1), as every workflow write: nothing ran before it is granted.</summary>
    async Task<SqliteTransaction> BeginStepWriteAsync(SqliteConnection conn, SqOp op, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return BeginWrite(conn, op);
            }
            catch (SqBusyException) when (attempt < SqRunner.MaxTransientRetries && Remaining(op) > TimeSpan.Zero && !ct.IsCancellationRequested)
            {
                await BusyDelay(op, attempt, ct).ConfigureAwait(false);
            }
            catch (SqBusyException ex)
            {
                throw new StoreNotAppliedException(Remaining(op) <= TimeSpan.Zero ? "command_expired" : "transient_conflict_exhausted", ex.InnerException);
            }
        }
    }

    /// <summary>
    /// Reads the step under the write lock, so a commit still in flight on the step's connection has ended first. The checkpoint proves
    /// this attempt's commit only under the fence a save takes (as PgWorkflowStore): this attempt owns the run and its job's lease is
    /// unexpired at the store clock, the revision left alone. Otherwise the activation ends.
    /// </summary>
    internal Task<bool> CommittedAsync(StepCheckpoint c, CancellationToken ct) => Settle(c.AttemptId, tx =>
        tx.Count(Q(tx, LiveOwner).P("run", c.RunId).P("attempt", c.AttemptId).P("now", tx.Now)) == 0
            ? throw new WorkflowException(RunwickErrorCodes.WorkflowOwnershipLost, $"Attempt {c.AttemptId} no longer owns workflow run {c.RunId}.")
            : tx.Count(Q(tx, "SELECT count(*) FROM runwick_wf_steps WHERE run_id = @run AND step_id = @step AND state = 'succeeded' AND attempts = @attempts")
            .P("run", c.RunId).P("step", c.StepId).P("attempts", c.Step!.Attempts)) > 0, ct);
}
